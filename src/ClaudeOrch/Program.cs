using System.Reflection;
using ClaudeOrch.Commands;

namespace ClaudeOrch;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        if (args[0] is "-v" or "--version")
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";
            Console.WriteLine($"claude-orch {version}");
            return 0;
        }

        var command = args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToArray();

        return command switch
        {
            "hook" => HookCommand.Execute(),
            "ctl" => CtlCommand.Execute(rest),
            "run" => RunnerCommand.Execute(rest),
            "batch" => BatchCommand.Execute(rest),
            "install" => InstallCommand.ExecuteInstall(rest),
            "uninstall" => InstallCommand.ExecuteUninstall(rest),
            _ => UnknownCommand(command),
        };
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command: {command}");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            claude-orch — Antigravity-style two-phase planner/executor harness for Claude Code

            Usage:
              claude-orch hook                    Handle a Claude Code lifecycle hook JSON payload on stdin
              claude-orch ctl <subcommand>        Control/inspect session state or run `doctor`
              claude-orch run [options] "<task>"  Run the standalone external plan/execute/replan/review loop
              claude-orch batch <manifest> [options]
                                                  Run manifest tasks in one shared worktree with checkpoints
              claude-orch install [options]       Install agents, skills, config, and hooks into .claude/
              claude-orch uninstall [options]     Remove orchestrator files and hook entries from .claude/
              claude-orch --version               Print version
            """);
    }
}
