#!/usr/bin/env bash
# Silent, and exits 0 whatever happens: Claude Code ignores a StopFailure hook's output and exit code.
# https://code.claude.com/docs/en/hooks#stopfailure
set -u

if [[ -n "${LOCALAPPDATA:-}" ]]; then
  instance="$LOCALAPPDATA/claude-code-account-rotation/instance.url"
else
  instance="${XDG_DATA_HOME:-$HOME/.local/share}/claude-code-account-rotation/instance.url"
fi

[[ -r "$instance" ]] || exit 0
{ read -r url && read -r token; } <"$instance" || exit 0

# The token goes in on stdin, not argv: by default any user can read a process's /proc/<pid>/cmdline.
# https://man7.org/linux/man-pages/man5/proc.5.html
printf 'Authorization: Bearer %s\n' "$token" | curl -fsS --max-time 5 -X POST \
  -H @- \
  -H "X-Claude-Code-Account-Rotation: 1" \
  "$url/api/hooks/rate-limit" >/dev/null 2>&1
exit 0
