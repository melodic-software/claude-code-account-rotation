#!/usr/bin/env bash
# Claude Code requires zero stdout and exit 0 so SubagentStart/SubagentStop hooks never block turns.
# https://code.claude.com/docs/en/hooks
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

use_jq=0
if command -v jq >/dev/null 2>&1; then
  use_jq=1
elif ! command -v python3 >/dev/null 2>&1; then
  exit 0
fi

event=""
session_id=""
agent_id=""
agent_type="unknown"
transcript_path=""

if ((use_jq == 1)); then
  IFS=$'\t' read -r event session_id agent_id agent_type transcript_path < <(
    jq -r '[
      (.hook_event_name // ""),
      (.session_id // ""),
      (.agent_id // ""),
      (.agent_type // "unknown"),
      (.agent_transcript_path // "")
    ] | @tsv' <<<"$payload" 2>/dev/null
  ) || exit 0
else
  IFS=$'\t' read -r event session_id agent_id agent_type transcript_path < <(
    python3 "$script_dir/checkpoint-helper.py" parse-checkpoint <<<"$payload" 2>/dev/null
  ) || exit 0
fi

[[ -n "$session_id" && -n "$agent_id" ]] || exit 0
sanitize_session_id "$session_id" || exit 0
safe_id="$REPLY"

case "$event" in
  SubagentStart | SubagentStop) ;;
  *) exit 0 ;;
esac

if [[ ! -d "$state_dir" ]]; then
  mkdir -p "$state_dir" 2>/dev/null || exit 0
fi

checkpoint="$state_dir/$safe_id.json"
if [[ "$event" == "SubagentStop" && ! -f "$checkpoint" ]]; then
  exit 0
fi

acquire_session_lock "$state_dir/.$safe_id" || exit 0

if ((use_jq == 1)); then
  tmp_file="$state_dir/.$safe_id.tmp.$$"
  case "$event" in
    SubagentStart)
      TZ=UTC printf -v now '%(%Y-%m-%dT%H:%M:%SZ)T' -1
      if [[ -f "$checkpoint" ]]; then
        jq -c \
          --arg sid "$session_id" \
          --arg aid "$agent_id" \
          --arg atype "$agent_type" \
          --arg ts "$now" \
          --arg tp "$transcript_path" \
          '
          .session_id = $sid
          | .interrupted = (.interrupted // false)
          | .error_type = (.error_type // null)
          | .interrupted_at = (.interrupted_at // null)
          | .active_subagents = (
              [(.active_subagents // [])[] | select(.agent_id != $aid)]
              + [{
                  agent_id: $aid,
                  agent_type: $atype,
                  started_at: $ts,
                  agent_transcript_path: $tp
                }]
            )
          ' "$checkpoint" >"$tmp_file" 2>/dev/null || {
          rm -f "$tmp_file"
          jq -nc \
            --arg sid "$session_id" \
            --arg aid "$agent_id" \
            --arg atype "$agent_type" \
            --arg ts "$now" \
            --arg tp "$transcript_path" \
            '{
              session_id: $sid,
              interrupted: false,
              error_type: null,
              interrupted_at: null,
              active_subagents: [{
                agent_id: $aid,
                agent_type: $atype,
                started_at: $ts,
                agent_transcript_path: $tp
              }]
            }' >"$tmp_file" 2>/dev/null || {
            rm -f "$tmp_file"
            exit 0
          }
        }
      else
        jq -nc \
          --arg sid "$session_id" \
          --arg aid "$agent_id" \
          --arg atype "$agent_type" \
          --arg ts "$now" \
          --arg tp "$transcript_path" \
          '{
            session_id: $sid,
            interrupted: false,
            error_type: null,
            interrupted_at: null,
            active_subagents: [{
              agent_id: $aid,
              agent_type: $atype,
              started_at: $ts,
              agent_transcript_path: $tp
            }]
          }' >"$tmp_file" 2>/dev/null || {
          rm -f "$tmp_file"
          exit 0
        }
      fi
      mv -f "$tmp_file" "$checkpoint" 2>/dev/null || rm -f "$tmp_file"
      ;;
    SubagentStop)
      [[ -f "$checkpoint" ]] || exit 0
      jq -c \
        --arg aid "$agent_id" \
        '
        .active_subagents = [(.active_subagents // [])[] | select(.agent_id != $aid)]
        | if (.active_subagents | length) == 0 then empty else . end
        ' "$checkpoint" >"$tmp_file" 2>/dev/null || {
        rm -f "$tmp_file"
        exit 0
      }
      if [[ ! -s "$tmp_file" ]]; then
        rm -f "$tmp_file" "$checkpoint" 2>/dev/null || true
      else
        mv -f "$tmp_file" "$checkpoint" 2>/dev/null || rm -f "$tmp_file"
      fi
      ;;
    *)
      exit 0
      ;;
  esac
else
  python3 "$script_dir/checkpoint-helper.py" \
    update-checkpoint "$checkpoint" "$event" "$session_id" "$agent_id" "$agent_type" "$transcript_path" \
    2>/dev/null || true
fi

release_session_lock
exit 0
