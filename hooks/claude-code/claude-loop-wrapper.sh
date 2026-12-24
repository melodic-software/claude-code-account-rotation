#!/usr/bin/env bash
# Resumes headless runs across account switches via --resume and --allow-account-switch (v2.1.341+).
# https://code.claude.com/docs/en/cli-reference
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
session_id=""
initial_prompt=""
has_initial_prompt=0
claude_flags=()
max_retries=5
poll_interval=15
wait_timeout=1800
resume_prompt="Continue the interrupted workflow from where it stopped."
claude_bin="${CLAUDE_BIN:-claude}"
instance_file_override="${CCAR_INSTANCE_URL_FILE:-}"
target_side="${CCAR_SIDE:-}"
state_dir="${CCAR_HOOK_STATE_DIR:-${XDG_STATE_HOME:-$HOME/.local/state}/ccar-claude-hooks}"
disable_account_dialog=0

usage() {
  cat <<'EOF'
Usage:
  claude-loop-wrapper.sh [options] --prompt <text> [-- <claude CLI flags...>]
  claude-loop-wrapper.sh [options] -- <initial prompt>

Options:
  --session-id <uuid>       Explicit session UUID (generated automatically if omitted)
  --prompt <text>           Initial prompt for attempt 0 (required when passing Claude flags
                            after -- so every flag is replayed verbatim on --resume)
  --claude-arg <arg>        Repeatable Claude CLI flag/value replayed on attempt 0 and --resume
  --max-retries <n>         Max resume attempts after StopFailure (default: 5)
  --poll-interval <sec>     Seconds between account-switch checks (default: 15)
  --wait-timeout <sec>      Max seconds to wait for account switch (default: 1800)
  --resume-prompt <text>    Prompt passed when resuming after account switch
  --claude-bin <path>       Claude Code executable (default: claude)
  --instance-file <path>    Override path to rotation leader instance.url
                            (or set CCAR_INSTANCE_URL_FILE; on WSL pointing at the Windows
                            leader, /api/status activeSides is filtered for --side)
  --side <name>             Side name to match in /api/status activeSides (e.g. wsl, windows;
                            or set CCAR_SIDE; defaults to wsl when running inside WSL)
  --disable-account-dialog  Opt in to CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG=1 (v2.1.339+)
  -h, --help                Show this help
EOF
}

while (($# > 0)); do
  case "$1" in
    --session-id)
      session_id="${2:?--session-id requires a value}"
      shift 2
      ;;
    --prompt)
      initial_prompt="${2:?--prompt requires a value}"
      has_initial_prompt=1
      shift 2
      ;;
    --claude-arg)
      claude_flags+=("${2:?--claude-arg requires a value}")
      shift 2
      ;;
    --max-retries)
      max_retries="${2:?--max-retries requires a value}"
      shift 2
      ;;
    --poll-interval)
      poll_interval="${2:?--poll-interval requires a value}"
      shift 2
      ;;
    --wait-timeout)
      wait_timeout="${2:?--wait-timeout requires a value}"
      shift 2
      ;;
    --resume-prompt)
      resume_prompt="${2:?--resume-prompt requires a value}"
      shift 2
      ;;
    --claude-bin)
      claude_bin="${2:?--claude-bin requires a value}"
      shift 2
      ;;
    --instance-file)
      instance_file_override="${2:?--instance-file requires a value}"
      shift 2
      ;;
    --side)
      target_side="${2:?--side requires a value}"
      shift 2
      ;;
    --disable-account-dialog)
      disable_account_dialog=1
      shift
      ;;
    -h | --help)
      usage
      exit 0
      ;;
    --)
      shift
      break
      ;;
    *)
      break
      ;;
  esac
done

if ((has_initial_prompt == 1)); then
  if (($# > 0)); then
    claude_flags+=("$@")
  fi
elif (($# == 1)) && [[ "$1" != -* ]]; then
  initial_prompt="$1"
else
  if (($# > 0)); then
    printf '[claude-loop-wrapper] Error: pass --prompt <text> when supplying Claude CLI flags (so all flags are replayed on --resume).\n' >&2
  fi
  usage >&2
  exit 2
fi

if [[ -z "$target_side" ]]; then
  if [[ -n "${WSL_DISTRO_NAME:-}" || -n "${WSL_INTEROP:-}" ]]; then
    target_side="wsl"
  elif [[ -r /proc/version ]] && grep -qiE 'microsoft|wsl' /proc/version 2>/dev/null; then
    target_side="wsl"
  fi
fi

generate_uuid() {
  if [[ -r /proc/sys/kernel/random/uuid ]]; then
    cat /proc/sys/kernel/random/uuid
  elif command -v uuidgen >/dev/null 2>&1; then
    uuidgen | tr '[:upper:]' '[:lower:]'
  elif command -v python3 >/dev/null 2>&1; then
    python3 -c 'import uuid; print(uuid.uuid4())'
  else
    printf 'ccar-%s-%s\n' "$(date -u +%s)" "$$"
  fi
}

resolve_instance_file() {
  if [[ -n "$instance_file_override" ]]; then
    printf '%s' "$instance_file_override"
  elif [[ -n "${LOCALAPPDATA:-}" ]]; then
    printf '%s' "$LOCALAPPDATA/claude-code-account-rotation/instance.url"
  else
    printf '%s' "${XDG_DATA_HOME:-$HOME/.local/share}/claude-code-account-rotation/instance.url"
  fi
}

is_loopback_url() {
  local candidate="$1"
  if [[ "$candidate" =~ ^http://(127\.0\.0\.1|localhost|\[::1\])(:[0-9]+)?/?$ ]]; then
    REPLY="1"
  else
    REPLY="0"
  fi
}

current_account_fingerprint() {
  local instance_file url token body acct
  instance_file="$(set -e && resolve_instance_file)"

  if [[ -r "$instance_file" ]] && command -v curl >/dev/null 2>&1; then
    if { read -r url && read -r token; } <"$instance_file"; then
      url="${url%$'\r'}"
      token="${token%$'\r'}"
      is_loopback_url "$url"
      if [[ -n "$url" && -n "$token" && "$REPLY" == "1" ]]; then
        body="$(printf 'Authorization: Bearer %s\n' "$token" | curl -fsS \
          --noproxy '*' \
          --connect-timeout 1 \
          --max-time 3 \
          -H @- \
          "${url%/}/api/status" 2>/dev/null || true)"
        if [[ -z "$body" ]]; then
          body="$(printf 'Authorization: Bearer %s\n' "$token" | curl -fsS \
            --noproxy '*' \
            --connect-timeout 1 \
            --max-time 3 \
            -H @- \
            "${url%/}/api/dashboard" 2>/dev/null || true)"
        fi
        if [[ -n "$body" ]]; then
          if command -v jq >/dev/null 2>&1; then
            acct="$(printf '%s' "$body" | jq -r -f "$script_dir/resolve-active-account.jq" --arg target_side "$target_side" 2>/dev/null | head -n 1 || true)"
          elif command -v python3 >/dev/null 2>&1; then
            acct="$(python3 "$script_dir/resolve-active-account.py" --side "$target_side" <<<"$body" 2>/dev/null || true)"
          fi
          if [[ -n "${acct:-}" ]]; then
            printf '%s' "$acct"
            return 0
          fi
        fi
      fi
    fi
  fi

  if command -v "$claude_bin" >/dev/null 2>&1; then
    body="$("$claude_bin" auth status 2>/dev/null || true)"
    if [[ -n "$body" ]] && command -v jq >/dev/null 2>&1; then
      acct="$(printf '%s' "$body" | jq -r '.email // .accountUuid // .orgId // empty' 2>/dev/null || true)"
      if [[ -n "$acct" ]]; then
        printf '%s' "$acct"
        return 0
      fi
    fi
  fi

  printf ''
}

checkpoint_interrupted_flag() {
  local safe_id checkpoint flag
  safe_id="$(printf '%s' "$session_id" | tr -cd 'A-Za-z0-9._-')"
  if [[ -z "$safe_id" ]]; then
    printf '0'
    return 0
  fi
  checkpoint="$state_dir/$safe_id.json"
  if [[ ! -f "$checkpoint" ]]; then
    printf '0'
    return 0
  fi

  if command -v jq >/dev/null 2>&1; then
    flag="$(jq -r '.interrupted // false' "$checkpoint" 2>/dev/null || echo false)"
  elif command -v python3 >/dev/null 2>&1; then
    flag="$(python3 -c 'import json,sys; print(str(json.load(open(sys.argv[1])).get("interrupted", False)).lower())' "$checkpoint" 2>/dev/null || echo false)"
  else
    flag="false"
  fi
  if [[ "$flag" == "true" ]]; then
    printf '1'
  else
    printf '0'
  fi
}

wait_for_account_switch() {
  local previous="$1"
  local start_ts now_ts current
  start_ts="$(date +%s)"
  REPLY="0"

  printf '[claude-loop-wrapper] Session %s hit a stop-failure (account=%s). Waiting up to %ss for account switch...\n' \
    "$session_id" "${previous:-unknown}" "$wait_timeout" >&2

  while true; do
    sleep "$poll_interval"
    current="$(set -e && current_account_fingerprint)"
    if [[ -n "$current" && "$current" != "$previous" ]]; then
      printf '[claude-loop-wrapper] Detected account switch (%s -> %s); resuming session %s.\n' \
        "${previous:-unknown}" "$current" "$session_id" >&2
      REPLY="1"
      return 0
    fi
    now_ts="$(date +%s)"
    if ((now_ts - start_ts >= wait_timeout)); then
      printf '[claude-loop-wrapper] Timed out after %ss waiting for account switch.\n' "$wait_timeout" >&2
      return 0
    fi
  done
}

[[ -n "$session_id" ]] || session_id="$(set -e && generate_uuid)"

stderr_log="$(mktemp)"
cleanup() {
  rm -f "$stderr_log"
}
trap cleanup EXIT

if ((disable_account_dialog == 1)); then
  export CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG=1
fi

attempt=0
while true; do
  before_account="$(set -e && current_account_fingerprint)"
  : >"$stderr_log"

  if ((attempt == 0)); then
    cmd=("$claude_bin" -p --session-id "$session_id")
    if ((${#claude_flags[@]} > 0)); then
      cmd+=("${claude_flags[@]}")
    fi
    cmd+=(-- "$initial_prompt")
  else
    cmd=("$claude_bin" -p --resume "$session_id" --allow-account-switch)
    if ((${#claude_flags[@]} > 0)); then
      cmd+=("${claude_flags[@]}")
    fi
    cmd+=(-- "$resume_prompt")
  fi

  set +e
  "${cmd[@]}" 2>"$stderr_log"
  exit_code=$?
  set -e
  if [[ -s "$stderr_log" ]]; then
    cat "$stderr_log" >&2
  fi

  interrupted="$(set -e && checkpoint_interrupted_flag)"
  if ((exit_code == 0)) && [[ "$interrupted" == "0" ]]; then
    exit 0
  fi

  if [[ "$interrupted" == "0" ]] && ! grep -qiE 'rate[ _-]?limit|spend_limit_reached|billing_error|authentication_failed|usage limit|credit balance|429|quota exceeded' "$stderr_log" 2>/dev/null; then
    exit "$exit_code"
  fi

  if ((attempt >= max_retries)); then
    printf '[claude-loop-wrapper] Reached max retries (%d) for session %s.\n' "$max_retries" "$session_id" >&2
    if ((exit_code != 0)); then
      exit "$exit_code"
    else
      exit 1
    fi
  fi

  wait_for_account_switch "$before_account"
  if [[ "$REPLY" != "1" ]]; then
    if ((exit_code != 0)); then
      exit "$exit_code"
    else
      exit 1
    fi
  fi
  attempt=$((attempt + 1))
done
