using System.Text.Json;
using LunaSandboxApi.Dtos;

namespace LunaSandboxApi.Models;

public sealed class SandboxSignalOptions
{
    public const string SectionName = "Sandbox:Signals";

    public bool Enabled { get; set; } = true;
    public List<string> AllowedTypes { get; set; } = ["notify", "attention", "progress", "stage.ready", "file.highlight", "workitem.propose"];
    public int MaxPayloadBytes { get; set; } = 8192;
    public int RecentBufferPerWorkspace { get; set; } = 100;
    public int MaxTrackedSessionsPerWorkspace { get; set; } = 64;
    public int ReconcileIntervalSeconds { get; set; } = 15;
    public SignalQueueOptions Queue { get; set; } = new();
    public SignalDataFilteringOptions DataFiltering { get; set; } = new();
    public SignalSpamOptions Spam { get; set; } = new();
}

public sealed class SignalQueueOptions
{
    public int PerSessionCapacity { get; set; } = 32;
    public int DisconnectQueueThreshold { get; set; } = 24;
    public int MaxDropsBeforeDisconnect { get; set; } = 5;
    public int DropWindowSeconds { get; set; } = 10;
}

public sealed class SignalDataFilteringOptions
{
    public bool RejectUnknownProperties { get; set; } = true;
    public bool BlockSecretPatterns { get; set; } = true;
    public bool StripAnsiAndHtml { get; set; } = true;
    public int RegexTimeoutMs { get; set; } = 50;
    public List<string> DeniedPathGlobs { get; set; } =
    [
        "**/.env",
        "**/.env.*",
        "**/*.pem",
        "**/*.key",
        "**/.git/**",
        "**/secrets/**"
    ];
    public List<string> AllowedPathGlobs { get; set; } = [];
    public List<string> DeniedContentPatterns { get; set; } = [];
}

public sealed class SignalSpamOptions
{
    public int WorkspaceRateLimitPerMinute { get; set; } = 60;
    public int SessionRateLimitPerMinute { get; set; } = 15;
    public int SessionBurst { get; set; } = 6;
    public int ViolationsBeforeDisconnect { get; set; } = 8;
    public int ViolationWindowSeconds { get; set; } = 30;
    public int CooldownSeconds { get; set; } = 120;
    public Dictionary<string, SignalTypeSpamPolicy> PerType { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["attention"] = new() { LatchUntilUserInteraction = true, AutoLatchAfterCount = 1, DedupeWindowSeconds = 0, MinIntervalSeconds = 0, RateLimitPerMinute = 4 },
        ["stage.ready"] = new() { LatchUntilUserInteraction = true, AutoLatchAfterCount = 1, DedupeWindowSeconds = 0, MinIntervalSeconds = 0, RateLimitPerMinute = 4 },
        ["notify"] = new() { LatchUntilUserInteraction = false, AutoLatchAfterCount = 3, DedupeWindowSeconds = 30, MinIntervalSeconds = 2, RateLimitPerMinute = 6 },
        ["progress"] = new() { LatchUntilUserInteraction = false, AutoLatchAfterCount = 0, DedupeWindowSeconds = 5, MinIntervalSeconds = 2, RateLimitPerMinute = 20 },
        ["file.highlight"] = new() { LatchUntilUserInteraction = false, AutoLatchAfterCount = 5, DedupeWindowSeconds = 30, MinIntervalSeconds = 2, RateLimitPerMinute = 8 },
        ["workitem.propose"] = new() { LatchUntilUserInteraction = true, AckOnlyLatch = true, AutoLatchAfterCount = 1, DedupeWindowSeconds = 0, MinIntervalSeconds = 0, RateLimitPerMinute = 4 }
    };

    public SignalTypeSpamPolicy ResolveForType(string signalType) =>
        PerType.TryGetValue(signalType, out var policy) ? policy : new SignalTypeSpamPolicy();
}

public sealed class SignalTypeSpamPolicy
{
    public bool LatchUntilUserInteraction { get; set; }
    /// <summary>When true, terminal input cannot unlock the latch; only explicit POST .../signals/ack unlocks it.</summary>
    public bool AckOnlyLatch { get; set; }
    public int AutoLatchAfterCount { get; set; }
    public int DedupeWindowSeconds { get; set; }
    public int MinIntervalSeconds { get; set; }
    public int RateLimitPerMinute { get; set; } = 10;
}

public sealed record EffectiveWorkspaceSignalPolicy(
    IReadOnlySet<string> AllowedTypes,
    string? WorkspaceRootPath
);

public sealed record BridgeSignalFrame(
    string SignalId,
    long Seq,
    string Type,
    string SessionId,
    string SessionName,
    string? Command,
    string Folder,
    string? UmbrellaId,
    SessionContextMetadataDto? Context,
    JsonElement Data,
    string EmittedAt
);

public static class SandboxSignalCatalog
{
    public const string Notify = "notify";
    public const string Attention = "attention";
    public const string Progress = "progress";
    public const string StageReady = "stage.ready";
    public const string FileHighlight = "file.highlight";
    public const string WorkitemPropose = "workitem.propose";

    public static readonly IReadOnlyList<SandboxSignalDescriptorDto> All =
    [
        new(Notify, "Send a lightweight frontend notification to Luna", false, 3, new Dictionary<string, string>
        {
            ["level"] = "info | success | warning | error (default: info)",
            ["title"] = "optional string (<=80 chars)",
            ["message"] = "required string (<=400 chars)"
        }),
        new(Attention, "Alert the user that this session is blocked or needs input", true, 1, new Dictionary<string, string>
        {
            ["reason"] = "input_required | approval_needed | blocked | error",
            ["message"] = "required string (<=400 chars, optional when clear=true)",
            ["clear"] = "optional boolean to clear an active badge (does not unlock latch)"
        }),
        new(Progress, "Send a lightweight progress update for this session", false, 0, new Dictionary<string, string>
        {
            ["state"] = "required string (<=40 chars)",
            ["summary"] = "required string (<=240 chars)",
            ["percent"] = "optional integer 0..100"
        }),
        new(StageReady, "Signal that a Workitem stage deliverable is ready for human review (workitem sessions only)", true, 1, new Dictionary<string, string>
        {
            ["summary"] = "required string (<=400 chars)",
            ["files"] = "optional array of <=20 workspace-relative file paths"
        }),
        new(FileHighlight, "Suggest opening a workspace-relative file/line in Explorer", false, 5, new Dictionary<string, string>
        {
            ["path"] = "required workspace-relative path (<=260 chars)",
            ["line"] = "optional integer >=1",
            ["endLine"] = "optional integer >=line",
            ["note"] = "optional string (<=240 chars)"
        }),
        new(WorkitemPropose, "Propose creating a multi-step Workitem from specs via blocking human approval modal", true, 1, new Dictionary<string, string>
        {
            ["title"] = "required string (<=120 chars)",
            ["description"] = "optional string (<=600 chars)",
            ["defaultWorkflow"] = "optional workflow name or ID (<=80 chars)",
            ["steps"] = "required array (1..20) of { key?, title, specPath?, workflow?, dependsOn?, initialPrompt?, targetFolder?, autoMode? }"
        })
    ];

    public static readonly IReadOnlySet<string> KnownTypes =
        new HashSet<string>(All.Select(x => x.Type), StringComparer.OrdinalIgnoreCase);

    public static HashSet<string> IntersectAllowed(IEnumerable<string>? requested, IEnumerable<string>? workspaceSubset = null)
    {
        var baseSet = requested is null || !requested.Any()
            ? new HashSet<string>(KnownTypes, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(
                requested.Select(x => x.Trim().ToLowerInvariant()).Where(x => KnownTypes.Contains(x)),
                StringComparer.OrdinalIgnoreCase);

        if (workspaceSubset is not null)
        {
            var subset = new HashSet<string>(
                workspaceSubset.Select(x => x.Trim().ToLowerInvariant()).Where(x => !string.IsNullOrWhiteSpace(x)),
                StringComparer.OrdinalIgnoreCase);
            if (subset.Count > 0)
            {
                baseSet.IntersectWith(subset);
            }
        }

        return baseSet;
    }
}
