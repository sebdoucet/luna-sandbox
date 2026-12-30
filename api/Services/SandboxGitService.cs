using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Luna.NetCore.Bus;
using Luna.NetCore.Results;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Operations.Shared;

namespace LunaSandboxApi.Services;

public sealed class SandboxGitService(
    ISandboxBridgeClient bridgeClient,
    ILunaBusClient busClient,
    ILogger<SandboxGitService> logger)
{
    private static readonly JsonSerializerOptions CamelJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public Task<LunaResult<RawJsonPayload>> GetSummaryAsync(
        string workspaceId,
        string worktreeId,
        string? rootFolders,
        CancellationToken ct = default) =>
        ExecuteGitProxyAsync(
            workspaceId,
            worktreeId,
            HttpMethod.Get,
            (wt, cap) =>
            {
                var effectiveRootFolders = ResolveRootFoldersCsv(rootFolders, cap.Revision);
                var qs = BuildQuery(("rootFolders", effectiveRootFolders));
                return $"/worktrees/{Uri.EscapeDataString(wt)}/git/summary{qs}";
            },
            jsonBody: null,
            onSuccessAsync: null,
            ct);

    public Task<LunaResult<RawJsonPayload>> StageAsync(
        string workspaceId,
        string worktreeId,
        SandboxGitStageRequestDto req,
        CancellationToken ct = default) =>
        ExecuteGitProxyAsync(
            workspaceId,
            worktreeId,
            HttpMethod.Post,
            (wt, _) => $"/worktrees/{Uri.EscapeDataString(wt)}/git/stage",
            JsonSerializer.Serialize(req, CamelJson),
            (wsId, wt, body, token) =>
            {
                var obj = TryParseObject(body);
                var repoPath = ReadString(obj, "repoPath") ?? req.RepoPath;
                return PublishGitEventBestEffortAsync(
                    "sandbox.git.staged",
                    wsId,
                    new
                    {
                        workspaceId = wsId,
                        worktreeId = wt,
                        repoPath,
                        action = "stage",
                        timestampUtc = DateTime.UtcNow.ToString("O")
                    },
                    token);
            },
            ct);

    public Task<LunaResult<RawJsonPayload>> UnstageAsync(
        string workspaceId,
        string worktreeId,
        SandboxGitStageRequestDto req,
        CancellationToken ct = default) =>
        ExecuteGitProxyAsync(
            workspaceId,
            worktreeId,
            HttpMethod.Post,
            (wt, _) => $"/worktrees/{Uri.EscapeDataString(wt)}/git/unstage",
            JsonSerializer.Serialize(req, CamelJson),
            (wsId, wt, body, token) =>
            {
                var obj = TryParseObject(body);
                var repoPath = ReadString(obj, "repoPath") ?? req.RepoPath;
                return PublishGitEventBestEffortAsync(
                    "sandbox.git.staged",
                    wsId,
                    new
                    {
                        workspaceId = wsId,
                        worktreeId = wt,
                        repoPath,
                        action = "unstage",
                        timestampUtc = DateTime.UtcNow.ToString("O")
                    },
                    token);
            },
            ct);

    public Task<LunaResult<RawJsonPayload>> CommitAsync(
        string workspaceId,
        string worktreeId,
        SandboxGitCommitRequestDto req,
        CancellationToken ct = default) =>
        ExecuteGitProxyAsync(
            workspaceId,
            worktreeId,
            HttpMethod.Post,
            (wt, _) => $"/worktrees/{Uri.EscapeDataString(wt)}/git/commit",
            JsonSerializer.Serialize(req, CamelJson),
            (wsId, wt, body, token) =>
            {
                var obj = TryParseObject(body);
                return PublishGitEventBestEffortAsync(
                    "sandbox.git.committed",
                    wsId,
                    new
                    {
                        workspaceId = wsId,
                        worktreeId = wt,
                        repoPath = ReadString(obj, "repoPath") ?? req.RepoPath,
                        branch = ReadString(obj, "branch"),
                        commitSha = ReadString(obj, "commitSha"),
                        shortSha = ReadString(obj, "shortSha"),
                        filesChanged = ReadInt(obj, "filesChanged"),
                        timestampUtc = DateTime.UtcNow.ToString("O")
                    },
                    token);
            },
            ct);

    public Task<LunaResult<RawJsonPayload>> FetchAsync(
        string workspaceId,
        string worktreeId,
        SandboxGitFetchRequestDto req,
        CancellationToken ct = default) =>
        ExecuteGitProxyAsync(
            workspaceId,
            worktreeId,
            HttpMethod.Post,
            (wt, _) => $"/worktrees/{Uri.EscapeDataString(wt)}/git/fetch",
            JsonSerializer.Serialize(req, CamelJson),
            (wsId, wt, body, token) =>
            {
                var obj = TryParseObject(body);
                return PublishGitEventBestEffortAsync(
                    "sandbox.git.fetched",
                    wsId,
                    new
                    {
                        workspaceId = wsId,
                        worktreeId = wt,
                        repoPath = ReadString(obj, "repoPath") ?? req.RepoPath,
                        remote = ReadString(obj, "remote") ?? req.Remote,
                        aheadOrigin = ReadInt(obj, "aheadOrigin"),
                        behindOrigin = ReadInt(obj, "behindOrigin"),
                        timestampUtc = DateTime.UtcNow.ToString("O")
                    },
                    token);
            },
            ct);

    public Task<LunaResult<RawJsonPayload>> RebaseAsync(
        string workspaceId,
        string worktreeId,
        SandboxGitRebaseRequestDto req,
        CancellationToken ct = default) =>
        ExecuteGitProxyAsync(
            workspaceId,
            worktreeId,
            HttpMethod.Post,
            (wt, _) => $"/worktrees/{Uri.EscapeDataString(wt)}/git/rebase",
            JsonSerializer.Serialize(req, CamelJson),
            (wsId, wt, body, token) =>
            {
                var obj = TryParseObject(body);
                return PublishGitEventBestEffortAsync(
                    "sandbox.git.rebased",
                    wsId,
                    new
                    {
                        workspaceId = wsId,
                        worktreeId = wt,
                        repoPath = ReadString(obj, "repoPath") ?? req.RepoPath,
                        branch = ReadString(obj, "branch"),
                        targetRef = ReadString(obj, "targetRef") ?? req.TargetRef,
                        previousHeadSha = ReadString(obj, "previousHeadSha"),
                        newHeadSha = ReadString(obj, "newHeadSha"),
                        timestampUtc = DateTime.UtcNow.ToString("O")
                    },
                    token);
            },
            ct);

    public Task<LunaResult<RawJsonPayload>> PushAsync(
        string workspaceId,
        string worktreeId,
        SandboxGitPushRequestDto req,
        CancellationToken ct = default) =>
        ExecuteGitProxyAsync(
            workspaceId,
            worktreeId,
            HttpMethod.Post,
            (wt, _) => $"/worktrees/{Uri.EscapeDataString(wt)}/git/push",
            JsonSerializer.Serialize(req, CamelJson),
            (wsId, wt, body, token) =>
            {
                var obj = TryParseObject(body);
                return PublishGitEventBestEffortAsync(
                    "sandbox.git.pushed",
                    wsId,
                    new
                    {
                        workspaceId = wsId,
                        worktreeId = wt,
                        repoPath = ReadString(obj, "repoPath") ?? req.RepoPath,
                        remote = ReadString(obj, "remote") ?? req.Remote,
                        branch = ReadString(obj, "branch") ?? req.Branch,
                        forceWithLeaseApplied = ReadBool(obj, "forceWithLeaseApplied"),
                        timestampUtc = DateTime.UtcNow.ToString("O")
                    },
                    token);
            },
            ct);

    private async Task<LunaResult<RawJsonPayload>> ExecuteGitProxyAsync(
        string workspaceId,
        string worktreeId,
        HttpMethod method,
        Func<string, BridgeCapabilityCheckResult, string> buildPathAndQuery,
        string? jsonBody,
        Func<string, string, string, CancellationToken, Task>? onSuccessAsync,
        CancellationToken ct)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;
        var trimmedWt = string.IsNullOrWhiteSpace(worktreeId) ? "main" : worktreeId.Trim();

        var cap = await bridgeClient.CheckCapabilityAsync(wsId, BridgeCapability.GitOps, ct);
        if (cap.UpgradeRequired)
        {
            return SandboxBridgeClient.CreateUpgradeRequiredPayload(wsId, BridgeCapability.GitOps);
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
                buildPathAndQuery(trimmedWt, cap),
                jsonBody,
                ct);

            var payload = await bridgeClient.ToRawJsonOrLegacyUpgradeAsync(
                wsId,
                cap.TerminalPort.Value,
                BridgeCapability.GitOps,
                res,
                ct);

            if (onSuccessAsync is not null && res.IsSuccessStatusCode && payload.StatusCode is >= 200 and <= 299)
            {
                await onSuccessAsync(wsId, trimmedWt, res.Body, ct);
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

    private async Task PublishGitEventBestEffortAsync(
        string routingKey,
        string workspaceId,
        object payload,
        CancellationToken ct)
    {
        try
        {
            var headers = new Dictionary<string, object?>
            {
                [LunaBusHeaders.WorkspaceId] = workspaceId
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
            logger.LogDebug(ex, "Best-effort publish of {RoutingKey} failed for {WorkspaceId}", routingKey, workspaceId);
        }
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

    private static JsonObject? TryParseObject(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            return JsonNode.Parse(body) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadString(JsonObject? obj, string property)
    {
        try { return obj?[property]?.GetValue<string>(); } catch { return null; }
    }

    private static int ReadInt(JsonObject? obj, string property)
    {
        try { return obj?[property]?.GetValue<int>() ?? 0; } catch { return 0; }
    }

    private static bool ReadBool(JsonObject? obj, string property)
    {
        try { return obj?[property]?.GetValue<bool>() ?? false; } catch { return false; }
    }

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
