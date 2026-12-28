using Luna.NetCore.Pipeline;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Pipelines.Operations.BuildSandbox;

[PipelineLifetime(ServiceLifetime.Scoped)]
public sealed class PersistBuildRevisionOperation(
    ISandboxRevisionRepository revisions,
    ISandboxRuntimeStateStore runtimeState) : IPipelineOperation<BuildSandboxBag>
{
    public async ValueTask ExecuteAsync(PipelineContext<BuildSandboxBag> context)
    {
        var bag = context.Payload;
        var cfg = bag.NormalizedConfig!;

        try
        {
            var doneLine = $"=== Build Complete (recorded revision v{cfg.ConfigVersion}) ===";
            bag.LogBuffer.AppendLine(doneLine);
            var fullLog = bag.LogBuffer.ToString();

            var existing = await revisions.GetAsync(cfg.WorkspaceId, context.CancellationToken);
            bag.SavedRevision = await revisions.SaveAsync(new SandboxRevisionRecord(
                WorkspaceId: cfg.WorkspaceId,
                WorkspaceName: cfg.WorkspaceName,
                AppliedConfigVersion: cfg.ConfigVersion,
                AiFacet: cfg.AiFacet,
                TerminalPort: cfg.TerminalPort,
                ContainerName: bag.ContainerName,
                ImageTag: bag.FacetImageTag,
                LastBuiltAtUtc: DateTime.UtcNow,
                LastStartedAtUtc: existing?.LastStartedAtUtc,
                LastAppliedConfig: cfg,
                BridgeAdminToken: existing?.BridgeAdminToken ?? runtimeState.GetBridgeAdminToken(cfg.WorkspaceId),
                LastLog: fullLog), context.CancellationToken);

            runtimeState.SetLastLog(cfg.WorkspaceId, fullLog);
            if (bag.OnOutput is not null) await bag.OnOutput(doneLine);
        }
        finally
        {
            if (!bag.PreserveTransientState)
            {
                runtimeState.ClearTransientState(cfg.WorkspaceId);
            }
        }
    }
}
