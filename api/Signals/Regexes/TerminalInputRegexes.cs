using System.Text.RegularExpressions;

namespace LunaSandboxApi.Signals.Regexes;

public static partial class TerminalInputRegexes
{
    [GeneratedRegex(@"^\x1b(\[[0-9;?]*[Rc]|\]1[01];)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 20)]
    public static partial Regex GetAutomatedTerminalReplyRegex();
}
