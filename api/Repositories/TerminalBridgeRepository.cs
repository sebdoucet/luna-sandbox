using System.Net;
using System.Text;
using System.Text.Json;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;

namespace LunaSandboxApi.Repositories;

public sealed class TerminalBridgeRepository(IHttpClientFactory httpClientFactory) : ITerminalBridgeRepository
{
    public const string ClientName = "terminal-bridge";
    public const string BridgeAdminHeader = "X-Luna-Bridge-Token";

    private static readonly JsonSerializerOptions CamelJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public async Task<BridgeHttpResponse> SendJsonAsync(
        int terminalPort,
        HttpMethod method,
        string pathAndQuery,
        string? jsonBody = null,
        CancellationToken ct = default,
        string? adminToken = null)
    {
        using var client = CreateClient(terminalPort);
        using var req = new HttpRequestMessage(method, pathAndQuery);
        ApplyAdminToken(req, adminToken);
        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        using var res = await client.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        return new BridgeHttpResponse(res.StatusCode, body);
    }

    public async Task ProxyEventStreamAsync(
        int terminalPort,
        string pathAndQuery,
        HttpResponse targetResponse,
        CancellationToken ct = default,
        string? adminToken = null)
    {
        await ProxyEventStreamWithStatusAsync(terminalPort, pathAndQuery, targetResponse, ct, adminToken, null);
    }

    public async Task<HttpStatusCode> ProxyEventStreamWithStatusAsync(
        int terminalPort,
        string pathAndQuery,
        HttpResponse targetResponse,
        CancellationToken ct = default,
        string? adminToken = null,
        Func<CancellationToken, Task<string?>>? recoverAdminTokenAsync = null)
    {
        using var client = CreateClient(terminalPort);
        var upstreamRes = await SendStreamRequestAsync(client, pathAndQuery, adminToken, ct);
        try
        {
            if (upstreamRes.StatusCode == HttpStatusCode.Forbidden && recoverAdminTokenAsync is not null)
            {
                var recovered = await recoverAdminTokenAsync(ct);
                if (!string.IsNullOrWhiteSpace(recovered) && !string.Equals(recovered, adminToken, StringComparison.Ordinal))
                {
                    upstreamRes.Dispose();
                    upstreamRes = await SendStreamRequestAsync(client, pathAndQuery, recovered, ct);
                }
            }

            if (!upstreamRes.IsSuccessStatusCode)
            {
                var errBody = await upstreamRes.Content.ReadAsStringAsync(ct);
                targetResponse.StatusCode = (int)upstreamRes.StatusCode;
                targetResponse.ContentType = upstreamRes.Content.Headers.ContentType?.ToString() ?? "application/json";
                if (!string.IsNullOrEmpty(errBody))
                {
                    await targetResponse.WriteAsync(errBody, ct);
                }
                return upstreamRes.StatusCode;
            }

            targetResponse.StatusCode = (int)upstreamRes.StatusCode;
            targetResponse.ContentType = "text/event-stream";
            targetResponse.Headers.CacheControl = "no-cache";
            targetResponse.Headers["X-Accel-Buffering"] = "no";

            await using var stream = await upstreamRes.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                await targetResponse.Body.WriteAsync(buffer.AsMemory(0, read), ct);
                await targetResponse.Body.FlushAsync(ct);
            }

            return upstreamRes.StatusCode;
        }
        finally
        {
            upstreamRes.Dispose();
        }
    }

    private static async Task<HttpResponseMessage> SendStreamRequestAsync(
        HttpClient client,
        string pathAndQuery,
        string? adminToken,
        CancellationToken ct)
    {
        using var upstreamReq = new HttpRequestMessage(HttpMethod.Get, pathAndQuery);
        ApplyAdminToken(upstreamReq, adminToken);
        return await client.SendAsync(upstreamReq, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    public async Task<HttpStatusCode> StreamSignalsAsync(
        int terminalPort,
        long? lastEventId,
        string? adminToken,
        Func<BridgeSignalFrame, CancellationToken, ValueTask> onFrame,
        CancellationToken ct = default)
    {
        using var client = CreateClient(terminalPort);
        var path = lastEventId.HasValue ? $"/signals/stream?since={lastEventId.Value}" : "/signals/stream";
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        ApplyAdminToken(req, adminToken);
        if (lastEventId.HasValue)
        {
            req.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId.Value.ToString());
        }

        using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode)
        {
            return res.StatusCode;
        }

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var dataBuilder = new StringBuilder();
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) break;

            if (line.Length == 0)
            {
                if (dataBuilder.Length > 0)
                {
                    var rawJson = dataBuilder.ToString().Trim();
                    dataBuilder.Clear();
                    if (!string.IsNullOrEmpty(rawJson))
                    {
                        BridgeSignalFrame? frame = null;
                        try
                        {
                            frame = JsonSerializer.Deserialize<BridgeSignalFrame>(rawJson, CamelJson);
                        }
                        catch
                        {
                            // Ignore malformed frames
                        }

                        if (frame is not null && !string.IsNullOrWhiteSpace(frame.SessionId))
                        {
                            await onFrame(frame, ct);
                        }
                    }
                }
                continue;
            }

            if (line.StartsWith(':')) continue;
            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                if (dataBuilder.Length > 0) dataBuilder.Append('\n');
                dataBuilder.Append(line.AsSpan(5).TrimStart());
            }
        }

        return res.StatusCode;
    }

    public async Task SyncSignalGatesAsync(
        int terminalPort,
        string sessionId,
        BridgeSignalGatesSyncDto gates,
        string? adminToken,
        CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(gates, CamelJson);
        await SendJsonAsync(
            terminalPort,
            HttpMethod.Put,
            $"/sessions/{Uri.EscapeDataString(sessionId)}/signal-gates",
            json,
            ct,
            adminToken);
    }

    private static void ApplyAdminToken(HttpRequestMessage req, string? adminToken)
    {
        if (!string.IsNullOrWhiteSpace(adminToken))
        {
            req.Headers.TryAddWithoutValidation(BridgeAdminHeader, adminToken);
        }
    }

    private HttpClient CreateClient(int terminalPort)
    {
        var client = httpClientFactory.CreateClient(ClientName);
        client.BaseAddress = new Uri($"http://127.0.0.1:{terminalPort}/");
        return client;
    }
}
