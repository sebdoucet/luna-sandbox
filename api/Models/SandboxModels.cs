using System.Net;

namespace LunaSandboxApi.Models;

public sealed class SandboxHostOptions
{
    public const string SectionName = "Sandbox";

    public string DatabasePath { get; set; } = "data/sandbox.db";
    public string? DataProtectionKeysPath { get; set; }
    public string? SshKeygenExecutable { get; set; }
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

public static class SandboxWorktreeMountModes
{
    public const string Volume = "volume";
    public const string HostPath = "host-path";
}

public static class SandboxWorktreeStatuses
{
    public const string Ready = "ready";
    public const string Dirty = "dirty";
    public const string Conflict = "conflict";
    public const string Offline = "offline";
    public const string Broken = "broken";
}

public static class SandboxSshModes
{
    public const string None = "none";
    public const string ContainerKey = "container-key";
    // Reserved for future SSH proxy support:
    // public const string SshProxy = "ssh-proxy";
}

public static class SandboxSshHostKeyPolicies
{
    public const string AcceptNew = "accept-new";
    public const string Yes = "yes";
}

public sealed record SandboxGitConfig(
    string? UserName = null,
    string? UserEmail = null,
    string SshMode = SandboxSshModes.ContainerKey,
    string StrictHostKeyChecking = SandboxSshHostKeyPolicies.AcceptNew
);

public sealed record SandboxSshKeyRecord(
    string WorkspaceId,
    string SshMode,
    string Algorithm,
    string Fingerprint,
    string PublicKey,
    string ProtectedPrivateKey,
    string StrictHostKeyChecking,
    string CreatedAtUtc,
    string UpdatedAtUtc
);

public sealed record SandboxWorktreesConfig(
    string DefaultWorktree = "main",
    string WorktreesMountMode = SandboxWorktreeMountModes.Volume,
    string? HostWorktreesPath = null,
    string? BootstrapCommand = null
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
    Dictionary<string, string>? ExtraEnv = null,
    SandboxWorktreesConfig? Worktrees = null,
    IReadOnlyList<string>? RootFolders = null,
    SandboxGitConfig? Git = null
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
    DateTime UpdatedAtUtc,
    bool FsSupported = false,
    bool WorktreesSupported = false,
    string? BridgeVersion = null,
    bool BridgeUpgradeRequired = false,
    string? WorktreesDir = null,
    bool GitOpsSupported = false
);

public sealed record BridgeHealthProbe(
    bool Ok,
    string? Facet = null,
    string? DefaultCli = null,
    string? WorkspaceDir = null,
    bool PtySpawnAvailable = false,
    int ActiveSessions = 0,
    bool SignalsSupported = false,
    long SignalSeq = 0,
    bool AdminAuthEnabled = false,
    bool FsSupported = false,
    bool WorktreesSupported = false,
    string? WorktreesDir = null,
    string? BridgeVersion = null,
    bool GitOpsSupported = false
);

public sealed record WorktreeRepoStateRecord(
    string RepoPath,
    string Name,
    string Branch,
    string BaseBranch,
    bool IsGitRepo,
    bool HasRemote,
    bool IsDirty,
    int ChangedFilesCount,
    int AheadCount,
    int BehindCount,
    string? Error = null
);

public sealed record PersistedWorktreeRecord(
    string WorkspaceId,
    string WorktreeId,
    string Name,
    string Kind,
    string Branch,
    string BaseBranch,
    string ContainerPath,
    string? WorkitemId,
    string Status,
    int ModifiedReposCount,
    int ChangedFilesCount,
    IReadOnlyList<WorktreeRepoStateRecord> Repos,
    string CreatedAt,
    string UpdatedAt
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
    string CreatedAt,
    string? WorktreeId = null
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
    string? OutputHistory = null,
    string? WorktreeId = null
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
