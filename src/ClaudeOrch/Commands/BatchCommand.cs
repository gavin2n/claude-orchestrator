using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClaudeOrch.Core;

namespace ClaudeOrch.Commands;

public sealed class BatchManifest
{
    [JsonPropertyName("profile")]
    public string? Profile { get; set; }

    [JsonPropertyName("verify_cmd")]
    public string? VerifyCmd { get; set; }

    [JsonPropertyName("fast_verify_cmd")]
    public string? FastVerifyCmd { get; set; }

    [JsonPropertyName("base_ref")]
    public string? BaseRef { get; set; }

    [JsonPropertyName("batches")]
    public List<BatchEntry> Batches { get; set; } = new();
}

public sealed class BatchEntry
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("task")]
    public string? Task { get; set; }

    [JsonPropertyName("task_file")]
    public string? TaskFile { get; set; }

    [JsonPropertyName("verify_cmd")]
    public string? VerifyCmd { get; set; }

    [JsonPropertyName("fast_verify_cmd")]
    public string? FastVerifyCmd { get; set; }

    [JsonPropertyName("profile")]
    public string? Profile { get; set; }

    [JsonPropertyName("commit_message")]
    public string? CommitMessage { get; set; }
}

public static class BatchCommand
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed class BatchOptions
    {
        public string Manifest { get; set; } = string.Empty;
        public string Cwd { get; set; } = Environment.CurrentDirectory;
        public string? Profile { get; set; }
        public string? VerifyCmd { get; set; }
        public string? FastVerifyCmd { get; set; }
        public bool InPlace { get; set; }
        public bool Worktree { get; set; }
        public string? WorktreeBranch { get; set; }
        public string? BaseRef { get; set; }
        public bool NoFetch { get; set; }
        public bool ContinueOnError { get; set; }
        public string? ClaudeBin { get; set; }
        public bool Verbose { get; set; }
    }

    private sealed class BatchRow
    {
        public string Name { get; init; } = string.Empty;
        public string Status { get; set; } = "NOT_RUN";
        public int Replans { get; set; }
        public string Verdict { get; set; } = "-";
        public string CommitSha { get; set; } = string.Empty;
        public double CostUsd { get; set; }
        public double DurationSec { get; set; }
    }

    public static int Execute(string[] args)
    {
        var opts = ParseArgs(args, out var showHelp, out var error);
        if (showHelp)
        {
            PrintUsage();
            return 0;
        }
        if (opts is null)
        {
            Console.Error.WriteLine(error);
            PrintUsage();
            return 1;
        }

        BatchManifest manifest;
        try
        {
            manifest = ParseManifest(opts.Manifest);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        var cfg = StateStore.LoadConfig();
        var profiles = RunnerCommand.GetEffectiveProfiles(cfg);
        foreach (var entry in manifest.Batches)
        {
            var profile = FirstNonBlank(entry.Profile, opts.Profile, manifest.Profile, cfg.DefaultProfile);
            if (profile is not null && !profiles.ContainsKey(profile.Trim()))
            {
                Console.Error.WriteLine($"Unknown profile '{profile}'. Available: {string.Join(", ", profiles.Keys.OrderBy(k => k))}");
                return 1;
            }
        }

        var requestedCwd = Path.GetFullPath(StateStore.ExpandHome(opts.Cwd));
        if (!Directory.Exists(requestedCwd))
        {
            Console.Error.WriteLine($"Error: working directory not found: {requestedCwd}");
            return 1;
        }

        WorktreeInfo? worktree;
        string? gitRoot;
        try
        {
            worktree = WorktreeManager.Prepare(
                requestedCwd,
                new WorktreeOptions(
                    opts.InPlace,
                    opts.Worktree,
                    opts.WorktreeBranch,
                    FirstNonBlank(opts.BaseRef, manifest.BaseRef),
                    opts.NoFetch,
                    Path.GetFileNameWithoutExtension(opts.Manifest)),
                Console.WriteLine);

            gitRoot = worktree?.Path ?? WorktreeManager.GetRepoRoot(requestedCwd);
            if (worktree is null)
            {
                if (gitRoot is null)
                {
                    Console.WriteLine("[ORCH] Warning: not a git repository; checkpoints and rollback are unavailable.");
                }
                else if (WorktreeManager.GetHeadSha(gitRoot).Length == 0 || WorktreeManager.HasChanges(gitRoot))
                {
                    Console.Error.WriteLine(
                        "Error: in-place batch needs a clean working tree with at least one commit (checkpoints and rollback would " +
                        "otherwise touch your edits). Commit or stash first, or use --worktree.");
                    return 1;
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        var effectiveCwd = worktree?.EffectiveCwd ?? requestedCwd;
        var rows = manifest.Batches.Select(b => new BatchRow { Name = b.Name! }).ToList();
        var allSucceeded = true;

        for (var i = 0; i < manifest.Batches.Count; i++)
        {
            var entry = manifest.Batches[i];
            var row = rows[i];
            Console.WriteLine($"[ORCH] === Batch {i + 1}/{manifest.Batches.Count}: {row.Name} ===");

            var startSha = gitRoot is null ? string.Empty : WorktreeManager.GetHeadSha(gitRoot);
            var result = RunBatch(entry, manifest, opts, effectiveCwd);
            row.Status = result.Status;
            row.Replans = result.Replans;
            row.Verdict = result.ReviewVerdict;
            row.CostUsd = result.TotalCostUsd;
            row.DurationSec = result.DurationSec;

            if (result.ExitCode == 0 && result.Status == "ANSWERED")
            {
                // Discard verification artifacts so they do not leak into the next checkpoint.
                if (gitRoot is not null && !WorktreeManager.ResetAndClean(gitRoot))
                {
                    row.Status = "ROLLBACK_ERROR";
                    allSucceeded = false;
                    break;
                }
                continue;
            }

            if (result.ExitCode == 0)
            {
                if (gitRoot is null)
                {
                    continue;
                }
                try
                {
                    var sha = WorktreeManager.CommitAll(gitRoot, FirstNonBlank(entry.CommitMessage, entry.Name)!);
                    if (sha.Length == 0)
                    {
                        var head = WorktreeManager.GetHeadSha(gitRoot);
                        sha = head == startSha ? string.Empty : head;
                    }
                    row.CommitSha = sha;
                }
                catch (InvalidOperationException ex)
                {
                    Console.Error.WriteLine($"[ORCH] Checkpoint commit failed (edits kept): {ex.Message}");
                    row.Status = "COMMIT_ERROR";
                    allSucceeded = false;
                    break;
                }
                continue;
            }

            allSucceeded = false;
            if (gitRoot is null || startSha.Length == 0 || !WorktreeManager.ResetAndClean(gitRoot, startSha))
            {
                Console.Error.WriteLine("[ORCH] Rollback unavailable or failed; stopping.");
                break;
            }
            Console.WriteLine($"[ORCH] Batch '{row.Name}' failed; rolled back its uncommitted changes.");
            if (!opts.ContinueOnError)
            {
                break;
            }
        }

        PrintTable(rows);

        if (worktree is null)
        {
            Console.WriteLine($"Worktree: (in-place) {effectiveCwd}");
        }
        else
        {
            var head = WorktreeManager.GetHeadSha(worktree.Path);
            if (allSucceeded && head == worktree.BaseSha && IsClean(worktree.Path))
            {
                if (WorktreeManager.RemoveWorktree(worktree))
                {
                    Console.WriteLine("Worktree: removed (no changes)");
                }
                else
                {
                    Console.WriteLine($"[ORCH] Warning: could not remove worktree {worktree.Path}");
                }
            }
            else
            {
                WorktreeManager.PrintKept(worktree, head, allSucceeded);
            }
        }

        return allSucceeded ? 0 : 1;
    }

    public static BatchManifest ParseManifest(string path)
    {
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"Manifest not found: {path}");
        }

        var extension = Path.GetExtension(path).ToLowerInvariant();
        BatchManifest manifest;
        if (extension == ".json")
        {
            try
            {
                manifest = JsonSerializer.Deserialize<BatchManifest>(File.ReadAllText(path), ManifestJsonOptions)
                    ?? new BatchManifest();
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"Malformed JSON manifest: {ex.Message}");
            }
        }
        else if (extension == ".md")
        {
            manifest = ParseMarkdown(File.ReadAllText(path));
        }
        else
        {
            throw new InvalidOperationException($"Unsupported manifest type '{extension}'. Use .json or .md.");
        }

        manifest.Batches = manifest.Batches?.Where(b => b is not null).ToList() ?? new List<BatchEntry>();
        if (manifest.Batches.Count == 0)
        {
            throw new InvalidOperationException("Manifest contains no batches.");
        }

        var manifestDir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        for (var i = 0; i < manifest.Batches.Count; i++)
        {
            var entry = manifest.Batches[i];
            entry.Name = string.IsNullOrWhiteSpace(entry.Name) ? $"Batch {i + 1}" : entry.Name.Trim();
            if (string.IsNullOrWhiteSpace(entry.Task) && !string.IsNullOrWhiteSpace(entry.TaskFile))
            {
                var taskPath = Path.Combine(manifestDir, StateStore.ExpandHome(entry.TaskFile));
                if (!File.Exists(taskPath))
                {
                    throw new InvalidOperationException($"Task file not found for '{entry.Name}': {taskPath}");
                }
                entry.Task = File.ReadAllText(taskPath);
            }

            entry.Task = entry.Task?.Trim();
            if (string.IsNullOrEmpty(entry.Task))
            {
                throw new InvalidOperationException($"Batch '{entry.Name}' has an empty task.");
            }
        }

        return manifest;
    }

    private static BatchManifest ParseMarkdown(string text)
    {
        var manifest = new BatchManifest();
        BatchEntry? current = null;
        var body = new StringBuilder();
        var fenceChar = '\0';
        var fenceLength = 0;

        void Flush()
        {
            if (current is not null)
            {
                current.Task = body.ToString();
                manifest.Batches.Add(current);
            }
            body.Clear();
        }

        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.TrimStart();
            var marker = trimmed.Length > 0 && trimmed[0] is '`' or '~' ? trimmed[0] : '\0';
            var run = marker == '\0' ? 0 : trimmed.Length - trimmed.TrimStart(marker).Length;

            if (fenceChar == '\0')
            {
                if (run >= 3)
                {
                    fenceChar = marker;
                    fenceLength = run;
                }
                else if (line.StartsWith("## ", StringComparison.Ordinal))
                {
                    Flush();
                    current = new BatchEntry { Name = line[3..].Trim() };
                    continue;
                }
            }
            else if (marker == fenceChar && run >= fenceLength && trimmed[run..].Trim().Length == 0)
            {
                fenceChar = '\0';
            }

            body.Append(line).Append('\n');
        }

        Flush();
        return manifest;
    }

    private static RunResult RunBatch(BatchEntry entry, BatchManifest manifest, BatchOptions opts, string cwd)
    {
        var taskFile = Path.Combine(Path.GetTempPath(), $"orch-batch-{Guid.NewGuid():N}.md");
        try
        {
            File.WriteAllText(taskFile, entry.Task);
            // -f: Markdown tasks often start with '-', which would parse as an option.
            var args = new List<string> { "--in-place", "--cwd", cwd, "-f", taskFile };

            void Add(string flag, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    args.Add(flag);
                    args.Add(value);
                }
            }

            Add("--profile", FirstNonBlank(entry.Profile, opts.Profile, manifest.Profile));
            Add("--verify-cmd", FirstNonBlank(entry.VerifyCmd, opts.VerifyCmd, manifest.VerifyCmd));
            Add("--fast-verify-cmd", FirstNonBlank(entry.FastVerifyCmd, opts.FastVerifyCmd, manifest.FastVerifyCmd));
            Add("--claude-bin", opts.ClaudeBin);
            if (opts.Verbose)
            {
                args.Add("--verbose");
            }

            return RunnerCommand.ExecuteWithResult(args.ToArray());
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ORCH] Batch failed unexpectedly: {ex.Message}");
            return new RunResult(1, "ERROR", 0, "N/A", 0, 0, string.Empty, string.Empty, string.Empty);
        }
        finally
        {
            try
            {
                File.Delete(taskFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover temp file is harmless.
            }
        }
    }

    private static bool IsClean(string path)
    {
        try
        {
            return !WorktreeManager.HasChanges(path);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string? FirstNonBlank(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static void PrintTable(List<BatchRow> rows)
    {
        var culture = CultureInfo.InvariantCulture;
        var nameWidth = Math.Max(5, rows.Max(r => r.Name.Length));

        void Line(string name, string status, string replans, string verdict, string commit, string cost, string duration)
            => Console.WriteLine(
                $"{name.PadRight(nameWidth)}  {status,-23}  {replans,7}  {verdict,-8}  {commit,-8}  {cost,9}  {duration,9}");

        Console.WriteLine();
        Console.WriteLine("=== claude-orch batch summary ===");
        Line("Batch", "Status", "Replans", "Verdict", "Commit", "Cost USD", "Duration");
        foreach (var r in rows)
        {
            Line(
                r.Name,
                r.Status,
                r.Replans.ToString(culture),
                r.Verdict,
                r.CommitSha.Length == 0 ? "-" : r.CommitSha[..Math.Min(8, r.CommitSha.Length)],
                r.CostUsd.ToString("F4", culture),
                r.DurationSec.ToString("F1", culture) + "s");
        }
        Line(
            "Total",
            string.Empty,
            rows.Sum(r => r.Replans).ToString(culture),
            string.Empty,
            string.Empty,
            rows.Sum(r => r.CostUsd).ToString("F4", culture),
            rows.Sum(r => r.DurationSec).ToString("F1", culture) + "s");
    }

    private static BatchOptions? ParseArgs(string[] args, out bool showHelp, out string? error)
    {
        showHelp = false;
        error = null;
        var opts = new BatchOptions();
        var positionals = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            switch (a)
            {
                case "-h" or "--help":
                    showHelp = true;
                    return null;
                case "--cwd" when i + 1 < args.Length:
                    opts.Cwd = args[++i];
                    break;
                case "--profile" when i + 1 < args.Length:
                    opts.Profile = args[++i];
                    break;
                case "--verify-cmd" when i + 1 < args.Length:
                    opts.VerifyCmd = args[++i];
                    break;
                case "--fast-verify-cmd" when i + 1 < args.Length:
                    opts.FastVerifyCmd = args[++i];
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
                case "--continue-on-error":
                    opts.ContinueOnError = true;
                    break;
                case "--claude-bin" when i + 1 < args.Length:
                    opts.ClaudeBin = args[++i];
                    break;
                case "--verbose":
                    opts.Verbose = true;
                    break;
                default:
                    if (a.StartsWith('-'))
                    {
                        error = $"Unknown option: {a}";
                        return null;
                    }
                    positionals.Add(a);
                    break;
            }
        }

        if (positionals.Count != 1)
        {
            error = "Error: exactly one manifest file is required.";
            return null;
        }
        if (opts.InPlace && opts.Worktree)
        {
            error = "--in-place and --worktree cannot be combined.";
            return null;
        }

        opts.Manifest = positionals[0];
        return opts;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Usage: claude-orch batch <manifest.json|manifest.md> [options]

            Options:
              --cwd PATH                   Working directory (default: current directory)
              --profile NAME               Escalation profile
              --verify-cmd CMD             Verification command
              --fast-verify-cmd CMD        Quick check run before the full verify command
              --in-place, --no-worktree    Edit the working directory directly (requires a clean tree)
              --worktree                   Create a worktree even without an 'origin' remote (from HEAD)
              --worktree-branch NAME       Branch name (default: orch/<timestamp>-<slug>)
              --base-ref REF               Base ref (default: origin/HEAD, origin/main, origin/master)
              --no-fetch                   Skip `git fetch origin --prune`
              --continue-on-error          Keep running later batches after a failure
              --claude-bin PATH            Path to claude CLI
              --verbose                    Verbose logging to stderr
            """);
    }
}
