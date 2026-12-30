using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;

namespace LunaSandboxApi.Extensions;

public static class SandboxMappingExtensions
{
    public static SandboxFeaturesDto ToDto(this SandboxFeatures model) =>
        new(model.Git, model.Node, model.Dotnet, model.Python);

    public static SandboxFeatures FromDto(this SandboxFeaturesDto dto) =>
        new(dto.Git, dto.Node, dto.Dotnet, dto.Python);

    public static SandboxProxyConfigDto ToDto(this SandboxProxyConfig model) =>
        new(model.Enabled, model.HttpProxy, model.HttpsProxy, model.NoProxy);

    public static SandboxProxyConfig FromDto(this SandboxProxyConfigDto dto) =>
        new(dto.Enabled, dto.HttpProxy, dto.HttpsProxy, dto.NoProxy);

    public static SandboxWorktreesConfigDto ToDto(this SandboxWorktreesConfig model) => new(
        DefaultWorktree: model.DefaultWorktree,
        WorktreesMountMode: model.WorktreesMountMode,
        HostWorktreesPath: model.HostWorktreesPath,
        BootstrapCommand: model.BootstrapCommand);

    public static SandboxWorktreesConfig FromDto(this SandboxWorktreesConfigDto dto) => new(
        DefaultWorktree: dto.DefaultWorktree,
        WorktreesMountMode: dto.WorktreesMountMode,
        HostWorktreesPath: dto.HostWorktreesPath,
        BootstrapCommand: dto.BootstrapCommand);

    public static SandboxGitConfigDto ToDto(this SandboxGitConfig model) => new(
        UserName: model.UserName,
        UserEmail: model.UserEmail,
        SshMode: model.SshMode,
        StrictHostKeyChecking: model.StrictHostKeyChecking);

    public static SandboxGitConfig FromDto(this SandboxGitConfigDto dto) => new(
        UserName: dto.UserName,
        UserEmail: dto.UserEmail,
        SshMode: dto.SshMode,
        StrictHostKeyChecking: dto.StrictHostKeyChecking);

    public static SandboxRuntimeConfigDto ToDto(this SandboxRuntimeConfig model) => new(
        WorkspaceId: model.WorkspaceId,
        WorkspaceName: model.WorkspaceName,
        LocalPath: model.LocalPath,
        ConfigVersion: model.ConfigVersion,
        AiFacet: model.AiFacet,
        CliInstallCommand: model.CliInstallCommand,
        Features: model.Features.ToDto(),
        Proxy: model.Proxy.ToDto(),
        TerminalPort: model.TerminalPort,
        ExtraEnv: model.ExtraEnv,
        Worktrees: model.Worktrees?.ToDto(),
        RootFolders: model.RootFolders,
        Git: model.Git?.ToDto());

    public static SandboxRuntimeConfig FromDto(this SandboxRuntimeConfigDto dto) => new(
        WorkspaceId: dto.WorkspaceId,
        WorkspaceName: dto.WorkspaceName,
        LocalPath: dto.LocalPath,
        ConfigVersion: dto.ConfigVersion,
        AiFacet: dto.AiFacet,
        CliInstallCommand: dto.CliInstallCommand,
        Features: dto.Features?.FromDto() ?? new SandboxFeatures(),
        Proxy: dto.Proxy?.FromDto() ?? new SandboxProxyConfig(),
        TerminalPort: dto.TerminalPort,
        ExtraEnv: dto.ExtraEnv,
        Worktrees: dto.Worktrees?.FromDto(),
        RootFolders: dto.RootFolders,
        Git: dto.Git?.FromDto());

    public static SandboxRuntimeStatusDto ToDto(this SandboxRuntimeStatus model) => new(
        WorkspaceId: model.WorkspaceId,
        Status: model.Status,
        ContainerName: model.ContainerName,
        ImageTag: model.ImageTag,
        AppliedConfigVersion: model.AppliedConfigVersion,
        RunningConfigVersion: model.RunningConfigVersion,
        TerminalPort: model.TerminalPort,
        AiFacet: model.AiFacet,
        LastLog: model.LastLog,
        LastBuiltAtUtc: model.LastBuiltAtUtc,
        LastStartedAtUtc: model.LastStartedAtUtc,
        UpdatedAtUtc: model.UpdatedAtUtc,
        FsSupported: model.FsSupported,
        WorktreesSupported: model.WorktreesSupported,
        BridgeVersion: model.BridgeVersion,
        BridgeUpgradeRequired: model.BridgeUpgradeRequired,
        WorktreesDir: model.WorktreesDir,
        GitOpsSupported: model.GitOpsSupported);

    public static AiFacetDescriptorDto ToDto(this AiFacetDescriptor model) => new(
        Id: model.Id,
        Label: model.Label,
        DefaultCli: model.DefaultCli,
        Description: model.Description);

    public static DockerDiagnosticsDto ToDto(this DockerDiagnostics model) => new(
        DockerInstalled: model.DockerInstalled,
        DaemonReachable: model.DaemonReachable,
        Version: model.Version,
        Message: model.Message,
        Hint: model.Hint);

    public static SessionContextMetadataDto ToDto(this SessionContextMetadata model) => new(
        WorkitemId: model.WorkitemId,
        WorkitemTitle: model.WorkitemTitle,
        StepId: model.StepId,
        StepTitle: model.StepTitle,
        StageId: model.StageId,
        StageName: model.StageName);

    public static SessionContextMetadata FromDto(this SessionContextMetadataDto dto) => new(
        WorkitemId: dto.WorkitemId,
        WorkitemTitle: dto.WorkitemTitle,
        StepId: dto.StepId,
        StepTitle: dto.StepTitle,
        StageId: dto.StageId,
        StageName: dto.StageName);

    public static SessionGroupDto ToDto(this SessionGroupRecord record) => new(
        Id: record.Id,
        Folder: record.Folder,
        WorkitemId: record.WorkitemId,
        Title: record.Title,
        Status: record.Status,
        CreatedAt: record.CreatedAt,
        WorktreeId: record.WorktreeId);

    public static SessionGroupRecord FromDto(this SessionGroupDto dto, string workspaceId) => new(
        Id: dto.Id,
        WorkspaceId: workspaceId,
        Folder: dto.Folder,
        WorkitemId: dto.WorkitemId,
        Title: dto.Title,
        Status: dto.Status,
        CreatedAt: dto.CreatedAt,
        WorktreeId: dto.WorktreeId);

    public static SessionGroupingMetadataDto ToDto(this SessionGroupingMetadata model) => new(
        Folder: model.Folder,
        UmbrellaId: model.UmbrellaId,
        Context: model.Context?.ToDto());

    public static SandboxWorktreeRepoStateDto ToDto(this WorktreeRepoStateRecord model) => new(
        RepoPath: model.RepoPath,
        Name: model.Name,
        Branch: model.Branch,
        BaseBranch: model.BaseBranch,
        IsGitRepo: model.IsGitRepo,
        HasRemote: model.HasRemote,
        IsDirty: model.IsDirty,
        ChangedFilesCount: model.ChangedFilesCount,
        AheadCount: model.AheadCount,
        BehindCount: model.BehindCount,
        Error: model.Error);

    public static WorktreeRepoStateRecord FromDto(this SandboxWorktreeRepoStateDto dto) => new(
        RepoPath: dto.RepoPath,
        Name: dto.Name,
        Branch: dto.Branch,
        BaseBranch: dto.BaseBranch,
        IsGitRepo: dto.IsGitRepo,
        HasRemote: dto.HasRemote,
        IsDirty: dto.IsDirty,
        ChangedFilesCount: dto.ChangedFilesCount,
        AheadCount: dto.AheadCount,
        BehindCount: dto.BehindCount,
        Error: dto.Error);

    public static SandboxWorktreeDto ToDto(this PersistedWorktreeRecord record, string? statusOverride = null) => new(
        Id: record.WorktreeId,
        Name: record.Name,
        Kind: record.Kind,
        Path: record.ContainerPath,
        Branch: record.Branch,
        BaseBranch: record.BaseBranch,
        WorkitemId: record.WorkitemId,
        Status: statusOverride ?? record.Status,
        ModifiedReposCount: record.ModifiedReposCount,
        ChangedFilesCount: record.ChangedFilesCount,
        CreatedAt: record.CreatedAt,
        Repos: record.Repos.Select(r => r.ToDto()).ToList());

    public static PersistedWorktreeRecord FromDto(this SandboxWorktreeDto dto, string workspaceId, string? updatedAt = null)
    {
        var nowIso = updatedAt ?? DateTime.UtcNow.ToString("O");
        return new PersistedWorktreeRecord(
            WorkspaceId: workspaceId.Trim().ToLowerInvariant(),
            WorktreeId: dto.Id,
            Name: dto.Name,
            Kind: string.IsNullOrWhiteSpace(dto.Kind) ? "standalone" : dto.Kind,
            Branch: string.IsNullOrWhiteSpace(dto.Branch) ? "main" : dto.Branch,
            BaseBranch: string.IsNullOrWhiteSpace(dto.BaseBranch) ? "main" : dto.BaseBranch,
            ContainerPath: string.IsNullOrWhiteSpace(dto.Path)
                ? (string.Equals(dto.Id, "main", StringComparison.OrdinalIgnoreCase) ? "/workspace" : $"/luna-worktrees/{dto.Id}")
                : dto.Path,
            WorkitemId: dto.WorkitemId,
            Status: string.IsNullOrWhiteSpace(dto.Status) ? SandboxWorktreeStatuses.Ready : dto.Status,
            ModifiedReposCount: dto.ModifiedReposCount,
            ChangedFilesCount: dto.ChangedFilesCount,
            Repos: (dto.Repos ?? []).Select(r => r.FromDto()).ToList(),
            CreatedAt: string.IsNullOrWhiteSpace(dto.CreatedAt) ? nowIso : dto.CreatedAt,
            UpdatedAt: nowIso);
    }
}
