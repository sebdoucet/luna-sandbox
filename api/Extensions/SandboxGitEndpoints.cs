using Luna.NetCore.Results;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Services;
using Microsoft.AspNetCore.Mvc;

namespace LunaSandboxApi.Extensions;

public static class SandboxGitEndpoints
{
    public static RouteGroupBuilder MapSandboxGitEndpoints(this RouteGroupBuilder wsGroup)
    {
        var credsGroup = wsGroup.MapGroup("/git-credentials");

        credsGroup.MapGet("/", async (
            string workspaceId,
            SandboxGitCredentialsService creds,
            CancellationToken ct) =>
            ToGitHttpResult(await creds.GetCredentialsAsync(workspaceId, ct)));

        credsGroup.MapPut("/identity", async (
            string workspaceId,
            UpdateSandboxGitIdentityRequestDto req,
            SandboxGitCredentialsService creds,
            CancellationToken ct) =>
            ToGitHttpResult(await creds.UpdateIdentityAsync(workspaceId, req, ct)));

        credsGroup.MapPost("/ssh-key/generate", async (
            string workspaceId,
            GenerateSandboxSshKeyRequestDto? req,
            SandboxGitCredentialsService creds,
            CancellationToken ct) =>
            ToGitHttpResult(await creds.GenerateSshKeyAsync(workspaceId, req, ct)));

        credsGroup.MapPut("/ssh-key", async (
            string workspaceId,
            ImportSandboxSshKeyRequestDto req,
            SandboxGitCredentialsService creds,
            CancellationToken ct) =>
            ToGitHttpResult(await creds.ImportSshKeyAsync(workspaceId, req, ct)))
            .WithMetadata(new RequestSizeLimitAttribute(128 * 1024));

        credsGroup.MapDelete("/ssh-key", async (
            string workspaceId,
            SandboxGitCredentialsService creds,
            CancellationToken ct) =>
            ToGitHttpResult(await creds.DeleteSshKeyAsync(workspaceId, ct)));

        credsGroup.MapPost("/ssh-test", async (
            string workspaceId,
            TestSandboxSshRequestDto? req,
            SandboxGitCredentialsService creds,
            CancellationToken ct) =>
            (await creds.TestSshConnectionAsync(workspaceId, req, ct)).ToRawJsonResult());

        var wtGitGroup = wsGroup.MapGroup("/worktrees/{worktreeId}/git");

        wtGitGroup.MapGet("/summary", async (
            string workspaceId,
            string worktreeId,
            string? rootFolders,
            SandboxGitService git,
            CancellationToken ct) =>
            (await git.GetSummaryAsync(workspaceId, worktreeId, rootFolders, ct)).ToRawJsonResult());

        wtGitGroup.MapPost("/stage", async (
            string workspaceId,
            string worktreeId,
            SandboxGitStageRequestDto req,
            SandboxGitService git,
            CancellationToken ct) =>
            (await git.StageAsync(workspaceId, worktreeId, req, ct)).ToRawJsonResult());

        wtGitGroup.MapPost("/unstage", async (
            string workspaceId,
            string worktreeId,
            SandboxGitStageRequestDto req,
            SandboxGitService git,
            CancellationToken ct) =>
            (await git.UnstageAsync(workspaceId, worktreeId, req, ct)).ToRawJsonResult());

        wtGitGroup.MapPost("/commit", async (
            string workspaceId,
            string worktreeId,
            SandboxGitCommitRequestDto req,
            SandboxGitService git,
            CancellationToken ct) =>
            (await git.CommitAsync(workspaceId, worktreeId, req, ct)).ToRawJsonResult());

        wtGitGroup.MapPost("/fetch", async (
            string workspaceId,
            string worktreeId,
            SandboxGitFetchRequestDto req,
            SandboxGitService git,
            CancellationToken ct) =>
            (await git.FetchAsync(workspaceId, worktreeId, req, ct)).ToRawJsonResult());

        wtGitGroup.MapPost("/rebase", async (
            string workspaceId,
            string worktreeId,
            SandboxGitRebaseRequestDto req,
            SandboxGitService git,
            CancellationToken ct) =>
            (await git.RebaseAsync(workspaceId, worktreeId, req, ct)).ToRawJsonResult());

        wtGitGroup.MapPost("/push", async (
            string workspaceId,
            string worktreeId,
            SandboxGitPushRequestDto req,
            SandboxGitService git,
            CancellationToken ct) =>
            (await git.PushAsync(workspaceId, worktreeId, req, ct)).ToRawJsonResult());

        return wsGroup;
    }

    private static IResult ToGitHttpResult<T>(LunaResult<T> result)
    {
        if (result.IsSuccess)
        {
            return TypedResults.Ok(result.Value);
        }

        var err = result.Error!.Value;
        if (!string.IsNullOrWhiteSpace(err.Code))
        {
            return Microsoft.AspNetCore.Http.Results.Json(
                new { code = err.Code, error = err.Message, message = err.Message },
                statusCode: err.StatusCode);
        }

        return err.ToHttpResult();
    }
}
