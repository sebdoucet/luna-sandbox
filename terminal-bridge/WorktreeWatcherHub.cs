using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace LunaTerminalBridge;

internal sealed record WatchSubscription(
    Guid SubId,
    string CanonicalRoot,
    Channel<string> Channel,
    string ReadySse,
    string? WarningSse
);

internal sealed class WorktreeWatcherHub : IDisposable
{
    private const int DebounceMs = 250;

    private readonly object _lock = new();
    private readonly Dictionary<string, WatchGroup> _groups = new(StringComparer.Ordinal);
    private bool _disposed;

    internal int ActiveWatcherCount
    {
        get
        {
            lock (_lock)
            {
                return _groups.Values.Count(g => g.HasLiveWatcher);
            }
        }
    }

    internal int ActiveGroupCount
    {
        get
        {
            lock (_lock)
            {
                return _groups.Count;
            }
        }
    }

    public WatchSubscription Subscribe(
        string worktreeId,
        string canonicalRoot,
        string workspaceEcho,
        HashSet<string> excludedDirs)
    {
        var effectiveExcluded = new HashSet<string>(excludedDirs, StringComparer.OrdinalIgnoreCase) { ".git" };
        var subId = Guid.NewGuid();
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        var subscriber = new SubscriberEntry(subId, worktreeId, workspaceEcho, effectiveExcluded, channel);
        string? watchError;

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_groups.TryGetValue(canonicalRoot, out var group))
            {
                group = new WatchGroup(canonicalRoot);
                _groups[canonicalRoot] = group;
            }

            group.AddSubscriber(subscriber);
            watchError = group.WatchUnavailableMessage;
        }

        var now = DateTime.UtcNow.ToString("O");
        var readyPayload = JsonSerializer.Serialize(
            new WatchReadySseEvent("ready", workspaceEcho, worktreeId, now),
            BridgeJsonContext.Default.WatchReadySseEvent);
        var readySse = $"data: {readyPayload}\n\n";

        string? warningSse = null;
        if (!string.IsNullOrEmpty(watchError))
        {
            var warningPayload = JsonSerializer.Serialize(
                new WatchWarningSseEvent("warning", workspaceEcho, worktreeId, "watch_unavailable", watchError, now),
                BridgeJsonContext.Default.WatchWarningSseEvent);
            warningSse = $"data: {warningPayload}\n\n";
        }

        return new WatchSubscription(subId, canonicalRoot, channel, readySse, warningSse);
    }

    public void NotifyBridgeWrite(string canonicalRoot, string relativePosixPath, string changeType)
    {
        WatchGroup? group;
        lock (_lock)
        {
            if (_disposed || !_groups.TryGetValue(canonicalRoot, out group)) return;
        }
        group.RecordFallbackWrite(relativePosixPath, changeType);
    }

    public void Unsubscribe(WatchSubscription subscription)
    {
        WatchGroup? toDispose = null;
        lock (_lock)
        {
            if (_groups.TryGetValue(subscription.CanonicalRoot, out var group))
            {
                if (group.RemoveSubscriber(subscription.SubId) == 0)
                {
                    _groups.Remove(subscription.CanonicalRoot);
                    toDispose = group;
                }
            }
        }

        subscription.Channel.Writer.TryComplete();
        toDispose?.Dispose();
    }

    public void Dispose()
    {
        List<WatchGroup> snapshot;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            snapshot = [.. _groups.Values];
            _groups.Clear();
        }

        foreach (var g in snapshot)
        {
            g.Dispose();
        }
    }

    private sealed record SubscriberEntry(
        Guid SubId,
        string WorktreeId,
        string WorkspaceEcho,
        HashSet<string> ExcludedDirs,
        Channel<string> Channel
    );

    private sealed class WatchGroup : IDisposable
    {
        private readonly string _canonicalRoot;
        private readonly ConcurrentDictionary<Guid, SubscriberEntry> _subscribers = new();
        private readonly ConcurrentDictionary<string, string> _pendingChanges = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly FileSystemWatcher? _watcher;
        private readonly Timer? _flushTimer;
        private bool _disposed;

        public bool HasLiveWatcher => _watcher is not null;
        public string? WatchUnavailableMessage { get; }

        public WatchGroup(string canonicalRoot)
        {
            _canonicalRoot = canonicalRoot;

            try
            {
                var watcher = new FileSystemWatcher(canonicalRoot)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName | NotifyFilters.Size,
                    InternalBufferSize = 32 * 1024,
                    EnableRaisingEvents = true
                };

                watcher.Changed += (_, e) => RecordChange(e.FullPath, "changed");
                watcher.Created += (_, e) => RecordChange(e.FullPath, "created");
                watcher.Deleted += (_, e) => RecordChange(e.FullPath, "deleted");
                watcher.Renamed += (_, e) =>
                {
                    RecordChange(e.OldFullPath, "deleted");
                    RecordChange(e.FullPath, "created");
                };
                watcher.Error += (_, e) => EmitWatcherWarning(e.GetException()?.Message ?? "Filesystem watcher buffer overflow or error.");

                _watcher = watcher;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                WatchUnavailableMessage = $"Filesystem watch unavailable for worktree: {ex.Message}";
            }

            _flushTimer = new Timer(_ => FlushPending(), null, DebounceMs, DebounceMs);
        }

        public void RecordFallbackWrite(string relativePosixPath, string changeType)
        {
            if (_disposed || _watcher is not null || string.IsNullOrEmpty(relativePosixPath)) return;
            foreach (var seg in relativePosixPath.Split('/'))
            {
                if (string.Equals(seg, ".git", StringComparison.OrdinalIgnoreCase)) return;
            }
            _pendingChanges[relativePosixPath] = changeType;
        }

        public void AddSubscriber(SubscriberEntry entry)
        {
            _subscribers[entry.SubId] = entry;
        }

        public int RemoveSubscriber(Guid subId)
        {
            _subscribers.TryRemove(subId, out _);
            return _subscribers.Count;
        }

        private void RecordChange(string? fullPath, string changeType)
        {
            if (_disposed || string.IsNullOrEmpty(fullPath)) return;
            var rel = Path.GetRelativePath(_canonicalRoot, fullPath).Replace('\\', '/');
            if (rel.StartsWith("..", StringComparison.Ordinal) || rel == ".") return;

            // Always ignore .git internals at the group level
            foreach (var seg in rel.Split('/'))
            {
                if (string.Equals(seg, ".git", StringComparison.OrdinalIgnoreCase)) return;
            }

            _pendingChanges[rel] = changeType;
        }

        private void FlushPending()
        {
            if (_disposed || _pendingChanges.IsEmpty) return;

            var snapshot = _pendingChanges.ToArray();
            foreach (var (k, _) in snapshot)
            {
                _pendingChanges.TryRemove(k, out _);
            }

            if (snapshot.Length == 0) return;
            var timestamp = DateTime.UtcNow.ToString("O");

            foreach (var sub in _subscribers.Values)
            {
                foreach (var (relPath, changeType) in snapshot)
                {
                    if (IsExcludedForSubscriber(relPath, sub.ExcludedDirs)) continue;

                    var payload = JsonSerializer.Serialize(
                        new WatchChangedSseEvent("changed", sub.WorkspaceEcho, sub.WorktreeId, relPath, changeType, timestamp),
                        BridgeJsonContext.Default.WatchChangedSseEvent);
                    sub.Channel.Writer.TryWrite($"data: {payload}\n\n");
                }
            }
        }

        private void EmitWatcherWarning(string message)
        {
            if (_disposed) return;
            var timestamp = DateTime.UtcNow.ToString("O");
            foreach (var sub in _subscribers.Values)
            {
                var payload = JsonSerializer.Serialize(
                    new WatchWarningSseEvent("warning", sub.WorkspaceEcho, sub.WorktreeId, "watch_unavailable", message, timestamp),
                    BridgeJsonContext.Default.WatchWarningSseEvent);
                sub.Channel.Writer.TryWrite($"data: {payload}\n\n");
            }
        }

        private static bool IsExcludedForSubscriber(string relPath, HashSet<string> excludedDirs)
        {
            foreach (var seg in relPath.Split('/'))
            {
                if (excludedDirs.Contains(seg)) return true;
            }
            return false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _flushTimer?.Dispose(); } catch { /* ignore */ }
            try
            {
                if (_watcher is not null)
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Dispose();
                }
            }
            catch { /* ignore */ }

            foreach (var sub in _subscribers.Values)
            {
                sub.Channel.Writer.TryComplete();
            }
            _subscribers.Clear();
        }
    }
}
