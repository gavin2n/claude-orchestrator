using System.Text.Json.Serialization;

namespace ClaudeOrch.Models;

public sealed class OrchestratorConfig
{
    [JsonPropertyName("max_failures")]
    public int MaxFailures { get; set; } = 2;

    [JsonPropertyName("verify_timeout_sec")]
    public int VerifyTimeoutSec { get; set; } = 120;

    [JsonPropertyName("enforce_main_readonly")]
    public bool EnforceMainReadonly { get; set; } = true;

    [JsonPropertyName("planner_model")]
    public string PlannerModel { get; set; } = "opus";

    [JsonPropertyName("executor_model")]
    public string ExecutorModel { get; set; } = "sonnet";

    [JsonPropertyName("reviewer_model")]
    public string ReviewerModel { get; set; } = "opus";

    [JsonPropertyName("effort")]
    public string? Effort { get; set; } = "high";

    [JsonPropertyName("executor_max_turns")]
    public int ExecutorMaxTurns { get; set; } = 30;

    [JsonPropertyName("max_replans")]
    public int MaxReplans { get; set; } = 3;

    [JsonPropertyName("preset")]
    public string Preset { get; set; } = "claude-sub";

    public OrchestratorConfig Clone() => new()
    {
        MaxFailures = MaxFailures,
        VerifyTimeoutSec = VerifyTimeoutSec,
        EnforceMainReadonly = EnforceMainReadonly,
        PlannerModel = PlannerModel,
        ExecutorModel = ExecutorModel,
        ReviewerModel = ReviewerModel,
        Effort = Effort,
        ExecutorMaxTurns = ExecutorMaxTurns,
        MaxReplans = MaxReplans,
        Preset = Preset,
    };
}
