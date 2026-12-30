using Luna.NetCore.Sqlite;
using Microsoft.Data.Sqlite;

namespace LunaSandboxApi.Repositories;

public sealed class SandboxSchemaMigration : ISqliteMigration
{
    public int Version => 1;
    public string Name => "initial_sandbox_schema";

    public async Task ApplyAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS sandbox_revisions (
                workspace_id TEXT PRIMARY KEY COLLATE NOCASE,
                workspace_name TEXT NOT NULL,
                applied_config_version INTEGER NULL,
                ai_facet TEXT NOT NULL,
                terminal_port INTEGER NOT NULL,
                container_name TEXT NOT NULL,
                image_tag TEXT NOT NULL,
                last_built_at_utc TEXT NULL,
                last_started_at_utc TEXT NULL,
                last_applied_config_json TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS sandbox_session_groups (
                id TEXT PRIMARY KEY COLLATE NOCASE,
                workspace_id TEXT NOT NULL COLLATE NOCASE,
                folder TEXT NOT NULL,
                workitem_id TEXT NOT NULL COLLATE NOCASE,
                title TEXT NOT NULL,
                status TEXT NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_sandbox_session_groups_ws ON sandbox_session_groups (workspace_id COLLATE NOCASE);

            CREATE TABLE IF NOT EXISTS sandbox_session_metadata (
                workspace_id TEXT NOT NULL COLLATE NOCASE,
                session_id TEXT NOT NULL COLLATE NOCASE,
                folder TEXT NOT NULL,
                umbrella_id TEXT NULL,
                context_json TEXT NULL,
                PRIMARY KEY (workspace_id, session_id)
            );
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

public sealed class PersistentSandboxStateMigration : ISqliteMigration
{
    public int Version => 2;
    public string Name => "persist_sandbox_sessions_runtime_and_signals";

    public async Task ApplyAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct = default)
    {
        await EnsureColumnAsync(connection, transaction, "sandbox_revisions", "bridge_admin_token", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, transaction, "sandbox_revisions", "last_log", "TEXT NULL", ct);

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS sandbox_sessions (
                workspace_id TEXT NOT NULL COLLATE NOCASE,
                session_id TEXT NOT NULL COLLATE NOCASE,
                name TEXT NOT NULL,
                command TEXT NOT NULL,
                cwd TEXT NOT NULL,
                cols INTEGER NOT NULL DEFAULT 120,
                rows INTEGER NOT NULL DEFAULT 32,
                folder TEXT NOT NULL DEFAULT 'classic',
                umbrella_id TEXT NULL,
                context_json TEXT NULL,
                status TEXT NOT NULL DEFAULT 'exited',
                activity_state TEXT NOT NULL DEFAULT 'exited',
                exit_code INTEGER NULL,
                created_at TEXT NOT NULL,
                last_activity_at TEXT NOT NULL,
                output_history TEXT NULL,
                PRIMARY KEY (workspace_id, session_id)
            );

            CREATE INDEX IF NOT EXISTS ix_sandbox_sessions_ws
                ON sandbox_sessions (workspace_id COLLATE NOCASE);

            CREATE INDEX IF NOT EXISTS ix_sandbox_sessions_ws_umbrella
                ON sandbox_sessions (workspace_id COLLATE NOCASE, umbrella_id COLLATE NOCASE);

            CREATE TABLE IF NOT EXISTS sandbox_signals (
                workspace_id TEXT NOT NULL COLLATE NOCASE,
                signal_id TEXT NOT NULL,
                seq INTEGER NOT NULL,
                type TEXT NOT NULL,
                session_id TEXT NOT NULL COLLATE NOCASE,
                session_name TEXT NOT NULL,
                folder TEXT NOT NULL,
                umbrella_id TEXT NULL,
                context_json TEXT NULL,
                data_json TEXT NOT NULL,
                latched_until_interaction INTEGER NOT NULL DEFAULT 0,
                emitted_at TEXT NOT NULL,
                origin TEXT NOT NULL,
                ai_session INTEGER NOT NULL DEFAULT 0,
                frontend_only INTEGER NOT NULL DEFAULT 1,
                PRIMARY KEY (workspace_id, signal_id)
            );

            CREATE INDEX IF NOT EXISTS ix_sandbox_signals_ws_seq
                ON sandbox_signals (workspace_id COLLATE NOCASE, seq DESC);

            CREATE INDEX IF NOT EXISTS ix_sandbox_signals_ws_session
                ON sandbox_signals (workspace_id COLLATE NOCASE, session_id COLLATE NOCASE);

            CREATE TABLE IF NOT EXISTS sandbox_signal_settings (
                scope_key TEXT PRIMARY KEY COLLATE NOCASE,
                enabled INTEGER NOT NULL DEFAULT 1,
                reason TEXT NULL,
                updated_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS sandbox_session_signal_policies (
                workspace_id TEXT NOT NULL COLLATE NOCASE,
                session_id TEXT NOT NULL COLLATE NOCASE,
                disconnected INTEGER NOT NULL DEFAULT 0,
                disconnect_reason TEXT NULL,
                mute_all INTEGER NOT NULL DEFAULT 0,
                muted_types_json TEXT NOT NULL DEFAULT '[]',
                latched_types_json TEXT NOT NULL DEFAULT '[]',
                suppressed_counts_json TEXT NOT NULL DEFAULT '{}',
                updated_at_utc TEXT NOT NULL,
                PRIMARY KEY (workspace_id, session_id)
            );

            CREATE INDEX IF NOT EXISTS ix_sandbox_signal_policies_ws
                ON sandbox_session_signal_policies (workspace_id COLLATE NOCASE);
            """;
        await cmd.ExecuteNonQueryAsync(ct);

        // Backfill any historical session metadata into sandbox_sessions as exited so previous sessions are not lost
        var nowIso = DateTime.UtcNow.ToString("O");
        await using var backfill = connection.CreateCommand();
        backfill.Transaction = transaction;
        backfill.CommandText = """
            INSERT OR IGNORE INTO sandbox_sessions (
                workspace_id, session_id, name, command, cwd, cols, rows,
                folder, umbrella_id, context_json, status, activity_state,
                exit_code, created_at, last_activity_at, output_history
            )
            SELECT
                m.workspace_id,
                m.session_id,
                COALESCE(
                    NULLIF(TRIM(json_extract(m.context_json, '$.stepTitle') || ' · ' || json_extract(m.context_json, '$.stageName')), '·'),
                    'Session · ' || substr(m.session_id, 1, 4)
                ),
                'bash',
                '/workspace',
                120,
                32,
                m.folder,
                m.umbrella_id,
                m.context_json,
                'exited',
                'exited',
                NULL,
                COALESCE(g.created_at, $nowIso),
                COALESCE(g.created_at, $nowIso),
                NULL
            FROM sandbox_session_metadata m
            LEFT JOIN sandbox_session_groups g
                ON g.workspace_id = m.workspace_id COLLATE NOCASE
               AND g.id = m.umbrella_id COLLATE NOCASE;
            """;
        backfill.Parameters.AddWithValue("$nowIso", nowIso);
        await backfill.ExecuteNonQueryAsync(ct);
    }

    internal static async Task EnsureColumnAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string tableName,
        string columnName,
        string columnDefinition,
        CancellationToken ct)
    {
        var exists = false;
        await using (var checkCmd = connection.CreateCommand())
        {
            checkCmd.Transaction = transaction;
            checkCmd.CommandText = $"PRAGMA table_info({tableName});";
            await using var reader = await checkCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (!exists)
        {
            await using var alterCmd = connection.CreateCommand();
            alterCmd.Transaction = transaction;
            alterCmd.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinition};";
            await alterCmd.ExecuteNonQueryAsync(ct);
        }
    }
}

public sealed class SandboxWorktreesMigration : ISqliteMigration
{
    public int Version => 3;
    public string Name => "add_sandbox_worktrees_and_session_binding";

    public async Task ApplyAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct = default)
    {
        await PersistentSandboxStateMigration.EnsureColumnAsync(connection, transaction, "sandbox_sessions", "worktree_id", "TEXT NULL", ct);
        await PersistentSandboxStateMigration.EnsureColumnAsync(connection, transaction, "sandbox_session_groups", "worktree_id", "TEXT NULL", ct);

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS sandbox_worktrees (
                workspace_id TEXT NOT NULL COLLATE NOCASE,
                worktree_id TEXT NOT NULL COLLATE NOCASE,
                name TEXT NOT NULL,
                kind TEXT NOT NULL DEFAULT 'standalone',
                branch TEXT NOT NULL DEFAULT 'main',
                base_branch TEXT NOT NULL DEFAULT 'main',
                container_path TEXT NOT NULL,
                workitem_id TEXT NULL COLLATE NOCASE,
                status TEXT NOT NULL DEFAULT 'ready',
                modified_repos_count INTEGER NOT NULL DEFAULT 0,
                changed_files_count INTEGER NOT NULL DEFAULT 0,
                repos_json TEXT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (workspace_id, worktree_id)
            );

            CREATE INDEX IF NOT EXISTS ix_sandbox_worktrees_ws
                ON sandbox_worktrees (workspace_id COLLATE NOCASE);

            CREATE INDEX IF NOT EXISTS ix_sandbox_worktrees_workitem
                ON sandbox_worktrees (workspace_id COLLATE NOCASE, workitem_id COLLATE NOCASE);
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

public sealed class SandboxGitCredentialsMigration : ISqliteMigration
{
    public int Version => 4;
    public string Name => "add_sandbox_ssh_keys";

    public async Task ApplyAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS sandbox_ssh_keys (
                workspace_id TEXT PRIMARY KEY COLLATE NOCASE,
                ssh_mode TEXT NOT NULL DEFAULT 'container-key',
                algorithm TEXT NOT NULL,
                fingerprint TEXT NOT NULL,
                public_key TEXT NOT NULL,
                protected_private_key TEXT NOT NULL,
                strict_host_key_checking TEXT NOT NULL DEFAULT 'accept-new',
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
