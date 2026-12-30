using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LunaTerminalBridge;

internal readonly record struct DiscoveredRepoEntry(
    string RepoPath,
    string FullPath,
    string Name,
    string? RootFolder
);

internal sealed class FilesystemBridgeCore(
    string workspaceDir,
    string worktreesDir,
    BridgeGitRunner git,
    WorktreeWatcherHub watcherHub)
{
    public const long DefaultMaxFileBytes = 2 * 1024 * 1024;
    public const long MinMaxFileBytes = 1024;
    public const long MaxAllowedFileBytes = 10 * 1024 * 1024;
    public const long MaxScanFileBytes = 1024 * 1024;
    public const int DefaultMaxSearchResults = 500;
    public const int MaxAllowedSearchResults = 2000;
    public const int DefaultMaxMatchesPerFile = 100;
    public const int MaxAllowedMatchesPerFile = 500;
    private const int MaxSnippetLength = 240;
    private const int SnippetContextChars = 80;
    private static readonly TimeSpan DynamicRegexTimeout = TimeSpan.FromMilliseconds(250);

    public static readonly string[] DefaultExcludedDirectories =
    [
        "node_modules", ".git", "dist", "lib", ".bin", "bin", "obj"
    ];

    private static readonly HashSet<string> ScanSkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "dist", "lib", ".bin", "bin", "obj", ".vs", ".idea"
    };

    internal static readonly HashSet<string> RepoDiscoverySkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", "dist", "lib", ".bin", ".vs", ".idea", "runtime", "tmp"
    };

    private readonly string _workspaceDir = workspaceDir;
    private readonly string _worktreesDir = worktreesDir;
    private readonly BridgeGitRunner _git = git;
    private readonly WorktreeWatcherHub _watcherHub = watcherHub;

    public List<BridgeTreeNodeDto> GetTree(
        string? worktree,
        string? relativePath,
        int? depth,
        bool includeHidden,
        string? excludedDirsCsv,
        string? excludedExtsCsv,
        bool includeRepoInfo)
    {
        var resolvedWt = BridgePathSecurity.ResolveWorktreeRoot(_workspaceDir, _worktreesDir, worktree);
        var targetDir = BridgePathSecurity.ResolveSafeWorktreePath(resolvedWt.CanonicalRoot, relativePath, allowEmpty: true);

        if (!Directory.Exists(targetDir))
        {
            throw new BridgeException(404, $"Directory not found: {relativePath}", "directory_not_found");
        }

        var maxDepth = Math.Clamp(depth ?? 2, 1, 10);
        var excludedDirs = ParseExcludedDirs(excludedDirsCsv);
        var excludedExts = ParseExcludedExts(excludedExtsCsv);

        return ReadDirectoryNodes(
            resolvedWt.CanonicalRoot,
            targetDir,
            currentDepth: 1,
            maxDepth: maxDepth,
            includeHidden: includeHidden,
            excludedDirs: excludedDirs,
            excludedExts: excludedExts,
            includeRepoInfo: includeRepoInfo);
    }

    public async Task<BridgeFileContentDto> ReadFileAsync(
        string? worktree,
        string? workspace,
        string? relativePath,
        long? maxBytes,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new BridgeException(400, "File path is required.");
        }

        var resolvedWt = BridgePathSecurity.ResolveWorktreeRoot(_workspaceDir, _worktreesDir, worktree);
        var workspaceEcho = ResolveWorkspaceEcho(workspace, resolvedWt.WorktreeId);
        var fullPath = BridgePathSecurity.ResolveSafeWorktreePath(resolvedWt.CanonicalRoot, relativePath, allowEmpty: false);

        if (!File.Exists(fullPath))
        {
            throw new BridgeException(404, $"File not found: {relativePath}", "file_not_found");
        }

        var info = new FileInfo(fullPath);
        var relPosix = BridgePathSecurity.ToRelativePosixPath(resolvedWt.CanonicalRoot, info.FullName);
        var language = BridgePathSecurity.DetectLanguage(info.Name, info.Extension);
        var clampedMax = Math.Clamp(maxBytes ?? DefaultMaxFileBytes, MinMaxFileBytes, MaxAllowedFileBytes);

        if (info.Length > clampedMax)
        {
            return new BridgeFileContentDto(
                Workspace: workspaceEcho,
                Worktree: resolvedWt.WorktreeId,
                Path: relPosix,
                Name: info.Name,
                Extension: info.Extension,
                Language: "plaintext",
                Kind: "binary",
                Size: info.Length,
                LastModifiedUtc: info.LastWriteTimeUtc,
                Content: $"File exceeds maximum preview size ({info.Length:N0} bytes > {clampedMax:N0} bytes).");
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, ct);
        if (BridgePathSecurity.IsLikelyBinary(bytes))
        {
            return new BridgeFileContentDto(
                Workspace: workspaceEcho,
                Worktree: resolvedWt.WorktreeId,
                Path: relPosix,
                Name: info.Name,
                Extension: info.Extension,
                Language: "plaintext",
                Kind: "binary",
                Size: info.Length,
                LastModifiedUtc: info.LastWriteTimeUtc,
                Content: "Binary file preview is not supported.");
        }

        var content = Encoding.UTF8.GetString(bytes);
        var kind = language == "markdown" ? "markdown" : "code";

        return new BridgeFileContentDto(
            Workspace: workspaceEcho,
            Worktree: resolvedWt.WorktreeId,
            Path: relPosix,
            Name: info.Name,
            Extension: info.Extension,
            Language: language,
            Kind: kind,
            Size: info.Length,
            LastModifiedUtc: info.LastWriteTimeUtc,
            Content: content);
    }

    public async Task<BridgeFileContentDto> WriteFileAsync(
        string? worktree,
        string? workspace,
        string? relativePath,
        WriteBridgeFileRequest req,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new BridgeException(400, "File path is required.");
        }

        var content = req.Content ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(content) > MaxAllowedFileBytes)
        {
            throw new BridgeException(413, $"File content exceeds maximum size of {MaxAllowedFileBytes} bytes.");
        }

        var resolvedWt = BridgePathSecurity.ResolveWorktreeRoot(_workspaceDir, _worktreesDir, worktree);
        var fullPath = BridgePathSecurity.ResolveSafeWorktreePath(resolvedWt.CanonicalRoot, relativePath, allowEmpty: false);

        if (string.Equals(fullPath, resolvedWt.CanonicalRoot, StringComparison.Ordinal))
        {
            throw new BridgeException(400, "File path cannot point to the worktree root directory.");
        }

        BridgePathSecurity.EnsureNotGitMetadataPath(resolvedWt.CanonicalRoot, fullPath);

        if (Directory.Exists(fullPath))
        {
            throw new BridgeException(400, "Target path is a directory.");
        }

        var parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            if (!BridgePathSecurity.IsWithinRoot(resolvedWt.CanonicalRoot, BridgePathSecurity.CanonicalizePath(parentDir)))
            {
                throw new BridgeException(403, "Parent directory escapes the target worktree root.", "path_outside_worktree");
            }
            Directory.CreateDirectory(parentDir);
        }

        var existed = File.Exists(fullPath);
        await File.WriteAllTextAsync(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
        var relPosix = BridgePathSecurity.ToRelativePosixPath(resolvedWt.CanonicalRoot, fullPath);
        _watcherHub.NotifyBridgeWrite(resolvedWt.CanonicalRoot, relPosix, existed ? "changed" : "created");
        return await ReadFileAsync(resolvedWt.WorktreeId, workspace, relativePath, MaxAllowedFileBytes, ct);
    }

    public async Task<ScanBridgeFilesResponseDto> ScanFilesAsync(
        string? worktree,
        string? workspace,
        ScanBridgeFilesRequest req,
        CancellationToken ct)
    {
        var resolvedWt = BridgePathSecurity.ResolveWorktreeRoot(_workspaceDir, _worktreesDir, worktree);
        var workspaceEcho = ResolveWorkspaceEcho(workspace, resolvedWt.WorktreeId);

        var patterns = (req.GlobPatterns ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(CompileScanGlobRegex)
            .ToList();

        var maxBytes = req.MaxFileSizeBytes > 0 ? Math.Min(req.MaxFileSizeBytes, MaxScanFileBytes) : 256 * 1024;
        var matchedFiles = new List<ScannedBridgeFileDto>();
        var existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(resolvedWt.CanonicalRoot))
        {
            if (patterns.Count > 0)
            {
                foreach (var fullPath in EnumerateSafeScanFiles(resolvedWt.CanonicalRoot))
                {
                    ct.ThrowIfCancellationRequested();
                    var relPath = BridgePathSecurity.ToRelativePosixPath(resolvedWt.CanonicalRoot, fullPath);
                    if (!MatchesAnyRegex(relPath, patterns)) continue;

                    existingPaths.Add(relPath);
                    string? content = null;
                    if (req.IncludeContent)
                    {
                        content = await ReadSmallTextAsync(fullPath, maxBytes, ct);
                    }
                    matchedFiles.Add(new ScannedBridgeFileDto(relPath, content));
                }
            }

            if (req.CheckPaths is not null)
            {
                foreach (var relPath in req.CheckPaths)
                {
                    if (string.IsNullOrWhiteSpace(relPath)) continue;
                    try
                    {
                        var full = BridgePathSecurity.ResolveSafeWorktreePath(resolvedWt.CanonicalRoot, relPath, allowEmpty: false);
                        if (File.Exists(full))
                        {
                            existingPaths.Add(BridgePathSecurity.ToRelativePosixPath(resolvedWt.CanonicalRoot, full));
                        }
                    }
                    catch
                    {
                        // Ignore invalid or out-of-worktree check paths
                    }
                }
            }
        }

        return new ScanBridgeFilesResponseDto(
            Workspace: workspaceEcho,
            Worktree: resolvedWt.WorktreeId,
            Files: matchedFiles,
            ExistingPaths: [.. existingPaths]);
    }

    public async Task<BridgeSearchResponseDto> SearchAsync(
        string? worktree,
        string? workspace,
        string? query,
        bool caseSensitive,
        bool wholeWord,
        bool useRegex,
        string? include,
        string? exclude,
        bool includeHidden,
        string? excludedDirsCsv,
        string? excludedExtsCsv,
        long? maxFileSizeBytes,
        int? maxResults,
        int? maxMatchesPerFile,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrEmpty(query))
        {
            throw new BridgeException(400, "Search query \"q\" is required.");
        }

        var resolvedWt = BridgePathSecurity.ResolveWorktreeRoot(_workspaceDir, _worktreesDir, worktree);
        var workspaceEcho = ResolveWorkspaceEcho(workspace, resolvedWt.WorktreeId);

        var matcher = BuildSearchMatcher(query, caseSensitive, wholeWord, useRegex);
        var includeGlobs = ParseSearchGlobs(include);
        var excludeGlobs = ParseSearchGlobs(exclude);
        var excludedDirs = ParseExcludedDirs(excludedDirsCsv);
        var excludedExts = ParseExcludedExts(excludedExtsCsv);

        var maxFileBytes = Math.Clamp(maxFileSizeBytes ?? DefaultMaxFileBytes, MinMaxFileBytes, MaxAllowedFileBytes);
        var maxTotal = Math.Clamp(maxResults ?? DefaultMaxSearchResults, 1, MaxAllowedSearchResults);
        var maxPerFile = Math.Clamp(maxMatchesPerFile ?? DefaultMaxMatchesPerFile, 1, MaxAllowedMatchesPerFile);

        Func<string, string, bool>? shouldExclude = excludeGlobs.Count > 0
            ? (rel, name) => MatchesAnySearchGlob(rel, name, excludeGlobs)
            : null;
        Func<string, string, bool>? shouldInclude = includeGlobs.Count > 0
            ? (rel, name) => MatchesAnySearchGlob(rel, name, includeGlobs)
            : null;

        var fileResults = new List<BridgeSearchFileResultDto>();
        var totalMatches = 0;
        var searchedFiles = 0;
        var truncated = false;

        foreach (var file in EnumerateSearchableFiles(
                     resolvedWt.CanonicalRoot,
                     includeHidden,
                     maxFileBytes,
                     excludedDirs,
                     excludedExts,
                     shouldExclude,
                     shouldInclude))
        {
            ct.ThrowIfCancellationRequested();

            if (totalMatches >= maxTotal)
            {
                truncated = true;
                break;
            }

            searchedFiles++;
            var remainingBudget = Math.Min(maxPerFile, maxTotal - totalMatches);
            var (matches, fileTruncated) = await SearchFileAsync(file.FullName, matcher, remainingBudget, ct);
            if (matches.Count == 0) continue;

            if (fileTruncated && totalMatches + matches.Count >= maxTotal)
            {
                truncated = true;
            }

            var relPath = BridgePathSecurity.ToRelativePosixPath(resolvedWt.CanonicalRoot, file.FullName);
            fileResults.Add(new BridgeSearchFileResultDto(
                Path: relPath,
                Name: file.Name,
                Extension: file.Extension,
                Language: BridgePathSecurity.DetectLanguage(file.Name, file.Extension),
                MatchCount: matches.Count,
                Truncated: fileTruncated,
                Matches: matches));

            totalMatches += matches.Count;
        }

        sw.Stop();
        return new BridgeSearchResponseDto(
            Workspace: workspaceEcho,
            Worktree: resolvedWt.WorktreeId,
            Query: query,
            TotalMatches: totalMatches,
            TotalFiles: fileResults.Count,
            SearchedFiles: searchedFiles,
            Truncated: truncated,
            DurationMs: sw.ElapsedMilliseconds,
            Files: fileResults);
    }

    public async Task<List<BridgeGitChangeDto>> GetGitStatusAsync(
        string? worktree,
        IReadOnlyList<string>? rootFolders,
        CancellationToken ct)
    {
        var resolvedWt = BridgePathSecurity.ResolveWorktreeRoot(_workspaceDir, _worktreesDir, worktree);
        var repos = DiscoverGitReposInWorktree(resolvedWt.WorktreeId, resolvedWt.CanonicalRoot, rootFolders);

        if (repos.Count == 0)
        {
            await _git.EnsureGitAvailableAsync(resolvedWt.CanonicalRoot, ct);
            return [];
        }

        var nestedRepoPathSet = new HashSet<string>(
            repos.Where(r => r.RepoPath != ".").Select(r => r.RepoPath),
            StringComparer.OrdinalIgnoreCase);

        using var throttle = new SemaphoreSlim(4, 4);
        var tasks = repos.Select(async repo =>
        {
            await throttle.WaitAsync(ct);
            try
            {
                var statusTask = _git.GetStatusPorcelainAsync(repo.FullPath, null, ct);
                var branchTask = _git.GetCurrentBranchAsync(repo.FullPath, ct);
                await Task.WhenAll(statusTask, branchTask);

                var statusRes = statusTask.Result;
                if (statusRes.ExitCode != 0) return new List<BridgeGitChangeDto>();

                var branch = branchTask.Result ?? "HEAD";
                var entries = BridgeGitRunner.ParsePorcelainOutput(statusRes.Stdout);
                var list = new List<BridgeGitChangeDto>(entries.Count);

                foreach (var entry in entries)
                {
                    var normPath = entry.NormalizedPath;
                    if (repo.RepoPath == ".")
                    {
                        var trimmedDir = normPath.TrimEnd('/');
                        if (nestedRepoPathSet.Contains(trimmedDir))
                        {
                            // Skip bare nested git repo directory entry reported by Hub
                            continue;
                        }
                    }

                    var wtRelPath = repo.RepoPath == "."
                        ? normPath
                        : $"{repo.RepoPath}/{normPath}";

                    list.Add(new BridgeGitChangeDto(
                        Path: wtRelPath,
                        Status: entry.StatusCode,
                        RepoPath: repo.RepoPath,
                        RepoName: repo.Name,
                        Branch: branch));
                }

                return list;
            }
            finally
            {
                throttle.Release();
            }
        }).ToArray();

        var perRepoResults = await Task.WhenAll(tasks);
        var aggregated = new List<BridgeGitChangeDto>();
        foreach (var batch in perRepoResults)
        {
            aggregated.AddRange(batch);
        }

        return aggregated;
    }

    public async Task<BridgeFileDiffDto> GetFileDiffAsync(
        string? worktree,
        string? workspace,
        string? relativePath,
        CancellationToken ct,
        string? scope = null)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new BridgeException(400, "File path is required.");
        }

        var normalizedScope = string.IsNullOrWhiteSpace(scope)
            ? "all"
            : scope.Trim().ToLowerInvariant();
        if (normalizedScope is not ("all" or "staged" or "unstaged"))
        {
            throw new BridgeException(400, $"Invalid diff scope \"{scope}\". Expected \"all\", \"staged\", or \"unstaged\".", "invalid_diff_scope");
        }

        var resolvedWt = BridgePathSecurity.ResolveWorktreeRoot(_workspaceDir, _worktreesDir, worktree);
        var workspaceEcho = ResolveWorkspaceEcho(workspace, resolvedWt.WorktreeId);
        var fullPath = BridgePathSecurity.ResolveSafeWorktreePath(resolvedWt.CanonicalRoot, relativePath, allowEmpty: false);
        var normalizedRel = BridgePathSecurity.ToRelativePosixPath(resolvedWt.CanonicalRoot, fullPath);

        var owningRepoDir = FindDeepestGitAncestor(resolvedWt.CanonicalRoot, fullPath);
        if (owningRepoDir is null)
        {
            await _git.EnsureGitAvailableAsync(resolvedWt.CanonicalRoot, ct);
            return new BridgeFileDiffDto(
                Workspace: workspaceEcho,
                Worktree: resolvedWt.WorktreeId,
                Path: normalizedRel,
                HasChanges: false,
                Status: "clean",
                Diff: string.Empty,
                Additions: 0,
                Deletions: 0,
                RepoPath: null,
                RepoName: null,
                Branch: null,
                Scope: normalizedScope);
        }

        var repoPath = string.Equals(owningRepoDir, resolvedWt.CanonicalRoot, StringComparison.Ordinal)
            ? "."
            : BridgePathSecurity.ToRelativePosixPath(resolvedWt.CanonicalRoot, owningRepoDir);
        var repoName = Path.GetFileName(owningRepoDir);
        var repoRelPath = BridgePathSecurity.ToRelativePosixPath(owningRepoDir, fullPath);

        var branch = await _git.GetCurrentBranchAsync(owningRepoDir, ct) ?? "HEAD";
        var statusRes = await _git.GetStatusPorcelainAsync(owningRepoDir, repoRelPath, ct);
        var detailedEntries = statusRes.ExitCode == 0
            ? BridgeGitRunner.ParsePorcelainV1Detailed(statusRes.Stdout)
            : [];

        var hasEntry = false;
        GitPorcelainDetailedEntry entry = default;
        if (detailedEntries.Count > 0)
        {
            var matchedIndex = detailedEntries.FindIndex(e =>
                string.Equals(e.NormalizedPath, repoRelPath, StringComparison.Ordinal)
                || string.Equals(e.OrigPath, repoRelPath, StringComparison.Ordinal));
            entry = matchedIndex >= 0 ? detailedEntries[matchedIndex] : detailedEntries[0];
            hasEntry = true;
        }

        string diffText;
        string status;
        bool hasChanges;

        if (normalizedScope == "staged")
        {
            var cachedRes = await _git.RunAsync(owningRepoDir, ["diff", "--cached", "--", repoRelPath], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
            diffText = cachedRes.ExitCode == 0 ? cachedRes.Stdout : string.Empty;
            status = hasEntry && entry.IsStaged
                ? entry.IndexStatus.ToString()
                : (hasEntry && entry.IsConflicted ? entry.Code : "clean");
            hasChanges = !string.IsNullOrWhiteSpace(diffText) || (hasEntry && (entry.IsStaged || entry.IsConflicted));
        }
        else if (normalizedScope == "unstaged")
        {
            var wtRes = await _git.RunAsync(owningRepoDir, ["diff", "--", repoRelPath], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
            diffText = wtRes.ExitCode == 0 ? wtRes.Stdout : string.Empty;
            if (string.IsNullOrWhiteSpace(diffText) && hasEntry && entry.IsUntracked && File.Exists(fullPath))
            {
                diffText = await SynthesizeNewFileDiffAsync(fullPath, repoRelPath, ct);
            }

            status = hasEntry && entry.IsUntracked
                ? "??"
                : (hasEntry && entry.IsUnstaged
                    ? entry.WorkTreeStatus.ToString()
                    : (hasEntry && entry.IsConflicted ? entry.Code : "clean"));
            hasChanges = !string.IsNullOrWhiteSpace(diffText)
                || (hasEntry && (entry.IsUnstaged || entry.IsUntracked || entry.IsConflicted));
        }
        else
        {
            var hasHead = await _git.HasValidHeadAsync(owningRepoDir, ct);
            if (hasHead)
            {
                var diffRes = await _git.RunAsync(owningRepoDir, ["diff", "HEAD", "--", repoRelPath], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
                diffText = diffRes.ExitCode == 0 ? diffRes.Stdout : string.Empty;
            }
            else
            {
                var cachedRes = await _git.RunAsync(owningRepoDir, ["diff", "--cached", "--", repoRelPath], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
                diffText = cachedRes.ExitCode == 0 ? cachedRes.Stdout : string.Empty;
                if (string.IsNullOrWhiteSpace(diffText))
                {
                    var wtRes = await _git.RunAsync(owningRepoDir, ["diff", "--", repoRelPath], BridgeGitRunner.DefaultReadTimeoutSeconds, null, ct);
                    diffText = wtRes.ExitCode == 0 ? wtRes.Stdout : string.Empty;
                }
            }

            var statusCode = hasEntry
                ? (string.IsNullOrEmpty(entry.Code.Trim()) ? "M" : entry.Code.Trim())
                : string.Empty;

            if (string.IsNullOrWhiteSpace(diffText) && statusCode == "??" && File.Exists(fullPath))
            {
                diffText = await SynthesizeNewFileDiffAsync(fullPath, repoRelPath, ct);
            }

            hasChanges = !string.IsNullOrWhiteSpace(diffText) || !string.IsNullOrEmpty(statusCode);
            status = string.IsNullOrEmpty(statusCode) ? (hasChanges ? "M" : "clean") : statusCode;
        }

        var additions = 0;
        var deletions = 0;
        if (!string.IsNullOrWhiteSpace(diffText))
        {
            foreach (var line in diffText.Split('\n'))
            {
                if (line.StartsWith('+') && !line.StartsWith("+++")) additions++;
                else if (line.StartsWith('-') && !line.StartsWith("---")) deletions++;
            }
        }

        return new BridgeFileDiffDto(
            Workspace: workspaceEcho,
            Worktree: resolvedWt.WorktreeId,
            Path: normalizedRel,
            HasChanges: hasChanges,
            Status: status,
            Diff: diffText,
            Additions: additions,
            Deletions: deletions,
            RepoPath: repoPath,
            RepoName: repoName,
            Branch: branch,
            Scope: normalizedScope);
    }

    private static async Task<string> SynthesizeNewFileDiffAsync(string fullPath, string repoRelPath, CancellationToken ct)
    {
        var info = new FileInfo(fullPath);
        if (info.Length > DefaultMaxFileBytes) return string.Empty;
        var bytes = await File.ReadAllBytesAsync(fullPath, ct);
        if (BridgePathSecurity.IsLikelyBinary(bytes)) return string.Empty;

        var text = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n");
        if (text.Length > 0 && text.EndsWith('\n'))
        {
            text = text[..^1];
        }
        var lines = text.Length == 0 ? [] : text.Split('\n');
        var sb = new StringBuilder();
        sb.AppendLine($"diff --git a/{repoRelPath} b/{repoRelPath}");
        sb.AppendLine("new file mode 100644");
        sb.AppendLine("--- /dev/null");
        sb.AppendLine($"+++ b/{repoRelPath}");
        if (lines.Length > 0)
        {
            sb.AppendLine($"@@ -0,0 +1,{lines.Length} @@");
            foreach (var line in lines)
            {
                sb.Append('+').AppendLine(line);
            }
        }
        return sb.ToString();
    }

    public WatchSubscription SubscribeWatch(
        string? worktree,
        string? workspace,
        string? excludedDirsCsv)
    {
        var resolvedWt = BridgePathSecurity.ResolveWorktreeRoot(_workspaceDir, _worktreesDir, worktree);
        if (!Directory.Exists(resolvedWt.CanonicalRoot))
        {
            throw new BridgeException(404, "Worktree root directory does not exist.", "directory_not_found");
        }

        var workspaceEcho = ResolveWorkspaceEcho(workspace, resolvedWt.WorktreeId);
        var excludedDirs = ParseExcludedDirs(excludedDirsCsv);
        return _watcherHub.Subscribe(resolvedWt.WorktreeId, resolvedWt.CanonicalRoot, workspaceEcho, excludedDirs);
    }

    public void UnsubscribeWatch(WatchSubscription sub) => _watcherHub.Unsubscribe(sub);

    public List<DiscoveredRepoEntry> DiscoverGitReposInWorktree(
        string worktreeId,
        string canonicalRoot,
        IReadOnlyList<string>? rootFolders)
    {
        var seen = new Dictionary<string, DiscoveredRepoEntry>(StringComparer.OrdinalIgnoreCase);

        // 1. Check Hub root (".")
        if (BridgePathSecurity.IsGitRepository(canonicalRoot))
        {
            seen["."] = new DiscoveredRepoEntry(".", canonicalRoot, Path.GetFileName(canonicalRoot), null);
        }

        // 2. If explicit rootFolders provided, inspect every direct child directory of each root folder
        if (rootFolders is { Count: > 0 })
        {
            foreach (var rawFolder in rootFolders)
            {
                if (string.IsNullOrWhiteSpace(rawFolder)) continue;
                var rf = rawFolder.Trim().Replace('\\', '/').Trim('/');
                if (rf.Length == 0 || rf == ".") continue;

                var rfFull = BridgePathSecurity.ResolveSafeWorktreePath(canonicalRoot, rf, allowEmpty: false);
                if (!Directory.Exists(rfFull)) continue;

                var rfInfo = new DirectoryInfo(rfFull);
                foreach (var child in SafeEnumerateDirectories(rfInfo))
                {
                    if (child.Name.StartsWith('.')) continue;
                    if (!BridgePathSecurity.IsEntrySafeWithinRoot(canonicalRoot, child)) continue;
                    if (!BridgePathSecurity.IsGitRepository(child.FullName)) continue;

                    var relPath = BridgePathSecurity.ToRelativePosixPath(canonicalRoot, child.FullName);
                    seen.TryAdd(relPath, new DiscoveredRepoEntry(relPath, child.FullName, child.Name, rf));
                }
            }
        }
        else
        {
            // 3a. For a created worktree, seed from .luna-meta/<id>.json
            if (!string.Equals(worktreeId, "main", StringComparison.OrdinalIgnoreCase))
            {
                var metaPath = BridgePathSecurity.GetMetadataPath(_worktreesDir, worktreeId);
                if (File.Exists(metaPath))
                {
                    try
                    {
                        var metaJson = File.ReadAllText(metaPath, Encoding.UTF8);
                        var meta = JsonSerializer.Deserialize(metaJson, BridgeJsonContext.Default.WorktreeMetadataRecord);
                        if (meta is not null)
                        {
                            foreach (var r in meta.Repos)
                            {
                                if (!r.IsGitRepo) continue;
                                var full = r.RepoPath == "."
                                    ? canonicalRoot
                                    : BridgePathSecurity.ResolveSafeWorktreePath(canonicalRoot, r.RepoPath, allowEmpty: false);
                                if (BridgePathSecurity.IsGitRepository(full))
                                {
                                    var parentFolder = r.RepoPath.Contains('/')
                                        ? r.RepoPath[..r.RepoPath.IndexOf('/')]
                                        : null;
                                    seen.TryAdd(r.RepoPath, new DiscoveredRepoEntry(r.RepoPath, full, r.Name, parentFolder));
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Fall through to shallow scan
                    }
                }
            }

            // 3b. Shallow depth-2 scan for nested .git directories/files
            ShallowScanGitRepos(canonicalRoot, seen);
        }

        return seen.Values
            .OrderBy(r => r.RepoPath == "." ? 0 : 1)
            .ThenBy(r => r.RepoPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ShallowScanGitRepos(string canonicalRoot, Dictionary<string, DiscoveredRepoEntry> seen)
    {
        if (!Directory.Exists(canonicalRoot)) return;
        var rootInfo = new DirectoryInfo(canonicalRoot);

        foreach (var level1 in SafeEnumerateDirectories(rootInfo))
        {
            if (level1.Name.StartsWith('.') || RepoDiscoverySkipDirs.Contains(level1.Name)) continue;
            if (level1.LinkTarget is not null || level1.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;

            if (BridgePathSecurity.IsGitRepository(level1.FullName))
            {
                var rel1 = BridgePathSecurity.ToRelativePosixPath(canonicalRoot, level1.FullName);
                seen.TryAdd(rel1, new DiscoveredRepoEntry(rel1, level1.FullName, level1.Name, null));
                continue;
            }

            foreach (var level2 in SafeEnumerateDirectories(level1))
            {
                if (level2.Name.StartsWith('.') || RepoDiscoverySkipDirs.Contains(level2.Name)) continue;
                if (level2.LinkTarget is not null || level2.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;

                if (BridgePathSecurity.IsGitRepository(level2.FullName))
                {
                    var rel2 = BridgePathSecurity.ToRelativePosixPath(canonicalRoot, level2.FullName);
                    seen.TryAdd(rel2, new DiscoveredRepoEntry(rel2, level2.FullName, level2.Name, level1.Name));
                }
            }
        }
    }

    private static string? FindDeepestGitAncestor(string canonicalRoot, string fullPath)
    {
        var current = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
        while (!string.IsNullOrEmpty(current) && BridgePathSecurity.IsWithinRoot(canonicalRoot, current))
        {
            if (BridgePathSecurity.IsGitRepository(current))
            {
                return current;
            }
            if (string.Equals(BridgePathSecurity.TrimTrailingSeparator(current), BridgePathSecurity.TrimTrailingSeparator(canonicalRoot), StringComparison.Ordinal))
            {
                break;
            }
            current = Path.GetDirectoryName(current);
        }
        return null;
    }

    private static List<BridgeTreeNodeDto> ReadDirectoryNodes(
        string canonicalRoot,
        string dirPath,
        int currentDepth,
        int maxDepth,
        bool includeHidden,
        HashSet<string> excludedDirs,
        HashSet<string> excludedExts,
        bool includeRepoInfo)
    {
        var nodes = new List<BridgeTreeNodeDto>();
        var dirInfo = new DirectoryInfo(dirPath);

        foreach (var subDir in SafeEnumerateDirectories(dirInfo).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!includeHidden && subDir.Name.StartsWith('.')) continue;
            if (excludedDirs.Contains(subDir.Name)) continue;
            if (!BridgePathSecurity.IsEntrySafeWithinRoot(canonicalRoot, subDir)) continue;

            var relPath = BridgePathSecurity.ToRelativePosixPath(canonicalRoot, subDir.FullName);
            List<BridgeTreeNodeDto>? children = currentDepth < maxDepth
                ? ReadDirectoryNodes(canonicalRoot, subDir.FullName, currentDepth + 1, maxDepth, includeHidden, excludedDirs, excludedExts, includeRepoInfo)
                : null;

            var hasChildren = children is not null
                ? children.Count > 0
                : HasAnyVisibleChild(canonicalRoot, subDir, includeHidden, excludedDirs, excludedExts);

            var repoInfo = includeRepoInfo
                ? BridgePathSecurity.TryReadFastGitRepoInfo(subDir.FullName, relPath)
                : null;

            nodes.Add(new BridgeTreeNodeDto(
                Id: relPath,
                Name: subDir.Name,
                RelativePath: relPath,
                IsDirectory: true,
                Extension: null,
                Size: null,
                HasChildren: hasChildren,
                Children: children,
                RepoInfo: repoInfo));
        }

        foreach (var file in SafeEnumerateFiles(dirInfo).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!includeHidden && file.Name.StartsWith('.')) continue;
            if (!string.IsNullOrEmpty(file.Extension) && excludedExts.Contains(file.Extension)) continue;
            if (!BridgePathSecurity.IsEntrySafeWithinRoot(canonicalRoot, file)) continue;

            var relPath = BridgePathSecurity.ToRelativePosixPath(canonicalRoot, file.FullName);
            long size = 0;
            try { size = file.Length; } catch { /* skip broken link length */ }

            nodes.Add(new BridgeTreeNodeDto(
                Id: relPath,
                Name: file.Name,
                RelativePath: relPath,
                IsDirectory: false,
                Extension: file.Extension,
                Size: size,
                HasChildren: false,
                Children: null,
                RepoInfo: null));
        }

        return nodes;
    }

    private static bool HasAnyVisibleChild(
        string canonicalRoot,
        DirectoryInfo dir,
        bool includeHidden,
        HashSet<string> excludedDirs,
        HashSet<string> excludedExts)
    {
        foreach (var sub in SafeEnumerateDirectories(dir))
        {
            if (!includeHidden && sub.Name.StartsWith('.')) continue;
            if (excludedDirs.Contains(sub.Name)) continue;
            if (!BridgePathSecurity.IsEntrySafeWithinRoot(canonicalRoot, sub)) continue;
            return true;
        }
        foreach (var file in SafeEnumerateFiles(dir))
        {
            if (!includeHidden && file.Name.StartsWith('.')) continue;
            if (!string.IsNullOrEmpty(file.Extension) && excludedExts.Contains(file.Extension)) continue;
            if (!BridgePathSecurity.IsEntrySafeWithinRoot(canonicalRoot, file)) continue;
            return true;
        }
        return false;
    }

    private static IEnumerable<string> EnumerateSafeScanFiles(string canonicalRoot)
    {
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(canonicalRoot));

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var sub in SafeEnumerateDirectories(dir))
            {
                if (ScanSkipDirs.Contains(sub.Name)) continue;
                if (sub.LinkTarget is not null || sub.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                stack.Push(sub);
            }

            foreach (var file in SafeEnumerateFiles(dir))
            {
                if (!BridgePathSecurity.IsEntrySafeWithinRoot(canonicalRoot, file)) continue;
                yield return file.FullName;
            }
        }
    }

    private static IEnumerable<FileInfo> EnumerateSearchableFiles(
        string canonicalRoot,
        bool includeHidden,
        long maxFileSizeBytes,
        HashSet<string> excludedDirs,
        HashSet<string> excludedExts,
        Func<string, string, bool>? shouldExclude,
        Func<string, string, bool>? shouldInclude)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(canonicalRoot));

        while (pending.Count > 0)
        {
            var currentDir = pending.Pop();
            var files = SafeEnumerateFiles(currentDir).ToArray();
            Array.Sort(files, static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

            foreach (var file in files)
            {
                if (!includeHidden && file.Name.StartsWith('.')) continue;
                if (file.LinkTarget is not null || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (!string.IsNullOrEmpty(file.Extension) && excludedExts.Contains(file.Extension)) continue;
                long len;
                try { len = file.Length; } catch { continue; }
                if (len == 0 || len > maxFileSizeBytes) continue;

                var relPath = BridgePathSecurity.ToRelativePosixPath(canonicalRoot, file.FullName);
                if (shouldExclude is not null && shouldExclude(relPath, file.Name)) continue;
                if (shouldInclude is not null && !shouldInclude(relPath, file.Name)) continue;

                yield return file;
            }

            var subDirs = SafeEnumerateDirectories(currentDir).ToArray();
            Array.Sort(subDirs, static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(b.Name, a.Name));

            foreach (var subDir in subDirs)
            {
                if (!includeHidden && subDir.Name.StartsWith('.')) continue;
                if (subDir.LinkTarget is not null || subDir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (excludedDirs.Contains(subDir.Name)) continue;

                var relDir = BridgePathSecurity.ToRelativePosixPath(canonicalRoot, subDir.FullName);
                if (shouldExclude is not null && shouldExclude(relDir, subDir.Name)) continue;

                pending.Push(subDir);
            }
        }
    }

    private static async Task<(List<BridgeSearchMatchDto> Matches, bool Truncated)> SearchFileAsync(
        string fullPath,
        SearchMatcher matcher,
        int maxMatches,
        CancellationToken ct)
    {
        var matches = new List<BridgeSearchMatchDto>();
        var truncated = false;

        try
        {
            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 16384,
                useAsync: true);

            var headerBuffer = new byte[Math.Min(4096, stream.Length)];
            var headerRead = await stream.ReadAsync(headerBuffer.AsMemory(0, headerBuffer.Length), ct);
            if (BridgePathSecurity.IsLikelyBinary(headerBuffer.AsSpan(0, headerRead)))
            {
                return (matches, false);
            }

            stream.Position = 0;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            var lineNumber = 0;
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                lineNumber++;
                if (line.Length == 0) continue;

                if (!matcher.FindMatches(line, maxMatches - matches.Count, out var lineHits, out var lineOverflow))
                {
                    continue;
                }

                foreach (var (index, length) in lineHits)
                {
                    var (snippet, matchStart, matchLength) = BuildSnippet(line, index, length);
                    matches.Add(new BridgeSearchMatchDto(
                        Line: lineNumber,
                        Column: index + 1,
                        Length: length,
                        LineText: snippet,
                        MatchStart: matchStart,
                        MatchLength: matchLength));
                }

                if (lineOverflow || matches.Count >= maxMatches)
                {
                    truncated = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Skip unreadable/transient files cleanly
        }

        return (matches, truncated);
    }

    private static (string Snippet, int MatchStart, int MatchLength) BuildSnippet(string line, int matchIndex, int matchLength)
    {
        var leadingWs = 0;
        while (leadingWs < line.Length && char.IsWhiteSpace(line[leadingWs]) && leadingWs < matchIndex)
        {
            leadingWs++;
        }

        var trimmed = line[leadingWs..].TrimEnd();
        var adjustedStart = matchIndex - leadingWs;
        var adjustedLength = Math.Min(matchLength, Math.Max(0, trimmed.Length - adjustedStart));

        if (trimmed.Length <= MaxSnippetLength)
        {
            return (trimmed, adjustedStart, adjustedLength);
        }

        var windowStart = Math.Max(0, adjustedStart - SnippetContextChars);
        var windowEnd = Math.Min(trimmed.Length, adjustedStart + adjustedLength + SnippetContextChars);
        if (windowEnd - windowStart > MaxSnippetLength)
        {
            windowEnd = Math.Min(trimmed.Length, windowStart + MaxSnippetLength);
        }

        var prefix = windowStart > 0 ? "…" : string.Empty;
        var suffix = windowEnd < trimmed.Length ? "…" : string.Empty;
        var slice = trimmed[windowStart..windowEnd];
        var snippet = string.Concat(prefix, slice, suffix);
        var finalStart = prefix.Length + (adjustedStart - windowStart);
        var finalLength = Math.Min(adjustedLength, Math.Max(0, slice.Length - (adjustedStart - windowStart)));

        return (snippet, finalStart, finalLength);
    }

    private static async Task<string> ReadSmallTextAsync(string fullPath, long maxBytes, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length > maxBytes) return string.Empty;
            var bytes = await File.ReadAllBytesAsync(fullPath, ct);
            if (BridgePathSecurity.IsLikelyBinary(bytes)) return string.Empty;
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static SearchMatcher BuildSearchMatcher(string query, bool caseSensitive, bool wholeWord, bool useRegex)
    {
        if (useRegex || wholeWord)
        {
            var pattern = useRegex ? query : $@"\b{Regex.Escape(query)}\b";
            // Omit RegexOptions.Compiled for NativeAOT compatibility; enforce 250ms timeout
            var options = RegexOptions.CultureInvariant;
            if (!caseSensitive) options |= RegexOptions.IgnoreCase;

            try
            {
                var regex = new Regex(pattern, options, DynamicRegexTimeout);
                return new SearchMatcher(regex, null, StringComparison.Ordinal);
            }
            catch (ArgumentException ex)
            {
                throw new BridgeException(400, $"Invalid search regular expression: {ex.Message}");
            }
        }

        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return new SearchMatcher(null, query, comparison);
    }

    private static Regex CompileScanGlobRegex(string glob)
    {
        var normalized = glob.Replace('\\', '/').TrimStart('/');
        var pattern = GlobToRegexPattern(normalized);
        return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, DynamicRegexTimeout);
    }

    private static List<SearchGlobRule> ParseSearchGlobs(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];

        var rules = new List<SearchGlobRule>();
        foreach (var part in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = part.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(normalized)) continue;

            var matchFullPath = normalized.Contains('/');
            var pattern = GlobToRegexPattern(normalized);
            var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, DynamicRegexTimeout);
            rules.Add(new SearchGlobRule(regex, matchFullPath));
        }

        return rules;
    }

    private static string GlobToRegexPattern(string glob)
    {
        var sb = new StringBuilder("^");
        var i = 0;
        while (i < glob.Length)
        {
            var ch = glob[i];
            if (ch == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    if (i + 2 < glob.Length && glob[i + 2] == '/')
                    {
                        sb.Append("(?:.*/)?");
                        i += 3;
                    }
                    else
                    {
                        sb.Append(".*");
                        i += 2;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                    i++;
                }
            }
            else if (ch == '?')
            {
                sb.Append("[^/]");
                i++;
            }
            else
            {
                sb.Append(Regex.Escape(ch.ToString()));
                i++;
            }
        }
        sb.Append('$');
        return sb.ToString();
    }

    private static bool MatchesAnyRegex(string value, List<Regex> patterns)
    {
        foreach (var rx in patterns)
        {
            try
            {
                if (rx.IsMatch(value)) return true;
            }
            catch (RegexMatchTimeoutException)
            {
                // Ignore pathological glob evaluation
            }
        }
        return false;
    }

    private static bool MatchesAnySearchGlob(string relativePath, string name, List<SearchGlobRule> rules)
    {
        foreach (var rule in rules)
        {
            var target = rule.MatchFullPath ? relativePath : name;
            try
            {
                if (rule.Regex.IsMatch(target)) return true;
                if (!rule.MatchFullPath && rule.Regex.IsMatch(relativePath)) return true;
            }
            catch (RegexMatchTimeoutException)
            {
                // Ignore pathological glob evaluation
            }
        }
        return false;
    }

    private static HashSet<string> ParseExcludedDirs(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return new HashSet<string>(DefaultExcludedDirectories, StringComparer.OrdinalIgnoreCase);
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in csv.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set.Add(part);
        }
        return set;
    }

    private static HashSet<string> ParseExcludedExts(string? csv)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(csv)) return set;

        foreach (var part in csv.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set.Add(part.StartsWith('.') ? part : "." + part);
        }
        return set;
    }

    private static string ResolveWorkspaceEcho(string? workspace, string worktreeId) =>
        string.IsNullOrWhiteSpace(workspace) ? worktreeId : workspace.Trim();

    private static IEnumerable<DirectoryInfo> SafeEnumerateDirectories(DirectoryInfo dir)
    {
        try { return dir.GetDirectories(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or IOException)
        {
            return [];
        }
    }

    private static IEnumerable<FileInfo> SafeEnumerateFiles(DirectoryInfo dir)
    {
        try { return dir.GetFiles(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or IOException)
        {
            return [];
        }
    }

    private sealed record SearchGlobRule(Regex Regex, bool MatchFullPath);

    private readonly struct SearchMatcher(Regex? regex, string? literal, StringComparison comparison)
    {
        public bool FindMatches(
            string line,
            int maxHits,
            out List<(int Index, int Length)> hits,
            out bool overflow)
        {
            hits = [];
            overflow = false;
            if (maxHits <= 0) return false;

            if (regex is not null)
            {
                try
                {
                    var match = regex.Match(line);
                    while (match.Success)
                    {
                        if (match.Length == 0)
                        {
                            var nextPos = match.Index + 1;
                            if (nextPos > line.Length) break;
                            match = regex.Match(line, nextPos);
                            continue;
                        }

                        if (hits.Count >= maxHits)
                        {
                            overflow = true;
                            break;
                        }

                        hits.Add((match.Index, match.Length));
                        match = match.NextMatch();
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    return hits.Count > 0;
                }

                return hits.Count > 0;
            }

            if (string.IsNullOrEmpty(literal)) return false;

            var pos = 0;
            while (pos <= line.Length - literal.Length)
            {
                var found = line.IndexOf(literal, pos, comparison);
                if (found < 0) break;

                if (hits.Count >= maxHits)
                {
                    overflow = true;
                    break;
                }

                hits.Add((found, literal.Length));
                pos = found + literal.Length;
            }

            return hits.Count > 0;
        }
    }
}
