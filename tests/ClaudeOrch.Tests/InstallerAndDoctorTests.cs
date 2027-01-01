using System.Text.Json.Nodes;
using ClaudeOrch.Core;
using Xunit;

namespace ClaudeOrch.Tests;

[Collection("EnvSensitive")]
public sealed class InstallerAndDoctorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _claudeDir;
    private readonly string _stateDir;
    private readonly string _exePath;
    private readonly string? _prevState;
    private readonly string? _prevBedrock;
    private readonly string? _prevBaseUrl;

    public InstallerAndDoctorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"orch-install-test-{Guid.NewGuid():N}");
        _claudeDir = Path.Combine(_tempDir, ".claude");
        _stateDir = Path.Combine(_tempDir, "state");
        Directory.CreateDirectory(_claudeDir);
        Directory.CreateDirectory(_stateDir);

        _prevState = Environment.GetEnvironmentVariable("CLAUDE_ORCH_STATE_DIR");
        _prevBedrock = Environment.GetEnvironmentVariable("CLAUDE_CODE_USE_BEDROCK");
        _prevBaseUrl = Environment.GetEnvironmentVariable("ANTHROPIC_BASE_URL");
        Environment.SetEnvironmentVariable("CLAUDE_ORCH_STATE_DIR", _stateDir);

        var binName = OperatingSystem.IsWindows() ? "claude-orch.exe" : "claude-orch";
        _exePath = Path.Combine(AppContext.BaseDirectory, binName);
        Assert.True(File.Exists(_exePath), $"Expected compiled binary at {_exePath}");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CLAUDE_ORCH_STATE_DIR", _prevState);
        Environment.SetEnvironmentVariable("CLAUDE_CODE_USE_BEDROCK", _prevBedrock);
        Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", _prevBaseUrl);
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Fact]
    public void Install_IsIdempotent_PreservesExistingHooks_AndUninstallCleansUp()
    {
        var settingsPath = Path.Combine(_claudeDir, "settings.json");
        var existingSettings = new JsonObject
        {
            ["theme"] = "dark",
            ["hooks"] = new JsonObject
            {
                ["PreToolUse"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["matcher"] = "Write",
                        ["hooks"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["type"] = "command",
                                ["command"] = "/usr/bin/custom-guard.sh",
                            },
                        },
                    },
                },
            },
        };
        File.WriteAllText(settingsPath, existingSettings.ToJsonString());

        // First install
        var r1 = ProcessRunner.RunProcess(_exePath, new[] { "install", "--target-dir", _claudeDir, "--bin-path", _exePath }, _tempDir);
        Assert.Equal(0, r1.ExitCode);

        // Second install (idempotent)
        var r2 = ProcessRunner.RunProcess(_exePath, new[] { "install", "--target-dir", _claudeDir, "--bin-path", _exePath }, _tempDir);
        Assert.Equal(0, r2.ExitCode);

        // Verify backup created, user hook preserved, and no duplicate orchestrator hooks
        Assert.NotEmpty(Directory.GetFiles(_claudeDir, "settings.json.bak.*"));
        var parsed = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
        Assert.Equal("dark", parsed["theme"]?.GetValue<string>());

        var preGroups = parsed["hooks"]!["PreToolUse"]!.AsArray();
        Assert.Equal(2, preGroups.Count); // 1 user hook + 1 claude-orch hook
        var orchPreGroup = preGroups[1]!.AsObject();
        Assert.Contains("PowerShell", orchPreGroup["matcher"]!.GetValue<string>());
        var orchHookCmd = orchPreGroup["hooks"]![0]!["command"]!.GetValue<string>();
        if (OperatingSystem.IsWindows() && !_exePath.Contains(' '))
        {
            Assert.False(orchHookCmd.StartsWith('"'), $"Expected unquoted PowerShell-safe hook command, got: {orchHookCmd}");
        }

        // Verify all rendered agent/skill files exist with tiered efforts
        var plannerText = File.ReadAllText(Path.Combine(_claudeDir, "agents", "orch-planner.md"));
        var reviewerText = File.ReadAllText(Path.Combine(_claudeDir, "agents", "orch-reviewer.md"));
        Assert.Contains("effort: medium", plannerText);
        Assert.Contains("effort: medium", reviewerText);
        Assert.True(File.Exists(Path.Combine(_claudeDir, "agents", "orch-executor.md")));
        Assert.True(File.Exists(Path.Combine(_claudeDir, "skills", "orch", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(_claudeDir, "skills", "orch-off", "SKILL.md")));

        // Verify re-install preserves custom default_profile and profiles in config.json
        var cfgPath = Path.Combine(_claudeDir, "orchestrator", "config.json");
        var cfgJson = JsonNode.Parse(File.ReadAllText(cfgPath))!.AsObject();
        cfgJson["default_profile"] = "local-custom";
        cfgJson["profiles"] = new JsonObject
        {
            ["local-custom"] = new JsonObject
            {
                ["strategy"] = "adaptive",
                ["review_mode"] = "auto",
            },
        };
        File.WriteAllText(cfgPath, cfgJson.ToJsonString());
        var r3 = ProcessRunner.RunProcess(_exePath, new[] { "install", "--target-dir", _claudeDir, "--bin-path", _exePath }, _tempDir);
        Assert.Equal(0, r3.ExitCode);
        var cfgAfter = JsonNode.Parse(File.ReadAllText(cfgPath))!.AsObject();
        Assert.Equal("local-custom", cfgAfter["default_profile"]?.GetValue<string>());
        Assert.NotNull(cfgAfter["profiles"]?["local-custom"]);

        // Verify doctor passes and does not leak smoke-test events into logs
        var doctor = ProcessRunner.RunProcess(_exePath, new[] { "ctl", "doctor", "--claude-dir", _claudeDir }, _tempDir);
        Assert.Equal(0, doctor.ExitCode);
        Assert.Contains("Doctor check passed.", doctor.StdOut);
        Assert.False(File.Exists(Path.Combine(_tempDir, "logs", "events.jsonl")));

        // Uninstall preserves custom hook and theme, removes orchestrator files
        var un = ProcessRunner.RunProcess(_exePath, new[] { "uninstall", "--target-dir", _claudeDir }, _tempDir);
        Assert.Equal(0, un.ExitCode);
        Assert.False(File.Exists(Path.Combine(_claudeDir, "agents", "orch-planner.md")));
        Assert.False(Directory.Exists(Path.Combine(_claudeDir, "skills", "orch")));
        Assert.False(Directory.Exists(Path.Combine(_claudeDir, "skills", "orch-off")));
        Assert.False(Directory.Exists(Path.Combine(_claudeDir, "orchestrator")));

        var after = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
        Assert.Equal("dark", after["theme"]?.GetValue<string>());
        Assert.Single(after["hooks"]!["PreToolUse"]!.AsArray());
        Assert.Equal("/usr/bin/custom-guard.sh", after["hooks"]!["PreToolUse"]![0]!["hooks"]![0]!["command"]?.GetValue<string>());
    }

    [Fact]
    public void Install_LitellmPreset_OmitsEffort_AndBedrockCustomModels()
    {
        var r1 = ProcessRunner.RunProcess(
            _exePath,
            new[]
            {
                "install",
                "--target-dir", _claudeDir,
                "--preset", "litellm",
                "--planner-model", "us.anthropic.claude-opus-5-6",
                "--executor-model", "us.anthropic.claude-sonnet-5-6",
                "--reviewer-model", "us.anthropic.claude-opus-5-6",
                "--bin-path", _exePath,
            },
            _tempDir);
        Assert.Equal(0, r1.ExitCode);

        var plannerMd = File.ReadAllText(Path.Combine(_claudeDir, "agents", "orch-planner.md"));
        Assert.Contains("model: us.anthropic.claude-opus-5-6", plannerMd);
        Assert.DoesNotContain("effort:", plannerMd);
        var reviewerMd = File.ReadAllText(Path.Combine(_claudeDir, "agents", "orch-reviewer.md"));
        Assert.DoesNotContain("effort:", reviewerMd);

        var executorMd = File.ReadAllText(Path.Combine(_claudeDir, "agents", "orch-executor.md"));
        Assert.Contains("model: us.anthropic.claude-sonnet-5-6", executorMd);

        Environment.SetEnvironmentVariable("CLAUDE_CODE_USE_BEDROCK", "1");
        Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", null);
        var docBedrock = ProcessRunner.RunProcess(_exePath, new[] { "ctl", "doctor", "--claude-dir", _claudeDir }, _tempDir);
        Assert.Equal(0, docBedrock.ExitCode);
        Assert.Contains("Amazon Bedrock", docBedrock.StdOut);

        Environment.SetEnvironmentVariable("CLAUDE_CODE_USE_BEDROCK", null);
        Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", "https://litellm.example.com");
        var docLitellm = ProcessRunner.RunProcess(_exePath, new[] { "ctl", "doctor", "--claude-dir", _claudeDir }, _tempDir);
        Assert.Equal(0, docLitellm.ExitCode);
        Assert.Contains("LiteLLM", docLitellm.StdOut);
    }
}
