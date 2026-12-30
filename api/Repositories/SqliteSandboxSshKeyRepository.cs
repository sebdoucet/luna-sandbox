using Luna.NetCore.Sqlite;
using LunaSandboxApi.Models;
using Microsoft.Data.Sqlite;

namespace LunaSandboxApi.Repositories;

public sealed class SqliteSandboxSshKeyRepository(SqliteDatabase db) : ISandboxSshKeyRepository
{
    private const string SelectColumns = """
        workspace_id, ssh_mode, algorithm, fingerprint, public_key,
        protected_private_key, strict_host_key_checking, created_at_utc, updated_at_utc
        """;

    public Task<SandboxSshKeyRecord?> GetAsync(string workspaceId, CancellationToken ct = default) =>
        db.QuerySingleOrDefaultAsync(
            $"""
            SELECT {SelectColumns}
            FROM sandbox_ssh_keys
            WHERE workspace_id = $workspaceId COLLATE NOCASE
            LIMIT 1;
            """,
            MapRow,
            cmd => cmd.AddParam("$workspaceId", Normalize(workspaceId)),
            ct);

    public async Task<SandboxSshKeyRecord> UpsertAsync(SandboxSshKeyRecord record, CancellationToken ct = default)
    {
        var normalized = record with { WorkspaceId = Normalize(record.WorkspaceId) };
        await db.ExecuteAsync(
            """
            INSERT INTO sandbox_ssh_keys (
                workspace_id, ssh_mode, algorithm, fingerprint, public_key,
                protected_private_key, strict_host_key_checking, created_at_utc, updated_at_utc
            ) VALUES (
                $workspaceId, $sshMode, $algorithm, $fingerprint, $publicKey,
                $protectedPrivateKey, $strictHostKeyChecking, $createdAtUtc, $updatedAtUtc
            )
            ON CONFLICT(workspace_id) DO UPDATE SET
                ssh_mode = excluded.ssh_mode,
                algorithm = excluded.algorithm,
                fingerprint = excluded.fingerprint,
                public_key = excluded.public_key,
                protected_private_key = excluded.protected_private_key,
                strict_host_key_checking = excluded.strict_host_key_checking,
                updated_at_utc = excluded.updated_at_utc;
            """,
            cmd => cmd
                .AddParam("$workspaceId", normalized.WorkspaceId)
                .AddParam("$sshMode", normalized.SshMode)
                .AddParam("$algorithm", normalized.Algorithm)
                .AddParam("$fingerprint", normalized.Fingerprint)
                .AddParam("$publicKey", normalized.PublicKey)
                .AddParam("$protectedPrivateKey", normalized.ProtectedPrivateKey)
                .AddParam("$strictHostKeyChecking", normalized.StrictHostKeyChecking)
                .AddParam("$createdAtUtc", normalized.CreatedAtUtc)
                .AddParam("$updatedAtUtc", normalized.UpdatedAtUtc),
            ct);

        return await GetAsync(normalized.WorkspaceId, ct) ?? normalized;
    }

    public async Task<bool> DeleteAsync(string workspaceId, CancellationToken ct = default)
    {
        var affected = await db.ExecuteAsync(
            "DELETE FROM sandbox_ssh_keys WHERE workspace_id = $workspaceId COLLATE NOCASE;",
            cmd => cmd.AddParam("$workspaceId", Normalize(workspaceId)),
            ct);
        return affected > 0;
    }

    private static SandboxSshKeyRecord MapRow(SqliteDataReader r) => new(
        WorkspaceId: r.GetString(0),
        SshMode: r.GetString(1),
        Algorithm: r.GetString(2),
        Fingerprint: r.GetString(3),
        PublicKey: r.GetString(4),
        ProtectedPrivateKey: r.GetString(5),
        StrictHostKeyChecking: r.GetString(6),
        CreatedAtUtc: r.GetString(7),
        UpdatedAtUtc: r.GetString(8));

    private static string Normalize(string workspaceId) => (workspaceId ?? string.Empty).Trim().ToLowerInvariant();
}
