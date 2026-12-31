#!/usr/bin/env bash
set -euo pipefail

SCOPE="user"
TARGET_DIR=""
ARGS=("$@")
for ((i=0; i<${#ARGS[@]}; i++)); do
  case "${ARGS[$i]}" in
    --scope)
      if ((i + 1 < ${#ARGS[@]})); then
        SCOPE="${ARGS[$((i+1))]}"
        i=$((i+1))
      fi
      ;;
    --target-dir)
      if ((i + 1 < ${#ARGS[@]})); then
        TARGET_DIR="${ARGS[$((i+1))]}"
        i=$((i+1))
      fi
      ;;
  esac
done

if [[ -n "$TARGET_DIR" ]]; then
  CLAUDE_DIR="$TARGET_DIR"
elif [[ "$SCOPE" == "project" ]]; then
  CLAUDE_DIR="$PWD/.claude"
else
  CLAUDE_DIR="$HOME/.claude"
fi

CLAUDE_DIR="${CLAUDE_DIR/#\~/$HOME}"
BIN_PATH="$CLAUDE_DIR/orchestrator/bin/claude-orch"

if [[ -x "$BIN_PATH" ]]; then
  "$BIN_PATH" uninstall "$@"
else
  SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
  dotnet run --project "$SCRIPT_DIR/src/ClaudeOrch/ClaudeOrch.csproj" -c Release -- uninstall "$@"
fi
