# `luna-sandbox`

Docker-based AI sandbox manager, NativeAOT HTTP/SSE **Terminal + Filesystem + Multi-Repo Worktree + Git Operations Bridge (v2.1.0)**, encrypted per-sandbox SSH credentials, and frontend-only Terminal Signal Channel for running AI CLIs (starting with Antigravity CLI) in isolated containers against on-demand mounted workspaces and persistent `/luna-worktrees` volumes.

## Components

- **`docker/base/Dockerfile`**: Base Linux sandbox image with optional toolchain flags (`ENABLE_GIT`, `ENABLE_NODE`, `ENABLE_DOTNET`, `ENABLE_PYTHON`), `HTTP_PROXY`/`HTTPS_PROXY` support, pre-created `/luna-worktrees` (`LUNA_WORKTREES_DIR=/luna-worktrees`), `terminal-bridge`, and the `/usr/local/bin/luna-signal` CLI.
- **`docker/facets/antigravity/Dockerfile`**: Antigravity CLI (`agy`) facet layered on top of the base image.
- **`docker/facets/generic/Dockerfile`**: Generic facet for custom/future AI CLIs.
- **`terminal-bridge/`**:
  - `LunaTerminalBridge.csproj` (`Program.cs`, `LinuxPtyProcess.cs`, `TerminalBridgeCore.cs`, `TerminalBridgeServer.cs`, `BridgePathSecurity.cs`, `BridgeGitRunner.cs`, `WorktreeWatcherHub.cs`, `FilesystemBridgeCore.cs`, `WorktreeBridgeCore.cs`, `GitBridgeCore.cs`, `LunaSignalCli.cs`, `SignalCatalog.cs`, `BridgeModels.cs`, `TerminalTextPatterns.cs`): Pure C# **.NET 10 NativeAOT** single binary (`/opt/luna-terminal-bridge/luna-terminal-bridge`, `BridgeVersion = "2.1.0"`, advertising `gitOpsSupported` on `/health`) with:
    - Native Linux PTY allocation/resize (`posix_openpt` + `posix_spawnp` with `POSIX_SPAWN_SETSID` + direct `ioctl(TIOCSWINSZ)` / `SIGWINCH`, zero C helper binaries or FIFOs), worktree-aware session CWD confinement (`LUNA_WORKTREE_ID`, `LUNA_WORKTREE_PATH`, `LUNA_WORKTREE_BRANCH`), source-generated JSON (`BridgeJsonContext`), and `[GeneratedRegex]` ANSI/prompt/ref validation.
    - Host-vs-container auth split (`LUNA_BRIDGE_ADMIN_TOKEN` guarded admin routes, stripped from spawned PTY environments), ephemeral per-session `LUNA_SESSION_TOKEN`, live PTY `activityState` (`active` / `waiting` / `idle` / `exited`) detection, `GET /sessions/:id/history`, same-ID session restart support, `GET /signals/catalog`, `POST /signals`, resumable `GET /signals/stream` (`Last-Event-ID`), host-pushed `PUT /sessions/:id/signal-gates`, and multi-call symlink `/usr/local/bin/luna-signal` CLI.
    - **Filesystem Bridge (`/fs/*`, host-admin only)**: worktree-scoped `GET /fs/tree`, `GET/PUT /fs/file`, `POST /fs/scan`, `GET /fs/search`, multi-repo `GET /fs/git-status`, owning-repo `GET /fs/diff` (with `scope=staged|unstaged|all`), and shared ref-counted SSE `GET /fs/watch` with symlink-safe canonical path confinement and graceful `inotify` degradation.
    - **Multi-Repo Worktree & Repo Bridge (`/worktrees/*`, `/repos/*`, host-admin only)**: composite multi-repo worktree lifecycle (`GET/POST /worktrees`, `GET /worktrees/{id}[/status]`, read-only `POST /worktrees/{id}/merge-preview`, safe pre-flighted `POST /worktrees/{id}/merge`, dirty/unmerged-guarded `DELETE /worktrees/{id}`), persistent `.luna-meta/<id>.json` metadata outside Git checkouts, and `GET /repos`, `POST /repos/init`, `POST /repos/bind-remote`.
    - **Git Operations & Live Credentials Bridge (`/worktrees/{id}/git/*`, `/git/*`, host-admin only, `GIT-002`)**: multi-repo Git summary, file staging/unstaging, commits, fetch, safe auto-abort rebase, push, live `~/.gitconfig` identity updates, managed `~/.ssh/id_ed25519` + `~/.ssh/config` installation/removal, and non-interactive SSH connection tests.
  - Because the bridge is a self-contained NativeAOT binary with built-in PTY, FS, and worktree support, `ENABLE_NODE`, `ENABLE_DOTNET`, `ENABLE_GIT`, and `ENABLE_PYTHON` in `docker/base/Dockerfile` are all genuinely optional (git-dependent endpoints return structured `503 git_unavailable` when git is absent).
- **`api/`**: C# .NET 10 Minimal API (`http://localhost:5090`, routing prefix `/api/sandboxes`) managing Docker lifecycle, persistent `/luna-worktrees` volumes (`luna-worktrees-<wsId>` or validated host path), host-proxied filesystem (`/fs/*`), multi-repo worktree (`/worktrees/*`), repository (`/repos/*`), and worktree Git operations (`/worktrees/{id}/git/*`, emitting best-effort `sandbox.git.*` events on `shell.events` and capability-gated via `BridgeCapability.GitOps` with `424 bridge_upgrade_required`), per-sandbox encrypted SSH keys (`/git-credentials/*`, stored write-only in `sandbox_ssh_keys` using ASP.NET Core Data Protection under `<dbDir>/dataprotection-keys/` and synchronized live + on every Start/Rebuild via `SyncSandboxGitCredentialsOperation`, `GIT-003`), classic & workitem-grouped umbrella sessions with worktree binding (`SANDBOX-002` / `WT-004`), full SQLite persistence in `api/data/sandbox.db` (revisions, bridge admin tokens, container logs, sessions + scrollback snapshots with same-ID `POST /sessions/{id}/restart`, persisted worktree metadata, encrypted SSH keys, recent signals, kill switches, and per-session signal policies), `X-Luna-Config-Version` header negotiation, and the host-side Terminal Signal Gatekeeper (`SANDBOX-005`).
- **`manifest.json`**: Orchestrator module manifest (with `useDockerGroup: true`, bus integration, and Kubernetes deployment template).

## Terminal Signal Channel (`SANDBOX-003` – `SANDBOX-006`)

Signals emitted from inside a sandbox container are treated as **untrusted** and strictly enforced as **frontend-only**:

- **Zero Container-to-Host Network Exposure**: `SandboxSignalRelayHostedService` pulls signals outbound from `127.0.0.1:<TerminalPort>/signals/stream` using the container's per-run `LUNA_BRIDGE_ADMIN_TOKEN`.
- **Per-Terminal Bounded Async Queues + Threshold Hard Disconnect**: `TerminalSignalQueueHub` assigns an isolated bounded `Channel<BridgeSignalFrame>` per terminal session; crossing the queue threshold or overflow drop cap immediately disconnects that session's signal intake (discarding backlog and ignoring further events at O(1)) until the user explicitly reconnects it.
- **Pluggable Authorization & Data Filtering Pipeline**: Ordered DI chain of `ISignalAuthorizationStrategy` implementations (`SignalTypeWhitelistStrategy` → `SignalContextAuthorizationStrategy` → `SignalSchemaValidationStrategy` → `SignalDataFilterStrategy`) backed by source-generated `[GeneratedRegex]` classes (`SecretRegexes`, `SignalSanitizationRegexes`, `TerminalInputRegexes`), sensitive-file glob rejection, and host realpath symlink containment.
- **Spam Management & Kill Switches**: Rate limiting, content dedupe, min-interval throttling, latches unlocked only by verified human input (`userInitiated: true` + non-ANSI reply check) or explicit `POST .../signals/ack`, per-session mute/disconnect, and global/workspace kill switches (`PUT /api/sandboxes/signals/kill-switch`, `PUT /api/sandboxes/{workspaceId}/signals/kill-switch`) that tear down the outbound SSE stream immediately.
- **Browser-Only Bus Publication**: Validated envelopes are stamped with `x-luna-origin: "terminal" | "ai-terminal"` and `x-luna-frontend-only: true` and published strictly to `sandbox.signals` (fanned out only to `browser` peers by `OrchestratorBusHub`; banned from backend pods).

## Run & Test Locally

Run via `luna-api-orchestrator` (`npm run stage && ./start-luna.sh`), or standalone:

```bash
dotnet run --project luna/luna-sandbox/api/LunaSandboxApi.csproj
dotnet test luna/luna-sandbox/tests/LunaSandboxApi.Tests.csproj

# Verify Release NativeAOT / trim / single-file analyzers on the bridge
dotnet build luna/luna-sandbox/terminal-bridge/LunaTerminalBridge.csproj -c Release
```
