namespace LunaSandboxApi.Dtos;

public sealed record SandboxFeaturesDto(
    bool Git = true,
    bool Node = true,
    bool Dotnet = false,
    bool Python = false
);

public sealed record SandboxProxyConfigDto(
    bool Enabled = false,
    string? HttpProxy = null,
    string? HttpsProxy = null,
    string? NoProxy = "localhost,127.0.0.1"
);

public sealed record SandboxWorktreesConfigDto(
    string DefaultWorktree = "main",
    string WorktreesMountMode = "volume",
    string? HostWorktreesPath = null,
    string? BootstrapCommand = null
);

public sealed record SandboxGitConfigDto(
    string? UserName = null,
    string? UserEmail = null,
    string SshMode = "container-key",
    string StrictHostKeyChecking = "accept-new"
);

public sealed record SandboxRuntimeConfigDto(
    string WorkspaceId,
    string WorkspaceName,
    string LocalPath,
    int ConfigVersion,
    string AiFacet,
    string? CliInstallCommand,
    SandboxFeaturesDto? Features,
    SandboxProxyConfigDto? Proxy,
    int TerminalPort,
    Dictionary<string, string>? ExtraEnv = null,
    SandboxWorktreesConfigDto? Worktrees = null,
    IReadOnlyList<string>? RootFolders = null,
    SandboxGitConfigDto? Git = null
);

public sealed record SandboxRuntimeStatusDto(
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

public sealed record AiFacetDescriptorDto(
    string Id,
    string Label,
    string DefaultCli,
    string Description
);

public sealed record DockerDiagnosticsDto(
    bool DockerInstalled,
    bool DaemonReachable,
    string? Version,
    string? Message,
    string? Hint
);

public sealed record ContainerLogsDto(
    string Logs
);

public sealed record SessionContextMetadataDto(
    string WorkitemId,
    string? WorkitemTitle = null,
    string? StepId = null,
    string? StepTitle = null,
    string? StageId = null,
    string? StageName = null
);

public sealed record SessionGroupDto(
    string Id,
    string Folder,
    string WorkitemId,
    string Title,
    string Status,
    string CreatedAt,
    string? WorktreeId = null
);

public sealed record CreateSessionGroupRequestDto(
    string WorkitemId,
    string Title,
    string? Id = null,
    string? WorktreeId = null
);

public sealed record UpdateSessionGroupRequestDto(
    string? Title = null,
    string? Status = null
);

public sealed record UpdateSessionMetadataRequestDto(
    string? Folder = null,
    string? UmbrellaId = null,
    SessionContextMetadataDto? Context = null
);

public sealed record SessionGroupingMetadataDto(
    string Folder,
    string? UmbrellaId,
    SessionContextMetadataDto? Context
);

public sealed record CreateTerminalSessionRequestDto(
    string? Name,
    string? Command,
    string? Cwd,
    int? Cols = null,
    int? Rows = null,
    string? Folder = null,
    string? UmbrellaId = null,
    SessionContextMetadataDto? Context = null,
    string? Id = null,
    string? WorktreeId = null
);

public sealed record RestartTerminalSessionRequestDto(
    string? Command = null,
    int? Cols = null,
    int? Rows = null
);

public sealed record TerminalInputRequestDto(
    string Data,
    bool UserInitiated = false
);

public sealed record TerminalResizeRequestDto(
    int Cols,
    int Rows
);

public sealed record RenameTerminalSessionRequestDto(
    string Name
);

// ─────────────────────────────────────────────────────────────────────────────
// Filesystem, Worktree & Multi-Repo Proxy DTOs (WT-004)
// ─────────────────────────────────────────────────────────────────────────────

public sealed record WriteSandboxFileRequestDto(
    string? Content
);

public sealed record ScanSandboxFilesRequestDto(
    IReadOnlyList<string>? GlobPatterns = null,
    IReadOnlyList<string>? CheckPaths = null,
    bool IncludeContent = true,
    long MaxFileSizeBytes = 256 * 1024
);

public sealed record CreateWorktreeRequestDto(
    string Id,
    string? Name = null,
    string? Kind = "standalone",
    string? Branch = null,
    string? BaseBranch = "main",
    string? WorkitemId = null,
    IReadOnlyList<string>? RootFolders = null,
    IReadOnlyList<string>? RepoPaths = null,
    bool Idempotent = true,
    bool ReuseExistingBranch = false
);

public sealed record MergeWorktreeRequestDto(
    IReadOnlyList<string>? RepoPaths = null,
    string? Strategy = "merge"
);

public sealed record InitReposRequestDto(
    IReadOnlyList<string>? RepoPaths = null,
    string DefaultBranch = "main",
    bool CreateInitialCommit = true,
    string? GitUserName = null,
    string? GitUserEmail = null
);

public sealed record BindRepoRemoteRequestDto(
    string RepoPath,
    string OriginUrl,
    string? UpstreamUrl = null,
    bool Force = false
);

public sealed record SandboxWorktreeRepoStateDto(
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

public sealed record SandboxWorktreeDto(
    string Id,
    string Name,
    string Kind,
    string Path,
    string Branch,
    string BaseBranch,
    string? WorkitemId,
    string Status,
    int ModifiedReposCount,
    int ChangedFilesCount,
    string CreatedAt,
    IReadOnlyList<SandboxWorktreeRepoStateDto> Repos
);

// ─────────────────────────────────────────────────────────────────────────────
// Git Credentials & Worktree Git Operations DTOs (GIT-003)
// ─────────────────────────────────────────────────────────────────────────────

public sealed record SandboxGitCredentialsDto(
    string WorkspaceId,
    bool Configured,
    string SshMode,
    string StrictHostKeyChecking,
    string? UserName = null,
    string? UserEmail = null,
    string? Algorithm = null,
    string? Fingerprint = null,
    string? PublicKey = null,
    string? UpdatedAtUtc = null,
    bool SyncedToRunningContainer = false,
    string? SyncWarning = null
);

public sealed record UpdateSandboxGitIdentityRequestDto(
    string? UserName = null,
    string? UserEmail = null,
    string? SshMode = null,
    string? StrictHostKeyChecking = null
);

public sealed record GenerateSandboxSshKeyRequestDto(
    string? StrictHostKeyChecking = null,
    string? Comment = null
);

public sealed record ImportSandboxSshKeyRequestDto(
    string PrivateKeyPem,
    string? StrictHostKeyChecking = null
);

public sealed record TestSandboxSshRequestDto(
    string Host = "github.com",
    int Port = 22
);

public sealed record SandboxGitStageRequestDto(
    string RepoPath,
    IReadOnlyList<string>? Paths = null,
    bool All = false
);

public sealed record SandboxGitCommitRequestDto(
    string RepoPath,
    string Message,
    bool Amend = false
);

public sealed record SandboxGitFetchRequestDto(
    string RepoPath,
    string Remote = "origin",
    bool Prune = true
);

public sealed record SandboxGitRebaseRequestDto(
    string RepoPath,
    string TargetRef,
    bool FetchFirst = false
);

public sealed record SandboxGitPushRequestDto(
    string RepoPath,
    string Remote = "origin",
    string? Branch = null,
    bool SetUpstream = true,
    bool ForceWithLease = false
);
