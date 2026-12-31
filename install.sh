#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

if ! command -v dotnet >/dev/null 2>&1; then
  echo "Error: dotnet SDK is required (https://dot.net/download)." >&2
  exit 1
fi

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

# Expand leading tilde if provided in --target-dir
CLAUDE_DIR="${CLAUDE_DIR/#\~/$HOME}"
PUBLISH_DIR="$CLAUDE_DIR/orchestrator/bin"
mkdir -p "$PUBLISH_DIR"

echo "Publishing claude-orch to $PUBLISH_DIR ..."
dotnet publish "$SCRIPT_DIR/src/ClaudeOrch/ClaudeOrch.csproj" \
  -c Release \
  -o "$PUBLISH_DIR" \
  --nologo

BIN_PATH="$PUBLISH_DIR/claude-orch"
chmod +x "$BIN_PATH"

"$BIN_PATH" install --bin-path "$BIN_PATH" "$@"
