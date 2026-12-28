using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Luna.NetCore.Sqlite;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace LunaSandboxApi.Signals;

public interface ISandboxSignalStore
{
    bool Append(SandboxSignalEnvelopeDto envelope);
    IReadOnlyList<SandboxSignalEnvelopeDto> ListRecent(string workspaceId, string? sessionId = null, int limit = 50);
    void ClearSession(string workspaceId, string sessionId);
    void ClearWorkspace(string workspaceId);
}

public sealed class SqliteSandboxSignalStore(
    SqliteDatabase db,
    IOptions<SandboxSignalOptions> options) : ISandboxSignalStore
{
    public bool Append(SandboxSignalEnvelopeDto envelope)
    {
        var wsKey = Normalize(envelope.WorkspaceId);
        var maxItems = Math.Max(10, options.Value.RecentBufferPerWorkspace);

        return db.ExecuteInTransactionAsync(async (conn, tx, ct) =>
        {
            if (envelope.Seq > 0)
            {
                await using var checkCmd = conn.CreateCommand();
                checkCmd.Transaction = tx;
                checkCmd.CommandText = """
                    SELECT 1 FROM sandbox_signals
                    WHERE workspace_id = $workspaceId COLLATE NOCASE
                      AND seq = $seq
                      AND emitted_at = $emittedAt
                    LIMIT 1;
                    """;
                checkCmd.AddParam("$workspaceId", wsKey)
                    .AddParam("$seq", envelope.Seq)
                    .AddParam("$emittedAt", envelope.EmittedAt);
                var existing = await checkCmd.ExecuteScalarAsync(ct);
                if (existing is not null and not DBNull)
                {
                    return false;
                }
            }

            await using (var insCmd = conn.CreateCommand())
            {
                insCmd.Transaction = tx;
                insCmd.CommandText = """
                    INSERT OR IGNORE INTO sandbox_signals (
                        workspace_id, signal_id, seq, type, session_id, session_name,
                        folder, umbrella_id, context_json, data_json,
                        latched_until_interaction, emitted_at, origin, ai_session, frontend_only
                    ) VALUES (
                        $workspaceId, $signalId, $seq, $type, $sessionId, $sessionName,
                        $folder, $umbrellaId, $contextJson, $dataJson,
                        $latched, $emittedAt, $origin, $aiSession, $frontendOnly
                    );
                    """;
                insCmd.AddParam("$workspaceId", wsKey)
                    .AddParam("$signalId", envelope.SignalId)
                    .AddParam("$seq", envelope.Seq)
                    .AddParam("$type", envelope.Type)
                    .AddParam("$sessionId", envelope.SessionId.Trim())
                    .AddParam("$sessionName", envelope.SessionName)
                    .AddParam("$folder", envelope.Folder)
                    .AddParam("$umbrellaId", envelope.UmbrellaId)
                    .AddParam("$contextJson", envelope.Context is null ? null : SqliteJsonSerializer.Serialize(envelope.Context))
                    .AddParam("$dataJson", envelope.Data.ToJsonString())
                    .AddParam("$latched", envelope.LatchedUntilInteraction ? 1 : 0)
                    .AddParam("$emittedAt", envelope.EmittedAt)
                    .AddParam("$origin", envelope.Origin)
                    .AddParam("$aiSession", envelope.AiSession ? 1 : 0)
                    .AddParam("$frontendOnly", envelope.FrontendOnly ? 1 : 0);

                var inserted = await insCmd.ExecuteNonQueryAsync(ct);
                if (inserted == 0)
                {
                    return false;
                }
            }

            await using (var pruneCmd = conn.CreateCommand())
            {
                pruneCmd.Transaction = tx;
                pruneCmd.CommandText = """
                    DELETE FROM sandbox_signals
                    WHERE workspace_id = $workspaceId COLLATE NOCASE
                      AND rowid NOT IN (
                          SELECT rowid FROM sandbox_signals
                          WHERE workspace_id = $workspaceId COLLATE NOCASE
                          ORDER BY emitted_at DESC, seq DESC
                          LIMIT $maxItems
                      );
                    """;
                pruneCmd.AddParam("$workspaceId", wsKey).AddParam("$maxItems", maxItems);
                await pruneCmd.ExecuteNonQueryAsync(ct);
            }

            return true;
        }).GetAwaiter().GetResult();
    }

    public IReadOnlyList<SandboxSignalEnvelopeDto> ListRecent(string workspaceId, string? sessionId = null, int limit = 50)
    {
        var wsKey = Normalize(workspaceId);
        var clamped = Math.Clamp(limit, 1, 200);
        var hasSession = !string.IsNullOrWhiteSpace(sessionId);

        var sql = hasSession
            ? """
              SELECT signal_id, seq, type, workspace_id, session_id, session_name,
                     folder, umbrella_id, context_json, data_json,
                     latched_until_interaction, emitted_at, origin, ai_session, frontend_only
              FROM sandbox_signals
              WHERE workspace_id = $workspaceId COLLATE NOCASE
                AND session_id = $sessionId COLLATE NOCASE
              ORDER BY emitted_at DESC, seq DESC
              LIMIT $limit;
              """
            : """
              SELECT signal_id, seq, type, workspace_id, session_id, session_name,
                     folder, umbrella_id, context_json, data_json,
                     latched_until_interaction, emitted_at, origin, ai_session, frontend_only
              FROM sandbox_signals
              WHERE workspace_id = $workspaceId COLLATE NOCASE
              ORDER BY emitted_at DESC, seq DESC
              LIMIT $limit;
              """;

        var rows = db.QueryAsync(
            sql,
            MapRow,
            cmd =>
            {
                cmd.AddParam("$workspaceId", wsKey);
                if (hasSession) cmd.AddParam("$sessionId", sessionId!.Trim());
                cmd.AddParam("$limit", clamped);
            }).GetAwaiter().GetResult();

        return rows.Reverse().ToList();
    }

    public void ClearSession(string workspaceId, string sessionId)
    {
        db.ExecuteAsync(
            """
            DELETE FROM sandbox_signals
            WHERE workspace_id = $workspaceId COLLATE NOCASE
              AND session_id = $sessionId COLLATE NOCASE;
            """,
            cmd => cmd
                .AddParam("$workspaceId", Normalize(workspaceId))
                .AddParam("$sessionId", sessionId.Trim()))
            .GetAwaiter().GetResult();
    }

    public void ClearWorkspace(string workspaceId)
    {
        db.ExecuteAsync(
            """
            DELETE FROM sandbox_signals
            WHERE workspace_id = $workspaceId COLLATE NOCASE;
            """,
            cmd => cmd.AddParam("$workspaceId", Normalize(workspaceId)))
            .GetAwaiter().GetResult();
    }

    private static SandboxSignalEnvelopeDto MapRow(SqliteDataReader r)
    {
        JsonObject data;
        try
        {
            data = JsonNode.Parse(r.GetString(9)) as JsonObject ?? new JsonObject();
        }
        catch
        {
            data = new JsonObject();
        }

        return new SandboxSignalEnvelopeDto(
            SignalId: r.GetString(0),
            Seq: r.GetInt64(1),
            Type: r.GetString(2),
            WorkspaceId: r.GetString(3),
            SessionId: r.GetString(4),
            SessionName: r.GetString(5),
            Folder: r.GetString(6),
            UmbrellaId: r.GetNullableString(7),
            Context: SqliteJsonSerializer.DeserializeOrDefault<SessionContextMetadataDto>(r.GetNullableString(8)),
            Data: data,
            LatchedUntilInteraction: r.GetInt32(10) != 0,
            EmittedAt: r.GetString(11),
            Origin: r.GetString(12),
            AiSession: r.GetInt32(13) != 0,
            FrontendOnly: r.GetInt32(14) != 0);
    }

    private static string Normalize(string workspaceId) => (workspaceId ?? string.Empty).Trim().ToLowerInvariant();
}

public sealed class InMemorySandboxSignalStore(IOptions<SandboxSignalOptions> options) : ISandboxSignalStore
{
    private sealed class WorkspaceBuffer
    {
        public readonly object Sync = new();
        public readonly LinkedList<SandboxSignalEnvelopeDto> Items = new();
        public readonly HashSet<long> SeenSeqs = [];
    }

    private readonly ConcurrentDictionary<string, WorkspaceBuffer> _buffers = new(StringComparer.OrdinalIgnoreCase);

    public bool Append(SandboxSignalEnvelopeDto envelope)
    {
        var maxItems = Math.Max(10, options.Value.RecentBufferPerWorkspace);
        var buf = _buffers.GetOrAdd(envelope.WorkspaceId.Trim().ToLowerInvariant(), _ => new WorkspaceBuffer());

        lock (buf.Sync)
        {
            if (envelope.Seq > 0 && !buf.SeenSeqs.Add(envelope.Seq))
            {
                return false;
            }

            buf.Items.AddLast(envelope);
            while (buf.Items.Count > maxItems)
            {
                var removed = buf.Items.First!.Value;
                buf.Items.RemoveFirst();
                if (removed.Seq > 0)
                {
                    buf.SeenSeqs.Remove(removed.Seq);
                }
            }
            return true;
        }
    }

    public IReadOnlyList<SandboxSignalEnvelopeDto> ListRecent(string workspaceId, string? sessionId = null, int limit = 50)
    {
        var key = workspaceId.Trim().ToLowerInvariant();
        if (!_buffers.TryGetValue(key, out var buf))
        {
            return [];
        }

        var clamped = Math.Clamp(limit, 1, 200);
        lock (buf.Sync)
        {
            IEnumerable<SandboxSignalEnvelopeDto> query = buf.Items;
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                var sid = sessionId.Trim();
                query = query.Where(x => string.Equals(x.SessionId, sid, StringComparison.OrdinalIgnoreCase));
            }
            return query.TakeLast(clamped).ToList();
        }
    }

    public void ClearSession(string workspaceId, string sessionId)
    {
        var key = workspaceId.Trim().ToLowerInvariant();
        if (!_buffers.TryGetValue(key, out var buf)) return;

        var sid = sessionId.Trim();
        lock (buf.Sync)
        {
            var node = buf.Items.First;
            while (node is not null)
            {
                var next = node.Next;
                if (string.Equals(node.Value.SessionId, sid, StringComparison.OrdinalIgnoreCase))
                {
                    if (node.Value.Seq > 0) buf.SeenSeqs.Remove(node.Value.Seq);
                    buf.Items.Remove(node);
                }
                node = next;
            }
        }
    }

    public void ClearWorkspace(string workspaceId)
    {
        _buffers.TryRemove(workspaceId.Trim().ToLowerInvariant(), out _);
    }
}
