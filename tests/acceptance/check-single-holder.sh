#!/usr/bin/env bash
set -euo pipefail

product="claude-code-account-rotation"
declare -a roots=()
declare -a positional=()
while [[ $# -gt 0 ]]; do
  case "$1" in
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

fingerprint() {
  jq -j '.claudeAiOauth.refreshToken // empty' -- "$1" 2>/dev/null | sha256sum | cut -c1-64
}

collect_temps() {
  local dir="$1" pattern="${2:-.*.tmp}" entry
  local -n target="${3:-files}"
  [[ -d "$dir" ]] || return 0
  while IFS= read -r -d '' entry; do
    target+=("$entry")
  done < <(find "$dir" -maxdepth 1 -name "$pattern" -type f -print0 | sort -z)
}

collect_root() {
  local root="$1" entry
  [[ -d "$root" ]] || return 0
  while IFS= read -r -d '' entry; do
    files+=("$entry")
  done < <(find "$root" -type f \
    \( -name "*$credential_file" -o -name '*.incoming' -o -name '.*.tmp' \) \
    -not -path "*/recovery/*" -print0 | sort -z)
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
    while IFS= read -r -d '' file; do
      files+=("$file")
    done < <(find "$profiles_root" -mindepth 2 -maxdepth 2 -name "$credential_file" -type f -print0 | sort -z)
    while IFS= read -r -d '' dir; do
      collect_temps "$dir"
    done < <(find "$profiles_root" -mindepth 1 -maxdepth 1 -type d -print0 | sort -z)
  fi

fi

declare -a quarantine_roots=()
if [[ ${#roots[@]} -gt 0 ]]; then
  for root in "${roots[@]}"; do
    quarantine_roots+=("$root/quarantine")
  done
else
  quarantine_roots+=("$app_data/quarantine")
fi

declare -a quarantine_files=()
for directory in "${quarantine_roots[@]}"; do
  [[ -d "$directory" ]] || continue
  while IFS= read -r -d '' entry; do
    quarantine_files+=("$entry")
    [[ ${#roots[@]} -gt 0 ]] || files+=("$entry")
  done < <(find "$directory" -type f -print0 | sort -z)
done

declare -A holders=()
duplicates=0
unreadable=0
for file in "${files[@]}"; do
  # shellcheck disable=SC2310
  if ! hash="$(fingerprint "$file")"; then
    echo "unreadable $file" >&2
    unreadable=$((unreadable + 1))
    continue
  fi
  if [[ -z "$hash" || "$hash" == "$(printf '' | sha256sum | cut -c1-64)" ]]; then
    echo "no refresh token in $file" >&2
    continue
  fi
  if [[ -n "${holders[$hash]:-}" ]]; then
    duplicates=$((duplicates + 1))
    echo "duplicate lineage ${hash:0:12}: ${holders[$hash]} and $file" >&2
  else
    holders[$hash]="$file"
  fi
done

echo "files=${#files[@]} distinct=${#holders[@]} duplicates=$duplicates unreadable=$unreadable"

declare -a recovery_roots=()
if [[ ${#roots[@]} -gt 0 ]]; then
  for root in "${roots[@]}"; do
    recovery_roots+=("$root/recovery" "$root/recovery/stale")
  done
else
  recovery_roots+=("$app_data/recovery" "$app_data/recovery/stale")
fi

declare -a recovery_files=()
for directory in "${recovery_roots[@]}"; do
  [[ -d "$directory" ]] || continue
  while IFS= read -r -d '' entry; do
    recovery_files+=("$entry")
  done < <(find "$directory" -maxdepth 1 -name "*$credential_file" -type f -print0 | sort -z)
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
