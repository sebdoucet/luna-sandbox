using Luna.NetCore.Pipeline;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Pipelines.Operations.Shared;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Pipelines.Operations.RebuildSandbox;

[PipelineLifetime(ServiceLifetime.Singleton)]
public sealed class StopExistingContainerOperation(
    IDockerClientRepository docker,
    ISandboxSessionRepository sessions,
    ISandboxRuntimeStateStore runtimeState) : IPipelineOperation<RebuildSandboxBag>
{
    public async ValueTask ExecuteAsync(PipelineContext<RebuildSandboxBag> context)
    {
        var bag = context.Payload;
        var cfg = bag.NormalizedConfig!;

        runtimeState.SetTransientState(cfg.WorkspaceId, "stopping");
        if (bag.OnPhase is not null) await bag.OnPhase("stopping");
        if (bag.OnOutput is not null) await bag.OnOutput($"=== Stopping existing container for workspace {cfg.WorkspaceId} ===");

        await sessions.MarkAllWorkspaceSessionsExitedAsync(cfg.WorkspaceId, context.CancellationToken);
        runtimeState.RemoveBridgeAdminToken(cfg.WorkspaceId);

        var containerName = SandboxHelpers.GetContainerName(cfg.WorkspaceId);
        var res = await docker.RunAsync(["rm", "-f", containerName], null, context.CancellationToken);
        runtimeState.SetLastLog(cfg.WorkspaceId, res.Output);
    }
}
