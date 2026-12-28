using Luna.NetCore.Pipeline;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Pipelines.Operations.StartSandbox;

[PipelineLifetime(ServiceLifetime.Scoped)]
public sealed class PersistStartRevisionOperation(
    ISandboxRevisionRepository revisions,
    ISandboxRuntimeStateStore runtimeState) : IPipelineOperation<StartSandboxBag>
{
    public async ValueTask ExecuteAsync(PipelineContext<StartSandboxBag> context)
    {
        var bag = context.Payload;
        var cfg = bag.NormalizedConfig!;
        var existing = await revisions.GetAsync(cfg.WorkspaceId, context.CancellationToken);

        bag.SavedRevision = await revisions.SaveAsync(new SandboxRevisionRecord(
            WorkspaceId: cfg.WorkspaceId,
            WorkspaceName: cfg.WorkspaceName,
            AppliedConfigVersion: existing?.AppliedConfigVersion ?? cfg.ConfigVersion,
            AiFacet: cfg.AiFacet,
            TerminalPort: cfg.TerminalPort,
            ContainerName: bag.ContainerName,
            ImageTag: bag.ImageTag,
            LastBuiltAtUtc: existing?.LastBuiltAtUtc ?? DateTime.UtcNow,
            LastStartedAtUtc: DateTime.UtcNow,
            LastAppliedConfig: cfg,
            BridgeAdminToken: runtimeState.GetBridgeAdminToken(cfg.WorkspaceId) ?? existing?.BridgeAdminToken,
            LastLog: runtimeState.GetLastLog(cfg.WorkspaceId) ?? existing?.LastLog), context.CancellationToken);
    }
}
