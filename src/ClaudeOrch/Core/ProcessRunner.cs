using System.Diagnostics;

namespace ClaudeOrch.Core;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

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
        int timeoutSec = 300)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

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
        try
        {
            var res = RunProcess("git", new[] { "diff" }, cwd, stdin: null, timeoutSec: 20);
            if (res.ExitCode == 0)
            {
                var diff = res.StdOut;
                if (diff.Length > maxChars)
                {
                    return diff[..maxChars] + Environment.NewLine + "...[diff truncated]";
                }
                return diff;
            }
        }
        catch
        {
            // Ignore when git is unavailable or cwd is not a repo.
        }
        return string.Empty;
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
