using Luna.NetCore.Sqlite;
using LunaSandboxApi.Models;
using Microsoft.Data.Sqlite;

namespace LunaSandboxApi.Repositories;

public sealed class SqliteSandboxWorktreeRepository(SqliteDatabase db) : ISandboxWorktreeRepository
{
    private const string SelectColumns = """
        workspace_id, worktree_id, name, kind, branch, base_branch,
        container_path, workitem_id, status, modified_repos_count,
        changed_files_count, repos_json, created_at, updated_at
        """;

    private const string UpsertSql = """
        INSERT INTO sandbox_worktrees (
            workspace_id, worktree_id, name, kind, branch, base_branch,
            container_path, workitem_id, status, modified_repos_count,
            changed_files_count, repos_json, created_at, updated_at
        ) VALUES (
            $workspaceId, $worktreeId, $name, $kind, $branch, $baseBranch,
            $containerPath, $workitemId, $status, $modifiedReposCount,
            $changedFilesCount, $reposJson, $createdAt, $updatedAt
        )
        ON CONFLICT(workspace_id, worktree_id) DO UPDATE SET
            name = excluded.name,
            kind = excluded.kind,
            branch = excluded.branch,
            base_branch = excluded.base_branch,
            container_path = excluded.container_path,
            workitem_id = COALESCE(excluded.workitem_id, sandbox_worktrees.workitem_id),
            status = excluded.status,
            modified_repos_count = excluded.modified_repos_count,
            changed_files_count = excluded.changed_files_count,
            repos_json = excluded.repos_json,
            updated_at = excluded.updated_at;
        """;

    public Task<IReadOnlyList<PersistedWorktreeRecord>> ListAsync(string workspaceId, CancellationToken ct = default) =>
        db.QueryAsync(
            $"""
            SELECT {SelectColumns}
            FROM sandbox_worktrees
            WHERE workspace_id = $workspaceId COLLATE NOCASE
            ORDER BY CASE WHEN LOWER(worktree_id) = 'main' THEN 0 ELSE 1 END, created_at ASC, worktree_id ASC;
            """,
            MapRow,
            cmd => cmd.AddParam("$workspaceId", Normalize(workspaceId)),
            ct);

    public Task<PersistedWorktreeRecord?> GetAsync(string workspaceId, string worktreeId, CancellationToken ct = default) =>
        db.QuerySingleOrDefaultAsync(
            $"""
            SELECT {SelectColumns}
            FROM sandbox_worktrees
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND worktree_id = $worktreeId COLLATE NOCASE
            LIMIT 1;
            """,
            MapRow,
            cmd => cmd
                .AddParam("$workspaceId", Normalize(workspaceId))
                .AddParam("$worktreeId", worktreeId.Trim()),
            ct);

    public Task UpsertAsync(PersistedWorktreeRecord record, CancellationToken ct = default) =>
        db.ExecuteAsync(
            UpsertSql,
            cmd => BindUpsertParams(cmd, record),
            ct);

    public Task SyncLiveWorktreesAsync(
        string workspaceId,
        IReadOnlyList<PersistedWorktreeRecord> liveRecords,
        CancellationToken ct = default) =>
        db.ExecuteInTransactionAsync(async (conn, tx, token) =>
        {
            var ws = Normalize(workspaceId);
            var liveIds = new List<string>(liveRecords.Count);

            foreach (var rec in liveRecords)
            {
                var normalizedRec = rec with { WorkspaceId = ws };
                liveIds.Add(normalizedRec.WorktreeId.Trim());

                await using var upsertCmd = conn.CreateCommand();
                upsertCmd.Transaction = tx;
                upsertCmd.CommandText = UpsertSql;
                BindUpsertParams(upsertCmd, normalizedRec);
                await upsertCmd.ExecuteNonQueryAsync(token);
            }

            await using var pruneCmd = conn.CreateCommand();
            pruneCmd.Transaction = tx;
            pruneCmd.AddParam("$workspaceId", ws);

            if (liveIds.Count == 0)
            {
                pruneCmd.CommandText = "DELETE FROM sandbox_worktrees WHERE workspace_id = $workspaceId COLLATE NOCASE;";
            }
            else
            {
                var placeholders = new string[liveIds.Count];
                for (var i = 0; i < liveIds.Count; i++)
                {
                    var paramName = $"$id{i}";
                    placeholders[i] = $"LOWER({paramName})";
                    pruneCmd.AddParam(paramName, liveIds[i]);
                }

                pruneCmd.CommandText = $"""
                    DELETE FROM sandbox_worktrees
                    WHERE workspace_id = $workspaceId COLLATE NOCASE
                      AND LOWER(worktree_id) NOT IN ({string.Join(", ", placeholders)});
                    """;
            }

            await pruneCmd.ExecuteNonQueryAsync(token);
            return 0;
        }, ct);

    public Task UpdateStatusAsync(
        string workspaceId,
        string worktreeId,
        string status,
        string updatedAt,
        CancellationToken ct = default) =>
        db.ExecuteAsync(
            """
            UPDATE sandbox_worktrees
            SET status = $status,
                updated_at = $updatedAt
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND worktree_id = $worktreeId COLLATE NOCASE;
            """,
            cmd => cmd
                .AddParam("$workspaceId", Normalize(workspaceId))
                .AddParam("$worktreeId", worktreeId.Trim())
                .AddParam("$status", status)
                .AddParam("$updatedAt", updatedAt),
            ct);

    public async Task<bool> DeleteAsync(string workspaceId, string worktreeId, CancellationToken ct = default)
    {
        var affected = await db.ExecuteAsync(
            """
            DELETE FROM sandbox_worktrees
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND worktree_id = $worktreeId COLLATE NOCASE;
            """,
            cmd => cmd
                .AddParam("$workspaceId", Normalize(workspaceId))
                .AddParam("$worktreeId", worktreeId.Trim()),
            ct);
        return affected > 0;
    }

    public Task DeleteWorkspaceWorktreesAsync(string workspaceId, CancellationToken ct = default) =>
        db.ExecuteAsync(
            "DELETE FROM sandbox_worktrees WHERE workspace_id = $workspaceId COLLATE NOCASE;",
            cmd => cmd.AddParam("$workspaceId", Normalize(workspaceId)),
            ct);

    private static void BindUpsertParams(SqliteCommand cmd, PersistedWorktreeRecord record)
    {
        cmd.AddParam("$workspaceId", Normalize(record.WorkspaceId))
            .AddParam("$worktreeId", record.WorktreeId.Trim())
            .AddParam("$name", record.Name)
            .AddParam("$kind", record.Kind)
            .AddParam("$branch", record.Branch)
            .AddParam("$baseBranch", record.BaseBranch)
            .AddParam("$containerPath", record.ContainerPath)
            .AddParam("$workitemId", record.WorkitemId)
            .AddParam("$status", record.Status)
            .AddParam("$modifiedReposCount", record.ModifiedReposCount)
            .AddParam("$changedFilesCount", record.ChangedFilesCount)
            .AddParam("$reposJson", SqliteJsonSerializer.Serialize(record.Repos ?? []))
            .AddParam("$createdAt", record.CreatedAt)
            .AddParam("$updatedAt", record.UpdatedAt);
    }

    private static PersistedWorktreeRecord MapRow(SqliteDataReader r) => new(
        WorkspaceId: r.GetString(0),
        WorktreeId: r.GetString(1),
        Name: r.GetString(2),
        Kind: r.GetString(3),
        Branch: r.GetString(4),
        BaseBranch: r.GetString(5),
        ContainerPath: r.GetString(6),
        WorkitemId: r.GetNullableString(7),
        Status: r.GetString(8),
        ModifiedReposCount: r.GetInt32(9),
        ChangedFilesCount: r.GetInt32(10),
        Repos: SqliteJsonSerializer.DeserializeOrDefault<List<WorktreeRepoStateRecord>>(r.GetNullableString(11)) ?? [],
        CreatedAt: r.GetString(12),
        UpdatedAt: r.GetString(13));

    private static string Normalize(string workspaceId) => (workspaceId ?? string.Empty).Trim().ToLowerInvariant();
}
