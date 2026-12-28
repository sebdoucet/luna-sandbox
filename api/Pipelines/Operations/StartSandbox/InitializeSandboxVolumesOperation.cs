using Luna.NetCore.Pipeline;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Pipelines.Operations.StartSandbox;

[PipelineLifetime(ServiceLifetime.Singleton)]
public sealed class InitializeSandboxVolumesOperation(IDockerClientRepository docker)
    : IPipelineOperation<StartSandboxBag>
{
    public async ValueTask ExecuteAsync(PipelineContext<StartSandboxBag> context)
    {
        var bag = context.Payload;
        var initArgs = new List<string> { "run", "--rm", "--user", "0:0" };
        foreach (var vol in bag.VolumeMounts)
        {
            initArgs.AddRange(["-v", vol]);
        }
        initArgs.Add(bag.ImageTag);
        initArgs.AddRange([
            "sh", "-c",
            "mkdir -p /home/sandbox/.gemini/antigravity-cli /home/sandbox/.config /home/sandbox/.local/share /home/sandbox/.local/state && " +
            "if [ ! -f /home/sandbox/.gemini/antigravity-cli/settings.json ]; then printf '{\"agentMode\":\"auto\"}\\n' > /home/sandbox/.gemini/antigravity-cli/settings.json; fi && " +
            "chown -R 1000:1000 /home/sandbox/.gemini /home/sandbox/.config /home/sandbox/.local/share /home/sandbox/.local/state"
        ]);

        await docker.RunAsync(initArgs, bag.OnOutput, context.CancellationToken);
    }
}
