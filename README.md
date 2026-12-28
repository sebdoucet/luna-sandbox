# `luna-sandbox`

Docker-based AI sandbox manager, HTTP/SSE terminal bridge, and frontend-only Terminal Signal Channel for running AI CLIs (starting with Antigravity CLI) in isolated containers against on-demand mounted workspaces.

## Components

- **`docker/base/Dockerfile`**: Base Linux sandbox image with optional toolchain flags (`ENABLE_GIT`, `ENABLE_NODE`, `ENABLE_DOTNET`, `ENABLE_PYTHON`), `HTTP_PROXY`/`HTTPS_PROXY` support, `terminal-bridge`, and the `/usr/local/bin/luna-signal` CLI.
- **`docker/facets/antigravity/Dockerfile`**: Antigravity CLI (`agy`) facet layered on top of the base image.
- **`docker/facets/generic/Dockerfile`**: Generic facet for custom/future AI CLIs.
- **`terminal-bridge/`**:
  - `LunaTerminalBridge.csproj` (`Program.cs`, `LinuxPtyProcess.cs`, `TerminalBridgeCore.cs`, `TerminalBridgeServer.cs`, `LunaSignalCli.cs`, `SignalCatalog.cs`, `BridgeModels.cs`, `TerminalTextPatterns.cs`): Pure C# **.NET 10 NativeAOT** single binary (`/opt/luna-terminal-bridge/luna-terminal-bridge`) with native Linux PTY allocation/resize (`posix_openpt` + `posix_spawnp` with `POSIX_SPAWN_SETSID` + direct `ioctl(TIOCSWINSZ)` / `SIGWINCH`, zero C helper binaries or FIFOs), source-generated JSON (`BridgeJsonContext`), `[GeneratedRegex]` ANSI/prompt detection, host-vs-container auth split (`LUNA_BRIDGE_ADMIN_TOKEN` guarded admin routes, stripped from spawned PTY environments), ephemeral per-session `LUNA_SESSION_TOKEN`, live PTY `activityState` (`active` / `waiting` / `idle` / `exited`) detection, `GET /sessions/:id/history`, same-ID session restart support, `GET /signals/catalog`, `POST /signals`, resumable `GET /signals/stream` (`Last-Event-ID`), host-pushed `PUT /sessions/:id/signal-gates`, and multi-call symlink `/usr/local/bin/luna-signal` CLI.
  - Because the bridge is a self-contained NativeAOT binary with built-in PTY support, `ENABLE_NODE`, `ENABLE_DOTNET`, `ENABLE_GIT`, and `ENABLE_PYTHON` in `docker/base/Dockerfile` are all genuinely optional.
- **`api/`**: C# .NET 10 Minimal API (`http://localhost:5090`, routing prefix `/api/sandboxes`) managing Docker lifecycle, classic & workitem-grouped umbrella sessions (`SANDBOX-002`), full SQLite persistence in `api/data/sandbox.db` (revisions, bridge admin tokens, container logs, sessions + scrollback snapshots with same-ID `POST /sessions/{id}/restart`, recent signals, kill switches, and per-session signal policies), `X-Luna-Config-Version` header negotiation, and the host-side Terminal Signal Gatekeeper (`SANDBOX-005`).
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
```
