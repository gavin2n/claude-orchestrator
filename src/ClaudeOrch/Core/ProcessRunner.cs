using System.Diagnostics;
using System.Text;

namespace ClaudeOrch.Core;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

public sealed record GitDiffSummary(List<string> ChangedFiles, int LinesAdded, int LinesRemoved);

public static class ProcessRunner
{
    public static ProcessResult RunShell(string command, string cwd, int timeoutSec = 120)
    {
        if (OperatingSystem.IsWindows())
        {
            return RunProcess("cmd.exe", new[] { "/c", command }, cwd, stdin: null, timeoutSec);
        }
        return RunProcess("/bin/sh", new[] { "-c", command }, cwd, stdin: null, timeoutSec);
    }

    public static ProcessResult RunProcess(
        string executable,
        IReadOnlyList<string> args,
        string cwd,
        string? stdin = null,
        int timeoutSec = 300,
        IReadOnlyDictionary<string, string?>? envOverrides = null)
    {
        var psi = CreateStartInfo(executable, args, cwd, redirectStdin: stdin is not null, envOverrides);

        using var process = new Process { StartInfo = psi };
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        if (stdin is not null)
        {
            process.StandardInput.Write(stdin);
            process.StandardInput.Close();
        }

        var exited = process.WaitForExit(Math.Max(1, timeoutSec) * 1000);
        if (!exited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore kill errors if process exited concurrently.
            }
            return new ProcessResult(-1, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult(), TimedOut: true);
        }

        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        return new ProcessResult(process.ExitCode, stdout, stderr, TimedOut: false);
    }

    public static ProcessResult RunProcessStreaming(
        string executable,
        IReadOnlyList<string> args,
        string cwd,
        string? stdin = null,
        int timeoutSec = 300,
        Action<string>? onStdOutLine = null,
        IReadOnlyDictionary<string, string?>? envOverrides = null)
    {
        const int drainTimeoutMs = 5000;
        var psi = CreateStartInfo(executable, args, cwd, redirectStdin: stdin is not null, envOverrides);

        using var process = new Process { StartInfo = psi };
        process.Start();

        var gate = new object();
        var stopped = false;
        var stdout = new StringBuilder();
        var stdoutReader = process.StandardOutput;
        var stderrReader = process.StandardError;

        var stdoutTask = Task.Run(async () =>
        {
            while (await stdoutReader.ReadLineAsync() is { } line)
            {
                lock (gate)
                {
                    if (stopped)
                    {
                        return;
                    }
                    stdout.Append(line).Append('\n');
                    try
                    {
                        onStdOutLine?.Invoke(line);
                    }
                    catch
                    {
                        // A failing callback must not stop the pipe from draining.
                    }
                }
            }
        });
        var stderrTask = Task.Run(() => stderrReader.ReadToEndAsync());

        if (stdin is not null)
        {
            var writer = process.StandardInput;
            // Written off-thread so a child that stops reading cannot bypass the timeout.
            _ = Task.Run(() =>
            {
                try
                {
                    writer.Write(stdin);
                    writer.Close();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    // The child exited without consuming stdin.
                }
            });
        }

        var exited = process.WaitForExit(Math.Max(1, timeoutSec) * 1000);
        if (!exited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore kill errors if process exited concurrently.
            }
        }

        try
        {
            Task.WaitAll(new Task[] { stdoutTask, stderrTask }, drainTimeoutMs);
        }
        catch (AggregateException)
        {
            // Keep whatever was read before the pipe failed.
        }

        string captured;
        lock (gate)
        {
            stopped = true;
            captured = stdout.ToString();
        }
        var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;

        return exited
            ? new ProcessResult(process.ExitCode, captured, stderr, TimedOut: false)
            : new ProcessResult(-1, captured, stderr, TimedOut: true);
    }

    private static ProcessStartInfo CreateStartInfo(
        string executable,
        IReadOnlyList<string> args,
        string cwd,
        bool redirectStdin,
        IReadOnlyDictionary<string, string?>? envOverrides)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectStdin,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        if (redirectStdin)
        {
            psi.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }

        if (envOverrides is not null)
        {
            foreach (var (key, val) in envOverrides)
            {
                if (val is null)
                {
                    psi.Environment.Remove(key);
                }
                else
                {
                    psi.Environment[key] = val;
                }
            }
        }

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        return psi;
    }

    public static string GetGitBranch(string cwd)
    {
        try
        {
            var res = RunProcess("git", new[] { "branch", "--show-current" }, cwd, stdin: null, timeoutSec: 15);
            if (res.ExitCode == 0)
            {
                return res.StdOut.Trim();
            }
        }
        catch
        {
            // Ignore when git is unavailable or cwd is not a repo.
        }
        return string.Empty;
    }

    public static string GetGitDiffStat(string cwd)
    {
        try
        {
            var res = RunProcess("git", new[] { "diff", "--stat" }, cwd, stdin: null, timeoutSec: 15);
            if (res.ExitCode == 0)
            {
                var status = RunProcess("git", new[] { "status", "--short" }, cwd, stdin: null, timeoutSec: 15);
                var stat = res.StdOut.Trim();
                var st = status.ExitCode == 0 ? status.StdOut.Trim() : string.Empty;
                if (!string.IsNullOrEmpty(stat) && !string.IsNullOrEmpty(st))
                {
                    return st + Environment.NewLine + stat;
                }
                return !string.IsNullOrEmpty(stat) ? stat : st;
            }
        }
        catch
        {
            // Ignore when git is unavailable or cwd is not a repo.
        }
        return string.Empty;
    }

    public static string GetGitDiff(string cwd, int maxChars = 16000)
    {
        const long maxUntrackedBytes = 256 * 1024;
        const int binaryCheckBytes = 8192;
        var sb = new StringBuilder();

        try
        {
            var res = RunProcess("git", new[] { "diff" }, cwd, stdin: null, timeoutSec: 20);
            if (res.ExitCode == 0 && !string.IsNullOrEmpty(res.StdOut))
            {
                sb.Append(res.StdOut);
            }

            if (sb.Length < maxChars)
            {
                var untracked = RunProcess("git", new[] { "ls-files", "--others", "--exclude-standard" }, cwd, stdin: null, timeoutSec: 15);
                if (untracked.ExitCode == 0 && !string.IsNullOrWhiteSpace(untracked.StdOut))
                {
                    var relPaths = untracked.StdOut
                        .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(p => p.Trim())
                        .Where(p => !string.IsNullOrEmpty(p))
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    foreach (var relPath in relPaths)
                    {
                        if (sb.Length >= maxChars)
                        {
                            break;
                        }

                        var fullPath = Path.Combine(cwd, relPath.Replace('/', Path.DirectorySeparatorChar));
                        if (!File.Exists(fullPath))
                        {
                            continue;
                        }

                        byte[] bytes;
                        try
                        {
                            var info = new FileInfo(fullPath);
                            if (info.Length > maxUntrackedBytes)
                            {
                                continue;
                            }
                            bytes = File.ReadAllBytes(fullPath);
                        }
                        catch
                        {
                            continue;
                        }

                        var checkLen = Math.Min(bytes.Length, binaryCheckBytes);
                        if (bytes.AsSpan(0, checkLen).IndexOf((byte)0) >= 0)
                        {
                            continue;
                        }

                        var content = Encoding.UTF8.GetString(bytes);
                        var normalizedPath = relPath.Replace('\\', '/');
                        if (sb.Length > 0 && sb[^1] != '\n')
                        {
                            sb.Append('\n');
                        }
                        sb.Append("diff --git a/").Append(normalizedPath).Append(" b/").Append(normalizedPath).Append('\n');
                        sb.Append("new file\n");
                        sb.Append("--- /dev/null\n");
                        sb.Append("+++ b/").Append(normalizedPath).Append('\n');

                        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                        var lineCount = lines.Length;
                        if (lineCount > 0 && lines[^1].Length == 0)
                        {
                            lineCount--;
                        }
                        for (var i = 0; i < lineCount && sb.Length < maxChars + 64; i++)
                        {
                            sb.Append('+').Append(lines[i]).Append('\n');
                        }
                    }
                }
            }

            if (sb.Length > maxChars)
            {
                return sb.ToString(0, maxChars) + Environment.NewLine + "...[diff truncated]";
            }
            return sb.ToString();
        }
        catch
        {
            // Ignore when git is unavailable or cwd is not a repo.
        }
        return string.Empty;
    }

    public static string GetGitTrackedFiles(string cwd, int maxFiles = 200)
    {
        try
        {
            var res = RunProcess("git", new[] { "ls-files" }, cwd, stdin: null, timeoutSec: 15);
            if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StdOut))
            {
                var lines = res.StdOut
                    .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                    .ToList();
                if (lines.Count > maxFiles)
                {
                    var shown = lines.Take(maxFiles).ToList();
                    shown.Add($"... (+{lines.Count - maxFiles} more files)");
                    return string.Join(Environment.NewLine, shown);
                }
                return string.Join(Environment.NewLine, lines);
            }
        }
        catch
        {
            // Ignore when git is unavailable or cwd is not a repo.
        }
        return string.Empty;
    }

    public static GitDiffSummary GetGitDiffSummary(string cwd)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        var removed = 0;
        try
        {
            var numstat = RunProcess("git", new[] { "diff", "--numstat" }, cwd, stdin: null, timeoutSec: 15);
            if (numstat.ExitCode == 0 && !string.IsNullOrWhiteSpace(numstat.StdOut))
            {
                foreach (var line in numstat.StdOut.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 3)
                    {
                        if (int.TryParse(parts[0], out var a))
                        {
                            added += a;
                        }
                        if (int.TryParse(parts[1], out var r))
                        {
                            removed += r;
                        }
                        files.Add(parts[2].Trim());
                    }
                }
            }

            var status = RunProcess("git", new[] { "status", "--porcelain" }, cwd, stdin: null, timeoutSec: 15);
            if (status.ExitCode == 0 && !string.IsNullOrWhiteSpace(status.StdOut))
            {
                foreach (var line in status.StdOut.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.Length > 3)
                    {
                        var path = line[3..].Trim();
                        var arrow = path.IndexOf(" -> ", StringComparison.Ordinal);
                        if (arrow >= 0)
                        {
                            path = path[(arrow + 4)..].Trim();
                        }
                        if (!string.IsNullOrEmpty(path))
                        {
                            files.Add(path.Trim('"'));
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore when git is unavailable or cwd is not a repo.
        }
        return new GitDiffSummary(files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList(), added, removed);
    }

    public static string Truncate(string text, int maxChars = 1000)
    {
        var trimmed = text.Trim();
        if (trimmed.Length <= maxChars)
        {
            return trimmed;
        }
        return trimmed[..maxChars] + Environment.NewLine + "...[truncated]";
    }
}
