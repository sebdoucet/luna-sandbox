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
        ExtraEnv: model.ExtraEnv);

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
        ExtraEnv: dto.ExtraEnv);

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
        UpdatedAtUtc: model.UpdatedAtUtc);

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
        CreatedAt: record.CreatedAt);

    public static SessionGroupRecord FromDto(this SessionGroupDto dto, string workspaceId) => new(
        Id: dto.Id,
        WorkspaceId: workspaceId,
        Folder: dto.Folder,
        WorkitemId: dto.WorkitemId,
        Title: dto.Title,
        Status: dto.Status,
        CreatedAt: dto.CreatedAt);

    public static SessionGroupingMetadataDto ToDto(this SessionGroupingMetadata model) => new(
        Folder: model.Folder,
        UmbrellaId: model.UmbrellaId,
        Context: model.Context?.ToDto());
}
