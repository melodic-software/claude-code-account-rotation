#!/usr/bin/env bash
# Silent and always exits 0: Claude Code ignores StopFailure hook output and exit code.
# https://code.claude.com/docs/en/hooks#stopfailure
set -u

umask 077

IFS= read -r -d '' payload || true
[[ -n "$payload" ]] || exit 0

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
state_dir="${CCAR_HOOK_STATE_DIR:-${XDG_STATE_HOME:-$HOME/.local/state}/ccar-claude-hooks}"
lock_mode=""
lock_dir=""

sanitize_session_id() {
  local cleaned="${1//[^A-Za-z0-9._-]/}"
  if [[ -z "$cleaned" || "$cleaned" == "." || "$cleaned" == ".." || "$cleaned" == *".."* ]]; then
    return 1
  fi
  REPLY="$cleaned"
}

acquire_session_lock() {
  local lock_base="$1"
  if command -v flock >/dev/null 2>&1; then
    exec 9>"$lock_base.lock" 2>/dev/null || return 1
    if ! flock -w 10 9 2>/dev/null; then
      exec 9>&- 2>/dev/null || true
      return 1
    fi
    lock_mode="flock"
    return 0
  fi

  local candidate_dir="$lock_base.lock.d"
  local attempts=0
  while ! mkdir "$candidate_dir" 2>/dev/null; do
    attempts=$((attempts + 1))
    if ((attempts >= 500)); then
      return 1
    fi
    sleep 0.02 2>/dev/null || true
  done
  lock_mode="mkdir"
  lock_dir="$candidate_dir"
  return 0
}

release_session_lock() {
  if [[ "$lock_mode" == "flock" ]]; then
    flock -u 9 2>/dev/null || true
    exec 9>&- 2>/dev/null || true
  elif [[ "$lock_mode" == "mkdir" && -n "$lock_dir" ]]; then
    rmdir "$lock_dir" 2>/dev/null || true
  fi
  lock_mode=""
  lock_dir=""
}
trap release_session_lock EXIT

resolve_instance_file() {
  if [[ -n "${CCAR_INSTANCE_URL_FILE:-}" ]]; then
    printf '%s' "$CCAR_INSTANCE_URL_FILE"
  elif [[ -n "${LOCALAPPDATA:-}" ]]; then
    printf '%s' "$LOCALAPPDATA/claude-code-account-rotation/instance.url"
  else
    printf '%s' "${XDG_DATA_HOME:-$HOME/.local/share}/claude-code-account-rotation/instance.url"
  fi
}

is_loopback_url() {
  local candidate="$1"
  [[ "$candidate" =~ ^http://(127\.0\.0\.1|localhost|\[::1\])(:[0-9]+)?/?$ ]]
}

session_id=""
error_type=""
interrupted_count=0
TZ=UTC printf -v now '%(%Y-%m-%dT%H:%M:%SZ)T' -1

if command -v jq >/dev/null 2>&1; then
  IFS=$'\t' read -r session_id error_type < <(
    jq -r '[
      (.session_id // ""),
      (.error_type // .error // "unknown")
    ] | @tsv' <<<"$payload" 2>/dev/null
  ) || exit 0
elif command -v python3 >/dev/null 2>&1; then
  IFS=$'\t' read -r session_id error_type < <(
    python3 "$script_dir/checkpoint-helper.py" parse-stop-failure <<<"$payload" 2>/dev/null
  ) || exit 0
else
  exit 0
fi

[[ -n "$error_type" ]] || error_type="unknown"

if [[ -n "$session_id" ]] && sanitize_session_id "$session_id"; then
  safe_id="$REPLY"
  checkpoint="$state_dir/$safe_id.json"
  if [[ -f "$checkpoint" ]] && acquire_session_lock "$state_dir/.$safe_id"; then
    if [[ -f "$checkpoint" ]]; then
      tmp_file="$state_dir/.$safe_id.tmp.$$"
      if command -v jq >/dev/null 2>&1; then
        interrupted_count="$(jq -r '(.active_subagents // []) | length' "$checkpoint" 2>/dev/null || echo 0)"
        if [[ "$interrupted_count" =~ ^[0-9]+$ ]] && ((interrupted_count > 0)); then
          if jq \
            --arg err "$error_type" \
            --arg ts "$now" \
            '
            .interrupted = true
            | .error_type = $err
            | .interrupted_at = $ts
            | .active_subagents = [
                (.active_subagents // [])[]
                | .interrupted = true
                | .error_type = $err
                | .interrupted_at = $ts
              ]
            ' "$checkpoint" >"$tmp_file" 2>/dev/null; then
            mv -f "$tmp_file" "$checkpoint" 2>/dev/null || rm -f "$tmp_file"
          else
            rm -f "$tmp_file"
          fi
        else
          interrupted_count=0
        fi
      elif command -v python3 >/dev/null 2>&1; then
        interrupted_count="$(
          python3 "$script_dir/checkpoint-helper.py" mark-interrupted "$checkpoint" "$error_type" "$now" 2>/dev/null || echo 0
        )"
      fi
    fi
    release_session_lock
  fi
fi

instance_file="$(resolve_instance_file)"
[[ -r "$instance_file" ]] || exit 0
{ read -r url && read -r token; } <"$instance_file" || exit 0
url="${url%$'\r'}"
token="${token%$'\r'}"
[[ -n "$url" && -n "$token" ]] || exit 0
is_loopback_url "$url" || exit 0

if command -v jq >/dev/null 2>&1; then
  body="$(jq -nc \
    --arg sid "$session_id" \
    --arg err "$error_type" \
    --arg ts "$now" \
    --argjson count "${interrupted_count:-0}" \
    '{
      event: "stop_failure",
      session_id: $sid,
      error_type: $err,
      timestamp: $ts,
      interrupted_subagents: $count
    }' 2>/dev/null)" || exit 0
elif command -v python3 >/dev/null 2>&1; then
  body="$(
    python3 "$script_dir/checkpoint-helper.py" \
      stop-failure-body "$session_id" "$error_type" "$now" "${interrupted_count:-0}" 2>/dev/null
  )" || exit 0
else
  exit 0
fi

# The token goes on stdin, not argv: other processes can read /proc/<pid>/cmdline.
# https://man7.org/linux/man-pages/man5/proc.5.html
if command -v curl >/dev/null 2>&1; then
  printf 'Authorization: Bearer %s\n' "$token" | curl -fsS \
    --noproxy '*' \
    --connect-timeout 1 \
    --max-time 2 \
    -X POST \
    -H @- \
    -H "X-Claude-Code-Account-Rotation: 1" \
    -H "Content-Type: application/json" \
    --data-raw "$body" \
    "${url%/}/api/events/stop-failure" >/dev/null 2>&1 || true
fi

exit 0
