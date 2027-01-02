using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeOrch.Core;
using ClaudeOrch.Models;

namespace ClaudeOrch.Commands;

public static class InstallCommand
{
    private static readonly Regex HookSignatureRegex = new(
        @"claude-orch(?:\.exe)?[""']?\s+hook(?:\s|$|[""'])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly (string EventName, string Matcher)[] HookSpecs =
    {
        ("UserPromptSubmit", string.Empty),
        ("SubagentStart", string.Empty),
        ("PreToolUse", "Edit|Write|NotebookEdit|Bash|PowerShell"),
        ("PostToolUse", "Edit|Write|NotebookEdit|Bash|PowerShell"),
        ("PostToolUseFailure", "Bash|PowerShell"),
        ("SubagentStop", "orch-executor"),
        ("SessionEnd", string.Empty),
    };

    private static readonly (string ResourceSuffix, string RelativeDest)[] AgentTemplates =
    {
        ("Templates.agents.orch-planner.md", Path.Combine("agents", "orch-planner.md")),
        ("Templates.agents.orch-executor.md", Path.Combine("agents", "orch-executor.md")),
        ("Templates.agents.orch-reviewer.md", Path.Combine("agents", "orch-reviewer.md")),
    };

    private static readonly (string ResourceSuffix, string RelativeDest)[] SkillTemplates =
    {
        ("Templates.skills.orch.SKILL.md", Path.Combine("skills", "orch", "SKILL.md")),
        ("Templates.skills.orch-off.SKILL.md", Path.Combine("skills", "orch-off", "SKILL.md")),
    };

    public static int ExecuteInstall(string[] args)
    {
        var scope = "user";
        string? targetDir = null;
        var preset = "claude-sub";
        string? plannerModel = null;
        string? executorModel = null;
        string? reviewerModel = null;
        string? effort = null;
        string? planEffortOverride = null;
        string? reviewEffortOverride = null;
        var noEffort = false;
        var effortExplicitlySet = false;
        var maxFailures = 2;
        var enforceMainReadonly = true;
        string? binPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h" or "--help":
                    PrintInstallUsage();
                    return 0;
                case "--scope" when i + 1 < args.Length:
                    scope = args[++i].ToLowerInvariant();
                    break;
                case "--target-dir" when i + 1 < args.Length:
                    targetDir = args[++i];
                    break;
                case "--preset" when i + 1 < args.Length:
                    preset = args[++i].ToLowerInvariant();
                    break;
                case "--planner-model" when i + 1 < args.Length:
                    plannerModel = args[++i];
                    break;
                case "--executor-model" when i + 1 < args.Length:
                    executorModel = args[++i];
                    break;
                case "--reviewer-model" when i + 1 < args.Length:
                    reviewerModel = args[++i];
                    break;
                case "--effort" when i + 1 < args.Length:
                    effort = args[++i];
                    effortExplicitlySet = true;
                    break;
                case "--plan-effort" when i + 1 < args.Length:
                    planEffortOverride = args[++i];
                    break;
                case "--review-effort" when i + 1 < args.Length:
                    reviewEffortOverride = args[++i];
                    break;
                case "--no-effort":
                    noEffort = true;
                    break;
                case "--max-failures" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out maxFailures) || maxFailures < 1)
                    {
                        Console.Error.WriteLine("--max-failures must be an integer >= 1.");
                        return 1;
                    }
                    break;
                case "--no-main-lock":
                    enforceMainReadonly = false;
                    break;
                case "--bin-path" when i + 1 < args.Length:
                    binPath = args[++i];
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option for install: {args[i]}");
                    PrintInstallUsage();
                    return 1;
            }
        }

        if (preset is not ("claude-sub" or "bedrock" or "litellm"))
        {
            Console.Error.WriteLine($"Invalid --preset '{preset}'. Use: claude-sub, bedrock, or litellm.");
            return 1;
        }

        var claudeDir = ResolveTargetClaudeDir(scope, targetDir);
        var resolvedBin = !string.IsNullOrWhiteSpace(binPath)
            ? Path.GetFullPath(StateStore.ExpandHome(binPath))
            : StateStore.GetExecutablePath();

        var effectiveEffort = noEffort
            ? null
            : (effortExplicitlySet ? effort : (preset == "litellm" ? null : "high"));
        var effectivePlanEffort = noEffort
            ? null
            : (planEffortOverride ?? (effortExplicitlySet ? effort : (preset == "litellm" ? null : "medium")));
        var effectiveReviewEffort = noEffort
            ? null
            : (reviewEffortOverride ?? (effortExplicitlySet ? effort : (preset == "litellm" ? null : "medium")));

        var orchDir = Path.Combine(claudeDir, "orchestrator");
        var configPath = Path.Combine(orchDir, "config.json");
        var existingCfg = File.Exists(configPath) ? StateStore.LoadConfig(configPath) : null;

        var cfg = new OrchestratorConfig
        {
            Preset = preset,
            PlannerModel = plannerModel ?? "opus",
            ExecutorModel = executorModel ?? "sonnet",
            ReviewerModel = reviewerModel ?? "opus",
            Effort = effectiveEffort,
            PlanEffort = effectivePlanEffort,
            ReplanEffort = effectiveEffort,
            ReviewEffort = effectiveReviewEffort,
            MaxFailures = maxFailures,
            EnforceMainReadonly = enforceMainReadonly,
            DefaultProfile = existingCfg?.DefaultProfile ?? string.Empty,
            Profiles = existingCfg?.Profiles ?? new Dictionary<string, EscalationProfile>(StringComparer.OrdinalIgnoreCase),
        };

        Directory.CreateDirectory(orchDir);
        StateStore.SaveConfig(configPath, cfg);

        var quotedBin = QuoteCommandPath(resolvedBin);
        var effortLine = string.IsNullOrWhiteSpace(cfg.Effort) ? string.Empty : $"effort: {cfg.Effort}";
        var planEffortLine = string.IsNullOrWhiteSpace(cfg.PlanEffort) ? string.Empty : $"effort: {cfg.PlanEffort}";
        var reviewEffortLine = string.IsNullOrWhiteSpace(cfg.ReviewEffort) ? string.Empty : $"effort: {cfg.ReviewEffort}";

        foreach (var (suffix, dest) in AgentTemplates)
        {
            var content = LoadEmbeddedTemplate(suffix)
                .Replace("{{PLANNER_MODEL}}", cfg.PlannerModel, StringComparison.Ordinal)
                .Replace("{{EXECUTOR_MODEL}}", cfg.ExecutorModel, StringComparison.Ordinal)
                .Replace("{{REVIEWER_MODEL}}", cfg.ReviewerModel, StringComparison.Ordinal)
                .Replace("{{EXECUTOR_MAX_TURNS}}", cfg.ExecutorMaxTurns.ToString(), StringComparison.Ordinal);

            content = ReplaceLineToken(content, "{{PLAN_EFFORT_LINE}}", planEffortLine);
            content = ReplaceLineToken(content, "{{REVIEW_EFFORT_LINE}}", reviewEffortLine);
            content = ReplaceLineToken(content, "{{EFFORT_LINE}}", effortLine);

            var destPath = Path.Combine(claudeDir, dest);
            StateStore.AtomicWriteText(destPath, content);
        }

        foreach (var (suffix, dest) in SkillTemplates)
        {
            var content = LoadEmbeddedTemplate(suffix)
                .Replace("{{ORCH_BIN}}", quotedBin, StringComparison.Ordinal);

            var destPath = Path.Combine(claudeDir, dest);
            StateStore.AtomicWriteText(destPath, content);
        }

        var settingsPath = Path.Combine(claudeDir, "settings.json");
        MergeSettingsHooks(settingsPath, $"{quotedBin} hook");

        Console.WriteLine($"Installed claude-orchestrator into {claudeDir}");
        Console.WriteLine($"  Preset:         {cfg.Preset}");
        Console.WriteLine($"  Executable:     {resolvedBin}");
        Console.WriteLine($"  Models:         planner={cfg.PlannerModel}, executor={cfg.ExecutorModel}, reviewer={cfg.ReviewerModel}");
        Console.WriteLine($"  Effort:         plan={cfg.PlanEffort ?? "(omitted)"}, review={cfg.ReviewEffort ?? "(omitted)"}, replan={cfg.ReplanEffort ?? "(omitted)"}");
        Console.WriteLine($"  Max failures:   {cfg.MaxFailures}");
        Console.WriteLine($"  Main lock:      {cfg.EnforceMainReadonly}");
        Console.WriteLine("Restart Claude Code (CLI / Desktop Code tab) if already open, then try /orch <task>.");
        return 0;
    }

    public static int ExecuteUninstall(string[] args)
    {
        var scope = "user";
        string? targetDir = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h" or "--help":
                    Console.WriteLine("Usage: claude-orch uninstall [--scope user|project] [--target-dir PATH]");
                    return 0;
                case "--scope" when i + 1 < args.Length:
                    scope = args[++i].ToLowerInvariant();
                    break;
                case "--target-dir" when i + 1 < args.Length:
                    targetDir = args[++i];
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option for uninstall: {args[i]}");
                    return 1;
            }
        }

        var claudeDir = ResolveTargetClaudeDir(scope, targetDir);

        foreach (var (_, dest) in AgentTemplates)
        {
            DeleteFileIfExists(Path.Combine(claudeDir, dest));
        }

        foreach (var skillDir in new[]
                 {
                     Path.Combine(claudeDir, "skills", "orch"),
                     Path.Combine(claudeDir, "skills", "orch-off"),
                 })
        {
            if (Directory.Exists(skillDir))
            {
                Directory.Delete(skillDir, recursive: true);
            }
        }

        var settingsPath = Path.Combine(claudeDir, "settings.json");
        if (File.Exists(settingsPath))
        {
            RemoveSettingsHooks(settingsPath);
        }

        var orchDir = Path.Combine(claudeDir, "orchestrator");
        if (Directory.Exists(orchDir))
        {
            try
            {
                var worktrees = Path.Combine(orchDir, "worktrees");
                if (Directory.Exists(worktrees) && Directory.EnumerateFileSystemEntries(worktrees).Any())
                {
                    // Kept worktrees may hold unmerged work.
                    foreach (var entry in Directory.EnumerateFileSystemEntries(orchDir).ToList())
                    {
                        if (string.Equals(Path.GetFileName(entry), "worktrees", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (Directory.Exists(entry))
                        {
                            Directory.Delete(entry, recursive: true);
                        }
                        else
                        {
                            File.Delete(entry);
                        }
                    }
                    Console.WriteLine($"Note: kept existing worktrees in {worktrees}. Remove them manually once merged.");
                }
                else
                {
                    Directory.Delete(orchDir, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"Note: could not fully delete {orchDir} while binary is running ({ex.Message}). Remove it manually if desired.");
            }
        }

        Console.WriteLine($"Uninstalled claude-orchestrator from {claudeDir}");
        return 0;
    }

    private static string ResolveTargetClaudeDir(string scope, string? targetDir)
    {
        if (!string.IsNullOrWhiteSpace(targetDir))
        {
            return Path.GetFullPath(StateStore.ExpandHome(targetDir));
        }
        return scope == "project"
            ? Path.Combine(Environment.CurrentDirectory, ".claude")
            : StateStore.GetDefaultClaudeDir();
    }

    private static string ReplaceLineToken(string content, string token, string replacement)
        => content
            .Replace(token + "\r\n", string.IsNullOrEmpty(replacement) ? string.Empty : replacement + "\n", StringComparison.Ordinal)
            .Replace(token + "\n", string.IsNullOrEmpty(replacement) ? string.Empty : replacement + "\n", StringComparison.Ordinal)
            .Replace(token, replacement, StringComparison.Ordinal);

    private static string QuoteCommandPath(string path)
    {
        var normalized = OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;
        return normalized.Contains(' ') ? $"\"{normalized}\"" : normalized;
    }

    private static string LoadEmbeddedTemplate(string suffix)
    {
        var asm = Assembly.GetExecutingAssembly();
        var normalizedSuffix = suffix.Replace('_', '-');
        var match = asm.GetManifestResourceNames()
            .FirstOrDefault(n =>
                n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                n.Replace('_', '-').EndsWith(normalizedSuffix, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            throw new InvalidOperationException($"Embedded template resource not found: {suffix}");
        }
        using var stream = asm.GetManifestResourceStream(match)
            ?? throw new InvalidOperationException($"Could not open resource stream: {match}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void MergeSettingsHooks(string settingsPath, string hookCommand)
    {
        JsonObject root;
        if (File.Exists(settingsPath))
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            File.Copy(settingsPath, $"{settingsPath}.bak.{stamp}", overwrite: true);
            root = (JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject) ?? new JsonObject();
        }
        else
        {
            root = new JsonObject();
        }

        var hooksObj = root["hooks"] as JsonObject;
        if (hooksObj is null)
        {
            hooksObj = new JsonObject();
            root["hooks"] = hooksObj;
        }

        foreach (var (eventName, matcher) in HookSpecs)
        {
            var groups = hooksObj[eventName] as JsonArray ?? new JsonArray();
            var filtered = FilterOutOrchestratorGroups(groups);

            var newGroup = new JsonObject
            {
                ["matcher"] = matcher,
                ["hooks"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "command",
                        ["command"] = hookCommand,
                    },
                },
            };
            filtered.Add(newGroup);
            hooksObj[eventName] = filtered;
        }

        var json = root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + Environment.NewLine;
        StateStore.AtomicWriteText(settingsPath, json);
    }

    private static void RemoveSettingsHooks(string settingsPath)
    {
        var root = JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject;
        if (root?["hooks"] is not JsonObject hooksObj)
        {
            return;
        }

        var emptyKeys = new List<string>();
        foreach (var kvp in hooksObj.ToList())
        {
            if (kvp.Value is not JsonArray groups)
            {
                continue;
            }
            var filtered = FilterOutOrchestratorGroups(groups);
            if (filtered.Count == 0)
            {
                emptyKeys.Add(kvp.Key);
            }
            else
            {
                hooksObj[kvp.Key] = filtered;
            }
        }

        foreach (var key in emptyKeys)
        {
            hooksObj.Remove(key);
        }

        if (hooksObj.Count == 0)
        {
            root.Remove("hooks");
        }

        var json = root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + Environment.NewLine;
        StateStore.AtomicWriteText(settingsPath, json);
    }

    private static JsonArray FilterOutOrchestratorGroups(JsonArray groups)
    {
        var result = new JsonArray();
        foreach (var grp in groups)
        {
            if (grp is not JsonObject grpObj || grpObj["hooks"] is not JsonArray handlers)
            {
                if (grp is not null)
                {
                    result.Add(grp.DeepClone());
                }
                continue;
            }

            var keptHandlers = new JsonArray();
            foreach (var h in handlers)
            {
                var cmd = (h as JsonObject)?["command"]?.GetValue<string>() ?? string.Empty;
                if (HookSignatureRegex.IsMatch(cmd))
                {
                    continue;
                }
                if (h is not null)
                {
                    keptHandlers.Add(h.DeepClone());
                }
            }

            if (keptHandlers.Count > 0)
            {
                var cloned = (JsonObject)grpObj.DeepClone();
                cloned["hooks"] = keptHandlers;
                result.Add(cloned);
            }
        }
        return result;
    }

    private static void DeleteFileIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void PrintInstallUsage()
    {
        Console.WriteLine("""
            Usage: claude-orch install [options]

            Options:
              --scope user|project     Install into ~/.claude or ./.claude (default: user)
              --target-dir PATH        Explicit target .claude directory
              --preset NAME            claude-sub | bedrock | litellm (default: claude-sub)
              --planner-model MODEL    Planner model alias/ID (default: opus)
              --executor-model MODEL   Executor model alias/ID (default: sonnet)
              --reviewer-model MODEL   Reviewer model alias/ID (default: opus)
              --effort LEVEL           Override effort for both planner and reviewer
              --plan-effort LEVEL      Planner effort frontmatter (default: medium; omitted on litellm)
              --review-effort LEVEL    Reviewer effort frontmatter (default: low; omitted on litellm)
              --no-effort              Omit effort from agent frontmatter
              --max-failures N         Consecutive failures before circuit breaker (default: 2)
              --no-main-lock           Do not lock the main thread read-only during /orch
              --bin-path PATH          Explicit executable path to embed in hooks and skills
            """);
    }
}
