using Luna.NetCore.Results;
using LunaSandboxApi.Models;

namespace LunaSandboxApi.Services;

public enum BridgeCapability
{
    Fs,
    Worktrees,
    GitOps
}

public sealed record BridgeCapabilityCheckResult(
    bool IsSupported,
    bool IsOffline,
    bool UpgradeRequired,
    int? TerminalPort,
    SandboxRevisionRecord? Revision,
    BridgeHealthProbe? Health
);

public interface ISandboxBridgeClient
{
    Task<string?> GetOrRecoverAdminTokenAsync(string workspaceId, CancellationToken ct = default);

    Task<string?> TryRecoverAdminTokenFromDockerAsync(string workspaceId, CancellationToken ct = default);

    Task<BridgeHttpResponse> SendJsonWithTokenRecoveryAsync(
        string workspaceId,
        int terminalPort,
        HttpMethod method,
        string pathAndQuery,
        string? jsonBody = null,
        CancellationToken ct = default);

    Task<BridgeHealthProbe?> ProbeHealthAsync(
        string workspaceId,
        int terminalPort,
        bool bypassCache = false,
        CancellationToken ct = default);

    Task<BridgeCapabilityCheckResult> CheckCapabilityAsync(
        string workspaceId,
        BridgeCapability capability,
        CancellationToken ct = default);

    Task<RawJsonPayload> ToRawJsonOrLegacyUpgradeAsync(
        string workspaceId,
        int terminalPort,
        BridgeCapability capability,
        BridgeHttpResponse response,
        CancellationToken ct = default);

    void InvalidateHealthCache(string workspaceId);
}
