#!/usr/bin/env bash
# shellcheck disable=SC2310
set -euo pipefail
shopt -s inherit_errexit

usage() {
  cat <<'EOF'
usage: wsl-switch-acceptance.sh --leader <win-dir> --follower <linux-dir-in-distro> [--distro D] [--switches N] [--keep]

The only script under tests/acceptance/ that touches no real root and can run
unattended (~40 minutes; nothing under tests/acceptance/ runs in CI). Drives a
real Windows leader and WSL follower over the real 9P mount on temp roots and
fake credential pairs, with a non-existent claudeExecutable so no real CLI is
ever started.

Build and run (from the Windows side):
  dotnet publish src/ClaudeCodeAccountRotation.App -c Release -r win-x64 --self-contained false -o <win>
  dotnet publish src/ClaudeCodeAccountRotation.App -c Release -r linux-x64 --self-contained true -o <linux>
  # Copy <linux> into the distro off the mount. Publish writes
  # claude-code-account-rotation-follower-log beside the binary; this script
  # copies it from the repo tree if it is missing, and marks both executable.
  bash tests/acceptance/wsl-switch-acceptance.sh --leader <win> --follower <linux-inside-distro>

Constraints:
  - Must run on Windows and call into WSL via wsl.exe (forced: the leader binds
    loopback only and under default WSL NAT a distro process cannot reach
    Windows loopback). The single-holder sweep needs every root at once, so it
    runs inside the distro, where all of them are readable.
  - The follower build is self-contained because the distro's runtime need not
    match the leader's SDK (eng/smoke-linux-publish.sh and CI cover
    framework-dependent linux-x64).
  - Both binaries must be published from the same commit: the leader restarts a
    side on another version and refuses an unsupported wire protocol.

Options:
  --leader <dir>    Published Windows leader directory (contains .exe).
  --follower <dir>  Published Linux follower directory inside the WSL distro.
  --distro <name>   WSL distribution name (default: first distro from wsl.exe).
  --switches <n>    Switches per side after crash/gate rows (default: 20).
  --keep            Keep temp roots and all process logs after exit (for debugging failures).
  -h, --help        Print this usage text and exit.

Fault injection (this script sets these for the processes it starts; the program
reads them only from the environment, never from config.json):
  CCAR_FAIL_AFTER_STEP              Names one ImportStep or WslSwitchStep and kills the process at it;
                                    <step>:before-journal kills it before the journal records the step.
  CCAR_CORRUPT_EXPORT_BEFORE_GATE   Truncates the exported pair between the follower's Exported answer and
                                    the leader's native read, the one window no external script can hit
                                    deterministically.
EOF
}

leader_publish=""
follower_publish=""
distro=""
switches=20
keep_roots="no"
while [[ $# -gt 0 ]]; do
  case "$1" in
    -h | --help)
      usage
      exit 0
      ;;
    --leader)
      leader_publish="${2:?--leader needs a directory}"
      shift 2
      ;;
    --follower)
      follower_publish="${2:?--follower needs a directory}"
      shift 2
      ;;
    --distro)
      distro="${2:?--distro needs a name}"
      shift 2
      ;;
    --switches)
      switches="${2:?--switches needs a number}"
      shift 2
      ;;
    --keep)
      keep_roots="yes"
      shift
      ;;
    *)
      echo "usage: $0 --leader <dir> --follower <linux dir> [--distro D] [--switches N] [--keep]" >&2
      exit 2
      ;;
  esac
done
[[ -n "$leader_publish" && -n "$follower_publish" ]] || {
  echo "usage: $0 --leader <dir> --follower <linux dir> [--distro D] [--switches N] [--keep]" >&2
  exit 2
}

leader_exe="$leader_publish/claude-code-account-rotation.exe"
[[ -f "$leader_exe" ]] || {
  echo "no leader binary at $leader_exe" >&2
  exit 2
}

[[ -n "$distro" ]] || distro="$(wsl.exe --list --quiet 2>/dev/null | tr -d '\000\r' | head -1)"
[[ -n "$distro" ]] || {
  echo "no WSL distribution found" >&2
  exit 2
}
wsl_user="$(wsl.exe -d "$distro" -e bash -c 'whoami' 2>/dev/null | tr -d '\000\r')"
[[ -n "$wsl_user" ]] || {
  echo "could not read the distro's user" >&2
  exit 2
}

wsl_run() { wsl.exe -d "$distro" -u "$wsl_user" -e bash -lc "$1" 2>&1 | tr -d '\000\r'; }

windows_profile="${USERPROFILE:-}"
[[ -n "$windows_profile" ]] || {
  echo "USERPROFILE is not set" >&2
  exit 2
}
windows_profile="${windows_profile//\\//}"
run_id="ccar-accept-$$"
win_root_native="$windows_profile/AppData/Local/Temp/$run_id"
drive="$(printf '%s' "${win_root_native:0:1}" | tr '[:upper:]' '[:lower:]')"
win_root_here="/$drive${win_root_native:2}"
win_root_wsl="/mnt/$drive${win_root_native:2}"

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
here_drive="$(printf '%s' "${here:1:1}" | tr '[:upper:]' '[:lower:]')"
holder_script_wsl="/mnt/$here_drive${here:2}/check-single-holder.sh"

store_here="$win_root_here/store"
store_native="$win_root_native/store"
store_wsl="$win_root_wsl/store"
win_live_here="$win_root_here/live"
win_appdata_here="$win_root_here/appdata"
mailbox_here="$store_here/.transit/wsl"
mailbox_wsl="$store_wsl/.transit/wsl"
wsl_root="/tmp/$run_id"
wsl_live="$wsl_root/live"
wsl_appdata="$wsl_root/appdata"
follower_exe="$follower_publish/claude-code-account-rotation"
follower_wrapper="$follower_publish/claude-code-account-rotation-follower-log"
repo="$(cd "$here/../.." && pwd)"
repo_drive="$(printf '%s' "${repo:1:1}" | tr '[:upper:]' '[:lower:]')"
wrapper_src_wsl="/mnt/$repo_drive${repo:2}/src/ClaudeCodeAccountRotation.App/follower-log"
wsl_run "test -f '$follower_wrapper' || cp -f '$wrapper_src_wsl' '$follower_wrapper'; chmod +x '$follower_wrapper' '$follower_exe'; test -x '$follower_wrapper'" >/dev/null ||
  {
    echo "the follower wrapper is not executable at $follower_wrapper" >&2
    exit 2
  }

leader_port=48411
follower_port=48412
leader_url="http://127.0.0.1:$leader_port"
follower_url="http://127.0.0.1:$follower_port"
header="X-Claude-Code-Account-Rotation: 1"

leader_token() {
  sed -n '2p' "$win_appdata_here/instance.url" 2>/dev/null | tr -d '\r\n' || true
}

follower_token() {
  wsl.exe -d "$distro" -u "$wsl_user" --exec cat -- "$wsl_appdata/instance.url" 2>/dev/null |
    tr -d '\000\r' | sed -n '2p' | tr -d '\n' || true
}

curl_with_token() {
  local token="$1"
  shift
  printf 'header = "Authorization: Bearer %s"\n' "$token" | curl --config - "$@"
}

log_dir="$win_root_here/logs"
leader_pid=""
follower_wrapper_pid=""
failures=0

say() { printf '%s %s\n' "$(date -u +%H:%M:%S)" "$*"; }
fail() {
  failures=$((failures + 1))
  printf '%s FAIL %s\n' "$(date -u +%H:%M:%S)" "$*"
}

stop_leader() {
  [[ -n "$leader_pid" ]] || return 0
  kill -9 "$leader_pid" 2>/dev/null || true
  wait "$leader_pid" 2>/dev/null || true
  leader_pid=""
}

stop_follower() {
  wsl_run "[ -f '$wsl_root/follower.pid' ] && kill -9 \$(cat '$wsl_root/follower.pid') 2>/dev/null; rm -f '$wsl_root/follower.pid'; true" >/dev/null 2>&1 || true
  if [[ -n "$follower_wrapper_pid" ]]; then
    kill -9 "$follower_wrapper_pid" 2>/dev/null || true
    wait "$follower_wrapper_pid" 2>/dev/null || true
    follower_wrapper_pid=""
  fi
}

# shellcheck disable=SC2317,SC2329 # Invoked by cleanup trap (SC2317 on shellcheck <0.10).
free_follower_port() {
  wsl_run "for pid in \$(ss -ltnp 2>/dev/null | sed -n 's/.*:$follower_port .*pid=\([0-9]*\).*/\1/p' | sort -u); do kill -9 \"\$pid\" 2>/dev/null; done; true" >/dev/null 2>&1 || true
}

# shellcheck disable=SC2317,SC2329 # Invoked by EXIT trap.
cleanup() {
  stop_leader || true
  stop_follower || true
  free_follower_port || true
  if [[ "$keep_roots" == "yes" ]]; then
    printf 'kept: %s (and %s inside the distro)\n' "$win_root_here" "$wsl_root"
    return
  fi

  rm -rf "$win_root_here" 2>/dev/null || true
  wsl_run "rm -rf '$wsl_root'" >/dev/null 2>&1 || true
}
trap cleanup EXIT

for port_in_use in "$leader_port" "$follower_port"; do
  if curl -fsS --max-time 2 "http://127.0.0.1:$port_in_use/healthz" >/dev/null 2>&1 ||
    curl -fsS --max-time 2 "http://127.0.0.1:$port_in_use/api/dashboard" >/dev/null 2>&1; then
    echo "something is already answering on port $port_in_use; stop it before running this" >&2
    exit 2
  fi
done

mkdir -p "$store_here" "$win_live_here" "$win_appdata_here" "$mailbox_here" "$log_dir"
wsl_run "mkdir -p '$wsl_live' '$wsl_appdata'" >/dev/null

write_pair() {
  local path="$1" token="$2" now
  now="$(date +%s)"
  mkdir -p "$(dirname "$path")"
  printf '{"claudeAiOauth":{"accessToken":"access-%s","refreshToken":"%s","expiresAt":%s,"refreshTokenExpiresAt":%s,"scopes":["user:inference"]}}\n' \
    "$token" "$token" "$(((now + 8 * 3600) * 1000))" "$(((now + 28 * 24 * 3600) * 1000))" >"$path"
}

write_profile() {
  local folder="$1" email="$2"
  mkdir -p "$folder"
  printf '{"accountUuid":"uuid-%s","emailAddress":"%s","organizationRateLimitTier":"default_claude_max_20x"}\n' \
    "$email" "$email" >"$folder/profile.json"
}

accounts=()
for index in 1 2 3 4 5 6; do
  email="acct$index@example.com"
  accounts+=("$email")
  write_profile "$store_here/$email" "$email"
  write_pair "$store_here/$email/.credentials.json" "refresh-$email-$run_id"
done
printf '{"numStartups":7}\n' >"$win_root_here/.claude.json"

cat >"$win_root_here/leader-config.json" <<JSON
{
  "liveConfigDirectory": "$win_root_native/live",
  "stateFilePath": "$win_root_native/.claude.json",
  "profilesRoot": "$store_native",
  "appDataDirectory": "$win_root_native/appdata",
  "listenPort": $leader_port,
  "claudeExecutable": "$win_root_native/no-claude-here.cmd",
  "store": { "shared": true },
  "role": "leader",
  "peers": [
    {
      "side": "wsl",
      "baseAddress": "$follower_url",
      "storePathFromPeer": "$store_wsl",
      "launch": {
        "distribution": "$distro",
        "user": "$wsl_user",
        "executablePath": "$follower_exe",
        "port": $follower_port,
        "configPath": "$win_root_wsl/follower-config.json"
      }
    }
  ]
}
JSON

cat >"$win_root_here/follower-config.json" <<JSON
{
  "role": "follower",
  "liveConfigDirectory": "$wsl_live",
  "stateFilePath": "$wsl_root/.claude.json",
  "appDataDirectory": "$wsl_appdata",
  "profilesRoot": "$wsl_root/profiles",
  "listenPort": $follower_port,
  "mailbox": "$mailbox_wsl"
}
JSON

wait_for() {
  local url="$1" attempts="${2:-120}" index
  for index in $(seq 1 "$attempts"); do
    if curl -fsS --max-time 2 "$url" >/dev/null 2>&1; then
      return 0
    fi
    sleep 0.5
  done
  return 1
}

wait_for_follower_dashboard() {
  local index token
  for index in $(seq 1 120); do
    token="$(follower_token)"
    if [[ -n "$token" ]] && curl_with_token "$token" -fsS --max-time 2 "$follower_url/api/dashboard" >/dev/null 2>&1; then
      return 0
    fi
    sleep 0.5
  done
  return 1
}

start_follower() {
  local fail_after="${1:-}" log
  log="$log_dir/follower-$(date -u +%H%M%S)-$RANDOM.log"
  wsl.exe -d "$distro" -u "$wsl_user" -e bash -c \
    "cd '$wsl_root' && echo \$\$ > follower.pid; exec env CCAR_FAIL_AFTER_STEP='$fail_after' '$follower_exe' --config '$win_root_wsl/follower-config.json'" \
    >"$log" 2>&1 &
  follower_wrapper_pid=$!
  wait_for_follower_dashboard || {
    fail "the follower did not come up; see $log"
    return 1
  }
}

start_leader() {
  local fail_after="${1:-}" corrupt="${2:-}" log
  log="$log_dir/leader-$(date -u +%H%M%S)-$RANDOM.log"
  if [[ -n "$corrupt" ]]; then
    CCAR_FAIL_AFTER_STEP="$fail_after" CCAR_CORRUPT_EXPORT_BEFORE_GATE=1 \
      "$leader_exe" --config "$win_root_here/leader-config.json" >"$log" 2>&1 &
  else
    CCAR_FAIL_AFTER_STEP="$fail_after" \
      "$leader_exe" --config "$win_root_here/leader-config.json" >"$log" 2>&1 &
  fi
  leader_pid=$!
  leader_log="$log"
  wait_for "$leader_url/healthz" || {
    fail "the leader did not come up; see $log"
    return 1
  }
}

leader_post() {
  local path="$1" max_seconds="$2" code
  code="$(curl_with_token "$(leader_token)" -sS -o /dev/null -w '%{http_code}' --max-time "$max_seconds" -X POST -H "$header" \
    "$leader_url/api/$path" 2>/dev/null || echo "000")"
  printf '%s' "${code: -3}"
}

wsl_switch() { leader_post "sides/wsl/accounts/$1/switch" 180; }

windows_switch() { leader_post "accounts/$1/switch" 120; }

wsl_release() { leader_post "sides/wsl/release" 180; }

side_online() {
  curl_with_token "$(leader_token)" -fsS --max-time 5 "$leader_url/api/sides/wsl" 2>/dev/null |
    sed -n 's/.*"online":\([a-z]*\).*/\1/p' | head -1
}

poll_leader() { curl_with_token "$(leader_token)" -fsS --max-time 60 "$leader_url/api/dashboard" >/dev/null 2>&1 || true; }

follower_live_account() {
  local body
  body="$(curl_with_token "$(follower_token)" -fsS --max-time 5 "$follower_url/api/dashboard" 2>/dev/null || true)"
  [[ -n "$body" ]] || {
    echo "unreachable"
    return
  }
  printf '%s' "$body" | sed -n 's/.*"liveAccount":"\([^"]*\)".*/\1/p' | head -1 | grep . || echo "none"
}

fingerprint_of() {
  [[ -f "$1" ]] || {
    echo "absent"
    return
  }
  sed -n 's/.*"refreshToken":"\([^"]*\)".*/\1/p' "$1" | head -1 | tr -d '\n' | sha256sum | cut -c1-12
}

mailbox_file_count() { find "$store_here/.transit" -type f 2>/dev/null | wc -l | tr -d ' '; }

journals_are_clear() {
  [[ -f "$win_appdata_here/state/wsl-switch-journal.json" ]] && return 1
  local open
  open="$(wsl_run "[ -f '$wsl_appdata/state/import-journal.json' ] && echo open || echo clear")"
  [[ "$open" == "clear" ]]
}

settle() {
  local attempts="${1:-60}" index
  for index in $(seq 1 "$attempts"); do
    poll_leader
    if journals_are_clear && [[ "$(mailbox_file_count)" == "0" ]]; then
      return 0
    fi
    sleep 1
  done
  return 1
}

expect() {
  local what="$1" want="$2" got="$3"
  if [[ "$want" == "$got" ]]; then
    say "ok: $what"
  else
    fail "$what: wanted '$want', got '$got'"
  fi
}

next_parked() {
  local held="$1" candidate
  for candidate in "${accounts[@]}"; do
    if [[ "$candidate" != "$held" && -f "$store_here/$candidate/.credentials.json" ]]; then
      printf '%s' "$candidate"
      return 0
    fi
  done
  return 1
}

check_row() {
  local label="$1" victim="$2" incoming="$3" after
  after="$(follower_live_account)"
  if [[ "$after" == "$incoming" ]]; then
    say "  ok: $label resolved forward; $incoming is live on the follower"
  elif [[ "$after" == "$victim" ]]; then
    expect "  $label unwound and $incoming is parked again" "present" \
      "$(present_or_absent "$store_here/$incoming/.credentials.json")"
  else
    fail "$label left the follower holding '$after', which is neither side of the hand-off"
  fi
}

present_or_absent() { [[ -f "$1" ]] && echo present || echo absent; }

check_release_row() {
  local label="$1" held="$2" after
  after="$(follower_live_account)"
  if [[ "$after" == "none" ]]; then
    expect "  $label resolved forward; $held is parked in its slot" "present" \
      "$(present_or_absent "$store_here/$held/.credentials.json")"
    expect "  $label left no holder record over it" "absent" "$(present_or_absent "$store_here/$held/holder.json")"
  elif [[ "$after" == "$held" ]]; then
    expect "  $label unwound; $held is still with that side" "absent" \
      "$(present_or_absent "$store_here/$held/.credentials.json")"
    expect "  $label kept the holder record that says where it is" "present" \
      "$(present_or_absent "$store_here/$held/holder.json")"
  else
    fail "$label left the follower holding '$after', which is neither side of the release"
  fi
}

leader_release_row() {
  local held="$1"
  stop_leader
  start_leader "Imported:before-journal" || exit 1
  say "  Imported:before-journal: the release answered $(wsl_release) with the leader killed mid-hand-off"
  stop_leader
  start_leader || exit 1
  if settle 90; then
    check_release_row "Imported:before-journal" "$held"
  else
    fail "the leader's release row did not settle"
  fi
}

crash_row() {
  local who="$1" timing="$2" phase="$3" victim incoming
  victim="$(follower_live_account)"
  if ! incoming="$(next_parked "$victim")"; then
    fail "no parked account left for $timing"
    return 1
  fi

  "stop_$who"
  "start_$who" "$timing" || {
    fail "the $who would not start for $timing"
    return 0
  }
  say "  $timing: the switch answered $(wsl_switch "$incoming") with the $who killed $phase"
  "stop_$who"
  "start_$who" || {
    fail "the $who would not restart after $timing"
    return 0
  }
  if settle 90; then
    check_row "$timing" "$victim" "$incoming"
  else
    fail "$timing did not settle: a journal or the mailbox still holds something"
  fi
}

leader_log=""
say "distro=$distro store=$store_here follower-live=$wsl_live"
start_follower || exit 1
start_leader || exit 1

say "iteration 1: an empty follower live directory"
first="${accounts[0]}"
expect "the first WSL switch returns 200" "200" "$(wsl_switch "$first")"
expect "the follower holds the first account" "$first" "$(follower_live_account)"
expect "nothing was left in a mailbox" "0" "$(mailbox_file_count)"
journals_are_clear || fail "a journal was left open after the first switch"

say "the export-gate corruption iteration"
before_wsl="$(follower_live_account)"
before_win_live="$(fingerprint_of "$win_live_here/.credentials.json")"
target="$(next_parked "$before_wsl")"
stop_leader
start_leader "" "1" || exit 1
expect "a corrupted export is refused with 409" "409" "$(wsl_switch "$target")"
expect "the follower's live pair is unchanged" "$before_wsl" "$(follower_live_account)"
expect "the Windows live pair is unchanged" "$before_win_live" "$(fingerprint_of "$win_live_here/.credentials.json")"
expect "the refused target is back in its slot" "present" "$(present_or_absent "$store_here/$target/.credentials.json")"
expect "the refused target has no holder record" "absent" "$(present_or_absent "$store_here/$target/holder.json")"
expect "the mailbox is empty after the gate refused" "0" "$(mailbox_file_count)"
if grep -q "export gate refused" "$leader_log" 2>/dev/null; then
  say "ok: the leader logged the gate refusal"
else
  fail "the leader log carries no gate refusal"
fi
stop_leader
start_leader || exit 1

say "the follower crash rows"
for step in Planned Staged Exported Swapped Released Patched; do
  for timing in "$step" "$step:before-journal"; do
    crash_row follower "$timing" mid-import || break
  done
done

say "the leader crash rows"
for step in Claimed ExportVerified Imported Parked; do
  for timing in "$step" "$step:before-journal"; do
    crash_row leader "$timing" mid-hand-off || break
  done
done

say "the release rows"
held="$(follower_live_account)"
if [[ "$held" == "none" || "$held" == "unreachable" ]]; then
  fail "the follower holds nothing, so the release rows have nothing to hand back"
else
  expect "a release returns 200" "200" "$(wsl_release)"
  expect "the follower holds nothing afterwards" "none" "$(follower_live_account)"
  expect "the released account is back in its slot" "present" "$(present_or_absent "$store_here/$held/.credentials.json")"
  expect "the released account has no holder record" "absent" "$(present_or_absent "$store_here/$held/holder.json")"
  expect "nothing was left in a mailbox" "0" "$(mailbox_file_count)"
  journals_are_clear || fail "a journal was left open after the release"
  expect "a second release with nothing to hand back is refused" "409" "$(wsl_release)"

  say "the release export-gate corruption iteration"
  incoming="$(next_parked none)"
  expect "a switch back to $incoming returns 200" "200" "$(wsl_switch "$incoming")"
  settle 90 || fail "the switch before the release gate iteration did not settle"
  before_win_live="$(fingerprint_of "$win_live_here/.credentials.json")"
  stop_leader
  start_leader "" "1" || exit 1
  expect "a corrupted release export is refused with 409" "409" "$(wsl_release)"
  expect "the follower still holds its account" "$incoming" "$(follower_live_account)"
  expect "the Windows live pair is unchanged" "$before_win_live" "$(fingerprint_of "$win_live_here/.credentials.json")"
  expect "the refused account has no pair in its slot" "absent" "$(present_or_absent "$store_here/$incoming/.credentials.json")"
  expect "the refused release kept the holder record" "present" "$(present_or_absent "$store_here/$incoming/holder.json")"
  expect "the mailbox is empty after the gate refused" "0" "$(mailbox_file_count)"
  if grep -q "export gate refused" "$leader_log" 2>/dev/null; then
    say "ok: the leader logged the release gate refusal"
  else
    fail "the leader log carries no gate refusal for the release"
  fi
  stop_leader
  start_leader || exit 1

  say "the release crash rows"
  for timing in Exported:before-journal Swapped:before-journal Patched; do
    held="$(follower_live_account)"
    if [[ "$held" == "none" ]]; then
      if ! held="$(next_parked none)"; then
        fail "no parked account left for the release row $timing"
        break
      fi
      wsl_switch "$held" >/dev/null
      settle 90 || fail "the switch before the release row $timing did not settle"
    fi

    stop_follower
    start_follower "$timing" || {
      fail "the follower would not start for the release row $timing"
      continue
    }
    say "  $timing: the release answered $(wsl_release) with the follower killed mid-release"
    stop_follower
    start_follower || {
      fail "the follower would not restart after the release row $timing"
      continue
    }
    if settle 90; then
      check_release_row "$timing" "$held"
    else
      fail "the release row $timing did not settle: a journal or the mailbox still holds something"
    fi
  done

  say "the leader's release crash row"
  held="$(follower_live_account)"
  if [[ "$held" != "none" ]]; then
    leader_release_row "$held"
  elif held="$(next_parked none)"; then
    wsl_switch "$held" >/dev/null
    settle 90 || fail "the switch before the leader release row did not settle"
    leader_release_row "$held"
  else
    fail "no parked account left for the leader release row"
  fi
fi

say "$switches WSL switches"
for index in $(seq 1 "$switches"); do
  held="$(follower_live_account)"
  if ! incoming="$(next_parked "$held")"; then
    fail "no parked account left at WSL switch $index"
    break
  fi

  code="$(wsl_switch "$incoming")"
  [[ "$code" == "200" ]] || fail "WSL switch $index to $incoming answered $code"
  [[ "$(follower_live_account)" == "$incoming" ]] || fail "WSL switch $index to $incoming did not land"
done

say "$switches Windows switches"
for index in $(seq 1 "$switches"); do
  held="$(sed -n 's/.*"emailAddress":"\([^"]*\)".*/\1/p' "$win_root_here/.claude.json" 2>/dev/null | head -1)"
  if ! incoming="$(next_parked "${held:-none}")"; then
    fail "no parked account left at Windows switch $index"
    break
  fi

  code="$(windows_switch "$incoming")"
  [[ "$code" == "200" ]] || fail "Windows switch $index to $incoming answered $code"
done

say "side liveness"
stop_follower
offline="no"
for index in $(seq 1 30); do
  if [[ "$(side_online)" == "false" ]]; then
    offline="yes"
    break
  fi
  sleep 0.5
done
expect "the side goes offline within 15 s of the follower stopping" "yes" "$offline"

curl_with_token "$(leader_token)" -sS -o /dev/null --max-time 30 -X POST -H "$header" "$leader_url/api/sides/wsl/start" 2>/dev/null || true
online="no"
for index in $(seq 1 120); do
  if [[ "$(side_online)" == "true" ]]; then
    online="yes"
    break
  fi
  sleep 0.5
done
expect "the leader restarting the side reports online within 60 s" "yes" "$online"

status="$(curl_with_token "$(follower_token)" -sS -o /dev/null -w '%{http_code}' --max-time 10 -X POST -H "$header" \
  -H 'Content-Type: application/json' -d '{"email":"nobody@example.com"}' \
  "$follower_url/api/import/abort" 2>/dev/null || echo "000")"
if [[ "$status" == "400" || "$status" == "403" ]]; then
  fail "a mutating route with the header and no Origin answered $status"
else
  say "ok: a mutating route with the header and no Origin answered $status"
fi

expect "the follower logs carry no auth login" "0" \
  "$(cat "$log_dir"/follower-*.log 2>/dev/null | grep -c "auth login" || true)"

say "the single-holder sweep"
sweep="$(wsl_run "bash '$holder_script_wsl' --root '$store_wsl' --root '$win_root_wsl/live' --root '$win_root_wsl/appdata' --root '$wsl_live' --root '$wsl_appdata'" || true)"
printf '%s\n' "$sweep"
if grep -q "duplicates=0" <<<"$sweep"; then
  say "ok: duplicates=0 over the temp roots"
else
  fail "the sweep did not print duplicates=0"
fi

if [[ "$failures" -eq 0 ]]; then
  say "acceptance passed"
  exit 0
fi

say "acceptance failed with $failures finding(s)"
exit 1
