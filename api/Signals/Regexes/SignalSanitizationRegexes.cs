using System.Text.RegularExpressions;

namespace LunaSandboxApi.Signals.Regexes;

public static partial class SignalSanitizationRegexes
{
    [GeneratedRegex(@"\x1b(\[[0-9;?]*[A-Za-z]|\][^\x07\x1b]*(\x07|\x1b\\))", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 50)]
    public static partial Regex GetAnsiEscapeRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 50)]
    public static partial Regex GetHtmlTagRegex();

    [GeneratedRegex(@"\b(javascript|data|file|vbscript)\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 50)]
    public static partial Regex GetDangerousSchemeRegex();

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 20)]
    public static partial Regex GetStepKeyRegex();
}
