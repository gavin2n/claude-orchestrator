using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeOrch.Commands;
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
        if (OperatingSystem.IsWindows())
        {
            var psPath = Path.Combine(dir, "mock-claude.ps1");
            const string psScript = """
                $ErrorActionPreference = "Stop"
                $prompt = [Console]::In.ReadToEnd()
                $scenario = if ($env:MOCK_SCENARIO) { $env:MOCK_SCENARIO } else { "happy" }
                $scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
                $counterFile = Join-Path $scriptDir "calls-$scenario.txt"

                $count = 0
                if (Test-Path $counterFile) {
                    $raw = (Get-Content $counterFile -Raw).Trim()
                    if ($raw) { $count = [int]$raw }
                }
                $count++
                [System.IO.File]::WriteAllText($counterFile, [string]$count)

                $logFile = Join-Path $scriptDir "args-$scenario.log"
                $argsLine = (ConvertTo-Json -Compress -InputObject @($args)) + "`n"
                [System.IO.File]::AppendAllText($logFile, $argsLine)

                $cwd = (Get-Location).Path
                $verifyCmd = "if exist flag-ok (exit 0) else (exit 1)"

                if ($scenario -eq "answer") {
                    $resp = '```json' + "`n" + '{"mode":"answer","direct_answer":"It uses a state machine.","summary":"","files":[],"steps":[],"verify_cmd":"","pitfalls":[],"replan_triggers":[]}' + "`n" + '```'
                    $out = @{ result = $resp; session_id = "s-ans"; total_cost_usd = 0.01 }
                } elseif ($scenario -eq "happy") {
                    if ($prompt -like "*read-only Planner*") {
                        $resp = '```json' + "`n" + '{"mode":"plan","direct_answer":"","summary":"Update app.txt","files":["app.txt"],"steps":["write ok"],"verify_cmd":"' + $verifyCmd + '","pitfalls":[],"replan_triggers":[]}' + "`n" + '```'
                        $out = @{ result = $resp; session_id = "s-plan"; total_cost_usd = 0.02 }
                    } elseif ($prompt -like "*Reviewer*") {
                        $resp = '```json' + "`n" + '{"verdict":"PASS","summary":"Looks good","findings":[]}' + "`n" + '```'
                        $out = @{ result = $resp; session_id = "s-rev"; total_cost_usd = 0.02 }
                    } elseif ($prompt -like "*Executor*") {
                        [System.IO.File]::WriteAllText((Join-Path $cwd "flag-ok"), "ok`n")
                        [System.IO.File]::WriteAllText((Join-Path $cwd "app.txt"), "updated`n")
                        $out = @{ result = "Done"; session_id = "s-exec"; total_cost_usd = 0.01 }
                    } else {
                        $out = @{ result = "ok"; session_id = "s-x"; total_cost_usd = 0.0 }
                    }
                } elseif ($scenario -eq "replan") {
                    if ($prompt -like "*repairing a plan*") {
                        $resp = '```json' + "`n" + '{"mode":"plan","direct_answer":"","summary":"Fixed plan","files":["flag-ok"],"steps":["create flag-ok"],"verify_cmd":"' + $verifyCmd + '","pitfalls":["must create flag-ok"],"replan_triggers":[]}' + "`n" + '```'
                        $out = @{ result = $resp; session_id = "s-replan"; total_cost_usd = 0.03 }
                    } elseif ($prompt -like "*read-only Planner*") {
                        $resp = '```json' + "`n" + '{"mode":"plan","direct_answer":"","summary":"Initial plan","files":["app.txt"],"steps":["forget flag"],"verify_cmd":"' + $verifyCmd + '","pitfalls":[],"replan_triggers":[]}' + "`n" + '```'
                        $out = @{ result = $resp; session_id = "s-plan"; total_cost_usd = 0.02 }
                    } elseif ($prompt -like "*Reviewer*") {
                        $resp = '```json' + "`n" + '{"verdict":"PASS","summary":"Approved after replan","findings":[]}' + "`n" + '```'
                        $out = @{ result = $resp; session_id = "s-rev"; total_cost_usd = 0.02 }
                    } elseif ($prompt -like "*`"create flag-ok`"*") {
                        [System.IO.File]::WriteAllText((Join-Path $cwd "flag-ok"), "fixed`n")
                        $out = @{ result = "Created flag-ok"; session_id = "s-exec-2"; total_cost_usd = 0.01 }
                    } else {
                        $out = @{ result = "Tried without creating flag"; session_id = "s-exec-1"; total_cost_usd = 0.01 }
                    }
                } elseif ($scenario -eq "review_fail") {
                    if ($prompt -like "*repairing a plan*") {
                        $resp = '```json' + "`n" + '{"mode":"plan","direct_answer":"","summary":"Address review finding","files":["flag-ok"],"steps":["fix review issue"],"verify_cmd":"' + $verifyCmd + '","pitfalls":[],"replan_triggers":[]}' + "`n" + '```'
                        $out = @{ result = $resp; session_id = "s-replan"; total_cost_usd = 0.02 }
                    } elseif ($prompt -like "*read-only Planner*") {
                        $resp = '```json' + "`n" + '{"mode":"plan","direct_answer":"","summary":"Initial plan","files":["flag-ok"],"steps":["create flag"],"verify_cmd":"' + $verifyCmd + '","pitfalls":[],"replan_triggers":[]}' + "`n" + '```'
                        $out = @{ result = $resp; session_id = "s-plan"; total_cost_usd = 0.02 }
                    } elseif ($prompt -like "*Reviewer*") {
                        $revFlag = Join-Path $scriptDir "rev-once"
                        if (-not (Test-Path $revFlag)) {
                            [System.IO.File]::WriteAllText($revFlag, "1")
                            $resp = '```json' + "`n" + '{"verdict":"FAIL","summary":"Missing header","findings":["HIGH app.txt:1 - missing header"]}' + "`n" + '```'
                        } else {
                            $resp = '```json' + "`n" + '{"verdict":"PASS","summary":"Header added","findings":[]}' + "`n" + '```'
                        }
                        $out = @{ result = $resp; session_id = "s-rev"; total_cost_usd = 0.02 }
                    } else {
                        [System.IO.File]::WriteAllText((Join-Path $cwd "flag-ok"), "ok`n")
                        [System.IO.File]::WriteAllText((Join-Path $cwd "app.txt"), "fixed`n")
                        $out = @{ result = "Applied"; session_id = "s-exec"; total_cost_usd = 0.01 }
                    }
                } else {
                    $out = @{ result = "unknown scenario"; session_id = "s-0"; total_cost_usd = 0.0 }
                }

                [Console]::Out.Write((ConvertTo-Json -Compress -InputObject $out))
                """;
            File.WriteAllText(psPath, psScript);

            var cmdPath = Path.Combine(dir, "mock-claude.cmd");
            File.WriteAllText(cmdPath, "@echo off\r\npowershell.exe -NoProfile -ExecutionPolicy Bypass -File \"%~dp0mock-claude.ps1\" %*\r\n");
            return cmdPath;
        }

        var path = Path.Combine(dir, "mock-claude.py");
        const string script = """
            #!/usr/bin/env python3
            import json, os, sys

            args = sys.argv[1:]
            prompt = sys.stdin.read()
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
                lf.write(json.dumps(args) + "\n")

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
        ProcessRunner.RunProcess("chmod", new[] { "+x", path }, dir);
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
            Assert.Contains("Edit,Write,NotebookEdit,Agent", argsLog);
            Assert.Contains("--system-prompt", argsLog);
            Assert.Contains("--strict-mcp-config", argsLog);
            Assert.Contains("--disable-slash-commands", argsLog);
            Assert.Contains("--tools", argsLog);
            Assert.DoesNotContain("--tools\",\"\"", argsLog);
            Assert.DoesNotContain("--json-schema", argsLog);

            var argLines = argsLog.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            Assert.True(argLines.Length >= 3);
            var reviewArgs = JsonNode.Parse(argLines[^1])!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            var toolsIdx = reviewArgs.IndexOf("--tools");
            Assert.True(toolsIdx >= 0 && toolsIdx + 1 < reviewArgs.Count);
            Assert.Equal("Read,Grep,Glob", reviewArgs[toolsIdx + 1]);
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
            Assert.Contains("s-plan", argsLog);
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

    [Fact]
    public void Runner_ReviewAuto_SkipsTrivialVerifiedDiff_AndRunsOnTestFile()
    {
        var skip = RunnerCommand.ShouldRunReview(
            "auto",
            hasVerifyCmd: true,
            replanCount: 0,
            new GitDiffSummary(new List<string> { "src/OrderCalc/PricingCalculator.cs" }, 4, 4),
            out var reason);
        Assert.False(skip);
        Assert.Contains("trivial", reason);

        var runOnTest = RunnerCommand.ShouldRunReview(
            "auto",
            hasVerifyCmd: true,
            replanCount: 0,
            new GitDiffSummary(new List<string> { "tests/OrderCalc.Tests/PricingTests.cs" }, 1, 1),
            out _);
        Assert.True(runOnTest);

        var runOnReplan = RunnerCommand.ShouldRunReview(
            "auto",
            hasVerifyCmd: true,
            replanCount: 1,
            new GitDiffSummary(new List<string> { "src/App.cs" }, 1, 1),
            out _);
        Assert.True(runOnReplan);
    }

    [Fact]
    public void ParseNonZeroClaudeError_PreservesCostAndFormatsReason()
    {
        var maxTurnsJson = """{"subtype":"error_max_turns","terminal_reason":"max_turns","session_id":"s-123","total_cost_usd":0.0516}""";
        var (err, sid, cost) = RunnerCommand.ParseNonZeroClaudeError(new ProcessResult(1, maxTurnsJson, string.Empty, false));
        Assert.Equal("error_max_turns (max_turns)", err);
        Assert.Equal("s-123", sid);
        Assert.Equal(0.0516, cost, 4);

        var authJson = """{"result":"Not logged in","api_error":"no_credential","session_id":"s-auth","total_cost_usd":0.0}""";
        var (err2, sid2, cost2) = RunnerCommand.ParseNonZeroClaudeError(new ProcessResult(1, authJson, string.Empty, false));
        Assert.Equal("Not logged in (no_credential)", err2);
        Assert.Equal("s-auth", sid2);
        Assert.Equal(0.0, cost2, 4);
    }

    [Fact]
    public async Task Runner_LocalOpenAiWorker_SolvesWithZeroClaudeCalls()
    {
        var port = GetFreePort();
        var baseUrl = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(baseUrl);
        listener.Start();

        var step = 0;
        var serverTask = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync();
                }
                catch
                {
                    break;
                }
                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                _ = await reader.ReadToEndAsync();
                step++;

                string replyJson;
                if (step == 1)
                {
                    replyJson = new JsonObject
                    {
                        ["usage"] = new JsonObject { ["prompt_tokens"] = 100, ["completion_tokens"] = 20 },
                        ["choices"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["message"] = new JsonObject
                                {
                                    ["role"] = "assistant",
                                    ["content"] = "",
                                    ["tool_calls"] = new JsonArray
                                    {
                                        new JsonObject
                                        {
                                            ["id"] = "call_1",
                                            ["type"] = "function",
                                            ["function"] = new JsonObject
                                            {
                                                ["name"] = "write_file",
                                                ["arguments"] = "{\"path\":\"flag-ok\",\"content\":\"ok\\n\"}",
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    }.ToJsonString();
                }
                else
                {
                    replyJson = new JsonObject
                    {
                        ["usage"] = new JsonObject { ["prompt_tokens"] = 120, ["completion_tokens"] = 15 },
                        ["choices"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["message"] = new JsonObject
                                {
                                    ["role"] = "assistant",
                                    ["content"] = "Wrote flag-ok.",
                                },
                            },
                        },
                    }.ToJsonString();
                }

                var bytes = Encoding.UTF8.GetBytes(replyJson);
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });

        try
        {
            var verifyCmd = OperatingSystem.IsWindows() ? "if exist flag-ok (exit 0) else (exit 1)" : "test -f flag-ok";
            var res = ProcessRunner.RunProcess(
                _exePath,
                new[]
                {
                    "run",
                    "--cwd", _repoDir,
                    "--profile", "local-first",
                    "--local-url", $"{baseUrl}v1",
                    "--local-model", "qwen4-35b",
                    "--verify-cmd", verifyCmd,
                    "--claude-bin", Path.Combine(_tempDir, "nonexistent-claude"),
                    "Create flag-ok",
                },
                _repoDir,
                timeoutSec: 30);

            Assert.Equal(0, res.ExitCode);
            Assert.Contains("Status:         DONE", res.StdOut);
            Assert.Contains("Review verdict: SKIPPED", res.StdOut);
            Assert.Contains("Est. cost USD:  $0.0000", res.StdOut);
            Assert.Contains("Exec(local)=$0.0000", res.StdOut);
            Assert.True(File.Exists(Path.Combine(_repoDir, "flag-ok")));
            Assert.True(step >= 2);
        }
        finally
        {
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public void Runner_LocalOffline_EscalatesToClaudeWorker()
    {
        var deadPort = GetFreePort();
        Environment.SetEnvironmentVariable("MOCK_SCENARIO", "happy");
        try
        {
            var verifyCmd = OperatingSystem.IsWindows() ? "if exist flag-ok (exit 0) else (exit 1)" : "test -f flag-ok";
            var res = ProcessRunner.RunProcess(
                _exePath,
                new[]
                {
                    "run",
                    "--cwd", _repoDir,
                    "--profile", "local-first",
                    "--local-url", $"http://127.0.0.1:{deadPort}/v1",
                    "--local-model", "qwen4-35b",
                    "--verify-cmd", verifyCmd,
                    "--claude-bin", _mockClaudePath,
                    "Update app.txt as Executor",
                },
                _repoDir,
                timeoutSec: 30);

            Assert.Equal(0, res.ExitCode);
            Assert.Contains("Status:         DONE", res.StdOut);
            Assert.Contains("Exec(haiku)", res.StdOut);
            Assert.True(File.Exists(Path.Combine(_repoDir, "flag-ok")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MOCK_SCENARIO", null);
        }
    }

    [Fact]
    public void GetGitDiff_IncludesUntrackedTextFiles_AndSkipsBinary()
    {
        File.WriteAllText(Path.Combine(_repoDir, "new_helper.py"), "def greet():\n    return 'hello'\n");
        File.WriteAllBytes(Path.Combine(_repoDir, "blob.bin"), new byte[] { 0x89, 0x50, 0x00, 0x47 });

        var diff = ProcessRunner.GetGitDiff(_repoDir);
        Assert.Contains("diff --git a/new_helper.py b/new_helper.py", diff);
        Assert.Contains("new file", diff);
        Assert.Contains("+def greet():", diff);
        Assert.Contains("+    return 'hello'", diff);
        Assert.DoesNotContain("blob.bin", diff);
    }

    [Fact]
    public void GetEffectiveProfiles_IncludesThoroughAndMediumBalancedReview()
    {
        var profiles = RunnerCommand.GetEffectiveProfiles(new ClaudeOrch.Models.OrchestratorConfig());
        Assert.True(profiles.TryGetValue("thorough", out var thorough));
        Assert.Equal("high", thorough!.PlanEffort);
        Assert.Equal("high", thorough.ReviewEffort);
        Assert.Equal("high", thorough.ReplanEffort);

        Assert.True(profiles.TryGetValue("balanced", out var balanced));
        Assert.Equal("medium", balanced!.ReviewEffort);
    }

    private static int GetFreePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }
}

[CollectionDefinition("EnvSensitive", DisableParallelization = true)]
public sealed class EnvSensitiveCollection
{
}
