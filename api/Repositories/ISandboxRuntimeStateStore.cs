using System.Collections.Concurrent;

namespace LunaSandboxApi.Repositories;

public interface ISandboxRuntimeStateStore
{
    string? GetTransientState(string workspaceId);
    void SetTransientState(string workspaceId, string state);
    void ClearTransientState(string workspaceId);

    string? GetLastLog(string workspaceId);
    void SetLastLog(string workspaceId, string log);
    void RemoveLastLog(string workspaceId);

    string? GetBridgeAdminToken(string workspaceId);
    void SetBridgeAdminToken(string workspaceId, string token);
    void RemoveBridgeAdminToken(string workspaceId);
}

/// <summary>
/// Persists durable runtime state (<c>bridge_admin_token</c>, <c>last_log</c>) in SQLite
/// via <see cref="ISandboxRevisionRepository"/> while keeping strictly in-flight pipeline
/// phase labels (<c>"building"</c>, <c>"starting"</c>, <c>"stopping"</c>) transient.
/// </summary>
public sealed class SqliteSandboxRuntimeStateStore(ISandboxRevisionRepository revisions) : ISandboxRuntimeStateStore
{
    private readonly ConcurrentDictionary<string, string> _transientStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _lastLogCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _tokenCache = new(StringComparer.OrdinalIgnoreCase);

    public string? GetTransientState(string workspaceId) =>
        _transientStates.GetValueOrDefault(Normalize(workspaceId));

    public void SetTransientState(string workspaceId, string state) =>
        _transientStates[Normalize(workspaceId)] = state;

    public void ClearTransientState(string workspaceId) =>
        _transientStates.TryRemove(Normalize(workspaceId), out _);

    public string? GetLastLog(string workspaceId)
    {
        var key = Normalize(workspaceId);
        if (_lastLogCache.TryGetValue(key, out var cached)) return cached;

        var rev = revisions.GetAsync(key).GetAwaiter().GetResult();
        if (!string.IsNullOrEmpty(rev?.LastLog))
        {
            _lastLogCache[key] = rev.LastLog;
            return rev.LastLog;
        }
        return null;
    }

    public void SetLastLog(string workspaceId, string log)
    {
        var key = Normalize(workspaceId);
        _lastLogCache[key] = log;
        revisions.UpdateLastLogAsync(key, log).GetAwaiter().GetResult();
    }

    public void RemoveLastLog(string workspaceId)
    {
        var key = Normalize(workspaceId);
        _lastLogCache.TryRemove(key, out _);
        revisions.UpdateLastLogAsync(key, null).GetAwaiter().GetResult();
    }

    public string? GetBridgeAdminToken(string workspaceId)
    {
        var key = Normalize(workspaceId);
        if (_tokenCache.TryGetValue(key, out var cached)) return cached;

        var rev = revisions.GetAsync(key).GetAwaiter().GetResult();
        if (!string.IsNullOrWhiteSpace(rev?.BridgeAdminToken))
        {
            _tokenCache[key] = rev.BridgeAdminToken;
            return rev.BridgeAdminToken;
        }
        return null;
    }

    public void SetBridgeAdminToken(string workspaceId, string token)
    {
        var key = Normalize(workspaceId);
        _tokenCache[key] = token;
        revisions.UpdateBridgeAdminTokenAsync(key, token).GetAwaiter().GetResult();
    }

    public void RemoveBridgeAdminToken(string workspaceId)
    {
        var key = Normalize(workspaceId);
        _tokenCache.TryRemove(key, out _);
        revisions.UpdateBridgeAdminTokenAsync(key, null).GetAwaiter().GetResult();
    }

    private static string Normalize(string workspaceId) => (workspaceId ?? string.Empty).Trim().ToLowerInvariant();
}

public sealed class InMemorySandboxRuntimeStateStore : ISandboxRuntimeStateStore
{
    private readonly ConcurrentDictionary<string, string> _transientStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _lastLogs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _bridgeAdminTokens = new(StringComparer.OrdinalIgnoreCase);

    public string? GetTransientState(string workspaceId) =>
        _transientStates.GetValueOrDefault(workspaceId);

    public void SetTransientState(string workspaceId, string state) =>
        _transientStates[workspaceId] = state;

    public void ClearTransientState(string workspaceId) =>
        _transientStates.TryRemove(workspaceId, out _);

    public string? GetLastLog(string workspaceId) =>
        _lastLogs.GetValueOrDefault(workspaceId);

    public void SetLastLog(string workspaceId, string log) =>
        _lastLogs[workspaceId] = log;

    public void RemoveLastLog(string workspaceId) =>
        _lastLogs.TryRemove(workspaceId, out _);

    public string? GetBridgeAdminToken(string workspaceId) =>
        _bridgeAdminTokens.GetValueOrDefault(workspaceId);

    public void SetBridgeAdminToken(string workspaceId, string token) =>
        _bridgeAdminTokens[workspaceId] = token;

    public void RemoveBridgeAdminToken(string workspaceId) =>
        _bridgeAdminTokens.TryRemove(workspaceId, out _);
}
