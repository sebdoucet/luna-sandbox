using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LunaTerminalBridge;
using Xunit;

namespace LunaSandboxApi.Tests;

public sealed class TerminalBridgeIntegrationTests
{
    private static async Task<(HttpStatusCode Status, JsonNode? Json, string Raw)> SendJsonAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        object? body = null,
        Dictionary<string, string>? headers = null)
    {
        using var req = new HttpRequestMessage(method, path);
        if (headers is not null)
        {
            foreach (var (k, v) in headers)
            {
                req.Headers.TryAddWithoutValidation(k, v);
            }
        }
        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        using var res = await client.SendAsync(req);
        var raw = await res.Content.ReadAsStringAsync();
        JsonNode? parsed = null;
        try { if (!string.IsNullOrWhiteSpace(raw)) parsed = JsonNode.Parse(raw); } catch { /* ignore */ }
        return (res.StatusCode, parsed, raw);
    }

    [Fact]
    public async Task TerminalBridge_EnforcesAdminAuthSessionTokensSignalsReplayCliHistoryAndSameIdRestart()
    {
        const string adminToken = "test-host-admin-secret-123456";
        await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
            Port: 0,
            Host: "127.0.0.1",
            WorkspaceDir: Directory.GetCurrentDirectory(),
            AdminToken: adminToken,
            AllowedSignalsEnv: "notify,attention,progress,stage.ready,file.highlight,workitem.propose",
            IdleTimeoutMs: 300));

        var port = await host.StartAsync();
        Assert.True(port > 0);

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
        var hostHeaders = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

        // 1. Public health probe works without admin token
        var health = await SendJsonAsync(client, HttpMethod.Get, "/health");
        Assert.Equal(HttpStatusCode.OK, health.Status);
        Assert.True(health.Json!["signalsSupported"]!.GetValue<bool>());
        Assert.True(health.Json["adminAuthEnabled"]!.GetValue<bool>());

        // 2. Host management routes reject missing/invalid X-Luna-Bridge-Token (P1-2)
        var unauthCreate = await SendJsonAsync(client, HttpMethod.Post, "/sessions", new { command = "sleep 30" });
        Assert.Equal(HttpStatusCode.Forbidden, unauthCreate.Status);
        var unauthStream = await SendJsonAsync(client, HttpMethod.Get, "/signals/stream");
        Assert.Equal(HttpStatusCode.Forbidden, unauthStream.Status);

        // 2b. Authorized /signals/stream flushes SSE headers immediately even when no signals exist yet
        using (var emptyStreamReq = new HttpRequestMessage(HttpMethod.Get, "/signals/stream"))
        {
            emptyStreamReq.Headers.TryAddWithoutValidation("X-Luna-Bridge-Token", adminToken);
            using var emptyStreamCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var emptyStreamRes = await client.SendAsync(emptyStreamReq, HttpCompletionOption.ResponseHeadersRead, emptyStreamCts.Token);
            Assert.Equal(HttpStatusCode.OK, emptyStreamRes.StatusCode);
            Assert.Equal("text/event-stream", emptyStreamRes.Content.Headers.ContentType?.MediaType);
        }

        // 3. Create two sessions with host admin token
        var s1Res = await SendJsonAsync(client, HttpMethod.Post, "/sessions", new { name = "Sess1", command = "sleep 30" }, hostHeaders);
        var s2Res = await SendJsonAsync(client, HttpMethod.Post, "/sessions", new { name = "Sess2", command = "sleep 30" }, hostHeaders);
        Assert.Equal(HttpStatusCode.Created, s1Res.Status);
        Assert.Equal(HttpStatusCode.Created, s2Res.Status);
        Assert.Null(s1Res.Json!["signalToken"]);

        var s1Id = s1Res.Json["id"]!.GetValue<string>();
        var s2Id = s2Res.Json!["id"]!.GetValue<string>();
        var s1 = host.Core.GetSession(s1Id)!;
        var s2 = host.Core.GetSession(s2Id)!;
        Assert.NotEmpty(s1.SignalToken);
        Assert.NotEmpty(s2.SignalToken);
        Assert.NotEqual(s1.SignalToken, s2.SignalToken);

        // 4. Cross-session token spoofing rejected (401)
        var spoof = await SendJsonAsync(client, HttpMethod.Post, "/signals",
            new { type = "notify", data = new { message = "spoof" } },
            new Dictionary<string, string>
            {
                ["X-Luna-Session-Id"] = s2.Id,
                ["X-Luna-Session-Token"] = s1.SignalToken
            });
        Assert.Equal(HttpStatusCode.Unauthorized, spoof.Status);

        // 5. Forbidden signal type rejected (403)
        var forbidden = await SendJsonAsync(client, HttpMethod.Post, "/signals",
            new { type = "workspace.config.updated", data = new { workspaceId = "ws-1" } },
            new Dictionary<string, string>
            {
                ["X-Luna-Session-Id"] = s1.Id,
                ["X-Luna-Session-Token"] = s1.SignalToken
            });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.Status);

        // 6. Valid signals via LunaSignalCli and HTTP -> seq 1, 2, 3
        Func<string, string?> EnvFor(LiveSession sess) => key => key switch
        {
            "LUNA_BRIDGE_URL" => $"http://127.0.0.1:{port}",
            "LUNA_SESSION_ID" => sess.Id,
            "LUNA_SESSION_TOKEN" => sess.SignalToken,
            _ => null
        };

        var cliOut = new StringWriter();
        var cliErr = new StringWriter();
        var cliExit = await LunaSignalCli.RunAsync(
            ["attention", "--reason", "input_required", "--message", "Need confirmation"],
            cliOut, cliErr, TextReader.Null, EnvFor(s1));
        Assert.Equal(0, cliExit);
        Assert.Contains("Accepted attention", cliOut.ToString());

        var sig2 = await SendJsonAsync(client, HttpMethod.Post, "/signals",
            new { type = "notify", data = new { level = "info", message = "Second" } },
            new Dictionary<string, string> { ["X-Luna-Session-Id"] = s1.Id, ["X-Luna-Session-Token"] = s1.SignalToken });
        Assert.Equal(HttpStatusCode.Accepted, sig2.Status);
        Assert.Equal(2L, sig2.Json!["seq"]!.GetValue<long>());

        var sig3 = await SendJsonAsync(client, HttpMethod.Post, "/signals",
            new { type = "progress", data = new { state = "testing", summary = "Running tests", percent = 50 } },
            new Dictionary<string, string> { ["X-Luna-Session-Id"] = s1.Id, ["X-Luna-Session-Token"] = s1.SignalToken });
        Assert.Equal(HttpStatusCode.Accepted, sig3.Status);
        Assert.Equal(3L, sig3.Json!["seq"]!.GetValue<long>());

        // 7. SSE replay via Last-Event-ID: 1 replays seq 2 and 3
        using (var replayReq = new HttpRequestMessage(HttpMethod.Get, "/signals/stream"))
        {
            replayReq.Headers.TryAddWithoutValidation("X-Luna-Bridge-Token", adminToken);
            replayReq.Headers.TryAddWithoutValidation("Last-Event-ID", "1");
            using var replayCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var replayRes = await client.SendAsync(replayReq, HttpCompletionOption.ResponseHeadersRead, replayCts.Token);
            Assert.Equal(HttpStatusCode.OK, replayRes.StatusCode);

            await using var stream = await replayRes.Content.ReadAsStreamAsync(replayCts.Token);
            using var reader = new StreamReader(stream);
            var sb = new StringBuilder();
            while (!sb.ToString().Contains("\"seq\":3", StringComparison.Ordinal))
            {
                var line = await reader.ReadLineAsync(replayCts.Token);
                if (line is null) break;
                sb.AppendLine(line);
            }
            var replayed = sb.ToString();
            Assert.DoesNotContain("\"seq\":1,", replayed);
            Assert.Contains("\"seq\":2,", replayed);
            Assert.Contains("\"seq\":3,", replayed);
        }

        // 8. Host pushes latched gate -> attention blocked (429), attention --clear still allowed (202)
        var gateRes = await SendJsonAsync(client, HttpMethod.Put, $"/sessions/{s1.Id}/signal-gates", new
        {
            blockedTypes = new Dictionary<string, object>
            {
                ["attention"] = new { reason = "latched_until_user_interaction", retryAfterSeconds = (int?)null }
            }
        }, hostHeaders);
        Assert.Equal(HttpStatusCode.OK, gateRes.Status);

        var blockedAtt = await SendJsonAsync(client, HttpMethod.Post, "/signals",
            new { type = "attention", data = new { reason = "blocked", message = "spam" } },
            new Dictionary<string, string> { ["X-Luna-Session-Id"] = s1.Id, ["X-Luna-Session-Token"] = s1.SignalToken });
        Assert.Equal(HttpStatusCode.TooManyRequests, blockedAtt.Status);

        var clearAtt = await SendJsonAsync(client, HttpMethod.Post, "/signals",
            new { type = "attention", data = new { clear = true } },
            new Dictionary<string, string> { ["X-Luna-Session-Id"] = s1.Id, ["X-Luna-Session-Token"] = s1.SignalToken });
        Assert.Equal(HttpStatusCode.Accepted, clearAtt.Status);

        // 9. Host pushes hard disconnect -> POST /signals returns 503 and CLI exits 5
        var discRes = await SendJsonAsync(client, HttpMethod.Put, $"/sessions/{s1.Id}/signal-gates", new
        {
            disconnected = true,
            disconnectReason = "queue_threshold_exceeded"
        }, hostHeaders);
        Assert.Equal(HttpStatusCode.OK, discRes.Status);

        var discOut = new StringWriter();
        var discErr = new StringWriter();
        var discExit = await LunaSignalCli.RunAsync(
            ["notify", "--message", "Should fail"],
            discOut, discErr, TextReader.Null, EnvFor(s1));
        Assert.Equal(5, discExit);
        Assert.Contains("503", discErr.ToString());

        // 10. Verify LUNA_BRIDGE_ADMIN_TOKEN is stripped from PTY child environment (P1-2)
        var envRes = await SendJsonAsync(client, HttpMethod.Post, "/sessions", new
        {
            name = "EnvCheck",
            command = "env | grep -E '^(LUNA_BRIDGE_ADMIN_TOKEN|LUNA_SESSION_ID|LUNA_SESSION_TOKEN)=' ; sleep 0.1"
        }, hostHeaders);
        Assert.Equal(HttpStatusCode.Created, envRes.Status);
        var envId = envRes.Json!["id"]!.GetValue<string>();
        var envSess = host.Core.GetSession(envId)!;
        for (var i = 0; i < 30 && envSess.IsRunning; i++) await Task.Delay(50);
        var envHist = envSess.ToHistoryDto().History;
        Assert.DoesNotContain("LUNA_BRIDGE_ADMIN_TOKEN=", envHist);
        Assert.Contains($"LUNA_SESSION_ID={envSess.Id}", envHist);
        Assert.Contains($"LUNA_SESSION_TOKEN={envSess.SignalToken}", envHist);

        // 11. workitem.propose via CLI --spec flags
        var wiOut = new StringWriter();
        var wiErr = new StringWriter();
        var wiExit = await LunaSignalCli.RunAsync(
            [
                "workitem.propose",
                "--title", "Brainstorm Feature",
                "--description", "Multi-step workitem",
                "--workflow", "ExistingSpec",
                "--spec", "specs/luna-sandbox/004-terminal-bridge-signal-cli.md",
                "--spec", "specs/luna-sandbox/005-sandbox-api-signal-gatekeeper.md"
            ],
            wiOut, wiErr, TextReader.Null, EnvFor(s2));
        Assert.Equal(0, wiExit);
        Assert.Contains("Accepted workitem.propose", wiOut.ToString());

        // 12. Verify /history, activityState, same-ID restart, and 409 conflict while running
        var quickRes = await SendJsonAsync(client, HttpMethod.Post, "/sessions", new
        {
            id = "reusable-1",
            name = "Quick",
            command = "echo hello-history && sleep 0.2"
        }, hostHeaders);
        Assert.Equal(HttpStatusCode.Created, quickRes.Status);
        Assert.Equal("reusable-1", quickRes.Json!["id"]!.GetValue<string>());

        var dupRes = await SendJsonAsync(client, HttpMethod.Post, "/sessions", new
        {
            id = "reusable-1",
            command = "sleep 1"
        }, hostHeaders);
        Assert.Equal(HttpStatusCode.Conflict, dupRes.Status);

        await Task.Delay(550);
        var histRes = await SendJsonAsync(client, HttpMethod.Get, "/sessions/reusable-1/history", null, hostHeaders);
        Assert.Equal(HttpStatusCode.OK, histRes.Status);
        Assert.Contains("hello-history", histRes.Json!["history"]!.GetValue<string>());
        Assert.Equal("exited", histRes.Json["status"]!.GetValue<string>());
        Assert.Equal("exited", histRes.Json["activityState"]!.GetValue<string>());

        var restartRes = await SendJsonAsync(client, HttpMethod.Post, "/sessions", new
        {
            id = "reusable-1",
            name = "Quick",
            command = "sleep 10"
        }, hostHeaders);
        Assert.Equal(HttpStatusCode.Created, restartRes.Status);
        Assert.Equal("reusable-1", restartRes.Json!["id"]!.GetValue<string>());
        Assert.Equal("running", restartRes.Json["status"]!.GetValue<string>());
        Assert.Equal("idle", restartRes.Json["activityState"]!.GetValue<string>());

        // 13. Verify waiting-for-input detection transitions active -> waiting when interactive question prompt appears
        var waitRes = await SendJsonAsync(client, HttpMethod.Post, "/sessions", new
        {
            id = "wait-check",
            name = "QuestionTest",
            command = "printf 'Pick an option?\\n1. Option A\\nEnter to select\\n'; sleep 10"
        }, hostHeaders);
        Assert.Equal(HttpStatusCode.Created, waitRes.Status);
        await Task.Delay(700);
        var waitHist = await SendJsonAsync(client, HttpMethod.Get, "/sessions/wait-check/history", null, hostHeaders);
        Assert.Equal(HttpStatusCode.OK, waitHist.Status);
        Assert.Equal("waiting", waitHist.Json!["activityState"]!.GetValue<string>());
    }

    [Fact]
    public async Task NativeLinuxPty_ProvidesControllingTerminalResizeSigwinchInputAndExitCode()
    {
        if (!OperatingSystem.IsLinux()) return;

        const string adminToken = "pty-test-secret";
        await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
            Port: 0,
            Host: "127.0.0.1",
            WorkspaceDir: Directory.GetCurrentDirectory(),
            AdminToken: adminToken,
            IdleTimeoutMs: 300));

        var port = await host.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
        var hostHeaders = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

        // 1. Health reports native PTY available without any external pty-spawn binary
        var health = await SendJsonAsync(client, HttpMethod.Get, "/health");
        Assert.Equal(HttpStatusCode.OK, health.Status);
        Assert.True(health.Json!["ptySpawnAvailable"]!.GetValue<bool>());

        // 2. Real controlling terminal, initial stty size, live resize + SIGWINCH, interactive input, and exit code
        // Note: bash defers WINCH traps during `read`, whereas `sleep & wait` dispatches trapped signals immediately.
        var script = string.Join("; ",
            "trap 'echo WINCH:$(stty size)' WINCH",
            "echo TTY:$(tty)",
            "echo INIT:$(stty size)",
            "sleep 5 & wait $!",
            "read -r line",
            "echo GOT:$line",
            "exit 42");

        var createRes = await SendJsonAsync(client, HttpMethod.Post, "/sessions", new
        {
            id = "native-pty-1",
            name = "NativePty",
            command = script,
            cols = 133,
            rows = 37
        }, hostHeaders);
        Assert.Equal(HttpStatusCode.Created, createRes.Status);

        var session = host.Core.GetSession("native-pty-1")!;
        for (var i = 0; i < 40 && !session.ToHistoryDto().History.Contains("INIT:37 133", StringComparison.Ordinal); i++)
        {
            await Task.Delay(50);
        }

        var initialHistory = session.ToHistoryDto().History;
        Assert.Contains("TTY:/dev/pts/", initialHistory);
        Assert.Contains("INIT:37 133", initialHistory);

        // 3. Resize via HTTP -> triggers ioctl(TIOCSWINSZ) + kill(-pid, SIGWINCH)
        var resizeRes = await SendJsonAsync(client, HttpMethod.Post, "/sessions/native-pty-1/resize", new
        {
            cols = 160,
            rows = 45
        }, hostHeaders);
        Assert.Equal(HttpStatusCode.OK, resizeRes.Status);
        Assert.Equal(160, resizeRes.Json!["cols"]!.GetValue<int>());
        Assert.Equal(45, resizeRes.Json["rows"]!.GetValue<int>());

        for (var i = 0; i < 40 && !session.ToHistoryDto().History.Contains("WINCH:45 160", StringComparison.Ordinal); i++)
        {
            await Task.Delay(50);
        }
        Assert.Contains("WINCH:45 160", session.ToHistoryDto().History);

        // 4. Interactive stdin input completes `read -r line` and exits with code 42
        var inputRes = await SendJsonAsync(client, HttpMethod.Post, "/sessions/native-pty-1/input", new
        {
            data = "ping-from-test\n"
        }, hostHeaders);
        Assert.Equal(HttpStatusCode.OK, inputRes.Status);

        for (var i = 0; i < 40 && session.IsRunning; i++)
        {
            await Task.Delay(50);
        }

        var finalHist = await SendJsonAsync(client, HttpMethod.Get, "/sessions/native-pty-1/history", null, hostHeaders);
        Assert.Equal(HttpStatusCode.OK, finalHist.Status);
        Assert.Contains("GOT:ping-from-test", finalHist.Json!["history"]!.GetValue<string>());
        Assert.Equal("exited", finalHist.Json["status"]!.GetValue<string>());
        Assert.Equal(42, finalHist.Json["exitCode"]!.GetValue<int>());
    }

    [Fact]
    public async Task IdleSession_DoesNotFlipToActiveOnNoOpResizeResizeRedrawOrFocusReports()
    {
        if (!OperatingSystem.IsLinux()) return;

        const string adminToken = "idle-guard-secret";
        await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
            Port: 0,
            Host: "127.0.0.1",
            WorkspaceDir: Directory.GetCurrentDirectory(),
            AdminToken: adminToken,
            IdleTimeoutMs: 300));

        var port = await host.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
        var hostHeaders = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

        var script = string.Join("; ",
            "trap 'echo REDRAW:$(stty size)' WINCH",
            "echo READY",
            "while true; do sleep 5 & wait $!; done");

        var createRes = await SendJsonAsync(client, HttpMethod.Post, "/sessions", new
        {
            id = "idle-guard-1",
            name = "IdleGuard",
            command = script,
            cols = 120,
            rows = 32
        }, hostHeaders);
        Assert.Equal(HttpStatusCode.Created, createRes.Status);

        var session = host.Core.GetSession("idle-guard-1")!;
        // Wait for READY and let session settle to idle
        for (var i = 0; i < 40 && session.ToDto().ActivityState != "idle"; i++)
        {
            await Task.Delay(50);
        }
        await Task.Delay(400);
        Assert.Equal("idle", session.ToDto().ActivityState);

        // 1. No-op resize with identical dims -> no SIGWINCH emitted, remains idle
        var noopResize = await SendJsonAsync(client, HttpMethod.Post, "/sessions/idle-guard-1/resize", new
        {
            cols = 120,
            rows = 32
        }, hostHeaders);
        Assert.Equal(HttpStatusCode.OK, noopResize.Status);
        await Task.Delay(150);
        Assert.DoesNotContain("REDRAW:", session.ToHistoryDto().History);
        Assert.Equal("idle", session.ToDto().ActivityState);

        // 2. Real resize triggers SIGWINCH redraw output, yet session stays idle (never flips to active)
        var realResize = await SendJsonAsync(client, HttpMethod.Post, "/sessions/idle-guard-1/resize", new
        {
            cols = 140,
            rows = 40
        }, hostHeaders);
        Assert.Equal(HttpStatusCode.OK, realResize.Status);

        for (var i = 0; i < 30 && !session.ToHistoryDto().History.Contains("REDRAW:40 140", StringComparison.Ordinal); i++)
        {
            await Task.Delay(50);
        }
        Assert.Contains("REDRAW:40 140", session.ToHistoryDto().History);
        Assert.Equal("idle", session.ToDto().ActivityState);

        // 3. Automated focus-in (\x1b[I) and focus-out (\x1b[O) reports never flip session to active
        var focusIn = await SendJsonAsync(client, HttpMethod.Post, "/sessions/idle-guard-1/input", new { data = "\x1b[I" }, hostHeaders);
        var focusOut = await SendJsonAsync(client, HttpMethod.Post, "/sessions/idle-guard-1/input", new { data = "\x1b[O" }, hostHeaders);
        Assert.Equal(HttpStatusCode.OK, focusIn.Status);
        Assert.Equal(HttpStatusCode.OK, focusOut.Status);
        await Task.Delay(150);
        Assert.Equal("idle", session.ToDto().ActivityState);
    }
}
