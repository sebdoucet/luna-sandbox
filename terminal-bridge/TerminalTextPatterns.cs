using System.Text.RegularExpressions;

namespace LunaTerminalBridge;

internal static partial class TerminalTextPatterns
{
    [GeneratedRegex(@"\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)", RegexOptions.CultureInvariant)]
    private static partial Regex OscSequenceRegex();

    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]", RegexOptions.CultureInvariant)]
    private static partial Regex CsiSequenceRegex();

    [GeneratedRegex(@"\x1b[@-Z\\-_]", RegexOptions.CultureInvariant)]
    private static partial Regex TwoByteEscRegex();

    [GeneratedRegex(@"[\x00-\x1f\x7f]", RegexOptions.CultureInvariant)]
    private static partial Regex ControlCharsRegex();

    [GeneratedRegex(@"^\x1b(\[[0-9;?]*[RcIO]|\]1[01];)", RegexOptions.CultureInvariant)]
    private static partial Regex AutomatedTerminalReplyRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9_-]{1,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex SessionIdRegex();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{1,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex WorktreeIdRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._/\-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex GitBranchCharsRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._\-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex GitRemoteNameRegex();

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9.-]{0,251}[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex SshHostRegex();

    [GeneratedRegex(@"^[^\s\x00-\x1f\x7f]+$", RegexOptions.CultureInvariant)]
    private static partial Regex RemoteUrlCharsRegex();

    [GeneratedRegex(@"\b(?:enter to (?:select|submit|confirm)|space to toggle|use arrow keys|select an option|type your (?:own )?answer|allow once|allow always|approve|proceed\?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WaitingPromptCueRegex();

    [GeneratedRegex(@"(?:\[y/n\]|\(y/n\)|\[yes/no\]|↑/↓|↑↓)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WaitingYesNoCueRegex();

    [GeneratedRegex(@"^(?:[❯›>●○☐☑]\s*)?(?:\d+[.)]\s+|other\b|cancel\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChoiceLineRegex();

    public static bool IsValidSessionId(string candidate) => SessionIdRegex().IsMatch(candidate);

    public static bool IsValidWorktreeId(string? candidate) =>
        !string.IsNullOrEmpty(candidate) && WorktreeIdRegex().IsMatch(candidate);

    public static bool IsValidGitBranchName(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        if (ContainsControlChars(candidate)) return false;
        var s = candidate.Trim();
        if (s.StartsWith('-') || s.StartsWith('/') || s.EndsWith('/') || s.EndsWith('.')) return false;
        if (s.Contains("..", StringComparison.Ordinal)
            || s.Contains("//", StringComparison.Ordinal)
            || s.Contains("@{", StringComparison.Ordinal)
            || s.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return GitBranchCharsRegex().IsMatch(s);
    }

    public static bool IsValidGitRemoteName(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        if (ContainsControlChars(candidate)) return false;
        var s = candidate.Trim();
        return GitRemoteNameRegex().IsMatch(s);
    }

    public static bool IsValidSshHost(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        if (ContainsControlChars(candidate)) return false;
        var s = candidate.Trim().ToLowerInvariant();
        if (s.Length > 253 || s.Contains("..", StringComparison.Ordinal)) return false;
        return SshHostRegex().IsMatch(s);
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (ch < 0x20 || ch == 0x7F) return true;
        }
        return false;
    }

    public static bool IsValidRemoteUrl(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var s = candidate.Trim();
        if (s.StartsWith('-')) return false;
        return RemoteUrlCharsRegex().IsMatch(s);
    }

    public static bool IsAutomatedTerminalReply(string? data) =>
        !string.IsNullOrEmpty(data) && AutomatedTerminalReplyRegex().IsMatch(data);

    public static string StripAnsi(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return string.Empty;
        var s = OscSequenceRegex().Replace(chunk, string.Empty);
        s = CsiSequenceRegex().Replace(s, string.Empty);
        s = TwoByteEscRegex().Replace(s, string.Empty);
        return s.Replace("\r", string.Empty, StringComparison.Ordinal);
    }

    public static string ExtractVisibleText(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return string.Empty;
        return ControlCharsRegex().Replace(StripAnsi(chunk), string.Empty).Trim();
    }

    public static bool LooksLikeWaitingForInput(string? recentTail)
    {
        if (string.IsNullOrWhiteSpace(recentTail)) return false;

        var lines = recentTail
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .TakeLast(16)
            .ToArray();

        if (lines.Length == 0) return false;

        var joined = string.Join('\n', lines);
        if (WaitingPromptCueRegex().IsMatch(joined) || WaitingYesNoCueRegex().IsMatch(joined))
        {
            return true;
        }

        var hasQuestion = lines.Any(l => l.Length <= 240 && l.EndsWith('?'));
        var hasChoice = lines.Any(l => ChoiceLineRegex().IsMatch(l));
        return hasQuestion && hasChoice;
    }
}
