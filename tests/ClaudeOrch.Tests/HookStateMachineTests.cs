using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeOrch.Core;
using Xunit;

namespace ClaudeOrch.Tests;

[Collection("EnvSensitive")]
public sealed class HookStateMachineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _stateDir;
    private readonly string _prevStateEnv;
    private readonly string _exePath;

    public HookStateMachineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"orch-hook-test-{Guid.NewGuid():N}");
        _stateDir = Path.Combine(_tempDir, "state");
        Directory.CreateDirectory(_stateDir);
        _prevStateEnv = Environment.GetEnvironmentVariable("CLAUDE_ORCH_STATE_DIR") ?? string.Empty;
        Environment.SetEnvironmentVariable("CLAUDE_ORCH_STATE_DIR", _stateDir);

        var binName = OperatingSystem.IsWindows() ? "claude-orch.exe" : "claude-orch";
        _exePath = Path.Combine(AppContext.BaseDirectory, binName);
        Assert.True(File.Exists(_exePath), $"Expected compiled binary at {_exePath}");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CLAUDE_ORCH_STATE_DIR", string.IsNullOrEmpty(_prevStateEnv) ? null : _prevStateEnv);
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

    private JsonObject? RunHook(object payload)
    {
        var input = JsonSerializer.Serialize(payload);
        var res = ProcessRunner.RunProcess(_exePath, new[] { "hook" }, _tempDir, input, timeoutSec: 15);
        Assert.Equal(0, res.ExitCode);
        if (string.IsNullOrWhiteSpace(res.StdOut))
        {
            return null;
        }
        return JsonNode.Parse(res.StdOut.Trim()) as JsonObject;
    }

    [Fact]
    public void MalformedStdin_FailsOpen()
    {
        var res = ProcessRunner.RunProcess(_exePath, new[] { "hook" }, _tempDir, "{not valid json", timeoutSec: 10);
        Assert.Equal(0, res.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(res.StdOut));
    }

    [Fact]
    public void NormalSession_WithoutOrch_LeavesMainEditsUnlocked()
    {
        var sid = "plain-session";
        Assert.Null(RunHook(new { hook_event_name = "UserPromptSubmit", session_id = sid, prompt = "Fix the bug" }));
        var pre = RunHook(new
        {
            hook_event_name = "PreToolUse",
            session_id = sid,
            tool_name = "Edit",
            tool_input = new { file_path = Path.Combine(_tempDir, "src", "App.cs") },
        });
        Assert.Null(pre);
    }

    [Fact]
    public void OrchActivation_LocksMainSourceEdits_AllowsDotClaude_AndOffUnlocks()
    {
        var sid = "lock-session";
        var activate = RunHook(new
        {
            hook_event_name = "UserPromptSubmit",
            session_id = sid,
            prompt = "/orch add retry logic",
        });
        Assert.NotNull(activate);
        var ctx = activate!["hookSpecificOutput"]?["additionalContext"]?.GetValue<string>() ?? string.Empty;
        Assert.Contains("Active", ctx);
        Assert.Equal("UserPromptSubmit", activate["hookSpecificOutput"]?["hookEventName"]?.GetValue<string>());

        var denyMain = RunHook(new
        {
            hook_event_name = "PreToolUse",
            session_id = sid,
            tool_name = "Write",
            tool_input = new { file_path = "/workspace/repo/src/Service.cs" },
        });
        Assert.Equal("deny", denyMain?["hookSpecificOutput"]?["permissionDecision"]?.GetValue<string>());

        var allowClaudeDir = RunHook(new
        {
            hook_event_name = "PreToolUse",
            session_id = sid,
            tool_name = "Write",
            tool_input = new { file_path = "/workspace/repo/.claude/notes.md" },
        });
        Assert.Null(allowClaudeDir);

        // Follow-up prompt resets phase to planning
        var followup = RunHook(new
        {
            hook_event_name = "UserPromptSubmit",
            session_id = sid,
            prompt = "Also handle timeouts",
        });
        Assert.Contains("PLANNING", followup?["hookSpecificOutput"]?["additionalContext"]?.GetValue<string>() ?? string.Empty);
    }

    [Fact]
    public void ReadOnlyPlanner_PowerShellTool_DeniesMutating_AllowsReadOnly()
    {
        var sid = "ps-guard-session";
        var deny = RunHook(new
        {
            hook_event_name = "PreToolUse",
            session_id = sid,
            agent_type = "orch-planner",
            tool_name = "PowerShell",
            tool_input = new { command = "Set-Content foo.txt bar" },
        });
        Assert.Equal("deny", deny?["hookSpecificOutput"]?["permissionDecision"]?.GetValue<string>());

        var allow = RunHook(new
        {
            hook_event_name = "PreToolUse",
            session_id = sid,
            agent_type = "orch-planner",
            tool_name = "PowerShell",
            tool_input = new { command = "Get-Content foo.txt" },
        });
        Assert.Null(allow);
    }

    [Fact]
    public void PastedOrchPrompt_Activates_AndSyntheticHandback_DoesNotResetPhase()
    {
        var sid = "desktop-pasted-session";
        var activate = RunHook(new
        {
            hook_event_name = "UserPromptSubmit",
            session_id = sid,
            prompt = "\n<pasted_content id=\"856a\">\n```\n/orch Fix pricing tests\n```\n*\n</pasted_content id=\"856a\">\n",
        });
        Assert.NotNull(activate);
        Assert.Contains("Active", activate!["hookSpecificOutput"]?["additionalContext"]?.GetValue<string>() ?? string.Empty);

        // Simulate executor starting so phase becomes "executing"
        RunHook(new
        {
            hook_event_name = "SubagentStart",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = "exec-1",
        });

        // Synthetic Claude Desktop subagent hand-back should be ignored
        var handback = RunHook(new
        {
            hook_event_name = "UserPromptSubmit",
            session_id = sid,
            prompt = "Another Claude session sent a message:\n<agent-message from=\"exec-1\">\n[Subagent hand-back] done\n</agent-message>",
        });
        Assert.Null(handback);

        var status = StateStore.LoadSession(sid);
        Assert.Equal("executing", status.Phase);
    }

    [Fact]
    public void OrchFastAndNoReviewFlags_AreStrippedFromTask()
    {
        var sid = "fast-flags-session";
        var activate = RunHook(new
        {
            hook_event_name = "UserPromptSubmit",
            session_id = sid,
            prompt = "/orch --fast --no-review fix the off-by-one bug",
        });
        Assert.NotNull(activate);
        var ctx = activate!["hookSpecificOutput"]?["additionalContext"]?.GetValue<string>() ?? string.Empty;
        Assert.Contains("fast", ctx);
        Assert.Contains("no-review", ctx);

        var status = StateStore.LoadSession(sid);
        Assert.True(status.Active);
        Assert.Equal("executing", status.Phase);
        Assert.Equal("fix the off-by-one bug", status.Task);

        // /orch-off releases lock
        RunHook(new { hook_event_name = "UserPromptSubmit", session_id = sid, prompt = "/orch-off" });
        var afterOff = RunHook(new
        {
            hook_event_name = "PreToolUse",
            session_id = sid,
            tool_name = "Edit",
            tool_input = new { file_path = "/workspace/repo/src/Service.cs" },
        });
        Assert.Null(afterOff);
    }

    [Theory]
    [InlineData("orch-planner")]
    [InlineData("orch-reviewer")]
    public void ReadOnlyAgents_BlockEditsAndMutatingBash_AllowReadOnlyBash(string agentType)
    {
        var sid = $"ro-{agentType}";
        var editDeny = RunHook(new
        {
            hook_event_name = "PreToolUse",
            session_id = sid,
            agent_type = agentType,
            tool_name = "Edit",
            tool_input = new { file_path = "Program.cs" },
        });
        Assert.Equal("deny", editDeny?["hookSpecificOutput"]?["permissionDecision"]?.GetValue<string>());

        var rmDeny = RunHook(new
        {
            hook_event_name = "PreToolUse",
            session_id = sid,
            agent_type = agentType,
            tool_name = "Bash",
            tool_input = new { command = "rm -rf src/" },
        });
        Assert.Equal("deny", rmDeny?["hookSpecificOutput"]?["permissionDecision"]?.GetValue<string>());

        var diffAllow = RunHook(new
        {
            hook_event_name = "PreToolUse",
            session_id = sid,
            agent_type = agentType,
            tool_name = "Bash",
            tool_input = new { command = "git diff" },
        });
        Assert.Null(diffAllow);
    }

    [Fact]
    public void CircuitBreaker_WarnsOn1_ResetsOnPass_TripsOn2_AndLocksExecutor()
    {
        var sid = "cb-session";
        var agentId = "exec-1";
        RunHook(new { hook_event_name = "UserPromptSubmit", session_id = sid, prompt = "/orch fix tests" });
        RunHook(new { hook_event_name = "SubagentStart", session_id = sid, agent_type = "orch-executor", agent_id = agentId });

        // Failure 1/2 -> warn, not locked
        var fail1 = RunHook(new
        {
            hook_event_name = "PostToolUseFailure",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agentId,
            tool_name = "Bash",
            tool_input = new { command = "dotnet test" },
            error = "1 test failed",
            is_interrupt = false,
        });
        Assert.Contains("1/2", fail1?["hookSpecificOutput"]?["additionalContext"]?.GetValue<string>() ?? string.Empty);

        // Pass resets counter
        RunHook(new
        {
            hook_event_name = "PostToolUse",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agentId,
            tool_name = "Bash",
            tool_input = new { command = "dotnet test" },
            tool_response = new { stdout = "Passed!", exit_code = 0 },
        });

        // Benign grep failure must NOT increment
        var benignFail = RunHook(new
        {
            hook_event_name = "PostToolUseFailure",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agentId,
            tool_name = "Bash",
            tool_input = new { command = "grep missing src/App.cs" },
            error = "exit code 1",
            is_interrupt = false,
        });
        Assert.Null(benignFail);

        // Two consecutive verification failures -> TRIP
        var fA = RunHook(new
        {
            hook_event_name = "PostToolUseFailure",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agentId,
            tool_name = "Bash",
            tool_input = new { command = "dotnet test" },
            error = "fail A",
            is_interrupt = false,
        });
        Assert.Contains("1/2", fA?["hookSpecificOutput"]?["additionalContext"]?.GetValue<string>() ?? string.Empty);

        var fB = RunHook(new
        {
            hook_event_name = "PostToolUseFailure",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agentId,
            tool_name = "Bash",
            tool_input = new { command = "dotnet test" },
            error = "fail B",
            is_interrupt = false,
        });
        Assert.Contains("CIRCUIT BREAKER TRIPPED", fB?["hookSpecificOutput"]?["additionalContext"]?.GetValue<string>() ?? string.Empty);

        // Hard lock on Edit and mutating Bash
        var lockedEdit = RunHook(new
        {
            hook_event_name = "PreToolUse",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agentId,
            tool_name = "Edit",
            tool_input = new { file_path = "src/App.cs" },
        });
        Assert.Equal("deny", lockedEdit?["hookSpecificOutput"]?["permissionDecision"]?.GetValue<string>());

        var lockedBash = RunHook(new
        {
            hook_event_name = "PreToolUse",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agentId,
            tool_name = "Bash",
            tool_input = new { command = "dotnet test" },
        });
        Assert.Equal("deny", lockedBash?["hookSpecificOutput"]?["permissionDecision"]?.GetValue<string>());

        // Still allows git diff for hand-back summary
        var allowedDiff = RunHook(new
        {
            hook_event_name = "PreToolUse",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agentId,
            tool_name = "Bash",
            tool_input = new { command = "git diff --stat" },
        });
        Assert.Null(allowedDiff);

        // SubagentStop allows tripped executor to return immediately
        var stopRes = RunHook(new
        {
            hook_event_name = "SubagentStop",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agentId,
            stop_hook_active = false,
            cwd = _tempDir,
        });
        Assert.Null(stopRes);
    }

    [Fact]
    public void SubagentStop_RunsVerifyGate_BlocksOnFail_TripsOnSecond_AndRespectsStopHookActive()
    {
        var sid = "stop-session";
        var agentId = "exec-stop";
        var failCmd = OperatingSystem.IsWindows() ? "cmd /c exit 1" : "false";
        var passCmd = OperatingSystem.IsWindows() ? "cmd /c exit 0" : "true";

        RunHook(new { hook_event_name = "UserPromptSubmit", session_id = sid, prompt = "/orch verify stop" });
        ProcessRunner.RunProcess(_exePath, new[] { "ctl", "set-plan", "--session", sid, "--verify-cmd", failCmd }, _tempDir);
        RunHook(new { hook_event_name = "SubagentStart", session_id = sid, agent_type = "orch-executor", agent_id = agentId });
        RunHook(new
        {
            hook_event_name = "PostToolUse",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agentId,
            tool_name = "Edit",
            tool_input = new { file_path = "a.cs" },
        });

        // First stop -> fails 1/2, blocks
        var stop1 = RunHook(new
        {
            hook_event_name = "SubagentStop",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agentId,
            stop_hook_active = false,
            cwd = _tempDir,
        });
        Assert.Equal("block", stop1?["decision"]?.GetValue<string>());
        Assert.Contains("1/2", stop1?["reason"]?.GetValue<string>() ?? string.Empty);

        // stop_hook_active = true must exit immediately to avoid infinite loop
        var loopGuard = RunHook(new
        {
            hook_event_name = "SubagentStop",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agentId,
            stop_hook_active = true,
            cwd = _tempDir,
        });
        Assert.Null(loopGuard);

        // Second stop -> fails 2/2, trips breaker and blocks with NEEDS_REPLAN directive
        var stop2 = RunHook(new
        {
            hook_event_name = "SubagentStop",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agentId,
            stop_hook_active = false,
            cwd = _tempDir,
        });
        Assert.Equal("block", stop2?["decision"]?.GetValue<string>());
        Assert.Contains("CIRCUIT BREAKER TRIPPED", stop2?["reason"]?.GetValue<string>() ?? string.Empty);

        // Passing verify gate on a fresh executor allows stop cleanly
        var agent2 = "exec-pass";
        ProcessRunner.RunProcess(_exePath, new[] { "ctl", "set-plan", "--session", sid, "--verify-cmd", passCmd }, _tempDir);
        RunHook(new { hook_event_name = "SubagentStart", session_id = sid, agent_type = "orch-executor", agent_id = agent2 });
        RunHook(new
        {
            hook_event_name = "PostToolUse",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agent2,
            tool_name = "Edit",
            tool_input = new { file_path = "a.cs" },
        });
        var stopPass = RunHook(new
        {
            hook_event_name = "SubagentStop",
            session_id = sid,
            agent_type = "orch-executor",
            agent_id = agent2,
            stop_hook_active = false,
            cwd = _tempDir,
        });
        Assert.Null(stopPass);
    }
}
