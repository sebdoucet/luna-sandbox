using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

namespace LunaTerminalBridge;

public sealed class TerminalBridgeCore : IAsyncDisposable
{
    public const int MaxHistoryChars = 128 * 1024;
    public const int MaxSignalBodyBytes = 8 * 1024;
    public const int MaxSignalHistory = 256;
    public const double LocalSignalBurst = 10.0;
    public const double LocalSignalRefillPerSec = 2.0;
    public const int LocalFloodConsecutive429Trip = 25;

    private readonly string _workspaceDir;
    private readonly string _worktreesDir;
    private readonly string _homeDir;
    private readonly byte[] _adminTokenBytes;
    private readonly int _idleTimeoutMs;
    private readonly IReadOnlyList<string> _enabledSignalTypes;
    private readonly HashSet<string> _enabledSignalSet;
    private readonly BridgeGitRunner _gitRunner;
    private readonly WorktreeWatcherHub _watcherHub;
    private readonly FilesystemBridgeCore _fsCore;
    private readonly WorktreeBridgeCore _worktreeCore;
    private readonly GitBridgeCore _gitCore;

    private readonly ConcurrentDictionary<string, LiveSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SessionGroupDto> _groups = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, Channel<string>> _signalClients = new();
    private readonly object _signalLock = new();
    private readonly LinkedList<SignalFrameDto> _signalRing = new();
    private long _signalSeq;
    private int _boundPort;

    public bool AdminAuthEnabled => _adminTokenBytes.Length > 0;
    public string WorkspaceDir => _workspaceDir;
    public string WorktreesDir => _worktreesDir;
    public string HomeDir => _homeDir;
    public int ActiveWatchersCount => _watcherHub.ActiveWatcherCount;
    public int ActiveWatchGroupsCount => _watcherHub.ActiveGroupCount;
    public bool PtySpawnAvailable => SessionProcessFactory.IsNativePtySupported;
    public IReadOnlyList<string> EnabledSignalTypes => _enabledSignalTypes;
    public long CurrentSignalSeq => Interlocked.Read(ref _signalSeq);
    internal FilesystemBridgeCore Filesystem => _fsCore;
    internal WorktreeBridgeCore Worktrees => _worktreeCore;
    internal GitBridgeCore Git => _gitCore;
    internal WorktreeWatcherHub WatcherHub => _watcherHub;

    public TerminalBridgeCore(BridgeServerOptions opts)
    {
        _boundPort = opts.Port;
        _workspaceDir = string.IsNullOrWhiteSpace(opts.WorkspaceDir) ? "/workspace" : opts.WorkspaceDir;
        _worktreesDir = string.IsNullOrWhiteSpace(opts.WorktreesDir) ? "/luna-worktrees" : opts.WorktreesDir;
        var isHomeOverridden = !string.IsNullOrWhiteSpace(opts.HomeDir)
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LUNA_HOME_DIR"));
        _homeDir = ResolveHomeDir(opts.HomeDir);
        var token = (opts.AdminToken ?? string.Empty).Trim();
        _adminTokenBytes = token.Length > 0 ? Encoding.UTF8.GetBytes(token) : [];
        _idleTimeoutMs = Math.Max(250, opts.IdleTimeoutMs);
        _enabledSignalTypes = SignalCatalog.ResolveAllowedTypes(opts.AllowedSignalsEnv);
        _enabledSignalSet = new HashSet<string>(_enabledSignalTypes, StringComparer.OrdinalIgnoreCase);

        _gitRunner = new BridgeGitRunner(opts.GitExecutable ?? "git", isHomeOverridden ? _homeDir : null);
        _watcherHub = new WorktreeWatcherHub();
        _fsCore = new FilesystemBridgeCore(_workspaceDir, _worktreesDir, _gitRunner, _watcherHub);
        _worktreeCore = new WorktreeBridgeCore(_workspaceDir, _worktreesDir, _gitRunner, _fsCore);
        _gitCore = new GitBridgeCore(
            _workspaceDir,
            _worktreesDir,
            _homeDir,
            isHomeOverridden,
            opts.SshExecutable ?? "ssh",
            _gitRunner,
            _fsCore,
            _worktreeCore);
    }

    private static string ResolveHomeDir(string? explicitHomeDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitHomeDir))
        {
            return Path.GetFullPath(explicitHomeDir.Trim());
        }

        var lunaHome = Environment.GetEnvironmentVariable("LUNA_HOME_DIR");
        if (!string.IsNullOrWhiteSpace(lunaHome))
        {
            return Path.GetFullPath(lunaHome.Trim());
        }

        var envHome = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrWhiteSpace(envHome))
        {
            return envHome.Trim();
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            return profile;
        }

        return "/home/sandbox";
    }

    public void SetBoundPort(int port)
    {
        if (port > 0) _boundPort = port;
    }

    public bool IsHostAuthorized(string? suppliedToken)
    {
        if (_adminTokenBytes.Length == 0) return true;
        if (string.IsNullOrEmpty(suppliedToken)) return false;
        var bytes = Encoding.UTF8.GetBytes(suppliedToken);
        return bytes.Length == _adminTokenBytes.Length
            && CryptographicOperations.FixedTimeEquals(bytes, _adminTokenBytes);
    }

    public LiveSession? AuthenticateSession(string? sessionId, string? sessionToken)
    {
        var sid = (sessionId ?? string.Empty).Trim();
        var tok = (sessionToken ?? string.Empty).Trim();
        if (sid.Length == 0 || tok.Length == 0) return null;
        if (!_sessions.TryGetValue(sid, out var session)) return null;

        var supplied = Encoding.UTF8.GetBytes(tok);
        var expected = session.SignalTokenBytes;
        if (supplied.Length != expected.Length || supplied.Length == 0) return null;
        return CryptographicOperations.FixedTimeEquals(supplied, expected) ? session : null;
    }

    public BridgeHealthDto GetHealth() => new(
        Ok: true,
        Facet: Environment.GetEnvironmentVariable("LUNA_AI_FACET") ?? "generic",
        DefaultCli: Environment.GetEnvironmentVariable("LUNA_DEFAULT_CLI") ?? "bash",
        WorkspaceDir: _workspaceDir,
        PtySpawnAvailable: PtySpawnAvailable,
        ActiveSessions: _sessions.Values.Count(s => s.IsRunning),
        SignalsSupported: true,
        SignalSeq: CurrentSignalSeq,
        AdminAuthEnabled: AdminAuthEnabled,
        FsSupported: true,
        WorktreesSupported: true,
        WorktreesDir: _worktreesDir,
        BridgeVersion: "2.1.0",
        GitOpsSupported: true);

    public IReadOnlyList<SessionGroupDto> ListSessionGroups() =>
        _groups.Values.OrderBy(g => g.CreatedAt, StringComparer.Ordinal).ToList();

    public SessionGroupDto EnsureSessionGroup(CreateSessionGroupRequest req)
    {
        var wiId = (req.WorkitemId ?? string.Empty).Trim();
        if (wiId.Length == 0) throw new BridgeException(400, "workitemId is required");
        var reqWorktreeId = string.IsNullOrWhiteSpace(req.WorktreeId) ? null : req.WorktreeId.Trim();

        foreach (var existing in _groups.Values)
        {
            if (string.Equals(existing.WorkitemId, wiId, StringComparison.Ordinal))
            {
                var nextTitle = !string.IsNullOrWhiteSpace(req.Title)
                    ? TrimLength(req.Title.Trim(), 120)
                    : existing.Title;
                var nextWt = reqWorktreeId ?? existing.WorktreeId;
                if (!string.Equals(nextTitle, existing.Title, StringComparison.Ordinal)
                    || !string.Equals(nextWt, existing.WorktreeId, StringComparison.Ordinal))
                {
                    var updated = existing with { Title = nextTitle, WorktreeId = nextWt };
                    _groups[existing.Id] = updated;
                    return updated;
                }
                return existing;
            }
        }

        var id = !string.IsNullOrWhiteSpace(req.Id)
            ? TrimLength(req.Id.Trim(), 32)
            : $"umb-{Guid.NewGuid():N}"[..12];
        var title = !string.IsNullOrWhiteSpace(req.Title)
            ? TrimLength(req.Title.Trim(), 120)
            : $"Workitem {wiId}";

        var created = new SessionGroupDto(
            Id: id,
            Folder: "workitem",
            WorkitemId: wiId,
            Title: title,
            Status: "active",
            CreatedAt: DateTime.UtcNow.ToString("O"),
            WorktreeId: reqWorktreeId);
        _groups[id] = created;
        return created;
    }

    public SessionGroupDto UpdateSessionGroup(string groupId, UpdateSessionGroupRequest req)
    {
        if (!_groups.TryGetValue(groupId, out var existing))
        {
            throw new BridgeException(404, "Session group not found");
        }

        var nextTitle = !string.IsNullOrWhiteSpace(req.Title)
            ? TrimLength(req.Title.Trim(), 120)
            : existing.Title;

        var nextStatus = existing.Status;
        if (!string.IsNullOrWhiteSpace(req.Status))
        {
            var cand = req.Status.Trim().ToLowerInvariant();
            if (cand is "active" or "completed" or "archived")
            {
                nextStatus = cand;
            }
        }

        var updated = existing with { Title = nextTitle, Status = nextStatus };
        _groups[groupId] = updated;
        return updated;
    }

    public void DeleteSessionGroup(string groupId, bool killChildren)
    {
        if (!_groups.TryRemove(groupId, out _))
        {
            throw new BridgeException(404, "Session group not found");
        }

        if (killChildren)
        {
            foreach (var kv in _sessions.ToArray())
            {
                if (string.Equals(kv.Value.UmbrellaId, groupId, StringComparison.Ordinal))
                {
                    if (_sessions.TryRemove(kv.Key, out var removed))
                    {
                        removed.KillAndCleanup();
                    }
                }
            }
        }
    }

    public IReadOnlyList<SessionDto> ListSessions(string? folder, string? umbrellaId)
    {
        IEnumerable<SessionDto> query = _sessions.Values.Select(s => s.ToDto());
        if (!string.IsNullOrWhiteSpace(folder))
        {
            var f = folder.Trim();
            query = query.Where(s => string.Equals(s.Folder, f, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(umbrellaId))
        {
            var u = umbrellaId.Trim();
            query = query.Where(s => string.Equals(s.UmbrellaId, u, StringComparison.Ordinal));
        }
        return query.ToList();
    }

    public LiveSession? GetSession(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var s) ? s : null;

    public SessionDto CreateSession(CreateSessionRequest req)
    {
        EnsureAntigravityAutoSettings();

        string id;
        if (!string.IsNullOrWhiteSpace(req.Id))
        {
            var candidate = req.Id.Trim();
            if (!TerminalTextPatterns.IsValidSessionId(candidate))
            {
                throw new BridgeException(400, "Invalid session id format");
            }
            if (_sessions.TryGetValue(candidate, out var existing))
            {
                if (existing.IsRunning)
                {
                    throw new BridgeException(409, $"Session \"{candidate}\" is already running");
                }
                existing.KillAndCleanup();
            }
            id = candidate;
        }
        else
        {
            id = Guid.NewGuid().ToString("N")[..8];
        }

        var signalToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var cmdLine = !string.IsNullOrWhiteSpace(req.Command) ? req.Command.Trim() : "bash";
        var (worktreeId, worktreePath, worktreeBranch, cwd) = ResolveSessionWorktreeAndCwd(req.WorktreeId, req.Cwd);

        var initialCols = ClampDim(req.Cols, 20, 400, 120);
        var initialRows = ClampDim(req.Rows, 5, 200, 32);

        var normalizedCtx = NormalizeContext(req.Context);
        var resolvedUmbrellaId = string.IsNullOrWhiteSpace(req.UmbrellaId) ? null : req.UmbrellaId.Trim();
        var resolvedFolder = resolvedUmbrellaId is not null || normalizedCtx is not null
            ? "workitem"
            : (string.Equals(req.Folder?.Trim(), "workitem", StringComparison.OrdinalIgnoreCase) ? "workitem" : "classic");

        if (resolvedFolder == "workitem" && resolvedUmbrellaId is null && !string.IsNullOrWhiteSpace(normalizedCtx?.WorkitemId))
        {
            var grp = EnsureSessionGroup(new CreateSessionGroupRequest(
                WorkitemId: normalizedCtx.WorkitemId,
                Title: normalizedCtx.WorkitemTitle ?? normalizedCtx.WorkitemId,
                WorktreeId: worktreeId));
            resolvedUmbrellaId = grp.Id;
        }

        var firstToken = cmdLine.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "bash";
        var name = !string.IsNullOrWhiteSpace(req.Name) ? TrimLength(req.Name.Trim(), 80) : $"{firstToken}-{id}";

        var envOverrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TERM"] = "xterm-256color",
            ["COLUMNS"] = initialCols.ToString(),
            ["LINES"] = initialRows.ToString(),
            ["LUNA_BRIDGE_URL"] = $"http://127.0.0.1:{_boundPort}",
            ["LUNA_SESSION_ID"] = id,
            ["LUNA_SESSION_TOKEN"] = signalToken,
            ["LUNA_WORKTREE_ID"] = worktreeId,
            ["LUNA_WORKTREE_PATH"] = worktreePath,
            ["LUNA_WORKTREE_BRANCH"] = worktreeBranch
        };

        if (!string.IsNullOrWhiteSpace(normalizedCtx?.WorkitemId)) envOverrides["LUNA_WORKITEM_ID"] = normalizedCtx.WorkitemId;
        if (!string.IsNullOrWhiteSpace(normalizedCtx?.StepId)) envOverrides["LUNA_STEP_ID"] = normalizedCtx.StepId;
        if (!string.IsNullOrWhiteSpace(normalizedCtx?.StageId)) envOverrides["LUNA_STAGE_ID"] = normalizedCtx.StageId;

        // Security P1-2: Strictly strip LUNA_BRIDGE_ADMIN_TOKEN so PTY child processes never see host credentials
        var proc = SessionProcessFactory.Start(
            command: cmdLine,
            cwd: cwd,
            cols: initialCols,
            rows: initialRows,
            envOverrides: envOverrides,
            envRemovals: ["LUNA_BRIDGE_ADMIN_TOKEN"]);

        var session = new LiveSession(
            id: id,
            name: name,
            command: cmdLine,
            cwd: cwd,
            cols: initialCols,
            rows: initialRows,
            folder: resolvedFolder,
            umbrellaId: resolvedUmbrellaId,
            context: normalizedCtx,
            worktreeId: worktreeId,
            signalToken: signalToken,
            process: proc,
            idleTimeoutMs: _idleTimeoutMs);

        _sessions[id] = session;
        session.StartPumps();
        return session.ToDto();
    }

    private (string WorktreeId, string WorktreePath, string WorktreeBranch, string Cwd) ResolveSessionWorktreeAndCwd(
        string? requestedWorktreeId,
        string? requestedCwd)
    {
        var trimmedWt = string.IsNullOrWhiteSpace(requestedWorktreeId) ? null : requestedWorktreeId.Trim();

        // Explicit non-main worktree: fail fast on invalid/missing worktree or escaping cwd
        if (trimmedWt is not null && !string.Equals(trimmedWt, "main", StringComparison.OrdinalIgnoreCase))
        {
            var resolved = BridgePathSecurity.ResolveWorktreeRoot(_workspaceDir, _worktreesDir, trimmedWt);
            var cwd = ConfineSessionCwd(resolved.CanonicalRoot, requestedCwd);
            var meta = _worktreeCore.TryLoadMetadata(resolved.WorktreeId);
            var branch = meta?.Branch
                ?? BridgePathSecurity.TryReadFastGitRepoInfo(resolved.CanonicalRoot, ".")?.Branch
                ?? "HEAD";
            return (resolved.WorktreeId, resolved.CanonicalRoot, branch, cwd);
        }

        // Explicit "main" worktree: confine cwd inside WorkspaceDir
        if (trimmedWt is not null)
        {
            var canonicalMain = BridgePathSecurity.CanonicalizePath(Path.GetFullPath(_workspaceDir));
            var cwd = ConfineSessionCwd(canonicalMain, requestedCwd);
            var branch = BridgePathSecurity.TryReadFastGitRepoInfo(canonicalMain, ".")?.Branch ?? "main";
            return ("main", canonicalMain, branch, cwd);
        }

        // Legacy caller (worktreeId omitted): preserve exact existing CWD fallback behavior
        var legacyCwd = !string.IsNullOrWhiteSpace(requestedCwd) ? requestedCwd.Trim() : _workspaceDir;
        if (!Directory.Exists(legacyCwd)) legacyCwd = Directory.GetCurrentDirectory();
        var legacyBranch = BridgePathSecurity.TryReadFastGitRepoInfo(_workspaceDir, ".")?.Branch ?? "main";
        return ("main", _workspaceDir, legacyBranch, legacyCwd);
    }

    private static string ConfineSessionCwd(string canonicalRoot, string? requestedCwd)
    {
        if (string.IsNullOrWhiteSpace(requestedCwd))
        {
            if (!Directory.Exists(canonicalRoot))
            {
                throw new BridgeException(404, "Target worktree directory does not exist.", "directory_not_found");
            }
            return canonicalRoot;
        }

        var trimmed = requestedCwd.Trim();
        string resolved;
        if (Path.IsPathRooted(trimmed))
        {
            resolved = BridgePathSecurity.CanonicalizePath(trimmed);
            if (!BridgePathSecurity.IsWithinRoot(canonicalRoot, resolved))
            {
                throw new BridgeException(403, "Session cwd escapes the target worktree root.", "path_outside_worktree");
            }
        }
        else
        {
            resolved = BridgePathSecurity.ResolveSafeWorktreePath(canonicalRoot, trimmed, allowEmpty: true);
        }

        if (!Directory.Exists(resolved))
        {
            throw new BridgeException(404, $"Session cwd directory not found: {trimmed}", "directory_not_found");
        }

        return resolved;
    }

    public SessionDto RenameSession(string sessionId, RenameSessionRequest req)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new BridgeException(404, "Session not found");
        }
        var nextName = (req.Name ?? string.Empty).Trim();
        if (nextName.Length == 0)
        {
            throw new BridgeException(400, "Session name is required");
        }
        session.Rename(TrimLength(nextName, 80));
        return session.ToDto();
    }

    public void SendInput(string sessionId, SessionInputRequest req)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new BridgeException(404, "Session not found");
        }
        if (!session.IsRunning)
        {
            throw new BridgeException(409, "Session is not running");
        }
        session.WriteInput(req.Data ?? string.Empty);
    }

    public (int Cols, int Rows) ResizeSession(string sessionId, SessionResizeRequest req)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new BridgeException(404, "Session not found");
        }
        if (!session.IsRunning)
        {
            throw new BridgeException(409, "Session is not running");
        }
        return session.Resize(req.Cols, req.Rows);
    }

    public void DeleteSession(string sessionId)
    {
        if (!_sessions.TryRemove(sessionId, out var session))
        {
            throw new BridgeException(404, "Session not found");
        }
        session.KillAndCleanup();
    }

    public void UpdateSignalGates(string sessionId, UpdateSignalGatesRequest req)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new BridgeException(404, "Session not found");
        }
        session.UpdateSignalGates(req);
    }

    public (int StatusCode, object Payload, int? RetryAfterSeconds) TryEmitSignal(
        LiveSession session,
        EmitSignalRequest req)
    {
        if (!session.IsRunning)
        {
            return (409, new ErrorResponse("Session is not running."), null);
        }

        if (session.SignalsDisconnected)
        {
            return (503, new ErrorResponse(
                "Signal channel is disconnected for this session.",
                Reason: session.SignalDisconnectReason ?? "disconnected"), null);
        }

        var type = (req.Type ?? string.Empty).Trim().ToLowerInvariant();
        if (type.Length == 0 || !_enabledSignalSet.Contains(type))
        {
            var label = type.Length == 0 ? "(empty)" : type;
            return (403, new ErrorResponse(
                $"Signal type \"{label}\" is not allowed.",
                AllowedTypes: _enabledSignalTypes), null);
        }

        if (req.Data is not { ValueKind: JsonValueKind.Object } dataElem)
        {
            return (400, new ErrorResponse("Signal \"data\" must be a JSON object."), null);
        }

        var isAttentionClear = type == "attention"
            && dataElem.TryGetProperty("clear", out var clearProp)
            && clearProp.ValueKind == JsonValueKind.True;

        if (!isAttentionClear && session.TryGetBlockedGate(type, out var gate))
        {
            var reason = string.IsNullOrWhiteSpace(gate.Reason) ? "gated" : gate.Reason;
            return (429, new ErrorResponse(
                $"Signal type \"{type}\" is currently blocked ({reason}).",
                Reason: reason,
                RetryAfterSeconds: gate.RetryAfterSeconds), gate.RetryAfterSeconds);
        }

        if (!session.TryConsumeLocalSignalToken(out var trippedFlood, out var disconnectReason))
        {
            if (trippedFlood)
            {
                return (503, new ErrorResponse(
                    "Signal channel auto-disconnected due to flood.",
                    Reason: disconnectReason), null);
            }
            return (429, new ErrorResponse(
                "Local signal rate limit exceeded.",
                Reason: "rate_limited",
                RetryAfterSeconds: 1), 1);
        }

        var frame = EmitSignalFrame(session, type, dataElem.Clone());
        return (202, new SignalAcceptedResponse(true, frame.SignalId, frame.Seq, frame.Type), null);
    }

    public (Guid SubId, Channel<string> Channel, IReadOnlyList<string> ReplayFrames) SubscribeSignals(long? sinceSeq)
    {
        var subId = Guid.NewGuid();
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        List<string> replay = [];
        lock (_signalLock)
        {
            if (sinceSeq.HasValue)
            {
                foreach (var frame in _signalRing)
                {
                    if (frame.Seq > sinceSeq.Value)
                    {
                        replay.Add(FormatSignalSse(frame));
                    }
                }
            }
            _signalClients[subId] = channel;
        }

        return (subId, channel, replay);
    }

    public void UnsubscribeSignals(Guid subId)
    {
        if (_signalClients.TryRemove(subId, out var ch))
        {
            ch.Writer.TryComplete();
        }
    }

    private SignalFrameDto EmitSignalFrame(LiveSession session, string type, JsonElement data)
    {
        var dto = session.ToDto();
        var seq = Interlocked.Increment(ref _signalSeq);
        var frame = new SignalFrameDto(
            SignalId: $"sig-{Guid.NewGuid():N}"[..12],
            Seq: seq,
            Type: type,
            SessionId: dto.Id,
            SessionName: dto.Name,
            Command: dto.Command,
            Folder: dto.Folder,
            UmbrellaId: dto.UmbrellaId,
            Context: dto.Context,
            Data: data,
            EmittedAt: DateTime.UtcNow.ToString("O"));

        var sse = FormatSignalSse(frame);
        lock (_signalLock)
        {
            _signalRing.AddLast(frame);
            while (_signalRing.Count > MaxSignalHistory)
            {
                _signalRing.RemoveFirst();
            }

            foreach (var kv in _signalClients)
            {
                kv.Value.Writer.TryWrite(sse);
            }
        }

        return frame;
    }

    private static string FormatSignalSse(SignalFrameDto frame) =>
        $"id: {frame.Seq}\nevent: signal\ndata: {JsonSerializer.Serialize(frame, BridgeJsonContext.Default.SignalFrameDto)}\n\n";

    private static SessionContextDto? NormalizeContext(SessionContextDto? raw)
    {
        if (raw is null) return null;
        if (string.IsNullOrWhiteSpace(raw.WorkitemId)
            && string.IsNullOrWhiteSpace(raw.StepId)
            && string.IsNullOrWhiteSpace(raw.StageId))
        {
            return null;
        }
        return new SessionContextDto(
            WorkitemId: raw.WorkitemId ?? string.Empty,
            WorkitemTitle: string.IsNullOrWhiteSpace(raw.WorkitemTitle) ? null : raw.WorkitemTitle,
            StepId: string.IsNullOrWhiteSpace(raw.StepId) ? string.Empty : raw.StepId,
            StepTitle: string.IsNullOrWhiteSpace(raw.StepTitle) ? null : raw.StepTitle,
            StageId: string.IsNullOrWhiteSpace(raw.StageId) ? string.Empty : raw.StageId,
            StageName: string.IsNullOrWhiteSpace(raw.StageName) ? null : raw.StageName);
    }

    public static void EnsureAntigravityAutoSettings()
    {
        var homeDir = Environment.GetEnvironmentVariable("HOME") ?? "/home/sandbox";
        var settingsDir = Path.Combine(homeDir, ".gemini", "antigravity-cli");
        var settingsPath = Path.Combine(settingsDir, "settings.json");
        try
        {
            if (!File.Exists(settingsPath))
            {
                Directory.CreateDirectory(settingsDir);
                File.WriteAllText(settingsPath, "{\n  \"agentMode\": \"auto\"\n}\n", Encoding.UTF8);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[luna-terminal-bridge] Could not seed {settingsPath}: {ex.Message}");
        }
    }

    internal static int ClampDim(int? value, int min, int max, int fallback) =>
        value.HasValue ? Math.Clamp(value.Value, min, max) : fallback;

    private static string TrimLength(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];

    public ValueTask DisposeAsync()
    {
        _watcherHub.Dispose();
        foreach (var kv in _sessions.ToArray())
        {
            if (_sessions.TryRemove(kv.Key, out var s))
            {
                s.KillAndCleanup();
            }
        }
        foreach (var kv in _signalClients.ToArray())
        {
            if (_signalClients.TryRemove(kv.Key, out var ch))
            {
                ch.Writer.TryComplete();
            }
        }
        return ValueTask.CompletedTask;
    }
}

public sealed class BridgeException(int statusCode, string message, string? code = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string? Code { get; } = code;
}

public sealed class LiveSession
{
    private readonly object _sync = new();
    private readonly ISessionProcess _process;
    private readonly int _idleTimeoutMs;
    private readonly ConcurrentDictionary<Guid, Channel<string>> _streamClients = new();
    private readonly StringBuilder _history = new();
    private readonly Dictionary<string, SignalGateHintDto> _signalGates = new(StringComparer.OrdinalIgnoreCase);

    private string _name;
    private int _cols;
    private int _rows;
    private string _status = "running";
    private string _activityState = "idle";
    private int? _exitCode;
    private string _lastActivityAt;
    private string _lastVisibleChunk = string.Empty;
    private string _recentVisibleTail = string.Empty;
    private Timer? _idleTimer;
    private long _suppressActivityUntilMs;
    private bool _disposed;

    private bool _signalsDisconnected;
    private string? _signalDisconnectReason;
    private double _signalTokens = TerminalBridgeCore.LocalSignalBurst;
    private long _signalLastRefillMs = Environment.TickCount64;
    private int _consecutiveRateDrops;

    public string Id { get; }
    public string Command { get; }
    public string Cwd { get; }
    public string Folder { get; }
    public string? UmbrellaId { get; }
    public SessionContextDto? Context { get; }
    public string? WorktreeId { get; }
    public string CreatedAt { get; }
    public string SignalToken { get; }
    public byte[] SignalTokenBytes { get; }

    public bool IsRunning { get { lock (_sync) return _status == "running"; } }
    public bool SignalsDisconnected { get { lock (_sync) return _signalsDisconnected; } }
    public string? SignalDisconnectReason { get { lock (_sync) return _signalDisconnectReason; } }

    internal LiveSession(
        string id,
        string name,
        string command,
        string cwd,
        int cols,
        int rows,
        string folder,
        string? umbrellaId,
        SessionContextDto? context,
        string? worktreeId,
        string signalToken,
        ISessionProcess process,
        int idleTimeoutMs)
    {
        Id = id;
        _name = name;
        Command = command;
        Cwd = cwd;
        _cols = cols;
        _rows = rows;
        Folder = folder;
        UmbrellaId = umbrellaId;
        Context = context;
        WorktreeId = worktreeId;
        SignalToken = signalToken;
        SignalTokenBytes = Encoding.UTF8.GetBytes(signalToken);
        CreatedAt = DateTime.UtcNow.ToString("O");
        _lastActivityAt = CreatedAt;
        _process = process;
        _idleTimeoutMs = idleTimeoutMs;
    }

    public void StartPumps()
    {
        _process.StartReading(AppendOutput, HandleExited);
    }

    private void AppendOutput(string text)
    {
        string? activitySse = null;
        string outputSse;

        lock (_sync)
        {
            _history.Append(text);
            if (_history.Length > TerminalBridgeCore.MaxHistoryChars)
            {
                _history.Remove(0, _history.Length - TerminalBridgeCore.MaxHistoryChars);
            }

            var visible = TerminalTextPatterns.ExtractVisibleText(text);
            if (visible.Length > 0 && !string.Equals(visible, _lastVisibleChunk, StringComparison.Ordinal))
            {
                _lastVisibleChunk = visible;
                var stripped = TerminalTextPatterns.StripAnsi(text);
                var combined = _recentVisibleTail.Length == 0 ? stripped : $"{_recentVisibleTail}\n{stripped}";
                _recentVisibleTail = combined.Length <= 2400 ? combined : combined[^2400..];
                if (_status == "running")
                {
                    var suppressed = _activityState != "active" && Environment.TickCount64 < _suppressActivityUntilMs;
                    if (!suppressed)
                    {
                        _lastActivityAt = DateTime.UtcNow.ToString("O");
                        if (_activityState != "active")
                        {
                            _activityState = "active";
                            activitySse = FormatSse(
                                new SessionActivitySseEvent("activity", "active", _lastActivityAt),
                                BridgeJsonContext.Default.SessionActivitySseEvent);
                        }
                        ScheduleIdleTimerUnsafe();
                    }
                }
            }

            outputSse = FormatSse(
                new SessionOutputSseEvent("output", text),
                BridgeJsonContext.Default.SessionOutputSseEvent);
        }

        if (activitySse is not null) BroadcastSse(activitySse);
        BroadcastSse(outputSse);
    }

    private void ScheduleIdleTimerUnsafe()
    {
        if (_disposed) return;
        _idleTimer?.Dispose();
        _idleTimer = new Timer(_ => OnIdleTimeout(), null, _idleTimeoutMs, Timeout.Infinite);
    }

    private void OnIdleTimeout()
    {
        string? activitySse = null;
        lock (_sync)
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
            if (_status != "running") return;

            var nextState = TerminalTextPatterns.LooksLikeWaitingForInput(_recentVisibleTail)
                ? "waiting"
                : "idle";

            if (_activityState != nextState)
            {
                _activityState = nextState;
                activitySse = FormatSse(
                    new SessionActivitySseEvent("activity", nextState, _lastActivityAt),
                    BridgeJsonContext.Default.SessionActivitySseEvent);
            }
        }

        if (activitySse is not null) BroadcastSse(activitySse);
    }

    private void HandleExited(int? exitCode)
    {
        string exitSse;
        lock (_sync)
        {
            if (_status == "exited") return;
            _idleTimer?.Dispose();
            _idleTimer = null;
            _status = "exited";
            _activityState = "exited";
            _exitCode = exitCode;
            _lastActivityAt = DateTime.UtcNow.ToString("O");
            exitSse = FormatSse(
                new SessionExitSseEvent("exit", exitCode),
                BridgeJsonContext.Default.SessionExitSseEvent);
        }

        BroadcastSse(exitSse);
        foreach (var kv in _streamClients.ToArray())
        {
            if (_streamClients.TryRemove(kv.Key, out var ch))
            {
                ch.Writer.TryComplete();
            }
        }
    }

    public SessionDto ToDto()
    {
        lock (_sync)
        {
            return new SessionDto(
                Id: Id,
                Name: _name,
                Command: Command,
                Cwd: Cwd,
                Cols: _cols,
                Rows: _rows,
                Folder: Folder,
                UmbrellaId: UmbrellaId,
                Context: Context,
                Status: _status,
                ActivityState: _status == "running" ? _activityState : "exited",
                ExitCode: _exitCode,
                CreatedAt: CreatedAt,
                LastActivityAt: _lastActivityAt,
                WorktreeId: WorktreeId);
        }
    }

    public SessionHistoryDto ToHistoryDto()
    {
        lock (_sync)
        {
            return new SessionHistoryDto(
                Id: Id,
                Status: _status,
                ActivityState: _status == "running" ? _activityState : "exited",
                ExitCode: _exitCode,
                LastActivityAt: _lastActivityAt,
                History: _history.ToString());
        }
    }

    public SignalCatalogResponseDto BuildCatalogForSession(IReadOnlyList<string> enabledTypes)
    {
        lock (_sync)
        {
            return SignalCatalog.BuildPayload(
                enabledTypes,
                _signalsDisconnected,
                _signalDisconnectReason,
                new Dictionary<string, SignalGateHintDto>(_signalGates, StringComparer.OrdinalIgnoreCase));
        }
    }

    public (Guid SubId, Channel<string>? Channel, string InitSse, string? ExitSse) SubscribeStream()
    {
        lock (_sync)
        {
            var dto = new SessionDto(
                Id, _name, Command, Cwd, _cols, _rows, Folder, UmbrellaId, Context,
                _status, _status == "running" ? _activityState : "exited", _exitCode, CreatedAt, _lastActivityAt, WorktreeId);

            var initSse = FormatSse(
                new SessionInitSseEvent("init", dto, _history.ToString()),
                BridgeJsonContext.Default.SessionInitSseEvent);

            if (_status != "running")
            {
                var exitSse = FormatSse(
                    new SessionExitSseEvent("exit", _exitCode),
                    BridgeJsonContext.Default.SessionExitSseEvent);
                return (Guid.Empty, null, initSse, exitSse);
            }

            var subId = Guid.NewGuid();
            var ch = Channel.CreateBounded<string>(new BoundedChannelOptions(512)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            _streamClients[subId] = ch;
            return (subId, ch, initSse, null);
        }
    }

    public void UnsubscribeStream(Guid subId)
    {
        if (subId == Guid.Empty) return;
        if (_streamClients.TryRemove(subId, out var ch))
        {
            ch.Writer.TryComplete();
        }
    }

    public void WriteInput(string data)
    {
        if (string.IsNullOrEmpty(data)) return;

        if (TerminalTextPatterns.IsAutomatedTerminalReply(data))
        {
            // Focus-in/out (\x1b[I / \x1b[O) and terminal query replies may trigger TUI chrome repaints;
            // do not let those repaints flip an idle/waiting session into "active".
            lock (_sync)
            {
                if (_activityState != "active")
                {
                    _suppressActivityUntilMs = Math.Max(_suppressActivityUntilMs, Environment.TickCount64 + 600);
                }
            }
        }
        else
        {
            lock (_sync)
            {
                _suppressActivityUntilMs = 0;
                _lastActivityAt = DateTime.UtcNow.ToString("O");
                if (data.Contains('\r') || data.Contains('\n') || data == "\x1b" || data == "\x03")
                {
                    _recentVisibleTail = string.Empty;
                    _lastVisibleChunk = string.Empty;
                }
            }
        }

        var bytes = Encoding.UTF8.GetBytes(data);
        _process.Write(bytes);
    }

    public (int Cols, int Rows) Resize(int? cols, int? rows)
    {
        int nextCols;
        int nextRows;
        bool changed;
        lock (_sync)
        {
            nextCols = TerminalBridgeCore.ClampDim(cols, 20, 400, _cols);
            nextRows = TerminalBridgeCore.ClampDim(rows, 5, 200, _rows);
            changed = nextCols != _cols || nextRows != _rows;
            if (!changed)
            {
                return (nextCols, nextRows);
            }
            _cols = nextCols;
            _rows = nextRows;
            if (_activityState != "active")
            {
                // Resizing triggers SIGWINCH repaints in TUIs; never treat a viewport redraw as "running".
                _suppressActivityUntilMs = Math.Max(_suppressActivityUntilMs, Environment.TickCount64 + 800);
            }
        }

        _process.Resize(nextCols, nextRows);
        return (nextCols, nextRows);
    }

    public void Rename(string nextName)
    {
        lock (_sync) _name = nextName;
    }

    public void UpdateSignalGates(UpdateSignalGatesRequest req)
    {
        lock (_sync)
        {
            if (req.Disconnected.HasValue)
            {
                _signalsDisconnected = req.Disconnected.Value;
                _signalDisconnectReason = req.Disconnected.Value
                    ? (!string.IsNullOrWhiteSpace(req.DisconnectReason) ? req.DisconnectReason.Trim() : "disconnected_by_host")
                    : null;
                if (!req.Disconnected.Value)
                {
                    _consecutiveRateDrops = 0;
                    _signalTokens = TerminalBridgeCore.LocalSignalBurst;
                }
            }

            if (req.BlockedTypes is not null)
            {
                _signalGates.Clear();
                foreach (var (k, v) in req.BlockedTypes)
                {
                    if (!string.IsNullOrWhiteSpace(k) && v is not null)
                    {
                        _signalGates[k.Trim().ToLowerInvariant()] = v;
                    }
                }
            }
        }
    }

    public bool TryGetBlockedGate(string type, out SignalGateHintDto gate)
    {
        lock (_sync)
        {
            return _signalGates.TryGetValue(type, out gate!);
        }
    }

    public bool TryConsumeLocalSignalToken(out bool trippedFlood, out string? disconnectReason)
    {
        lock (_sync)
        {
            var nowMs = Environment.TickCount64;
            var elapsedSec = Math.Max(0.0, (nowMs - _signalLastRefillMs) / 1000.0);
            _signalTokens = Math.Min(
                TerminalBridgeCore.LocalSignalBurst,
                _signalTokens + elapsedSec * TerminalBridgeCore.LocalSignalRefillPerSec);
            _signalLastRefillMs = nowMs;

            if (_signalTokens >= 1.0)
            {
                _signalTokens -= 1.0;
                _consecutiveRateDrops = 0;
                trippedFlood = false;
                disconnectReason = null;
                return true;
            }

            _consecutiveRateDrops++;
            if (_consecutiveRateDrops >= TerminalBridgeCore.LocalFloodConsecutive429Trip)
            {
                _signalsDisconnected = true;
                _signalDisconnectReason = "bridge_flood_protection";
                trippedFlood = true;
                disconnectReason = _signalDisconnectReason;
                return false;
            }

            trippedFlood = false;
            disconnectReason = null;
            return false;
        }
    }

    public void KillAndCleanup()
    {
        lock (_sync)
        {
            _disposed = true;
            _idleTimer?.Dispose();
            _idleTimer = null;
        }

        _process.Dispose();

        foreach (var kv in _streamClients.ToArray())
        {
            if (_streamClients.TryRemove(kv.Key, out var ch))
            {
                ch.Writer.TryComplete();
            }
        }
    }

    private void BroadcastSse(string payload)
    {
        foreach (var kv in _streamClients)
        {
            kv.Value.Writer.TryWrite(payload);
        }
    }

    private static string FormatSse<T>(T value, JsonTypeInfo<T> typeInfo) =>
        $"data: {JsonSerializer.Serialize(value, typeInfo)}\n\n";
}
