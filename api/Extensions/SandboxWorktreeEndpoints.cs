using Luna.NetCore.Results;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Services;

namespace LunaSandboxApi.Extensions;

public static class SandboxWorktreeEndpoints
{
    public static RouteGroupBuilder MapSandboxWorktreeEndpoints(this RouteGroupBuilder wsGroup)
    {
        var wtGroup = wsGroup.MapGroup("/worktrees");

        wtGroup.MapGet("/", async (
            string workspaceId,
            string? rootFolders,
            bool? includeStatus,
            SandboxWorktreeService svc,
            CancellationToken ct) =>
            (await svc.ListWorktreesAsync(workspaceId, rootFolders, includeStatus, ct))
                .ToRawJsonResult());

        wtGroup.MapPost("/", async (
            string workspaceId,
            CreateWorktreeRequestDto req,
            SandboxWorktreeService svc,
            CancellationToken ct) =>
            (await svc.CreateWorktreeAsync(workspaceId, req, ct))
                .ToRawJsonResult());

        wtGroup.MapGet("/{worktreeId}", async (
            string workspaceId,
            string worktreeId,
            string? rootFolders,
            SandboxWorktreeService svc,
            CancellationToken ct) =>
            (await svc.GetWorktreeAsync(workspaceId, worktreeId, rootFolders, ct))
                .ToRawJsonResult());

        wtGroup.MapGet("/{worktreeId}/status", async (
            string workspaceId,
            string worktreeId,
            string? rootFolders,
            SandboxWorktreeService svc,
            CancellationToken ct) =>
            (await svc.GetWorktreeAsync(workspaceId, worktreeId, rootFolders, ct))
                .ToRawJsonResult());

        wtGroup.MapPost("/{worktreeId}/merge-preview", async (
            string workspaceId,
            string worktreeId,
            MergeWorktreeRequestDto? req,
            SandboxWorktreeService svc,
            CancellationToken ct) =>
            (await svc.MergePreviewAsync(workspaceId, worktreeId, req, ct))
                .ToRawJsonResult());

        wtGroup.MapPost("/{worktreeId}/merge", async (
            string workspaceId,
            string worktreeId,
            MergeWorktreeRequestDto? req,
            SandboxWorktreeService svc,
            CancellationToken ct) =>
            (await svc.MergeWorktreeAsync(workspaceId, worktreeId, req, ct))
                .ToRawJsonResult());

        wtGroup.MapDelete("/{worktreeId}", async (
            string workspaceId,
            string worktreeId,
            bool? force,
            bool? deleteBranches,
            SandboxWorktreeService svc,
            CancellationToken ct) =>
            (await svc.DeleteWorktreeAsync(workspaceId, worktreeId, force, deleteBranches, ct))
                .ToRawJsonResult());

        var reposGroup = wsGroup.MapGroup("/repos");

        reposGroup.MapGet("/", async (
            string workspaceId,
            string? rootFolders,
            SandboxWorktreeService svc,
            CancellationToken ct) =>
            (await svc.GetReposAsync(workspaceId, rootFolders, ct))
                .ToRawJsonResult());

        reposGroup.MapPost("/init", async (
            string workspaceId,
            InitReposRequestDto? req,
            SandboxWorktreeService svc,
            CancellationToken ct) =>
            (await svc.InitReposAsync(workspaceId, req ?? new InitReposRequestDto(), ct))
                .ToRawJsonResult());

        reposGroup.MapPost("/bind-remote", async (
            string workspaceId,
            BindRepoRemoteRequestDto req,
            SandboxWorktreeService svc,
            CancellationToken ct) =>
            (await svc.BindRepoRemoteAsync(workspaceId, req, ct))
                .ToRawJsonResult());

        return wsGroup;
    }
}
