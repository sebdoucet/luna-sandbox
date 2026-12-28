using LunaSandboxApi.Models;

namespace LunaSandboxApi.Signals.Strategies;

public sealed class SignalTypeWhitelistStrategy : ISignalAuthorizationStrategy
{
    public string Name => "SignalTypeWhitelist";
    public int Order => 100;

    public ValueTask<SignalAuthorizationResult> EvaluateAsync(
        SignalAuthorizationContext context,
        CancellationToken ct = default)
    {
        var type = (context.SignalType ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(type) || !SandboxSignalCatalog.KnownTypes.Contains(type))
        {
            return ValueTask.FromResult(SignalAuthorizationResult.Deny(
                "unknown_signal_type",
                $"Signal type \"{type}\" is not in the compiled safe catalog.",
                Name));
        }

        if (!context.Policy.AllowedTypes.Contains(type))
        {
            return ValueTask.FromResult(SignalAuthorizationResult.Deny(
                "signal_type_disabled",
                $"Signal type \"{type}\" is disabled by host or workspace policy.",
                Name));
        }

        return ValueTask.FromResult(SignalAuthorizationResult.Allow());
    }
}
