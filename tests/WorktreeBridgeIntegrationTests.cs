using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LunaTerminalBridge;
using Xunit;

namespace LunaSandboxApi.Tests;

public sealed class WorktreeBridgeIntegrationTests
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

    private static string RunGit(string dir, params string[] args)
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
        return stdout.Trim();
    }

    private static (string Root, string WorkspaceDir, string WorktreesDir) CreateCompositeRepoFixture()
    {
        var root = Path.Combine(Path.GetTempPath(), $"luna-wt-bridge-test-{Guid.NewGuid():N}");
        var wsDir = Path.Combine(root, "workspace");
        var wtDir = Path.Combine(root, "worktrees");

        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(wtDir);

        // Hub repo (branch: main)
        RunGit(wsDir, "init", "-b", "main");
        File.WriteAllText(Path.Combine(wsDir, ".gitignore"), "/luna/*\n/aster-js/*\n");
        File.WriteAllText(Path.Combine(wsDir, "README.md"), "# Hub Repo\nline 1\n");
        RunGit(wsDir, "add", "-A");
        RunGit(wsDir, "commit", "-m", "hub init");

        // Child repo 1: luna/proj-a (branch: main, local-only)
        var projA = Path.Combine(wsDir, "luna", "proj-a");
        Directory.CreateDirectory(projA);
        RunGit(projA, "init", "-b", "main");
        File.WriteAllText(Path.Combine(projA, "app.cs"), "line-1\nline-2\nline-3\n");
        RunGit(projA, "add", "-A");
        RunGit(projA, "commit", "-m", "proj-a init");

        // Child repo 2: aster-js/pkg-b (branch: master — tests per-repo base branch fallback!, with origin remote)
        var pkgB = Path.Combine(wsDir, "aster-js", "pkg-b");
        Directory.CreateDirectory(pkgB);
        RunGit(pkgB, "init", "-b", "master");
        File.WriteAllText(Path.Combine(pkgB, "lib.ts"), "export const v = 1;\n");
        RunGit(pkgB, "add", "-A");
        RunGit(pkgB, "commit", "-m", "pkg-b init");
        RunGit(pkgB, "remote", "add", "origin", "https://example.invalid/aster-js/pkg-b.git");

        // Child non-git directory: luna/not-git
        var notGit = Path.Combine(wsDir, "luna", "not-git");
        Directory.CreateDirectory(notGit);
        File.WriteAllText(Path.Combine(notGit, "hello.txt"), "plain directory\n");

        return (root, wsDir, wtDir);
    }

    private static void TryCleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task CompositeWorktree_Lifecycle_MasterFallback_Idempotency_Rollback_And_DeleteGuards()
    {
        var (root, wsDir, wtDir) = CreateCompositeRepoFixture();
        try
        {
            const string adminToken = "wt-lifecycle-secret";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken));

            var port = await host.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            var hostHeaders = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

            // 1. Create composite worktree across Hub + luna/proj-a (main) + aster-js/pkg-b (master) + luna/not-git (non-git)
            var createRes = await SendJsonAsync(client, HttpMethod.Post, "/worktrees", new
            {
                id = "wi-test-1",
                name = "Workitem Test 1",
                kind = "workitem",
                workitemId = "WI-001",
                baseBranch = "main",
                rootFolders = new[] { "luna", "aster-js" }
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.Created, createRes.Status);
            Assert.Equal("wi-test-1", createRes.Json!["id"]!.GetValue<string>());
            Assert.Equal("wi/wi-test-1", createRes.Json["branch"]!.GetValue<string>());
            Assert.Equal("ready", createRes.Json["status"]!.GetValue<string>());

            var repos = createRes.Json["repos"]!.AsArray();
            var pkgBRepo = repos.First(r => r!["repoPath"]!.GetValue<string>() == "aster-js/pkg-b")!;
            Assert.Equal("master", pkgBRepo["baseBranch"]!.GetValue<string>());
            Assert.Equal("wi/wi-test-1", pkgBRepo["branch"]!.GetValue<string>());

            var notGitRepo = repos.First(r => r!["repoPath"]!.GetValue<string>() == "luna/not-git")!;
            Assert.False(notGitRepo["isGitRepo"]!.GetValue<bool>());

            // Verify metadata lives in .luna-meta/<id>.json outside checkout so Hub git status is clean
            Assert.True(File.Exists(Path.Combine(wtDir, ".luna-meta", "wi-test-1.json")));
            var wtHubStatus = RunGit(Path.Combine(wtDir, "wi-test-1"), "status", "--porcelain");
            Assert.Equal(string.Empty, wtHubStatus);

            // Verify edit in worktree does NOT mutate main
            var wtAppPath = Path.Combine(wtDir, "wi-test-1", "luna", "proj-a", "app.cs");
            File.WriteAllText(wtAppPath, "edited-in-worktree\n");
            Assert.Equal("line-1\nline-2\nline-3\n", File.ReadAllText(Path.Combine(wsDir, "luna", "proj-a", "app.cs")));

            // 2. Idempotency: idempotent=true -> 200 OK; idempotent=false -> 409 Conflict
            var idemOk = await SendJsonAsync(client, HttpMethod.Post, "/worktrees", new
            {
                id = "wi-test-1",
                kind = "workitem",
                rootFolders = new[] { "luna", "aster-js" },
                idempotent = true
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, idemOk.Status);

            var idemConflict = await SendJsonAsync(client, HttpMethod.Post, "/worktrees", new
            {
                id = "wi-test-1",
                kind = "workitem",
                rootFolders = new[] { "luna", "aster-js" },
                idempotent = false
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.Conflict, idemConflict.Status);
            Assert.Equal("worktree_already_exists", idemConflict.Json!["code"]!.GetValue<string>());

            // 3. Transactional rollback on mid-creation branch collision on second child repo
            RunGit(Path.Combine(wsDir, "aster-js", "pkg-b"), "branch", "wt/rollback-1");
            var rollbackRes = await SendJsonAsync(client, HttpMethod.Post, "/worktrees", new
            {
                id = "rollback-1",
                kind = "standalone",
                rootFolders = new[] { "luna", "aster-js" },
                reuseExistingBranch = false
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.Conflict, rollbackRes.Status);
            Assert.Equal("branch_already_exists", rollbackRes.Json!["code"]!.GetValue<string>());

            // Confirm zero orphaned dir, zero metadata, and Hub + proj-a branches were rolled back
            Assert.False(Directory.Exists(Path.Combine(wtDir, "rollback-1")));
            Assert.False(File.Exists(Path.Combine(wtDir, ".luna-meta", "rollback-1.json")));
            Assert.DoesNotContain("wt/rollback-1", RunGit(wsDir, "branch", "--list"));
            Assert.DoesNotContain("wt/rollback-1", RunGit(Path.Combine(wsDir, "luna", "proj-a"), "branch", "--list"));

            // 4. Delete guards: refuse main (400), refuse dirty (409), refuse unmerged (409), allow force=true (200)
            var delMain = await SendJsonAsync(client, HttpMethod.Delete, "/worktrees/main", null, hostHeaders);
            Assert.Equal(HttpStatusCode.BadRequest, delMain.Status);
            Assert.Equal("worktree_main_immutable", delMain.Json!["code"]!.GetValue<string>());

            var delDirty = await SendJsonAsync(client, HttpMethod.Delete, "/worktrees/wi-test-1?force=false", null, hostHeaders);
            Assert.Equal(HttpStatusCode.Conflict, delDirty.Status);
            Assert.Equal("worktree_dirty", delDirty.Json!["code"]!.GetValue<string>());

            // Commit the dirty edit -> working tree clean, but 1 commit ahead -> still blocked by worktree_unmerged!
            var wtProjADir = Path.Combine(wtDir, "wi-test-1", "luna", "proj-a");
            RunGit(wtProjADir, "add", "-A");
            RunGit(wtProjADir, "commit", "-m", "unmerged worktree commit");

            var delUnmerged = await SendJsonAsync(client, HttpMethod.Delete, "/worktrees/wi-test-1?force=false", null, hostHeaders);
            Assert.Equal(HttpStatusCode.Conflict, delUnmerged.Status);
            Assert.Equal("worktree_unmerged", delUnmerged.Json!["code"]!.GetValue<string>());

            // Force delete + deleteBranches cleans everything cleanly (children before Hub)
            var delForce = await SendJsonAsync(client, HttpMethod.Delete, "/worktrees/wi-test-1?force=true&deleteBranches=true", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, delForce.Status);
            Assert.False(Directory.Exists(Path.Combine(wtDir, "wi-test-1")));
            Assert.False(File.Exists(Path.Combine(wtDir, ".luna-meta", "wi-test-1.json")));
            Assert.DoesNotContain("wi/wi-test-1", RunGit(Path.Combine(wsDir, "luna", "proj-a"), "branch", "--list"));
        }
        finally
        {
            TryCleanup(root);
        }
    }

    [Fact]
    public async Task MergePreview_And_Merge_EnforceAllSafetyChecksAndMergeCleanMultiRepoCommits()
    {
        var (root, wsDir, wtDir) = CreateCompositeRepoFixture();
        try
        {
            const string adminToken = "wt-merge-secret";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken));

            var port = await host.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            var hostHeaders = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

            // Create worktree wt-merge-1
            var created = await SendJsonAsync(client, HttpMethod.Post, "/worktrees", new
            {
                id = "wt-merge-1",
                rootFolders = new[] { "luna", "aster-js" }
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.Created, created.Status);

            var wtHubDir = Path.Combine(wtDir, "wt-merge-1");
            var wtProjADir = Path.Combine(wtHubDir, "luna", "proj-a");
            var mainProjADir = Path.Combine(wsDir, "luna", "proj-a");

            // Commit in Hub and luna/proj-a inside wt-merge-1
            File.AppendAllText(Path.Combine(wtHubDir, "README.md"), "hub feature line\n");
            RunGit(wtHubDir, "add", "README.md");
            RunGit(wtHubDir, "commit", "-m", "hub feature");

            File.WriteAllText(Path.Combine(wtProjADir, "app.cs"), "line-1-from-wt\nline-2\nline-3\n");
            RunGit(wtProjADir, "add", "app.cs");
            RunGit(wtProjADir, "commit", "-m", "proj-a feature");

            var hubPreSha = RunGit(wsDir, "rev-parse", "HEAD");
            var projAPreSha = RunGit(mainProjADir, "rev-parse", "HEAD");

            // 1. Block when worktree is dirty -> zero repos mutated!
            File.WriteAllText(Path.Combine(wtProjADir, "dirty.tmp"), "uncommitted");
            var dirtyMerge = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wt-merge-1/merge", new { }, hostHeaders);
            Assert.Equal(HttpStatusCode.Conflict, dirtyMerge.Status);
            Assert.Equal("merge_blocked", dirtyMerge.Json!["code"]!.GetValue<string>());
            Assert.Equal(hubPreSha, RunGit(wsDir, "rev-parse", "HEAD"));
            File.Delete(Path.Combine(wtProjADir, "dirty.tmp"));

            // 2. Block when main is dirty -> zero repos mutated!
            File.WriteAllText(Path.Combine(mainProjADir, "main-dirty.tmp"), "uncommitted");
            var baseDirtyMerge = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wt-merge-1/merge", new { }, hostHeaders);
            Assert.Equal(HttpStatusCode.Conflict, baseDirtyMerge.Status);
            Assert.Equal("merge_blocked", baseDirtyMerge.Json!["code"]!.GetValue<string>());
            Assert.Equal(hubPreSha, RunGit(wsDir, "rev-parse", "HEAD"));
            File.Delete(Path.Combine(mainProjADir, "main-dirty.tmp"));

            // 3. Block when main is checked out on another branch -> zero repos mutated!
            RunGit(mainProjADir, "checkout", "-b", "other-branch");
            var mismatchPreview = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wt-merge-1/merge-preview", new { }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, mismatchPreview.Status);
            Assert.False(mismatchPreview.Json!["canMergeAll"]!.GetValue<bool>());
            var mismatchRepo = mismatchPreview.Json["repos"]!.AsArray().First(r => r!["repoPath"]!.GetValue<string>() == "luna/proj-a")!;
            Assert.True(mismatchRepo["baseBranchMismatch"]!.GetValue<bool>());

            var mismatchMerge = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wt-merge-1/merge", new { }, hostHeaders);
            Assert.Equal(HttpStatusCode.Conflict, mismatchMerge.Status);
            Assert.Equal(hubPreSha, RunGit(wsDir, "rev-parse", "HEAD"));
            RunGit(mainProjADir, "checkout", "main");
            RunGit(mainProjADir, "branch", "-D", "other-branch");

            // 4. Block on merge conflict -> exact conflictFiles reported AND zero repos mutated!
            File.WriteAllText(Path.Combine(mainProjADir, "app.cs"), "line-1-from-main-conflict\nline-2\nline-3\n");
            RunGit(mainProjADir, "add", "app.cs");
            RunGit(mainProjADir, "commit", "-m", "conflicting main commit");
            var projAConflictSha = RunGit(mainProjADir, "rev-parse", "HEAD");

            var conflictPreview = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wt-merge-1/merge-preview", new { }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, conflictPreview.Status);
            Assert.False(conflictPreview.Json!["canMergeAll"]!.GetValue<bool>());
            Assert.Equal(1, conflictPreview.Json["conflictReposCount"]!.GetValue<int>());
            var conflictRepo = conflictPreview.Json["repos"]!.AsArray().First(r => r!["repoPath"]!.GetValue<string>() == "luna/proj-a")!;
            Assert.True(conflictRepo["hasConflicts"]!.GetValue<bool>());
            Assert.Contains("app.cs", conflictRepo["conflictFiles"]!.AsArray().Select(f => f!.GetValue<string>()));

            var conflictMerge = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wt-merge-1/merge", new { }, hostHeaders);
            Assert.Equal(HttpStatusCode.Conflict, conflictMerge.Status);
            Assert.Equal("merge_conflict", conflictMerge.Json!["code"]!.GetValue<string>());
            // Hub MUST NOT have been merged when proj-a conflicted!
            Assert.Equal(hubPreSha, RunGit(wsDir, "rev-parse", "HEAD"));
            Assert.Equal(projAConflictSha, RunGit(mainProjADir, "rev-parse", "HEAD"));
            Assert.Equal(string.Empty, RunGit(mainProjADir, "status", "--porcelain"));

            // 5. Clean multi-repo merge succeeds across Hub + luna/proj-a + leaves untouched aster-js/pkg-b unchanged
            var cleanWt = await SendJsonAsync(client, HttpMethod.Post, "/worktrees", new
            {
                id = "wt-clean-1",
                rootFolders = new[] { "luna", "aster-js" }
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.Created, cleanWt.Status);

            var cleanHubDir = Path.Combine(wtDir, "wt-clean-1");
            var cleanProjADir = Path.Combine(cleanHubDir, "luna", "proj-a");
            File.WriteAllText(Path.Combine(cleanHubDir, "hub-new.txt"), "clean hub change\n");
            RunGit(cleanHubDir, "add", "hub-new.txt");
            RunGit(cleanHubDir, "commit", "-m", "clean hub change");

            File.WriteAllText(Path.Combine(cleanProjADir, "feature.cs"), "// clean feature\n");
            RunGit(cleanProjADir, "add", "feature.cs");
            RunGit(cleanProjADir, "commit", "-m", "clean proj-a feature");

            var cleanPreview = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wt-clean-1/merge-preview", new { }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, cleanPreview.Status);
            Assert.True(cleanPreview.Json!["canMergeAll"]!.GetValue<bool>());
            Assert.Equal(2, cleanPreview.Json["reposToMergeCount"]!.GetValue<int>());

            var cleanMerge = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wt-clean-1/merge", new { }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, cleanMerge.Status);
            Assert.True(cleanMerge.Json!["ok"]!.GetValue<bool>());
            Assert.True(File.Exists(Path.Combine(wsDir, "hub-new.txt")));
            Assert.True(File.Exists(Path.Combine(mainProjADir, "feature.cs")));
            Assert.NotEqual(projAPreSha, RunGit(mainProjADir, "rev-parse", "HEAD"));

            // 6. Clean non-forced delete after merge succeeds and cleans up branches & metadata
            var cleanDelete = await SendJsonAsync(client, HttpMethod.Delete, "/worktrees/wt-clean-1?force=false&deleteBranches=true", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, cleanDelete.Status);
            Assert.False(Directory.Exists(Path.Combine(wtDir, "wt-clean-1")));
            Assert.False(File.Exists(Path.Combine(wtDir, ".luna-meta", "wt-clean-1.json")));
            Assert.DoesNotContain("wt/wt-clean-1", RunGit(mainProjADir, "branch", "--list"));

            // 7. Invalid merge strategy rejected with 400
            var badStrategy = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wt-merge-1/merge-preview", new { strategy = "rebase" }, hostHeaders);
            Assert.Equal(HttpStatusCode.BadRequest, badStrategy.Status);
        }
        finally
        {
            TryCleanup(root);
        }
    }

    [Fact]
    public async Task Repos_Inspect_InitLocalOnly_And_BindRemote_WorkSafely()
    {
        var (root, wsDir, wtDir) = CreateCompositeRepoFixture();
        var emptyGitConfig = Path.Combine(root, "empty-gitconfig");
        File.WriteAllText(emptyGitConfig, string.Empty);

        var prevGlobalConfig = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL");
        var prevNoSystem = Environment.GetEnvironmentVariable("GIT_CONFIG_NOSYSTEM");

        try
        {
            const string adminToken = "repos-mgmt-secret";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken));

            var port = await host.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            var hostHeaders = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

            // 1. GET /repos classifies git-remote, git-local-only, not-git accurately
            var snap = await SendJsonAsync(client, HttpMethod.Get, "/repos?rootFolders=luna,aster-js", null, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, snap.Status);
            Assert.Equal("git-local-only", snap.Json!["hub"]!["status"]!.GetValue<string>());

            var repos = snap.Json["repos"]!.AsArray();
            Assert.Equal("git-local-only", repos.First(r => r!["repoPath"]!.GetValue<string>() == "luna/proj-a")!["status"]!.GetValue<string>());
            Assert.Equal("git-remote", repos.First(r => r!["repoPath"]!.GetValue<string>() == "aster-js/pkg-b")!["status"]!.GetValue<string>());
            Assert.Equal("not-git", repos.First(r => r!["repoPath"]!.GetValue<string>() == "luna/not-git")!["status"]!.GetValue<string>());

            // 2. POST /repos/init refuses missing git identity when neither git config nor request provides it
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", emptyGitConfig);
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");

            var noIdInit = await SendJsonAsync(client, HttpMethod.Post, "/repos/init", new
            {
                repoPaths = new[] { "luna/not-git", "luna/proj-a" },
                defaultBranch = "main",
                createInitialCommit = true
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, noIdInit.Status);
            Assert.False(noIdInit.Json!["ok"]!.GetValue<bool>());
            var noIdResults = noIdInit.Json["results"]!.AsArray();
            Assert.Equal("git_identity_missing", noIdResults[0]!["code"]!.GetValue<string>());
            Assert.Equal("repo_already_git", noIdResults[1]!["code"]!.GetValue<string>());
            Assert.False(Directory.Exists(Path.Combine(wsDir, "luna", "not-git", ".git")));

            // 3. POST /repos/init succeeds with explicit gitUserName / gitUserEmail (local-only, zero remotes, safety .gitignore)
            var okInit = await SendJsonAsync(client, HttpMethod.Post, "/repos/init", new
            {
                repoPaths = new[] { "luna/not-git" },
                defaultBranch = "main",
                createInitialCommit = true,
                gitUserName = "Luna User",
                gitUserEmail = "user@luna.local"
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, okInit.Status);
            Assert.True(okInit.Json!["ok"]!.GetValue<bool>());
            var initItem = okInit.Json["results"]![0]!;
            Assert.Equal("main", initItem["branch"]!.GetValue<string>());
            Assert.NotEmpty(initItem["initialCommitSha"]!.GetValue<string>());
            var gitignoreText = File.ReadAllText(Path.Combine(wsDir, "luna", "not-git", ".gitignore"));
            Assert.Contains("node_modules/", gitignoreText);
            Assert.Contains("*.db", gitignoreText);
            Assert.Equal(string.Empty, RunGit(Path.Combine(wsDir, "luna", "not-git"), "remote"));

            // 4. POST /repos/bind-remote attaches origin + upstream without pushing, and refuses overwrite unless force=true
            var bindRes = await SendJsonAsync(client, HttpMethod.Post, "/repos/bind-remote", new
            {
                repoPath = "luna/not-git",
                originUrl = "https://example.invalid/luna/not-git.git",
                upstreamUrl = "https://example.invalid/upstream/not-git.git",
                force = false
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, bindRes.Status);
            Assert.Equal("git-remote", bindRes.Json!["status"]!.GetValue<string>());
            Assert.Equal("https://example.invalid/luna/not-git.git", bindRes.Json["originUrl"]!.GetValue<string>());
            Assert.Equal("https://example.invalid/upstream/not-git.git", bindRes.Json["upstreamUrl"]!.GetValue<string>());

            var bindConflict = await SendJsonAsync(client, HttpMethod.Post, "/repos/bind-remote", new
            {
                repoPath = "luna/not-git",
                originUrl = "https://example.invalid/luna/new-origin.git",
                force = false
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.Conflict, bindConflict.Status);
            Assert.Equal("remote_already_exists", bindConflict.Json!["code"]!.GetValue<string>());

            var bindForce = await SendJsonAsync(client, HttpMethod.Post, "/repos/bind-remote", new
            {
                repoPath = "luna/not-git",
                originUrl = "https://example.invalid/luna/new-origin.git",
                force = true
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, bindForce.Status);
            Assert.Equal("https://example.invalid/luna/new-origin.git", bindForce.Json!["originUrl"]!.GetValue<string>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", prevGlobalConfig);
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", prevNoSystem);
            TryCleanup(root);
        }
    }

    [Fact]
    public async Task WorktreeBoundPtySession_SetsCwdAndEnv_FailsFastOnMissingWorktree_And_ReportsHealthCapabilities()
    {
        if (!OperatingSystem.IsLinux()) return;

        var (root, wsDir, wtDir) = CreateCompositeRepoFixture();
        try
        {
            const string adminToken = "wt-pty-secret";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken,
                IdleTimeoutMs: 300));

            var port = await host.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            var hostHeaders = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

            // 1. Health endpoint reports additive capability flags
            var health = await SendJsonAsync(client, HttpMethod.Get, "/health");
            Assert.Equal(HttpStatusCode.OK, health.Status);
            Assert.True(health.Json!["fsSupported"]!.GetValue<bool>());
            Assert.True(health.Json["worktreesSupported"]!.GetValue<bool>());
            Assert.Equal(wtDir, health.Json["worktreesDir"]!.GetValue<string>());
            Assert.Equal("2.1.0", health.Json["bridgeVersion"]!.GetValue<string>());
            Assert.True(health.Json["gitOpsSupported"]!.GetValue<bool>());

            // 2. Creating a session with an unknown worktreeId fails fast with 404 (never falls back to /workspace)
            var badWt = await SendJsonAsync(client, HttpMethod.Post, "/sessions", new
            {
                name = "BadWt",
                command = "pwd",
                worktreeId = "does-not-exist"
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.NotFound, badWt.Status);
            Assert.Equal("worktree_not_found", badWt.Json!["code"]!.GetValue<string>());

            // 3. Create worktree wi-pty-1
            var wtRes = await SendJsonAsync(client, HttpMethod.Post, "/worktrees", new
            {
                id = "wi-pty-1",
                kind = "workitem",
                rootFolders = new[] { "luna", "aster-js" }
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.Created, wtRes.Status);
            var expectedWtPath = wtRes.Json!["path"]!.GetValue<string>();

            // 4. Escaping CWD on worktree session returns 403
            var escapeCwd = await SendJsonAsync(client, HttpMethod.Post, "/sessions", new
            {
                name = "EscapeCwd",
                command = "pwd",
                worktreeId = "wi-pty-1",
                cwd = "../../etc"
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.Forbidden, escapeCwd.Status);
            Assert.Equal("path_outside_worktree", escapeCwd.Json!["code"]!.GetValue<string>());

            // 5. Valid worktree session runs in <WorktreesDir>/wi-pty-1 with LUNA_WORKTREE_* set and admin token stripped
            var sessRes = await SendJsonAsync(client, HttpMethod.Post, "/sessions", new
            {
                id = "wt-sess-1",
                name = "WtPty",
                worktreeId = "wi-pty-1",
                command = "echo PWD:$(pwd); env | grep -E '^(LUNA_WORKTREE_|LUNA_BRIDGE_ADMIN_TOKEN)' ; sleep 0.1"
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.Created, sessRes.Status);
            Assert.Equal("wi-pty-1", sessRes.Json!["worktreeId"]!.GetValue<string>());
            Assert.Equal(expectedWtPath, sessRes.Json["cwd"]!.GetValue<string>());

            var sess = host.Core.GetSession("wt-sess-1")!;
            for (var i = 0; i < 40 && sess.IsRunning; i++) await Task.Delay(50);

            var hist = sess.ToHistoryDto().History;
            Assert.Contains($"PWD:{expectedWtPath}", hist);
            Assert.Contains("LUNA_WORKTREE_ID=wi-pty-1", hist);
            Assert.Contains($"LUNA_WORKTREE_PATH={expectedWtPath}", hist);
            Assert.Contains("LUNA_WORKTREE_BRANCH=wi/wi-pty-1", hist);
            Assert.DoesNotContain("LUNA_BRIDGE_ADMIN_TOKEN=", hist);
        }
        finally
        {
            TryCleanup(root);
        }
    }

    [Fact]
    public async Task EdgeCases_UnbornChildIdempotency_NestedRepoConflictRollback_And_ThreeWayMergeGuards()
    {
        var (root, wsDir, wtDir) = CreateCompositeRepoFixture();
        var emptyGitConfig = Path.Combine(root, "empty-gitconfig");
        File.WriteAllText(emptyGitConfig, string.Empty);

        var prevGlobalConfig = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL");
        var prevNoSystem = Environment.GetEnvironmentVariable("GIT_CONFIG_NOSYSTEM");

        try
        {
            // Add an unborn child Git repo (0 commits) under luna/unborn-repo
            var unbornDir = Path.Combine(wsDir, "luna", "unborn-repo");
            Directory.CreateDirectory(unbornDir);
            RunGit(unbornDir, "init", "-b", "main");

            const string adminToken = "wt-edge-secret";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken));

            var port = await host.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            var hostHeaders = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

            // 1. Unborn child repo does not break creation OR subsequent idempotent POST /worktrees (also tests empty repoPaths: [])
            var createUnborn = await SendJsonAsync(client, HttpMethod.Post, "/worktrees", new
            {
                id = "wt-unborn-1",
                rootFolders = new[] { "luna", "aster-js" },
                repoPaths = Array.Empty<string>(),
                idempotent = true
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.Created, createUnborn.Status);
            var unbornEntry = createUnborn.Json!["repos"]!.AsArray().First(r => r!["repoPath"]!.GetValue<string>() == "luna/unborn-repo")!;
            Assert.Contains("no commits", unbornEntry["error"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);

            var idemUnborn = await SendJsonAsync(client, HttpMethod.Post, "/worktrees", new
            {
                id = "wt-unborn-1",
                rootFolders = new[] { "luna", "aster-js" },
                idempotent = true
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, idemUnborn.Status);

            // 2. Three-way merge checks: diverge main & worktree on non-conflicting files
            var wtProjADir = Path.Combine(wtDir, "wt-unborn-1", "luna", "proj-a");
            var mainProjADir = Path.Combine(wsDir, "luna", "proj-a");
            File.WriteAllText(Path.Combine(wtProjADir, "wt-side.txt"), "from worktree\n");
            RunGit(wtProjADir, "add", "wt-side.txt");
            RunGit(wtProjADir, "commit", "-m", "wt side commit");

            File.WriteAllText(Path.Combine(mainProjADir, "main-side.txt"), "from main\n");
            RunGit(mainProjADir, "add", "main-side.txt");
            RunGit(mainProjADir, "commit", "-m", "main side commit");

            // 2a. ff-only strategy blocks diverged branch
            var ffOnlyPreview = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wt-unborn-1/merge-preview", new
            {
                strategy = "ff-only"
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, ffOnlyPreview.Status);
            Assert.False(ffOnlyPreview.Json!["canMergeAll"]!.GetValue<bool>());

            // 2b. Three-way merge without configured Git identity blocks pre-flight before mutating any repo
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", emptyGitConfig);
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
            var noIdMerge = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wt-unborn-1/merge", new { strategy = "merge" }, hostHeaders);
            Assert.Equal(HttpStatusCode.Conflict, noIdMerge.Status);
            Assert.Equal("merge_blocked", noIdMerge.Json!["code"]!.GetValue<string>());

            // 2c. Configure local repo Git identity -> three-way merge succeeds cleanly!
            RunGit(mainProjADir, "config", "user.name", "Luna Test");
            RunGit(mainProjADir, "config", "user.email", "test@luna.local");
            var okThreeWay = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wt-unborn-1/merge", new { strategy = "merge" }, hostHeaders);
            Assert.Equal(HttpStatusCode.OK, okThreeWay.Status);
            Assert.True(okThreeWay.Json!["ok"]!.GetValue<bool>());
            Assert.True(File.Exists(Path.Combine(mainProjADir, "wt-side.txt")));
            Assert.True(File.Exists(Path.Combine(mainProjADir, "main-side.txt")));

            // 3. Nested repo conflict: if Hub tracks a file inside a child repo dir, creation aborts with 409 nested_repo_conflict & rolls back cleanly
            var conflictChild = Path.Combine(wsDir, "luna", "tracked-child");
            Directory.CreateDirectory(conflictChild);
            File.WriteAllText(Path.Combine(conflictChild, "tracked-by-hub.txt"), "hub owns me\n");
            RunGit(wsDir, "add", "-f", "luna/tracked-child/tracked-by-hub.txt");
            RunGit(wsDir, "commit", "-m", "hub accidentally tracks child file");

            RunGit(conflictChild, "init", "-b", "main");
            File.WriteAllText(Path.Combine(conflictChild, "child.txt"), "child file\n");
            RunGit(conflictChild, "add", "child.txt");
            RunGit(conflictChild, "commit", "-m", "child init");

            var nestedConflict = await SendJsonAsync(client, HttpMethod.Post, "/worktrees", new
            {
                id = "wt-nested-conflict",
                rootFolders = new[] { "luna", "aster-js" }
            }, hostHeaders);
            Assert.Equal(HttpStatusCode.Conflict, nestedConflict.Status);
            Assert.Equal("nested_repo_conflict", nestedConflict.Json!["code"]!.GetValue<string>());
            Assert.False(Directory.Exists(Path.Combine(wtDir, "wt-nested-conflict")));
            Assert.DoesNotContain("wt/wt-nested-conflict", RunGit(wsDir, "branch", "--list"));
            Assert.DoesNotContain("wt/wt-nested-conflict", RunGit(mainProjADir, "branch", "--list"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", prevGlobalConfig);
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", prevNoSystem);
            TryCleanup(root);
        }
    }
}
