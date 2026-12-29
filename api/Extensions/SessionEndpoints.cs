using Luna.NetCore.Results;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Services;
using LunaSandboxApi.Signals;

namespace LunaSandboxApi.Extensions;

public static class SessionEndpoints
{
    public static RouteGroupBuilder MapSandboxSessionEndpoints(this RouteGroupBuilder wsGroup)
    {
        wsGroup.MapGet("/signals", (string workspaceId, string? sessionId, int? limit, ISandboxSignalStore store) =>
            TypedResults.Ok(store.ListRecent(workspaceId, sessionId, limit ?? 50)));

        wsGroup.MapGet("/signals/state", (string workspaceId, ISignalSpamManager spam, TerminalSignalQueueHub queues) =>
            TypedResults.Ok(spam.GetWorkspaceState(workspaceId, sid => queues.GetQueueDepth(workspaceId, sid))));

        wsGroup.MapPut("/signals/kill-switch", (string workspaceId, SignalKillSwitchRequestDto req, ISandboxSignalRelayCoordinator relay, ISignalSpamManager spam) =>
        {
            relay.SetWorkspaceKillSwitch(workspaceId, req.Enabled, req.Reason);
            return TypedResults.Ok(new SignalKillSwitchStatusDto(
                Enabled: spam.IsWorkspaceEnabled(workspaceId),
                WorkspaceId: workspaceId.Trim().ToLowerInvariant(),
                Reason: req.Reason));
        });

        wsGroup.MapPost("/sessions/{sessionId}/signals/ack", async (
            string workspaceId,
            string sessionId,
            AcknowledgeSignalsRequestDto? req,
            ISignalSpamManager spam,
            TerminalSignalQueueHub queues,
            ISandboxSignalRelayCoordinator relay,
            CancellationToken ct) =>
        {
            var updated = spam.Acknowledge(workspaceId, sessionId, req?.Type);
            await relay.SyncSessionGatesAsync(workspaceId, sessionId, ct);
            var withDepth = updated with { QueueDepth = queues.GetQueueDepth(workspaceId, sessionId) };
            await relay.PublishGateChangedAsync(workspaceId, withDepth, ct);
            return TypedResults.Ok(withDepth);
        });

        wsGroup.MapPost("/sessions/{sessionId}/signals/reconnect", async (
            string workspaceId,
            string sessionId,
            ISignalSpamManager spam,
            TerminalSignalQueueHub queues,
            ISandboxSignalRelayCoordinator relay,
            CancellationToken ct) =>
        {
            queues.RemoveSession(workspaceId, sessionId);
            var updated = spam.ReconnectSession(workspaceId, sessionId);
            await relay.SyncSessionGatesAsync(workspaceId, sessionId, ct);
            await relay.PublishGateChangedAsync(workspaceId, updated, ct);
            return TypedResults.Ok(updated);
        });

        wsGroup.MapPut("/sessions/{sessionId}/signals/policy", async (
            string workspaceId,
            string sessionId,
            UpdateSessionSignalPolicyRequestDto req,
            ISignalSpamManager spam,
            TerminalSignalQueueHub queues,
            ISandboxSignalRelayCoordinator relay,
            CancellationToken ct) =>
        {
            if (req.Disconnected == true)
            {
                queues.RemoveSession(workspaceId, sessionId);
            }
            var updated = spam.UpdateSessionPolicy(workspaceId, sessionId, req);
            await relay.SyncSessionGatesAsync(workspaceId, sessionId, ct);
            var withDepth = updated with { QueueDepth = queues.GetQueueDepth(workspaceId, sessionId) };
            await relay.PublishGateChangedAsync(workspaceId, withDepth, ct);
            return TypedResults.Ok(withDepth);
        });

        wsGroup.MapGet("/session-groups", async (string workspaceId, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.ListSessionGroupsAsync(workspaceId, ct)).ToRawJsonResult());

        wsGroup.MapPost("/session-groups", async (string workspaceId, CreateSessionGroupRequestDto req, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.CreateSessionGroupAsync(workspaceId, req, ct)).ToRawJsonResult());

        wsGroup.MapPatch("/session-groups/{umbrellaId}", async (string workspaceId, string umbrellaId, UpdateSessionGroupRequestDto req, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.UpdateSessionGroupAsync(workspaceId, umbrellaId, req, ct)).ToRawJsonResult());

        wsGroup.MapPut("/session-groups/{umbrellaId}", async (string workspaceId, string umbrellaId, UpdateSessionGroupRequestDto req, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.UpdateSessionGroupAsync(workspaceId, umbrellaId, req, ct)).ToRawJsonResult());

        wsGroup.MapDelete("/session-groups/{umbrellaId}", async (string workspaceId, string umbrellaId, bool? killChildren, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.DeleteSessionGroupAsync(workspaceId, umbrellaId, killChildren, ct)).ToRawJsonResult());

        wsGroup.MapGet("/sessions", async (string workspaceId, string? folder, string? umbrellaId, string? worktreeId, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.ListSessionsAsync(workspaceId, folder, umbrellaId, worktreeId, ct)).ToRawJsonResult());

        wsGroup.MapPost("/sessions", async (string workspaceId, CreateTerminalSessionRequestDto req, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.CreateSessionAsync(workspaceId, req, ct)).ToRawJsonResult());

        wsGroup.MapPost("/sessions/{sessionId}/restart", async (string workspaceId, string sessionId, RestartTerminalSessionRequestDto? req, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.RestartSessionAsync(workspaceId, sessionId, req, ct)).ToRawJsonResult());

        wsGroup.MapPost("/sessions/{sessionId}/input", async (string workspaceId, string sessionId, TerminalInputRequestDto req, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.SendInputAsync(workspaceId, sessionId, req, ct)).ToRawJsonResult());

        wsGroup.MapPost("/sessions/{sessionId}/resize", async (string workspaceId, string sessionId, TerminalResizeRequestDto req, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.ResizeSessionAsync(workspaceId, sessionId, req, ct)).ToRawJsonResult());

        wsGroup.MapPut("/sessions/{sessionId}", async (string workspaceId, string sessionId, RenameTerminalSessionRequestDto req, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.RenameSessionPutAsync(workspaceId, sessionId, req, ct)).ToRawJsonResult());

        wsGroup.MapPatch("/sessions/{sessionId}", async (string workspaceId, string sessionId, RenameTerminalSessionRequestDto req, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.RenameSessionPatchAsync(workspaceId, sessionId, req, ct)).ToRawJsonResult());

        wsGroup.MapPut("/sessions/{sessionId}/metadata", async (string workspaceId, string sessionId, UpdateSessionMetadataRequestDto req, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.UpsertSessionMetadataAsync(workspaceId, sessionId, req, ct)).ToHttpResult());

        wsGroup.MapDelete("/sessions/{sessionId}", async (string workspaceId, string sessionId, TerminalBridgeService bridge, CancellationToken ct) =>
            (await bridge.DeleteSessionAsync(workspaceId, sessionId, ct)).ToRawJsonResult());

        wsGroup.MapGet("/sessions/{sessionId}/stream", (string workspaceId, string sessionId, TerminalBridgeService bridge, HttpContext http, CancellationToken ct) =>
            bridge.ProxySessionStreamAsync(workspaceId, sessionId, http, ct));

        return wsGroup;
    }
}
