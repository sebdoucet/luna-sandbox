namespace LunaTerminalBridge;

public sealed record SignalCatalogDefinition(
    string Type,
    string Description,
    IReadOnlyDictionary<string, string> Fields
);

public static class SignalCatalog
{
    public static readonly IReadOnlyList<SignalCatalogDefinition> All =
    [
        new(
            "notify",
            "Send a lightweight frontend notification to Luna",
            new Dictionary<string, string>
            {
                ["level"] = "info | success | warning | error (default: info)",
                ["title"] = "optional string (<=80 chars)",
                ["message"] = "required string (<=400 chars)"
            }),
        new(
            "attention",
            "Alert the user that this session is blocked or needs input (latches until user interaction)",
            new Dictionary<string, string>
            {
                ["reason"] = "input_required | approval_needed | blocked | error (required unless --clear)",
                ["message"] = "required string (<=400 chars, optional when --clear)",
                ["clear"] = "optional boolean to clear an active badge (does not unlock latch)"
            }),
        new(
            "progress",
            "Send a lightweight progress update for this session (coalesced)",
            new Dictionary<string, string>
            {
                ["state"] = "required string (<=40 chars)",
                ["summary"] = "required string (<=240 chars)",
                ["percent"] = "optional integer 0..100"
            }),
        new(
            "stage.ready",
            "Signal that a Workitem stage deliverable is ready for human review (workitem sessions only)",
            new Dictionary<string, string>
            {
                ["summary"] = "required string (<=400 chars)",
                ["files"] = "optional array of <=20 workspace-relative file paths"
            }),
        new(
            "file.highlight",
            "Suggest opening a workspace-relative file/line in Explorer",
            new Dictionary<string, string>
            {
                ["path"] = "required workspace-relative path (<=260 chars)",
                ["line"] = "optional integer >=1",
                ["endLine"] = "optional integer >=line",
                ["note"] = "optional string (<=240 chars)"
            }),
        new(
            "workitem.propose",
            "Request human approval via modal to create a multi-step Workitem from specs (blocks further proposals until approved/rejected)",
            new Dictionary<string, string>
            {
                ["title"] = "required string (<=120 chars)",
                ["description"] = "optional string (<=600 chars)",
                ["defaultWorkflow"] = "optional workflow name or ID (<=80 chars)",
                ["steps"] = "required array (1..20) of { key?, title, specPath?, workflow?, dependsOn?, initialPrompt?, targetFolder?, autoMode? }"
            })
    ];

    public static IReadOnlyList<string> AllTypes { get; } = All.Select(s => s.Type).ToList();

    /// <summary>
    /// Intersects an optional comma-separated env override against the compiled catalog.
    /// Configuration can only narrow the catalog, never widen it.
    /// </summary>
    public static IReadOnlyList<string> ResolveAllowedTypes(string? rawEnv)
    {
        if (string.IsNullOrWhiteSpace(rawEnv))
        {
            return AllTypes;
        }

        var requested = new HashSet<string>(
            rawEnv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(v => v.ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);

        return AllTypes.Where(requested.Contains).ToList();
    }

    public static SignalCatalogResponseDto BuildPayload(
        IReadOnlyList<string> enabledTypes,
        bool disconnected = false,
        string? disconnectReason = null,
        IReadOnlyDictionary<string, SignalGateHintDto>? blockedTypes = null)
    {
        var allowedSet = new HashSet<string>(enabledTypes, StringComparer.OrdinalIgnoreCase);
        var entries = new List<SignalCatalogEntryDto>(enabledTypes.Count);

        foreach (var def in All)
        {
            if (!allowedSet.Contains(def.Type)) continue;

            SignalGateInfoDto gate;
            if (disconnected)
            {
                gate = new SignalGateInfoDto(true, string.IsNullOrWhiteSpace(disconnectReason) ? "disconnected" : disconnectReason);
            }
            else if (blockedTypes is not null && blockedTypes.TryGetValue(def.Type, out var hint))
            {
                gate = new SignalGateInfoDto(true, hint.Reason, hint.RetryAfterSeconds);
            }
            else
            {
                gate = new SignalGateInfoDto(false);
            }

            entries.Add(new SignalCatalogEntryDto(def.Type, def.Description, def.Fields, gate));
        }

        return new SignalCatalogResponseDto(
            EnabledTypes: enabledTypes.ToList(),
            Disconnected: disconnected,
            DisconnectReason: disconnected ? disconnectReason : null,
            Signals: entries);
    }
}
