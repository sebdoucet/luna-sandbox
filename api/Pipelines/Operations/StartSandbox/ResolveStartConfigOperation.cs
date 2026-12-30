using Luna.NetCore.Pipeline;
using Luna.NetCore.Results;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Pipelines.Operations.Shared;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Pipelines.Operations.StartSandbox;

[PipelineLifetime(ServiceLifetime.Scoped)]
public sealed class ResolveStartConfigOperation(
    ISandboxRevisionRepository revisions,
    IDockerClientRepository docker) : IPipelineOperation<StartSandboxBag>
{
    public async ValueTask ExecuteAsync(PipelineContext<StartSandboxBag> context)
    {
        var bag = context.Payload;
        var idRes = SandboxHelpers.NormalizeWorkspaceId(bag.WorkspaceId);
        if (!idRes.IsSuccess)
        {
            context.Fail(idRes.Error!.Value);
            return;
        }

        var normalizedId = idRes.Value!;
        var stored = await revisions.GetAsync(normalizedId, context.CancellationToken);
        var effectiveConfig = bag.RequestedConfig ?? stored?.LastAppliedConfig;
        if (effectiveConfig is null)
        {
            context.Fail(LunaError.Validation($"Sandbox config payload is required to start workspace \"{normalizedId}\"."));
            return;
        }

        if (bag.RequestedConfig is not null
            && bag.RequestedConfig.Git is null
            && stored?.LastAppliedConfig?.Git is not null)
        {
            effectiveConfig = effectiveConfig with { Git = stored.LastAppliedConfig.Git };
        }

        var validated = SandboxHelpers.ValidateAndNormalizeConfig(normalizedId, effectiveConfig);
        if (!validated.IsSuccess)
        {
            context.Fail(validated.Error!.Value);
            return;
        }

        var cfg = validated.Value!;
        if (!docker.HostDirectoryExists(cfg.LocalPath))
        {
            context.Fail(LunaError.Internal($"Configured workspace path does not exist: {cfg.LocalPath}"));
            return;
        }

        var worktreesCfg = cfg.Worktrees ?? new SandboxWorktreesConfig();
        if (string.Equals(worktreesCfg.WorktreesMountMode, SandboxWorktreeMountModes.HostPath, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(worktreesCfg.HostWorktreesPath) || !docker.HostDirectoryExists(worktreesCfg.HostWorktreesPath))
            {
                context.Fail(LunaError.Validation($"Configured host worktrees path does not exist: {worktreesCfg.HostWorktreesPath}"));
                return;
            }

            bag.IsNamedWorktreesVolume = false;
            bag.WorktreesVolumeMount = $"{worktreesCfg.HostWorktreesPath}:/luna-worktrees";
        }
        else
        {
            bag.IsNamedWorktreesVolume = true;
            bag.WorktreesVolumeMount = $"{SandboxHelpers.GetWorktreesVolumeName(cfg.WorkspaceId)}:/luna-worktrees";
        }

        bag.NormalizedConfig = cfg;
        bag.ContainerName = SandboxHelpers.GetContainerName(cfg.WorkspaceId);
        bag.ImageTag = SandboxHelpers.GetFacetImageTag(cfg);
        bag.VolumeMounts =
        [
            $"luna-sandbox-{cfg.AiFacet}-gemini:/home/sandbox/.gemini",
            $"luna-sandbox-{cfg.AiFacet}-config:/home/sandbox/.config",
            $"luna-sandbox-{cfg.AiFacet}-local-share:/home/sandbox/.local/share",
            $"luna-sandbox-{cfg.AiFacet}-local-state:/home/sandbox/.local/state"
        ];
    }
}
