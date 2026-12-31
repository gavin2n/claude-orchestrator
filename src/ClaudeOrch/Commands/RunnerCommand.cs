using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeOrch.Core;
using ClaudeOrch.Models;

namespace ClaudeOrch.Commands;

public static class RunnerCommand
{
    private static readonly Regex FencedJsonRegex = new(
        @"```(?:json)?\s*(\{.*?\})\s*```",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static readonly Regex VerdictFailRegex = new(
        @"\bVERDICT\s*:\s*FAIL\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private sealed record ClaudeInvocationResult(
        bool Ok,
        string Text,
        string SessionId,
        double CostUsd,
        string Error);

    private sealed class RunOptions
    {
        public string Task { get; set; } = string.Empty;
        public string? TaskFile { get; set; }
        public string Cwd { get; set; } = Environment.CurrentDirectory;
        public string? PlannerModel { get; set; }
        public string? ExecutorModel { get; set; }
        public string? ReviewerModel { get; set; }
        public string? VerifyCmd { get; set; }
        public int? MaxFailures { get; set; }
        public int? MaxReplans { get; set; }
        public int? ExecutorMaxTurns { get; set; }
        public string PermissionMode { get; set; } = "acceptEdits";
        public bool NoEffort { get; set; }
        public bool NoReview { get; set; }
        public bool DryRun { get; set; }
        public string ClaudeBin { get; set; } = "claude";
        public bool Verbose { get; set; }
    }

    public static int Execute(string[] args)
    {
        var opts = ParseArgs(args, out var showHelp, out var error);
        if (showHelp)
        {
            PrintUsage();
            return 0;
        }
        if (error is not null || opts is null)
        {
            if (error is not null)
            {
                Console.Error.WriteLine(error);
            }
            PrintUsage();
            return 1;
        }

        if (!string.IsNullOrEmpty(opts.TaskFile))
        {
            if (!File.Exists(opts.TaskFile))
            {
                Console.Error.WriteLine($"Task file not found: {opts.TaskFile}");
                return 1;
            }
            opts.Task = File.ReadAllText(opts.TaskFile).Trim();
        }

        if (string.IsNullOrWhiteSpace(opts.Task))
        {
            Console.Error.WriteLine("Error: task description is required.");
            PrintUsage();
            return 1;
        }

        var cfg = StateStore.LoadConfig();
        var plannerModel = opts.PlannerModel ?? cfg.PlannerModel;
        var executorModel = opts.ExecutorModel ?? cfg.ExecutorModel;
        var reviewerModel = opts.ReviewerModel ?? cfg.ReviewerModel;
        var maxFailures = opts.MaxFailures ?? cfg.MaxFailures;
        var maxReplans = opts.MaxReplans ?? cfg.MaxReplans;
        var executorMaxTurns = opts.ExecutorMaxTurns ?? cfg.ExecutorMaxTurns;
        var effort = opts.NoEffort ? null : cfg.Effort;
        var cwd = Path.GetFullPath(StateStore.ExpandHome(opts.Cwd));

        var totalCost = 0.0;
        var replanCount = 0;
        var reviewVerdict = opts.NoReview ? "SKIPPED" : "N/A";
        var finalStatus = "FAILED";

        Log($"[ORCH] Phase 1: PLAN (model={plannerModel}, read-only)", opts.Verbose);
        var planRes = InvokeClaude(
            opts.ClaudeBin,
            BuildPlanPrompt(opts.Task, opts.VerifyCmd),
            plannerModel,
            effort,
            disallowedTools: new[] { "Edit", "Write", "NotebookEdit", "Agent" },
            permissionMode: null,
            maxTurns: null,
            resumeSessionId: null,
            cwd,
            timeoutSec: 300,
            opts.Verbose);

        totalCost += planRes.CostUsd;
        if (!planRes.Ok)
        {
            Console.Error.WriteLine($"[ORCH] Planner failed: {planRes.Error}");
            return 1;
        }

        var plan = ParsePlanOutput(planRes.Text, opts.VerifyCmd);
        if (string.Equals(plan.Mode, "answer", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine(!string.IsNullOrWhiteSpace(plan.DirectAnswer) ? plan.DirectAnswer : planRes.Text);
            PrintSummary("ANSWERED", replanCount, maxReplans, "SKIPPED", totalCost, cwd);
            return 0;
        }

        var verifyCmd = !string.IsNullOrWhiteSpace(opts.VerifyCmd) ? opts.VerifyCmd : plan.VerifyCmd;
        if (opts.DryRun)
        {
            Console.WriteLine(JsonSerializer.Serialize(plan, StateStore.JsonOptions));
            PrintSummary("DRY_RUN", replanCount, maxReplans, "SKIPPED", totalCost, cwd);
            return 0;
        }

        var lastVerifyOutput = string.Empty;
        var lastExecutorReport = string.Empty;
        var verifyPassed = false;
        var reviewAttempted = false;

        while (true)
        {
            var execPrompt = BuildExecutorPrompt(opts.Task, plan, verifyCmd);
            Log($"[ORCH] Phase 2: EXECUTE (model={executorModel}, max_turns={executorMaxTurns}, replan={replanCount}/{maxReplans})", opts.Verbose);

            var execRes = InvokeClaude(
                opts.ClaudeBin,
                execPrompt,
                executorModel,
                effort: null,
                disallowedTools: new[] { "Agent" },
                permissionMode: opts.PermissionMode,
                maxTurns: executorMaxTurns,
                resumeSessionId: null,
                cwd,
                timeoutSec: 600,
                opts.Verbose);

            totalCost += execRes.CostUsd;
            if (!execRes.Ok)
            {
                Console.Error.WriteLine($"[ORCH] Executor failed: {execRes.Error}");
                PrintSummary("EXECUTOR_ERROR", replanCount, maxReplans, reviewVerdict, totalCost, cwd);
                return 1;
            }

            lastExecutorReport = execRes.Text;
            var currentExecSession = execRes.SessionId;
            var consecutiveFailures = 0;
            var failureHistory = new List<string>();
            verifyPassed = false;

            if (string.IsNullOrWhiteSpace(verifyCmd))
            {
                Log("[ORCH] No verify_cmd configured; skipping deterministic shell gate.", opts.Verbose);
                verifyPassed = true;
            }
            else
            {
                while (true)
                {
                    Log($"[ORCH] Verifying: {verifyCmd}", opts.Verbose);
                    var vRes = ProcessRunner.RunShell(verifyCmd, cwd, cfg.VerifyTimeoutSec);
                    var combined = FormatVerifyOutput(vRes);
                    lastVerifyOutput = combined;

                    if (!vRes.TimedOut && vRes.ExitCode == 0)
                    {
                        Log("[ORCH] Verification PASSED.", opts.Verbose);
                        verifyPassed = true;
                        break;
                    }

                    consecutiveFailures++;
                    failureHistory.Add($"Attempt {consecutiveFailures} ({verifyCmd}):\n{ProcessRunner.Truncate(combined, 1500)}");
                    Log($"[ORCH] Verification FAILED ({consecutiveFailures}/{maxFailures}).", opts.Verbose);

                    if (consecutiveFailures >= maxFailures)
                    {
                        break;
                    }

                    // Failure 1: resume same executor session for one focused retry.
                    var fixPrompt = BuildRetryPrompt(verifyCmd, combined, consecutiveFailures, maxFailures);
                    var retryRes = InvokeClaude(
                        opts.ClaudeBin,
                        fixPrompt,
                        executorModel,
                        effort: null,
                        disallowedTools: new[] { "Agent" },
                        permissionMode: opts.PermissionMode,
                        maxTurns: executorMaxTurns,
                        resumeSessionId: string.IsNullOrEmpty(currentExecSession) ? null : currentExecSession,
                        cwd,
                        timeoutSec: 600,
                        opts.Verbose);

                    totalCost += retryRes.CostUsd;
                    if (!retryRes.Ok)
                    {
                        Console.Error.WriteLine($"[ORCH] Executor retry failed: {retryRes.Error}");
                        break;
                    }
                    lastExecutorReport = retryRes.Text;
                    if (!string.IsNullOrEmpty(retryRes.SessionId))
                    {
                        currentExecSession = retryRes.SessionId;
                    }
                }
            }

            if (!verifyPassed)
            {
                if (replanCount >= maxReplans)
                {
                    finalStatus = "FAILED_VERIFY_EXHAUSTED";
                    break;
                }

                replanCount++;
                Log($"[ORCH] Circuit breaker tripped -> Phase 2b: REPLAN {replanCount}/{maxReplans} (model={plannerModel})", opts.Verbose);
                var replanPrompt = BuildReplanPrompt(
                    opts.Task,
                    plan,
                    string.Join("\n\n", failureHistory),
                    ProcessRunner.GetGitDiffStat(cwd),
                    ProcessRunner.GetGitDiff(cwd, 12000),
                    reviewFindings: null);

                var replanRes = InvokeClaude(
                    opts.ClaudeBin,
                    replanPrompt,
                    plannerModel,
                    effort,
                    disallowedTools: new[] { "Edit", "Write", "NotebookEdit", "Agent" },
                    permissionMode: null,
                    maxTurns: null,
                    resumeSessionId: null,
                    cwd,
                    timeoutSec: 300,
                    opts.Verbose);

                totalCost += replanRes.CostUsd;
                if (!replanRes.Ok)
                {
                    Console.Error.WriteLine($"[ORCH] Re-planner failed: {replanRes.Error}");
                    finalStatus = "REPLAN_ERROR";
                    break;
                }

                plan = ParsePlanOutput(replanRes.Text, opts.VerifyCmd ?? verifyCmd);
                if (string.IsNullOrWhiteSpace(opts.VerifyCmd) && !string.IsNullOrWhiteSpace(plan.VerifyCmd))
                {
                    verifyCmd = plan.VerifyCmd;
                }
                continue;
            }

            // Verification passed — run independent read-only review unless disabled.
            if (opts.NoReview)
            {
                finalStatus = "DONE";
                reviewVerdict = "SKIPPED";
                break;
            }

            reviewAttempted = true;
            Log($"[ORCH] Phase 3: REVIEW (model={reviewerModel}, read-only)", opts.Verbose);
            var revPrompt = BuildReviewPrompt(
                opts.Task,
                plan,
                ProcessRunner.GetGitDiffStat(cwd),
                ProcessRunner.GetGitDiff(cwd, 16000),
                lastVerifyOutput,
                lastExecutorReport);

            var revRes = InvokeClaude(
                opts.ClaudeBin,
                revPrompt,
                reviewerModel,
                effort,
                disallowedTools: new[] { "Edit", "Write", "NotebookEdit", "Agent" },
                permissionMode: null,
                maxTurns: null,
                resumeSessionId: null,
                cwd,
                timeoutSec: 300,
                opts.Verbose);

            totalCost += revRes.CostUsd;
            if (!revRes.Ok)
            {
                Console.Error.WriteLine($"[ORCH] Reviewer failed: {revRes.Error}");
                reviewVerdict = "ERROR";
                finalStatus = "REVIEW_ERROR";
                break;
            }

            var review = ParseReviewOutput(revRes.Text);
            reviewVerdict = review.Verdict.ToUpperInvariant();
            if (reviewVerdict == "PASS")
            {
                finalStatus = "DONE";
                break;
            }

            if (replanCount >= maxReplans)
            {
                finalStatus = "REVIEW_FAIL_EXHAUSTED";
                Console.WriteLine("Reviewer findings (replan budget exhausted):");
                foreach (var f in review.Findings)
                {
                    Console.WriteLine($"- {f}");
                }
                break;
            }

            replanCount++;
            Log($"[ORCH] Review verdict FAIL -> REPLAN {replanCount}/{maxReplans} with reviewer findings", opts.Verbose);
            var reviewReplanPrompt = BuildReplanPrompt(
                opts.Task,
                plan,
                failureDetails: string.Empty,
                ProcessRunner.GetGitDiffStat(cwd),
                ProcessRunner.GetGitDiff(cwd, 12000),
                reviewFindings: review.Findings.Count > 0 ? string.Join("\n", review.Findings.Select(f => "- " + f)) : revRes.Text);

            var revReplanRes = InvokeClaude(
                opts.ClaudeBin,
                reviewReplanPrompt,
                plannerModel,
                effort,
                disallowedTools: new[] { "Edit", "Write", "NotebookEdit", "Agent" },
                permissionMode: null,
                maxTurns: null,
                resumeSessionId: null,
                cwd,
                timeoutSec: 300,
                opts.Verbose);

            totalCost += revReplanRes.CostUsd;
            if (!revReplanRes.Ok)
            {
                Console.Error.WriteLine($"[ORCH] Review re-planner failed: {revReplanRes.Error}");
                finalStatus = "REPLAN_ERROR";
                break;
            }

            plan = ParsePlanOutput(revReplanRes.Text, opts.VerifyCmd ?? verifyCmd);
            if (string.IsNullOrWhiteSpace(opts.VerifyCmd) && !string.IsNullOrWhiteSpace(plan.VerifyCmd))
            {
                verifyCmd = plan.VerifyCmd;
            }
        }

        _ = reviewAttempted;
        PrintSummary(finalStatus, replanCount, maxReplans, reviewVerdict, totalCost, cwd);
        return finalStatus == "DONE" ? 0 : 1;
    }

    public static PlanOutput ParsePlanOutput(string text, string? verifyCmdOverride = null)
    {
        var json = ExtractFencedJson(text);
        if (json is not null)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<PlanOutput>(json, StateStore.JsonOptions);
                if (parsed is not null)
                {
                    if (!string.IsNullOrWhiteSpace(verifyCmdOverride))
                    {
                        parsed.VerifyCmd = verifyCmdOverride;
                    }
                    parsed.Mode = string.IsNullOrWhiteSpace(parsed.Mode) ? "plan" : parsed.Mode;
                    return parsed;
                }
            }
            catch (JsonException)
            {
                // Fall back to plain-text plan wrapper below.
            }
        }

        return new PlanOutput
        {
            Mode = "plan",
            Summary = ProcessRunner.Truncate(text, 400),
            Steps = new List<string> { text.Trim() },
            VerifyCmd = verifyCmdOverride ?? string.Empty,
        };
    }

    public static ReviewOutput ParseReviewOutput(string text)
    {
        var json = ExtractFencedJson(text);
        if (json is not null)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<ReviewOutput>(json, StateStore.JsonOptions);
                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.Verdict))
                {
                    parsed.Verdict = parsed.Verdict.Trim().ToUpperInvariant();
                    return parsed;
                }
            }
            catch (JsonException)
            {
                // Fall back to text verdict check.
            }
        }

        var isFail = VerdictFailRegex.IsMatch(text);
        return new ReviewOutput
        {
            Verdict = isFail ? "FAIL" : "PASS",
            Summary = ProcessRunner.Truncate(text, 400),
            Findings = isFail ? new List<string> { ProcessRunner.Truncate(text, 1200) } : new List<string>(),
        };
    }

    private static string? ExtractFencedJson(string text)
    {
        var match = FencedJsonRegex.Match(text);
        if (match.Success)
        {
            return match.Groups[1].Value;
        }
        var trimmed = text.Trim();
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            return trimmed;
        }
        return null;
    }

    private static ClaudeInvocationResult InvokeClaude(
        string claudeBin,
        string prompt,
        string model,
        string? effort,
        IReadOnlyList<string> disallowedTools,
        string? permissionMode,
        int? maxTurns,
        string? resumeSessionId,
        string cwd,
        int timeoutSec,
        bool verbose)
    {
        var args = new List<string>
        {
            "-p",
            "--output-format", "json",
            "--model", model,
        };

        if (!string.IsNullOrWhiteSpace(effort))
        {
            args.Add("--effort");
            args.Add(effort);
        }

        if (!string.IsNullOrWhiteSpace(permissionMode))
        {
            args.Add("--permission-mode");
            args.Add(permissionMode);
        }

        if (maxTurns.HasValue && maxTurns.Value > 0)
        {
            args.Add("--max-turns");
            args.Add(maxTurns.Value.ToString());
        }

        if (!string.IsNullOrWhiteSpace(resumeSessionId))
        {
            args.Add("--resume");
            args.Add(resumeSessionId);
        }

        if (disallowedTools.Count > 0)
        {
            args.Add("--disallowedTools");
            args.AddRange(disallowedTools);
        }

        args.Add(prompt);

        if (verbose)
        {
            Console.Error.WriteLine($"[ORCH] exec: {claudeBin} {string.Join(' ', args.Take(args.Count - 1))} <prompt:{prompt.Length} chars>");
        }

        ProcessResult proc;
        try
        {
            proc = ProcessRunner.RunProcess(claudeBin, args, cwd, stdin: null, timeoutSec);
        }
        catch (Exception ex)
        {
            return new ClaudeInvocationResult(false, string.Empty, string.Empty, 0, ex.Message);
        }

        if (proc.TimedOut)
        {
            return new ClaudeInvocationResult(false, string.Empty, string.Empty, 0, $"claude timed out after {timeoutSec}s");
        }

        if (proc.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(proc.StdErr) ? proc.StdOut : proc.StdErr;
            return new ClaudeInvocationResult(false, string.Empty, string.Empty, 0, $"exit {proc.ExitCode}: {ProcessRunner.Truncate(err, 800)}");
        }

        try
        {
            var obj = JsonNode.Parse(proc.StdOut) as JsonObject;
            if (obj is null)
            {
                return new ClaudeInvocationResult(true, proc.StdOut.Trim(), string.Empty, 0, string.Empty);
            }

            var isError = obj["is_error"] is JsonValue ev && ev.TryGetValue<bool>(out var eb) && eb;
            var resultText = obj["result"]?.GetValue<string>() ?? proc.StdOut.Trim();
            var sessionId = obj["session_id"]?.GetValue<string>() ?? string.Empty;
            var cost = 0.0;
            if (obj["total_cost_usd"] is JsonValue cv && cv.TryGetValue<double>(out var cd))
            {
                cost = cd;
            }

            if (isError)
            {
                return new ClaudeInvocationResult(false, resultText, sessionId, cost, resultText);
            }
            return new ClaudeInvocationResult(true, resultText, sessionId, cost, string.Empty);
        }
        catch (JsonException)
        {
            return new ClaudeInvocationResult(true, proc.StdOut.Trim(), string.Empty, 0, string.Empty);
        }
    }

    private static string BuildPlanPrompt(string task, string? verifyCmdOverride)
    {
        var verifyNote = string.IsNullOrWhiteSpace(verifyCmdOverride)
            ? "Choose the single best deterministic verification command for this repo (e.g. dotnet test, pytest -q, npm test)."
            : $"Use this exact verify_cmd: `{verifyCmdOverride}`.";

        return $$"""
            You are the read-only Planner in a two-phase planner/executor harness.
            Explore the repository with read-only tools ONLY. Do not modify any files.
            {{verifyNote}}

            Task:
            {{task}}

            Respond with ONLY a fenced JSON block matching this shape:
            ```json
            {
              "mode": "plan",
              "direct_answer": "",
              "summary": "1-2 sentence summary",
              "files": ["path/to/file — reason"],
              "steps": ["ordered concrete step 1", "step 2"],
              "verify_cmd": "exact command",
              "pitfalls": ["edge case or invariant"],
              "replan_triggers": ["concrete stop condition"]
            }
            ```
            If the task is purely a question/explanation requiring zero file changes, set `"mode": "answer"` and put the full answer in `"direct_answer"`.
            """;
    }

    private static string BuildExecutorPrompt(string task, PlanOutput plan, string verifyCmd)
    {
        var planJson = JsonSerializer.Serialize(plan, StateStore.JsonOptions);
        return $"""
            You are the Executor. Implement the following approved plan faithfully and cleanly.
            Keep changes minimal and scoped to the plan.

            Original task:
            {task}

            Approved plan:
            ```json
            {planJson}
            ```

            {(string.IsNullOrWhiteSpace(verifyCmd) ? string.Empty : $"Verification command (will also be checked externally): `{verifyCmd}`")}

            Apply the changes and run verification. Summarize what you changed and the verification result.
            """;
    }

    private static string BuildRetryPrompt(string verifyCmd, string verifyOutput, int attempt, int maxFailures)
    {
        return $"""
            Verification failed (attempt {attempt}/{maxFailures}) on `{verifyCmd}`:

            ```
            {ProcessRunner.Truncate(verifyOutput, 2500)}
            ```

            Fix the root cause with a minimal edit and re-run `{verifyCmd}`. This is your last attempt before control returns to the planner.
            """;
    }

    private static string BuildReplanPrompt(
        string task,
        PlanOutput previousPlan,
        string failureDetails,
        string diffStat,
        string diff,
        string? reviewFindings)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are the read-only Planner repairing a plan after execution friction.");
        sb.AppendLine("Do not edit files. Diagnose the root cause from the evidence below and emit a repaired plan.");
        sb.AppendLine();
        sb.AppendLine("Original task:");
        sb.AppendLine(task);
        sb.AppendLine();
        sb.AppendLine("Previous plan:");
        sb.AppendLine("```json");
        sb.AppendLine(JsonSerializer.Serialize(previousPlan, StateStore.JsonOptions));
        sb.AppendLine("```");
        if (!string.IsNullOrWhiteSpace(failureDetails))
        {
            sb.AppendLine();
            sb.AppendLine("Verification failures:");
            sb.AppendLine(failureDetails);
        }
        if (!string.IsNullOrWhiteSpace(reviewFindings))
        {
            sb.AppendLine();
            sb.AppendLine("Independent reviewer findings:");
            sb.AppendLine(reviewFindings);
        }
        if (!string.IsNullOrWhiteSpace(diffStat))
        {
            sb.AppendLine();
            sb.AppendLine("Current git status / diff --stat:");
            sb.AppendLine(diffStat);
        }
        if (!string.IsNullOrWhiteSpace(diff))
        {
            sb.AppendLine();
            sb.AppendLine("Current git diff:");
            sb.AppendLine("```diff");
            sb.AppendLine(diff);
            sb.AppendLine("```");
        }
        sb.AppendLine();
        sb.AppendLine("""
            Respond with ONLY a fenced JSON block:
            ```json
            {
              "mode": "plan",
              "direct_answer": "",
              "summary": "repaired objective",
              "files": ["path/to/file — reason"],
              "steps": ["concrete fix step 1"],
              "verify_cmd": "exact command",
              "pitfalls": ["what went wrong and how to avoid it"],
              "replan_triggers": ["concrete stop condition"]
            }
            ```
            """);
        return sb.ToString();
    }

    private static string BuildReviewPrompt(
        string task,
        PlanOutput plan,
        string diffStat,
        string diff,
        string verifyOutput,
        string executorReport)
    {
        return $$"""
            You are an independent read-only Reviewer. Do NOT edit any files.
            Audit the changes strictly against the original task and plan. Return FAIL only for real correctness, security, contract, scope, or test defects.

            Original task:
            {{task}}

            Plan summary: {{plan.Summary}}

            Git status / diff --stat:
            {{diffStat}}

            Git diff:
            ```diff
            {{diff}}
            ```

            Verification output:
            ```
            {{ProcessRunner.Truncate(verifyOutput, 1800)}}
            ```

            Executor report:
            {{ProcessRunner.Truncate(executorReport, 1200)}}

            Respond with ONLY a fenced JSON block:
            ```json
            {
              "verdict": "PASS",
              "summary": "1-2 sentence assessment",
              "findings": []
            }
            ```
            If blocking issues exist, set `"verdict": "FAIL"` and populate `"findings"` with `"<severity> <file>:<line> — <issue>"`.
            """;
    }

    private static string FormatVerifyOutput(ProcessResult res)
    {
        if (res.TimedOut)
        {
            return "Verification command timed out.";
        }
        var combined = res.StdOut;
        if (!string.IsNullOrEmpty(res.StdErr))
        {
            combined = string.IsNullOrEmpty(combined) ? res.StdErr : combined + Environment.NewLine + res.StdErr;
        }
        return $"exit code {res.ExitCode}\n{combined.Trim()}";
    }

    private static void PrintSummary(string status, int replans, int maxReplans, string reviewVerdict, double totalCost, string cwd)
    {
        Console.WriteLine();
        Console.WriteLine("=== claude-orch summary ===");
        Console.WriteLine($"Status:         {status}");
        Console.WriteLine($"Replans:        {replans}/{maxReplans}");
        Console.WriteLine($"Review verdict: {reviewVerdict}");
        Console.WriteLine($"Est. cost USD:  ${totalCost:F4}");
        var stat = ProcessRunner.GetGitDiffStat(cwd);
        if (!string.IsNullOrEmpty(stat))
        {
            Console.WriteLine("Changes:");
            Console.WriteLine(stat);
        }
    }

    private static void Log(string msg, bool verbose)
    {
        if (verbose)
        {
            Console.Error.WriteLine(msg);
        }
        else
        {
            Console.WriteLine(msg);
        }
    }

    private static RunOptions? ParseArgs(string[] args, out bool showHelp, out string? error)
    {
        showHelp = false;
        error = null;
        var opts = new RunOptions();
        var positionals = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            switch (a)
            {
                case "-h" or "--help":
                    showHelp = true;
                    return null;
                case "-f" or "--file" when i + 1 < args.Length:
                    opts.TaskFile = args[++i];
                    break;
                case "--cwd" when i + 1 < args.Length:
                    opts.Cwd = args[++i];
                    break;
                case "--planner-model" when i + 1 < args.Length:
                    opts.PlannerModel = args[++i];
                    break;
                case "--executor-model" when i + 1 < args.Length:
                    opts.ExecutorModel = args[++i];
                    break;
                case "--reviewer-model" when i + 1 < args.Length:
                    opts.ReviewerModel = args[++i];
                    break;
                case "--verify-cmd" when i + 1 < args.Length:
                    opts.VerifyCmd = args[++i];
                    break;
                case "--max-failures" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out var mf) || mf < 1)
                    {
                        error = "--max-failures must be an integer >= 1.";
                        return null;
                    }
                    opts.MaxFailures = mf;
                    break;
                case "--max-replans" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out var mr) || mr < 0)
                    {
                        error = "--max-replans must be an integer >= 0.";
                        return null;
                    }
                    opts.MaxReplans = mr;
                    break;
                case "--executor-max-turns" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out var mt) || mt < 1)
                    {
                        error = "--executor-max-turns must be an integer >= 1.";
                        return null;
                    }
                    opts.ExecutorMaxTurns = mt;
                    break;
                case "--permission-mode" when i + 1 < args.Length:
                    opts.PermissionMode = args[++i];
                    break;
                case "--claude-bin" when i + 1 < args.Length:
                    opts.ClaudeBin = args[++i];
                    break;
                case "--no-effort":
                    opts.NoEffort = true;
                    break;
                case "--no-review":
                    opts.NoReview = true;
                    break;
                case "--dry-run":
                    opts.DryRun = true;
                    break;
                case "--verbose":
                    opts.Verbose = true;
                    break;
                default:
                    if (a.StartsWith("-", StringComparison.Ordinal))
                    {
                        error = $"Unknown option: {a}";
                        return null;
                    }
                    positionals.Add(a);
                    break;
            }
        }

        if (positionals.Count > 0)
        {
            opts.Task = string.Join(" ", positionals);
        }

        return opts;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Usage: claude-orch run [options] "<task>"

            Options:
              -f, --file PATH              Read task prompt from file
              --cwd PATH                   Working directory (default: current directory)
              --planner-model MODEL        Planner model alias/ID (default from config or opus)
              --executor-model MODEL       Executor model alias/ID (default from config or sonnet)
              --reviewer-model MODEL       Reviewer model alias/ID (default from config or opus)
              --verify-cmd CMD             Override verification command
              --max-failures N             Consecutive failures before replan (default: 2)
              --max-replans N              Max planner replans (default: 3)
              --executor-max-turns N       Max turns per executor run (default: 30)
              --permission-mode MODE       Claude permission mode (default: acceptEdits)
              --no-effort                  Omit --effort (recommended for LiteLLM/older Bedrock)
              --no-review                  Skip independent review phase
              --dry-run                    Run planner only and print JSON plan
              --claude-bin PATH            Path to claude CLI (default: claude)
              --verbose                    Verbose logging to stderr
            """);
    }
}
