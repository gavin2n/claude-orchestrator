using System.Text.Json.Nodes;

namespace ClaudeOrch.Models;

public static class HookPayloads
{
    public static string GetString(JsonObject obj, string propertyName)
    {
        if (obj.TryGetPropertyValue(propertyName, out var node) && node is JsonValue val)
        {
            if (val.TryGetValue<string>(out var s))
            {
                return s;
            }
            return val.ToJsonString().Trim('"');
        }
        return string.Empty;
    }

    public static bool GetBool(JsonObject obj, string propertyName)
    {
        if (obj.TryGetPropertyValue(propertyName, out var node) && node is JsonValue val)
        {
            if (val.TryGetValue<bool>(out var b))
            {
                return b;
            }
        }
        return false;
    }

    public static string GetNestedString(JsonObject obj, string parentName, params string[] candidateKeys)
    {
        if (obj.TryGetPropertyValue(parentName, out var parent) && parent is JsonObject parentObj)
        {
            foreach (var key in candidateKeys)
            {
                var val = GetString(parentObj, key);
                if (!string.IsNullOrEmpty(val))
                {
                    return val;
                }
            }
        }
        return string.Empty;
    }

    public static JsonObject PreToolUseDeny(string reason) => new()
    {
        ["hookSpecificOutput"] = new JsonObject
        {
            ["hookEventName"] = "PreToolUse",
            ["permissionDecision"] = "deny",
            ["permissionDecisionReason"] = reason,
        },
    };

    public static JsonObject AdditionalContext(string eventName, string text) => new()
    {
        ["hookSpecificOutput"] = new JsonObject
        {
            ["hookEventName"] = eventName,
            ["additionalContext"] = text,
        },
    };

    public static JsonObject StopBlock(string reason) => new()
    {
        ["decision"] = "block",
        ["reason"] = reason,
    };
}
