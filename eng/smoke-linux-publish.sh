#!/usr/bin/env bash
set -euo pipefail

repository_root="$(git -C "$(dirname "${BASH_SOURCE[0]}")" rev-parse --show-toplevel)"
cd "$repository_root"

work="$(mktemp -d)"
follower_pid=""
cleanup() {
  if [[ -n "$follower_pid" ]]; then
    # The follower may already be gone, and its exit status after the signal is
    # not the smoke's result. Wait for it: it writes under $work while it stops.
    kill "$follower_pid" 2>/dev/null || true
    wait "$follower_pid" 2>/dev/null || true
  fi
  rm -rf "$work"
}
trap cleanup EXIT

dotnet restore src/ClaudeCodeAccountRotation.App --locked-mode

dotnet publish src/ClaudeCodeAccountRotation.App \
  -c Release -r linux-x64 --self-contained false --no-restore \
  -o "$work/publish"

mkdir -p "$work/live" "$work/appdata" "$work/store/.transit/wsl"

cat >"$work/appdata/config.json" <<JSON
{
  "role": "follower",
  "liveConfigDirectory": "$work/live",
  "stateFilePath": "$work/.claude.json",
  "appDataDirectory": "$work/appdata",
  "profilesRoot": "$work/profiles",
  "mailbox": "$work/store/.transit/wsl"
}
JSON

port=48299
test -x "$work/publish/claude-code-account-rotation"
if [[ "$(uname -m)" == "x86_64" ]]; then
  "$work/publish/claude-code-account-rotation" --config "$work/appdata/config.json" --port "$port" \
    >"$work/follower.log" 2>&1 &
else
  dotnet publish src/ClaudeCodeAccountRotation.App \
    -c Release --no-restore \
    -o "$work/publish-portable"
  dotnet "$work/publish-portable/claude-code-account-rotation.dll" --config "$work/appdata/config.json" --port "$port" \
    >"$work/follower.log" 2>&1 &
fi
follower_pid=$!

for _ in $(seq 1 60); do
  if curl -fsS -o /dev/null "http://127.0.0.1:$port/healthz"; then
    break
  fi
  if ! kill -0 "$follower_pid" 2>/dev/null; then
    echo "smoke-linux-publish: the follower exited before it served:" >&2
    cat "$work/follower.log" >&2
    exit 1
  fi
  sleep 1
done

token="$(sed -n '2p' "$work/appdata/instance.url" | tr -d '\r\n')"
status="$(printf 'header = "Authorization: Bearer %s"\n' "$token" | curl --config - -s -o "$work/dashboard.json" -w '%{http_code}' "http://127.0.0.1:$port/api/dashboard")"
if [[ "$status" != "200" ]]; then
  echo "smoke-linux-publish: /api/dashboard answered $status" >&2
  cat "$work/follower.log" >&2
  exit 1
fi

if ! grep -q '"role":"follower"' "$work/dashboard.json"; then
  echo "smoke-linux-publish: the dashboard is not a follower's:" >&2
  cat "$work/dashboard.json" >&2
  exit 1
fi

node eng/verify-live.mjs --instance-file "$work/appdata/instance.url" --role follower

echo "smoke-linux-publish: the linux-x64 publish passed follower live verification."
