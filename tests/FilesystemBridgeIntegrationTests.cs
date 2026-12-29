using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LunaTerminalBridge;
using Xunit;

namespace LunaSandboxApi.Tests;

public sealed class FilesystemBridgeIntegrationTests
{
    private static async Task<(HttpStatusCode Status, JsonNode? Json, string Raw)> SendJsonAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        object? body = null,
        Dictionary<string, string>? headers = null)
    {
        using var req = new HttpRequestMessage(method, path);
        if (headers is not null)
        {
            foreach (var (k, v) in headers)
            {
                req.Headers.TryAddWithoutValidation(k, v);
            }
        }
        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        using var res = await client.SendAsync(req);
        var raw = await res.Content.ReadAsStringAsync();
        JsonNode? parsed = null;
        try { if (!string.IsNullOrWhiteSpace(raw)) parsed = JsonNode.Parse(raw); } catch { /* ignore */ }
        return (res.StatusCode, parsed, raw);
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
            throw new InvalidOperationException($"git {string.Join(' ', args)} in {dir} failed ({proc.ExitCode}): {stderr}\n{stdout}");
        }
    }

    private static (string Root, string WorkspaceDir, string WorktreesDir, string OutsideDir) CreateMultiRepoFixture()
    {
        var root = Path.Combine(Path.GetTempPath(), $"luna-fs-bridge-test-{Guid.NewGuid():N}");
        var wsDir = Path.Combine(root, "workspace");
        var wtDir = Path.Combine(root, "worktrees");
        var outsideDir = Path.Combine(root, "outside");

        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(wtDir);
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "secret.txt"), "top-secret-outside");

        // Hub repo
        RunGit(wsDir, "init", "-b", "main");
        File.WriteAllText(Path.Combine(wsDir, ".gitignore"), "/luna/*\n/aster-js/*\n");
        File.WriteAllText(Path.Combine(wsDir, "README.md"), "# Luna Hub\nWelcome to Luna multi-repo workspace.\n");
        File.WriteAllText(Path.Combine(wsDir, "Dockerfile"), "FROM ubuntu:24.04\n");
        RunGit(wsDir, "add", "-A");
        RunGit(wsDir, "commit", "-m", "initial hub commit");

        // Child repo 1: luna/proj-a (git, branch main)
        var projA = Path.Combine(wsDir, "luna", "proj-a");
        Directory.CreateDirectory(projA);
        RunGit(projA, "init", "-b", "main");
        File.WriteAllText(Path.Combine(projA, "Program.cs"),
            "using System;\nConsole.WriteLine(\"Hello AlphaToken World\");\nvar alphaTokenLower = 1;\n");
        File.WriteAllBytes(Path.Combine(projA, "binary.dat"), [0x01, 0x02, 0x00, 0x03, 0xFF]);
        RunGit(projA, "add", "-A");
        RunGit(projA, "commit", "-m", "initial proj-a commit");

        // Child repo 2: aster-js/pkg-b (git, branch main, with remote)
        var pkgB = Path.Combine(wsDir, "aster-js", "pkg-b");
        Directory.CreateDirectory(pkgB);
        RunGit(pkgB, "init", "-b", "main");
        File.WriteAllText(Path.Combine(pkgB, "index.ts"),
            "export const greeting = 'Hello from pkg-b';\nexport const longLine = '" + new string('x', 150) + "NEEDLE_MID" + new string('y', 150) + "';\n");
        RunGit(pkgB, "add", "-A");
        RunGit(pkgB, "commit", "-m", "initial pkg-b commit");
        RunGit(pkgB, "remote", "add", "origin", "https://example.invalid/aster-js/pkg-b.git");

        // Child non-git dir: luna/not-git
        var notGit = Path.Combine(wsDir, "luna", "not-git");
        Directory.CreateDirectory(notGit);
        File.WriteAllText(Path.Combine(notGit, "notes.txt"), "Not initialized yet\n");

        return (root, wsDir, wtDir, outsideDir);
    }

    private static void TryCleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task AuthSplit_And_PathConfinement_BlockUnauthorizedAndEscapingRequests()
    {
        var (root, wsDir, wtDir, outsideDir) = CreateMultiRepoFixture();
        try
        {
            const string adminToken = "fs-auth-secret-token";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken));

            var port = await host.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            var hostHeaders = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

            // 1. All /fs/*, /worktrees/*, and /repos/* routes reject missing token with 403
            var unauthRoutes = new (HttpMethod Method, string Path, object? Body)[]
            {
                (HttpMethod.Get, "/fs/tree", null),
                (HttpMethod.Get, "/fs/file?path=README.md", null),
                (HttpMethod.Put, "/fs/file?path=README.md", new { content = "nope" }),
                (HttpMethod.Post, "/fs/scan", new { globPatterns = new[] { "*.md" } }),
                (HttpMethod.Get, "/fs/search?q=Luna", null),
                (HttpMethod.Get, "/fs/git-status", null),
                (HttpMethod.Get, "/fs/diff?path=README.md", null),
                (HttpMethod.Get, "/fs/watch", null),
                (HttpMethod.Get, "/worktrees", null),
                (HttpMethod.Post, "/worktrees", new { id = "wt-unauth" }),
                (HttpMethod.Get, "/worktrees/main", null),
                (HttpMethod.Delete, "/worktrees/wt-unauth", null),
                (HttpMethod.Get, "/repos", null),
                (HttpMethod.Post, "/repos/init", new { repoPaths = new[] { "luna/not-git" } }),
                (HttpMethod.Post, "/repos/bind-remote", new { repoPath = "luna/proj-a", originUrl = "https://example.invalid/a.git" })
            };

            foreach (var (method, path, body) in unauthRoutes)
            {
                var res = await SendJsonAsync(client, method, path, body);
                Assert.Equal(HttpStatusCode.Forbidden, res.Status);
            }

            // 2. Path traversal and absolute paths rejected with 403 path_outside_worktree
            var traversal = await SendJsonAsync(client, HttpMethod.Get, "/fs/file?worktree=main&path=../../etc/passwd", null, hostHeaders);
            Assert.Equal(HttpStatusCode.Forbidden, traversal.Status);
            Assert.Equal("path_outside_worktree", traversal.Json!["code"]!.GetValue<string>());

            var absPath = await SendJsonAsync(client, HttpMethod.Get, "/fs/file?worktree=main&path=/etc/passwd", null, hostHeaders);
            Assert.Equal(HttpStatusCode.Forbidden, absPath.Status);
            Assert.Equal("path_outside_worktree", absPath.Json!["code"]!.GetValue<string>());

            // 3. Symlinks pointing outside workspace are blocked on read, write, and tree listing
            var escapingFileLink = Path.Combine(wsDir, "escape-file.txt");
            var escapingDirLink = Path.Combine(wsDir, "escape-dir");
            File.CreateSymbolicLink(escapingFileLink, Path.Combine(outsideDir, "secret.txt"));
            Directory.CreateSymbolicLink(escapingDirLink, outsideDir);

            var readLink = await SendJsonAsync(client, HttpMethod.Get, "/fs/file?worktree=main&path=escape-file.txt", null, hostHeaders);
            Assert.Equal(HttpStatusCode.Forbidden, readLink.Status);
            Assert.Equal("path_outside_worktree", readLink.Json!["code"]!.GetValue<string>());

            var writeViaDirLink = await SendJsonAsync(client, HttpMethod.Put, "/fs/file?worktree=main&path=escape-dir/new/pwn.txt", new { content = "evil" }, hostHeaders);
            Assert.Equal(HttpStatusCode.Forbidden, writeViaDirLink.Status);
            Assert.Equal("path_outside_worktree", writeViaDirLink.Json!["code"]!.GetValue<string>());
            Assert.False(File.Exists(Path.Combine(outsideDir, "new", "pwn.txt")));

            var treeRes = await SendJsonAsync(client, HttpMethod.Get, "/fs/tree?worktree=main&depth=2", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, treeRes.Status);
            var treeNames = treeRes.Json!.AsArray().Select(n => n!["name"]!.GetValue<string>()).ToList();
            Assert.DoesNotContain("escape-file.txt", treeNames);
            Assert.DoesNotContain("escape-dir", treeNames);

            // 4. PUT /fs/file targeting .git/config returns 403 path_forbidden
            var gitWrite = await SendJsonAsync(client, HttpMethod.Put, "/fs/file?worktree=main&path=.git/config", new { content = "corrupt" }, hostHeaders);
            Assert.Equal(HttpStatusCode.Forbidden, gitWrite.Status);
            Assert.Equal("path_forbidden", gitWrite.Json!["code"]!.GetValue<string>());

            var nestedGitWrite = await SendJsonAsync(client, HttpMethod.Put, "/fs/file?worktree=main&path=luna/proj-a/.git/HEAD", new { content = "corrupt" }, hostHeaders);
            Assert.Equal(HttpStatusCode.Forbidden, nestedGitWrite.Status);
            Assert.Equal("path_forbidden", nestedGitWrite.Json!["code"]!.GetValue<string>());

            // 5. PUT /fs/file creating a new nested file under a valid directory succeeds
            var createNested = await SendJsonAsync(client, HttpMethod.Put, "/fs/file?worktree=main&workspace=ws-1&path=docs/sub/new.md",
                new { content = "# Created Nested\nHello!\n" }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, createNested.Status);
            Assert.Equal("ws-1", createNested.Json!["workspace"]!.GetValue<string>());
            Assert.Equal("main", createNested.Json["worktree"]!.GetValue<string>());
            Assert.Equal("markdown", createNested.Json["kind"]!.GetValue<string>());
            Assert.Equal("markdown", createNested.Json["language"]!.GetValue<string>());
            Assert.True(File.Exists(Path.Combine(wsDir, "docs", "sub", "new.md")));
        }
        finally
        {
            TryCleanup(root);
        }
    }

    [Fact]
    public async Task MultiRepoFilesystemBridge_TreeFileScanSearchGitStatusAndDiff_WorkAcrossHubAndChildRepos()
    {
        var (root, wsDir, wtDir, _) = CreateMultiRepoFixture();
        try
        {
            const string adminToken = "fs-multi-secret";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken));

            var port = await host.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            var hostHeaders = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

            // 1. GET /fs/tree returns repoInfo on .git roots and null on non-git dirs
            var treeRes = await SendJsonAsync(client, HttpMethod.Get, "/fs/tree?worktree=main&depth=3&includeRepoInfo=true", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, treeRes.Status);
            var rootNodes = treeRes.Json!.AsArray();
            var lunaDir = rootNodes.First(n => n!["name"]!.GetValue<string>() == "luna")!;
            var projANode = lunaDir["children"]!.AsArray().First(n => n!["name"]!.GetValue<string>() == "proj-a")!;
            var notGitNode = lunaDir["children"]!.AsArray().First(n => n!["name"]!.GetValue<string>() == "not-git")!;
            Assert.NotNull(projANode["repoInfo"]);
            Assert.True(projANode["repoInfo"]!["isGitRepo"]!.GetValue<bool>());
            Assert.Equal("main", projANode["repoInfo"]!["branch"]!.GetValue<string>());
            Assert.False(projANode["repoInfo"]!["hasRemote"]!.GetValue<bool>());
            Assert.Null(notGitNode["repoInfo"]);

            var asterDir = rootNodes.First(n => n!["name"]!.GetValue<string>() == "aster-js")!;
            var pkgBNode = asterDir["children"]!.AsArray().First(n => n!["name"]!.GetValue<string>() == "pkg-b")!;
            Assert.True(pkgBNode["repoInfo"]!["hasRemote"]!.GetValue<bool>());

            // 2. GET /fs/file: language detection, binary detection, oversized preview
            var csFile = await SendJsonAsync(client, HttpMethod.Get, "/fs/file?worktree=main&path=luna/proj-a/Program.cs", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, csFile.Status);
            Assert.Equal("csharp", csFile.Json!["language"]!.GetValue<string>());
            Assert.Equal("code", csFile.Json["kind"]!.GetValue<string>());

            var dockerFile = await SendJsonAsync(client, HttpMethod.Get, "/fs/file?worktree=main&path=Dockerfile", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, dockerFile.Status);
            Assert.Equal("dockerfile", dockerFile.Json!["language"]!.GetValue<string>());

            var binFile = await SendJsonAsync(client, HttpMethod.Get, "/fs/file?worktree=main&path=luna/proj-a/binary.dat", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, binFile.Status);
            Assert.Equal("binary", binFile.Json!["kind"]!.GetValue<string>());

            await File.WriteAllTextAsync(Path.Combine(wsDir, "big.txt"), new string('A', 4096));
            var bigFile = await SendJsonAsync(client, HttpMethod.Get, "/fs/file?worktree=main&path=big.txt&maxBytes=1024", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, bigFile.Status);
            Assert.Equal("binary", bigFile.Json!["kind"]!.GetValue<string>());
            Assert.Contains("exceeds maximum preview size", bigFile.Json["content"]!.GetValue<string>());
            File.Delete(Path.Combine(wsDir, "big.txt"));

            // 3. POST /fs/scan: globs + checkPaths
            var scanRes = await SendJsonAsync(client, HttpMethod.Post, "/fs/scan?worktree=main&workspace=ws-scan", new
            {
                globPatterns = new[] { "**/*.cs", "*.md" },
                checkPaths = new[] { "Dockerfile", "../../etc/passwd", "does-not-exist.txt" },
                includeContent = true
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, scanRes.Status);
            var scannedPaths = scanRes.Json!["files"]!.AsArray().Select(f => f!["relativePath"]!.GetValue<string>()).ToList();
            Assert.Contains("README.md", scannedPaths);
            Assert.Contains("luna/proj-a/Program.cs", scannedPaths);
            var existingPaths = scanRes.Json["existingPaths"]!.AsArray().Select(p => p!.GetValue<string>()).ToList();
            Assert.Contains("Dockerfile", existingPaths);
            Assert.DoesNotContain("../../etc/passwd", existingPaths);

            // 4. GET /fs/search: caseSensitive, wholeWord, regex, include/exclude, snippet windowing, invalid regex 400
            var searchPlain = await SendJsonAsync(client, HttpMethod.Get, "/fs/search?worktree=main&q=alphatoken", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, searchPlain.Status);
            Assert.Equal(2, searchPlain.Json!["totalMatches"]!.GetValue<int>());

            var searchCase = await SendJsonAsync(client, HttpMethod.Get, "/fs/search?worktree=main&q=AlphaToken&caseSensitive=true&wholeWord=true", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, searchCase.Status);
            Assert.Equal(1, searchCase.Json!["totalMatches"]!.GetValue<int>());

            var searchSnippet = await SendJsonAsync(client, HttpMethod.Get, "/fs/search?worktree=main&q=NEEDLE_MID&include=*.ts", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, searchSnippet.Status);
            var snippetText = searchSnippet.Json!["files"]![0]!["matches"]![0]!["lineText"]!.GetValue<string>();
            Assert.Contains("NEEDLE_MID", snippetText);
            Assert.StartsWith("…", snippetText);
            Assert.EndsWith("…", snippetText);

            var invalidRegex = await SendJsonAsync(client, HttpMethod.Get, "/fs/search?worktree=main&q=[unclosed&regex=true", null, hostHeaders);
            Assert.Equal(HttpStatusCode.BadRequest, invalidRegex.Status);

            // 5. GET /fs/git-status across Hub + luna/proj-a + aster-js/pkg-b
            File.AppendAllText(Path.Combine(wsDir, "README.md"), "\nHub edit\n");
            File.AppendAllText(Path.Combine(wsDir, "luna", "proj-a", "Program.cs"), "// modified line\n");
            File.WriteAllText(Path.Combine(wsDir, "aster-js", "pkg-b", "untracked.ts"), "export const fresh = 42;\n");

            var statusRes = await SendJsonAsync(client, HttpMethod.Get, "/fs/git-status?worktree=main&rootFolders=luna,aster-js", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, statusRes.Status);
            var changes = statusRes.Json!.AsArray();
            Assert.Contains(changes, c => c!["path"]!.GetValue<string>() == "README.md" && c["repoPath"]!.GetValue<string>() == ".");
            Assert.Contains(changes, c => c!["path"]!.GetValue<string>() == "luna/proj-a/Program.cs" && c["repoPath"]!.GetValue<string>() == "luna/proj-a" && c["repoName"]!.GetValue<string>() == "proj-a");
            Assert.Contains(changes, c => c!["path"]!.GetValue<string>() == "aster-js/pkg-b/untracked.ts" && c["repoPath"]!.GetValue<string>() == "aster-js/pkg-b" && c["status"]!.GetValue<string>() == "??");

            // 6. GET /fs/diff for tracked modified file AND synthesized untracked file in nested repos
            var trackedDiff = await SendJsonAsync(client, HttpMethod.Get, "/fs/diff?worktree=main&path=luna/proj-a/Program.cs", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, trackedDiff.Status);
            Assert.True(trackedDiff.Json!["hasChanges"]!.GetValue<bool>());
            Assert.Equal("luna/proj-a", trackedDiff.Json["repoPath"]!.GetValue<string>());
            Assert.Equal("proj-a", trackedDiff.Json["repoName"]!.GetValue<string>());
            Assert.Equal("main", trackedDiff.Json["branch"]!.GetValue<string>());
            Assert.Contains("+// modified line", trackedDiff.Json["diff"]!.GetValue<string>());
            Assert.True(trackedDiff.Json["additions"]!.GetValue<int>() >= 1);

            var untrackedDiff = await SendJsonAsync(client, HttpMethod.Get, "/fs/diff?worktree=main&path=aster-js/pkg-b/untracked.ts", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, untrackedDiff.Status);
            Assert.True(untrackedDiff.Json!["hasChanges"]!.GetValue<bool>());
            Assert.Equal("??", untrackedDiff.Json["status"]!.GetValue<string>());
            Assert.Equal("aster-js/pkg-b", untrackedDiff.Json["repoPath"]!.GetValue<string>());
            Assert.Contains("+export const fresh = 42;", untrackedDiff.Json["diff"]!.GetValue<string>());
            Assert.Equal(1, untrackedDiff.Json["additions"]!.GetValue<int>());
        }
        finally
        {
            TryCleanup(root);
        }
    }

    [Fact]
    public async Task WorktreeIsolation_And_SharedSseWatcher_DoNotLeakAcrossWorktrees()
    {
        var (root, wsDir, wtDir, _) = CreateMultiRepoFixture();
        try
        {
            const string adminToken = "fs-watch-secret";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken));

            var port = await host.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            var hostHeaders = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

            // Create two isolated worktrees wt-a and wt-b
            var wtA = await SendJsonAsync(client, HttpMethod.Post, "/worktrees", new { id = "wt-a", rootFolders = new[] { "luna", "aster-js" } }, hostHeaders);
            var wtB = await SendJsonAsync(client, HttpMethod.Post, "/worktrees", new { id = "wt-b", rootFolders = new[] { "luna", "aster-js" } }, hostHeaders);
            Assert.Equal(HttpStatusCode.Created, wtA.Status);
            Assert.Equal(HttpStatusCode.Created, wtB.Status);

            // Edit file strictly inside wt-a
            var editA = await SendJsonAsync(client, HttpMethod.Put, "/fs/file?worktree=wt-a&path=luna/proj-a/only-in-a.txt",
                new { content = "UNIQUE_MARKER_WORKTREE_A\n" }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, editA.Status);

            // Verify wt-b and main do NOT see wt-a's file in read or search
            var readB = await SendJsonAsync(client, HttpMethod.Get, "/fs/file?worktree=wt-b&path=luna/proj-a/only-in-a.txt", null, hostHeaders);
            Assert.Equal(HttpStatusCode.NotFound, readB.Status);

            var searchA = await SendJsonAsync(client, HttpMethod.Get, "/fs/search?worktree=wt-a&q=UNIQUE_MARKER_WORKTREE_A", null, hostHeaders);
            var searchB = await SendJsonAsync(client, HttpMethod.Get, "/fs/search?worktree=wt-b&q=UNIQUE_MARKER_WORKTREE_A", null, hostHeaders);
            var searchMain = await SendJsonAsync(client, HttpMethod.Get, "/fs/search?worktree=main&q=UNIQUE_MARKER_WORKTREE_A", null, hostHeaders);
            Assert.Equal(1, searchA.Json!["totalMatches"]!.GetValue<int>());
            Assert.Equal(0, searchB.Json!["totalMatches"]!.GetValue<int>());
            Assert.Equal(0, searchMain.Json!["totalMatches"]!.GetValue<int>());

            // Verify .luna-meta never shows up in wt-a git-status
            var wtAGitStatus = await SendJsonAsync(client, HttpMethod.Get, "/fs/git-status?worktree=wt-a", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, wtAGitStatus.Status);
            Assert.DoesNotContain(wtAGitStatus.Json!.AsArray(), c => c!["path"]!.GetValue<string>().Contains(".luna-meta", StringComparison.Ordinal));

            // Open 2 concurrent SSE watch clients on wt-a and verify they share 1 watch group
            using (var sseClient1 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") })
            using (var sseClient2 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") })
            using (var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            using (var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            using (var req1 = new HttpRequestMessage(HttpMethod.Get, "/fs/watch?worktree=wt-a&workspace=ws-demo"))
            using (var req2 = new HttpRequestMessage(HttpMethod.Get, "/fs/watch?worktree=wt-a&workspace=ws-demo"))
            {
                req1.Headers.TryAddWithoutValidation("X-Luna-Bridge-Token", adminToken);
                req2.Headers.TryAddWithoutValidation("X-Luna-Bridge-Token", adminToken);

                using var res1 = await sseClient1.SendAsync(req1, HttpCompletionOption.ResponseHeadersRead, cts1.Token);
                using var res2 = await sseClient2.SendAsync(req2, HttpCompletionOption.ResponseHeadersRead, cts2.Token);
                Assert.Equal(HttpStatusCode.OK, res1.StatusCode);
                Assert.Equal(HttpStatusCode.OK, res2.StatusCode);

                await using var stream1 = await res1.Content.ReadAsStreamAsync(cts1.Token);
                await using var stream2 = await res2.Content.ReadAsStreamAsync(cts2.Token);
                using var reader1 = new StreamReader(stream1);
                using var reader2 = new StreamReader(stream2);

                var ready1 = await reader1.ReadLineAsync(cts1.Token);
                var ready2 = await reader2.ReadLineAsync(cts2.Token);
                Assert.Contains("\"type\":\"ready\"", ready1);
                Assert.Contains("\"worktree\":\"wt-a\"", ready1);
                Assert.Contains("\"type\":\"ready\"", ready2);

                // Both subscribers share exactly 1 watch group (and at most 1 OS FileSystemWatcher;
                // if the Linux container has hit its inotify limit, both receive a graceful warning event).
                Assert.Equal(1, host.Core.ActiveWatchGroupsCount);
                Assert.InRange(host.Core.ActiveWatchersCount, 0, 1);

                if (host.Core.ActiveWatchersCount == 0)
                {
                    static async Task<string> ReadNextDataLineAsync(StreamReader r, CancellationToken ct)
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            var l = await r.ReadLineAsync(ct);
                            if (l is null) return string.Empty;
                            if (l.StartsWith("data:", StringComparison.Ordinal)) return l;
                        }
                        return string.Empty;
                    }

                    var warn1 = await ReadNextDataLineAsync(reader1, cts1.Token);
                    var warn2 = await ReadNextDataLineAsync(reader2, cts2.Token);
                    Assert.Contains("\"type\":\"warning\"", warn1);
                    Assert.Contains("\"code\":\"watch_unavailable\"", warn1);
                    Assert.Contains("\"type\":\"warning\"", warn2);
                }

                // Modify a file in wt-b (should NOT trigger wt-a watchers) and then in wt-a (SHOULD trigger both)
                await SendJsonAsync(client, HttpMethod.Put, "/fs/file?worktree=wt-b&path=luna/proj-a/noise-b.txt",
                    new { content = "noise\n" }, hostHeaders);
                await SendJsonAsync(client, HttpMethod.Put, "/fs/file?worktree=wt-a&path=luna/proj-a/watched-a.txt",
                    new { content = "watched-change\n" }, hostHeaders);

                static async Task<string> WaitForChangeLineAsync(StreamReader reader, CancellationToken ct)
                {
                    while (!ct.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(ct);
                        if (line is null) break;
                        if (line.Contains("\"type\":\"changed\"", StringComparison.Ordinal))
                        {
                            return line;
                        }
                    }
                    return string.Empty;
                }

                var ev1Task = WaitForChangeLineAsync(reader1, cts1.Token);
                var ev2Task = WaitForChangeLineAsync(reader2, cts2.Token);
                var evs = await Task.WhenAll(ev1Task, ev2Task);

                Assert.Contains("watched-a.txt", evs[0]);
                Assert.DoesNotContain("noise-b.txt", evs[0]);
                Assert.Contains("watched-a.txt", evs[1]);
            }

            // After both SSE streams & clients close, watcher & group ref-counts drop back to 0
            for (var i = 0; i < 40 && (host.Core.ActiveWatchGroupsCount > 0 || host.Core.ActiveWatchersCount > 0); i++)
            {
                await Task.Delay(50);
            }
            Assert.Equal(0, host.Core.ActiveWatchGroupsCount);
            Assert.Equal(0, host.Core.ActiveWatchersCount);
        }
        finally
        {
            TryCleanup(root);
        }
    }

    [Fact]
    public async Task GitUnavailable_DegradesCleanly_FsWorksAndGitEndpointsReturn503()
    {
        var (root, wsDir, wtDir, _) = CreateMultiRepoFixture();
        try
        {
            const string adminToken = "git-missing-secret";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken,
                GitExecutable: "nonexistent-git-binary-for-test"));

            var port = await host.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            var hostHeaders = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

            // Non-git FS routes continue to work normally even without git binary
            var treeRes = await SendJsonAsync(client, HttpMethod.Get, "/fs/tree?worktree=main&depth=3&includeRepoInfo=true", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, treeRes.Status);
            var lunaDir = treeRes.Json!.AsArray().First(n => n!["name"]!.GetValue<string>() == "luna")!;
            var projANode = lunaDir["children"]!.AsArray().First(n => n!["name"]!.GetValue<string>() == "proj-a")!;
            Assert.True(projANode["repoInfo"]!["isGitRepo"]!.GetValue<bool>());

            var fileRes = await SendJsonAsync(client, HttpMethod.Get, "/fs/file?worktree=main&path=README.md", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, fileRes.Status);

            var writeRes = await SendJsonAsync(client, HttpMethod.Put, "/fs/file?worktree=main&path=no-git.txt", new { content = "still works\n" }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, writeRes.Status);

            var scanRes = await SendJsonAsync(client, HttpMethod.Post, "/fs/scan?worktree=main", new { globPatterns = new[] { "*.md" } }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, scanRes.Status);

            var searchRes = await SendJsonAsync(client, HttpMethod.Get, "/fs/search?worktree=main&q=Luna", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, searchRes.Status);

            // Git-dependent routes return structured 503 git_unavailable
            var gitRoutes = new (HttpMethod Method, string Path, object? Body)[]
            {
                (HttpMethod.Get, "/fs/git-status?worktree=main", null),
                (HttpMethod.Get, "/fs/diff?worktree=main&path=README.md", null),
                (HttpMethod.Get, "/repos?rootFolders=luna,aster-js", null),
                (HttpMethod.Get, "/worktrees", null),
                (HttpMethod.Post, "/worktrees", new { id = "wt-no-git" })
            };

            foreach (var (method, path, body) in gitRoutes)
            {
                var res = await SendJsonAsync(client, method, path, body, hostHeaders);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, res.Status);
                Assert.Equal("git_unavailable", res.Json!["code"]!.GetValue<string>());
            }
        }
        finally
        {
            TryCleanup(root);
        }
    }
}
