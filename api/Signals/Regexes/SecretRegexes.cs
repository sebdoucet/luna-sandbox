using System.Text.RegularExpressions;

namespace LunaSandboxApi.Signals.Regexes;

public static partial class SecretRegexes
{
    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 50)]
    public static partial Regex GetPrivateKeyRegex();

    [GeneratedRegex(@"\bgh[pousr]_[A-Za-z0-9_]{20,}\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 50)]
    public static partial Regex GetGitHubTokenRegex();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9_-]{20,}\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 50)]
    public static partial Regex GetApiKeyRegex();

    [GeneratedRegex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 50)]
    public static partial Regex GetAwsAccessKeyRegex();

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9\-._~+/]+=*\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 50)]
    public static partial Regex GetBearerRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 50)]
    public static partial Regex GetJwtRegex();

    public static bool ContainsSecret(string text) =>
        GetPrivateKeyRegex().IsMatch(text)
        || GetGitHubTokenRegex().IsMatch(text)
        || GetApiKeyRegex().IsMatch(text)
        || GetAwsAccessKeyRegex().IsMatch(text)
        || GetBearerRegex().IsMatch(text)
        || GetJwtRegex().IsMatch(text);
}
