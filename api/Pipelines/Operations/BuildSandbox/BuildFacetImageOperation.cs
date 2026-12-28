using Luna.NetCore.Pipeline;
using Luna.NetCore.Results;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Pipelines.Operations.Shared;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Pipelines.Operations.BuildSandbox;

[PipelineLifetime(ServiceLifetime.Singleton)]
public sealed class BuildFacetImageOperation(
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

        await EmitAsync($"=== Building AI Facet Image ({bag.FacetImageTag}) ===");

        var args = new List<string> { "build" };
        if (bag.SupportsProgressPlain) args.Add("--progress=plain");
        args.AddRange([
            "-f", bag.FacetDockerfile,
            "-t", bag.FacetImageTag,
            "--label", $"luna.workspace.id={cfg.WorkspaceId}",
            "--label", $"luna.config.version={cfg.ConfigVersion}",
            "--build-arg", $"BASE_IMAGE={bag.BaseImageTag}"
        ]);

        if (!string.IsNullOrWhiteSpace(cfg.CliInstallCommand))
        {
            var argName = cfg.AiFacet == "antigravity" ? "AGY_INSTALL_CMD" : "CUSTOM_CLI_INSTALL_CMD";
            args.Add("--build-arg");
            args.Add($"{argName}={cfg.CliInstallCommand}");
        }

        args.Add(docker.DockerContextRoot);

        var res = await docker.RunAsync(args, EmitAsync, context.CancellationToken);
        if (res.ExitCode != 0)
        {
            var summary = SandboxHelpers.ExtractLastLines(res.Output, 4);
            var msg = $"Facet image build failed (exit {res.ExitCode}): {summary}";
            await EmitAsync($"ERROR: {msg}");
            if (!bag.PreserveTransientState) runtimeState.ClearTransientState(cfg.WorkspaceId);
            context.Fail(LunaError.Internal(msg));
        }
    }
}
