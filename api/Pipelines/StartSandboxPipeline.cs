using Luna.NetCore.Pipeline;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Pipelines.Operations.StartSandbox;

namespace LunaSandboxApi.Pipelines;

public static class StartSandboxPipeline
{
    public static IServiceCollection AddStartSandboxPipeline(this IServiceCollection services) =>
        services.AddPipeline<StartSandboxBag>("StartSandbox", pipeline => pipeline
            .Step<ResolveStartConfigOperation>("Resolve and validate sandbox configuration and host workspace path")
            .Step<EnsureSandboxImageOperation>("Ensure facet Docker image exists, building automatically if missing")
            .Step<InitializeSandboxVolumesOperation>("Initialize persistent per-facet Docker volumes")
            .Step<ReleasePortConflictsOperation>("Remove previous container and release conflicting sandbox ports")
            .Step<RunSandboxContainerOperation>("Launch sandbox container via Docker client")
            .Step<PersistStartRevisionOperation>("Record running sandbox revision in SQLite")
            .Step<SyncSandboxGitCredentialsOperation>("Sync configured Git identity and encrypted SSH key into running sandbox"));
}
