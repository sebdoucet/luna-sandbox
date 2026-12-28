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
    Dictionary<string, string>? ExtraEnv = null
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
    DateTime UpdatedAtUtc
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
    string CreatedAt
);

public sealed record CreateSessionGroupRequestDto(
    string WorkitemId,
    string Title,
    string? Id = null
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
    string? Id = null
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
