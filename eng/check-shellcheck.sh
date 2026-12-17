#!/usr/bin/env bash
set -euo pipefail

: "${STANDARDS_PATH:?STANDARDS_PATH is required}"

cleanup() {
  rm -f -- .shellcheckrc
}
trap cleanup EXIT

cp -- "$STANDARDS_PATH/.shellcheckrc" .shellcheckrc
git ls-files -z -- '*.sh' | xargs -0 shellcheck
shellcheck --shell=sh src/ClaudeCodeAccountRotation.App/follower-log
