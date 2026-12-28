using Luna.NetCore.Pipeline;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Pipelines.Operations.Shared;

namespace LunaSandboxApi.Pipelines.Operations.RebuildSandbox;

[PipelineLifetime(ServiceLifetime.Singleton)]
public sealed class ValidateRebuildConfigOperation : IPipelineOperation<RebuildSandboxBag>
{
    public ValueTask ExecuteAsync(PipelineContext<RebuildSandboxBag> context)
    {
        var validated = SandboxHelpers.ValidateAndNormalizeConfig(context.Payload.WorkspaceId, context.Payload.RawConfig);
        if (!validated.IsSuccess)
        {
            context.Fail(validated.Error!.Value);
            return ValueTask.CompletedTask;
        }

        context.Payload.NormalizedConfig = validated.Value!;
        return ValueTask.CompletedTask;
    }
}
