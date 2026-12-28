using Luna.NetCore.Sqlite;
using LunaSandboxApi.Models;
using Microsoft.Data.Sqlite;

namespace LunaSandboxApi.Repositories;

public sealed class SqliteSandboxRevisionRepository(SqliteDatabase db) : ISandboxRevisionRepository
{
    private const string GetAllSql = """
        SELECT workspace_id, workspace_name, applied_config_version, ai_facet,
               terminal_port, container_name, image_tag, last_built_at_utc,
               last_started_at_utc, last_applied_config_json,
               bridge_admin_token, last_log
        FROM sandbox_revisions
        ORDER BY workspace_name COLLATE NOCASE ASC;
        """;

    private const string GetByWorkspaceSql = """
        SELECT workspace_id, workspace_name, applied_config_version, ai_facet,
               terminal_port, container_name, image_tag, last_built_at_utc,
               last_started_at_utc, last_applied_config_json,
               bridge_admin_token, last_log
        FROM sandbox_revisions
        WHERE workspace_id = $workspaceId COLLATE NOCASE
        LIMIT 1;
        """;

    public Task<IReadOnlyList<SandboxRevisionRecord>> GetAllAsync(CancellationToken ct = default) =>
        db.QueryAsync(GetAllSql, MapRow, ct: ct);

    public Task<SandboxRevisionRecord?> GetAsync(string workspaceId, CancellationToken ct = default) =>
        db.QuerySingleOrDefaultAsync(
            GetByWorkspaceSql,
            MapRow,
            cmd => cmd.AddParam("$workspaceId", workspaceId.Trim().ToLowerInvariant()),
            ct);

    public async Task<SandboxRevisionRecord> SaveAsync(SandboxRevisionRecord record, CancellationToken ct = default)
    {
        var normalized = record with { WorkspaceId = record.WorkspaceId.Trim().ToLowerInvariant() };
        await db.ExecuteAsync(
            """
            INSERT INTO sandbox_revisions (
                workspace_id, workspace_name, applied_config_version, ai_facet,
                terminal_port, container_name, image_tag, last_built_at_utc,
                last_started_at_utc, last_applied_config_json,
                bridge_admin_token, last_log
            ) VALUES (
                $workspaceId, $workspaceName, $appliedConfigVersion, $aiFacet,
                $terminalPort, $containerName, $imageTag, $lastBuiltAtUtc,
                $lastStartedAtUtc, $lastAppliedConfigJson,
                $bridgeAdminToken, $lastLog
            )
            ON CONFLICT(workspace_id) DO UPDATE SET
                workspace_name = excluded.workspace_name,
                applied_config_version = excluded.applied_config_version,
                ai_facet = excluded.ai_facet,
                terminal_port = excluded.terminal_port,
                container_name = excluded.container_name,
                image_tag = excluded.image_tag,
                last_built_at_utc = excluded.last_built_at_utc,
                last_started_at_utc = excluded.last_started_at_utc,
                last_applied_config_json = excluded.last_applied_config_json,
                bridge_admin_token = COALESCE(excluded.bridge_admin_token, sandbox_revisions.bridge_admin_token),
                last_log = COALESCE(excluded.last_log, sandbox_revisions.last_log);
            """,
            cmd => cmd
                .AddParam("$workspaceId", normalized.WorkspaceId)
                .AddParam("$workspaceName", normalized.WorkspaceName)
                .AddParam("$appliedConfigVersion", normalized.AppliedConfigVersion)
                .AddParam("$aiFacet", normalized.AiFacet)
                .AddParam("$terminalPort", normalized.TerminalPort)
                .AddParam("$containerName", normalized.ContainerName)
                .AddParam("$imageTag", normalized.ImageTag)
                .AddParam("$lastBuiltAtUtc", normalized.LastBuiltAtUtc)
                .AddParam("$lastStartedAtUtc", normalized.LastStartedAtUtc)
                .AddParam("$lastAppliedConfigJson", normalized.LastAppliedConfig is null ? null : SqliteJsonSerializer.Serialize(normalized.LastAppliedConfig))
                .AddParam("$bridgeAdminToken", normalized.BridgeAdminToken)
                .AddParam("$lastLog", normalized.LastLog),
            ct);
        return normalized;
    }

    public Task UpdateBridgeAdminTokenAsync(string workspaceId, string? token, CancellationToken ct = default) =>
        db.ExecuteAsync(
            """
            UPDATE sandbox_revisions
            SET bridge_admin_token = $token
            WHERE workspace_id = $workspaceId COLLATE NOCASE;
            """,
            cmd => cmd
                .AddParam("$workspaceId", workspaceId.Trim().ToLowerInvariant())
                .AddParam("$token", token),
            ct);

    public Task UpdateLastLogAsync(string workspaceId, string? log, CancellationToken ct = default) =>
        db.ExecuteAsync(
            """
            UPDATE sandbox_revisions
            SET last_log = $log
            WHERE workspace_id = $workspaceId COLLATE NOCASE;
            """,
            cmd => cmd
                .AddParam("$workspaceId", workspaceId.Trim().ToLowerInvariant())
                .AddParam("$log", log),
            ct);

    public async Task<bool> RemoveAsync(string workspaceId, CancellationToken ct = default)
    {
        var affected = await db.ExecuteAsync(
            "DELETE FROM sandbox_revisions WHERE workspace_id = $workspaceId COLLATE NOCASE;",
            cmd => cmd.AddParam("$workspaceId", workspaceId.Trim().ToLowerInvariant()),
            ct);
        return affected > 0;
    }

    private static SandboxRevisionRecord MapRow(SqliteDataReader r) => new(
        WorkspaceId: r.GetString(0),
        WorkspaceName: r.GetString(1),
        AppliedConfigVersion: r.GetNullableInt32(2),
        AiFacet: r.GetString(3),
        TerminalPort: r.GetInt32(4),
        ContainerName: r.GetString(5),
        ImageTag: r.GetString(6),
        LastBuiltAtUtc: r.GetNullableUtcDateTime(7),
        LastStartedAtUtc: r.GetNullableUtcDateTime(8),
        LastAppliedConfig: SqliteJsonSerializer.DeserializeOrDefault<SandboxRuntimeConfig>(r.GetNullableString(9)),
        BridgeAdminToken: r.GetNullableString(10),
        LastLog: r.GetNullableString(11));
}
