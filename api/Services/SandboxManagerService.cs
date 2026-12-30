using Luna.NetCore.Http;
using Luna.NetCore.Pipeline;
using Luna.NetCore.Results;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Extensions;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Pipelines.Operations.Shared;
using LunaSandboxApi.Repositories;
using LunaSandboxApi.Signals;

namespace LunaSandboxApi.Services;

public sealed class SandboxManagerService(
    ISandboxRevisionRepository revisions,
    ISandboxSessionRepository sessions,
    ISandboxWorktreeRepository worktrees,
    IDockerClientRepository docker,
    ISandboxRuntimeStateStore runtimeState,
    ISandboxBridgeClient bridgeClient,
    ISandboxSignalRelayCoordinator signalRelay,
    ISignalSpamManager spamManager,
    ISandboxSignalStore signalStore,
    IPipeline<BuildSandboxBag> buildPipeline,
    IPipeline<StartSandboxBag> startPipeline,
    IPipeline<RebuildSandboxBag> rebuildPipeline,
    ISandboxSshKeyRepository? sshKeys = null)
{
    public LunaResult<IReadOnlyList<AiFacetDescriptorDto>> ListFacets()
    {
        IReadOnlyList<AiFacetDescriptor> facets =
        [
            new("antigravity", "Antigravity CLI (agy)", "agy --mode=auto --dangerously-skip-permissions", "Runs Google Antigravity CLI in sandboxed auto-mode."),
            new("generic", "Generic Linux / Custom AI CLI", "bash", "Base sandbox with shell + optional custom CLI install command.")
        ];
        IReadOnlyList<AiFacetDescriptorDto> dtos = facets.Select(f => f.ToDto()).ToList();
        return LunaResult<IReadOnlyList<AiFacetDescriptorDto>>.Success(dtos);
    }

    public async Task<LunaResult<DockerDiagnosticsDto>> GetDiagnosticsAsync(CancellationToken ct = default)
    {
        var versionRes = await docker.RunAsync(["--version"], null, ct);
        if (versionRes.ExitCode != 0)
        {
            return new DockerDiagnostics(
                DockerInstalled: false,
                DaemonReachable: false,
                Version: null,
                Message: "Docker CLI is not installed or not on PATH.",
                Hint: "Install Docker Engine (e.g. `sudo apt update && sudo apt install -y docker.io && sudo usermod -aG docker $USER`) and restart your shell.").ToDto();
        }

        var version = versionRes.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        var infoRes = await docker.RunAsync(["info", "--format", "{{.ServerVersion}}"], null, ct);
        if (infoRes.ExitCode != 0)
        {
            var errText = infoRes.Output.Trim();
            var isPerm = errText.Contains("permission denied", StringComparison.OrdinalIgnoreCase);
            return new DockerDiagnostics(
                DockerInstalled: true,
                DaemonReachable: false,
                Version: version,
                Message: isPerm
                    ? "Docker daemon socket permission denied for current user."
                    : $"Docker daemon is not reachable: {errText}",
                Hint: isPerm
                    ? "Run `sudo usermod -aG docker $USER` and log out/in (or run `newgrp docker`)."
                    : "Start the Docker service with `sudo systemctl start docker`.").ToDto();
        }

        return new DockerDiagnostics(true, true, version, null, null).ToDto();
    }

    public async Task<LunaResult<IReadOnlyList<SandboxRuntimeStatusDto>>> ListStatusesAsync(CancellationToken ct = default)
    {
        var tracked = await revisions.GetAllAsync(ct);
        var results = new List<SandboxRuntimeStatusDto>(tracked.Count);
        foreach (var rev in tracked)
        {
            var status = await GetStatusInternalAsync(rev.WorkspaceId, ct);
            results.Add(status.ToDto());
        }
        return LunaResult<IReadOnlyList<SandboxRuntimeStatusDto>>.Success(results);
    }

    public async Task<LunaResult<SandboxRuntimeStatusDto>> GetStatusAsync(string workspaceId, CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;

        var status = await GetStatusInternalAsync(idRes.Value!, ct);
        return status.ToDto();
    }

    public async Task<LunaResult<SandboxRuntimeConfigDto>> GetStoredConfigAsync(string workspaceId, CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;

        var rev = await revisions.GetAsync(idRes.Value!, ct);
        return rev?.LastAppliedConfig is not null
            ? rev.LastAppliedConfig.ToDto()
            : LunaError.NotFound($"No stored sandbox configuration for workspace \"{workspaceId}\".");
    }

    public Task<SandboxRevisionRecord?> GetRevisionAsync(string workspaceId, CancellationToken ct = default) =>
        revisions.GetAsync(workspaceId, ct);

    public async Task<LunaResult<SandboxRuntimeStatusDto>> BuildAsync(
        string workspaceId,
        SandboxRuntimeConfigDto configDto,
        Func<string, Task>? onOutput = null,
        CancellationToken ct = default)
    {
        var res = await buildPipeline.ExecuteAsync(new BuildSandboxBag(workspaceId, configDto.FromDto(), onOutput), ct);
        if (!res.IsSuccess) return res.Error!.Value;

        var status = await GetStatusInternalAsync(res.Payload.NormalizedConfig!.WorkspaceId, ct);
        return status.ToDto();
    }

    public async Task<LunaResult<SandboxRuntimeStatusDto>> StartAsync(
        string workspaceId,
        SandboxRuntimeConfigDto? configDto = null,
        Func<string, Task>? onOutput = null,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (idRes.IsSuccess) bridgeClient.InvalidateHealthCache(idRes.Value!);

        var res = await startPipeline.ExecuteAsync(
            new StartSandboxBag(workspaceId, configDto?.FromDto(), onOutput),
            ct);
        if (!res.IsSuccess) return res.Error!.Value;

        var normalizedId = res.Payload.NormalizedConfig!.WorkspaceId;
        bridgeClient.InvalidateHealthCache(normalizedId);
        var status = await GetStatusInternalAsync(normalizedId, ct);
        return status.ToDto();
    }

    public async Task<LunaResult<SandboxRuntimeStatusDto>> StopAsync(string workspaceId, CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;

        var normalizedId = idRes.Value!;
        bridgeClient.InvalidateHealthCache(normalizedId);
        signalRelay.NotifySandboxStopped(normalizedId);
        await sessions.MarkAllWorkspaceSessionsExitedAsync(normalizedId, ct);
        runtimeState.RemoveBridgeAdminToken(normalizedId);
        var res = await docker.RunAsync(["rm", "-f", SandboxHelpers.GetContainerName(normalizedId)], null, ct);
        runtimeState.SetLastLog(normalizedId, res.Output);

        var status = await GetStatusInternalAsync(normalizedId, ct);
        return status.ToDto();
    }

    public async Task<LunaResult> RemoveAsync(string workspaceId, CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;

        var normalizedId = idRes.Value!;
        bridgeClient.InvalidateHealthCache(normalizedId);
        signalRelay.NotifySandboxStopped(normalizedId);
        spamManager.ClearWorkspace(normalizedId);
        signalStore.ClearWorkspace(normalizedId);
        await sessions.DeleteWorkspaceSessionsAsync(normalizedId, ct);
        await worktrees.DeleteWorkspaceWorktreesAsync(normalizedId, ct);
        if (sshKeys is not null)
        {
            await sshKeys.DeleteAsync(normalizedId, ct);
        }
        runtimeState.RemoveBridgeAdminToken(normalizedId);
        // Intentionally removes only the container (never the named Docker worktrees volume luna-worktrees-<wsId>)
        await docker.RunAsync(["rm", "-f", SandboxHelpers.GetContainerName(normalizedId)], null, ct);
        await revisions.RemoveAsync(normalizedId, ct);
        runtimeState.RemoveLastLog(normalizedId);
        return LunaResult.Success();
    }

    public async Task<LunaResult<SandboxRuntimeStatusDto>> RebuildAsync(
        string workspaceId,
        SandboxRuntimeConfigDto configDto,
        Func<string, Task>? onOutput = null,
        Func<string, Task>? onPhase = null,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (idRes.IsSuccess) bridgeClient.InvalidateHealthCache(idRes.Value!);

        var res = await rebuildPipeline.ExecuteAsync(
            new RebuildSandboxBag(workspaceId, configDto.FromDto(), onOutput, onPhase),
            ct);
        if (!res.IsSuccess) return res.Error!.Value;

        var normalizedId = res.Payload.NormalizedConfig!.WorkspaceId;
        bridgeClient.InvalidateHealthCache(normalizedId);
        var status = await GetStatusInternalAsync(normalizedId, ct);
        if (onOutput is not null)
        {
            await onOutput($"=== Container running ({status.ContainerName}, revision v{status.AppliedConfigVersion}) ===");
        }
        return status.ToDto();
    }

    public async Task StreamRebuildAsync(
        string workspaceId,
        SandboxRuntimeConfigDto configDto,
        LunaSseWriter writer,
        CancellationToken ct)
    {
        var result = await RebuildAsync(
            workspaceId,
            configDto,
            line => writer.WriteEventAsync(new { type = "log", line }, ct),
            phase => writer.WriteEventAsync(new { type = "phase", phase }, ct),
            ct);

        if (result.IsSuccess)
        {
            await writer.WriteEventAsync(new { type = "done", status = result.Value }, ct);
        }
        else
        {
            await writer.WriteEventAsync(new { type = "error", message = result.Error!.Value.Message }, ct);
        }
    }

    public async Task<LunaResult<ContainerLogsDto>> GetContainerLogsAsync(string workspaceId, CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;

        var normalizedId = idRes.Value!;
        var res = await docker.RunAsync(["logs", "--tail", "200", SandboxHelpers.GetContainerName(normalizedId)], null, ct);
        var logs = res.ExitCode == 0
            ? res.Output
            : runtimeState.GetLastLog(normalizedId) ?? "Container is not running.";
        return new ContainerLogsDto(logs);
    }

    private async Task<SandboxRuntimeStatus> GetStatusInternalAsync(string normalizedId, CancellationToken ct)
    {
        var rev = await revisions.GetAsync(normalizedId, ct);
        var containerName = rev?.ContainerName ?? SandboxHelpers.GetContainerName(normalizedId);
        var imageTag = rev?.ImageTag ?? string.Empty;

        var transient = runtimeState.GetTransientState(normalizedId);
        if (transient is not null)
        {
            return new SandboxRuntimeStatus(
                WorkspaceId: normalizedId,
                Status: transient,
                ContainerName: containerName,
                ImageTag: imageTag,
                AppliedConfigVersion: rev?.AppliedConfigVersion,
                RunningConfigVersion: null,
                TerminalPort: rev?.TerminalPort,
                AiFacet: rev?.AiFacet,
                LastLog: runtimeState.GetLastLog(normalizedId),
                LastBuiltAtUtc: rev?.LastBuiltAtUtc,
                LastStartedAtUtc: rev?.LastStartedAtUtc,
                UpdatedAtUtc: DateTime.UtcNow);
        }

        var (state, runningVersion) = await InspectContainerAsync(containerName, ct);

        var fsSupported = false;
        var worktreesSupported = false;
        var gitOpsSupported = false;
        string? bridgeVersion = null;
        string? worktreesDir = null;
        var bridgeUpgradeRequired = false;

        if (string.Equals(state, "running", StringComparison.OrdinalIgnoreCase) && rev?.TerminalPort is > 0)
        {
            var health = await bridgeClient.ProbeHealthAsync(normalizedId, rev.TerminalPort, ct: ct);
            if (health is not null)
            {
                fsSupported = health.FsSupported;
                worktreesSupported = health.WorktreesSupported;
                gitOpsSupported = health.GitOpsSupported;
                bridgeVersion = health.BridgeVersion;
                worktreesDir = health.WorktreesDir;
                bridgeUpgradeRequired = health.Ok
                    && (!health.FsSupported || !health.WorktreesSupported || !health.GitOpsSupported);
            }
        }

        return new SandboxRuntimeStatus(
            WorkspaceId: normalizedId,
            Status: state,
            ContainerName: containerName,
            ImageTag: imageTag,
            AppliedConfigVersion: rev?.AppliedConfigVersion ?? runningVersion,
            RunningConfigVersion: runningVersion,
            TerminalPort: rev?.TerminalPort,
            AiFacet: rev?.AiFacet,
            LastLog: runtimeState.GetLastLog(normalizedId),
            LastBuiltAtUtc: rev?.LastBuiltAtUtc,
            LastStartedAtUtc: rev?.LastStartedAtUtc,
            UpdatedAtUtc: DateTime.UtcNow,
            FsSupported: fsSupported,
            WorktreesSupported: worktreesSupported,
            BridgeVersion: bridgeVersion,
            BridgeUpgradeRequired: bridgeUpgradeRequired,
            WorktreesDir: worktreesDir,
            GitOpsSupported: gitOpsSupported);
    }

    private async Task<(string State, int? RunningConfigVersion)> InspectContainerAsync(string containerName, CancellationToken ct)
    {
        var res = await docker.RunAsync(
            ["inspect", "-f", "{{.State.Status}}|{{index .Config.Labels \"luna.config.version\"}}", containerName],
            null,
            ct);
        if (res.ExitCode != 0) return ("stopped", null);

        var parts = res.Output.Trim().Split('|');
        var status = parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0])
            ? parts[0].Trim().ToLowerInvariant()
            : "stopped";
        int? runningVer = parts.Length > 1 && int.TryParse(parts[1].Trim(), out var parsed)
            ? parsed
            : null;
        return (status, runningVer);
    }
}
