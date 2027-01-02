# claude-orchestrator

[![CI](https://github.com/gavin2n/claude-orchestrator/actions/workflows/ci.yml/badge.svg)](https://github.com/gavin2n/claude-orchestrator/actions/workflows/ci.yml)

A zero-NuGet-dependency **.NET 8 / C#** (`net8.0` with `RollForward=Major` for .NET 8/9/10) planner, executor, and adversarial reviewer harness for **Claude Code** across:

- **Claude subscription** (Claude Desktop Code tab, CLI, VS Code)
- **Amazon Bedrock** (`CLAUDE_CODE_USE_BEDROCK=1`)
- **LiteLLM / custom gateways** (`ANTHROPIC_BASE_URL`)

Works natively on **Windows, macOS, and Linux** — no Python, no `jq`, no `/advisor`, and no `--json-schema` beta headers required.

---

## How It Works

```text
  User Prompt (/orch <task>  or  claude-orch run "<task>")
          │
          ▼
  ┌──────────────────────────┐
  │  orch-planner (read-only)│◄──────────────────────────────┐
  │  Opus • Edit/Write locked│                               │
  │  Mutating Bash blocked   │                               │
  └───────────┬──────────────┘                               │
              │ MODE: ANSWER ──► reply & release lock        │
              │ MODE: PLAN (files, steps, VERIFY_CMD,        │
              │             REPLAN_TRIGGERS)                 │
              ▼                                              │
  ┌──────────────────────────┐                               │
  │  Executor tier(s)        │                               │
  │  (local / Haiku / Sonnet)│── fail 1/2 ──► retry/escalate │
  └───────────┬──────────────┘── fail 2/2 ──► CIRCUIT BREAKER│
              │                               LOCKED! ───────┘
              │ Deterministic verify (--fast-verify-cmd -> --verify-cmd)
              ▼
  ┌──────────────────────────┐
  │ orch-reviewer (read-only)│
  │ Opus • audits git diff   │── FAIL ──► replan w/ findings
  │ + Read/Grep/Glob checks  │
  └───────────┬──────────────┘
              │ PASS
              ▼
    checkpoint commit / summary + runs.jsonl
```

Everything ships in a single `claude-orch` executable with two complementary modes:

1. **Native Claude Code pack** (`claude-orch install`): embeds `orch-planner`, `orch-executor`, and `orch-reviewer` subagents, `/orch` and `/orch-off` skills, and `settings.json` lifecycle hooks (`UserPromptSubmit`, `SubagentStart`, `PreToolUse`, `PostToolUse`, `PostToolUseFailure`, `SubagentStop`, `SessionEnd`). All session state lives under `~/.claude/orchestrator/state` (never inside your repository).
2. **External headless & batch runners** (`claude-orch run` / `claude-orch batch`): wraps `claude -p --output-format stream-json --verbose` with zero hook dependency — works in CI, overnight batch runs, or locked-down enterprise laptops where IT sets `allowManagedHooksOnly: true`.

---

## Quickstart

### Prerequisites
- .NET SDK 8.0, 9.0, or 10.0 (`dotnet --version`)
- Claude Code CLI or Claude Desktop (Code tab)

### macOS / Linux
```bash
git clone https://github.com/gavin2n/claude-orchestrator.git
cd claude-orchestrator
./install.sh
```

### Windows (PowerShell)
```powershell
git clone https://github.com/gavin2n/claude-orchestrator.git
cd claude-orchestrator
.\install.ps1
# If scripts are blocked by PowerShell execution policy:
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

Restart Claude Code (or Desktop) and run:
```text
/orch add input validation to the signup endpoint and unit tests
```

Run diagnostics anytime:
```bash
~/.claude/orchestrator/bin/claude-orch ctl doctor
# Windows:
& "$env:USERPROFILE\.claude\orchestrator\bin\claude-orch.exe" ctl doctor
```

---

## Built-in Profiles

Select a profile with `--profile <name>` on `claude-orch run` or `claude-orch batch` (list all built-in + custom profiles with `claude-orch ctl profiles`).

| Profile | Strategy | Review | Worker Ladder | Default Efforts (plan/review/replan) | Best For |
| --- | --- | --- | --- | --- | --- |
| `balanced` | `plan-first` | `always` | `sonnet` | `medium` / `medium` / `high` | Everyday feature work & bug fixes |
| `thorough` | `plan-first` | `always` | `sonnet` | `high` / `high` / `high` | High-stakes, security, or hardware changes |
| `plan-cheap` | `plan-first` | `always` | `haiku` → `sonnet` | `medium` / `medium` / `high` | High quality with lower Claude quota usage |
| `plan-local` | `plan-first` | `always` | `local` ($0) → `sonnet` | `medium` / `medium` / `high` | Opus plan/review paired with local GPU worker |
| `pro-saver` | `adaptive` | `auto` | `haiku` → `sonnet` | `medium` / `low` / `high` | Stretching Claude Pro quota on simple tasks |
| `local-first` | `adaptive` | `auto` | `local` ($0) → `haiku` → `sonnet` | `medium` / `low` / `high` | Local-first execution with cloud escalation |
| `deepseek-first` | `adaptive` | `auto` | `deepseek` → `sonnet` | `medium` / `low` / `high` | DeepSeek API worker (`DEEPSEEK_API_KEY`) |
| `local-deepseek-claude` | `adaptive` | `auto` | `local` → `deepseek` → `sonnet` | `medium` / `low` / `high` | Full multi-tier cost ladder |

### Custom Profiles (`~/.claude/orchestrator/config.json`)
Add your own profiles under `"profiles"` (and optionally set `"default_profile"`). Re-running `install.sh` / `install.ps1` preserves custom profiles automatically.

```json
{
  "default_profile": "balanced",
  "profiles": {
    "my-local": {
      "description": "Local OpenAI-compatible worker with Opus plan/review",
      "strategy": "plan-first",
      "review_mode": "always",
      "planner_model": "opus",
      "reviewer_model": "opus",
      "plan_effort": "medium",
      "review_effort": "medium",
      "replan_effort": "high",
      "workers": [
        {
          "name": "local",
          "provider": "openai",
          "model": "qwen4-35b",
          "base_url": "http://127.0.0.1:8080/v1",
          "api_key_file": "/path/to/.api-key",
          "max_turns": 15,
          "max_failures": 1,
          "timeout_sec": 120
        },
        {
          "name": "sonnet",
          "provider": "claude",
          "model": "sonnet",
          "max_turns": 30,
          "max_failures": 2,
          "timeout_sec": 420
        }
      ]
    }
  }
}
```

---

## Provider Setup Guides

### 1. Claude Subscription (Desktop Code Tab / CLI / VS Code)
The default `claude-sub` preset uses the built-in `opus` and `sonnet` aliases with tiered effort (`plan=medium`, `review=medium`, `replan=high`):
```bash
./install.sh --preset claude-sub
```
In Claude Desktop's Code tab, `/orch` and hooks work automatically because the installer writes the **full absolute executable path** into `settings.json` and `SKILL.md` (no `PATH` assumptions).

### 2. Amazon Bedrock
Pin your org's Bedrock inference profile IDs in your shell (or pass explicit model IDs at install time):
```bash
export CLAUDE_CODE_USE_BEDROCK=1
export ANTHROPIC_DEFAULT_OPUS_MODEL="us.anthropic.claude-opus-5-6"
export ANTHROPIC_DEFAULT_SONNET_MODEL="us.anthropic.claude-sonnet-5-6"

./install.sh --preset bedrock
# Or override models directly in agent frontmatter:
./install.sh --preset bedrock \
  --planner-model "us.anthropic.claude-opus-5-6" \
  --executor-model "us.anthropic.claude-sonnet-5-6" \
  --reviewer-model "us.anthropic.claude-opus-5-6"
```

### 3. LiteLLM / Custom Gateways
The `litellm` preset automatically omits `effort:` from agent frontmatter (avoiding proxy rejection of beta effort fields). Set `CLAUDE_CODE_DISABLE_EXPERIMENTAL_BETAS=1` if your gateway strips experimental headers:
```bash
export ANTHROPIC_BASE_URL="https://litellm.corp.example.com"
export CLAUDE_CODE_DISABLE_EXPERIMENTAL_BETAS=1

./install.sh --preset litellm \
  --planner-model "opus" \
  --executor-model "sonnet" \
  --reviewer-model "opus"
```

---

## Usage

### Interactive (Mode 1 — Claude Code / Desktop Code tab)
- `/orch <task>` — single-task run (`plan=medium`, `review=medium`, `replan=high`; releases lock when done)
- `/orch --fast <task>` — skips upfront Opus planning and skips `orch-reviewer` on trivial verified non-test diffs (≤2 files, ≤40 lines, 0 replans); still escalates to `orch-planner` on the 2-strike circuit breaker
- `/orch --no-review <task>` — skips `orch-reviewer` after verification passes
- `/orch --sticky <task>` — keeps main-session read-only lock active across follow-up turns
- `/orch-off` (or `/orch off`) — immediately disables orchestrator mode and releases the lock

### Session Control, Profiles & Telemetry
```bash
claude-orch ctl status [--session ID] [--json]
claude-orch ctl doctor [--claude-dir PATH]
claude-orch ctl profiles
claude-orch ctl report [--json] [--last N] [--profile NAME]
claude-orch ctl set-plan --verify-cmd "dotnet test" [--replan]
claude-orch ctl off
```

Every real (non `--dry-run`) headless run appends a structured JSON line to `runs.jsonl` in the `logs` directory next to the state directory (default `~/.claude/orchestrator/logs/runs.jsonl`), capturing per-phase model/effort/cost/duration/turns, replans, reviewer verdict/findings, and `worktree_branch`. `claude-orch ctl report` prints pass rate, average/total cost, average duration, and replans grouped by profile plus recent runs.

### External Headless Runner (Mode 2 — CI or `allowManagedHooksOnly: true`)
```bash
claude-orch run "Refactor payment retries and add tests" \
  --cwd /path/to/repo \
  --profile balanced \
  --verify-cmd "dotnet test" \
  --max-failures 2 \
  --max-replans 3

# Dual-stage verification (fast loop gate before full test suite):
claude-orch run --profile plan-cheap \
  --fast-verify-cmd "dotnet build" \
  --verify-cmd "dotnet test" \
  "Fix the failing tests"

# Local OpenAI-compatible worker -> Sonnet -> Opus replan:
claude-orch run --profile plan-local \
  --local-url http://127.0.0.1:8080/v1 \
  --local-model qwen4-35b \
  --local-api-key-file /path/to/.api-key \
  --verify-cmd "dotnet test" \
  "Fix the failing tests"

# DeepSeek worker -> Sonnet -> Opus replan (uses DEEPSEEK_API_KEY):
claude-orch run --profile deepseek-first --verify-cmd "pytest -q" "Fix the failing tests"

# LiteLLM / Bedrock friendly flags:
claude-orch run --no-effort --full-prompt --planner-model opus --executor-model sonnet --dry-run "Investigate timeout bug"
```

Key runtime behaviors in `claude-orch run`:
- **Lean mode (default):** uses `--system-prompt`, `--strict-mcp-config`, `--disable-slash-commands`, minimal `--tools` per phase, free preflight `git ls-files` + verify output, and tiered efforts (`plan=medium`, `review=medium`, `replan=high`). Pass `--full-prompt` to opt out or `--review auto` / `--review never` to adjust review policy.
- **Reviewer rigor:** the reviewer always receives read-only `Read,Grep,Glob` tools and inspects both tracked diffs and untracked text files (up to 24 KB inline) to verify untouched callers, sibling operations, installed dependency contracts, failure/recovery paths, and backwards compatibility.
- **Live streaming progress:** parses `claude -p --output-format stream-json --verbose` line-by-line and prints `[ORCH] [<phase> <elapsed>s] <Tool> <target>` heartbeats to stderr. Reviewer findings are printed immediately on `FAIL`, before replanning.
- **Cold compact replan (default):** replans from `{task, previous plan, failures/findings, diffStat, diff}` without re-ingesting the full exploration transcript. Pass `--warm-replan` to `--resume` the planner session instead.
- **Dual-stage verification:** when `--fast-verify-cmd` is set, retries short-circuit on fast-check failure; the full `--verify-cmd` runs once the fast check passes and before review.
- **Windows & gateway compatibility:** intentionally avoids `--json-schema`, sends prompts over stdin with comma-joined `--disallowedTools` (avoiding 32 KB Windows CLI limits), and auto-discovers Claude Desktop's bundled `claude.exe` when `claude` isn't on `PATH`.

### Worktrees (default with an `origin` remote)

When `--cwd` is a git repo with an `origin` remote, `claude-orch run` and `claude-orch batch` create a fresh worktree branched from `origin/<default>` (after `git fetch origin --prune`; falls back to cached refs with a warning if offline). Your checkout and uncommitted edits are never touched. Without an `origin` remote (or outside git), it runs in place.

| Flag | Effect |
| --- | --- |
| `--in-place` / `--no-worktree` | Edit `--cwd` directly |
| `--worktree` | Create a worktree even without `origin` (from `HEAD`) |
| `--worktree-branch NAME` | Branch name (default `orch/<yyyyMMdd-HHmmss>-<slug>`) |
| `--base-ref REF` | Base ref (default `origin/HEAD`, `origin/main`, `origin/master`) |
| `--no-fetch` | Skip `git fetch origin --prune` |

- `ANSWERED`, `--dry-run`, or `DONE` with no changes: the temporary worktree and branch are removed automatically.
- `DONE` with changes: everything is committed on the worktree branch (using your git identity, or `claude-orch` if unset) and ready-to-run merge / PR / cleanup commands are printed. In-place runs never auto-commit.
- Failures keep the worktree intact for inspection.
- Worktrees live in `worktrees/` next to the state directory (default `~/.claude/orchestrator/worktrees`); `CLAUDE_ORCH_STATE_DIR` relocates them.
- Fresh worktrees contain no ignored files (`obj/`, `node_modules/`, `.venv/`), so verify commands should restore dependencies when needed.
- Commits stage with `git add -A`, so ensure build outputs are properly gitignored.

### Batch Runner (`claude-orch batch`)

```bash
claude-orch batch plan.json --cwd /path/to/repo --verify-cmd "dotnet test"
```

Batches execute sequentially in one shared fresh worktree. Each passing batch creates a checkpoint commit; a failing batch is rolled back (`git reset --hard HEAD` + `git clean -fd`) while earlier passing commits stay intact, stopping unless `--continue-on-error` is passed. A rolled-up cost/verdict/commit table is printed at the end.

JSON manifest (`task_file` paths resolve relative to the manifest):

```json
{
  "profile": "balanced",
  "verify_cmd": "dotnet test",
  "base_ref": "origin/main",
  "batches": [
    { "name": "Models", "task": "Add the models", "commit_message": "add models" },
    { "name": "API", "task_file": "api.md", "fast_verify_cmd": "dotnet build" }
  ]
}
```

Markdown manifest (`.md`): each `## Title` section (outside code fences) defines a batch whose body is the task prompt.

Options: `--cwd`, `--profile`, `--verify-cmd`, `--fast-verify-cmd`, `--in-place` / `--no-worktree`, `--worktree`, `--worktree-branch`, `--base-ref`, `--no-fetch`, `--continue-on-error`, `--claude-bin`, `--verbose`. Precedence for profile and verify commands is batch entry → CLI → manifest top level; for `base_ref` it is CLI → manifest.

---

## Installer Options

| Flag | Default | Description |
| --- | --- | --- |
| `--scope user\|project` | `user` | Install into `~/.claude` or `./.claude` |
| `--target-dir PATH` | — | Explicit `.claude` directory (useful for testing) |
| `--preset claude-sub\|bedrock\|litellm` | `claude-sub` | Provider preset (`litellm` omits `effort`) |
| `--planner-model MODEL` | `opus` | Planner model alias or full ID |
| `--executor-model MODEL` | `sonnet` | Executor model alias or full ID |
| `--reviewer-model MODEL` | `opus` | Reviewer model alias or full ID |
| `--effort LEVEL` / `--no-effort` | `medium`/`medium`/`high` | Override effort for planner & reviewer (`--plan-effort` / `--review-effort` set individually) |
| `--max-failures N` | `2` | Consecutive verification failures before circuit breaker |
| `--no-main-lock` | off | Allow main thread to edit source files during `/orch` |

### Environment Overrides
- `CLAUDE_ORCH_STATE_DIR` — override session state directory (default `~/.claude/orchestrator/state`)
- `CLAUDE_ORCH_MAX_FAILURES` — override circuit-breaker threshold
- `CLAUDE_ORCH_ENFORCE_MAIN_READONLY` — `true`/`false`
- `CLAUDE_ORCH_VERIFY_TIMEOUT` — seconds before `SubagentStop` verification times out

### Uninstall
```bash
./uninstall.sh
# Windows:
.\uninstall.ps1
```
Removes only orchestrator-owned agents, skills, `settings.json` hook entries, and `<claude_dir>/orchestrator/`, leaving all other hooks and settings untouched. A non-empty `orchestrator/worktrees/` directory is preserved so unmerged work is not lost.

---

## Project Layout

```text
src/ClaudeOrch/
  Program.cs                  CLI entrypoint
  Commands/
    BatchCommand.cs           JSON/Markdown multi-batch runner
    CtlCommand.cs             Session control, doctor, profiles, report
    HookCommand.cs            7 Claude Code lifecycle hook handlers
    InstallCommand.cs         Idempotent installer / uninstaller
    RunnerCommand.cs          Headless plan/execute/replan/review loop
  Core/
    BashGuard.cs              Read-only shell guard (Bash & PowerShell)
    OpenAiWorker.cs           Zero-dependency OpenAI-compatible worker client
    ProcessRunner.cs          Streaming process execution & git helpers
    StateStore.cs             Atomic session/config persistence & JSONL logs
    WorktreeManager.cs        Remote origin worktree lifecycle & checkpoints
  Models/                     Config, session, hook payload, & run record models
  Templates/                  Embedded agent prompts & /orch skills
tests/ClaudeOrch.Tests/       xUnit test suite (147 tests)
```

---

## Troubleshooting

- **Hooks blocked at work (`allowManagedHooksOnly: true`):** Run `claude-orch ctl doctor` to check. If managed policy blocks user/project hooks, use `claude-orch run "<task>"` instead — it enforces the same loop externally.
- **Desktop app can't find `dotnet` / `claude-orch`:** `install.sh` / `install.ps1` embeds the full executable path to the compiled `.NET` binary. Verify with `claude-orch ctl doctor`.
- **Re-installing is safe:** Existing `settings.json` is backed up (`settings.json.bak.<timestamp>`), only previous `claude-orch hook` entries are replaced, and custom `default_profile` / `profiles` entries in `orchestrator/config.json` are preserved.

---

## Building & Testing

```bash
dotnet build ClaudeOrch.sln -c Release
dotnet test ClaudeOrch.sln -c Release
```

## Security

See [SECURITY.md](SECURITY.md) for vulnerability reporting and log-handling guidance.
