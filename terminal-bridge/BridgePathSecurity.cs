using System.Text;

namespace LunaTerminalBridge;

internal readonly record struct ResolvedWorktreeRoot(
    string WorktreeId,
    string CanonicalRoot,
    string DisplayRoot
);

internal static class BridgePathSecurity
{
    public const string MetaDirectoryName = ".luna-meta";
    private const int MaxSymlinkHops = 40;

    private static readonly Dictionary<string, string> ExtensionToLanguage = new(StringComparer.OrdinalIgnoreCase)
    {
        [".ts"] = "typescript",
        [".tsx"] = "typescript",
        [".mts"] = "typescript",
        [".cts"] = "typescript",
        [".js"] = "javascript",
        [".jsx"] = "javascript",
        [".mjs"] = "javascript",
        [".cjs"] = "javascript",
        [".json"] = "json",
        [".html"] = "html",
        [".htm"] = "html",
        [".xhtml"] = "html",
        [".xml"] = "html",
        [".csproj"] = "html",
        [".props"] = "html",
        [".targets"] = "html",
        [".xaml"] = "html",
        [".svg"] = "html",
        [".css"] = "css",
        [".scss"] = "css",
        [".less"] = "css",
        [".cs"] = "csharp",
        [".c"] = "c",
        [".h"] = "c",
        [".cpp"] = "cpp",
        [".cc"] = "cpp",
        [".cxx"] = "cpp",
        [".hpp"] = "cpp",
        [".hh"] = "cpp",
        [".hxx"] = "cpp",
        [".ipp"] = "cpp",
        [".inl"] = "cpp",
        [".dockerfile"] = "dockerfile",
        [".containerfile"] = "dockerfile",
        [".py"] = "python",
        [".sh"] = "bash",
        [".bash"] = "bash",
        [".zsh"] = "bash",
        [".sql"] = "sql",
        [".yml"] = "yaml",
        [".yaml"] = "yaml",
        [".md"] = "markdown",
        [".markdown"] = "markdown"
    };

    public static string GetMetadataPath(string worktreesDir, string worktreeId) =>
        Path.Combine(worktreesDir, MetaDirectoryName, $"{worktreeId}.json");

    public static string GetWorktreeDirectory(string worktreesDir, string worktreeId) =>
        Path.Combine(worktreesDir, worktreeId);

    public static ResolvedWorktreeRoot ResolveWorktreeRoot(
        string workspaceDir,
        string worktreesDir,
        string? worktreeId)
    {
        if (string.IsNullOrWhiteSpace(worktreeId)
            || string.Equals(worktreeId.Trim(), "main", StringComparison.OrdinalIgnoreCase))
        {
            var fullWs = Path.GetFullPath(workspaceDir);
            var canonicalWs = CanonicalizePath(fullWs);
            return new ResolvedWorktreeRoot("main", canonicalWs, fullWs);
        }

        var id = worktreeId.Trim();
        if (!TerminalTextPatterns.IsValidWorktreeId(id))
        {
            throw new BridgeException(400, $"Invalid worktree id \"{id}\".", "invalid_worktree_id");
        }

        var metaPath = GetMetadataPath(worktreesDir, id);
        var wtDir = GetWorktreeDirectory(worktreesDir, id);
        if (!File.Exists(metaPath) || !Directory.Exists(wtDir))
        {
            throw new BridgeException(404, $"Worktree \"{id}\" not found.", "worktree_not_found");
        }

        var canonicalWorktrees = CanonicalizePath(Path.GetFullPath(worktreesDir));
        var canonicalWt = CanonicalizePath(Path.GetFullPath(wtDir));

        if (string.Equals(canonicalWt, canonicalWorktrees, StringComparison.Ordinal)
            || !IsWithinRoot(canonicalWorktrees, canonicalWt))
        {
            throw new BridgeException(403, $"Worktree \"{id}\" escapes the configured worktrees directory.", "path_outside_worktree");
        }

        return new ResolvedWorktreeRoot(id, canonicalWt, Path.GetFullPath(wtDir));
    }

    public static string ResolveSafeWorktreePath(
        string canonicalRoot,
        string? relativePath,
        bool allowEmpty = true)
    {
        var normRoot = TrimTrailingSeparator(canonicalRoot);
        if (string.IsNullOrEmpty(relativePath))
        {
            if (allowEmpty) return normRoot;
            throw new BridgeException(400, "File path is required.");
        }

        if (relativePath.Contains('\0'))
        {
            throw new BridgeException(403, "Path contains invalid null characters.", "path_outside_worktree");
        }

        if (relativePath.StartsWith('/') || relativePath.StartsWith('\\') || Path.IsPathRooted(relativePath))
        {
            throw new BridgeException(403, "Absolute paths are forbidden.", "path_outside_worktree");
        }

        var rawSegments = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var cleanSegments = new List<string>(rawSegments.Length);
        foreach (var seg in rawSegments)
        {
            if (seg == "..")
            {
                throw new BridgeException(403, "Path traversal outside the worktree is forbidden.", "path_outside_worktree");
            }
            if (seg == ".") continue;
            cleanSegments.Add(seg);
        }

        if (cleanSegments.Count == 0)
        {
            if (allowEmpty) return normRoot;
            throw new BridgeException(400, "File path is required.");
        }

        var combined = Path.GetFullPath(Path.Combine([normRoot, .. cleanSegments]));
        if (!IsWithinRoot(normRoot, combined))
        {
            throw new BridgeException(403, "Path escapes the target worktree root.", "path_outside_worktree");
        }

        var canonicalTarget = CanonicalizePath(combined);
        if (!IsWithinRoot(normRoot, canonicalTarget))
        {
            throw new BridgeException(403, "Symlink target escapes the target worktree root.", "path_outside_worktree");
        }

        return canonicalTarget;
    }

    public static void EnsureNotGitMetadataPath(string canonicalRoot, string canonicalTarget)
    {
        var rel = ToRelativePosixPath(canonicalRoot, canonicalTarget);
        if (rel == "." || string.IsNullOrEmpty(rel)) return;
        foreach (var seg in rel.Split('/'))
        {
            if (string.Equals(seg, ".git", StringComparison.OrdinalIgnoreCase))
            {
                throw new BridgeException(403, "Modifying files inside .git metadata is forbidden.", "path_forbidden");
            }
        }
    }

    public static bool IsWithinRoot(string canonicalRoot, string canonicalTarget)
    {
        var root = TrimTrailingSeparator(canonicalRoot);
        var target = TrimTrailingSeparator(canonicalTarget);
        if (string.Equals(target, root, StringComparison.Ordinal)) return true;
        var prefix = root == "/" ? "/" : root + Path.DirectorySeparatorChar;
        return target.StartsWith(prefix, StringComparison.Ordinal);
    }

    public static bool IsEntrySafeWithinRoot(string canonicalRoot, FileSystemInfo entry)
    {
        try
        {
            if (entry.LinkTarget is null && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return IsWithinRoot(canonicalRoot, Path.GetFullPath(entry.FullName));
            }

            var resolved = CanonicalizePath(entry.FullName);
            return IsWithinRoot(canonicalRoot, resolved);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves symlinks across all existing path segments (including intermediate directories and dangling targets),
    /// while preserving not-yet-created suffix segments cleanly.
    /// </summary>
    public static string CanonicalizePath(string path)
    {
        var currentFull = Path.GetFullPath(path);
        var hops = 0;

        while (true)
        {
            var root = Path.GetPathRoot(currentFull) ?? "/";
            var remainder = currentFull[root.Length..];
            var segments = remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

            var acc = root;
            var restarted = false;

            for (var i = 0; i < segments.Length; i++)
            {
                var candidate = Path.Combine(acc, segments[i]);
                string? linkTarget = null;
                try
                {
                    var fi = new FileInfo(candidate);
                    linkTarget = fi.LinkTarget;
                }
                catch
                {
                    // Ignore unreadable intermediate entries
                }

                if (linkTarget is not null)
                {
                    hops++;
                    if (hops > MaxSymlinkHops)
                    {
                        throw new BridgeException(403, "Path contains too many symlink redirects or a symlink loop.", "path_outside_worktree");
                    }

                    var resolvedBase = Path.IsPathRooted(linkTarget)
                        ? linkTarget
                        : Path.Combine(acc, linkTarget);

                    if (i + 1 < segments.Length)
                    {
                        var tail = segments[(i + 1)..];
                        currentFull = Path.GetFullPath(Path.Combine([resolvedBase, .. tail]));
                    }
                    else
                    {
                        currentFull = Path.GetFullPath(resolvedBase);
                    }

                    restarted = true;
                    break;
                }

                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                {
                    if (i + 1 < segments.Length)
                    {
                        var tail = segments[(i + 1)..];
                        acc = Path.GetFullPath(Path.Combine([candidate, .. tail]));
                    }
                    else
                    {
                        acc = candidate;
                    }
                    break;
                }

                acc = candidate;
            }

            if (!restarted)
            {
                return TrimTrailingSeparator(acc);
            }
        }
    }

    public static string TrimTrailingSeparator(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && string.Equals(path, root, StringComparison.Ordinal))
        {
            return path;
        }
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static string ToRelativePosixPath(string rootPath, string fullPath) =>
        Path.GetRelativePath(rootPath, fullPath).Replace('\\', '/');

    public static bool IsGitRepository(string dirPath)
    {
        if (!Directory.Exists(dirPath)) return false;
        var gitPath = Path.Combine(dirPath, ".git");
        return Directory.Exists(gitPath) || File.Exists(gitPath);
    }

    public static string? TryResolveGitDir(string repoDir)
    {
        if (string.IsNullOrWhiteSpace(repoDir) || !Directory.Exists(repoDir)) return null;

        try
        {
            var gitDotPath = Path.Combine(repoDir, ".git");
            if (Directory.Exists(gitDotPath))
            {
                return gitDotPath;
            }

            if (File.Exists(gitDotPath))
            {
                var line = File.ReadLines(gitDotPath, Encoding.UTF8).FirstOrDefault()?.Trim();
                if (string.IsNullOrEmpty(line) || !line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var rawDir = line["gitdir:".Length..].Trim();
                if (string.IsNullOrEmpty(rawDir))
                {
                    return null;
                }

                return Path.IsPathRooted(rawDir)
                    ? rawDir
                    : Path.GetFullPath(Path.Combine(repoDir, rawDir));
            }
        }
        catch
        {
            // Ignore unreadable .git file
        }

        return null;
    }

    /// <summary>
    /// Fast, zero-process-spawn Git metadata reader (works for regular repos and git worktrees,
    /// and remains functional even when the optional git binary is not installed).
    /// </summary>
    public static BridgeTreeRepoInfoDto? TryReadFastGitRepoInfo(string repoDir, string repoPath)
    {
        if (!IsGitRepository(repoDir)) return null;

        try
        {
            var gitDir = TryResolveGitDir(repoDir);
            if (string.IsNullOrEmpty(gitDir))
            {
                return new BridgeTreeRepoInfoDto(repoPath, null, true, false);
            }

            string? branch = null;
            var headPath = Path.Combine(gitDir, "HEAD");
            if (File.Exists(headPath))
            {
                var headText = File.ReadAllText(headPath, Encoding.UTF8).Trim();
                const string refPrefix = "ref: refs/heads/";
                if (headText.StartsWith(refPrefix, StringComparison.Ordinal))
                {
                    branch = headText[refPrefix.Length..].Trim();
                }
                else if (headText.StartsWith("ref:", StringComparison.Ordinal))
                {
                    branch = headText["ref:".Length..].Trim();
                }
                else if (headText.Length >= 7)
                {
                    branch = headText[..7];
                }
            }

            var configDir = gitDir;
            var commonDirFile = Path.Combine(gitDir, "commondir");
            if (File.Exists(commonDirFile))
            {
                var relCommon = File.ReadAllText(commonDirFile, Encoding.UTF8).Trim();
                if (!string.IsNullOrEmpty(relCommon))
                {
                    configDir = Path.IsPathRooted(relCommon)
                        ? relCommon
                        : Path.GetFullPath(Path.Combine(gitDir, relCommon));
                }
            }

            var hasRemote = false;
            var configPath = Path.Combine(configDir, "config");
            if (File.Exists(configPath))
            {
                foreach (var cfgLine in File.ReadLines(configPath, Encoding.UTF8))
                {
                    var trimmed = cfgLine.Trim();
                    if (trimmed.StartsWith("[remote \"", StringComparison.OrdinalIgnoreCase))
                    {
                        hasRemote = true;
                        break;
                    }
                }
            }

            return new BridgeTreeRepoInfoDto(repoPath, branch, true, hasRemote);
        }
        catch
        {
            return new BridgeTreeRepoInfoDto(repoPath, null, true, false);
        }
    }

    public static string DetectLanguage(string fileName, string extension)
    {
        if (fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("Containerfile", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("Containerfile.", StringComparison.OrdinalIgnoreCase))
        {
            return "dockerfile";
        }

        return ExtensionToLanguage.TryGetValue(extension, out var mapped) ? mapped : "plaintext";
    }

    public static bool IsLikelyBinary(ReadOnlySpan<byte> bytes)
    {
        var sampleLen = Math.Min(bytes.Length, 4096);
        for (var i = 0; i < sampleLen; i++)
        {
            if (bytes[i] == 0) return true;
        }
        return false;
    }
}
