#!/usr/bin/env bash
# SessionStart stdout is injected into Claude's context, so clean runs emit 0 bytes.
# https://code.claude.com/docs/en/hooks#sessionstart
set -u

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

use_jq=0
if command -v jq >/dev/null 2>&1; then
  use_jq=1
elif ! command -v python3 >/dev/null 2>&1; then
  exit 0
fi

source=""
session_id=""
if ((use_jq == 1)); then
  IFS=$'\t' read -r source session_id < <(
    jq -r '[(.source // ""), (.session_id // "")] | @tsv' <<<"$payload" 2>/dev/null
  ) || exit 0
else
  IFS=$'\t' read -r source session_id < <(
    python3 "$script_dir/checkpoint-helper.py" parse-resume <<<"$payload" 2>/dev/null
  ) || exit 0
fi

case "$source" in
  resume | fork) ;;
  *) exit 0 ;;
esac

[[ -n "$session_id" ]] || exit 0
sanitize_session_id "$session_id" || exit 0
safe_id="$REPLY"

checkpoint="$state_dir/$safe_id.json"
[[ -f "$checkpoint" ]] || exit 0

acquire_session_lock "$state_dir/.$safe_id" || exit 0
[[ -f "$checkpoint" ]] || exit 0

if ((use_jq == 1)); then
  IFS=$'\t' read -r interrupted count error_type interrupted_at < <(
    jq -r '[
      (.interrupted // false | tostring),
      ((.active_subagents // []) | length | tostring),
      (.error_type // "stop_failure"),
      (.interrupted_at // "unknown")
    ] | @tsv' "$checkpoint" 2>/dev/null
  ) || exit 0

  if [[ "$interrupted" != "true" ]] || ! [[ "$count" =~ ^[0-9]+$ ]] || ((count == 0)); then
    exit 0
  fi

  line_one="$(jq -r '
    .active_subagents[0]
    | "- " + (.agent_id // "unknown") + " (" + (.agent_type // "unknown") + ")"
      + (if (.agent_transcript_path // "") != "" then " transcript=" + .agent_transcript_path else "" end)
  ' "$checkpoint" 2>/dev/null)" || exit 0

  if ((count == 1)); then
    rm -f "$checkpoint" 2>/dev/null || true
    release_session_lock
    printf '[ccar-recovery] Previous turn stopped (%s at %s); 1 interrupted subagent:\n%s\nVerify partial results or re-run the interrupted subagent before continuing.\n' \
      "$error_type" "$interrupted_at" "$line_one"
    exit 0
  fi

  line_two="$(jq -r '
    .active_subagents[1]
    | "- " + (.agent_id // "unknown") + " (" + (.agent_type // "unknown") + ")"
      + (if (.agent_transcript_path // "") != "" then " transcript=" + .agent_transcript_path else "" end)
  ' "$checkpoint" 2>/dev/null)" || exit 0

  if ((count == 2)); then
    rm -f "$checkpoint" 2>/dev/null || true
    release_session_lock
    printf '[ccar-recovery] Previous turn stopped (%s at %s); 2 interrupted subagents:\n%s\n%s\nVerify partial results or re-run interrupted subagents before continuing.\n' \
      "$error_type" "$interrupted_at" "$line_one" "$line_two"
    exit 0
  fi

  overflow_count=$((count - 2))
  overflow_ids="$(jq -r '
    [.active_subagents[2:][] | (.agent_id // "unknown") + "(" + (.agent_type // "unknown") + ")"
      + (if (.agent_transcript_path // "") != "" then ":" + .agent_transcript_path else "" end)
    ] | join(", ")
  ' "$checkpoint" 2>/dev/null)" || overflow_ids=""

  rm -f "$checkpoint" 2>/dev/null || true
  release_session_lock
  printf '[ccar-recovery] Previous turn stopped (%s at %s); %d interrupted subagents:\n%s\n%s (+%d more: %s)\nVerify partial results or re-run interrupted subagents before continuing.\n' \
    "$error_type" "$interrupted_at" "$count" "$line_one" "$line_two" "$overflow_count" "$overflow_ids"
else
  output="$(python3 "$script_dir/checkpoint-helper.py" recover-resume "$checkpoint" 2>/dev/null || true)"
  release_session_lock
  if [[ -n "$output" ]]; then
    printf '%s\n' "$output"
  fi
fi

exit 0
