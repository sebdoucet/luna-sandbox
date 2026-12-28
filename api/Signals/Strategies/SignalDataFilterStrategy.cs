using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LunaSandboxApi.Models;
using LunaSandboxApi.Signals.Regexes;
using Microsoft.Extensions.Options;

namespace LunaSandboxApi.Signals.Strategies;

/// <summary>
/// Advanced content &amp; path filtering strategy (Order 400):
/// uses source-generated <see cref="SignalSanitizationRegexes"/> and <see cref="SecretRegexes"/>
/// alongside ReDoS-safe dynamic config patterns, sensitive file globs, and host realpath symlink containment.
/// </summary>
public sealed class SignalDataFilterStrategy(IOptions<SandboxSignalOptions> options) : ISignalAuthorizationStrategy
{
    public string Name => "SignalDataFilter";
    public int Order => 400;

    public ValueTask<SignalAuthorizationResult> EvaluateAsync(
        SignalAuthorizationContext context,
        CancellationToken ct = default)
    {
        var cfg = options.Value.DataFiltering;
        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(cfg.RegexTimeoutMs, 10, 500));
        var customDenyRegexes = CompileSafeRegexes(cfg.DeniedContentPatterns, timeout);
        var deniedGlobRegexes = CompileGlobRegexes(cfg.DeniedPathGlobs, timeout);
        var allowedGlobRegexes = CompileGlobRegexes(cfg.AllowedPathGlobs, timeout);

        var obj = context.SanitizedData;
        var keys = obj.Select(kv => kv.Key).ToList();

        foreach (var key in keys)
        {
            var node = obj[key];
            if (node is JsonValue val && val.TryGetValue<string>(out var str))
            {
                if (string.Equals(key, "path", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryValidateWorkspacePath(str, context.Policy.WorkspaceRootPath, deniedGlobRegexes, allowedGlobRegexes, out var normalizedPath, out var pathErr))
                    {
                        return ValueTask.FromResult(SignalAuthorizationResult.Deny("denied_path", pathErr, Name));
                    }
                    obj[key] = normalizedPath;
                    continue;
                }

                var cleaned = CleanText(str, cfg.StripAnsiAndHtml);
                if (IsContentBlocked(cleaned, cfg.BlockSecretPatterns, customDenyRegexes, out var contentErr))
                {
                    return ValueTask.FromResult(SignalAuthorizationResult.Deny("denied_content", contentErr, Name));
                }
                obj[key] = cleaned;
            }
            else if (node is JsonArray arr && string.Equals(key, "files", StringComparison.OrdinalIgnoreCase))
            {
                var cleanedArr = new JsonArray();
                foreach (var item in arr)
                {
                    if (item is not JsonValue iv || !iv.TryGetValue<string>(out var rawPath))
                    {
                        return ValueTask.FromResult(SignalAuthorizationResult.Deny("denied_path", "File entry must be a string.", Name));
                    }
                    if (!TryValidateWorkspacePath(rawPath, context.Policy.WorkspaceRootPath, deniedGlobRegexes, allowedGlobRegexes, out var normalizedPath, out var pathErr))
                    {
                        return ValueTask.FromResult(SignalAuthorizationResult.Deny("denied_path", pathErr, Name));
                    }
                    cleanedArr.Add(normalizedPath);
                }
                obj[key] = cleanedArr;
            }
            else if (node is JsonArray stepsArr && string.Equals(key, "steps", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var item in stepsArr)
                {
                    if (item is not JsonObject stepObj) continue;
                    var stepKeys = stepObj.Select(kv => kv.Key).ToList();
                    foreach (var sk in stepKeys)
                    {
                        if (stepObj[sk] is not JsonValue sv || !sv.TryGetValue<string>(out var sval)) continue;

                        if (string.Equals(sk, "specPath", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(sk, "targetFolder", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!TryValidateWorkspacePath(sval, context.Policy.WorkspaceRootPath, deniedGlobRegexes, allowedGlobRegexes, out var normalizedPath, out var pathErr))
                            {
                                return ValueTask.FromResult(SignalAuthorizationResult.Deny("denied_path", pathErr, Name));
                            }
                            stepObj[sk] = normalizedPath;
                            continue;
                        }

                        var cleanedStepVal = CleanText(sval, cfg.StripAnsiAndHtml);
                        if (IsContentBlocked(cleanedStepVal, cfg.BlockSecretPatterns, customDenyRegexes, out var stepContentErr))
                        {
                            return ValueTask.FromResult(SignalAuthorizationResult.Deny("denied_content", stepContentErr, Name));
                        }
                        stepObj[sk] = cleanedStepVal;
                    }
                }
            }
        }

        return ValueTask.FromResult(SignalAuthorizationResult.Allow());
    }

    private static string CleanText(string input, bool stripAnsiAndHtml)
    {
        var text = input;
        if (stripAnsiAndHtml)
        {
            text = SignalSanitizationRegexes.GetAnsiEscapeRegex().Replace(text, string.Empty);
            text = SignalSanitizationRegexes.GetHtmlTagRegex().Replace(text, string.Empty);
        }

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch == '\0') continue;
            if (char.IsControl(ch) && ch is not ('\n' or '\t')) continue;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    private static bool IsContentBlocked(
        string text,
        bool blockSecrets,
        IReadOnlyList<Regex> customDenyRegexes,
        out string reason)
    {
        if (SignalSanitizationRegexes.GetDangerousSchemeRegex().IsMatch(text))
        {
            reason = "Signal text contains a disallowed URL scheme.";
            return true;
        }

        if (blockSecrets && SecretRegexes.ContainsSecret(text))
        {
            reason = "Signal text matched a secret/credential leak pattern.";
            return true;
        }

        foreach (var rx in customDenyRegexes)
        {
            try
            {
                if (rx.IsMatch(text))
                {
                    reason = "Signal text matched a configured deny content pattern.";
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                reason = "Signal content filter timed out.";
                return true;
            }
        }

        reason = string.Empty;
        return false;
    }

    public static bool TryValidateWorkspacePath(
        string rawPath,
        string? workspaceRootPath,
        IReadOnlyList<Regex> deniedGlobs,
        IReadOnlyList<Regex> allowedGlobs,
        out string normalized,
        out string error)
    {
        normalized = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Contains('\0'))
        {
            error = "Path is empty or contains invalid characters.";
            return false;
        }

        if (rawPath.Any(c => char.IsControl(c)))
        {
            error = "Path contains control characters.";
            return false;
        }

        var unified = rawPath.Trim().Replace('\\', '/');
        if (unified.StartsWith('/') || (unified.Length >= 2 && unified[1] == ':'))
        {
            error = "Path must be workspace-relative.";
            return false;
        }

        var segments = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            error = "Path traversal segments are not allowed.";
            return false;
        }

        var norm = string.Join('/', segments);
        normalized = norm;

        foreach (var deny in deniedGlobs)
        {
            if (deny.IsMatch(norm))
            {
                error = $"Path \"{norm}\" is blocked by sensitive-file glob policy.";
                return false;
            }
        }

        if (allowedGlobs.Count > 0 && !allowedGlobs.Any(a => a.IsMatch(norm)))
        {
            error = $"Path \"{norm}\" does not match allowed path globs.";
            return false;
        }

        // P2-1: Host realpath symlink containment check when workspace root is known
        if (!string.IsNullOrWhiteSpace(workspaceRootPath) && Directory.Exists(workspaceRootPath))
        {
            var rootFull = Path.GetFullPath(workspaceRootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var candidate = Path.GetFullPath(Path.Combine(rootFull, norm));
            if (!IsWithinRoot(candidate, rootFull))
            {
                error = "Resolved path escapes workspace root.";
                return false;
            }

            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                var target = File.ResolveLinkTarget(candidate, returnFinalTarget: true);
                if (target is not null && !IsWithinRoot(Path.GetFullPath(target.FullName), rootFull))
                {
                    error = "Symlink target escapes workspace root.";
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsWithinRoot(string candidateFull, string rootFull) =>
        candidateFull.Equals(rootFull, StringComparison.Ordinal)
        || candidateFull.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static IReadOnlyList<Regex> CompileSafeRegexes(IEnumerable<string>? patterns, TimeSpan timeout)
    {
        if (patterns is null) return [];
        var list = new List<Regex>();
        foreach (var p in patterns)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            try
            {
                list.Add(new Regex(p, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, timeout));
            }
            catch
            {
                // Ignore invalid regex patterns safely
            }
        }
        return list;
    }

    private static IReadOnlyList<Regex> CompileGlobRegexes(IEnumerable<string>? globs, TimeSpan timeout)
    {
        if (globs is null) return [];
        var list = new List<Regex>();
        foreach (var raw in globs)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var rx = GlobToRegexPattern(raw.Trim().Replace('\\', '/'));
            list.Add(new Regex(rx, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, timeout));
        }
        return list;
    }

    private static string GlobToRegexPattern(string glob)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    if (i + 2 < glob.Length && glob[i + 2] == '/')
                    {
                        sb.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        sb.Append(".*");
                        i++;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }
        sb.Append('$');
        return sb.ToString();
    }
}
