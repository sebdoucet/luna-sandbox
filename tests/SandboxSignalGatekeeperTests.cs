using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Luna.NetCore.Bus;
using Luna.NetCore.Sqlite;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;
using LunaSandboxApi.Repositories;
using LunaSandboxApi.Services;
using LunaSandboxApi.Signals;
using LunaSandboxApi.Signals.Strategies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LunaSandboxApi.Tests;

public sealed class SandboxSignalGatekeeperTests
{
    private static SandboxSignalGatekeeper CreateGatekeeper(SandboxSignalOptions? opts = null)
    {
        var wrapped = Options.Create(opts ?? new SandboxSignalOptions());
        return new SandboxSignalGatekeeper(
        [
            new SignalTypeWhitelistStrategy(),
            new SignalContextAuthorizationStrategy(),
            new SignalSchemaValidationStrategy(wrapped),
            new SignalDataFilterStrategy(wrapped)
        ]);
    }

    private static SignalAuthorizationContext MakeAuthContext(
        string type,
        object payload,
        string folder = "classic",
        SessionContextMetadata? sessionContext = null,
        IReadOnlySet<string>? allowedTypes = null,
        string? workspaceRoot = null)
    {
        var raw = JsonSerializer.SerializeToElement(payload, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        return new SignalAuthorizationContext
        {
            WorkspaceId = "ws-1",
            SessionId = "s-1",
            SessionName = "Antigravity · s-1",
            Folder = folder,
            SessionContext = sessionContext,
            SignalType = type,
            RawData = raw,
            Policy = new EffectiveWorkspaceSignalPolicy(
                allowedTypes ?? SandboxSignalCatalog.KnownTypes,
                workspaceRoot)
        };
    }

    [Fact]
    public async Task AuthorizationPipeline_EnforcesWhitelistContextStrictSchemaAndDataFilters()
    {
        var gatekeeper = CreateGatekeeper();

        // 1. Unknown type blocked
        var unknown = await gatekeeper.AuthorizeAsync(MakeAuthContext("workspace.config.updated", new { workspaceId = "ws-1" }));
        Assert.False(unknown.IsAllowed);
        Assert.Equal("unknown_signal_type", unknown.Code);

        // 2. stage.ready blocked on classic session, allowed on workitem session with stageId
        var stageClassic = await gatekeeper.AuthorizeAsync(MakeAuthContext("stage.ready", new { summary = "done" }, folder: "classic"));
        Assert.False(stageClassic.IsAllowed);
        Assert.Equal("invalid_session_context", stageClassic.Code);

        var stageWi = await gatekeeper.AuthorizeAsync(MakeAuthContext(
            "stage.ready",
            new { summary = "Spec ready", files = new[] { "specs/foo.md" } },
            folder: "workitem",
            sessionContext: new SessionContextMetadata("wi-1", "WI", "step-1", "Step 1", "stage-1", "Draft")));
        Assert.True(stageWi.IsAllowed);

        // 3. Unknown extra JSON property rejected
        var extraProp = await gatekeeper.AuthorizeAsync(MakeAuthContext("notify", new { level = "info", message = "hi", smuggled = 123 }));
        Assert.False(extraProp.IsAllowed);
        Assert.Equal("invalid_notify_schema", extraProp.Code);

        // 4. Sensitive file glob & traversal blocked
        var traversal = await gatekeeper.AuthorizeAsync(MakeAuthContext("file.highlight", new { path = "../etc/passwd" }));
        Assert.False(traversal.IsAllowed);
        Assert.Equal("denied_path", traversal.Code);

        var envFile = await gatekeeper.AuthorizeAsync(MakeAuthContext("file.highlight", new { path = "config/.env.production" }));
        Assert.False(envFile.IsAllowed);
        Assert.Equal("denied_path", envFile.Code);

        // 5. Secret pattern & javascript: scheme blocked
        var secretLeak = await gatekeeper.AuthorizeAsync(MakeAuthContext("notify", new { level = "info", message = "Token ghp_abcdefghijklmnopqrstuvwxyz123456" }));
        Assert.False(secretLeak.IsAllowed);
        Assert.Equal("denied_content", secretLeak.Code);

        var jsUrl = await gatekeeper.AuthorizeAsync(MakeAuthContext("notify", new { level = "info", message = "Click javascript:alert(1)" }));
        Assert.False(jsUrl.IsAllowed);
        Assert.Equal("denied_content", jsUrl.Code);

        // 6. ANSI and HTML stripped cleanly
        var dirtyCtx = MakeAuthContext("notify", new { level = "success", message = "\x1b[31m<b>Tests passed</b>\x1b[0m" });
        var cleanRes = await gatekeeper.AuthorizeAsync(dirtyCtx);
        Assert.True(cleanRes.IsAllowed);
        Assert.Equal("Tests passed", dirtyCtx.SanitizedData["message"]!.GetValue<string>());
    }

    [Fact]
    public void SpamManager_EnforcesLatchAntiBypassAutoLatchAndKillSwitch()
    {
        var opts = Options.Create(new SandboxSignalOptions());
        var spam = new SandboxSignalSpamManager(opts);
        var now = DateTimeOffset.UtcNow;

        // 1. First attention allowed and arms latch
        var d1 = spam.EvaluateAndRecord("ws-1", "s-1", "attention", new JsonObject { ["reason"] = "input_required", ["message"] = "Pick A or B" }, now);
        Assert.True(d1.IsAllowed);
        Assert.True(d1.ArmedLatch);

        // 2. Second attention blocked until user interaction
        var d2 = spam.EvaluateAndRecord("ws-1", "s-1", "attention", new JsonObject { ["reason"] = "input_required", ["message"] = "Pick A or B 2" }, now.AddSeconds(1));
        Assert.False(d2.IsAllowed);
        Assert.Equal("latched_until_user_interaction", d2.BlockReason);

        // 3. Explicit clear passes through WITHOUT unlocking latch
        var dClear = spam.EvaluateAndRecord("ws-1", "s-1", "attention", new JsonObject { ["clear"] = true }, now.AddSeconds(2));
        Assert.True(dClear.IsAllowed);
        var d3 = spam.EvaluateAndRecord("ws-1", "s-1", "attention", new JsonObject { ["reason"] = "blocked", ["message"] = "Re-trigger after clear" }, now.AddSeconds(3));
        Assert.False(d3.IsAllowed);
        Assert.Equal("latched_until_user_interaction", d3.BlockReason);

        // 4. Genuine user input unlocks latch
        Assert.True(spam.NotifyUserInput("ws-1", "s-1"));
        var d4 = spam.EvaluateAndRecord("ws-1", "s-1", "attention", new JsonObject { ["reason"] = "blocked", ["message"] = "Allowed after user reply" }, now.AddSeconds(4));
        Assert.True(d4.IsAllowed);

        // 5. Auto-latch on notify after 3 unique counter messages
        var n1 = spam.EvaluateAndRecord("ws-1", "s-2", "notify", new JsonObject { ["level"] = "info", ["message"] = "c1" }, now);
        var n2 = spam.EvaluateAndRecord("ws-1", "s-2", "notify", new JsonObject { ["level"] = "info", ["message"] = "c2" }, now.AddSeconds(3));
        var n3 = spam.EvaluateAndRecord("ws-1", "s-2", "notify", new JsonObject { ["level"] = "info", ["message"] = "c3" }, now.AddSeconds(6));
        var n4 = spam.EvaluateAndRecord("ws-1", "s-2", "notify", new JsonObject { ["level"] = "info", ["message"] = "c4" }, now.AddSeconds(9));
        Assert.True(n1.IsAllowed && n2.IsAllowed && n3.IsAllowed);
        Assert.True(n3.ArmedLatch);
        Assert.False(n4.IsAllowed);
        Assert.Equal("latched_until_user_interaction", n4.BlockReason);

        // 6. Workspace kill switch blocks everything immediately
        spam.SetWorkspaceEnabled("ws-1", false, "emergency");
        var afterKill = spam.EvaluateAndRecord("ws-1", "s-3", "notify", new JsonObject { ["level"] = "info", ["message"] = "blocked" }, now.AddSeconds(10));
        Assert.False(afterKill.IsAllowed);
        Assert.Equal("workspace_kill_switch", afterKill.BlockReason);
    }

    [Fact]
    public async Task QueueHub_HardDisconnectsFloodingTerminalOnThresholdWhileSiblingContinues()
    {
        var opts = Options.Create(new SandboxSignalOptions
        {
            Queue = new SignalQueueOptions
            {
                PerSessionCapacity = 8,
                DisconnectQueueThreshold = 4,
                MaxDropsBeforeDisconnect = 3
            }
        });
        var spam = new SandboxSignalSpamManager(opts);
        await using var hub = new TerminalSignalQueueHub(opts, spam, NullLogger<TerminalSignalQueueHub>.Instance);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnectedSessions = new ConcurrentBag<(string Ws, string Sid, string Reason)>();
        var siblingDelivered = new ConcurrentBag<long>();

        BridgeSignalFrame MakeFrame(string sid, long seq) => new(
            SignalId: $"sig-{seq}",
            Seq: seq,
            Type: "notify",
            SessionId: sid,
            SessionName: sid,
            Command: "agy",
            Folder: "classic",
            UmbrellaId: null,
            Context: null,
            Data: JsonSerializer.SerializeToElement(new { level = "info", message = $"counter-{seq}" }),
            EmittedAt: DateTime.UtcNow.ToString("O"));

        // Flood sess-flood while consumer is paused -> crosses DisconnectQueueThreshold (4)
        for (var i = 1; i <= 10; i++)
        {
            hub.TryEnqueue(
                "ws-1",
                MakeFrame("sess-flood", i),
                async (_, _, ct) => { await gate.Task.WaitAsync(ct); },
                (ws, sid, reason) => { disconnectedSessions.Add((ws, sid, reason)); return ValueTask.CompletedTask; });
        }

        Assert.True(spam.IsSessionDisconnected("ws-1", "sess-flood"));

        // Sibling session sess-ok continues delivering immediately without blocking
        var siblingTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enqueued = hub.TryEnqueue(
            "ws-1",
            MakeFrame("sess-ok", 100),
            (_, f, _) => { siblingDelivered.Add(f.Seq); siblingTcs.TrySetResult(); return ValueTask.CompletedTask; },
            (_, _, _) => ValueTask.CompletedTask);
        Assert.True(enqueued);

        await siblingTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains(100L, siblingDelivered);

        // NotifyUserInput does NOT reconnect hard-disconnected session; ReconnectSession does
        spam.NotifyUserInput("ws-1", "sess-flood");
        Assert.True(spam.IsSessionDisconnected("ws-1", "sess-flood"));
        spam.ReconnectSession("ws-1", "sess-flood");
        Assert.False(spam.IsSessionDisconnected("ws-1", "sess-flood"));

        gate.TrySetResult();
    }

    [Fact]
    public async Task Relay_PublishesStrictlyToSandboxSignalsExchangeWithOriginAndFrontendOnlyFlags()
    {
        var opts = Options.Create(new SandboxSignalOptions());
        var fakeBus = new RecordingBusClient();
        var store = new InMemorySandboxSignalStore(opts);
        var spam = new SandboxSignalSpamManager(opts);
        await using var queueHub = new TerminalSignalQueueHub(opts, spam, NullLogger<TerminalSignalQueueHub>.Instance);
        var gatekeeper = CreateGatekeeper(opts.Value);

        var relay = new SandboxSignalRelayHostedService(
            opts,
            new StubRevisionRepo(),
            new StubSessionGroupRepo(),
            new InMemorySandboxRuntimeStateStore(),
            new StubBridgeRepo(),
            queueHub,
            gatekeeper,
            spam,
            store,
            fakeBus,
            NullLogger<SandboxSignalRelayHostedService>.Instance);

        var frame = new BridgeSignalFrame(
            SignalId: "sig-1",
            Seq: 1,
            Type: "attention",
            SessionId: "s-ai",
            SessionName: "Antigravity · s-ai",
            Command: "agy --dangerously-skip-permissions",
            Folder: "classic",
            UmbrellaId: null,
            Context: null,
            Data: JsonSerializer.SerializeToElement(new { reason = "input_required", message = "Approve?" }),
            EmittedAt: DateTime.UtcNow.ToString("O"));

        await relay.ProcessQueuedSignalAsync("ws-1", frame, CancellationToken.None);

        var published = Assert.Single(fakeBus.Published);
        Assert.Equal(LunaBusExchanges.SandboxSignals, published.Exchange);
        Assert.Equal("sandbox.signal.attention", published.RoutingKey);
        Assert.Null(published.TargetId);
        Assert.Equal("ai-terminal", published.Headers![LunaBusHeaders.Origin]);
        Assert.Equal(true, published.Headers[LunaBusHeaders.FrontendOnly]);
        Assert.Equal(true, published.Headers[LunaBusHeaders.AiSession]);

        var envelope = Assert.IsType<SandboxSignalEnvelopeDto>(published.Payload);
        Assert.Equal("ai-terminal", envelope.Origin);
        Assert.True(envelope.AiSession);
        Assert.True(envelope.FrontendOnly);
        Assert.True(envelope.LatchedUntilInteraction);
    }

    [Fact]
    public async Task WorkitemPropose_ValidatesDagPathsAndEnforcesAckOnlyLatch()
    {
        var gatekeeper = CreateGatekeeper();

        // 1. Valid DAG proposal passes (omitted autoMode defaults to true; explicit false is preserved)
        var validCtx = MakeAuthContext("workitem.propose", new
        {
            title = "Terminal Signals",
            description = "Multi-step workitem",
            defaultWorkflow = "ExistingSpec",
            steps = new object[]
            {
                new { key = "s1", title = "Step 1", specPath = "specs/aster-js-bus/002-exchange-safety-and-flow-control.md" },
                new { key = "s2", title = "Step 2", specPath = "specs/luna-sandbox/006-terminal-signals-ui.md", dependsOn = new[] { "s1" }, autoMode = false }
            }
        });
        var ok = await gatekeeper.AuthorizeAsync(validCtx);
        Assert.True(ok.IsAllowed);
        var sanitizedSteps = validCtx.SanitizedData!["steps"]!.AsArray();
        Assert.True(sanitizedSteps[0]!["autoMode"]!.GetValue<bool>());
        Assert.False(sanitizedSteps[1]!["autoMode"]!.GetValue<bool>());

        // 2. Cyclic dependsOn rejected
        var cycleCtx = MakeAuthContext("workitem.propose", new
        {
            title = "Cyclic",
            steps = new object[]
            {
                new { key = "a", title = "A", specPath = "specs/a.md", dependsOn = new[] { "b" } },
                new { key = "b", title = "B", specPath = "specs/b.md", dependsOn = new[] { "a" } }
            }
        });
        var cycleRes = await gatekeeper.AuthorizeAsync(cycleCtx);
        Assert.False(cycleRes.IsAllowed);
        Assert.Equal("cyclic_step_dependencies", cycleRes.Code);

        // 3. Path traversal in step.specPath rejected
        var traversalCtx = MakeAuthContext("workitem.propose", new
        {
            title = "Bad Path",
            steps = new object[]
            {
                new { key = "a", title = "A", specPath = "../../etc/passwd" }
            }
        });
        var traversalRes = await gatekeeper.AuthorizeAsync(traversalCtx);
        Assert.False(traversalRes.IsAllowed);
        Assert.Equal("denied_path", traversalRes.Code);

        // 4. AckOnlyLatch: terminal typing (NotifyUserInput) does NOT unlock workitem.propose; explicit Acknowledge DOES
        var opts = Options.Create(new SandboxSignalOptions());
        var spam = new SandboxSignalSpamManager(opts);
        var now = DateTimeOffset.UtcNow;

        var first = spam.EvaluateAndRecord("ws-1", "s-1", "workitem.propose", validCtx.SanitizedData, now);
        Assert.True(first.IsAllowed);
        Assert.True(first.ArmedLatch);

        // Typing in terminal must NOT unlock AckOnlyLatch
        spam.NotifyUserInput("ws-1", "s-1");
        var blockedAfterTyping = spam.EvaluateAndRecord("ws-1", "s-1", "workitem.propose", validCtx.SanitizedData, now.AddSeconds(2));
        Assert.False(blockedAfterTyping.IsAllowed);
        Assert.Equal("latched_until_user_interaction", blockedAfterTyping.BlockReason);

        // Explicit modal Acknowledge unlocks it
        spam.Acknowledge("ws-1", "s-1", "workitem.propose");
        var allowedAfterAck = spam.EvaluateAndRecord("ws-1", "s-1", "workitem.propose", validCtx.SanitizedData, now.AddSeconds(5));
        Assert.True(allowedAfterAck.IsAllowed);
    }

    [Fact]
    public async Task SqliteStores_PersistRuntimeTokensSessionsSignalsAndPoliciesAcrossRestarts()
    {
        var dbPath = Path.Combine(AppContext.BaseDirectory, $"sandbox-test-{Guid.NewGuid():N}.db");
        try
        {
            var connFactory = new SqliteConnectionFactory(Options.Create(new LunaSqliteOptions { DatabasePath = dbPath }));
            var migrations = new ISqliteMigration[]
            {
                new SandboxSchemaMigration(),
                new PersistentSandboxStateMigration(),
                new SandboxWorktreesMigration()
            };
            var runner = new SqliteMigrationRunner(connFactory, migrations, [], NullLogger<SqliteMigrationRunner>.Instance);
            var db = new SqliteDatabase(connFactory, runner);
            await db.EnsureReadyAsync();

            var revRepo = new SqliteSandboxRevisionRepository(db);
            await revRepo.SaveAsync(new SandboxRevisionRecord(
                WorkspaceId: "ws-persist",
                WorkspaceName: "Persist WS",
                AppliedConfigVersion: 1,
                AiFacet: "antigravity",
                TerminalPort: 7681,
                ContainerName: "luna-sandbox-ws-persist",
                ImageTag: "luna-sandbox-antigravity:ws-persist",
                LastBuiltAtUtc: DateTime.UtcNow,
                LastStartedAtUtc: DateTime.UtcNow));

            // 1. Runtime state (admin token + last log) persists across new store instances
            var runtime1 = new SqliteSandboxRuntimeStateStore(revRepo);
            runtime1.SetBridgeAdminToken("ws-persist", "secret-token-abc");
            runtime1.SetLastLog("ws-persist", "container started ok");

            var runtime2 = new SqliteSandboxRuntimeStateStore(revRepo);
            Assert.Equal("secret-token-abc", runtime2.GetBridgeAdminToken("ws-persist"));
            Assert.Equal("container started ok", runtime2.GetLastLog("ws-persist"));

            // 2. Sessions & scrollback history persist and survive MarkAllWorkspaceSessionsExitedAsync
            var sessionRepo = new SqliteSandboxSessionRepository(db);
            await sessionRepo.UpsertSessionAsync(new PersistedSessionRecord(
                WorkspaceId: "ws-persist",
                SessionId: "sess-01",
                Name: "Antigravity #1",
                Command: "agy",
                Cwd: "/workspace",
                Cols: 120,
                Rows: 32,
                Folder: "classic",
                UmbrellaId: null,
                Context: null,
                Status: "running",
                ActivityState: "active",
                ExitCode: null,
                CreatedAt: "2026-12-26T20:00:00Z",
                LastActivityAt: "2026-12-26T20:01:00Z",
                OutputHistory: "hello from pty\r\n"));

            await sessionRepo.UpdateSessionNameAsync("ws-persist", "sess-01", "Renamed Session");
            await sessionRepo.MarkAllWorkspaceSessionsExitedAsync("ws-persist");

            var reloadedSession = await sessionRepo.GetSessionAsync("ws-persist", "sess-01");
            Assert.NotNull(reloadedSession);
            Assert.Equal("Renamed Session", reloadedSession!.Name);
            Assert.Equal("exited", reloadedSession.Status);
            Assert.Equal("exited", reloadedSession.ActivityState);
            Assert.Equal("hello from pty\r\n", reloadedSession.OutputHistory);

            // 3. Signals persist across new SqliteSandboxSignalStore instances
            var opts = Options.Create(new SandboxSignalOptions());
            var signalStore1 = new SqliteSandboxSignalStore(db, opts);
            var env = new SandboxSignalEnvelopeDto(
                SignalId: "sig-persist-1",
                Seq: 1,
                Type: "attention",
                WorkspaceId: "ws-persist",
                SessionId: "sess-01",
                SessionName: "Renamed Session",
                Folder: "classic",
                UmbrellaId: null,
                Context: null,
                Data: new JsonObject { ["reason"] = "input_required", ["message"] = "Need input" },
                LatchedUntilInteraction: true,
                EmittedAt: "2026-12-26T20:02:00Z",
                Origin: "ai-terminal",
                AiSession: true,
                FrontendOnly: true);
            Assert.True(signalStore1.Append(env));

            var signalStore2 = new SqliteSandboxSignalStore(db, opts);
            var recent = signalStore2.ListRecent("ws-persist");
            var persistedSig = Assert.Single(recent);
            Assert.Equal("sig-persist-1", persistedSig.SignalId);
            Assert.Equal("attention", persistedSig.Type);

            // 4. Signal kill switches & per-session policies persist across new SandboxSignalSpamManager instances
            var policyRepo = new SqliteSandboxSignalPolicyRepository(db);
            var spam1 = new SandboxSignalSpamManager(opts, policyRepo);
            spam1.SetWorkspaceEnabled("ws-persist", false, "user_killed");
            spam1.UpdateSessionPolicy("ws-persist", "sess-01", new UpdateSessionSignalPolicyRequestDto(MuteAll: true));
            spam1.DisconnectSession("ws-persist", "sess-01", "flood");

            var spam2 = new SandboxSignalSpamManager(opts, policyRepo);
            Assert.False(spam2.IsWorkspaceEnabled("ws-persist"));
            Assert.True(spam2.IsSessionDisconnected("ws-persist", "sess-01"));
            var gate = spam2.GetSessionState("ws-persist", "sess-01");
            Assert.True(gate.MuteAll);
            Assert.True(gate.Disconnected);
            Assert.Equal("flood", gate.DisconnectReason);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var p = dbPath + suffix;
                if (File.Exists(p)) File.Delete(p);
            }
        }
    }

    private sealed class RecordingBusClient : ILunaBusClient
    {
        public string SourceId => "sandbox-test";
        public bool IsEnabled => true;
        public bool IsConnected => true;
        public List<(string Exchange, string RoutingKey, object? Payload, IReadOnlyDictionary<string, object?>? Headers, string? TargetId)> Published { get; } = [];

        public ValueTask PublishAsync(string exchange, string routingKey, object? payload, IReadOnlyDictionary<string, object?>? headers = null, string? correlationId = null, string? replyTo = null, int ttl = 4, string? targetId = null, CancellationToken ct = default)
        {
            Published.Add((exchange, routingKey, payload, headers, targetId));
            return ValueTask.CompletedTask;
        }

        public IDisposable Subscribe(string exchange, Func<string, bool> routingKeyMatcher, Func<LunaBusMessage, CancellationToken, Task> handler) =>
            new NoopDisposable();

        private sealed class NoopDisposable : IDisposable { public void Dispose() { } }
    }

    private sealed class StubRevisionRepo : ISandboxRevisionRepository
    {
        public Task<SandboxRevisionRecord?> GetAsync(string workspaceId, CancellationToken ct = default) => Task.FromResult<SandboxRevisionRecord?>(null);
        public Task<IReadOnlyList<SandboxRevisionRecord>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SandboxRevisionRecord>>([]);
        public Task<SandboxRevisionRecord> SaveAsync(SandboxRevisionRecord record, CancellationToken ct = default) => Task.FromResult(record);
        public Task UpdateBridgeAdminTokenAsync(string workspaceId, string? token, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateLastLogAsync(string workspaceId, string? log, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> RemoveAsync(string workspaceId, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class StubSessionGroupRepo : ISandboxSessionGroupRepository
    {
        public Task<IReadOnlyList<SessionGroupRecord>> ListGroupsAsync(string workspaceId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SessionGroupRecord>>([]);
        public Task<SessionGroupRecord?> GetGroupAsync(string workspaceId, string umbrellaId, CancellationToken ct = default) => Task.FromResult<SessionGroupRecord?>(null);
        public Task<SessionGroupRecord?> FindGroupByWorkitemAsync(string workspaceId, string workitemId, CancellationToken ct = default) => Task.FromResult<SessionGroupRecord?>(null);
        public Task<SessionGroupRecord> UpsertGroupAsync(SessionGroupRecord group, CancellationToken ct = default) => Task.FromResult(group);
        public Task<(bool Found, IReadOnlyList<string> ChildSessionIds)> RemoveGroupAsync(string workspaceId, string umbrellaId, bool removeChildren, CancellationToken ct = default) => Task.FromResult<(bool, IReadOnlyList<string>)>((false, []));
        public Task<SessionGroupingMetadata?> GetSessionMetadataAsync(string workspaceId, string sessionId, CancellationToken ct = default) => Task.FromResult<SessionGroupingMetadata?>(null);
        public Task UpsertSessionMetadataAsync(string workspaceId, string sessionId, SessionGroupingMetadata metadata, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveSessionMetadataAsync(string workspaceId, string sessionId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubBridgeRepo : ITerminalBridgeRepository
    {
        public Task<BridgeHttpResponse> SendJsonAsync(int terminalPort, HttpMethod method, string pathAndQuery, string? jsonBody = null, CancellationToken ct = default, string? adminToken = null) =>
            Task.FromResult(new BridgeHttpResponse(HttpStatusCode.OK, "{}"));
        public Task ProxyEventStreamAsync(int terminalPort, string pathAndQuery, HttpResponse targetResponse, CancellationToken ct = default, string? adminToken = null) =>
            Task.CompletedTask;
        public Task<HttpStatusCode> ProxyEventStreamWithStatusAsync(int terminalPort, string pathAndQuery, HttpResponse targetResponse, CancellationToken ct = default, string? adminToken = null, Func<CancellationToken, Task<string?>>? recoverAdminTokenAsync = null) =>
            Task.FromResult(HttpStatusCode.OK);
        public Task<HttpStatusCode> StreamSignalsAsync(int terminalPort, long? lastEventId, string? adminToken, Func<BridgeSignalFrame, CancellationToken, ValueTask> onFrame, CancellationToken ct = default) =>
            Task.FromResult(HttpStatusCode.OK);
        public Task SyncSignalGatesAsync(int terminalPort, string sessionId, BridgeSignalGatesSyncDto gates, string? adminToken, CancellationToken ct = default) =>
            Task.CompletedTask;
    }
}
