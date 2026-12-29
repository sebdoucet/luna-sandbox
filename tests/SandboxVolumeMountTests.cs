using System.Net;
using Luna.NetCore.Pipeline;
using Luna.NetCore.Results;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Pipelines.Operations.Shared;
using LunaSandboxApi.Pipelines.Operations.StartSandbox;
using LunaSandboxApi.Repositories;
using LunaSandboxApi.Services;
using LunaSandboxApi.Signals;
using Microsoft.Extensions.Options;
using Xunit;

namespace LunaSandboxApi.Tests;

public sealed class SandboxVolumeMountTests
{
    private static SandboxRuntimeConfig MakeConfig(
        string workspaceId = "WS_Alpha/01",
        string localPath = "/srv/workspaces/alpha",
        SandboxWorktreesConfig? worktrees = null,
        IReadOnlyList<string>? rootFolders = null,
        Dictionary<string, string>? extraEnv = null) => new(
            WorkspaceId: workspaceId,
            WorkspaceName: "Alpha",
            LocalPath: localPath,
            ConfigVersion: 2,
            AiFacet: "antigravity",
            CliInstallCommand: null,
            Features: new SandboxFeatures(),
            Proxy: new SandboxProxyConfig(),
            TerminalPort: 7690,
            ExtraEnv: extraEnv,
            Worktrees: worktrees,
            RootFolders: rootFolders);

    [Fact]
    public async Task DefaultVolumeMode_MountsNamedWorktreesVolume_InitializesNonRecursively_AndProtectsEnvVar()
    {
        var docker = new RecordingDockerClient(existingDirs: ["/srv/workspaces/alpha"]);
        var revisions = new InMemoryRevisionRepo();
        var runtimeState = new InMemorySandboxRuntimeStateStore();
        var relay = new NoopRelayCoordinator();
        var sigOpts = Options.Create(new SandboxSignalOptions());

        var cfg = MakeConfig(
            workspaceId: "WS_Alpha/01",
            extraEnv: new Dictionary<string, string>
            {
                ["LUNA_WORKTREES_DIR"] = "/evil/override",
                ["LUNA_BRIDGE_ADMIN_TOKEN"] = "evil-token",
                ["CUSTOM_VAR"] = "ok-value"
            });

        var bag = new StartSandboxBag("WS_Alpha/01", cfg);
        var ctx = new PipelineContext<StartSandboxBag>("StartSandbox", bag, CancellationToken.None);

        // 1. ResolveStartConfigOperation
        var resolveOp = new ResolveStartConfigOperation(revisions, docker);
        await resolveOp.ExecuteAsync(ctx);
        Assert.False(ctx.IsAborted);
        Assert.True(bag.IsNamedWorktreesVolume);
        Assert.Equal("luna-worktrees-ws_alpha-01:/luna-worktrees", bag.WorktreesVolumeMount);
        Assert.Equal(SandboxWorktreeMountModes.Volume, bag.NormalizedConfig!.Worktrees!.WorktreesMountMode);

        // 2. InitializeSandboxVolumesOperation
        var initOp = new InitializeSandboxVolumesOperation(docker);
        await initOp.ExecuteAsync(ctx);
        var initCall = Assert.Single(docker.Commands);
        Assert.Contains("luna-worktrees-ws_alpha-01:/luna-worktrees", initCall);
        var script = initCall.Last();
        Assert.Contains("mkdir -p /luna-worktrees/.luna-meta && chown 1000:1000 /luna-worktrees /luna-worktrees/.luna-meta", script);
        Assert.DoesNotContain("chown -R 1000:1000 /luna-worktrees", script);

        // 3. RunSandboxContainerOperation
        bag.EffectiveImageVersion = 2;
        var runOp = new RunSandboxContainerOperation(docker, runtimeState, relay, sigOpts);
        await runOp.ExecuteAsync(ctx);
        Assert.False(ctx.IsAborted);

        Assert.Equal(2, docker.Commands.Count);
        var runArgs = docker.Commands[1];
        Assert.Contains("/srv/workspaces/alpha:/workspace", runArgs);
        Assert.Contains("luna-worktrees-ws_alpha-01:/luna-worktrees", runArgs);
        Assert.Contains("luna.worktrees.mode=volume", runArgs);
        Assert.Contains("LUNA_WORKTREES_DIR=/luna-worktrees", runArgs);
        Assert.DoesNotContain("LUNA_WORKTREES_DIR=/evil/override", runArgs);
        Assert.Contains("CUSTOM_VAR=ok-value", runArgs);
        Assert.Contains(runArgs, a => a.StartsWith("LUNA_BRIDGE_ADMIN_TOKEN=", StringComparison.Ordinal) && a != "LUNA_BRIDGE_ADMIN_TOKEN=evil-token");
    }

    [Fact]
    public async Task HostPathMode_MountsHostDirectoryWithoutChown_AndRejectsInvalidOrOverlappingPaths()
    {
        var docker = new RecordingDockerClient(existingDirs: ["/srv/workspaces/alpha", "/srv/worktrees/alpha"]);
        var revisions = new InMemoryRevisionRepo();
        var runtimeState = new InMemorySandboxRuntimeStateStore();
        var relay = new NoopRelayCoordinator();
        var sigOpts = Options.Create(new SandboxSignalOptions());

        var validCfg = MakeConfig(
            workspaceId: "alpha",
            localPath: "/srv/workspaces/alpha",
            worktrees: new SandboxWorktreesConfig(
                WorktreesMountMode: SandboxWorktreeMountModes.HostPath,
                HostWorktreesPath: "/srv/worktrees/alpha"));

        var bag = new StartSandboxBag("alpha", validCfg);
        var ctx = new PipelineContext<StartSandboxBag>("StartSandbox", bag, CancellationToken.None);

        await new ResolveStartConfigOperation(revisions, docker).ExecuteAsync(ctx);
        Assert.False(ctx.IsAborted);
        Assert.False(bag.IsNamedWorktreesVolume);
        Assert.Equal("/srv/worktrees/alpha:/luna-worktrees", bag.WorktreesVolumeMount);

        // InitializeSandboxVolumesOperation MUST NOT mount or chown host directory
        await new InitializeSandboxVolumesOperation(docker).ExecuteAsync(ctx);
        var initArgs = Assert.Single(docker.Commands);
        Assert.DoesNotContain("/srv/worktrees/alpha:/luna-worktrees", initArgs);
        Assert.DoesNotContain("/luna-worktrees", initArgs.Last());

        // RunSandboxContainerOperation mounts host path and sets mode label
        bag.EffectiveImageVersion = 2;
        await new RunSandboxContainerOperation(docker, runtimeState, relay, sigOpts).ExecuteAsync(ctx);
        var runArgs = docker.Commands[1];
        Assert.Contains("/srv/worktrees/alpha:/luna-worktrees", runArgs);
        Assert.Contains("luna.worktrees.mode=host-path", runArgs);
        Assert.Contains("LUNA_WORKTREES_DIR=/luna-worktrees", runArgs);

        // Validation failure cases
        var invalidCases = new[]
        {
            new SandboxWorktreesConfig(WorktreesMountMode: "invalid-mode"),
            new SandboxWorktreesConfig(WorktreesMountMode: "host-path", HostWorktreesPath: null),
            new SandboxWorktreesConfig(WorktreesMountMode: "host-path", HostWorktreesPath: "relative/worktrees"),
            new SandboxWorktreesConfig(WorktreesMountMode: "host-path", HostWorktreesPath: "/srv/worktrees/../escape"),
            new SandboxWorktreesConfig(WorktreesMountMode: "host-path", HostWorktreesPath: "/srv/workspaces/alpha"),
            new SandboxWorktreesConfig(WorktreesMountMode: "host-path", HostWorktreesPath: "/srv/workspaces/alpha/sub"),
            new SandboxWorktreesConfig(WorktreesMountMode: "host-path", HostWorktreesPath: "/srv/workspaces"),
            new SandboxWorktreesConfig(WorktreesMountMode: "host-path", HostWorktreesPath: "/"),
            new SandboxWorktreesConfig(WorktreesMountMode: "host-path", HostWorktreesPath: "/srv/worktrees/alpha:ro")
        };

        foreach (var badWt in invalidCases)
        {
            var res = SandboxHelpers.ValidateAndNormalizeConfig("alpha", MakeConfig("alpha", "/srv/workspaces/alpha", badWt));
            Assert.False(res.IsSuccess, $"Expected validation error for mode={badWt.WorktreesMountMode}, path={badWt.HostWorktreesPath}");
        }

        // Missing host directory on disk fails ResolveStartConfigOperation
        var missingCfg = MakeConfig(
            workspaceId: "alpha",
            localPath: "/srv/workspaces/alpha",
            worktrees: new SandboxWorktreesConfig(WorktreesMountMode: "host-path", HostWorktreesPath: "/srv/missing-dir"));
        var missingBag = new StartSandboxBag("alpha", missingCfg);
        var missingCtx = new PipelineContext<StartSandboxBag>("StartSandbox", missingBag, CancellationToken.None);
        await new ResolveStartConfigOperation(revisions, docker).ExecuteAsync(missingCtx);
        Assert.True(missingCtx.IsAborted);
        Assert.NotNull(missingCtx.Error);

        // RootFolders normalization & validation
        var normalizedFolders = SandboxHelpers.ValidateAndNormalizeConfig(
            "alpha",
            MakeConfig("alpha", "/srv/workspaces/alpha", rootFolders: ["luna/", "aster-js", "luna", "  "]));
        Assert.True(normalizedFolders.IsSuccess);
        Assert.Equal(["luna", "aster-js"], normalizedFolders.Value!.RootFolders!);

        Assert.False(SandboxHelpers.ValidateAndNormalizeConfig("alpha", MakeConfig("alpha", "/srv/workspaces/alpha", rootFolders: ["/abs"])).IsSuccess);
        Assert.False(SandboxHelpers.ValidateAndNormalizeConfig("alpha", MakeConfig("alpha", "/srv/workspaces/alpha", rootFolders: ["../escape"])).IsSuccess);
    }

    [Fact]
    public async Task RemoveAsync_RemovesContainerAndSqliteCache_NeverDeletesWorktreesDockerVolume()
    {
        var docker = new RecordingDockerClient();
        var revisions = new InMemoryRevisionRepo();
        var sessions = new NoopSessionRepo();
        var worktrees = new TrackingWorktreeRepo();
        var runtimeState = new InMemorySandboxRuntimeStateStore();
        var bridgeClient = new StubBridgeClient();
        var relay = new NoopRelayCoordinator();
        var sigOpts = Options.Create(new SandboxSignalOptions());
        var spam = new SandboxSignalSpamManager(sigOpts);
        var signalStore = new InMemorySandboxSignalStore(sigOpts);

        await revisions.SaveAsync(new SandboxRevisionRecord(
            WorkspaceId: "ws-keep-vol",
            WorkspaceName: "Keep Volume",
            AppliedConfigVersion: 1,
            AiFacet: "antigravity",
            TerminalPort: 7691,
            ContainerName: "luna-sandbox-ws-keep-vol",
            ImageTag: "luna-sandbox-antigravity:ws-keep-vol",
            LastBuiltAtUtc: DateTime.UtcNow,
            LastStartedAtUtc: DateTime.UtcNow));

        var manager = new SandboxManagerService(
            revisions,
            sessions,
            worktrees,
            docker,
            runtimeState,
            bridgeClient,
            relay,
            spam,
            signalStore,
            new NoopPipeline<BuildSandboxBag>(),
            new NoopPipeline<StartSandboxBag>(),
            new NoopPipeline<RebuildSandboxBag>());

        var res = await manager.RemoveAsync("ws-keep-vol");
        Assert.True(res.IsSuccess);

        // Container was removed via `docker rm -f`
        var cmd = Assert.Single(docker.Commands);
        Assert.Equal(["rm", "-f", "luna-sandbox-ws-keep-vol"], cmd);

        // NO `docker volume rm` was ever executed
        Assert.DoesNotContain(docker.Commands, c => c.Contains("volume", StringComparer.OrdinalIgnoreCase));

        // SQLite worktree cache rows were cleared and health cache invalidated
        Assert.Contains("ws-keep-vol", worktrees.ClearedWorkspaces);
        Assert.Contains("ws-keep-vol", bridgeClient.InvalidatedWorkspaces);
    }

    private sealed class RecordingDockerClient(IEnumerable<string>? existingDirs = null) : IDockerClientRepository
    {
        private readonly HashSet<string> _existingDirs = new(existingDirs ?? [], StringComparer.Ordinal);
        public List<string[]> Commands { get; } = [];
        public string DockerContextRoot => "/tmp";
        public bool HostDirectoryExists(string path) => _existingDirs.Contains(path);
        public (string BaseDockerfile, string FacetDockerfile) ResolveDockerfiles(string aiFacet) => ("", "");
        public Task<DockerCommandResult> RunAsync(IEnumerable<string> args, Func<string, Task>? onLine = null, CancellationToken ct = default)
        {
            Commands.Add(args.ToArray());
            return Task.FromResult(new DockerCommandResult(0, "ok"));
        }
    }

    private sealed class InMemoryRevisionRepo : ISandboxRevisionRepository
    {
        private readonly Dictionary<string, SandboxRevisionRecord> _map = new(StringComparer.OrdinalIgnoreCase);
        public Task<SandboxRevisionRecord?> GetAsync(string workspaceId, CancellationToken ct = default) =>
            Task.FromResult(_map.GetValueOrDefault(workspaceId));
        public Task<IReadOnlyList<SandboxRevisionRecord>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SandboxRevisionRecord>>(_map.Values.ToList());
        public Task<SandboxRevisionRecord> SaveAsync(SandboxRevisionRecord record, CancellationToken ct = default)
        {
            _map[record.WorkspaceId] = record;
            return Task.FromResult(record);
        }
        public Task UpdateBridgeAdminTokenAsync(string workspaceId, string? token, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateLastLogAsync(string workspaceId, string? log, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> RemoveAsync(string workspaceId, CancellationToken ct = default) => Task.FromResult(_map.Remove(workspaceId));
    }

    private sealed class TrackingWorktreeRepo : ISandboxWorktreeRepository
    {
        public List<string> ClearedWorkspaces { get; } = [];
        public Task<IReadOnlyList<PersistedWorktreeRecord>> ListAsync(string workspaceId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PersistedWorktreeRecord>>([]);
        public Task<PersistedWorktreeRecord?> GetAsync(string workspaceId, string worktreeId, CancellationToken ct = default) => Task.FromResult<PersistedWorktreeRecord?>(null);
        public Task UpsertAsync(PersistedWorktreeRecord record, CancellationToken ct = default) => Task.CompletedTask;
        public Task SyncLiveWorktreesAsync(string workspaceId, IReadOnlyList<PersistedWorktreeRecord> liveRecords, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateStatusAsync(string workspaceId, string worktreeId, string status, string updatedAt, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> DeleteAsync(string workspaceId, string worktreeId, CancellationToken ct = default) => Task.FromResult(false);
        public Task DeleteWorkspaceWorktreesAsync(string workspaceId, CancellationToken ct = default)
        {
            ClearedWorkspaces.Add(workspaceId);
            return Task.CompletedTask;
        }
    }

    private sealed class NoopSessionRepo : ISandboxSessionRepository
    {
        public Task<IReadOnlyList<PersistedSessionRecord>> ListSessionsAsync(string workspaceId, string? folder = null, string? umbrellaId = null, string? worktreeId = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PersistedSessionRecord>>([]);
        public Task<PersistedSessionRecord?> GetSessionAsync(string workspaceId, string sessionId, CancellationToken ct = default) => Task.FromResult<PersistedSessionRecord?>(null);
        public Task UpsertSessionAsync(PersistedSessionRecord session, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateSessionNameAsync(string workspaceId, string sessionId, string name, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateSessionMetadataAsync(string workspaceId, string sessionId, SessionGroupingMetadata metadata, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateSessionActivityAsync(string workspaceId, string sessionId, string lastActivityAt, string? activityState = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateSessionOutputHistoryAsync(string workspaceId, string sessionId, string? outputHistory, string? status = null, string? activityState = null, int? exitCode = null, string? lastActivityAt = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task MarkAllWorkspaceSessionsExitedAsync(string workspaceId, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteSessionAsync(string workspaceId, string sessionId, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteSessionsByUmbrellaAsync(string workspaceId, string umbrellaId, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteWorkspaceSessionsAsync(string workspaceId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoopRelayCoordinator : ISandboxSignalRelayCoordinator
    {
        public void NotifySandboxStarted(string workspaceId, int terminalPort, string? adminToken) { }
        public void NotifySandboxStopped(string workspaceId) { }
        public void SetGlobalKillSwitch(bool enabled, string? reason = null) { }
        public void SetWorkspaceKillSwitch(string workspaceId, bool enabled, string? reason = null) { }
        public Task SyncSessionGatesAsync(string workspaceId, string sessionId, CancellationToken ct = default) => Task.CompletedTask;
        public Task PublishGateChangedAsync(string workspaceId, SessionSignalGateStateDto state, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubBridgeClient : ISandboxBridgeClient
    {
        public List<string> InvalidatedWorkspaces { get; } = [];
        public Task<string?> GetOrRecoverAdminTokenAsync(string workspaceId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> TryRecoverAdminTokenFromDockerAsync(string workspaceId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<BridgeHttpResponse> SendJsonWithTokenRecoveryAsync(string workspaceId, int terminalPort, HttpMethod method, string pathAndQuery, string? jsonBody = null, CancellationToken ct = default) =>
            Task.FromResult(new BridgeHttpResponse(HttpStatusCode.OK, "{}"));
        public Task<BridgeHealthProbe?> ProbeHealthAsync(string workspaceId, int terminalPort, bool bypassCache = false, CancellationToken ct = default) =>
            Task.FromResult<BridgeHealthProbe?>(null);
        public Task<BridgeCapabilityCheckResult> CheckCapabilityAsync(string workspaceId, BridgeCapability capability, CancellationToken ct = default) =>
            Task.FromResult(new BridgeCapabilityCheckResult(false, true, false, null, null, null));
        public Task<RawJsonPayload> ToRawJsonOrLegacyUpgradeAsync(string workspaceId, int terminalPort, BridgeCapability capability, BridgeHttpResponse response, CancellationToken ct = default) =>
            Task.FromResult(new RawJsonPayload((int)response.StatusCode, response.Body));
        public void InvalidateHealthCache(string workspaceId) => InvalidatedWorkspaces.Add(workspaceId);
    }

    private sealed class NoopPipeline<T> : IPipeline<T>
    {
        public string Name => "noop";
        public IReadOnlyList<PipelineStepMetadata> Steps => [];
        public ValueTask<PipelineResult<T>> ExecuteAsync(T payload, CancellationToken ct = default) =>
            ValueTask.FromResult(new PipelineResult<T>(true, payload, null, false));
    }
}
