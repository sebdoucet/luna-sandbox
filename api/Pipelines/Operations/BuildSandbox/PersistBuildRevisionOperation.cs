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
            var effectiveCfg = cfg.Git is null && existing?.LastAppliedConfig?.Git is not null
                ? cfg with { Git = existing.LastAppliedConfig.Git }
                : cfg;

            bag.SavedRevision = await revisions.SaveAsync(new SandboxRevisionRecord(
                WorkspaceId: effectiveCfg.WorkspaceId,
                WorkspaceName: effectiveCfg.WorkspaceName,
                AppliedConfigVersion: effectiveCfg.ConfigVersion,
                AiFacet: effectiveCfg.AiFacet,
                TerminalPort: effectiveCfg.TerminalPort,
                ContainerName: bag.ContainerName,
                ImageTag: bag.FacetImageTag,
                LastBuiltAtUtc: DateTime.UtcNow,
                LastStartedAtUtc: existing?.LastStartedAtUtc,
                LastAppliedConfig: effectiveCfg,
                BridgeAdminToken: existing?.BridgeAdminToken ?? runtimeState.GetBridgeAdminToken(effectiveCfg.WorkspaceId),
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
