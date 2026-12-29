using System.Runtime.InteropServices;
using LunaTerminalBridge;

// Multi-call NativeAOT binary:
// - Invoked as `luna-signal` (symlink) or `luna-terminal-bridge signal ...` -> runs signal CLI
// - Otherwise -> starts the HTTP/SSE PTY terminal bridge server
var argv0 = Environment.GetCommandLineArgs().FirstOrDefault() ?? string.Empty;
var invokedName = Path.GetFileNameWithoutExtension(argv0);

if (string.Equals(invokedName, "luna-signal", StringComparison.OrdinalIgnoreCase))
{
    return await LunaSignalCli.RunAsync(args);
}

if (args.Length > 0 && string.Equals(args[0], "signal", StringComparison.OrdinalIgnoreCase))
{
    return await LunaSignalCli.RunAsync(args[1..]);
}

TerminalBridgeCore.EnsureAntigravityAutoSettings();

var port = int.TryParse(Environment.GetEnvironmentVariable("LUNA_BRIDGE_PORT"), out var parsedPort)
    ? parsedPort
    : 7681;
var workspaceDir = Environment.GetEnvironmentVariable("LUNA_WORKSPACE_DIR") ?? "/workspace";
var worktreesDir = Environment.GetEnvironmentVariable("LUNA_WORKTREES_DIR") ?? "/luna-worktrees";
var adminToken = Environment.GetEnvironmentVariable("LUNA_BRIDGE_ADMIN_TOKEN") ?? string.Empty;
var allowedSignalsEnv = Environment.GetEnvironmentVariable("LUNA_ALLOWED_TERMINAL_SIGNALS");
var idleTimeoutMs = int.TryParse(Environment.GetEnvironmentVariable("LUNA_SESSION_IDLE_MS"), out var parsedIdle)
    ? parsedIdle
    : 2500;

await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
    Port: port,
    Host: "0.0.0.0",
    WorkspaceDir: workspaceDir,
    AdminToken: adminToken,
    AllowedSignalsEnv: allowedSignalsEnv,
    IdleTimeoutMs: idleTimeoutMs,
    WorktreesDir: worktreesDir));

var actualPort = await host.StartAsync();
Console.WriteLine($"[luna-terminal-bridge] listening on 0.0.0.0:{actualPort} (workspace: {workspaceDir}, worktrees: {worktreesDir}, native-pty: {host.Core.PtySpawnAvailable}, runtime: dotnet-aot)");

var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
Console.CancelKeyPress += (_, e) => { e.Cancel = true; tcs.TrySetResult(); };
using var sigTermReg = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
{
    ctx.Cancel = true;
    tcs.TrySetResult();
});
AppDomain.CurrentDomain.ProcessExit += (_, _) => tcs.TrySetResult();
await tcs.Task;
return 0;
