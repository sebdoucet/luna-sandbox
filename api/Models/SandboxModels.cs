using System.Net;

namespace LunaSandboxApi.Models;

public sealed class SandboxHostOptions
{
    public const string SectionName = "Sandbox";

    public string DatabasePath { get; set; } = "data/sandbox.db";

    public string DockerContextRoot { get; set; } = "..";
    public int BasePort { get; set; } = 7681;
}

public sealed record SandboxFeatures(
    bool Git = true,
    bool Node = true,
    bool Dotnet = false,
    bool Python = false
);

public sealed record SandboxProxyConfig(
    bool Enabled = false,
    string? HttpProxy = null,
    string? HttpsProxy = null,
    string? NoProxy = "localhost,127.0.0.1"
);

public sealed record SandboxRuntimeConfig(
    string WorkspaceId,
    string WorkspaceName,
    string LocalPath,
    int ConfigVersion,
    string AiFacet,
    string? CliInstallCommand,
    SandboxFeatures Features,
    SandboxProxyConfig Proxy,
    int TerminalPort,
    Dictionary<string, string>? ExtraEnv = null
);

public sealed record SandboxRevisionRecord(
    string WorkspaceId,
    string WorkspaceName,
    int? AppliedConfigVersion,
    string AiFacet,
    int TerminalPort,
    string ContainerName,
    string ImageTag,
    DateTime? LastBuiltAtUtc,
    DateTime? LastStartedAtUtc,
    SandboxRuntimeConfig? LastAppliedConfig = null,
    string? BridgeAdminToken = null,
    string? LastLog = null
);

public sealed record SandboxRuntimeStatus(
    string WorkspaceId,
    string Status,
    string ContainerName,
    string ImageTag,
    int? AppliedConfigVersion,
    int? RunningConfigVersion,
    int? TerminalPort,
    string? AiFacet,
    string? LastLog,
    DateTime? LastBuiltAtUtc,
    DateTime? LastStartedAtUtc,
    DateTime UpdatedAtUtc
);

public sealed record AiFacetDescriptor(
    string Id,
    string Label,
    string DefaultCli,
    string Description
);

public sealed record DockerDiagnostics(
    bool DockerInstalled,
    bool DaemonReachable,
    string? Version,
    string? Message,
    string? Hint
);

public sealed record SessionContextMetadata(
    string WorkitemId,
    string? WorkitemTitle = null,
    string? StepId = null,
    string? StepTitle = null,
    string? StageId = null,
    string? StageName = null
);

public sealed record SessionGroupRecord(
    string Id,
    string WorkspaceId,
    string Folder,
    string WorkitemId,
    string Title,
    string Status,
    string CreatedAt
);

public sealed record SessionGroupingMetadata(
    string Folder,
    string? UmbrellaId,
    SessionContextMetadata? Context
);

public sealed record PersistedSessionRecord(
    string WorkspaceId,
    string SessionId,
    string Name,
    string Command,
    string Cwd,
    int Cols,
    int Rows,
    string Folder,
    string? UmbrellaId,
    SessionContextMetadata? Context,
    string Status,
    string ActivityState,
    int? ExitCode,
    string CreatedAt,
    string LastActivityAt,
    string? OutputHistory = null
);

public sealed record PersistedSignalSetting(
    string ScopeKey,
    bool Enabled,
    string? Reason,
    string UpdatedAtUtc
);

public sealed record PersistedSessionSignalPolicy(
    string WorkspaceId,
    string SessionId,
    bool Disconnected,
    string? DisconnectReason,
    bool MuteAll,
    IReadOnlyList<string> MutedTypes,
    IReadOnlyList<string> LatchedTypes,
    IReadOnlyDictionary<string, int> SuppressedCounts,
    string UpdatedAtUtc
);

public readonly record struct DockerCommandResult(int ExitCode, string Output);

public readonly record struct BridgeHttpResponse(HttpStatusCode StatusCode, string Body)
{
    public bool IsSuccessStatusCode => (int)StatusCode is >= 200 and <= 299;
}
