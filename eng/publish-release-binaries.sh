#!/usr/bin/env bash
set -euo pipefail

: "${VERSION:?VERSION is required}"

repo_root="$(pwd)"
revision="$(git rev-parse HEAD)"
work_root="$(mktemp -d)"
trap 'rm -rf "$work_root"' EXIT

dotnet restore src/ClaudeCodeAccountRotation.App --locked-mode --nologo

rids=(linux-x64 linux-arm64 win-x64)
pids=()

for rid in "${rids[@]}"; do
  rid_dir="$work_root/$rid"
  mkdir -p "$rid_dir"
  cp -a .shared-files src eng Directory.Build.props Directory.Build.targets Directory.Packages.props global.json nuget.config "$rid_dir/"
  rm -rf "$rid_dir"/src/*/bin "$rid_dir"/src/*/obj
  (
    cd "$rid_dir"
    dotnet publish src/ClaudeCodeAccountRotation.App \
      -c Release -r "$rid" --self-contained true \
      -p:PublishSingleFile=true \
      -p:IncludeNativeLibrariesForSelfExtract=true \
      -p:RunAnalyzers=false \
      -p:SourceRevisionId="$revision" \
      -p:Version="$VERSION" \
      -o "$repo_root/publish/$rid"
  ) >"$work_root/$rid.log" 2>&1 &
  pids+=("$!")
done

status=0
for i in "${!rids[@]}"; do
  rid="${rids[$i]}"
  if wait "${pids[$i]}"; then
    cat "$work_root/$rid.log"
  else
    echo "=== publish failed for $rid ===" >&2
    cat "$work_root/$rid.log" >&2
    status=1
  fi
done
if [[ "$status" -ne 0 ]]; then
  exit "$status"
fi

mkdir -p dist
cp publish/linux-x64/claude-code-account-rotation dist/claude-code-account-rotation-linux-x64
cp publish/linux-arm64/claude-code-account-rotation dist/claude-code-account-rotation-linux-arm64
cp publish/win-x64/claude-code-account-rotation.exe dist/claude-code-account-rotation-win-x64.exe
cp src/ClaudeCodeAccountRotation.App/config.template.json dist/config.template.json
cp src/ClaudeCodeAccountRotation.App/follower-log dist/claude-code-account-rotation-follower-log
cp src/ClaudeCodeAccountRotation.App/leader-bridge.mjs dist/claude-code-account-rotation-leader-bridge.mjs
