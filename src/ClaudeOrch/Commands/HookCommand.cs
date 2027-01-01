using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeOrch.Core;
using ClaudeOrch.Models;

namespace ClaudeOrch.Commands;

public static class HookCommand
{
    private static readonly HashSet<string> ReadOnlyAgents = new(StringComparer.Ordinal)
    {
        "orch-planner",
        "orch-reviewer",
    };

    private static readonly HashSet<string> EditTools = new(StringComparer.Ordinal)
    {
        "Edit",
        "Write",
        "NotebookEdit",
    };

    private static readonly Regex OrchOffRegex = new(@"^\s*/orch(?:-off|\s+off)(?:\s|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex OrchOnRegex = new(@"^\s*/orch(?:\s+(.*))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex StickyFlagRegex = new(@"(?:^|\s)--sticky(?:\s|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex FastFlagRegex = new(@"(?:^|\s)--fast(?:\s|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NoReviewFlagRegex = new(@"(?:^|\s)--no-review(?:\s|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ExitCodeRegex = new(@"\bexit\s+(?:code|status)\s*[:=]?\s*([1-9][0-9]*)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PastedContentRegex = new(@"^\s*<pasted_content[^>]*>\s*(.*?)\s*</pasted_content[^>]*>\s*(?:\*\s*)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex OuterCodeFenceRegex = new(@"^\s*```[^\r\n]*\r?\n(.*?)\r?\n```\s*(?:\*\s*)?$", RegexOptions.Compiled | RegexOptions.Singleline);

    public static int Execute()
    {
        string raw;
        try
        {
            raw = Console.In.ReadToEnd();
        }
        catch
        {
            return 0;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0;
        }

        JsonObject? payload;
        try
        {
            payload = JsonNode.Parse(raw) as JsonObject;
        }
        catch (JsonException)
        {
            // Fail open so malformed stdin never disrupts Claude Code.
            return 0;
        }

        if (payload is null)
        {
            return 0;
        }

        try
        {
            var response = Dispatch(payload);
            if (response is not null)
            {
                Console.Out.WriteLine(response.ToJsonString());
                Console.Out.Flush();
            }
        }
        catch (Exception ex)
        {
            StateStore.LogEvent("hook_error", fields: new Dictionary<string, object?> { ["error"] = ex.Message });
            // Fail open on internal error.
        }

        return 0;
    }

    public static JsonObject? Dispatch(JsonObject payload, OrchestratorConfig? configOverride = null)
    {
        var eventName = HookPayloads.GetString(payload, "hook_event_name");
        var sessionId = HookPayloads.GetString(payload, "session_id");
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            sessionId = Environment.GetEnvironmentVariable("CLAUDE_SESSION_ID") ?? "default";
        }

        var cfg = configOverride ?? StateStore.LoadConfig();

        return eventName switch
        {
            "UserPromptSubmit" => HandleUserPromptSubmit(sessionId, payload, cfg),
            "SubagentStart" => HandleSubagentStart(sessionId, payload),
            "PreToolUse" => HandlePreToolUse(sessionId, payload, cfg),
            "PostToolUse" => HandlePostToolUse(sessionId, payload),
            "PostToolUseFailure" => HandlePostToolUseFailure(sessionId, payload),
            "SubagentStop" => HandleSubagentStop(sessionId, payload, cfg),
            "SessionEnd" => HandleSessionEnd(),
            _ => null,
        };
    }

    private static JsonObject? HandleUserPromptSubmit(string sessionId, JsonObject payload, OrchestratorConfig cfg)
    {
        var rawPrompt = HookPayloads.GetString(payload, "prompt");
        if (IsSyntheticInternalPrompt(rawPrompt))
        {
            return null;
        }

        var prompt = UnwrapPastedPrompt(rawPrompt);
        var state = StateStore.LoadSession(sessionId);

        if (OrchOffRegex.IsMatch(prompt))
        {
            state.Active = false;
            state.Sticky = false;
            state.Phase = "idle";
            StateStore.SaveSession(sessionId, state);
            StateStore.LogEvent("orch_off", sessionId);
            return HookPayloads.AdditionalContext(
                "UserPromptSubmit",
                "[ORCHESTRATOR] Disabled. Main-session read-only lock released.");
        }

        var match = OrchOnRegex.Match(prompt);
        if (match.Success)
        {
            var rawArgs = match.Groups[1].Success ? match.Groups[1].Value.Trim() : string.Empty;
            var sticky = StickyFlagRegex.IsMatch(rawArgs);
            var fast = FastFlagRegex.IsMatch(rawArgs);
            var noReview = NoReviewFlagRegex.IsMatch(rawArgs);
            var task = StickyFlagRegex.Replace(rawArgs, " ");
            task = FastFlagRegex.Replace(task, " ");
            task = NoReviewFlagRegex.Replace(task, " ").Trim();

            state.Active = true;
            state.Sticky = sticky;
            state.Phase = fast ? "executing" : "planning";
            state.Task = task;
            state.VerifyCmd = string.Empty;
            state.MaxFailures = cfg.MaxFailures;
            state.ReplanCount = 0;
            state.MaxReplans = cfg.MaxReplans;
            state.Executors = new Dictionary<string, ExecutorState>(StringComparer.Ordinal);
            state.LastExecutorId = string.Empty;
            StateStore.SaveSession(sessionId, state);
            StateStore.LogEvent("orch_on", sessionId, new Dictionary<string, object?>
            {
                ["sticky"] = sticky,
                ["fast"] = fast,
                ["no_review"] = noReview,
                ["task"] = ProcessRunner.Truncate(task, 200),
            });

            var flags = new List<string> { sticky ? "sticky" : "single-task" };
            if (fast) flags.Add("fast");
            if (noReview) flags.Add("no-review");
            var modeNote = string.Join(", ", flags);
            var delegationNote = fast
                ? "Fast mode: skip upfront orch-planner and start with orch-executor directly; escalate to orch-planner only on NEEDS_REPLAN / 2-strike failure, and skip orch-reviewer for trivial verified non-test diffs."
                : "Delegate planning to orch-planner, edits to orch-executor, and final audit to orch-reviewer.";
            return HookPayloads.AdditionalContext(
                "UserPromptSubmit",
                $"[ORCHESTRATOR] Active ({modeNote}, max_failures={state.MaxFailures}). Session ID: {sessionId}. " +
                $"Main thread is locked read-only for source files; {delegationNote}");
        }

        if (state.Active)
        {
            state.Phase = "planning";
            StateStore.SaveSession(sessionId, state);
            StateStore.LogEvent("orch_followup_planning", sessionId);
            return HookPayloads.AdditionalContext(
                "UserPromptSubmit",
                $"[ORCHESTRATOR] Follow-up turn starts in PLANNING phase (session {sessionId}). " +
                "Delegate analysis/re-planning to orch-planner before spawning orch-executor. Use /orch-off to disable.");
        }

        return null;
    }

    private static bool IsSyntheticInternalPrompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return false;
        }
        return prompt.Contains("<agent-message", StringComparison.OrdinalIgnoreCase) ||
               prompt.Contains("[Subagent hand-back]", StringComparison.OrdinalIgnoreCase) ||
               prompt.Contains("<task-notification>", StringComparison.OrdinalIgnoreCase) ||
               prompt.TrimStart().StartsWith("Another Claude session sent a message:", StringComparison.OrdinalIgnoreCase);
    }

    private static string UnwrapPastedPrompt(string prompt)
    {
        var current = prompt;
        var pasted = PastedContentRegex.Match(current);
        if (pasted.Success)
        {
            current = pasted.Groups[1].Value;
        }
        var fenced = OuterCodeFenceRegex.Match(current);
        if (fenced.Success)
        {
            current = fenced.Groups[1].Value;
        }
        return current;
    }

    private static JsonObject? HandleSubagentStart(string sessionId, JsonObject payload)
    {
        var agentType = HookPayloads.GetString(payload, "agent_type");
        var agentId = HookPayloads.GetString(payload, "agent_id");
        var state = StateStore.LoadSession(sessionId);

        if (agentType == "orch-executor")
        {
            var execKey = !string.IsNullOrEmpty(agentId)
                ? agentId
                : $"exec-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

            state.Executors[execKey] = new ExecutorState
            {
                AgentId = execKey,
                ConsecutiveFailures = 0,
                TotalFailures = 0,
                Tripped = false,
                EditsSinceVerify = 0,
                LastVerifyPassed = false,
                LastVerifyCmd = string.Empty,
                Failures = new List<FailureRecord>(),
                StartedAt = StateStore.UnixNow(),
            };
            state.LastExecutorId = execKey;
            state.Phase = "executing";
            StateStore.SaveSession(sessionId, state);
            StateStore.LogEvent("subagent_start", sessionId, new Dictionary<string, object?>
            {
                ["agent_type"] = agentType,
                ["agent_id"] = execKey,
            });
        }
        else if (agentType == "orch-planner")
        {
            state.Phase = "planning";
            StateStore.SaveSession(sessionId, state);
            StateStore.LogEvent("subagent_start", sessionId, new Dictionary<string, object?>
            {
                ["agent_type"] = agentType,
                ["agent_id"] = agentId,
            });
        }
        else if (agentType == "orch-reviewer")
        {
            state.Phase = "reviewing";
            StateStore.SaveSession(sessionId, state);
            StateStore.LogEvent("subagent_start", sessionId, new Dictionary<string, object?>
            {
                ["agent_type"] = agentType,
                ["agent_id"] = agentId,
            });
        }

        return null;
    }

    private static bool IsShellTool(string toolName)
        => toolName is "Bash" or "PowerShell";

    private static JsonObject? HandlePreToolUse(string sessionId, JsonObject payload, OrchestratorConfig cfg)
    {
        var agentType = HookPayloads.GetString(payload, "agent_type");
        var agentId = HookPayloads.GetString(payload, "agent_id");
        var toolName = HookPayloads.GetString(payload, "tool_name");

        if (ReadOnlyAgents.Contains(agentType))
        {
            if (EditTools.Contains(toolName))
            {
                StateStore.LogEvent("pre_tool_deny", sessionId, new Dictionary<string, object?>
                {
                    ["agent_type"] = agentType,
                    ["tool"] = toolName,
                });
                return HookPayloads.PreToolUseDeny(
                    $"{agentType} is strictly read-only. Do not modify files; return your plan or review instead.");
            }

            if (IsShellTool(toolName))
            {
                var cmd = HookPayloads.GetNestedString(payload, "tool_input", "command");
                var (allowed, reason) = BashGuard.CheckReadOnlyBash(cmd);
                if (!allowed)
                {
                    StateStore.LogEvent("pre_tool_deny", sessionId, new Dictionary<string, object?>
                    {
                        ["agent_type"] = agentType,
                        ["tool"] = toolName,
                        ["reason"] = reason,
                    });
                    return HookPayloads.PreToolUseDeny($"{agentType} read-only {toolName} guard: {reason}");
                }
            }

            return null;
        }

        if (agentType == "orch-executor")
        {
            var state = StateStore.LoadSession(sessionId);
            var execId = !string.IsNullOrEmpty(agentId) ? agentId : state.LastExecutorId;
            if (!string.IsNullOrEmpty(execId) &&
                state.Executors.TryGetValue(execId, out var executor) &&
                executor.Tripped)
            {
                var cbMsg =
                    $"CIRCUIT BREAKER LOCKED: verification failed {executor.ConsecutiveFailures}/{state.MaxFailures} times in a row. " +
                    "Stop making changes immediately and return STATUS: NEEDS_REPLAN with the exact failure output and git diff.";

                if (EditTools.Contains(toolName))
                {
                    StateStore.LogEvent("circuit_breaker_block", sessionId, new Dictionary<string, object?>
                    {
                        ["agent_id"] = execId,
                        ["tool"] = toolName,
                    });
                    return HookPayloads.PreToolUseDeny(cbMsg);
                }

                if (IsShellTool(toolName))
                {
                    var cmd = HookPayloads.GetNestedString(payload, "tool_input", "command");
                    var (allowed, reason) = BashGuard.CheckCircuitBreakerBash(cmd);
                    if (!allowed)
                    {
                        StateStore.LogEvent("circuit_breaker_block", sessionId, new Dictionary<string, object?>
                        {
                            ["agent_id"] = execId,
                            ["tool"] = toolName,
                            ["reason"] = reason,
                        });
                        return HookPayloads.PreToolUseDeny($"{cbMsg} ({reason})");
                    }
                }
            }

            return null;
        }

        if (string.IsNullOrEmpty(agentType) && EditTools.Contains(toolName))
        {
            var state = StateStore.LoadSession(sessionId);
            if (state.Active && cfg.EnforceMainReadonly)
            {
                var filePath = HookPayloads.GetNestedString(payload, "tool_input", "file_path", "notebook_path", "path");
                if (!IsAllowedMainEditPath(filePath))
                {
                    StateStore.LogEvent("main_lock_deny", sessionId, new Dictionary<string, object?>
                    {
                        ["tool"] = toolName,
                        ["file_path"] = filePath,
                    });
                    return HookPayloads.PreToolUseDeny(
                        "Orchestrator mode is active: the main session is locked read-only for source files. " +
                        "Delegate file edits to the orch-executor subagent, or run /orch-off (or claude-orch ctl off) to release the lock.");
                }
            }
        }

        return null;
    }

    private static JsonObject? HandlePostToolUse(string sessionId, JsonObject payload)
    {
        var agentType = HookPayloads.GetString(payload, "agent_type");
        if (agentType != "orch-executor")
        {
            return null;
        }

        var agentId = HookPayloads.GetString(payload, "agent_id");
        var toolName = HookPayloads.GetString(payload, "tool_name");
        var state = StateStore.LoadSession(sessionId);
        var executor = StateStore.GetOrCreateExecutor(state, agentId);

        if (EditTools.Contains(toolName))
        {
            executor.EditsSinceVerify++;
            executor.LastVerifyPassed = false;
            StateStore.SaveSession(sessionId, state);
            return null;
        }

        if (IsShellTool(toolName))
        {
            var cmd = HookPayloads.GetNestedString(payload, "tool_input", "command");
            if (!BashGuard.IsVerificationCommand(cmd, state.VerifyCmd))
            {
                return null;
            }

            payload.TryGetPropertyValue("tool_response", out var respNode);
            var err = DetectResponseError(respNode);
            if (err is not null)
            {
                var (tripped, count, limit) = RecordFailure(sessionId, state, executor, cmd, err, "PostToolUse");
                return HookPayloads.AdditionalContext(
                    "PostToolUse",
                    FormatFailureMessage(tripped, count, limit));
            }

            executor.ConsecutiveFailures = 0;
            executor.LastVerifyPassed = true;
            executor.EditsSinceVerify = 0;
            executor.LastVerifyCmd = cmd;
            StateStore.SaveSession(sessionId, state);
            StateStore.LogEvent("verify_pass", sessionId, new Dictionary<string, object?>
            {
                ["agent_id"] = executor.AgentId,
                ["command"] = cmd,
            });
        }

        return null;
    }

    private static JsonObject? HandlePostToolUseFailure(string sessionId, JsonObject payload)
    {
        var agentType = HookPayloads.GetString(payload, "agent_type");
        var toolName = HookPayloads.GetString(payload, "tool_name");
        if (agentType != "orch-executor" || !IsShellTool(toolName))
        {
            return null;
        }

        if (HookPayloads.GetBool(payload, "is_interrupt"))
        {
            return null;
        }

        var cmd = HookPayloads.GetNestedString(payload, "tool_input", "command");
        var state = StateStore.LoadSession(sessionId);
        if (!BashGuard.IsVerificationCommand(cmd, state.VerifyCmd))
        {
            return null;
        }

        var agentId = HookPayloads.GetString(payload, "agent_id");
        var executor = StateStore.GetOrCreateExecutor(state, agentId);
        var err = HookPayloads.GetString(payload, "error");
        if (string.IsNullOrEmpty(err) && payload.TryGetPropertyValue("tool_response", out var resp) && resp is not null)
        {
            err = resp.ToJsonString();
        }
        if (string.IsNullOrEmpty(err))
        {
            err = "verification command failed";
        }

        var (tripped, count, limit) = RecordFailure(sessionId, state, executor, cmd, err, "PostToolUseFailure");
        return HookPayloads.AdditionalContext(
            "PostToolUseFailure",
            FormatFailureMessage(tripped, count, limit));
    }

    private static JsonObject? HandleSubagentStop(string sessionId, JsonObject payload, OrchestratorConfig cfg)
    {
        var agentType = HookPayloads.GetString(payload, "agent_type");
        if (agentType != "orch-executor")
        {
            return null;
        }

        // Prevent infinite SubagentStop continuation loops.
        if (HookPayloads.GetBool(payload, "stop_hook_active"))
        {
            return null;
        }

        var state = StateStore.LoadSession(sessionId);
        var agentId = HookPayloads.GetString(payload, "agent_id");
        if (string.IsNullOrEmpty(agentId))
        {
            agentId = state.LastExecutorId;
        }

        if (string.IsNullOrEmpty(agentId) || !state.Executors.TryGetValue(agentId, out var executor))
        {
            return null;
        }

        if (executor.Tripped)
        {
            return null;
        }

        if (executor.EditsSinceVerify <= 0 || executor.LastVerifyPassed)
        {
            return null;
        }

        var verifyCmd = state.VerifyCmd.Trim();
        if (string.IsNullOrEmpty(verifyCmd))
        {
            return HookPayloads.StopBlock(
                "You edited files without running any verification check. " +
                "Run the verification command from the plan before reporting STATUS: DONE, " +
                "or report STATUS: NEEDS_REPLAN if no check can be run.");
        }

        var cwd = HookPayloads.GetString(payload, "cwd");
        if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
        {
            cwd = Environment.CurrentDirectory;
        }

        var proc = ProcessRunner.RunShell(verifyCmd, cwd, cfg.VerifyTimeoutSec);
        if (!proc.TimedOut && proc.ExitCode == 0)
        {
            executor.LastVerifyPassed = true;
            executor.ConsecutiveFailures = 0;
            executor.EditsSinceVerify = 0;
            executor.LastVerifyCmd = verifyCmd;
            StateStore.SaveSession(sessionId, state);
            StateStore.LogEvent("subagent_stop_verify_pass", sessionId, new Dictionary<string, object?>
            {
                ["agent_id"] = agentId,
                ["command"] = verifyCmd,
            });
            return null;
        }

        var errText = proc.TimedOut
            ? $"Verification command timed out after {cfg.VerifyTimeoutSec}s: {verifyCmd}"
            : $"exit code {proc.ExitCode}\n{ProcessRunner.Truncate(proc.StdOut + (string.IsNullOrEmpty(proc.StdErr) ? string.Empty : "\n" + proc.StdErr), 1000)}";

        var (tripped, count, limit) = RecordFailure(sessionId, state, executor, verifyCmd, errText, "SubagentStop");
        if (tripped)
        {
            return HookPayloads.StopBlock(
                $"CIRCUIT BREAKER TRIPPED ({count}/{limit} consecutive failures) on `{verifyCmd}`:\n" +
                $"{errText}\n" +
                "Do NOT claim DONE; output STATUS: NEEDS_REPLAN with this exact failure output and git diff summary.");
        }

        return HookPayloads.StopBlock(
            $"Verification gate failed (attempt {count}/{limit}) on `{verifyCmd}`:\n" +
            $"{errText}\n" +
            "Fix the failure and re-run verification before finishing.");
    }

    private static JsonObject? HandleSessionEnd()
    {
        StateStore.CleanupOldSessions(7);
        return null;
    }

    private static (bool Tripped, int Count, int Limit) RecordFailure(
        string sessionId,
        SessionState state,
        ExecutorState executor,
        string command,
        string errorText,
        string sourceEvent)
    {
        var limit = state.MaxFailures > 0 ? state.MaxFailures : 2;
        executor.ConsecutiveFailures++;
        executor.TotalFailures++;
        executor.LastVerifyPassed = false;
        executor.Failures.Add(new FailureRecord
        {
            Ts = StateStore.UnixNow(),
            Command = command,
            Error = ProcessRunner.Truncate(errorText, 1200),
        });

        var tripped = executor.ConsecutiveFailures >= limit;
        if (tripped)
        {
            executor.Tripped = true;
            state.Phase = "replanning";
        }

        StateStore.SaveSession(sessionId, state);
        StateStore.LogEvent("verify_failure", sessionId, new Dictionary<string, object?>
        {
            ["agent_id"] = executor.AgentId,
            ["command"] = command,
            ["consecutive_failures"] = executor.ConsecutiveFailures,
            ["max_failures"] = limit,
            ["tripped"] = tripped,
            ["source_event"] = sourceEvent,
        });

        return (tripped, executor.ConsecutiveFailures, limit);
    }

    private static string FormatFailureMessage(bool tripped, int count, int limit)
    {
        if (tripped)
        {
            return $"[ORCHESTRATOR CIRCUIT BREAKER TRIPPED] Verification failed {count}/{limit} consecutive times. " +
                   "Write tools are now locked. Stop immediately and return STATUS: NEEDS_REPLAN with the exact failing output and git diff.";
        }
        return $"[ORCHESTRATOR] Verification failure {count}/{limit}. " +
               "You have one focused fix attempt remaining before the circuit breaker forces a hand-back to orch-planner.";
    }

    private static bool IsAllowedMainEditPath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var normalized = filePath.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => string.Equals(s, ".claude", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (normalized.Contains("/var/folders/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            var full = Path.GetFullPath(filePath);
            var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (full.StartsWith(tempRoot + Path.DirectorySeparatorChar, comparison) ||
                string.Equals(full, tempRoot, comparison))
            {
                return true;
            }
            if (!OperatingSystem.IsWindows() && full.StartsWith("/tmp/", StringComparison.Ordinal))
            {
                return true;
            }
        }
        catch
        {
            // Treat unparseable paths as non-temp.
        }

        return false;
    }

    private static string? DetectResponseError(JsonNode? respNode)
    {
        if (respNode is null)
        {
            return null;
        }

        if (respNode is JsonObject obj)
        {
            if (HookPayloads.GetBool(obj, "is_error"))
            {
                return FirstNonEmpty(
                    HookPayloads.GetString(obj, "error"),
                    HookPayloads.GetString(obj, "stderr"),
                    HookPayloads.GetString(obj, "stdout"),
                    "command failed");
            }

            var errProp = HookPayloads.GetString(obj, "error");
            if (!string.IsNullOrEmpty(errProp))
            {
                return errProp;
            }

            foreach (var codeKey in new[] { "exit_code", "exitCode", "returncode" })
            {
                if (obj.TryGetPropertyValue(codeKey, out var codeNode) &&
                    codeNode is JsonValue codeVal &&
                    codeVal.TryGetValue<int>(out var code) &&
                    code != 0)
                {
                    return FirstNonEmpty(
                        HookPayloads.GetString(obj, "stderr"),
                        HookPayloads.GetString(obj, "stdout"),
                        $"exit code {code}");
                }
            }

            var stderr = HookPayloads.GetString(obj, "stderr");
            var stdout = HookPayloads.GetString(obj, "stdout");
            if (!string.IsNullOrEmpty(stderr) && ExitCodeRegex.IsMatch(stderr))
            {
                return ProcessRunner.Truncate(stderr, 1000);
            }
            if (!string.IsNullOrEmpty(stdout) && ExitCodeRegex.IsMatch(stdout))
            {
                return ProcessRunner.Truncate(stdout, 1000);
            }
            return null;
        }

        if (respNode is JsonValue val && val.TryGetValue<string>(out var str) && ExitCodeRegex.IsMatch(str))
        {
            return ProcessRunner.Truncate(str, 1000);
        }

        return null;
    }

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
            {
                return v;
            }
        }
        return string.Empty;
    }
}
