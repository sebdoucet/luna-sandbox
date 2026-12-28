using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace LunaTerminalBridge;

public sealed class TerminalBridgeHost : IAsyncDisposable
{
    public WebApplication App { get; }
    public TerminalBridgeCore Core { get; }
    public int BoundPort { get; private set; }

    private TerminalBridgeHost(WebApplication app, TerminalBridgeCore core)
    {
        App = app;
        Core = core;
    }

    public static TerminalBridgeHost Create(BridgeServerOptions opts)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        if (string.Equals(Environment.GetEnvironmentVariable("LUNA_BRIDGE_VERBOSE"), "true", StringComparison.OrdinalIgnoreCase))
        {
            builder.Logging.AddConsole();
        }

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            var ip = opts.Host is "127.0.0.1" or "localhost"
                ? IPAddress.Loopback
                : IPAddress.Any;
            kestrel.Listen(ip, opts.Port);
        });

        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.TypeInfoResolverChain.Insert(0, BridgeJsonContext.Default);
        });

        var core = new TerminalBridgeCore(opts);
        var app = builder.Build();
        MapRoutes(app, core);
        return new TerminalBridgeHost(app, core);
    }

    public async Task<int> StartAsync(CancellationToken ct = default)
    {
        await App.StartAsync(ct);
        var addresses = App.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses is not null)
        {
            foreach (var addr in addresses)
            {
                if (Uri.TryCreate(addr, UriKind.Absolute, out var uri) && uri.Port > 0)
                {
                    BoundPort = uri.Port;
                    Core.SetBoundPort(BoundPort);
                    break;
                }
            }
        }
        return BoundPort;
    }

    public async ValueTask DisposeAsync()
    {
        try { await App.StopAsync(); } catch { /* ignore */ }
        await App.DisposeAsync();
        await Core.DisposeAsync();
    }

    private static void MapRoutes(WebApplication app, TerminalBridgeCore core)
    {
        // Public health probe
        app.MapGet("/health", ctx =>
            WriteJsonAsync(ctx, 200, core.GetHealth(), BridgeJsonContext.Default.BridgeHealthDto));

        // Session-callable: signal catalog discovery
        app.MapGet("/signals/catalog", ctx =>
        {
            var authed = core.AuthenticateSession(
                ctx.Request.Headers["X-Luna-Session-Id"].FirstOrDefault(),
                ctx.Request.Headers["X-Luna-Session-Token"].FirstOrDefault());

            var payload = authed is not null
                ? authed.BuildCatalogForSession(core.EnabledSignalTypes)
                : SignalCatalog.BuildPayload(core.EnabledSignalTypes);

            return WriteJsonAsync(ctx, 200, payload, BridgeJsonContext.Default.SignalCatalogResponseDto);
        });

        // Session-callable: emit a whitelisted terminal signal
        app.MapPost("/signals", async ctx =>
        {
            var session = core.AuthenticateSession(
                ctx.Request.Headers["X-Luna-Session-Id"].FirstOrDefault(),
                ctx.Request.Headers["X-Luna-Session-Token"].FirstOrDefault());
            if (session is null)
            {
                await WriteErrorAsync(ctx, 401, "Invalid or missing session signal token.");
                return;
            }
            if (!session.IsRunning)
            {
                await WriteErrorAsync(ctx, 409, "Session is not running.");
                return;
            }
            if (session.SignalsDisconnected)
            {
                await WriteJsonAsync(
                    ctx,
                    503,
                    new ErrorResponse("Signal channel is disconnected for this session.", Reason: session.SignalDisconnectReason ?? "disconnected"),
                    BridgeJsonContext.Default.ErrorResponse);
                return;
            }

            var (ok, req, errStatus, errMsg) = await ReadJsonBodyAsync(
                ctx,
                BridgeJsonContext.Default.EmitSignalRequest,
                TerminalBridgeCore.MaxSignalBodyBytes);
            if (!ok || req is null)
            {
                await WriteErrorAsync(ctx, errStatus, errMsg ?? "Invalid JSON body");
                return;
            }

            var (status, payload, retryAfter) = core.TryEmitSignal(session, req);
            if (retryAfter.HasValue)
            {
                ctx.Response.Headers["Retry-After"] = retryAfter.Value.ToString();
            }

            if (payload is SignalAcceptedResponse accepted)
            {
                await WriteJsonAsync(ctx, status, accepted, BridgeJsonContext.Default.SignalAcceptedResponse);
            }
            else if (payload is ErrorResponse err)
            {
                await WriteJsonAsync(ctx, status, err, BridgeJsonContext.Default.ErrorResponse);
            }
        });

        // Host-only: SSE stream of all emitted terminal signals
        app.MapGet("/signals/stream", async ctx =>
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;

            var rawSince = ctx.Request.Headers["Last-Event-ID"].FirstOrDefault()
                ?? ctx.Request.Query["since"].FirstOrDefault();
            long? sinceSeq = long.TryParse(rawSince, out var parsed) ? parsed : null;

            PrepareSseResponse(ctx);
            await WriteSseTextAsync(ctx, ": connected\n\n", ctx.RequestAborted);
            var (subId, channel, replay) = core.SubscribeSignals(sinceSeq);
            try
            {
                foreach (var frame in replay)
                {
                    await WriteSseTextAsync(ctx, frame, ctx.RequestAborted);
                }

                await PumpSseChannelAsync(ctx, channel, ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // Expected on client disconnect
            }
            finally
            {
                core.UnsubscribeSignals(subId);
            }
        });

        // Host-only: push disconnect / latch / mute / cooldown gate hints to a session
        app.MapPut("/sessions/{sessionId}/signal-gates", async ctx =>
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            var sessionId = ctx.Request.RouteValues["sessionId"]?.ToString() ?? string.Empty;
            var (ok, req, errStatus, errMsg) = await ReadJsonBodyAsync(
                ctx,
                BridgeJsonContext.Default.UpdateSignalGatesRequest,
                16 * 1024);
            if (!ok || req is null)
            {
                await WriteErrorAsync(ctx, errStatus, errMsg ?? "Invalid JSON body");
                return;
            }

            try
            {
                core.UpdateSignalGates(sessionId, req);
                await WriteJsonAsync(ctx, 200, new OkResponse(true), BridgeJsonContext.Default.OkResponse);
            }
            catch (BridgeException ex)
            {
                await WriteErrorAsync(ctx, ex.StatusCode, ex.Message);
            }
        });

        // Host-only: Session groups
        app.MapGet("/session-groups", async ctx =>
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            await WriteJsonAsync(ctx, 200, core.ListSessionGroups().ToList(), BridgeJsonContext.Default.ListSessionGroupDto);
        });

        app.MapPost("/session-groups", async ctx =>
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            var (ok, req, errStatus, errMsg) = await ReadJsonBodyAsync(ctx, BridgeJsonContext.Default.CreateSessionGroupRequest);
            if (!ok || req is null)
            {
                await WriteErrorAsync(ctx, errStatus, errMsg ?? "Invalid JSON body");
                return;
            }

            try
            {
                var created = core.EnsureSessionGroup(req);
                await WriteJsonAsync(ctx, 201, created, BridgeJsonContext.Default.SessionGroupDto);
            }
            catch (BridgeException ex)
            {
                await WriteErrorAsync(ctx, ex.StatusCode, ex.Message);
            }
        });

        async Task HandleUpdateGroupAsync(HttpContext ctx)
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            var groupId = ctx.Request.RouteValues["groupId"]?.ToString() ?? string.Empty;
            var (ok, req, errStatus, errMsg) = await ReadJsonBodyAsync(ctx, BridgeJsonContext.Default.UpdateSessionGroupRequest);
            if (!ok || req is null)
            {
                await WriteErrorAsync(ctx, errStatus, errMsg ?? "Invalid JSON body");
                return;
            }

            try
            {
                var updated = core.UpdateSessionGroup(groupId, req);
                await WriteJsonAsync(ctx, 200, updated, BridgeJsonContext.Default.SessionGroupDto);
            }
            catch (BridgeException ex)
            {
                await WriteErrorAsync(ctx, ex.StatusCode, ex.Message);
            }
        }

        app.MapPatch("/session-groups/{groupId}", HandleUpdateGroupAsync);
        app.MapPut("/session-groups/{groupId}", HandleUpdateGroupAsync);

        app.MapDelete("/session-groups/{groupId}", async ctx =>
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            var groupId = ctx.Request.RouteValues["groupId"]?.ToString() ?? string.Empty;
            var killChildren = !string.Equals(ctx.Request.Query["killChildren"].FirstOrDefault(), "false", StringComparison.OrdinalIgnoreCase);
            try
            {
                core.DeleteSessionGroup(groupId, killChildren);
                await WriteJsonAsync(ctx, 200, new OkResponse(true), BridgeJsonContext.Default.OkResponse);
            }
            catch (BridgeException ex)
            {
                await WriteErrorAsync(ctx, ex.StatusCode, ex.Message);
            }
        });

        // Host-only: Sessions
        app.MapGet("/sessions", async ctx =>
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            var folder = ctx.Request.Query["folder"].FirstOrDefault();
            var umbrellaId = ctx.Request.Query["umbrellaId"].FirstOrDefault();
            var list = core.ListSessions(folder, umbrellaId).ToList();
            await WriteJsonAsync(ctx, 200, list, BridgeJsonContext.Default.ListSessionDto);
        });

        app.MapPost("/sessions", async ctx =>
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            var (ok, req, errStatus, errMsg) = await ReadJsonBodyAsync(ctx, BridgeJsonContext.Default.CreateSessionRequest);
            if (!ok || req is null)
            {
                await WriteErrorAsync(ctx, errStatus, errMsg ?? "Invalid JSON body");
                return;
            }

            try
            {
                var created = core.CreateSession(req);
                await WriteJsonAsync(ctx, 201, created, BridgeJsonContext.Default.SessionDto);
            }
            catch (BridgeException ex)
            {
                await WriteErrorAsync(ctx, ex.StatusCode, ex.Message);
            }
        });

        app.MapGet("/sessions/{sessionId}/history", async ctx =>
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            var sessionId = ctx.Request.RouteValues["sessionId"]?.ToString() ?? string.Empty;
            var session = core.GetSession(sessionId);
            if (session is null)
            {
                await WriteErrorAsync(ctx, 404, "Session not found");
                return;
            }
            await WriteJsonAsync(ctx, 200, session.ToHistoryDto(), BridgeJsonContext.Default.SessionHistoryDto);
        });

        app.MapGet("/sessions/{sessionId}/stream", async ctx =>
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            var sessionId = ctx.Request.RouteValues["sessionId"]?.ToString() ?? string.Empty;
            var session = core.GetSession(sessionId);
            if (session is null)
            {
                await WriteErrorAsync(ctx, 404, "Session not found");
                return;
            }

            PrepareSseResponse(ctx);
            var (subId, channel, initSse, exitSse) = session.SubscribeStream();
            try
            {
                await WriteSseTextAsync(ctx, initSse, ctx.RequestAborted);
                if (channel is null)
                {
                    if (exitSse is not null)
                    {
                        await WriteSseTextAsync(ctx, exitSse, ctx.RequestAborted);
                    }
                    return;
                }

                await PumpSseChannelAsync(ctx, channel, ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // Expected on client disconnect
            }
            finally
            {
                session.UnsubscribeStream(subId);
            }
        });

        app.MapPost("/sessions/{sessionId}/input", async ctx =>
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            var sessionId = ctx.Request.RouteValues["sessionId"]?.ToString() ?? string.Empty;
            var (ok, req, errStatus, errMsg) = await ReadJsonBodyAsync(ctx, BridgeJsonContext.Default.SessionInputRequest);
            if (!ok || req is null)
            {
                await WriteErrorAsync(ctx, errStatus, errMsg ?? "Invalid JSON body");
                return;
            }

            try
            {
                core.SendInput(sessionId, req);
                await WriteJsonAsync(ctx, 200, new OkResponse(true), BridgeJsonContext.Default.OkResponse);
            }
            catch (BridgeException ex)
            {
                await WriteErrorAsync(ctx, ex.StatusCode, ex.Message);
            }
        });

        app.MapPost("/sessions/{sessionId}/resize", async ctx =>
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            var sessionId = ctx.Request.RouteValues["sessionId"]?.ToString() ?? string.Empty;
            var (ok, req, errStatus, errMsg) = await ReadJsonBodyAsync(ctx, BridgeJsonContext.Default.SessionResizeRequest);
            if (!ok || req is null)
            {
                await WriteErrorAsync(ctx, errStatus, errMsg ?? "Invalid JSON body");
                return;
            }

            try
            {
                var (cols, rows) = core.ResizeSession(sessionId, req);
                await WriteJsonAsync(ctx, 200, new ResizeOkResponse(true, cols, rows), BridgeJsonContext.Default.ResizeOkResponse);
            }
            catch (BridgeException ex)
            {
                await WriteErrorAsync(ctx, ex.StatusCode, ex.Message);
            }
        });

        async Task HandleRenameAsync(HttpContext ctx)
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            var sessionId = ctx.Request.RouteValues["sessionId"]?.ToString() ?? string.Empty;
            var (ok, req, errStatus, errMsg) = await ReadJsonBodyAsync(ctx, BridgeJsonContext.Default.RenameSessionRequest);
            if (!ok || req is null)
            {
                await WriteErrorAsync(ctx, errStatus, errMsg ?? "Invalid JSON body");
                return;
            }

            try
            {
                var dto = core.RenameSession(sessionId, req);
                await WriteJsonAsync(ctx, 200, dto, BridgeJsonContext.Default.SessionDto);
            }
            catch (BridgeException ex)
            {
                await WriteErrorAsync(ctx, ex.StatusCode, ex.Message);
            }
        }

        app.MapPut("/sessions/{sessionId}", HandleRenameAsync);
        app.MapPatch("/sessions/{sessionId}", HandleRenameAsync);

        app.MapDelete("/sessions/{sessionId}", async ctx =>
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            var sessionId = ctx.Request.RouteValues["sessionId"]?.ToString() ?? string.Empty;
            try
            {
                core.DeleteSession(sessionId);
                await WriteJsonAsync(ctx, 200, new OkResponse(true), BridgeJsonContext.Default.OkResponse);
            }
            catch (BridgeException ex)
            {
                await WriteErrorAsync(ctx, ex.StatusCode, ex.Message);
            }
        });

        app.MapFallback(async ctx =>
        {
            if (!await RequireHostAuthAsync(ctx, core)) return;
            await WriteErrorAsync(ctx, 404, "Not found");
        });
    }

    private static async Task<bool> RequireHostAuthAsync(HttpContext ctx, TerminalBridgeCore core)
    {
        var token = ctx.Request.Headers["X-Luna-Bridge-Token"].FirstOrDefault();
        if (core.IsHostAuthorized(token)) return true;
        await WriteErrorAsync(ctx, 403, "Host bridge authorization required.");
        return false;
    }

    private static void PrepareSseResponse(HttpContext ctx)
    {
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
    }

    private static async Task PumpSseChannelAsync(
        HttpContext ctx,
        System.Threading.Channels.Channel<string> channel,
        CancellationToken ct)
    {
        var reader = channel.Reader;
        while (!ct.IsCancellationRequested)
        {
            using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            pingCts.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                if (!await reader.WaitToReadAsync(pingCts.Token))
                {
                    break;
                }
                while (reader.TryRead(out var payload))
                {
                    await WriteSseTextAsync(ctx, payload, ct);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await WriteSseTextAsync(ctx, ": ping\n\n", ct);
            }
        }
    }

    private static async Task WriteSseTextAsync(HttpContext ctx, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await ctx.Response.Body.WriteAsync(bytes, ct);
        await ctx.Response.Body.FlushAsync(ct);
    }

    private static async Task<(bool Ok, T? Value, int ErrorStatus, string? ErrorMessage)> ReadJsonBodyAsync<T>(
        HttpContext ctx,
        JsonTypeInfo<T> typeInfo,
        int maxBytes = 1024 * 1024) where T : class
    {
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        var total = 0;
        int read;
        while ((read = await ctx.Request.Body.ReadAsync(buf.AsMemory(0, buf.Length), ctx.RequestAborted)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                return (false, null, 413, $"Payload exceeds limit of {maxBytes} bytes");
            }
            ms.Write(buf, 0, read);
        }

        var raw = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length).Trim();
        if (raw.Length == 0)
        {
            raw = "{}";
        }

        try
        {
            var value = JsonSerializer.Deserialize(raw, typeInfo);
            return (true, value, 200, null);
        }
        catch (Exception ex)
        {
            return (false, null, 400, $"Invalid JSON body: {ex.Message}");
        }
    }

    private static Task WriteErrorAsync(HttpContext ctx, int statusCode, string message) =>
        WriteJsonAsync(ctx, statusCode, new ErrorResponse(message), BridgeJsonContext.Default.ErrorResponse);

    private static async Task WriteJsonAsync<T>(HttpContext ctx, int statusCode, T value, JsonTypeInfo<T> typeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json";
        ctx.Response.ContentLength = bytes.Length;
        await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
    }
}
