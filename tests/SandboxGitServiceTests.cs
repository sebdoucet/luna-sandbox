using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Luna.NetCore.Bus;
using Luna.NetCore.Pipeline;
using Luna.NetCore.Sqlite;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Extensions;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Pipelines.Operations.BuildSandbox;
using LunaSandboxApi.Pipelines.Operations.Shared;
using LunaSandboxApi.Pipelines.Operations.StartSandbox;
using LunaSandboxApi.Repositories;
using LunaSandboxApi.Services;
using LunaSandboxApi.Signals;
using LunaTerminalBridge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LunaSandboxApi.Tests;

public sealed class SandboxGitServiceTests
{
    private static readonly JsonSerializerOptions CamelJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static string RunProcess(string file, string workingDir, Dictionary<string, string>? env, params string[] args)
    {
        var psi = new ProcessStartInfo(file)
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (env is not null)
        {
            foreach (var (k, v) in env) psi.Environment[k] = v;
        }
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"{file} {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}\n{stdout}");
        }
        return stdout.Trim();
    }

    private static string RunGit(string dir, string homeDir, params string[] args)
    {
        var env = new Dictionary<string, string>
        {
            ["HOME"] = homeDir,
            ["XDG_CONFIG_HOME"] = Path.Combine(homeDir, ".config"),
            ["GIT_CONFIG_GLOBAL"] = Path.Combine(homeDir, ".gitconfig"),
            ["GIT_CONFIG_NOSYSTEM"] = "1"
        };
        var fullArgs = new List<string>
        {
            "-c", "user.name=Fixture Author",
            "-c", "user.email=fixture@luna.local"
        };
        fullArgs.AddRange(args);
        return RunProcess("git", dir, env, [.. fullArgs]);
    }

    private static (string Root, string WorkspaceDir, string WorktreesDir, string HomeDir, string BareOriginDir, string DbPath, string DpKeysDir) CreateFixture()
    {
        var root = Path.Combine(Path.GetTempPath(), $"luna-git-svc-test-{Guid.NewGuid():N}");
        var wsDir = Path.Combine(root, "workspace");
        var wtDir = Path.Combine(root, "worktrees");
        var homeDir = Path.Combine(root, "home");
        var bareOriginDir = Path.Combine(root, "origin-app.git");
        var dbDir = Path.Combine(root, "data");
        var dbPath = Path.Combine(dbDir, "sandbox.db");
        var dpKeysDir = Path.Combine(dbDir, "dataprotection-keys");

        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(wtDir);
        Directory.CreateDirectory(homeDir);
        Directory.CreateDirectory(bareOriginDir);
        Directory.CreateDirectory(dbDir);
        Directory.CreateDirectory(dpKeysDir);

        RunGit(bareOriginDir, homeDir, "init", "--bare", "-b", "main");

        RunGit(wsDir, homeDir, "init", "-b", "main");
        File.WriteAllText(Path.Combine(wsDir, ".gitignore"), "/custom-repos/*\n");
        File.WriteAllText(Path.Combine(wsDir, "README.md"), "# Hub\nline 1\n");
        RunGit(wsDir, homeDir, "add", "-A");
        RunGit(wsDir, homeDir, "commit", "-m", "hub init");

        var appDir = Path.Combine(wsDir, "custom-repos", "app-one");
        Directory.CreateDirectory(appDir);
        RunGit(appDir, homeDir, "init", "-b", "main");
        File.WriteAllText(Path.Combine(appDir, "app.txt"), "line-1\nline-2\n");
        RunGit(appDir, homeDir, "add", "-A");
        RunGit(appDir, homeDir, "commit", "-m", "app-one init");
        RunGit(appDir, homeDir, "remote", "add", "origin", bareOriginDir);
        RunGit(appDir, homeDir, "push", "-u", "origin", "main");

        return (root, wsDir, wtDir, homeDir, bareOriginDir, dbPath, dpKeysDir);
    }

    private static void TryCleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
    }

    private static async Task<SqliteDatabase> CreateReadyDbAsync(string dbPath)
    {
        var connFactory = new SqliteConnectionFactory(Options.Create(new LunaSqliteOptions { DatabasePath = dbPath }));
        var runner = new SqliteMigrationRunner(
            connFactory,
            [
                new SandboxSchemaMigration(),
                new PersistentSandboxStateMigration(),
                new SandboxWorktreesMigration(),
                new SandboxGitCredentialsMigration()
            ],
            [],
            NullLogger<SqliteMigrationRunner>.Instance);
        var db = new SqliteDatabase(connFactory, runner);
        await db.EnsureReadyAsync();
        return db;
    }

    private static ISandboxSshKeyCryptoService CreateCryptoService(string dpKeysDir)
    {
        var services = new ServiceCollection();
        services.AddDataProtection()
            .SetApplicationName("LunaSandboxApi")
            .PersistKeysToFileSystem(new DirectoryInfo(dpKeysDir));
        var sp = services.BuildServiceProvider();
        return new DataProtectionSandboxSshKeyCryptoService(sp.GetRequiredService<IDataProtectionProvider>());
    }

    private static async Task<(WebApplication App, int Port)> StartLegacyBridgeAsync(bool fsSupported, bool worktreesSupported, bool gitOpsSupported)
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
            adminAuthEnabled = true,
            fsSupported,
            worktreesSupported,
            gitOpsSupported,
            bridgeVersion = gitOpsSupported ? "2.1.0" : "2.0.0"
        }));
        app.MapFallback(() => Results.Json(new { error = "Not found" }, statusCode: 404));
        await app.StartAsync();

        var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, new Uri(addr).Port);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 1. Encryption at Rest, Non-Leakage, Keygen, Import & Passphrase Rejection
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SshKeys_EncryptionAtRest_NonLeakage_Validation_AndPassphraseRejection()
    {
        var (root, wsDir, _, _, _, dbPath, dpKeysDir) = CreateFixture();
        try
        {
            var db = await CreateReadyDbAsync(dbPath);
            var revRepo = new SqliteSandboxRevisionRepository(db);
            var sshRepo = new SqliteSandboxSshKeyRepository(db);
            var runtimeState = new SqliteSandboxRuntimeStateStore(revRepo);
            var crypto = CreateCryptoService(dpKeysDir);
            var hostOpts = Options.Create(new SandboxHostOptions
            {
                DatabasePath = dbPath,
                DataProtectionKeysPath = dpKeysDir
            });
            var keygen = new SshKeygenRunner(hostOpts);
            var bridgeClient = new SandboxBridgeClient(
                revRepo,
                runtimeState,
                new StubDockerClient("stopped|1"),
                new TerminalBridgeRepository(new SimpleHttpClientFactory()));
            var bus = new RecordingBusClient();

            var svc = new SandboxGitCredentialsService(
                revRepo,
                sshRepo,
                crypto,
                keygen,
                bridgeClient,
                bus,
                NullLogger<SandboxGitCredentialsService>.Instance);

            // 1. Generate ed25519 keypair
            var genRes = await svc.GenerateSshKeyAsync(
                "ws-sec-1",
                new GenerateSandboxSshKeyRequestDto(StrictHostKeyChecking: "accept-new", Comment: "luna-sec-test"));
            Assert.True(genRes.IsSuccess);
            var genDto = genRes.Value!;
            Assert.True(genDto.Configured);
            Assert.Equal("ED25519", genDto.Algorithm);
            Assert.StartsWith("SHA256:", genDto.Fingerprint);
            Assert.StartsWith("ssh-ed25519 ", genDto.PublicKey);
            Assert.Contains("luna-sec-test", genDto.PublicKey);

            // Verify zero files left behind in .ssh-keygen-work/
            var workDir = Path.Combine(Path.GetDirectoryName(dbPath)!, ".ssh-keygen-work");
            if (Directory.Exists(workDir))
            {
                Assert.Empty(Directory.GetFileSystemEntries(workDir));
            }

            // Inspect raw SQLite column to prove private key is encrypted (never plaintext)
            var rawProtected = await db.QuerySingleOrDefaultAsync(
                "SELECT protected_private_key FROM sandbox_ssh_keys WHERE workspace_id = 'ws-sec-1';",
                r => r.GetString(0));
            Assert.NotNull(rawProtected);
            Assert.DoesNotContain("BEGIN OPENSSH PRIVATE KEY", rawProtected!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("BEGIN RSA PRIVATE KEY", rawProtected!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("BEGIN PRIVATE KEY", rawProtected!, StringComparison.OrdinalIgnoreCase);

            // Unprotecting recovers a valid OpenSSH private key
            var decrypted = crypto.Unprotect(rawProtected!);
            Assert.Contains("-----BEGIN OPENSSH PRIVATE KEY-----", decrypted, StringComparison.Ordinal);

            // Serialize GET & Generate responses and assert zero private key leakage
            var getRes = await svc.GetCredentialsAsync("ws-sec-1");
            Assert.True(getRes.IsSuccess);
            var genJson = JsonSerializer.Serialize(genDto, CamelJson);
            var getJson = JsonSerializer.Serialize(getRes.Value!, CamelJson);
            foreach (var json in new[] { genJson, getJson })
            {
                Assert.Contains("publicKey", json);
                Assert.Contains("fingerprint", json);
                Assert.Contains("algorithm", json);
                Assert.DoesNotContain("PRIVATE KEY", json, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(rawProtected!, json, StringComparison.Ordinal);
                Assert.DoesNotContain(decrypted, json, StringComparison.Ordinal);
            }

            // 2. Import valid unencrypted ed25519 key -> derives matching public key & fingerprint
            var extKeyDir = Path.Combine(root, "ext-keys");
            Directory.CreateDirectory(extKeyDir);
            var extPlainPath = Path.Combine(extKeyDir, "ext_ed25519");
            RunProcess("ssh-keygen", extKeyDir, null, "-t", "ed25519", "-N", "", "-C", "imported-key", "-f", extPlainPath);
            var extPrivPem = await File.ReadAllTextAsync(extPlainPath);
            var extPubText = (await File.ReadAllTextAsync(extPlainPath + ".pub")).Trim();
            var extFpLine = RunProcess("ssh-keygen", extKeyDir, null, "-l", "-E", "sha256", "-f", extPlainPath + ".pub");
            var expectedFp = extFpLine.Split(' ', StringSplitOptions.RemoveEmptyEntries).First(t => t.StartsWith("SHA256:", StringComparison.Ordinal));

            var importRes = await svc.ImportSshKeyAsync(
                "ws-sec-1",
                new ImportSandboxSshKeyRequestDto(extPrivPem, StrictHostKeyChecking: "yes"));
            Assert.True(importRes.IsSuccess);
            Assert.Equal("ED25519", importRes.Value!.Algorithm);
            Assert.Equal(expectedFp, importRes.Value.Fingerprint);
            // ssh-keygen -y omits comment; compare type + key blob
            var expectedBlob = string.Join(' ', extPubText.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2));
            Assert.StartsWith(expectedBlob, importRes.Value.PublicKey);
            Assert.Equal("yes", importRes.Value.StrictHostKeyChecking);

            var importJson = JsonSerializer.Serialize(importRes.Value, CamelJson);
            Assert.DoesNotContain("PRIVATE KEY", importJson, StringComparison.OrdinalIgnoreCase);

            var rawProtectedAfterImport = await db.QuerySingleOrDefaultAsync(
                "SELECT protected_private_key FROM sandbox_ssh_keys WHERE workspace_id = 'ws-sec-1';",
                r => r.GetString(0));
            Assert.NotNull(rawProtectedAfterImport);
            Assert.DoesNotContain("BEGIN OPENSSH PRIVATE KEY", rawProtectedAfterImport!, StringComparison.OrdinalIgnoreCase);

            // 3. Reject malformed/corrupt PEM with 400 ssh_key_invalid_format
            var malformedRes = await svc.ImportSshKeyAsync(
                "ws-sec-1",
                new ImportSandboxSshKeyRequestDto("-----BEGIN OPENSSH PRIVATE KEY-----\nnot-valid-base64!!!\n-----END OPENSSH PRIVATE KEY-----\n"));
            Assert.False(malformedRes.IsSuccess);
            Assert.Equal(400, malformedRes.Error!.Value.StatusCode);
            Assert.Equal("ssh_key_invalid_format", malformedRes.Error.Value.Code);

            // 4. Reject passphrase-encrypted OpenSSH private key immediately with 400 ssh_key_passphrase_unsupported
            var encKeyPath = Path.Combine(extKeyDir, "enc_ed25519");
            RunProcess("ssh-keygen", extKeyDir, null, "-t", "ed25519", "-N", "super-secret-passphrase", "-C", "enc-key", "-f", encKeyPath);
            var encPrivPem = await File.ReadAllTextAsync(encKeyPath);

            var sw = Stopwatch.StartNew();
            var passRes = await svc.ImportSshKeyAsync("ws-sec-1", new ImportSandboxSshKeyRequestDto(encPrivPem));
            sw.Stop();
            Assert.False(passRes.IsSuccess);
            Assert.Equal(400, passRes.Error!.Value.StatusCode);
            Assert.Equal("ssh_key_passphrase_unsupported", passRes.Error.Value.Code);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Passphrase rejection took too long: {sw.Elapsed}");

            // 4b. Reject PEM encrypted headers and reversed BEGIN/END markers upfront
            var pkcs8EncRes = await svc.ImportSshKeyAsync(
                "ws-sec-1",
                new ImportSandboxSshKeyRequestDto("-----BEGIN ENCRYPTED PRIVATE KEY-----\nAAAA\n-----END ENCRYPTED PRIVATE KEY-----\n"));
            Assert.False(pkcs8EncRes.IsSuccess);
            Assert.Equal(400, pkcs8EncRes.Error!.Value.StatusCode);
            Assert.Equal("ssh_key_passphrase_unsupported", pkcs8EncRes.Error.Value.Code);

            var legacyPemEncRes = await svc.ImportSshKeyAsync(
                "ws-sec-1",
                new ImportSandboxSshKeyRequestDto("-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: AES-128-CBC,00\n\nAAAA\n-----END RSA PRIVATE KEY-----\n"));
            Assert.False(legacyPemEncRes.IsSuccess);
            Assert.Equal(400, legacyPemEncRes.Error!.Value.StatusCode);
            Assert.Equal("ssh_key_passphrase_unsupported", legacyPemEncRes.Error.Value.Code);

            var reversedMarkersRes = await svc.ImportSshKeyAsync(
                "ws-sec-1",
                new ImportSandboxSshKeyRequestDto("-----END OPENSSH PRIVATE KEY-----\n-----BEGIN OPENSSH PRIVATE KEY-----\n"));
            Assert.False(reversedMarkersRes.IsSuccess);
            Assert.Equal(400, reversedMarkersRes.Error!.Value.StatusCode);
            Assert.Equal("ssh_key_invalid_format", reversedMarkersRes.Error.Value.Code);

            // 5. Reject invalid strictHostKeyChecking ("no"), control-char comments, and invalid userName / userEmail
            var badHostKeyRes = await svc.GenerateSshKeyAsync("ws-sec-1", new GenerateSandboxSshKeyRequestDto(StrictHostKeyChecking: "no"));
            Assert.False(badHostKeyRes.IsSuccess);
            Assert.Equal(400, badHostKeyRes.Error!.Value.StatusCode);

            var badCommentRes = await svc.GenerateSshKeyAsync("ws-sec-1", new GenerateSandboxSshKeyRequestDto(Comment: "\n\r"));
            Assert.False(badCommentRes.IsSuccess);
            Assert.Equal(400, badCommentRes.Error!.Value.StatusCode);

            var badNameRes = await svc.UpdateIdentityAsync("ws-sec-1", new UpdateSandboxGitIdentityRequestDto(UserName: "Alice\nEvil", UserEmail: "alice@example.com"));
            Assert.False(badNameRes.IsSuccess);
            Assert.Equal(400, badNameRes.Error!.Value.StatusCode);

            var badEmailRes = await svc.UpdateIdentityAsync("ws-sec-1", new UpdateSandboxGitIdentityRequestDto(UserName: "Alice", UserEmail: "bad email@example.com"));
            Assert.False(badEmailRes.IsSuccess);
            Assert.Equal(400, badEmailRes.Error!.Value.StatusCode);

            var dotLocalEmailRes = await svc.UpdateIdentityAsync("ws-sec-1", new UpdateSandboxGitIdentityRequestDto(UserName: "Alice", UserEmail: ".alice@example.com"));
            Assert.False(dotLocalEmailRes.IsSuccess);
            Assert.Equal(400, dotLocalEmailRes.Error!.Value.StatusCode);

            // 6. Missing ssh-keygen binary returns 503 ssh_keygen_unavailable
            var missingKeygen = new SshKeygenRunner(Options.Create(new SandboxHostOptions
            {
                DatabasePath = dbPath,
                SshKeygenExecutable = "definitely-nonexistent-ssh-keygen-binary-xyz"
            }));
            var missingRes = await missingKeygen.GenerateEd25519Async("test");
            Assert.False(missingRes.IsSuccess);
            Assert.Equal(503, missingRes.Error!.Value.StatusCode);
            Assert.Equal("ssh_keygen_unavailable", missingRes.Error.Value.Code);
        }
        finally
        {
            TryCleanup(root);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. Live Credentials Sync, Git Proxy, Scoped Diff & Bus Events (v2.1.0)
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task LiveCredentials_GitProxy_ScopedDiff_AndBusEvents_EndToEnd()
    {
        var (root, wsDir, wtDir, homeDir, bareOriginDir, dbPath, dpKeysDir) = CreateFixture();
        try
        {
            const string adminToken = "git-svc-e2e-token";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                HomeDir: homeDir,
                AdminToken: adminToken));
            var port = await host.StartAsync();

            var db = await CreateReadyDbAsync(dbPath);
            var revRepo = new SqliteSandboxRevisionRepository(db);
            var sshRepo = new SqliteSandboxSshKeyRepository(db);
            var runtimeState = new SqliteSandboxRuntimeStateStore(revRepo);
            var bridgeRepo = new TerminalBridgeRepository(new SimpleHttpClientFactory());
            var docker = new StubDockerClient("running|5");
            var bridgeClient = new SandboxBridgeClient(revRepo, runtimeState, docker, bridgeRepo);
            var crypto = CreateCryptoService(dpKeysDir);
            var keygen = new SshKeygenRunner(Options.Create(new SandboxHostOptions
            {
                DatabasePath = dbPath,
                DataProtectionKeysPath = dpKeysDir
            }));
            var bus = new RecordingBusClient();

            await revRepo.SaveAsync(new SandboxRevisionRecord(
                WorkspaceId: "ws-git-1",
                WorkspaceName: "Git E2E",
                AppliedConfigVersion: 5,
                AiFacet: "antigravity",
                TerminalPort: port,
                ContainerName: "luna-sandbox-ws-git-1",
                ImageTag: "luna-sandbox-antigravity:ws-git-1",
                LastBuiltAtUtc: DateTime.UtcNow,
                LastStartedAtUtc: DateTime.UtcNow,
                LastAppliedConfig: new SandboxRuntimeConfig(
                    WorkspaceId: "ws-git-1",
                    WorkspaceName: "Git E2E",
                    LocalPath: wsDir,
                    ConfigVersion: 5,
                    AiFacet: "antigravity",
                    CliInstallCommand: null,
                    Features: new SandboxFeatures(),
                    Proxy: new SandboxProxyConfig(),
                    TerminalPort: port,
                    RootFolders: ["custom-repos"]),
                BridgeAdminToken: adminToken));

            var credsSvc = new SandboxGitCredentialsService(
                revRepo, sshRepo, crypto, keygen, bridgeClient, bus, NullLogger<SandboxGitCredentialsService>.Instance);
            var gitSvc = new SandboxGitService(bridgeClient, bus, NullLogger<SandboxGitService>.Instance);
            var fsSvc = new SandboxFilesystemService(bridgeClient, bridgeRepo);

            // 1. PUT /git-credentials/identity updates LastAppliedConfig.Git WITHOUT bumping AppliedConfigVersion & writes .gitconfig live
            var idRes = await credsSvc.UpdateIdentityAsync("ws-git-1", new UpdateSandboxGitIdentityRequestDto(
                UserName: "Luna Dev",
                UserEmail: "dev@luna.local"));
            Assert.True(idRes.IsSuccess);
            Assert.True(idRes.Value!.SyncedToRunningContainer);
            Assert.Equal("Luna Dev", idRes.Value.UserName);
            Assert.Equal("dev@luna.local", idRes.Value.UserEmail);

            var revAfterId = await revRepo.GetAsync("ws-git-1");
            Assert.Equal(5, revAfterId!.AppliedConfigVersion); // Must NOT bump AppliedConfigVersion
            Assert.Equal("Luna Dev", revAfterId.LastAppliedConfig?.Git?.UserName);

            var gitConfigContent = await File.ReadAllTextAsync(Path.Combine(homeDir, ".gitconfig"));
            Assert.Contains("Luna Dev", gitConfigContent);
            Assert.Contains("dev@luna.local", gitConfigContent);
            Assert.Contains(bus.Published, e =>
                e.Exchange == LunaBusExchanges.ShellEvents
                && e.RoutingKey == "sandbox.git.credentials.updated"
                && e.WorkspaceIdHeader == "ws-git-1");

            // 2. POST /git-credentials/ssh-key/generate installs .ssh/id_ed25519 (0600) live
            bus.Published.Clear();
            var genRes = await credsSvc.GenerateSshKeyAsync("ws-git-1", new GenerateSandboxSshKeyRequestDto(StrictHostKeyChecking: "accept-new"));
            Assert.True(genRes.IsSuccess);
            Assert.True(genRes.Value!.SyncedToRunningContainer);
            var keyFile = Path.Combine(homeDir, ".ssh", "id_ed25519");
            Assert.True(File.Exists(keyFile));
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(keyFile);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }
            Assert.Contains(bus.Published, e => e.RoutingKey == "sandbox.git.credentials.updated");

            // 2b. PUT /git-credentials/identity toggling sshMode -> "none" removes key live, toggling back re-installs with updated policy
            var toggleOffRes = await credsSvc.UpdateIdentityAsync("ws-git-1", new UpdateSandboxGitIdentityRequestDto(
                UserName: "Luna Dev",
                UserEmail: "dev@luna.local",
                SshMode: SandboxSshModes.None));
            Assert.True(toggleOffRes.IsSuccess);
            Assert.True(toggleOffRes.Value!.SyncedToRunningContainer);
            Assert.Equal(SandboxSshModes.None, toggleOffRes.Value.SshMode);
            Assert.False(File.Exists(keyFile));

            var toggleOnRes = await credsSvc.UpdateIdentityAsync("ws-git-1", new UpdateSandboxGitIdentityRequestDto(
                UserName: "Luna Dev",
                UserEmail: "dev@luna.local",
                SshMode: SandboxSshModes.ContainerKey,
                StrictHostKeyChecking: SandboxSshHostKeyPolicies.Yes));
            Assert.True(toggleOnRes.IsSuccess);
            Assert.True(toggleOnRes.Value!.SyncedToRunningContainer);
            Assert.Equal(SandboxSshHostKeyPolicies.Yes, toggleOnRes.Value.StrictHostKeyChecking);
            Assert.True(File.Exists(keyFile));
            Assert.Contains("StrictHostKeyChecking yes", await File.ReadAllTextAsync(Path.Combine(homeDir, ".ssh", "config")));

            // 3. DELETE /git-credentials/ssh-key removes key from DB and container live
            var delRes = await credsSvc.DeleteSshKeyAsync("ws-git-1");
            Assert.True(delRes.IsSuccess);
            Assert.False(delRes.Value!.Configured);
            Assert.True(delRes.Value.SyncedToRunningContainer);
            Assert.False(File.Exists(keyFile));

            // 4. POST /git-credentials/ssh-test proxies to bridge (with invalid host returns bridge 400 cleanly)
            var sshTestBad = await credsSvc.TestSshConnectionAsync("ws-git-1", new TestSandboxSshRequestDto(Host: "bad host!", Port: 22));
            Assert.True(sshTestBad.IsSuccess);
            Assert.Equal(400, sshTestBad.Value.StatusCode);

            // 5. Git summary discovers child repo via stored RootFolders ("custom-repos")
            var summaryRes = await gitSvc.GetSummaryAsync("ws-git-1", "main", rootFolders: null);
            Assert.True(summaryRes.IsSuccess);
            Assert.Equal(200, summaryRes.Value.StatusCode);
            var summaryJson = JsonNode.Parse(summaryRes.Value.Json)!.AsObject();
            var reposArr = summaryJson["repos"]!.AsArray();
            Assert.Contains(reposArr, r => r!["repoPath"]!.GetValue<string>() == "custom-repos/app-one");

            // 6. Modify file in custom-repos/app-one, stage partial, edit again -> verify scoped /fs/diff?scope=staged|unstaged|all
            var appFile = Path.Combine(wsDir, "custom-repos", "app-one", "app.txt");
            await File.WriteAllTextAsync(appFile, "line-1\nline-2-staged\n");

            bus.Published.Clear();
            var stageRes = await gitSvc.StageAsync("ws-git-1", "main", new SandboxGitStageRequestDto("custom-repos/app-one", Paths: ["app.txt"]));
            Assert.Equal(200, stageRes.Value.StatusCode);
            Assert.Contains(bus.Published, e => e.RoutingKey == "sandbox.git.staged" && e.WorkspaceIdHeader == "ws-git-1");

            // Edit working tree again so staged and unstaged diffs differ
            await File.WriteAllTextAsync(appFile, "line-1\nline-2-staged\nline-3-unstaged\n");

            var stagedDiff = await fsSvc.GetDiffAsync("ws-git-1", "main", "custom-repos/app-one/app.txt", scope: "staged");
            var unstagedDiff = await fsSvc.GetDiffAsync("ws-git-1", "main", "custom-repos/app-one/app.txt", scope: "unstaged");
            var allDiff = await fsSvc.GetDiffAsync("ws-git-1", "main", "custom-repos/app-one/app.txt", scope: "all");

            Assert.Equal(200, stagedDiff.Value.StatusCode);
            Assert.Equal(200, unstagedDiff.Value.StatusCode);
            Assert.Equal(200, allDiff.Value.StatusCode);

            var stagedJson = JsonNode.Parse(stagedDiff.Value.Json)!.AsObject();
            var unstagedJson = JsonNode.Parse(unstagedDiff.Value.Json)!.AsObject();
            Assert.Equal("staged", stagedJson["scope"]!.GetValue<string>());
            Assert.Equal("unstaged", unstagedJson["scope"]!.GetValue<string>());
            Assert.Contains("line-2-staged", stagedJson["diff"]!.GetValue<string>());
            Assert.DoesNotContain("line-3-unstaged", stagedJson["diff"]!.GetValue<string>());
            Assert.Contains("line-3-unstaged", unstagedJson["diff"]!.GetValue<string>());

            // 7. Unstage emits sandbox.git.staged (unstage); commit when nothing staged returns 409 & emits NO bus event
            bus.Published.Clear();
            var unstageRes = await gitSvc.UnstageAsync("ws-git-1", "main", new SandboxGitStageRequestDto("custom-repos/app-one", All: true));
            Assert.Equal(200, unstageRes.Value.StatusCode);
            Assert.Contains(bus.Published, e => e.RoutingKey == "sandbox.git.staged");

            bus.Published.Clear();
            var emptyCommitRes = await gitSvc.CommitAsync("ws-git-1", "main", new SandboxGitCommitRequestDto("custom-repos/app-one", "should fail"));
            Assert.Equal(409, emptyCommitRes.Value.StatusCode);
            Assert.Equal("nothing_staged", JsonNode.Parse(emptyCommitRes.Value.Json)!["code"]!.GetValue<string>());
            Assert.Empty(bus.Published); // No bus event on 409!

            // 8. Stage all -> Commit -> Fetch -> Push -> Rebase
            await gitSvc.StageAsync("ws-git-1", "main", new SandboxGitStageRequestDto("custom-repos/app-one", All: true));

            bus.Published.Clear();
            var commitRes = await gitSvc.CommitAsync("ws-git-1", "main", new SandboxGitCommitRequestDto("custom-repos/app-one", "feat: add staged and unstaged lines"));
            Assert.Equal(200, commitRes.Value.StatusCode);
            Assert.Contains(bus.Published, e => e.RoutingKey == "sandbox.git.committed" && e.WorkspaceIdHeader == "ws-git-1");

            bus.Published.Clear();
            var pushRes = await gitSvc.PushAsync("ws-git-1", "main", new SandboxGitPushRequestDto("custom-repos/app-one", Remote: "origin"));
            Assert.Equal(200, pushRes.Value.StatusCode);
            Assert.Contains(bus.Published, e => e.RoutingKey == "sandbox.git.pushed" && e.WorkspaceIdHeader == "ws-git-1");

            // Advance remote from a separate clone so fetch + rebase has a real upstream commit
            var peerDir = Path.Combine(root, "peer-clone");
            RunGit(root, homeDir, "clone", bareOriginDir, peerDir);
            File.WriteAllText(Path.Combine(peerDir, "remote.txt"), "from remote\n");
            RunGit(peerDir, homeDir, "add", "-A");
            RunGit(peerDir, homeDir, "commit", "-m", "remote commit");
            RunGit(peerDir, homeDir, "push", "origin", "main");

            // Also create a non-conflicting local commit
            File.WriteAllText(Path.Combine(wsDir, "custom-repos", "app-one", "local.txt"), "from local\n");
            await gitSvc.StageAsync("ws-git-1", "main", new SandboxGitStageRequestDto("custom-repos/app-one", All: true));
            await gitSvc.CommitAsync("ws-git-1", "main", new SandboxGitCommitRequestDto("custom-repos/app-one", "local commit"));

            bus.Published.Clear();
            var fetchRes = await gitSvc.FetchAsync("ws-git-1", "main", new SandboxGitFetchRequestDto("custom-repos/app-one", Remote: "origin", Prune: true));
            Assert.Equal(200, fetchRes.Value.StatusCode);
            Assert.Contains(bus.Published, e => e.RoutingKey == "sandbox.git.fetched" && e.WorkspaceIdHeader == "ws-git-1");

            bus.Published.Clear();
            var rebaseRes = await gitSvc.RebaseAsync("ws-git-1", "main", new SandboxGitRebaseRequestDto("custom-repos/app-one", TargetRef: "origin/main"));
            Assert.Equal(200, rebaseRes.Value.StatusCode);
            Assert.Contains(bus.Published, e => e.RoutingKey == "sandbox.git.rebased" && e.WorkspaceIdHeader == "ws-git-1");

            // Verify rebase on nonexistent targetRef returns 409 and emits NO bus event
            bus.Published.Clear();
            var badRebase = await gitSvc.RebaseAsync("ws-git-1", "main", new SandboxGitRebaseRequestDto("custom-repos/app-one", TargetRef: "origin/does-not-exist"));
            Assert.Equal(409, badRebase.Value.StatusCode);
            Assert.Empty(bus.Published);
        }
        finally
        {
            TryCleanup(root);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. Legacy Bridge Capability Gating (424) & Offline Sandbox (503)
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task LegacyBridge_Returns424BridgeUpgradeRequired_AndOfflineReturns503()
    {
        var (root, wsDir, _, _, _, dbPath, dpKeysDir) = CreateFixture();
        var (legacyApp, legacyPort) = await StartLegacyBridgeAsync(fsSupported: true, worktreesSupported: true, gitOpsSupported: false);
        try
        {
            var db = await CreateReadyDbAsync(dbPath);
            var revRepo = new SqliteSandboxRevisionRepository(db);
            var sessRepo = new SqliteSandboxSessionRepository(db);
            var wtRepo = new SqliteSandboxWorktreeRepository(db);
            var sshRepo = new SqliteSandboxSshKeyRepository(db);
            var runtimeState = new SqliteSandboxRuntimeStateStore(revRepo);
            var bridgeRepo = new TerminalBridgeRepository(new SimpleHttpClientFactory());
            var docker = new StubDockerClient("running|3");
            var bridgeClient = new SandboxBridgeClient(revRepo, runtimeState, docker, bridgeRepo);
            var crypto = CreateCryptoService(dpKeysDir);
            var keygen = new SshKeygenRunner(Options.Create(new SandboxHostOptions { DatabasePath = dbPath }));
            var bus = new RecordingBusClient();

            await revRepo.SaveAsync(new SandboxRevisionRecord(
                WorkspaceId: "ws-legacy-git",
                WorkspaceName: "Legacy Git",
                AppliedConfigVersion: 3,
                AiFacet: "antigravity",
                TerminalPort: legacyPort,
                ContainerName: "luna-sandbox-ws-legacy-git",
                ImageTag: "luna-sandbox-antigravity:ws-legacy-git",
                LastBuiltAtUtc: DateTime.UtcNow,
                LastStartedAtUtc: DateTime.UtcNow,
                BridgeAdminToken: "tok"));

            var sigOpts = Options.Create(new SandboxSignalOptions());
            var mgr = new SandboxManagerService(
                revRepo,
                sessRepo,
                wtRepo,
                docker,
                runtimeState,
                bridgeClient,
                new NoopSignalRelay(),
                new SandboxSignalSpamManager(sigOpts, new SqliteSandboxSignalPolicyRepository(db)),
                new SqliteSandboxSignalStore(db, sigOpts),
                new NoopPipeline<BuildSandboxBag>(),
                new NoopPipeline<StartSandboxBag>(),
                new NoopPipeline<RebuildSandboxBag>(),
                sshRepo);

            // Status reports gitOpsSupported == false and bridgeUpgradeRequired == true
            var statusRes = await mgr.GetStatusAsync("ws-legacy-git");
            Assert.True(statusRes.IsSuccess);
            Assert.True(statusRes.Value!.FsSupported);
            Assert.True(statusRes.Value.WorktreesSupported);
            Assert.False(statusRes.Value.GitOpsSupported);
            Assert.True(statusRes.Value.BridgeUpgradeRequired);

            var gitSvc = new SandboxGitService(bridgeClient, bus, NullLogger<SandboxGitService>.Instance);
            var credsSvc = new SandboxGitCredentialsService(
                revRepo, sshRepo, crypto, keygen, bridgeClient, bus, NullLogger<SandboxGitCredentialsService>.Instance);

            // /worktrees/main/git/summary -> 424 bridge_upgrade_required (git-ops)
            var legacySummary = await gitSvc.GetSummaryAsync("ws-legacy-git", "main", null);
            Assert.Equal(424, legacySummary.Value.StatusCode);
            var legacyJson = JsonNode.Parse(legacySummary.Value.Json)!.AsObject();
            Assert.Equal("bridge_upgrade_required", legacyJson["code"]!.GetValue<string>());
            Assert.Equal("git-ops", legacyJson["requiredCapability"]!.GetValue<string>());

            // /git-credentials/ssh-test -> 424 bridge_upgrade_required (git-ops)
            var legacySshTest = await credsSvc.TestSshConnectionAsync("ws-legacy-git", null);
            Assert.Equal(424, legacySshTest.Value.StatusCode);
            var legacyTestJson = JsonNode.Parse(legacySshTest.Value.Json)!.AsObject();
            Assert.Equal("bridge_upgrade_required", legacyTestJson["code"]!.GetValue<string>());
            Assert.Equal("git-ops", legacyTestJson["requiredCapability"]!.GetValue<string>());

            // Offline workspace -> 503 sandbox_offline
            var offlineSummary = await gitSvc.GetSummaryAsync("ws-not-running", "main", null);
            Assert.Equal(503, offlineSummary.Value.StatusCode);
            Assert.Equal("sandbox_offline", JsonNode.Parse(offlineSummary.Value.Json)!["code"]!.GetValue<string>());

            var offlineSshTest = await credsSvc.TestSshConnectionAsync("ws-not-running", null);
            Assert.Equal(503, offlineSshTest.Value.StatusCode);
            Assert.Equal("sandbox_offline", JsonNode.Parse(offlineSshTest.Value.Json)!["code"]!.GetValue<string>());
        }
        finally
        {
            await legacyApp.StopAsync();
            await legacyApp.DisposeAsync();
            TryCleanup(root);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 4. Startup Synchronization (SyncSandboxGitCredentialsOperation) & Start Config Git Fallback
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SyncSandboxGitCredentialsOperation_SyncsOnStart_SkipsWhenSshModeNone_AndNeverFailsOnLegacyOrUnreachable()
    {
        var (root, wsDir, wtDir, homeDir, _, dbPath, dpKeysDir) = CreateFixture();
        var (legacyApp, legacyPort) = await StartLegacyBridgeAsync(fsSupported: true, worktreesSupported: true, gitOpsSupported: false);
        try
        {
            const string adminToken = "startup-sync-token";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                HomeDir: homeDir,
                AdminToken: adminToken));
            var port = await host.StartAsync();

            var db = await CreateReadyDbAsync(dbPath);
            var revRepo = new SqliteSandboxRevisionRepository(db);
            var sshRepo = new SqliteSandboxSshKeyRepository(db);
            var runtimeState = new SqliteSandboxRuntimeStateStore(revRepo);
            runtimeState.SetBridgeAdminToken("ws-sync-1", adminToken);
            var bridgeRepo = new TerminalBridgeRepository(new SimpleHttpClientFactory());
            var docker = new StubDockerClient("running|1");
            var bridgeClient = new SandboxBridgeClient(revRepo, runtimeState, docker, bridgeRepo);
            var crypto = CreateCryptoService(dpKeysDir);
            var keygen = new SshKeygenRunner(Options.Create(new SandboxHostOptions { DatabasePath = dbPath }));

            // Generate and persist encrypted key directly
            var gen = await keygen.GenerateEd25519Async("startup-sync");
            Assert.True(gen.IsSuccess);
            await sshRepo.UpsertAsync(new SandboxSshKeyRecord(
                WorkspaceId: "ws-sync-1",
                SshMode: SandboxSshModes.ContainerKey,
                Algorithm: gen.Value!.Algorithm,
                Fingerprint: gen.Value.Fingerprint,
                PublicKey: gen.Value.PublicKey,
                ProtectedPrivateKey: crypto.Protect(gen.Value.PrivateKeyPem),
                StrictHostKeyChecking: SandboxSshHostKeyPolicies.Yes,
                CreatedAtUtc: DateTime.UtcNow.ToString("O"),
                UpdatedAtUtc: DateTime.UtcNow.ToString("O")));

            var op = new SyncSandboxGitCredentialsOperation(
                sshRepo,
                crypto,
                bridgeClient,
                NullLogger<SyncSandboxGitCredentialsOperation>.Instance,
                maxWait: TimeSpan.FromSeconds(2),
                pollInterval: TimeSpan.FromMilliseconds(50));

            // 1. Syncs both Git identity and decrypted SSH key into running v2.1.0 bridge
            var outputs = new List<string>();
            var bag1 = new StartSandboxBag("ws-sync-1", onOutput: line => { outputs.Add(line); return Task.CompletedTask; })
            {
                NormalizedConfig = new SandboxRuntimeConfig(
                    WorkspaceId: "ws-sync-1",
                    WorkspaceName: "Sync 1",
                    LocalPath: wsDir,
                    ConfigVersion: 1,
                    AiFacet: "generic",
                    CliInstallCommand: null,
                    Features: new SandboxFeatures(),
                    Proxy: new SandboxProxyConfig(),
                    TerminalPort: port,
                    Git: new SandboxGitConfig("Startup User", "startup@luna.local", SandboxSshModes.ContainerKey, SandboxSshHostKeyPolicies.Yes))
            };
            var ctx1 = new PipelineContext<StartSandboxBag>("StartSandbox", bag1, CancellationToken.None);
            await op.ExecuteAsync(ctx1);

            Assert.Null(ctx1.Error);
            Assert.False(ctx1.IsAborted);
            Assert.Contains("=== Synced Git credentials into sandbox ===", outputs);
            var gitCfg = await File.ReadAllTextAsync(Path.Combine(homeDir, ".gitconfig"));
            Assert.Contains("Startup User", gitCfg);
            Assert.Contains("startup@luna.local", gitCfg);
            var sshKeyPath = Path.Combine(homeDir, ".ssh", "id_ed25519");
            var sshConfigPath = Path.Combine(homeDir, ".ssh", "config");
            Assert.True(File.Exists(sshKeyPath));
            Assert.Contains("StrictHostKeyChecking yes", await File.ReadAllTextAsync(sshConfigPath));

            // 1b. cfg.Git.StrictHostKeyChecking override takes precedence over stale storedKey.StrictHostKeyChecking
            var bagOverridePolicy = new StartSandboxBag("ws-sync-1")
            {
                NormalizedConfig = bag1.NormalizedConfig with
                {
                    Git = new SandboxGitConfig("Startup User", "startup@luna.local", SandboxSshModes.ContainerKey, SandboxSshHostKeyPolicies.AcceptNew)
                }
            };
            var ctxOverridePolicy = new PipelineContext<StartSandboxBag>("StartSandbox", bagOverridePolicy, CancellationToken.None);
            await op.ExecuteAsync(ctxOverridePolicy);
            Assert.Null(ctxOverridePolicy.Error);
            Assert.Contains("StrictHostKeyChecking accept-new", await File.ReadAllTextAsync(sshConfigPath));

            // 2. When sshMode == "none", skips installing SSH key while still applying identity
            File.Delete(sshKeyPath);
            var bagNone = new StartSandboxBag("ws-sync-1")
            {
                NormalizedConfig = bag1.NormalizedConfig with
                {
                    Git = new SandboxGitConfig("Mode None User", "none@luna.local", SandboxSshModes.None, SandboxSshHostKeyPolicies.AcceptNew)
                }
            };
            var ctxNone = new PipelineContext<StartSandboxBag>("StartSandbox", bagNone, CancellationToken.None);
            await op.ExecuteAsync(ctxNone);

            Assert.Null(ctxNone.Error);
            Assert.False(ctxNone.IsAborted);
            Assert.False(File.Exists(sshKeyPath));
            Assert.Contains("Mode None User", await File.ReadAllTextAsync(Path.Combine(homeDir, ".gitconfig")));

            // 3. Against legacy bridge (gitOpsSupported == false) -> completes cleanly without failing pipeline
            var bagLegacy = new StartSandboxBag("ws-sync-1")
            {
                NormalizedConfig = bag1.NormalizedConfig with { TerminalPort = legacyPort }
            };
            var ctxLegacy = new PipelineContext<StartSandboxBag>("StartSandbox", bagLegacy, CancellationToken.None);
            await op.ExecuteAsync(ctxLegacy);
            Assert.Null(ctxLegacy.Error);
            Assert.False(ctxLegacy.IsAborted);

            // 4. Against unreachable port -> bounded wait expires cleanly without failing pipeline
            var fastOp = new SyncSandboxGitCredentialsOperation(
                sshRepo,
                crypto,
                bridgeClient,
                NullLogger<SyncSandboxGitCredentialsOperation>.Instance,
                maxWait: TimeSpan.FromMilliseconds(120),
                pollInterval: TimeSpan.FromMilliseconds(30));
            var bagUnreachable = new StartSandboxBag("ws-sync-1")
            {
                NormalizedConfig = bag1.NormalizedConfig with { TerminalPort = 1 }
            };
            var ctxUnreachable = new PipelineContext<StartSandboxBag>("StartSandbox", bagUnreachable, CancellationToken.None);
            await fastOp.ExecuteAsync(ctxUnreachable);
            Assert.Null(ctxUnreachable.Error);
            Assert.False(ctxUnreachable.IsAborted);

            // 5. ResolveStartConfigOperation preserves stored LastAppliedConfig.Git when incoming config omits Git
            await revRepo.SaveAsync(new SandboxRevisionRecord(
                WorkspaceId: "ws-preserve-git",
                WorkspaceName: "Preserve Git",
                AppliedConfigVersion: 2,
                AiFacet: "generic",
                TerminalPort: port,
                ContainerName: "luna-sandbox-ws-preserve-git",
                ImageTag: "luna-sandbox-generic:ws-preserve-git",
                LastBuiltAtUtc: DateTime.UtcNow,
                LastStartedAtUtc: DateTime.UtcNow,
                LastAppliedConfig: new SandboxRuntimeConfig(
                    WorkspaceId: "ws-preserve-git",
                    WorkspaceName: "Preserve Git",
                    LocalPath: wsDir,
                    ConfigVersion: 2,
                    AiFacet: "generic",
                    CliInstallCommand: null,
                    Features: new SandboxFeatures(),
                    Proxy: new SandboxProxyConfig(),
                    TerminalPort: port,
                    Git: new SandboxGitConfig("Cached User", "cached@luna.local"))));

            var resolveOp = new ResolveStartConfigOperation(revRepo, docker);
            var incomingWithoutGit = new SandboxRuntimeConfig(
                WorkspaceId: "ws-preserve-git",
                WorkspaceName: "Preserve Git",
                LocalPath: wsDir,
                ConfigVersion: 2,
                AiFacet: "generic",
                CliInstallCommand: null,
                Features: new SandboxFeatures(),
                Proxy: new SandboxProxyConfig(),
                TerminalPort: port,
                Git: null);
            var resolveBag = new StartSandboxBag("ws-preserve-git", incomingWithoutGit);
            var resolveCtx = new PipelineContext<StartSandboxBag>("StartSandbox", resolveBag, CancellationToken.None);
            await resolveOp.ExecuteAsync(resolveCtx);

            Assert.Null(resolveCtx.Error);
            Assert.False(resolveCtx.IsAborted);
            Assert.NotNull(resolveBag.NormalizedConfig?.Git);
            Assert.Equal("Cached User", resolveBag.NormalizedConfig!.Git!.UserName);
            Assert.Equal("cached@luna.local", resolveBag.NormalizedConfig.Git.UserEmail);

            // 6. PersistBuildRevisionOperation also preserves stored LastAppliedConfig.Git when build/rebuild omits Git
            var buildOp = new PersistBuildRevisionOperation(revRepo, runtimeState);
            var buildBag = new BuildSandboxBag("ws-preserve-git", incomingWithoutGit)
            {
                NormalizedConfig = incomingWithoutGit,
                ContainerName = "luna-sandbox-ws-preserve-git",
                FacetImageTag = "luna-sandbox-generic:ws-preserve-git"
            };
            var buildCtx = new PipelineContext<BuildSandboxBag>("BuildSandbox", buildBag, CancellationToken.None);
            await buildOp.ExecuteAsync(buildCtx);
            Assert.Null(buildCtx.Error);
            var savedAfterBuild = await revRepo.GetAsync("ws-preserve-git");
            Assert.NotNull(savedAfterBuild?.LastAppliedConfig?.Git);
            Assert.Equal("Cached User", savedAfterBuild!.LastAppliedConfig!.Git!.UserName);
            Assert.Equal("cached@luna.local", savedAfterBuild.LastAppliedConfig.Git.UserEmail);
        }
        finally
        {
            await legacyApp.StopAsync();
            await legacyApp.DisposeAsync();
            TryCleanup(root);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 5. Full HTTP Endpoint Wiring (DI, Data Protection, Structured Codes, Routes)
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task HttpEndpoints_FullPipeline_GitCredentialsAndWorktreeGitRoutes()
    {
        var (root, wsDir, wtDir, homeDir, _, dbPath, dpKeysDir) = CreateFixture();
        const string adminToken = "http-e2e-token";
        await using var bridgeHost = TerminalBridgeHost.Create(new BridgeServerOptions(
            Port: 0,
            Host: "127.0.0.1",
            WorkspaceDir: wsDir,
            WorktreesDir: wtDir,
            HomeDir: homeDir,
            AdminToken: adminToken));
        var bridgePort = await bridgeHost.StartAsync();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = ["--hostBuilder:reloadConfigOnChange=false"]
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sandbox:DatabasePath"] = dbPath,
            ["Sandbox:DataProtectionKeysPath"] = dpKeysDir
        });
        builder.Services.AddSandboxApiServices(builder.Configuration);
        builder.Services.AddSingleton<ILunaBusClient>(new RecordingBusClient());

        var app = builder.Build();
        app.MapSandboxEndpoints();
        await app.StartAsync();

        try
        {
            var revRepo = app.Services.GetRequiredService<ISandboxRevisionRepository>();
            await revRepo.SaveAsync(new SandboxRevisionRecord(
                WorkspaceId: "ws-http-git",
                WorkspaceName: "HTTP Git WS",
                AppliedConfigVersion: 4,
                AiFacet: "generic",
                TerminalPort: bridgePort,
                ContainerName: "luna-sandbox-ws-http-git",
                ImageTag: "luna-sandbox-generic:ws-http-git",
                LastBuiltAtUtc: DateTime.UtcNow,
                LastStartedAtUtc: DateTime.UtcNow,
                LastAppliedConfig: new SandboxRuntimeConfig(
                    WorkspaceId: "ws-http-git",
                    WorkspaceName: "HTTP Git WS",
                    LocalPath: wsDir,
                    ConfigVersion: 4,
                    AiFacet: "generic",
                    CliInstallCommand: null,
                    Features: new SandboxFeatures(),
                    Proxy: new SandboxProxyConfig(),
                    TerminalPort: bridgePort,
                    RootFolders: ["custom-repos"]),
                BridgeAdminToken: adminToken));

            var apiAddr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var client = new HttpClient { BaseAddress = new Uri(apiAddr) };

            // 1. POST /git-credentials/ssh-key/generate (with empty body) -> 200 with publicKey & X-Luna-Config-Version
            var genRes = await client.PostAsync("/api/sandboxes/ws-http-git/git-credentials/ssh-key/generate", null);
            Assert.Equal(HttpStatusCode.OK, genRes.StatusCode);
            Assert.Equal("4", genRes.Headers.GetValues("X-Luna-Config-Version").Single());
            var genBody = await genRes.Content.ReadAsStringAsync();
            var genJson = JsonNode.Parse(genBody)!.AsObject();
            Assert.True(genJson["configured"]!.GetValue<bool>());
            Assert.StartsWith("ssh-ed25519 ", genJson["publicKey"]!.GetValue<string>());
            Assert.DoesNotContain("PRIVATE KEY", genBody, StringComparison.OrdinalIgnoreCase);

            // 2. PUT /git-credentials/ssh-key with malformed key -> 400 with structured code: ssh_key_invalid_format
            var badImportBody = new StringContent(
                """{"privateKeyPem":"not-a-key"}""",
                Encoding.UTF8,
                "application/json");
            var badImportRes = await client.PutAsync("/api/sandboxes/ws-http-git/git-credentials/ssh-key", badImportBody);
            Assert.Equal(HttpStatusCode.BadRequest, badImportRes.StatusCode);
            var badImportJson = JsonNode.Parse(await badImportRes.Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal("ssh_key_invalid_format", badImportJson["code"]!.GetValue<string>());

            // 2b. PUT /git-credentials/ssh-key exceeding 128 KB request body limit -> 413 Payload Too Large
            var oversizedPem = new string('A', 140 * 1024);
            var oversizedBody = new StringContent(
                $$"""{"privateKeyPem":"{{oversizedPem}}"}""",
                Encoding.UTF8,
                "application/json");
            var oversizedRes = await client.PutAsync("/api/sandboxes/ws-http-git/git-credentials/ssh-key", oversizedBody);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversizedRes.StatusCode);

            // 2c. GET /git-credentials, PUT /git-credentials/identity, POST /git-credentials/ssh-test, DELETE /git-credentials/ssh-key
            var getCredsRes = await client.GetAsync("/api/sandboxes/ws-http-git/git-credentials");
            Assert.Equal(HttpStatusCode.OK, getCredsRes.StatusCode);
            var getCredsBody = await getCredsRes.Content.ReadAsStringAsync();
            Assert.DoesNotContain("PRIVATE KEY", getCredsBody, StringComparison.OrdinalIgnoreCase);

            var putIdRes = await client.PutAsync(
                "/api/sandboxes/ws-http-git/git-credentials/identity",
                new StringContent("""{"userName":"HTTP User","userEmail":"http@luna.local"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, putIdRes.StatusCode);

            var sshTestEmptyRes = await client.PostAsync(
                "/api/sandboxes/ws-http-git/git-credentials/ssh-test",
                new StringContent("""{"host":"bad host!","port":22}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, sshTestEmptyRes.StatusCode);

            var delKeyRes = await client.DeleteAsync("/api/sandboxes/ws-http-git/git-credentials/ssh-key");
            Assert.Equal(HttpStatusCode.OK, delKeyRes.StatusCode);
            var delKeyJson = JsonNode.Parse(await delKeyRes.Content.ReadAsStringAsync())!.AsObject();
            Assert.False(delKeyJson["configured"]!.GetValue<bool>());

            // 3. GET /worktrees/main/git/summary -> 200
            var summaryRes = await client.GetAsync("/api/sandboxes/ws-http-git/worktrees/main/git/summary");
            Assert.Equal(HttpStatusCode.OK, summaryRes.StatusCode);
            Assert.Equal("4", summaryRes.Headers.GetValues("X-Luna-Config-Version").Single());

            // 4. GET /fs/diff?scope=staged -> 200 with scope: "staged"
            var diffRes = await client.GetAsync("/api/sandboxes/ws-http-git/fs/diff?worktree=main&path=README.md&scope=staged");
            Assert.Equal(HttpStatusCode.OK, diffRes.StatusCode);
            var diffJson = JsonNode.Parse(await diffRes.Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal("staged", diffJson["scope"]!.GetValue<string>());
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            TryCleanup(root);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Test Doubles
    // ─────────────────────────────────────────────────────────────────────────

    private sealed class StubDockerClient(string runningStatus) : IDockerClientRepository
    {
        public string DockerContextRoot => ".";
        public bool HostDirectoryExists(string path) => Directory.Exists(path);
        public (string BaseDockerfile, string FacetDockerfile) ResolveDockerfiles(string aiFacet) => ("", "");
        public Task<DockerCommandResult> RunAsync(IEnumerable<string> args, Func<string, Task>? onLine = null, CancellationToken ct = default)
        {
            var first = args.FirstOrDefault();
            if (first == "inspect")
            {
                return Task.FromResult(new DockerCommandResult(0, runningStatus));
            }
            return Task.FromResult(new DockerCommandResult(0, string.Empty));
        }
    }

    private sealed record PublishedBusMessage(string Exchange, string RoutingKey, object? Payload, string? WorkspaceIdHeader);

    private sealed class RecordingBusClient : ILunaBusClient
    {
        public string SourceId => "sandbox-git-test";
        public bool IsEnabled => true;
        public bool IsConnected => true;
        public List<PublishedBusMessage> Published { get; } = [];

        public ValueTask PublishAsync(
            string exchange,
            string routingKey,
            object? payload,
            IReadOnlyDictionary<string, object?>? headers = null,
            string? correlationId = null,
            string? replyTo = null,
            int ttl = 4,
            string? targetId = null,
            CancellationToken ct = default)
        {
            string? wsHeader = null;
            if (headers is not null && headers.TryGetValue(LunaBusHeaders.WorkspaceId, out var val))
            {
                wsHeader = val?.ToString();
            }
            Published.Add(new PublishedBusMessage(exchange, routingKey, payload, wsHeader));
            return ValueTask.CompletedTask;
        }

        public IDisposable Subscribe(
            string exchange,
            Func<string, bool> routingKeyMatcher,
            Func<LunaBusMessage, CancellationToken, Task> handler) =>
            new DummyDisposable();

        private sealed class DummyDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class NoopSignalRelay : ISandboxSignalRelayCoordinator
    {
        public void NotifySandboxStarted(string workspaceId, int terminalPort, string? adminToken) { }
        public void NotifySandboxStopped(string workspaceId) { }
        public void SetGlobalKillSwitch(bool enabled, string? reason = null) { }
        public void SetWorkspaceKillSwitch(string workspaceId, bool enabled, string? reason = null) { }
        public Task SyncSessionGatesAsync(string workspaceId, string sessionId, CancellationToken ct = default) => Task.CompletedTask;
        public Task PublishGateChangedAsync(string workspaceId, SessionSignalGateStateDto state, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoopPipeline<T> : IPipeline<T>
    {
        public string Name => "noop";
        public IReadOnlyList<PipelineStepMetadata> Steps => [];
        public ValueTask<PipelineResult<T>> ExecuteAsync(T payload, CancellationToken ct = default) =>
            ValueTask.FromResult(new PipelineResult<T>(true, payload, null, false));
    }
}
