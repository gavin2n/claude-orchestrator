using System.Globalization;
using System.Text;

namespace ClaudeOrch.Core;

public sealed record WorktreeInfo(
    string RepoRoot,
    string Path,
    string EffectiveCwd,
    string Branch,
    string BaseRef,
    string BaseSha,
    bool HasOrigin);

public sealed record WorktreeOptions(
    bool InPlace,
    bool ForceWorktree,
    string? Branch,
    string? BaseRef,
    bool NoFetch,
    string Slug);

public static class WorktreeManager
{
    private static readonly IReadOnlyDictionary<string, string?> GitEnv = new Dictionary<string, string?>
    {
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GCM_INTERACTIVE"] = "never",
    };

    public static string? GetRepoRoot(string cwd)
    {
        var res = Git(cwd, 30, null, "rev-parse", "--show-toplevel");
        var top = res.StdOut.Trim();
        return res.ExitCode == 0 && top.Length > 0 ? System.IO.Path.GetFullPath(top) : null;
    }

    public static bool HasOrigin(string cwd) => Git(cwd, 30, null, "remote", "get-url", "origin").ExitCode == 0;

    public static string GetHeadSha(string cwd)
    {
        var res = Git(cwd, 30, null, "rev-parse", "--verify", "--quiet", "HEAD");
        return res.ExitCode == 0 ? res.StdOut.Trim() : string.Empty;
    }

    /// <summary>Returns null when the caller should work in place.</summary>
    public static WorktreeInfo? Prepare(string cwd, WorktreeOptions o, Action<string> log)
    {
        var inPlace = o.InPlace;
        if (!inPlace && !o.ForceWorktree && (GetRepoRoot(cwd) is null || !HasOrigin(cwd)))
        {
            log("[ORCH] No 'origin' remote found; running in-place (pass --worktree to isolate from HEAD).");
            inPlace = true;
        }

        if (!inPlace)
        {
            return CreateWorktree(cwd, o, log);
        }

        if (!string.IsNullOrWhiteSpace(o.BaseRef) || !string.IsNullOrWhiteSpace(o.Branch))
        {
            log("[ORCH] Running in-place; --base-ref and --worktree-branch are ignored.");
        }
        return null;
    }

    public static WorktreeInfo CreateWorktree(string cwd, WorktreeOptions o, Action<string> log)
    {
        var repoRoot = GetRepoRoot(cwd)
            ?? throw new InvalidOperationException($"Cannot create a worktree: '{cwd}' is not inside a git repository.");
        var prefix = Git(cwd, 30, null, "rev-parse", "--show-prefix").StdOut.Trim();
        var hasOrigin = HasOrigin(repoRoot);

        if (hasOrigin && !o.NoFetch)
        {
            var fetch = Git(repoRoot, 60, null, "-c", "gc.auto=0", "-c", "maintenance.auto=false", "fetch", "origin", "--prune");
            if (fetch.TimedOut || fetch.ExitCode != 0)
            {
                var reason = fetch.TimedOut ? "timed out" : ProcessRunner.Truncate(fetch.StdErr, 400);
                log($"[ORCH] Warning: git fetch origin failed; using cached refs ({reason}).");
            }
        }

        var (baseRef, baseSha) = ResolveBase(repoRoot, o.BaseRef, hasOrigin);

        var stateDir = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(StateStore.GetStateDir()));
        var parent = Directory.GetParent(stateDir)?.FullName ?? stateDir;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var repoName = StateStore.SafeSessionId(System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(repoRoot)));
        var path = System.IO.Path.Combine(parent, "worktrees", $"{repoName}-{stamp}-{ShortGuid()}");

        var branch = ResolveBranchName(repoRoot, o, stamp);

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var effectiveCwd = System.IO.Path.TrimEndingDirectorySeparator(
            System.IO.Path.GetFullPath(System.IO.Path.Combine(path, prefix)));
        var info = new WorktreeInfo(repoRoot, path, effectiveCwd, branch, baseRef, baseSha, hasOrigin);

        var add = Git(repoRoot, 600, null, "worktree", "add", "--no-track", "-b", branch, path, baseSha);
        if (add.TimedOut || add.ExitCode != 0)
        {
            RemoveWorktree(info);
            var reason = add.TimedOut ? "timed out" : ProcessRunner.Truncate(add.StdErr, 800);
            throw new InvalidOperationException($"git worktree add failed: {reason}");
        }

        if (!Directory.Exists(effectiveCwd))
        {
            RemoveWorktree(info);
            throw new InvalidOperationException($"Directory '{prefix}' does not exist in base {baseRef}; use --base-ref or --in-place.");
        }

        log($"[ORCH] Worktree: {path} (branch {branch}, base {baseRef})");
        return info;
    }

    public static bool HasChanges(string path)
    {
        var root = GetRepoRoot(path)
            ?? throw new InvalidOperationException($"Not a git repository: {path}");
        var res = Git(root, 120, null, "status", "--porcelain", "--untracked-files=normal");
        if (res.TimedOut || res.ExitCode != 0)
        {
            throw new InvalidOperationException($"git status failed: {ProcessRunner.Truncate(res.StdErr, 400)}");
        }
        return !string.IsNullOrWhiteSpace(res.StdOut);
    }

    /// <summary>Stages and commits everything. Returns the new SHA, or empty when nothing was staged.</summary>
    public static string CommitAll(string path, string message)
    {
        var root = GetRepoRoot(path)
            ?? throw new InvalidOperationException($"Not a git repository: {path}");
        var add = Git(root, 300, null, "add", "-A");
        if (add.TimedOut || add.ExitCode != 0)
        {
            throw new InvalidOperationException($"git add failed: {ProcessRunner.Truncate(add.StdErr, 800)}");
        }

        if (Git(root, 120, null, "diff", "--cached", "--quiet").ExitCode == 0)
        {
            return string.Empty;
        }

        var args = new List<string>();
        if (!HasConfigValue(root, "user.name"))
        {
            args.AddRange(new[] { "-c", "user.name=claude-orch" });
        }
        if (!HasConfigValue(root, "user.email"))
        {
            args.AddRange(new[] { "-c", "user.email=claude-orch@local" });
        }
        args.AddRange(new[] { "commit", "-F", "-" });

        var commit = Git(root, 300, message, args.ToArray());
        if (commit.TimedOut || commit.ExitCode != 0)
        {
            var reason = string.IsNullOrWhiteSpace(commit.StdErr) ? commit.StdOut : commit.StdErr;
            throw new InvalidOperationException($"git commit failed: {ProcessRunner.Truncate(reason, 800)}");
        }
        return GetHeadSha(root);
    }

    public static bool ResetAndClean(string path, string target = "HEAD")
    {
        var root = GetRepoRoot(path);
        if (root is null)
        {
            return false;
        }
        var reset = Git(root, 300, null, "reset", "--hard", target);
        if (reset.TimedOut || reset.ExitCode != 0)
        {
            return false;
        }
        var clean = Git(root, 300, null, "clean", "-fd");
        return !clean.TimedOut && clean.ExitCode == 0;
    }

    /// <summary>Best effort; never throws. Returns false when the directory could not be removed.</summary>
    public static bool RemoveWorktree(WorktreeInfo info, bool deleteBranch = true)
    {
        try
        {
            for (var attempt = 0; attempt < 3 && Directory.Exists(info.Path); attempt++)
            {
                if (Git(info.RepoRoot, 300, null, "worktree", "remove", "--force", info.Path).ExitCode == 0)
                {
                    break;
                }
                Thread.Sleep(500);
            }

            if (Directory.Exists(info.Path))
            {
                try
                {
                    Directory.Delete(info.Path, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Reported through the return value.
                }
            }

            Git(info.RepoRoot, 60, null, "worktree", "prune");
            if (Directory.Exists(info.Path))
            {
                return false;
            }

            if (deleteBranch)
            {
                Git(info.RepoRoot, 60, null, "branch", "-D", info.Branch);
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void PrintKept(WorktreeInfo info, string commitSha, bool success)
    {
        var remove = $"git -C \"{info.RepoRoot}\" worktree remove --force \"{info.Path}\"";
        Console.WriteLine($"Worktree: {info.Path}");
        Console.WriteLine($"Branch: {info.Branch}");
        if (!success)
        {
            Console.WriteLine("Kept for inspection. To clean up:");
            Console.WriteLine($"  {remove}");
            return;
        }

        Console.WriteLine($"Commit: {commitSha}");
        Console.WriteLine("Merge:");
        Console.WriteLine($"  git -C \"{info.RepoRoot}\" merge {info.Branch}");
        if (info.HasOrigin)
        {
            Console.WriteLine("Or open a PR (run gh from the worktree):");
            Console.WriteLine($"  git -C \"{info.Path}\" push -u origin {info.Branch}");
            Console.WriteLine($"  gh pr create --head {info.Branch}");
        }
        Console.WriteLine("Clean up:");
        Console.WriteLine($"  {remove}");
        Console.WriteLine($"  git -C \"{info.RepoRoot}\" branch -D {info.Branch}");
    }

    private static (string Ref, string Sha) ResolveBase(string repoRoot, string? explicitRef, bool hasOrigin)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitRef))
        {
            candidates.Add(explicitRef.Trim());
        }
        else if (hasOrigin)
        {
            var head = Git(repoRoot, 30, null, "symbolic-ref", "--quiet", "--short", "refs/remotes/origin/HEAD");
            if (head.ExitCode == 0 && !string.IsNullOrWhiteSpace(head.StdOut))
            {
                candidates.Add(head.StdOut.Trim());
            }
            candidates.Add("origin/main");
            candidates.Add("origin/master");
        }
        else
        {
            candidates.Add("HEAD");
        }

        foreach (var candidate in candidates)
        {
            var res = Git(repoRoot, 30, null, "rev-parse", "--verify", "--quiet", "--end-of-options", candidate + "^{commit}");
            var sha = res.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
            if (res.ExitCode == 0 && sha is not null)
            {
                return (candidate, sha);
            }
        }

        throw new InvalidOperationException(
            $"Could not resolve a base ref (tried: {string.Join(", ", candidates)}). Pass --base-ref REF or --in-place.");
    }

    private static string ResolveBranchName(string repoRoot, WorktreeOptions o, string stamp)
    {
        var isExplicit = !string.IsNullOrWhiteSpace(o.Branch);
        var branch = isExplicit ? o.Branch!.Trim() : $"orch/{stamp}-{Slugify(o.Slug)}";

        if (branch.StartsWith('-') || Git(repoRoot, 30, null, "check-ref-format", "--branch", branch).ExitCode != 0)
        {
            throw new InvalidOperationException($"Invalid branch name: {branch}");
        }

        if (Git(repoRoot, 30, null, "show-ref", "--verify", "--quiet", $"refs/heads/{branch}").ExitCode == 0)
        {
            if (isExplicit)
            {
                throw new InvalidOperationException($"Branch already exists: {branch}");
            }
            branch = $"{branch}-{ShortGuid()}";
        }
        return branch;
    }

    private static string Slugify(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
            if (sb.Length >= 40)
            {
                break;
            }
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "task" : slug;
    }

    private static string ShortGuid() => Guid.NewGuid().ToString("N")[..8];

    private static bool HasConfigValue(string root, string key)
    {
        var res = Git(root, 30, null, "config", "--get", key);
        return res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StdOut);
    }

    private static ProcessResult Git(string cwd, int timeoutSec, string? stdin, params string[] args)
    {
        try
        {
            return ProcessRunner.RunProcessStreaming(
                "git", args, cwd, stdin ?? string.Empty, timeoutSec, onStdOutLine: null, envOverrides: GitEnv);
        }
        catch (Exception ex)
        {
            return new ProcessResult(-1, string.Empty, ex.Message, TimedOut: false);
        }
    }
}
