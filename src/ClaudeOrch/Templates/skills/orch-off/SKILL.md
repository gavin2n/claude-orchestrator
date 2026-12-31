---
name: orch-off
description: Disable orchestrator mode and immediately release the main-session read-only edit lock.
disable-model-invocation: true
---

Disable orchestrator mode for the current session:

1. Run via Bash: `{{ORCH_BIN}} ctl off`
2. Run via Bash: `{{ORCH_BIN}} ctl status`
3. Confirm to the user that the main-session read-only lock has been released.
