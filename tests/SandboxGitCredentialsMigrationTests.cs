using System.Text.Json.Nodes;
using Luna.NetCore.Pipeline;
using Luna.NetCore.Results;
using Luna.NetCore.Sqlite;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Repositories;
using LunaSandboxApi.Services;
using LunaSandboxApi.Signals;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LunaSandboxApi.Tests;

public sealed class SandboxGitCredentialsMigrationTests
{
    private static SqliteDatabase CreateDatabase(string dbPath, params ISqliteMigration[] migrations)
    {
        var connFactory = new SqliteConnectionFactory(Options.Create(new LunaSqliteOptions { DatabasePath = dbPath }));
        var runner = new SqliteMigrationRunner(connFactory, migrations, [], NullLogger<SqliteMigrationRunner>.Instance);
        return new SqliteDatabase(connFactory, runner);
    }

    private static void DeleteDbFiles(string dbPath)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var p = dbPath + suffix;
            if (File.Exists(p)) File.Delete(p);
        }
    }

    [Fact]
    public async Task MigrationV3ToV4_PreservesAllExistingRowsIdempotently_AndSupportsSshKeyCrud()
    {
        var dbPath = Path.Combine(AppContext.BaseDirectory, $"sandbox-v3-v4-test-{Guid.NewGuid():N}.db");
        try
        {
            // 1. Seed a v3 sandbox.db (without SandboxGitCredentialsMigration)
            var v3Db = CreateDatabase(
                dbPath,
                new SandboxSchemaMigration(),
                new PersistentSandboxStateMigration(),
                new SandboxWorktreesMigration());
            await v3Db.EnsureReadyAsync();

            var legacyConfigJson = """
                {
                  "workspaceId": "ws-v3-legacy",
                  "workspaceName": "Legacy V3 WS",
                  "localPath": "/tmp/ws-v3",
                  "configVersion": 4,
                  "aiFacet": "antigravity",
                  "cliInstallCommand": null,
                  "features": { "git": true, "node": true, "dotnet": false, "python": false },
                  "proxy": { "enabled": false, "noProxy": "localhost,127.0.0.1" },
                  "terminalPort": 7691,
                  "rootFolders": ["luna"]
                }
                """;

            await v3Db.ExecuteAsync(
                """
                INSERT INTO sandbox_revisions (
                    workspace_id, workspace_name, applied_config_version, ai_facet,
                    terminal_port, container_name, image_tag, last_built_at_utc,
                    last_started_at_utc, last_applied_config_json, bridge_admin_token, last_log
                ) VALUES (
                    'ws-v3-legacy', 'Legacy V3 WS', 4, 'antigravity',
                    7691, 'luna-sandbox-ws-v3-legacy', 'luna-sandbox-antigravity:ws-v3-legacy',
                    '2026-12-25T10:00:00Z', '2026-12-25T10:05:00Z', $cfgJson, 'token-v3-abc', 'started v3'
                );

                INSERT INTO sandbox_session_groups (id, workspace_id, folder, workitem_id, title, status, created_at, worktree_id)
                VALUES ('umb-v3', 'ws-v3-legacy', 'workitem', 'wi-v3', 'V3 Workitem', 'active', '2026-12-25T10:10:00Z', 'wi-v3');

                INSERT INTO sandbox_session_metadata (workspace_id, session_id, folder, umbrella_id, context_json)
                VALUES ('ws-v3-legacy', 'sess-v3', 'workitem', 'umb-v3', '{"workitemId":"wi-v3","workitemTitle":"V3 Workitem"}');

                INSERT INTO sandbox_sessions (
                    workspace_id, session_id, name, command, cwd, cols, rows,
                    folder, umbrella_id, context_json, status, activity_state,
                    exit_code, created_at, last_activity_at, output_history, worktree_id
                ) VALUES (
                    'ws-v3-legacy', 'sess-v3', 'V3 Agent', 'agy', '/luna-worktrees/wi-v3', 140, 40,
                    'workitem', 'umb-v3', '{"workitemId":"wi-v3","workitemTitle":"V3 Workitem"}', 'exited', 'exited',
                    0, '2026-12-25T10:11:00Z', '2026-12-25T10:12:00Z', $scrollback, 'wi-v3'
                );

                INSERT INTO sandbox_worktrees (
                    workspace_id, worktree_id, name, kind, branch, base_branch,
                    container_path, workitem_id, status, modified_repos_count,
                    changed_files_count, repos_json, created_at, updated_at
                ) VALUES (
                    'ws-v3-legacy', 'wi-v3', 'WI V3', 'workitem', 'wi/v3', 'main',
                    '/luna-worktrees/wi-v3', 'wi-v3', 'ready', 0,
                    0, '[]', '2026-12-25T10:09:00Z', '2026-12-25T10:09:00Z'
                );
                """,
                cmd => cmd
                    .AddParam("$cfgJson", legacyConfigJson)
                    .AddParam("$scrollback", "preserved scrollback\r\n"));

            var sigOpts = Options.Create(new SandboxSignalOptions());
            var v3SignalStore = new SqliteSandboxSignalStore(v3Db, sigOpts);
            Assert.True(v3SignalStore.Append(new SandboxSignalEnvelopeDto(
                SignalId: "sig-v3-1",
                Seq: 1,
                Type: "notify",
                WorkspaceId: "ws-v3-legacy",
                SessionId: "sess-v3",
                SessionName: "V3 Agent",
                Folder: "workitem",
                UmbrellaId: "umb-v3",
                Context: null,
                Data: new JsonObject { ["level"] = "info", ["message"] = "v3 signal" },
                LatchedUntilInteraction: false,
                EmittedAt: "2026-12-25T10:12:30Z",
                Origin: "terminal",
                AiSession: true,
                FrontendOnly: true)));

            var v3PolicyRepo = new SqliteSandboxSignalPolicyRepository(v3Db);
            var v3Spam = new SandboxSignalSpamManager(sigOpts, v3PolicyRepo);
            v3Spam.SetWorkspaceEnabled("ws-v3-legacy", false, "v3_pause");
            v3Spam.UpdateSessionPolicy("ws-v3-legacy", "sess-v3", new UpdateSessionSignalPolicyRequestDto(MuteAll: true));

            // 2. Apply v4 migration twice to verify additive zero-data-loss and idempotency
            var v4Db = CreateDatabase(
                dbPath,
                new SandboxSchemaMigration(),
                new PersistentSandboxStateMigration(),
                new SandboxWorktreesMigration(),
                new SandboxGitCredentialsMigration());
            await v4Db.EnsureReadyAsync();
            await v4Db.EnsureReadyAsync();

            var revRepo = new SqliteSandboxRevisionRepository(v4Db);
            var groupRepo = new SqliteSandboxSessionGroupRepository(v4Db);
            var sessionRepo = new SqliteSandboxSessionRepository(v4Db);
            var worktreeRepo = new SqliteSandboxWorktreeRepository(v4Db);
            var sshKeyRepo = new SqliteSandboxSshKeyRepository(v4Db);
            var v4SignalStore = new SqliteSandboxSignalStore(v4Db, sigOpts);
            var v4Spam = new SandboxSignalSpamManager(sigOpts, new SqliteSandboxSignalPolicyRepository(v4Db));

            // Assert 100% of v3 rows are preserved
            var rev = await revRepo.GetAsync("ws-v3-legacy");
            Assert.NotNull(rev);
            Assert.Equal("Legacy V3 WS", rev!.WorkspaceName);
            Assert.Equal("token-v3-abc", rev.BridgeAdminToken);
            Assert.NotNull(rev.LastAppliedConfig);
            Assert.Null(rev.LastAppliedConfig!.Git);
            Assert.Equal(["luna"], rev.LastAppliedConfig.RootFolders);

            var grp = await groupRepo.GetGroupAsync("ws-v3-legacy", "umb-v3");
            Assert.NotNull(grp);
            Assert.Equal("wi-v3", grp!.WorktreeId);

            var meta = await groupRepo.GetSessionMetadataAsync("ws-v3-legacy", "sess-v3");
            Assert.NotNull(meta);
            Assert.Equal("umb-v3", meta!.UmbrellaId);

            var sess = await sessionRepo.GetSessionAsync("ws-v3-legacy", "sess-v3");
            Assert.NotNull(sess);
            Assert.Equal("preserved scrollback\r\n", sess!.OutputHistory);
            Assert.Equal("wi-v3", sess.WorktreeId);

            var wt = await worktreeRepo.GetAsync("ws-v3-legacy", "wi-v3");
            Assert.NotNull(wt);
            Assert.Equal("wi/v3", wt!.Branch);

            Assert.Single(v4SignalStore.ListRecent("ws-v3-legacy"));
            Assert.False(v4Spam.IsWorkspaceEnabled("ws-v3-legacy"));
            Assert.True(v4Spam.GetSessionState("ws-v3-legacy", "sess-v3").MuteAll);

            // 3. Assert SqliteSandboxSshKeyRepository CRUD, case-insensitive lookup, and created_at_utc preservation
            Assert.Null(await sshKeyRepo.GetAsync("ws-v3-legacy"));

            var initial = await sshKeyRepo.UpsertAsync(new SandboxSshKeyRecord(
                WorkspaceId: "WS-V3-LEGACY",
                SshMode: SandboxSshModes.ContainerKey,
                Algorithm: "ED25519",
                Fingerprint: "SHA256:firstfp",
                PublicKey: "ssh-ed25519 AAAAC3first luna-test",
                ProtectedPrivateKey: "dp-cipher-1",
                StrictHostKeyChecking: SandboxSshHostKeyPolicies.AcceptNew,
                CreatedAtUtc: "2026-12-29T01:00:00Z",
                UpdatedAtUtc: "2026-12-29T01:00:00Z"));
            Assert.Equal("ws-v3-legacy", initial.WorkspaceId);
            Assert.Equal("2026-12-29T01:00:00Z", initial.CreatedAtUtc);

            var fetchedUpper = await sshKeyRepo.GetAsync("WS-V3-LEGACY");
            Assert.NotNull(fetchedUpper);
            Assert.Equal("SHA256:firstfp", fetchedUpper!.Fingerprint);

            var updated = await sshKeyRepo.UpsertAsync(new SandboxSshKeyRecord(
                WorkspaceId: "ws-v3-legacy",
                SshMode: SandboxSshModes.ContainerKey,
                Algorithm: "ED25519",
                Fingerprint: "SHA256:secondfp",
                PublicKey: "ssh-ed25519 AAAAC3second luna-test",
                ProtectedPrivateKey: "dp-cipher-2",
                StrictHostKeyChecking: SandboxSshHostKeyPolicies.Yes,
                CreatedAtUtc: "2026-12-30T99:99:99Z", // Must NOT overwrite original created_at_utc
                UpdatedAtUtc: "2026-12-30T02:00:00Z"));
            Assert.Equal("2026-12-29T01:00:00Z", updated.CreatedAtUtc);
            Assert.Equal("2026-12-30T02:00:00Z", updated.UpdatedAtUtc);
            Assert.Equal("SHA256:secondfp", updated.Fingerprint);
            Assert.Equal("dp-cipher-2", updated.ProtectedPrivateKey);
            Assert.Equal(SandboxSshHostKeyPolicies.Yes, updated.StrictHostKeyChecking);

            Assert.True(await sshKeyRepo.DeleteAsync("WS-V3-LEGACY"));
            Assert.False(await sshKeyRepo.DeleteAsync("ws-v3-legacy"));
            Assert.Null(await sshKeyRepo.GetAsync("ws-v3-legacy"));
        }
        finally
        {
            DeleteDbFiles(dbPath);
        }
    }

    [Fact]
    public async Task SandboxManagerService_StopPreservesSshKey_WhileRemoveDeletesSshKey()
    {
        var dbPath = Path.Combine(AppContext.BaseDirectory, $"sandbox-ssh-lifecycle-{Guid.NewGuid():N}.db");
        try
        {
            var db = CreateDatabase(
                dbPath,
                new SandboxSchemaMigration(),
                new PersistentSandboxStateMigration(),
                new SandboxWorktreesMigration(),
                new SandboxGitCredentialsMigration());
            await db.EnsureReadyAsync();

            var revRepo = new SqliteSandboxRevisionRepository(db);
            var sessRepo = new SqliteSandboxSessionRepository(db);
            var wtRepo = new SqliteSandboxWorktreeRepository(db);
            var sshRepo = new SqliteSandboxSshKeyRepository(db);
            var runtimeState = new SqliteSandboxRuntimeStateStore(revRepo);
            var sigOpts = Options.Create(new SandboxSignalOptions());
            var spam = new SandboxSignalSpamManager(sigOpts, new SqliteSandboxSignalPolicyRepository(db));
            var sigStore = new SqliteSandboxSignalStore(db, sigOpts);
            var docker = new NoopDockerClient();
            var bridgeClient = new OfflineBridgeClient();

            await revRepo.SaveAsync(new SandboxRevisionRecord(
                WorkspaceId: "ws-life",
                WorkspaceName: "Lifecycle WS",
                AppliedConfigVersion: 1,
                AiFacet: "generic",
                TerminalPort: 7699,
                ContainerName: "luna-sandbox-ws-life",
                ImageTag: "luna-sandbox-generic:ws-life",
                LastBuiltAtUtc: DateTime.UtcNow,
                LastStartedAtUtc: DateTime.UtcNow));

            await sshRepo.UpsertAsync(new SandboxSshKeyRecord(
                WorkspaceId: "ws-life",
                SshMode: SandboxSshModes.ContainerKey,
                Algorithm: "ED25519",
                Fingerprint: "SHA256:life",
                PublicKey: "ssh-ed25519 AAAAC3life",
                ProtectedPrivateKey: "protected-key",
                StrictHostKeyChecking: SandboxSshHostKeyPolicies.AcceptNew,
                CreatedAtUtc: DateTime.UtcNow.ToString("O"),
                UpdatedAtUtc: DateTime.UtcNow.ToString("O")));

            var mgr = new SandboxManagerService(
                revRepo,
                sessRepo,
                wtRepo,
                docker,
                runtimeState,
                bridgeClient,
                new NoopSignalRelay(),
                spam,
                sigStore,
                new NoopPipeline<BuildSandboxBag>(),
                new NoopPipeline<StartSandboxBag>(),
                new NoopPipeline<RebuildSandboxBag>(),
                sshRepo);

            // Stop MUST preserve the stored SSH key
            var stopRes = await mgr.StopAsync("ws-life");
            Assert.True(stopRes.IsSuccess);
            Assert.NotNull(await sshRepo.GetAsync("ws-life"));

            // Remove MUST delete the stored SSH key
            var removeRes = await mgr.RemoveAsync("ws-life");
            Assert.True(removeRes.IsSuccess);
            Assert.Null(await sshRepo.GetAsync("ws-life"));
            Assert.Null(await revRepo.GetAsync("ws-life"));
        }
        finally
        {
            DeleteDbFiles(dbPath);
        }
    }

    private sealed class NoopDockerClient : IDockerClientRepository
    {
        public string DockerContextRoot => ".";
        public bool HostDirectoryExists(string path) => true;
        public (string BaseDockerfile, string FacetDockerfile) ResolveDockerfiles(string aiFacet) => ("", "");
        public Task<DockerCommandResult> RunAsync(IEnumerable<string> args, Func<string, Task>? onLine = null, CancellationToken ct = default) =>
            Task.FromResult(new DockerCommandResult(0, "stopped|1"));
    }

    private sealed class OfflineBridgeClient : ISandboxBridgeClient
    {
        public Task<string?> GetOrRecoverAdminTokenAsync(string workspaceId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> TryRecoverAdminTokenFromDockerAsync(string workspaceId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<BridgeHttpResponse> SendJsonWithTokenRecoveryAsync(string workspaceId, int terminalPort, HttpMethod method, string pathAndQuery, string? jsonBody = null, CancellationToken ct = default) =>
            Task.FromResult(new BridgeHttpResponse(System.Net.HttpStatusCode.ServiceUnavailable, "{}"));
        public Task<BridgeHealthProbe?> ProbeHealthAsync(string workspaceId, int terminalPort, bool bypassCache = false, CancellationToken ct = default) =>
            Task.FromResult<BridgeHealthProbe?>(null);
        public Task<BridgeCapabilityCheckResult> CheckCapabilityAsync(string workspaceId, BridgeCapability capability, CancellationToken ct = default) =>
            Task.FromResult(new BridgeCapabilityCheckResult(false, true, false, null, null, null));
        public Task<RawJsonPayload> ToRawJsonOrLegacyUpgradeAsync(string workspaceId, int terminalPort, BridgeCapability capability, BridgeHttpResponse response, CancellationToken ct = default) =>
            Task.FromResult(new RawJsonPayload((int)response.StatusCode, response.Body));
        public void InvalidateHealthCache(string workspaceId) { }
    }

    private sealed class NoopSignalRelay : ISandboxSignalRelayCoordinator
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
