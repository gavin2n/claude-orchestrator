using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeOrch.Core;

namespace ClaudeOrch.Commands;

public static class CtlCommand
{
    public static readonly string[] RequiredHookEvents =
    {
        "UserPromptSubmit",
        "SubagentStart",
        "PreToolUse",
        "PostToolUse",
        "PostToolUseFailure",
        "SubagentStop",
        "SessionEnd",
    };

    public static readonly string[] RequiredAgents =
    {
        "orch-planner",
        "orch-executor",
        "orch-reviewer",
    };

    public static int Execute(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 1;
        }

        var sub = args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToArray();

        return sub switch
        {
            "init" => CmdInit(rest),
            "set-plan" => CmdSetPlan(rest),
            "done" => CmdDone(rest),
            "off" => CmdOff(rest),
            "status" => CmdStatus(rest),
            "doctor" => CmdDoctor(rest),
            "profiles" => CmdProfiles(),
            "report" => CmdReport(rest),
            "-h" or "--help" or "help" => HelpReturnZero(),
            _ => UnknownSubcommand(sub),
        };
    }

    private static int HelpReturnZero()
    {
        PrintUsage();
        return 0;
    }

    private static int UnknownSubcommand(string sub)
    {
        Console.Error.WriteLine($"Unknown ctl subcommand: {sub}");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Usage: claude-orch ctl <subcommand> [options]

            Subcommands:
              init     [--session ID] [--task TEXT] [--max-failures N] [--sticky]
              set-plan [--session ID] [--verify-cmd CMD] [--max-failures N] [--task TEXT] [--replan]
              done     [--session ID]
              off      [--session ID]
              status   [--session ID] [--json]
              doctor   [--claude-dir PATH]
              profiles
              report   [--json] [--last N] [--profile NAME]
            """);
    }

    private static int CmdReport(string[] args)
    {
        var asJson = false;
        var last = 10;
        string? profile = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--json")
            {
                asJson = true;
            }
            else if (args[i] == "--last" && i + 1 < args.Length)
            {
                if (!int.TryParse(args[++i], out last) || last < 1)
                {
                    Console.Error.WriteLine("--last must be an integer >= 1.");
                    return 1;
                }
            }
            else if (args[i] == "--profile" && i + 1 < args.Length)
            {
                profile = args[++i];
            }
            else
            {
                Console.Error.WriteLine($"Unknown option or missing value for report: {args[i]}");
                return 1;
            }
        }

        var records = StateStore.LoadRunRecords()
            .Where(r => profile is null || string.Equals(r.Profile, profile, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var groups = records
            .GroupBy(r => r.Profile, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var passed = g.Count(r => r.Status is "DONE" or "ANSWERED");
                return new
                {
                    profile = g.Key,
                    runs = g.Count(),
                    passed,
                    pass_rate_pct = Math.Round(100.0 * passed / g.Count(), 1),
                    avg_cost_usd = g.Average(r => r.TotalCostUsd),
                    total_cost_usd = g.Sum(r => r.TotalCostUsd),
                    avg_duration_sec = g.Average(r => r.DurationSec),
                    total_replans = g.Sum(r => r.Replans),
                };
            })
            .ToList();
        var recent = Enumerable.Reverse(records).Take(last).ToList();

        if (asJson)
        {
            var report = new { total_runs = records.Count, profiles = groups, recent };
            Console.WriteLine(JsonSerializer.Serialize(report, StateStore.JsonOptions));
            return 0;
        }

        if (records.Count == 0)
        {
            Console.WriteLine("No runs recorded.");
            return 0;
        }

        Console.WriteLine($"{"Profile",-22} {"Runs",5} {"Passed",6} {"Pass%",7} {"Avg USD",10} {"Total USD",10} {"Avg sec",9} {"Replans",7}");
        foreach (var g in groups)
        {
            Console.WriteLine(FormattableString.Invariant(
                $"{g.profile,-22} {g.runs,5} {g.passed,6} {g.pass_rate_pct,7:F1} {g.avg_cost_usd,10:F4} {g.total_cost_usd,10:F4} {g.avg_duration_sec,9:F1} {g.total_replans,7}"));
        }

        Console.WriteLine();
        Console.WriteLine($"Recent runs (last {recent.Count}):");
        foreach (var r in recent)
        {
            var when = r.Timestamp.Length >= 19 ? r.Timestamp[..19].Replace('T', ' ') + "Z" : r.Timestamp;
            var task = Regex.Replace(r.Task, @"\s+", " ").Trim();
            if (task.Length > 60)
            {
                task = task[..57] + "...";
            }
            Console.WriteLine(FormattableString.Invariant(
                $"  {when}  {r.Profile}  {r.Status}  verdict={r.ReviewVerdict}  ${r.TotalCostUsd:F4}  {r.DurationSec:F1}s  replans={r.Replans}  {task}"));
        }
        return 0;
    }

    private static string ResolveSessionId(string? explicitId)
    {
        if (!string.IsNullOrWhiteSpace(explicitId))
        {
            return explicitId;
        }
        var env = Environment.GetEnvironmentVariable("CLAUDE_SESSION_ID");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env;
        }
        return StateStore.FindLatestSessionId(preferActive: true) ?? "default";
    }

    private static int CmdInit(string[] args)
    {
        string? session = null;
        var task = string.Empty;
        int? maxFailures = null;
        var sticky = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--session" when i + 1 < args.Length:
                    session = args[++i];
                    break;
                case "--task" when i + 1 < args.Length:
                    task = args[++i];
                    break;
                case "--max-failures" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out var mf) || mf < 1)
                    {
                        Console.Error.WriteLine("--max-failures must be an integer >= 1.");
                        return 1;
                    }
                    maxFailures = mf;
                    break;
                case "--sticky":
                    sticky = true;
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option for init: {args[i]}");
                    return 1;
            }
        }

        var sid = ResolveSessionId(session);
        var cfg = StateStore.LoadConfig();
        var state = StateStore.LoadSession(sid);
        state.Active = true;
        state.Sticky = sticky;
        state.Phase = "planning";
        state.Task = task;
        state.VerifyCmd = string.Empty;
        state.MaxFailures = maxFailures ?? cfg.MaxFailures;
        state.ReplanCount = 0;
        state.MaxReplans = cfg.MaxReplans;
        state.Executors = new(StringComparer.Ordinal);
        state.LastExecutorId = string.Empty;
        StateStore.SaveSession(sid, state);
        StateStore.LogEvent("ctl_init", sid, new Dictionary<string, object?> { ["sticky"] = sticky });
        Console.WriteLine($"Initialized orchestrator session '{sid}' (max_failures={state.MaxFailures}, sticky={state.Sticky}).");
        return 0;
    }

    private static int CmdSetPlan(string[] args)
    {
        string? session = null;
        string? verifyCmd = null;
        int? maxFailures = null;
        string? task = null;
        var replan = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--session" when i + 1 < args.Length:
                    session = args[++i];
                    break;
                case "--verify-cmd" when i + 1 < args.Length:
                    verifyCmd = args[++i];
                    break;
                case "--max-failures" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out var mf) || mf < 1)
                    {
                        Console.Error.WriteLine("--max-failures must be an integer >= 1.");
                        return 1;
                    }
                    maxFailures = mf;
                    break;
                case "--task" when i + 1 < args.Length:
                    task = args[++i];
                    break;
                case "--replan":
                    replan = true;
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option for set-plan: {args[i]}");
                    return 1;
            }
        }

        var sid = ResolveSessionId(session);
        var state = StateStore.LoadSession(sid);
        if (!state.Active)
        {
            state.Active = true;
        }
        if (verifyCmd is not null)
        {
            state.VerifyCmd = verifyCmd;
        }
        if (maxFailures.HasValue)
        {
            state.MaxFailures = maxFailures.Value;
        }
        if (task is not null)
        {
            state.Task = task;
        }
        if (replan)
        {
            state.ReplanCount++;
            state.Phase = "replanning";
        }
        else
        {
            state.Phase = "planned";
        }
        StateStore.SaveSession(sid, state);
        StateStore.LogEvent("ctl_set_plan", sid, new Dictionary<string, object?>
        {
            ["verify_cmd"] = state.VerifyCmd,
            ["replan"] = replan,
            ["replan_count"] = state.ReplanCount,
        });
        Console.WriteLine($"Updated plan for session '{sid}' (phase={state.Phase}, replan_count={state.ReplanCount}, verify_cmd=\"{state.VerifyCmd}\").");
        return 0;
    }

    private static int CmdDone(string[] args)
    {
        string? session = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--session" && i + 1 < args.Length)
            {
                session = args[++i];
            }
            else
            {
                Console.Error.WriteLine($"Unknown option for done: {args[i]}");
                return 1;
            }
        }

        var sid = ResolveSessionId(session);
        var state = StateStore.LoadSession(sid);
        var kept = state.Sticky;
        if (kept)
        {
            state.Phase = "planning";
        }
        else
        {
            state.Active = false;
            state.Phase = "done";
        }
        StateStore.SaveSession(sid, state);
        StateStore.LogEvent("ctl_done", sid, new Dictionary<string, object?> { ["sticky"] = kept });
        Console.WriteLine(kept
            ? $"Session '{sid}' task completed; sticky mode keeps orchestrator lock active."
            : $"Session '{sid}' completed; main-session read-only lock released.");
        return 0;
    }

    private static int CmdOff(string[] args)
    {
        string? session = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--session" && i + 1 < args.Length)
            {
                session = args[++i];
            }
            else
            {
                Console.Error.WriteLine($"Unknown option for off: {args[i]}");
                return 1;
            }
        }

        var sid = ResolveSessionId(session);
        var state = StateStore.LoadSession(sid);
        state.Active = false;
        state.Sticky = false;
        state.Phase = "idle";
        StateStore.SaveSession(sid, state);
        StateStore.LogEvent("ctl_off", sid);
        Console.WriteLine($"Session '{sid}' disabled; main-session read-only lock released.");
        return 0;
    }

    private static int CmdStatus(string[] args)
    {
        string? session = null;
        var asJson = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--session" && i + 1 < args.Length)
            {
                session = args[++i];
            }
            else if (args[i] == "--json")
            {
                asJson = true;
            }
            else
            {
                Console.Error.WriteLine($"Unknown option for status: {args[i]}");
                return 1;
            }
        }

        var sid = ResolveSessionId(session);
        var state = StateStore.LoadSession(sid);
        if (asJson)
        {
            Console.WriteLine(JsonSerializer.Serialize(state, StateStore.JsonOptions));
            return 0;
        }

        Console.WriteLine($"Session:        {state.SessionId}");
        Console.WriteLine($"Active (lock):  {state.Active} (sticky={state.Sticky})");
        Console.WriteLine($"Phase:          {state.Phase}");
        Console.WriteLine($"Task:           {(string.IsNullOrEmpty(state.Task) ? "(none)" : state.Task)}");
        Console.WriteLine($"Verify cmd:     {(string.IsNullOrEmpty(state.VerifyCmd) ? "(none)" : state.VerifyCmd)}");
        Console.WriteLine($"Max failures:   {state.MaxFailures}");
        Console.WriteLine($"Replans:        {state.ReplanCount}/{state.MaxReplans}");
        Console.WriteLine($"State dir:      {StateStore.GetStateDir()}");
        if (state.Executors.Count == 0)
        {
            Console.WriteLine("Executors:      (none)");
        }
        else
        {
            Console.WriteLine("Executors:");
            foreach (var (eid, info) in state.Executors)
            {
                Console.WriteLine(
                    $"  - {eid}: failures={info.ConsecutiveFailures} (total={info.TotalFailures}), " +
                    $"tripped={info.Tripped}, edits_since_verify={info.EditsSinceVerify}, " +
                    $"last_verify_passed={info.LastVerifyPassed}");
            }
        }
        return 0;
    }

    private static int CmdProfiles()
    {
        var cfg = StateStore.LoadConfig();
        var profiles = RunnerCommand.GetEffectiveProfiles(cfg);
        Console.WriteLine("Escalation profiles (use with `claude-orch run --profile <name>`):");
        Console.WriteLine();
        foreach (var (name, p) in profiles.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var isCustom = cfg.Profiles.ContainsKey(name);
            var ladder = p.Workers.Count > 0
                ? string.Join(" -> ", p.Workers.Select(w => $"{w.Name}({w.Provider}:{w.Model})"))
                : "(default executor)";
            Console.WriteLine($"  {name}{(isCustom ? " [custom]" : string.Empty)}");
            if (!string.IsNullOrWhiteSpace(p.Description))
            {
                Console.WriteLine($"    {p.Description}");
            }
            Console.WriteLine($"    strategy={p.Strategy}, review={p.ReviewMode}, workers={ladder} -> replan({p.PlannerModel ?? cfg.PlannerModel})");
        }
        return 0;
    }

    private static int CmdDoctor(string[] args)
    {
        string? claudeDirArg = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--claude-dir" && i + 1 < args.Length)
            {
                claudeDirArg = args[++i];
            }
            else
            {
                Console.Error.WriteLine($"Unknown option for doctor: {args[i]}");
                return 1;
            }
        }

        var installRoot = StateStore.GetInstallRoot();
        string claudeDir;
        if (!string.IsNullOrWhiteSpace(claudeDirArg))
        {
            claudeDir = Path.GetFullPath(StateStore.ExpandHome(claudeDirArg));
        }
        else if (string.Equals(new DirectoryInfo(installRoot).Name, "orchestrator", StringComparison.OrdinalIgnoreCase))
        {
            claudeDir = Directory.GetParent(installRoot)?.FullName ?? StateStore.GetDefaultClaudeDir();
        }
        else
        {
            claudeDir = StateStore.GetDefaultClaudeDir();
        }

        var errors = new List<string>();
        var warnings = new List<string>();

        Console.WriteLine($"Install root:   {installRoot}");
        Console.WriteLine($"Claude dir:     {claudeDir}");
        Console.WriteLine($"Runtime:        .NET {Environment.Version} ({StateStore.GetExecutablePath()})");

        var (provider, providerNotes) = DetectProvider();
        Console.WriteLine($"Provider:       {provider}");
        warnings.AddRange(providerNotes);

        foreach (var envVar in new[]
                 {
                     "ANTHROPIC_DEFAULT_OPUS_MODEL",
                     "ANTHROPIC_DEFAULT_SONNET_MODEL",
                     "CLAUDE_CODE_DISABLE_EXPERIMENTAL_BETAS",
                 })
        {
            var val = Environment.GetEnvironmentVariable(envVar);
            Console.WriteLine($"  {envVar}: {(val is null ? "(unset)" : val)}");
        }

        warnings.AddRange(CheckManagedSettingsLockdown(claudeDir));

        // Validate rendered agents
        var agentsDir = Path.Combine(claudeDir, "agents");
        if (Directory.Exists(agentsDir))
        {
            foreach (var name in RequiredAgents)
            {
                var agentFile = Path.Combine(agentsDir, $"{name}.md");
                if (!File.Exists(agentFile))
                {
                    errors.Add($"Missing agent file: {agentFile}");
                    continue;
                }
                var fm = ParseFrontmatter(agentFile);
                if (fm is null)
                {
                    errors.Add($"Invalid YAML frontmatter in {agentFile}");
                }
                else if (!fm.TryGetValue("name", out var fmName) || fmName != name ||
                         !fm.TryGetValue("description", out var fmDesc) || string.IsNullOrWhiteSpace(fmDesc))
                {
                    errors.Add($"Agent {agentFile} missing matching 'name' or 'description' frontmatter.");
                }
                else
                {
                    var model = fm.TryGetValue("model", out var m) ? m : "inherit";
                    Console.WriteLine($"Agent OK:       {name} (model={model})");
                }
            }
        }
        else
        {
            warnings.Add($"Agents directory not found at {agentsDir} (run install first).");
        }

        // Validate settings.json hook wiring
        var settingsPath = Path.Combine(claudeDir, "settings.json");
        if (File.Exists(settingsPath))
        {
            JsonObject? settings = null;
            try
            {
                settings = JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject;
            }
            catch (JsonException ex)
            {
                errors.Add($"Invalid JSON in {settingsPath}: {ex.Message}");
            }

            var hooksObj = settings?["hooks"] as JsonObject;
            var missingEvents = new List<string>();
            foreach (var ev in RequiredHookEvents)
            {
                var wired = false;
                if (hooksObj?[ev] is JsonArray groups)
                {
                    foreach (var grp in groups)
                    {
                        if (grp is JsonObject grpObj && grpObj["hooks"] is JsonArray handlers)
                        {
                            foreach (var h in handlers)
                            {
                                var cmd = (h as JsonObject)?["command"]?.GetValue<string>() ?? string.Empty;
                                if (Regex.IsMatch(cmd, @"claude-orch(?:\.exe)?[""']?\s+hook(?:\s|$|[""'])", RegexOptions.IgnoreCase))
                                {
                                    wired = true;
                                }
                            }
                        }
                    }
                }
                if (!wired)
                {
                    missingEvents.Add(ev);
                }
            }

            if (missingEvents.Count > 0)
            {
                errors.Add($"Missing claude-orch hook wiring in {settingsPath} for: {string.Join(", ", missingEvents)}");
            }
            else
            {
                Console.WriteLine($"Hooks OK:       all {RequiredHookEvents.Length} events wired in {settingsPath}");
            }
        }
        else
        {
            warnings.Add($"Settings file not found at {settingsPath} (run install first).");
        }

        // Live smoke test of HookCommand via subprocess
        var smokePayload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["hook_event_name"] = "PreToolUse",
            ["session_id"] = "doctor-smoke-test",
            ["agent_type"] = "orch-planner",
            ["tool_name"] = "Write",
            ["tool_input"] = new Dictionary<string, object?> { ["file_path"] = "foo.cs", ["content"] = "x" },
        });

        var exePath = StateStore.GetExecutablePath();
        var smokeRoot = Path.Combine(Path.GetTempPath(), $"claude-orch-doctor-{Guid.NewGuid():N}");
        var smokeEnv = new Dictionary<string, string?>
        {
            ["CLAUDE_ORCH_STATE_DIR"] = Path.Combine(smokeRoot, "state"),
        };
        ProcessResult? smokeRes = null;
        try
        {
            smokeRes = File.Exists(exePath)
                ? ProcessRunner.RunProcess(exePath, new[] { "hook" }, Environment.CurrentDirectory, smokePayload, 10, smokeEnv)
                : null;
        }
        finally
        {
            try
            {
                if (Directory.Exists(smokeRoot))
                {
                    Directory.Delete(smokeRoot, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup errors.
            }
        }

        if (smokeRes is not null)
        {
            if (smokeRes.ExitCode != 0)
            {
                errors.Add($"hook smoke test exited {smokeRes.ExitCode}: {smokeRes.StdErr.Trim()}");
            }
            else
            {
                try
                {
                    var node = JsonNode.Parse(smokeRes.StdOut.Trim()) as JsonObject;
                    var decision = node?["hookSpecificOutput"]?["permissionDecision"]?.GetValue<string>();
                    if (decision == "deny")
                    {
                        Console.WriteLine("Hook test OK:   orch-planner Write correctly denied");
                    }
                    else
                    {
                        errors.Add($"hook smoke test unexpected output: {smokeRes.StdOut.Trim()}");
                    }
                }
                catch (JsonException)
                {
                    errors.Add($"hook smoke test invalid JSON output: {smokeRes.StdOut.Trim()}");
                }
            }
        }
        else
        {
            // Fallback in-process verification if running via `dotnet run` / test host.
            var parsed = JsonNode.Parse(smokePayload) as JsonObject;
            var res = parsed is not null ? HookCommand.Dispatch(parsed) : null;
            var decision = res?["hookSpecificOutput"]?["permissionDecision"]?.GetValue<string>();
            if (decision == "deny")
            {
                Console.WriteLine("Hook test OK:   orch-planner Write correctly denied (in-process)");
            }
            else
            {
                errors.Add("hook smoke test failed to deny orch-planner Write.");
            }
        }

        foreach (var w in warnings)
        {
            Console.WriteLine($"WARN: {w}");
        }
        foreach (var e in errors)
        {
            Console.WriteLine($"ERROR: {e}");
        }

        if (errors.Count > 0)
        {
            return 1;
        }
        Console.WriteLine("Doctor check passed.");
        return 0;
    }

    private static (string Provider, List<string> Notes) DetectProvider()
    {
        var notes = new List<string>();
        var bedrock = Environment.GetEnvironmentVariable("CLAUDE_CODE_USE_BEDROCK");
        if (string.Equals(bedrock, "1", StringComparison.Ordinal) ||
            string.Equals(bedrock, "true", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_DEFAULT_OPUS_MODEL")))
            {
                notes.Add("ANTHROPIC_DEFAULT_OPUS_MODEL is unset; consider pinning your Bedrock Opus inference profile ID.");
            }
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_DEFAULT_SONNET_MODEL")))
            {
                notes.Add("ANTHROPIC_DEFAULT_SONNET_MODEL is unset; consider pinning your Bedrock Sonnet inference profile ID.");
            }
            return ("Amazon Bedrock", notes);
        }

        var baseUrl = Environment.GetEnvironmentVariable("ANTHROPIC_BASE_URL");
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLAUDE_CODE_DISABLE_EXPERIMENTAL_BETAS")))
            {
                notes.Add("If your LiteLLM proxy rejects beta headers/fields, set CLAUDE_CODE_DISABLE_EXPERIMENTAL_BETAS=1.");
            }
            return ($"LiteLLM / Custom Gateway ({baseUrl})", notes);
        }

        return ("Claude Subscription / Anthropic API", notes);
    }

    private static Dictionary<string, string>? ParseFrontmatter(string path)
    {
        var text = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!text.StartsWith("---\n", StringComparison.Ordinal))
        {
            return null;
        }
        var end = text.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        if (end < 0)
        {
            return null;
        }
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text[4..end].Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }
            map[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return map;
    }

    private static List<string> CheckManagedSettingsLockdown(string claudeDir)
    {
        var warnings = new List<string>();
        var candidates = new List<string>
        {
            Path.Combine(claudeDir, "settings.json"),
        };

        if (OperatingSystem.IsWindows())
        {
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrEmpty(programData))
            {
                candidates.Add(Path.Combine(programData, "ClaudeCode", "managed-settings.json"));
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            candidates.Add("/Library/Application Support/ClaudeCode/managed-settings.json");
        }
        else
        {
            candidates.Add("/etc/claude-code/managed-settings.json");
        }

        foreach (var path in candidates)
        {
            if (!File.Exists(path))
            {
                continue;
            }
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                if (node?["allowManagedHooksOnly"] is JsonValue v && v.TryGetValue<bool>(out var b) && b)
                {
                    warnings.Add(
                        $"allowManagedHooksOnly is true in {path}; user/project hooks will be blocked — use `claude-orch run` instead.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Ignore unreadable managed settings.
            }
        }

        return warnings;
    }
}
