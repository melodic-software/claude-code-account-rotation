#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

node --test tests/js/*.test.js

if [[ -x node_modules/.bin/tsc ]]; then
  standards="${STANDARDS_DIR:-$(git rev-parse --git-path info/lefthook-remotes/standards-main)}"
  node "$standards/components/shared-files/fetch-shared-files.mjs"
  ./node_modules/.bin/tsc --noEmit
else
  echo "SKIP: node_modules/.bin/tsc unavailable; TypeScript typecheck skipped (CI runs it)" >&2
fi

if dotnet --version >/dev/null 2>&1; then
  dotnet restore ClaudeCodeAccountRotation.slnx --locked-mode --nologo -v quiet
  dotnet build ClaudeCodeAccountRotation.slnx -c Release --no-restore --nologo -v minimal -p:UseMicrosoftTestingPlatformRunner=true
  for project in tests/*/*.Tests.csproj; do
    dotnet run --project "$project" -c Release --no-build
  done
else
  echo "SKIP: pinned .NET SDK (global.json) unavailable; .NET build and test skipped (CI runs them)" >&2
fi
