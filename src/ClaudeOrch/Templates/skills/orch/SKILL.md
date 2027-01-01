---
name: orch
description: Run a task through the Antigravity-style two-phase planner/executor/reviewer orchestrator with deterministic circuit-breaker hand-backs.
argument-hint: "[--sticky] [--fast] [--no-review] <task>"
---

# Orchestrator Coordinator Protocol

The PreToolUse hook has activated orchestrator mode and locked the main thread read-only for source files. Act strictly as the **coordinator** — do not edit source files directly in this thread.

Task arguments: `$ARGUMENTS`

Mode flags (already parsed by the hook):
- `--fast`: skip upfront `orch-planner` (start with `orch-executor` directly) and skip `orch-reviewer` on trivial verified diffs (<=2 files, <=40 lines, no test files modified, 0 replans). Still escalates to `orch-planner` if the 2-strike circuit breaker trips!
- `--no-review`: skip Phase 4 (`orch-reviewer`) after verification passes.
- `--sticky`: keep the main-session read-only lock active across follow-up turns.

## Step-by-Step Workflow

### 1. Plan (Read-Only, `orch-planner`)
**Skip this step if `--fast` was passed** — instead run `{{ORCH_BIN}} ctl set-plan --verify-cmd "<best guess verify cmd>"` (if obvious) and jump straight to Step 2.

Otherwise, spawn the `orch-planner` subagent with the user's task (and relevant context from this chat).
- If `orch-planner` returns `MODE: ANSWER`:
  - Present the answer directly to the user.
  - Run `{{ORCH_BIN}} ctl done` via Bash/PowerShell.
  - Stop here.
- If `orch-planner` returns `MODE: PLAN`:
  - Extract the exact `VERIFY_CMD` from the plan.
  - Register it via Bash/PowerShell:
    `{{ORCH_BIN}} ctl set-plan --verify-cmd "<VERIFY_CMD>"`
    (If `VERIFY_CMD` is complex, quote it carefully for the shell.)

### 2. Execute (`orch-executor`)
Spawn the `orch-executor` subagent with:
- The original task
- The complete `MODE: PLAN` output verbatim (if Phase 1 ran), including `FILES_TO_TOUCH`, `STEPS`, `VERIFY_CMD`, `PITFALLS`, and `REPLAN_TRIGGERS`.

### 3. Deterministic Hand-Back & Re-Plan Loop (max 3 replans)
- If `orch-executor` returns `STATUS: NEEDS_REPLAN` (including when the 2-strike circuit breaker trips):
  1. Collect `git diff --stat` and the failing output reported by `orch-executor`.
  2. Spawn `orch-planner` with: original task, previous plan (if any), exact failure output, and `git diff`. Ask for a repaired `MODE: PLAN` addressing the root cause.
  3. Update state via Bash/PowerShell:
     `{{ORCH_BIN}} ctl set-plan --replan --verify-cmd "<VERIFY_CMD>"`
  4. Spawn a fresh `orch-executor` with the repaired plan.
  5. Stop and ask the user if 3 replans are exhausted without passing.

### 4. Independent Read-Only Review (`orch-reviewer`)
Once `orch-executor` returns `STATUS: DONE`:
- **Skip** if `--no-review` was passed.
- **Skip** if `--fast` was passed AND `replans == 0` AND diff is <=2 files / <=40 lines AND no test files were modified.
- Otherwise spawn `orch-reviewer` with: original task, active plan, `git diff`, and verification output.
- If `VERDICT: FAIL` and replan budget remains:
  - Pass the `FINDINGS` back to `orch-planner` -> `{{ORCH_BIN}} ctl set-plan --replan` -> `orch-executor` -> re-run `orch-reviewer` (one targeted fix round).
- If `VERDICT: FAIL` persists, report the findings honestly to the user.

### 5. Finish
- Run `{{ORCH_BIN}} ctl done` via Bash/PowerShell (releases the main-thread lock unless `--sticky` was used).
- Present a concise summary: what changed, verification command & result, number of replans (if any), and reviewer verdict (or `SKIPPED`).
