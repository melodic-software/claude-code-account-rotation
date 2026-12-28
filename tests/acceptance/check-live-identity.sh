#!/usr/bin/env bash
set -euo pipefail

usage() {
  cat <<'EOF'
usage: check-live-identity.sh [live-dir]

Makes one honest-User-Agent read of Anthropic's OAuth profile endpoint using
the live access token (passed on curl stdin, never argv) and prints only
billed_email=<email>.

Safety:
  The only file it reads is <live-dir>/.credentials.json, and it writes none
  (default live-dir: ${CLAUDE_CONFIG_DIR:-$HOME/.claude}). Run it by hand with
  the user present, never in CI or unattended; manual-checklist.json says when.
EOF
}

if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
  usage
  exit 0
fi

live_dir="${1:-${CLAUDE_CONFIG_DIR:-$HOME/.claude}}"
credential_file="$live_dir/.credentials.json"
profile_url="https://api.anthropic.com/api/oauth/profile"
user_agent="claude-code-account-rotation-acceptance/1 (+https://github.com/melodic-software/claude-code-account-rotation)"

[[ -f "$credential_file" ]] || {
  echo "no live credential file at $credential_file" >&2
  exit 2
}

access_token="$(jq -r '.claudeAiOauth.accessToken // empty' -- "$credential_file")"
[[ -n "$access_token" ]] || {
  echo "no access token in $credential_file" >&2
  exit 2
}

# The bearer header goes on curl's stdin as a config line: by default any user can read /proc/<pid>/cmdline.
# https://man7.org/linux/man-pages/man5/proc.5.html
response="$(printf 'header = "Authorization: Bearer %s"\n' "$access_token" | curl --silent --show-error --fail \
  --config - \
  --header "anthropic-beta: oauth-2025-04-20" \
  --header "Accept: application/json" \
  --user-agent "$user_agent" \
  "$profile_url")"
unset access_token

email="$(printf '%s' "$response" | jq -r '.account.email // .email // empty')"
if [[ -z "$email" ]]; then
  echo "the profile response carried no e-mail; keys: $(printf '%s' "$response" | jq -c 'keys')" >&2
  exit 1
fi

echo "billed_email=$email"
