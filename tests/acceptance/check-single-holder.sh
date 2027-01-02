#!/usr/bin/env bash
set -euo pipefail

usage() {
  cat <<'EOF'
usage: check-single-holder.sh <profiles-root> <live-dir> [app-data-dir]
   or: check-single-holder.sh --root <dir> [--root <dir>]...

Read-only single-holder sweep: it never changes or moves a credential. It reads
the directories passed. The single-side form also reads the default app data
directory when none is passed, and .*claude*.tmp files directly in
${CLAUDE_CONFIG_DIR:-$HOME}.

Forms:
  <profiles-root> <live-dir> [app-data-dir]
      Single-side check used by the manual acceptance steps below.
  --root <dir> (repeatable)
      Sweeps whole trees; required when two sides share one store because it
      counts mailbox claims under .transit/ and *.incoming staging files as
      holders so an in-flight hand-off is checked rather than passed over.
      Pass each side's app data directory as a root too: recovery/ and
      quarantine/ are counted only directly under a root.

Output:
  Prints files/distinct/duplicates/unreadable, recovery, and quarantine counts.
  Exits 0 only when duplicates=0 and unreadable=0; recovery does not change the
  exit code. When a directory cannot be listed completely, it names the directory
  and exits 1. A non-zero recovery names each file. For one directly in recovery/,
  restart the tool or click that account's own Refresh usage, then run the check
  again. Files in recovery/stale/ count too, and neither action removes them.
EOF
  local checklist
  checklist="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/manual-checklist.json"
  if [[ -f "$checklist" ]]; then
    printf '\nManual acceptance checklist (tests/acceptance/manual-checklist.json):\n'
    if command -v jq >/dev/null 2>&1; then
      jq -r '.safety, "", (.checks[] | "- " + .name, (.steps | to_entries[] | "  " + ((.key + 1) | tostring) + ". " + .value), "")' "$checklist"
    else
      cat "$checklist"
    fi
  fi
}

product="claude-code-account-rotation"
declare -a roots=()
declare -a positional=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    -h | --help)
      usage
      exit 0
      ;;
    --root)
      [[ $# -ge 2 ]] || {
        echo "usage: $0 --root <dir> [--root <dir>]..." >&2
        exit 2
      }
      roots+=("$2")
      shift 2
      ;;
    *)
      positional+=("$1")
      shift
      ;;
  esac
done

if [[ ${#roots[@]} -gt 0 ]]; then
  if [[ ${#positional[@]} -gt 0 ]]; then
    echo "usage: $0 --root <dir> [--root <dir>]...  (no positional arguments with --root)" >&2
    exit 2
  fi
elif [[ ${#positional[@]} -lt 2 || ${#positional[@]} -gt 3 ]]; then
  echo "usage: $0 <profiles-root> <live-dir> [app-data-dir]" >&2
  echo "   or: $0 --root <dir> [--root <dir>]..." >&2
  exit 2
fi

profiles_root="${positional[0]:-}"
live_dir="${positional[1]:-}"
if [[ -n "${positional[2]:-}" ]]; then
  app_data="${positional[2]}"
elif [[ -n "${LOCALAPPDATA:-}" ]]; then
  app_data="${LOCALAPPDATA//\\//}/$product"
else
  app_data="${XDG_DATA_HOME:-${HOME:-}/.local/share}/$product"
fi
credential_file=".credentials.json"

listing="$(mktemp)"
trap 'rm -f "$listing"' EXIT

append_found() {
  local -n found="$1"
  local directory="$2"
  shift 2
  if ! find "$directory" "$@" -print0 | sort -z >"$listing"; then
    echo "error: cannot list $directory completely, so the sweep stops without a result" >&2
    exit 1
  fi
  mapfile -d '' -t -O "${#found[@]}" found <"$listing"
}

collect_temps() {
  local dir="$1" pattern="${2:-.*.tmp}" target="${3:-files}"
  [[ -d "$dir" ]] || return 0
  append_found "$target" "$dir" -maxdepth 1 -name "$pattern" -type f
}

collect_root() {
  local root="$1"
  [[ -d "$root" ]] || return 0
  append_found files "$root" -type f \
    \( -name "*$credential_file" -o -name '*.incoming' -o -name '.*.tmp' \) \
    -not -path "*/recovery/*"
}

declare -a files=()
if [[ ${#roots[@]} -gt 0 ]]; then
  for root in "${roots[@]}"; do
    collect_root "$root"
  done
else

  [[ -f "$live_dir/$credential_file" ]] && files+=("$live_dir/$credential_file")
  collect_temps "$live_dir"

  state_root="${CLAUDE_CONFIG_DIR:-${HOME:-}}"
  if [[ -n "$state_root" ]] && ! [[ "$state_root" -ef "$live_dir" ]]; then
    collect_temps "$state_root" '.*claude*.tmp'
  fi

  if [[ -d "$profiles_root" ]]; then
    append_found files "$profiles_root" -mindepth 2 -maxdepth 2 -name "$credential_file" -type f
    declare -a profile_dirs=()
    append_found profile_dirs "$profiles_root" -mindepth 1 -maxdepth 1 -type d
    for dir in "${profile_dirs[@]}"; do
      collect_temps "$dir"
    done
  fi

fi

declare -a state_dirs=("$app_data")
[[ ${#roots[@]} -eq 0 ]] || state_dirs=("${roots[@]}")

declare -a quarantine_files=()
for state_dir in "${state_dirs[@]}"; do
  directory="$state_dir/quarantine"
  [[ -d "$directory" ]] || continue
  append_found quarantine_files "$directory" -type f
done
[[ ${#roots[@]} -gt 0 ]] || files+=("${quarantine_files[@]}")

declare -A holders=()
duplicates=0
unreadable=0
empty_hash="$(printf '' | sha256sum | cut -c1-64)"
for file in "${files[@]}"; do
  if ! hash="$(jq -j '.claudeAiOauth.refreshToken // empty' -- "$file" 2>/dev/null | sha256sum | cut -c1-64)"; then
    echo "unreadable $file" >&2
    unreadable=$((unreadable + 1))
    continue
  fi
  if [[ -z "$hash" || "$hash" == "$empty_hash" ]]; then
    echo "no refresh token in $file" >&2
    continue
  fi
  if [[ -n "${holders[$hash]:-}" ]]; then
    duplicates=$((duplicates + 1))
    echo "duplicate token family ${hash:0:12}: ${holders[$hash]} and $file" >&2
  else
    holders[$hash]="$file"
  fi
done

echo "files=${#files[@]} distinct=${#holders[@]} duplicates=$duplicates unreadable=$unreadable"

declare -a recovery_roots=()
for directory in "${state_dirs[@]}"; do
  recovery_roots+=("$directory/recovery" "$directory/recovery/stale")
done

declare -a recovery_files=()
for directory in "${recovery_roots[@]}"; do
  [[ -d "$directory" ]] || continue
  append_found recovery_files "$directory" -maxdepth 1 -name "*$credential_file" -type f
  collect_temps "$directory" '.*.tmp' recovery_files
done
for entry in "${recovery_files[@]}"; do
  echo "recovery file $(basename "$entry") in $(basename "$(dirname "$entry")")" >&2
done
echo "recovery=${#recovery_files[@]}"

for entry in "${quarantine_files[@]}"; do
  echo "quarantined $(basename "$(dirname "$entry")")/$(basename "$entry")" >&2
done
echo "quarantine=${#quarantine_files[@]}"

[[ "$duplicates" -eq 0 && "$unreadable" -eq 0 ]]
