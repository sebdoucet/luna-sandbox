using Luna.NetCore.Results;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Services;
using Microsoft.AspNetCore.Mvc;

namespace LunaSandboxApi.Extensions;

public static class SandboxFilesystemEndpoints
{
    public static RouteGroupBuilder MapSandboxFilesystemEndpoints(this RouteGroupBuilder wsGroup)
    {
        var fsGroup = wsGroup.MapGroup("/fs");

        fsGroup.MapGet("/tree", async (
            string workspaceId,
            string? worktree,
            string? path,
            int? depth,
            bool? includeHidden,
            string? excludedDirs,
            string? excludedExts,
            bool? includeRepoInfo,
            SandboxFilesystemService fs,
            CancellationToken ct) =>
            (await fs.GetTreeAsync(workspaceId, worktree, path, depth, includeHidden, excludedDirs, excludedExts, includeRepoInfo, ct))
                .ToRawJsonResult());

        fsGroup.MapGet("/file", async (
            string workspaceId,
            string? worktree,
            string? path,
            long? maxBytes,
            SandboxFilesystemService fs,
            CancellationToken ct) =>
            (await fs.ReadFileAsync(workspaceId, worktree, path, maxBytes, ct))
                .ToRawJsonResult());

        fsGroup.MapPut("/file", async (
            string workspaceId,
            string? worktree,
            string? path,
            WriteSandboxFileRequestDto req,
            SandboxFilesystemService fs,
            CancellationToken ct) =>
            (await fs.WriteFileAsync(workspaceId, worktree, path, req, ct))
                .ToRawJsonResult())
            .WithMetadata(new RequestSizeLimitAttribute(12 * 1024 * 1024));

        fsGroup.MapPost("/scan", async (
            string workspaceId,
            string? worktree,
            ScanSandboxFilesRequestDto? req,
            SandboxFilesystemService fs,
            CancellationToken ct) =>
            (await fs.ScanFilesAsync(workspaceId, worktree, req ?? new ScanSandboxFilesRequestDto(), ct))
                .ToRawJsonResult());

        fsGroup.MapGet("/search", async (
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
            SandboxFilesystemService fs,
            CancellationToken ct) =>
            (await fs.SearchAsync(
                workspaceId, worktree, q, caseSensitive, wholeWord, regex,
                include, exclude, includeHidden, excludedDirs, excludedExts,
                maxFileSizeBytes, maxResults, maxMatchesPerFile, ct))
                .ToRawJsonResult());

        fsGroup.MapGet("/git-status", async (
            string workspaceId,
            string? worktree,
            string? rootFolders,
            SandboxFilesystemService fs,
            CancellationToken ct) =>
            (await fs.GetGitStatusAsync(workspaceId, worktree, rootFolders, ct))
                .ToRawJsonResult());

        fsGroup.MapGet("/diff", async (
            string workspaceId,
            string? worktree,
            string? path,
            string? scope,
            SandboxFilesystemService fs,
            CancellationToken ct) =>
            (await fs.GetDiffAsync(workspaceId, worktree, path, scope, ct))
                .ToRawJsonResult());

        fsGroup.MapGet("/watch", (
            string workspaceId,
            string? worktree,
            string? excludedDirs,
            SandboxFilesystemService fs,
            HttpContext http,
            CancellationToken ct) =>
            fs.ProxyWatchStreamAsync(workspaceId, worktree, excludedDirs, http, ct));

        return wsGroup;
    }
}
