using System.Text;
using System.Text.Json;
using Luna.NetCore.Http;
using Luna.NetCore.Results;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Pipelines.Operations.Shared;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Services;

public sealed class SandboxFilesystemService(
    ISandboxBridgeClient bridgeClient,
    ITerminalBridgeRepository bridge)
{
    private static readonly JsonSerializerOptions CamelJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public Task<LunaResult<RawJsonPayload>> GetTreeAsync(
        string workspaceId,
        string? worktree,
        string? path,
        int? depth,
        bool? includeHidden,
        string? excludedDirs,
        string? excludedExts,
        bool? includeRepoInfo,
        CancellationToken ct = default) =>
        ExecuteFsRequestAsync(workspaceId, (wsId, _) =>
        {
            var qs = BuildQuery(
                ("worktree", NormalizeWorktree(worktree)),
                ("path", path),
                ("depth", depth?.ToString()),
                ("includeHidden", includeHidden.HasValue ? BoolString(includeHidden.Value) : null),
                ("excludedDirs", excludedDirs),
                ("excludedExts", excludedExts),
                ("includeRepoInfo", includeRepoInfo.HasValue ? BoolString(includeRepoInfo.Value) : null));
            return (HttpMethod.Get, $"/fs/tree{qs}", null);
        }, ct);

    public Task<LunaResult<RawJsonPayload>> ReadFileAsync(
        string workspaceId,
        string? worktree,
        string? path,
        long? maxBytes,
        CancellationToken ct = default) =>
        ExecuteFsRequestAsync(workspaceId, (wsId, _) =>
        {
            var qs = BuildQuery(
                ("worktree", NormalizeWorktree(worktree)),
                ("workspace", wsId),
                ("path", path),
                ("maxBytes", maxBytes?.ToString()));
            return (HttpMethod.Get, $"/fs/file{qs}", null);
        }, ct);

    public Task<LunaResult<RawJsonPayload>> WriteFileAsync(
        string workspaceId,
        string? worktree,
        string? path,
        WriteSandboxFileRequestDto req,
        CancellationToken ct = default) =>
        ExecuteFsRequestAsync(workspaceId, (wsId, _) =>
        {
            var qs = BuildQuery(
                ("worktree", NormalizeWorktree(worktree)),
                ("workspace", wsId),
                ("path", path));
            return (HttpMethod.Put, $"/fs/file{qs}", JsonSerializer.Serialize(req, CamelJson));
        }, ct);

    public Task<LunaResult<RawJsonPayload>> ScanFilesAsync(
        string workspaceId,
        string? worktree,
        ScanSandboxFilesRequestDto req,
        CancellationToken ct = default) =>
        ExecuteFsRequestAsync(workspaceId, (wsId, _) =>
        {
            var qs = BuildQuery(
                ("worktree", NormalizeWorktree(worktree)),
                ("workspace", wsId));
            return (HttpMethod.Post, $"/fs/scan{qs}", JsonSerializer.Serialize(req, CamelJson));
        }, ct);

    public Task<LunaResult<RawJsonPayload>> SearchAsync(
        string workspaceId,
        string? worktree,
        string? q,
        bool? caseSensitive,
        bool? wholeWord,
        bool? regex,
        string? include,
        string? exclude,
        bool? includeHidden,
        string? excludedDirs,
        string? excludedExts,
        long? maxFileSizeBytes,
        int? maxResults,
        int? maxMatchesPerFile,
        CancellationToken ct = default) =>
        ExecuteFsRequestAsync(workspaceId, (wsId, _) =>
        {
            var qs = BuildQuery(
                ("worktree", NormalizeWorktree(worktree)),
                ("workspace", wsId),
                ("q", q),
                ("caseSensitive", caseSensitive.HasValue ? BoolString(caseSensitive.Value) : null),
                ("wholeWord", wholeWord.HasValue ? BoolString(wholeWord.Value) : null),
                ("regex", regex.HasValue ? BoolString(regex.Value) : null),
                ("include", include),
                ("exclude", exclude),
                ("includeHidden", includeHidden.HasValue ? BoolString(includeHidden.Value) : null),
                ("excludedDirs", excludedDirs),
                ("excludedExts", excludedExts),
                ("maxFileSizeBytes", maxFileSizeBytes?.ToString()),
                ("maxResults", maxResults?.ToString()),
                ("maxMatchesPerFile", maxMatchesPerFile?.ToString()));
            return (HttpMethod.Get, $"/fs/search{qs}", null);
        }, ct);

    public Task<LunaResult<RawJsonPayload>> GetGitStatusAsync(
        string workspaceId,
        string? worktree,
        string? rootFolders,
        CancellationToken ct = default) =>
        ExecuteFsRequestAsync(workspaceId, (_, cap) =>
        {
            var effectiveRootFolders = !string.IsNullOrWhiteSpace(rootFolders)
                ? rootFolders
                : (cap.Revision?.LastAppliedConfig?.RootFolders is { Count: > 0 } stored
                    ? string.Join(",", stored)
                    : null);

            var qs = BuildQuery(
                ("worktree", NormalizeWorktree(worktree)),
                ("rootFolders", effectiveRootFolders));
            return (HttpMethod.Get, $"/fs/git-status{qs}", null);
        }, ct);

    public Task<LunaResult<RawJsonPayload>> GetDiffAsync(
        string workspaceId,
        string? worktree,
        string? path,
        string? scope = null,
        CancellationToken ct = default) =>
        ExecuteFsRequestAsync(workspaceId, (wsId, _) =>
        {
            var qs = BuildQuery(
                ("worktree", NormalizeWorktree(worktree)),
                ("workspace", wsId),
                ("path", path),
                ("scope", scope));
            return (HttpMethod.Get, $"/fs/diff{qs}", null);
        }, ct);

    public async Task<IResult> ProxyWatchStreamAsync(
        string workspaceId,
        string? worktree,
        string? excludedDirs,
        HttpContext httpContext,
        CancellationToken ct)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value.ToHttpResult();
        var wsId = idRes.Value!;

        var cap = await bridgeClient.CheckCapabilityAsync(wsId, BridgeCapability.Fs, ct);
        var requestedVersion = LunaConfigHeaders.ParseRequestedVersion(httpContext.Request);
        if (cap.Revision is not null)
        {
            LunaConfigHeaders.ApplyResponseHeaders(httpContext.Response, cap.Revision.AppliedConfigVersion, requestedVersion);
        }

        if (cap.UpgradeRequired)
        {
            return LunaResult<RawJsonPayload>.Success(
                SandboxBridgeClient.CreateUpgradeRequiredPayload(wsId, BridgeCapability.Fs)).ToRawJsonResult();
        }
        if (cap.IsOffline || !cap.TerminalPort.HasValue)
        {
            return LunaResult<RawJsonPayload>.Success(
                SandboxBridgeClient.CreateOfflinePayload(wsId)).ToRawJsonResult();
        }

        var adminToken = await bridgeClient.GetOrRecoverAdminTokenAsync(wsId, ct);
        var qs = BuildQuery(
            ("worktree", NormalizeWorktree(worktree)),
            ("workspace", wsId),
            ("excludedDirs", excludedDirs));

        var lifetime = httpContext.RequestServices?.GetService<IHostApplicationLifetime>();
        using var linkedCts = lifetime is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping)
            : CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            await bridge.ProxyEventStreamWithStatusAsync(
                cap.TerminalPort.Value,
                $"/fs/watch{qs}",
                httpContext.Response,
                linkedCts.Token,
                adminToken,
                tokenCt => bridgeClient.TryRecoverAdminTokenFromDockerAsync(wsId, tokenCt));
        }
        catch (OperationCanceledException)
        {
            // Expected on client disconnect or server shutdown
        }
        catch (HttpRequestException)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            if (!httpContext.Response.HasStarted)
            {
                return LunaResult<RawJsonPayload>.Success(
                    SandboxBridgeClient.CreateOfflinePayload(wsId)).ToRawJsonResult();
            }
        }

        return Microsoft.AspNetCore.Http.Results.Empty;
    }

    private async Task<LunaResult<RawJsonPayload>> ExecuteFsRequestAsync(
        string workspaceId,
        Func<string, BridgeCapabilityCheckResult, (HttpMethod Method, string PathAndQuery, string? JsonBody)> buildRequest,
        CancellationToken ct)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var cap = await bridgeClient.CheckCapabilityAsync(wsId, BridgeCapability.Fs, ct);
        if (cap.UpgradeRequired)
        {
            return SandboxBridgeClient.CreateUpgradeRequiredPayload(wsId, BridgeCapability.Fs);
        }
        if (cap.IsOffline || !cap.TerminalPort.HasValue)
        {
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }

        var (method, pathAndQuery, jsonBody) = buildRequest(wsId, cap);

        try
        {
            var res = await bridgeClient.SendJsonWithTokenRecoveryAsync(
                wsId,
                cap.TerminalPort.Value,
                method,
                pathAndQuery,
                jsonBody,
                ct);
            return await bridgeClient.ToRawJsonOrLegacyUpgradeAsync(
                wsId,
                cap.TerminalPort.Value,
                BridgeCapability.Fs,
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

    private static string NormalizeWorktree(string? worktree) =>
        string.IsNullOrWhiteSpace(worktree) ? "main" : worktree.Trim();

    private static string BoolString(bool value) => value ? "true" : "false";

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
