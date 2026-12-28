using Luna.NetCore.Pipeline;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Pipelines.Operations.StartSandbox;

[PipelineLifetime(ServiceLifetime.Scoped)]
public sealed class EnsureSandboxImageOperation(
    IDockerClientRepository docker,
    ISandboxRevisionRepository revisions,
    IPipeline<BuildSandboxBag> buildPipeline) : IPipelineOperation<StartSandboxBag>
{
    public async ValueTask ExecuteAsync(PipelineContext<StartSandboxBag> context)
    {
        var bag = context.Payload;
        var cfg = bag.NormalizedConfig!;
        var ct = context.CancellationToken;

        var imgCheck = await docker.RunAsync(["image", "inspect", bag.ImageTag], null, ct);
        if (imgCheck.ExitCode != 0)
        {
            var buildRes = await buildPipeline.ExecuteAsync(new BuildSandboxBag(cfg.WorkspaceId, cfg, bag.OnOutput), ct);
            if (!buildRes.IsSuccess)
            {
                context.Fail(buildRes.Error!.Value);
                return;
            }
        }

        var currentRev = await revisions.GetAsync(cfg.WorkspaceId, ct);
        bag.EffectiveImageVersion = currentRev?.AppliedConfigVersion ?? cfg.ConfigVersion;
    }
}
