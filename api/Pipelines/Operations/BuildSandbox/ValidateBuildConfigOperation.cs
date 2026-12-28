using Luna.NetCore.Pipeline;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Pipelines.Operations.Shared;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Pipelines.Operations.BuildSandbox;

[PipelineLifetime(ServiceLifetime.Singleton)]
public sealed class ValidateBuildConfigOperation(ISandboxRuntimeStateStore runtimeState)
    : IPipelineOperation<BuildSandboxBag>
{
    public ValueTask ExecuteAsync(PipelineContext<BuildSandboxBag> context)
    {
        var bag = context.Payload;
        var validated = SandboxHelpers.ValidateAndNormalizeConfig(bag.WorkspaceId, bag.RawConfig);
        if (!validated.IsSuccess)
        {
            context.Fail(validated.Error!.Value);
            return ValueTask.CompletedTask;
        }

        var cfg = validated.Value!;
        bag.NormalizedConfig = cfg;
        bag.BaseImageTag = SandboxHelpers.GetBaseImageTag(cfg);
        bag.FacetImageTag = SandboxHelpers.GetFacetImageTag(cfg);
        bag.ContainerName = SandboxHelpers.GetContainerName(cfg.WorkspaceId);
        runtimeState.SetTransientState(cfg.WorkspaceId, "building");
        return ValueTask.CompletedTask;
    }
}
