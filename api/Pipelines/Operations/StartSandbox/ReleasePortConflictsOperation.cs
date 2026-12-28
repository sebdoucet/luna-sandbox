using Luna.NetCore.Pipeline;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Pipelines.Operations.StartSandbox;

[PipelineLifetime(ServiceLifetime.Singleton)]
public sealed class ReleasePortConflictsOperation(IDockerClientRepository docker)
    : IPipelineOperation<StartSandboxBag>
{
    public async ValueTask ExecuteAsync(PipelineContext<StartSandboxBag> context)
    {
        var bag = context.Payload;
        var cfg = bag.NormalizedConfig!;
        var ct = context.CancellationToken;

        await docker.RunAsync(["rm", "-f", bag.ContainerName], null, ct);

        var ps = await docker.RunAsync(["ps", "--filter", $"publish={cfg.TerminalPort}", "--format", "{{.Names}}"], null, ct);
        if (ps.ExitCode != 0 || string.IsNullOrWhiteSpace(ps.Output)) return;

        var conflicting = ps.Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(n => n.Trim())
            .Where(n => n.StartsWith("luna-sandbox-", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(n, bag.ContainerName, StringComparison.OrdinalIgnoreCase));

        foreach (var name in conflicting)
        {
            if (bag.OnOutput is not null)
            {
                await bag.OnOutput($"=== Releasing port {cfg.TerminalPort} from previous sandbox container \"{name}\" ===");
            }
            await docker.RunAsync(["rm", "-f", name], null, ct);
        }
    }
}
