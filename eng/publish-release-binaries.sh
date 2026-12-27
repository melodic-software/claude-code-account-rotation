#!/usr/bin/env bash
set -euo pipefail

: "${VERSION:?VERSION is required}"

for rid in linux-x64 linux-arm64 win-x64; do
  dotnet publish src/ClaudeCodeAccountRotation.App \
    -c Release -r "$rid" --self-contained true \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:Version="$VERSION" \
    -o "publish/$rid"
done

mkdir -p dist
cp publish/linux-x64/claude-code-account-rotation dist/claude-code-account-rotation-linux-x64
cp publish/linux-arm64/claude-code-account-rotation dist/claude-code-account-rotation-linux-arm64
cp publish/win-x64/claude-code-account-rotation.exe dist/claude-code-account-rotation-win-x64.exe
cp src/ClaudeCodeAccountRotation.App/config.template.json dist/config.template.json
cp src/ClaudeCodeAccountRotation.App/follower-log dist/claude-code-account-rotation-follower-log
