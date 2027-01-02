using ClaudeOrch.Commands;
using ClaudeOrch.Core;
using Xunit;

namespace ClaudeOrch.Tests;

[Collection("EnvSensitive")]
public sealed class WorktreeAndBatchTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _originDir;
    private readonly string _repoDir;
    private readonly string _mockClaudePath;
    private readonly string _exePath;
    private readonly string? _prevState;

    public WorktreeAndBatchTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"orch-wt-test-{Guid.NewGuid():N}");
        _originDir = Path.Combine(_tempDir, "origin.git");
        _repoDir = Path.Combine(_tempDir, "repo");
        Directory.CreateDirectory(_repoDir);

        _prevState = Environment.GetEnvironmentVariable("CLAUDE_ORCH_STATE_DIR");
        Environment.SetEnvironmentVariable("CLAUDE_ORCH_STATE_DIR", Path.Combine(_tempDir, "state"));

        Git(_tempDir, "init", "--bare", "-b", "main", _originDir);
        Git(_repoDir, "init", "-b", "main");
        Configure(_repoDir);
        File.WriteAllText(Path.Combine(_repoDir, "app.txt"), "initial\n");
        Git(_repoDir, "add", ".");
        Git(_repoDir, "commit", "-m", "init");
        Git(_repoDir, "remote", "add", "origin", _originDir);
        Git(_repoDir, "push", "-u", "origin", "main");

        var binName = OperatingSystem.IsWindows() ? "claude-orch.exe" : "claude-orch";
        _exePath = Path.Combine(AppContext.BaseDirectory, binName);
        _mockClaudePath = WriteMockClaudeScript(_tempDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CLAUDE_ORCH_STATE_DIR", _prevState);
        try
        {
            foreach (var file in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Fact]
    public void Run_Default_UsesFreshOriginWorktree_AndLeavesCwdUntouched()
    {
        var other = Path.Combine(_tempDir, "other");
        Git(_tempDir, "clone", _originDir, other);
        Configure(other);
        File.WriteAllText(Path.Combine(other, "upstream.txt"), "upstream\n");
        Git(other, "add", ".");
        Git(other, "commit", "-m", "upstream");
        Git(other, "push", "origin", "main");
        var remoteSha = Git(other, "rev-parse", "HEAD");

        var localHead = Git(_repoDir, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(_repoDir, "app.txt"), "local dirty\n");

        var res = Run("MARK_RUN change app");

        Assert.True(res.ExitCode == 0, res.StdOut + res.StdErr);
        Assert.Contains("Status:         DONE", res.StdOut);
        Assert.Equal("local dirty\n", Read(Path.Combine(_repoDir, "app.txt")));
        Assert.False(File.Exists(Path.Combine(_repoDir, "feature.txt")));
        Assert.Equal(localHead, Git(_repoDir, "rev-parse", "HEAD"));

        var branch = Assert.Single(OrchBranches());
        Assert.Equal(remoteSha, Git(_repoDir, "rev-parse", $"{branch}~1"));
        Assert.Equal("updated", Git(_repoDir, "show", $"{branch}:app.txt"));
        Assert.Equal(branch, Assert.Single(StateStore.LoadRunRecords()).WorktreeBranch);
        Assert.Single(WorktreeDirs());
    }

    [Fact]
    public void Run_InPlace_EditsCwdDirectly()
    {
        var res = Run("--in-place", "MARK_RUN change app");

        Assert.True(res.ExitCode == 0, res.StdOut + res.StdErr);
        Assert.Equal("updated\n", Read(Path.Combine(_repoDir, "app.txt")));
        Assert.Empty(OrchBranches());
        Assert.Empty(WorktreeDirs());
    }

    [Fact]
    public void Run_Answered_RemovesWorktreeAndBranch()
    {
        var res = Run("MARK_ANSWER how does it work?");

        Assert.True(res.ExitCode == 0, res.StdOut + res.StdErr);
        Assert.Contains("ANSWERED", res.StdOut);
        Assert.Empty(OrchBranches());
        Assert.Empty(WorktreeDirs());
    }

    [Fact]
    public void Run_BrokenOrigin_FallsBackToCachedRefs()
    {
        Git(_repoDir, "remote", "set-url", "origin", Path.Combine(_tempDir, "missing.git"));

        var res = Run("MARK_RUN change app");

        Assert.True(res.ExitCode == 0, res.StdOut + res.StdErr);
        Assert.Contains("git fetch origin failed", res.StdOut);
        Assert.Single(OrchBranches());
    }

    [Fact]
    public void Run_ForcedWorktreeWithoutOrigin_BranchesFromHead()
    {
        Git(_repoDir, "remote", "remove", "origin");
        var head = Git(_repoDir, "rev-parse", "HEAD");

        var res = Run("--worktree", "MARK_RUN change app");

        Assert.True(res.ExitCode == 0, res.StdOut + res.StdErr);
        var branch = Assert.Single(OrchBranches());
        Assert.Equal(head, Git(_repoDir, "rev-parse", $"{branch}~1"));
        Assert.Equal("initial\n", Read(Path.Combine(_repoDir, "app.txt")));
    }

    [Fact]
    public void Batch_JsonManifest_CreatesCheckpointCommits()
    {
        var manifest = WriteManifest("plan.json", """
            {
              // comments and trailing commas are allowed
              "verify_cmd": "exit 0",
              "batches": [
                { "name": "First", "task": "MARK_ONE add one", "commit_message": "checkpoint one" },
                { "name": "Second", "task": "MARK_TWO add two" },
              ]
            }
            """);

        var res = Batch(manifest);

        Assert.True(res.ExitCode == 0, res.StdOut + res.StdErr);
        var branch = Assert.Single(OrchBranches());
        Assert.Equal("Second\ncheckpoint one", Normalize(Git(_repoDir, "log", "--format=%s", $"origin/main..{branch}")));
        Assert.Contains("claude-orch batch summary", res.StdOut);
        Assert.Contains("Total", res.StdOut);
        Assert.Contains($"Branch: {branch}", res.StdOut);
        Assert.Single(WorktreeDirs());
    }

    [Fact]
    public void Batch_Failure_KeepsEarlierCheckpoint_AndRollsBack()
    {
        var manifest = WriteManifest("plan.json", """
            {
              "verify_cmd": "exit 0",
              "batches": [
                { "name": "First", "task": "MARK_ONE add one" },
                { "name": "Second", "task": "MARK_FAIL break things", "verify_cmd": "exit 1" },
                { "name": "Third", "task": "MARK_TWO add two" }
              ]
            }
            """);

        var res = Batch(manifest);

        Assert.Equal(1, res.ExitCode);
        Assert.Contains("REPLAN_ERROR", res.StdOut);
        Assert.Contains("NOT_RUN", res.StdOut);
        var branch = Assert.Single(OrchBranches());
        Assert.Equal("First", Git(_repoDir, "log", "--format=%s", $"origin/main..{branch}"));
        var worktree = Assert.Single(WorktreeDirs());
        Assert.Equal(string.Empty, Git(worktree, "status", "--porcelain"));
        Assert.True(File.Exists(Path.Combine(worktree, "one.txt")));
        Assert.False(File.Exists(Path.Combine(worktree, "dirty.txt")));
        Assert.Equal("initial\n", Read(Path.Combine(worktree, "app.txt")));
    }

    [Fact]
    public void Batch_InPlaceWithDirtyTree_IsRefused()
    {
        File.WriteAllText(Path.Combine(_repoDir, "app.txt"), "my edits\n");
        var manifest = WriteManifest("plan.md", "## One\nMARK_ONE add one\n");

        var res = Batch(manifest, "--in-place");

        Assert.Equal(1, res.ExitCode);
        Assert.Contains("clean working tree", res.StdErr);
        Assert.Equal("my edits\n", Read(Path.Combine(_repoDir, "app.txt")));
    }

    [Fact]
    public void ParseManifest_Markdown_SplitsOnHeadingsOutsideFences()
    {
        var path = WriteManifest("plan.md", """
            # Preamble is ignored

            ## Batch 1
            - first bullet
            ```
            ## not a heading
            ```
            ### Sub heading

            ## Batch 2
            Second task
            """);

        var manifest = BatchCommand.ParseManifest(path);

        Assert.Equal(new[] { "Batch 1", "Batch 2" }, manifest.Batches.Select(b => b.Name).ToArray());
        var first = Normalize(manifest.Batches[0].Task!);
        Assert.StartsWith("- first bullet", first);
        Assert.Contains("## not a heading", first);
        Assert.Contains("### Sub heading", first);
        Assert.Equal("Second task", manifest.Batches[1].Task);
    }

    [Fact]
    public void Uninstall_PreservesNonEmptyWorktrees()
    {
        var claudeDir = Path.Combine(_tempDir, "claude");
        var orchDir = Path.Combine(claudeDir, "orchestrator");
        var kept = Path.Combine(orchDir, "worktrees", "repo-x", "work.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        File.WriteAllText(kept, "unmerged");
        File.WriteAllText(Path.Combine(orchDir, "config.json"), "{}");

        Assert.Equal(0, InstallCommand.ExecuteUninstall(new[] { "--target-dir", claudeDir }));

        Assert.True(File.Exists(kept));
        Assert.False(File.Exists(Path.Combine(orchDir, "config.json")));
    }

    private ProcessResult Run(params string[] extra)
    {
        var args = new List<string> { "run", "--cwd", _repoDir, "--claude-bin", _mockClaudePath, "--verify-cmd", "exit 0" };
        args.AddRange(extra);
        return ProcessRunner.RunProcess(_exePath, args, _repoDir, timeoutSec: 120);
    }

    private ProcessResult Batch(string manifest, params string[] extra)
    {
        var args = new List<string> { "batch", manifest, "--cwd", _repoDir, "--claude-bin", _mockClaudePath };
        args.AddRange(extra);
        return ProcessRunner.RunProcess(_exePath, args, _repoDir, timeoutSec: 120);
    }

    private string WriteManifest(string name, string content)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private string[] OrchBranches()
        => Git(_repoDir, "for-each-ref", "--format=%(refname:short)", "refs/heads/orch/")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private string[] WorktreeDirs()
    {
        var dir = Path.Combine(_tempDir, "worktrees");
        return Directory.Exists(dir) ? Directory.GetDirectories(dir) : Array.Empty<string>();
    }

    private static void Configure(string dir)
    {
        Git(dir, "config", "user.email", "test@example.com");
        Git(dir, "config", "user.name", "Test");
        Git(dir, "config", "core.autocrlf", "false");
    }

    private static string Git(string cwd, params string[] args)
    {
        var res = ProcessRunner.RunProcess("git", args, cwd, timeoutSec: 60);
        Assert.True(res.ExitCode == 0, $"git {string.Join(' ', args)} failed: {res.StdErr}");
        return res.StdOut.Trim();
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n");

    private static string Read(string path) => Normalize(File.ReadAllText(path));

    private static string WriteMockClaudeScript(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            const string psScript = """
                $ErrorActionPreference = "Stop"
                $prompt = [Console]::In.ReadToEnd()
                $cwd = (Get-Location).Path

                function Put($name, $text) { [System.IO.File]::WriteAllText((Join-Path $cwd $name), $text + "`n") }
                function Fence($json) { return '```json' + "`n" + $json + "`n" + '```' }

                if ($prompt -like "*repairing a plan*") {
                    exit 1
                } elseif ($prompt -like "*read-only Planner*") {
                    if ($prompt -like "*MARK_ANSWER*") {
                        $resp = Fence '{"mode":"answer","direct_answer":"It works."}'
                    } else {
                        $resp = Fence '{"mode":"plan","summary":"Do it","steps":["edit"],"verify_cmd":"exit 0"}'
                    }
                } elseif ($prompt -like "*Reviewer*") {
                    $resp = Fence '{"verdict":"PASS","summary":"ok","findings":[]}'
                } else {
                    if ($prompt -like "*MARK_RUN*") { Put "feature.txt" "feature"; Put "app.txt" "updated" }
                    if ($prompt -like "*MARK_ONE*") { Put "one.txt" "one" }
                    if ($prompt -like "*MARK_TWO*") { Put "two.txt" "two" }
                    if ($prompt -like "*MARK_FAIL*") { Put "dirty.txt" "dirty"; Put "app.txt" "broken" }
                    $resp = "Done"
                }

                $out = @{ result = $resp; session_id = "s-mock"; total_cost_usd = 0.01 }
                [Console]::Out.Write((ConvertTo-Json -Compress -InputObject $out))
                """;
            File.WriteAllText(Path.Combine(dir, "mock-claude.ps1"), psScript);
            var cmdPath = Path.Combine(dir, "mock-claude.cmd");
            File.WriteAllText(cmdPath, "@echo off\r\npowershell.exe -NoProfile -ExecutionPolicy Bypass -File \"%~dp0mock-claude.ps1\" %*\r\n");
            return cmdPath;
        }

        const string script = """
            #!/usr/bin/env python3
            import json, sys

            prompt = sys.stdin.read()

            def put(name, text):
                with open(name, "w") as f:
                    f.write(text + "\n")

            def fence(body):
                return "```json\n" + body + "\n```"

            if "repairing a plan" in prompt:
                sys.exit(1)
            elif "read-only Planner" in prompt:
                if "MARK_ANSWER" in prompt:
                    resp = fence('{"mode":"answer","direct_answer":"It works."}')
                else:
                    resp = fence('{"mode":"plan","summary":"Do it","steps":["edit"],"verify_cmd":"exit 0"}')
            elif "Reviewer" in prompt:
                resp = fence('{"verdict":"PASS","summary":"ok","findings":[]}')
            else:
                if "MARK_RUN" in prompt:
                    put("feature.txt", "feature")
                    put("app.txt", "updated")
                if "MARK_ONE" in prompt:
                    put("one.txt", "one")
                if "MARK_TWO" in prompt:
                    put("two.txt", "two")
                if "MARK_FAIL" in prompt:
                    put("dirty.txt", "dirty")
                    put("app.txt", "broken")
                resp = "Done"

            sys.stdout.write(json.dumps({"result": resp, "session_id": "s-mock", "total_cost_usd": 0.01}))
            """;
        var path = Path.Combine(dir, "mock-claude.py");
        File.WriteAllText(path, script.Replace("\r\n", "\n"));
        ProcessRunner.RunProcess("chmod", new[] { "+x", path }, dir);
        return path;
    }
}
