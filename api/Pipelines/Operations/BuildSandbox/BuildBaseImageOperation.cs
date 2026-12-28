using Luna.NetCore.Pipeline;
using Luna.NetCore.Results;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Pipelines.Operations.Shared;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Pipelines.Operations.BuildSandbox;

[PipelineLifetime(ServiceLifetime.Singleton)]
public sealed class BuildBaseImageOperation(
    IDockerClientRepository docker,
    ISandboxRuntimeStateStore runtimeState) : IPipelineOperation<BuildSandboxBag>
{
    public async ValueTask ExecuteAsync(PipelineContext<BuildSandboxBag> context)
    {
        var bag = context.Payload;
        var cfg = bag.NormalizedConfig!;

        async Task EmitAsync(string line)
        {
            bag.LogBuffer.AppendLine(line);
            runtimeState.SetLastLog(cfg.WorkspaceId, bag.LogBuffer.ToString());
            if (bag.OnOutput is not null) await bag.OnOutput(line);
        }

        await EmitAsync($"=== Building Base Image ({bag.BaseImageTag}) for workspace {cfg.WorkspaceId} (config v{cfg.ConfigVersion}) ===");

        var args = new List<string> { "build" };
        if (bag.SupportsProgressPlain) args.Add("--progress=plain");
        args.AddRange([
            "-f", bag.BaseDockerfile,
            "-t", bag.BaseImageTag,
            "--build-arg", $"ENABLE_GIT={cfg.Features.Git.ToString().ToLowerInvariant()}",
            "--build-arg", $"ENABLE_NODE={cfg.Features.Node.ToString().ToLowerInvariant()}",
            "--build-arg", $"ENABLE_DOTNET={cfg.Features.Dotnet.ToString().ToLowerInvariant()}",
            "--build-arg", $"ENABLE_PYTHON={cfg.Features.Python.ToString().ToLowerInvariant()}",
            docker.DockerContextRoot
        ]);

        var res = await docker.RunAsync(args, EmitAsync, context.CancellationToken);
        if (res.ExitCode != 0)
        {
            var summary = SandboxHelpers.ExtractLastLines(res.Output, 4);
            var msg = $"Base image build failed (exit {res.ExitCode}): {summary}";
            await EmitAsync($"ERROR: {msg}");
            if (!bag.PreserveTransientState) runtimeState.ClearTransientState(cfg.WorkspaceId);
            context.Fail(LunaError.Internal(msg));
        }
    }
}
