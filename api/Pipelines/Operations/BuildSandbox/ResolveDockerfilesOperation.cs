using Luna.NetCore.Pipeline;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Pipelines.Operations.BuildSandbox;

[PipelineLifetime(ServiceLifetime.Singleton)]
public sealed class ResolveDockerfilesOperation(IDockerClientRepository docker)
    : IPipelineOperation<BuildSandboxBag>
{
    public async ValueTask ExecuteAsync(PipelineContext<BuildSandboxBag> context)
    {
        var bag = context.Payload;
        var cfg = bag.NormalizedConfig!;

        (bag.BaseDockerfile, bag.FacetDockerfile) = docker.ResolveDockerfiles(cfg.AiFacet);
        var buildxCheck = await docker.RunAsync(["buildx", "version"], null, context.CancellationToken);
        bag.SupportsProgressPlain = buildxCheck.ExitCode == 0;
    }
}
