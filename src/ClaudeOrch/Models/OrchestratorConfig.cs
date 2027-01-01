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

    [JsonPropertyName("plan_effort")]
    public string? PlanEffort { get; set; } = "medium";

    [JsonPropertyName("replan_effort")]
    public string? ReplanEffort { get; set; } = "high";

    [JsonPropertyName("review_effort")]
    public string? ReviewEffort { get; set; } = "medium";

    [JsonPropertyName("strategy")]
    public string Strategy { get; set; } = "plan-first";

    [JsonPropertyName("review_mode")]
    public string ReviewMode { get; set; } = "always";

    [JsonPropertyName("lean_mode")]
    public bool LeanMode { get; set; } = true;

    [JsonPropertyName("default_profile")]
    public string DefaultProfile { get; set; } = string.Empty;

    [JsonPropertyName("profiles")]
    public Dictionary<string, EscalationProfile> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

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
        PlanEffort = PlanEffort,
        ReplanEffort = ReplanEffort,
        ReviewEffort = ReviewEffort,
        Strategy = Strategy,
        ReviewMode = ReviewMode,
        LeanMode = LeanMode,
        DefaultProfile = DefaultProfile,
        Profiles = Profiles.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.OrdinalIgnoreCase),
        ExecutorMaxTurns = ExecutorMaxTurns,
        MaxReplans = MaxReplans,
        Preset = Preset,
    };
}

public sealed class WorkerTier
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("provider")]
    public string Provider { get; set; } = "claude";

    [JsonPropertyName("model")]
    public string Model { get; set; } = "sonnet";

    [JsonPropertyName("base_url")]
    public string? BaseUrl { get; set; }

    [JsonPropertyName("api_key_env")]
    public string? ApiKeyEnv { get; set; }

    [JsonPropertyName("api_key_file")]
    public string? ApiKeyFile { get; set; }

    [JsonPropertyName("effort")]
    public string? Effort { get; set; }

    [JsonPropertyName("max_turns")]
    public int MaxTurns { get; set; } = 20;

    [JsonPropertyName("max_failures")]
    public int MaxFailures { get; set; } = 1;

    [JsonPropertyName("timeout_sec")]
    public int TimeoutSec { get; set; } = 420;

    [JsonPropertyName("disable_betas")]
    public bool DisableBetas { get; set; }

    [JsonPropertyName("cost_per_1m_input")]
    public double CostPer1MInput { get; set; }

    [JsonPropertyName("cost_per_1m_output")]
    public double CostPer1MOutput { get; set; }

    public WorkerTier Clone() => new()
    {
        Name = Name,
        Provider = Provider,
        Model = Model,
        BaseUrl = BaseUrl,
        ApiKeyEnv = ApiKeyEnv,
        ApiKeyFile = ApiKeyFile,
        Effort = Effort,
        MaxTurns = MaxTurns,
        MaxFailures = MaxFailures,
        TimeoutSec = TimeoutSec,
        DisableBetas = DisableBetas,
        CostPer1MInput = CostPer1MInput,
        CostPer1MOutput = CostPer1MOutput,
    };
}

public sealed class EscalationProfile
{
    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("strategy")]
    public string Strategy { get; set; } = "plan-first";

    [JsonPropertyName("review_mode")]
    public string ReviewMode { get; set; } = "always";

    [JsonPropertyName("triage_model")]
    public string? TriageModel { get; set; }

    [JsonPropertyName("planner_model")]
    public string? PlannerModel { get; set; }

    [JsonPropertyName("reviewer_model")]
    public string? ReviewerModel { get; set; }

    [JsonPropertyName("plan_effort")]
    public string? PlanEffort { get; set; }

    [JsonPropertyName("replan_effort")]
    public string? ReplanEffort { get; set; }

    [JsonPropertyName("review_effort")]
    public string? ReviewEffort { get; set; }

    [JsonPropertyName("workers")]
    public List<WorkerTier> Workers { get; set; } = new();

    public EscalationProfile Clone() => new()
    {
        Description = Description,
        Strategy = Strategy,
        ReviewMode = ReviewMode,
        TriageModel = TriageModel,
        PlannerModel = PlannerModel,
        ReviewerModel = ReviewerModel,
        PlanEffort = PlanEffort,
        ReplanEffort = ReplanEffort,
        ReviewEffort = ReviewEffort,
        Workers = Workers.Select(w => w.Clone()).ToList(),
    };
}
