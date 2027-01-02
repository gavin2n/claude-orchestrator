using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeOrch.Models;

namespace ClaudeOrch.Core;

public sealed record WorkerExecResult(
    bool Ok,
    bool Unavailable,
    string Text,
    string SessionId,
    double CostUsd,
    string Error,
    int Turns,
    double DurationSec = 0,
    string Model = "");

public sealed class OpenAiWorkerSession
{
    private readonly List<JsonObject> _messages;
    private readonly WorkerTier _tier;
    private readonly string _cwd;
    private readonly bool _verbose;

    public OpenAiWorkerSession(WorkerTier tier, string cwd, bool verbose)
    {
        _tier = tier;
        _cwd = Path.GetFullPath(cwd);
        _verbose = verbose;
        _messages = new List<JsonObject>
        {
            new()
            {
                ["role"] = "system",
                ["content"] = OpenAiWorker.LeanSystemPrompt,
            },
        };
    }

    public WorkerExecResult Send(string userPrompt)
    {
        _messages.Add(new JsonObject
        {
            ["role"] = "user",
            ["content"] = userPrompt,
        });
        return OpenAiWorker.RunConversation(_tier, _messages, _cwd, _verbose);
    }
}

public static class OpenAiWorker
{
    internal const string LeanSystemPrompt =
        "You are a concise, precise code-editing worker. Use the provided tools to read only the files you need, " +
        "apply minimal exact edits matching the task/plan, and stop immediately with a short summary once edits are done. " +
        "Do not refactor unrelated code or invent extra features. The external harness runs verification tests after you finish.";

    private static readonly Regex ThinkBlockRegex = new(
        @"<think>.*?</think>\s*",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".vs", "__pycache__", ".pytest_cache",
    };

    private static readonly JsonArray ToolDefinitions = BuildToolDefinitions();

    public static WorkerExecResult Execute(WorkerTier tier, string prompt, string cwd, bool verbose)
    {
        var session = new OpenAiWorkerSession(tier, cwd, verbose);
        return session.Send(prompt);
    }

    internal static WorkerExecResult RunConversation(
        WorkerTier tier,
        List<JsonObject> messages,
        string fullCwd,
        bool verbose)
    {
        var endpoint = NormalizeEndpoint(tier.BaseUrl);
        if (string.IsNullOrEmpty(endpoint))
        {
            return new WorkerExecResult(false, Unavailable: true, string.Empty, string.Empty, 0, "base_url is empty", 0);
        }

        var apiKey = ResolveApiKey(tier, out var keyError);
        if (keyError is not null)
        {
            return new WorkerExecResult(false, Unavailable: true, string.Empty, string.Empty, 0, keyError, 0);
        }

        var maxTurns = tier.MaxTurns > 0 ? tier.MaxTurns : 20;
        var timeoutSec = tier.TimeoutSec > 0 ? tier.TimeoutSec : 180;
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSec) };
        if (!string.IsNullOrEmpty(apiKey))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        long totalPromptTokens = 0;
        long totalCompletionTokens = 0;
        var lastText = string.Empty;

        for (var turn = 1; turn <= maxTurns; turn++)
        {
            var body = new JsonObject
            {
                ["model"] = tier.Model,
                ["messages"] = CloneMessages(messages),
                ["tools"] = ToolDefinitions.DeepClone(),
                ["tool_choice"] = "auto",
                ["temperature"] = 0.0,
            };

            string respBody;
            HttpStatusCode statusCode;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                using var resp = client.Send(req);
                statusCode = resp.StatusCode;
                using var sr = new StreamReader(resp.Content.ReadAsStream(), Encoding.UTF8);
                respBody = sr.ReadToEnd();
            }
            catch (HttpRequestException ex)
            {
                return new WorkerExecResult(false, Unavailable: true, string.Empty, string.Empty, ComputeCost(tier, totalPromptTokens, totalCompletionTokens), $"unreachable: {ex.Message}", turn);
            }
            catch (TaskCanceledException)
            {
                return new WorkerExecResult(false, Unavailable: true, string.Empty, string.Empty, ComputeCost(tier, totalPromptTokens, totalCompletionTokens), $"timeout after {timeoutSec}s", turn);
            }
            catch (Exception ex)
            {
                return new WorkerExecResult(false, Unavailable: true, string.Empty, string.Empty, ComputeCost(tier, totalPromptTokens, totalCompletionTokens), ex.Message, turn);
            }

            if ((int)statusCode is 502 or 503 or 504)
            {
                return new WorkerExecResult(false, Unavailable: true, string.Empty, string.Empty, ComputeCost(tier, totalPromptTokens, totalCompletionTokens), $"HTTP {(int)statusCode}", turn);
            }

            if (!IsSuccessStatusCode(statusCode))
            {
                return new WorkerExecResult(false, Unavailable: false, string.Empty, string.Empty, ComputeCost(tier, totalPromptTokens, totalCompletionTokens), $"HTTP {(int)statusCode}: {ProcessRunner.Truncate(respBody, 400)}", turn);
            }

            JsonObject? root;
            try
            {
                root = JsonNode.Parse(respBody) as JsonObject;
            }
            catch (JsonException ex)
            {
                return new WorkerExecResult(false, Unavailable: false, string.Empty, string.Empty, ComputeCost(tier, totalPromptTokens, totalCompletionTokens), $"invalid JSON response: {ex.Message}", turn);
            }

            if (root?["usage"] is JsonObject usage)
            {
                totalPromptTokens += GetLong(usage, "prompt_tokens");
                totalCompletionTokens += GetLong(usage, "completion_tokens");
            }

            var message = (root?["choices"] as JsonArray)?[0]?["message"] as JsonObject;
            if (message is null)
            {
                return new WorkerExecResult(false, Unavailable: false, string.Empty, string.Empty, ComputeCost(tier, totalPromptTokens, totalCompletionTokens), "missing choices[0].message", turn);
            }

            var content = message["content"] is JsonValue cv && cv.TryGetValue<string>(out var cs) ? cs : string.Empty;
            var toolCalls = message["tool_calls"] as JsonArray;
            if (string.IsNullOrWhiteSpace(content) && (toolCalls is null || toolCalls.Count == 0))
            {
                var reasoning = message["reasoning_content"] is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs : string.Empty;
                if (!string.IsNullOrWhiteSpace(reasoning))
                {
                    content = reasoning;
                }
            }

            // Sanitize assistant message before echoing back so llama-server/basalt never reject reasoning_content fields.
            var cleanAssistant = new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = content ?? string.Empty,
            };
            if (toolCalls is not null && toolCalls.Count > 0)
            {
                cleanAssistant["tool_calls"] = toolCalls.DeepClone();
            }
            messages.Add(cleanAssistant);

            if (!string.IsNullOrWhiteSpace(content))
            {
                lastText = StripThinkBlocks(content);
            }

            if (toolCalls is null || toolCalls.Count == 0)
            {
                var cost = ComputeCost(tier, totalPromptTokens, totalCompletionTokens);
                if (verbose)
                {
                    Console.Error.WriteLine($"[ORCH] openai({tier.Name}) done in {turn} turn(s), tokens={totalPromptTokens}+{totalCompletionTokens}, cost=${cost:F4}");
                }
                return new WorkerExecResult(true, Unavailable: false, lastText, $"openai-{tier.Name}", cost, string.Empty, turn);
            }

            foreach (var tcNode in toolCalls)
            {
                if (tcNode is not JsonObject tc)
                {
                    continue;
                }
                var callId = tc["id"]?.GetValue<string>() ?? $"call_{turn}";
                var fn = tc["function"] as JsonObject;
                var fnName = fn?["name"]?.GetValue<string>() ?? string.Empty;
                var fnArgsNode = fn?["arguments"];
                var fnArgsRaw = fnArgsNode switch
                {
                    JsonValue jv when jv.TryGetValue<string>(out var s) => s,
                    JsonObject jo => jo.ToJsonString(),
                    _ => "{}",
                };

                if (verbose)
                {
                    Console.Error.WriteLine($"[ORCH] openai({tier.Name}) tool: {fnName}");
                }

                var toolResult = ExecuteTool(fnName, fnArgsRaw, fullCwd);
                messages.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = callId,
                    ["content"] = toolResult,
                });
            }
        }

        return new WorkerExecResult(
            true,
            Unavailable: false,
            string.IsNullOrWhiteSpace(lastText) ? $"Reached max turns ({maxTurns})." : lastText,
            $"openai-{tier.Name}",
            ComputeCost(tier, totalPromptTokens, totalCompletionTokens),
            string.Empty,
            maxTurns);
    }

    private static string ExecuteTool(string name, string argsRaw, string fullCwd)
    {
        JsonObject args;
        try
        {
            args = (JsonNode.Parse(argsRaw) as JsonObject) ?? new JsonObject();
        }
        catch (JsonException ex)
        {
            return $"ERROR: Invalid JSON arguments: {ex.Message}";
        }

        return name switch
        {
            "list_files" => ToolListFiles(args, fullCwd),
            "read_file" => ToolReadFile(args, fullCwd),
            "edit_file" => ToolEditFile(args, fullCwd),
            "write_file" => ToolWriteFile(args, fullCwd),
            _ => $"ERROR: Unknown tool '{name}'.",
        };
    }

    private static string ToolListFiles(JsonObject args, string fullCwd)
    {
        var subdir = GetStr(args, "subdir");
        var root = string.IsNullOrWhiteSpace(subdir) ? fullCwd : ResolveSafePath(fullCwd, subdir, out var err);
        if (root is null)
        {
            return "ERROR: Path escapes repository root.";
        }
        if (!Directory.Exists(root))
        {
            return $"ERROR: Directory not found: {subdir}";
        }

        var results = new List<string>();
        CollectFiles(root, fullCwd, results, maxFiles: 200);
        return results.Count == 0 ? "(no files)" : string.Join("\n", results);
    }

    private static void CollectFiles(string dir, string fullCwd, List<string> results, int maxFiles)
    {
        if (results.Count >= maxFiles)
        {
            return;
        }
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (results.Count >= maxFiles)
            {
                return;
            }
            var name = Path.GetFileName(entry);
            if (Directory.Exists(entry))
            {
                if (IgnoredDirs.Contains(name))
                {
                    continue;
                }
                CollectFiles(entry, fullCwd, results, maxFiles);
            }
            else
            {
                results.Add(Path.GetRelativePath(fullCwd, entry).Replace('\\', '/'));
            }
        }
    }

    private static string ToolReadFile(JsonObject args, string fullCwd)
    {
        var rel = GetStr(args, "path");
        var full = ResolveSafePath(fullCwd, rel, out var err);
        if (full is null)
        {
            return $"ERROR: {err}";
        }
        if (!File.Exists(full))
        {
            return $"ERROR: File not found: {rel}";
        }

        var lines = File.ReadAllLines(full);
        var start = Math.Max(1, GetInt(args, "start_line", 1));
        var end = Math.Min(lines.Length, GetInt(args, "end_line", start + 399));
        if (end - start >= 400)
        {
            end = start + 399;
        }

        var sb = new StringBuilder();
        for (var i = start; i <= end; i++)
        {
            sb.AppendLine($"{i}: {lines[i - 1]}");
        }
        if (end < lines.Length)
        {
            sb.AppendLine($"... ({lines.Length - end} more lines)");
        }
        return sb.ToString();
    }

    private static string ToolEditFile(JsonObject args, string fullCwd)
    {
        var rel = GetStr(args, "path");
        var oldText = GetStr(args, "old_text");
        var newText = GetStr(args, "new_text");
        if (string.IsNullOrEmpty(oldText))
        {
            return "ERROR: old_text must not be empty.";
        }

        var full = ResolveSafePath(fullCwd, rel, out var err);
        if (full is null)
        {
            return $"ERROR: {err}";
        }
        if (!File.Exists(full))
        {
            return $"ERROR: File not found: {rel}";
        }

        var original = File.ReadAllText(full);
        var content = original;
        var search = oldText;
        var replace = newText;

        var firstIdx = content.IndexOf(search, StringComparison.Ordinal);
        if (firstIdx < 0 && original.Contains("\r\n", StringComparison.Ordinal))
        {
            search = oldText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
            replace = newText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
            firstIdx = content.IndexOf(search, StringComparison.Ordinal);
        }

        if (firstIdx < 0)
        {
            return $"ERROR: old_text not found in {rel}. Read the file carefully and provide an exact match.";
        }
        if (content.IndexOf(search, firstIdx + search.Length, StringComparison.Ordinal) >= 0)
        {
            return $"ERROR: old_text matches multiple locations in {rel}. Include more surrounding context.";
        }

        var updated = string.Concat(content.AsSpan(0, firstIdx), replace, content.AsSpan(firstIdx + search.Length));
        File.WriteAllText(full, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return $"OK: Updated {rel}.";
    }

    private static string ToolWriteFile(JsonObject args, string fullCwd)
    {
        var rel = GetStr(args, "path");
        var content = GetStr(args, "content");
        var full = ResolveSafePath(fullCwd, rel, out var err);
        if (full is null)
        {
            return $"ERROR: {err}";
        }

        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return $"OK: Wrote {rel} ({content.Length} chars).";
    }

    private static string? ResolveSafePath(string fullCwd, string relPath, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(relPath))
        {
            error = "path is required.";
            return null;
        }
        if (Path.IsPathRooted(relPath))
        {
            error = $"absolute paths are not allowed: {relPath}";
            return null;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullCwd));
        var candidate = Path.GetFullPath(Path.Combine(root, relPath));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, comparison) &&
            !string.Equals(candidate, root, comparison))
        {
            error = $"path escapes repository root: {relPath}";
            return null;
        }
        return candidate;
    }

    private static string NormalizeEndpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return string.Empty;
        }
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed + "/chat/completions";
        }
        return trimmed + "/v1/chat/completions";
    }

    private static string? ResolveApiKey(WorkerTier tier, out string? error)
    {
        error = null;
        if (!string.IsNullOrWhiteSpace(tier.ApiKeyEnv))
        {
            var envVal = Environment.GetEnvironmentVariable(tier.ApiKeyEnv);
            if (!string.IsNullOrWhiteSpace(envVal))
            {
                return envVal.Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(tier.ApiKeyFile))
        {
            var expanded = StateStore.ExpandHome(tier.ApiKeyFile.Trim());
            if (File.Exists(expanded))
            {
                var firstLine = File.ReadLines(expanded).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
                if (!string.IsNullOrWhiteSpace(firstLine))
                {
                    return firstLine.Trim();
                }
            }
        }

        // Non-loopback endpoints with a configured ApiKeyEnv require a key.
        if (!string.IsNullOrWhiteSpace(tier.ApiKeyEnv) && !IsLocalUrl(tier.BaseUrl))
        {
            error = $"API key env '{tier.ApiKeyEnv}' is not set";
        }
        return null;
    }

    private static bool IsLocalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }
        return uri.IsLoopback ||
               string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.StartsWith("127.", StringComparison.Ordinal) ||
               uri.Host.StartsWith("192.168.", StringComparison.Ordinal) ||
               uri.Host.StartsWith("10.", StringComparison.Ordinal);
    }

    private static bool IsSuccessStatusCode(HttpStatusCode code)
        => (int)code is >= 200 and <= 299;

    private static double ComputeCost(WorkerTier tier, long promptTokens, long completionTokens)
        => (promptTokens * tier.CostPer1MInput + completionTokens * tier.CostPer1MOutput) / 1_000_000.0;

    private static string StripThinkBlocks(string text)
        => ThinkBlockRegex.Replace(text, string.Empty).Trim();

    private static JsonArray CloneMessages(List<JsonObject> messages)
    {
        var arr = new JsonArray();
        foreach (var msg in messages)
        {
            arr.Add(msg.DeepClone());
        }
        return arr;
    }

    private static string GetStr(JsonObject obj, string key)
        => obj.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<string>(out var s)
            ? s
            : string.Empty;

    private static int GetInt(JsonObject obj, string key, int fallback)
        => obj.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<int>(out var i)
            ? i
            : fallback;

    private static long GetLong(JsonObject obj, string key)
        => obj.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<long>(out var l)
            ? l
            : 0;

    private static JsonArray BuildToolDefinitions() => new()
    {
        MakeTool("list_files", "List files in the repository.", new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["subdir"] = new JsonObject { ["type"] = "string", ["description"] = "Optional subdirectory relative to repo root." },
            },
        }),
        MakeTool("read_file", "Read lines from a file inside the repository.", new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Relative file path." },
                ["start_line"] = new JsonObject { ["type"] = "integer", ["description"] = "1-based start line." },
                ["end_line"] = new JsonObject { ["type"] = "integer", ["description"] = "1-based end line (max 400 lines)." },
            },
            ["required"] = new JsonArray { "path" },
        }),
        MakeTool("edit_file", "Replace an exact unique substring inside a file.", new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Relative file path." },
                ["old_text"] = new JsonObject { ["type"] = "string", ["description"] = "Exact existing text to replace." },
                ["new_text"] = new JsonObject { ["type"] = "string", ["description"] = "Replacement text." },
            },
            ["required"] = new JsonArray { "path", "old_text", "new_text" },
        }),
        MakeTool("write_file", "Create or overwrite a file inside the repository.", new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Relative file path." },
                ["content"] = new JsonObject { ["type"] = "string", ["description"] = "Full file content." },
            },
            ["required"] = new JsonArray { "path", "content" },
        }),
    };

    private static JsonObject MakeTool(string name, string description, JsonObject parameters) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["parameters"] = parameters,
        },
    };
}
