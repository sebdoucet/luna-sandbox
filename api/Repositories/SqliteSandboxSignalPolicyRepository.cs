using Luna.NetCore.Sqlite;
using LunaSandboxApi.Models;
using Microsoft.Data.Sqlite;

namespace LunaSandboxApi.Repositories;

public sealed class SqliteSandboxSignalPolicyRepository(SqliteDatabase db) : ISandboxSignalPolicyRepository
{
    public IReadOnlyList<PersistedSignalSetting> ListSettings() =>
        db.QueryAsync(
            """
            SELECT scope_key, enabled, reason, updated_at_utc
            FROM sandbox_signal_settings;
            """,
            r => new PersistedSignalSetting(
                ScopeKey: r.GetString(0),
                Enabled: r.GetInt32(1) != 0,
                Reason: r.GetNullableString(2),
                UpdatedAtUtc: r.GetString(3)))
            .GetAwaiter().GetResult();

    public void UpsertSetting(PersistedSignalSetting setting)
    {
        db.ExecuteAsync(
            """
            INSERT INTO sandbox_signal_settings (scope_key, enabled, reason, updated_at_utc)
            VALUES ($scopeKey, $enabled, $reason, $updatedAtUtc)
            ON CONFLICT(scope_key) DO UPDATE SET
                enabled = excluded.enabled,
                reason = excluded.reason,
                updated_at_utc = excluded.updated_at_utc;
            """,
            cmd => cmd
                .AddParam("$scopeKey", setting.ScopeKey.Trim().ToLowerInvariant())
                .AddParam("$enabled", setting.Enabled ? 1 : 0)
                .AddParam("$reason", setting.Reason)
                .AddParam("$updatedAtUtc", setting.UpdatedAtUtc))
            .GetAwaiter().GetResult();
    }

    public IReadOnlyList<PersistedSessionSignalPolicy> ListPolicies(string? workspaceId = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            return db.QueryAsync(
                """
                SELECT workspace_id, session_id, disconnected, disconnect_reason, mute_all,
                       muted_types_json, latched_types_json, suppressed_counts_json, updated_at_utc
                FROM sandbox_session_signal_policies;
                """,
                MapPolicy)
                .GetAwaiter().GetResult();
        }

        return db.QueryAsync(
            """
            SELECT workspace_id, session_id, disconnected, disconnect_reason, mute_all,
                   muted_types_json, latched_types_json, suppressed_counts_json, updated_at_utc
            FROM sandbox_session_signal_policies
            WHERE workspace_id = $workspaceId COLLATE NOCASE;
            """,
            MapPolicy,
            cmd => cmd.AddParam("$workspaceId", workspaceId.Trim().ToLowerInvariant()))
            .GetAwaiter().GetResult();
    }

    public void UpsertPolicy(PersistedSessionSignalPolicy policy)
    {
        db.ExecuteAsync(
            """
            INSERT INTO sandbox_session_signal_policies (
                workspace_id, session_id, disconnected, disconnect_reason, mute_all,
                muted_types_json, latched_types_json, suppressed_counts_json, updated_at_utc
            ) VALUES (
                $workspaceId, $sessionId, $disconnected, $disconnectReason, $muteAll,
                $mutedTypesJson, $latchedTypesJson, $suppressedCountsJson, $updatedAtUtc
            )
            ON CONFLICT(workspace_id, session_id) DO UPDATE SET
                disconnected = excluded.disconnected,
                disconnect_reason = excluded.disconnect_reason,
                mute_all = excluded.mute_all,
                muted_types_json = excluded.muted_types_json,
                latched_types_json = excluded.latched_types_json,
                suppressed_counts_json = excluded.suppressed_counts_json,
                updated_at_utc = excluded.updated_at_utc;
            """,
            cmd => cmd
                .AddParam("$workspaceId", policy.WorkspaceId.Trim().ToLowerInvariant())
                .AddParam("$sessionId", policy.SessionId.Trim())
                .AddParam("$disconnected", policy.Disconnected ? 1 : 0)
                .AddParam("$disconnectReason", policy.DisconnectReason)
                .AddParam("$muteAll", policy.MuteAll ? 1 : 0)
                .AddParam("$mutedTypesJson", SqliteJsonSerializer.Serialize(policy.MutedTypes))
                .AddParam("$latchedTypesJson", SqliteJsonSerializer.Serialize(policy.LatchedTypes))
                .AddParam("$suppressedCountsJson", SqliteJsonSerializer.Serialize(policy.SuppressedCounts))
                .AddParam("$updatedAtUtc", policy.UpdatedAtUtc))
            .GetAwaiter().GetResult();
    }

    public void DeleteSessionPolicy(string workspaceId, string sessionId)
    {
        db.ExecuteAsync(
            """
            DELETE FROM sandbox_session_signal_policies
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND session_id = $sessionId COLLATE NOCASE;
            """,
            cmd => cmd
                .AddParam("$workspaceId", workspaceId.Trim().ToLowerInvariant())
                .AddParam("$sessionId", sessionId.Trim()))
            .GetAwaiter().GetResult();
    }

    public void DeleteWorkspacePolicies(string workspaceId)
    {
        db.ExecuteAsync(
            """
            DELETE FROM sandbox_session_signal_policies
            WHERE workspace_id = $workspaceId COLLATE NOCASE;
            """,
            cmd => cmd.AddParam("$workspaceId", workspaceId.Trim().ToLowerInvariant()))
            .GetAwaiter().GetResult();
    }

    private static PersistedSessionSignalPolicy MapPolicy(SqliteDataReader r) => new(
        WorkspaceId: r.GetString(0),
        SessionId: r.GetString(1),
        Disconnected: r.GetInt32(2) != 0,
        DisconnectReason: r.GetNullableString(3),
        MuteAll: r.GetInt32(4) != 0,
        MutedTypes: SqliteJsonSerializer.DeserializeOrDefault<List<string>>(r.GetNullableString(5)) ?? [],
        LatchedTypes: SqliteJsonSerializer.DeserializeOrDefault<List<string>>(r.GetNullableString(6)) ?? [],
        SuppressedCounts: SqliteJsonSerializer.DeserializeOrDefault<Dictionary<string, int>>(r.GetNullableString(7)) ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
        UpdatedAtUtc: r.GetString(8));
}
