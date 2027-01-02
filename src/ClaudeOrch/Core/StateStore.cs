using System.Text.Json;
using System.Text.RegularExpressions;
using ClaudeOrch.Models;

namespace ClaudeOrch.Core;

public static class StateStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
    };

    private static readonly Regex SafeIdRegex = new(@"[^A-Za-z0-9_.\-]+", RegexOptions.Compiled);

    public static string GetInstallRoot()
    {
        var baseDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var dirInfo = new DirectoryInfo(baseDir);
        if (string.Equals(dirInfo.Name, "bin", StringComparison.OrdinalIgnoreCase) && dirInfo.Parent is not null)
        {
            if (File.Exists(Path.Combine(dirInfo.Parent.FullName, "config.json")) ||
                string.Equals(dirInfo.Parent.Name, "orchestrator", StringComparison.OrdinalIgnoreCase))
            {
                return dirInfo.Parent.FullName;
            }
        }
        return baseDir;
    }

    public static string GetExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
        {
            var procName = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
            if (string.Equals(procName, "claude-orch", StringComparison.OrdinalIgnoreCase))
            {
                return Environment.ProcessPath;
            }
        }
        var exeName = OperatingSystem.IsWindows() ? "claude-orch.exe" : "claude-orch";
        var candidate = Path.Combine(AppContext.BaseDirectory, exeName);
        return File.Exists(candidate) ? candidate : Path.Combine(GetInstallRoot(), "bin", exeName);
    }

    public static string GetDefaultClaudeDir()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".claude");
    }

    public static string GetStateDir()
    {
        var env = Environment.GetEnvironmentVariable("CLAUDE_ORCH_STATE_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return ExpandHome(env.Trim());
        }
        return Path.Combine(GetDefaultClaudeDir(), "orchestrator", "state");
    }

    public static string GetLogPath()
    {
        var stateDir = Path.TrimEndingDirectorySeparator(GetStateDir());
        var parent = Directory.GetParent(stateDir)?.FullName ?? stateDir;
        return Path.Combine(parent, "logs", "events.jsonl");
    }

    public static string GetRunsLogPath()
    {
        var stateDir = Path.TrimEndingDirectorySeparator(GetStateDir());
        var parent = Directory.GetParent(stateDir)?.FullName ?? stateDir;
        return Path.Combine(parent, "logs", "runs.jsonl");
    }

    public static void AppendRunRecord(RunRecord record)
    {
        try
        {
            var logPath = GetRunsLogPath();
            var dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var line = JsonSerializer.Serialize(record, CompactJsonOptions) + Environment.NewLine;
            File.AppendAllText(logPath, line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Telemetry must never fail a run.
        }
    }

    public static List<RunRecord> LoadRunRecords()
    {
        var records = new List<RunRecord>();
        try
        {
            var logPath = GetRunsLogPath();
            if (!File.Exists(logPath))
            {
                return records;
            }

            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                RunRecord? record;
                try
                {
                    record = JsonSerializer.Deserialize<RunRecord>(line, JsonOptions);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (record is null || string.IsNullOrEmpty(record.Timestamp) || string.IsNullOrEmpty(record.Status))
                {
                    continue;
                }

                record.Cwd ??= string.Empty;
                record.Task ??= string.Empty;
                record.Profile ??= string.Empty;
                record.Strategy ??= string.Empty;
                record.ReviewMode ??= string.Empty;
                record.ReviewVerdict ??= string.Empty;
                record.WorktreeBranch ??= string.Empty;
                record.ReviewFindings ??= new List<string>();
                record.ReviewFindings.RemoveAll(f => f is null);
                record.Phases ??= new List<PhaseRecord>();
                record.Phases.RemoveAll(p => p is null);
                foreach (var phase in record.Phases)
                {
                    phase.Label ??= string.Empty;
                    phase.Model ??= string.Empty;
                    phase.Effort ??= string.Empty;
                }
                records.Add(record);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Return whatever was readable.
        }
        return records;
    }

    public static string ExpandHome(string path)
    {
        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, path[2..]);
        }
        return path;
    }

    public static OrchestratorConfig LoadConfig(string? configPath = null)
    {
        var cfg = new OrchestratorConfig();
        var path = configPath ?? Path.Combine(GetInstallRoot(), "config.json");
        if (File.Exists(path))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<OrchestratorConfig>(File.ReadAllText(path), JsonOptions);
                if (loaded is not null)
                {
                    cfg = loaded;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Fall back to defaults on unreadable or malformed config.
            }
        }

        if (int.TryParse(Environment.GetEnvironmentVariable("CLAUDE_ORCH_MAX_FAILURES"), out var maxFailures) && maxFailures >= 1)
        {
            cfg.MaxFailures = maxFailures;
        }

        var enforceBool = ParseBool(Environment.GetEnvironmentVariable("CLAUDE_ORCH_ENFORCE_MAIN_READONLY"));
        if (enforceBool.HasValue)
        {
            cfg.EnforceMainReadonly = enforceBool.Value;
        }

        if (int.TryParse(Environment.GetEnvironmentVariable("CLAUDE_ORCH_VERIFY_TIMEOUT"), out var timeoutSec) && timeoutSec >= 1)
        {
            cfg.VerifyTimeoutSec = timeoutSec;
        }

        return cfg;
    }

    public static void SaveConfig(string configPath, OrchestratorConfig config)
    {
        var dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var json = JsonSerializer.Serialize(config, JsonOptions) + Environment.NewLine;
        AtomicWriteText(configPath, json);
    }

    public static string SafeSessionId(string sessionId)
    {
        var cleaned = SafeIdRegex.Replace(sessionId.Trim(), "_");
        if (cleaned.Length > 120)
        {
            cleaned = cleaned[..120];
        }
        return string.IsNullOrEmpty(cleaned) ? "default" : cleaned;
    }

    public static string GetSessionPath(string sessionId)
        => Path.Combine(GetStateDir(), $"session-{SafeSessionId(sessionId)}.json");

    public static double UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public static SessionState DefaultSessionState(string sessionId, OrchestratorConfig? config = null)
    {
        var cfg = config ?? LoadConfig();
        var now = UnixNow();
        return new SessionState
        {
            SessionId = sessionId,
            Active = false,
            Sticky = false,
            Phase = "idle",
            MaxFailures = cfg.MaxFailures,
            MaxReplans = cfg.MaxReplans,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    public static SessionState LoadSession(string sessionId)
    {
        var path = GetSessionPath(sessionId);
        if (File.Exists(path))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<SessionState>(File.ReadAllText(path), JsonOptions);
                if (loaded is not null)
                {
                    loaded.SessionId = string.IsNullOrEmpty(loaded.SessionId) ? sessionId : loaded.SessionId;
                    loaded.Executors ??= new Dictionary<string, ExecutorState>(StringComparer.Ordinal);
                    return loaded;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Return fresh default state on corrupt file.
            }
        }
        return DefaultSessionState(sessionId);
    }

    public static string SaveSession(string sessionId, SessionState state)
    {
        var target = GetSessionPath(sessionId);
        state.SessionId = sessionId;
        state.UpdatedAt = UnixNow();
        var json = JsonSerializer.Serialize(state, JsonOptions) + Environment.NewLine;
        AtomicWriteText(target, json);
        return target;
    }

    public static string? FindLatestSessionId(bool preferActive = true)
    {
        var stateDir = GetStateDir();
        if (!Directory.Exists(stateDir))
        {
            return null;
        }

        var entries = new List<(bool Active, double Updated, string SessionId)>();
        foreach (var file in Directory.EnumerateFiles(stateDir, "session-*.json"))
        {
            try
            {
                var data = JsonSerializer.Deserialize<SessionState>(File.ReadAllText(file), JsonOptions);
                if (data is null)
                {
                    continue;
                }
                var sid = string.IsNullOrWhiteSpace(data.SessionId)
                    ? Path.GetFileNameWithoutExtension(file).Replace("session-", string.Empty, StringComparison.Ordinal)
                    : data.SessionId;
                var updated = data.UpdatedAt > 0
                    ? data.UpdatedAt
                    : new DateTimeOffset(File.GetLastWriteTimeUtc(file)).ToUnixTimeSeconds();
                entries.Add((data.Active, updated, sid));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                continue;
            }
        }

        if (entries.Count == 0)
        {
            return null;
        }

        if (preferActive)
        {
            var active = entries.Where(e => e.Active).OrderByDescending(e => e.Updated).ToList();
            if (active.Count > 0)
            {
                return active[0].SessionId;
            }
        }

        return entries.OrderByDescending(e => e.Updated).First().SessionId;
    }

    public static ExecutorState GetOrCreateExecutor(SessionState state, string agentId)
    {
        var key = !string.IsNullOrEmpty(agentId)
            ? agentId
            : (!string.IsNullOrEmpty(state.LastExecutorId) ? state.LastExecutorId : "default");

        if (!state.Executors.TryGetValue(key, out var exec))
        {
            exec = new ExecutorState
            {
                AgentId = key,
                StartedAt = UnixNow(),
            };
            state.Executors[key] = exec;
        }

        state.LastExecutorId = key;
        return exec;
    }

    public static void LogEvent(string eventName, string sessionId = "", Dictionary<string, object?>? fields = null)
    {
        try
        {
            var logPath = GetLogPath();
            var dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var record = new Dictionary<string, object?>
            {
                ["ts"] = DateTimeOffset.UtcNow.ToString("O"),
                ["event"] = eventName,
                ["session_id"] = sessionId,
            };

            if (fields is not null)
            {
                foreach (var kvp in fields)
                {
                    record[kvp.Key] = kvp.Value;
                }
            }

            var line = JsonSerializer.Serialize(record, CompactJsonOptions) + Environment.NewLine;
            File.AppendAllText(logPath, line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Logging must never interrupt hook execution.
        }
    }

    public static int CleanupOldSessions(int maxAgeDays = 7)
    {
        var stateDir = GetStateDir();
        if (!Directory.Exists(stateDir))
        {
            return 0;
        }

        var cutoff = DateTime.UtcNow.AddDays(-maxAgeDays);
        var deleted = 0;
        foreach (var file in Directory.EnumerateFiles(stateDir, "session-*.json"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                    deleted++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
        }
        return deleted;
    }

    public static void AtomicWriteText(string targetPath, string content)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = Path.Combine(
            dir ?? ".",
            $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            File.WriteAllText(tmpPath, content);
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
                // Ignore cleanup errors.
            }
            throw;
        }
    }

    private static bool? ParseBool(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return value.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => null,
        };
    }
}
