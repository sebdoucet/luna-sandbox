using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LunaTerminalBridge;
using Xunit;

namespace LunaSandboxApi.Tests;

public sealed class GitBridgeIntegrationTests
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

    private static string RunGit(string dir, string? isolatedHome, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("user.name=Fixture Author");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("user.email=fixture@luna.local");
        foreach (var a in args) psi.ArgumentList.Add(a);

        if (!string.IsNullOrEmpty(isolatedHome))
        {
            psi.Environment["HOME"] = isolatedHome;
            psi.Environment["XDG_CONFIG_HOME"] = Path.Combine(isolatedHome, ".config");
            psi.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(isolatedHome, ".gitconfig");
            psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        }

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

    private static (string Root, string WorkspaceDir, string WorktreesDir, string HomeDir, string BareOriginDir) CreateFixtureWithRemote()
    {
        var root = Path.Combine(Path.GetTempPath(), $"luna-git-bridge-test-{Guid.NewGuid():N}");
        var wsDir = Path.Combine(root, "workspace");
        var wtDir = Path.Combine(root, "worktrees");
        var homeDir = Path.Combine(root, "home");
        var bareOriginDir = Path.Combine(root, "origin-proj-a.git");

        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(wtDir);
        Directory.CreateDirectory(homeDir);
        Directory.CreateDirectory(bareOriginDir);

        // Bare remote for luna/proj-a
        RunGit(bareOriginDir, homeDir, "init", "--bare", "-b", "main");

        // Hub repo
        RunGit(wsDir, homeDir, "init", "-b", "main");
        File.WriteAllText(Path.Combine(wsDir, ".gitignore"), "/luna/*\n/aster-js/*\n");
        File.WriteAllText(Path.Combine(wsDir, "README.md"), "# Hub\nline 1\n");
        RunGit(wsDir, homeDir, "add", "-A");
        RunGit(wsDir, homeDir, "commit", "-m", "hub init");

        // Child repo 1: luna/proj-a (with bare origin remote)
        var projA = Path.Combine(wsDir, "luna", "proj-a");
        Directory.CreateDirectory(projA);
        RunGit(projA, homeDir, "init", "-b", "main");
        File.WriteAllText(Path.Combine(projA, "app.txt"), "v1\nshared-line\n");
        File.WriteAllText(Path.Combine(projA, "keep.txt"), "keep-1\n");
        RunGit(projA, homeDir, "add", "-A");
        RunGit(projA, homeDir, "commit", "-m", "proj-a init");
        RunGit(projA, homeDir, "remote", "add", "origin", bareOriginDir);
        RunGit(projA, homeDir, "push", "-u", "origin", "main");

        // Child repo 2: luna/unborn (0 commits, no remote)
        var unborn = Path.Combine(wsDir, "luna", "unborn");
        Directory.CreateDirectory(unborn);
        RunGit(unborn, homeDir, "init", "-b", "main");

        return (root, wsDir, wtDir, homeDir, bareOriginDir);
    }

    private static void TryCleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 1. Unit tests: Porcelain v1 Detailed Parsing, Validators & GitDir Resolve
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ParsePorcelainV1Detailed_PreservesExactXYCodes_AndClassifiesAllStates()
    {
        var sample = string.Join('\n',
        [
            "M  staged-only.ts",
            " M unstaged-only.ts",
            "MM both-staged-and-unstaged.ts",
            "A  added-staged.ts",
            "AM added-then-edited.ts",
            "D  deleted-staged.ts",
            "R  old/name.ts -> new/name.ts",
            "?? untracked.ts",
            "UU conflicted.ts",
            "!! ignored.log"
        ]) + "\n";

        var entries = BridgeGitRunner.ParsePorcelainV1Detailed(sample);

        // Ignored "!!" must be skipped
        Assert.Equal(9, entries.Count);

        var mStaged = entries[0];
        Assert.Equal("M ", mStaged.Code);
        Assert.Equal('M', mStaged.IndexStatus);
        Assert.Equal(' ', mStaged.WorkTreeStatus);
        Assert.True(mStaged.IsStaged);
        Assert.False(mStaged.IsUnstaged);
        Assert.False(mStaged.IsUntracked);
        Assert.False(mStaged.IsConflicted);

        var mUnstaged = entries[1];
        Assert.Equal(" M", mUnstaged.Code);
        Assert.Equal(' ', mUnstaged.IndexStatus);
        Assert.Equal('M', mUnstaged.WorkTreeStatus);
        Assert.False(mUnstaged.IsStaged);
        Assert.True(mUnstaged.IsUnstaged);

        var mm = entries[2];
        Assert.Equal("MM", mm.Code);
        Assert.True(mm.IsStaged);
        Assert.True(mm.IsUnstaged);
        Assert.False(mm.IsUntracked);
        Assert.False(mm.IsConflicted);

        var aStaged = entries[3];
        Assert.Equal("A ", aStaged.Code);
        Assert.True(aStaged.IsStaged);
        Assert.False(aStaged.IsUnstaged);

        var am = entries[4];
        Assert.Equal("AM", am.Code);
        Assert.True(am.IsStaged);
        Assert.True(am.IsUnstaged);

        var dStaged = entries[5];
        Assert.Equal("D ", dStaged.Code);
        Assert.True(dStaged.IsStaged);
        Assert.False(dStaged.IsUnstaged);

        var renamed = entries[6];
        Assert.Equal("R ", renamed.Code);
        Assert.Equal("new/name.ts", renamed.NormalizedPath);
        Assert.Equal("old/name.ts", renamed.OrigPath);
        Assert.True(renamed.IsStaged);
        Assert.False(renamed.IsUnstaged);

        var untracked = entries[7];
        Assert.Equal("??", untracked.Code);
        Assert.True(untracked.IsUntracked);
        Assert.False(untracked.IsStaged);
        Assert.False(untracked.IsUnstaged);

        var conflicted = entries[8];
        Assert.Equal("UU", conflicted.Code);
        Assert.True(conflicted.IsConflicted);
        Assert.False(conflicted.IsStaged);
        Assert.False(conflicted.IsUnstaged);
    }

    [Fact]
    public void Validators_GitRemoteName_And_SshHost_EnforceStrictRules()
    {
        Assert.True(TerminalTextPatterns.IsValidGitRemoteName("origin"));
        Assert.True(TerminalTextPatterns.IsValidGitRemoteName("upstream_2.0-prod"));
        Assert.False(TerminalTextPatterns.IsValidGitRemoteName("-origin"));
        Assert.False(TerminalTextPatterns.IsValidGitRemoteName("origin/main"));
        Assert.False(TerminalTextPatterns.IsValidGitRemoteName("origin name"));
        Assert.False(TerminalTextPatterns.IsValidGitRemoteName("origin\n"));

        Assert.True(TerminalTextPatterns.IsValidSshHost("github.com"));
        Assert.True(TerminalTextPatterns.IsValidSshHost("GitLab.Example-1.internal"));
        Assert.True(TerminalTextPatterns.IsValidSshHost("a"));
        Assert.False(TerminalTextPatterns.IsValidSshHost("-oProxyCommand=id"));
        Assert.False(TerminalTextPatterns.IsValidSshHost(".github.com"));
        Assert.False(TerminalTextPatterns.IsValidSshHost("github.com."));
        Assert.False(TerminalTextPatterns.IsValidSshHost("git..hub.com"));
        Assert.False(TerminalTextPatterns.IsValidSshHost("github.com\n"));
        Assert.False(TerminalTextPatterns.IsValidSshHost("git@github.com"));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. Health, Host Auth Enforcement & Scoped Diffs + Multi-Repo Summary
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Health_Auth_ScopedDiffs_And_MultiRepoSummary()
    {
        var (root, wsDir, wtDir, homeDir, _) = CreateFixtureWithRemote();
        try
        {
            const string adminToken = "git-bridge-secret";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken,
                HomeDir: homeDir));

            var port = await host.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            var headers = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

            // Health reports 2.1.0 + gitOpsSupported
            var health = await SendJsonAsync(client, HttpMethod.Get, "/health");
            Assert.Equal(HttpStatusCode.OK, health.Status);
            Assert.Equal("2.1.0", health.Json!["bridgeVersion"]!.GetValue<string>());
            Assert.True(health.Json["gitOpsSupported"]!.GetValue<bool>());

            // Every /worktrees/{wt}/git/* and /git/* route rejects missing/invalid token with 403
            var protectedCalls = new (HttpMethod Method, string Path, object? Body)[]
            {
                (HttpMethod.Get, "/worktrees/main/git/summary", null),
                (HttpMethod.Post, "/worktrees/main/git/stage", new { repoPath = ".", all = true }),
                (HttpMethod.Post, "/worktrees/main/git/unstage", new { repoPath = ".", all = true }),
                (HttpMethod.Post, "/worktrees/main/git/commit", new { repoPath = ".", message = "x" }),
                (HttpMethod.Post, "/worktrees/main/git/fetch", new { repoPath = "." }),
                (HttpMethod.Post, "/worktrees/main/git/rebase", new { repoPath = ".", targetRef = "main" }),
                (HttpMethod.Post, "/worktrees/main/git/push", new { repoPath = "." }),
                (HttpMethod.Put, "/git/identity", new { userName = "A", userEmail = "a@b.c" }),
                (HttpMethod.Put, "/git/ssh-key", new { privateKeyPem = "-----BEGIN OPENSSH PRIVATE KEY-----\nx\n-----END OPENSSH PRIVATE KEY-----\n" }),
                (HttpMethod.Delete, "/git/ssh-key", null),
                (HttpMethod.Post, "/git/ssh-test", new { host = "github.com", port = 22 })
            };

            foreach (var (method, path, body) in protectedCalls)
            {
                var unauth = await SendJsonAsync(client, method, path, body);
                Assert.Equal(HttpStatusCode.Forbidden, unauth.Status);

                var badTok = await SendJsonAsync(client, method, path, body,
                    new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = "wrong-token" });
                Assert.Equal(HttpStatusCode.Forbidden, badTok.Status);
            }

            // Create MM state in luna/proj-a/app.txt: HEAD=v1, index=v2, working tree=v3
            var projADir = Path.Combine(wsDir, "luna", "proj-a");
            var appFile = Path.Combine(projADir, "app.txt");
            File.WriteAllText(appFile, "v2\nshared-line\n");
            RunGit(projADir, homeDir, "add", "app.txt");
            File.WriteAllText(appFile, "v3\nshared-line\n");
            // Also add an untracked file
            File.WriteAllText(Path.Combine(projADir, "new-untracked.txt"), "hello-untracked\n");

            // Scoped diff: staged -> v1 -> v2
            var stagedDiff = await SendJsonAsync(
                client,
                HttpMethod.Get,
                "/fs/diff?worktree=main&path=luna/proj-a/app.txt&scope=staged",
                headers: headers);
            Assert.Equal(HttpStatusCode.OK, stagedDiff.Status);
            Assert.Equal("staged", stagedDiff.Json!["scope"]!.GetValue<string>());
            Assert.True(stagedDiff.Json["hasChanges"]!.GetValue<bool>());
            Assert.Equal("M", stagedDiff.Json["status"]!.GetValue<string>());
            var stagedPatch = stagedDiff.Json["diff"]!.GetValue<string>();
            Assert.Contains("-v1", stagedPatch);
            Assert.Contains("+v2", stagedPatch);
            Assert.DoesNotContain("+v3", stagedPatch);

            // Scoped diff: unstaged -> v2 -> v3
            var unstagedDiff = await SendJsonAsync(
                client,
                HttpMethod.Get,
                "/fs/diff?worktree=main&path=luna/proj-a/app.txt&scope=unstaged",
                headers: headers);
            Assert.Equal(HttpStatusCode.OK, unstagedDiff.Status);
            Assert.Equal("unstaged", unstagedDiff.Json!["scope"]!.GetValue<string>());
            Assert.True(unstagedDiff.Json["hasChanges"]!.GetValue<bool>());
            Assert.Equal("M", unstagedDiff.Json["status"]!.GetValue<string>());
            var unstagedPatch = unstagedDiff.Json["diff"]!.GetValue<string>();
            Assert.Contains("-v2", unstagedPatch);
            Assert.Contains("+v3", unstagedPatch);
            Assert.DoesNotContain("-v1", unstagedPatch);

            // Scoped diff: all -> v1 -> v3
            var allDiff = await SendJsonAsync(
                client,
                HttpMethod.Get,
                "/fs/diff?worktree=main&path=luna/proj-a/app.txt&scope=all",
                headers: headers);
            Assert.Equal(HttpStatusCode.OK, allDiff.Status);
            Assert.Equal("all", allDiff.Json!["scope"]!.GetValue<string>());
            var allPatch = allDiff.Json["diff"]!.GetValue<string>();
            Assert.Contains("-v1", allPatch);
            Assert.Contains("+v3", allPatch);

            // Untracked file: scope=staged returns clean, scope=unstaged synthesizes new-file diff
            var untrackedStaged = await SendJsonAsync(
                client,
                HttpMethod.Get,
                "/fs/diff?worktree=main&path=luna/proj-a/new-untracked.txt&scope=staged",
                headers: headers);
            Assert.Equal(HttpStatusCode.OK, untrackedStaged.Status);
            Assert.False(untrackedStaged.Json!["hasChanges"]!.GetValue<bool>());
            Assert.Equal("clean", untrackedStaged.Json["status"]!.GetValue<string>());
            Assert.Equal(string.Empty, untrackedStaged.Json["diff"]!.GetValue<string>());

            var untrackedUnstaged = await SendJsonAsync(
                client,
                HttpMethod.Get,
                "/fs/diff?worktree=main&path=luna/proj-a/new-untracked.txt&scope=unstaged",
                headers: headers);
            Assert.Equal(HttpStatusCode.OK, untrackedUnstaged.Status);
            Assert.True(untrackedUnstaged.Json!["hasChanges"]!.GetValue<bool>());
            Assert.Equal("??", untrackedUnstaged.Json["status"]!.GetValue<string>());
            Assert.Contains("+hello-untracked", untrackedUnstaged.Json["diff"]!.GetValue<string>());

            // Invalid scope -> 400 invalid_diff_scope
            var badScope = await SendJsonAsync(
                client,
                HttpMethod.Get,
                "/fs/diff?worktree=main&path=luna/proj-a/app.txt&scope=invalid",
                headers: headers);
            Assert.Equal(HttpStatusCode.BadRequest, badScope.Status);
            Assert.Equal("invalid_diff_scope", badScope.Json!["code"]!.GetValue<string>());

            // Summary reflects MM file in BOTH stagedFiles and unstagedFiles, plus hasGitIdentity == false
            var summary = await SendJsonAsync(client, HttpMethod.Get, "/worktrees/main/git/summary?rootFolders=luna", headers: headers);
            Assert.Equal(HttpStatusCode.OK, summary.Status);
            Assert.Equal(1, summary.Json!["totalStagedFiles"]!.GetValue<int>());
            Assert.Equal(1, summary.Json["totalUnstagedFiles"]!.GetValue<int>());
            Assert.Equal(1, summary.Json["totalUntrackedFiles"]!.GetValue<int>());

            var reposArr = summary.Json["repos"]!.AsArray();
            var projARepo = reposArr.First(r => r!["repoPath"]!.GetValue<string>() == "luna/proj-a")!;
            Assert.False(projARepo["hasGitIdentity"]!.GetValue<bool>());
            Assert.True(projARepo["hasRemote"]!.GetValue<bool>());
            Assert.Equal("origin/main", projARepo["upstreamBranch"]!.GetValue<string>());
            Assert.Single(projARepo["stagedFiles"]!.AsArray());
            Assert.Single(projARepo["unstagedFiles"]!.AsArray());
            Assert.Single(projARepo["untrackedFiles"]!.AsArray());
            Assert.Equal("MM", projARepo["stagedFiles"]![0]!["code"]!.GetValue<string>());
            Assert.Equal("luna/proj-a/app.txt", projARepo["stagedFiles"]![0]!["path"]!.GetValue<string>());
            Assert.Equal("app.txt", projARepo["stagedFiles"]![0]!["repoRelPath"]!.GetValue<string>());
        }
        finally
        {
            TryCleanup(root);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. Stage, Unstage (including rename & unborn HEAD), Path Guards & Commit
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Stage_Unstage_PathSecurity_And_Commit_IncludingAmendAndUnbornHead()
    {
        var (root, wsDir, wtDir, homeDir, _) = CreateFixtureWithRemote();
        try
        {
            const string adminToken = "stage-commit-secret";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken,
                HomeDir: homeDir));

            var port = await host.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            var headers = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

            var projADir = Path.Combine(wsDir, "luna", "proj-a");
            var unbornDir = Path.Combine(wsDir, "luna", "unborn");

            // Path confinement guards on stage
            var traversalRes = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/stage", new
            {
                repoPath = "luna/proj-a",
                paths = new[] { "../outside.txt" }
            }, headers);
            Assert.Equal(HttpStatusCode.Forbidden, traversalRes.Status);
            Assert.Equal("path_outside_worktree", traversalRes.Json!["code"]!.GetValue<string>());

            var absRes = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/stage", new
            {
                repoPath = "luna/proj-a",
                paths = new[] { "/etc/passwd" }
            }, headers);
            Assert.Equal(HttpStatusCode.Forbidden, absRes.Status);
            Assert.Equal("path_outside_worktree", absRes.Json!["code"]!.GetValue<string>());

            var gitMetaRes = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/stage", new
            {
                repoPath = "luna/proj-a",
                paths = new[] { ".git/config" }
            }, headers);
            Assert.Equal(HttpStatusCode.Forbidden, gitMetaRes.Status);
            Assert.Equal("path_forbidden", gitMetaRes.Json!["code"]!.GetValue<string>());

            // Stage single file using worktree-relative path and repo-relative path
            File.WriteAllText(Path.Combine(projADir, "file1.txt"), "one\n");
            File.WriteAllText(Path.Combine(projADir, "file2.txt"), "two\n");

            var stageOne = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/stage", new
            {
                repoPath = "luna/proj-a",
                paths = new[] { "luna/proj-a/file1.txt" }
            }, headers);
            Assert.Equal(HttpStatusCode.OK, stageOne.Status);
            Assert.Single(stageOne.Json!["repo"]!["stagedFiles"]!.AsArray());
            Assert.Single(stageOne.Json["repo"]!["untrackedFiles"]!.AsArray());

            // Stage all
            var stageAll = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/stage", new
            {
                repoPath = "luna/proj-a",
                all = true
            }, headers);
            Assert.Equal(HttpStatusCode.OK, stageAll.Status);
            Assert.Equal(2, stageAll.Json!["repo"]!["stagedFiles"]!.AsArray().Count);
            Assert.Empty(stageAll.Json["repo"]!["untrackedFiles"]!.AsArray());

            // Unstage single file (repo-relative)
            var unstageOne = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/unstage", new
            {
                repoPath = "luna/proj-a",
                paths = new[] { "file2.txt" }
            }, headers);
            Assert.Equal(HttpStatusCode.OK, unstageOne.Status);
            Assert.Single(unstageOne.Json!["repo"]!["stagedFiles"]!.AsArray());
            Assert.Single(unstageOne.Json["repo"]!["untrackedFiles"]!.AsArray());

            // Unstage rename cleanly restores both old and new entries
            RunGit(projADir, homeDir, "mv", "keep.txt", "keep-renamed.txt");
            var unstageRename = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/unstage", new
            {
                repoPath = "luna/proj-a",
                paths = new[] { "keep-renamed.txt" }
            }, headers);
            Assert.Equal(HttpStatusCode.OK, unstageRename.Status);
            var stagedAfterRenameUnstage = unstageRename.Json!["repo"]!["stagedFiles"]!.AsArray();
            Assert.Single(stagedAfterRenameUnstage);
            Assert.Equal("file1.txt", stagedAfterRenameUnstage[0]!["repoRelPath"]!.GetValue<string>());

            // Restore keep.txt for clean commit testing
            File.Move(Path.Combine(projADir, "keep-renamed.txt"), Path.Combine(projADir, "keep.txt"));

            // Unstage all
            var unstageAll = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/unstage", new
            {
                repoPath = "luna/proj-a",
                all = true
            }, headers);
            Assert.Equal(HttpStatusCode.OK, unstageAll.Status);
            Assert.Empty(unstageAll.Json!["repo"]!["stagedFiles"]!.AsArray());

            // Unborn HEAD stage & unstage (0 commits) + amend/rebase/push guards + initial commit
            File.WriteAllText(Path.Combine(unbornDir, "first.txt"), "hello unborn\n");
            var stageUnborn = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/stage", new
            {
                repoPath = "luna/unborn",
                paths = new[] { "first.txt" }
            }, headers);
            Assert.Equal(HttpStatusCode.OK, stageUnborn.Status);
            Assert.False(stageUnborn.Json!["repo"]!["hasCommits"]!.GetValue<bool>());
            Assert.Single(stageUnborn.Json["repo"]!["stagedFiles"]!.AsArray());

            var unstageUnborn = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/unstage", new
            {
                repoPath = "luna/unborn",
                paths = new[] { "first.txt" }
            }, headers);
            Assert.Equal(HttpStatusCode.OK, unstageUnborn.Status);
            Assert.Empty(unstageUnborn.Json!["repo"]!["stagedFiles"]!.AsArray());
            Assert.Single(unstageUnborn.Json["repo"]!["untrackedFiles"]!.AsArray());

            // Literal JSON null body returns 400 (never 200)
            using (var nullReq = new HttpRequestMessage(HttpMethod.Post, "/worktrees/main/git/stage"))
            {
                nullReq.Headers.TryAddWithoutValidation("X-Luna-Bridge-Token", adminToken);
                nullReq.Content = new StringContent("null", Encoding.UTF8, "application/json");
                using var nullRes = await client.SendAsync(nullReq);
                Assert.Equal(HttpStatusCode.BadRequest, nullRes.StatusCode);
            }

            // Rebase on unborn HEAD returns 409 unborn_head
            var unbornRebase = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/rebase", new
            {
                repoPath = "luna/unborn",
                targetRef = "main"
            }, headers);
            Assert.Equal(HttpStatusCode.Conflict, unbornRebase.Status);
            Assert.Equal("unborn_head", unbornRebase.Json!["code"]!.GetValue<string>());

            // Commit validation: empty message -> 400
            var emptyMsg = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/commit", new
            {
                repoPath = "luna/proj-a",
                message = "   \n  "
            }, headers);
            Assert.Equal(HttpStatusCode.BadRequest, emptyMsg.Status);
            Assert.Equal("empty_commit_message", emptyMsg.Json!["code"]!.GetValue<string>());

            // Commit without identity -> 409 git_identity_missing
            await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/stage", new
            {
                repoPath = "luna/proj-a",
                paths = new[] { "file1.txt" }
            }, headers);

            var missingIdentity = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/commit", new
            {
                repoPath = "luna/proj-a",
                message = "feat: add file1"
            }, headers);
            Assert.Equal(HttpStatusCode.Conflict, missingIdentity.Status);
            Assert.Equal("git_identity_missing", missingIdentity.Json!["code"]!.GetValue<string>());

            // Apply live identity via PUT /git/identity
            var setId = await SendJsonAsync(client, HttpMethod.Put, "/git/identity", new
            {
                userName = "Luna Bot",
                userEmail = "bot@luna.local"
            }, headers);
            Assert.Equal(HttpStatusCode.OK, setId.Status);
            Assert.Equal("Luna Bot", setId.Json!["userName"]!.GetValue<string>());
            Assert.Equal("bot@luna.local", setId.Json["userEmail"]!.GetValue<string>());

            // Commit succeeds now
            var commitOk = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/commit", new
            {
                repoPath = "luna/proj-a",
                message = "feat: add file1\n\nDetailed commit body."
            }, headers);
            Assert.Equal(HttpStatusCode.OK, commitOk.Status);
            Assert.True(commitOk.Json!["ok"]!.GetValue<bool>());
            Assert.Equal("main", commitOk.Json["branch"]!.GetValue<string>());
            Assert.Equal("feat: add file1", commitOk.Json["subject"]!.GetValue<string>());
            Assert.Equal(1, commitOk.Json["filesChanged"]!.GetValue<int>());
            var firstSha = commitOk.Json["commitSha"]!.GetValue<string>();
            Assert.Equal(40, firstSha.Length);

            // Commit with nothing staged -> 409 nothing_staged
            var nothingStaged = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/commit", new
            {
                repoPath = "luna/proj-a",
                message = "nothing"
            }, headers);
            Assert.Equal(HttpStatusCode.Conflict, nothingStaged.Status);
            Assert.Equal("nothing_staged", nothingStaged.Json!["code"]!.GetValue<string>());

            // Amend commit with file2.txt staged
            await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/stage", new
            {
                repoPath = "luna/proj-a",
                paths = new[] { "file2.txt" }
            }, headers);

            var amendOk = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/commit", new
            {
                repoPath = "luna/proj-a",
                message = "feat: add file1 and file2",
                amend = true
            }, headers);
            Assert.Equal(HttpStatusCode.OK, amendOk.Status);
            Assert.Equal("feat: add file1 and file2", amendOk.Json!["subject"]!.GetValue<string>());
            Assert.Equal(2, amendOk.Json["filesChanged"]!.GetValue<int>());
            Assert.NotEqual(firstSha, amendOk.Json["commitSha"]!.GetValue<string>());

            // Amend on unborn HEAD returns 409 no_commits_to_amend; initial commit succeeds
            var amendUnborn = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/commit", new
            {
                repoPath = "luna/unborn",
                message = "cannot amend",
                amend = true
            }, headers);
            Assert.Equal(HttpStatusCode.Conflict, amendUnborn.Status);
            Assert.Equal("no_commits_to_amend", amendUnborn.Json!["code"]!.GetValue<string>());

            await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/stage", new
            {
                repoPath = "luna/unborn",
                paths = new[] { "first.txt" }
            }, headers);
            var initialCommit = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/commit", new
            {
                repoPath = "luna/unborn",
                message = "chore: initial commit"
            }, headers);
            Assert.Equal(HttpStatusCode.OK, initialCommit.Status);
            Assert.Equal(1, initialCommit.Json!["filesChanged"]!.GetValue<int>());
            Assert.Equal("main", initialCommit.Json["branch"]!.GetValue<string>());
        }
        finally
        {
            TryCleanup(root);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 4. Fetch, Safe Auto-Abort Rebase (main + linked worktree) & Push
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Fetch_SafeAutoAbortRebase_InMainAndWorktree_And_PushWithForceWithLease()
    {
        var (root, wsDir, wtDir, homeDir, bareOriginDir) = CreateFixtureWithRemote();
        try
        {
            const string adminToken = "network-rebase-secret";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken,
                HomeDir: homeDir));

            var port = await host.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            var headers = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

            await SendJsonAsync(client, HttpMethod.Put, "/git/identity", new
            {
                userName = "Luna Tester",
                userEmail = "tester@luna.local"
            }, headers);

            // Missing remote returns 409 no_remote
            var noRemoteFetch = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/fetch", new
            {
                repoPath = "."
            }, headers);
            Assert.Equal(HttpStatusCode.Conflict, noRemoteFetch.Status);
            Assert.Equal("no_remote", noRemoteFetch.Json!["code"]!.GetValue<string>());

            // Create a separate clone to push upstream commits into bareOriginDir
            var peerDir = Path.Combine(root, "peer-clone");
            RunGit(root, homeDir, "clone", bareOriginDir, peerDir);
            File.WriteAllText(Path.Combine(peerDir, "remote-only.txt"), "from-remote\n");
            RunGit(peerDir, homeDir, "add", "remote-only.txt");
            RunGit(peerDir, homeDir, "commit", "-m", "remote commit 1");
            RunGit(peerDir, homeDir, "push", "origin", "main");

            // Fetch updates remote refs and behindOrigin == 1
            var fetchRes = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/fetch", new
            {
                repoPath = "luna/proj-a",
                remote = "origin",
                prune = true
            }, headers);
            Assert.Equal(HttpStatusCode.OK, fetchRes.Status);
            Assert.True(fetchRes.Json!["ok"]!.GetValue<bool>());
            Assert.Equal(0, fetchRes.Json["aheadOrigin"]!.GetValue<int>());
            Assert.Equal(1, fetchRes.Json["behindOrigin"]!.GetValue<int>());

            // Make a clean local commit in luna/proj-a (non-conflicting file)
            var projADir = Path.Combine(wsDir, "luna", "proj-a");
            File.WriteAllText(Path.Combine(projADir, "local-feature.txt"), "local-1\n");
            RunGit(projADir, homeDir, "add", "local-feature.txt");
            RunGit(projADir, homeDir, "commit", "-m", "local feature");

            // Dirty working tree blocks rebase with 409 rebase_dirty
            File.WriteAllText(Path.Combine(projADir, "local-feature.txt"), "dirty-uncommitted\n");
            var dirtyRebase = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/rebase", new
            {
                repoPath = "luna/proj-a",
                targetRef = "origin/main"
            }, headers);
            Assert.Equal(HttpStatusCode.Conflict, dirtyRebase.Status);
            Assert.Equal("rebase_dirty", dirtyRebase.Json!["code"]!.GetValue<string>());
            Assert.False(dirtyRebase.Json["aborted"]!.GetValue<bool>());

            // Restore clean file
            File.WriteAllText(Path.Combine(projADir, "local-feature.txt"), "local-1\n");

            // Push fails with non_fast_forward because remote diverged
            var nonFfPush = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/push", new
            {
                repoPath = "luna/proj-a",
                remote = "origin"
            }, headers);
            Assert.Equal(HttpStatusCode.Conflict, nonFfPush.Status);
            Assert.Equal("non_fast_forward", nonFfPush.Json!["code"]!.GetValue<string>());

            // Clean rebase onto origin/main advances HEAD
            var cleanRebase = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/rebase", new
            {
                repoPath = "luna/proj-a",
                targetRef = "origin/main"
            }, headers);
            Assert.Equal(HttpStatusCode.OK, cleanRebase.Status);
            Assert.True(cleanRebase.Json!["ok"]!.GetValue<bool>());
            Assert.False(cleanRebase.Json["aborted"]!.GetValue<bool>());
            Assert.NotEqual(
                cleanRebase.Json["previousHeadSha"]!.GetValue<string>(),
                cleanRebase.Json["newHeadSha"]!.GetValue<string>());

            // Push succeeds now
            var pushOk = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/push", new
            {
                repoPath = "luna/proj-a",
                remote = "origin"
            }, headers);
            Assert.Equal(HttpStatusCode.OK, pushOk.Status);
            Assert.True(pushOk.Json!["ok"]!.GetValue<bool>());

            // Force-with-lease push after amend on already-pushed branch
            File.WriteAllText(Path.Combine(projADir, "local-feature.txt"), "local-1-amended\n");
            await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/stage", new
            {
                repoPath = "luna/proj-a",
                paths = new[] { "local-feature.txt" }
            }, headers);
            await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/commit", new
            {
                repoPath = "luna/proj-a",
                message = "local feature (amended)",
                amend = true
            }, headers);

            var fwlPush = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/push", new
            {
                repoPath = "luna/proj-a",
                remote = "origin",
                forceWithLease = true
            }, headers);
            Assert.Equal(HttpStatusCode.OK, fwlPush.Status);
            Assert.True(fwlPush.Json!["forceWithLeaseApplied"]!.GetValue<bool>());

            // Sync peer clone to latest origin/main, then create conflicting commit on origin/main
            RunGit(peerDir, homeDir, "fetch", "origin");
            RunGit(peerDir, homeDir, "reset", "--hard", "origin/main");
            File.WriteAllText(Path.Combine(peerDir, "app.txt"), "v1\nREMOTE-CONFLICT-LINE\n");
            RunGit(peerDir, homeDir, "add", "app.txt");
            RunGit(peerDir, homeDir, "commit", "-m", "remote conflict change");
            RunGit(peerDir, homeDir, "push", "origin", "main");

            // Create a linked worktree wi-rebase-1 BEFORE modifying main
            var createWt = await SendJsonAsync(client, HttpMethod.Post, "/worktrees", new
            {
                id = "wi-rebase-1",
                kind = "workitem",
                rootFolders = new[] { "luna" }
            }, headers);
            Assert.Equal(HttpStatusCode.Created, createWt.Status);

            // Push brand-new worktree branch to origin -> applies -u (setUpstreamApplied == true)
            var wtProjADir = Path.Combine(wtDir, "wi-rebase-1", "luna", "proj-a");
            File.WriteAllText(Path.Combine(wtProjADir, "wt-only.txt"), "from-worktree\n");
            RunGit(wtProjADir, homeDir, "add", "wt-only.txt");
            RunGit(wtProjADir, homeDir, "commit", "-m", "worktree commit");

            var wtSummary = await SendJsonAsync(client, HttpMethod.Get, "/worktrees/wi-rebase-1/git/summary?rootFolders=luna", headers: headers);
            Assert.Equal(HttpStatusCode.OK, wtSummary.Status);
            var wtProjASummary = wtSummary.Json!["repos"]!.AsArray()
                .First(r => r!["repoPath"]!.GetValue<string>() == "luna/proj-a")!;
            Assert.Equal("main", wtProjASummary["baseBranch"]!.GetValue<string>());
            Assert.Equal(1, wtProjASummary["aheadBase"]!.GetValue<int>());

            var wtPush = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wi-rebase-1/git/push", new
            {
                repoPath = "luna/proj-a",
                remote = "origin",
                setUpstream = true
            }, headers);
            Assert.Equal(HttpStatusCode.OK, wtPush.Status);
            Assert.True(wtPush.Json!["setUpstreamApplied"]!.GetValue<bool>());

            // Conflicting rebase in MAIN worktree -> 409 rebase_conflict, aborted == true, HEAD restored
            File.WriteAllText(Path.Combine(projADir, "app.txt"), "v1\nMAIN-LOCAL-CONFLICT-LINE\n");
            RunGit(projADir, homeDir, "add", "app.txt");
            RunGit(projADir, homeDir, "commit", "-m", "main local conflict");
            var mainPreHead = RunGit(projADir, homeDir, "rev-parse", "HEAD");

            var mainConflictRebase = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/main/git/rebase", new
            {
                repoPath = "luna/proj-a",
                targetRef = "origin/main",
                fetchFirst = true
            }, headers);
            Assert.Equal(HttpStatusCode.Conflict, mainConflictRebase.Status);
            Assert.Equal("rebase_conflict", mainConflictRebase.Json!["code"]!.GetValue<string>());
            Assert.True(mainConflictRebase.Json["aborted"]!.GetValue<bool>());
            Assert.Contains("app.txt", mainConflictRebase.Json["conflictFiles"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Equal(mainPreHead, mainConflictRebase.Json["newHeadSha"]!.GetValue<string>());
            Assert.False(BridgeGitRunner.HasRebaseInProgress(projADir));
            var mainGitDir = BridgePathSecurity.TryResolveGitDir(projADir)!;
            Assert.False(Directory.Exists(Path.Combine(mainGitDir, "rebase-merge")));

            // Conflicting rebase in LINKED WORKTREE (uses .git pointer file!) -> 409 rebase_conflict, aborted == true
            File.WriteAllText(Path.Combine(wtProjADir, "app.txt"), "v1\nWORKTREE-CONFLICT-LINE\n");
            RunGit(wtProjADir, homeDir, "add", "app.txt");
            RunGit(wtProjADir, homeDir, "commit", "-m", "wt local conflict");
            var wtPreHead = RunGit(wtProjADir, homeDir, "rev-parse", "HEAD");

            // Confirm .git in linked worktree is a pointer file and TryResolveGitDir resolves it
            Assert.True(File.Exists(Path.Combine(wtProjADir, ".git")));
            var wtGitDir = BridgePathSecurity.TryResolveGitDir(wtProjADir);
            Assert.NotNull(wtGitDir);
            Assert.True(Directory.Exists(wtGitDir));

            var wtConflictRebase = await SendJsonAsync(client, HttpMethod.Post, "/worktrees/wi-rebase-1/git/rebase", new
            {
                repoPath = "luna/proj-a",
                targetRef = "origin/main"
            }, headers);
            Assert.Equal(HttpStatusCode.Conflict, wtConflictRebase.Status);
            Assert.Equal("rebase_conflict", wtConflictRebase.Json!["code"]!.GetValue<string>());
            Assert.True(wtConflictRebase.Json["aborted"]!.GetValue<bool>());
            Assert.Contains("app.txt", wtConflictRebase.Json["conflictFiles"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Equal(wtPreHead, wtConflictRebase.Json["newHeadSha"]!.GetValue<string>());
            Assert.False(BridgeGitRunner.HasRebaseInProgress(wtProjADir));
            Assert.False(Directory.Exists(Path.Combine(wtGitDir!, "rebase-merge")));

            var wtSummaryAfter = await SendJsonAsync(client, HttpMethod.Get, "/worktrees/wi-rebase-1/git/summary?rootFolders=luna", headers: headers);
            var wtRepoAfter = wtSummaryAfter.Json!["repos"]!.AsArray()
                .First(r => r!["repoPath"]!.GetValue<string>() == "luna/proj-a")!;
            Assert.False(wtRepoAfter["rebaseInProgress"]!.GetValue<bool>());
        }
        finally
        {
            TryCleanup(root);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 5. Live Git Identity, SSH Key Install/Delete (POSIX perms) & SSH Test
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task LiveIdentity_SshKeyPermissionsAndConfigPreservation_And_SshTestStub()
    {
        var (root, wsDir, wtDir, homeDir, _) = CreateFixtureWithRemote();
        try
        {
            // Create a tiny stub ssh executable script in temp root to verify argument handling & banner parsing
            var sshStubPath = Path.Combine(root, "ssh-stub.sh");
            var stubScript = """
                #!/bin/sh
                # Last argument is git@<host>
                for arg in "$@"; do last="$arg"; done
                case "$last" in
                  git@github.com)
                    echo "Hi octocat! You've successfully authenticated, but GitHub does not provide shell access." >&2
                    exit 1
                    ;;
                  git@gitlab.com)
                    echo "Welcome to GitLab, @luna!"
                    exit 0
                    ;;
                  *)
                    echo "git@unknown: Permission denied (publickey)." >&2
                    exit 255
                    ;;
                esac
                """;
            File.WriteAllText(sshStubPath, stubScript.Replace("\r\n", "\n"), new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    sshStubPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            const string adminToken = "creds-secret";
            await using var host = TerminalBridgeHost.Create(new BridgeServerOptions(
                Port: 0,
                Host: "127.0.0.1",
                WorkspaceDir: wsDir,
                WorktreesDir: wtDir,
                AdminToken: adminToken,
                HomeDir: homeDir,
                SshExecutable: sshStubPath));

            var port = await host.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            var headers = new Dictionary<string, string> { ["X-Luna-Bridge-Token"] = adminToken };

            // Identity: reject control chars with 400
            var badId = await SendJsonAsync(client, HttpMethod.Put, "/git/identity", new
            {
                userName = "Bad\nName",
                userEmail = "ok@luna.local"
            }, headers);
            Assert.Equal(HttpStatusCode.BadRequest, badId.Status);
            Assert.Equal("invalid_git_identity", badId.Json!["code"]!.GetValue<string>());

            var badEmail = await SendJsonAsync(client, HttpMethod.Put, "/git/identity", new
            {
                userName = "Good Name",
                userEmail = "not-an-email"
            }, headers);
            Assert.Equal(HttpStatusCode.BadRequest, badEmail.Status);
            Assert.Equal("invalid_git_identity", badEmail.Json!["code"]!.GetValue<string>());

            // Identity: set & verify in isolated <homeDir>/.gitconfig
            var setId = await SendJsonAsync(client, HttpMethod.Put, "/git/identity", new
            {
                userName = "Alice Dev",
                userEmail = "alice@luna.dev"
            }, headers);
            Assert.Equal(HttpStatusCode.OK, setId.Status);
            var gitConfigPath = Path.Combine(homeDir, ".gitconfig");
            Assert.True(File.Exists(gitConfigPath));
            var gitConfigText = File.ReadAllText(gitConfigPath);
            Assert.Contains("Alice Dev", gitConfigText);
            Assert.Contains("alice@luna.dev", gitConfigText);

            // Identity: leading-dash value must not be interpreted as a git config flag
            var dashId = await SendJsonAsync(client, HttpMethod.Put, "/git/identity", new
            {
                userName = "--dash-user",
                userEmail = "dash@luna.dev"
            }, headers);
            Assert.Equal(HttpStatusCode.OK, dashId.Status);
            Assert.Contains("--dash-user", File.ReadAllText(gitConfigPath));

            // Identity: clear both (idempotent unset)
            var clearId = await SendJsonAsync(client, HttpMethod.Put, "/git/identity", new
            {
                userName = (string?)null,
                userEmail = ""
            }, headers);
            Assert.Equal(HttpStatusCode.OK, clearId.Status);
            Assert.Null(clearId.Json!["userName"]);
            Assert.Null(clearId.Json["userEmail"]);

            // Pre-populate a custom user entry in <homeDir>/.ssh/config to verify preservation
            var sshDir = Path.Combine(homeDir, ".ssh");
            Directory.CreateDirectory(sshDir);
            var sshConfigPath = Path.Combine(sshDir, "config");
            File.WriteAllText(sshConfigPath, "Host custom-corp\n    User corp-user\n");

            // SSH key: reject invalid PEM (missing or reversed markers) & reject strictHostKeyChecking="no"
            var badPem = await SendJsonAsync(client, HttpMethod.Put, "/git/ssh-key", new
            {
                privateKeyPem = "not-a-pem-key"
            }, headers);
            Assert.Equal(HttpStatusCode.BadRequest, badPem.Status);
            Assert.Equal("invalid_ssh_key", badPem.Json!["code"]!.GetValue<string>());

            var reversedPem = await SendJsonAsync(client, HttpMethod.Put, "/git/ssh-key", new
            {
                privateKeyPem = "-----END OPENSSH PRIVATE KEY-----\nAAAA\n-----BEGIN OPENSSH PRIVATE KEY-----\n"
            }, headers);
            Assert.Equal(HttpStatusCode.BadRequest, reversedPem.Status);
            Assert.Equal("invalid_ssh_key", reversedPem.Json!["code"]!.GetValue<string>());

            var badPolicy = await SendJsonAsync(client, HttpMethod.Put, "/git/ssh-key", new
            {
                privateKeyPem = "-----BEGIN OPENSSH PRIVATE KEY-----\nAAAA\n-----END OPENSSH PRIVATE KEY-----\n",
                strictHostKeyChecking = "no"
            }, headers);
            Assert.Equal(HttpStatusCode.BadRequest, badPolicy.Status);
            Assert.Equal("invalid_host_key_policy", badPolicy.Json!["code"]!.GetValue<string>());

            // SSH key: install cleanly with POSIX permissions & preserved user config
            const string samplePem = "-----BEGIN OPENSSH PRIVATE KEY-----\r\nFAKEKEYDATA\r\n-----END OPENSSH PRIVATE KEY-----";
            const string samplePub = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFakeKey luna@test";

            var installRes = await SendJsonAsync(client, HttpMethod.Put, "/git/ssh-key", new
            {
                privateKeyPem = samplePem,
                publicKey = samplePub,
                strictHostKeyChecking = "yes"
            }, headers);
            Assert.Equal(HttpStatusCode.OK, installRes.Status);
            Assert.True(installRes.Json!["installed"]!.GetValue<bool>());
            Assert.Equal("yes", installRes.Json["strictHostKeyChecking"]!.GetValue<string>());

            var privPath = Path.Combine(sshDir, "id_ed25519");
            var pubPath = Path.Combine(sshDir, "id_ed25519.pub");
            Assert.True(File.Exists(privPath));
            Assert.True(File.Exists(pubPath));

            // Key normalized to LF with trailing newline
            var writtenPem = File.ReadAllText(privPath);
            Assert.DoesNotContain("\r", writtenPem);
            Assert.EndsWith("\n", writtenPem);

            // Config preserves custom user entry and adds managed block
            var cfgText = File.ReadAllText(sshConfigPath);
            Assert.Contains("Host custom-corp", cfgText);
            Assert.Contains("# BEGIN LUNA MANAGED SSH CONFIG", cfgText);
            Assert.Contains("StrictHostKeyChecking yes", cfgText);
            Assert.Contains("# END LUNA MANAGED SSH CONFIG", cfgText);

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(sshDir));
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(privPath));
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                    File.GetUnixFileMode(pubPath));
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(sshConfigPath));
            }

            // SSH test: validation errors -> 400
            var badHost = await SendJsonAsync(client, HttpMethod.Post, "/git/ssh-test", new
            {
                host = "-oProxyCommand=whoami",
                port = 22
            }, headers);
            Assert.Equal(HttpStatusCode.BadRequest, badHost.Status);
            Assert.Equal("invalid_ssh_host", badHost.Json!["code"]!.GetValue<string>());

            var badPort = await SendJsonAsync(client, HttpMethod.Post, "/git/ssh-test", new
            {
                host = "github.com",
                port = 70000
            }, headers);
            Assert.Equal(HttpStatusCode.BadRequest, badPort.Status);
            Assert.Equal("invalid_ssh_port", badPort.Json!["code"]!.GetValue<string>());

            // SSH test: GitHub banner (exit 1 + "successfully authenticated") -> ok == true
            var ghTest = await SendJsonAsync(client, HttpMethod.Post, "/git/ssh-test", new
            {
                host = "github.com",
                port = 22
            }, headers);
            Assert.Equal(HttpStatusCode.OK, ghTest.Status);
            Assert.True(ghTest.Json!["ok"]!.GetValue<bool>());
            Assert.Equal(1, ghTest.Json["exitCode"]!.GetValue<int>());

            // SSH test: GitLab banner (exit 0) -> ok == true
            var glTest = await SendJsonAsync(client, HttpMethod.Post, "/git/ssh-test", new
            {
                host = "gitlab.com",
                port = 2222
            }, headers);
            Assert.Equal(HttpStatusCode.OK, glTest.Status);
            Assert.True(glTest.Json!["ok"]!.GetValue<bool>());
            Assert.Equal(0, glTest.Json["exitCode"]!.GetValue<int>());

            // SSH test: unauthorized host (exit 255) -> ok == false
            var failTest = await SendJsonAsync(client, HttpMethod.Post, "/git/ssh-test", new
            {
                host = "denied.example.com",
                port = 22
            }, headers);
            Assert.Equal(HttpStatusCode.OK, failTest.Status);
            Assert.False(failTest.Json!["ok"]!.GetValue<bool>());
            Assert.Equal(255, failTest.Json["exitCode"]!.GetValue<int>());

            // DELETE /git/ssh-key removes keys & managed block while preserving custom user entry
            var del1 = await SendJsonAsync(client, HttpMethod.Delete, "/git/ssh-key", headers: headers);
            Assert.Equal(HttpStatusCode.OK, del1.Status);
            Assert.False(File.Exists(privPath));
            Assert.False(File.Exists(pubPath));
            Assert.True(File.Exists(sshConfigPath));
            var afterDelCfg = File.ReadAllText(sshConfigPath);
            Assert.Contains("Host custom-corp", afterDelCfg);
            Assert.DoesNotContain("# BEGIN LUNA MANAGED SSH CONFIG", afterDelCfg);

            // Second DELETE is idempotent
            var del2 = await SendJsonAsync(client, HttpMethod.Delete, "/git/ssh-key", headers: headers);
            Assert.Equal(HttpStatusCode.OK, del2.Status);
        }
        finally
        {
            TryCleanup(root);
        }
    }
}
