using Luna.NetCore.Pipeline;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Pipelines.Operations.RebuildSandbox;

[PipelineLifetime(ServiceLifetime.Scoped)]
public sealed class ExecuteRebuildBuildOperation(
    IPipeline<BuildSandboxBag> buildPipeline,
    ISandboxRuntimeStateStore runtimeState) : IPipelineOperation<RebuildSandboxBag>
{
    public async ValueTask ExecuteAsync(PipelineContext<RebuildSandboxBag> context)
    {
        var bag = context.Payload;
        var cfg = bag.NormalizedConfig!;

        runtimeState.SetTransientState(cfg.WorkspaceId, "building");
        if (bag.OnPhase is not null) await bag.OnPhase("building");
        if (bag.OnOutput is not null) await bag.OnOutput($"=== Rebuilding sandbox images for config v{cfg.ConfigVersion} ===");

        var buildRes = await buildPipeline.ExecuteAsync(
            new BuildSandboxBag(cfg.WorkspaceId, cfg, bag.OnOutput, preserveTransientState: true),
            context.CancellationToken);

        if (!buildRes.IsSuccess)
        {
            runtimeState.ClearTransientState(cfg.WorkspaceId);
            context.Fail(buildRes.Error!.Value);
        }
    }
}
