using ClaudeOrch.Core;
using Xunit;

namespace ClaudeOrch.Tests;

[Collection("EnvSensitive")]
public sealed class RunnerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _repoDir;
    private readonly string _mockClaudePath;
    private readonly string _exePath;
    private readonly string? _prevState;

    public RunnerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"orch-runner-test-{Guid.NewGuid():N}");
        _repoDir = Path.Combine(_tempDir, "repo");
        Directory.CreateDirectory(_repoDir);

        _prevState = Environment.GetEnvironmentVariable("CLAUDE_ORCH_STATE_DIR");
        Environment.SetEnvironmentVariable("CLAUDE_ORCH_STATE_DIR", Path.Combine(_tempDir, "state"));

        // Initialize a minimal git repo for diff --stat / git diff
        ProcessRunner.RunProcess("git", new[] { "init", "-b", "main" }, _repoDir);
        ProcessRunner.RunProcess("git", new[] { "config", "user.email", "test@example.com" }, _repoDir);
        ProcessRunner.RunProcess("git", new[] { "config", "user.name", "Test" }, _repoDir);
        File.WriteAllText(Path.Combine(_repoDir, "app.txt"), "initial\n");
        ProcessRunner.RunProcess("git", new[] { "add", "." }, _repoDir);
        ProcessRunner.RunProcess("git", new[] { "commit", "-m", "init" }, _repoDir);

        var binName = OperatingSystem.IsWindows() ? "claude-orch.exe" : "claude-orch";
        _exePath = Path.Combine(AppContext.BaseDirectory, binName);
        Assert.True(File.Exists(_exePath), $"Expected compiled binary at {_exePath}");

        _mockClaudePath = WriteMockClaudeScript(_tempDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CLAUDE_ORCH_STATE_DIR", _prevState);
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    private static string WriteMockClaudeScript(string dir)
    {
        var path = Path.Combine(dir, "mock-claude.py");
        const string script = """
            #!/usr/bin/env python3
            import json, os, sys

            args = sys.argv[1:]
            prompt = args[-1]
            scenario = os.environ.get("MOCK_SCENARIO", "happy")
            counter_file = os.path.join(os.path.dirname(__file__), f"calls-{scenario}.txt")

            count = 0
            if os.path.exists(counter_file):
                count = int(open(counter_file).read().strip() or "0")
            count += 1
            open(counter_file, "w").write(str(count))

            # Log invocation flags to verify --json-schema is NEVER passed
            log_file = os.path.join(os.path.dirname(__file__), f"args-{scenario}.log")
            with open(log_file, "a") as lf:
                lf.write(json.dumps(args[:-1]) + "\n")

            if scenario == "answer":
                resp = '```json\n{"mode":"answer","direct_answer":"It uses a state machine.","summary":"","files":[],"steps":[],"verify_cmd":"","pitfalls":[],"replan_triggers":[]}\n```'
                out = {"result": resp, "session_id": "s-ans", "total_cost_usd": 0.01}
            elif scenario == "happy":
                if "read-only Planner" in prompt:
                    resp = '```json\n{"mode":"plan","direct_answer":"","summary":"Update app.txt","files":["app.txt"],"steps":["write ok"],"verify_cmd":"test -f flag-ok","pitfalls":[],"replan_triggers":[]}\n```'
                    out = {"result": resp, "session_id": "s-plan", "total_cost_usd": 0.02}
                elif "Reviewer" in prompt:
                    resp = '```json\n{"verdict":"PASS","summary":"Looks good","findings":[]}\n```'
                    out = {"result": resp, "session_id": "s-rev", "total_cost_usd": 0.02}
                elif "Executor" in prompt:
                    open("flag-ok", "w").write("ok\n")
                    open("app.txt", "w").write("updated\n")
                    out = {"result": "Done", "session_id": "s-exec", "total_cost_usd": 0.01}
                else:
                    out = {"result": "ok", "session_id": "s-x", "total_cost_usd": 0.0}
            elif scenario == "replan":
                if "repairing a plan" in prompt:
                    resp = '```json\n{"mode":"plan","direct_answer":"","summary":"Fixed plan","files":["flag-ok"],"steps":["create flag-ok"],"verify_cmd":"test -f flag-ok","pitfalls":["must create flag-ok"],"replan_triggers":[]}\n```'
                    out = {"result": resp, "session_id": "s-replan", "total_cost_usd": 0.03}
                elif "read-only Planner" in prompt:
                    resp = '```json\n{"mode":"plan","direct_answer":"","summary":"Initial plan","files":["app.txt"],"steps":["forget flag"],"verify_cmd":"test -f flag-ok","pitfalls":[],"replan_triggers":[]}\n```'
                    out = {"result": resp, "session_id": "s-plan", "total_cost_usd": 0.02}
                elif "Reviewer" in prompt:
                    resp = '```json\n{"verdict":"PASS","summary":"Approved after replan","findings":[]}\n```'
                    out = {"result": resp, "session_id": "s-rev", "total_cost_usd": 0.02}
                elif "create flag-ok" in prompt:
                    open("flag-ok", "w").write("fixed\n")
                    out = {"result": "Created flag-ok", "session_id": "s-exec-2", "total_cost_usd": 0.01}
                else:
                    out = {"result": "Tried without creating flag", "session_id": "s-exec-1", "total_cost_usd": 0.01}
            elif scenario == "review_fail":
                if "repairing a plan" in prompt:
                    resp = '```json\n{"mode":"plan","direct_answer":"","summary":"Address review finding","files":["flag-ok"],"steps":["fix review issue"],"verify_cmd":"test -f flag-ok","pitfalls":[],"replan_triggers":[]}\n```'
                    out = {"result": resp, "session_id": "s-replan", "total_cost_usd": 0.02}
                elif "read-only Planner" in prompt:
                    resp = '```json\n{"mode":"plan","direct_answer":"","summary":"Initial plan","files":["flag-ok"],"steps":["create flag"],"verify_cmd":"test -f flag-ok","pitfalls":[],"replan_triggers":[]}\n```'
                    out = {"result": resp, "session_id": "s-plan", "total_cost_usd": 0.02}
                elif "Reviewer" in prompt:
                    rev_flag = os.path.join(os.path.dirname(__file__), "rev-once")
                    if not os.path.exists(rev_flag):
                        open(rev_flag, "w").write("1")
                        resp = '```json\n{"verdict":"FAIL","summary":"Missing header","findings":["HIGH app.txt:1 — missing header"]}\n```'
                    else:
                        resp = '```json\n{"verdict":"PASS","summary":"Header added","findings":[]}\n```'
                    out = {"result": resp, "session_id": "s-rev", "total_cost_usd": 0.02}
                else:
                    open("flag-ok", "w").write("ok\n")
                    open("app.txt", "w").write("fixed\n")
                    out = {"result": "Applied", "session_id": "s-exec", "total_cost_usd": 0.01}
            else:
                out = {"result": "unknown scenario", "session_id": "s-0", "total_cost_usd": 0.0}

            sys.stdout.write(json.dumps(out))
            """;
        File.WriteAllText(path, script);
        if (!OperatingSystem.IsWindows())
        {
            ProcessRunner.RunProcess("chmod", new[] { "+x", path }, dir);
        }
        return path;
    }

    [Fact]
    public void Runner_AnswerFastPath_ExitsZeroWithoutExecuting()
    {
        Environment.SetEnvironmentVariable("MOCK_SCENARIO", "answer");
        try
        {
            var res = ProcessRunner.RunProcess(
                _exePath,
                new[] { "run", "--cwd", _repoDir, "--claude-bin", _mockClaudePath, "--no-effort", "How does this work?" },
                _repoDir,
                timeoutSec: 30);
            Assert.Equal(0, res.ExitCode);
            Assert.Contains("It uses a state machine.", res.StdOut);
            Assert.Contains("ANSWERED", res.StdOut);

            var argsLog = File.ReadAllText(Path.Combine(_tempDir, "args-answer.log"));
            Assert.DoesNotContain("--json-schema", argsLog);
            Assert.DoesNotContain("--effort", argsLog);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MOCK_SCENARIO", null);
        }
    }

    [Fact]
    public void Runner_HappyPath_PlansExecutesVerifiesAndReviews()
    {
        Environment.SetEnvironmentVariable("MOCK_SCENARIO", "happy");
        try
        {
            var res = ProcessRunner.RunProcess(
                _exePath,
                new[] { "run", "--cwd", _repoDir, "--claude-bin", _mockClaudePath, "Update app.txt" },
                _repoDir,
                timeoutSec: 30);
            Assert.Equal(0, res.ExitCode);
            Assert.Contains("Status:         DONE", res.StdOut);
            Assert.Contains("Replans:        0/3", res.StdOut);
            Assert.Contains("Review verdict: PASS", res.StdOut);
            Assert.Contains("$0.0500", res.StdOut);

            var argsLog = File.ReadAllText(Path.Combine(_tempDir, "args-happy.log"));
            Assert.DoesNotContain("--json-schema", argsLog);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MOCK_SCENARIO", null);
        }
    }

    [Fact]
    public void Runner_TwoStrikeFailure_TriggersReplanAndPasses()
    {
        Environment.SetEnvironmentVariable("MOCK_SCENARIO", "replan");
        try
        {
            var res = ProcessRunner.RunProcess(
                _exePath,
                new[] { "run", "--cwd", _repoDir, "--claude-bin", _mockClaudePath, "--max-failures", "2", "Create flag-ok" },
                _repoDir,
                timeoutSec: 30);
            Assert.Equal(0, res.ExitCode);
            Assert.Contains("Status:         DONE", res.StdOut);
            Assert.Contains("Replans:        1/3", res.StdOut);
            Assert.Contains("Review verdict: PASS", res.StdOut);
            Assert.True(File.Exists(Path.Combine(_repoDir, "flag-ok")));

            var argsLog = File.ReadAllText(Path.Combine(_tempDir, "args-replan.log"));
            Assert.Contains("--resume", argsLog);
            Assert.DoesNotContain("--json-schema", argsLog);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MOCK_SCENARIO", null);
        }
    }

    [Fact]
    public void Runner_ReviewerFail_TriggersReplanThenPasses()
    {
        Environment.SetEnvironmentVariable("MOCK_SCENARIO", "review_fail");
        try
        {
            var res = ProcessRunner.RunProcess(
                _exePath,
                new[] { "run", "--cwd", _repoDir, "--claude-bin", _mockClaudePath, "Add header" },
                _repoDir,
                timeoutSec: 30);
            Assert.Equal(0, res.ExitCode);
            Assert.Contains("Status:         DONE", res.StdOut);
            Assert.Contains("Replans:        1/3", res.StdOut);
            Assert.Contains("Review verdict: PASS", res.StdOut);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MOCK_SCENARIO", null);
        }
    }
}

[CollectionDefinition("EnvSensitive", DisableParallelization = true)]
public sealed class EnvSensitiveCollection
{
}
