using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace LunaTerminalBridge;

internal readonly record struct GitRunResult(int ExitCode, string Stdout, string Stderr);

internal readonly record struct GitPorcelainEntry(string StatusCode, string RawPath, string NormalizedPath);

internal readonly record struct GitPorcelainDetailedEntry(
    char IndexStatus,
    char WorkTreeStatus,
    string Code,
    string RawPath,
    string NormalizedPath,
    string? OrigPath,
    bool IsStaged,
    bool IsUnstaged,
    bool IsUntracked,
    bool IsConflicted
);

internal sealed class BridgeGitRunner(string gitExecutable = "git", string? isolatedHomeDir = null)
{
    public const int DefaultReadTimeoutSeconds = 15;
    public const int DefaultWriteTimeoutSeconds = 60;
    public const int DefaultNetworkTimeoutSeconds = 120;
    public const int MaxOutputBytes = 8 * 1024 * 1024;

    private readonly string _gitExecutable = string.IsNullOrWhiteSpace(gitExecutable) ? "git" : gitExecutable;
    private readonly string? _isolatedHomeDir = string.IsNullOrWhiteSpace(isolatedHomeDir) ? null : Path.GetFullPath(isolatedHomeDir);

    public async Task EnsureGitAvailableAsync(string workingDirectory, CancellationToken ct = default)
    {
        var res = await RunAsync(workingDirectory, ["--version"], DefaultReadTimeoutSeconds, null, ct);
        if (res.ExitCode != 0)
        {
            throw new BridgeException(503, "Git is not available in this sandbox.", "git_unavailable");
        }
    }

    public Task<GitRunResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        int timeoutSeconds = DefaultReadTimeoutSeconds,
        IReadOnlyDictionary<string, string>? envOverrides = null,
        CancellationToken ct = default)
    {
        var fullArgs = new List<string>(args.Count + 4)
        {
            // Always bypass dubious-ownership checks on host bind mounts and disable octal path quoting
            "-c",
            "safe.directory=*",
            "-c",
            "core.quotepath=false"
        };
        fullArgs.AddRange(args);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["LC_ALL"] = "C"
        };

        if (_isolatedHomeDir is not null)
        {
            env["HOME"] = _isolatedHomeDir;
            env["XDG_CONFIG_HOME"] = Path.Combine(_isolatedHomeDir, ".config");
            env["GIT_CONFIG_GLOBAL"] = Path.Combine(_isolatedHomeDir, ".gitconfig");
            env["GIT_CONFIG_NOSYSTEM"] = "1";
        }

        if (envOverrides is not null)
        {
            foreach (var (k, v) in envOverrides)
            {
                env[k] = v;
            }
        }

        return RunProcessAsync(
            executable: _gitExecutable,
            workingDirectory: workingDirectory,
            args: fullArgs,
            timeoutSeconds: timeoutSeconds,
            envOverrides: env,
            unavailableErrorCode: "git_unavailable",
            timeoutErrorCode: "git_timeout",
            unavailableMessage: "Git is not installed or unavailable in this sandbox.",
            timeoutMessage: $"Git command timed out after {timeoutSeconds}s.",
            ct: ct);
    }

    public async Task<GitRunResult> RunProcessAsync(
        string executable,
        string workingDirectory,
        IReadOnlyList<string> args,
        int timeoutSeconds = DefaultReadTimeoutSeconds,
        IReadOnlyDictionary<string, string>? envOverrides = null,
        string unavailableErrorCode = "process_unavailable",
        string timeoutErrorCode = "process_timeout",
        string? unavailableMessage = null,
        string? timeoutMessage = null,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Directory.GetCurrentDirectory(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        if (envOverrides is not null)
        {
            foreach (var (k, v) in envOverrides)
            {
                psi.Environment[k] = v;
            }
        }

        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start())
            {
                throw new BridgeException(503, unavailableMessage ?? $"Failed to start {executable}.", unavailableErrorCode);
            }
        }
        catch (Win32Exception)
        {
            throw new BridgeException(503, unavailableMessage ?? $"{executable} is not installed or unavailable.", unavailableErrorCode);
        }
        catch (FileNotFoundException)
        {
            throw new BridgeException(503, unavailableMessage ?? $"{executable} is not installed or unavailable.", unavailableErrorCode);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));

        var stdoutTask = ReadBoundedAsync(proc.StandardOutput.BaseStream, MaxOutputBytes, timeoutCts.Token);
        var stderrTask = ReadBoundedAsync(proc.StandardError.BaseStream, MaxOutputBytes, timeoutCts.Token);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return new GitRunResult(proc.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKillProcess(proc);
            throw new BridgeException(504, timeoutMessage ?? $"Command timed out after {timeoutSeconds}s.", timeoutErrorCode);
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(proc);
            throw;
        }
    }

    public async Task<bool> HasValidHeadAsync(string repoDir, CancellationToken ct = default)
    {
        var res = await RunAsync(repoDir, ["rev-parse", "--verify", "HEAD"], DefaultReadTimeoutSeconds, null, ct);
        return res.ExitCode == 0;
    }

    public async Task<string?> GetHeadShaAsync(string repoDir, CancellationToken ct = default)
    {
        var res = await RunAsync(repoDir, ["rev-parse", "--verify", "HEAD"], DefaultReadTimeoutSeconds, null, ct);
        if (res.ExitCode != 0) return null;
        var sha = res.Stdout.Trim();
        return sha.Length > 0 ? sha : null;
    }

    public async Task<string?> GetCurrentBranchAsync(string repoDir, CancellationToken ct = default)
    {
        var sym = await RunAsync(repoDir, ["symbolic-ref", "--short", "HEAD"], DefaultReadTimeoutSeconds, null, ct);
        if (sym.ExitCode == 0)
        {
            var branch = sym.Stdout.Trim();
            if (branch.Length > 0) return branch;
        }

        var rev = await RunAsync(repoDir, ["rev-parse", "--short", "HEAD"], DefaultReadTimeoutSeconds, null, ct);
        if (rev.ExitCode == 0)
        {
            var sha = rev.Stdout.Trim();
            if (sha.Length > 0) return sha;
        }

        return null;
    }

    public async Task<string?> GetRemoteUrlAsync(string repoDir, string remoteName, CancellationToken ct = default)
    {
        var res = await RunAsync(repoDir, ["remote", "get-url", "--", remoteName], DefaultReadTimeoutSeconds, null, ct);
        if (res.ExitCode != 0) return null;
        var url = res.Stdout.Trim();
        return url.Length > 0 ? url : null;
    }

    public async Task<string?> GetUpstreamBranchAsync(string repoDir, CancellationToken ct = default, string? branch = null)
    {
        var target = string.IsNullOrWhiteSpace(branch) ? "@{upstream}" : $"{branch.Trim()}@{{upstream}}";
        var res = await RunAsync(
            repoDir,
            ["rev-parse", "--abbrev-ref", "--symbolic-full-name", target],
            DefaultReadTimeoutSeconds,
            null,
            ct);
        if (res.ExitCode != 0) return null;
        var upstream = res.Stdout.Trim();
        return upstream.Length > 0 ? upstream : null;
    }

    public async Task<List<string>> GetFileListForCommitAsync(string repoDir, string commitRef = "HEAD", CancellationToken ct = default)
    {
        var res = await RunAsync(
            repoDir,
            ["show", "--stat", "--format=", "--name-only", commitRef],
            DefaultReadTimeoutSeconds,
            null,
            ct);
        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.Stdout)) return [];

        return res.Stdout
            .Split('\n')
            .Select(l => l.TrimEnd('\r').Trim())
            .Where(l => l.Length > 0)
            .ToList();
    }

    public async Task<int> GetCommitChangedFileCountAsync(string repoDir, string commitRef = "HEAD", CancellationToken ct = default)
    {
        var files = await GetFileListForCommitAsync(repoDir, commitRef, ct);
        return files.Count;
    }

    public static bool HasRebaseInProgress(string repoDir)
    {
        var gitDir = BridgePathSecurity.TryResolveGitDir(repoDir);
        if (string.IsNullOrEmpty(gitDir)) return false;
        return Directory.Exists(Path.Combine(gitDir, "rebase-merge"))
            || Directory.Exists(Path.Combine(gitDir, "rebase-apply"));
    }

    public static bool HasMergeInProgress(string repoDir)
    {
        var gitDir = BridgePathSecurity.TryResolveGitDir(repoDir);
        if (string.IsNullOrEmpty(gitDir)) return false;
        return File.Exists(Path.Combine(gitDir, "MERGE_HEAD"));
    }

    public async Task<string?> GetConfigValueAsync(string repoDir, string key, CancellationToken ct = default)
    {
        var res = await RunAsync(repoDir, ["config", "--get", key], DefaultReadTimeoutSeconds, null, ct);
        if (res.ExitCode != 0) return null;
        var val = res.Stdout.Trim();
        return val.Length > 0 ? val : null;
    }

    public async Task<bool> RefExistsAsync(string repoDir, string fullRef, CancellationToken ct = default)
    {
        var res = await RunAsync(repoDir, ["show-ref", "--verify", "--quiet", fullRef], DefaultReadTimeoutSeconds, null, ct);
        return res.ExitCode == 0;
    }

    public Task<GitRunResult> GetStatusPorcelainAsync(string repoDir, string? relPath = null, CancellationToken ct = default)
    {
        string[] args = string.IsNullOrWhiteSpace(relPath)
            ? ["status", "--porcelain=v1", "-uall"]
            : ["status", "--porcelain=v1", "-uall", "--", relPath];
        return RunAsync(repoDir, args, DefaultReadTimeoutSeconds, null, ct);
    }

    public async Task<(bool Ok, int Behind, int Ahead, string? Error)> TryGetAheadBehindAsync(
        string repoDir,
        string baseRef,
        string headRef,
        CancellationToken ct = default)
    {
        var res = await RunAsync(
            repoDir,
            ["rev-list", "--left-right", "--count", $"{baseRef}...{headRef}"],
            DefaultReadTimeoutSeconds,
            null,
            ct);

        if (res.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(res.Stderr) ? res.Stdout.Trim() : res.Stderr.Trim();
            return (false, 0, 0, string.IsNullOrEmpty(err) ? $"Unable to compare {baseRef}...{headRef}" : err);
        }
        var parts = res.Stdout.Trim().Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2
            && int.TryParse(parts[0], out var behind)
            && int.TryParse(parts[1], out var ahead))
        {
            return (true, behind, ahead, null);
        }
        return (false, 0, 0, $"Unexpected rev-list output: {res.Stdout.Trim()}");
    }

    public async Task<(int Behind, int Ahead)> GetAheadBehindAsync(
        string repoDir,
        string baseRef,
        string headRef,
        CancellationToken ct = default)
    {
        var (_, behind, ahead, _) = await TryGetAheadBehindAsync(repoDir, baseRef, headRef, ct);
        return (behind, ahead);
    }

    public static List<GitPorcelainEntry> ParsePorcelainOutput(string stdout)
    {
        var results = new List<GitPorcelainEntry>();
        if (string.IsNullOrEmpty(stdout)) return results;

        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length < 4) continue;

            var code = line[..2].Trim();
            var rawPath = line[3..].Trim();
            var destPath = rawPath;
            var arrowIdx = destPath.IndexOf(" -> ", StringComparison.Ordinal);
            if (arrowIdx >= 0)
            {
                destPath = destPath[(arrowIdx + 4)..];
            }
            destPath = destPath.Trim('"').Replace('\\', '/');
            results.Add(new GitPorcelainEntry(string.IsNullOrEmpty(code) ? "M" : code, rawPath, destPath));
        }

        return results;
    }

    public static List<GitPorcelainDetailedEntry> ParsePorcelainV1Detailed(string stdout)
    {
        var results = new List<GitPorcelainDetailedEntry>();
        if (string.IsNullOrEmpty(stdout)) return results;

        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length < 4) continue;

            var x = line[0];
            var y = line[1];
            var code = line[..2];
            if (code == "!!") continue;

            var rawPath = line[3..];
            string? origPath = null;
            string destPath;

            var arrowIdx = rawPath.IndexOf(" -> ", StringComparison.Ordinal);
            if ((x is 'R' or 'C' || arrowIdx >= 0) && arrowIdx >= 0)
            {
                origPath = UnwrapPorcelainPath(rawPath[..arrowIdx]);
                destPath = UnwrapPorcelainPath(rawPath[(arrowIdx + 4)..]);
            }
            else
            {
                destPath = UnwrapPorcelainPath(rawPath);
            }

            var isUntracked = code == "??";
            var isConflicted = !isUntracked && IsUnmergedStatusCode(code);
            var isStaged = !isUntracked && !isConflicted && x != ' ' && x != '?';
            var isUnstaged = !isUntracked && !isConflicted && y != ' ' && y != '?';

            results.Add(new GitPorcelainDetailedEntry(
                IndexStatus: x,
                WorkTreeStatus: y,
                Code: code,
                RawPath: rawPath,
                NormalizedPath: destPath,
                OrigPath: origPath,
                IsStaged: isStaged,
                IsUnstaged: isUnstaged,
                IsUntracked: isUntracked,
                IsConflicted: isConflicted));
        }

        return results;
    }

    private static string UnwrapPorcelainPath(string raw)
    {
        var s = raw;
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
        {
            s = s[1..^1]
                .Replace("\\\"", "\"", StringComparison.Ordinal)
                .Replace("\\\\", "\\", StringComparison.Ordinal);
        }
        return s.Replace('\\', '/');
    }

    public static bool IsUnmergedStatusCode(string code) =>
        code is "UU" or "AA" or "DD" or "DU" or "UD" or "AU" or "UA";

    private static async Task<string> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            if (read <= 0) break;

            if (total < maxBytes)
            {
                var toWrite = Math.Min(read, maxBytes - total);
                ms.Write(buffer, 0, toWrite);
                total += toWrite;
            }
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static void TryKillProcess(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore cleanup race
        }
    }
}
