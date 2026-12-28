using System.Text.Json;
using System.Text.Json.Nodes;
using LunaSandboxApi.Models;
using LunaSandboxApi.Signals.Regexes;
using Microsoft.Extensions.Options;

namespace LunaSandboxApi.Signals.Strategies;

public sealed class SignalSchemaValidationStrategy(IOptions<SandboxSignalOptions> options) : ISignalAuthorizationStrategy
{
    private static readonly HashSet<string> NotifyLevels = new(["info", "success", "warning", "error"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> AttentionReasons = new(["input_required", "approval_needed", "blocked", "error"], StringComparer.OrdinalIgnoreCase);

    public string Name => "SignalSchemaValidation";
    public int Order => 300;

    public ValueTask<SignalAuthorizationResult> EvaluateAsync(
        SignalAuthorizationContext context,
        CancellationToken ct = default)
    {
        if (context.RawData.ValueKind != JsonValueKind.Object)
        {
            return ValueTask.FromResult(Deny("invalid_payload", "Signal data must be a JSON object."));
        }

        var rejectUnknown = options.Value.DataFiltering.RejectUnknownProperties;
        var result = context.SignalType.ToLowerInvariant() switch
        {
            SandboxSignalCatalog.Notify => ValidateNotify(context.RawData, rejectUnknown, out var sanitized)
                ? SetAndAllow(context, sanitized)
                : Deny("invalid_notify_schema", "Invalid notify payload."),
            SandboxSignalCatalog.Attention => ValidateAttention(context.RawData, rejectUnknown, out var sanitized)
                ? SetAndAllow(context, sanitized)
                : Deny("invalid_attention_schema", "Invalid attention payload."),
            SandboxSignalCatalog.Progress => ValidateProgress(context.RawData, rejectUnknown, out var sanitized)
                ? SetAndAllow(context, sanitized)
                : Deny("invalid_progress_schema", "Invalid progress payload."),
            SandboxSignalCatalog.StageReady => ValidateStageReady(context.RawData, rejectUnknown, out var sanitized)
                ? SetAndAllow(context, sanitized)
                : Deny("invalid_stage_ready_schema", "Invalid stage.ready payload."),
            SandboxSignalCatalog.FileHighlight => ValidateFileHighlight(context.RawData, rejectUnknown, out var sanitized)
                ? SetAndAllow(context, sanitized)
                : Deny("invalid_file_highlight_schema", "Invalid file.highlight payload."),
            SandboxSignalCatalog.WorkitemPropose => ValidateWorkitemPropose(context.RawData, rejectUnknown, out var sanitized, out var wiErrCode, out var wiErrMsg)
                ? SetAndAllow(context, sanitized)
                : Deny(wiErrCode, wiErrMsg),
            _ => Deny("unsupported_schema", $"No schema validator registered for \"{context.SignalType}\".")
        };

        return ValueTask.FromResult(result);
    }

    private SignalAuthorizationResult SetAndAllow(SignalAuthorizationContext context, JsonObject sanitized)
    {
        context.SanitizedData = sanitized;
        return SignalAuthorizationResult.Allow();
    }

    private SignalAuthorizationResult Deny(string code, string reason) =>
        SignalAuthorizationResult.Deny(code, reason, Name);

    private static bool CheckAllowedProps(JsonElement obj, bool rejectUnknown, params string[] allowed)
    {
        if (!rejectUnknown) return true;
        var set = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        foreach (var prop in obj.EnumerateObject())
        {
            if (!set.Contains(prop.Name)) return false;
        }
        return true;
    }

    private static bool TryGetOptionalString(JsonElement obj, string name, int maxLen, out string? value)
    {
        value = null;
        if (!TryGetPropertyIgnoreCase(obj, name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (el.ValueKind != JsonValueKind.String) return false;
        var s = el.GetString()?.Trim();
        if (s is not null && s.Length > maxLen) return false;
        value = string.IsNullOrEmpty(s) ? null : s;
        return true;
    }

    private static bool TryGetRequiredString(JsonElement obj, string name, int maxLen, out string value)
    {
        value = string.Empty;
        if (!TryGetPropertyIgnoreCase(obj, name, out var el) || el.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        var s = el.GetString()?.Trim() ?? string.Empty;
        if (s.Length == 0 || s.Length > maxLen) return false;
        value = s;
        return true;
    }

    private static bool TryGetOptionalInt(JsonElement obj, string name, int min, int max, out int? value)
    {
        value = null;
        if (!TryGetPropertyIgnoreCase(obj, name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var n)) return false;
        if (n < min || n > max) return false;
        value = n;
        return true;
    }

    private static bool TryGetOptionalBool(JsonElement obj, string name, out bool value)
    {
        value = false;
        if (!TryGetPropertyIgnoreCase(obj, name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (el.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = el.GetBoolean();
        return true;
    }

    private static bool TryGetOptionalNullableBool(JsonElement obj, string name, out bool? value)
    {
        value = null;
        if (!TryGetPropertyIgnoreCase(obj, name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (el.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = el.GetBoolean();
        return true;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool ValidateNotify(JsonElement obj, bool rejectUnknown, out JsonObject sanitized)
    {
        sanitized = new JsonObject();
        if (!CheckAllowedProps(obj, rejectUnknown, "level", "title", "message")) return false;
        if (!TryGetOptionalString(obj, "level", 16, out var level)) return false;
        var normalizedLevel = string.IsNullOrWhiteSpace(level) ? "info" : level.ToLowerInvariant();
        if (!NotifyLevels.Contains(normalizedLevel)) return false;
        if (!TryGetOptionalString(obj, "title", 80, out var title)) return false;
        if (!TryGetRequiredString(obj, "message", 400, out var message)) return false;

        sanitized["level"] = normalizedLevel;
        if (title is not null) sanitized["title"] = title;
        sanitized["message"] = message;
        return true;
    }

    private static bool ValidateAttention(JsonElement obj, bool rejectUnknown, out JsonObject sanitized)
    {
        sanitized = new JsonObject();
        if (!CheckAllowedProps(obj, rejectUnknown, "reason", "message", "clear")) return false;
        if (!TryGetOptionalBool(obj, "clear", out var clear)) return false;
        if (!TryGetOptionalString(obj, "reason", 32, out var reason)) return false;
        if (!TryGetOptionalString(obj, "message", 400, out var message)) return false;

        if (clear)
        {
            sanitized["clear"] = true;
            if (message is not null) sanitized["message"] = message;
            return true;
        }

        if (string.IsNullOrWhiteSpace(reason) || !AttentionReasons.Contains(reason)) return false;
        if (string.IsNullOrWhiteSpace(message)) return false;

        sanitized["reason"] = reason.ToLowerInvariant();
        sanitized["message"] = message;
        return true;
    }

    private static bool ValidateProgress(JsonElement obj, bool rejectUnknown, out JsonObject sanitized)
    {
        sanitized = new JsonObject();
        if (!CheckAllowedProps(obj, rejectUnknown, "state", "summary", "percent")) return false;
        if (!TryGetRequiredString(obj, "state", 40, out var state)) return false;
        if (!TryGetRequiredString(obj, "summary", 240, out var summary)) return false;
        if (!TryGetOptionalInt(obj, "percent", 0, 100, out var percent)) return false;

        sanitized["state"] = state;
        sanitized["summary"] = summary;
        if (percent.HasValue) sanitized["percent"] = percent.Value;
        return true;
    }

    private static bool ValidateStageReady(JsonElement obj, bool rejectUnknown, out JsonObject sanitized)
    {
        sanitized = new JsonObject();
        if (!CheckAllowedProps(obj, rejectUnknown, "summary", "files")) return false;
        if (!TryGetRequiredString(obj, "summary", 400, out var summary)) return false;
        sanitized["summary"] = summary;

        if (TryGetPropertyIgnoreCase(obj, "files", out var filesEl) && filesEl.ValueKind != JsonValueKind.Null)
        {
            if (filesEl.ValueKind != JsonValueKind.Array) return false;
            var arr = new JsonArray();
            var count = 0;
            foreach (var item in filesEl.EnumerateArray())
            {
                if (++count > 20 || item.ValueKind != JsonValueKind.String) return false;
                var rawPath = item.GetString()?.Trim() ?? string.Empty;
                if (rawPath.Length == 0 || rawPath.Length > 260) return false;
                arr.Add(rawPath);
            }
            if (arr.Count > 0) sanitized["files"] = arr;
        }
        return true;
    }

    private static bool ValidateFileHighlight(JsonElement obj, bool rejectUnknown, out JsonObject sanitized)
    {
        sanitized = new JsonObject();
        if (!CheckAllowedProps(obj, rejectUnknown, "path", "line", "endLine", "note")) return false;
        if (!TryGetRequiredString(obj, "path", 260, out var path)) return false;
        if (!TryGetOptionalInt(obj, "line", 1, 1_000_000, out var line)) return false;
        if (!TryGetOptionalInt(obj, "endLine", 1, 1_000_000, out var endLine)) return false;
        if (endLine.HasValue && (!line.HasValue || endLine.Value < line.Value)) return false;
        if (!TryGetOptionalString(obj, "note", 240, out var note)) return false;

        sanitized["path"] = path;
        if (line.HasValue) sanitized["line"] = line.Value;
        if (endLine.HasValue) sanitized["endLine"] = endLine.Value;
        if (note is not null) sanitized["note"] = note;
        return true;
    }

    private static bool ValidateWorkitemPropose(
        JsonElement obj,
        bool rejectUnknown,
        out JsonObject sanitized,
        out string errorCode,
        out string errorMessage)
    {
        sanitized = new JsonObject();
        errorCode = "invalid_workitem_propose_schema";
        errorMessage = "Invalid workitem.propose payload.";

        if (!CheckAllowedProps(obj, rejectUnknown, "title", "description", "defaultWorkflow", "steps")) return false;
        if (!TryGetRequiredString(obj, "title", 120, out var title)) return false;
        if (!TryGetOptionalString(obj, "description", 600, out var description)) return false;
        if (!TryGetOptionalString(obj, "defaultWorkflow", 80, out var defaultWorkflow)) return false;

        if (!TryGetPropertyIgnoreCase(obj, "steps", out var stepsEl) || stepsEl.ValueKind != JsonValueKind.Array)
        {
            errorMessage = "workitem.propose requires a non-empty \"steps\" array.";
            return false;
        }

        var stepArr = new JsonArray();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var depsByKey = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var idx = 0;

        foreach (var stepEl in stepsEl.EnumerateArray())
        {
            if (++idx > 20 || stepEl.ValueKind != JsonValueKind.Object)
            {
                errorMessage = "workitem.propose supports between 1 and 20 step objects.";
                return false;
            }

            if (!CheckAllowedProps(stepEl, rejectUnknown, "key", "title", "specPath", "workflow", "dependsOn", "initialPrompt", "targetFolder", "autoMode"))
            {
                errorMessage = $"Step #{idx} contains an unexpected property.";
                return false;
            }

            if (!TryGetOptionalString(stepEl, "key", 32, out var key)) return false;
            if (!TryGetRequiredString(stepEl, "title", 120, out var stepTitle)) return false;
            if (!TryGetOptionalString(stepEl, "specPath", 260, out var specPath)) return false;
            if (!TryGetOptionalString(stepEl, "workflow", 80, out var workflow)) return false;
            if (!TryGetOptionalString(stepEl, "initialPrompt", 600, out var initialPrompt)) return false;
            if (!TryGetOptionalString(stepEl, "targetFolder", 160, out var targetFolder)) return false;
            if (!TryGetOptionalNullableBool(stepEl, "autoMode", out var autoMode)) return false;

            if (string.IsNullOrWhiteSpace(specPath) && string.IsNullOrWhiteSpace(initialPrompt))
            {
                errorMessage = $"Step #{idx} (\"{stepTitle}\") must specify either specPath or initialPrompt.";
                return false;
            }

            var resolvedKey = key ?? $"step-{idx}";
            if (!SignalSanitizationRegexes.GetStepKeyRegex().IsMatch(resolvedKey))
            {
                errorMessage = $"Step key \"{resolvedKey}\" must match ^[a-z0-9][a-z0-9_-]{{0,31}}$.";
                return false;
            }
            if (!seenKeys.Add(resolvedKey))
            {
                errorMessage = $"Duplicate step key \"{resolvedKey}\".";
                return false;
            }

            var deps = new List<string>();
            if (TryGetPropertyIgnoreCase(stepEl, "dependsOn", out var depsEl) && depsEl.ValueKind != JsonValueKind.Null)
            {
                if (depsEl.ValueKind != JsonValueKind.Array) return false;
                foreach (var dep in depsEl.EnumerateArray())
                {
                    if (deps.Count >= 10 || dep.ValueKind != JsonValueKind.String) return false;
                    var depKey = dep.GetString()?.Trim();
                    if (string.IsNullOrWhiteSpace(depKey) || !SignalSanitizationRegexes.GetStepKeyRegex().IsMatch(depKey)) return false;
                    if (!deps.Contains(depKey, StringComparer.OrdinalIgnoreCase))
                    {
                        deps.Add(depKey);
                    }
                }
            }
            depsByKey[resolvedKey] = deps;

            var stepObj = new JsonObject
            {
                ["key"] = resolvedKey,
                ["title"] = stepTitle
            };
            if (specPath is not null) stepObj["specPath"] = specPath;
            if (workflow is not null) stepObj["workflow"] = workflow;
            if (initialPrompt is not null) stepObj["initialPrompt"] = initialPrompt;
            if (targetFolder is not null) stepObj["targetFolder"] = targetFolder;
            stepObj["autoMode"] = autoMode ?? true;
            if (deps.Count > 0)
            {
                var depsArr = new JsonArray();
                foreach (var d in deps) depsArr.Add(d);
                stepObj["dependsOn"] = depsArr;
            }
            stepArr.Add(stepObj);
        }

        if (stepArr.Count == 0)
        {
            errorMessage = "workitem.propose requires at least 1 step.";
            return false;
        }

        // Verify all dependsOn keys exist and graph is strictly acyclic (Kahn's topological sort)
        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in seenKeys)
        {
            inDegree[k] = 0;
            dependents[k] = [];
        }

        foreach (var (stepKey, deps) in depsByKey)
        {
            foreach (var dep in deps)
            {
                if (!seenKeys.Contains(dep) || string.Equals(dep, stepKey, StringComparison.OrdinalIgnoreCase))
                {
                    errorCode = "invalid_step_dependency";
                    errorMessage = $"Step \"{stepKey}\" references invalid dependency \"{dep}\".";
                    return false;
                }
                inDegree[stepKey]++;
                dependents[dep].Add(stepKey);
            }
        }

        var ready = new Queue<string>(inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        var visited = 0;
        while (ready.Count > 0)
        {
            var cur = ready.Dequeue();
            visited++;
            foreach (var next in dependents[cur])
            {
                if (--inDegree[next] == 0) ready.Enqueue(next);
            }
        }

        if (visited != seenKeys.Count)
        {
            errorCode = "cyclic_step_dependencies";
            errorMessage = "Proposed steps contain a dependency cycle.";
            return false;
        }

        sanitized["title"] = title;
        if (description is not null) sanitized["description"] = description;
        if (defaultWorkflow is not null) sanitized["defaultWorkflow"] = defaultWorkflow;
        sanitized["steps"] = stepArr;
        return true;
    }
}
