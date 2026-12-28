using Luna.NetCore.Pipeline;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Pipelines.Operations.RebuildSandbox;

namespace LunaSandboxApi.Pipelines;

public static class RebuildSandboxPipeline
{
    public static IServiceCollection AddRebuildSandboxPipeline(this IServiceCollection services) =>
        services.AddPipeline<RebuildSandboxBag>("RebuildSandbox", pipeline => pipeline
            .Step<ValidateRebuildConfigOperation>("Validate rebuild sandbox configuration")
            .Step<StopExistingContainerOperation>("Stop and remove existing sandbox container")
            .Step<ExecuteRebuildBuildOperation>("Rebuild sandbox base and facet Docker images")
            .Step<ExecuteRebuildStartOperation>("Start newly built sandbox container"));
}
