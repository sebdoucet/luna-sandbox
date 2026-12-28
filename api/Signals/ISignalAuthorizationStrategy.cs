using System.Text.Json;
using System.Text.Json.Nodes;
using LunaSandboxApi.Models;

namespace LunaSandboxApi.Signals;

public sealed class SignalAuthorizationContext
{
    public required string WorkspaceId { get; init; }
    public required string SessionId { get; init; }
    public required string SessionName { get; init; }
    public required string Folder { get; init; }
    public string? UmbrellaId { get; init; }
    public SessionContextMetadata? SessionContext { get; init; }
    public required string SignalType { get; init; }
    public required JsonElement RawData { get; init; }
    public JsonObject SanitizedData { get; set; } = new();
    public required EffectiveWorkspaceSignalPolicy Policy { get; init; }
}

public readonly record struct SignalAuthorizationResult(
    bool IsAllowed,
    string? Code = null,
    string? Reason = null,
    string? StrategyName = null)
{
    public static SignalAuthorizationResult Allow() => new(true);
    public static SignalAuthorizationResult Deny(string code, string reason, string strategyName) =>
        new(false, code, reason, strategyName);
}

public interface ISignalAuthorizationStrategy
{
    string Name { get; }
    int Order { get; }
    ValueTask<SignalAuthorizationResult> EvaluateAsync(
        SignalAuthorizationContext context,
        CancellationToken ct = default);
}

public sealed class SandboxSignalGatekeeper(IEnumerable<ISignalAuthorizationStrategy> strategies)
{
    private readonly IReadOnlyList<ISignalAuthorizationStrategy> _ordered = strategies
        .OrderBy(s => s.Order)
        .ThenBy(s => s.Name, StringComparer.Ordinal)
        .ToList();

    public async ValueTask<SignalAuthorizationResult> AuthorizeAsync(
        SignalAuthorizationContext context,
        CancellationToken ct = default)
    {
        foreach (var strategy in _ordered)
        {
            var verdict = await strategy.EvaluateAsync(context, ct);
            if (!verdict.IsAllowed)
            {
                return verdict;
            }
        }
        return SignalAuthorizationResult.Allow();
    }
}
