using System.Text;
using Luna.NetCore.Results;
using LunaSandboxApi.Models;

namespace LunaSandboxApi.Pipelines.Operations.Shared;

public static class SandboxHelpers
{
    public static LunaResult<string> NormalizeWorkspaceId(string? workspaceId)
    {
        var trimmed = (workspaceId ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trimmed))
        {
            return LunaError.Validation("Workspace UUID is required.");
        }
        return trimmed;
    }

    public static string GetWorktreesVolumeName(string workspaceId)
    {
        var lowered = (workspaceId ?? string.Empty).Trim().ToLowerInvariant();
        var sb = new StringBuilder(lowered.Length);
        foreach (var ch in lowered)
        {
            var isValid = (ch is >= 'a' and <= 'z')
                || (ch is >= '0' and <= '9')
                || ch is '_' or '.' or '-';
            sb.Append(isValid ? ch : '-');
        }

        var sanitized = sb.ToString().Trim('-');
        if (string.IsNullOrEmpty(sanitized))
        {
            sanitized = "default";
        }
        return $"luna-worktrees-{sanitized}";
    }

    public static LunaResult<SandboxRuntimeConfig> ValidateAndNormalizeConfig(
        string routeWorkspaceId,
        SandboxRuntimeConfig config)
    {
        var idResult = NormalizeWorkspaceId(string.IsNullOrWhiteSpace(routeWorkspaceId) ? config.WorkspaceId : routeWorkspaceId);
        if (!idResult.IsSuccess) return idResult.Error!.Value;

        if (string.IsNullOrWhiteSpace(config.LocalPath) || !Path.IsPathRooted(config.LocalPath))
        {
            return LunaError.Validation("LocalPath must be an absolute Linux path.");
        }
        if (config.TerminalPort <= 0)
        {
            return LunaError.Validation("TerminalPort must be a valid positive TCP port.");
        }

        var worktreesRes = ValidateAndNormalizeWorktrees(config.LocalPath, config.Worktrees);
        if (!worktreesRes.IsSuccess) return worktreesRes.Error!.Value;

        var rootFoldersRes = ValidateAndNormalizeRootFolders(config.RootFolders);
        if (!rootFoldersRes.IsSuccess) return rootFoldersRes.Error!.Value;

        var gitRes = ValidateAndNormalizeGitConfig(config.Git);
        if (!gitRes.IsSuccess) return gitRes.Error!.Value;

        var id = idResult.Value!;
        return config with
        {
            WorkspaceId = id,
            WorkspaceName = string.IsNullOrWhiteSpace(config.WorkspaceName) ? id : config.WorkspaceName.Trim(),
            AiFacet = string.IsNullOrWhiteSpace(config.AiFacet) ? "generic" : config.AiFacet.Trim().ToLowerInvariant(),
            Features = config.Features ?? new SandboxFeatures(),
            Proxy = config.Proxy ?? new SandboxProxyConfig(),
            ConfigVersion = Math.Max(1, config.ConfigVersion),
            Worktrees = worktreesRes.Value!,
            RootFolders = rootFoldersRes.Value,
            Git = gitRes.Value
        };
    }

    public static LunaResult<SandboxGitConfig?> ValidateAndNormalizeGitConfig(SandboxGitConfig? raw)
    {
        if (raw is null) return LunaResult<SandboxGitConfig?>.Success(null);

        string? userName = null;
        if (raw.UserName is not null)
        {
            if (ContainsAsciiControlChars(raw.UserName))
            {
                return LunaError.Validation("Git userName contains invalid control characters.");
            }
            var trimmedName = raw.UserName.Trim();
            if (trimmedName.Length > 120)
            {
                return LunaError.Validation("Git userName must be 120 characters or fewer.");
            }
            userName = trimmedName.Length > 0 ? trimmedName : null;
        }

        string? userEmail = null;
        if (raw.UserEmail is not null)
        {
            if (ContainsAsciiControlChars(raw.UserEmail))
            {
                return LunaError.Validation("Git userEmail contains invalid control characters.");
            }
            var trimmedEmail = raw.UserEmail.Trim();
            if (trimmedEmail.Length > 0)
            {
                if (trimmedEmail.Length > 254)
                {
                    return LunaError.Validation("Git userEmail must be 254 characters or fewer.");
                }
                if (trimmedEmail.Any(ch => char.IsWhiteSpace(ch) || ch is '<' or '>'))
                {
                    return LunaError.Validation("Git userEmail must not contain whitespace or angle brackets.");
                }

                var atIdx = trimmedEmail.IndexOf('@');
                if (atIdx <= 0 || atIdx != trimmedEmail.LastIndexOf('@') || atIdx >= trimmedEmail.Length - 1)
                {
                    return LunaError.Validation("Git userEmail must contain a single '@' with non-empty local and domain parts.");
                }

                var local = trimmedEmail[..atIdx];
                var domain = trimmedEmail[(atIdx + 1)..];
                if (local.StartsWith('.') || local.EndsWith('.') || domain.StartsWith('.') || domain.EndsWith('.'))
                {
                    return LunaError.Validation("Git userEmail local and domain parts must not start or end with '.'.");
                }

                userEmail = trimmedEmail;
            }
        }

        var sshMode = string.IsNullOrWhiteSpace(raw.SshMode)
            ? SandboxSshModes.ContainerKey
            : raw.SshMode.Trim().ToLowerInvariant();
        if (sshMode is not (SandboxSshModes.None or SandboxSshModes.ContainerKey))
        {
            return LunaError.Validation($"Unsupported SshMode \"{raw.SshMode}\". Expected \"none\" or \"container-key\".");
        }

        var strictHostKeyChecking = string.IsNullOrWhiteSpace(raw.StrictHostKeyChecking)
            ? SandboxSshHostKeyPolicies.AcceptNew
            : raw.StrictHostKeyChecking.Trim().ToLowerInvariant();
        if (strictHostKeyChecking is not (SandboxSshHostKeyPolicies.AcceptNew or SandboxSshHostKeyPolicies.Yes))
        {
            return LunaError.Validation($"Unsupported StrictHostKeyChecking \"{raw.StrictHostKeyChecking}\". Expected \"accept-new\" or \"yes\".");
        }

        return new SandboxGitConfig(
            UserName: userName,
            UserEmail: userEmail,
            SshMode: sshMode,
            StrictHostKeyChecking: strictHostKeyChecking);
    }

    private static bool ContainsAsciiControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (ch < 0x20 || ch == 0x7F) return true;
        }
        return false;
    }

    private static LunaResult<SandboxWorktreesConfig> ValidateAndNormalizeWorktrees(
        string localPath,
        SandboxWorktreesConfig? raw)
    {
        var cfg = raw ?? new SandboxWorktreesConfig();
        var mode = string.IsNullOrWhiteSpace(cfg.WorktreesMountMode)
            ? SandboxWorktreeMountModes.Volume
            : cfg.WorktreesMountMode.Trim().ToLowerInvariant();

        if (mode is not (SandboxWorktreeMountModes.Volume or SandboxWorktreeMountModes.HostPath))
        {
            return LunaError.Validation($"Unsupported WorktreesMountMode \"{cfg.WorktreesMountMode}\". Expected \"volume\" or \"host-path\".");
        }

        var defaultWorktree = string.IsNullOrWhiteSpace(cfg.DefaultWorktree) ? "main" : cfg.DefaultWorktree.Trim();
        var bootstrapCommand = string.IsNullOrWhiteSpace(cfg.BootstrapCommand) ? null : cfg.BootstrapCommand.Trim();

        if (mode == SandboxWorktreeMountModes.Volume)
        {
            return new SandboxWorktreesConfig(
                DefaultWorktree: defaultWorktree,
                WorktreesMountMode: SandboxWorktreeMountModes.Volume,
                HostWorktreesPath: null,
                BootstrapCommand: bootstrapCommand);
        }

        var rawHostPath = cfg.HostWorktreesPath?.Trim();
        if (string.IsNullOrWhiteSpace(rawHostPath))
        {
            return LunaError.Validation("HostWorktreesPath is required when WorktreesMountMode is \"host-path\".");
        }
        if (ContainsControlChars(rawHostPath))
        {
            return LunaError.Validation("HostWorktreesPath contains invalid control characters.");
        }
        if (ContainsDisallowedColon(rawHostPath))
        {
            return LunaError.Validation("HostWorktreesPath must not contain ':' characters.");
        }
        if (!Path.IsPathRooted(rawHostPath))
        {
            return LunaError.Validation("HostWorktreesPath must be an absolute path.");
        }
        if (ContainsParentTraversalSegment(rawHostPath))
        {
            return LunaError.Validation("HostWorktreesPath must not contain parent directory traversal (\"..\") segments.");
        }

        var normalizedLocal = NormalizeAbsolutePathForComparison(localPath);
        var normalizedHost = NormalizeAbsolutePathForComparison(rawHostPath);

        if (PathsOverlap(normalizedLocal, normalizedHost))
        {
            return LunaError.Validation(
                "HostWorktreesPath must not equal, be inside, or be an ancestor of LocalPath.");
        }

        return new SandboxWorktreesConfig(
            DefaultWorktree: defaultWorktree,
            WorktreesMountMode: SandboxWorktreeMountModes.HostPath,
            HostWorktreesPath: normalizedHost,
            BootstrapCommand: bootstrapCommand);
    }

    private static LunaResult<IReadOnlyList<string>?> ValidateAndNormalizeRootFolders(IReadOnlyList<string>? rawFolders)
    {
        if (rawFolders is null) return LunaResult<IReadOnlyList<string>?>.Success(null);

        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in rawFolders)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            var trimmed = entry.Trim();
            if (ContainsControlChars(trimmed))
            {
                return LunaError.Validation("RootFolders contains invalid control characters.");
            }
            if (Path.IsPathRooted(trimmed) || trimmed.StartsWith('/') || trimmed.StartsWith('\\'))
            {
                return LunaError.Validation($"RootFolders entry \"{trimmed}\" must be a relative path.");
            }

            var slashNormalized = trimmed.Replace('\\', '/').Trim('/');
            if (string.IsNullOrEmpty(slashNormalized)) continue;

            var segments = slashNormalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(s => s is ".." or "."))
            {
                return LunaError.Validation($"RootFolders entry \"{trimmed}\" must not contain \".\" or \"..\" segments.");
            }

            var canonical = string.Join('/', segments);
            if (seen.Add(canonical))
            {
                normalized.Add(canonical);
            }
        }

        return LunaResult<IReadOnlyList<string>?>.Success(normalized.Count > 0 ? normalized : null);
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (ch == '\0' || char.IsControl(ch)) return true;
        }
        return false;
    }

    private static bool ContainsDisallowedColon(string path)
    {
        var startIndex = OperatingSystem.IsWindows() && path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':'
            ? 2
            : 0;
        return path.IndexOf(':', startIndex) >= 0;
    }

    private static bool ContainsParentTraversalSegment(string path) =>
        path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Any(seg => seg == "..");

    private static string NormalizeAbsolutePathForComparison(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full) ?? "/";
        return string.Equals(full, root, StringComparison.Ordinal)
            ? full
            : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool PathsOverlap(string a, string b)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (string.Equals(a, b, comparison)) return true;

        var sep = Path.DirectorySeparatorChar;
        var aPrefix = a.EndsWith(sep) ? a : a + sep;
        var bPrefix = b.EndsWith(sep) ? b : b + sep;

        return b.StartsWith(aPrefix, comparison) || a.StartsWith(bPrefix, comparison);
    }

    public static string GetContainerName(string workspaceId) => $"luna-sandbox-{workspaceId}";

    public static string GetBaseImageTag(SandboxRuntimeConfig cfg)
    {
        var flags =
            $"{(cfg.Features.Git ? "g" : "")}" +
            $"{(cfg.Features.Node ? "n" : "")}" +
            $"{(cfg.Features.Dotnet ? "d" : "")}" +
            $"{(cfg.Features.Python ? "p" : "")}";
        return $"luna-sandbox-base:{(string.IsNullOrEmpty(flags) ? "min" : flags)}";
    }

    public static string GetFacetImageTag(SandboxRuntimeConfig cfg) =>
        $"luna-sandbox-{cfg.AiFacet}:{cfg.WorkspaceId}";

    public static string ExtractLastLines(string text, int maxLines)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .TakeLast(maxLines);
        return string.Join(" | ", lines);
    }
}
