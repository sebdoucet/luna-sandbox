using System.Collections.Concurrent;
using System.Threading.Channels;
using LunaSandboxApi.Models;
using Microsoft.Extensions.Options;

namespace LunaSandboxApi.Signals;

/// <summary>
/// Manages one isolated bounded async <see cref="Channel{T}"/> per terminal session (<c>workspaceId:sessionId</c>).
/// Never blocks callers or sibling sessions; reaching the queue threshold or overflow drop cap
/// immediately trips hard-disconnect, drains/discards the backlog, and ignores all future events at O(1).
/// </summary>
public sealed class TerminalSignalQueueHub(
    IOptions<SandboxSignalOptions> options,
    ISignalSpamManager spamManager,
    ILogger<TerminalSignalQueueHub> logger) : IAsyncDisposable
{
    private sealed class SessionQueue : IAsyncDisposable
    {
        public readonly string WorkspaceId;
        public readonly string SessionId;
        public readonly Channel<BridgeSignalFrame> Channel;
        public readonly CancellationTokenSource Cts = new();
        public readonly object DropLock = new();
        public readonly Queue<DateTimeOffset> DropTimes = new();
        public Task? ConsumerTask;

        public SessionQueue(string workspaceId, string sessionId, int capacity)
        {
            WorkspaceId = workspaceId;
            SessionId = sessionId;
            Channel = System.Threading.Channels.Channel.CreateBounded<BridgeSignalFrame>(
                new BoundedChannelOptions(Math.Max(2, capacity))
                {
                    FullMode = BoundedChannelFullMode.DropWrite,
                    SingleReader = true,
                    SingleWriter = false
                });
        }

        public async ValueTask DisposeAsync()
        {
            Channel.Writer.TryComplete();
            await Cts.CancelAsync();
            while (Channel.Reader.TryRead(out _)) { /* discard backlog */ }
            if (ConsumerTask is not null)
            {
                try { await ConsumerTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { /* ignore */ }
            }
            Cts.Dispose();
        }
    }

    private readonly ConcurrentDictionary<string, SessionQueue> _queues = new(StringComparer.OrdinalIgnoreCase);

    private static string QueueKey(string workspaceId, string sessionId) =>
        $"{workspaceId.Trim().ToLowerInvariant()}:{sessionId.Trim()}";

    public int GetQueueDepth(string workspaceId, string sessionId) =>
        _queues.TryGetValue(QueueKey(workspaceId, sessionId), out var q) ? q.Channel.Reader.Count : 0;

    /// <summary>
    /// Non-blocking O(1) enqueue into the session's bounded channel.
    /// Returns true if queued, false if dropped or hard-disconnected.
    /// </summary>
    public bool TryEnqueue(
        string workspaceId,
        BridgeSignalFrame frame,
        Func<string, BridgeSignalFrame, CancellationToken, ValueTask> onDequeue,
        Func<string, string, string, ValueTask> onHardDisconnected)
    {
        var wsKey = workspaceId.Trim().ToLowerInvariant();
        var sid = frame.SessionId.Trim();
        if (string.IsNullOrEmpty(sid)) return false;

        // O(1) fast path: already killed or hard-disconnected -> ignore completely
        if (!spamManager.IsWorkspaceEnabled(wsKey) || spamManager.IsSessionDisconnected(wsKey, sid))
        {
            return false;
        }

        var qOpts = options.Value.Queue;
        var capacity = Math.Max(2, qOpts.PerSessionCapacity);
        var threshold = Math.Clamp(qOpts.DisconnectQueueThreshold, 1, capacity);
        var key = QueueKey(wsKey, sid);

        var queue = _queues.GetOrAdd(key, _ =>
        {
            var created = new SessionQueue(wsKey, sid, capacity);
            created.ConsumerTask = Task.Run(() => ConsumeLoopAsync(created, onDequeue), CancellationToken.None);
            return created;
        });

        // Pre-check threshold before write
        if (queue.Channel.Reader.Count >= threshold)
        {
            TripHardDisconnect(wsKey, sid, "queue_threshold_exceeded", onHardDisconnected);
            return false;
        }

        if (!queue.Channel.Writer.TryWrite(frame))
        {
            // Overflow drop: record drop and trip hard-disconnect if burst exceeds MaxDropsBeforeDisconnect
            var tripped = false;
            lock (queue.DropLock)
            {
                var now = DateTimeOffset.UtcNow;
                var cutoff = now.AddSeconds(-Math.Max(1, qOpts.DropWindowSeconds));
                while (queue.DropTimes.Count > 0 && queue.DropTimes.Peek() < cutoff)
                {
                    queue.DropTimes.Dequeue();
                }
                queue.DropTimes.Enqueue(now);
                if (queue.DropTimes.Count >= Math.Max(1, qOpts.MaxDropsBeforeDisconnect))
                {
                    tripped = true;
                }
            }

            if (tripped)
            {
                TripHardDisconnect(wsKey, sid, "queue_overflow_flood", onHardDisconnected);
            }
            return false;
        }

        // Post-write threshold check: catches synchronous bursts that just reached threshold
        if (queue.Channel.Reader.Count >= threshold)
        {
            TripHardDisconnect(wsKey, sid, "queue_threshold_exceeded", onHardDisconnected);
            return false;
        }

        return true;
    }

    public void DisconnectSession(string workspaceId, string sessionId, string reason)
    {
        var wsKey = workspaceId.Trim().ToLowerInvariant();
        var sid = sessionId.Trim();
        spamManager.DisconnectSession(wsKey, sid, reason);
        if (_queues.TryRemove(QueueKey(wsKey, sid), out var q))
        {
            _ = q.DisposeAsync();
        }
    }

    public void RemoveSession(string workspaceId, string sessionId)
    {
        if (_queues.TryRemove(QueueKey(workspaceId, sessionId), out var q))
        {
            _ = q.DisposeAsync();
        }
    }

    public void ClearWorkspace(string workspaceId)
    {
        var prefix = $"{workspaceId.Trim().ToLowerInvariant()}:";
        foreach (var key in _queues.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && _queues.TryRemove(key, out var q))
            {
                _ = q.DisposeAsync();
            }
        }
    }

    public void ClearAll()
    {
        foreach (var key in _queues.Keys)
        {
            if (_queues.TryRemove(key, out var q))
            {
                _ = q.DisposeAsync();
            }
        }
    }

    private void TripHardDisconnect(
        string workspaceId,
        string sessionId,
        string reason,
        Func<string, string, string, ValueTask> onHardDisconnected)
    {
        logger.LogWarning(
            "Hard-disconnecting terminal signal queue for {WorkspaceId}/{SessionId}: {Reason}",
            workspaceId, sessionId, reason);
        DisconnectSession(workspaceId, sessionId, reason);
        _ = Task.Run(() => onHardDisconnected(workspaceId, sessionId, reason).AsTask());
    }

    private async Task ConsumeLoopAsync(
        SessionQueue queue,
        Func<string, BridgeSignalFrame, CancellationToken, ValueTask> onDequeue)
    {
        try
        {
            await foreach (var frame in queue.Channel.Reader.ReadAllAsync(queue.Cts.Token))
            {
                if (!spamManager.IsWorkspaceEnabled(queue.WorkspaceId)
                    || spamManager.IsSessionDisconnected(queue.WorkspaceId, queue.SessionId))
                {
                    break;
                }

                try
                {
                    await onDequeue(queue.WorkspaceId, frame, queue.Cts.Token);
                }
                catch (OperationCanceledException) when (queue.Cts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Error processing queued terminal signal for {WorkspaceId}/{SessionId}", queue.WorkspaceId, queue.SessionId);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on disconnect/shutdown
        }
    }

    public async ValueTask DisposeAsync()
    {
        var tasks = new List<ValueTask>();
        foreach (var key in _queues.Keys)
        {
            if (_queues.TryRemove(key, out var q))
            {
                tasks.Add(q.DisposeAsync());
            }
        }
        foreach (var t in tasks)
        {
            await t;
        }
    }
}
