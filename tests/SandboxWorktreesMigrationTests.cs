using System.Text.Json.Nodes;
using Luna.NetCore.Sqlite;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;
using LunaSandboxApi.Repositories;
using LunaSandboxApi.Signals;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LunaSandboxApi.Tests;

public sealed class SandboxWorktreesMigrationTests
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
    public async Task MigrationV2ToV3_PreservesAllExistingRowsIdempotently_AndEnforcesCoalesceWorktreeBinding()
    {
        var dbPath = Path.Combine(AppContext.BaseDirectory, $"sandbox-v2-v3-test-{Guid.NewGuid():N}.db");
        try
        {
            // 1. Seed a v2 sandbox.db (without SandboxWorktreesMigration)
            var v2Db = CreateDatabase(dbPath, new SandboxSchemaMigration(), new PersistentSandboxStateMigration());
            await v2Db.EnsureReadyAsync();

            var legacyConfigJson = """
                {
                  "workspaceId": "ws-legacy",
                  "workspaceName": "Legacy WS",
                  "localPath": "/tmp/ws-legacy",
                  "configVersion": 3,
                  "aiFacet": "antigravity",
                  "cliInstallCommand": null,
                  "features": { "git": true, "node": true, "dotnet": false, "python": false },
                  "proxy": { "enabled": false, "noProxy": "localhost,127.0.0.1" },
                  "terminalPort": 7689
                }
                """;

            await v2Db.ExecuteAsync(
                """
                INSERT INTO sandbox_revisions (
                    workspace_id, workspace_name, applied_config_version, ai_facet,
                    terminal_port, container_name, image_tag, last_built_at_utc,
                    last_started_at_utc, last_applied_config_json, bridge_admin_token, last_log
                ) VALUES (
                    'ws-legacy', 'Legacy WS', 3, 'antigravity',
                    7689, 'luna-sandbox-ws-legacy', 'luna-sandbox-antigravity:ws-legacy',
                    '2026-12-20T10:00:00Z', '2026-12-20T10:05:00Z', $cfgJson, 'token-v2-xyz', 'started v2'
                );

                INSERT INTO sandbox_session_groups (id, workspace_id, folder, workitem_id, title, status, created_at)
                VALUES ('umb-v2', 'ws-legacy', 'workitem', 'wi-v2', 'Legacy Workitem', 'active', '2026-12-20T10:10:00Z');

                INSERT INTO sandbox_session_metadata (workspace_id, session_id, folder, umbrella_id, context_json)
                VALUES ('ws-legacy', 'sess-wi-v2', 'workitem', 'umb-v2', '{"workitemId":"wi-v2","workitemTitle":"Legacy Workitem"}');

                INSERT INTO sandbox_sessions (
                    workspace_id, session_id, name, command, cwd, cols, rows,
                    folder, umbrella_id, context_json, status, activity_state,
                    exit_code, created_at, last_activity_at, output_history
                ) VALUES
                (
                    'ws-legacy', 'sess-classic-v2', 'Classic Shell', 'bash', '/workspace', 120, 32,
                    'classic', NULL, NULL, 'exited', 'exited',
                    0, '2026-12-20T10:06:00Z', '2026-12-20T10:07:00Z', $classicHist
                ),
                (
                    'ws-legacy', 'sess-wi-v2', 'Workitem Agent', 'agy', '/workspace', 140, 40,
                    'workitem', 'umb-v2', '{"workitemId":"wi-v2","workitemTitle":"Legacy Workitem"}', 'exited', 'exited',
                    NULL, '2026-12-20T10:11:00Z', '2026-12-20T10:12:00Z', $wiHist
                );
                """,
                cmd => cmd
                    .AddParam("$cfgJson", legacyConfigJson)
                    .AddParam("$classicHist", "classic scrollback line 1\r\n")
                    .AddParam("$wiHist", "workitem scrollback output\r\n"));

            var opts = Options.Create(new SandboxSignalOptions());
            var v2SignalStore = new SqliteSandboxSignalStore(v2Db, opts);
            Assert.True(v2SignalStore.Append(new SandboxSignalEnvelopeDto(
                SignalId: "sig-v2-1",
                Seq: 1,
                Type: "notify",
                WorkspaceId: "ws-legacy",
                SessionId: "sess-classic-v2",
                SessionName: "Classic Shell",
                Folder: "classic",
                UmbrellaId: null,
                Context: null,
                Data: new JsonObject { ["level"] = "info", ["message"] = "preserved signal" },
                LatchedUntilInteraction: false,
                EmittedAt: "2026-12-20T10:06:30Z",
                Origin: "terminal",
                AiSession: false,
                FrontendOnly: true)));

            var v2PolicyRepo = new SqliteSandboxSignalPolicyRepository(v2Db);
            var v2Spam = new SandboxSignalSpamManager(opts, v2PolicyRepo);
            v2Spam.SetWorkspaceEnabled("ws-legacy", false, "v2_kill_switch");
            v2Spam.UpdateSessionPolicy("ws-legacy", "sess-classic-v2", new UpdateSessionSignalPolicyRequestDto(MuteAll: true));

            // 2. Run v3 migration twice to verify additive zero-data-loss & idempotency
            var v3Db = CreateDatabase(
                dbPath,
                new SandboxSchemaMigration(),
                new PersistentSandboxStateMigration(),
                new SandboxWorktreesMigration());
            await v3Db.EnsureReadyAsync();
            await v3Db.EnsureReadyAsync();

            var revRepo = new SqliteSandboxRevisionRepository(v3Db);
            var groupRepo = new SqliteSandboxSessionGroupRepository(v3Db);
            var sessionRepo = new SqliteSandboxSessionRepository(v3Db);
            var worktreeRepo = new SqliteSandboxWorktreeRepository(v3Db);
            var v3SignalStore = new SqliteSandboxSignalStore(v3Db, opts);
            var v3Spam = new SandboxSignalSpamManager(opts, new SqliteSandboxSignalPolicyRepository(v3Db));

            // Assert revision & legacy config JSON deserialized cleanly without Worktrees/RootFolders
            var rev = await revRepo.GetAsync("ws-legacy");
            Assert.NotNull(rev);
            Assert.Equal("Legacy WS", rev!.WorkspaceName);
            Assert.Equal("token-v2-xyz", rev.BridgeAdminToken);
            Assert.Equal("started v2", rev.LastLog);
            Assert.NotNull(rev.LastAppliedConfig);
            Assert.Null(rev.LastAppliedConfig!.Worktrees);
            Assert.Null(rev.LastAppliedConfig.RootFolders);

            // Assert session groups & metadata preserved with WorktreeId == null
            var grp = await groupRepo.GetGroupAsync("ws-legacy", "umb-v2");
            Assert.NotNull(grp);
            Assert.Equal("Legacy Workitem", grp!.Title);
            Assert.Null(grp.WorktreeId);

            var meta = await groupRepo.GetSessionMetadataAsync("ws-legacy", "sess-wi-v2");
            Assert.NotNull(meta);
            Assert.Equal("umb-v2", meta!.UmbrellaId);

            // Assert both classic and workitem sessions + output_history preserved identically
            var allSessions = await sessionRepo.ListSessionsAsync("ws-legacy");
            Assert.Equal(2, allSessions.Count);
            var classic = allSessions.Single(s => s.SessionId == "sess-classic-v2");
            var wiSess = allSessions.Single(s => s.SessionId == "sess-wi-v2");
            Assert.Equal("classic scrollback line 1\r\n", classic.OutputHistory);
            Assert.Null(classic.WorktreeId);
            Assert.Equal("workitem scrollback output\r\n", wiSess.OutputHistory);
            Assert.Null(wiSess.WorktreeId);
            Assert.Equal("wi-v2", wiSess.Context?.WorkitemId);

            // Assert signals, kill switch, and session signal policy preserved
            var signals = v3SignalStore.ListRecent("ws-legacy");
            Assert.Single(signals);
            Assert.Equal("sig-v2-1", signals[0].SignalId);
            Assert.False(v3Spam.IsWorkspaceEnabled("ws-legacy"));
            Assert.True(v3Spam.GetSessionState("ws-legacy", "sess-classic-v2").MuteAll);

            // 3. Assert COALESCE guard on sandbox_sessions and sandbox_session_groups
            await sessionRepo.UpsertSessionAsync(wiSess with { WorktreeId = "wi-v2-wt" });
            await sessionRepo.UpsertSessionAsync(wiSess with { WorktreeId = null, Name = "Updated By Legacy Bridge" });
            var reloadedWi = await sessionRepo.GetSessionAsync("ws-legacy", "sess-wi-v2");
            Assert.NotNull(reloadedWi);
            Assert.Equal("Updated By Legacy Bridge", reloadedWi!.Name);
            Assert.Equal("wi-v2-wt", reloadedWi.WorktreeId);

            await groupRepo.UpsertGroupAsync(grp with { WorktreeId = "wi-v2-wt" });
            await groupRepo.UpsertGroupAsync(grp with { WorktreeId = null, Title = "Renamed By Legacy Bridge" });
            var reloadedGrp = await groupRepo.GetGroupAsync("ws-legacy", "umb-v2");
            Assert.NotNull(reloadedGrp);
            Assert.Equal("Renamed By Legacy Bridge", reloadedGrp!.Title);
            Assert.Equal("wi-v2-wt", reloadedGrp.WorktreeId);

            // 4. Assert worktreeId filter on ListSessionsAsync ("main" matches NULL + "main"; specific ID is exact)
            var mainFiltered = await sessionRepo.ListSessionsAsync("ws-legacy", worktreeId: "main");
            Assert.Single(mainFiltered);
            Assert.Equal("sess-classic-v2", mainFiltered[0].SessionId);

            var wtFiltered = await sessionRepo.ListSessionsAsync("ws-legacy", worktreeId: "wi-v2-wt");
            Assert.Single(wtFiltered);
            Assert.Equal("sess-wi-v2", wtFiltered[0].SessionId);

            // 5. Assert SqliteSandboxWorktreeRepository ordering ("main" first) and SyncLiveWorktreesAsync pruning
            await worktreeRepo.UpsertAsync(new PersistedWorktreeRecord(
                "ws-legacy", "wi-zeta", "Zeta", "workitem", "wi/zeta", "main", "/luna-worktrees/wi-zeta",
                "wi-zeta", SandboxWorktreeStatuses.Ready, 0, 0, [], "2026-12-21T00:00:00Z", "2026-12-21T00:00:00Z"));
            await worktreeRepo.UpsertAsync(new PersistedWorktreeRecord(
                "ws-legacy", "main", "main", "main", "main", "main", "/workspace",
                null, SandboxWorktreeStatuses.Ready, 0, 0, [], "2026-12-22T00:00:00Z", "2026-12-22T00:00:00Z"));
            await worktreeRepo.UpsertAsync(new PersistedWorktreeRecord(
                "ws-legacy", "stale-wt", "Stale", "standalone", "wt/stale", "main", "/luna-worktrees/stale-wt",
                null, SandboxWorktreeStatuses.Ready, 0, 0, [], "2026-12-20T00:00:00Z", "2026-12-20T00:00:00Z"));

            var listed = await worktreeRepo.ListAsync("ws-legacy");
            Assert.Equal(["main", "stale-wt", "wi-zeta"], listed.Select(w => w.WorktreeId).ToArray());

            await worktreeRepo.SyncLiveWorktreesAsync("ws-legacy", [listed[0], listed[2]]);
            var afterSync = await worktreeRepo.ListAsync("ws-legacy");
            Assert.Equal(["main", "wi-zeta"], afterSync.Select(w => w.WorktreeId).ToArray());
        }
        finally
        {
            DeleteDbFiles(dbPath);
        }
    }
}
