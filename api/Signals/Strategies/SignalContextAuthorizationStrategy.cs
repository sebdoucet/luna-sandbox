using LunaSandboxApi.Models;

namespace LunaSandboxApi.Signals.Strategies;

public sealed class SignalContextAuthorizationStrategy : ISignalAuthorizationStrategy
{
    public string Name => "SignalContextAuthorization";
    public int Order => 200;

    public ValueTask<SignalAuthorizationResult> EvaluateAsync(
        SignalAuthorizationContext context,
        CancellationToken ct = default)
    {
        if (string.Equals(context.SignalType, SandboxSignalCatalog.StageReady, StringComparison.OrdinalIgnoreCase))
        {
            var isWorkitem = string.Equals(context.Folder, "workitem", StringComparison.OrdinalIgnoreCase);
            var hasStageContext = !string.IsNullOrWhiteSpace(context.SessionContext?.WorkitemId)
                && !string.IsNullOrWhiteSpace(context.SessionContext?.StageId);

            if (!isWorkitem || !hasStageContext)
            {
                return ValueTask.FromResult(SignalAuthorizationResult.Deny(
                    "invalid_session_context",
                    "Signal \"stage.ready\" is only authorized for workitem sessions with a verified workitemId and stageId.",
                    Name));
            }
        }

        return ValueTask.FromResult(SignalAuthorizationResult.Allow());
    }
}
