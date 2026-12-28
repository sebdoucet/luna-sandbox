using System.Collections.Concurrent;
using System.Net;
using Luna.NetCore.Bus;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Extensions;
using LunaSandboxApi.Models;
using LunaSandboxApi.Repositories;
using LunaSandboxApi.Signals;
using Microsoft.Extensions.Options;

namespace LunaSandboxApi.Services;

public interface ISandboxSignalRelayCoordinator
{
    void NotifySandboxStarted(string workspaceId, int terminalPort, string? adminToken);
    void NotifySandboxStopped(string workspaceId);
    void SetGlobalKillSwitch(bool enabled, string? reason = null);
    void SetWorkspaceKillSwitch(string workspaceId, bool enabled, string? reason = null);
    Task SyncSessionGatesAsync(string workspaceId, string sessionId, CancellationToken ct = default);
    Task PublishGateChangedAsync(string workspaceId, SessionSignalGateStateDto state, CancellationToken ct = default);
}

/// <summary>
/// Outbound SSE pull relay connecting <c>luna-sandbox/api</c> to each running sandbox container's
/// <c>/signals/stream</c>, feeding per-terminal bounded async queues (<see cref="TerminalSignalQueueHub"/>),
/// running pluggable authorization/filtering strategies + host spam controls, and publishing validated
/// envelopes strictly onto the browser-only <c>sandbox.signals</c> exchange with terminal/AI origin flags.
/// </summary>
public sealed class SandboxSignalRelayHostedService(
    IOptions<SandboxSignalOptions> options,
    ISandboxRevisionRepository revisions,
    ISandboxSessionGroupRepository sessionGroups,
    ISandboxRuntimeStateStore runtimeState,
    ITerminalBridgeRepository bridge,
    TerminalSignalQueueHub queueHub,
    SandboxSignalGatekeeper gatekeeper,
    ISignalSpamManager spamManager,
    ISandboxSignalStore signalStore,
    ILunaBusClient busClient,
    ILogger<SandboxSignalRelayHostedService> logger,
    IDockerClientRepository? docker = null) : BackgroundService, ISandboxSignalRelayCoordinator
{
    private sealed class WorkspaceRelayHandle
    {
        public required string WorkspaceId;
        public required int TerminalPort;
        public required CancellationTokenSource Cts;
        public long? LastSeq;
        public Task? LoopTask;
        public volatile bool PausedUntilRebuild;
    }

    private readonly ConcurrentDictionary<string, WorkspaceRelayHandle> _relays = new(StringComparer.OrdinalIgnoreCase);
    private CancellationToken _hostStoppingCt;

    public void NotifySandboxStarted(string workspaceId, int terminalPort, string? adminToken)
    {
        var wsKey = workspaceId.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(adminToken))
        {
            runtimeState.SetBridgeAdminToken(wsKey, adminToken);
        }
        StopWorkspaceRelay(wsKey);
        if (spamManager.IsWorkspaceEnabled(wsKey))
        {
            StartWorkspaceRelay(wsKey, terminalPort);
        }
    }

    public void NotifySandboxStopped(string workspaceId)
    {
        var wsKey = workspaceId.Trim().ToLowerInvariant();
        StopWorkspaceRelay(wsKey);
        queueHub.ClearWorkspace(wsKey);
    }

    public void SetGlobalKillSwitch(bool enabled, string? reason = null)
    {
        spamManager.SetGlobalEnabled(enabled, reason);
        if (!enabled)
        {
            foreach (var wsKey in _relays.Keys)
            {
                StopWorkspaceRelay(wsKey);
            }
            queueHub.ClearAll();
            logger.LogWarning("Global sandbox signal kill switch ENGAGED ({Reason})", reason ?? "manual");
        }
        else
        {
            logger.LogInformation("Global sandbox signal kill switch RELEASED");
            _ = ReconcileOnceAsync(_hostStoppingCt);
        }
    }

    public void SetWorkspaceKillSwitch(string workspaceId, bool enabled, string? reason = null)
    {
        var wsKey = workspaceId.Trim().ToLowerInvariant();
        spamManager.SetWorkspaceEnabled(wsKey, enabled, reason);
        if (!enabled)
        {
            StopWorkspaceRelay(wsKey);
            queueHub.ClearWorkspace(wsKey);
            logger.LogWarning("Workspace {WorkspaceId} signal kill switch ENGAGED ({Reason})", wsKey, reason ?? "manual");
        }
        else
        {
            logger.LogInformation("Workspace {WorkspaceId} signal kill switch RELEASED", wsKey);
            _ = ReconcileOnceAsync(_hostStoppingCt);
        }
    }

    public async Task SyncSessionGatesAsync(string workspaceId, string sessionId, CancellationToken ct = default)
    {
        var wsKey = workspaceId.Trim().ToLowerInvariant();
        var rev = await revisions.GetAsync(wsKey, ct);
        if (rev is null) return;

        var syncDto = spamManager.BuildBridgeGateSync(wsKey, sessionId);
        var adminToken = runtimeState.GetBridgeAdminToken(wsKey);
        try
        {
            await bridge.SyncSignalGatesAsync(rev.TerminalPort, sessionId, syncDto, adminToken, ct);
        }
        catch
        {
            // Best-effort advisory sync; host remains authoritative
        }
    }

    public async Task PublishGateChangedAsync(string workspaceId, SessionSignalGateStateDto state, CancellationToken ct = default)
    {
        var wsKey = workspaceId.Trim().ToLowerInvariant();
        var headers = new Dictionary<string, object?>
        {
            [LunaBusHeaders.Origin] = "terminal",
            [LunaBusHeaders.FrontendOnly] = true,
            [LunaBusHeaders.WorkspaceId] = wsKey,
            [LunaBusHeaders.SignalType] = "gate.changed"
        };

        await busClient.PublishAsync(
            LunaBusExchanges.SandboxSignals,
            $"{LunaBusExchanges.SandboxSignalPrefix}gate.changed",
            new
            {
                origin = "terminal",
                frontendOnly = true,
                workspaceId = wsKey,
                gate = state
            },
            headers: headers,
            targetId: null,
            ct: ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _hostStoppingCt = stoppingToken;
        var interval = TimeSpan.FromSeconds(Math.Clamp(options.Value.ReconcileIntervalSeconds, 3, 120));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Signal relay reconcile sweep encountered an error");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        foreach (var wsKey in _relays.Keys)
        {
            StopWorkspaceRelay(wsKey);
        }
        await queueHub.DisposeAsync();
    }

    private async Task ReconcileOnceAsync(CancellationToken ct)
    {
        if (!spamManager.IsGlobalEnabled) return;

        var tracked = await revisions.GetAllAsync(ct);
        var knownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rev in tracked)
        {
            var wsKey = rev.WorkspaceId.Trim().ToLowerInvariant();
            knownIds.Add(wsKey);

            if (!spamManager.IsWorkspaceEnabled(wsKey))
            {
                StopWorkspaceRelay(wsKey);
                continue;
            }

            if (_relays.TryGetValue(wsKey, out var existing))
            {
                if (existing.TerminalPort == rev.TerminalPort
                    && (existing.PausedUntilRebuild || existing.LoopTask is { IsCompleted: false }))
                {
                    continue;
                }
                StopWorkspaceRelay(wsKey);
            }

            StartWorkspaceRelay(wsKey, rev.TerminalPort);
        }

        foreach (var activeKey in _relays.Keys)
        {
            if (!knownIds.Contains(activeKey))
            {
                StopWorkspaceRelay(activeKey);
            }
        }
    }

    private void StartWorkspaceRelay(string wsKey, int terminalPort)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_hostStoppingCt);
        var handle = new WorkspaceRelayHandle
        {
            WorkspaceId = wsKey,
            TerminalPort = terminalPort,
            Cts = cts
        };

        if (!_relays.TryAdd(wsKey, handle))
        {
            cts.Dispose();
            return;
        }

        handle.LoopTask = Task.Run(() => RunWorkspaceStreamLoopAsync(handle), CancellationToken.None);
    }

    private void StopWorkspaceRelay(string wsKey)
    {
        if (_relays.TryRemove(wsKey, out var handle))
        {
            try { handle.Cts.Cancel(); } catch { /* ignore */ }
            handle.Cts.Dispose();
        }
    }

    private async Task RunWorkspaceStreamLoopAsync(WorkspaceRelayHandle handle)
    {
        var backoffMs = 1000;
        const int maxBackoffMs = 15_000;
        var ct = handle.Cts.Token;

        while (!ct.IsCancellationRequested && spamManager.IsWorkspaceEnabled(handle.WorkspaceId))
        {
            try
            {
                var adminToken = runtimeState.GetBridgeAdminToken(handle.WorkspaceId);
                if (string.IsNullOrWhiteSpace(adminToken) && docker is not null)
                {
                    adminToken = await TryRecoverBridgeAdminTokenAsync(handle.WorkspaceId, ct);
                }
                var statusCode = await bridge.StreamSignalsAsync(
                    handle.TerminalPort,
                    handle.LastSeq,
                    adminToken,
                    (frame, frameCt) =>
                    {
                        handle.LastSeq = frame.Seq;
                        backoffMs = 1000;
                        queueHub.TryEnqueue(
                            handle.WorkspaceId,
                            frame,
                            ProcessQueuedSignalAsync,
                            HandleHardDisconnectedAsync);
                        return ValueTask.CompletedTask;
                    },
                    ct);

                if (statusCode == HttpStatusCode.Forbidden && docker is not null)
                {
                    var recovered = await TryRecoverBridgeAdminTokenAsync(handle.WorkspaceId, ct);
                    if (!string.IsNullOrWhiteSpace(recovered) && !string.Equals(recovered, adminToken, StringComparison.Ordinal))
                    {
                        backoffMs = 500;
                        continue;
                    }
                }

                if (statusCode == HttpStatusCode.NotFound)
                {
                    handle.PausedUntilRebuild = true;
                    logger.LogInformation(
                        "Sandbox {WorkspaceId} terminal-bridge does not expose /signals/stream (pre-SANDBOX-004 image); pausing signal relay until rebuild.",
                        handle.WorkspaceId);
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // Container may be stopped or restarting; back off quietly
            }

            try
            {
                await Task.Delay(backoffMs, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            backoffMs = Math.Min(maxBackoffMs, backoffMs * 2);
        }
    }

    public async ValueTask ProcessQueuedSignalAsync(
        string workspaceId,
        BridgeSignalFrame frame,
        CancellationToken ct)
    {
        var wsKey = workspaceId.Trim().ToLowerInvariant();
        var rev = await revisions.GetAsync(wsKey, ct);
        var hostMeta = await sessionGroups.GetSessionMetadataAsync(wsKey, frame.SessionId, ct);

        var folder = hostMeta?.Folder ?? (string.Equals(frame.Folder, "workitem", StringComparison.OrdinalIgnoreCase) ? "workitem" : "classic");
        var umbrellaId = hostMeta?.UmbrellaId ?? frame.UmbrellaId;
        var sessionCtx = hostMeta?.Context ?? frame.Context?.FromDto();

        IEnumerable<string>? wsSubset = null;
        if (rev?.LastAppliedConfig?.ExtraEnv is not null
            && rev.LastAppliedConfig.ExtraEnv.TryGetValue("LUNA_ALLOWED_TERMINAL_SIGNALS", out var rawSubset)
            && !string.IsNullOrWhiteSpace(rawSubset))
        {
            wsSubset = rawSubset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        var allowed = SandboxSignalCatalog.IntersectAllowed(options.Value.AllowedTypes, wsSubset);
        var authCtx = new SignalAuthorizationContext
        {
            WorkspaceId = wsKey,
            SessionId = frame.SessionId,
            SessionName = frame.SessionName,
            Folder = folder,
            UmbrellaId = umbrellaId,
            SessionContext = sessionCtx,
            SignalType = frame.Type.Trim().ToLowerInvariant(),
            RawData = frame.Data,
            Policy = new EffectiveWorkspaceSignalPolicy(allowed, rev?.LastAppliedConfig?.LocalPath)
        };

        var authVerdict = await gatekeeper.AuthorizeAsync(authCtx, ct);
        if (!authVerdict.IsAllowed)
        {
            logger.LogWarning(
                "Denied terminal signal {Type} from {WorkspaceId}/{SessionId} via {Strategy} ({Code}): {Reason}",
                frame.Type, wsKey, frame.SessionId, authVerdict.StrategyName, authVerdict.Code, authVerdict.Reason);
            return;
        }

        var spamDecision = spamManager.EvaluateAndRecord(wsKey, frame.SessionId, authCtx.SignalType, authCtx.SanitizedData, DateTimeOffset.UtcNow);
        if (!spamDecision.IsAllowed)
        {
            logger.LogWarning(
                "Suppressed terminal signal {Type} from {WorkspaceId}/{SessionId}: {Reason}",
                authCtx.SignalType, wsKey, frame.SessionId, spamDecision.BlockReason);

            if (spamDecision.TripDisconnect)
            {
                queueHub.DisconnectSession(wsKey, frame.SessionId, "rate_limit_flood_disconnected");
                await HandleHardDisconnectedAsync(wsKey, frame.SessionId, "rate_limit_flood_disconnected");
            }
            return;
        }

        var isAiSession = IsAiCommand(frame.Command, frame.SessionName);
        var envelope = new SandboxSignalEnvelopeDto(
            SignalId: frame.SignalId,
            Seq: frame.Seq,
            Type: authCtx.SignalType,
            WorkspaceId: wsKey,
            SessionId: frame.SessionId,
            SessionName: frame.SessionName,
            Folder: folder,
            UmbrellaId: umbrellaId,
            Context: sessionCtx?.ToDto(),
            Data: authCtx.SanitizedData,
            LatchedUntilInteraction: spamDecision.ArmedLatch,
            EmittedAt: string.IsNullOrWhiteSpace(frame.EmittedAt) ? DateTime.UtcNow.ToString("O") : frame.EmittedAt,
            Origin: isAiSession ? "ai-terminal" : "terminal",
            AiSession: isAiSession,
            FrontendOnly: true);

        if (!signalStore.Append(envelope))
        {
            return; // Deduplicated seq
        }

        if (spamDecision.ArmedLatch)
        {
            await SyncSessionGatesAsync(wsKey, frame.SessionId, ct);
        }

        var headers = new Dictionary<string, object?>
        {
            [LunaBusHeaders.Origin] = envelope.Origin,
            [LunaBusHeaders.FrontendOnly] = true,
            [LunaBusHeaders.AiSession] = isAiSession,
            [LunaBusHeaders.WorkspaceId] = wsKey,
            [LunaBusHeaders.SignalType] = authCtx.SignalType
        };

        await busClient.PublishAsync(
            LunaBusExchanges.SandboxSignals,
            $"{LunaBusExchanges.SandboxSignalPrefix}{authCtx.SignalType}",
            envelope,
            headers: headers,
            targetId: null,
            ct: ct);
    }

    private async ValueTask HandleHardDisconnectedAsync(string workspaceId, string sessionId, string reason)
    {
        await SyncSessionGatesAsync(workspaceId, sessionId, CancellationToken.None);
        var state = spamManager.GetSessionState(workspaceId, sessionId, queueHub.GetQueueDepth(workspaceId, sessionId));
        await PublishGateChangedAsync(workspaceId, state, CancellationToken.None);
    }

    private async Task<string?> TryRecoverBridgeAdminTokenAsync(string workspaceId, CancellationToken ct)
    {
        if (docker is null) return null;
        try
        {
            var containerName = Pipelines.Operations.Shared.SandboxHelpers.GetContainerName(workspaceId);
            var inspect = await docker.RunAsync(
                ["inspect", "-f", "{{range .Config.Env}}{{println .}}{{end}}", containerName],
                null,
                ct);
            if (inspect.ExitCode != 0 || string.IsNullOrWhiteSpace(inspect.Output)) return null;

            const string prefix = "LUNA_BRIDGE_ADMIN_TOKEN=";
            foreach (var rawLine in inspect.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    var token = line[prefix.Length..].Trim();
                    if (!string.IsNullOrEmpty(token))
                    {
                        runtimeState.SetBridgeAdminToken(workspaceId, token);
                        return token;
                    }
                }
            }
        }
        catch
        {
            // Best effort
        }
        return null;
    }

    private static bool IsAiCommand(string? command, string? sessionName)
    {
        var cmd = (command ?? string.Empty).Trim().ToLowerInvariant();
        if (cmd.Contains("agy") || cmd.Contains("antigravity") || cmd.Contains("claude") || cmd.Contains("codex") || cmd.Contains("gemini"))
        {
            return true;
        }
        var name = (sessionName ?? string.Empty).Trim().ToLowerInvariant();
        return name.Contains("antigravity") || name.Contains("ai ");
    }
}
