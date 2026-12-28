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
    string CreatedAt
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
    string LastActivityAt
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
    bool AdminAuthEnabled
);

public sealed record CreateSessionGroupRequest(
    string? WorkitemId = null,
    string? Title = null,
    string? Id = null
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
    SessionContextDto? Context = null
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
    IReadOnlyList<string>? AllowedTypes = null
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
    int IdleTimeoutMs = 2500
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
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonElement))]
internal partial class BridgeJsonContext : JsonSerializerContext;
