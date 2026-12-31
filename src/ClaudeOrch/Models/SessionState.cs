using System.Text.Json.Serialization;

namespace ClaudeOrch.Models;

public sealed class SessionState
{
    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = "default";

    [JsonPropertyName("active")]
    public bool Active { get; set; }

    [JsonPropertyName("sticky")]
    public bool Sticky { get; set; }

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "idle";

    [JsonPropertyName("task")]
    public string Task { get; set; } = string.Empty;

    [JsonPropertyName("verify_cmd")]
    public string VerifyCmd { get; set; } = string.Empty;

    [JsonPropertyName("max_failures")]
    public int MaxFailures { get; set; } = 2;

    [JsonPropertyName("replan_count")]
    public int ReplanCount { get; set; }

    [JsonPropertyName("max_replans")]
    public int MaxReplans { get; set; } = 3;

    [JsonPropertyName("executors")]
    public Dictionary<string, ExecutorState> Executors { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("last_executor_id")]
    public string LastExecutorId { get; set; } = string.Empty;

    [JsonPropertyName("created_at")]
    public double CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public double UpdatedAt { get; set; }
}

public sealed class ExecutorState
{
    [JsonPropertyName("agent_id")]
    public string AgentId { get; set; } = "default";

    [JsonPropertyName("consecutive_failures")]
    public int ConsecutiveFailures { get; set; }

    [JsonPropertyName("total_failures")]
    public int TotalFailures { get; set; }

    [JsonPropertyName("tripped")]
    public bool Tripped { get; set; }

    [JsonPropertyName("edits_since_verify")]
    public int EditsSinceVerify { get; set; }

    [JsonPropertyName("last_verify_passed")]
    public bool LastVerifyPassed { get; set; }

    [JsonPropertyName("last_verify_cmd")]
    public string LastVerifyCmd { get; set; } = string.Empty;

    [JsonPropertyName("failures")]
    public List<FailureRecord> Failures { get; set; } = new();

    [JsonPropertyName("started_at")]
    public double StartedAt { get; set; }
}

public sealed class FailureRecord
{
    [JsonPropertyName("ts")]
    public double Ts { get; set; }

    [JsonPropertyName("command")]
    public string Command { get; set; } = string.Empty;

    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;
}

public sealed class PlanOutput
{
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "plan";

    [JsonPropertyName("direct_answer")]
    public string DirectAnswer { get; set; } = string.Empty;

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = string.Empty;

    [JsonPropertyName("files")]
    public List<string> Files { get; set; } = new();

    [JsonPropertyName("steps")]
    public List<string> Steps { get; set; } = new();

    [JsonPropertyName("verify_cmd")]
    public string VerifyCmd { get; set; } = string.Empty;

    [JsonPropertyName("pitfalls")]
    public List<string> Pitfalls { get; set; } = new();

    [JsonPropertyName("replan_triggers")]
    public List<string> ReplanTriggers { get; set; } = new();
}

public sealed class ReviewOutput
{
    [JsonPropertyName("verdict")]
    public string Verdict { get; set; } = "PASS";

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = string.Empty;

    [JsonPropertyName("findings")]
    public List<string> Findings { get; set; } = new();
}
