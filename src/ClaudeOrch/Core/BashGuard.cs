using System.Text;
using System.Text.RegularExpressions;

namespace ClaudeOrch.Core;

public static class BashGuard
{
    private static readonly HashSet<string> BlockedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        // Unix mutators
        "rm", "rmdir", "mv", "cp", "install", "chmod", "chown", "chgrp",
        "touch", "mkdir", "mktemp", "ln", "dd", "truncate", "shred", "tee",
        "patch", "sudo", "apt", "apt-get", "brew",
        // Windows / cmd / PowerShell mutators
        "del", "erase", "rd", "move", "copy", "xcopy", "robocopy", "ren", "rename",
        "remove-item", "set-content", "add-content", "out-file", "new-item",
        "copy-item", "move-item", "clear-content",
    };

    private static readonly HashSet<string> BlockedGitSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "add", "commit", "checkout", "switch", "reset", "clean", "restore",
        "apply", "am", "merge", "rebase", "cherry-pick", "push", "pull",
        "fetch", "rm", "mv", "init", "clone",
    };

    private static readonly HashSet<string> PackageManagers = new(StringComparer.OrdinalIgnoreCase)
    {
        "npm", "pnpm", "yarn", "pip", "pip3", "uv", "cargo", "dotnet",
    };

    private static readonly HashSet<string> BlockedPackageSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "install", "i", "add", "remove", "rm", "uninstall", "update", "upgrade", "ci", "publish",
    };

    private static readonly HashSet<string> BenignNonZeroBinaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "grep", "rg", "egrep", "fgrep", "diff", "cmp", "which", "where", "test", "[", "ls", "dir", "find",
    };

    private static readonly HashSet<string> BenignGitSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "diff", "log", "grep",
    };

    private static readonly HashSet<string> CircuitBreakerAllowedBinaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "cat", "head", "tail",
    };

    private static readonly HashSet<string> CircuitBreakerAllowedGit = new(StringComparer.OrdinalIgnoreCase)
    {
        "diff", "status", "log",
    };

    private static readonly Regex EnvAssignRegex = new(@"^[A-Za-z_][A-Za-z0-9_]*=", RegexOptions.Compiled);
    private static readonly Regex SafeRedirFdRegex = new(@"[0-9]*>&[0-9]+", RegexOptions.Compiled);
    private static readonly Regex SafeRedirNullRegex = new(@"(?:&?>|[0-9]*>>?)\s*(?:/dev/null|\$null|NUL)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RealRedirRegex = new(@"(?:>>|>\|?|<>|&>|1>|2>)", RegexOptions.Compiled);
    private static readonly Regex ShortInPlaceFlagRegex = new(@"^-[A-Za-z]*i", RegexOptions.Compiled);

    private static readonly Regex[] InlineWritePatterns =
    {
        new(@"open\s*\([^)]*,\s*['""][^'""]*[wa+x][^'""]*['""]", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new(@"open\s*\([^)]*mode\s*=\s*['""][^'""]*[wa+x][^'""]*['""]", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new(@"\.write_text\s*\(", RegexOptions.Compiled),
        new(@"\.write_bytes\s*\(", RegexOptions.Compiled),
        new(@"\bwriteFileSync\b|\bwriteFile\b|\bappendFileSync\b|\bappendFile\b", RegexOptions.Compiled),
        new(@"\bunlinkSync\b|\bunlink\s*\(", RegexOptions.Compiled),
        new(@"\brmtree\b|\bos\.remove\s*\(|\bos\.rename\s*\(|\bos\.replace\s*\(|\bos\.mkdir\s*\(|\bos\.makedirs\s*\(", RegexOptions.Compiled),
        new(@"\bfs\.(?:rm|rmSync|rmdir|rmdirSync|mkdir|mkdirSync|rename|renameSync|copyFile|copyFileSync)\b", RegexOptions.Compiled),
    };

    public static List<string> SplitShellSegments(string command)
    {
        var segments = new List<string>();
        var buf = new StringBuilder();
        var inSingle = false;
        var inDouble = false;
        var escaped = false;

        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];
            if (escaped)
            {
                buf.Append(ch);
                escaped = false;
                continue;
            }
            if (ch == '\\' && !inSingle)
            {
                buf.Append(ch);
                escaped = true;
                continue;
            }
            if (ch == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                buf.Append(ch);
                continue;
            }
            if (ch == '"' && !inSingle)
            {
                inDouble = !inDouble;
                buf.Append(ch);
                continue;
            }
            if (!inSingle && !inDouble)
            {
                if (i + 1 < command.Length)
                {
                    var two = command.Substring(i, 2);
                    if (two is "&&" or "||")
                    {
                        var seg = buf.ToString().Trim();
                        if (seg.Length > 0)
                        {
                            segments.Add(seg);
                        }
                        buf.Clear();
                        i++;
                        continue;
                    }
                }
                if (ch is ';' or '|' or '\n')
                {
                    var seg = buf.ToString().Trim();
                    if (seg.Length > 0)
                    {
                        segments.Add(seg);
                    }
                    buf.Clear();
                    continue;
                }
            }
            buf.Append(ch);
        }

        var tail = buf.ToString().Trim();
        if (tail.Length > 0)
        {
            segments.Add(tail);
        }
        return segments;
    }

    public static (bool Allowed, string Reason) CheckReadOnlyBash(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return (true, string.Empty);
        }

        foreach (var seg in SplitShellSegments(command))
        {
            var (allowed, reason) = CheckSegmentReadOnly(seg);
            if (!allowed)
            {
                return (false, reason);
            }
        }
        return (true, string.Empty);
    }

    public static (bool Allowed, string Reason) CheckCircuitBreakerBash(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return (false, "Circuit breaker tripped; no command allowed.");
        }

        foreach (var seg in SplitShellSegments(command))
        {
            if (HasRealRedirection(seg))
            {
                return (false, "Circuit breaker tripped; file redirection is blocked.");
            }
            var tokens = StripEnvPrefix(TokenizeSegment(seg));
            if (tokens.Count == 0)
            {
                continue;
            }
            var binary = NormalizeBinary(tokens[0]);
            var args = tokens.Skip(1).ToList();

            if (CircuitBreakerAllowedBinaries.Contains(binary))
            {
                continue;
            }

            if (string.Equals(binary, "git", StringComparison.OrdinalIgnoreCase))
            {
                var (sub, _) = ExtractGitSubcommand(args);
                if (CircuitBreakerAllowedGit.Contains(sub))
                {
                    continue;
                }
            }

            return (
                false,
                $"Circuit breaker tripped: only git diff/status/log and cat/head/tail are allowed (blocked '{binary}').");
        }
        return (true, string.Empty);
    }

    public static bool IsVerificationCommand(string command, string registeredVerifyCmd = "")
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        var normCmd = NormalizeWs(command);
        var normReg = NormalizeWs(registeredVerifyCmd);
        if (!string.IsNullOrEmpty(normReg) && normCmd.Contains(normReg, StringComparison.Ordinal))
        {
            return true;
        }

        var segments = SplitShellSegments(command);
        if (segments.Count == 0)
        {
            return false;
        }

        var hasVerify = false;
        var allBenign = true;
        foreach (var seg in segments)
        {
            var tokens = StripEnvPrefix(TokenizeSegment(seg));
            if (IsSegmentVerification(tokens))
            {
                hasVerify = true;
            }
            if (!IsSegmentBenignNonZero(tokens))
            {
                allBenign = false;
            }
        }

        if (allBenign && !hasVerify)
        {
            return false;
        }
        return hasVerify;
    }

    private static (bool Allowed, string Reason) CheckSegmentReadOnly(string segment)
    {
        if (HasRealRedirection(segment))
        {
            return (false, $"File redirection is not allowed in read-only mode: {segment}");
        }

        var tokens = StripEnvPrefix(TokenizeSegment(segment));
        if (tokens.Count == 0)
        {
            return (true, string.Empty);
        }

        var binary = NormalizeBinary(tokens[0]);
        var args = tokens.Skip(1).ToList();

        if (BlockedCommands.Contains(binary))
        {
            return (false, $"Command '{binary}' is blocked in read-only mode.");
        }

        if (string.Equals(binary, "sed", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var arg in args)
            {
                if (arg == "--in-place" || arg.StartsWith("--in-place=", StringComparison.Ordinal) || ShortInPlaceFlagRegex.IsMatch(arg))
                {
                    return (false, "In-place sed (-i/--in-place) is blocked in read-only mode.");
                }
            }
        }

        if (string.Equals(binary, "perl", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Any(a => ShortInPlaceFlagRegex.IsMatch(a)))
            {
                return (false, "In-place perl (-i) is blocked in read-only mode.");
            }
        }

        if (string.Equals(binary, "curl", StringComparison.OrdinalIgnoreCase))
        {
            for (var i = 0; i < args.Count; i++)
            {
                var arg = args[i];
                if (arg is "-o" or "--output" or "-O" or "--remote-name" or "--remote-name-all" or "-D" or "--dump-header")
                {
                    return (false, $"curl flag '{arg}' writes files and is blocked in read-only mode.");
                }
                if (arg is "-X" or "--request" && i + 1 < args.Count)
                {
                    var method = args[i + 1].ToUpperInvariant();
                    if (method is not ("GET" or "HEAD" or "OPTIONS"))
                    {
                        return (false, $"Mutating curl method '{args[i + 1]}' is blocked in read-only mode.");
                    }
                }
                if (arg is "-d" or "--data" or "--data-raw" or "--data-binary" or "--data-urlencode" or "-F" or "--form" or "-T" or "--upload-file")
                {
                    return (false, $"curl flag '{arg}' performs writes/mutations and is blocked in read-only mode.");
                }
            }
        }

        if (string.Equals(binary, "wget", StringComparison.OrdinalIgnoreCase))
        {
            var writesToStdoutOrSpider = false;
            for (var i = 0; i < args.Count; i++)
            {
                var arg = args[i];
                if (arg == "--spider")
                {
                    writesToStdoutOrSpider = true;
                }
                else if (arg is "-O" or "--output-document")
                {
                    if (i + 1 < args.Count && args[i + 1] == "-")
                    {
                        writesToStdoutOrSpider = true;
                        continue;
                    }
                    return (false, "wget file output is blocked in read-only mode.");
                }
                else if (arg.StartsWith("--output-document=", StringComparison.Ordinal))
                {
                    if (arg == "--output-document=-")
                    {
                        writesToStdoutOrSpider = true;
                        continue;
                    }
                    return (false, "wget file output is blocked in read-only mode.");
                }
                else if (arg is "--post-data" or "--post-file" || arg.StartsWith("--method=", StringComparison.Ordinal))
                {
                    return (false, $"wget flag '{arg}' is blocked in read-only mode.");
                }
            }
            if (!writesToStdoutOrSpider)
            {
                return (false, "wget writes files to disk unless --spider or -O - is used.");
            }
        }

        if (string.Equals(binary, "git", StringComparison.OrdinalIgnoreCase))
        {
            var (sub, subArgs) = ExtractGitSubcommand(args);
            if (BlockedGitSubcommands.Contains(sub))
            {
                return (false, $"git subcommand '{sub}' is blocked in read-only mode.");
            }
            if (string.Equals(sub, "branch", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var a in subArgs)
                {
                    if (a is "-d" or "-D" or "-m" or "-M" or "-c" or "-C" or "--delete" or "--move" or "--copy")
                    {
                        return (false, $"Mutating 'git branch {a}' is blocked in read-only mode.");
                    }
                }
            }
            if (string.Equals(sub, "tag", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var a in subArgs)
                {
                    if (a is "-a" or "-d" or "-f" or "-s" or "-u" or "--annotate" or "--delete" or "--force" or "--sign")
                    {
                        return (false, $"Mutating 'git tag {a}' is blocked in read-only mode.");
                    }
                }
            }
        }

        if (PackageManagers.Contains(binary))
        {
            var sub = args.FirstOrDefault(a => !a.StartsWith("-", StringComparison.Ordinal)) ?? string.Empty;
            if (BlockedPackageSubcommands.Contains(sub))
            {
                return (false, $"Package mutation '{binary} {sub}' is blocked in read-only mode.");
            }
        }

        if (binary is "python" or "python3")
        {
            var mIdx = args.IndexOf("-m");
            if (mIdx >= 0 && mIdx + 1 < args.Count && string.Equals(args[mIdx + 1], "pip", StringComparison.OrdinalIgnoreCase))
            {
                var pipSub = args.Skip(mIdx + 2).FirstOrDefault(a => !a.StartsWith("-", StringComparison.Ordinal)) ?? string.Empty;
                if (BlockedPackageSubcommands.Contains(pipSub))
                {
                    return (false, $"Package mutation 'python -m pip {pipSub}' is blocked in read-only mode.");
                }
            }

            var cIdx = args.IndexOf("-c");
            if (cIdx >= 0 && cIdx + 1 < args.Count)
            {
                var code = args[cIdx + 1];
                if (InlineWritePatterns.Any(p => p.IsMatch(code)))
                {
                    return (false, "Inline Python script appears to write or delete files.");
                }
            }
        }

        if (binary is "node" or "nodejs")
        {
            var eIdx = args.IndexOf("-e");
            if (eIdx < 0)
            {
                eIdx = args.IndexOf("--eval");
            }
            if (eIdx >= 0 && eIdx + 1 < args.Count)
            {
                var code = args[eIdx + 1];
                if (InlineWritePatterns.Any(p => p.IsMatch(code)))
                {
                    return (false, "Inline Node.js script appears to write or delete files.");
                }
            }
        }

        if (string.Equals(binary, "claude-orch", StringComparison.OrdinalIgnoreCase))
        {
            var nonFlags = args.Where(a => !a.StartsWith("-", StringComparison.Ordinal)).ToList();
            if (nonFlags.Count >= 1 && string.Equals(nonFlags[0], "ctl", StringComparison.OrdinalIgnoreCase))
            {
                var ctlSub = nonFlags.Count >= 2 ? nonFlags[1].ToLowerInvariant() : string.Empty;
                if (ctlSub is not ("status" or "doctor"))
                {
                    return (false, $"claude-orch ctl subcommand '{ctlSub}' is blocked in read-only mode.");
                }
            }
            else if (nonFlags.Count >= 1 && nonFlags[0].ToLowerInvariant() is "install" or "uninstall" or "run")
            {
                return (false, $"claude-orch subcommand '{nonFlags[0]}' is blocked in read-only mode.");
            }
        }

        return (true, string.Empty);
    }

    private static bool HasRealRedirection(string segment)
    {
        var unquoted = new StringBuilder();
        var inSingle = false;
        var inDouble = false;
        var escaped = false;

        foreach (var ch in segment)
        {
            if (escaped)
            {
                escaped = false;
                continue;
            }
            if (ch == '\\' && !inSingle)
            {
                escaped = true;
                continue;
            }
            if (ch == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                unquoted.Append(' ');
                continue;
            }
            if (ch == '"' && !inSingle)
            {
                inDouble = !inDouble;
                unquoted.Append(' ');
                continue;
            }
            if (inSingle || inDouble)
            {
                continue;
            }
            unquoted.Append(ch);
        }

        var scrubbed = SafeRedirFdRegex.Replace(unquoted.ToString(), " ");
        scrubbed = SafeRedirNullRegex.Replace(scrubbed, " ");
        return RealRedirRegex.IsMatch(scrubbed);
    }

    private static List<string> TokenizeSegment(string segment)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inSingle = false;
        var inDouble = false;
        var escaped = false;
        var hasToken = false;

        for (var i = 0; i < segment.Length; i++)
        {
            var ch = segment[i];
            if (escaped)
            {
                current.Append(ch);
                escaped = false;
                hasToken = true;
                continue;
            }
            if (ch == '\\' && !inSingle && i + 1 < segment.Length)
            {
                var next = segment[i + 1];
                if (next is '"' or '\'' || (inDouble && next == '\\'))
                {
                    escaped = true;
                    continue;
                }
                current.Append(ch);
                hasToken = true;
                continue;
            }
            if (ch == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                hasToken = true;
                continue;
            }
            if (ch == '"' && !inSingle)
            {
                inDouble = !inDouble;
                hasToken = true;
                continue;
            }
            if (char.IsWhiteSpace(ch) && !inSingle && !inDouble)
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }
            current.Append(ch);
            hasToken = true;
        }

        if (hasToken)
        {
            tokens.Add(current.ToString());
        }
        return tokens;
    }

    private static List<string> StripEnvPrefix(List<string> tokens)
    {
        var idx = 0;
        while (idx < tokens.Count)
        {
            var tok = tokens[idx];
            if (tok == "env" || EnvAssignRegex.IsMatch(tok) || (tok == "&" && idx + 1 < tokens.Count))
            {
                idx++;
                continue;
            }
            break;
        }
        return tokens.Skip(idx).ToList();
    }

    private static string NormalizeBinary(string token)
    {
        var slash = Math.Max(token.LastIndexOf('/'), token.LastIndexOf('\\'));
        var name = slash >= 0 ? token[(slash + 1)..] : token;
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }
        return name.ToLowerInvariant();
    }

    private static (string Subcommand, List<string> SubArgs) ExtractGitSubcommand(List<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "-C" or "-c" or "--git-dir" or "--work-tree")
            {
                i++;
                continue;
            }
            if (a.StartsWith("-", StringComparison.Ordinal))
            {
                continue;
            }
            return (a, args.Skip(i + 1).ToList());
        }
        return (string.Empty, new List<string>());
    }

    private static bool IsSegmentBenignNonZero(List<string> tokens)
    {
        if (tokens.Count == 0)
        {
            return true;
        }
        var binary = NormalizeBinary(tokens[0]);
        var args = tokens.Skip(1).ToList();

        if (BenignNonZeroBinaries.Contains(binary))
        {
            return true;
        }
        if (binary == "command" && args.Contains("-v"))
        {
            return true;
        }
        if (binary == "git")
        {
            var (sub, _) = ExtractGitSubcommand(args);
            if (BenignGitSubcommands.Contains(sub))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsSegmentVerification(List<string> tokens)
    {
        if (tokens.Count == 0)
        {
            return false;
        }
        var binary = NormalizeBinary(tokens[0]);
        var args = tokens.Skip(1).ToList();

        if (binary is "pytest" or "py.test" or "vitest" or "jest" or "mocha" or "tsc" or "eslint"
            or "mypy" or "ruff" or "flake8" or "pyright" or "rspec" or "phpunit")
        {
            return true;
        }

        if (binary is "python" or "python3")
        {
            var mIdx = args.IndexOf("-m");
            if (mIdx >= 0 && mIdx + 1 < args.Count)
            {
                var mod = args[mIdx + 1].ToLowerInvariant();
                if (mod is "pytest" or "unittest" or "mypy" or "ruff" or "flake8" or "pyright")
                {
                    return true;
                }
            }
        }

        if (binary is "npx" or "pnpm" or "bunx" && args.Count > 0)
        {
            var sub = NormalizeBinary(args[0]);
            if (sub is "vitest" or "jest" or "mocha" or "tsc" or "eslint" or "pyright")
            {
                return true;
            }
        }

        if (binary is "npm" or "pnpm" or "yarn" or "bun")
        {
            var nonFlags = args.Where(a => !a.StartsWith("-", StringComparison.Ordinal)).ToList();
            if (nonFlags.Count > 0)
            {
                var first = nonFlags[0].ToLowerInvariant();
                if (first == "test")
                {
                    return true;
                }
                if (first == "run" && nonFlags.Count >= 2)
                {
                    var script = nonFlags[1].ToLowerInvariant();
                    if (script is "test" or "lint" or "typecheck" or "check" or "build" ||
                        script.StartsWith("test:", StringComparison.Ordinal) ||
                        script.StartsWith("lint:", StringComparison.Ordinal) ||
                        script.StartsWith("typecheck:", StringComparison.Ordinal) ||
                        script.StartsWith("check:", StringComparison.Ordinal) ||
                        script.StartsWith("build:", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }

        if (binary == "dotnet")
        {
            var nonFlags = args.Where(a => !a.StartsWith("-", StringComparison.Ordinal)).ToList();
            if (nonFlags.Count > 0)
            {
                var sub = nonFlags[0].ToLowerInvariant();
                if (sub is "test" or "build")
                {
                    return true;
                }
                if (sub == "format" && args.Contains("--verify-no-changes"))
                {
                    return true;
                }
            }
        }

        if (binary == "go")
        {
            var nonFlags = args.Where(a => !a.StartsWith("-", StringComparison.Ordinal)).ToList();
            if (nonFlags.Count > 0 && nonFlags[0].ToLowerInvariant() is "test" or "vet" or "build")
            {
                return true;
            }
        }

        if (binary == "cargo")
        {
            var nonFlags = args.Where(a => !a.StartsWith("-", StringComparison.Ordinal)).ToList();
            if (nonFlags.Count > 0 && nonFlags[0].ToLowerInvariant() is "test" or "check" or "clippy" or "build")
            {
                return true;
            }
        }

        if (binary == "make")
        {
            var nonFlags = args.Where(a => !a.StartsWith("-", StringComparison.Ordinal) && !a.Contains('=')).ToList();
            if (nonFlags.Count > 0 && nonFlags[0].ToLowerInvariant() is "test" or "check" or "build")
            {
                return true;
            }
        }

        if (binary is "mvn" or "gradle" or "gradlew")
        {
            var nonFlags = args.Where(a => !a.StartsWith("-", StringComparison.Ordinal)).ToList();
            if (nonFlags.Any(a => string.Equals(a, "test", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        if (binary == "bazel")
        {
            var nonFlags = args.Where(a => !a.StartsWith("-", StringComparison.Ordinal)).ToList();
            if (nonFlags.Count > 0 && nonFlags[0].ToLowerInvariant() is "test" or "build")
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeWs(string text)
        => Regex.Replace(text.Trim(), @"\s+", " ");
}
