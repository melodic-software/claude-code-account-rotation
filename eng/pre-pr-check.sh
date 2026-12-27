#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

sh_list="$(git ls-files '*.sh' '*.bash')"
if [[ -z "$sh_list" ]]; then
  echo "pre-pr-check: git ls-files returned no shell scripts" >&2
  exit 1
fi
mapfile -t sh_files <<<"$sh_list"
for f in "${sh_files[@]}"; do
  if [[ -f "$f" ]]; then
    bash -n "$f"
  fi
done

js_list="$(git ls-files 'eng/*.mjs' 'src/ClaudeCodeAccountRotation.App/wwwroot/*.js' 'src/ClaudeCodeAccountRotation.App/wwwroot/**/*.js')"
if [[ -z "$js_list" ]]; then
  echo "pre-pr-check: git ls-files returned no JS/MJS files" >&2
  exit 1
fi
mapfile -t js_files <<<"$js_list"
for f in "${js_files[@]}"; do
  if [[ -f "$f" ]]; then
    node --check "$f"
  fi
done

node -e '
const { execFileSync } = require("node:child_process");
const fs = require("node:fs");
const files = execFileSync("git", ["ls-files", "*.json"], { encoding: "utf8" })
  .trim()
  .split("\n")
  .filter(Boolean);
for (const file of files) {
  if (!fs.existsSync(file)) continue;
  try {
    JSON.parse(fs.readFileSync(file, "utf8"));
  } catch (error) {
    console.error("pre-pr-check: invalid JSON in " + file + ": " + error.message);
    process.exitCode = 1;
  }
}
'

node --test tests/js/*.test.js

if [[ -x node_modules/.bin/tsc ]]; then
  ./node_modules/.bin/tsc --noEmit
else
  echo "SKIP: node_modules/.bin/tsc unavailable; TypeScript typecheck skipped (CI runs it)" >&2
fi

if dotnet --version >/dev/null 2>&1; then
  dotnet restore ClaudeCodeAccountRotation.slnx --locked-mode --nologo -v quiet
  dotnet test ClaudeCodeAccountRotation.slnx -c Release --no-restore --nologo -v minimal
else
  echo "SKIP: pinned .NET SDK (global.json) unavailable; .NET build and test skipped (CI runs them)" >&2
fi
