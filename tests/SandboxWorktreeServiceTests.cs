using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Luna.NetCore.Bus;
using Luna.NetCore.Pipeline;
using Luna.NetCore.Sqlite;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Repositories;
using LunaSandboxApi.Services;
using LunaSandboxApi.Signals;
using LunaTerminalBridge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LunaSandboxApi.Tests;

public sealed class SandboxWorktreeServiceTests
{
    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static string RunGit(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("user.name=Luna Test");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("user.email=test@luna.local");
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}\n{stdout}");
        }
        return stdout.Trim();
    }

    private static (string Root, string WorkspaceDir, string WorktreesDir, string DbPath) CreateCompositeFixture()
    {
        var root = Path.Combine(Path.GetTempPath(), $"luna-wt-svc-test-{Guid.NewGuid():N}");
        var wsDir = Path.Combine(root, "workspace");
        var wtDir = Path.Combine(root, "worktrees");
        var dbPath = Path.Combine(root, "sandbox.db");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(wtDir);

        RunGit(wsDir, "init", "-b", "main");
        File.WriteAllText(Path.Combine(wsDir, ".gitignore"), "/luna/*\n");
        File.WriteAllText(Path.Combine(wsDir, "README.md"), "# Hub\nline 1\n");
        RunGit(wsDir, "add", "-A");
        RunGit(wsDir, "commit", "-m", "hub init");

        var appA = Path.Combine(wsDir, "luna", "app-a");
        Directory.CreateDirectory(appA);
        RunGit(appA, "init", "-b", "main");
        File.WriteAllText(Path.Combine(appA, "code.txt"), "line-1\nline-2\nline-3\n");
        RunGit(appA, "add", "-A");
        RunGit(appA, "commit", "-m", "app-a init");

        var plain = Path.Combine(wsDir, "luna", "plain-dir");
        Directory.CreateDirectory(plain);
        File.WriteAllText(Path.Combine(plain, "note.txt"), "plain\n");

        return (root, wsDir, wtDir, dbPath);
    }

    private static void TryCleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
    }

    private static async Task<SqliteDatabase> CreateReadyDbAsync(string dbPath)
    {
        var connFactory = new SqliteConnectionFactory(Options.Create(new LunaSqliteOptions { DatabasePath = dbPath }));
        var runner = new SqliteMigrationRunner(
            connFactory,
            [new SandboxSchemaMigration(), new PersistentSandboxStateMigration(), new SandboxWorktreesMigration()],
            [],
            NullLogger<SqliteMigrationRunner>.Instance);
        var db = new SqliteDatabase(connFactory, runner);
        await db.EnsureReadyAsync();
        return db;
    }

    private static async Task<(WebApplication App, int Port)> StartLegacyBridgeAsync(string adminToken)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = ["--hostBuilder:reloadConfigOnChange=false"]
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapGet("/health", () => Results.Json(new
        {
            ok = true,
            facet = "antigravity",
            defaultCli = "agy",
            workspaceDir = "/workspace",
            ptySpawnAvailable = true,
            activeSessions = 0,
            signalsSupported = true,
            signalSeq = 0,
            adminAuthEnabled = true
        }));
        app.MapPost("/sessions", () => Results.Json(new
        {
            id = "legacy-sess-1",
            name = "Legacy Shell",
            command = "bash",
            cwd = "/workspace",
            cols = 120,
            rows = 32,
            folder = "classic",
            status = "running",
            activityState = "idle",
            createdAt = DateTime.UtcNow.ToString("O"),
            lastActivityAt = DateTime.UtcNow.ToString("O")
        }, statusCode: 201));
        app.MapFallback(() => Results.Json(new { error = "Not found" }, statusCode: 404));
        await app.StartAsync();

        var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, new Uri(addr).Port);
    }

    [Fact]
    public async Task WorktreeService_LiveSync_OfflineFallback_MergeConflict_DeleteGuards_Repos_AndBusEvents()
    {
        var (root, wsDir, wtDir, dbPath) = CreateCompositeFixture();
        try
        {
            const string adminToken = "wt-svc-secret";
            var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken));
            var port = await host.StartAsync();

            var db = await CreateReadyDbAsync(dbPath);
            var revRepo = new SqliteSandboxRevisionRepository(db);
            var wtRepo = new SqliteSandboxWorktreeRepository(db);
            var runtimeState = new SqliteSandboxRuntimeStateStore(revRepo);
            var bridgeRepo = new TerminalBridgeRepository(new SimpleHttpClientFactory());
            var docker = new StubDockerClient(runningStatus: "running|2");
            var bus = new RecordingBusClient();

            await revRepo.SaveAsync(new SandboxRevisionRecord(
                WorkspaceId: "ws-wt-1",
                WorkspaceName: "WT Test",
                AppliedConfigVersion: 2,
                AiFacet: "antigravity",
                TerminalPort: port,
                ContainerName: "luna-sandbox-ws-wt-1",
                ImageTag: "luna-sandbox-antigravity:ws-wt-1",
                LastBuiltAtUtc: DateTime.UtcNow,
                LastStartedAtUtc: DateTime.UtcNow,
                LastAppliedConfig: new SandboxRuntimeConfig(
                    WorkspaceId: "ws-wt-1",
                    WorkspaceName: "WT Test",
                    LocalPath: wsDir,
                    ConfigVersion: 2,
                    AiFacet: "antigravity",
                    CliInstallCommand: null,
                    Features: new SandboxFeatures(),
                    Proxy: new SandboxProxyConfig(),
                    TerminalPort: port,
                    RootFolders: ["luna"]),
                BridgeAdminToken: adminToken));

            var bridgeClient = new SandboxBridgeClient(revRepo, runtimeState, docker, bridgeRepo);
            var svc = new SandboxWorktreeService(bridgeClient, wtRepo, bus, NullLogger<SandboxWorktreeService>.Instance);

            // 1. POST /worktrees -> 201 Created, persists in SQLite, publishes sandbox.worktree.created
            var createRes = await svc.CreateWorktreeAsync("ws-wt-1", new CreateWorktreeRequestDto(
                Id: "wi-alpha-1",
                Name: "Alpha WI",
                Kind: "workitem",
                Branch: "wi/alpha-1",
                BaseBranch: "main",
                WorkitemId: "wi-alpha-1"));
            Assert.Equal(201, createRes.Value.StatusCode);
            var persistedAfterCreate = await wtRepo.GetAsync("ws-wt-1", "wi-alpha-1");
            Assert.NotNull(persistedAfterCreate);
            Assert.Equal("wi-alpha-1", persistedAfterCreate!.WorkitemId);
            Assert.Contains(bus.Published, e => e.Exchange == LunaBusExchanges.ShellEvents && e.RoutingKey == "sandbox.worktree.created");

            // 2. Idempotent POST /worktrees -> 200 OK, publishes sandbox.worktree.updated
            bus.Published.Clear();
            var idemRes = await svc.CreateWorktreeAsync("ws-wt-1", new CreateWorktreeRequestDto(
                Id: "wi-alpha-1",
                Name: "Alpha WI",
                Kind: "workitem",
                Branch: "wi/alpha-1",
                BaseBranch: "main",
                WorkitemId: "wi-alpha-1",
                Idempotent: true));
            Assert.Equal(200, idemRes.Value.StatusCode);
            Assert.Contains(bus.Published, e => e.Exchange == LunaBusExchanges.ShellEvents && e.RoutingKey == "sandbox.worktree.updated");

            // 3. GET /worktrees reconciles live worktrees and prunes stale SQLite rows
            await wtRepo.UpsertAsync(new PersistedWorktreeRecord(
                "ws-wt-1", "ghost-stale", "Ghost", "standalone", "wt/ghost", "main", "/luna-worktrees/ghost-stale",
                null, SandboxWorktreeStatuses.Ready, 0, 0, [], DateTime.UtcNow.ToString("O"), DateTime.UtcNow.ToString("O")));

            var listLive = await svc.ListWorktreesAsync("ws-wt-1", null, true);
            Assert.Equal(200, listLive.Value.StatusCode);
            var persistedAll = await wtRepo.ListAsync("ws-wt-1");
            Assert.Equal(["main", "wi-alpha-1"], persistedAll.Select(w => w.WorktreeId).ToArray());

            // 4. Create conflicting edits in luna/app-a on both main and wi-alpha-1 -> merge returns 409 merge_conflict
            var wtAppA = Path.Combine(wtDir, "wi-alpha-1", "luna", "app-a");
            var mainAppA = Path.Combine(wsDir, "luna", "app-a");
            File.WriteAllText(Path.Combine(wtAppA, "code.txt"), "line-1\nworktree-change\nline-3\n");
            RunGit(wtAppA, "add", "-A");
            RunGit(wtAppA, "commit", "-m", "wt change");

            File.WriteAllText(Path.Combine(mainAppA, "code.txt"), "line-1\nmain-conflicting-change\nline-3\n");
            RunGit(mainAppA, "add", "-A");
            RunGit(mainAppA, "commit", "-m", "main change");

            var previewRes = await svc.MergePreviewAsync("ws-wt-1", "wi-alpha-1", null);
            Assert.Equal(200, previewRes.Value.StatusCode);
            Assert.False(JsonNode.Parse(previewRes.Value.Json)!["canMergeAll"]!.GetValue<bool>());

            bus.Published.Clear();
            var mergeRes = await svc.MergeWorktreeAsync("ws-wt-1", "wi-alpha-1", null);
            Assert.Equal(409, mergeRes.Value.StatusCode);
            var mergeJson = JsonNode.Parse(mergeRes.Value.Json)!.AsObject();
            Assert.Equal("merge_conflict", mergeJson["code"]!.GetValue<string>());
            Assert.Equal(SandboxWorktreeStatuses.Conflict, (await wtRepo.GetAsync("ws-wt-1", "wi-alpha-1"))!.Status);
            Assert.Contains(bus.Published, e => e.RoutingKey == "sandbox.worktree.updated");

            // 5. DELETE /worktrees/main rejected immediately with 400 worktree_main_immutable
            var delMain = await svc.DeleteWorktreeAsync("ws-wt-1", "main", force: true, deleteBranches: false);
            Assert.Equal(400, delMain.Value.StatusCode);
            Assert.Equal("worktree_main_immutable", JsonNode.Parse(delMain.Value.Json)!["code"]!.GetValue<string>());

            // 6. Make worktree dirty -> DELETE with force=false returns 409 worktree_dirty and preserves SQLite row
            File.WriteAllText(Path.Combine(wtAppA, "dirty.txt"), "uncommitted\n");
            bus.Published.Clear();
            var delDirty = await svc.DeleteWorktreeAsync("ws-wt-1", "wi-alpha-1", force: false, deleteBranches: false);
            Assert.Equal(409, delDirty.Value.StatusCode);
            Assert.NotNull(await wtRepo.GetAsync("ws-wt-1", "wi-alpha-1"));
            Assert.Empty(bus.Published);

            // 7. Repos proxy: GET /repos, POST /repos/init, POST /repos/bind-remote
            var reposRes = await svc.GetReposAsync("ws-wt-1", null);
            Assert.Equal(200, reposRes.Value.StatusCode);
            var reposJson = JsonNode.Parse(reposRes.Value.Json)!.AsObject();
            Assert.Contains(reposJson["repos"]!.AsArray(), r => r!["repoPath"]!.GetValue<string>() == "luna/plain-dir");

            var initRes = await svc.InitReposAsync("ws-wt-1", new InitReposRequestDto(
                RepoPaths: ["luna/plain-dir"],
                DefaultBranch: "main",
                CreateInitialCommit: true,
                GitUserName: "Luna Test",
                GitUserEmail: "test@luna.local"));
            Assert.Equal(200, initRes.Value.StatusCode);
            Assert.True(JsonNode.Parse(initRes.Value.Json)!["ok"]!.GetValue<bool>());

            var bindRes = await svc.BindRepoRemoteAsync("ws-wt-1", new BindRepoRemoteRequestDto(
                RepoPath: "luna/plain-dir",
                OriginUrl: "https://example.invalid/luna/plain-dir.git"));
            Assert.Equal(200, bindRes.Value.StatusCode);
            Assert.Equal("https://example.invalid/luna/plain-dir.git", JsonNode.Parse(bindRes.Value.Json)!["originUrl"]!.GetValue<string>());

            // 8. Stop bridge -> offline fallback returns 200 OK with persisted worktrees marked "offline"
            await host.DisposeAsync();
            bridgeClient.InvalidateHealthCache("ws-wt-1");

            var offlineList = await svc.ListWorktreesAsync("ws-wt-1", null, true);
            Assert.Equal(200, offlineList.Value.StatusCode);
            var offlineArr = JsonNode.Parse(offlineList.Value.Json)!.AsArray();
            Assert.Equal(2, offlineArr.Count);
            Assert.All(offlineArr, item => Assert.Equal("offline", item!["status"]!.GetValue<string>()));
            Assert.Contains(offlineArr, item => item!["id"]!.GetValue<string>() == "wi-alpha-1" && item["workitemId"]!.GetValue<string>() == "wi-alpha-1");

            var offlineSingle = await svc.GetWorktreeAsync("ws-wt-1", "wi-alpha-1", null);
            Assert.Equal(200, offlineSingle.Value.StatusCode);
            Assert.Equal("offline", JsonNode.Parse(offlineSingle.Value.Json)!["status"]!.GetValue<string>());

            var offlineMissing = await svc.GetWorktreeAsync("ws-wt-1", "does-not-exist", null);
            Assert.Equal(404, offlineMissing.Value.StatusCode);
            Assert.Equal("worktree_not_found", JsonNode.Parse(offlineMissing.Value.Json)!["code"]!.GetValue<string>());

            // 9. Restart bridge -> force delete removes bridge worktree + SQLite row and publishes sandbox.worktree.deleted
            await using var host2 = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken));
            var port2 = await host2.StartAsync();
            await revRepo.SaveAsync((await revRepo.GetAsync("ws-wt-1"))! with { TerminalPort = port2 });
            bridgeClient.InvalidateHealthCache("ws-wt-1");

            bus.Published.Clear();
            var delForce = await svc.DeleteWorktreeAsync("ws-wt-1", "wi-alpha-1", force: true, deleteBranches: true);
            Assert.Equal(200, delForce.Value.StatusCode);
            Assert.Null(await wtRepo.GetAsync("ws-wt-1", "wi-alpha-1"));
            Assert.Contains(bus.Published, e => e.Exchange == LunaBusExchanges.ShellEvents && e.RoutingKey == "sandbox.worktree.deleted");
        }
        finally
        {
            TryCleanup(root);
        }
    }

    [Fact]
    public async Task StatusCapabilityProbing_And_SessionWorktreeBinding_Restart_AndLegacyGuard()
    {
        var (root, wsDir, wtDir, dbPath) = CreateCompositeFixture();
        const string adminToken = "cap-session-secret";
        await using var newBridge = TerminalBridgeHost.Create(new BridgeServerOptions(
            Port: 0,
            Host: "127.0.0.1",
            WorkspaceDir: wsDir,
            WorktreesDir: wtDir,
            AdminToken: adminToken));
        var newPort = await newBridge.StartAsync();

        var (legacyApp, legacyPort) = await StartLegacyBridgeAsync(adminToken);

        try
        {
            var db = await CreateReadyDbAsync(dbPath);
            var revRepo = new SqliteSandboxRevisionRepository(db);
            var groupRepo = new SqliteSandboxSessionGroupRepository(db);
            var sessionRepo = new SqliteSandboxSessionRepository(db);
            var wtRepo = new SqliteSandboxWorktreeRepository(db);
            var runtimeState = new SqliteSandboxRuntimeStateStore(revRepo);
            var bridgeRepo = new TerminalBridgeRepository(new SimpleHttpClientFactory());
            var docker = new StubDockerClient(runningStatus: "running|3");
            var bridgeClient = new SandboxBridgeClient(revRepo, runtimeState, docker, bridgeRepo);

            var sigOpts = Options.Create(new SandboxSignalOptions());
            var spam = new SandboxSignalSpamManager(sigOpts);
            await using var queueHub = new TerminalSignalQueueHub(sigOpts, spam, NullLogger<TerminalSignalQueueHub>.Instance);
            var signalStore = new InMemorySandboxSignalStore(sigOpts);
            var relay = new NoopRelayCoordinator();
            var bus = new RecordingBusClient();

            var manager = new SandboxManagerService(
                revRepo, sessionRepo, wtRepo, docker, runtimeState, bridgeClient, relay, spam, signalStore,
                new NoopPipeline<BuildSandboxBag>(), new NoopPipeline<StartSandboxBag>(), new NoopPipeline<RebuildSandboxBag>());
            var wtService = new SandboxWorktreeService(bridgeClient, wtRepo, bus, NullLogger<SandboxWorktreeService>.Instance);
            var termService = new TerminalBridgeService(
                revRepo, groupRepo, sessionRepo, runtimeState, bridgeClient, bridgeRepo, spam, queueHub, signalStore, relay);

            // 1. Capability probe on WT-003 bridge -> fsSupported=true, worktreesSupported=true, bridgeUpgradeRequired=false
            await revRepo.SaveAsync(new SandboxRevisionRecord(
                "ws-new", "New Bridge", 3, "antigravity", newPort, "luna-sandbox-ws-new", "img:new",
                DateTime.UtcNow, DateTime.UtcNow, BridgeAdminToken: adminToken));
            var newStatus = await manager.GetStatusAsync("ws-new");
            Assert.True(newStatus.IsSuccess);
            Assert.True(newStatus.Value!.FsSupported);
            Assert.True(newStatus.Value.WorktreesSupported);
            Assert.False(newStatus.Value.BridgeUpgradeRequired);
            Assert.Equal("2.1.0", newStatus.Value.BridgeVersion);
            Assert.Equal(wtDir, newStatus.Value.WorktreesDir);

            // 2. Capability probe on legacy bridge -> fsSupported=false, worktreesSupported=false, bridgeUpgradeRequired=true
            await revRepo.SaveAsync(new SandboxRevisionRecord(
                "ws-old", "Legacy Bridge", 1, "antigravity", legacyPort, "luna-sandbox-ws-old", "img:old",
                DateTime.UtcNow, DateTime.UtcNow, BridgeAdminToken: adminToken));
            var oldStatus = await manager.GetStatusAsync("ws-old");
            Assert.True(oldStatus.IsSuccess);
            Assert.False(oldStatus.Value!.FsSupported);
            Assert.False(oldStatus.Value.WorktreesSupported);
            Assert.True(oldStatus.Value.BridgeUpgradeRequired);

            // 3. Capability probe on booting container (unreachable bridge port) -> bridgeUpgradeRequired=false
            await revRepo.SaveAsync(new SandboxRevisionRecord(
                "ws-booting", "Booting", 3, "antigravity", 1, "luna-sandbox-ws-booting", "img:boot",
                DateTime.UtcNow, DateTime.UtcNow, BridgeAdminToken: adminToken));
            var bootStatus = await manager.GetStatusAsync("ws-booting");
            Assert.True(bootStatus.IsSuccess);
            Assert.False(bootStatus.Value!.FsSupported);
            Assert.False(bootStatus.Value.WorktreesSupported);
            Assert.False(bootStatus.Value.BridgeUpgradeRequired);

            // 4. Create a worktree and bind a workitem session to it
            var wtCreate = await wtService.CreateWorktreeAsync("ws-new", new CreateWorktreeRequestDto(
                Id: "wi-test-1",
                Name: "WI Test 1",
                Kind: "workitem",
                Branch: "wi/test-1",
                BaseBranch: "main",
                WorkitemId: "wi-test-1"));
            Assert.Equal(201, wtCreate.Value.StatusCode);

            var sessRes = await termService.CreateSessionAsync("ws-new", new CreateTerminalSessionRequestDto(
                Name: "WI Session",
                Command: "echo cwd=$(pwd) && sleep 0.1",
                Cwd: null,
                Folder: "workitem",
                Context: new SessionContextMetadataDto("wi-test-1", "WI Test 1"),
                Id: "sess-wt-1",
                WorktreeId: "wi-test-1"));
            Assert.Equal(201, sessRes.Value.StatusCode);
            var sessJson = JsonNode.Parse(sessRes.Value.Json)!.AsObject();
            Assert.Equal("wi-test-1", sessJson["worktreeId"]!.GetValue<string>());
            var expectedWtPath = Path.Combine(wtDir, "wi-test-1");
            Assert.Equal(expectedWtPath, sessJson["cwd"]!.GetValue<string>());

            // Verify persisted in SQLite with worktree_id
            var persistedSess = await sessionRepo.GetSessionAsync("ws-new", "sess-wt-1");
            Assert.NotNull(persistedSess);
            Assert.Equal("wi-test-1", persistedSess!.WorktreeId);
            Assert.Equal(expectedWtPath, persistedSess.Cwd);

            // Verify worktreeId filter on ListSessionsAsync
            var filteredList = await termService.ListSessionsAsync("ws-new", null, null, worktreeId: "wi-test-1");
            var filteredArr = JsonNode.Parse(filteredList.Value.Json)!.AsArray();
            Assert.Single(filteredArr);
            Assert.Equal("sess-wt-1", filteredArr[0]!["id"]!.GetValue<string>());

            // Wait for session to exit and verify RestartSessionAsync restores persisted worktreeId & cwd
            var liveSess = newBridge.Core.GetSession("sess-wt-1")!;
            for (var i = 0; i < 40 && liveSess.IsRunning; i++) await Task.Delay(50);

            var restartRes = await termService.RestartSessionAsync("ws-new", "sess-wt-1", new RestartTerminalSessionRequestDto(Command: "sleep 5"));
            Assert.Equal(200, restartRes.Value.StatusCode);
            var restartedJson = JsonNode.Parse(restartRes.Value.Json)!.AsObject();
            Assert.Equal("wi-test-1", restartedJson["worktreeId"]!.GetValue<string>());
            Assert.Equal(expectedWtPath, restartedJson["cwd"]!.GetValue<string>());

            // 5. Legacy bridge guard: non-main worktree session creation & restart MUST return 424 (never spawn in /workspace!)
            var blockedCreate = await termService.CreateSessionAsync("ws-old", new CreateTerminalSessionRequestDto(
                Name: "Isolated WI",
                Command: "bash",
                Cwd: null,
                WorktreeId: "wi-secret-1"));
            Assert.Equal(424, blockedCreate.Value.StatusCode);
            Assert.Equal("bridge_upgrade_required", JsonNode.Parse(blockedCreate.Value.Json)!["code"]!.GetValue<string>());

            await sessionRepo.UpsertSessionAsync(new PersistedSessionRecord(
                "ws-old", "persisted-wt-sess", "Old WI", "bash", "/luna-worktrees/wi-secret-1", 120, 32,
                "workitem", null, null, "exited", "exited", 0, DateTime.UtcNow.ToString("O"), DateTime.UtcNow.ToString("O"),
                null, WorktreeId: "wi-secret-1"));
            var blockedRestart = await termService.RestartSessionAsync("ws-old", "persisted-wt-sess", null);
            Assert.Equal(424, blockedRestart.Value.StatusCode);
            Assert.Equal("bridge_upgrade_required", JsonNode.Parse(blockedRestart.Value.Json)!["code"]!.GetValue<string>());

            // 6. Classic (worktreeId == null) & explicit "main" sessions still work identically on legacy bridge
            var classicOnLegacy = await termService.CreateSessionAsync("ws-old", new CreateTerminalSessionRequestDto(
                Name: "Classic Legacy",
                Command: "bash",
                Cwd: null,
                WorktreeId: null));
            Assert.Equal(201, classicOnLegacy.Value.StatusCode);

            var mainOnLegacy = await termService.CreateSessionAsync("ws-old", new CreateTerminalSessionRequestDto(
                Name: "Main Legacy",
                Command: "bash",
                Cwd: null,
                WorktreeId: "main"));
            Assert.Equal(201, mainOnLegacy.Value.StatusCode);

            // 7. UpdateSessionGroupAsync preserves persisted WorktreeId even if bridge omits worktreeId
            await groupRepo.UpsertGroupAsync(new SessionGroupRecord(
                Id: "umb-preserve-wt",
                WorkspaceId: "ws-new",
                Folder: "workitem",
                WorkitemId: "wi-test-1",
                Title: "Initial Title",
                Status: "active",
                CreatedAt: DateTime.UtcNow.ToString("O"),
                WorktreeId: "wi-test-1"));
            newBridge.Core.EnsureSessionGroup(new CreateSessionGroupRequest(
                WorkitemId: "wi-test-1",
                Title: "Initial Title",
                Id: "umb-preserve-wt",
                WorktreeId: null));
            var renamedGrp = await termService.UpdateSessionGroupAsync(
                "ws-new",
                "umb-preserve-wt",
                new UpdateSessionGroupRequestDto(Title: "Renamed Group"));
            Assert.Equal(200, renamedGrp.Value.StatusCode);
            Assert.Equal("wi-test-1", JsonNode.Parse(renamedGrp.Value.Json)!["worktreeId"]!.GetValue<string>());
            Assert.Equal("wi-test-1", (await groupRepo.GetGroupAsync("ws-new", "umb-preserve-wt"))!.WorktreeId);
        }
        finally
        {
            await legacyApp.StopAsync();
            await legacyApp.DisposeAsync();
            TryCleanup(root);
        }
    }

    [Fact]
    public async Task MinimalApiEndpoints_RouteFsWorktreesRepos_ApplyConfigVersionHeaders_AndAcceptEmptyPostBodies()
    {
        var (root, wsDir, wtDir, dbPath) = CreateCompositeFixture();
        const string adminToken = "http-e2e-token";
        await using var bridgeHost = TerminalBridgeHost.Create(new BridgeServerOptions(
            Port: 0,
            Host: "127.0.0.1",
            WorkspaceDir: wsDir,
            WorktreesDir: wtDir,
            AdminToken: adminToken));
        var bridgePort = await bridgeHost.StartAsync();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = ["--hostBuilder:reloadConfigOnChange=false"]
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Configuration["Sandbox:DatabasePath"] = dbPath;
        LunaSandboxApi.Extensions.ServiceCollectionExtensions.AddSandboxApiServices(builder.Services, builder.Configuration);
        builder.Services.AddSingleton<ILunaBusClient>(new RecordingBusClient());

        await using var apiApp = builder.Build();
        LunaSandboxApi.Extensions.SandboxEndpoints.MapSandboxEndpoints(apiApp);
        await apiApp.StartAsync();

        try
        {
            var apiAddr = apiApp.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            var revRepo = apiApp.Services.GetRequiredService<ISandboxRevisionRepository>();
            await revRepo.SaveAsync(new SandboxRevisionRecord(
                WorkspaceId: "ws-http-1",
                WorkspaceName: "HTTP E2E",
                AppliedConfigVersion: 7,
                AiFacet: "antigravity",
                TerminalPort: bridgePort,
                ContainerName: "luna-sandbox-ws-http-1",
                ImageTag: "img:http",
                LastBuiltAtUtc: DateTime.UtcNow,
                LastStartedAtUtc: DateTime.UtcNow,
                LastAppliedConfig: new SandboxRuntimeConfig(
                    WorkspaceId: "ws-http-1",
                    WorkspaceName: "HTTP E2E",
                    LocalPath: wsDir,
                    ConfigVersion: 7,
                    AiFacet: "antigravity",
                    CliInstallCommand: null,
                    Features: new SandboxFeatures(),
                    Proxy: new SandboxProxyConfig(),
                    TerminalPort: bridgePort,
                    RootFolders: ["luna"]),
                BridgeAdminToken: adminToken));

            using var client = new HttpClient { BaseAddress = new Uri(apiAddr) };
            client.DefaultRequestHeaders.Add("X-Luna-Config-Version", "7");

            // 1. GET /api/sandboxes/{wsId}/fs/tree + X-Luna-Config-Version negotiation
            var treeRes = await client.GetAsync("/api/sandboxes/ws-http-1/fs/tree?depth=1");
            Assert.Equal(HttpStatusCode.OK, treeRes.StatusCode);
            Assert.Equal("7", treeRes.Headers.GetValues("X-Luna-Config-Version").Single());
            Assert.Equal("synced", treeRes.Headers.GetValues("X-Luna-Config-Status").Single());

            // 2. POST /api/sandboxes/{wsId}/fs/scan with empty body
            var scanRes = await client.PostAsync("/api/sandboxes/ws-http-1/fs/scan", null);
            Assert.Equal(HttpStatusCode.OK, scanRes.StatusCode);

            // 3. GET /api/sandboxes/{wsId}/fs/watch SSE stream + X-Luna-Config-Version header (no Headers read-only error)
            using var watchCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var watchReq = new HttpRequestMessage(HttpMethod.Get, "/api/sandboxes/ws-http-1/fs/watch?worktree=main");
            using var watchRes = await client.SendAsync(watchReq, HttpCompletionOption.ResponseHeadersRead, watchCts.Token);
            Assert.Equal(HttpStatusCode.OK, watchRes.StatusCode);
            Assert.Equal("text/event-stream", watchRes.Content.Headers.ContentType?.MediaType);
            Assert.Equal("7", watchRes.Headers.GetValues("X-Luna-Config-Version").Single());
            await using (var stream = await watchRes.Content.ReadAsStreamAsync(watchCts.Token))
            using (var reader = new StreamReader(stream))
            {
                var firstLine = await reader.ReadLineAsync(watchCts.Token);
                Assert.Contains("\"type\":\"ready\"", firstLine ?? string.Empty);
            }
            watchCts.Cancel();

            // 4. POST /api/sandboxes/{wsId}/worktrees + GET /worktrees/{id}/status + POST /merge-preview with empty body
            var createBody = new StringContent(
                """{"id":"wi-http-1","kind":"workitem","workitemId":"wi-http-1"}""",
                System.Text.Encoding.UTF8,
                "application/json");
            var wtCreateRes = await client.PostAsync("/api/sandboxes/ws-http-1/worktrees", createBody);
            Assert.Equal(HttpStatusCode.Created, wtCreateRes.StatusCode);

            var wtStatusRes = await client.GetAsync("/api/sandboxes/ws-http-1/worktrees/wi-http-1/status");
            Assert.Equal(HttpStatusCode.OK, wtStatusRes.StatusCode);

            var previewEmptyRes = await client.PostAsync("/api/sandboxes/ws-http-1/worktrees/wi-http-1/merge-preview", null);
            Assert.Equal(HttpStatusCode.OK, previewEmptyRes.StatusCode);

            // 5. GET /api/sandboxes/{wsId}/repos & POST /repos/init (empty body forwards bridge 400; valid body succeeds 200)
            var reposRes = await client.GetAsync("/api/sandboxes/ws-http-1/repos");
            Assert.Equal(HttpStatusCode.OK, reposRes.StatusCode);

            var initEmptyRes = await client.PostAsync("/api/sandboxes/ws-http-1/repos/init", null);
            Assert.Equal(HttpStatusCode.BadRequest, initEmptyRes.StatusCode);

            var initBody = new StringContent(
                """{"repoPaths":["luna/plain-dir"],"gitUserName":"Luna Test","gitUserEmail":"test@luna.local"}""",
                System.Text.Encoding.UTF8,
                "application/json");
            var initOkRes = await client.PostAsync("/api/sandboxes/ws-http-1/repos/init", initBody);
            Assert.Equal(HttpStatusCode.OK, initOkRes.StatusCode);

            // 6. Offline workspace returns 503 sandbox_offline with X-Luna-Config-Version: 0
            var offlineFsRes = await client.GetAsync("/api/sandboxes/ws-offline-unknown/fs/tree");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, offlineFsRes.StatusCode);
            Assert.Equal("0", offlineFsRes.Headers.GetValues("X-Luna-Config-Version").Single());
            var offlineBody = await offlineFsRes.Content.ReadAsStringAsync();
            Assert.Equal("sandbox_offline", JsonNode.Parse(offlineBody)!["code"]!.GetValue<string>());
        }
        finally
        {
            await apiApp.StopAsync();
            TryCleanup(root);
        }
    }

    private sealed class StubDockerClient(string runningStatus) : IDockerClientRepository
    {
        public string DockerContextRoot => "/tmp";
        public bool HostDirectoryExists(string path) => true;
        public (string BaseDockerfile, string FacetDockerfile) ResolveDockerfiles(string aiFacet) => ("", "");
        public Task<DockerCommandResult> RunAsync(IEnumerable<string> args, Func<string, Task>? onLine = null, CancellationToken ct = default) =>
            Task.FromResult(new DockerCommandResult(0, runningStatus));
    }

    private sealed class RecordingBusClient : ILunaBusClient
    {
        public string SourceId => "sandbox-wt-test";
        public bool IsEnabled => true;
        public bool IsConnected => true;
        public List<(string Exchange, string RoutingKey, object? Payload, IReadOnlyDictionary<string, object?>? Headers)> Published { get; } = [];

        public ValueTask PublishAsync(string exchange, string routingKey, object? payload, IReadOnlyDictionary<string, object?>? headers = null, string? correlationId = null, string? replyTo = null, int ttl = 4, string? targetId = null, CancellationToken ct = default)
        {
            Published.Add((exchange, routingKey, payload, headers));
            return ValueTask.CompletedTask;
        }

        public IDisposable Subscribe(string exchange, Func<string, bool> routingKeyMatcher, Func<LunaBusMessage, CancellationToken, Task> handler) =>
            new NoopDisposable();

        private sealed class NoopDisposable : IDisposable { public void Dispose() { } }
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

    private sealed class NoopPipeline<T> : IPipeline<T>
    {
        public string Name => "noop";
        public IReadOnlyList<PipelineStepMetadata> Steps => [];
        public ValueTask<PipelineResult<T>> ExecuteAsync(T payload, CancellationToken ct = default) =>
            ValueTask.FromResult(new PipelineResult<T>(true, payload, null, false));
    }
}
