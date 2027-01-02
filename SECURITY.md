# Security Policy

## Reporting a Vulnerability

Please do **not** open a public issue for security vulnerabilities.

Instead, report vulnerabilities privately through GitHub's **Private Vulnerability Reporting** on this repository (`Security` tab -> `Report a vulnerability`):
https://github.com/gavin2n/claude-orchestrator/security/advisories/new

Include reproduction steps, affected commit/version, and impact if known.

## Handling Secrets & Logs

- Never commit API keys, tokens, or local config files containing `api_key_file` paths or credentials.
- Avoid sharing unredacted session state files or `~/.claude/orchestrator/logs/` (`events.jsonl` / `runs.jsonl`) publicly, as they may contain task prompts, file paths, or command output from your repositories.
- Local OpenAI-compatible worker API keys should be passed via environment variables or a local file outside git repositories.
