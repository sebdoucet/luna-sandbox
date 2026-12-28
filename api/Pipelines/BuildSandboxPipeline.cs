using Luna.NetCore.Pipeline;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Pipelines.Operations.BuildSandbox;

namespace LunaSandboxApi.Pipelines;

public static class BuildSandboxPipeline
{
    public static IServiceCollection AddBuildSandboxPipeline(this IServiceCollection services) =>
        services.AddPipeline<BuildSandboxBag>("BuildSandbox", pipeline => pipeline
            .Step<ValidateBuildConfigOperation>("Validate and normalize sandbox build configuration")
            .Step<ResolveDockerfilesOperation>("Resolve base and AI facet Dockerfiles and check buildx support")
            .Step<BuildBaseImageOperation>("Build sandbox base Docker image")
            .Step<BuildFacetImageOperation>("Build sandbox AI facet Docker image")
            .Step<PersistBuildRevisionOperation>("Record built sandbox revision in SQLite"));
}
