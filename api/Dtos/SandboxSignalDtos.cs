using System.Text.Json.Nodes;

namespace LunaSandboxApi.Dtos;

public sealed record SandboxSignalDescriptorDto(
    string Type,
    string Description,
    bool LatchesByDefault,
    int AutoLatchAfterCount,
    IReadOnlyDictionary<string, string> Fields
);

public sealed record SandboxSignalCatalogDto(
    bool Enabled,
    IReadOnlyList<string> EnabledTypes,
    IReadOnlyList<SandboxSignalDescriptorDto> Signals
);

public sealed record SandboxSignalEnvelopeDto(
    string SignalId,
    long Seq,
    string Type,
    string WorkspaceId,
    string SessionId,
    string SessionName,
    string Folder,
    string? UmbrellaId,
    SessionContextMetadataDto? Context,
    JsonObject Data,
    bool LatchedUntilInteraction,
    string EmittedAt,
    string Origin = "terminal",
    bool AiSession = false,
    bool FrontendOnly = true
);

public sealed record SessionSignalGateStateDto(
    string SessionId,
    bool Disconnected,
    string? DisconnectReason,
    int QueueDepth,
    bool MuteAll,
    IReadOnlyList<string> MutedTypes,
    IReadOnlyList<string> LatchedTypes,
    IReadOnlyDictionary<string, string> Cooldowns,
    IReadOnlyDictionary<string, int> SuppressedCounts
);

public sealed record WorkspaceSignalStateDto(
    string WorkspaceId,
    bool GlobalEnabled,
    bool WorkspaceEnabled,
    IReadOnlyList<SessionSignalGateStateDto> Sessions
);

public sealed record SignalKillSwitchRequestDto(
    bool Enabled,
    string? Reason = null
);

public sealed record SignalKillSwitchStatusDto(
    bool Enabled,
    string? WorkspaceId = null,
    string? Reason = null
);

public sealed record AcknowledgeSignalsRequestDto(
    string? Type = null
);

public sealed record UpdateSessionSignalPolicyRequestDto(
    bool? Disconnected = null,
    bool? MuteAll = null,
    IReadOnlyList<string>? MutedTypes = null
);

public sealed record BridgeSignalGateHintDto(
    string Reason,
    int? RetryAfterSeconds = null
);

public sealed record BridgeSignalGatesSyncDto(
    bool Disconnected,
    string? DisconnectReason,
    IReadOnlyDictionary<string, BridgeSignalGateHintDto> BlockedTypes
);
