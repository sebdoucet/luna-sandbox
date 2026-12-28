using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LunaTerminalBridge;

public static class LunaSignalCli
{
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        TextReader? stdin = null,
        Func<string, string?>? getEnv = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;
        stdin ??= Console.In;
        getEnv ??= Environment.GetEnvironmentVariable;

        var bridgePort = getEnv("LUNA_BRIDGE_PORT") ?? "7681";
        var bridgeUrl = getEnv("LUNA_BRIDGE_URL");
        if (string.IsNullOrWhiteSpace(bridgeUrl))
        {
            bridgeUrl = $"http://127.0.0.1:{bridgePort}";
        }
        var sessionId = getEnv("LUNA_SESSION_ID") ?? string.Empty;
        var sessionToken = getEnv("LUNA_SESSION_TOKEN") ?? string.Empty;

        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintHelp(stdout);
            return 0;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        if (args.Contains("--list"))
        {
            var asJson = args.Contains("--json");
            try
            {
                var (status, raw) = await SendBridgeRequestAsync(http, HttpMethod.Get, bridgeUrl, "/signals/catalog", sessionId, sessionToken, null);
                if (status < 200 || status >= 300 || string.IsNullOrWhiteSpace(raw))
                {
                    await stderr.WriteLineAsync($"[luna-signal] Failed to fetch catalog (HTTP {status}): {raw}");
                    return 5;
                }

                var catalog = JsonSerializer.Deserialize(raw, BridgeJsonContext.Default.SignalCatalogResponseDto);
                if (catalog is null)
                {
                    await stderr.WriteLineAsync($"[luna-signal] Failed to parse catalog (HTTP {status}): {raw}");
                    return 5;
                }

                if (asJson)
                {
                    await stdout.WriteLineAsync(raw);
                    return 0;
                }

                if (catalog.Disconnected)
                {
                    await stdout.WriteLineAsync($"Status: DISCONNECTED ({catalog.DisconnectReason ?? "disconnected"})");
                }
                await stdout.WriteLineAsync($"Allowed signal types ({catalog.EnabledTypes.Count}):");
                foreach (var sig in catalog.Signals)
                {
                    var gateNote = sig.Gate.Blocked ? $" [BLOCKED: {sig.Gate.Reason}]" : string.Empty;
                    await stdout.WriteLineAsync($"  - {sig.Type}{gateNote}: {sig.Description}");
                    foreach (var (k, v) in sig.Fields)
                    {
                        await stdout.WriteLineAsync($"      {k}: {v}");
                    }
                }
                return 0;
            }
            catch (Exception ex)
            {
                await stderr.WriteLineAsync($"[luna-signal] Bridge unreachable at {bridgeUrl}: {ex.Message}");
                return 5;
            }
        }

        var type = (args[0] ?? string.Empty).Trim().ToLowerInvariant();
        if (type.Length == 0 || type.StartsWith('-'))
        {
            await stderr.WriteLineAsync("[luna-signal] First argument must be a signal type (or --list / --help).");
            return 2;
        }

        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(sessionToken))
        {
            await stderr.WriteLineAsync("[luna-signal] Missing LUNA_SESSION_ID or LUNA_SESSION_TOKEN. Run inside a Luna sandbox PTY session.");
            return 5;
        }

        JsonObject payloadData;
        try
        {
            var (data, rawJson, useStdin) = ParseFlags(type, args[1..]);
            if (rawJson is not null)
            {
                if (JsonNode.Parse(rawJson) is not JsonObject obj)
                {
                    throw new ArgumentException("Signal payload must be a JSON object");
                }
                payloadData = obj;
            }
            else if (useStdin)
            {
                var stdinText = await stdin.ReadToEndAsync();
                if (JsonNode.Parse(stdinText) is not JsonObject obj)
                {
                    throw new ArgumentException("Signal payload must be a JSON object");
                }
                payloadData = obj;
            }
            else
            {
                payloadData = data;
            }
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync($"[luna-signal] Invalid arguments: {ex.Message}");
            return 2;
        }

        try
        {
            var bodyObj = new JsonObject
            {
                ["type"] = type,
                ["data"] = payloadData
            };
            var bodyJson = bodyObj.ToJsonString();

            var (status, raw) = await SendBridgeRequestAsync(http, HttpMethod.Post, bridgeUrl, "/signals", sessionId, sessionToken, bodyJson);
            if (status is >= 200 and < 300)
            {
                var accepted = string.IsNullOrWhiteSpace(raw)
                    ? null
                    : JsonSerializer.Deserialize(raw, BridgeJsonContext.Default.SignalAcceptedResponse);
                var suffix = accepted is not null ? $" ({accepted.SignalId}, seq {accepted.Seq})" : string.Empty;
                await stdout.WriteLineAsync($"Accepted {type}{suffix}");
                return 0;
            }

            string errMsg = raw;
            try
            {
                var parsedErr = JsonSerializer.Deserialize(raw, BridgeJsonContext.Default.ErrorResponse);
                if (!string.IsNullOrWhiteSpace(parsedErr?.Error)) errMsg = parsedErr.Error;
            }
            catch { /* keep raw */ }

            if (string.IsNullOrWhiteSpace(errMsg)) errMsg = $"HTTP {status}";
            await stderr.WriteLineAsync($"[luna-signal] Rejected ({status}): {errMsg}");

            if (status is 400 or 403) return 3;
            if (status is 413 or 429) return 4;
            return 5;
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync($"[luna-signal] Bridge unreachable at {bridgeUrl}: {ex.Message}");
            return 5;
        }
    }

    private static (JsonObject Data, string? RawJson, bool UseStdin) ParseFlags(string type, string[] args)
    {
        var data = new JsonObject();
        var files = new List<string>();
        var specs = new List<string>();
        string? rawJson = null;
        var useStdin = false;

        string NextVal(ref int idx, string flag)
        {
            if (idx + 1 >= args.Length) throw new ArgumentException($"Missing value for {flag}");
            return args[++idx];
        }

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--json":
                    rawJson = NextVal(ref i, arg);
                    break;
                case "--stdin":
                    useStdin = true;
                    break;
                case "--level":
                    data["level"] = NextVal(ref i, arg);
                    break;
                case "--title":
                    data["title"] = NextVal(ref i, arg);
                    break;
                case "--description":
                    data["description"] = NextVal(ref i, arg);
                    break;
                case "--workflow":
                    data["defaultWorkflow"] = NextVal(ref i, arg);
                    break;
                case "--spec":
                    specs.Add(NextVal(ref i, arg));
                    break;
                case "--message":
                    data["message"] = NextVal(ref i, arg);
                    break;
                case "--reason":
                    data["reason"] = NextVal(ref i, arg);
                    break;
                case "--clear":
                    data["clear"] = true;
                    break;
                case "--state":
                    data["state"] = NextVal(ref i, arg);
                    break;
                case "--summary":
                    data["summary"] = NextVal(ref i, arg);
                    break;
                case "--percent":
                {
                    var rawVal = NextVal(ref i, arg);
                    if (!double.TryParse(rawVal, System.Globalization.CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n))
                    {
                        throw new ArgumentException("--percent must be a number");
                    }
                    data["percent"] = (int)Math.Round(n);
                    break;
                }
                case "--file":
                    files.Add(NextVal(ref i, arg));
                    break;
                case "--path":
                    data["path"] = NextVal(ref i, arg);
                    break;
                case "--line":
                {
                    var rawVal = NextVal(ref i, arg);
                    if (!int.TryParse(rawVal, out var n) || n < 1)
                    {
                        throw new ArgumentException("--line must be a positive integer");
                    }
                    data["line"] = n;
                    break;
                }
                case "--end-line":
                {
                    var rawVal = NextVal(ref i, arg);
                    if (!int.TryParse(rawVal, out var n) || n < 1)
                    {
                        throw new ArgumentException("--end-line must be a positive integer");
                    }
                    data["endLine"] = n;
                    break;
                }
                case "--note":
                    data["note"] = NextVal(ref i, arg);
                    break;
                default:
                    throw new ArgumentException($"Unknown flag \"{arg}\" for signal \"{type}\"");
            }
        }

        if (files.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var f in files) arr.Add((JsonNode?)JsonValue.Create(f));
            data["files"] = arr;
        }

        if (specs.Count > 0)
        {
            var arr = new JsonArray();
            for (var idx = 0; idx < specs.Count; idx++)
            {
                var specPath = specs[idx];
                arr.Add((JsonNode)new JsonObject
                {
                    ["key"] = $"step-{idx + 1}",
                    ["title"] = InferStepTitleFromSpecPath(specPath),
                    ["specPath"] = specPath
                });
            }
            data["steps"] = arr;
        }

        return (data, rawJson, useStdin);
    }

    private static string InferStepTitleFromSpecPath(string specPath)
    {
        var normalized = (specPath ?? string.Empty).Replace('\\', '/');
        var fileName = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "Step";
        var withoutExt = Path.GetFileNameWithoutExtension(fileName);
        var trimmed = withoutExt.TrimStart('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '-', '_');
        var cleaned = trimmed.Replace('-', ' ').Replace('_', ' ').Trim();
        if (cleaned.Length == 0) return string.IsNullOrEmpty(withoutExt) ? "Step" : withoutExt;
        return char.ToUpperInvariant(cleaned[0]) + cleaned[1..];
    }

    private static async Task<(int Status, string Body)> SendBridgeRequestAsync(
        HttpClient http,
        HttpMethod method,
        string bridgeUrl,
        string pathname,
        string sessionId,
        string sessionToken,
        string? bodyJson)
    {
        var target = new Uri(new Uri(bridgeUrl.TrimEnd('/') + "/"), pathname.TrimStart('/'));
        using var req = new HttpRequestMessage(method, target);
        if (!string.IsNullOrWhiteSpace(sessionId)) req.Headers.TryAddWithoutValidation("X-Luna-Session-Id", sessionId);
        if (!string.IsNullOrWhiteSpace(sessionToken)) req.Headers.TryAddWithoutValidation("X-Luna-Session-Token", sessionToken);
        if (bodyJson is not null)
        {
            req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
        }

        using var res = await http.SendAsync(req);
        var raw = await res.Content.ReadAsStringAsync();
        return ((int)res.StatusCode, raw);
    }

    private static void PrintHelp(TextWriter stdout)
    {
        stdout.WriteLine("""
            Usage:
              luna-signal --list [--json]
              luna-signal <type> [flags]
              luna-signal <type> --json '<json-object>'
              echo '<json-object>' | luna-signal <type> --stdin

            Signal types:
              notify            --message <text> [--level info|success|warning|error] [--title <text>]
              attention         --reason input_required|approval_needed|blocked|error --message <text>
              attention         --clear
              progress          --state <label> --summary <text> [--percent <0-100>]
              stage.ready       --summary <text> [--file <relative-path>]...
              file.highlight    --path <relative-path> [--line <n>] [--end-line <n>] [--note <text>]
              workitem.propose  --title <text> [--description <text>] [--workflow <name>] [--spec <relative-path>]... (or --json/--stdin)
            """);
    }
}
