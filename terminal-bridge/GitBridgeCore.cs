using System.Globalization;
using System.Text;

namespace LunaTerminalBridge;

internal sealed class GitBridgeCore(
    string workspaceDir,
    string worktreesDir,
    string homeDir,
    bool isHomeOverridden,
    string sshExecutable,
    BridgeGitRunner git,
    FilesystemBridgeCore fsCore,
    WorktreeBridgeCore worktreeCore)
{
    private const int MaxCommitMessageBytes = 64 * 1024;
    private const int MaxPrivateKeyBytes = 64 * 1024;
    private const int MaxPublicKeyBytes = 16 * 1024;
    private const int MaxCommandOutputChars = 16 * 1024;
    private const int SshTestTimeoutSeconds = 15;
    private const string ManagedSshBlockBegin = "# BEGIN LUNA MANAGED SSH CONFIG";
    private const string ManagedSshBlockEnd = "# END LUNA MANAGED SSH CONFIG";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _workspaceDir = workspaceDir;
    private readonly string _worktreesDir = worktreesDir;
    private readonly string _homeDir = homeDir;
    private readonly bool _isHomeOverridden = isHomeOverridden;
    private readonly string _sshExecutable = string.IsNullOrWhiteSpace(sshExecutable) ? "ssh" : sshExecutable.Trim();
    private readonly BridgeGitRunner _git = git;
    private readonly FilesystemBridgeCore _fsCore = fsCore;
    private readonly WorktreeBridgeCore _worktreeCore = worktreeCore;
    private readonly SemaphoreSlim _credentialsLock = new(1, 1);

    private string SshDirPath => Path.Combine(_homeDir, ".ssh");
    private string SshPrivateKeyPath => Path.Combine(SshDirPath, "id_ed25519");
    private string SshPublicKeyPath => Path.Combine(SshDirPath, "id_ed25519.pub");
    private string SshConfigPath => Path.Combine(SshDirPath, "config");

    // ─────────────────────────────────────────────────────────────────────────
    // Multi-repo Git Summary
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<BridgeWorktreeGitSummaryDto> GetWorktreeGitSummaryAsync(
        string? worktreeId,
        IReadOnlyList<string>? rootFolders,
        CancellationToken ct)
    {
        var resolvedWt = BridgePathSecurity.ResolveWorktreeRoot(_workspaceDir, _worktreesDir, worktreeId);
        await _git.EnsureGitAvailableAsync(resolvedWt.CanonicalRoot, ct);

        var repos = _fsCore.DiscoverGitReposInWorktree(resolvedWt.WorktreeId, resolvedWt.CanonicalRoot, rootFolders);
        var nestedRepoPathSet = new HashSet<string>(
            repos.Where(r => r.RepoPath != ".").Select(r => r.RepoPath),
            StringComparer.OrdinalIgnoreCase);

        var meta = string.Equals(resolvedWt.WorktreeId, "main", StringComparison.OrdinalIgnoreCase)
            ? null
            : _worktreeCore.TryLoadMetadata(resolvedWt.WorktreeId);

        using var throttle = new SemaphoreSlim(4, 4);
        var tasks = repos.Select(async repo =>
        {
            await throttle.WaitAsync(ct);
            try
            {
                return await InspectRepoSummaryAsync(repo, resolvedWt.WorktreeId, meta, nestedRepoPathSet, ct);
            }
            finally
            {
                throttle.Release();
            }
        }).ToArray();

        var summaries = await Task.WhenAll(tasks);

        var totalStaged = 0;
        var totalUnstaged = 0;
        var totalUntracked = 0;
        var totalConflicted = 0;
        foreach (var s in summaries)
        {
            totalStaged += s.StagedFiles.Count;
            totalUnstaged += s.UnstagedFiles.Count;
            totalUntracked += s.UntrackedFiles.Count;
            totalConflicted += s.ConflictedFiles.Count;
        }

        return new BridgeWorktreeGitSummaryDto(
            WorktreeId: resolvedWt.WorktreeId,
            WorktreePath: resolvedWt.DisplayRoot,
            TotalStagedFiles: totalStaged,
            TotalUnstagedFiles: totalUnstaged,
            TotalUntrackedFiles: totalUntracked,
            TotalConflictedFiles: totalConflicted,
            Repos: summaries);
    }

    private async Task<BridgeRepoGitSummaryDto> InspectRepoSummaryAsync(
        DiscoveredRepoEntry repo,
        string worktreeId,
        WorktreeMetadataRecord? meta,
        HashSet<string> nestedRepoPathSet,
        CancellationToken ct)
    {
        var hasCommits = await _git.HasValidHeadAsync(repo.FullPath, ct);
        var (branch, isDetached) = await GetBranchAndDetachedAsync(repo.FullPath, hasCommits, ct);

        var isMainWorktree = string.Equals(worktreeId, "main", StringComparison.OrdinalIgnoreCase);
        string? baseBranch = null;
        if (!isMainWorktree)
        {
            baseBranch = meta?.Repos
                .FirstOrDefault(r => string.Equals(r.RepoPath, repo.RepoPath, StringComparison.OrdinalIgnoreCase))
                ?.BaseBranch;
            if (string.IsNullOrWhiteSpace(baseBranch))
            {
                baseBranch = meta?.BaseBranch;
            }
            if (string.IsNullOrWhiteSpace(baseBranch))
            {
                if (await _git.RefExistsAsync(repo.FullPath, "refs/heads/main", ct))
                {
                    baseBranch = "main";
                }
                else if (await _git.RefExistsAsync(repo.FullPath, "refs/heads/master", ct))
                {
                    baseBranch = "master";
                }
            }
        }

        var originUrl = await _git.GetRemoteUrlAsync(repo.FullPath, "origin", ct);
        var hasRemote = !string.IsNullOrEmpty(originUrl);
        var upstreamBranch = await _git.GetUpstreamBranchAsync(repo.FullPath, ct);

        var aheadOrigin = 0;
        var behindOrigin = 0;
        if (hasCommits)
        {
            if (!string.IsNullOrEmpty(upstreamBranch))
            {
                (behindOrigin, aheadOrigin) = await _git.GetAheadBehindAsync(repo.FullPath, upstreamBranch, "HEAD", ct);
            }
            else if (hasRemote && !isDetached && await _git.RefExistsAsync(repo.FullPath, $"refs/remotes/origin/{branch}", ct))
            {
                (behindOrigin, aheadOrigin) = await _git.GetAheadBehindAsync(repo.FullPath, $"origin/{branch}", "HEAD", ct);
            }
        }

        var aheadBase = 0;
        var behindBase = 0;
        if (hasCommits
            && !string.IsNullOrEmpty(baseBranch)
            && !string.Equals(baseBranch, branch, StringComparison.Ordinal)
            && await _git.RefExistsAsync(repo.FullPath, $"refs/heads/{baseBranch}", ct))
        {
            (behindBase, aheadBase) = await _git.GetAheadBehindAsync(repo.FullPath, baseBranch, "HEAD", ct);
        }

        var rebaseInProgress = BridgeGitRunner.HasRebaseInProgress(repo.FullPath);
        var mergeInProgress = BridgeGitRunner.HasMergeInProgress(repo.FullPath);

        var gitUserName = await _git.GetConfigValueAsync(repo.FullPath, "user.name", ct);
        var gitUserEmail = await _git.GetConfigValueAsync(repo.FullPath, "user.email", ct);
        var hasGitIdentity = !string.IsNullOrWhiteSpace(gitUserName) && !string.IsNullOrWhiteSpace(gitUserEmail);

        var stagedFiles = new List<BridgeGitFileEntryDto>();
        var unstagedFiles = new List<BridgeGitFileEntryDto>();
        var untrackedFiles = new List<BridgeGitFileEntryDto>();
        var conflictedFiles = new List<BridgeGitFileEntryDto>();

        var statusRes = await _git.GetStatusPorcelainAsync(repo.FullPath, null, ct);
        if (statusRes.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(statusRes.Stderr) ? "git status failed" : statusRes.Stderr.Trim();
            return new BridgeRepoGitSummaryDto(
                RepoPath: repo.RepoPath,
                Name: repo.Name,
                Branch: branch,
                BaseBranch: baseBranch,
                IsDetached: isDetached,
                HasCommits: hasCommits,
                HasRemote: hasRemote,
                OriginUrl: originUrl,
                UpstreamBranch: upstreamBranch,
                AheadOrigin: aheadOrigin,
                BehindOrigin: behindOrigin,
                AheadBase: aheadBase,
                BehindBase: behindBase,
                RebaseInProgress: rebaseInProgress,
                MergeInProgress: mergeInProgress,
                HasGitIdentity: hasGitIdentity,
                GitUserName: gitUserName,
                GitUserEmail: gitUserEmail,
                StagedFiles: stagedFiles,
                UnstagedFiles: unstagedFiles,
                UntrackedFiles: untrackedFiles,
                ConflictedFiles: conflictedFiles,
                Error: err);
        }

        var entries = BridgeGitRunner.ParsePorcelainV1Detailed(statusRes.Stdout);
        foreach (var entry in entries)
        {
            if (repo.RepoPath == ".")
            {
                var trimmedDir = entry.NormalizedPath.TrimEnd('/');
                if (nestedRepoPathSet.Contains(trimmedDir))
                {
                    continue;
                }
            }

            var wtRelPath = repo.RepoPath == "."
                ? entry.NormalizedPath
                : $"{repo.RepoPath}/{entry.NormalizedPath}";

            var dto = new BridgeGitFileEntryDto(
                Path: wtRelPath,
                RepoRelPath: entry.NormalizedPath,
                IndexStatus: entry.IndexStatus.ToString(),
                WorkTreeStatus: entry.WorkTreeStatus.ToString(),
                Code: entry.Code,
                IsStaged: entry.IsStaged,
                IsUnstaged: entry.IsUnstaged,
                IsUntracked: entry.IsUntracked,
                IsConflicted: entry.IsConflicted,
                OrigRepoRelPath: entry.OrigPath);

            if (entry.IsStaged) stagedFiles.Add(dto);
            if (entry.IsUnstaged) unstagedFiles.Add(dto);
            if (entry.IsUntracked) untrackedFiles.Add(dto);
            if (entry.IsConflicted) conflictedFiles.Add(dto);
        }

        return new BridgeRepoGitSummaryDto(
            RepoPath: repo.RepoPath,
            Name: repo.Name,
            Branch: branch,
            BaseBranch: baseBranch,
            IsDetached: isDetached,
            HasCommits: hasCommits,
            HasRemote: hasRemote,
            OriginUrl: originUrl,
            UpstreamBranch: upstreamBranch,
            AheadOrigin: aheadOrigin,
            BehindOrigin: behindOrigin,
            AheadBase: aheadBase,
            BehindBase: behindBase,
            RebaseInProgress: rebaseInProgress,
            MergeInProgress: mergeInProgress,
            HasGitIdentity: hasGitIdentity,
            GitUserName: gitUserName,
            GitUserEmail: gitUserEmail,
            StagedFiles: stagedFiles,
            UnstagedFiles: unstagedFiles,
            UntrackedFiles: untrackedFiles,
            ConflictedFiles: conflictedFiles,
            Error: null);
    }

    private async Task<BridgeRepoGitSummaryDto> InspectSingleTargetRepoSummaryAsync(
        ResolvedWorktreeRoot resolvedWt,
        string canonicalRepoPath,
        string repoFullPath,
        CancellationToken ct)
    {
        HashSet<string> nestedSet;
        if (canonicalRepoPath == ".")
        {
            var discovered = _fsCore.DiscoverGitReposInWorktree(resolvedWt.WorktreeId, resolvedWt.CanonicalRoot, null);
            nestedSet = new HashSet<string>(
                discovered.Where(r => r.RepoPath != ".").Select(r => r.RepoPath),
                StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            nestedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var meta = string.Equals(resolvedWt.WorktreeId, "main", StringComparison.OrdinalIgnoreCase)
            ? null
            : _worktreeCore.TryLoadMetadata(resolvedWt.WorktreeId);

        var parentFolder = canonicalRepoPath.Contains('/')
            ? canonicalRepoPath[..canonicalRepoPath.IndexOf('/')]
            : null;
        var entry = new DiscoveredRepoEntry(canonicalRepoPath, repoFullPath, Path.GetFileName(repoFullPath), parentFolder);
        return await InspectRepoSummaryAsync(entry, resolvedWt.WorktreeId, meta, nestedSet, ct);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Stage & Unstage
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<BridgeGitStageResponseDto> StageAsync(
        string worktreeId,
        BridgeGitStageRequest req,
        CancellationToken ct)
    {
        var (resolvedWt, canonicalRepoPath, repoFullPath) = ResolveTargetRepo(worktreeId, req.RepoPath);
        List<string>? validatedPaths = req.All
            ? null
            : NormalizeAndValidateRepoPaths(repoFullPath, canonicalRepoPath, req.Paths);

        var sem = _worktreeCore.GetWorktreeLock(resolvedWt.WorktreeId);
        await sem.WaitAsync(ct);
        try
        {
            await _git.EnsureGitAvailableAsync(repoFullPath, ct);

            var args = new List<string> { "add", "-A", "--" };
            if (req.All)
            {
                args.Add(".");
            }
            else
            {
                args.AddRange(validatedPaths!);
            }

            var res = await _git.RunAsync(repoFullPath, args, BridgeGitRunner.DefaultWriteTimeoutSeconds, null, ct);
            if (res.ExitCode != 0)
            {
                throw new BridgeException(409, FormatGitError("Failed to stage changes", res), "git_stage_failed");
            }

            var repoSummary = await InspectSingleTargetRepoSummaryAsync(resolvedWt, canonicalRepoPath, repoFullPath, ct);
            return new BridgeGitStageResponseDto(Ok: true, RepoPath: canonicalRepoPath, Repo: repoSummary);
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task<BridgeGitStageResponseDto> UnstageAsync(
        string worktreeId,
        BridgeGitStageRequest req,
        CancellationToken ct)
    {
        var (resolvedWt, canonicalRepoPath, repoFullPath) = ResolveTargetRepo(worktreeId, req.RepoPath);
        List<string>? validatedPaths = req.All
            ? null
            : NormalizeAndValidateRepoPaths(repoFullPath, canonicalRepoPath, req.Paths);

        var sem = _worktreeCore.GetWorktreeLock(resolvedWt.WorktreeId);
        await sem.WaitAsync(ct);
        try
        {
            await _git.EnsureGitAvailableAsync(repoFullPath, ct);
            var hasHead = await _git.HasValidHeadAsync(repoFullPath, ct);

            GitRunResult res;
            if (hasHead)
            {
                if (req.All)
                {
                    res = await _git.RunAsync(repoFullPath, ["reset", "HEAD"], BridgeGitRunner.DefaultWriteTimeoutSeconds, null, ct);
                }
                else
                {
                    var expandedPaths = await ExpandRenamedPathsForUnstageAsync(repoFullPath, validatedPaths!, ct);
                    var args = new List<string>(expandedPaths.Count + 3) { "reset", "HEAD", "--" };
                    args.AddRange(expandedPaths);
                    res = await _git.RunAsync(repoFullPath, args, BridgeGitRunner.DefaultWriteTimeoutSeconds, null, ct);
                }
            }
            else
            {
                if (req.All)
                {
                    res = await _git.RunAsync(
                        repoFullPath,
                        ["rm", "--cached", "-r", "--ignore-unmatch", "."],
                        BridgeGitRunner.DefaultWriteTimeoutSeconds,
                        null,
                        ct);
                }
                else
                {
                    var args = new List<string>(validatedPaths!.Count + 5) { "rm", "--cached", "-r", "--ignore-unmatch", "--" };
                    args.AddRange(validatedPaths);
                    res = await _git.RunAsync(repoFullPath, args, BridgeGitRunner.DefaultWriteTimeoutSeconds, null, ct);
                }
            }

            if (res.ExitCode != 0)
            {
                throw new BridgeException(409, FormatGitError("Failed to unstage changes", res), "git_unstage_failed");
            }

            var repoSummary = await InspectSingleTargetRepoSummaryAsync(resolvedWt, canonicalRepoPath, repoFullPath, ct);
            return new BridgeGitStageResponseDto(Ok: true, RepoPath: canonicalRepoPath, Repo: repoSummary);
        }
        finally
        {
            sem.Release();
        }
    }

    private async Task<List<string>> ExpandRenamedPathsForUnstageAsync(
        string repoFullPath,
        List<string> validatedPaths,
        CancellationToken ct)
    {
        var result = new List<string>(validatedPaths.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in validatedPaths)
        {
            if (seen.Add(p)) result.Add(p);
        }

        var statusRes = await _git.GetStatusPorcelainAsync(repoFullPath, null, ct);
        if (statusRes.ExitCode != 0) return result;

        var entries = BridgeGitRunner.ParsePorcelainV1Detailed(statusRes.Stdout);
        foreach (var entry in entries)
        {
            if (!entry.IsStaged || string.IsNullOrEmpty(entry.OrigPath)) continue;
            if (!seen.Contains(entry.NormalizedPath) && !seen.Contains(entry.OrigPath)) continue;

            foreach (var extra in new[] { entry.OrigPath, entry.NormalizedPath })
            {
                if (seen.Contains(extra)) continue;
                try
                {
                    var safe = BridgePathSecurity.ResolveSafeWorktreePath(repoFullPath, extra, allowEmpty: false);
                    BridgePathSecurity.EnsureNotGitMetadataPath(repoFullPath, safe);
                    var rel = BridgePathSecurity.ToRelativePosixPath(repoFullPath, safe);
                    if (seen.Add(rel)) result.Add(rel);
                }
                catch
                {
                    // Skip unsafe paths
                }
            }
        }

        return result;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Commit
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<BridgeGitCommitResponseDto> CommitAsync(
        string worktreeId,
        BridgeGitCommitRequest req,
        CancellationToken ct)
    {
        if (req.Message is null)
        {
            throw new BridgeException(400, "Commit message is required.", "empty_commit_message");
        }

        if (req.Message.Contains('\0'))
        {
            throw new BridgeException(400, "Commit message contains invalid null characters.", "invalid_commit_message");
        }

        if (Encoding.UTF8.GetByteCount(req.Message) > MaxCommitMessageBytes)
        {
            throw new BridgeException(400, $"Commit message exceeds maximum length of {MaxCommitMessageBytes} bytes.", "invalid_commit_message");
        }

        var normalizedMessage = req.Message
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        if (normalizedMessage.Length == 0)
        {
            throw new BridgeException(400, "Commit message cannot be empty.", "empty_commit_message");
        }

        var (resolvedWt, canonicalRepoPath, repoFullPath) = ResolveTargetRepo(worktreeId, req.RepoPath);

        var sem = _worktreeCore.GetWorktreeLock(resolvedWt.WorktreeId);
        await sem.WaitAsync(ct);
        try
        {
            await _git.EnsureGitAvailableAsync(repoFullPath, ct);

            var statusRes = await _git.GetStatusPorcelainAsync(repoFullPath, null, ct);
            if (statusRes.ExitCode == 0)
            {
                var entries = BridgeGitRunner.ParsePorcelainV1Detailed(statusRes.Stdout);
                if (entries.Any(e => e.IsConflicted))
                {
                    throw new BridgeException(409, "Cannot commit while unresolved merge conflicts exist.", "unresolved_conflicts");
                }
            }

            var userName = await _git.GetConfigValueAsync(repoFullPath, "user.name", ct);
            var userEmail = await _git.GetConfigValueAsync(repoFullPath, "user.email", ct);
            if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(userEmail))
            {
                throw new BridgeException(409, "Git author identity (user.name and user.email) is not configured.", "git_identity_missing");
            }

            var hasHead = await _git.HasValidHeadAsync(repoFullPath, ct);
            if (req.Amend)
            {
                if (!hasHead)
                {
                    throw new BridgeException(409, "Cannot amend because the repository has no commits yet.", "no_commits_to_amend");
                }
            }
            else
            {
                var stagedCheck = await _git.RunAsync(
                    repoFullPath,
                    ["diff", "--cached", "--name-only"],
                    BridgeGitRunner.DefaultReadTimeoutSeconds,
                    null,
                    ct);
                if (stagedCheck.ExitCode != 0 || string.IsNullOrWhiteSpace(stagedCheck.Stdout))
                {
                    throw new BridgeException(409, "No staged changes to commit.", "nothing_staged");
                }
            }

            string[] commitArgs = req.Amend
                ? ["commit", "--amend", "-m", normalizedMessage]
                : ["commit", "-m", normalizedMessage];

            var commitRes = await _git.RunAsync(repoFullPath, commitArgs, BridgeGitRunner.DefaultWriteTimeoutSeconds, null, ct);
            if (commitRes.ExitCode != 0)
            {
                throw new BridgeException(409, FormatGitError("Git commit failed", commitRes), "git_commit_failed");
            }

            var commitSha = await _git.GetHeadShaAsync(repoFullPath, ct) ?? string.Empty;
            var shortSha = commitSha.Length >= 7 ? commitSha[..7] : commitSha;
            var branch = await _git.GetCurrentBranchAsync(repoFullPath, ct) ?? "HEAD";
            var nlIdx = normalizedMessage.IndexOf('\n');
            var subject = (nlIdx >= 0 ? normalizedMessage[..nlIdx] : normalizedMessage).Trim();
            var filesChanged = await _git.GetCommitChangedFileCountAsync(repoFullPath, "HEAD", ct);

            return new BridgeGitCommitResponseDto(
                Ok: true,
                RepoPath: canonicalRepoPath,
                Branch: branch,
                CommitSha: commitSha,
                ShortSha: shortSha,
                Subject: subject,
                FilesChanged: filesChanged);
        }
        finally
        {
            sem.Release();
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Fetch, Safe Auto-Abort Rebase & Push
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<(int StatusCode, BridgeGitFetchResponseDto Response)> FetchAsync(
        string worktreeId,
        BridgeGitFetchRequest req,
        CancellationToken ct)
    {
        var remote = string.IsNullOrWhiteSpace(req.Remote) ? "origin" : req.Remote.Trim();
        if (!TerminalTextPatterns.IsValidGitRemoteName(remote))
        {
            throw new BridgeException(400, $"Invalid Git remote name \"{req.Remote}\".", "invalid_remote_name");
        }

        var (resolvedWt, canonicalRepoPath, repoFullPath) = ResolveTargetRepo(worktreeId, req.RepoPath);

        var sem = _worktreeCore.GetWorktreeLock(resolvedWt.WorktreeId);
        await sem.WaitAsync(ct);
        try
        {
            await _git.EnsureGitAvailableAsync(repoFullPath, ct);

            var remoteUrl = await _git.GetRemoteUrlAsync(repoFullPath, remote, ct);
            if (string.IsNullOrEmpty(remoteUrl))
            {
                return (409, new BridgeGitFetchResponseDto(
                    Ok: false,
                    RepoPath: canonicalRepoPath,
                    Remote: remote,
                    UpstreamBranch: null,
                    AheadOrigin: 0,
                    BehindOrigin: 0,
                    Output: string.Empty,
                    Code: "no_remote",
                    Message: $"Remote \"{remote}\" is not configured for repository \"{canonicalRepoPath}\"."));
            }

            string[] args = req.Prune
                ? ["fetch", "--prune", "--", remote]
                : ["fetch", "--", remote];

            var env = BuildNetworkGitEnv();
            var fetchRes = await _git.RunAsync(repoFullPath, args, BridgeGitRunner.DefaultNetworkTimeoutSeconds, env, ct);
            var combined = CombineOutput(fetchRes);
            var bounded = BoundOutput(combined);

            var (upstreamBranch, aheadOrigin, behindOrigin) = await ComputeOriginAheadBehindAsync(repoFullPath, remote, ct);

            if (fetchRes.ExitCode != 0)
            {
                var (statusCode, code) = ClassifyNetworkGitError(combined, isPush: false, defaultCode: "fetch_failed");
                return (statusCode, new BridgeGitFetchResponseDto(
                    Ok: false,
                    RepoPath: canonicalRepoPath,
                    Remote: remote,
                    UpstreamBranch: upstreamBranch,
                    AheadOrigin: aheadOrigin,
                    BehindOrigin: behindOrigin,
                    Output: bounded,
                    Code: code,
                    Message: FirstNonEmptyLine(combined, $"Failed to fetch from remote \"{remote}\".")));
            }

            return (200, new BridgeGitFetchResponseDto(
                Ok: true,
                RepoPath: canonicalRepoPath,
                Remote: remote,
                UpstreamBranch: upstreamBranch,
                AheadOrigin: aheadOrigin,
                BehindOrigin: behindOrigin,
                Output: bounded));
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task<(int StatusCode, BridgeGitRebaseResponseDto Response)> RebaseAsync(
        string worktreeId,
        BridgeGitRebaseRequest req,
        CancellationToken ct)
    {
        if (!TerminalTextPatterns.IsValidGitBranchName(req.TargetRef))
        {
            throw new BridgeException(400, $"Invalid rebase target ref \"{req.TargetRef}\".", "invalid_target_ref");
        }
        var targetRef = req.TargetRef.Trim();

        var (resolvedWt, canonicalRepoPath, repoFullPath) = ResolveTargetRepo(worktreeId, req.RepoPath);

        var sem = _worktreeCore.GetWorktreeLock(resolvedWt.WorktreeId);
        await sem.WaitAsync(ct);
        try
        {
            await _git.EnsureGitAvailableAsync(repoFullPath, ct);

            var branch = await _git.GetCurrentBranchAsync(repoFullPath, ct) ?? "HEAD";
            var previousHeadSha = await _git.GetHeadShaAsync(repoFullPath, ct);

            if (BridgeGitRunner.HasRebaseInProgress(repoFullPath))
            {
                return (409, new BridgeGitRebaseResponseDto(
                    Ok: false,
                    RepoPath: canonicalRepoPath,
                    Branch: branch,
                    TargetRef: targetRef,
                    PreviousHeadSha: previousHeadSha,
                    NewHeadSha: previousHeadSha,
                    Aborted: false,
                    Code: "rebase_in_progress",
                    Message: "A rebase is already in progress in this repository.",
                    ConflictFiles: []));
            }

            if (BridgeGitRunner.HasMergeInProgress(repoFullPath))
            {
                return (409, new BridgeGitRebaseResponseDto(
                    Ok: false,
                    RepoPath: canonicalRepoPath,
                    Branch: branch,
                    TargetRef: targetRef,
                    PreviousHeadSha: previousHeadSha,
                    NewHeadSha: previousHeadSha,
                    Aborted: false,
                    Code: "merge_in_progress",
                    Message: "A merge is in progress in this repository.",
                    ConflictFiles: []));
            }

            if (string.IsNullOrEmpty(previousHeadSha))
            {
                return (409, new BridgeGitRebaseResponseDto(
                    Ok: false,
                    RepoPath: canonicalRepoPath,
                    Branch: branch,
                    TargetRef: targetRef,
                    PreviousHeadSha: null,
                    NewHeadSha: null,
                    Aborted: false,
                    Code: "unborn_head",
                    Message: "Cannot rebase a repository with no commits yet.",
                    ConflictFiles: []));
            }

            // Require clean tracked working tree before rebasing
            var statusRes = await _git.GetStatusPorcelainAsync(repoFullPath, null, ct);
            if (statusRes.ExitCode == 0)
            {
                HashSet<string>? nestedSet = null;
                if (canonicalRepoPath == ".")
                {
                    var discovered = _fsCore.DiscoverGitReposInWorktree(resolvedWt.WorktreeId, resolvedWt.CanonicalRoot, null);
                    nestedSet = new HashSet<string>(
                        discovered.Where(r => r.RepoPath != ".").Select(r => r.RepoPath),
                        StringComparer.OrdinalIgnoreCase);
                }

                var entries = BridgeGitRunner.ParsePorcelainV1Detailed(statusRes.Stdout);
                var hasTrackedDirty = entries.Any(e =>
                {
                    if (nestedSet is not null && nestedSet.Contains(e.NormalizedPath.TrimEnd('/')))
                    {
                        return false;
                    }
                    return e.IsStaged || e.IsUnstaged || e.IsConflicted;
                });

                if (hasTrackedDirty)
                {
                    return (409, new BridgeGitRebaseResponseDto(
                        Ok: false,
                        RepoPath: canonicalRepoPath,
                        Branch: branch,
                        TargetRef: targetRef,
                        PreviousHeadSha: previousHeadSha,
                        NewHeadSha: previousHeadSha,
                        Aborted: false,
                        Code: "rebase_dirty",
                        Message: "Working tree has uncommitted tracked changes. Commit or stash changes before rebasing.",
                        ConflictFiles: []));
                }
            }

            // Optional pre-rebase fetch
            if (req.FetchFirst)
            {
                var remoteToFetch = await ResolveFetchRemoteForRefAsync(repoFullPath, targetRef, ct);
                if (!string.IsNullOrEmpty(remoteToFetch))
                {
                    var fetchEnv = BuildNetworkGitEnv();
                    var fetchRes = await _git.RunAsync(
                        repoFullPath,
                        ["fetch", "--prune", "--", remoteToFetch],
                        BridgeGitRunner.DefaultNetworkTimeoutSeconds,
                        fetchEnv,
                        ct);
                    if (fetchRes.ExitCode != 0)
                    {
                        var fetchCombined = CombineOutput(fetchRes);
                        var (statusCode, code) = ClassifyNetworkGitError(fetchCombined, isPush: false, defaultCode: "rebase_failed");
                        return (statusCode, new BridgeGitRebaseResponseDto(
                            Ok: false,
                            RepoPath: canonicalRepoPath,
                            Branch: branch,
                            TargetRef: targetRef,
                            PreviousHeadSha: previousHeadSha,
                            NewHeadSha: previousHeadSha,
                            Aborted: false,
                            Code: code,
                            Message: FirstNonEmptyLine(fetchCombined, $"Failed to fetch remote \"{remoteToFetch}\" before rebase."),
                            ConflictFiles: [],
                            Output: BoundOutput(fetchCombined)));
                    }
                }
            }

            // Verify target ref resolves to a commit
            var verifyRes = await _git.RunAsync(
                repoFullPath,
                ["rev-parse", "--verify", "--quiet", $"{targetRef}^{{commit}}"],
                BridgeGitRunner.DefaultReadTimeoutSeconds,
                null,
                ct);
            if (verifyRes.ExitCode != 0)
            {
                return (409, new BridgeGitRebaseResponseDto(
                    Ok: false,
                    RepoPath: canonicalRepoPath,
                    Branch: branch,
                    TargetRef: targetRef,
                    PreviousHeadSha: previousHeadSha,
                    NewHeadSha: previousHeadSha,
                    Aborted: false,
                    Code: "target_ref_not_found",
                    Message: $"Target ref \"{targetRef}\" was not found in repository \"{canonicalRepoPath}\".",
                    ConflictFiles: []));
            }

            var rebaseEnv = BuildNetworkGitEnv() ?? new Dictionary<string, string>(StringComparer.Ordinal);
            rebaseEnv["GIT_EDITOR"] = "true";

            GitRunResult rebaseRes;
            try
            {
                rebaseRes = await _git.RunAsync(
                    repoFullPath,
                    ["rebase", "--", targetRef],
                    BridgeGitRunner.DefaultNetworkTimeoutSeconds,
                    rebaseEnv,
                    ct);
            }
            catch
            {
                // Even if client disconnected or command timed out mid-rebase, guarantee clean auto-abort.
                if (BridgeGitRunner.HasRebaseInProgress(repoFullPath))
                {
                    try
                    {
                        await _git.RunAsync(repoFullPath, ["rebase", "--abort"], BridgeGitRunner.DefaultWriteTimeoutSeconds, null, CancellationToken.None);
                    }
                    catch
                    {
                        // Best effort
                    }
                }
                throw;
            }

            var combined = CombineOutput(rebaseRes);
            var bounded = BoundOutput(combined);

            if (rebaseRes.ExitCode == 0)
            {
                var newHeadSha = await _git.GetHeadShaAsync(repoFullPath, ct);
                return (200, new BridgeGitRebaseResponseDto(
                    Ok: true,
                    RepoPath: canonicalRepoPath,
                    Branch: branch,
                    TargetRef: targetRef,
                    PreviousHeadSha: previousHeadSha,
                    NewHeadSha: newHeadSha,
                    Aborted: false,
                    Code: null,
                    Message: $"Rebased \"{branch}\" onto \"{targetRef}\".",
                    ConflictFiles: [],
                    Output: bounded));
            }

            // Rebase failed: collect conflicts and IMMEDIATELY auto-abort (uncancellable)
            var conflictFiles = await CollectRebaseConflictFilesAsync(repoFullPath);
            var aborted = false;
            if (BridgeGitRunner.HasRebaseInProgress(repoFullPath))
            {
                await _git.RunAsync(
                    repoFullPath,
                    ["rebase", "--abort"],
                    BridgeGitRunner.DefaultWriteTimeoutSeconds,
                    null,
                    CancellationToken.None);
                aborted = !BridgeGitRunner.HasRebaseInProgress(repoFullPath);
            }

            var currentHeadSha = await _git.GetHeadShaAsync(repoFullPath, CancellationToken.None);
            var codeResult = conflictFiles.Count > 0 ? "rebase_conflict" : "rebase_failed";
            var msg = conflictFiles.Count > 0
                ? $"Rebase onto \"{targetRef}\" conflicted in {conflictFiles.Count} file(s) and was automatically aborted."
                : FirstNonEmptyLine(combined, $"Rebase onto \"{targetRef}\" failed.");

            return (409, new BridgeGitRebaseResponseDto(
                Ok: false,
                RepoPath: canonicalRepoPath,
                Branch: branch,
                TargetRef: targetRef,
                PreviousHeadSha: previousHeadSha,
                NewHeadSha: currentHeadSha,
                Aborted: aborted,
                Code: codeResult,
                Message: msg,
                ConflictFiles: conflictFiles,
                Output: bounded));
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task<(int StatusCode, BridgeGitPushResponseDto Response)> PushAsync(
        string worktreeId,
        BridgeGitPushRequest req,
        CancellationToken ct)
    {
        var remote = string.IsNullOrWhiteSpace(req.Remote) ? "origin" : req.Remote.Trim();
        if (!TerminalTextPatterns.IsValidGitRemoteName(remote))
        {
            throw new BridgeException(400, $"Invalid Git remote name \"{req.Remote}\".", "invalid_remote_name");
        }

        string? requestedBranch = null;
        if (!string.IsNullOrWhiteSpace(req.Branch))
        {
            requestedBranch = req.Branch.Trim();
            if (!TerminalTextPatterns.IsValidGitBranchName(requestedBranch))
            {
                throw new BridgeException(400, $"Invalid Git branch name \"{req.Branch}\".", "invalid_branch_name");
            }
        }

        var (resolvedWt, canonicalRepoPath, repoFullPath) = ResolveTargetRepo(worktreeId, req.RepoPath);

        var sem = _worktreeCore.GetWorktreeLock(resolvedWt.WorktreeId);
        await sem.WaitAsync(ct);
        try
        {
            await _git.EnsureGitAvailableAsync(repoFullPath, ct);

            var remoteUrl = await _git.GetRemoteUrlAsync(repoFullPath, remote, ct);
            if (string.IsNullOrEmpty(remoteUrl))
            {
                return (409, new BridgeGitPushResponseDto(
                    Ok: false,
                    RepoPath: canonicalRepoPath,
                    Remote: remote,
                    Branch: requestedBranch ?? string.Empty,
                    SetUpstreamApplied: false,
                    ForceWithLeaseApplied: false,
                    Code: "no_remote",
                    Message: $"Remote \"{remote}\" is not configured for repository \"{canonicalRepoPath}\"."));
            }

            if (!await _git.HasValidHeadAsync(repoFullPath, ct))
            {
                return (409, new BridgeGitPushResponseDto(
                    Ok: false,
                    RepoPath: canonicalRepoPath,
                    Remote: remote,
                    Branch: requestedBranch ?? string.Empty,
                    SetUpstreamApplied: false,
                    ForceWithLeaseApplied: false,
                    Code: "unborn_head",
                    Message: "Cannot push a repository with no commits yet."));
            }

            string branch;
            if (requestedBranch is not null)
            {
                branch = requestedBranch;
            }
            else
            {
                var sym = await _git.RunAsync(repoFullPath, ["symbolic-ref", "--short", "HEAD"], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
                if (sym.ExitCode != 0 || string.IsNullOrWhiteSpace(sym.Stdout))
                {
                    return (409, new BridgeGitPushResponseDto(
                        Ok: false,
                        RepoPath: canonicalRepoPath,
                        Remote: remote,
                        Branch: "HEAD",
                        SetUpstreamApplied: false,
                        ForceWithLeaseApplied: false,
                        Code: "detached_head",
                        Message: "Cannot push from a detached HEAD without specifying a branch."));
                }
                branch = sym.Stdout.Trim();
            }

            var upstream = await _git.GetUpstreamBranchAsync(repoFullPath, ct, requestedBranch);
            var applySetUpstream = req.SetUpstream && string.IsNullOrEmpty(upstream);

            // Never allow blind --force / -f; only explicit --force-with-lease
            var args = new List<string> { "push" };
            if (applySetUpstream) args.Add("-u");
            if (req.ForceWithLease) args.Add("--force-with-lease");
            args.Add("--");
            args.Add(remote);
            args.Add(branch);

            var env = BuildNetworkGitEnv();
            var pushRes = await _git.RunAsync(repoFullPath, args, BridgeGitRunner.DefaultNetworkTimeoutSeconds, env, ct);
            var combined = CombineOutput(pushRes);
            var bounded = BoundOutput(combined);

            if (pushRes.ExitCode == 0)
            {
                return (200, new BridgeGitPushResponseDto(
                    Ok: true,
                    RepoPath: canonicalRepoPath,
                    Remote: remote,
                    Branch: branch,
                    SetUpstreamApplied: applySetUpstream,
                    ForceWithLeaseApplied: req.ForceWithLease,
                    Code: null,
                    Message: $"Pushed \"{branch}\" to \"{remote}\".",
                    Output: bounded));
            }

            var (statusCode, code) = ClassifyNetworkGitError(combined, isPush: true, defaultCode: "push_failed");
            return (statusCode, new BridgeGitPushResponseDto(
                Ok: false,
                RepoPath: canonicalRepoPath,
                Remote: remote,
                Branch: branch,
                SetUpstreamApplied: false,
                ForceWithLeaseApplied: false,
                Code: code,
                Message: FirstNonEmptyLine(combined, $"Failed to push \"{branch}\" to \"{remote}\"."),
                Output: bounded));
        }
        finally
        {
            sem.Release();
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Live Git Identity & SSH Credentials (/git/*)
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<BridgeGitIdentityResponseDto> SetGitIdentityAsync(
        BridgeGitIdentityRequest req,
        CancellationToken ct)
    {
        if (ContainsControlChars(req.UserName) || ContainsControlChars(req.UserEmail))
        {
            throw new BridgeException(400, "Git identity values must not contain control characters.", "invalid_git_identity");
        }

        var userName = string.IsNullOrWhiteSpace(req.UserName) ? null : req.UserName.Trim();
        var userEmail = string.IsNullOrWhiteSpace(req.UserEmail) ? null : req.UserEmail.Trim();

        if (userName is not null && userName.Length > 120)
        {
            throw new BridgeException(400, "Git user.name exceeds maximum length of 120 characters.", "invalid_git_identity");
        }

        if (userEmail is not null && !IsValidGitEmail(userEmail))
        {
            throw new BridgeException(400, "Git user.email is not a valid email address.", "invalid_git_identity");
        }

        await _credentialsLock.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(_homeDir);
            await _git.EnsureGitAvailableAsync(_workspaceDir, ct);

            await ApplyGlobalGitConfigAsync("user.name", userName, ct);
            await ApplyGlobalGitConfigAsync("user.email", userEmail, ct);

            return new BridgeGitIdentityResponseDto(Ok: true, UserName: userName, UserEmail: userEmail);
        }
        finally
        {
            _credentialsLock.Release();
        }
    }

    public async Task<BridgeSshKeyStatusResponseDto> InstallSshKeyAsync(
        BridgeSshKeyInstallRequest req,
        CancellationToken ct)
    {
        var beginIdx = req.PrivateKeyPem?.IndexOf("-----BEGIN ", StringComparison.Ordinal) ?? -1;
        var endIdx = req.PrivateKeyPem?.IndexOf("-----END ", StringComparison.Ordinal) ?? -1;
        if (string.IsNullOrWhiteSpace(req.PrivateKeyPem)
            || req.PrivateKeyPem.Contains('\0')
            || Encoding.UTF8.GetByteCount(req.PrivateKeyPem) > MaxPrivateKeyBytes
            || beginIdx < 0
            || endIdx <= beginIdx)
        {
            throw new BridgeException(400, "Invalid SSH private key PEM.", "invalid_ssh_key");
        }

        var normalizedPrivateKey = req.PrivateKeyPem
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd('\n') + "\n";

        string? normalizedPublicKey = null;
        if (!string.IsNullOrWhiteSpace(req.PublicKey))
        {
            if (req.PublicKey.Contains('\r')
                || req.PublicKey.Contains('\n')
                || req.PublicKey.Contains('\0')
                || Encoding.UTF8.GetByteCount(req.PublicKey) > MaxPublicKeyBytes)
            {
                throw new BridgeException(400, "Invalid SSH public key.", "invalid_ssh_key");
            }
            normalizedPublicKey = req.PublicKey.Trim() + "\n";
        }

        var policy = string.IsNullOrWhiteSpace(req.StrictHostKeyChecking)
            ? "accept-new"
            : req.StrictHostKeyChecking.Trim().ToLowerInvariant();
        if (policy is not ("accept-new" or "yes"))
        {
            throw new BridgeException(
                400,
                $"Invalid StrictHostKeyChecking policy \"{req.StrictHostKeyChecking}\". Expected \"accept-new\" or \"yes\".",
                "invalid_host_key_policy");
        }

        await _credentialsLock.WaitAsync(ct);
        try
        {
            EnsureSecureSshDirectory();

            var privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var publicMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

            await WriteFileAtomicallyWithModeAsync(SshPrivateKeyPath, normalizedPrivateKey, privateMode, ct);

            if (normalizedPublicKey is not null)
            {
                await WriteFileAtomicallyWithModeAsync(SshPublicKeyPath, normalizedPublicKey, publicMode, ct);
            }
            else if (File.Exists(SshPublicKeyPath))
            {
                File.Delete(SshPublicKeyPath);
            }

            var existingConfig = File.Exists(SshConfigPath)
                ? await File.ReadAllTextAsync(SshConfigPath, Utf8NoBom, ct)
                : string.Empty;

            var updatedConfig = UpsertManagedSshConfigBlock(existingConfig, SshPrivateKeyPath, policy);
            await WriteFileAtomicallyWithModeAsync(SshConfigPath, updatedConfig, privateMode, ct);

            return new BridgeSshKeyStatusResponseDto(
                Ok: true,
                Installed: true,
                KeyPath: SshPrivateKeyPath,
                ConfigPath: SshConfigPath,
                StrictHostKeyChecking: policy);
        }
        finally
        {
            _credentialsLock.Release();
        }
    }

    public async Task<OkResponse> DeleteSshKeyAsync(CancellationToken ct)
    {
        await _credentialsLock.WaitAsync(ct);
        try
        {
            if (File.Exists(SshPrivateKeyPath))
            {
                File.Delete(SshPrivateKeyPath);
            }

            if (File.Exists(SshPublicKeyPath))
            {
                File.Delete(SshPublicKeyPath);
            }

            if (File.Exists(SshConfigPath))
            {
                var existing = await File.ReadAllTextAsync(SshConfigPath, Utf8NoBom, ct);
                var stripped = RemoveManagedSshConfigBlock(existing);
                if (string.IsNullOrWhiteSpace(stripped))
                {
                    File.Delete(SshConfigPath);
                }
                else
                {
                    var privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    await WriteFileAtomicallyWithModeAsync(SshConfigPath, stripped, privateMode, ct);
                }
            }

            return new OkResponse(true);
        }
        finally
        {
            _credentialsLock.Release();
        }
    }

    public async Task<BridgeSshTestResponseDto> TestSshConnectionAsync(
        BridgeSshTestRequest req,
        CancellationToken ct)
    {
        var rawHost = string.IsNullOrWhiteSpace(req.Host) ? "github.com" : req.Host;
        if (!TerminalTextPatterns.IsValidSshHost(rawHost))
        {
            throw new BridgeException(400, $"Invalid SSH host \"{req.Host}\".", "invalid_ssh_host");
        }
        var host = rawHost.Trim().ToLowerInvariant();

        if (req.Port < 1 || req.Port > 65535)
        {
            throw new BridgeException(400, $"Invalid SSH port {req.Port}. Expected 1..65535.", "invalid_ssh_port");
        }

        var args = new List<string>();
        if (File.Exists(SshConfigPath))
        {
            args.Add("-F");
            args.Add(SshConfigPath);
        }
        args.Add("-T");
        args.Add("-o");
        args.Add("BatchMode=yes");
        args.Add("-o");
        args.Add("ConnectTimeout=10");
        args.Add("-p");
        args.Add(req.Port.ToString(CultureInfo.InvariantCulture));
        args.Add("--");
        args.Add($"git@{host}");

        Dictionary<string, string>? env = null;
        if (_isHomeOverridden)
        {
            env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["HOME"] = _homeDir
            };
        }

        var res = await _git.RunProcessAsync(
            executable: _sshExecutable,
            workingDirectory: _workspaceDir,
            args: args,
            timeoutSeconds: SshTestTimeoutSeconds,
            envOverrides: env,
            unavailableErrorCode: "ssh_unavailable",
            timeoutErrorCode: "ssh_timeout",
            unavailableMessage: "SSH client is not installed or unavailable in this sandbox.",
            timeoutMessage: $"SSH connection test timed out after {SshTestTimeoutSeconds}s.",
            ct: ct);

        var combined = CombineOutput(res);
        var bounded = BoundOutput(combined);
        var ok = res.ExitCode == 0 || (res.ExitCode == 1 && IsAuthenticatedSshBanner(combined));
        var message = ok
            ? FirstNonEmptyLine(combined, $"SSH authentication to git@{host}:{req.Port} succeeded.")
            : FirstNonEmptyLine(combined, $"SSH authentication to git@{host}:{req.Port} failed (exit code {res.ExitCode}).");

        return new BridgeSshTestResponseDto(
            Ok: ok,
            ExitCode: res.ExitCode,
            Host: host,
            Port: req.Port,
            Message: message,
            Output: bounded);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Private Helpers
    // ─────────────────────────────────────────────────────────────────────────

    private (ResolvedWorktreeRoot Worktree, string CanonicalRepoPath, string RepoFullPath) ResolveTargetRepo(
        string worktreeId,
        string? rawRepoPath)
    {
        var resolvedWt = BridgePathSecurity.ResolveWorktreeRoot(_workspaceDir, _worktreesDir, worktreeId);
        var repoPath = (rawRepoPath ?? string.Empty).Trim();
        if (repoPath.Length == 0)
        {
            throw new BridgeException(400, "repoPath is required.", "repo_path_required");
        }

        var repoFullPath = BridgePathSecurity.ResolveSafeWorktreePath(resolvedWt.CanonicalRoot, repoPath, allowEmpty: true);
        if (!BridgePathSecurity.IsGitRepository(repoFullPath))
        {
            throw new BridgeException(404, $"Git repository \"{repoPath}\" not found.", "repo_not_found");
        }

        var canonicalRepoPath = string.Equals(repoFullPath, resolvedWt.CanonicalRoot, StringComparison.Ordinal)
            ? "."
            : BridgePathSecurity.ToRelativePosixPath(resolvedWt.CanonicalRoot, repoFullPath);

        return (resolvedWt, canonicalRepoPath, repoFullPath);
    }

    private static List<string> NormalizeAndValidateRepoPaths(
        string repoFullPath,
        string canonicalRepoPath,
        IReadOnlyList<string>? paths)
    {
        if (paths is null || paths.Count == 0)
        {
            throw new BridgeException(400, "At least one file path is required.", "paths_required");
        }

        var result = new List<string>(paths.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var repoPrefix = canonicalRepoPath == "." ? null : canonicalRepoPath + "/";

        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new BridgeException(400, "File path cannot be empty.", "paths_required");
            }

            if (raw.Contains('\0'))
            {
                throw new BridgeException(403, "Path contains invalid null characters.", "path_outside_worktree");
            }

            var candidate = raw.Trim();
            if (candidate.StartsWith('/') || candidate.StartsWith('\\') || Path.IsPathRooted(candidate))
            {
                throw new BridgeException(403, "Absolute paths are forbidden.", "path_outside_worktree");
            }

            candidate = candidate.Replace('\\', '/');
            while (candidate.StartsWith("./", StringComparison.Ordinal))
            {
                candidate = candidate[2..];
            }

            if (repoPrefix is not null && candidate.StartsWith(repoPrefix, StringComparison.Ordinal))
            {
                candidate = candidate[repoPrefix.Length..];
            }

            var resolvedTarget = BridgePathSecurity.ResolveSafeWorktreePath(repoFullPath, candidate, allowEmpty: false);
            BridgePathSecurity.EnsureNotGitMetadataPath(repoFullPath, resolvedTarget);
            var repoRel = BridgePathSecurity.ToRelativePosixPath(repoFullPath, resolvedTarget);

            if (seen.Add(repoRel))
            {
                result.Add(repoRel);
            }
        }

        return result;
    }

    private async Task<(string Branch, bool IsDetached)> GetBranchAndDetachedAsync(
        string repoDir,
        bool hasCommits,
        CancellationToken ct)
    {
        var sym = await _git.RunAsync(repoDir, ["symbolic-ref", "--short", "HEAD"], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
        if (sym.ExitCode == 0 && !string.IsNullOrWhiteSpace(sym.Stdout))
        {
            return (sym.Stdout.Trim(), false);
        }

        if (hasCommits)
        {
            var rev = await _git.RunAsync(repoDir, ["rev-parse", "--short", "HEAD"], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
            if (rev.ExitCode == 0 && !string.IsNullOrWhiteSpace(rev.Stdout))
            {
                return (rev.Stdout.Trim(), true);
            }
            return ("HEAD", true);
        }

        return ("HEAD", false);
    }

    private async Task<(string? UpstreamBranch, int Ahead, int Behind)> ComputeOriginAheadBehindAsync(
        string repoDir,
        string remote,
        CancellationToken ct)
    {
        var hasCommits = await _git.HasValidHeadAsync(repoDir, ct);
        var upstream = await _git.GetUpstreamBranchAsync(repoDir, ct);
        if (!hasCommits) return (upstream, 0, 0);

        if (!string.IsNullOrEmpty(upstream))
        {
            var (behind, ahead) = await _git.GetAheadBehindAsync(repoDir, upstream, "HEAD", ct);
            return (upstream, ahead, behind);
        }

        var (branch, isDetached) = await GetBranchAndDetachedAsync(repoDir, hasCommits: true, ct);
        if (!isDetached && await _git.RefExistsAsync(repoDir, $"refs/remotes/{remote}/{branch}", ct))
        {
            var (behind, ahead) = await _git.GetAheadBehindAsync(repoDir, $"{remote}/{branch}", "HEAD", ct);
            return (null, ahead, behind);
        }

        return (null, 0, 0);
    }

    private async Task<string?> ResolveFetchRemoteForRefAsync(string repoDir, string targetRef, CancellationToken ct)
    {
        var slashIdx = targetRef.IndexOf('/');
        if (slashIdx > 0)
        {
            var prefix = targetRef[..slashIdx];
            if (TerminalTextPatterns.IsValidGitRemoteName(prefix)
                && await _git.GetRemoteUrlAsync(repoDir, prefix, ct) is not null)
            {
                return prefix;
            }
        }

        if (await _git.GetRemoteUrlAsync(repoDir, "origin", ct) is not null)
        {
            return "origin";
        }

        return null;
    }

    private async Task<List<string>> CollectRebaseConflictFilesAsync(string repoDir)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            var diffRes = await _git.RunAsync(
                repoDir,
                ["diff", "--name-only", "--diff-filter=U"],
                BridgeGitRunner.DefaultReadTimeoutSeconds,
                null,
                CancellationToken.None);
            if (diffRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(diffRes.Stdout))
            {
                foreach (var line in diffRes.Stdout.Split('\n'))
                {
                    var trimmed = line.TrimEnd('\r').Trim();
                    if (trimmed.Length > 0) set.Add(trimmed.Replace('\\', '/'));
                }
            }
        }
        catch
        {
            // Best effort
        }

        try
        {
            var statusRes = await _git.GetStatusPorcelainAsync(repoDir, null, CancellationToken.None);
            if (statusRes.ExitCode == 0)
            {
                foreach (var entry in BridgeGitRunner.ParsePorcelainV1Detailed(statusRes.Stdout))
                {
                    if (entry.IsConflicted && !string.IsNullOrWhiteSpace(entry.NormalizedPath))
                    {
                        set.Add(entry.NormalizedPath);
                    }
                }
            }
        }
        catch
        {
            // Best effort
        }

        var list = set.ToList();
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    private Dictionary<string, string>? BuildNetworkGitEnv()
    {
        if (!_isHomeOverridden || !File.Exists(SshConfigPath)) return null;

        var sshCmd = $"{QuotePosixShellArg(_sshExecutable)} -F {QuotePosixShellArg(SshConfigPath)}";
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_SSH_COMMAND"] = sshCmd
        };
    }

    private static string QuotePosixShellArg(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static (int StatusCode, string Code) ClassifyNetworkGitError(
        string output,
        bool isPush,
        string defaultCode)
    {
        if (output.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase)
            || output.Contains("REMOTE HOST IDENTIFICATION HAS CHANGED", StringComparison.OrdinalIgnoreCase))
        {
            return (409, "host_key_failed");
        }

        if (output.Contains("Permission denied (publickey", StringComparison.OrdinalIgnoreCase)
            || output.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase)
            || output.Contains("Could not read from remote repository", StringComparison.OrdinalIgnoreCase)
            || output.Contains("could not read Username", StringComparison.OrdinalIgnoreCase))
        {
            return (401, "auth_failed");
        }

        if (isPush && (output.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase)
            || output.Contains("fetch first", StringComparison.OrdinalIgnoreCase)
            || output.Contains("failed to push some refs", StringComparison.OrdinalIgnoreCase)
            || output.Contains("[rejected]", StringComparison.OrdinalIgnoreCase)
            || output.Contains("stale info", StringComparison.OrdinalIgnoreCase)))
        {
            return (409, "non_fast_forward");
        }

        return (409, defaultCode);
    }

    private async Task ApplyGlobalGitConfigAsync(string key, string? value, CancellationToken ct)
    {
        if (value is not null)
        {
            var res = await _git.RunAsync(_workspaceDir, ["config", "--global", "--", key, value], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
            if (res.ExitCode != 0)
            {
                throw new BridgeException(500, FormatGitError($"Failed to set global Git config {key}", res), "git_config_failed");
            }
        }
        else
        {
            var res = await _git.RunAsync(_workspaceDir, ["config", "--global", "--unset-all", key], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
            // Exit code 5 means key was not present — treat as idempotent success.
            if (res.ExitCode != 0 && res.ExitCode != 5)
            {
                throw new BridgeException(500, FormatGitError($"Failed to unset global Git config {key}", res), "git_config_failed");
            }
        }
    }

    private void EnsureSecureSshDirectory()
    {
        Directory.CreateDirectory(_homeDir);
        if (!Directory.Exists(SshDirPath))
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(SshDirPath);
            }
            else
            {
                Directory.CreateDirectory(
                    SshDirPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                SshDirPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static async Task WriteFileAtomicallyWithModeAsync(
        string targetPath,
        string content,
        UnixFileMode unixMode,
        CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(targetPath)!;
        var tmpPath = Path.Combine(dir, $".{Path.GetFileName(targetPath)}.tmp.{Guid.NewGuid():N}");
        var bytes = Utf8NoBom.GetBytes(content);

        try
        {
            if (OperatingSystem.IsWindows())
            {
                await File.WriteAllBytesAsync(tmpPath, bytes, ct);
            }
            else
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = unixMode,
                    Options = FileOptions.Asynchronous
                };
                await using (var fs = new FileStream(tmpPath, options))
                {
                    await fs.WriteAsync(bytes, ct);
                    await fs.FlushAsync(ct);
                }
                File.SetUnixFileMode(tmpPath, unixMode);
            }

            File.Move(tmpPath, targetPath, overwrite: true);

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(targetPath, unixMode);
            }
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* ignore */ }
            throw;
        }
    }

    internal static string UpsertManagedSshConfigBlock(string existingContent, string keyPath, string policy)
    {
        var formattedKeyPath = keyPath.Any(char.IsWhiteSpace)
            ? $"\"{keyPath}\""
            : keyPath;

        var managedBlock = string.Join('\n',
        [
            ManagedSshBlockBegin,
            "Host *",
            $"    IdentityFile {formattedKeyPath}",
            "    IdentitiesOnly yes",
            $"    StrictHostKeyChecking {policy}",
            "    BatchMode yes",
            ManagedSshBlockEnd
        ]);

        var stripped = RemoveManagedSshConfigBlock(existingContent).TrimEnd('\n');
        if (string.IsNullOrWhiteSpace(stripped))
        {
            return managedBlock + "\n";
        }

        return stripped + "\n\n" + managedBlock + "\n";
    }

    internal static string RemoveManagedSshConfigBlock(string existingContent)
    {
        if (string.IsNullOrEmpty(existingContent)) return string.Empty;

        var normalized = existingContent.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var kept = new List<string>(lines.Length);
        var inManaged = false;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (!inManaged && string.Equals(trimmed, ManagedSshBlockBegin, StringComparison.Ordinal))
            {
                inManaged = true;
                continue;
            }
            if (inManaged)
            {
                if (string.Equals(trimmed, ManagedSshBlockEnd, StringComparison.Ordinal))
                {
                    inManaged = false;
                }
                continue;
            }
            kept.Add(line);
        }

        // Trim leading/trailing blank lines left behind by block removal
        while (kept.Count > 0 && string.IsNullOrWhiteSpace(kept[0]))
        {
            kept.RemoveAt(0);
        }
        while (kept.Count > 0 && string.IsNullOrWhiteSpace(kept[^1]))
        {
            kept.RemoveAt(kept.Count - 1);
        }

        if (kept.Count == 0) return string.Empty;
        return string.Join('\n', kept) + "\n";
    }

    internal static bool IsAuthenticatedSshBanner(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        return output.Contains("successfully authenticated", StringComparison.OrdinalIgnoreCase)
            || output.Contains("welcome to gitlab", StringComparison.OrdinalIgnoreCase)
            || output.Contains("logged in as", StringComparison.OrdinalIgnoreCase)
            || output.Contains("authenticated via ssh key", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsControlChars(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (var ch in value)
        {
            if (ch < 0x20 || ch == 0x7F) return true;
        }
        return false;
    }

    private static bool IsValidGitEmail(string email)
    {
        if (email.Length == 0 || email.Length > 254) return false;
        var atCount = 0;
        var atIdx = -1;
        for (var i = 0; i < email.Length; i++)
        {
            var ch = email[i];
            if (char.IsWhiteSpace(ch) || ch == '<' || ch == '>') return false;
            if (ch == '@')
            {
                atCount++;
                atIdx = i;
            }
        }
        if (atCount != 1 || atIdx <= 0 || atIdx >= email.Length - 1) return false;

        var local = email[..atIdx];
        var domain = email[(atIdx + 1)..];
        if (local.StartsWith('.') || local.EndsWith('.') || domain.StartsWith('.') || domain.EndsWith('.'))
        {
            return false;
        }
        return true;
    }

    private static string CombineOutput(GitRunResult res)
    {
        var hasOut = !string.IsNullOrWhiteSpace(res.Stdout);
        var hasErr = !string.IsNullOrWhiteSpace(res.Stderr);
        if (hasOut && hasErr) return $"{res.Stdout.TrimEnd()}\n{res.Stderr.TrimEnd()}";
        if (hasErr) return res.Stderr.TrimEnd();
        if (hasOut) return res.Stdout.TrimEnd();
        return string.Empty;
    }

    private static string BoundOutput(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= MaxCommandOutputChars) return text;
        return text[..MaxCommandOutputChars] + "\n... [output truncated]";
    }

    private static string FirstNonEmptyLine(string text, string fallback)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r').Trim();
            if (trimmed.Length > 0) return trimmed;
        }
        return fallback;
    }

    private static string FormatGitError(string prefix, GitRunResult res)
    {
        var detail = string.IsNullOrWhiteSpace(res.Stderr) ? res.Stdout.Trim() : res.Stderr.Trim();
        return string.IsNullOrEmpty(detail) ? $"{prefix} (exit code {res.ExitCode})." : $"{prefix}: {detail}";
    }
}
