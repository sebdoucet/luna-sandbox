using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Luna.NetCore.Http;
using Luna.NetCore.Results;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Extensions;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Operations.Shared;
using LunaSandboxApi.Repositories;
using LunaSandboxApi.Signals;
using LunaSandboxApi.Signals.Regexes;

namespace LunaSandboxApi.Services;

public sealed class TerminalBridgeService(
    ISandboxRevisionRepository revisions,
    ISandboxSessionGroupRepository sessionGroups,
    ISandboxSessionRepository sessions,
    ISandboxRuntimeStateStore runtimeState,
    ISandboxBridgeClient bridgeClient,
    ITerminalBridgeRepository bridge,
    ISignalSpamManager spamManager,
    TerminalSignalQueueHub queueHub,
    ISandboxSignalStore signalStore,
    ISandboxSignalRelayCoordinator signalRelay)
{
    private static readonly JsonSerializerOptions CamelJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static bool IsLikelyHumanInput(string? data, bool userInitiated)
    {
        if (!userInitiated || string.IsNullOrEmpty(data)) return false;
        return !TerminalInputRegexes.GetAutomatedTerminalReplyRegex().IsMatch(data);
    }

    private static string? NormalizeAntigravityAutoCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return command;
        var trimmed = command.Trim();
        if (!trimmed.StartsWith("agy ", StringComparison.Ordinal)) return command;
        if (!trimmed.Contains("--dangerously-skip-permissions", StringComparison.Ordinal)) return command;
        if (trimmed.Contains(" --mode=", StringComparison.Ordinal) || trimmed.Contains(" --mode ", StringComparison.Ordinal)) return command;
        return trimmed.Replace("--dangerously-skip-permissions", "--mode=auto --dangerously-skip-permissions", StringComparison.Ordinal);
    }

    public async Task<LunaResult<RawJsonPayload>> ListSessionGroupsAsync(string workspaceId, CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var rev = await revisions.GetAsync(wsId, ct);
        if (rev is not null)
        {
            try
            {
                var res = await SendBridgeJsonWithTokenRecoveryAsync(wsId, rev.TerminalPort, HttpMethod.Get, "/session-groups", null, ct);
                if (res.IsSuccessStatusCode)
                {
                    var merged = await MergeSessionGroupsAsync(wsId, res.Body, ct);
                    return new RawJsonPayload((int)res.StatusCode, merged);
                }
                if (res.StatusCode != HttpStatusCode.NotFound && res.StatusCode != HttpStatusCode.Forbidden)
                {
                    return new RawJsonPayload((int)res.StatusCode, res.Body);
                }
            }
            catch
            {
                // Container may be stopped — fall back cleanly to persisted SQLite groups
            }
        }

        var groups = (await sessionGroups.ListGroupsAsync(wsId, ct)).Select(g => g.ToDto()).ToList();
        return new RawJsonPayload(200, JsonSerializer.Serialize(groups, CamelJson));
    }

    public async Task<LunaResult<RawJsonPayload>> CreateSessionGroupAsync(
        string workspaceId,
        CreateSessionGroupRequestDto req,
        CancellationToken ct = default)
    {
        var portRes = await ResolvePortAsync(workspaceId, ct);
        if (!portRes.IsSuccess) return portRes.Error!.Value;
        var wsId = workspaceId.Trim().ToLowerInvariant();

        try
        {
            var res = await SendBridgeJsonWithTokenRecoveryAsync(
                wsId,
                portRes.Value,
                HttpMethod.Post,
                "/session-groups",
                JsonSerializer.Serialize(req, CamelJson),
                ct);

            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                var fallback = await EnsureLocalGroupAsync(wsId, req.WorkitemId, req.Title, req.Id, req.WorktreeId, ct);
                if (!fallback.IsSuccess) return fallback.Error!.Value;
                return new RawJsonPayload(201, JsonSerializer.Serialize(fallback.Value!.ToDto(), CamelJson));
            }

            if (res.IsSuccessStatusCode)
            {
                var dto = JsonSerializer.Deserialize<SessionGroupDto>(res.Body, CamelJson);
                if (dto is not null && !string.IsNullOrWhiteSpace(dto.Id))
                {
                    var effectiveWorktree = NormalizeOptionalWorktreeId(dto.WorktreeId) ?? NormalizeOptionalWorktreeId(req.WorktreeId);
                    var record = dto.FromDto(wsId) with { WorktreeId = effectiveWorktree };
                    await sessionGroups.UpsertGroupAsync(record, ct);
                    return new RawJsonPayload((int)res.StatusCode, JsonSerializer.Serialize(record.ToDto(), CamelJson));
                }
            }
            return new RawJsonPayload((int)res.StatusCode, res.Body);
        }
        catch (Exception ex)
        {
            return LunaError.BadGateway($"Terminal bridge unreachable: {ex.Message}");
        }
    }

    public async Task<LunaResult<RawJsonPayload>> UpdateSessionGroupAsync(
        string workspaceId,
        string umbrellaId,
        UpdateSessionGroupRequestDto req,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var rev = await revisions.GetAsync(wsId, ct);
        if (rev is not null)
        {
            try
            {
                var res = await SendBridgeJsonWithTokenRecoveryAsync(
                    wsId,
                    rev.TerminalPort,
                    HttpMethod.Patch,
                    $"/session-groups/{Uri.EscapeDataString(umbrellaId)}",
                    JsonSerializer.Serialize(req, CamelJson),
                    ct);

                if (res.IsSuccessStatusCode)
                {
                    var dto = JsonSerializer.Deserialize<SessionGroupDto>(res.Body, CamelJson);
                    if (dto is not null && !string.IsNullOrWhiteSpace(dto.Id))
                    {
                        var persistedGroup = await sessionGroups.GetGroupAsync(wsId, dto.Id, ct);
                        var effectiveWorktree = NormalizeOptionalWorktreeId(dto.WorktreeId) ?? persistedGroup?.WorktreeId;
                        var record = dto.FromDto(wsId) with { WorktreeId = effectiveWorktree };
                        await sessionGroups.UpsertGroupAsync(record, ct);
                        return new RawJsonPayload((int)res.StatusCode, JsonSerializer.Serialize(record.ToDto(), CamelJson));
                    }
                    return new RawJsonPayload((int)res.StatusCode, res.Body);
                }
            }
            catch
            {
                // Fall back to SQLite when container is stopped
            }
        }

        var existing = await sessionGroups.GetGroupAsync(wsId, umbrellaId, ct);
        if (existing is null)
        {
            return LunaError.NotFound("Session group not found");
        }

        var nextTitle = !string.IsNullOrWhiteSpace(req.Title)
            ? req.Title.Trim()[..Math.Min(req.Title.Trim().Length, 120)]
            : existing.Title;
        var nextStatus = existing.Status;
        if (!string.IsNullOrWhiteSpace(req.Status))
        {
            var candidate = req.Status.Trim().ToLowerInvariant();
            if (candidate is "active" or "completed" or "archived") nextStatus = candidate;
        }

        var updated = await sessionGroups.UpsertGroupAsync(existing with { Title = nextTitle, Status = nextStatus }, ct);
        return new RawJsonPayload(200, JsonSerializer.Serialize(updated.ToDto(), CamelJson));
    }

    public async Task<LunaResult<RawJsonPayload>> DeleteSessionGroupAsync(
        string workspaceId,
        string umbrellaId,
        bool? killChildren,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;
        var shouldKill = killChildren != false;

        var rev = await revisions.GetAsync(wsId, ct);
        var (found, childIds) = await sessionGroups.RemoveGroupAsync(wsId, umbrellaId, shouldKill, ct);
        var persistedChildren = await sessions.ListSessionsAsync(wsId, umbrellaId: umbrellaId, ct: ct);
        var allChildIds = childIds
            .Concat(persistedChildren.Select(s => s.SessionId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (shouldKill)
        {
            await sessions.DeleteSessionsByUmbrellaAsync(wsId, umbrellaId, ct);
            foreach (var sid in allChildIds)
            {
                queueHub.RemoveSession(wsId, sid);
                spamManager.ClearSession(wsId, sid);
                signalStore.ClearSession(wsId, sid);
            }
        }

        if (rev is not null)
        {
            var qs = shouldKill ? "?killChildren=true" : "?killChildren=false";
            try
            {
                var res = await SendBridgeJsonWithTokenRecoveryAsync(
                    wsId,
                    rev.TerminalPort,
                    HttpMethod.Delete,
                    $"/session-groups/{Uri.EscapeDataString(umbrellaId)}{qs}",
                    null,
                    ct);

                if (res.StatusCode == HttpStatusCode.NotFound && shouldKill)
                {
                    foreach (var sid in allChildIds)
                    {
                        try
                        {
                            await SendBridgeJsonWithTokenRecoveryAsync(
                                wsId,
                                rev.TerminalPort,
                                HttpMethod.Delete,
                                $"/sessions/{Uri.EscapeDataString(sid)}",
                                null,
                                ct);
                        }
                        catch { /* best effort */ }
                    }
                }
            }
            catch
            {
                // Container may be stopped; SQLite deletion already succeeded
            }
        }

        if (!found && allChildIds.Count == 0)
        {
            return LunaError.NotFound("Session group not found");
        }

        return new RawJsonPayload(200, JsonSerializer.Serialize(new { ok = true }, CamelJson));
    }

    public async Task<LunaResult<RawJsonPayload>> ListSessionsAsync(
        string workspaceId,
        string? folder,
        string? umbrellaId,
        string? worktreeId = null,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var rev = await revisions.GetAsync(wsId, ct);
        JsonArray? liveArray = null;

        if (rev is not null)
        {
            try
            {
                var res = await SendBridgeJsonWithTokenRecoveryAsync(wsId, rev.TerminalPort, HttpMethod.Get, "/sessions", null, ct);
                if (res.IsSuccessStatusCode)
                {
                    liveArray = JsonNode.Parse(res.Body) as JsonArray;
                }
                else if (res.StatusCode == HttpStatusCode.Forbidden)
                {
                    return new RawJsonPayload((int)res.StatusCode, res.Body);
                }
            }
            catch
            {
                // Container stopped or booting — reconcile persisted SQLite sessions as exited
            }
        }

        var merged = await ReconcileAndBuildSessionListAsync(wsId, liveArray, folder, umbrellaId, worktreeId, ct);
        return new RawJsonPayload(200, merged.ToJsonString(CamelJson));
    }

    public async Task<LunaResult<RawJsonPayload>> CreateSessionAsync(
        string workspaceId,
        CreateTerminalSessionRequestDto req,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var requestedWorktreeId = NormalizeOptionalWorktreeId(req.WorktreeId);

        // Critical isolation guard: never allow non-main worktree sessions to fall through to a legacy pre-WT-003 bridge
        if (IsNonMainWorktree(requestedWorktreeId))
        {
            var cap = await bridgeClient.CheckCapabilityAsync(wsId, BridgeCapability.Worktrees, ct);
            if (cap.UpgradeRequired)
            {
                return SandboxBridgeClient.CreateUpgradeRequiredPayload(wsId, BridgeCapability.Worktrees);
            }
            if (cap.IsOffline)
            {
                return SandboxBridgeClient.CreateOfflinePayload(wsId);
            }
        }

        var portRes = await ResolvePortAsync(wsId, ct);
        if (!portRes.IsSuccess) return portRes.Error!.Value;

        var normalizedReq = req with
        {
            Command = NormalizeAntigravityAutoCommand(req.Command),
            WorktreeId = requestedWorktreeId
        };

        try
        {
            var res = await SendBridgeJsonWithTokenRecoveryAsync(
                wsId,
                portRes.Value,
                HttpMethod.Post,
                "/sessions",
                JsonSerializer.Serialize(normalizedReq, CamelJson),
                ct);
            var body = res.IsSuccessStatusCode
                ? await PersistAndEnrichCreatedSessionJsonAsync(wsId, res.Body, normalizedReq, ct)
                : res.Body;
            return new RawJsonPayload((int)res.StatusCode, body);
        }
        catch (HttpRequestException ex)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            if (IsNonMainWorktree(requestedWorktreeId))
            {
                return SandboxBridgeClient.CreateOfflinePayload(wsId);
            }
            return LunaError.BadGateway($"Terminal bridge unreachable: {ex.Message}");
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            if (IsNonMainWorktree(requestedWorktreeId))
            {
                return SandboxBridgeClient.CreateOfflinePayload(wsId);
            }
            return LunaError.BadGateway($"Terminal bridge unreachable: {ex.Message}");
        }
        catch (Exception ex)
        {
            return LunaError.BadGateway($"Terminal bridge unreachable: {ex.Message}");
        }
    }

    public async Task<LunaResult<RawJsonPayload>> RestartSessionAsync(
        string workspaceId,
        string sessionId,
        RestartTerminalSessionRequestDto? req,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var persisted = await sessions.GetSessionAsync(wsId, sessionId, ct);
        if (persisted is null)
        {
            return LunaError.NotFound($"Session \"{sessionId}\" was not found in SQLite.");
        }

        var persistedWorktreeId = NormalizeOptionalWorktreeId(persisted.WorktreeId);

        if (IsNonMainWorktree(persistedWorktreeId))
        {
            var cap = await bridgeClient.CheckCapabilityAsync(wsId, BridgeCapability.Worktrees, ct);
            if (cap.UpgradeRequired)
            {
                return SandboxBridgeClient.CreateUpgradeRequiredPayload(wsId, BridgeCapability.Worktrees);
            }
            if (cap.IsOffline)
            {
                return SandboxBridgeClient.CreateOfflinePayload(wsId);
            }
        }

        var portRes = await ResolvePortAsync(wsId, ct);
        if (!portRes.IsSuccess) return portRes.Error!.Value;

        var createReq = new CreateTerminalSessionRequestDto(
            Name: persisted.Name,
            Command: NormalizeAntigravityAutoCommand(string.IsNullOrWhiteSpace(req?.Command) ? persisted.Command : req.Command.Trim()),
            Cwd: persisted.Cwd,
            Cols: req?.Cols ?? persisted.Cols,
            Rows: req?.Rows ?? persisted.Rows,
            Folder: persisted.Folder,
            UmbrellaId: persisted.UmbrellaId,
            Context: persisted.Context?.ToDto(),
            Id: persisted.SessionId,
            WorktreeId: persistedWorktreeId);

        try
        {
            var res = await SendBridgeJsonWithTokenRecoveryAsync(
                wsId,
                portRes.Value,
                HttpMethod.Post,
                "/sessions",
                JsonSerializer.Serialize(createReq, CamelJson),
                ct);

            if (!res.IsSuccessStatusCode)
            {
                return new RawJsonPayload((int)res.StatusCode, res.Body);
            }

            var body = await PersistAndEnrichCreatedSessionJsonAsync(wsId, res.Body, createReq, ct);
            return new RawJsonPayload(200, body);
        }
        catch (HttpRequestException ex)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            if (IsNonMainWorktree(persistedWorktreeId))
            {
                return SandboxBridgeClient.CreateOfflinePayload(wsId);
            }
            return LunaError.BadGateway($"Terminal bridge unreachable: {ex.Message}");
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            if (IsNonMainWorktree(persistedWorktreeId))
            {
                return SandboxBridgeClient.CreateOfflinePayload(wsId);
            }
            return LunaError.BadGateway($"Terminal bridge unreachable: {ex.Message}");
        }
        catch (Exception ex)
        {
            return LunaError.BadGateway($"Terminal bridge unreachable: {ex.Message}");
        }
    }

    public async Task<LunaResult<RawJsonPayload>> SendInputAsync(
        string workspaceId,
        string sessionId,
        TerminalInputRequestDto req,
        CancellationToken ct = default)
    {
        var wsId = workspaceId.Trim().ToLowerInvariant();
        var isHumanInput = IsLikelyHumanInput(req.Data, req.UserInitiated);
        if (isHumanInput)
        {
            var nowIso = DateTime.UtcNow.ToString("O");
            await sessions.UpdateSessionActivityAsync(wsId, sessionId, nowIso, null, ct);

            // P1-1: Only unlock latched signals on verified human-initiated non-ANSI input
            if (spamManager.NotifyUserInput(wsId, sessionId))
            {
                _ = signalRelay.SyncSessionGatesAsync(wsId, sessionId, CancellationToken.None);
            }
        }
        return await ProxySimpleJsonAsync(wsId, HttpMethod.Post, $"/sessions/{Uri.EscapeDataString(sessionId)}/input", new { data = req.Data }, ct);
    }

    public Task<LunaResult<RawJsonPayload>> ResizeSessionAsync(
        string workspaceId,
        string sessionId,
        TerminalResizeRequestDto req,
        CancellationToken ct = default) =>
        ProxySimpleJsonAsync(workspaceId, HttpMethod.Post, $"/sessions/{Uri.EscapeDataString(sessionId)}/resize", req, ct);

    public Task<LunaResult<RawJsonPayload>> RenameSessionPutAsync(
        string workspaceId,
        string sessionId,
        RenameTerminalSessionRequestDto req,
        CancellationToken ct = default) =>
        RenameSessionCoreAsync(workspaceId, sessionId, req, HttpMethod.Put, ct);

    public Task<LunaResult<RawJsonPayload>> RenameSessionPatchAsync(
        string workspaceId,
        string sessionId,
        RenameTerminalSessionRequestDto req,
        CancellationToken ct = default) =>
        RenameSessionCoreAsync(workspaceId, sessionId, req, HttpMethod.Patch, ct);

    private async Task<LunaResult<RawJsonPayload>> RenameSessionCoreAsync(
        string workspaceId,
        string sessionId,
        RenameTerminalSessionRequestDto req,
        HttpMethod method,
        CancellationToken ct)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;
        var trimmed = (req.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return LunaError.Validation("Session name is required.");
        }
        if (trimmed.Length > 80) trimmed = trimmed[..80];

        await sessions.UpdateSessionNameAsync(wsId, sessionId, trimmed, ct);

        var rev = await revisions.GetAsync(wsId, ct);
        if (rev is not null)
        {
            try
            {
                var res = await SendBridgeJsonWithTokenRecoveryAsync(
                    wsId,
                    rev.TerminalPort,
                    method,
                    $"/sessions/{Uri.EscapeDataString(sessionId)}",
                    JsonSerializer.Serialize(new RenameTerminalSessionRequestDto(trimmed), CamelJson),
                    ct);
                if (res.IsSuccessStatusCode)
                {
                    return new RawJsonPayload((int)res.StatusCode, res.Body);
                }
            }
            catch
            {
                // Container may be stopped or session exited; SQLite update succeeded
            }
        }

        var updated = await sessions.GetSessionAsync(wsId, sessionId, ct);
        if (updated is null)
        {
            return LunaError.NotFound("Session not found");
        }
        return new RawJsonPayload(200, ToSessionJsonObject(updated).ToJsonString(CamelJson));
    }

    public async Task<LunaResult<SessionGroupingMetadataDto>> UpsertSessionMetadataAsync(
        string workspaceId,
        string sessionId,
        UpdateSessionMetadataRequestDto req,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error.Value;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return LunaError.Validation("sessionId is required.");
        }

        var normalizedWs = idRes.Value;
        var effectiveContext = req.Context?.FromDto();
        var resolvedUmbrella = string.IsNullOrWhiteSpace(req.UmbrellaId) ? null : req.UmbrellaId.Trim();
        var resolvedFolder = !string.IsNullOrWhiteSpace(resolvedUmbrella) || effectiveContext is not null
            ? "workitem"
            : (string.Equals(req.Folder?.Trim(), "workitem", StringComparison.OrdinalIgnoreCase) ? "workitem" : "classic");

        if (resolvedFolder == "workitem" && !string.IsNullOrWhiteSpace(effectiveContext?.WorkitemId))
        {
            var grp = await EnsureLocalGroupAsync(
                normalizedWs,
                effectiveContext.WorkitemId,
                effectiveContext.WorkitemTitle,
                resolvedUmbrella,
                null,
                ct);
            if (grp.IsSuccess)
            {
                resolvedUmbrella = grp.Value.Id;
            }
        }

        var meta = new SessionGroupingMetadata(resolvedFolder, resolvedUmbrella, effectiveContext);
        await sessionGroups.UpsertSessionMetadataAsync(normalizedWs, sessionId.Trim(), meta, ct);
        await sessions.UpdateSessionMetadataAsync(normalizedWs, sessionId.Trim(), meta, ct);
        return meta.ToDto();
    }

    public async Task<LunaResult<RawJsonPayload>> DeleteSessionAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var rev = await revisions.GetAsync(wsId, ct);
        if (rev is not null)
        {
            try
            {
                await SendBridgeJsonWithTokenRecoveryAsync(
                    wsId,
                    rev.TerminalPort,
                    HttpMethod.Delete,
                    $"/sessions/{Uri.EscapeDataString(sessionId)}",
                    null,
                    ct);
            }
            catch
            {
                // Best effort when container is stopped or session already exited
            }
        }

        await sessions.DeleteSessionAsync(wsId, sessionId, ct);
        await sessionGroups.RemoveSessionMetadataAsync(wsId, sessionId, ct);
        queueHub.RemoveSession(wsId, sessionId);
        spamManager.ClearSession(wsId, sessionId);
        signalStore.ClearSession(wsId, sessionId);

        return new RawJsonPayload(200, JsonSerializer.Serialize(new { ok = true }, CamelJson));
    }

    public async Task<IResult> ProxySessionStreamAsync(
        string workspaceId,
        string sessionId,
        HttpContext httpContext,
        CancellationToken ct)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value.ToHttpResult();
        var wsId = idRes.Value!;

        var rev = await revisions.GetAsync(wsId, ct);
        var requestedVersion = LunaConfigHeaders.ParseRequestedVersion(httpContext.Request);
        if (rev is not null)
        {
            LunaConfigHeaders.ApplyResponseHeaders(httpContext.Response, rev.AppliedConfigVersion, requestedVersion);
        }

        // Check whether the session is currently live in the bridge
        var isLiveInBridge = false;
        string? adminToken = null;
        if (rev is not null)
        {
            try
            {
                adminToken = await GetOrRecoverAdminTokenAsync(wsId, ct);
                var probe = await SendBridgeJsonWithTokenRecoveryAsync(
                    wsId,
                    rev.TerminalPort,
                    HttpMethod.Get,
                    $"/sessions/{Uri.EscapeDataString(sessionId)}/history",
                    null,
                    ct);
                if (probe.IsSuccessStatusCode)
                {
                    isLiveInBridge = true;
                    adminToken = runtimeState.GetBridgeAdminToken(wsId);
                    await PersistHistorySnapshotFromJsonAsync(wsId, sessionId, probe.Body, ct);
                }
                else if (probe.StatusCode == HttpStatusCode.NotFound)
                {
                    // Older container image without /history endpoint: check /sessions list
                    var listProbe = await SendBridgeJsonWithTokenRecoveryAsync(wsId, rev.TerminalPort, HttpMethod.Get, "/sessions", null, ct);
                    if (listProbe.IsSuccessStatusCode && JsonNode.Parse(listProbe.Body) is JsonArray arr)
                    {
                        isLiveInBridge = arr.Any(node =>
                            string.Equals(node?["id"]?.GetValue<string>(), sessionId, StringComparison.OrdinalIgnoreCase));
                        adminToken = runtimeState.GetBridgeAdminToken(wsId);
                    }
                }
            }
            catch
            {
                isLiveInBridge = false;
            }
        }

        if (!isLiveInBridge)
        {
            var persisted = await sessions.GetSessionAsync(wsId, sessionId, ct);
            if (persisted is null)
            {
                return LunaError.NotFound($"Session \"{sessionId}\" not found.").ToHttpResult();
            }

            await WriteExitedSessionSseAsync(httpContext.Response, persisted, ct);
            return Microsoft.AspNetCore.Http.Results.Empty;
        }

        var lifetime = httpContext.RequestServices?.GetService<IHostApplicationLifetime>();
        using var linkedCts = lifetime is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping)
            : CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            await bridge.ProxyEventStreamWithStatusAsync(
                rev!.TerminalPort,
                $"/sessions/{Uri.EscapeDataString(sessionId)}/stream",
                httpContext.Response,
                linkedCts.Token,
                adminToken,
                tokenCt => bridgeClient.TryRecoverAdminTokenFromDockerAsync(wsId, tokenCt));
        }
        catch (OperationCanceledException)
        {
            // Expected on client disconnect or server shutdown
        }
        finally
        {
            // Best-effort snapshot of terminal scrollback into SQLite when stream closes
            if (rev is not null)
            {
                await SnapshotSessionHistoryBestEffortAsync(wsId, rev.TerminalPort, sessionId);
            }
        }

        return Microsoft.AspNetCore.Http.Results.Empty;
    }

    private async Task SnapshotSessionHistoryBestEffortAsync(string workspaceId, int terminalPort, string sessionId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var res = await SendBridgeJsonWithTokenRecoveryAsync(
                workspaceId,
                terminalPort,
                HttpMethod.Get,
                $"/sessions/{Uri.EscapeDataString(sessionId)}/history",
                null,
                cts.Token);
            if (res.IsSuccessStatusCode)
            {
                await PersistHistorySnapshotFromJsonAsync(workspaceId, sessionId, res.Body, cts.Token);
            }
        }
        catch
        {
            // Best effort
        }
    }

    private async Task PersistHistorySnapshotFromJsonAsync(
        string workspaceId,
        string sessionId,
        string rawJson,
        CancellationToken ct)
    {
        try
        {
            if (JsonNode.Parse(rawJson) is not JsonObject obj) return;
            var history = obj["history"]?.GetValue<string>();
            var status = obj["status"]?.GetValue<string>();
            var activityState = obj["activityState"]?.GetValue<string>();
            var exitCode = obj["exitCode"]?.GetValue<int?>();
            var lastActivityAt = obj["lastActivityAt"]?.GetValue<string>();
            await sessions.UpdateSessionOutputHistoryAsync(
                workspaceId,
                sessionId,
                history,
                status,
                activityState,
                exitCode,
                lastActivityAt,
                ct);
        }
        catch
        {
            // Ignore malformed JSON
        }
    }

    private static async Task WriteExitedSessionSseAsync(
        HttpResponse response,
        PersistedSessionRecord session,
        CancellationToken ct)
    {
        response.StatusCode = 200;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";

        var initPayload = new JsonObject
        {
            ["type"] = "init",
            ["session"] = ToSessionJsonObject(session),
            ["history"] = session.OutputHistory ?? string.Empty
        };
        var exitPayload = new JsonObject
        {
            ["type"] = "exit",
            ["exitCode"] = session.ExitCode
        };

        var sse = $"data: {initPayload.ToJsonString(CamelJson)}\n\ndata: {exitPayload.ToJsonString(CamelJson)}\n\n";
        var bytes = Encoding.UTF8.GetBytes(sse);
        await response.Body.WriteAsync(bytes, ct);
        await response.Body.FlushAsync(ct);
    }

    private async Task<LunaResult<RawJsonPayload>> ProxySimpleJsonAsync<TBody>(
        string workspaceId,
        HttpMethod method,
        string path,
        TBody body,
        CancellationToken ct)
    {
        var portRes = await ResolvePortAsync(workspaceId, ct);
        if (!portRes.IsSuccess) return portRes.Error!.Value;
        var wsId = workspaceId.Trim().ToLowerInvariant();

        try
        {
            var res = await SendBridgeJsonWithTokenRecoveryAsync(
                wsId,
                portRes.Value,
                method,
                path,
                JsonSerializer.Serialize(body, CamelJson),
                ct);
            return new RawJsonPayload((int)res.StatusCode, res.Body);
        }
        catch (Exception ex)
        {
            return LunaError.BadGateway($"Terminal bridge unreachable: {ex.Message}");
        }
    }

    private Task<BridgeHttpResponse> SendBridgeJsonWithTokenRecoveryAsync(
        string workspaceId,
        int terminalPort,
        HttpMethod method,
        string pathAndQuery,
        string? jsonBody,
        CancellationToken ct) =>
        bridgeClient.SendJsonWithTokenRecoveryAsync(workspaceId, terminalPort, method, pathAndQuery, jsonBody, ct);

    private Task<string?> GetOrRecoverAdminTokenAsync(string workspaceId, CancellationToken ct) =>
        bridgeClient.GetOrRecoverAdminTokenAsync(workspaceId, ct);

    private static string? NormalizeOptionalWorktreeId(string? worktreeId) =>
        string.IsNullOrWhiteSpace(worktreeId) ? null : worktreeId.Trim();

    private static bool IsNonMainWorktree(string? worktreeId) =>
        !string.IsNullOrWhiteSpace(worktreeId)
        && !string.Equals(worktreeId.Trim(), "main", StringComparison.OrdinalIgnoreCase);

    private async Task<LunaResult<int>> ResolvePortAsync(string workspaceId, CancellationToken ct)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;

        var rev = await revisions.GetAsync(idRes.Value!, ct);
        return rev is not null
            ? rev.TerminalPort
            : LunaError.BadGateway($"No running sandbox revision recorded for workspace \"{idRes.Value}\". Start the sandbox first.");
    }

    private async Task<string> MergeSessionGroupsAsync(
        string workspaceId,
        string bridgeJson,
        CancellationToken ct)
    {
        try
        {
            var bridgeGroups = JsonSerializer.Deserialize<List<SessionGroupDto>>(bridgeJson, CamelJson) ?? [];
            var existingPersisted = await sessionGroups.ListGroupsAsync(workspaceId, ct);
            var existingById = existingPersisted.ToDictionary(g => g.Id, StringComparer.OrdinalIgnoreCase);
            var byId = new Dictionary<string, SessionGroupDto>(StringComparer.OrdinalIgnoreCase);

            foreach (var dto in bridgeGroups)
            {
                if (string.IsNullOrWhiteSpace(dto.Id)) continue;
                existingById.TryGetValue(dto.Id, out var existing);
                var mergedWorktreeId = NormalizeOptionalWorktreeId(dto.WorktreeId) ?? existing?.WorktreeId;
                var mergedDto = dto with { WorktreeId = mergedWorktreeId };
                byId[dto.Id] = mergedDto;
                await sessionGroups.UpsertGroupAsync(mergedDto.FromDto(workspaceId), ct);
            }

            foreach (var rec in existingPersisted)
            {
                if (!byId.ContainsKey(rec.Id))
                {
                    byId[rec.Id] = rec.ToDto();
                }
            }

            var ordered = byId.Values
                .OrderBy(g => g.CreatedAt, StringComparer.Ordinal)
                .ToList();
            return JsonSerializer.Serialize(ordered, CamelJson);
        }
        catch
        {
            return bridgeJson;
        }
    }

    private async Task<LunaResult<SessionGroupRecord>> EnsureLocalGroupAsync(
        string workspaceId,
        string workitemId,
        string? title,
        string? preferredId = null,
        string? worktreeId = null,
        CancellationToken ct = default)
    {
        var wi = (workitemId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(wi))
        {
            return LunaError.Validation("workitemId is required.");
        }

        var normalizedTitle = string.IsNullOrWhiteSpace(title)
            ? $"Workitem {wi}"
            : title.Trim()[..Math.Min(title.Trim().Length, 120)];
        var normalizedWorktreeId = NormalizeOptionalWorktreeId(worktreeId);

        var existing = await sessionGroups.FindGroupByWorkitemAsync(workspaceId, wi, ct);
        if (existing is not null)
        {
            var nextTitle = !string.IsNullOrWhiteSpace(title) ? normalizedTitle : existing.Title;
            var nextWorktreeId = normalizedWorktreeId ?? existing.WorktreeId;
            if (!string.Equals(existing.Title, nextTitle, StringComparison.Ordinal)
                || !string.Equals(existing.WorktreeId, nextWorktreeId, StringComparison.Ordinal))
            {
                return await sessionGroups.UpsertGroupAsync(existing with { Title = nextTitle, WorktreeId = nextWorktreeId }, ct);
            }
            return existing;
        }

        var id = !string.IsNullOrWhiteSpace(preferredId)
            ? preferredId.Trim()
            : $"umb-{Guid.NewGuid():N}"[..12];

        var created = new SessionGroupRecord(
            Id: id,
            WorkspaceId: workspaceId.Trim().ToLowerInvariant(),
            Folder: "workitem",
            WorkitemId: wi,
            Title: normalizedTitle,
            Status: "active",
            CreatedAt: DateTime.UtcNow.ToString("O"),
            WorktreeId: normalizedWorktreeId);
        return await sessionGroups.UpsertGroupAsync(created, ct);
    }

    private async Task<string> PersistAndEnrichCreatedSessionJsonAsync(
        string workspaceId,
        string rawJson,
        CreateTerminalSessionRequestDto req,
        CancellationToken ct)
    {
        try
        {
            if (JsonNode.Parse(rawJson) is not JsonObject obj) return rawJson;
            var sessionId = obj["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(sessionId)) return rawJson;

            var bridgeFolder = obj["folder"]?.GetValue<string>();
            var bridgeUmbrella = obj["umbrellaId"]?.GetValue<string>();
            var bridgeWorktreeId = NormalizeOptionalWorktreeId(obj["worktreeId"]?.GetValue<string>());
            var resolvedWorktreeId = bridgeWorktreeId ?? NormalizeOptionalWorktreeId(req.WorktreeId);
            var hasBridgeContext = obj["context"] is JsonObject;

            var effectiveFolder = !string.IsNullOrWhiteSpace(bridgeFolder) ? bridgeFolder : req.Folder;
            var effectiveUmbrella = !string.IsNullOrWhiteSpace(bridgeUmbrella) ? bridgeUmbrella : req.UmbrellaId;
            var effectiveContext = hasBridgeContext
                ? obj["context"].Deserialize<SessionContextMetadataDto>(CamelJson)?.FromDto()
                : req.Context?.FromDto();

            var resolvedUmbrella = string.IsNullOrWhiteSpace(effectiveUmbrella) ? null : effectiveUmbrella.Trim();
            var resolvedFolder = !string.IsNullOrWhiteSpace(resolvedUmbrella) || effectiveContext is not null
                ? "workitem"
                : (string.Equals(effectiveFolder?.Trim(), "workitem", StringComparison.OrdinalIgnoreCase) ? "workitem" : "classic");

            if (resolvedFolder == "workitem" && resolvedUmbrella is null && !string.IsNullOrWhiteSpace(effectiveContext?.WorkitemId))
            {
                var grp = await EnsureLocalGroupAsync(workspaceId, effectiveContext.WorkitemId, effectiveContext.WorkitemTitle, null, resolvedWorktreeId, ct);
                if (grp.IsSuccess) resolvedUmbrella = grp.Value.Id;
            }

            var meta = new SessionGroupingMetadata(resolvedFolder, resolvedUmbrella, effectiveContext);
            await sessionGroups.UpsertSessionMetadataAsync(workspaceId, sessionId, meta, ct);

            var nowIso = DateTime.UtcNow.ToString("O");
            var createdAt = obj["createdAt"]?.GetValue<string>() ?? nowIso;
            var lastActivityAt = PickLatestIso(obj["lastActivityAt"]?.GetValue<string>(), createdAt) ?? nowIso;
            var status = obj["status"]?.GetValue<string>() ?? "running";
            var activityState = ResolveActivityState(obj["activityState"]?.GetValue<string>(), status, lastActivityAt);

            var record = new PersistedSessionRecord(
                WorkspaceId: workspaceId,
                SessionId: sessionId,
                Name: obj["name"]?.GetValue<string>() ?? req.Name ?? $"Session · {sessionId[..Math.Min(4, sessionId.Length)]}",
                Command: obj["command"]?.GetValue<string>() ?? req.Command ?? "bash",
                Cwd: obj["cwd"]?.GetValue<string>() ?? req.Cwd ?? "/workspace",
                Cols: obj["cols"]?.GetValue<int?>() ?? req.Cols ?? 120,
                Rows: obj["rows"]?.GetValue<int?>() ?? req.Rows ?? 32,
                Folder: resolvedFolder,
                UmbrellaId: resolvedUmbrella,
                Context: effectiveContext,
                Status: status,
                ActivityState: activityState,
                ExitCode: obj["exitCode"]?.GetValue<int?>(),
                CreatedAt: createdAt,
                LastActivityAt: lastActivityAt,
                OutputHistory: null,
                WorktreeId: resolvedWorktreeId);

            await sessions.UpsertSessionAsync(record, ct);
            return ToSessionJsonObject(record).ToJsonString(CamelJson);
        }
        catch
        {
            return rawJson;
        }
    }

    private async Task<JsonArray> ReconcileAndBuildSessionListAsync(
        string workspaceId,
        JsonArray? liveArray,
        string? folderFilter,
        string? umbrellaFilter,
        string? worktreeFilter,
        CancellationToken ct)
    {
        var persistedList = await sessions.ListSessionsAsync(workspaceId, ct: ct);
        var persistedById = persistedList.ToDictionary(s => s.SessionId, StringComparer.OrdinalIgnoreCase);
        var liveIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mergedRecords = new List<PersistedSessionRecord>();

        if (liveArray is not null)
        {
            foreach (var item in liveArray)
            {
                if (item is not JsonObject obj) continue;
                var sessionId = obj["id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(sessionId)) continue;

                liveIds.Add(sessionId);
                persistedById.TryGetValue(sessionId, out var existing);
                var storedMeta = await sessionGroups.GetSessionMetadataAsync(workspaceId, sessionId, ct);

                var bridgeFolder = obj["folder"]?.GetValue<string>();
                var resolvedFolder = !string.IsNullOrWhiteSpace(bridgeFolder) && string.Equals(bridgeFolder, "workitem", StringComparison.OrdinalIgnoreCase)
                    ? "workitem"
                    : (storedMeta?.Folder ?? existing?.Folder ?? (string.IsNullOrWhiteSpace(bridgeFolder) ? "classic" : bridgeFolder));

                var resolvedUmbrella = obj["umbrellaId"]?.GetValue<string>()
                    ?? storedMeta?.UmbrellaId
                    ?? existing?.UmbrellaId;

                var bridgeCtx = obj["context"] is JsonObject
                    ? obj["context"].Deserialize<SessionContextMetadataDto>(CamelJson)?.FromDto()
                    : null;
                var resolvedCtx = bridgeCtx ?? storedMeta?.Context ?? existing?.Context;

                var resolvedWorktreeId = NormalizeOptionalWorktreeId(obj["worktreeId"]?.GetValue<string>())
                    ?? existing?.WorktreeId;

                var nowIso = DateTime.UtcNow.ToString("O");
                var createdAt = existing?.CreatedAt ?? obj["createdAt"]?.GetValue<string>() ?? nowIso;
                var lastActivityAt = PickLatestIso(obj["lastActivityAt"]?.GetValue<string>(), PickLatestIso(existing?.LastActivityAt, createdAt)) ?? nowIso;
                var status = obj["status"]?.GetValue<string>() ?? "running";
                var activityState = ResolveActivityState(obj["activityState"]?.GetValue<string>(), status, lastActivityAt);
                var bridgeName = obj["name"]?.GetValue<string>();

                var record = new PersistedSessionRecord(
                    WorkspaceId: workspaceId,
                    SessionId: sessionId,
                    Name: !string.IsNullOrWhiteSpace(existing?.Name) ? existing.Name : (bridgeName ?? $"Session · {sessionId[..Math.Min(4, sessionId.Length)]}"),
                    Command: obj["command"]?.GetValue<string>() ?? existing?.Command ?? "bash",
                    Cwd: obj["cwd"]?.GetValue<string>() ?? existing?.Cwd ?? "/workspace",
                    Cols: obj["cols"]?.GetValue<int?>() ?? existing?.Cols ?? 120,
                    Rows: obj["rows"]?.GetValue<int?>() ?? existing?.Rows ?? 32,
                    Folder: resolvedFolder,
                    UmbrellaId: resolvedUmbrella,
                    Context: resolvedCtx,
                    Status: status,
                    ActivityState: activityState,
                    ExitCode: obj["exitCode"]?.GetValue<int?>(),
                    CreatedAt: createdAt,
                    LastActivityAt: lastActivityAt,
                    OutputHistory: existing?.OutputHistory,
                    WorktreeId: resolvedWorktreeId);

                await sessions.UpsertSessionAsync(record, ct);
                mergedRecords.Add(record);
            }
        }

        // Any persisted session not present in the live bridge is no longer running (e.g. container restarted)
        foreach (var existing in persistedList)
        {
            if (liveIds.Contains(existing.SessionId)) continue;

            var exitedRecord = existing;
            if (!string.Equals(existing.Status, "exited", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(existing.ActivityState, "exited", StringComparison.OrdinalIgnoreCase))
            {
                exitedRecord = existing with { Status = "exited", ActivityState = "exited" };
                await sessions.UpdateSessionOutputHistoryAsync(
                    workspaceId,
                    existing.SessionId,
                    outputHistory: null,
                    status: "exited",
                    activityState: "exited",
                    exitCode: existing.ExitCode,
                    lastActivityAt: existing.LastActivityAt,
                    ct: ct);
            }
            mergedRecords.Add(exitedRecord);
        }

        var normalizedWorktreeFilter = NormalizeOptionalWorktreeId(worktreeFilter);
        var result = new JsonArray();
        foreach (var rec in mergedRecords
            .OrderBy(r => r.CreatedAt, StringComparer.Ordinal)
            .ThenBy(r => r.SessionId, StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(folderFilter) &&
                !string.Equals(rec.Folder, folderFilter.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(umbrellaFilter) &&
                !string.Equals(rec.UmbrellaId, umbrellaFilter.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (normalizedWorktreeFilter is not null)
            {
                var matchesWorktree = string.Equals(normalizedWorktreeFilter, "main", StringComparison.OrdinalIgnoreCase)
                    ? string.IsNullOrWhiteSpace(rec.WorktreeId) || string.Equals(rec.WorktreeId, "main", StringComparison.OrdinalIgnoreCase)
                    : string.Equals(rec.WorktreeId, normalizedWorktreeFilter, StringComparison.OrdinalIgnoreCase);
                if (!matchesWorktree) continue;
            }

            result.Add(ToSessionJsonObject(rec));
        }

        return result;
    }

    private static string ResolveActivityState(string? bridgeActivityState, string status, string lastActivityAt)
    {
        if (!string.Equals(status, "running", StringComparison.OrdinalIgnoreCase))
        {
            return "exited";
        }
        if (bridgeActivityState is not null
            && (string.Equals(bridgeActivityState, "active", StringComparison.OrdinalIgnoreCase)
                || string.Equals(bridgeActivityState, "waiting", StringComparison.OrdinalIgnoreCase)
                || string.Equals(bridgeActivityState, "idle", StringComparison.OrdinalIgnoreCase)))
        {
            return bridgeActivityState.ToLowerInvariant();
        }
        // Fallback for older container images that don't report activityState yet:
        // treat output within the last 5 seconds as active, otherwise idle.
        if (DateTimeOffset.TryParse(lastActivityAt, out var parsed)
            && (DateTimeOffset.UtcNow - parsed).TotalSeconds <= 5)
        {
            return "active";
        }
        return "idle";
    }

    private static JsonObject ToSessionJsonObject(PersistedSessionRecord rec)
    {
        var obj = new JsonObject
        {
            ["id"] = rec.SessionId,
            ["name"] = rec.Name,
            ["command"] = rec.Command,
            ["cwd"] = rec.Cwd,
            ["cols"] = rec.Cols,
            ["rows"] = rec.Rows,
            ["folder"] = rec.Folder,
            ["umbrellaId"] = rec.UmbrellaId,
            ["context"] = rec.Context is null ? null : JsonSerializer.SerializeToNode(rec.Context.ToDto(), CamelJson),
            ["status"] = rec.Status,
            ["activityState"] = rec.ActivityState,
            ["exitCode"] = rec.ExitCode,
            ["createdAt"] = rec.CreatedAt,
            ["lastActivityAt"] = rec.LastActivityAt,
            ["worktreeId"] = rec.WorktreeId
        };
        return obj;
    }

    private static string? PickLatestIso(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a)) return b;
        if (string.IsNullOrWhiteSpace(b)) return a;
        if (DateTimeOffset.TryParse(a, out var da) && DateTimeOffset.TryParse(b, out var db))
        {
            return da >= db ? a : b;
        }
        return string.CompareOrdinal(a, b) >= 0 ? a : b;
    }
}
