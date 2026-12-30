using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LunaTerminalBridge;

public sealed record SessionContextDto(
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

public sealed record SessionDto(
    string Id,
    string Name,
    string Command,
    string Cwd,
    int Cols,
    int Rows,
    string Folder,
    string? UmbrellaId,
    SessionContextDto? Context,
    string Status,
    string ActivityState,
    int? ExitCode,
    string CreatedAt,
    string LastActivityAt,
    string? WorktreeId = null
);

public sealed record SessionHistoryDto(
    string Id,
    string Status,
    string ActivityState,
    int? ExitCode,
    string LastActivityAt,
    string History
);

public sealed record BridgeHealthDto(
    bool Ok,
    string Facet,
    string DefaultCli,
    string WorkspaceDir,
    bool PtySpawnAvailable,
    int ActiveSessions,
    bool SignalsSupported,
    long SignalSeq,
    bool AdminAuthEnabled,
    bool FsSupported = true,
    bool WorktreesSupported = true,
    string? WorktreesDir = null,
    string BridgeVersion = "2.1.0",
    bool GitOpsSupported = true
);

public sealed record CreateSessionGroupRequest(
    string? WorkitemId = null,
    string? Title = null,
    string? Id = null,
    string? WorktreeId = null
);

public sealed record UpdateSessionGroupRequest(
    string? Title = null,
    string? Status = null
);

public sealed record CreateSessionRequest(
    string? Id = null,
    string? Name = null,
    string? Command = null,
    string? Cwd = null,
    int? Cols = null,
    int? Rows = null,
    string? Folder = null,
    string? UmbrellaId = null,
    SessionContextDto? Context = null,
    string? WorktreeId = null
);

public sealed record SessionInputRequest(
    string? Data = null
);

public sealed record SessionResizeRequest(
    int? Cols = null,
    int? Rows = null
);

public sealed record RenameSessionRequest(
    string? Name = null
);

public sealed record SignalGateHintDto(
    string Reason,
    int? RetryAfterSeconds = null
);

public sealed record UpdateSignalGatesRequest(
    bool? Disconnected = null,
    string? DisconnectReason = null,
    Dictionary<string, SignalGateHintDto>? BlockedTypes = null
);

public sealed record EmitSignalRequest(
    string? Type = null,
    JsonElement? Data = null
);

public sealed record SignalAcceptedResponse(
    bool Ok,
    string SignalId,
    long Seq,
    string Type
);

public sealed record SignalFrameDto(
    string SignalId,
    long Seq,
    string Type,
    string SessionId,
    string SessionName,
    string Command,
    string Folder,
    string? UmbrellaId,
    SessionContextDto? Context,
    JsonElement Data,
    string EmittedAt
);

public sealed record SignalGateInfoDto(
    bool Blocked,
    string? Reason = null,
    int? RetryAfterSeconds = null
);

public sealed record SignalCatalogEntryDto(
    string Type,
    string Description,
    IReadOnlyDictionary<string, string> Fields,
    SignalGateInfoDto Gate
);

public sealed record SignalCatalogResponseDto(
    IReadOnlyList<string> EnabledTypes,
    bool Disconnected,
    string? DisconnectReason,
    IReadOnlyList<SignalCatalogEntryDto> Signals
);

public sealed record SessionInitSseEvent(
    string Type,
    SessionDto Session,
    string History
);

public sealed record SessionOutputSseEvent(
    string Type,
    string Chunk
);

public sealed record SessionActivitySseEvent(
    string Type,
    string ActivityState,
    string LastActivityAt
);

public sealed record SessionExitSseEvent(
    string Type,
    int? ExitCode
);

public sealed record OkResponse(bool Ok);

public sealed record ResizeOkResponse(bool Ok, int Cols, int Rows);

public sealed record ErrorResponse(
    string Error,
    string? Reason = null,
    int? RetryAfterSeconds = null,
    IReadOnlyList<string>? AllowedTypes = null,
    string? Code = null
);

public sealed record CliWorkitemStepSpec(
    string Key,
    string Title,
    string SpecPath
);

public sealed record BridgeServerOptions(
    int Port = 7681,
    string Host = "0.0.0.0",
    string WorkspaceDir = "/workspace",
    string AdminToken = "",
    string? AllowedSignalsEnv = null,
    int IdleTimeoutMs = 2500,
    string WorktreesDir = "/luna-worktrees",
    string? GitExecutable = null,
    string? HomeDir = null,
    string? SshExecutable = null
);

// ─────────────────────────────────────────────────────────────────────────────
// Filesystem Bridge DTOs (/fs/*)
// ─────────────────────────────────────────────────────────────────────────────

public sealed record BridgeTreeRepoInfoDto(
    string RepoPath,
    string? Branch,
    bool IsGitRepo,
    bool HasRemote
);

public sealed record BridgeTreeNodeDto(
    string Id,
    string Name,
    string RelativePath,
    bool IsDirectory,
    string? Extension,
    long? Size,
    bool HasChildren,
    IReadOnlyList<BridgeTreeNodeDto>? Children,
    BridgeTreeRepoInfoDto? RepoInfo = null
);

public sealed record BridgeFileContentDto(
    string Workspace,
    string Worktree,
    string Path,
    string Name,
    string Extension,
    string Language,
    string Kind,
    long Size,
    DateTime LastModifiedUtc,
    string Content
);

public sealed record WriteBridgeFileRequest(
    string? Content
);

public sealed record ScanBridgeFilesRequest(
    IReadOnlyList<string>? GlobPatterns = null,
    IReadOnlyList<string>? CheckPaths = null,
    bool IncludeContent = true,
    long MaxFileSizeBytes = 256 * 1024
);

public sealed record ScannedBridgeFileDto(
    string RelativePath,
    string? Content
);

public sealed record ScanBridgeFilesResponseDto(
    string Workspace,
    string Worktree,
    IReadOnlyList<ScannedBridgeFileDto> Files,
    IReadOnlyList<string> ExistingPaths
);

public sealed record BridgeSearchMatchDto(
    int Line,
    int Column,
    int Length,
    string LineText,
    int MatchStart,
    int MatchLength
);

public sealed record BridgeSearchFileResultDto(
    string Path,
    string Name,
    string Extension,
    string Language,
    int MatchCount,
    bool Truncated,
    IReadOnlyList<BridgeSearchMatchDto> Matches
);

public sealed record BridgeSearchResponseDto(
    string Workspace,
    string Worktree,
    string Query,
    int TotalMatches,
    int TotalFiles,
    int SearchedFiles,
    bool Truncated,
    long DurationMs,
    IReadOnlyList<BridgeSearchFileResultDto> Files
);

public sealed record BridgeGitChangeDto(
    string Path,
    string Status,
    string RepoPath,
    string RepoName,
    string Branch
);

public sealed record BridgeFileDiffDto(
    string Workspace,
    string Worktree,
    string Path,
    bool HasChanges,
    string Status,
    string Diff,
    int Additions,
    int Deletions,
    string? RepoPath = null,
    string? RepoName = null,
    string? Branch = null,
    string Scope = "all"
);

public sealed record WatchReadySseEvent(
    string Type,
    string Workspace,
    string Worktree,
    string TimestampUtc
);

public sealed record WatchChangedSseEvent(
    string Type,
    string Workspace,
    string Worktree,
    string Path,
    string ChangeType,
    string TimestampUtc
);

public sealed record WatchWarningSseEvent(
    string Type,
    string Workspace,
    string Worktree,
    string Code,
    string Message,
    string TimestampUtc
);

// ─────────────────────────────────────────────────────────────────────────────
// Worktree & Multi-Repo Bridge DTOs (/worktrees/*, /repos/*)
// ─────────────────────────────────────────────────────────────────────────────

internal sealed record WorktreeRepoMetaEntry(
    string RepoPath,
    string Name,
    string Branch,
    string BaseBranch,
    bool IsGitRepo
);

internal sealed record WorktreeMetadataRecord(
    int SchemaVersion,
    string Id,
    string Name,
    string Kind,
    string Branch,
    string BaseBranch,
    string? WorkitemId,
    string CreatedAt,
    IReadOnlyList<string> RootFolders,
    IReadOnlyList<WorktreeRepoMetaEntry> Repos
);

public sealed record BridgeWorktreeRepoStateDto(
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

public sealed record BridgeWorktreeDto(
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
    IReadOnlyList<BridgeWorktreeRepoStateDto> Repos
);

public sealed record CreateBridgeWorktreeRequest(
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

public sealed record MergeBridgeWorktreeRequest(
    IReadOnlyList<string>? RepoPaths = null,
    string? Strategy = "merge"
);

public sealed record BridgeRepoMergePreviewDto(
    string RepoPath,
    string Name,
    string Branch,
    string BaseBranch,
    string MainCurrentBranch,
    int AheadCount,
    int BehindCount,
    bool WorktreeDirty,
    bool BaseDirty,
    bool BaseBranchMismatch,
    string MergeType,
    bool CanMerge,
    bool HasConflicts,
    IReadOnlyList<string> ConflictFiles,
    string? BlockReason = null
);

public sealed record BridgeWorktreeMergePreviewDto(
    string WorktreeId,
    bool CanMergeAll,
    int ReposToMergeCount,
    int BlockedReposCount,
    int ConflictReposCount,
    IReadOnlyList<BridgeRepoMergePreviewDto> Repos
);

public sealed record BridgeRepoMergeOutcomeDto(
    string RepoPath,
    string Name,
    string Branch,
    string BaseBranch,
    string Outcome,
    string? MergeType = null,
    int CommitsMerged = 0,
    string? PreMergeSha = null,
    string? MergedCommitSha = null,
    IReadOnlyList<string>? ConflictFiles = null,
    string? Error = null
);

public sealed record BridgeWorktreeMergeResultDto(
    bool Ok,
    string WorktreeId,
    string? Code,
    string? Message,
    IReadOnlyList<BridgeRepoMergeOutcomeDto> Repos
);

public sealed record BridgeRepoInfoDto(
    string RepoPath,
    string Name,
    string? RootFolder,
    bool IsGitRepo,
    string Status,
    string? Branch,
    string? OriginUrl,
    string? UpstreamUrl,
    bool IsDirty,
    int ChangedFilesCount,
    bool HasCommits
);

public sealed record BridgeReposSnapshotDto(
    BridgeRepoInfoDto Hub,
    IReadOnlyList<BridgeRepoInfoDto> Repos
);

public sealed record InitBridgeReposRequest(
    IReadOnlyList<string>? RepoPaths = null,
    string DefaultBranch = "main",
    bool CreateInitialCommit = true,
    string? GitUserName = null,
    string? GitUserEmail = null
);

public sealed record InitBridgeRepoOutcomeDto(
    string RepoPath,
    bool Ok,
    string? Branch = null,
    string? InitialCommitSha = null,
    string? Code = null,
    string? Error = null
);

public sealed record InitBridgeReposResponseDto(
    bool Ok,
    IReadOnlyList<InitBridgeRepoOutcomeDto> Results
);

public sealed record BindBridgeRepoRemoteRequest(
    string RepoPath,
    string OriginUrl,
    string? UpstreamUrl = null,
    bool Force = false
);

// ─────────────────────────────────────────────────────────────────────────────
// Git Operations & Live Credentials Bridge DTOs (/worktrees/{wt}/git/*, /git/*)
// ─────────────────────────────────────────────────────────────────────────────

public sealed record BridgeGitFileEntryDto(
    string Path,
    string RepoRelPath,
    string IndexStatus,
    string WorkTreeStatus,
    string Code,
    bool IsStaged,
    bool IsUnstaged,
    bool IsUntracked,
    bool IsConflicted,
    string? OrigRepoRelPath = null
);

public sealed record BridgeRepoGitSummaryDto(
    string RepoPath,
    string Name,
    string Branch,
    string? BaseBranch,
    bool IsDetached,
    bool HasCommits,
    bool HasRemote,
    string? OriginUrl,
    string? UpstreamBranch,
    int AheadOrigin,
    int BehindOrigin,
    int AheadBase,
    int BehindBase,
    bool RebaseInProgress,
    bool MergeInProgress,
    bool HasGitIdentity,
    string? GitUserName,
    string? GitUserEmail,
    IReadOnlyList<BridgeGitFileEntryDto> StagedFiles,
    IReadOnlyList<BridgeGitFileEntryDto> UnstagedFiles,
    IReadOnlyList<BridgeGitFileEntryDto> UntrackedFiles,
    IReadOnlyList<BridgeGitFileEntryDto> ConflictedFiles,
    string? Error = null
);

public sealed record BridgeWorktreeGitSummaryDto(
    string WorktreeId,
    string WorktreePath,
    int TotalStagedFiles,
    int TotalUnstagedFiles,
    int TotalUntrackedFiles,
    int TotalConflictedFiles,
    IReadOnlyList<BridgeRepoGitSummaryDto> Repos
);

public sealed record BridgeGitStageRequest(
    string RepoPath,
    IReadOnlyList<string>? Paths = null,
    bool All = false
);

public sealed record BridgeGitStageResponseDto(
    bool Ok,
    string RepoPath,
    BridgeRepoGitSummaryDto Repo
);

public sealed record BridgeGitCommitRequest(
    string RepoPath,
    string Message,
    bool Amend = false
);

public sealed record BridgeGitCommitResponseDto(
    bool Ok,
    string RepoPath,
    string Branch,
    string CommitSha,
    string ShortSha,
    string Subject,
    int FilesChanged
);

public sealed record BridgeGitFetchRequest(
    string RepoPath,
    string Remote = "origin",
    bool Prune = true
);

public sealed record BridgeGitFetchResponseDto(
    bool Ok,
    string RepoPath,
    string Remote,
    string? UpstreamBranch,
    int AheadOrigin,
    int BehindOrigin,
    string Output,
    string? Code = null,
    string? Message = null
);

public sealed record BridgeGitRebaseRequest(
    string RepoPath,
    string TargetRef,
    bool FetchFirst = false
);

public sealed record BridgeGitRebaseResponseDto(
    bool Ok,
    string RepoPath,
    string Branch,
    string TargetRef,
    string? PreviousHeadSha,
    string? NewHeadSha,
    bool Aborted,
    string? Code,
    string Message,
    IReadOnlyList<string> ConflictFiles,
    string? Output = null
);

public sealed record BridgeGitPushRequest(
    string RepoPath,
    string Remote = "origin",
    string? Branch = null,
    bool SetUpstream = true,
    bool ForceWithLease = false
);

public sealed record BridgeGitPushResponseDto(
    bool Ok,
    string RepoPath,
    string Remote,
    string Branch,
    bool SetUpstreamApplied,
    bool ForceWithLeaseApplied,
    string? Code,
    string Message,
    string? Output = null
);

public sealed record BridgeGitIdentityRequest(
    string? UserName,
    string? UserEmail
);

public sealed record BridgeGitIdentityResponseDto(
    bool Ok,
    string? UserName,
    string? UserEmail
);

public sealed record BridgeSshKeyInstallRequest(
    string PrivateKeyPem,
    string? PublicKey = null,
    string StrictHostKeyChecking = "accept-new"
);

public sealed record BridgeSshKeyStatusResponseDto(
    bool Ok,
    bool Installed,
    string KeyPath,
    string ConfigPath,
    string StrictHostKeyChecking
);

public sealed record BridgeSshTestRequest(
    string Host = "github.com",
    int Port = 22
);

public sealed record BridgeSshTestResponseDto(
    bool Ok,
    int ExitCode,
    string Host,
    int Port,
    string Message,
    string Output
);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(SessionContextDto))]
[JsonSerializable(typeof(SessionGroupDto))]
[JsonSerializable(typeof(List<SessionGroupDto>))]
[JsonSerializable(typeof(SessionDto))]
[JsonSerializable(typeof(List<SessionDto>))]
[JsonSerializable(typeof(SessionHistoryDto))]
[JsonSerializable(typeof(BridgeHealthDto))]
[JsonSerializable(typeof(CreateSessionGroupRequest))]
[JsonSerializable(typeof(UpdateSessionGroupRequest))]
[JsonSerializable(typeof(CreateSessionRequest))]
[JsonSerializable(typeof(SessionInputRequest))]
[JsonSerializable(typeof(SessionResizeRequest))]
[JsonSerializable(typeof(RenameSessionRequest))]
[JsonSerializable(typeof(SignalGateHintDto))]
[JsonSerializable(typeof(Dictionary<string, SignalGateHintDto>))]
[JsonSerializable(typeof(UpdateSignalGatesRequest))]
[JsonSerializable(typeof(EmitSignalRequest))]
[JsonSerializable(typeof(SignalAcceptedResponse))]
[JsonSerializable(typeof(SignalFrameDto))]
[JsonSerializable(typeof(SignalGateInfoDto))]
[JsonSerializable(typeof(SignalCatalogEntryDto))]
[JsonSerializable(typeof(SignalCatalogResponseDto))]
[JsonSerializable(typeof(SessionInitSseEvent))]
[JsonSerializable(typeof(SessionOutputSseEvent))]
[JsonSerializable(typeof(SessionActivitySseEvent))]
[JsonSerializable(typeof(SessionExitSseEvent))]
[JsonSerializable(typeof(OkResponse))]
[JsonSerializable(typeof(ResizeOkResponse))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(CliWorkitemStepSpec))]
[JsonSerializable(typeof(List<CliWorkitemStepSpec>))]
[JsonSerializable(typeof(BridgeTreeRepoInfoDto))]
[JsonSerializable(typeof(BridgeTreeNodeDto))]
[JsonSerializable(typeof(List<BridgeTreeNodeDto>))]
[JsonSerializable(typeof(BridgeFileContentDto))]
[JsonSerializable(typeof(WriteBridgeFileRequest))]
[JsonSerializable(typeof(ScanBridgeFilesRequest))]
[JsonSerializable(typeof(ScannedBridgeFileDto))]
[JsonSerializable(typeof(ScanBridgeFilesResponseDto))]
[JsonSerializable(typeof(BridgeSearchMatchDto))]
[JsonSerializable(typeof(BridgeSearchFileResultDto))]
[JsonSerializable(typeof(BridgeSearchResponseDto))]
[JsonSerializable(typeof(BridgeGitChangeDto))]
[JsonSerializable(typeof(List<BridgeGitChangeDto>))]
[JsonSerializable(typeof(BridgeFileDiffDto))]
[JsonSerializable(typeof(WatchReadySseEvent))]
[JsonSerializable(typeof(WatchChangedSseEvent))]
[JsonSerializable(typeof(WatchWarningSseEvent))]
[JsonSerializable(typeof(WorktreeRepoMetaEntry))]
[JsonSerializable(typeof(WorktreeMetadataRecord))]
[JsonSerializable(typeof(BridgeWorktreeRepoStateDto))]
[JsonSerializable(typeof(BridgeWorktreeDto))]
[JsonSerializable(typeof(List<BridgeWorktreeDto>))]
[JsonSerializable(typeof(CreateBridgeWorktreeRequest))]
[JsonSerializable(typeof(MergeBridgeWorktreeRequest))]
[JsonSerializable(typeof(BridgeRepoMergePreviewDto))]
[JsonSerializable(typeof(BridgeWorktreeMergePreviewDto))]
[JsonSerializable(typeof(BridgeRepoMergeOutcomeDto))]
[JsonSerializable(typeof(BridgeWorktreeMergeResultDto))]
[JsonSerializable(typeof(BridgeRepoInfoDto))]
[JsonSerializable(typeof(BridgeReposSnapshotDto))]
[JsonSerializable(typeof(InitBridgeReposRequest))]
[JsonSerializable(typeof(InitBridgeRepoOutcomeDto))]
[JsonSerializable(typeof(InitBridgeReposResponseDto))]
[JsonSerializable(typeof(BindBridgeRepoRemoteRequest))]
[JsonSerializable(typeof(BridgeGitFileEntryDto))]
[JsonSerializable(typeof(BridgeRepoGitSummaryDto))]
[JsonSerializable(typeof(BridgeWorktreeGitSummaryDto))]
[JsonSerializable(typeof(BridgeGitStageRequest))]
[JsonSerializable(typeof(BridgeGitStageResponseDto))]
[JsonSerializable(typeof(BridgeGitCommitRequest))]
[JsonSerializable(typeof(BridgeGitCommitResponseDto))]
[JsonSerializable(typeof(BridgeGitFetchRequest))]
[JsonSerializable(typeof(BridgeGitFetchResponseDto))]
[JsonSerializable(typeof(BridgeGitRebaseRequest))]
[JsonSerializable(typeof(BridgeGitRebaseResponseDto))]
[JsonSerializable(typeof(BridgeGitPushRequest))]
[JsonSerializable(typeof(BridgeGitPushResponseDto))]
[JsonSerializable(typeof(BridgeGitIdentityRequest))]
[JsonSerializable(typeof(BridgeGitIdentityResponseDto))]
[JsonSerializable(typeof(BridgeSshKeyInstallRequest))]
[JsonSerializable(typeof(BridgeSshKeyStatusResponseDto))]
[JsonSerializable(typeof(BridgeSshTestRequest))]
[JsonSerializable(typeof(BridgeSshTestResponseDto))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonElement))]
internal partial class BridgeJsonContext : JsonSerializerContext;
