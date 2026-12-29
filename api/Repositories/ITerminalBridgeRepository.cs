using System.Net;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;

namespace LunaSandboxApi.Repositories;

public interface ITerminalBridgeRepository
{
    Task<BridgeHttpResponse> SendJsonAsync(
        int terminalPort,
        HttpMethod method,
        string pathAndQuery,
        string? jsonBody = null,
        CancellationToken ct = default,
        string? adminToken = null);

    Task ProxyEventStreamAsync(
        int terminalPort,
        string pathAndQuery,
        HttpResponse targetResponse,
        CancellationToken ct = default,
        string? adminToken = null);

    Task<HttpStatusCode> ProxyEventStreamWithStatusAsync(
        int terminalPort,
        string pathAndQuery,
        HttpResponse targetResponse,
        CancellationToken ct = default,
        string? adminToken = null,
        Func<CancellationToken, Task<string?>>? recoverAdminTokenAsync = null);

    Task<HttpStatusCode> StreamSignalsAsync(
        int terminalPort,
        long? lastEventId,
        string? adminToken,
        Func<BridgeSignalFrame, CancellationToken, ValueTask> onFrame,
        CancellationToken ct = default);

    Task SyncSignalGatesAsync(
        int terminalPort,
        string sessionId,
        BridgeSignalGatesSyncDto gates,
        string? adminToken,
        CancellationToken ct = default);
}
