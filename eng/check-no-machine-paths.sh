#!/usr/bin/env bash
set -euo pipefail

repository_root="$(git -C "$(dirname "${BASH_SOURCE[0]}")" rev-parse --show-toplevel)"
cd "$repository_root"

pattern='(^|[^A-Za-z])[A-Za-z]:[\\/]|[\\/]Users[\\/][A-Za-z0-9._-]+|/home/[A-Za-z0-9._-]+'
name_args=()
if [[ -n "${CHECK_NO_MACHINE_PATHS_NAMES:-}" ]]; then
  IFS=',' read -r -a extra_names <<<"$CHECK_NO_MACHINE_PATHS_NAMES"
  for name in "${extra_names[@]}"; do
    [[ -n "$name" ]] && name_args+=(-e "$name")
  done
fi

batch_grep() {
  git ls-files -z --cached --others --exclude-standard | xargs -0 grep -lI "$@" -- 2>&1 || true
}

batch_output="$(batch_grep -E -e "$pattern")"
if ((${#name_args[@]} > 0)); then
  batch_output+="$(batch_grep -F "${name_args[@]}")"
fi

findings=0
if [[ -n "$batch_output" ]]; then
  while IFS= read -r -d '' file; do
    if grep -InE "$pattern" -- "$file"; then
      findings=1
    fi
    if ((${#name_args[@]} > 0)) && grep -InF "${name_args[@]}" -- "$file"; then
      findings=1
    fi
  done < <(git ls-files -z --cached --others --exclude-standard)
fi

if [[ "$findings" -ne 0 ]]; then
  echo "check-no-machine-paths: machine-specific path or name found in the files above." >&2
  exit 1
fi

echo "check-no-machine-paths: clean."
