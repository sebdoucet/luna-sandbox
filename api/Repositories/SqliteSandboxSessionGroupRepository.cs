using Luna.NetCore.Sqlite;
using LunaSandboxApi.Models;
using Microsoft.Data.Sqlite;

namespace LunaSandboxApi.Repositories;

public sealed class SqliteSandboxSessionGroupRepository(SqliteDatabase db) : ISandboxSessionGroupRepository
{
    private const string ListGroupsSql = """
        SELECT id, workspace_id, folder, workitem_id, title, status, created_at, worktree_id
        FROM sandbox_session_groups
        WHERE workspace_id = $workspaceId COLLATE NOCASE
        ORDER BY created_at ASC;
        """;

    private const string GetGroupSql = """
        SELECT id, workspace_id, folder, workitem_id, title, status, created_at, worktree_id
        FROM sandbox_session_groups
        WHERE workspace_id = $workspaceId COLLATE NOCASE AND id = $id COLLATE NOCASE
        LIMIT 1;
        """;

    private const string FindGroupByWorkitemSql = """
        SELECT id, workspace_id, folder, workitem_id, title, status, created_at, worktree_id
        FROM sandbox_session_groups
        WHERE workspace_id = $workspaceId COLLATE NOCASE AND workitem_id = $workitemId COLLATE NOCASE
        LIMIT 1;
        """;

    public Task<IReadOnlyList<SessionGroupRecord>> ListGroupsAsync(string workspaceId, CancellationToken ct = default) =>
        db.QueryAsync(
            ListGroupsSql,
            MapGroup,
            cmd => cmd.AddParam("$workspaceId", Normalize(workspaceId)),
            ct);

    public Task<SessionGroupRecord?> GetGroupAsync(string workspaceId, string umbrellaId, CancellationToken ct = default) =>
        db.QuerySingleOrDefaultAsync(
            GetGroupSql,
            MapGroup,
            cmd => cmd.AddParam("$workspaceId", Normalize(workspaceId)).AddParam("$id", umbrellaId.Trim()),
            ct);

    public Task<SessionGroupRecord?> FindGroupByWorkitemAsync(string workspaceId, string workitemId, CancellationToken ct = default) =>
        db.QuerySingleOrDefaultAsync(
            FindGroupByWorkitemSql,
            MapGroup,
            cmd => cmd.AddParam("$workspaceId", Normalize(workspaceId)).AddParam("$workitemId", workitemId.Trim()),
            ct);

    public async Task<SessionGroupRecord> UpsertGroupAsync(SessionGroupRecord group, CancellationToken ct = default)
    {
        var normalized = group with { WorkspaceId = Normalize(group.WorkspaceId) };
        await db.ExecuteAsync(
            """
            INSERT INTO sandbox_session_groups (id, workspace_id, folder, workitem_id, title, status, created_at, worktree_id)
            VALUES ($id, $workspaceId, $folder, $workitemId, $title, $status, $createdAt, $worktreeId)
            ON CONFLICT(id) DO UPDATE SET
                workspace_id = excluded.workspace_id,
                folder = excluded.folder,
                workitem_id = excluded.workitem_id,
                title = excluded.title,
                status = excluded.status,
                worktree_id = COALESCE(excluded.worktree_id, sandbox_session_groups.worktree_id);
            """,
            cmd => cmd
                .AddParam("$id", normalized.Id)
                .AddParam("$workspaceId", normalized.WorkspaceId)
                .AddParam("$folder", normalized.Folder)
                .AddParam("$workitemId", normalized.WorkitemId)
                .AddParam("$title", normalized.Title)
                .AddParam("$status", normalized.Status)
                .AddParam("$createdAt", normalized.CreatedAt)
                .AddParam("$worktreeId", string.IsNullOrWhiteSpace(normalized.WorktreeId) ? null : normalized.WorktreeId.Trim()),
            ct);
        return normalized;
    }

    public Task<(bool Found, IReadOnlyList<string> ChildSessionIds)> RemoveGroupAsync(
        string workspaceId,
        string umbrellaId,
        bool removeChildMetadata = true,
        CancellationToken ct = default) =>
        db.ExecuteInTransactionAsync(async (conn, tx, token) =>
        {
            var ws = Normalize(workspaceId);
            var umb = umbrellaId.Trim();

            var children = new List<string>();
            await using (var selCmd = conn.CreateCommand())
            {
                selCmd.Transaction = tx;
                selCmd.CommandText = """
                    SELECT session_id FROM sandbox_session_metadata
                    WHERE workspace_id = $workspaceId COLLATE NOCASE
                      AND umbrella_id = $umbrellaId COLLATE NOCASE;
                    """;
                selCmd.AddParam("$workspaceId", ws).AddParam("$umbrellaId", umb);
                await using var reader = await selCmd.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    children.Add(reader.GetString(0));
                }
            }

            if (removeChildMetadata && children.Count > 0)
            {
                await using var delMeta = conn.CreateCommand();
                delMeta.Transaction = tx;
                delMeta.CommandText = """
                    DELETE FROM sandbox_session_metadata
                    WHERE workspace_id = $workspaceId COLLATE NOCASE
                      AND umbrella_id = $umbrellaId COLLATE NOCASE;
                    """;
                delMeta.AddParam("$workspaceId", ws).AddParam("$umbrellaId", umb);
                await delMeta.ExecuteNonQueryAsync(token);
            }

            await using var delGrp = conn.CreateCommand();
            delGrp.Transaction = tx;
            delGrp.CommandText = """
                DELETE FROM sandbox_session_groups
                WHERE workspace_id = $workspaceId COLLATE NOCASE
                  AND id = $id COLLATE NOCASE;
                """;
            delGrp.AddParam("$workspaceId", ws).AddParam("$id", umb);
            var found = await delGrp.ExecuteNonQueryAsync(token) > 0;

            return (found, (IReadOnlyList<string>)children);
        }, ct);

    public Task<SessionGroupingMetadata?> GetSessionMetadataAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default) =>
        db.QuerySingleOrDefaultAsync(
            """
            SELECT folder, umbrella_id, context_json
            FROM sandbox_session_metadata
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND session_id = $sessionId COLLATE NOCASE
            LIMIT 1;
            """,
            r => new SessionGroupingMetadata(
                Folder: r.GetString(0),
                UmbrellaId: r.GetNullableString(1),
                Context: SqliteJsonSerializer.DeserializeOrDefault<SessionContextMetadata>(r.GetNullableString(2))),
            cmd => cmd.AddParam("$workspaceId", Normalize(workspaceId)).AddParam("$sessionId", sessionId.Trim()),
            ct);

    public Task UpsertSessionMetadataAsync(
        string workspaceId,
        string sessionId,
        SessionGroupingMetadata metadata,
        CancellationToken ct = default) =>
        db.ExecuteAsync(
            """
            INSERT INTO sandbox_session_metadata (workspace_id, session_id, folder, umbrella_id, context_json)
            VALUES ($workspaceId, $sessionId, $folder, $umbrellaId, $contextJson)
            ON CONFLICT(workspace_id, session_id) DO UPDATE SET
                folder = excluded.folder,
                umbrella_id = excluded.umbrella_id,
                context_json = excluded.context_json;
            """,
            cmd => cmd
                .AddParam("$workspaceId", Normalize(workspaceId))
                .AddParam("$sessionId", sessionId.Trim())
                .AddParam("$folder", metadata.Folder)
                .AddParam("$umbrellaId", metadata.UmbrellaId)
                .AddParam("$contextJson", metadata.Context is null ? null : SqliteJsonSerializer.Serialize(metadata.Context)),
            ct);

    public Task RemoveSessionMetadataAsync(string workspaceId, string sessionId, CancellationToken ct = default) =>
        db.ExecuteAsync(
            """
            DELETE FROM sandbox_session_metadata
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND session_id = $sessionId COLLATE NOCASE;
            """,
            cmd => cmd.AddParam("$workspaceId", Normalize(workspaceId)).AddParam("$sessionId", sessionId.Trim()),
            ct);

    private static SessionGroupRecord MapGroup(SqliteDataReader r) => new(
        Id: r.GetString(0),
        WorkspaceId: r.GetString(1),
        Folder: r.GetString(2),
        WorkitemId: r.GetString(3),
        Title: r.GetString(4),
        Status: r.GetString(5),
        CreatedAt: r.GetString(6),
        WorktreeId: r.GetNullableString(7));

    private static string Normalize(string workspaceId) => (workspaceId ?? string.Empty).Trim().ToLowerInvariant();
}
