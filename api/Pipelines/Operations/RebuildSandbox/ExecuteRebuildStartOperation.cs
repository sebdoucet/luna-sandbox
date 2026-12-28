using Luna.NetCore.Pipeline;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Pipelines.Operations.RebuildSandbox;

[PipelineLifetime(ServiceLifetime.Scoped)]
public sealed class ExecuteRebuildStartOperation(
    IPipeline<StartSandboxBag> startPipeline,
    ISandboxRuntimeStateStore runtimeState) : IPipelineOperation<RebuildSandboxBag>
{
    public async ValueTask ExecuteAsync(PipelineContext<RebuildSandboxBag> context)
    {
        var bag = context.Payload;
        var cfg = bag.NormalizedConfig!;

        runtimeState.SetTransientState(cfg.WorkspaceId, "starting");
        if (bag.OnPhase is not null) await bag.OnPhase("starting");
        if (bag.OnOutput is not null) await bag.OnOutput("=== Starting rebuilt container ===");

        try
        {
            var startRes = await startPipeline.ExecuteAsync(
                new StartSandboxBag(cfg.WorkspaceId, cfg, bag.OnOutput),
                context.CancellationToken);

            if (!startRes.IsSuccess)
            {
                context.Fail(startRes.Error!.Value);
            }
        }
        finally
        {
            runtimeState.ClearTransientState(cfg.WorkspaceId);
        }
    }
}
