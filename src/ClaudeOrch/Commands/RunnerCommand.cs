using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeOrch.Core;
using ClaudeOrch.Models;

namespace ClaudeOrch.Commands;

public sealed record StreamParseResult(
    bool Ok,
    string Text,
    string SessionId,
    double CostUsd,
    string Error,
    int Turns,
    long? DurationMs,
    string Model,
    bool HasResult);

public sealed record RunResult(int ExitCode, string Status, int Replans, string ReviewVerdict, double TotalCostUsd, double DurationSec, string WorktreePath, string WorktreeBranch, string CommitSha);

public sealed class StreamEventAccumulator
{
    private const int MaxTargetChars = 80;

    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly string[] TargetKeys = { "file_path", "path", "pattern", "command" };

    private readonly string _phaseLabel;
    private readonly TextWriter? _progress;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _sawTypedEvent;
    private JsonObject? _result;

    public StreamEventAccumulator(string phaseLabel, TextWriter? progress = null)
    {
        _phaseLabel = phaseLabel;
        _progress = progress;
    }

    public string SessionId { get; private set; } = string.Empty;
    public string Model { get; private set; } = string.Empty;
    public int ToolUses { get; private set; }
    public bool HasResult => _result is not null;
    public string ResultText { get; private set; } = string.Empty;
    public string ResultSubtype { get; private set; } = string.Empty;
    public bool ResultIsError { get; private set; }
    public double CostUsd { get; private set; }
    public int? NumTurns { get; private set; }
    public long? DurationMs { get; private set; }

    public void ProcessLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        try
        {
            if (JsonNode.Parse(line) is not JsonObject obj)
            {
                return;
            }

            var type = GetString(obj, "type");
            if (type is null)
            {
                return;
            }
            _sawTypedEvent = true;

            switch (type)
            {
                case "system" when GetString(obj, "subtype") == "init":
                    SessionId = GetString(obj, "session_id") ?? SessionId;
                    Model = GetString(obj, "model") ?? Model;
                    break;
                case "assistant":
                    HandleAssistant(obj);
                    break;
                case "result":
                    CaptureResult(obj);
                    _result = obj;
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Tolerate malformed or unexpectedly shaped lines.
        }
    }

    public StreamParseResult Complete(string stdout)
    {
        if (_result is not null)
        {
            var failed = ResultIsError || ResultSubtype.StartsWith("error", StringComparison.Ordinal);
            var error = failed
                ? RunnerCommand.FormatClaudeErrorReason(_result) ?? "claude reported an error"
                : string.Empty;
            return Build(!failed, ResultText, error);
        }

        var trimmed = stdout.Trim();
        try
        {
            if (JsonNode.Parse(trimmed) is JsonObject obj && !obj.ContainsKey("type"))
            {
                CaptureResult(obj);
                var text = GetString(obj, "result") ?? stdout.Trim();
                return Build(!ResultIsError, text, ResultIsError ? text : string.Empty);
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Not a single JSON object.
        }

        return _sawTypedEvent
            ? Build(false, string.Empty, "stream ended without a result event")
            : Build(true, trimmed, string.Empty);
    }

    private StreamParseResult Build(bool ok, string text, string error)
        => new(ok, text, SessionId, CostUsd, error, NumTurns ?? ToolUses, DurationMs, Model, HasResult);

    private void CaptureResult(JsonObject obj)
    {
        SessionId = GetString(obj, "session_id") ?? SessionId;
        ResultText = GetString(obj, "result") ?? string.Empty;
        ResultSubtype = GetString(obj, "subtype") ?? string.Empty;
        ResultIsError = obj["is_error"] is JsonValue ev && ev.TryGetValue<bool>(out var isError) && isError;
        CostUsd = obj["total_cost_usd"] is JsonValue cv && cv.TryGetValue<double>(out var cost) ? cost : 0.0;
        NumTurns = obj["num_turns"] is JsonValue tv && tv.TryGetValue<int>(out var turns) ? turns : null;
        DurationMs = obj["duration_ms"] is JsonValue dv && dv.TryGetValue<long>(out var ms) ? ms : null;
    }

    private void HandleAssistant(JsonObject obj)
    {
        if (obj["message"] is not JsonObject message || message["content"] is not JsonArray content)
        {
            return;
        }

        foreach (var node in content)
        {
            if (node is not JsonObject block || GetString(block, "type") != "tool_use")
            {
                continue;
            }

            ToolUses++;
            var name = GetString(block, "name") ?? "tool";
            var target = CompactTarget(block["input"] as JsonObject);
            var line = $"[ORCH] [{_phaseLabel} {(long)_clock.Elapsed.TotalSeconds}s] {name} {target}";
            _progress?.WriteLine(line.TrimEnd());
        }
    }

    private static string CompactTarget(JsonObject? input)
    {
        if (input is null)
        {
            return string.Empty;
        }

        var target = TargetKeys.Select(k => GetString(input, k)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))
            ?? input.Select(kv => GetString(input, kv.Key)).FirstOrDefault(v => v is not null)
            ?? string.Empty;

        target = WhitespaceRegex.Replace(target, " ").Trim();
        return target.Length <= MaxTargetChars ? target : target[..(MaxTargetChars - 3)] + "...";
    }

    private static string? GetString(JsonObject obj, string key)
        => obj[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

public static class RunnerCommand
{
    private const string LeanPlannerSystemPrompt =
        "You are a read-only software architect. Verify external dependency contracts from installed sources, " +
        "trace full end-to-end call paths and sibling operations, check backwards compatibility and failure/recovery semantics, " +
        "and produce an exact minimal plan as the requested fenced JSON block. Never modify files.";

    private const string LeanExecutorSystemPrompt =
        "You are a precise code-editing worker. Apply minimal, exact changes matching the task and plan. " +
        "Do not refactor unrelated code or invent extra features.";

    private const string LeanReviewerSystemPrompt =
        "You are a strict independent code reviewer. Use Read, Grep, and Glob to inspect untouched callers, " +
        "sibling endpoints, and installed dependency types before issuing PASS. Audit the git diff and verification results " +
        "for correctness, edge cases, contract regressions, failure/recovery semantics, backwards compatibility, and test integrity. " +
        "Respond ONLY with the requested fenced JSON block.";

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
        string Error,
        int Turns,
        double DurationSec,
        string Model);

    private sealed class RunOptions
    {
        public string Task { get; set; } = string.Empty;
        public string? TaskFile { get; set; }
        public string Cwd { get; set; } = Environment.CurrentDirectory;
        public string? Profile { get; set; }
        public string? Strategy { get; set; }
        public string? ReviewMode { get; set; }
        public string? PlannerModel { get; set; }
        public string? ExecutorModel { get; set; }
        public string? ReviewerModel { get; set; }
        public string? VerifyCmd { get; set; }
        public string? FastVerifyCmd { get; set; }
        public bool WarmReplan { get; set; }
        public int? MaxFailures { get; set; }
        public int? MaxReplans { get; set; }
        public int? ExecutorMaxTurns { get; set; }
        public string PermissionMode { get; set; } = "acceptEdits";
        public string? PlanEffort { get; set; }
        public string? ReplanEffort { get; set; }
        public string? ReviewEffort { get; set; }
        public bool NoEffort { get; set; }
        public bool NoReview { get; set; }
        public bool FullPrompt { get; set; }
        public bool AllowMcp { get; set; }
        public bool DryRun { get; set; }
        public string ClaudeBin { get; set; } = "claude";
        public string? LocalUrl { get; set; }
        public string? LocalModel { get; set; }
        public string? LocalApiKeyFile { get; set; }
        public bool Verbose { get; set; }
        public bool InPlace { get; set; }
        public bool Worktree { get; set; }
        public string? WorktreeBranch { get; set; }
        public string? BaseRef { get; set; }
        public bool NoFetch { get; set; }
    }

    public static Dictionary<string, EscalationProfile> GetEffectiveProfiles(OrchestratorConfig cfg)
    {
        var profiles = new Dictionary<string, EscalationProfile>(StringComparer.OrdinalIgnoreCase)
        {
            ["balanced"] = new EscalationProfile
            {
                Description = "Opus lean plan (medium) -> Sonnet exec -> external verify -> Opus replan (high) -> Opus review (medium).",
                Strategy = "plan-first",
                ReviewMode = "always",
                PlannerModel = "opus",
                ReviewerModel = "opus",
                PlanEffort = "medium",
                ReplanEffort = "high",
                ReviewEffort = "medium",
                Workers = new List<WorkerTier>
                {
                    new() { Name = "sonnet", Provider = "claude", Model = "sonnet", MaxTurns = 30, MaxFailures = 2, TimeoutSec = 420 },
                },
            },
            ["thorough"] = new EscalationProfile
            {
                Description = "Deep audit profile: Opus plan (high) -> Sonnet exec -> external verify -> Opus replan (high) -> Opus review (high).",
                Strategy = "plan-first",
                ReviewMode = "always",
                PlannerModel = "opus",
                ReviewerModel = "opus",
                PlanEffort = "high",
                ReplanEffort = "high",
                ReviewEffort = "high",
                Workers = new List<WorkerTier>
                {
                    new() { Name = "sonnet", Provider = "claude", Model = "sonnet", MaxTurns = 35, MaxFailures = 2, TimeoutSec = 480 },
                },
            },
            ["pro-saver"] = new EscalationProfile
            {
                Description = "Adaptive Haiku -> Sonnet -> Opus replan escalation with conditional review (stretches Claude Pro quota).",
                Strategy = "adaptive",
                ReviewMode = "auto",
                TriageModel = "haiku",
                PlannerModel = "opus",
                ReviewerModel = "opus",
                PlanEffort = "medium",
                ReplanEffort = "high",
                ReviewEffort = "low",
                Workers = new List<WorkerTier>
                {
                    new() { Name = "haiku", Provider = "claude", Model = "haiku", MaxTurns = 15, MaxFailures = 1, TimeoutSec = 300 },
                    new() { Name = "sonnet", Provider = "claude", Model = "sonnet", MaxTurns = 25, MaxFailures = 2, TimeoutSec = 420 },
                },
            },
            ["local-first"] = new EscalationProfile
            {
                Description = "Local OpenAI-compatible worker (e.g. qwen4-35b/gemma4) -> Haiku -> Sonnet -> Opus replan.",
                Strategy = "adaptive",
                ReviewMode = "auto",
                TriageModel = "haiku",
                PlannerModel = "opus",
                ReviewerModel = "opus",
                PlanEffort = "medium",
                ReplanEffort = "high",
                ReviewEffort = "low",
                Workers = new List<WorkerTier>
                {
                    BuildDefaultLocalTier(),
                    new() { Name = "haiku", Provider = "claude", Model = "haiku", MaxTurns = 15, MaxFailures = 1, TimeoutSec = 300 },
                    new() { Name = "sonnet", Provider = "claude", Model = "sonnet", MaxTurns = 25, MaxFailures = 2, TimeoutSec = 420 },
                },
            },
            ["deepseek-first"] = new EscalationProfile
            {
                Description = "DeepSeek API worker (requires DEEPSEEK_API_KEY) -> Sonnet -> Opus replan.",
                Strategy = "adaptive",
                ReviewMode = "auto",
                TriageModel = "haiku",
                PlannerModel = "opus",
                ReviewerModel = "opus",
                PlanEffort = "medium",
                ReplanEffort = "high",
                ReviewEffort = "low",
                Workers = new List<WorkerTier>
                {
                    new()
                    {
                        Name = "deepseek",
                        Provider = "openai",
                        BaseUrl = "https://api.deepseek.com/v1",
                        Model = "deepseek-chat",
                        ApiKeyEnv = "DEEPSEEK_API_KEY",
                        MaxTurns = 18,
                        MaxFailures = 1,
                        TimeoutSec = 180,
                        CostPer1MInput = 0.28,
                        CostPer1MOutput = 0.42,
                    },
                    new() { Name = "sonnet", Provider = "claude", Model = "sonnet", MaxTurns = 25, MaxFailures = 2, TimeoutSec = 420 },
                },
            },
            ["local-deepseek-claude"] = new EscalationProfile
            {
                Description = "Full ladder: Local OpenAI ($0) -> DeepSeek -> Sonnet -> Opus replan.",
                Strategy = "adaptive",
                ReviewMode = "auto",
                TriageModel = "haiku",
                PlannerModel = "opus",
                ReviewerModel = "opus",
                PlanEffort = "medium",
                ReplanEffort = "high",
                ReviewEffort = "low",
                Workers = new List<WorkerTier>
                {
                    BuildDefaultLocalTier(),
                    new()
                    {
                        Name = "deepseek",
                        Provider = "openai",
                        BaseUrl = "https://api.deepseek.com/v1",
                        Model = "deepseek-chat",
                        ApiKeyEnv = "DEEPSEEK_API_KEY",
                        MaxTurns = 18,
                        MaxFailures = 1,
                        TimeoutSec = 180,
                        CostPer1MInput = 0.28,
                        CostPer1MOutput = 0.42,
                    },
                    new() { Name = "sonnet", Provider = "claude", Model = "sonnet", MaxTurns = 25, MaxFailures = 2, TimeoutSec = 420 },
                },
            },
            ["plan-local"] = new EscalationProfile
            {
                Description = "Opus plan (medium) -> Local OpenAI-compatible worker -> Sonnet -> Opus replan (high) -> Opus review (medium).",
                Strategy = "plan-first",
                ReviewMode = "always",
                PlannerModel = "opus",
                ReviewerModel = "opus",
                PlanEffort = "medium",
                ReplanEffort = "high",
                ReviewEffort = "medium",
                Workers = new List<WorkerTier>
                {
                    BuildDefaultLocalTier(),
                    new() { Name = "sonnet", Provider = "claude", Model = "sonnet", MaxTurns = 30, MaxFailures = 2, TimeoutSec = 420 },
                },
            },
            ["plan-cheap"] = new EscalationProfile
            {
                Description = "Opus plan (medium) -> Haiku -> Sonnet -> Opus replan (high) -> Opus review (medium).",
                Strategy = "plan-first",
                ReviewMode = "always",
                PlannerModel = "opus",
                ReviewerModel = "opus",
                PlanEffort = "medium",
                ReplanEffort = "high",
                ReviewEffort = "medium",
                Workers = new List<WorkerTier>
                {
                    new() { Name = "haiku", Provider = "claude", Model = "haiku", MaxTurns = 20, MaxFailures = 1, TimeoutSec = 300 },
                    new() { Name = "sonnet", Provider = "claude", Model = "sonnet", MaxTurns = 30, MaxFailures = 2, TimeoutSec = 420 },
                },
            },
        };

        foreach (var (name, custom) in cfg.Profiles)
        {
            profiles[name] = custom.Clone();
        }

        return profiles;
    }

    private static WorkerTier BuildDefaultLocalTier() => new()
    {
        Name = "local",
        Provider = "openai",
        BaseUrl = Environment.GetEnvironmentVariable("CLAUDE_ORCH_LOCAL_URL") ?? "http://127.0.0.1:8080/v1",
        Model = Environment.GetEnvironmentVariable("CLAUDE_ORCH_LOCAL_MODEL") ?? "qwen4-35b",
        ApiKeyEnv = "CLAUDE_ORCH_LOCAL_API_KEY",
        ApiKeyFile = Environment.GetEnvironmentVariable("CLAUDE_ORCH_LOCAL_API_KEY_FILE"),
        MaxTurns = 15,
        MaxFailures = 1,
        TimeoutSec = 120,
        CostPer1MInput = 0.0,
        CostPer1MOutput = 0.0,
    };

    public static int Execute(string[] args) => ExecuteWithResult(args).ExitCode;

    private static RunResult EarlyResult(int exitCode, string status)
        => new(exitCode, status, 0, "N/A", 0, 0, string.Empty, string.Empty, string.Empty);

    public static RunResult ExecuteWithResult(string[] args)
    {
        var opts = ParseArgs(args, out var showHelp, out var error);
        if (showHelp)
        {
            PrintUsage();
            return EarlyResult(0, "HELP");
        }
        if (error is not null || opts is null)
        {
            if (error is not null)
            {
                Console.Error.WriteLine(error);
            }
            PrintUsage();
            return EarlyResult(1, "INVALID_ARGS");
        }

        if (!string.IsNullOrEmpty(opts.TaskFile))
        {
            if (!File.Exists(opts.TaskFile))
            {
                Console.Error.WriteLine($"Task file not found: {opts.TaskFile}");
                return EarlyResult(1, "INVALID_ARGS");
            }
            opts.Task = File.ReadAllText(opts.TaskFile).Trim();
        }

        if (string.IsNullOrWhiteSpace(opts.Task))
        {
            Console.Error.WriteLine("Error: task description is required.");
            PrintUsage();
            return EarlyResult(1, "INVALID_ARGS");
        }

        var cfg = StateStore.LoadConfig();
        var profiles = GetEffectiveProfiles(cfg);
        var profileName = !string.IsNullOrWhiteSpace(opts.Profile)
            ? opts.Profile.Trim()
            : (!string.IsNullOrWhiteSpace(cfg.DefaultProfile) ? cfg.DefaultProfile.Trim() : null);

        EscalationProfile? activeProfile = null;
        if (profileName is not null)
        {
            if (!profiles.TryGetValue(profileName, out activeProfile))
            {
                Console.Error.WriteLine($"Unknown profile '{profileName}'. Available: {string.Join(", ", profiles.Keys.OrderBy(k => k))}");
                return EarlyResult(1, "INVALID_ARGS");
            }
        }

        var strategy = (opts.Strategy ?? activeProfile?.Strategy ?? cfg.Strategy ?? "plan-first").ToLowerInvariant();
        if (strategy is not ("plan-first" or "adaptive"))
        {
            Console.Error.WriteLine($"Invalid strategy '{strategy}'. Use: plan-first or adaptive.");
            return EarlyResult(1, "INVALID_ARGS");
        }

        var reviewMode = opts.NoReview
            ? "never"
            : (opts.ReviewMode ?? activeProfile?.ReviewMode ?? cfg.ReviewMode ?? "always").ToLowerInvariant();
        if (reviewMode is not ("always" or "auto" or "never"))
        {
            Console.Error.WriteLine($"Invalid review mode '{reviewMode}'. Use: always, auto, or never.");
            return EarlyResult(1, "INVALID_ARGS");
        }

        var plannerModel = opts.PlannerModel ?? activeProfile?.PlannerModel ?? cfg.PlannerModel;
        var executorModel = opts.ExecutorModel ?? cfg.ExecutorModel;
        var reviewerModel = opts.ReviewerModel ?? activeProfile?.ReviewerModel ?? cfg.ReviewerModel;
        var triageModel = activeProfile?.TriageModel ?? "haiku";
        var maxFailures = opts.MaxFailures ?? cfg.MaxFailures;
        var maxReplans = opts.MaxReplans ?? cfg.MaxReplans;
        var executorMaxTurns = opts.ExecutorMaxTurns ?? cfg.ExecutorMaxTurns;
        var leanMode = !opts.FullPrompt && cfg.LeanMode;

        string? planEffort = opts.NoEffort ? null : (opts.PlanEffort ?? activeProfile?.PlanEffort ?? cfg.PlanEffort ?? cfg.Effort);
        string? replanEffort = opts.NoEffort ? null : (opts.ReplanEffort ?? activeProfile?.ReplanEffort ?? cfg.ReplanEffort ?? cfg.Effort);
        string? reviewEffort = opts.NoEffort ? null : (opts.ReviewEffort ?? activeProfile?.ReviewEffort ?? cfg.ReviewEffort ?? cfg.Effort);

        var requestedCwd = Path.GetFullPath(StateStore.ExpandHome(opts.Cwd));
        WorktreeInfo? worktree;
        try
        {
            worktree = WorktreeManager.Prepare(
                requestedCwd,
                new WorktreeOptions(opts.InPlace, opts.Worktree, opts.WorktreeBranch, opts.BaseRef, opts.NoFetch, opts.Task),
                msg => Log(msg, opts.Verbose));
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine($"[ORCH] Worktree setup failed: {ex.Message}");
            return EarlyResult(1, "WORKTREE_ERROR");
        }

        var cwd = worktree?.EffectiveCwd ?? requestedCwd;
        var workers = BuildWorkerLadder(activeProfile, executorModel, executorMaxTurns, maxFailures, opts);

        var totalCost = 0.0;
        var costTrail = new List<(string Label, double CostUsd)>();
        var replanCount = 0;
        var reviewVerdict = reviewMode == "never" ? "SKIPPED" : "N/A";
        var finalStatus = "FAILED";
        var verifyCmd = opts.VerifyCmd ?? string.Empty;
        var fastVerifyCmd = opts.FastVerifyCmd ?? string.Empty;
        var plannerSessionId = string.Empty;
        var runClock = Stopwatch.StartNew();
        var phases = new List<PhaseRecord>();
        var allFindings = new List<string>();

        void RecordRun(string status, string verdict)
        {
            if (opts.DryRun)
            {
                return;
            }

            StateStore.AppendRunRecord(new RunRecord
            {
                Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                Cwd = requestedCwd,
                Task = opts.Task,
                Profile = profileName ?? "default",
                Strategy = strategy,
                ReviewMode = reviewMode,
                Status = status,
                ReviewVerdict = verdict,
                ReviewFindings = allFindings,
                Replans = replanCount,
                TotalCostUsd = totalCost,
                DurationSec = runClock.Elapsed.TotalSeconds,
                WorktreeBranch = worktree?.Branch ?? ProcessRunner.GetGitBranch(cwd),
                Phases = phases,
            });
        }

        RunResult Finish(string status, string verdict, int exitCode)
        {
            // Captured before the worktree is committed or removed.
            var diffStat = ProcessRunner.GetGitDiffStat(cwd);
            var commitSha = string.Empty;
            var keep = false;

            void Remove(WorktreeInfo info)
            {
                if (!WorktreeManager.RemoveWorktree(info))
                {
                    Console.Error.WriteLine($"[ORCH] Warning: could not remove worktree {info.Path}");
                }
            }

            if (worktree is not null)
            {
                if (status is "ANSWERED" or "DRY_RUN")
                {
                    Remove(worktree);
                }
                else if (status == "DONE")
                {
                    try
                    {
                        var committed = WorktreeManager.HasChanges(worktree.Path)
                            ? WorktreeManager.CommitAll(worktree.Path, BuildCommitMessage(opts.Task))
                            : string.Empty;
                        var head = WorktreeManager.GetHeadSha(worktree.Path);
                        if (committed.Length == 0 && head == worktree.BaseSha)
                        {
                            Remove(worktree);
                        }
                        else
                        {
                            commitSha = head;
                            keep = true;
                        }
                    }
                    catch (InvalidOperationException ex)
                    {
                        Console.Error.WriteLine($"[ORCH] Commit failed: {ex.Message}");
                        status = "COMMIT_ERROR";
                        exitCode = 1;
                        keep = true;
                    }
                }
                else
                {
                    keep = true;
                }
            }

            if (status != "PLAN_ERROR")
            {
                PrintSummary(status, replanCount, maxReplans, verdict, totalCost, diffStat, costTrail);
            }
            if (keep && worktree is not null)
            {
                WorktreeManager.PrintKept(worktree, commitSha, status == "DONE");
            }
            RecordRun(status, verdict);

            return new RunResult(
                exitCode,
                status,
                replanCount,
                verdict,
                totalCost,
                runClock.Elapsed.TotalSeconds,
                keep ? worktree!.Path : string.Empty,
                keep ? worktree!.Branch : string.Empty,
                commitSha);
        }

        // Free upfront context: tracked files + initial verification output (0 tokens).
        var trackedFiles = ProcessRunner.GetGitTrackedFiles(cwd, 200);
        var initialVerifyNote = string.Empty;
        if ((!string.IsNullOrWhiteSpace(verifyCmd) || !string.IsNullOrWhiteSpace(fastVerifyCmd)) && !opts.DryRun)
        {
            var pre = RunVerifyGates(fastVerifyCmd, verifyCmd, cwd, cfg.VerifyTimeoutSec, "Preflight verify", opts.Verbose);
            if (pre.Passed)
            {
                initialVerifyNote = "Initial verification check passed (exit 0).";
            }
            else if (string.IsNullOrWhiteSpace(fastVerifyCmd))
            {
                initialVerifyNote = $"Initial verification FAILED:\n{ProcessRunner.Truncate(pre.Output, 2000)}";
            }
            else
            {
                var skippedNote = pre.Command == fastVerifyCmd && !string.IsNullOrWhiteSpace(verifyCmd)
                    ? " (the full verification command was not run)"
                    : string.Empty;
                initialVerifyNote = $"Initial verification FAILED on `{pre.Command}`{skippedNote}:\n{ProcessRunner.Truncate(pre.Output, 2000)}";
            }
        }

        PlanOutput plan;
        var skipInitialPlan = strategy == "adaptive" && !opts.DryRun && !string.IsNullOrWhiteSpace(verifyCmd);

        if (!skipInitialPlan)
        {
            var initialModel = strategy == "adaptive" ? triageModel : plannerModel;
            var initialEffort = strategy == "adaptive" ? null : planEffort;
            Log($"[ORCH] Phase 1: PLAN (model={initialModel}, effort={initialEffort ?? "default"}, lean={leanMode}, read-only)", opts.Verbose);

            var planRes = InvokeClaude(
                opts.ClaudeBin,
                BuildPlanPrompt(opts.Task, opts.VerifyCmd, fastVerifyCmd, trackedFiles, initialVerifyNote),
                initialModel,
                initialEffort,
                phaseLabel: "Plan",
                disallowedTools: new[] { "Edit", "Write", "NotebookEdit", "Agent" },
                permissionMode: null,
                maxTurns: null,
                resumeSessionId: null,
                cwd,
                timeoutSec: 420,
                opts.Verbose,
                systemPrompt: leanMode ? LeanPlannerSystemPrompt : null,
                allowedBuiltinTools: leanMode ? "Read,Grep,Glob" : null,
                leanMode: leanMode,
                allowMcp: opts.AllowMcp);

            totalCost += planRes.CostUsd;
            costTrail.Add(($"Plan({initialModel})", planRes.CostUsd));
            phases.Add(ToPhase("Plan", initialEffort, planRes));
            if (!planRes.Ok)
            {
                Console.Error.WriteLine($"[ORCH] Planner failed: {planRes.Error}");
                return Finish("PLAN_ERROR", reviewVerdict, 1);
            }

            if (string.Equals(initialModel, plannerModel, StringComparison.OrdinalIgnoreCase))
            {
                plannerSessionId = planRes.SessionId;
            }

            plan = ParsePlanOutput(planRes.Text, opts.VerifyCmd);
            if (string.Equals(plan.Mode, "answer", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(!string.IsNullOrWhiteSpace(plan.DirectAnswer) ? plan.DirectAnswer : planRes.Text);
                return Finish("ANSWERED", "SKIPPED", 0);
            }

            verifyCmd = !string.IsNullOrWhiteSpace(opts.VerifyCmd) ? opts.VerifyCmd : plan.VerifyCmd;
            if (opts.DryRun)
            {
                Console.WriteLine(JsonSerializer.Serialize(plan, StateStore.JsonOptions));
                return Finish("DRY_RUN", "SKIPPED", 0);
            }
        }
        else
        {
            Log($"[ORCH] Strategy=adaptive: skipping upfront Opus plan (workers: {string.Join(" -> ", workers.Select(w => w.Name))})", opts.Verbose);
            plan = new PlanOutput
            {
                Mode = "plan",
                Summary = opts.Task,
                VerifyCmd = verifyCmd,
            };
        }

        var lastVerifyOutput = string.Empty;
        var lastExecutorReport = string.Empty;
        var verifyPassed = false;
        var startTierIndex = 0;

        while (true)
        {
            var failureHistory = new List<string>();
            verifyPassed = false;
            var hadAnyWorkerRun = false;

            for (var tierIdx = startTierIndex; tierIdx < workers.Count; tierIdx++)
            {
                var tier = workers[tierIdx];
                var tierMaxFailures = opts.MaxFailures.HasValue && workers.Count == 1
                    ? opts.MaxFailures.Value
                    : Math.Max(1, tier.MaxFailures);

                var prompt = (skipInitialPlan && replanCount == 0 && plan.Steps.Count == 0)
                    ? BuildAdaptiveWorkerPrompt(opts.Task, verifyCmd, fastVerifyCmd, trackedFiles, initialVerifyNote)
                    : BuildExecutorPrompt(opts.Task, plan, verifyCmd, fastVerifyCmd, leanMode);

                Log($"[ORCH] Phase 2: EXECUTE tier={tier.Name} (provider={tier.Provider}, model={tier.Model}, max_turns={tier.MaxTurns}, replan={replanCount}/{maxReplans})", opts.Verbose);

                var execRes = RunWorkerTier(
                    tier,
                    prompt,
                    opts,
                    verifyCmd,
                    cwd,
                    leanMode,
                    out var openAiSession);

                totalCost += execRes.CostUsd;
                phases.Add(ToPhase($"Exec({tier.Name})", tier, opts, execRes));
                if (execRes.Unavailable)
                {
                    Log($"[ORCH] Tier '{tier.Name}' unavailable ({execRes.Error}); escalating.", opts.Verbose);
                    continue;
                }

                costTrail.Add(($"Exec({tier.Name})", execRes.CostUsd));
                if (!execRes.Ok)
                {
                    Log($"[ORCH] Tier '{tier.Name}' error ({execRes.Error}); escalating.", opts.Verbose);
                    failureHistory.Add($"Tier {tier.Name} error: {execRes.Error}");
                    continue;
                }

                hadAnyWorkerRun = true;
                lastExecutorReport = execRes.Text;
                var currentSessionId = execRes.SessionId;
                var consecutiveFailures = 0;

                if (string.IsNullOrWhiteSpace(verifyCmd) && string.IsNullOrWhiteSpace(fastVerifyCmd))
                {
                    Log("[ORCH] No verify_cmd configured; skipping deterministic shell gate.", opts.Verbose);
                    verifyPassed = true;
                    break;
                }

                while (true)
                {
                    var gate = RunVerifyGates(fastVerifyCmd, verifyCmd, cwd, cfg.VerifyTimeoutSec, "Verifying", opts.Verbose);
                    lastVerifyOutput = gate.Output;

                    if (gate.Passed)
                    {
                        Log($"[ORCH] Verification PASSED (tier={tier.Name}).", opts.Verbose);
                        verifyPassed = true;
                        break;
                    }

                    consecutiveFailures++;
                    failureHistory.Add($"Tier {tier.Name} attempt {consecutiveFailures}/{tierMaxFailures} ({gate.Command}):\n{ProcessRunner.Truncate(gate.Output, 1500)}");
                    Log($"[ORCH] Verification FAILED ({consecutiveFailures}/{tierMaxFailures}) on tier={tier.Name}.", opts.Verbose);

                    if (consecutiveFailures >= tierMaxFailures)
                    {
                        break;
                    }

                    var fixPrompt = BuildRetryPrompt(gate.Command, gate.Output,consecutiveFailures, tierMaxFailures, leanMode);
                    WorkerExecResult retryRes;
                    if (string.Equals(tier.Provider, "openai", StringComparison.OrdinalIgnoreCase) && openAiSession is not null)
                    {
                        retryRes = SendTimed(openAiSession, tier, fixPrompt);
                    }
                    else
                    {
                        retryRes = InvokeClaudeAsWorker(
                            tier,
                            fixPrompt,
                            opts,
                            verifyCmd,
                            cwd,
                            leanMode,
                            string.IsNullOrEmpty(currentSessionId) ? null : currentSessionId,
                            phaseLabel: $"Retry({tier.Name})");
                    }

                    totalCost += retryRes.CostUsd;
                    costTrail.Add(($"Retry({tier.Name})", retryRes.CostUsd));
                    phases.Add(ToPhase($"Retry({tier.Name})", tier, opts, retryRes));
                    if (!retryRes.Ok)
                    {
                        Log($"[ORCH] Retry failed on tier={tier.Name}: {retryRes.Error}", opts.Verbose);
                        break;
                    }

                    lastExecutorReport = retryRes.Text;
                    if (!string.IsNullOrEmpty(retryRes.SessionId))
                    {
                        currentSessionId = retryRes.SessionId;
                    }
                }

                if (verifyPassed)
                {
                    break;
                }

                if (tierIdx + 1 < workers.Count)
                {
                    Log($"[ORCH] Escalating from tier '{tier.Name}' to '{workers[tierIdx + 1].Name}'.", opts.Verbose);
                }
            }

            if (!verifyPassed)
            {
                if (!hadAnyWorkerRun && workers.All(w => string.Equals(w.Provider, "openai", StringComparison.OrdinalIgnoreCase)))
                {
                    finalStatus = "EXECUTOR_ERROR";
                    break;
                }

                if (replanCount >= maxReplans)
                {
                    finalStatus = "FAILED_VERIFY_EXHAUSTED";
                    break;
                }

                replanCount++;
                var replanPrompt = BuildReplanPrompt(
                    opts.Task,
                    plan,
                    string.Join("\n\n", failureHistory),
                    ProcessRunner.GetGitDiffStat(cwd),
                    ProcessRunner.GetGitDiff(cwd, 18000),
                    reviewFindings: null);

                var replanRes = InvokePlannerReplan(
                    opts,
                    plannerModel,
                    replanEffort,
                    replanPrompt,
                    ref plannerSessionId,
                    cwd,
                    leanMode,
                    replanCount,
                    maxReplans,
                    ref totalCost,
                    costTrail,
                    phases);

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
                // After an Opus replan, jump directly to the strongest worker tier.
                startTierIndex = workers.Count - 1;
                continue;
            }

            // Verification passed — decide whether to run independent review.
            var diffSummary = ProcessRunner.GetGitDiffSummary(cwd);
            if (!ShouldRunReview(reviewMode, !string.IsNullOrWhiteSpace(verifyCmd), replanCount, diffSummary, out var skipReason))
            {
                Log($"[ORCH] Skipping review ({skipReason}).", opts.Verbose);
                finalStatus = "DONE";
                reviewVerdict = "SKIPPED";
                break;
            }

            var diffText = ProcessRunner.GetGitDiff(cwd, 24000);
            var reviewTools = leanMode ? "Read,Grep,Glob" : null;

            Log($"[ORCH] Phase 3: REVIEW (model={reviewerModel}, effort={reviewEffort ?? "default"}, tools={(reviewTools is null ? "default" : (reviewTools.Length == 0 ? "none" : reviewTools))})", opts.Verbose);
            var revRes = InvokeClaude(
                opts.ClaudeBin,
                BuildReviewPrompt(
                    opts.Task,
                    plan,
                    ProcessRunner.GetGitDiffStat(cwd),
                    diffText,
                    lastVerifyOutput,
                    lastExecutorReport),
                reviewerModel,
                reviewEffort,
                phaseLabel: "Review",
                disallowedTools: new[] { "Edit", "Write", "NotebookEdit", "Agent" },
                permissionMode: null,
                maxTurns: null,
                resumeSessionId: null,
                cwd,
                timeoutSec: 420,
                opts.Verbose,
                systemPrompt: leanMode ? LeanReviewerSystemPrompt : null,
                allowedBuiltinTools: reviewTools,
                leanMode: leanMode,
                allowMcp: opts.AllowMcp);

            totalCost += revRes.CostUsd;
            costTrail.Add(($"Review({reviewerModel})", revRes.CostUsd));
            phases.Add(ToPhase("Review", reviewEffort, revRes));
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

            Console.WriteLine("Reviewer verdict: FAIL");
            Console.WriteLine($"Summary: {review.Summary}");
            foreach (var f in review.Findings)
            {
                Console.WriteLine($"- {f}");
            }
            allFindings.AddRange(review.Findings.Count > 0 ? review.Findings : new List<string> { review.Summary });

            if (replanCount >= maxReplans)
            {
                finalStatus = "REVIEW_FAIL_EXHAUSTED";
                Console.WriteLine("Reviewer replan budget exhausted.");
                break;
            }

            replanCount++;
            Log($"[ORCH] Review verdict FAIL -> REPLAN {replanCount}/{maxReplans} with reviewer findings", opts.Verbose);
            var reviewReplanPrompt = BuildReplanPrompt(
                opts.Task,
                plan,
                failureDetails: string.Empty,
                ProcessRunner.GetGitDiffStat(cwd),
                ProcessRunner.GetGitDiff(cwd, 18000),
                reviewFindings: review.Findings.Count > 0 ? string.Join("\n", review.Findings.Select(f => "- " + f)) : revRes.Text);

            var revReplanRes = InvokePlannerReplan(
                opts,
                plannerModel,
                replanEffort,
                reviewReplanPrompt,
                ref plannerSessionId,
                cwd,
                leanMode,
                replanCount,
                maxReplans,
                ref totalCost,
                costTrail,
                phases);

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
            startTierIndex = workers.Count - 1;
        }

        return Finish(finalStatus, reviewVerdict, finalStatus == "DONE" ? 0 : 1);
    }

    private static string BuildCommitMessage(string task)
    {
        var firstLine = task.Trim().Split('\n')[0].Trim();
        return "orch: " + (firstLine.Length <= 72 ? firstLine : firstLine[..69] + "...");
    }

    public static StreamParseResult ParseStreamOutput(string stdout, string phaseLabel = "", TextWriter? progress = null)
    {
        var accumulator = new StreamEventAccumulator(phaseLabel, progress);
        foreach (var line in stdout.Split('\n'))
        {
            accumulator.ProcessLine(line.TrimEnd('\r'));
        }
        return accumulator.Complete(stdout);
    }

    private static PhaseRecord ToPhase(string label, string? effort, ClaudeInvocationResult res) => new()
    {
        Label = label,
        Model = res.Model,
        Effort = string.IsNullOrWhiteSpace(effort) ? string.Empty : effort,
        CostUsd = res.CostUsd,
        DurationSec = res.DurationSec,
        Turns = res.Turns,
    };

    private static PhaseRecord ToPhase(string label, WorkerTier tier, RunOptions opts, WorkerExecResult res)
    {
        var isOpenAi = string.Equals(tier.Provider, "openai", StringComparison.OrdinalIgnoreCase);
        return new PhaseRecord
        {
            Label = label,
            Model = string.IsNullOrEmpty(res.Model) ? tier.Model : res.Model,
            Effort = isOpenAi || opts.NoEffort || string.IsNullOrWhiteSpace(tier.Effort) ? string.Empty : tier.Effort,
            CostUsd = res.CostUsd,
            DurationSec = res.DurationSec,
            Turns = res.Turns,
        };
    }

    private static WorkerExecResult SendTimed(OpenAiWorkerSession session, WorkerTier tier, string prompt)
    {
        var clock = Stopwatch.StartNew();
        var res = session.Send(prompt);
        return res with { DurationSec = clock.Elapsed.TotalSeconds, Model = tier.Model };
    }

    private static ClaudeInvocationResult InvokePlannerReplan(
        RunOptions opts,
        string plannerModel,
        string? replanEffort,
        string replanPrompt,
        ref string plannerSessionId,
        string cwd,
        bool leanMode,
        int replanCount,
        int maxReplans,
        ref double totalCost,
        List<(string Label, double CostUsd)> costTrail,
        List<PhaseRecord> phases)
    {
        var warmResume = opts.WarmReplan && !string.IsNullOrEmpty(plannerSessionId);
        Log($"[ORCH] Circuit breaker -> Phase 2b: REPLAN {replanCount}/{maxReplans} (model={plannerModel}, effort={replanEffort ?? "default"}, warm_resume={warmResume})", opts.Verbose);

        var res = InvokeClaude(
            opts.ClaudeBin,
            replanPrompt,
            plannerModel,
            replanEffort,
            phaseLabel: "Replan",
            disallowedTools: new[] { "Edit", "Write", "NotebookEdit", "Agent" },
            permissionMode: null,
            maxTurns: null,
            resumeSessionId: warmResume ? plannerSessionId : null,
            cwd,
            timeoutSec: 420,
            opts.Verbose,
            systemPrompt: (leanMode && !warmResume) ? LeanPlannerSystemPrompt : null,
            allowedBuiltinTools: leanMode ? "Read,Grep,Glob" : null,
            leanMode: leanMode,
            allowMcp: opts.AllowMcp);

        totalCost += res.CostUsd;
        costTrail.Add((warmResume ? $"ReplanWarm({plannerModel})" : $"Replan({plannerModel})", res.CostUsd));
        phases.Add(ToPhase("Replan", replanEffort, res));

        if (!res.Ok && warmResume)
        {
            Log($"[ORCH] Warm resume replan failed ({res.Error}); retrying cold replan.", opts.Verbose);
            res = InvokeClaude(
                opts.ClaudeBin,
                replanPrompt,
                plannerModel,
                replanEffort,
                phaseLabel: "Replan",
                disallowedTools: new[] { "Edit", "Write", "NotebookEdit", "Agent" },
                permissionMode: null,
                maxTurns: null,
                resumeSessionId: null,
                cwd,
                timeoutSec: 420,
                opts.Verbose,
                systemPrompt: leanMode ? LeanPlannerSystemPrompt : null,
                allowedBuiltinTools: leanMode ? "Read,Grep,Glob" : null,
                leanMode: leanMode,
                allowMcp: opts.AllowMcp);
            totalCost += res.CostUsd;
            costTrail.Add(($"ReplanCold({plannerModel})", res.CostUsd));
            phases.Add(ToPhase("Replan", replanEffort, res));
        }

        if (res.Ok && !string.IsNullOrEmpty(res.SessionId))
        {
            plannerSessionId = res.SessionId;
        }
        return res;
    }

    private static List<WorkerTier> BuildWorkerLadder(
        EscalationProfile? profile,
        string fallbackExecutorModel,
        int fallbackMaxTurns,
        int fallbackMaxFailures,
        RunOptions opts)
    {
        List<WorkerTier> ladder;
        if (profile is not null && profile.Workers.Count > 0)
        {
            ladder = profile.Workers.Select(w => w.Clone()).ToList();
        }
        else
        {
            ladder = new List<WorkerTier>
            {
                new()
                {
                    Name = fallbackExecutorModel,
                    Provider = "claude",
                    Model = fallbackExecutorModel,
                    MaxTurns = fallbackMaxTurns,
                    MaxFailures = fallbackMaxFailures,
                },
            };
        }

        foreach (var tier in ladder)
        {
            if (string.Equals(tier.Provider, "openai", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(tier.Name, "local", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(opts.LocalUrl))
                {
                    tier.BaseUrl = opts.LocalUrl.Trim();
                }
                if (!string.IsNullOrWhiteSpace(opts.LocalModel))
                {
                    tier.Model = opts.LocalModel.Trim();
                }
                if (!string.IsNullOrWhiteSpace(opts.LocalApiKeyFile))
                {
                    tier.ApiKeyFile = opts.LocalApiKeyFile.Trim();
                }
            }
            if (opts.ExecutorMaxTurns.HasValue && ladder.Count == 1)
            {
                tier.MaxTurns = opts.ExecutorMaxTurns.Value;
            }
            if (opts.ExecutorModel is not null && ladder.Count == 1 && string.Equals(tier.Provider, "claude", StringComparison.OrdinalIgnoreCase))
            {
                tier.Model = opts.ExecutorModel;
                tier.Name = opts.ExecutorModel;
            }
        }

        return ladder;
    }

    private static WorkerExecResult RunWorkerTier(
        WorkerTier tier,
        string prompt,
        RunOptions opts,
        string verifyCmd,
        string cwd,
        bool leanMode,
        out OpenAiWorkerSession? openAiSession)
    {
        openAiSession = null;
        if (string.Equals(tier.Provider, "openai", StringComparison.OrdinalIgnoreCase))
        {
            openAiSession = new OpenAiWorkerSession(tier, cwd, opts.Verbose);
            return SendTimed(openAiSession, tier, prompt);
        }

        return InvokeClaudeAsWorker(tier, prompt, opts, verifyCmd, cwd, leanMode, resumeSessionId: null, phaseLabel: $"Exec({tier.Name})");
    }

    private static WorkerExecResult InvokeClaudeAsWorker(
        WorkerTier tier,
        string prompt,
        RunOptions opts,
        string verifyCmd,
        string cwd,
        bool leanMode,
        string? resumeSessionId,
        string phaseLabel)
    {
        Dictionary<string, string?>? envOverrides = null;
        if (!string.IsNullOrWhiteSpace(tier.BaseUrl))
        {
            envOverrides = new Dictionary<string, string?>
            {
                ["ANTHROPIC_BASE_URL"] = tier.BaseUrl.Trim(),
            };
            if (!string.IsNullOrWhiteSpace(tier.ApiKeyEnv))
            {
                var key = Environment.GetEnvironmentVariable(tier.ApiKeyEnv);
                if (!string.IsNullOrWhiteSpace(key))
                {
                    envOverrides["ANTHROPIC_AUTH_TOKEN"] = key.Trim();
                }
            }
            if (tier.DisableBetas)
            {
                envOverrides["CLAUDE_CODE_DISABLE_EXPERIMENTAL_BETAS"] = "1";
            }
        }

        var hasVerify = !string.IsNullOrWhiteSpace(verifyCmd) || !string.IsNullOrWhiteSpace(opts.FastVerifyCmd);
        var execTools = leanMode
            ? (hasVerify ? "Read,Edit,Write,Grep,Glob" : "Read,Edit,Write,Grep,Glob,Bash")
            : null;

        var res = InvokeClaude(
            opts.ClaudeBin,
            prompt,
            tier.Model,
            effort: opts.NoEffort ? null : tier.Effort,
            phaseLabel: phaseLabel,
            disallowedTools: new[] { "Agent" },
            permissionMode: opts.PermissionMode,
            maxTurns: tier.MaxTurns > 0 ? tier.MaxTurns : opts.ExecutorMaxTurns,
            resumeSessionId: resumeSessionId,
            cwd,
            timeoutSec: tier.TimeoutSec > 0 ? tier.TimeoutSec : 600,
            opts.Verbose,
            systemPrompt: (leanMode && resumeSessionId is null) ? LeanExecutorSystemPrompt : null,
            allowedBuiltinTools: execTools,
            leanMode: leanMode,
            allowMcp: opts.AllowMcp,
            envOverrides: envOverrides);

        return new WorkerExecResult(res.Ok, Unavailable: false, res.Text, res.SessionId, res.CostUsd, res.Error, res.Turns, res.DurationSec, res.Model);
    }

    public static bool ShouldRunReview(
        string reviewMode,
        bool hasVerifyCmd,
        int replanCount,
        GitDiffSummary diffSummary,
        out string skipReason)
    {
        skipReason = string.Empty;
        if (string.Equals(reviewMode, "never", StringComparison.OrdinalIgnoreCase))
        {
            skipReason = "review disabled";
            return false;
        }
        if (!string.Equals(reviewMode, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!hasVerifyCmd)
        {
            return true;
        }
        if (replanCount > 0)
        {
            return true;
        }
        if (diffSummary.ChangedFiles.Count > 2)
        {
            return true;
        }
        if (diffSummary.LinesAdded + diffSummary.LinesRemoved > 40)
        {
            return true;
        }
        if (diffSummary.ChangedFiles.Any(IsTestFile))
        {
            return true;
        }

        skipReason = $"trivial verified diff ({diffSummary.ChangedFiles.Count} file(s), +{diffSummary.LinesAdded}/-{diffSummary.LinesRemoved})";
        return false;
    }

    private static bool IsTestFile(string path)
    {
        var normalized = path.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg.Equals("test", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("tests", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("spec", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("specs", StringComparison.OrdinalIgnoreCase) ||
                seg.Contains("Tests.", StringComparison.OrdinalIgnoreCase) ||
                seg.Contains(".test.", StringComparison.OrdinalIgnoreCase) ||
                seg.Contains(".spec.", StringComparison.OrdinalIgnoreCase) ||
                seg.StartsWith("test_", StringComparison.OrdinalIgnoreCase) ||
                seg.EndsWith("_test.go", StringComparison.OrdinalIgnoreCase) ||
                seg.EndsWith("_test.py", StringComparison.OrdinalIgnoreCase) ||
                seg.EndsWith("Test.cs", StringComparison.OrdinalIgnoreCase) ||
                seg.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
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
                    parsed.Summary ??= string.Empty;
                    parsed.Findings ??= new List<string>();
                    parsed.Findings.RemoveAll(f => f is null);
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

    private static string ResolveClaudeBin(string configuredBin)
    {
        if (!string.Equals(configuredBin, "claude", StringComparison.OrdinalIgnoreCase))
        {
            return configuredBin;
        }

        var envOverride = Environment.GetEnvironmentVariable("CLAUDE_ORCH_CLAUDE_BIN");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return envOverride.Trim();
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var candidates = OperatingSystem.IsWindows()
            ? new[] { "claude.exe", "claude.cmd", "claude.bat", "claude" }
            : new[] { "claude" };

        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (string.IsNullOrEmpty(dir))
            {
                continue;
            }
            foreach (var name in candidates)
            {
                try
                {
                    if (File.Exists(Path.Combine(dir, name)))
                    {
                        return configuredBin;
                    }
                }
                catch
                {
                    // Ignore unreadable PATH entries.
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var found = new List<FileInfo>();
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            CollectMatches(found, Path.Combine(localAppData, "Claude-Data"), "claude_*", "claude-code", depth: 2);
            CollectMatches(found, Path.Combine(localAppData, "Packages"), "Claude_*", Path.Combine("LocalCache", "Roaming", "Claude", "claude-code"), depth: 1);
            CollectMatchesDirect(found, Path.Combine(appData, "Claude", "claude-code"), depth: 1);

            var localBin = Path.Combine(userProfile, ".local", "bin", "claude.exe");
            try
            {
                if (File.Exists(localBin))
                {
                    found.Add(new FileInfo(localBin));
                }
            }
            catch
            {
                // Ignore inaccessible paths.
            }

            var latest = found
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
            if (latest is not null)
            {
                return latest.FullName;
            }
        }

        return configuredBin;
    }

    private static void CollectMatches(List<FileInfo> found, string rootDir, string topPattern, string relativeSubDir, int depth)
    {
        if (string.IsNullOrEmpty(rootDir) || !Directory.Exists(rootDir))
        {
            return;
        }
        try
        {
            foreach (var top in Directory.EnumerateDirectories(rootDir, topPattern))
            {
                CollectMatchesDirect(found, Path.Combine(top, relativeSubDir), depth);
            }
        }
        catch
        {
            // Ignore unreadable directories.
        }
    }

    private static void CollectMatchesDirect(List<FileInfo> found, string dir, int depth)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            return;
        }
        try
        {
            var direct = Path.Combine(dir, "claude.exe");
            if (File.Exists(direct))
            {
                found.Add(new FileInfo(direct));
            }
            if (depth <= 0)
            {
                return;
            }
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                CollectMatchesDirect(found, sub, depth - 1);
            }
        }
        catch
        {
            // Ignore unreadable directories.
        }
    }

    private static ClaudeInvocationResult InvokeClaude(
        string claudeBin,
        string prompt,
        string model,
        string? effort,
        string phaseLabel,
        IReadOnlyList<string> disallowedTools,
        string? permissionMode,
        int? maxTurns,
        string? resumeSessionId,
        string cwd,
        int timeoutSec,
        bool verbose,
        string? systemPrompt = null,
        string? allowedBuiltinTools = null,
        bool leanMode = true,
        bool allowMcp = false,
        IReadOnlyDictionary<string, string?>? envOverrides = null)
    {
        var resolvedBin = ResolveClaudeBin(claudeBin);
        var args = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--model", model,
        };

        if (leanMode)
        {
            args.Add("--disable-slash-commands");
            if (!allowMcp)
            {
                args.Add("--strict-mcp-config");
            }
            if (systemPrompt is not null)
            {
                args.Add("--system-prompt");
                args.Add(systemPrompt);
            }
            if (allowedBuiltinTools is not null)
            {
                args.Add("--tools");
                args.Add(allowedBuiltinTools);
            }
        }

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
            args.Add(string.Join(",", disallowedTools));
        }

        if (verbose)
        {
            Console.Error.WriteLine($"[ORCH] exec: {resolvedBin} {string.Join(' ', args)} <stdin:{prompt.Length} chars>");
        }

        var accumulator = new StreamEventAccumulator(phaseLabel, Console.Error);
        var clock = Stopwatch.StartNew();
        ProcessResult proc;
        try
        {
            proc = ProcessRunner.RunProcessStreaming(
                resolvedBin, args, cwd, stdin: prompt, timeoutSec, accumulator.ProcessLine, envOverrides);
        }
        catch (Exception ex)
        {
            return new ClaudeInvocationResult(false, string.Empty, string.Empty, 0, ex.Message, 0, clock.Elapsed.TotalSeconds, model);
        }

        var parsed = accumulator.Complete(proc.StdOut);
        var durationSec = parsed.DurationMs is long ms ? ms / 1000.0 : clock.Elapsed.TotalSeconds;
        var usedModel = string.IsNullOrEmpty(parsed.Model) ? model : parsed.Model;

        ClaudeInvocationResult Result(bool ok, string text, string sessionId, double cost, string error)
            => new(ok, text, sessionId, cost, error, parsed.Turns, durationSec, usedModel);

        if (proc.TimedOut)
        {
            return Result(false, string.Empty, parsed.SessionId, parsed.CostUsd, $"claude timed out after {timeoutSec}s");
        }

        if (proc.ExitCode != 0)
        {
            var (err, errSessionId, errCost) = ParseNonZeroClaudeError(proc);
            return Result(false, string.Empty, errSessionId, errCost, $"exit {proc.ExitCode}: {err}");
        }

        return Result(parsed.Ok, parsed.Text, parsed.SessionId, parsed.CostUsd, parsed.Error);
    }

    public static (string Error, string SessionId, double CostUsd) ParseNonZeroClaudeError(ProcessResult proc)
    {
        var sessionId = string.Empty;
        var cost = 0.0;
        JsonObject? resultObj = null;
        var sawTypedEvent = false;

        var whole = TryParseObject(proc.StdOut);
        var wholeType = whole is null ? null : GetStringProperty(whole, "type");
        if (whole is not null && (!whole.ContainsKey("type") || wholeType == "result"))
        {
            resultObj = whole;
        }
        else
        {
            foreach (var line in proc.StdOut.Split('\n'))
            {
                var obj = TryParseObject(line);
                var type = obj is null ? null : GetStringProperty(obj, "type");
                if (obj is null || type is null)
                {
                    continue;
                }
                sawTypedEvent = true;
                if (type == "result")
                {
                    resultObj = obj;
                }
                else if (type == "system" && GetStringProperty(obj, "subtype") == "init")
                {
                    sessionId = GetStringProperty(obj, "session_id") ?? sessionId;
                }
            }
        }

        if (resultObj is not null)
        {
            sessionId = GetStringProperty(resultObj, "session_id") ?? sessionId;
            if (resultObj["total_cost_usd"] is JsonValue cv && cv.TryGetValue<double>(out var cd))
            {
                cost = cd;
            }

            var reason = FormatClaudeErrorReason(resultObj);
            if (reason is not null)
            {
                return (reason, sessionId, cost);
            }
        }
        else if (sawTypedEvent)
        {
            var message = string.IsNullOrWhiteSpace(proc.StdErr)
                ? "stream ended without a result event"
                : ProcessRunner.Truncate(proc.StdErr, 800);
            return (message, sessionId, cost);
        }

        var fallback = string.IsNullOrWhiteSpace(proc.StdErr) ? proc.StdOut : proc.StdErr;
        return (ProcessRunner.Truncate(fallback, 800), sessionId, cost);
    }

    internal static string? FormatClaudeErrorReason(JsonObject obj)
    {
        try
        {
            var result = GetStringProperty(obj, "result");
            if (!string.IsNullOrWhiteSpace(result))
            {
                var apiErr = GetStringProperty(obj, "api_error");
                return string.IsNullOrWhiteSpace(apiErr)
                    ? ProcessRunner.Truncate(result, 800)
                    : $"{ProcessRunner.Truncate(result, 700)} ({apiErr})";
            }

            var subtype = GetStringProperty(obj, "subtype");
            var term = GetStringProperty(obj, "terminal_reason");
            if (string.IsNullOrWhiteSpace(subtype))
            {
                return string.IsNullOrWhiteSpace(term) ? null : term;
            }
            return string.IsNullOrWhiteSpace(term) ? subtype : $"{subtype} ({term})";
        }
        catch (ArgumentException)
        {
            // Duplicate property names surface lazily.
            return null;
        }
    }

    private static JsonObject? TryParseObject(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            var obj = JsonNode.Parse(json) as JsonObject;
            _ = obj?.ContainsKey("type");
            return obj;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static string? GetStringProperty(JsonObject obj, string key)
        => obj[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static (bool Passed, string Command, string Output) RunVerifyGates(
        string fastVerifyCmd,
        string verifyCmd,
        string cwd,
        int timeoutSec,
        string logLabel,
        bool verbose)
    {
        var command = string.Empty;
        var output = string.Empty;
        foreach (var cmd in new[] { fastVerifyCmd, verifyCmd })
        {
            if (string.IsNullOrWhiteSpace(cmd))
            {
                continue;
            }

            Log($"[ORCH] {logLabel}: {cmd}", verbose);
            var res = ProcessRunner.RunShell(cmd, cwd, timeoutSec);
            command = cmd;
            output = FormatVerifyOutput(res);
            if (res.TimedOut || res.ExitCode != 0)
            {
                return (false, command, output);
            }
        }

        return (true, command, output);
    }

    private static string DescribeVerifyCommands(string fastVerifyCmd, string verifyCmd)
    {
        if (string.IsNullOrWhiteSpace(fastVerifyCmd))
        {
            return string.IsNullOrWhiteSpace(verifyCmd) ? string.Empty : $"`{verifyCmd}`";
        }

        return string.IsNullOrWhiteSpace(verifyCmd)
            ? $"`{fastVerifyCmd}`"
            : $"`{fastVerifyCmd}` first and then `{verifyCmd}`";
    }

    private static string BuildPlanPrompt(string task, string? verifyCmdOverride, string fastVerifyCmd, string trackedFiles, string initialVerifyNote)
    {
        var verifyNote = string.IsNullOrWhiteSpace(verifyCmdOverride)
            ? "Choose the single best deterministic verification command for this repo (e.g. dotnet test, pytest -q, npm test)."
            : $"Use this exact verify_cmd: `{verifyCmdOverride}`.";

        var sb = new StringBuilder();
        sb.AppendLine("You are the read-only Planner in a two-phase planner/executor harness.");
        sb.AppendLine("Explore the repository with read-only tools ONLY. Do not modify any files.");
        sb.AppendLine(verifyNote);
        if (!string.IsNullOrWhiteSpace(fastVerifyCmd))
        {
            sb.AppendLine($"The harness runs `{fastVerifyCmd}` as a quick pre-check before verify_cmd; verify_cmd must remain the full verification gate.");
        }
        if (!string.IsNullOrWhiteSpace(trackedFiles))
        {
            sb.AppendLine();
            sb.AppendLine("Tracked files:");
            sb.AppendLine(trackedFiles);
        }
        if (!string.IsNullOrWhiteSpace(initialVerifyNote))
        {
            sb.AppendLine();
            sb.AppendLine(initialVerifyNote);
        }
        sb.AppendLine();
        sb.AppendLine("Task:");
        sb.AppendLine(task);
        sb.AppendLine();
        sb.AppendLine("""
            Planning checklist:
            - Real dependency contracts: When code touches a third-party library/SDK, inspect its installed source/types (e.g. .venv, node_modules, vendor dirs) instead of assuming field types or timeouts; plan tests that instantiate real library objects rather than hand-rolled mocks whenever feasible.
            - End-to-end & sibling coverage: Trace changes across all layers (UI/CLI -> request schemas -> routes -> service -> persistence), not just a cited file; check sibling endpoints/operations for the same bug class (locking, HTTP error codes, error cleanup, legacy data migration).
            - Failure & recovery semantics: Handle partial failures safely (avoid committing local state that strands the user if remote steps fail), keep cancel/disconnect paths unblocked during slow or hung I/O with bounded timeouts, and remove partial/invalid files on parse/validation errors.
            - Backwards compatibility & runtime environment: Preserve/convert valid legacy user configs/files instead of rejecting them as corrupt, and ensure network/security filters fit the app's actual deployment environment (e.g., local/LAN/offline vs public internet).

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
            """);
        return sb.ToString();
    }

    private static string BuildAdaptiveWorkerPrompt(string task, string verifyCmd, string fastVerifyCmd, string trackedFiles, string initialVerifyNote)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are the Executor. Fix the task cleanly with minimal edits.");
        if (!string.IsNullOrWhiteSpace(trackedFiles))
        {
            sb.AppendLine();
            sb.AppendLine("Tracked files:");
            sb.AppendLine(trackedFiles);
        }
        if (!string.IsNullOrWhiteSpace(initialVerifyNote))
        {
            sb.AppendLine();
            sb.AppendLine(initialVerifyNote);
        }
        sb.AppendLine();
        sb.AppendLine("Task:");
        sb.AppendLine(task);
        var verifyDesc = DescribeVerifyCommands(fastVerifyCmd, verifyCmd);
        if (verifyDesc.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Do NOT run shell or test commands yourself — the external harness runs {verifyDesc} automatically right after your edits.");
        }
        sb.AppendLine("Apply the minimal edits and briefly summarize what you changed.");
        return sb.ToString();
    }

    private static string BuildExecutorPrompt(string task, PlanOutput plan, string verifyCmd, string fastVerifyCmd, bool leanMode)
    {
        var planJson = JsonSerializer.Serialize(plan, StateStore.JsonOptions);
        var verifyDesc = DescribeVerifyCommands(fastVerifyCmd, verifyCmd);
        var verifyLine = verifyDesc.Length == 0
            ? string.Empty
            : (leanMode
                ? $"Do NOT run shell or test commands yourself — the external harness runs {verifyDesc} automatically right after your edits."
                : $"Verification command (will also be checked externally): {verifyDesc}");
        return $"""
            You are the Executor. Implement the following approved plan faithfully and cleanly.
            Keep changes minimal and scoped to the plan.

            Original task:
            {task}

            Approved plan:
            ```json
            {planJson}
            ```

            {verifyLine}

            Apply the changes and summarize what you changed.
            """;
    }

    private static string BuildRetryPrompt(string verifyCmd, string verifyOutput, int attempt, int maxFailures, bool leanMode)
    {
        var runNote = leanMode
            ? $"Do NOT run `{verifyCmd}` yourself — the external harness will re-run it immediately after your edit."
            : $"Re-run `{verifyCmd}`.";
        return $"""
            Verification failed (attempt {attempt}/{maxFailures}) on `{verifyCmd}`:

            ```
            {ProcessRunner.Truncate(verifyOutput, 2500)}
            ```

            Fix the root cause with a minimal edit. {runNote}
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
            Use Read, Grep, and Glob to verify assumptions directly against the codebase, untouched callers, sibling endpoints, and installed dependencies — do not rely solely on the diff or executor summary.
            Audit the changes strictly against the original task and plan. Return FAIL only for real correctness, security, contract, scope, or test defects.

            Adversarial audit checklist:
            - Mock fidelity: Flag tests that fake third-party SDK/library types with guessed shapes/types instead of verifying or instantiating real library types.
            - End-to-end & sibling gaps: Verify UI/API/schema/service/docs wiring is complete and sibling operations share the same locking, error mapping, cleanup, and legacy-data handling.
            - Failure & recovery paths: Check partial-failure consequences, hung-I/O timeouts/cancellation/disconnect paths, and leftover corrupt files on error.
            - Backwards compatibility & environment fit: Flag stricter validation or network allowlists that break legacy user configs or the app's normal operating environment.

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

    private static void PrintSummary(
        string status,
        int replans,
        int maxReplans,
        string reviewVerdict,
        double totalCost,
        string stat,
        List<(string Label, double CostUsd)> costTrail)
    {
        Console.WriteLine();
        Console.WriteLine("=== claude-orch summary ===");
        Console.WriteLine($"Status:         {status}");
        Console.WriteLine($"Replans:        {replans}/{maxReplans}");
        Console.WriteLine($"Review verdict: {reviewVerdict}");
        Console.WriteLine($"Est. cost USD:  ${totalCost:F4}");
        if (costTrail.Count > 0)
        {
            Console.WriteLine($"Breakdown:      {string.Join(" -> ", costTrail.Select(c => $"{c.Label}=${c.CostUsd:F4}"))}");
        }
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
                case "--profile" when i + 1 < args.Length:
                    opts.Profile = args[++i];
                    break;
                case "--strategy" when i + 1 < args.Length:
                    opts.Strategy = args[++i];
                    break;
                case "--review" when i + 1 < args.Length:
                    opts.ReviewMode = args[++i];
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
                case "--fast-verify-cmd" when i + 1 < args.Length:
                    opts.FastVerifyCmd = args[++i];
                    break;
                case "--plan-effort" when i + 1 < args.Length:
                    opts.PlanEffort = args[++i];
                    break;
                case "--replan-effort" when i + 1 < args.Length:
                    opts.ReplanEffort = args[++i];
                    break;
                case "--review-effort" when i + 1 < args.Length:
                    opts.ReviewEffort = args[++i];
                    break;
                case "--local-url" when i + 1 < args.Length:
                    opts.LocalUrl = args[++i];
                    break;
                case "--local-model" when i + 1 < args.Length:
                    opts.LocalModel = args[++i];
                    break;
                case "--local-api-key-file" when i + 1 < args.Length:
                    opts.LocalApiKeyFile = args[++i];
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
                case "--warm-replan":
                    opts.WarmReplan = true;
                    break;
                case "--no-effort":
                    opts.NoEffort = true;
                    break;
                case "--no-review":
                    opts.NoReview = true;
                    break;
                case "--full-prompt":
                    opts.FullPrompt = true;
                    break;
                case "--allow-mcp":
                    opts.AllowMcp = true;
                    break;
                case "--dry-run":
                    opts.DryRun = true;
                    break;
                case "--verbose":
                    opts.Verbose = true;
                    break;
                case "--in-place" or "--no-worktree":
                    opts.InPlace = true;
                    break;
                case "--worktree":
                    opts.Worktree = true;
                    break;
                case "--worktree-branch" when i + 1 < args.Length:
                    opts.WorktreeBranch = args[++i];
                    break;
                case "--base-ref" when i + 1 < args.Length:
                    opts.BaseRef = args[++i];
                    break;
                case "--no-fetch":
                    opts.NoFetch = true;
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

        if (opts.InPlace && opts.Worktree)
        {
            error = "--in-place and --worktree cannot be combined.";
            return null;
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
              --in-place, --no-worktree    Edit the working directory directly
              --worktree                   Create a worktree even without an 'origin' remote (from HEAD)
              --worktree-branch NAME       Worktree branch (default: orch/<timestamp>-<slug>)
              --base-ref REF               Worktree base (default: origin/HEAD, origin/main, origin/master)
              --no-fetch                   Skip `git fetch origin --prune`
              --profile NAME               Escalation profile (see `claude-orch ctl profiles`)
              --strategy MODE              plan-first | adaptive (default: plan-first)
              --review MODE                always | auto | never (default: always)
              --planner-model MODEL        Planner model alias/ID (default from config or opus)
              --executor-model MODEL       Executor model alias/ID (default from config or sonnet)
              --reviewer-model MODEL       Reviewer model alias/ID (default from config or opus)
              --verify-cmd CMD             Override verification command
              --fast-verify-cmd CMD        Quick check run before the full verify command; failure skips the full run
              --warm-replan                Resume the planner session on replan (default: cold compact replan)
              --plan-effort LEVEL          Planner effort (default: medium)
              --replan-effort LEVEL        Replanner effort (default: high)
              --review-effort LEVEL        Reviewer effort (default: medium)
              --max-failures N             Consecutive failures before replan/escalation (default: 2)
              --max-replans N              Max planner replans (default: 3)
              --executor-max-turns N       Max turns per executor run (default: 30)
              --permission-mode MODE       Claude permission mode (default: acceptEdits)
              --local-url URL              Override local OpenAI-compatible base URL
              --local-model MODEL          Override local OpenAI-compatible model ID
              --local-api-key-file PATH    Read local worker API key from file
              --full-prompt                Disable lean --system-prompt and minimal --tools
              --allow-mcp                  Keep MCP servers enabled in lean mode
              --no-effort                  Omit --effort (recommended for LiteLLM/older Bedrock)
              --no-review                  Alias for --review never
              --dry-run                    Run planner only and print JSON plan
              --claude-bin PATH            Path to claude CLI (auto-discovers Desktop CLI on Windows)
              --verbose                    Verbose logging to stderr
            """);
    }
}
