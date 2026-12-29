using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Luna.NetCore.Bus;
using Luna.NetCore.Results;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Extensions;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Operations.Shared;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Services;

public sealed class SandboxWorktreeService(
    ISandboxBridgeClient bridgeClient,
    ISandboxWorktreeRepository worktrees,
    ILunaBusClient busClient,
    ILogger<SandboxWorktreeService> logger)
{
    private static readonly JsonSerializerOptions CamelJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public async Task<LunaResult<RawJsonPayload>> ListWorktreesAsync(
        string workspaceId,
        string? rootFolders,
        bool? includeStatus,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var cap = await bridgeClient.CheckCapabilityAsync(wsId, BridgeCapability.Worktrees, ct);
        if (cap.UpgradeRequired)
        {
            return SandboxBridgeClient.CreateUpgradeRequiredPayload(wsId, BridgeCapability.Worktrees);
        }

        if (cap.IsSupported && cap.TerminalPort.HasValue)
        {
            var effectiveRootFolders = ResolveRootFoldersCsv(rootFolders, cap.Revision);
            var qs = BuildQuery(
                ("rootFolders", effectiveRootFolders),
                ("includeStatus", includeStatus.HasValue ? (includeStatus.Value ? "true" : "false") : null));

            try
            {
                var res = await bridgeClient.SendJsonWithTokenRecoveryAsync(
                    wsId,
                    cap.TerminalPort.Value,
                    HttpMethod.Get,
                    $"/worktrees{qs}",
                    null,
                    ct);

                var payload = await bridgeClient.ToRawJsonOrLegacyUpgradeAsync(
                    wsId,
                    cap.TerminalPort.Value,
                    BridgeCapability.Worktrees,
                    res,
                    ct);

                if (res.IsSuccessStatusCode && payload.StatusCode is >= 200 and <= 299)
                {
                    await SyncLiveWorktreesFromJsonBestEffortAsync(wsId, res.Body, ct);
                }

                return payload;
            }
            catch (HttpRequestException)
            {
                bridgeClient.InvalidateHealthCache(wsId);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                bridgeClient.InvalidateHealthCache(wsId);
            }
        }

        // Stopped / unreachable container: return persisted worktrees marked offline
        var persisted = await worktrees.ListAsync(wsId, ct);
        var offlineDtos = new List<SandboxWorktreeDto>(persisted.Count + 1);
        var hasMain = false;

        foreach (var rec in persisted)
        {
            if (string.Equals(rec.WorktreeId, "main", StringComparison.OrdinalIgnoreCase))
            {
                hasMain = true;
            }
            offlineDtos.Add(rec.ToDto(statusOverride: SandboxWorktreeStatuses.Offline));
        }

        if (!hasMain)
        {
            offlineDtos.Insert(0, CreateSyntheticOfflineMain(cap.Revision));
        }

        return new RawJsonPayload(200, JsonSerializer.Serialize(offlineDtos, CamelJson));
    }

    public async Task<LunaResult<RawJsonPayload>> CreateWorktreeAsync(
        string workspaceId,
        CreateWorktreeRequestDto req,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var cap = await bridgeClient.CheckCapabilityAsync(wsId, BridgeCapability.Worktrees, ct);
        if (cap.UpgradeRequired)
        {
            return SandboxBridgeClient.CreateUpgradeRequiredPayload(wsId, BridgeCapability.Worktrees);
        }
        if (cap.IsOffline || !cap.TerminalPort.HasValue)
        {
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }

        var effectiveReq = (req.RootFolders is null or { Count: 0 })
            && cap.Revision?.LastAppliedConfig?.RootFolders is { Count: > 0 } storedFolders
            ? req with { RootFolders = storedFolders }
            : req;

        try
        {
            var res = await bridgeClient.SendJsonWithTokenRecoveryAsync(
                wsId,
                cap.TerminalPort.Value,
                HttpMethod.Post,
                "/worktrees",
                JsonSerializer.Serialize(effectiveReq, CamelJson),
                ct);

            var payload = await bridgeClient.ToRawJsonOrLegacyUpgradeAsync(
                wsId,
                cap.TerminalPort.Value,
                BridgeCapability.Worktrees,
                res,
                ct);

            if (res.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK)
            {
                var createdDto = TryDeserialize<SandboxWorktreeDto>(res.Body);
                if (createdDto is not null && !string.IsNullOrWhiteSpace(createdDto.Id))
                {
                    var record = createdDto.FromDto(wsId);
                    await worktrees.UpsertAsync(record, ct);
                    var routingKey = res.StatusCode == HttpStatusCode.Created
                        ? "sandbox.worktree.created"
                        : "sandbox.worktree.updated";
                    await PublishWorktreeEventBestEffortAsync(routingKey, record, ct);
                }
            }

            return payload;
        }
        catch (HttpRequestException)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }
    }

    public async Task<LunaResult<RawJsonPayload>> GetWorktreeAsync(
        string workspaceId,
        string worktreeId,
        string? rootFolders,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;
        var trimmedWt = (worktreeId ?? string.Empty).Trim();

        var cap = await bridgeClient.CheckCapabilityAsync(wsId, BridgeCapability.Worktrees, ct);
        if (cap.UpgradeRequired)
        {
            return SandboxBridgeClient.CreateUpgradeRequiredPayload(wsId, BridgeCapability.Worktrees);
        }

        if (cap.IsSupported && cap.TerminalPort.HasValue)
        {
            var effectiveRootFolders = ResolveRootFoldersCsv(rootFolders, cap.Revision);
            var qs = BuildQuery(("rootFolders", effectiveRootFolders));

            try
            {
                var res = await bridgeClient.SendJsonWithTokenRecoveryAsync(
                    wsId,
                    cap.TerminalPort.Value,
                    HttpMethod.Get,
                    $"/worktrees/{Uri.EscapeDataString(trimmedWt)}{qs}",
                    null,
                    ct);

                var payload = await bridgeClient.ToRawJsonOrLegacyUpgradeAsync(
                    wsId,
                    cap.TerminalPort.Value,
                    BridgeCapability.Worktrees,
                    res,
                    ct);

                if (res.IsSuccessStatusCode)
                {
                    var dto = TryDeserialize<SandboxWorktreeDto>(res.Body);
                    if (dto is not null && !string.IsNullOrWhiteSpace(dto.Id))
                    {
                        await worktrees.UpsertAsync(dto.FromDto(wsId), ct);
                    }
                }

                return payload;
            }
            catch (HttpRequestException)
            {
                bridgeClient.InvalidateHealthCache(wsId);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                bridgeClient.InvalidateHealthCache(wsId);
            }
        }

        // Offline fallback
        var existing = await worktrees.GetAsync(wsId, trimmedWt, ct);
        if (existing is not null)
        {
            return new RawJsonPayload(
                200,
                JsonSerializer.Serialize(existing.ToDto(statusOverride: SandboxWorktreeStatuses.Offline), CamelJson));
        }

        if (string.Equals(trimmedWt, "main", StringComparison.OrdinalIgnoreCase))
        {
            return new RawJsonPayload(
                200,
                JsonSerializer.Serialize(CreateSyntheticOfflineMain(cap.Revision), CamelJson));
        }

        return CreateErrorPayload(404, "worktree_not_found", $"Worktree \"{trimmedWt}\" not found.");
    }

    public Task<LunaResult<RawJsonPayload>> MergePreviewAsync(
        string workspaceId,
        string worktreeId,
        MergeWorktreeRequestDto? req,
        CancellationToken ct = default) =>
        ExecuteWorktreeBridgeJsonAsync(
            workspaceId,
            HttpMethod.Post,
            _ => $"/worktrees/{Uri.EscapeDataString((worktreeId ?? string.Empty).Trim())}/merge-preview",
            JsonSerializer.Serialize(req ?? new MergeWorktreeRequestDto(), CamelJson),
            ct);

    public async Task<LunaResult<RawJsonPayload>> MergeWorktreeAsync(
        string workspaceId,
        string worktreeId,
        MergeWorktreeRequestDto? req,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;
        var trimmedWt = (worktreeId ?? string.Empty).Trim();

        var cap = await bridgeClient.CheckCapabilityAsync(wsId, BridgeCapability.Worktrees, ct);
        if (cap.UpgradeRequired)
        {
            return SandboxBridgeClient.CreateUpgradeRequiredPayload(wsId, BridgeCapability.Worktrees);
        }
        if (cap.IsOffline || !cap.TerminalPort.HasValue)
        {
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }

        try
        {
            var res = await bridgeClient.SendJsonWithTokenRecoveryAsync(
                wsId,
                cap.TerminalPort.Value,
                HttpMethod.Post,
                $"/worktrees/{Uri.EscapeDataString(trimmedWt)}/merge",
                JsonSerializer.Serialize(req ?? new MergeWorktreeRequestDto(), CamelJson),
                ct);

            var payload = await bridgeClient.ToRawJsonOrLegacyUpgradeAsync(
                wsId,
                cap.TerminalPort.Value,
                BridgeCapability.Worktrees,
                res,
                ct);

            if (res.StatusCode == HttpStatusCode.OK)
            {
                var refreshed = await RefreshPersistedWorktreeBestEffortAsync(wsId, cap.TerminalPort.Value, trimmedWt, cap.Revision, ct);
                if (refreshed is not null)
                {
                    await PublishWorktreeEventBestEffortAsync("sandbox.worktree.updated", refreshed, ct);
                }
                else
                {
                    var existing = await worktrees.GetAsync(wsId, trimmedWt, ct);
                    await PublishWorktreeEventBestEffortAsync(
                        "sandbox.worktree.updated",
                        wsId,
                        trimmedWt,
                        existing?.Kind,
                        existing?.Branch,
                        existing?.BaseBranch,
                        existing?.WorkitemId,
                        existing?.Status ?? SandboxWorktreeStatuses.Ready,
                        ct);
                }
            }
            else if (res.StatusCode == HttpStatusCode.Conflict && HasJsonCode(res.Body, "merge_conflict"))
            {
                var nowIso = DateTime.UtcNow.ToString("O");
                await worktrees.UpdateStatusAsync(wsId, trimmedWt, SandboxWorktreeStatuses.Conflict, nowIso, ct);
                var existing = await worktrees.GetAsync(wsId, trimmedWt, ct);
                await PublishWorktreeEventBestEffortAsync(
                    "sandbox.worktree.updated",
                    wsId,
                    trimmedWt,
                    existing?.Kind,
                    existing?.Branch,
                    existing?.BaseBranch,
                    existing?.WorkitemId,
                    SandboxWorktreeStatuses.Conflict,
                    ct);
            }

            return payload;
        }
        catch (HttpRequestException)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }
    }

    public async Task<LunaResult<RawJsonPayload>> DeleteWorktreeAsync(
        string workspaceId,
        string worktreeId,
        bool? force,
        bool? deleteBranches,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;
        var trimmedWt = (worktreeId ?? string.Empty).Trim();

        if (string.Equals(trimmedWt, "main", StringComparison.OrdinalIgnoreCase))
        {
            return CreateErrorPayload(400, "worktree_main_immutable", "The \"main\" worktree cannot be deleted.");
        }

        var cap = await bridgeClient.CheckCapabilityAsync(wsId, BridgeCapability.Worktrees, ct);
        if (cap.UpgradeRequired)
        {
            return SandboxBridgeClient.CreateUpgradeRequiredPayload(wsId, BridgeCapability.Worktrees);
        }
        if (cap.IsOffline || !cap.TerminalPort.HasValue)
        {
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }

        var existing = await worktrees.GetAsync(wsId, trimmedWt, ct);
        var qs = BuildQuery(
            ("force", force.HasValue ? (force.Value ? "true" : "false") : null),
            ("deleteBranches", deleteBranches.HasValue ? (deleteBranches.Value ? "true" : "false") : null));

        try
        {
            var res = await bridgeClient.SendJsonWithTokenRecoveryAsync(
                wsId,
                cap.TerminalPort.Value,
                HttpMethod.Delete,
                $"/worktrees/{Uri.EscapeDataString(trimmedWt)}{qs}",
                null,
                ct);

            var payload = await bridgeClient.ToRawJsonOrLegacyUpgradeAsync(
                wsId,
                cap.TerminalPort.Value,
                BridgeCapability.Worktrees,
                res,
                ct);

            // ONLY remove SQLite row and emit deleted event after bridge confirms 200 OK
            if (res.StatusCode == HttpStatusCode.OK)
            {
                await worktrees.DeleteAsync(wsId, trimmedWt, ct);
                await PublishWorktreeEventBestEffortAsync(
                    "sandbox.worktree.deleted",
                    wsId,
                    trimmedWt,
                    existing?.Kind,
                    existing?.Branch,
                    existing?.BaseBranch,
                    existing?.WorkitemId,
                    "deleted",
                    ct);
            }

            return payload;
        }
        catch (HttpRequestException)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }
    }

    public Task<LunaResult<RawJsonPayload>> GetReposAsync(
        string workspaceId,
        string? rootFolders,
        CancellationToken ct = default) =>
        ExecuteWorktreeBridgeJsonAsync(
            workspaceId,
            HttpMethod.Get,
            cap =>
            {
                var effectiveRootFolders = ResolveRootFoldersCsv(rootFolders, cap.Revision);
                var qs = BuildQuery(("rootFolders", effectiveRootFolders));
                return $"/repos{qs}";
            },
            null,
            ct);

    public Task<LunaResult<RawJsonPayload>> InitReposAsync(
        string workspaceId,
        InitReposRequestDto req,
        CancellationToken ct = default) =>
        ExecuteWorktreeBridgeJsonAsync(
            workspaceId,
            HttpMethod.Post,
            _ => "/repos/init",
            JsonSerializer.Serialize(req, CamelJson),
            ct);

    public Task<LunaResult<RawJsonPayload>> BindRepoRemoteAsync(
        string workspaceId,
        BindRepoRemoteRequestDto req,
        CancellationToken ct = default) =>
        ExecuteWorktreeBridgeJsonAsync(
            workspaceId,
            HttpMethod.Post,
            _ => "/repos/bind-remote",
            JsonSerializer.Serialize(req, CamelJson),
            ct);

    private async Task<LunaResult<RawJsonPayload>> ExecuteWorktreeBridgeJsonAsync(
        string workspaceId,
        HttpMethod method,
        Func<BridgeCapabilityCheckResult, string> buildPathAndQuery,
        string? jsonBody,
        CancellationToken ct)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var cap = await bridgeClient.CheckCapabilityAsync(wsId, BridgeCapability.Worktrees, ct);
        if (cap.UpgradeRequired)
        {
            return SandboxBridgeClient.CreateUpgradeRequiredPayload(wsId, BridgeCapability.Worktrees);
        }
        if (cap.IsOffline || !cap.TerminalPort.HasValue)
        {
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }

        try
        {
            var res = await bridgeClient.SendJsonWithTokenRecoveryAsync(
                wsId,
                cap.TerminalPort.Value,
                method,
                buildPathAndQuery(cap),
                jsonBody,
                ct);

            return await bridgeClient.ToRawJsonOrLegacyUpgradeAsync(
                wsId,
                cap.TerminalPort.Value,
                BridgeCapability.Worktrees,
                res,
                ct);
        }
        catch (HttpRequestException)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }
    }

    private async Task SyncLiveWorktreesFromJsonBestEffortAsync(string workspaceId, string rawJson, CancellationToken ct)
    {
        try
        {
            var dtos = JsonSerializer.Deserialize<List<SandboxWorktreeDto>>(rawJson, CamelJson);
            if (dtos is null) return;

            var nowIso = DateTime.UtcNow.ToString("O");
            var records = dtos
                .Where(d => !string.IsNullOrWhiteSpace(d.Id))
                .Select(d => d.FromDto(workspaceId, nowIso))
                .ToList();
            await worktrees.SyncLiveWorktreesAsync(workspaceId, records, ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to sync live worktrees for workspace {WorkspaceId}", workspaceId);
        }
    }

    private async Task<PersistedWorktreeRecord?> RefreshPersistedWorktreeBestEffortAsync(
        string workspaceId,
        int terminalPort,
        string worktreeId,
        SandboxRevisionRecord? rev,
        CancellationToken ct)
    {
        try
        {
            var qs = BuildQuery(("rootFolders", ResolveRootFoldersCsv(null, rev)));
            var getRes = await bridgeClient.SendJsonWithTokenRecoveryAsync(
                workspaceId,
                terminalPort,
                HttpMethod.Get,
                $"/worktrees/{Uri.EscapeDataString(worktreeId)}{qs}",
                null,
                ct);

            if (!getRes.IsSuccessStatusCode) return null;
            var dto = TryDeserialize<SandboxWorktreeDto>(getRes.Body);
            if (dto is null || string.IsNullOrWhiteSpace(dto.Id)) return null;

            var record = dto.FromDto(workspaceId);
            await worktrees.UpsertAsync(record, ct);
            return record;
        }
        catch
        {
            return null;
        }
    }

    private Task PublishWorktreeEventBestEffortAsync(string routingKey, PersistedWorktreeRecord record, CancellationToken ct) =>
        PublishWorktreeEventBestEffortAsync(
            routingKey,
            record.WorkspaceId,
            record.WorktreeId,
            record.Kind,
            record.Branch,
            record.BaseBranch,
            record.WorkitemId,
            record.Status,
            ct);

    private async Task PublishWorktreeEventBestEffortAsync(
        string routingKey,
        string workspaceId,
        string worktreeId,
        string? kind,
        string? branch,
        string? baseBranch,
        string? workitemId,
        string status,
        CancellationToken ct)
    {
        try
        {
            var headers = new Dictionary<string, object?>
            {
                [LunaBusHeaders.WorkspaceId] = workspaceId
            };
            var payload = new
            {
                workspaceId,
                worktreeId,
                kind = string.IsNullOrWhiteSpace(kind) ? "standalone" : kind,
                branch = string.IsNullOrWhiteSpace(branch) ? "main" : branch,
                baseBranch = string.IsNullOrWhiteSpace(baseBranch) ? "main" : baseBranch,
                workitemId,
                status,
                timestampUtc = DateTime.UtcNow.ToString("O")
            };

            await busClient.PublishAsync(
                LunaBusExchanges.ShellEvents,
                routingKey,
                payload,
                headers: headers,
                targetId: null,
                ct: ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Best-effort publish of {RoutingKey} failed for {WorkspaceId}/{WorktreeId}", routingKey, workspaceId, worktreeId);
        }
    }

    private static SandboxWorktreeDto CreateSyntheticOfflineMain(SandboxRevisionRecord? rev)
    {
        var createdAt = rev?.LastStartedAtUtc?.ToString("O")
            ?? rev?.LastBuiltAtUtc?.ToString("O")
            ?? DateTime.UtcNow.ToString("O");
        return new SandboxWorktreeDto(
            Id: "main",
            Name: "main",
            Kind: "main",
            Path: "/workspace",
            Branch: "main",
            BaseBranch: "main",
            WorkitemId: null,
            Status: SandboxWorktreeStatuses.Offline,
            ModifiedReposCount: 0,
            ChangedFilesCount: 0,
            CreatedAt: createdAt,
            Repos: []);
    }

    private static string? ResolveRootFoldersCsv(string? queryRootFolders, SandboxRevisionRecord? rev)
    {
        if (!string.IsNullOrWhiteSpace(queryRootFolders)) return queryRootFolders;
        if (rev?.LastAppliedConfig?.RootFolders is { Count: > 0 } stored)
        {
            return string.Join(",", stored);
        }
        return null;
    }

    private static T? TryDeserialize<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, CamelJson);
        }
        catch
        {
            return null;
        }
    }

    private static bool HasJsonCode(string? json, string expectedCode)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            if (JsonNode.Parse(json) is JsonObject obj)
            {
                var code = obj["code"]?.GetValue<string>();
                return string.Equals(code, expectedCode, StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // Ignore
        }
        return false;
    }

    private static RawJsonPayload CreateErrorPayload(int statusCode, string code, string error) =>
        new(statusCode, JsonSerializer.Serialize(new { code, error, message = error }, CamelJson));

    private static string BuildQuery(params (string Key, string? Value)[] pairs)
    {
        var sb = new StringBuilder();
        foreach (var (key, value) in pairs)
        {
            if (value is null) continue;
            sb.Append(sb.Length == 0 ? '?' : '&');
            sb.Append(Uri.EscapeDataString(key));
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(value));
        }
        return sb.ToString();
    }
}
