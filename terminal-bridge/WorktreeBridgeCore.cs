using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace LunaTerminalBridge;

internal sealed class WorktreeBridgeCore(
    string workspaceDir,
    string worktreesDir,
    BridgeGitRunner git,
    FilesystemBridgeCore fsCore)
{
    private static readonly string[] SafetyGitignoreLines =
    [
        "node_modules/",
        "bin/",
        "obj/",
        "dist/",
        "lib/",
        ".bin/",
        "*.db",
        "*.db-wal",
        "*.db-shm",
        ".env",
        "*.key",
        "*.pem"
    ];

    private readonly string _workspaceDir = workspaceDir;
    private readonly string _worktreesDir = worktreesDir;
    private readonly BridgeGitRunner _git = git;
    private readonly FilesystemBridgeCore _fsCore = fsCore;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _worktreeLocks = new(StringComparer.Ordinal);

    internal SemaphoreSlim GetWorktreeLock(string worktreeId) => GetLock(worktreeId);

    private SemaphoreSlim GetLock(string worktreeId) =>
        _worktreeLocks.GetOrAdd(worktreeId, static _ => new SemaphoreSlim(1, 1));

    internal WorktreeMetadataRecord? TryLoadMetadata(string worktreeId)
    {
        var path = BridgePathSecurity.GetMetadataPath(_worktreesDir, worktreeId);
        if (!File.Exists(path)) return null;
        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize(json, BridgeJsonContext.Default.WorktreeMetadataRecord);
        }
        catch
        {
            return null;
        }
    }

    private void SaveMetadataAtomically(WorktreeMetadataRecord meta)
    {
        var metaDir = Path.Combine(_worktreesDir, BridgePathSecurity.MetaDirectoryName);
        Directory.CreateDirectory(metaDir);
        var targetPath = BridgePathSecurity.GetMetadataPath(_worktreesDir, meta.Id);
        var tmpPath = $"{targetPath}.tmp.{Guid.NewGuid():N}";
        var json = JsonSerializer.Serialize(meta, BridgeJsonContext.Default.WorktreeMetadataRecord);
        File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmpPath, targetPath, overwrite: true);
    }

    public async Task<List<BridgeWorktreeDto>> ListWorktreesAsync(
        IReadOnlyList<string>? rootFolders,
        bool includeStatus,
        CancellationToken ct)
    {
        var canonicalWs = BridgePathSecurity.CanonicalizePath(Path.GetFullPath(_workspaceDir));
        await _git.EnsureGitAvailableAsync(canonicalWs, ct);

        var result = new List<BridgeWorktreeDto>
        {
            await BuildMainWorktreeDtoAsync(rootFolders, includeStatus, ct)
        };

        var metaDir = Path.Combine(_worktreesDir, BridgePathSecurity.MetaDirectoryName);
        if (!Directory.Exists(metaDir)) return result;

        var records = new List<WorktreeMetadataRecord>();
        foreach (var file in Directory.EnumerateFiles(metaDir, "*.json"))
        {
            try
            {
                var json = await File.ReadAllTextAsync(file, ct);
                var rec = JsonSerializer.Deserialize(json, BridgeJsonContext.Default.WorktreeMetadataRecord);
                if (rec is not null && !string.IsNullOrWhiteSpace(rec.Id))
                {
                    records.Add(rec);
                }
            }
            catch
            {
                // Ignore corrupted metadata files so listing never crashes
            }
        }

        foreach (var rec in records.OrderBy(r => r.CreatedAt, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            result.Add(await BuildWorktreeDtoFromMetaAsync(rec, includeStatus, ct));
        }

        return result;
    }

    public async Task<BridgeWorktreeDto> GetWorktreeAsync(
        string worktreeId,
        IReadOnlyList<string>? rootFolders,
        CancellationToken ct)
    {
        var canonicalWs = BridgePathSecurity.CanonicalizePath(Path.GetFullPath(_workspaceDir));
        await _git.EnsureGitAvailableAsync(canonicalWs, ct);

        if (string.Equals(worktreeId, "main", StringComparison.OrdinalIgnoreCase))
        {
            return await BuildMainWorktreeDtoAsync(rootFolders, includeStatus: true, ct);
        }

        var id = worktreeId.Trim();
        if (!TerminalTextPatterns.IsValidWorktreeId(id))
        {
            throw new BridgeException(400, $"Invalid worktree id \"{id}\".", "invalid_worktree_id");
        }

        var meta = TryLoadMetadata(id)
            ?? throw new BridgeException(404, $"Worktree \"{id}\" not found.", "worktree_not_found");

        return await BuildWorktreeDtoFromMetaAsync(meta, includeStatus: true, ct);
    }

    public async Task<(int StatusCode, BridgeWorktreeDto Worktree)> CreateWorktreeAsync(
        CreateBridgeWorktreeRequest req,
        CancellationToken ct)
    {
        var id = (req.Id ?? string.Empty).Trim();
        if (string.Equals(id, "main", StringComparison.OrdinalIgnoreCase)
            || !TerminalTextPatterns.IsValidWorktreeId(id))
        {
            throw new BridgeException(400, $"Invalid worktree id \"{id}\".", "invalid_worktree_id");
        }

        var kind = string.Equals(req.Kind?.Trim(), "workitem", StringComparison.OrdinalIgnoreCase)
            ? "workitem"
            : "standalone";
        var name = string.IsNullOrWhiteSpace(req.Name) ? id : req.Name.Trim();
        var branch = string.IsNullOrWhiteSpace(req.Branch)
            ? (kind == "workitem" ? $"wi/{id}" : $"wt/{id}")
            : req.Branch.Trim();
        if (!TerminalTextPatterns.IsValidGitBranchName(branch))
        {
            throw new BridgeException(400, $"Invalid branch name \"{branch}\".");
        }

        var requestedBaseBranch = string.IsNullOrWhiteSpace(req.BaseBranch) ? "main" : req.BaseBranch.Trim();
        if (!TerminalTextPatterns.IsValidGitBranchName(requestedBaseBranch))
        {
            throw new BridgeException(400, $"Invalid base branch name \"{requestedBaseBranch}\".");
        }

        var canonicalWs = BridgePathSecurity.CanonicalizePath(Path.GetFullPath(_workspaceDir));
        await _git.EnsureGitAvailableAsync(canonicalWs, ct);

        var sem = GetLock(id);
        await sem.WaitAsync(ct);
        try
        {
            var metaPath = BridgePathSecurity.GetMetadataPath(_worktreesDir, id);
            var wtDir = BridgePathSecurity.GetWorktreeDirectory(_worktreesDir, id);

            // Idempotency / existing check
            if (File.Exists(metaPath) && Directory.Exists(wtDir))
            {
                var existingMeta = TryLoadMetadata(id);
                if (existingMeta is not null && await IsWorktreeHealthyAsync(existingMeta, wtDir, ct))
                {
                    if (req.Idempotent)
                    {
                        var dto = await BuildWorktreeDtoFromMetaAsync(existingMeta, includeStatus: true, ct);
                        return (200, dto);
                    }
                    throw new BridgeException(409, $"Worktree \"{id}\" already exists.", "worktree_already_exists");
                }
                throw new BridgeException(409, $"Worktree \"{id}\" already exists in an unhealthy state.", "worktree_already_exists");
            }

            if (Directory.Exists(wtDir) && Directory.EnumerateFileSystemEntries(wtDir).Any())
            {
                throw new BridgeException(409, $"Worktree directory \"{id}\" already exists and is not empty.", "worktree_already_exists");
            }

            Directory.CreateDirectory(_worktreesDir);
            Directory.CreateDirectory(Path.Combine(_worktreesDir, BridgePathSecurity.MetaDirectoryName));

            var sanitizedRootFolders = SanitizeRootFolders(canonicalWs, req.RootFolders);
            var explicitRepoPaths = SanitizeExplicitRepoPaths(canonicalWs, req.RepoPaths);

            var rollback = new List<(string MainRepoDir, string WtPath, string? CreatedBranch)>();
            var metaRepos = new List<WorktreeRepoMetaEntry>();
            var hubName = Path.GetFileName(canonicalWs);

            try
            {
                // 1. Hub (".")
                var includeHub = explicitRepoPaths is null || explicitRepoPaths.Contains(".");
                if (includeHub && BridgePathSecurity.IsGitRepository(canonicalWs))
                {
                    if (!await _git.HasValidHeadAsync(canonicalWs, ct))
                    {
                        if (explicitRepoPaths is not null)
                        {
                            throw new BridgeException(409, "Hub repository has no commits yet.", "unborn_head");
                        }
                        Directory.CreateDirectory(wtDir);
                        metaRepos.Add(new WorktreeRepoMetaEntry(".", hubName, branch, requestedBaseBranch, IsGitRepo: true));
                    }
                    else
                    {
                        var (hubBaseRef, hubBaseBranch) = await ResolveBaseBranchForRepoAsync(canonicalWs, requestedBaseBranch, ct);
                        await AddSingleWorktreeAsync(canonicalWs, wtDir, ".", branch, hubBaseRef, req.ReuseExistingBranch, rollback, ct);
                        metaRepos.Add(new WorktreeRepoMetaEntry(".", hubName, branch, hubBaseBranch, IsGitRepo: true));
                    }
                }
                else
                {
                    Directory.CreateDirectory(wtDir);
                    metaRepos.Add(new WorktreeRepoMetaEntry(".", hubName, branch, requestedBaseBranch, IsGitRepo: false));
                }

                // 2. Mirror root folders
                foreach (var rf in sanitizedRootFolders)
                {
                    Directory.CreateDirectory(Path.Combine(wtDir, rf));
                }

                // 3. Collect child candidates
                var childCandidates = CollectChildCandidates(canonicalWs, sanitizedRootFolders, explicitRepoPaths);

                foreach (var (relPath, mainChildDir, childName) in childCandidates)
                {
                    ct.ThrowIfCancellationRequested();
                    var targetChildDir = Path.Combine(wtDir, relPath);
                    var parentDir = Path.GetDirectoryName(targetChildDir);
                    if (!string.IsNullOrEmpty(parentDir))
                    {
                        Directory.CreateDirectory(parentDir);
                    }

                    if (!BridgePathSecurity.IsGitRepository(mainChildDir))
                    {
                        metaRepos.Add(new WorktreeRepoMetaEntry(relPath, childName, branch, requestedBaseBranch, IsGitRepo: false));
                        continue;
                    }

                    if (!await _git.HasValidHeadAsync(mainChildDir, ct))
                    {
                        if (explicitRepoPaths is not null)
                        {
                            throw new BridgeException(409, $"Repository \"{relPath}\" has no commits yet.", "unborn_head");
                        }
                        metaRepos.Add(new WorktreeRepoMetaEntry(relPath, childName, branch, requestedBaseBranch, IsGitRepo: true));
                        continue;
                    }

                    // Detect hub accidentally tracking files inside a nested child repo
                    if (Directory.Exists(targetChildDir))
                    {
                        if (Directory.EnumerateFileSystemEntries(targetChildDir).Any())
                        {
                            throw new BridgeException(
                                409,
                                $"Cannot create child worktree at \"{relPath}\" because the directory is already non-empty (likely tracked by the hub repository).",
                                "nested_repo_conflict");
                        }
                        Directory.Delete(targetChildDir, recursive: false);
                    }

                    var (childBaseRef, childBaseBranch) = await ResolveBaseBranchForRepoAsync(mainChildDir, requestedBaseBranch, ct);
                    await AddSingleWorktreeAsync(mainChildDir, targetChildDir, relPath, branch, childBaseRef, req.ReuseExistingBranch, rollback, ct);
                    metaRepos.Add(new WorktreeRepoMetaEntry(relPath, childName, branch, childBaseBranch, IsGitRepo: true));
                }

                // 4. Persist metadata atomically outside every git checkout
                var record = new WorktreeMetadataRecord(
                    SchemaVersion: 1,
                    Id: id,
                    Name: name,
                    Kind: kind,
                    Branch: branch,
                    BaseBranch: requestedBaseBranch,
                    WorkitemId: string.IsNullOrWhiteSpace(req.WorkitemId) ? null : req.WorkitemId.Trim(),
                    CreatedAt: DateTime.UtcNow.ToString("O"),
                    RootFolders: sanitizedRootFolders,
                    Repos: metaRepos);

                SaveMetadataAtomically(record);
                var createdDto = await BuildWorktreeDtoFromMetaAsync(record, includeStatus: true, ct);
                return (201, createdDto);
            }
            catch
            {
                await RollbackCreatedWorktreesAsync(rollback, wtDir);
                throw;
            }
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task<BridgeWorktreeMergePreviewDto> MergePreviewAsync(
        string worktreeId,
        MergeBridgeWorktreeRequest? req,
        CancellationToken ct)
    {
        if (string.Equals(worktreeId, "main", StringComparison.OrdinalIgnoreCase))
        {
            throw new BridgeException(400, "Cannot merge the main worktree into itself.", "worktree_main_immutable");
        }

        var id = worktreeId.Trim();
        if (!TerminalTextPatterns.IsValidWorktreeId(id))
        {
            throw new BridgeException(400, $"Invalid worktree id \"{id}\".", "invalid_worktree_id");
        }

        var meta = TryLoadMetadata(id)
            ?? throw new BridgeException(404, $"Worktree \"{id}\" not found.", "worktree_not_found");
        var wtDir = BridgePathSecurity.GetWorktreeDirectory(_worktreesDir, id);
        if (!Directory.Exists(wtDir))
        {
            throw new BridgeException(404, $"Worktree directory for \"{id}\" does not exist.", "worktree_not_found");
        }

        var canonicalWs = BridgePathSecurity.CanonicalizePath(Path.GetFullPath(_workspaceDir));
        await _git.EnsureGitAvailableAsync(canonicalWs, ct);

        var rawStrategy = req?.Strategy?.Trim();
        string strategy;
        if (string.IsNullOrEmpty(rawStrategy) || string.Equals(rawStrategy, "merge", StringComparison.OrdinalIgnoreCase))
        {
            strategy = "merge";
        }
        else if (string.Equals(rawStrategy, "ff-only", StringComparison.OrdinalIgnoreCase))
        {
            strategy = "ff-only";
        }
        else
        {
            throw new BridgeException(400, $"Unsupported merge strategy \"{rawStrategy}\". Supported values: \"merge\", \"ff-only\".");
        }

        HashSet<string>? repoFilter = null;
        if (req?.RepoPaths is { Count: > 0 })
        {
            repoFilter = new HashSet<string>(
                req.RepoPaths.Select(p => p.Trim().Replace('\\', '/').TrimEnd('/') is { Length: > 0 } s ? s : "."),
                StringComparer.OrdinalIgnoreCase);
        }

        var nestedRepoPaths = new HashSet<string>(
            meta.Repos.Where(r => r.IsGitRepo && r.RepoPath != ".").Select(r => r.RepoPath),
            StringComparer.OrdinalIgnoreCase);

        var previews = new List<BridgeRepoMergePreviewDto>();
        foreach (var repo in meta.Repos)
        {
            if (!repo.IsGitRepo) continue;
            if (repoFilter is not null && !repoFilter.Contains(repo.RepoPath)) continue;

            var mainRepoDir = repo.RepoPath == "." ? canonicalWs : Path.Combine(canonicalWs, repo.RepoPath);
            var wtRepoDir = repo.RepoPath == "." ? wtDir : Path.Combine(wtDir, repo.RepoPath);

            if (!BridgePathSecurity.IsGitRepository(mainRepoDir) || !BridgePathSecurity.IsGitRepository(wtRepoDir))
            {
                // Unborn main repository (0 commits) legitimately has no worktree checkout and nothing to merge
                if (BridgePathSecurity.IsGitRepository(mainRepoDir) && !await _git.HasValidHeadAsync(mainRepoDir, ct))
                {
                    previews.Add(new BridgeRepoMergePreviewDto(
                        RepoPath: repo.RepoPath,
                        Name: repo.Name,
                        Branch: repo.Branch,
                        BaseBranch: repo.BaseBranch,
                        MainCurrentBranch: await _git.GetCurrentBranchAsync(mainRepoDir, ct) ?? repo.BaseBranch,
                        AheadCount: 0,
                        BehindCount: 0,
                        WorktreeDirty: false,
                        BaseDirty: false,
                        BaseBranchMismatch: false,
                        MergeType: "unchanged",
                        CanMerge: true,
                        HasConflicts: false,
                        ConflictFiles: [],
                        BlockReason: null));
                    continue;
                }

                previews.Add(new BridgeRepoMergePreviewDto(
                    RepoPath: repo.RepoPath,
                    Name: repo.Name,
                    Branch: repo.Branch,
                    BaseBranch: repo.BaseBranch,
                    MainCurrentBranch: string.Empty,
                    AheadCount: 0,
                    BehindCount: 0,
                    WorktreeDirty: false,
                    BaseDirty: false,
                    BaseBranchMismatch: false,
                    MergeType: "blocked",
                    CanMerge: false,
                    HasConflicts: false,
                    ConflictFiles: [],
                    BlockReason: "Repository or worktree checkout is missing."));
                continue;
            }

            var mainCurrentBranch = await _git.GetCurrentBranchAsync(mainRepoDir, ct) ?? "(detached)";
            var wtStatus = await _git.GetStatusPorcelainAsync(wtRepoDir, null, ct);
            var baseStatus = await _git.GetStatusPorcelainAsync(mainRepoDir, null, ct);

            if (wtStatus.ExitCode != 0 || baseStatus.ExitCode != 0)
            {
                var statusErr = wtStatus.ExitCode != 0
                    ? (string.IsNullOrWhiteSpace(wtStatus.Stderr) ? "Failed to inspect worktree git status." : wtStatus.Stderr.Trim())
                    : (string.IsNullOrWhiteSpace(baseStatus.Stderr) ? "Failed to inspect base repository git status." : baseStatus.Stderr.Trim());
                previews.Add(new BridgeRepoMergePreviewDto(
                    RepoPath: repo.RepoPath,
                    Name: repo.Name,
                    Branch: repo.Branch,
                    BaseBranch: repo.BaseBranch,
                    MainCurrentBranch: mainCurrentBranch,
                    AheadCount: 0,
                    BehindCount: 0,
                    WorktreeDirty: false,
                    BaseDirty: false,
                    BaseBranchMismatch: false,
                    MergeType: "blocked",
                    CanMerge: false,
                    HasConflicts: false,
                    ConflictFiles: [],
                    BlockReason: statusErr));
                continue;
            }

            var wtChanges = FilterRepoPorcelainEntries(repo.RepoPath, wtStatus.Stdout, nestedRepoPaths);
            var baseChanges = FilterRepoPorcelainEntries(repo.RepoPath, baseStatus.Stdout, nestedRepoPaths);
            var worktreeDirty = wtChanges.Count > 0;
            var baseDirty = baseChanges.Count > 0;
            var baseBranchMismatch = !string.Equals(mainCurrentBranch, repo.BaseBranch, StringComparison.Ordinal);

            var (compareOk, behind, ahead, compareErr) = await _git.TryGetAheadBehindAsync(mainRepoDir, repo.BaseBranch, repo.Branch, ct);
            if (!compareOk)
            {
                previews.Add(new BridgeRepoMergePreviewDto(
                    RepoPath: repo.RepoPath,
                    Name: repo.Name,
                    Branch: repo.Branch,
                    BaseBranch: repo.BaseBranch,
                    MainCurrentBranch: mainCurrentBranch,
                    AheadCount: 0,
                    BehindCount: 0,
                    WorktreeDirty: worktreeDirty,
                    BaseDirty: baseDirty,
                    BaseBranchMismatch: baseBranchMismatch,
                    MergeType: "blocked",
                    CanMerge: false,
                    HasConflicts: false,
                    ConflictFiles: [],
                    BlockReason: $"Unable to compare branch \"{repo.Branch}\" against base branch \"{repo.BaseBranch}\": {compareErr}"));
                continue;
            }

            if (ahead == 0)
            {
                previews.Add(new BridgeRepoMergePreviewDto(
                    RepoPath: repo.RepoPath,
                    Name: repo.Name,
                    Branch: repo.Branch,
                    BaseBranch: repo.BaseBranch,
                    MainCurrentBranch: mainCurrentBranch,
                    AheadCount: 0,
                    BehindCount: behind,
                    WorktreeDirty: worktreeDirty,
                    BaseDirty: baseDirty,
                    BaseBranchMismatch: baseBranchMismatch,
                    MergeType: "unchanged",
                    CanMerge: true,
                    HasConflicts: false,
                    ConflictFiles: [],
                    BlockReason: null));
                continue;
            }

            if (worktreeDirty)
            {
                previews.Add(new BridgeRepoMergePreviewDto(
                    repo.RepoPath, repo.Name, repo.Branch, repo.BaseBranch, mainCurrentBranch,
                    ahead, behind, worktreeDirty, baseDirty, baseBranchMismatch,
                    MergeType: "blocked", CanMerge: false, HasConflicts: false, ConflictFiles: [],
                    BlockReason: "Worktree has uncommitted changes. Commit or stash them before merging."));
                continue;
            }

            if (baseDirty)
            {
                previews.Add(new BridgeRepoMergePreviewDto(
                    repo.RepoPath, repo.Name, repo.Branch, repo.BaseBranch, mainCurrentBranch,
                    ahead, behind, worktreeDirty, baseDirty, baseBranchMismatch,
                    MergeType: "blocked", CanMerge: false, HasConflicts: false, ConflictFiles: [],
                    BlockReason: "Base repository has uncommitted changes. Clean or stash them before merging."));
                continue;
            }

            if (baseBranchMismatch)
            {
                previews.Add(new BridgeRepoMergePreviewDto(
                    repo.RepoPath, repo.Name, repo.Branch, repo.BaseBranch, mainCurrentBranch,
                    ahead, behind, worktreeDirty, baseDirty, baseBranchMismatch,
                    MergeType: "blocked", CanMerge: false, HasConflicts: false, ConflictFiles: [],
                    BlockReason: $"Base repository is checked out on \"{mainCurrentBranch}\" instead of \"{repo.BaseBranch}\"."));
                continue;
            }

            if (behind == 0)
            {
                previews.Add(new BridgeRepoMergePreviewDto(
                    repo.RepoPath, repo.Name, repo.Branch, repo.BaseBranch, mainCurrentBranch,
                    ahead, behind, worktreeDirty, baseDirty, baseBranchMismatch,
                    MergeType: "fast-forward", CanMerge: true, HasConflicts: false, ConflictFiles: [],
                    BlockReason: null));
                continue;
            }

            // Read-only three-way merge simulation via git merge-tree (Git 2.38+)
            var mtRes = await _git.RunAsync(
                mainRepoDir,
                ["merge-tree", "--write-tree", "--name-only", repo.BaseBranch, repo.Branch],
                BridgeGitRunner.DefaultReadTimeoutSeconds,
                null,
                ct);

            if (mtRes.ExitCode == 0)
            {
                if (strategy == "ff-only")
                {
                    previews.Add(new BridgeRepoMergePreviewDto(
                        repo.RepoPath, repo.Name, repo.Branch, repo.BaseBranch, mainCurrentBranch,
                        ahead, behind, worktreeDirty, baseDirty, baseBranchMismatch,
                        MergeType: "blocked", CanMerge: false, HasConflicts: false, ConflictFiles: [],
                        BlockReason: "Fast-forward merge is not possible because the base branch has diverged."));
                }
                else
                {
                    var gitName = await _git.GetConfigValueAsync(mainRepoDir, "user.name", ct);
                    var gitEmail = await _git.GetConfigValueAsync(mainRepoDir, "user.email", ct);
                    if (string.IsNullOrWhiteSpace(gitName) || string.IsNullOrWhiteSpace(gitEmail))
                    {
                        previews.Add(new BridgeRepoMergePreviewDto(
                            repo.RepoPath, repo.Name, repo.Branch, repo.BaseBranch, mainCurrentBranch,
                            ahead, behind, worktreeDirty, baseDirty, baseBranchMismatch,
                            MergeType: "blocked", CanMerge: false, HasConflicts: false, ConflictFiles: [],
                            BlockReason: "Git user.name and user.email must be configured to create a three-way merge commit."));
                    }
                    else
                    {
                        previews.Add(new BridgeRepoMergePreviewDto(
                            repo.RepoPath, repo.Name, repo.Branch, repo.BaseBranch, mainCurrentBranch,
                            ahead, behind, worktreeDirty, baseDirty, baseBranchMismatch,
                            MergeType: "three-way", CanMerge: true, HasConflicts: false, ConflictFiles: [],
                            BlockReason: null));
                    }
                }
            }
            else if (mtRes.ExitCode == 1)
            {
                var conflictFiles = ParseMergeTreeConflictFiles(mtRes.Stdout);
                previews.Add(new BridgeRepoMergePreviewDto(
                    repo.RepoPath, repo.Name, repo.Branch, repo.BaseBranch, mainCurrentBranch,
                    ahead, behind, worktreeDirty, baseDirty, baseBranchMismatch,
                    MergeType: "conflict", CanMerge: false, HasConflicts: true, ConflictFiles: conflictFiles,
                    BlockReason: $"Merge conflict detected in {conflictFiles.Count} file(s)."));
            }
            else
            {
                previews.Add(new BridgeRepoMergePreviewDto(
                    repo.RepoPath, repo.Name, repo.Branch, repo.BaseBranch, mainCurrentBranch,
                    ahead, behind, worktreeDirty, baseDirty, baseBranchMismatch,
                    MergeType: "blocked", CanMerge: false, HasConflicts: false, ConflictFiles: [],
                    BlockReason: string.IsNullOrWhiteSpace(mtRes.Stderr) ? "Merge simulation failed." : mtRes.Stderr.Trim()));
            }
        }

        var toMerge = previews.Count(p => p.AheadCount > 0);
        var conflicts = previews.Count(p => p.HasConflicts);
        var blocked = previews.Count(p => !p.CanMerge && !p.HasConflicts);

        return new BridgeWorktreeMergePreviewDto(
            WorktreeId: id,
            CanMergeAll: blocked == 0 && conflicts == 0,
            ReposToMergeCount: toMerge,
            BlockedReposCount: blocked,
            ConflictReposCount: conflicts,
            Repos: previews);
    }

    public async Task<(int StatusCode, BridgeWorktreeMergeResultDto Result)> MergeWorktreeAsync(
        string worktreeId,
        MergeBridgeWorktreeRequest? req,
        CancellationToken ct)
    {
        if (string.Equals(worktreeId, "main", StringComparison.OrdinalIgnoreCase))
        {
            throw new BridgeException(400, "Cannot merge the main worktree into itself.", "worktree_main_immutable");
        }

        var id = worktreeId.Trim();
        if (!TerminalTextPatterns.IsValidWorktreeId(id))
        {
            throw new BridgeException(400, $"Invalid worktree id \"{id}\".", "invalid_worktree_id");
        }

        var sem = GetLock(id);
        await sem.WaitAsync(ct);
        try
        {
            var preview = await MergePreviewAsync(id, req, ct);
            if (!preview.CanMergeAll)
            {
                var code = preview.ConflictReposCount > 0 ? "merge_conflict" : "merge_blocked";
                var outcomes = preview.Repos.Select(p =>
                {
                    if (p.HasConflicts)
                    {
                        return new BridgeRepoMergeOutcomeDto(
                            p.RepoPath, p.Name, p.Branch, p.BaseBranch,
                            Outcome: "conflict",
                            ConflictFiles: p.ConflictFiles,
                            Error: p.BlockReason);
                    }
                    if (!p.CanMerge)
                    {
                        return new BridgeRepoMergeOutcomeDto(
                            p.RepoPath, p.Name, p.Branch, p.BaseBranch,
                            Outcome: "blocked",
                            Error: p.BlockReason);
                    }
                    return new BridgeRepoMergeOutcomeDto(
                        p.RepoPath, p.Name, p.Branch, p.BaseBranch,
                        Outcome: p.AheadCount == 0 ? "unchanged" : "blocked",
                        Error: p.AheadCount == 0 ? null : "Skipped because another repository failed pre-flight checks.");
                }).ToList();

                return (409, new BridgeWorktreeMergeResultDto(
                    Ok: false,
                    WorktreeId: id,
                    Code: code,
                    Message: preview.ConflictReposCount > 0
                        ? "Merge aborted: one or more repositories have merge conflicts. Zero repositories were modified."
                        : "Merge aborted: one or more repositories failed pre-flight safety checks. Zero repositories were modified.",
                    Repos: outcomes));
            }

            var canonicalWs = BridgePathSecurity.CanonicalizePath(Path.GetFullPath(_workspaceDir));
            var strategy = string.Equals(req?.Strategy?.Trim(), "ff-only", StringComparison.OrdinalIgnoreCase)
                ? "ff-only"
                : "merge";

            var finalOutcomes = new List<BridgeRepoMergeOutcomeDto>();
            for (var idx = 0; idx < preview.Repos.Count; idx++)
            {
                var p = preview.Repos[idx];
                if (p.AheadCount == 0)
                {
                    finalOutcomes.Add(new BridgeRepoMergeOutcomeDto(
                        p.RepoPath, p.Name, p.Branch, p.BaseBranch,
                        Outcome: "unchanged",
                        CommitsMerged: 0));
                    continue;
                }

                var mainRepoDir = p.RepoPath == "." ? canonicalWs : Path.Combine(canonicalWs, p.RepoPath);
                var preSha = await _git.GetHeadShaAsync(mainRepoDir, ct);

                string[] mergeArgs = strategy == "ff-only"
                    ? ["merge", "--ff-only", "--", p.Branch]
                    : ["merge", "--no-edit", "--", p.Branch];

                var mergeRes = await _git.RunAsync(mainRepoDir, mergeArgs, BridgeGitRunner.DefaultWriteTimeoutSeconds, null, ct);
                if (mergeRes.ExitCode == 0)
                {
                    var postSha = await _git.GetHeadShaAsync(mainRepoDir, ct);
                    finalOutcomes.Add(new BridgeRepoMergeOutcomeDto(
                        p.RepoPath, p.Name, p.Branch, p.BaseBranch,
                        Outcome: "merged",
                        MergeType: p.MergeType,
                        CommitsMerged: p.AheadCount,
                        PreMergeSha: preSha,
                        MergedCommitSha: postSha));
                }
                else
                {
                    // Never leave main conflicted on an unexpected mid-merge failure
                    await _git.RunAsync(mainRepoDir, ["merge", "--abort"], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
                    finalOutcomes.Add(new BridgeRepoMergeOutcomeDto(
                        p.RepoPath, p.Name, p.Branch, p.BaseBranch,
                        Outcome: "conflict",
                        PreMergeSha: preSha,
                        Error: string.IsNullOrWhiteSpace(mergeRes.Stderr) ? mergeRes.Stdout.Trim() : mergeRes.Stderr.Trim()));

                    // Record remaining repos so the caller receives a complete per-repo outcome report
                    for (var remIdx = idx + 1; remIdx < preview.Repos.Count; remIdx++)
                    {
                        var rem = preview.Repos[remIdx];
                        finalOutcomes.Add(new BridgeRepoMergeOutcomeDto(
                            rem.RepoPath, rem.Name, rem.Branch, rem.BaseBranch,
                            Outcome: rem.AheadCount == 0 ? "unchanged" : "blocked",
                            Error: rem.AheadCount == 0 ? null : "Skipped because an earlier repository failed to merge."));
                    }

                    return (409, new BridgeWorktreeMergeResultDto(
                        Ok: false,
                        WorktreeId: id,
                        Code: "merge_conflict",
                        Message: $"Unexpected merge failure in \"{p.RepoPath}\"; that repository's merge was aborted cleanly.",
                        Repos: finalOutcomes));
                }
            }

            return (200, new BridgeWorktreeMergeResultDto(
                Ok: true,
                WorktreeId: id,
                Code: null,
                Message: "Worktree merged successfully.",
                Repos: finalOutcomes));
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task DeleteWorktreeAsync(
        string worktreeId,
        bool force,
        bool deleteBranches,
        CancellationToken ct)
    {
        if (string.Equals(worktreeId, "main", StringComparison.OrdinalIgnoreCase))
        {
            throw new BridgeException(400, "Cannot delete the main worktree.", "worktree_main_immutable");
        }

        var id = worktreeId.Trim();
        if (!TerminalTextPatterns.IsValidWorktreeId(id))
        {
            throw new BridgeException(400, $"Invalid worktree id \"{id}\".", "invalid_worktree_id");
        }

        var sem = GetLock(id);
        await sem.WaitAsync(ct);
        try
        {
            var metaPath = BridgePathSecurity.GetMetadataPath(_worktreesDir, id);
            var wtDir = BridgePathSecurity.GetWorktreeDirectory(_worktreesDir, id);
            var meta = TryLoadMetadata(id);

            if (meta is null && !Directory.Exists(wtDir))
            {
                throw new BridgeException(404, $"Worktree \"{id}\" not found.", "worktree_not_found");
            }

            var canonicalWs = BridgePathSecurity.CanonicalizePath(Path.GetFullPath(_workspaceDir));
            await _git.EnsureGitAvailableAsync(canonicalWs, ct);

            if (!force && meta is not null && Directory.Exists(wtDir))
            {
                var live = await BuildWorktreeDtoFromMetaAsync(meta, includeStatus: true, ct);
                var dirtyRepos = live.Repos.Where(r => r.IsGitRepo && r.IsDirty).Select(r => r.RepoPath).ToList();
                if (dirtyRepos.Count > 0)
                {
                    throw new BridgeException(
                        409,
                        $"Worktree \"{id}\" has uncommitted changes in: {string.Join(", ", dirtyRepos)}. Pass force=true to delete anyway.",
                        "worktree_dirty");
                }

                var unmergedRepos = live.Repos.Where(r => r.IsGitRepo && r.AheadCount > 0).Select(r => r.RepoPath).ToList();
                if (unmergedRepos.Count > 0)
                {
                    throw new BridgeException(
                        409,
                        $"Worktree \"{id}\" has unmerged commits in: {string.Join(", ", unmergedRepos)}. Merge first or pass force=true to delete anyway.",
                        "worktree_unmerged");
                }
            }

            if (meta is not null)
            {
                // Remove children first (deepest path first), Hub last
                var orderedRepos = meta.Repos
                    .Where(r => r.IsGitRepo)
                    .OrderBy(r => r.RepoPath == "." ? 1 : 0)
                    .ThenByDescending(r => r.RepoPath.Length)
                    .ToList();

                foreach (var repo in orderedRepos)
                {
                    var mainRepoDir = repo.RepoPath == "." ? canonicalWs : Path.Combine(canonicalWs, repo.RepoPath);
                    var targetWtDir = repo.RepoPath == "." ? wtDir : Path.Combine(wtDir, repo.RepoPath);

                    if (BridgePathSecurity.IsGitRepository(mainRepoDir))
                    {
                        if (Directory.Exists(targetWtDir))
                        {
                            string[] removeArgs = force
                                ? ["worktree", "remove", "--force", "--", targetWtDir]
                                : ["worktree", "remove", "--", targetWtDir];

                            var remRes = await _git.RunAsync(mainRepoDir, removeArgs, BridgeGitRunner.DefaultWriteTimeoutSeconds, null, ct);
                            if (remRes.ExitCode != 0)
                            {
                                TryDeleteDirectory(targetWtDir);
                            }
                        }

                        await _git.RunAsync(mainRepoDir, ["worktree", "prune"], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);

                        if (deleteBranches && !string.IsNullOrWhiteSpace(repo.Branch))
                        {
                            var flag = force ? "-D" : "-d";
                            await _git.RunAsync(mainRepoDir, ["branch", flag, "--", repo.Branch], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
                        }
                    }
                }
            }

            TryDeleteDirectory(wtDir);
            if (File.Exists(metaPath))
            {
                try { File.Delete(metaPath); } catch { /* ignore */ }
            }
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task<BridgeReposSnapshotDto> GetReposSnapshotAsync(
        IReadOnlyList<string>? rootFolders,
        CancellationToken ct)
    {
        var canonicalWs = BridgePathSecurity.CanonicalizePath(Path.GetFullPath(_workspaceDir));
        await _git.EnsureGitAvailableAsync(canonicalWs, ct);

        var sanitizedRoots = SanitizeRootFolders(canonicalWs, rootFolders);
        var entries = new List<(string RepoPath, string FullPath, string Name, string? RootFolder)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (sanitizedRoots.Count > 0)
        {
            foreach (var rf in sanitizedRoots)
            {
                var rfFull = Path.Combine(canonicalWs, rf);
                if (!Directory.Exists(rfFull)) continue;

                foreach (var child in new DirectoryInfo(rfFull).GetDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (child.Name.StartsWith('.')) continue;
                    if (!BridgePathSecurity.IsEntrySafeWithinRoot(canonicalWs, child)) continue;

                    var relPath = BridgePathSecurity.ToRelativePosixPath(canonicalWs, child.FullName);
                    if (seen.Add(relPath))
                    {
                        entries.Add((relPath, child.FullName, child.Name, rf));
                    }
                }
            }
        }
        else
        {
            foreach (var discovered in _fsCore.DiscoverGitReposInWorktree("main", canonicalWs, null))
            {
                if (discovered.RepoPath == ".") continue;
                if (seen.Add(discovered.RepoPath))
                {
                    entries.Add((discovered.RepoPath, discovered.FullPath, discovered.Name, discovered.RootFolder));
                }
            }
        }

        var nestedGitSet = new HashSet<string>(
            entries.Where(e => BridgePathSecurity.IsGitRepository(e.FullPath)).Select(e => e.RepoPath),
            StringComparer.OrdinalIgnoreCase);

        var hub = await InspectSingleRepoAsync(canonicalWs, ".", Path.GetFileName(canonicalWs), null, nestedGitSet, ct);

        using var throttle = new SemaphoreSlim(4, 4);
        var tasks = entries.Select(async e =>
        {
            await throttle.WaitAsync(ct);
            try
            {
                return await InspectSingleRepoAsync(e.FullPath, e.RepoPath, e.Name, e.RootFolder, nestedGitSet, ct);
            }
            finally
            {
                throttle.Release();
            }
        }).ToArray();

        var repos = (await Task.WhenAll(tasks)).ToList();
        return new BridgeReposSnapshotDto(hub, repos);
    }

    public async Task<InitBridgeReposResponseDto> InitReposAsync(
        InitBridgeReposRequest req,
        CancellationToken ct)
    {
        if (req.RepoPaths is null || req.RepoPaths.Count == 0)
        {
            throw new BridgeException(400, "At least one repoPath is required.");
        }

        var defaultBranch = string.IsNullOrWhiteSpace(req.DefaultBranch) ? "main" : req.DefaultBranch.Trim();
        if (!TerminalTextPatterns.IsValidGitBranchName(defaultBranch))
        {
            throw new BridgeException(400, $"Invalid defaultBranch \"{defaultBranch}\".");
        }

        var canonicalWs = BridgePathSecurity.CanonicalizePath(Path.GetFullPath(_workspaceDir));
        await _git.EnsureGitAvailableAsync(canonicalWs, ct);

        var results = new List<InitBridgeRepoOutcomeDto>(req.RepoPaths.Count);

        foreach (var rawPath in req.RepoPaths)
        {
            var normPath = (rawPath ?? string.Empty).Trim().Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrEmpty(normPath))
            {
                results.Add(new InitBridgeRepoOutcomeDto(rawPath ?? string.Empty, false, Code: "invalid_path", Error: "Repository path is empty."));
                continue;
            }

            string targetDir;
            try
            {
                targetDir = normPath == "."
                    ? canonicalWs
                    : BridgePathSecurity.ResolveSafeWorktreePath(canonicalWs, normPath, allowEmpty: false);
            }
            catch (BridgeException ex)
            {
                results.Add(new InitBridgeRepoOutcomeDto(normPath, false, Code: ex.Code ?? "path_outside_worktree", Error: ex.Message));
                continue;
            }

            if (!Directory.Exists(targetDir))
            {
                results.Add(new InitBridgeRepoOutcomeDto(normPath, false, Code: "directory_not_found", Error: $"Directory not found: {normPath}"));
                continue;
            }

            if (BridgePathSecurity.IsGitRepository(targetDir))
            {
                results.Add(new InitBridgeRepoOutcomeDto(normPath, false, Code: "repo_already_git", Error: $"\"{normPath}\" is already a Git repository."));
                continue;
            }

            string? effectiveUserName = string.IsNullOrWhiteSpace(req.GitUserName) ? null : req.GitUserName.Trim();
            string? effectiveUserEmail = string.IsNullOrWhiteSpace(req.GitUserEmail) ? null : req.GitUserEmail.Trim();

            if (req.CreateInitialCommit)
            {
                effectiveUserName ??= await _git.GetConfigValueAsync(targetDir, "user.name", ct);
                effectiveUserEmail ??= await _git.GetConfigValueAsync(targetDir, "user.email", ct);

                if (string.IsNullOrWhiteSpace(effectiveUserName) || string.IsNullOrWhiteSpace(effectiveUserEmail))
                {
                    results.Add(new InitBridgeRepoOutcomeDto(
                        normPath,
                        Ok: false,
                        Code: "git_identity_missing",
                        Error: "Git user.name and user.email must be configured or provided in the request to create an initial commit."));
                    continue;
                }
            }

            var gitignorePath = Path.Combine(targetDir, ".gitignore");
            var hadGitignore = File.Exists(gitignorePath);
            string? priorGitignore = hadGitignore ? await File.ReadAllTextAsync(gitignorePath, ct) : null;

            try
            {
                await EnsureSafetyGitignoreAsync(gitignorePath, priorGitignore, ct);

                var initRes = await _git.RunAsync(targetDir, ["init", "-b", defaultBranch], BridgeGitRunner.DefaultWriteTimeoutSeconds, null, ct);
                if (initRes.ExitCode != 0)
                {
                    throw new InvalidOperationException($"git init failed: {initRes.Stderr.Trim()}");
                }

                string? commitSha = null;
                if (req.CreateInitialCommit)
                {
                    var addRes = await _git.RunAsync(targetDir, ["add", "-A"], BridgeGitRunner.DefaultWriteTimeoutSeconds, null, ct);
                    if (addRes.ExitCode != 0)
                    {
                        throw new InvalidOperationException($"git add failed: {addRes.Stderr.Trim()}");
                    }

                    var commitArgs = new List<string>
                    {
                        "-c", $"user.name={effectiveUserName}",
                        "-c", $"user.email={effectiveUserEmail}",
                        "commit",
                        "-m", "chore: initial local repository commit"
                    };

                    var commitRes = await _git.RunAsync(targetDir, commitArgs, BridgeGitRunner.DefaultWriteTimeoutSeconds, null, ct);
                    if (commitRes.ExitCode != 0)
                    {
                        throw new InvalidOperationException($"git commit failed: {(string.IsNullOrWhiteSpace(commitRes.Stderr) ? commitRes.Stdout : commitRes.Stderr).Trim()}");
                    }

                    commitSha = await _git.GetHeadShaAsync(targetDir, ct);
                }

                results.Add(new InitBridgeRepoOutcomeDto(
                    RepoPath: normPath,
                    Ok: true,
                    Branch: defaultBranch,
                    InitialCommitSha: commitSha));
            }
            catch (Exception ex)
            {
                // Atomic rollback of .git and .gitignore
                TryDeleteDirectory(Path.Combine(targetDir, ".git"));
                try
                {
                    if (hadGitignore && priorGitignore is not null)
                    {
                        await File.WriteAllTextAsync(gitignorePath, priorGitignore, new UTF8Encoding(false), ct);
                    }
                    else if (!hadGitignore && File.Exists(gitignorePath))
                    {
                        File.Delete(gitignorePath);
                    }
                }
                catch { /* ignore */ }

                results.Add(new InitBridgeRepoOutcomeDto(
                    RepoPath: normPath,
                    Ok: false,
                    Code: "init_failed",
                    Error: ex.Message));
            }
        }

        return new InitBridgeReposResponseDto(
            Ok: results.All(r => r.Ok),
            Results: results);
    }

    public async Task<BridgeRepoInfoDto> BindRepoRemoteAsync(
        BindBridgeRepoRemoteRequest req,
        CancellationToken ct)
    {
        var normPath = (req.RepoPath ?? string.Empty).Trim().Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrEmpty(normPath))
        {
            throw new BridgeException(400, "repoPath is required.");
        }

        var originUrl = (req.OriginUrl ?? string.Empty).Trim();
        if (!TerminalTextPatterns.IsValidRemoteUrl(originUrl))
        {
            throw new BridgeException(400, "A valid originUrl is required.");
        }

        string? upstreamUrl = null;
        if (!string.IsNullOrWhiteSpace(req.UpstreamUrl))
        {
            upstreamUrl = req.UpstreamUrl.Trim();
            if (!TerminalTextPatterns.IsValidRemoteUrl(upstreamUrl))
            {
                throw new BridgeException(400, "Invalid upstreamUrl.");
            }
        }

        var canonicalWs = BridgePathSecurity.CanonicalizePath(Path.GetFullPath(_workspaceDir));
        await _git.EnsureGitAvailableAsync(canonicalWs, ct);

        var targetDir = normPath == "."
            ? canonicalWs
            : BridgePathSecurity.ResolveSafeWorktreePath(canonicalWs, normPath, allowEmpty: false);

        if (!Directory.Exists(targetDir))
        {
            throw new BridgeException(404, $"Directory not found: {normPath}", "directory_not_found");
        }
        if (!BridgePathSecurity.IsGitRepository(targetDir))
        {
            throw new BridgeException(400, $"\"{normPath}\" is not a Git repository.");
        }

        var existingOrigin = await _git.GetRemoteUrlAsync(targetDir, "origin", ct);
        if (existingOrigin is not null && !req.Force)
        {
            throw new BridgeException(
                409,
                $"Remote \"origin\" already exists on \"{normPath}\" ({existingOrigin}). Pass force=true to update it.",
                "remote_already_exists");
        }

        string[] originArgs = existingOrigin is not null
            ? ["remote", "set-url", "origin", "--", originUrl]
            : ["remote", "add", "origin", "--", originUrl];

        var originRes = await _git.RunAsync(targetDir, originArgs, BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
        if (originRes.ExitCode != 0)
        {
            throw new BridgeException(500, $"Failed to configure origin remote: {originRes.Stderr.Trim()}");
        }

        if (upstreamUrl is not null)
        {
            var existingUpstream = await _git.GetRemoteUrlAsync(targetDir, "upstream", ct);
            if (existingUpstream is not null && !req.Force)
            {
                throw new BridgeException(
                    409,
                    $"Remote \"upstream\" already exists on \"{normPath}\" ({existingUpstream}). Pass force=true to update it.",
                    "remote_already_exists");
            }

            string[] upstreamArgs = existingUpstream is not null
                ? ["remote", "set-url", "upstream", "--", upstreamUrl]
                : ["remote", "add", "upstream", "--", upstreamUrl];

            var upstreamRes = await _git.RunAsync(targetDir, upstreamArgs, BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
            if (upstreamRes.ExitCode != 0)
            {
                throw new BridgeException(500, $"Failed to configure upstream remote: {upstreamRes.Stderr.Trim()}");
            }
        }

        var rootFolder = normPath.Contains('/') ? normPath[..normPath.IndexOf('/')] : null;
        return await InspectSingleRepoAsync(targetDir, normPath, Path.GetFileName(targetDir), rootFolder, [], ct);
    }

    private async Task<BridgeWorktreeDto> BuildMainWorktreeDtoAsync(
        IReadOnlyList<string>? rootFolders,
        bool includeStatus,
        CancellationToken ct)
    {
        var canonicalWs = BridgePathSecurity.CanonicalizePath(Path.GetFullPath(_workspaceDir));
        var discovered = _fsCore.DiscoverGitReposInWorktree("main", canonicalWs, rootFolders);
        var nestedRepoPaths = new HashSet<string>(
            discovered.Where(d => d.RepoPath != ".").Select(d => d.RepoPath),
            StringComparer.OrdinalIgnoreCase);

        var repoStates = new List<BridgeWorktreeRepoStateDto>(discovered.Count);
        var anyConflict = false;
        var hubBranch = "main";

        foreach (var d in discovered)
        {
            if (includeStatus)
            {
                var (state, conflict, _) = await ComputeRepoStateAsync(
                    repoDir: d.FullPath,
                    mainRepoDir: d.FullPath,
                    repoPath: d.RepoPath,
                    name: d.Name,
                    expectedBranch: "main",
                    baseBranch: "main",
                    isGitRepo: true,
                    isMainWorktree: true,
                    nestedRepoPaths: nestedRepoPaths,
                    ct: ct);
                repoStates.Add(state);
                if (conflict) anyConflict = true;
                if (d.RepoPath == "." && !string.IsNullOrWhiteSpace(state.Branch))
                {
                    hubBranch = state.Branch;
                }
            }
            else
            {
                var fast = BridgePathSecurity.TryReadFastGitRepoInfo(d.FullPath, d.RepoPath);
                var br = fast?.Branch ?? "main";
                if (d.RepoPath == ".") hubBranch = br;
                repoStates.Add(new BridgeWorktreeRepoStateDto(
                    RepoPath: d.RepoPath,
                    Name: d.Name,
                    Branch: br,
                    BaseBranch: br,
                    IsGitRepo: true,
                    HasRemote: fast?.HasRemote ?? false,
                    IsDirty: false,
                    ChangedFilesCount: 0,
                    AheadCount: 0,
                    BehindCount: 0));
            }
        }

        var modifiedRepos = repoStates.Count(r => r.IsDirty || r.AheadCount > 0);
        var totalChanged = repoStates.Sum(r => r.ChangedFilesCount);
        var status = anyConflict ? "conflict" : (totalChanged > 0 ? "dirty" : "ready");
        var createdAt = Directory.Exists(canonicalWs)
            ? Directory.GetCreationTimeUtc(canonicalWs).ToString("O")
            : DateTime.UtcNow.ToString("O");

        return new BridgeWorktreeDto(
            Id: "main",
            Name: "Main",
            Kind: "main",
            Path: canonicalWs,
            Branch: hubBranch,
            BaseBranch: hubBranch,
            WorkitemId: null,
            Status: status,
            ModifiedReposCount: modifiedRepos,
            ChangedFilesCount: totalChanged,
            CreatedAt: createdAt,
            Repos: repoStates);
    }

    private async Task<BridgeWorktreeDto> BuildWorktreeDtoFromMetaAsync(
        WorktreeMetadataRecord meta,
        bool includeStatus,
        CancellationToken ct)
    {
        var canonicalWs = BridgePathSecurity.CanonicalizePath(Path.GetFullPath(_workspaceDir));
        var wtDir = BridgePathSecurity.GetWorktreeDirectory(_worktreesDir, meta.Id);
        var wtExists = Directory.Exists(wtDir);

        var nestedRepoPaths = new HashSet<string>(
            meta.Repos.Where(r => r.IsGitRepo && r.RepoPath != ".").Select(r => r.RepoPath),
            StringComparer.OrdinalIgnoreCase);

        var repoStates = new List<BridgeWorktreeRepoStateDto>(meta.Repos.Count);
        var anyBroken = !wtExists;
        var anyConflict = false;

        foreach (var r in meta.Repos)
        {
            var repoDir = r.RepoPath == "." ? wtDir : Path.Combine(wtDir, r.RepoPath);
            var mainRepoDir = r.RepoPath == "." ? canonicalWs : Path.Combine(canonicalWs, r.RepoPath);

            if (!r.IsGitRepo)
            {
                repoStates.Add(new BridgeWorktreeRepoStateDto(
                    RepoPath: r.RepoPath,
                    Name: r.Name,
                    Branch: r.Branch,
                    BaseBranch: r.BaseBranch,
                    IsGitRepo: false,
                    HasRemote: false,
                    IsDirty: false,
                    ChangedFilesCount: 0,
                    AheadCount: 0,
                    BehindCount: 0,
                    Error: "Not a Git repository"));
                continue;
            }

            if (!wtExists)
            {
                repoStates.Add(new BridgeWorktreeRepoStateDto(
                    RepoPath: r.RepoPath,
                    Name: r.Name,
                    Branch: r.Branch,
                    BaseBranch: r.BaseBranch,
                    IsGitRepo: true,
                    HasRemote: false,
                    IsDirty: false,
                    ChangedFilesCount: 0,
                    AheadCount: 0,
                    BehindCount: 0,
                    Error: "Worktree directory is missing"));
                continue;
            }

            if (includeStatus)
            {
                var (state, conflict, broken) = await ComputeRepoStateAsync(
                    repoDir: repoDir,
                    mainRepoDir: mainRepoDir,
                    repoPath: r.RepoPath,
                    name: r.Name,
                    expectedBranch: r.Branch,
                    baseBranch: r.BaseBranch,
                    isGitRepo: true,
                    isMainWorktree: false,
                    nestedRepoPaths: nestedRepoPaths,
                    ct: ct);

                repoStates.Add(state);
                if (conflict) anyConflict = true;
                if (broken) anyBroken = true;
            }
            else
            {
                var hasGit = BridgePathSecurity.IsGitRepository(repoDir);
                if (!hasGit) anyBroken = true;
                var fast = hasGit ? BridgePathSecurity.TryReadFastGitRepoInfo(repoDir, r.RepoPath) : null;
                repoStates.Add(new BridgeWorktreeRepoStateDto(
                    RepoPath: r.RepoPath,
                    Name: r.Name,
                    Branch: fast?.Branch ?? r.Branch,
                    BaseBranch: r.BaseBranch,
                    IsGitRepo: true,
                    HasRemote: fast?.HasRemote ?? false,
                    IsDirty: false,
                    ChangedFilesCount: 0,
                    AheadCount: 0,
                    BehindCount: 0,
                    Error: hasGit ? null : "Worktree checkout is missing"));
            }
        }

        var modifiedRepos = repoStates.Count(r => r.IsGitRepo && (r.IsDirty || r.AheadCount > 0));
        var totalChanged = repoStates.Sum(r => r.ChangedFilesCount);
        var status = anyBroken
            ? "broken"
            : anyConflict
                ? "conflict"
                : totalChanged > 0
                    ? "dirty"
                    : "ready";

        return new BridgeWorktreeDto(
            Id: meta.Id,
            Name: meta.Name,
            Kind: meta.Kind,
            Path: wtExists ? BridgePathSecurity.CanonicalizePath(Path.GetFullPath(wtDir)) : Path.GetFullPath(wtDir),
            Branch: meta.Branch,
            BaseBranch: meta.BaseBranch,
            WorkitemId: meta.WorkitemId,
            Status: status,
            ModifiedReposCount: modifiedRepos,
            ChangedFilesCount: totalChanged,
            CreatedAt: meta.CreatedAt,
            Repos: repoStates);
    }

    private async Task<(BridgeWorktreeRepoStateDto State, bool HasConflict, bool IsBroken)> ComputeRepoStateAsync(
        string repoDir,
        string mainRepoDir,
        string repoPath,
        string name,
        string expectedBranch,
        string baseBranch,
        bool isGitRepo,
        bool isMainWorktree,
        HashSet<string> nestedRepoPaths,
        CancellationToken ct)
    {
        if (!isGitRepo)
        {
            return (new BridgeWorktreeRepoStateDto(
                repoPath, name, expectedBranch, baseBranch, false, false, false, 0, 0, 0, "Not a Git repository"), false, false);
        }

        if (!Directory.Exists(repoDir) || !BridgePathSecurity.IsGitRepository(repoDir))
        {
            // Check if main repo simply has an unborn HEAD (0 commits) — report cleanly without flagging worktree broken
            if (!isMainWorktree && BridgePathSecurity.IsGitRepository(mainRepoDir) && !await _git.HasValidHeadAsync(mainRepoDir, ct))
            {
                return (new BridgeWorktreeRepoStateDto(
                    repoPath, name, expectedBranch, baseBranch, true, false, false, 0, 0, 0, "Repository has no commits yet"), false, false);
            }

            return (new BridgeWorktreeRepoStateDto(
                repoPath, name, expectedBranch, baseBranch, true, false, false, 0, 0, 0, "Worktree checkout is missing or broken"), false, true);
        }

        var branch = await _git.GetCurrentBranchAsync(repoDir, ct) ?? expectedBranch;
        var originUrl = await _git.GetRemoteUrlAsync(repoDir, "origin", ct);
        var statusRes = await _git.GetStatusPorcelainAsync(repoDir, null, ct);

        if (statusRes.ExitCode != 0)
        {
            return (new BridgeWorktreeRepoStateDto(
                repoPath, name, branch, baseBranch, true, originUrl is not null, false, 0, 0, 0,
                string.IsNullOrWhiteSpace(statusRes.Stderr) ? "git status failed" : statusRes.Stderr.Trim()), false, true);
        }

        var entries = FilterRepoPorcelainEntries(repoPath, statusRes.Stdout, nestedRepoPaths);
        var hasConflict = entries.Any(e => BridgeGitRunner.IsUnmergedStatusCode(e.StatusCode));
        var changedCount = entries.Count;

        int behind = 0, ahead = 0;
        if (isMainWorktree)
        {
            // Compare against configured upstream if any
            var upRes = await _git.RunAsync(repoDir, ["rev-parse", "--abbrev-ref", "@{u}"], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
            if (upRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(upRes.Stdout))
            {
                (behind, ahead) = await _git.GetAheadBehindAsync(repoDir, upRes.Stdout.Trim(), "HEAD", ct);
            }
        }
        else
        {
            var effectiveBase = await ResolveCompareBaseRefAsync(repoDir, baseBranch, ct);
            if (effectiveBase is not null)
            {
                (behind, ahead) = await _git.GetAheadBehindAsync(repoDir, effectiveBase, "HEAD", ct);
            }
        }

        return (new BridgeWorktreeRepoStateDto(
            RepoPath: repoPath,
            Name: name,
            Branch: branch,
            BaseBranch: isMainWorktree ? branch : baseBranch,
            IsGitRepo: true,
            HasRemote: originUrl is not null,
            IsDirty: changedCount > 0,
            ChangedFilesCount: changedCount,
            AheadCount: ahead,
            BehindCount: behind,
            Error: null), hasConflict, false);
    }

    private async Task<BridgeRepoInfoDto> InspectSingleRepoAsync(
        string fullPath,
        string repoPath,
        string name,
        string? rootFolder,
        HashSet<string> nestedGitSet,
        CancellationToken ct)
    {
        if (!BridgePathSecurity.IsGitRepository(fullPath))
        {
            return new BridgeRepoInfoDto(
                RepoPath: repoPath,
                Name: name,
                RootFolder: rootFolder,
                IsGitRepo: false,
                Status: "not-git",
                Branch: null,
                OriginUrl: null,
                UpstreamUrl: null,
                IsDirty: false,
                ChangedFilesCount: 0,
                HasCommits: false);
        }

        var hasCommits = await _git.HasValidHeadAsync(fullPath, ct);
        var branch = await _git.GetCurrentBranchAsync(fullPath, ct);
        var originUrl = await _git.GetRemoteUrlAsync(fullPath, "origin", ct);
        var upstreamUrl = await _git.GetRemoteUrlAsync(fullPath, "upstream", ct);
        var statusRes = await _git.GetStatusPorcelainAsync(fullPath, null, ct);
        var entries = statusRes.ExitCode == 0
            ? FilterRepoPorcelainEntries(repoPath, statusRes.Stdout, nestedGitSet)
            : [];

        return new BridgeRepoInfoDto(
            RepoPath: repoPath,
            Name: name,
            RootFolder: rootFolder,
            IsGitRepo: true,
            Status: originUrl is not null ? "git-remote" : "git-local-only",
            Branch: branch,
            OriginUrl: originUrl,
            UpstreamUrl: upstreamUrl,
            IsDirty: entries.Count > 0,
            ChangedFilesCount: entries.Count,
            HasCommits: hasCommits);
    }

    private async Task<(string BaseRef, string BaseBranchName)> ResolveBaseBranchForRepoAsync(
        string mainRepoDir,
        string requestedBaseBranch,
        CancellationToken ct)
    {
        if (await _git.RefExistsAsync(mainRepoDir, $"refs/heads/{requestedBaseBranch}", ct))
        {
            return (requestedBaseBranch, requestedBaseBranch);
        }

        if (await _git.RefExistsAsync(mainRepoDir, $"refs/remotes/origin/{requestedBaseBranch}", ct))
        {
            return ($"origin/{requestedBaseBranch}", requestedBaseBranch);
        }

        var sym = await _git.RunAsync(mainRepoDir, ["symbolic-ref", "--short", "HEAD"], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
        if (sym.ExitCode == 0 && !string.IsNullOrWhiteSpace(sym.Stdout))
        {
            var current = sym.Stdout.Trim();
            return (current, current);
        }

        var sha = await _git.GetHeadShaAsync(mainRepoDir, ct)
            ?? throw new BridgeException(409, "Repository has no resolvable HEAD commit.", "unborn_head");
        return (sha, sha);
    }

    private async Task<string?> ResolveCompareBaseRefAsync(string repoDir, string baseBranch, CancellationToken ct)
    {
        if (await _git.RefExistsAsync(repoDir, $"refs/heads/{baseBranch}", ct)) return baseBranch;
        if (await _git.RefExistsAsync(repoDir, $"refs/remotes/origin/{baseBranch}", ct)) return $"origin/{baseBranch}";
        var rev = await _git.RunAsync(repoDir, ["rev-parse", "--verify", $"{baseBranch}^{{commit}}"], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
        return rev.ExitCode == 0 ? baseBranch : null;
    }

    private async Task AddSingleWorktreeAsync(
        string mainRepoDir,
        string targetWtDir,
        string repoPathLabel,
        string branch,
        string baseRef,
        bool reuseExistingBranch,
        List<(string MainRepoDir, string WtPath, string? CreatedBranch)> rollback,
        CancellationToken ct)
    {
        var branchExists = await _git.RefExistsAsync(mainRepoDir, $"refs/heads/{branch}", ct);
        if (branchExists)
        {
            if (!reuseExistingBranch)
            {
                throw new BridgeException(
                    409,
                    $"Branch \"{branch}\" already exists in \"{repoPathLabel}\".",
                    "branch_already_exists");
            }

            var attachRes = await _git.RunAsync(
                mainRepoDir,
                ["worktree", "add", "--", targetWtDir, branch],
                BridgeGitRunner.DefaultWriteTimeoutSeconds,
                null,
                ct);

            if (attachRes.ExitCode != 0)
            {
                throw new BridgeException(
                    409,
                    $"Failed to attach existing branch \"{branch}\" in \"{repoPathLabel}\": {attachRes.Stderr.Trim()}",
                    "branch_already_exists");
            }

            rollback.Add((mainRepoDir, targetWtDir, null));
            return;
        }

        var addRes = await _git.RunAsync(
            mainRepoDir,
            ["worktree", "add", "-b", branch, "--", targetWtDir, baseRef],
            BridgeGitRunner.DefaultWriteTimeoutSeconds,
            null,
            ct);

        if (addRes.ExitCode != 0)
        {
            throw new BridgeException(
                500,
                $"git worktree add failed for \"{repoPathLabel}\": {(string.IsNullOrWhiteSpace(addRes.Stderr) ? addRes.Stdout : addRes.Stderr).Trim()}");
        }

        rollback.Add((mainRepoDir, targetWtDir, branch));
    }

    private async Task RollbackCreatedWorktreesAsync(
        List<(string MainRepoDir, string WtPath, string? CreatedBranch)> rollback,
        string wtDir)
    {
        for (var i = rollback.Count - 1; i >= 0; i--)
        {
            var (mainRepoDir, wtPath, createdBranch) = rollback[i];
            var removed = false;
            try
            {
                var remRes = await _git.RunAsync(mainRepoDir, ["worktree", "remove", "--force", "--", wtPath], BridgeGitRunner.DefaultWriteTimeoutSeconds);
                removed = remRes.ExitCode == 0;
            }
            catch { /* best effort */ }

            if (!removed)
            {
                // Ensure the worktree directory is gone before pruning so `git worktree prune`
                // releases the branch lock and `git branch -D` can succeed cleanly.
                TryDeleteDirectory(wtPath);
            }

            try
            {
                await _git.RunAsync(mainRepoDir, ["worktree", "prune"], BridgeGitRunner.DefaultReadTimeoutSeconds);
            }
            catch { /* best effort */ }

            if (!string.IsNullOrEmpty(createdBranch))
            {
                try
                {
                    await _git.RunAsync(mainRepoDir, ["branch", "-D", "--", createdBranch], BridgeGitRunner.DefaultReadTimeoutSeconds);
                }
                catch { /* best effort */ }
            }
        }

        TryDeleteDirectory(wtDir);
    }

    private async Task<bool> IsWorktreeHealthyAsync(WorktreeMetadataRecord meta, string wtDir, CancellationToken ct)
    {
        if (!Directory.Exists(wtDir)) return false;
        var canonicalWs = BridgePathSecurity.CanonicalizePath(Path.GetFullPath(_workspaceDir));
        foreach (var r in meta.Repos)
        {
            if (!r.IsGitRepo) continue;
            var target = r.RepoPath == "." ? wtDir : Path.Combine(wtDir, r.RepoPath);
            if (BridgePathSecurity.IsGitRepository(target)) continue;

            // Unborn main repo (0 commits) legitimately has no worktree checkout
            var mainDir = r.RepoPath == "." ? canonicalWs : Path.Combine(canonicalWs, r.RepoPath);
            if (BridgePathSecurity.IsGitRepository(mainDir) && !await _git.HasValidHeadAsync(mainDir, ct))
            {
                continue;
            }

            return false;
        }
        return true;
    }

    private List<(string RelPath, string FullPath, string Name)> CollectChildCandidates(
        string canonicalWs,
        List<string> rootFolders,
        HashSet<string>? explicitRepoPaths)
    {
        var result = new List<(string RelPath, string FullPath, string Name)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (explicitRepoPaths is not null)
        {
            foreach (var rel in explicitRepoPaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (rel == ".") continue;
                var full = BridgePathSecurity.ResolveSafeWorktreePath(canonicalWs, rel, allowEmpty: false);
                if (!Directory.Exists(full))
                {
                    throw new BridgeException(404, $"Repository directory not found: {rel}", "directory_not_found");
                }
                if (seen.Add(rel))
                {
                    result.Add((rel, full, Path.GetFileName(full)));
                }
            }
            return result;
        }

        if (rootFolders.Count > 0)
        {
            foreach (var rf in rootFolders)
            {
                var rfFull = Path.Combine(canonicalWs, rf);
                if (!Directory.Exists(rfFull)) continue;

                foreach (var child in new DirectoryInfo(rfFull).GetDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (child.Name.StartsWith('.')) continue;
                    if (!BridgePathSecurity.IsEntrySafeWithinRoot(canonicalWs, child)) continue;

                    var rel = BridgePathSecurity.ToRelativePosixPath(canonicalWs, child.FullName);
                    if (seen.Add(rel))
                    {
                        result.Add((rel, child.FullName, child.Name));
                    }
                }
            }
            return result;
        }

        // Neither rootFolders nor explicitRepoPaths supplied -> discover all nested git repos
        foreach (var d in _fsCore.DiscoverGitReposInWorktree("main", canonicalWs, null))
        {
            if (d.RepoPath == ".") continue;
            if (seen.Add(d.RepoPath))
            {
                result.Add((d.RepoPath, d.FullPath, d.Name));
            }
        }

        return result;
    }

    private static List<string> SanitizeRootFolders(string canonicalWs, IReadOnlyList<string>? raw)
    {
        var list = new List<string>();
        if (raw is null) return list;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var norm = item.Trim().Replace('\\', '/').Trim('/');
            if (norm.Length == 0 || norm == ".") continue;
            // Validate strictly inside workspace
            var resolved = BridgePathSecurity.ResolveSafeWorktreePath(canonicalWs, norm, allowEmpty: false);
            var cleanRel = BridgePathSecurity.ToRelativePosixPath(canonicalWs, resolved);
            if (seen.Add(cleanRel))
            {
                list.Add(cleanRel);
            }
        }

        return list;
    }

    private static HashSet<string>? SanitizeExplicitRepoPaths(string canonicalWs, IReadOnlyList<string>? raw)
    {
        if (raw is null || raw.Count == 0) return null;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var norm = item.Trim().Replace('\\', '/').Trim('/');
            if (norm == "" || norm == ".")
            {
                set.Add(".");
                continue;
            }
            var resolved = BridgePathSecurity.ResolveSafeWorktreePath(canonicalWs, norm, allowEmpty: false);
            set.Add(BridgePathSecurity.ToRelativePosixPath(canonicalWs, resolved));
        }
        return set;
    }

    private static List<GitPorcelainEntry> FilterRepoPorcelainEntries(
        string repoPath,
        string porcelainStdout,
        HashSet<string> nestedRepoPaths)
    {
        var entries = BridgeGitRunner.ParsePorcelainOutput(porcelainStdout);
        if (repoPath != "." || nestedRepoPaths.Count == 0) return entries;

        return entries
            .Where(e => !nestedRepoPaths.Contains(e.NormalizedPath.TrimEnd('/')))
            .ToList();
    }

    private static List<string> ParseMergeTreeConflictFiles(string stdout)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(stdout)) return files;

        var lines = stdout.Replace("\r\n", "\n").Split('\n');
        // Line 0 is the merged tree OID; lines 1..blank are conflicted file names (--name-only)
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) break;
            if (seen.Add(line))
            {
                files.Add(line);
            }
        }

        return files;
    }

    private static async Task EnsureSafetyGitignoreAsync(
        string gitignorePath,
        string? existingContent,
        CancellationToken ct)
    {
        var existingLines = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(existingContent))
        {
            foreach (var line in existingContent.Replace("\r\n", "\n").Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0)
                {
                    existingLines.Add(trimmed);
                    if (trimmed.StartsWith('/'))
                    {
                        existingLines.Add(trimmed[1..]);
                    }
                }
            }
        }

        var missing = SafetyGitignoreLines.Where(rule => !existingLines.Contains(rule)).ToList();
        if (missing.Count == 0 && existingContent is not null) return;

        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(existingContent))
        {
            sb.Append(existingContent);
            if (!existingContent.EndsWith('\n')) sb.Append('\n');
            sb.Append('\n');
        }
        sb.AppendLine("# Luna safety exclusions");
        foreach (var rule in missing)
        {
            sb.AppendLine(rule);
        }

        await File.WriteAllTextAsync(gitignorePath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Ignore cleanup failure
        }
    }
}
