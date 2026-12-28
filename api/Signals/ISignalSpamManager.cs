using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;
using LunaSandboxApi.Repositories;
using Microsoft.Extensions.Options;

namespace LunaSandboxApi.Signals;

public readonly record struct SpamDecision(
    bool IsAllowed,
    string? BlockReason = null,
    bool ArmedLatch = false,
    bool TripDisconnect = false,
    int? RetryAfterSeconds = null);

public interface ISignalSpamManager
{
    bool IsGlobalEnabled { get; }
    bool IsWorkspaceEnabled(string workspaceId);
    void SetGlobalEnabled(bool enabled, string? reason = null);
    void SetWorkspaceEnabled(string workspaceId, bool enabled, string? reason = null);

    bool IsSessionDisconnected(string workspaceId, string sessionId);
    SessionSignalGateStateDto DisconnectSession(string workspaceId, string sessionId, string reason);
    SessionSignalGateStateDto ReconnectSession(string workspaceId, string sessionId);

    SpamDecision EvaluateAndRecord(
        string workspaceId,
        string sessionId,
        string signalType,
        JsonObject sanitizedData,
        DateTimeOffset nowUtc);

    bool NotifyUserInput(string workspaceId, string sessionId);
    SessionSignalGateStateDto Acknowledge(string workspaceId, string sessionId, string? signalType = null);
    SessionSignalGateStateDto UpdateSessionPolicy(string workspaceId, string sessionId, UpdateSessionSignalPolicyRequestDto req);

    BridgeSignalGatesSyncDto BuildBridgeGateSync(string workspaceId, string sessionId);
    WorkspaceSignalStateDto GetWorkspaceState(string workspaceId, Func<string, int>? queueDepthLookup = null);
    SessionSignalGateStateDto GetSessionState(string workspaceId, string sessionId, int queueDepth = 0);

    void ClearSession(string workspaceId, string sessionId);
    void ClearWorkspace(string workspaceId);
}

public sealed class SandboxSignalSpamManager : ISignalSpamManager
{
    private sealed class TokenBucketState
    {
        public double Tokens;
        public DateTimeOffset LastRefillUtc;
        public readonly double Capacity;
        public readonly double RefillPerSecond;

        public TokenBucketState(int perMinute, int burst, DateTimeOffset nowUtc)
        {
            var safeRate = Math.Max(1, perMinute);
            Capacity = Math.Max(1, burst);
            RefillPerSecond = safeRate / 60.0;
            Tokens = Capacity;
            LastRefillUtc = nowUtc;
        }

        public bool TryConsume(DateTimeOffset nowUtc)
        {
            if (nowUtc > LastRefillUtc)
            {
                var elapsed = (nowUtc - LastRefillUtc).TotalSeconds;
                Tokens = Math.Min(Capacity, Tokens + elapsed * RefillPerSecond);
                LastRefillUtc = nowUtc;
            }
            if (Tokens >= 1.0)
            {
                Tokens -= 1.0;
                return true;
            }
            return false;
        }

        public void Reset(DateTimeOffset nowUtc)
        {
            Tokens = Capacity;
            LastRefillUtc = nowUtc;
        }
    }

    private sealed class SessionSpamState
    {
        public readonly object Sync = new();
        public required string SessionId;
        public bool Disconnected;
        public string? DisconnectReason;
        public bool MuteAll;
        public HashSet<string> MutedTypes = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> LatchedTypes = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> UnackedCounts = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, DateTimeOffset> CooldownUntilUtc = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> SuppressedCounts = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, DateTimeOffset> LastAcceptedByType = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, DateTimeOffset> ContentDedupe = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, TokenBucketState> TypeBuckets = new(StringComparer.OrdinalIgnoreCase);
        public Queue<DateTimeOffset> ViolationTimes = new();
        public required TokenBucketState SessionBucket;
        public DateTimeOffset LastTouchedUtc;
    }

    private sealed class WorkspaceSpamState
    {
        public readonly object Sync = new();
        public bool Enabled = true;
        public TokenBucketState? WorkspaceBucket;
        public readonly ConcurrentDictionary<string, SessionSpamState> Sessions = new(StringComparer.OrdinalIgnoreCase);
    }

    private const string GlobalScopeKey = "__global__";

    private readonly IOptions<SandboxSignalOptions> _options;
    private readonly ISandboxSignalPolicyRepository? _policyRepo;
    private readonly ConcurrentDictionary<string, WorkspaceSpamState> _workspaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _hydrateLock = new();
    private volatile bool _hydrated;
    private volatile bool _globalEnabled;

    public bool IsGlobalEnabled
    {
        get
        {
            EnsureHydrated();
            return _globalEnabled;
        }
    }

    public SandboxSignalSpamManager(
        IOptions<SandboxSignalOptions> options,
        ISandboxSignalPolicyRepository? policyRepo = null)
    {
        _options = options;
        _policyRepo = policyRepo;
        _globalEnabled = options.Value.Enabled;
    }

    private void EnsureHydrated()
    {
        if (_hydrated || _policyRepo is null) return;
        lock (_hydrateLock)
        {
            if (_hydrated) return;
            try
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var setting in _policyRepo.ListSettings())
                {
                    if (string.Equals(setting.ScopeKey, GlobalScopeKey, StringComparison.OrdinalIgnoreCase))
                    {
                        _globalEnabled = setting.Enabled;
                    }
                    else if (!string.IsNullOrWhiteSpace(setting.ScopeKey))
                    {
                        var ws = _workspaces.GetOrAdd(NormalizeKey(setting.ScopeKey), _ => new WorkspaceSpamState());
                        lock (ws.Sync)
                        {
                            ws.Enabled = setting.Enabled;
                        }
                    }
                }

                foreach (var policy in _policyRepo.ListPolicies())
                {
                    var ws = _workspaces.GetOrAdd(NormalizeKey(policy.WorkspaceId), _ => new WorkspaceSpamState());
                    var sid = policy.SessionId.Trim();
                    ws.Sessions[sid] = new SessionSpamState
                    {
                        SessionId = sid,
                        Disconnected = policy.Disconnected,
                        DisconnectReason = policy.DisconnectReason,
                        MuteAll = policy.MuteAll,
                        MutedTypes = new HashSet<string>(policy.MutedTypes, StringComparer.OrdinalIgnoreCase),
                        LatchedTypes = new HashSet<string>(policy.LatchedTypes, StringComparer.OrdinalIgnoreCase),
                        SuppressedCounts = new Dictionary<string, int>(policy.SuppressedCounts, StringComparer.OrdinalIgnoreCase),
                        SessionBucket = new TokenBucketState(_options.Value.Spam.SessionRateLimitPerMinute, _options.Value.Spam.SessionBurst, now),
                        LastTouchedUtc = now
                    };
                }
            }
            catch
            {
                // Best effort hydration; defaults remain in effect if DB is temporarily unavailable
            }
            finally
            {
                _hydrated = true;
            }
        }
    }

    private void PersistSessionPolicyUnsafe(string workspaceId, SessionSpamState sess)
    {
        if (_policyRepo is null) return;
        try
        {
            _policyRepo.UpsertPolicy(new PersistedSessionSignalPolicy(
                WorkspaceId: NormalizeKey(workspaceId),
                SessionId: sess.SessionId,
                Disconnected: sess.Disconnected,
                DisconnectReason: sess.DisconnectReason,
                MuteAll: sess.MuteAll,
                MutedTypes: sess.MutedTypes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                LatchedTypes: sess.LatchedTypes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                SuppressedCounts: new Dictionary<string, int>(sess.SuppressedCounts, StringComparer.OrdinalIgnoreCase),
                UpdatedAtUtc: DateTime.UtcNow.ToString("O")));
        }
        catch
        {
            // Never break signal evaluation on transient persistence error
        }
    }

    public bool IsWorkspaceEnabled(string workspaceId)
    {
        EnsureHydrated();
        if (!_globalEnabled) return false;
        var ws = GetWorkspace(workspaceId);
        lock (ws.Sync)
        {
            return ws.Enabled;
        }
    }

    public void SetGlobalEnabled(bool enabled, string? reason = null)
    {
        EnsureHydrated();
        _globalEnabled = enabled;
        _policyRepo?.UpsertSetting(new PersistedSignalSetting(GlobalScopeKey, enabled, reason, DateTime.UtcNow.ToString("O")));
    }

    public void SetWorkspaceEnabled(string workspaceId, bool enabled, string? reason = null)
    {
        EnsureHydrated();
        var wsKey = NormalizeKey(workspaceId);
        var ws = GetWorkspace(wsKey);
        lock (ws.Sync)
        {
            ws.Enabled = enabled;
        }
        _policyRepo?.UpsertSetting(new PersistedSignalSetting(wsKey, enabled, reason, DateTime.UtcNow.ToString("O")));
    }

    public bool IsSessionDisconnected(string workspaceId, string sessionId)
    {
        EnsureHydrated();
        var wsKey = NormalizeKey(workspaceId);
        if (!_workspaces.TryGetValue(wsKey, out var ws)) return false;
        if (!ws.Sessions.TryGetValue(sessionId.Trim(), out var sess)) return false;
        lock (sess.Sync)
        {
            return sess.Disconnected;
        }
    }

    public SessionSignalGateStateDto DisconnectSession(string workspaceId, string sessionId, string reason)
    {
        EnsureHydrated();
        var sess = GetOrCreateSession(workspaceId, sessionId, DateTimeOffset.UtcNow);
        lock (sess.Sync)
        {
            sess.Disconnected = true;
            sess.DisconnectReason = string.IsNullOrWhiteSpace(reason) ? "disconnected" : reason.Trim();
            sess.LastTouchedUtc = DateTimeOffset.UtcNow;
            PersistSessionPolicyUnsafe(workspaceId, sess);
            return ToDtoUnsafe(sess, 0);
        }
    }

    public SessionSignalGateStateDto ReconnectSession(string workspaceId, string sessionId)
    {
        EnsureHydrated();
        var now = DateTimeOffset.UtcNow;
        var sess = GetOrCreateSession(workspaceId, sessionId, now);
        lock (sess.Sync)
        {
            sess.Disconnected = false;
            sess.DisconnectReason = null;
            sess.ViolationTimes.Clear();
            sess.CooldownUntilUtc.Clear();
            sess.SessionBucket.Reset(now);
            foreach (var b in sess.TypeBuckets.Values) b.Reset(now);
            sess.LastTouchedUtc = now;
            PersistSessionPolicyUnsafe(workspaceId, sess);
            return ToDtoUnsafe(sess, 0);
        }
    }

    public SpamDecision EvaluateAndRecord(
        string workspaceId,
        string sessionId,
        string signalType,
        JsonObject sanitizedData,
        DateTimeOffset nowUtc)
    {
        EnsureHydrated();
        var opts = _options.Value.Spam;
        var type = signalType.Trim().ToLowerInvariant();
        var typePolicy = opts.ResolveForType(type);

        if (!_globalEnabled)
        {
            return new SpamDecision(false, "global_kill_switch");
        }

        var ws = GetWorkspace(workspaceId);
        lock (ws.Sync)
        {
            if (!ws.Enabled)
            {
                return new SpamDecision(false, "workspace_kill_switch");
            }
            ws.WorkspaceBucket ??= new TokenBucketState(opts.WorkspaceRateLimitPerMinute, Math.Max(8, opts.WorkspaceRateLimitPerMinute / 2), nowUtc);
            if (!ws.WorkspaceBucket.TryConsume(nowUtc))
            {
                return new SpamDecision(false, "workspace_rate_limited", RetryAfterSeconds: 2);
            }
        }

        var sess = GetOrCreateSession(workspaceId, sessionId, nowUtc);
        lock (sess.Sync)
        {
            sess.LastTouchedUtc = nowUtc;

            if (sess.Disconnected)
            {
                IncrementSuppressedUnsafe(sess, type);
                return new SpamDecision(false, "session_disconnected");
            }

            if (sess.MuteAll || sess.MutedTypes.Contains(type))
            {
                IncrementSuppressedUnsafe(sess, type);
                return new SpamDecision(false, "muted_by_user");
            }

            // Explicit attention clear is allowed to clear a UI badge, but NEVER unlocks the latch!
            var isAttentionClear = string.Equals(type, SandboxSignalCatalog.Attention, StringComparison.OrdinalIgnoreCase)
                && sanitizedData["clear"]?.GetValue<bool>() == true;

            if (sess.CooldownUntilUtc.TryGetValue(type, out var cooldownUntil))
            {
                if (nowUtc < cooldownUntil && !isAttentionClear)
                {
                    IncrementSuppressedUnsafe(sess, type);
                    var retry = Math.Max(1, (int)Math.Ceiling((cooldownUntil - nowUtc).TotalSeconds));
                    return new SpamDecision(false, "cooldown", RetryAfterSeconds: retry);
                }
                if (nowUtc >= cooldownUntil)
                {
                    sess.CooldownUntilUtc.Remove(type);
                }
            }

            // Latch check (blocks event type until genuine host-observed user interaction)
            if (sess.LatchedTypes.Contains(type))
            {
                if (isAttentionClear)
                {
                    return new SpamDecision(true, ArmedLatch: false);
                }
                IncrementSuppressedUnsafe(sess, type);
                var tripped = RecordViolationAndCheckDisconnectUnsafe(sess, opts, nowUtc, isLatchRetry: true);
                if (tripped) PersistSessionPolicyUnsafe(workspaceId, sess);
                return new SpamDecision(false, "latched_until_user_interaction", TripDisconnect: tripped);
            }

            // Content deduplication
            if (typePolicy.DedupeWindowSeconds > 0 && !isAttentionClear)
            {
                PruneDedupeUnsafe(sess, nowUtc, typePolicy.DedupeWindowSeconds);
                var fingerprint = ComputeFingerprint(type, sanitizedData);
                if (sess.ContentDedupe.TryGetValue(fingerprint, out var seenAt)
                    && (nowUtc - seenAt).TotalSeconds < typePolicy.DedupeWindowSeconds)
                {
                    IncrementSuppressedUnsafe(sess, type);
                    return new SpamDecision(false, "deduplicated");
                }
                sess.ContentDedupe[fingerprint] = nowUtc;
            }

            // Minimum interval throttling / coalescing
            if (typePolicy.MinIntervalSeconds > 0 && !isAttentionClear
                && sess.LastAcceptedByType.TryGetValue(type, out var lastAt)
                && (nowUtc - lastAt).TotalSeconds < typePolicy.MinIntervalSeconds)
            {
                IncrementSuppressedUnsafe(sess, type);
                var retry = Math.Max(1, (int)Math.Ceiling(typePolicy.MinIntervalSeconds - (nowUtc - lastAt).TotalSeconds));
                return new SpamDecision(false, "throttled", RetryAfterSeconds: retry);
            }

            // Per-type rate limit
            if (!sess.TypeBuckets.TryGetValue(type, out var typeBucket))
            {
                var rate = Math.Max(1, typePolicy.RateLimitPerMinute);
                typeBucket = new TokenBucketState(rate, Math.Min(rate, Math.Max(2, opts.SessionBurst)), nowUtc);
                sess.TypeBuckets[type] = typeBucket;
            }
            if (!typeBucket.TryConsume(nowUtc))
            {
                IncrementSuppressedUnsafe(sess, type);
                var tripped = RecordViolationAndCheckDisconnectUnsafe(sess, opts, nowUtc, isLatchRetry: false);
                if (tripped) PersistSessionPolicyUnsafe(workspaceId, sess);
                return new SpamDecision(false, "rate_limited", TripDisconnect: tripped, RetryAfterSeconds: 2);
            }

            // Per-session rate limit
            if (!sess.SessionBucket.TryConsume(nowUtc))
            {
                IncrementSuppressedUnsafe(sess, type);
                var tripped = RecordViolationAndCheckDisconnectUnsafe(sess, opts, nowUtc, isLatchRetry: false);
                if (tripped) PersistSessionPolicyUnsafe(workspaceId, sess);
                return new SpamDecision(false, "rate_limited", TripDisconnect: tripped, RetryAfterSeconds: 2);
            }

            sess.LastAcceptedByType[type] = nowUtc;

            // Latch arming (immediate or auto-latch after N unacknowledged emissions)
            var armedLatch = false;
            if (!isAttentionClear)
            {
                var latchThreshold = typePolicy.LatchUntilUserInteraction
                    ? 1
                    : typePolicy.AutoLatchAfterCount;

                if (latchThreshold > 0)
                {
                    var nextCount = sess.UnackedCounts.GetValueOrDefault(type, 0) + 1;
                    sess.UnackedCounts[type] = nextCount;
                    if (nextCount >= latchThreshold)
                    {
                        sess.LatchedTypes.Add(type);
                        armedLatch = true;
                        PersistSessionPolicyUnsafe(workspaceId, sess);
                    }
                }
            }

            return new SpamDecision(true, ArmedLatch: armedLatch);
        }
    }

    public bool NotifyUserInput(string workspaceId, string sessionId)
    {
        EnsureHydrated();
        var wsKey = NormalizeKey(workspaceId);
        if (!_workspaces.TryGetValue(wsKey, out var ws)) return false;
        if (!ws.Sessions.TryGetValue(sessionId.Trim(), out var sess)) return false;

        var spamOpts = _options.Value.Spam;
        lock (sess.Sync)
        {
            // Never reconnect a hard-disconnected session or unlock AckOnlyLatch types (e.g., workitem.propose modal) via terminal typing
            var unlockable = sess.LatchedTypes
                .Where(t => !spamOpts.ResolveForType(t).AckOnlyLatch)
                .ToList();
            var unlockableCounts = sess.UnackedCounts.Keys
                .Where(t => !spamOpts.ResolveForType(t).AckOnlyLatch)
                .ToList();

            var changed = unlockable.Count > 0 || unlockableCounts.Count > 0;
            foreach (var t in unlockable) sess.LatchedTypes.Remove(t);
            foreach (var t in unlockableCounts) sess.UnackedCounts.Remove(t);
            sess.LastTouchedUtc = DateTimeOffset.UtcNow;
            if (changed)
            {
                PersistSessionPolicyUnsafe(workspaceId, sess);
            }
            return changed;
        }
    }

    public SessionSignalGateStateDto Acknowledge(string workspaceId, string sessionId, string? signalType = null)
    {
        EnsureHydrated();
        var now = DateTimeOffset.UtcNow;
        var sess = GetOrCreateSession(workspaceId, sessionId, now);
        lock (sess.Sync)
        {
            if (!string.IsNullOrWhiteSpace(signalType))
            {
                var t = signalType.Trim().ToLowerInvariant();
                sess.LatchedTypes.Remove(t);
                sess.UnackedCounts.Remove(t);
                sess.CooldownUntilUtc.Remove(t);
                sess.SuppressedCounts.Remove(t);
            }
            else
            {
                sess.LatchedTypes.Clear();
                sess.UnackedCounts.Clear();
                sess.CooldownUntilUtc.Clear();
                sess.SuppressedCounts.Clear();
            }
            sess.LastTouchedUtc = now;
            PersistSessionPolicyUnsafe(workspaceId, sess);
            return ToDtoUnsafe(sess, 0);
        }
    }

    public SessionSignalGateStateDto UpdateSessionPolicy(
        string workspaceId,
        string sessionId,
        UpdateSessionSignalPolicyRequestDto req)
    {
        EnsureHydrated();
        var now = DateTimeOffset.UtcNow;
        var sess = GetOrCreateSession(workspaceId, sessionId, now);
        lock (sess.Sync)
        {
            if (req.Disconnected.HasValue)
            {
                sess.Disconnected = req.Disconnected.Value;
                sess.DisconnectReason = req.Disconnected.Value ? "killed_by_user" : null;
                if (!req.Disconnected.Value)
                {
                    sess.ViolationTimes.Clear();
                    sess.SessionBucket.Reset(now);
                }
            }
            if (req.MuteAll.HasValue)
            {
                sess.MuteAll = req.MuteAll.Value;
            }
            if (req.MutedTypes is not null)
            {
                sess.MutedTypes = new HashSet<string>(
                    req.MutedTypes
                        .Select(t => t.Trim().ToLowerInvariant())
                        .Where(SandboxSignalCatalog.KnownTypes.Contains),
                    StringComparer.OrdinalIgnoreCase);
            }
            sess.LastTouchedUtc = now;
            PersistSessionPolicyUnsafe(workspaceId, sess);
            return ToDtoUnsafe(sess, 0);
        }
    }

    public BridgeSignalGatesSyncDto BuildBridgeGateSync(string workspaceId, string sessionId)
    {
        EnsureHydrated();
        var now = DateTimeOffset.UtcNow;
        var wsKey = NormalizeKey(workspaceId);
        if (!_workspaces.TryGetValue(wsKey, out var ws) || !ws.Sessions.TryGetValue(sessionId.Trim(), out var sess))
        {
            return new BridgeSignalGatesSyncDto(false, null, new Dictionary<string, BridgeSignalGateHintDto>());
        }

        lock (sess.Sync)
        {
            var blocked = new Dictionary<string, BridgeSignalGateHintDto>(StringComparer.OrdinalIgnoreCase);
            if (sess.MuteAll)
            {
                foreach (var t in SandboxSignalCatalog.KnownTypes)
                {
                    blocked[t] = new BridgeSignalGateHintDto("muted_by_user");
                }
            }
            else
            {
                foreach (var t in sess.MutedTypes)
                {
                    blocked[t] = new BridgeSignalGateHintDto("muted_by_user");
                }
                foreach (var t in sess.LatchedTypes)
                {
                    blocked.TryAdd(t, new BridgeSignalGateHintDto("latched_until_user_interaction"));
                }
                foreach (var (t, until) in sess.CooldownUntilUtc)
                {
                    if (until > now)
                    {
                        var secs = Math.Max(1, (int)Math.Ceiling((until - now).TotalSeconds));
                        blocked.TryAdd(t, new BridgeSignalGateHintDto("cooldown", secs));
                    }
                }
            }

            return new BridgeSignalGatesSyncDto(sess.Disconnected, sess.DisconnectReason, blocked);
        }
    }

    public WorkspaceSignalStateDto GetWorkspaceState(string workspaceId, Func<string, int>? queueDepthLookup = null)
    {
        EnsureHydrated();
        var wsKey = NormalizeKey(workspaceId);
        var ws = GetWorkspace(wsKey);
        bool wsEnabled;
        lock (ws.Sync) wsEnabled = ws.Enabled;

        var list = new List<SessionSignalGateStateDto>();
        foreach (var sess in ws.Sessions.Values)
        {
            lock (sess.Sync)
            {
                list.Add(ToDtoUnsafe(sess, queueDepthLookup?.Invoke(sess.SessionId) ?? 0));
            }
        }
        return new WorkspaceSignalStateDto(wsKey, _globalEnabled, wsEnabled, list);
    }

    public SessionSignalGateStateDto GetSessionState(string workspaceId, string sessionId, int queueDepth = 0)
    {
        EnsureHydrated();
        var wsKey = NormalizeKey(workspaceId);
        if (!_workspaces.TryGetValue(wsKey, out var ws) || !ws.Sessions.TryGetValue(sessionId.Trim(), out var sess))
        {
            return new SessionSignalGateStateDto(
                sessionId.Trim(),
                false,
                null,
                queueDepth,
                false,
                [],
                [],
                new Dictionary<string, string>(),
                new Dictionary<string, int>());
        }

        lock (sess.Sync)
        {
            return ToDtoUnsafe(sess, queueDepth);
        }
    }

    public void ClearSession(string workspaceId, string sessionId)
    {
        EnsureHydrated();
        var wsKey = NormalizeKey(workspaceId);
        if (_workspaces.TryGetValue(wsKey, out var ws))
        {
            ws.Sessions.TryRemove(sessionId.Trim(), out _);
        }
        _policyRepo?.DeleteSessionPolicy(wsKey, sessionId);
    }

    public void ClearWorkspace(string workspaceId)
    {
        EnsureHydrated();
        var wsKey = NormalizeKey(workspaceId);
        if (_workspaces.TryGetValue(wsKey, out var ws))
        {
            ws.Sessions.Clear();
        }
        _policyRepo?.DeleteWorkspacePolicies(wsKey);
    }

    private WorkspaceSpamState GetWorkspace(string workspaceId) =>
        _workspaces.GetOrAdd(NormalizeKey(workspaceId), _ => new WorkspaceSpamState());

    private SessionSpamState GetOrCreateSession(string workspaceId, string sessionId, DateTimeOffset nowUtc)
    {
        var ws = GetWorkspace(workspaceId);
        var sid = sessionId.Trim();
        var maxSessions = Math.Max(8, _options.Value.MaxTrackedSessionsPerWorkspace);

        if (!ws.Sessions.ContainsKey(sid) && ws.Sessions.Count >= maxSessions)
        {
            EvictOldestSession(ws);
        }

        return ws.Sessions.GetOrAdd(sid, id => new SessionSpamState
        {
            SessionId = id,
            SessionBucket = new TokenBucketState(_options.Value.Spam.SessionRateLimitPerMinute, _options.Value.Spam.SessionBurst, nowUtc),
            LastTouchedUtc = nowUtc
        });
    }

    private static void EvictOldestSession(WorkspaceSpamState ws)
    {
        string? oldestId = null;
        var oldestTime = DateTimeOffset.MaxValue;
        foreach (var (id, sess) in ws.Sessions)
        {
            lock (sess.Sync)
            {
                if (!sess.Disconnected && sess.LastTouchedUtc < oldestTime)
                {
                    oldestTime = sess.LastTouchedUtc;
                    oldestId = id;
                }
            }
        }
        if (oldestId is not null)
        {
            ws.Sessions.TryRemove(oldestId, out _);
        }
    }

    private static bool RecordViolationAndCheckDisconnectUnsafe(
        SessionSpamState sess,
        SignalSpamOptions opts,
        DateTimeOffset nowUtc,
        bool isLatchRetry)
    {
        var windowSec = Math.Max(5, opts.ViolationWindowSeconds);
        var cutoff = nowUtc.AddSeconds(-windowSec);
        while (sess.ViolationTimes.Count > 0 && sess.ViolationTimes.Peek() < cutoff)
        {
            sess.ViolationTimes.Dequeue();
        }

        // Only count rapid hammering retries when latched or explicit rate-limit hits
        sess.ViolationTimes.Enqueue(nowUtc);
        var limit = Math.Max(2, isLatchRetry ? opts.ViolationsBeforeDisconnect * 2 : opts.ViolationsBeforeDisconnect);
        if (sess.ViolationTimes.Count >= limit)
        {
            sess.Disconnected = true;
            sess.DisconnectReason = "rate_limit_flood_disconnected";
            return true;
        }
        return false;
    }

    private static void IncrementSuppressedUnsafe(SessionSpamState sess, string type)
    {
        sess.SuppressedCounts[type] = sess.SuppressedCounts.GetValueOrDefault(type, 0) + 1;
    }

    private static void PruneDedupeUnsafe(SessionSpamState sess, DateTimeOffset nowUtc, int windowSec)
    {
        if (sess.ContentDedupe.Count <= 64) return;
        var cutoff = nowUtc.AddSeconds(-windowSec);
        var stale = sess.ContentDedupe.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList();
        foreach (var k in stale) sess.ContentDedupe.Remove(k);
    }

    private static string ComputeFingerprint(string type, JsonObject data)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{type}:{data.ToJsonString()}"));
        return Convert.ToHexString(bytes);
    }

    private static SessionSignalGateStateDto ToDtoUnsafe(SessionSpamState sess, int queueDepth)
    {
        var now = DateTimeOffset.UtcNow;
        var activeCooldowns = sess.CooldownUntilUtc
            .Where(kv => kv.Value > now)
            .ToDictionary(kv => kv.Key, kv => kv.Value.ToString("O"), StringComparer.OrdinalIgnoreCase);

        return new SessionSignalGateStateDto(
            SessionId: sess.SessionId,
            Disconnected: sess.Disconnected,
            DisconnectReason: sess.DisconnectReason,
            QueueDepth: queueDepth,
            MuteAll: sess.MuteAll,
            MutedTypes: sess.MutedTypes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            LatchedTypes: sess.LatchedTypes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            Cooldowns: activeCooldowns,
            SuppressedCounts: new Dictionary<string, int>(sess.SuppressedCounts, StringComparer.OrdinalIgnoreCase));
    }

    private static string NormalizeKey(string workspaceId) => workspaceId.Trim().ToLowerInvariant();
}
