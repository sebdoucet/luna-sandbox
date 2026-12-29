using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace LunaTerminalBridge;

internal readonly record struct GitRunResult(int ExitCode, string Stdout, string Stderr);

internal readonly record struct GitPorcelainEntry(string StatusCode, string RawPath, string NormalizedPath);

internal sealed class BridgeGitRunner(string gitExecutable = "git")
{
    public const int DefaultReadTimeoutSeconds = 15;
    public const int DefaultWriteTimeoutSeconds = 60;
    public const int MaxOutputBytes = 8 * 1024 * 1024;

    private readonly string _gitExecutable = string.IsNullOrWhiteSpace(gitExecutable) ? "git" : gitExecutable;

    public async Task EnsureGitAvailableAsync(string workingDirectory, CancellationToken ct = default)
    {
        var res = await RunAsync(workingDirectory, ["--version"], DefaultReadTimeoutSeconds, null, ct);
        if (res.ExitCode != 0)
        {
            throw new BridgeException(503, "Git is not available in this sandbox.", "git_unavailable");
        }
    }

    public async Task<GitRunResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        int timeoutSeconds = DefaultReadTimeoutSeconds,
        IReadOnlyDictionary<string, string>? envOverrides = null,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(_gitExecutable)
        {
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Directory.GetCurrentDirectory(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        // Always bypass dubious-ownership checks on host bind mounts and disable octal path quoting
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("safe.directory=*");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=false");

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["LC_ALL"] = "C";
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
                throw new BridgeException(503, "Failed to start git process.", "git_unavailable");
            }
        }
        catch (Win32Exception)
        {
            throw new BridgeException(503, "Git is not installed or unavailable in this sandbox.", "git_unavailable");
        }
        catch (FileNotFoundException)
        {
            throw new BridgeException(503, "Git is not installed or unavailable in this sandbox.", "git_unavailable");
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
            throw new BridgeException(504, $"Git command timed out after {timeoutSeconds}s.", "git_timeout");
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
        var res = await RunAsync(repoDir, ["remote", "get-url", remoteName], DefaultReadTimeoutSeconds, null, ct);
        if (res.ExitCode != 0) return null;
        var url = res.Stdout.Trim();
        return url.Length > 0 ? url : null;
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
