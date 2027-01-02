# claude-orchestrator

A zero-NuGet-dependency **.NET 8 / C#** (`net8.0` with `RollForward=Major` for .NET 8/9/10) harness that brings **Antigravity Orchestrator's** two-phase planner/executor loop to **Claude Code** across:

- **Claude subscription** (Claude Desktop Code tab, CLI, VS Code)
- **Amazon Bedrock** (`CLAUDE_CODE_USE_BEDROCK=1`)
- **LiteLLM / custom gateways** (`ANTHROPIC_BASE_URL`)

Works natively on **Windows, macOS, and Linux** — no Python, no `jq`, no `/advisor`, and no `--json-schema` beta headers required.

---

## How It Works

```text
  User Prompt (/orch <task>)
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
  │  orch-executor (Sonnet)  │                               │
  │  Edits + runs VERIFY_CMD │── fail 1/2 ──► 1 retry        │
  └───────────┬──────────────┘── fail 2/2 ──► CIRCUIT BREAKER│
              │                               LOCKED! ───────┘
              │ SubagentStop runs VERIFY_CMD deterministically
              ▼
  ┌──────────────────────────┐
  │ orch-reviewer (read-only)│
  │ Opus • audits git diff   │── FAIL ──► replan w/ findings
  └───────────┬──────────────┘
              │ PASS
              ▼
        ctl done & summary
```

Two complementary modes ship in the single `claude-orch` binary:

1. **Native Claude Code pack** (`claude-orch install`): embeds `orch-planner`, `orch-executor`, and `orch-reviewer` subagents, `/orch` and `/orch-off` skills, and `settings.json` lifecycle hooks (`UserPromptSubmit`, `SubagentStart`, `PreToolUse`, `PostToolUse`, `PostToolUseFailure`, `SubagentStop`, `SessionEnd`). All session state lives under `~/.claude/orchestrator/state` (never inside your git repo).
2. **External headless runner** (`claude-orch run "<task>"`): wraps `claude -p --output-format stream-json --verbose` with zero hook dependency — works even in CI or on locked-down enterprise laptops where IT sets `allowManagedHooksOnly: true`.

---

## Quickstart

### Prerequisites
- .NET SDK 8.0, 9.0, or 10.0 (`dotnet --version`)
- Claude Code CLI or Claude Desktop (Code tab)

### macOS / Linux
```bash
git clone https://github.com/gavin2n/claude-orchestrator.git claude-orchestrator
cd claude-orchestrator
./install.sh
```

### Windows (PowerShell)
```powershell
git clone https://github.com/gavin2n/claude-orchestrator.git claude-orchestrator
cd claude-orchestrator
.\install.ps1
# If scripts are blocked by PowerShell execution policy:
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

Then restart Claude Code (or Desktop) and run:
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

## Provider Setup Guides

### 1. Claude Subscription (Desktop Code Tab / CLI / VS Code)
Default preset (`claude-sub`) uses the built-in `opus` and `sonnet` aliases with `effort: high` on the planner and reviewer:
```bash
./install.sh --preset claude-sub
```
In Claude Desktop's Code tab, `/orch` and hooks work automatically because `install.sh` / `install.ps1` writes the **full absolute executable path** into `settings.json` and `SKILL.md` (no `PATH` assumptions).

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

### Interactive (inside Claude Code / Desktop Code tab)
- `/orch <task>` — single-task orchestrator run (`plan` effort `medium`, `review` effort `low`, `replan` effort `high`; releases lock when done)
- `/orch --fast <task>` — skips upfront Opus planning and skips `orch-reviewer` on trivial verified non-test diffs (≤2 files, ≤40 lines, 0 replans); still escalates to `orch-planner` on the 2-strike circuit breaker
- `/orch --no-review <task>` — skips `orch-reviewer` after verification passes
- `/orch --sticky <task>` — keeps main-session read-only lock active across follow-up turns
- `/orch-off` (or `/orch off`) — immediately disables orchestrator mode and releases the lock

### Session Control & Diagnostics
```bash
claude-orch ctl status [--session ID] [--json]
claude-orch ctl doctor [--claude-dir PATH]
claude-orch ctl profiles
claude-orch ctl report [--json] [--last N] [--profile NAME]
claude-orch ctl set-plan --verify-cmd "dotnet test" [--replan]
claude-orch ctl off
```

### External Headless Runner (CI or `allowManagedHooksOnly: true`)
```bash
claude-orch run "Refactor payment retries and add tests" \
  --cwd /path/to/repo \
  --profile balanced \
  --verify-cmd "dotnet test" \
  --max-failures 2 \
  --max-replans 3

# Lean adaptive escalation (stretches Claude Pro quota):
claude-orch run --profile pro-saver --verify-cmd "dotnet test" "Fix the failing tests"

# Local OpenAI-compatible worker (e.g. Qwen4 / Gemma4) -> Haiku -> Sonnet -> Opus replan:
claude-orch run --profile local-first \
  --local-url http://127.0.0.1:8080/v1 \
  --local-model qwen4-35b \
  --local-api-key-file /path/to/.api-key \
  --verify-cmd "dotnet test" \
  "Fix the failing tests"

# DeepSeek worker -> Sonnet -> Opus replan (uses DEEPSEEK_API_KEY):
claude-orch run --profile deepseek-first --verify-cmd "pytest -q" "Fix the failing tests"

# Opus plan -> local worker -> Sonnet, with a quick check before the full gate:
claude-orch run --profile plan-local \
  --fast-verify-cmd "dotnet build" \
  --verify-cmd "dotnet test" \
  "Fix the failing tests"

# Opus plan -> Haiku -> Sonnet:
claude-orch run --profile plan-cheap --verify-cmd "dotnet test" "Fix the failing tests"

# LiteLLM / Bedrock friendly flags:
claude-orch run --no-effort --full-prompt --planner-model opus --executor-model sonnet --dry-run "Investigate timeout bug"
```

By default `claude-orch run` runs in **lean mode** (`--system-prompt` replacing the full default prompt, `--strict-mcp-config`, `--disable-slash-commands`, minimal `--tools` per phase, free preflight `git ls-files` + `verify_cmd`, tiered effort `medium`/`high`/`low`, and cold compact Opus replanning from the task, previous plan, failures/findings and diff; pass `--warm-replan` to `--resume` the planner session instead). Pass `--full-prompt` to opt out, or `--review auto` / `--review never` to control independent review.

While a phase runs, each Claude tool call is printed to stderr as a live `[ORCH] [<phase> <elapsed>s] <Tool> <target>` line, and reviewer findings are printed as soon as a review fails.

Every real (non `--dry-run`) run appends one JSON line to `runs.jsonl` in the `logs` directory next to the state directory (default `~/.claude/orchestrator/logs/runs.jsonl`). The record includes the full task text and reviewer findings. `claude-orch ctl report` summarizes pass rate, cost, duration and replans per profile, plus recent runs.

#### Worktrees (default with an `origin` remote)

When `--cwd` is a git repo with an `origin` remote, `claude-orch run` works in a fresh worktree branched from `origin/<default>` (after `git fetch origin --prune`; if the fetch fails, cached refs are used with a warning). Your checkout and uncommitted edits are not touched. Without an `origin` remote (or outside git) it runs in place.

| Flag | Effect |
| --- | --- |
| `--in-place` / `--no-worktree` | Edit `--cwd` directly |
| `--worktree` | Create a worktree even without `origin` (from `HEAD`) |
| `--worktree-branch NAME` | Branch name (default `orch/<yyyyMMdd-HHmmss>-<slug>`) |
| `--base-ref REF` | Base ref (default `origin/HEAD`, `origin/main`, `origin/master`) |
| `--no-fetch` | Skip the fetch |

- `ANSWERED`, `--dry-run`, or `DONE` with no changes: the worktree and its branch are removed.
- `DONE` with changes: everything is committed on the worktree branch (your git identity, or `claude-orch` if unset) and merge / PR / cleanup commands are printed. In-place runs never auto-commit.
- Failures keep the worktree for inspection.
- Worktrees live in `worktrees/` next to the state directory (default `~/.claude/orchestrator/worktrees`); `CLAUDE_ORCH_STATE_DIR` relocates them.
- A fresh worktree has no ignored files (`obj`, `node_modules`, ...), so verify commands must restore dependencies (a bare `dotnet build --no-restore` fails there).
- Commits use `git add -A`, so build artifacts your repo does not ignore are committed too.

#### Batch runner

```bash
claude-orch batch plan.json --cwd /path/to/repo --verify-cmd "dotnet test"
```

Batches run sequentially in one shared worktree. Each successful batch becomes a checkpoint commit; a failed batch is rolled back (`git reset --hard` + `git clean -fd`), earlier commits stay, and the run stops unless `--continue-on-error`. A rolled-up table is printed at the end. An in-place batch requires a clean working tree.

JSON manifest (`task_file` is relative to the manifest):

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

Markdown manifest (`.md`): each `## Title` section (outside code fences) is one batch whose body is the task; text before the first heading is ignored.

Options: `--cwd`, `--profile`, `--verify-cmd`, `--fast-verify-cmd`, the worktree flags above, `--continue-on-error`, `--claude-bin`, `--verbose`. Precedence for profile and verify commands is batch entry, then CLI, then manifest top level; for `base_ref` it is CLI, then manifest.

It intentionally avoids `--json-schema` and passes prompts over stdin with comma-joined `--disallowedTools` (works on Claude Code `2.1.358+`, Bedrock, LiteLLM, and Windows without 32KB CLI arg limits). On Windows, it auto-discovers Claude Desktop's bundled `claude.exe` when `claude` isn't on `PATH`.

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
| `--effort LEVEL` / `--no-effort` | `medium`/`low`/`high` | Override effort for both planner & reviewer (`--plan-effort` / `--review-effort` set individually) |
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

## Troubleshooting

- **Hooks blocked at work (`allowManagedHooksOnly: true`)**: Run `claude-orch ctl doctor` to check. If managed policy blocks user/project hooks, use `claude-orch run "<task>"` instead — it enforces the same loop externally.
- **Desktop app can't find `dotnet` / `claude-orch`**: `install.sh` / `install.ps1` embeds the full path to `claude-orch`, and `claude-orch` is a compiled `.NET` app. Verify with `claude-orch ctl doctor`.
- **Re-installing is safe**: Existing `settings.json` is backed up (`settings.json.bak.<timestamp>`), only previous `claude-orch hook` entries are replaced, and custom `default_profile` / `profiles` entries in `orchestrator/config.json` are preserved.

---

## Building & Testing

```bash
dotnet build ClaudeOrch.sln -c Release
dotnet test ClaudeOrch.sln -c Release
```
