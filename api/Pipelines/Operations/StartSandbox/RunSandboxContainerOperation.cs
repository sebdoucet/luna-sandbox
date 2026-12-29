using System.Security.Cryptography;
using Luna.NetCore.Pipeline;
using Luna.NetCore.Results;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Repositories;
using LunaSandboxApi.Services;
using Microsoft.Extensions.Options;

namespace LunaSandboxApi.Pipelines.Operations.StartSandbox;

[PipelineLifetime(ServiceLifetime.Singleton)]
public sealed class RunSandboxContainerOperation(
    IDockerClientRepository docker,
    ISandboxRuntimeStateStore runtimeState,
    ISandboxSignalRelayCoordinator signalRelay,
    IOptions<SandboxSignalOptions> signalOptions) : IPipelineOperation<StartSandboxBag>
{
    public async ValueTask ExecuteAsync(PipelineContext<StartSandboxBag> context)
    {
        var bag = context.Payload;
        var cfg = bag.NormalizedConfig!;

        // Generate a fresh per-container host admin token (bridge deletes this from spawned PTY child env)
        var bridgeAdminToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

        IEnumerable<string>? wsSubset = null;
        if (cfg.ExtraEnv is not null
            && cfg.ExtraEnv.TryGetValue("LUNA_ALLOWED_TERMINAL_SIGNALS", out var rawSubset)
            && !string.IsNullOrWhiteSpace(rawSubset))
        {
            wsSubset = rawSubset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        var effectiveAllowedSignals = string.Join(
            ",",
            SandboxSignalCatalog.IntersectAllowed(signalOptions.Value.AllowedTypes, wsSubset)
                .OrderBy(x => x, StringComparer.Ordinal));

        var mountMode = string.IsNullOrWhiteSpace(cfg.Worktrees?.WorktreesMountMode)
            ? SandboxWorktreeMountModes.Volume
            : cfg.Worktrees.WorktreesMountMode;

        var runArgs = new List<string>
        {
            "run", "-d",
            "--name", bag.ContainerName,
            "--label", $"luna.workspace.id={cfg.WorkspaceId}",
            "--label", $"luna.config.version={bag.EffectiveImageVersion}",
            "--label", $"luna.worktrees.mode={mountMode}",
            "--add-host", "host.docker.internal:host-gateway",
            "-p", $"127.0.0.1:{cfg.TerminalPort}:7681",
            "-v", $"{cfg.LocalPath}:/workspace",
            "-e", $"LUNA_BRIDGE_ADMIN_TOKEN={bridgeAdminToken}",
            "-e", $"LUNA_ALLOWED_TERMINAL_SIGNALS={effectiveAllowedSignals}",
            "-e", "LUNA_WORKTREES_DIR=/luna-worktrees"
        };

        if (!string.IsNullOrWhiteSpace(bag.WorktreesVolumeMount))
        {
            runArgs.AddRange(["-v", bag.WorktreesVolumeMount]);
        }

        foreach (var vol in bag.VolumeMounts)
        {
            runArgs.AddRange(["-v", vol]);
        }

        if (cfg.Proxy.Enabled)
        {
            if (!string.IsNullOrWhiteSpace(cfg.Proxy.HttpProxy))
            {
                runArgs.AddRange(["-e", $"HTTP_PROXY={cfg.Proxy.HttpProxy}", "-e", $"http_proxy={cfg.Proxy.HttpProxy}"]);
            }
            if (!string.IsNullOrWhiteSpace(cfg.Proxy.HttpsProxy))
            {
                runArgs.AddRange(["-e", $"HTTPS_PROXY={cfg.Proxy.HttpsProxy}", "-e", $"https_proxy={cfg.Proxy.HttpsProxy}"]);
            }
            if (!string.IsNullOrWhiteSpace(cfg.Proxy.NoProxy))
            {
                runArgs.AddRange(["-e", $"NO_PROXY={cfg.Proxy.NoProxy}", "-e", $"no_proxy={cfg.Proxy.NoProxy}"]);
            }
        }

        if (cfg.ExtraEnv is not null)
        {
            foreach (var (k, v) in cfg.ExtraEnv)
            {
                if (string.IsNullOrWhiteSpace(k)
                    || string.Equals(k, "LUNA_BRIDGE_ADMIN_TOKEN", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, "LUNA_ALLOWED_TERMINAL_SIGNALS", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, "LUNA_WORKTREES_DIR", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                runArgs.AddRange(["-e", $"{k}={v}"]);
            }
        }

        runArgs.Add(bag.ImageTag);

        var res = await docker.RunAsync(runArgs, bag.OnOutput, context.CancellationToken);
        runtimeState.SetLastLog(cfg.WorkspaceId, res.Output);
        if (res.ExitCode != 0)
        {
            context.Fail(LunaError.Internal($"Failed to start container \"{bag.ContainerName}\": {res.Output}"));
            return;
        }

        runtimeState.SetBridgeAdminToken(cfg.WorkspaceId, bridgeAdminToken);
        signalRelay.NotifySandboxStarted(cfg.WorkspaceId, cfg.TerminalPort, bridgeAdminToken);
    }
}
