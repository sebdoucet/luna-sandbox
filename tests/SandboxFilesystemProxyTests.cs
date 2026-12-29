using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;
using LunaSandboxApi.Repositories;
using LunaSandboxApi.Services;
using LunaTerminalBridge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LunaSandboxApi.Tests;

public sealed class SandboxFilesystemProxyTests
{
    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static void RunGit(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("user.name=Luna Test");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("user.email=test@luna.local");
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}\n{stdout}");
        }
    }

    private static (string Root, string WorkspaceDir, string WorktreesDir) CreateMultiRepoFixture()
    {
        var root = Path.Combine(Path.GetTempPath(), $"luna-fs-proxy-test-{Guid.NewGuid():N}");
        var wsDir = Path.Combine(root, "workspace");
        var wtDir = Path.Combine(root, "worktrees");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(wtDir);

        RunGit(wsDir, "init", "-b", "main");
        File.WriteAllText(Path.Combine(wsDir, ".gitignore"), "/custom-apps/*\n");
        File.WriteAllText(Path.Combine(wsDir, "README.md"), "# FS Proxy Hub\nHello NeedleToken here\n");
        RunGit(wsDir, "add", "-A");
        RunGit(wsDir, "commit", "-m", "hub init");

        // Child repo under non-default root folder ("custom-apps") to verify RootFolders fallback!
        var appDir = Path.Combine(wsDir, "custom-apps", "service-a");
        Directory.CreateDirectory(appDir);
        RunGit(appDir, "init", "-b", "main");
        File.WriteAllText(Path.Combine(appDir, "main.cs"), "Console.WriteLine(\"v1\");\n");
        RunGit(appDir, "add", "-A");
        RunGit(appDir, "commit", "-m", "service-a init");

        return (root, wsDir, wtDir);
    }

    private static void TryCleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
    }

    private static async Task<(WebApplication App, int Port)> StartLegacyBridgeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = ["--hostBuilder:reloadConfigOnChange=false"]
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapGet("/health", () => Results.Json(new
        {
            ok = true,
            facet = "antigravity",
            defaultCli = "agy",
            workspaceDir = "/workspace",
            ptySpawnAvailable = true,
            activeSessions = 0,
            signalsSupported = true,
            signalSeq = 0,
            adminAuthEnabled = true
        }));
        app.MapFallback(() => Results.Json(new { error = "Not found" }, statusCode: 404));
        await app.StartAsync();

        var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var port = new Uri(addr).Port;
        return (app, port);
    }

    [Fact]
    public async Task FilesystemProxy_EndToEnd_TreeFileScanSearchGitStatusDiffWatch_AndTokenRecovery()
    {
        var (root, wsDir, wtDir) = CreateMultiRepoFixture();
        try
        {
            const string adminToken = "fs-proxy-secret-token";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken));
            var port = await host.StartAsync();

            var revRepo = new InMemoryRevisionRepo();
            await revRepo.SaveAsync(new SandboxRevisionRecord(
                WorkspaceId: "ws-fs-1",
                WorkspaceName: "FS Test",
                AppliedConfigVersion: 5,
                AiFacet: "antigravity",
                TerminalPort: port,
                ContainerName: "luna-sandbox-ws-fs-1",
                ImageTag: "luna-sandbox-antigravity:ws-fs-1",
                LastBuiltAtUtc: DateTime.UtcNow,
                LastStartedAtUtc: DateTime.UtcNow,
                LastAppliedConfig: new SandboxRuntimeConfig(
                    WorkspaceId: "ws-fs-1",
                    WorkspaceName: "FS Test",
                    LocalPath: wsDir,
                    ConfigVersion: 5,
                    AiFacet: "antigravity",
                    CliInstallCommand: null,
                    Features: new SandboxFeatures(),
                    Proxy: new SandboxProxyConfig(),
                    TerminalPort: port,
                    RootFolders: ["custom-apps"])));

            var runtimeState = new InMemorySandboxRuntimeStateStore();
            // Intentionally set a STALE token first to test 403 Docker token recovery!
            runtimeState.SetBridgeAdminToken("ws-fs-1", "stale-wrong-token");
            var docker = new TokenRecoveryDockerClient(adminToken);
            var bridgeRepo = new TerminalBridgeRepository(new SimpleHttpClientFactory());
            var bridgeClient = new SandboxBridgeClient(revRepo, runtimeState, docker, bridgeRepo);
            var fsService = new SandboxFilesystemService(bridgeClient, bridgeRepo);

            // 1. GET /fs/tree (triggers 403 recovery via docker inspect -> succeeds 200)
            var treeRes = await fsService.GetTreeAsync("ws-fs-1", null, null, 2, false, null, null, true);
            Assert.True(treeRes.IsSuccess);
            Assert.Equal(200, treeRes.Value.StatusCode);
            var treeArr = JsonNode.Parse(treeRes.Value.Json)!.AsArray();
            Assert.Contains(treeArr, n => n!["name"]!.GetValue<string>() == "README.md");
            Assert.Equal(adminToken, runtimeState.GetBridgeAdminToken("ws-fs-1"));

            // 2. GET /fs/file (verifies workspace={wsId} injection)
            var readRes = await fsService.ReadFileAsync("ws-fs-1", "main", "README.md", null);
            Assert.Equal(200, readRes.Value.StatusCode);
            var readJson = JsonNode.Parse(readRes.Value.Json)!.AsObject();
            Assert.Equal("ws-fs-1", readJson["workspace"]!.GetValue<string>());
            Assert.Equal("main", readJson["worktree"]!.GetValue<string>());
            Assert.Contains("NeedleToken", readJson["content"]!.GetValue<string>());

            // 3. PUT /fs/file -> modifies child repo file under custom-apps/service-a
            var writeRes = await fsService.WriteFileAsync(
                "ws-fs-1",
                "main",
                "custom-apps/service-a/main.cs",
                new WriteSandboxFileRequestDto("Console.WriteLine(\"v2-edited\");\n"));
            Assert.Equal(200, writeRes.Value.StatusCode);
            Assert.Equal("ws-fs-1", JsonNode.Parse(writeRes.Value.Json)!["workspace"]!.GetValue<string>());

            // 4. POST /fs/scan
            var scanRes = await fsService.ScanFilesAsync(
                "ws-fs-1",
                "main",
                new ScanSandboxFilesRequestDto(GlobPatterns: ["**/*.md"], CheckPaths: ["custom-apps/service-a/main.cs"]));
            Assert.Equal(200, scanRes.Value.StatusCode);
            var scanJson = JsonNode.Parse(scanRes.Value.Json)!.AsObject();
            Assert.Equal("ws-fs-1", scanJson["workspace"]!.GetValue<string>());
            Assert.Contains(scanJson["existingPaths"]!.AsArray(), p => p!.GetValue<string>() == "custom-apps/service-a/main.cs");

            // 5. GET /fs/search
            var searchRes = await fsService.SearchAsync(
                "ws-fs-1", "main", "v2-edited", false, false, false, null, null, false, null, null, null, 20, 5);
            Assert.Equal(200, searchRes.Value.StatusCode);
            var searchJson = JsonNode.Parse(searchRes.Value.Json)!.AsObject();
            Assert.Equal("ws-fs-1", searchJson["workspace"]!.GetValue<string>());
            Assert.True(searchJson["totalMatches"]!.GetValue<int>() >= 1);

            // 6. GET /fs/git-status with rootFolders omitted -> uses stored RootFolders ("custom-apps") automatically!
            var statusRes = await fsService.GetGitStatusAsync("ws-fs-1", "main", rootFolders: null);
            Assert.Equal(200, statusRes.Value.StatusCode);
            var statusArr = JsonNode.Parse(statusRes.Value.Json)!.AsArray();
            Assert.Contains(statusArr, c => c!["path"]!.GetValue<string>() == "custom-apps/service-a/main.cs");

            // 7. GET /fs/diff
            var diffRes = await fsService.GetDiffAsync("ws-fs-1", "main", "custom-apps/service-a/main.cs");
            Assert.Equal(200, diffRes.Value.StatusCode);
            var diffJson = JsonNode.Parse(diffRes.Value.Json)!.AsObject();
            Assert.True(diffJson["hasChanges"]!.GetValue<bool>());
            Assert.Contains("v2-edited", diffJson["diff"]!.GetValue<string>());

            // 8. GET /fs/watch non-2xx error (unknown worktree) returns 404 JSON, NOT 200 text/event-stream!
            var errCtx = new DefaultHttpContext();
            var errStream = new MemoryStream();
            errCtx.Response.Body = errStream;
            await fsService.ProxyWatchStreamAsync("ws-fs-1", "does-not-exist", null, errCtx, CancellationToken.None);
            Assert.Equal(404, errCtx.Response.StatusCode);
            Assert.StartsWith("application/json", errCtx.Response.ContentType ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            var watchErrBody = Encoding.UTF8.GetString(errStream.ToArray());
            Assert.Equal("worktree_not_found", JsonNode.Parse(watchErrBody)!["code"]!.GetValue<string>());

            // 9. GET /fs/watch valid SSE stream receives ready + changed (or degraded warning) frames and cancels cleanly
            var sseCtx = new DefaultHttpContext();
            var sseBuffer = new SynchronizedMemoryStream();
            sseCtx.Response.Body = sseBuffer;
            using var watchCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var watchTask = fsService.ProxyWatchStreamAsync("ws-fs-1", "main", null, sseCtx, watchCts.Token);
            try
            {
                // Wait for ready frame
                for (var i = 0; i < 40 && !sseBuffer.ReadText().Contains("\"type\":\"ready\"", StringComparison.Ordinal); i++)
                {
                    await Task.Delay(50);
                }
                Assert.Equal(200, sseCtx.Response.StatusCode);
                Assert.Equal("text/event-stream", sseCtx.Response.ContentType);
                Assert.Contains("\"type\":\"ready\"", sseBuffer.ReadText());

                // Trigger a file write to emit a changed event (or observe watch_unavailable warning if host inotify is capped)
                await File.WriteAllTextAsync(Path.Combine(wsDir, "watch-trigger.txt"), "changed!\n");
                for (var i = 0; i < 50
                    && !sseBuffer.ReadText().Contains("watch-trigger.txt", StringComparison.Ordinal)
                    && !sseBuffer.ReadText().Contains("watch_unavailable", StringComparison.Ordinal); i++)
                {
                    await Task.Delay(50);
                }
                var streamed = sseBuffer.ReadText();
                Assert.True(
                    streamed.Contains("watch-trigger.txt", StringComparison.Ordinal)
                    || streamed.Contains("\"code\":\"watch_unavailable\"", StringComparison.Ordinal),
                    $"Expected watch-trigger.txt changed event or watch_unavailable warning, got: {streamed}");
            }
            finally
            {
                watchCts.Cancel();
                await watchTask;
            }
        }
        finally
        {
            TryCleanup(root);
        }
    }

    [Fact]
    public async Task FilesystemProxy_Returns424OnLegacyBridge_And503WhenOffline()
    {
        var (legacyApp, legacyPort) = await StartLegacyBridgeAsync();
        try
        {
            var revRepo = new InMemoryRevisionRepo();
            await revRepo.SaveAsync(new SandboxRevisionRecord(
                WorkspaceId: "ws-legacy",
                WorkspaceName: "Legacy",
                AppliedConfigVersion: 1,
                AiFacet: "antigravity",
                TerminalPort: legacyPort,
                ContainerName: "luna-sandbox-ws-legacy",
                ImageTag: "luna-sandbox-antigravity:ws-legacy",
                LastBuiltAtUtc: DateTime.UtcNow,
                LastStartedAtUtc: DateTime.UtcNow));

            var runtimeState = new InMemorySandboxRuntimeStateStore();
            var docker = new TokenRecoveryDockerClient("any");
            var bridgeRepo = new TerminalBridgeRepository(new SimpleHttpClientFactory());
            var bridgeClient = new SandboxBridgeClient(revRepo, runtimeState, docker, bridgeRepo);
            var fsService = new SandboxFilesystemService(bridgeClient, bridgeRepo);

            // 1. Legacy running bridge -> 424 bridge_upgrade_required on /fs/tree
            var treeRes = await fsService.GetTreeAsync("ws-legacy", "main", null, 2, false, null, null, true);
            Assert.True(treeRes.IsSuccess);
            Assert.Equal(424, treeRes.Value.StatusCode);
            var errObj = JsonNode.Parse(treeRes.Value.Json)!.AsObject();
            Assert.Equal("bridge_upgrade_required", errObj["code"]!.GetValue<string>());
            Assert.Equal("fs", errObj["requiredCapability"]!.GetValue<string>());

            // 2. Legacy running bridge -> 424 on /fs/watch before SSE headers
            var watchCtx = new DefaultHttpContext();
            watchCtx.Response.Body = new MemoryStream();
            var watchResult = await fsService.ProxyWatchStreamAsync("ws-legacy", "main", null, watchCtx, CancellationToken.None);
            var serviceProvider = new ServiceCollection().AddLogging().BuildServiceProvider();
            watchCtx.RequestServices = serviceProvider;
            await watchResult.ExecuteAsync(watchCtx);
            Assert.Equal(424, watchCtx.Response.StatusCode);

            // 3. Defensive 404 disambiguation: legacy 404 without "code" translates to 424
            var disambiguated = await bridgeClient.ToRawJsonOrLegacyUpgradeAsync(
                "ws-legacy",
                legacyPort,
                BridgeCapability.Fs,
                new BridgeHttpResponse(HttpStatusCode.NotFound, "{\"error\":\"Not found\"}"));
            Assert.Equal(424, disambiguated.StatusCode);
            Assert.Equal("bridge_upgrade_required", JsonNode.Parse(disambiguated.Json)!["code"]!.GetValue<string>());

            // 4. Offline / unknown workspace -> 503 sandbox_offline
            var offlineRes = await fsService.GetTreeAsync("ws-stopped", "main", null, 2, false, null, null, true);
            Assert.True(offlineRes.IsSuccess);
            Assert.Equal(503, offlineRes.Value.StatusCode);
            Assert.Equal("sandbox_offline", JsonNode.Parse(offlineRes.Value.Json)!["code"]!.GetValue<string>());
        }
        finally
        {
            await legacyApp.StopAsync();
            await legacyApp.DisposeAsync();
        }
    }

    [Fact]
    public async Task HealthProbe_DoesNotCacheNotOkResponses_RecoversImmediatelyWhenBridgeBecomesReady()
    {
        var ready = false;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = ["--hostBuilder:reloadConfigOnChange=false"]
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapGet("/health", () => Results.Json(new
        {
            ok = ready,
            fsSupported = ready,
            worktreesSupported = ready,
            bridgeVersion = "2.0.0"
        }));
        await app.StartAsync();

        try
        {
            var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            var port = new Uri(addr).Port;

            var revRepo = new InMemoryRevisionRepo();
            await revRepo.SaveAsync(new SandboxRevisionRecord(
                "ws-flip", "Flip", 1, "antigravity", port, "luna-sandbox-ws-flip", "img:flip",
                DateTime.UtcNow, DateTime.UtcNow));

            var bridgeRepo = new TerminalBridgeRepository(new SimpleHttpClientFactory());
            var bridgeClient = new SandboxBridgeClient(revRepo, new InMemorySandboxRuntimeStateStore(), new TokenRecoveryDockerClient("tok"), bridgeRepo);

            var firstCheck = await bridgeClient.CheckCapabilityAsync("ws-flip", BridgeCapability.Fs);
            Assert.True(firstCheck.IsOffline);
            Assert.False(firstCheck.UpgradeRequired);

            // Flip bridge to ready — MUST recover immediately without waiting 30s for cache expiry
            ready = true;
            var secondCheck = await bridgeClient.CheckCapabilityAsync("ws-flip", BridgeCapability.Fs);
            Assert.True(secondCheck.IsSupported);
            Assert.False(secondCheck.IsOffline);
            Assert.False(secondCheck.UpgradeRequired);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private sealed class SynchronizedMemoryStream : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly object _lock = new();

        public string ReadText()
        {
            lock (_lock) return Encoding.UTF8.GetString(_inner.ToArray());
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length { get { lock (_lock) return _inner.Length; } }
        public override long Position { get => Length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_lock) _inner.Write(buffer, offset, count);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_lock) _inner.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TokenRecoveryDockerClient(string token) : IDockerClientRepository
    {
        public string DockerContextRoot => "/tmp";
        public bool HostDirectoryExists(string path) => true;
        public (string BaseDockerfile, string FacetDockerfile) ResolveDockerfiles(string aiFacet) => ("", "");
        public Task<DockerCommandResult> RunAsync(IEnumerable<string> args, Func<string, Task>? onLine = null, CancellationToken ct = default) =>
            Task.FromResult(new DockerCommandResult(0, $"PATH=/usr/bin\nLUNA_BRIDGE_ADMIN_TOKEN={token}\n"));
    }

    private sealed class InMemoryRevisionRepo : ISandboxRevisionRepository
    {
        private readonly Dictionary<string, SandboxRevisionRecord> _map = new(StringComparer.OrdinalIgnoreCase);
        public Task<SandboxRevisionRecord?> GetAsync(string workspaceId, CancellationToken ct = default) =>
            Task.FromResult(_map.GetValueOrDefault(workspaceId));
        public Task<IReadOnlyList<SandboxRevisionRecord>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SandboxRevisionRecord>>(_map.Values.ToList());
        public Task<SandboxRevisionRecord> SaveAsync(SandboxRevisionRecord record, CancellationToken ct = default)
        {
            _map[record.WorkspaceId] = record;
            return Task.FromResult(record);
        }
        public Task UpdateBridgeAdminTokenAsync(string workspaceId, string? token, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateLastLogAsync(string workspaceId, string? log, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> RemoveAsync(string workspaceId, CancellationToken ct = default) => Task.FromResult(_map.Remove(workspaceId));
    }
}
