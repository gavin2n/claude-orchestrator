using System.Text.Json.Serialization;

namespace ClaudeOrch.Models;

public sealed class RunRecord
{
    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = string.Empty;

    [JsonPropertyName("cwd")]
    public string Cwd { get; set; } = string.Empty;

    [JsonPropertyName("task")]
    public string Task { get; set; } = string.Empty;

    [JsonPropertyName("profile")]
    public string Profile { get; set; } = string.Empty;

    [JsonPropertyName("strategy")]
    public string Strategy { get; set; } = string.Empty;

    [JsonPropertyName("review_mode")]
    public string ReviewMode { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("review_verdict")]
    public string ReviewVerdict { get; set; } = string.Empty;

    [JsonPropertyName("review_findings")]
    public List<string> ReviewFindings { get; set; } = new();

    [JsonPropertyName("replans")]
    public int Replans { get; set; }

    [JsonPropertyName("total_cost_usd")]
    public double TotalCostUsd { get; set; }

    [JsonPropertyName("duration_sec")]
    public double DurationSec { get; set; }

    [JsonPropertyName("worktree_branch")]
    public string WorktreeBranch { get; set; } = string.Empty;

    [JsonPropertyName("phases")]
    public List<PhaseRecord> Phases { get; set; } = new();
}

public sealed class PhaseRecord
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("effort")]
    public string Effort { get; set; } = string.Empty;

    [JsonPropertyName("cost_usd")]
    public double CostUsd { get; set; }

    [JsonPropertyName("duration_sec")]
    public double DurationSec { get; set; }

    [JsonPropertyName("turns")]
    public int Turns { get; set; }
}
