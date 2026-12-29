using Luna.NetCore.Sqlite;
using LunaSandboxApi.Models;
using Microsoft.Data.Sqlite;

namespace LunaSandboxApi.Repositories;

public sealed class SqliteSandboxSessionRepository(SqliteDatabase db) : ISandboxSessionRepository
{
    private const int MaxStoredHistoryChars = 128 * 1024;

    private const string SelectColumns = """
        workspace_id, session_id, name, command, cwd, cols, rows,
        folder, umbrella_id, context_json, status, activity_state,
        exit_code, created_at, last_activity_at, output_history, worktree_id
        """;

    public Task<IReadOnlyList<PersistedSessionRecord>> ListSessionsAsync(
        string workspaceId,
        string? folder = null,
        string? umbrellaId = null,
        string? worktreeId = null,
        CancellationToken ct = default)
    {
        var clauses = new List<string> { "workspace_id = $workspaceId COLLATE NOCASE" };
        if (!string.IsNullOrWhiteSpace(folder))
        {
            clauses.Add("folder = $folder COLLATE NOCASE");
        }
        if (!string.IsNullOrWhiteSpace(umbrellaId))
        {
            clauses.Add("umbrella_id = $umbrellaId COLLATE NOCASE");
        }
        var trimmedWorktree = string.IsNullOrWhiteSpace(worktreeId) ? null : worktreeId.Trim();
        if (trimmedWorktree is not null)
        {
            clauses.Add(string.Equals(trimmedWorktree, "main", StringComparison.OrdinalIgnoreCase)
                ? "(worktree_id = $worktreeId COLLATE NOCASE OR worktree_id IS NULL)"
                : "worktree_id = $worktreeId COLLATE NOCASE");
        }

        var sql = $"""
            SELECT {SelectColumns}
            FROM sandbox_sessions
            WHERE {string.Join(" AND ", clauses)}
            ORDER BY created_at ASC, session_id ASC;
            """;

        return db.QueryAsync(
            sql,
            MapRow,
            cmd =>
            {
                cmd.AddParam("$workspaceId", Normalize(workspaceId));
                if (!string.IsNullOrWhiteSpace(folder)) cmd.AddParam("$folder", folder.Trim());
                if (!string.IsNullOrWhiteSpace(umbrellaId)) cmd.AddParam("$umbrellaId", umbrellaId.Trim());
                if (trimmedWorktree is not null) cmd.AddParam("$worktreeId", trimmedWorktree);
            },
            ct);
    }

    public Task<PersistedSessionRecord?> GetSessionAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default) =>
        db.QuerySingleOrDefaultAsync(
            $"""
            SELECT {SelectColumns}
            FROM sandbox_sessions
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND session_id = $sessionId COLLATE NOCASE
            LIMIT 1;
            """,
            MapRow,
            cmd => cmd
                .AddParam("$workspaceId", Normalize(workspaceId))
                .AddParam("$sessionId", sessionId.Trim()),
            ct);

    public Task UpsertSessionAsync(PersistedSessionRecord session, CancellationToken ct = default)
    {
        var history = TrimHistory(session.OutputHistory);
        return db.ExecuteAsync(
            """
            INSERT INTO sandbox_sessions (
                workspace_id, session_id, name, command, cwd, cols, rows,
                folder, umbrella_id, context_json, status, activity_state,
                exit_code, created_at, last_activity_at, output_history, worktree_id
            ) VALUES (
                $workspaceId, $sessionId, $name, $command, $cwd, $cols, $rows,
                $folder, $umbrellaId, $contextJson, $status, $activityState,
                $exitCode, $createdAt, $lastActivityAt, $outputHistory, $worktreeId
            )
            ON CONFLICT(workspace_id, session_id) DO UPDATE SET
                name = excluded.name,
                command = excluded.command,
                cwd = excluded.cwd,
                cols = excluded.cols,
                rows = excluded.rows,
                folder = excluded.folder,
                umbrella_id = excluded.umbrella_id,
                context_json = COALESCE(excluded.context_json, sandbox_sessions.context_json),
                status = excluded.status,
                activity_state = excluded.activity_state,
                exit_code = excluded.exit_code,
                last_activity_at = CASE
                    WHEN excluded.last_activity_at > sandbox_sessions.last_activity_at THEN excluded.last_activity_at
                    ELSE sandbox_sessions.last_activity_at
                END,
                output_history = COALESCE(excluded.output_history, sandbox_sessions.output_history),
                worktree_id = COALESCE(excluded.worktree_id, sandbox_sessions.worktree_id);
            """,
            cmd => cmd
                .AddParam("$workspaceId", Normalize(session.WorkspaceId))
                .AddParam("$sessionId", session.SessionId.Trim())
                .AddParam("$name", session.Name)
                .AddParam("$command", session.Command)
                .AddParam("$cwd", session.Cwd)
                .AddParam("$cols", session.Cols)
                .AddParam("$rows", session.Rows)
                .AddParam("$folder", session.Folder)
                .AddParam("$umbrellaId", session.UmbrellaId)
                .AddParam("$contextJson", session.Context is null ? null : SqliteJsonSerializer.Serialize(session.Context))
                .AddParam("$status", session.Status)
                .AddParam("$activityState", session.ActivityState)
                .AddParam("$exitCode", session.ExitCode)
                .AddParam("$createdAt", session.CreatedAt)
                .AddParam("$lastActivityAt", session.LastActivityAt)
                .AddParam("$outputHistory", history)
                .AddParam("$worktreeId", string.IsNullOrWhiteSpace(session.WorktreeId) ? null : session.WorktreeId.Trim()),
            ct);
    }

    public Task UpdateSessionNameAsync(string workspaceId, string sessionId, string name, CancellationToken ct = default) =>
        db.ExecuteAsync(
            """
            UPDATE sandbox_sessions
            SET name = $name
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND session_id = $sessionId COLLATE NOCASE;
            """,
            cmd => cmd
                .AddParam("$workspaceId", Normalize(workspaceId))
                .AddParam("$sessionId", sessionId.Trim())
                .AddParam("$name", name.Trim()),
            ct);

    public Task UpdateSessionMetadataAsync(
        string workspaceId,
        string sessionId,
        SessionGroupingMetadata metadata,
        CancellationToken ct = default) =>
        db.ExecuteAsync(
            """
            UPDATE sandbox_sessions
            SET folder = $folder,
                umbrella_id = $umbrellaId,
                context_json = $contextJson
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND session_id = $sessionId COLLATE NOCASE;
            """,
            cmd => cmd
                .AddParam("$workspaceId", Normalize(workspaceId))
                .AddParam("$sessionId", sessionId.Trim())
                .AddParam("$folder", metadata.Folder)
                .AddParam("$umbrellaId", metadata.UmbrellaId)
                .AddParam("$contextJson", metadata.Context is null ? null : SqliteJsonSerializer.Serialize(metadata.Context)),
            ct);

    public Task UpdateSessionActivityAsync(
        string workspaceId,
        string sessionId,
        string lastActivityAt,
        string? activityState = null,
        CancellationToken ct = default) =>
        db.ExecuteAsync(
            """
            UPDATE sandbox_sessions
            SET last_activity_at = $lastActivityAt,
                activity_state = COALESCE($activityState, activity_state)
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND session_id = $sessionId COLLATE NOCASE;
            """,
            cmd => cmd
                .AddParam("$workspaceId", Normalize(workspaceId))
                .AddParam("$sessionId", sessionId.Trim())
                .AddParam("$lastActivityAt", lastActivityAt)
                .AddParam("$activityState", activityState),
            ct);

    public Task UpdateSessionOutputHistoryAsync(
        string workspaceId,
        string sessionId,
        string? outputHistory,
        string? status = null,
        string? activityState = null,
        int? exitCode = null,
        string? lastActivityAt = null,
        CancellationToken ct = default) =>
        db.ExecuteAsync(
            """
            UPDATE sandbox_sessions
            SET output_history = COALESCE($outputHistory, output_history),
                status = COALESCE($status, status),
                activity_state = COALESCE($activityState, activity_state),
                exit_code = CASE WHEN $hasExitCode = 1 THEN $exitCode ELSE exit_code END,
                last_activity_at = COALESCE($lastActivityAt, last_activity_at)
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND session_id = $sessionId COLLATE NOCASE;
            """,
            cmd => cmd
                .AddParam("$workspaceId", Normalize(workspaceId))
                .AddParam("$sessionId", sessionId.Trim())
                .AddParam("$outputHistory", TrimHistory(outputHistory))
                .AddParam("$status", status)
                .AddParam("$activityState", activityState)
                .AddParam("$hasExitCode", exitCode.HasValue ? 1 : 0)
                .AddParam("$exitCode", exitCode)
                .AddParam("$lastActivityAt", lastActivityAt),
            ct);

    public Task MarkAllWorkspaceSessionsExitedAsync(string workspaceId, CancellationToken ct = default) =>
        db.ExecuteAsync(
            """
            UPDATE sandbox_sessions
            SET status = 'exited',
                activity_state = 'exited'
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND status != 'exited';
            """,
            cmd => cmd.AddParam("$workspaceId", Normalize(workspaceId)),
            ct);

    public Task DeleteSessionAsync(string workspaceId, string sessionId, CancellationToken ct = default) =>
        db.ExecuteAsync(
            """
            DELETE FROM sandbox_sessions
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND session_id = $sessionId COLLATE NOCASE;
            """,
            cmd => cmd
                .AddParam("$workspaceId", Normalize(workspaceId))
                .AddParam("$sessionId", sessionId.Trim()),
            ct);

    public Task DeleteSessionsByUmbrellaAsync(string workspaceId, string umbrellaId, CancellationToken ct = default) =>
        db.ExecuteAsync(
            """
            DELETE FROM sandbox_sessions
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND umbrella_id = $umbrellaId COLLATE NOCASE;
            """,
            cmd => cmd
                .AddParam("$workspaceId", Normalize(workspaceId))
                .AddParam("$umbrellaId", umbrellaId.Trim()),
            ct);

    public Task DeleteWorkspaceSessionsAsync(string workspaceId, CancellationToken ct = default) =>
        db.ExecuteAsync(
            "DELETE FROM sandbox_sessions WHERE workspace_id = $workspaceId COLLATE NOCASE;",
            cmd => cmd.AddParam("$workspaceId", Normalize(workspaceId)),
            ct);

    private static PersistedSessionRecord MapRow(SqliteDataReader r) => new(
        WorkspaceId: r.GetString(0),
        SessionId: r.GetString(1),
        Name: r.GetString(2),
        Command: r.GetString(3),
        Cwd: r.GetString(4),
        Cols: r.GetInt32(5),
        Rows: r.GetInt32(6),
        Folder: r.GetString(7),
        UmbrellaId: r.GetNullableString(8),
        Context: SqliteJsonSerializer.DeserializeOrDefault<SessionContextMetadata>(r.GetNullableString(9)),
        Status: r.GetString(10),
        ActivityState: r.GetString(11),
        ExitCode: r.GetNullableInt32(12),
        CreatedAt: r.GetString(13),
        LastActivityAt: r.GetString(14),
        OutputHistory: r.GetNullableString(15),
        WorktreeId: r.GetNullableString(16));

    private static string? TrimHistory(string? history)
    {
        if (history is null) return null;
        return history.Length <= MaxStoredHistoryChars
            ? history
            : history[^MaxStoredHistoryChars..];
    }

    private static string Normalize(string workspaceId) => (workspaceId ?? string.Empty).Trim().ToLowerInvariant();
}
