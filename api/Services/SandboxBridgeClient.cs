using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Luna.NetCore.Results;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Operations.Shared;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Services;

public sealed class SandboxBridgeClient(
    ISandboxRevisionRepository revisions,
    ISandboxRuntimeStateStore runtimeState,
    IDockerClientRepository docker,
    ITerminalBridgeRepository bridge) : ISandboxBridgeClient
{
    private static readonly TimeSpan HealthProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HealthCacheTtl = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions CamelJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private sealed record CachedHealthEntry(int TerminalPort, BridgeHealthProbe Probe, DateTimeOffset ExpiresAtUtc);

    private readonly ConcurrentDictionary<string, CachedHealthEntry> _healthCache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<string?> GetOrRecoverAdminTokenAsync(string workspaceId, CancellationToken ct = default)
    {
        var wsId = Normalize(workspaceId);
        var token = runtimeState.GetBridgeAdminToken(wsId);
        if (!string.IsNullOrWhiteSpace(token)) return token;
        return await TryRecoverAdminTokenFromDockerAsync(wsId, ct);
    }

    public async Task<string?> TryRecoverAdminTokenFromDockerAsync(string workspaceId, CancellationToken ct = default)
    {
        var wsId = Normalize(workspaceId);
        try
        {
            var containerName = SandboxHelpers.GetContainerName(wsId);
            var inspect = await docker.RunAsync(
                ["inspect", "-f", "{{range .Config.Env}}{{println .}}{{end}}", containerName],
                null,
                ct);
            if (inspect.ExitCode != 0 || string.IsNullOrWhiteSpace(inspect.Output)) return null;

            const string prefix = "LUNA_BRIDGE_ADMIN_TOKEN=";
            foreach (var rawLine in inspect.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    var token = line[prefix.Length..].Trim();
                    if (!string.IsNullOrEmpty(token))
                    {
                        runtimeState.SetBridgeAdminToken(wsId, token);
                        return token;
                    }
                }
            }
        }
        catch
        {
            // Best effort
        }
        return null;
    }

    public async Task<BridgeHttpResponse> SendJsonWithTokenRecoveryAsync(
        string workspaceId,
        int terminalPort,
        HttpMethod method,
        string pathAndQuery,
        string? jsonBody = null,
        CancellationToken ct = default)
    {
        var wsId = Normalize(workspaceId);
        var token = await GetOrRecoverAdminTokenAsync(wsId, ct);
        var res = await bridge.SendJsonAsync(terminalPort, method, pathAndQuery, jsonBody, ct, token);
        if (res.StatusCode == HttpStatusCode.Forbidden)
        {
            var recovered = await TryRecoverAdminTokenFromDockerAsync(wsId, ct);
            if (!string.IsNullOrWhiteSpace(recovered) && !string.Equals(recovered, token, StringComparison.Ordinal))
            {
                res = await bridge.SendJsonAsync(terminalPort, method, pathAndQuery, jsonBody, ct, recovered);
            }
        }
        return res;
    }

    public async Task<BridgeHealthProbe?> ProbeHealthAsync(
        string workspaceId,
        int terminalPort,
        bool bypassCache = false,
        CancellationToken ct = default)
    {
        if (terminalPort <= 0) return null;

        var wsId = Normalize(workspaceId);
        var now = DateTimeOffset.UtcNow;

        if (!bypassCache
            && _healthCache.TryGetValue(wsId, out var cached)
            && cached.TerminalPort == terminalPort
            && cached.ExpiresAtUtc > now)
        {
            return cached.Probe;
        }

        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(HealthProbeTimeout);

            var res = await bridge.SendJsonAsync(terminalPort, HttpMethod.Get, "/health", null, probeCts.Token, adminToken: null);
            if (!res.IsSuccessStatusCode || string.IsNullOrWhiteSpace(res.Body))
            {
                return null;
            }

            var probe = JsonSerializer.Deserialize<BridgeHealthProbe>(res.Body, CamelJson);
            if (probe is null) return null;

            if (probe.Ok)
            {
                _healthCache[wsId] = new CachedHealthEntry(terminalPort, probe, now.Add(HealthCacheTtl));
            }
            else
            {
                _healthCache.TryRemove(wsId, out _);
            }
            return probe;
        }
        catch
        {
            // Container may be stopped, booting, or unreachable — never cache unreachable probes
            return null;
        }
    }

    public async Task<BridgeCapabilityCheckResult> CheckCapabilityAsync(
        string workspaceId,
        BridgeCapability capability,
        CancellationToken ct = default)
    {
        var wsId = Normalize(workspaceId);
        var rev = await revisions.GetAsync(wsId, ct);
        if (rev is null || rev.TerminalPort <= 0)
        {
            return new BridgeCapabilityCheckResult(
                IsSupported: false,
                IsOffline: true,
                UpgradeRequired: false,
                TerminalPort: null,
                Revision: rev,
                Health: null);
        }

        var health = await ProbeHealthAsync(wsId, rev.TerminalPort, bypassCache: false, ct);
        if (health is null || !health.Ok)
        {
            return new BridgeCapabilityCheckResult(
                IsSupported: false,
                IsOffline: true,
                UpgradeRequired: false,
                TerminalPort: rev.TerminalPort,
                Revision: rev,
                Health: health);
        }

        var supported = IsCapabilitySupported(health, capability);
        return new BridgeCapabilityCheckResult(
            IsSupported: supported,
            IsOffline: false,
            UpgradeRequired: !supported,
            TerminalPort: rev.TerminalPort,
            Revision: rev,
            Health: health);
    }

    public async Task<RawJsonPayload> ToRawJsonOrLegacyUpgradeAsync(
        string workspaceId,
        int terminalPort,
        BridgeCapability capability,
        BridgeHttpResponse response,
        CancellationToken ct = default)
    {
        if (response.StatusCode == HttpStatusCode.NotFound && !HasStructuredErrorCode(response.Body))
        {
            var freshHealth = await ProbeHealthAsync(workspaceId, terminalPort, bypassCache: true, ct);
            if (freshHealth is not null && freshHealth.Ok && !IsCapabilitySupported(freshHealth, capability))
            {
                return CreateUpgradeRequiredPayload(workspaceId, capability);
            }
        }

        return new RawJsonPayload((int)response.StatusCode, response.Body);
    }

    public void InvalidateHealthCache(string workspaceId)
    {
        var wsId = Normalize(workspaceId);
        _healthCache.TryRemove(wsId, out _);
    }

    public static RawJsonPayload CreateUpgradeRequiredPayload(string workspaceId, BridgeCapability capability)
    {
        var wsId = Normalize(workspaceId);
        var requiredCapability = capability switch
        {
            BridgeCapability.Fs => "fs",
            BridgeCapability.Worktrees => "worktrees",
            BridgeCapability.GitOps => "git-ops",
            _ => "unknown"
        };
        var msg = capability == BridgeCapability.GitOps
            ? "Running sandbox container does not support Git operations & live credentials. Rebuild the sandbox container to upgrade."
            : "Running sandbox container does not support the Filesystem & Worktree Bridge. Rebuild the sandbox container to upgrade.";
        var payload = new
        {
            code = "bridge_upgrade_required",
            error = msg,
            message = msg,
            workspaceId = wsId,
            requiredCapability
        };
        return new RawJsonPayload((int)HttpStatusCode.FailedDependency, JsonSerializer.Serialize(payload, CamelJson));
    }

    public static RawJsonPayload CreateOfflinePayload(string workspaceId)
    {
        var wsId = Normalize(workspaceId);
        var msg = $"Sandbox container for workspace \"{wsId}\" is not running. Start the sandbox first.";
        var payload = new
        {
            code = "sandbox_offline",
            error = msg,
            message = msg,
            workspaceId = wsId
        };
        return new RawJsonPayload((int)HttpStatusCode.ServiceUnavailable, JsonSerializer.Serialize(payload, CamelJson));
    }

    public static bool IsCapabilitySupported(BridgeHealthProbe health, BridgeCapability capability) => capability switch
    {
        BridgeCapability.Fs => health.FsSupported,
        BridgeCapability.Worktrees => health.WorktreesSupported,
        BridgeCapability.GitOps => health.GitOpsSupported,
        _ => false
    };

    private static bool HasStructuredErrorCode(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        try
        {
            if (JsonNode.Parse(body) is JsonObject obj)
            {
                var codeNode = obj["code"];
                return codeNode is not null && !string.IsNullOrWhiteSpace(codeNode.GetValue<string>());
            }
        }
        catch
        {
            // Not JSON or malformed
        }
        return false;
    }

    private static string Normalize(string workspaceId) => (workspaceId ?? string.Empty).Trim().ToLowerInvariant();
}
