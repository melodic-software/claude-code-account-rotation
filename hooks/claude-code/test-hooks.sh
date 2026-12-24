#!/usr/bin/env bash
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
checkpoint_hook="$script_dir/subagent-checkpoint.sh"
stop_failure_hook="$script_dir/stop-failure-notify.sh"
resume_hook="$script_dir/session-resume-recover.sh"
loop_wrapper="$script_dir/claude-loop-wrapper.sh"

work_dir="$(mktemp -d)"
server_pids=()
stop_mock_leader() {
  local pid="$1"
  if [[ -n "$pid" ]]; then
    kill "$pid" 2>/dev/null || true
    wait "$pid" 2>/dev/null || true
  fi
}

cleanup() {
  local pid
  if ((${#server_pids[@]} > 0)); then
    for pid in "${server_pids[@]}"; do
      stop_mock_leader "$pid"
    done
  fi
  rm -rf "$work_dir"
}
trap cleanup EXIT

export XDG_STATE_HOME="$work_dir/state"
export XDG_DATA_HOME="$work_dir/data"
unset CCAR_HOOK_STATE_DIR CCAR_INSTANCE_URL_FILE CCAR_SIDE LOCALAPPDATA || true

state_dir="$XDG_STATE_HOME/ccar-claude-hooks"
passed=0

fail() {
  printf 'FAIL: %s\n' "$1" >&2
  exit 1
}

pass() {
  passed=$((passed + 1))
  printf 'PASS: %s\n' "$1"
}

assert_zero_bytes() {
  local label="$1"
  local content="$2"
  if [[ -n "$content" ]]; then
    fail "$label expected 0 stdout bytes, got ${#content} bytes: $content"
  fi
}

start_mock_leader() {
  local req_file="$1"
  local port_file="$2"
  shift 2
  local pid=""
  REPLY=""

  if ! command -v python3 >/dev/null 2>&1; then
    return 0
  fi

  python3 "$script_dir/test-mock-leader.py" "$req_file" "$port_file" "$@" >/dev/null 2>&1 &
  pid=$!
  server_pids+=("$pid")

  for _ in $(seq 1 40); do
    if [[ -s "$port_file" ]]; then
      REPLY="$pid"
      return 0
    fi
    if ! kill -0 "$pid" 2>/dev/null; then
      return 0
    fi
    sleep 0.05
  done
  return 0
}

write_instance_file() {
  local port_file="$1"
  local instance_file="$2"
  printf 'http://127.0.0.1:%s\n%s\n' "$(cat "$port_file")" "$test_token" >"$instance_file"
}

out="$(printf '{"hook_event_name":"SubagentStart","session_id":"sess-clean-1","agent_id":"agent-a","agent_type":"Explore"}' |
  bash "$checkpoint_hook")"
assert_zero_bytes "SubagentStart #1" "$out"
[[ -f "$state_dir/sess-clean-1.json" ]] || fail "checkpoint file missing after SubagentStart #1"

out="$(printf '{"hook_event_name":"SubagentStart","session_id":"sess-clean-1","agent_id":"agent-b","agent_type":"general-purpose","agent_transcript_path":"/tmp/sub/agent-b.jsonl"}' |
  bash "$checkpoint_hook")"
assert_zero_bytes "SubagentStart #2" "$out"

count="$(jq '.active_subagents | length' "$state_dir/sess-clean-1.json")"
[[ "$count" == "2" ]] || fail "expected 2 active subagents, got $count"

out="$(printf '{"hook_event_name":"SubagentStop","session_id":"sess-clean-1","agent_id":"agent-a","agent_type":"Explore"}' |
  bash "$checkpoint_hook")"
assert_zero_bytes "SubagentStop #1" "$out"
[[ -f "$state_dir/sess-clean-1.json" ]] || fail "checkpoint deleted too early when 1 subagent still active"

count="$(jq '.active_subagents | length' "$state_dir/sess-clean-1.json")"
[[ "$count" == "1" ]] || fail "expected 1 active subagent after first stop, got $count"

out="$(printf '{"hook_event_name":"SubagentStop","session_id":"sess-clean-1","agent_id":"agent-b","agent_type":"general-purpose"}' |
  bash "$checkpoint_hook")"
assert_zero_bytes "SubagentStop #2" "$out"
[[ ! -e "$state_dir/sess-clean-1.json" ]] || fail "checkpoint file not deleted after all subagents completed"
pass "SubagentStart + SubagentStop leaves clean empty state with 0 stdout bytes"

out="$(printf '{"hook_event_name":"SessionStart","source":"startup","session_id":"sess-clean-2"}' |
  bash "$resume_hook")"
assert_zero_bytes "SessionStart startup" "$out"

out="$(printf '{"hook_event_name":"SessionStart","source":"resume","session_id":"sess-clean-2"}' |
  bash "$resume_hook")"
assert_zero_bytes "SessionStart clean resume" "$out"

printf '{"hook_event_name":"SubagentStart","session_id":"sess-active-uninterrupted","agent_id":"agent-live","agent_type":"Explore"}' |
  bash "$checkpoint_hook" >/dev/null
out="$(printf '{"hook_event_name":"SessionStart","source":"resume","session_id":"sess-active-uninterrupted"}' |
  bash "$resume_hook")"
assert_zero_bytes "SessionStart non-interrupted resume" "$out"
rm -f "$state_dir/sess-active-uninterrupted.json"
pass "SessionStart emits 0 bytes on clean startup, clean resume, and non-interrupted checkpoint"

mock_req_file="$work_dir/stop-failure-request.json"
mock_port_file="$work_dir/mock-port.txt"
test_token="smoke-test-loopback-token-0001"
mock_leader_running=0
mock_pid=""

start_mock_leader "$mock_req_file" "$mock_port_file"
if [[ -n "$REPLY" ]]; then
  mock_leader_running=1
  mock_pid="$REPLY"
  mkdir -p "$XDG_DATA_HOME/claude-code-account-rotation"
  write_instance_file "$mock_port_file" "$XDG_DATA_HOME/claude-code-account-rotation/instance.url"
fi

printf '{"hook_event_name":"SubagentStart","session_id":"sess-int-1","agent_id":"agent-01","agent_type":"Explore","agent_transcript_path":"/tmp/sessions/agent-01.jsonl"}' |
  bash "$checkpoint_hook" >/dev/null
printf '{"hook_event_name":"SubagentStart","session_id":"sess-int-1","agent_id":"agent-02","agent_type":"code-reviewer"}' |
  bash "$checkpoint_hook" >/dev/null

out="$(printf '{"hook_event_name":"StopFailure","session_id":"sess-int-1","error_type":"rate_limit"}' |
  bash "$stop_failure_hook")"
assert_zero_bytes "StopFailure stdout" "$out"

interrupted_flag="$(jq -r '.interrupted' "$state_dir/sess-int-1.json")"
error_flag="$(jq -r '.error_type' "$state_dir/sess-int-1.json")"
sub_flag="$(jq -r '.active_subagents[0].interrupted' "$state_dir/sess-int-1.json")"
[[ "$interrupted_flag" == "true" ]] || fail "checkpoint interrupted flag not true"
[[ "$error_flag" == "rate_limit" ]] || fail "checkpoint error_type expected rate_limit, got $error_flag"
[[ "$sub_flag" == "true" ]] || fail "subagent interrupted flag not true"

if ((mock_leader_running == 1)); then
  wait "$mock_pid" 2>/dev/null || true
  [[ -f "$mock_req_file" ]] || fail "mock leader did not receive POST /api/events/stop-failure"
  req_path="$(jq -r '.path' "$mock_req_file")"
  req_auth="$(jq -r '.authorization' "$mock_req_file")"
  req_hdr="$(jq -r '.custom_header' "$mock_req_file")"
  req_count="$(jq -r '.body.interrupted_subagents' "$mock_req_file")"
  [[ "$req_path" == "/api/events/stop-failure" ]] || fail "unexpected leader path: $req_path"
  [[ "$req_auth" == "Bearer $test_token" ]] || fail "unexpected Authorization header"
  [[ "$req_hdr" == "1" ]] || fail "missing X-Claude-Code-Account-Rotation: 1 header"
  [[ "$req_count" == "2" ]] || fail "expected interrupted_subagents=2, got $req_count"
  pass "StopFailure notified local leader /api/events/stop-failure with Bearer + custom header"
fi

if ((mock_leader_running == 1)); then
  proxy_req_file="$work_dir/proxy-request.json"
  proxy_port_file="$work_dir/proxy-port.txt"
  start_mock_leader "$proxy_req_file" "$proxy_port_file" --max-requests 0
  if [[ -n "$REPLY" ]]; then
    proxy_pid="$REPLY"
    proxy_port="$(cat "$proxy_port_file")"
    proxy_url="http://127.0.0.1:$proxy_port"

    spoof_instance="$work_dir/spoof-instance.url"
    printf 'http://127.0.0.1:secret@evil.invalid:9999\n%s\n' "$test_token" >"$spoof_instance"
    out="$(http_proxy="$proxy_url" HTTP_PROXY="$proxy_url" CCAR_INSTANCE_URL_FILE="$spoof_instance" \
      bash "$stop_failure_hook" <<<'{"hook_event_name":"StopFailure","session_id":"sess-spoof","error_type":"rate_limit"}')"
    assert_zero_bytes "StopFailure spoofed userinfo URL" "$out"

    nonlocal_instance="$work_dir/nonlocal-instance.url"
    printf 'http://192.0.2.1:9999\n%s\n' "$test_token" >"$nonlocal_instance"
    out="$(http_proxy="$proxy_url" HTTP_PROXY="$proxy_url" CCAR_INSTANCE_URL_FILE="$nonlocal_instance" \
      bash "$stop_failure_hook" <<<'{"hook_event_name":"StopFailure","session_id":"sess-nonlocal","error_type":"rate_limit"}')"
    assert_zero_bytes "StopFailure non-loopback URL" "$out"
    [[ ! -e "$proxy_req_file" ]] || fail "non-loopback or userinfo-spoofed instance.url leaked request/token"

    direct_req_file="$work_dir/direct-request.json"
    direct_port_file="$work_dir/direct-port.txt"
    start_mock_leader "$direct_req_file" "$direct_port_file"
    if [[ -n "$REPLY" ]]; then
      direct_pid="$REPLY"
      direct_instance="$work_dir/direct-instance.url"
      write_instance_file "$direct_port_file" "$direct_instance"
      out="$(http_proxy="$proxy_url" HTTP_PROXY="$proxy_url" CCAR_INSTANCE_URL_FILE="$direct_instance" \
        bash "$stop_failure_hook" <<<'{"hook_event_name":"StopFailure","session_id":"sess-noproxy","error_type":"rate_limit"}')"
      assert_zero_bytes "StopFailure loopback with http_proxy set" "$out"
      wait "$direct_pid" 2>/dev/null || true
      [[ -f "$direct_req_file" ]] || fail "loopback leader did not receive request when http_proxy was set"
      [[ ! -e "$proxy_req_file" ]] || fail "Bearer token leaked to http_proxy instead of bypassing proxy"
    fi
    stop_mock_leader "$proxy_pid"
    pass "StopFailure rejects non-loopback/userinfo URLs and bypasses http_proxy (--noproxy '*')"
  fi
fi

recovery_out="$(printf '{"hook_event_name":"SessionStart","source":"resume","session_id":"sess-int-1"}' |
  bash "$resume_hook")"
[[ -n "$recovery_out" ]] || fail "SessionStart resume produced empty output for interrupted checkpoint"

line_count="$(printf '%s\n' "$recovery_out" | wc -l | tr -d ' ')"
((line_count <= 4)) || fail "recovery summary exceeded 4 lines (got $line_count): $recovery_out"
[[ "$recovery_out" == *"agent-01"* ]] || fail "recovery summary missing agent-01"
[[ "$recovery_out" == *"Explore"* ]] || fail "recovery summary missing Explore"
[[ "$recovery_out" == *"/tmp/sessions/agent-01.jsonl"* ]] || fail "recovery summary missing transcript path"
[[ "$recovery_out" == *"agent-02"* ]] || fail "recovery summary missing agent-02"
[[ "$recovery_out" == *"code-reviewer"* ]] || fail "recovery summary missing code-reviewer"
[[ ! -e "$state_dir/sess-int-1.json" ]] || fail "checkpoint was not deleted after SessionStart recovery"

second_out="$(printf '{"hook_event_name":"SessionStart","source":"resume","session_id":"sess-int-1"}' |
  bash "$resume_hook")"
assert_zero_bytes "Second SessionStart resume" "$second_out"
pass "SubagentStart + StopFailure + SessionStart emits ${line_count}-line recovery once, then 0 bytes"

for i in 1 2 3 4; do
  printf '{"hook_event_name":"SubagentStart","session_id":"sess-many","agent_id":"a-%d","agent_type":"worker"}' "$i" |
    bash "$checkpoint_hook" >/dev/null
done
printf '{"hook_event_name":"StopFailure","session_id":"sess-many","error_type":"spend_limit_reached"}' |
  bash "$stop_failure_hook" >/dev/null

many_out="$(printf '{"hook_event_name":"SessionStart","source":"fork","session_id":"sess-many"}' |
  bash "$resume_hook")"
many_lines="$(printf '%s\n' "$many_out" | wc -l | tr -d ' ')"
((many_lines <= 4)) || fail "overflow recovery summary exceeded 4 lines (got $many_lines): $many_out"
for i in 1 2 3 4; do
  [[ "$many_out" == *"a-$i"* ]] || fail "overflow recovery summary missing a-$i"
done
[[ ! -e "$state_dir/sess-many.json" ]] || fail "overflow checkpoint not deleted"
pass "Overflow (>2 subagents) recovery stays within ${many_lines} lines and clears checkpoint"

printf '{"hook_event_name":"SubagentStart","session_id":"sess-noleader","agent_id":"a-nl","agent_type":"Explore"}' |
  bash "$checkpoint_hook" >/dev/null
out="$(CCAR_INSTANCE_URL_FILE="$work_dir/does-not-exist/instance.url" \
  bash "$stop_failure_hook" <<<'{"hook_event_name":"StopFailure","session_id":"sess-noleader","error_type":"billing_error"}')"
assert_zero_bytes "StopFailure missing instance.url" "$out"
[[ "$(jq -r '.interrupted' "$state_dir/sess-noleader.json")" == "true" ]] || fail "checkpoint not marked interrupted when leader missing"
rm -f "$state_dir/sess-noleader.json"
pass "StopFailure degrades cleanly with 0 stdout and exit 0 when leader is unavailable"

mkdir -p "$work_dir/etc"
before_state_files="$(find "$state_dir" -maxdepth 1 -type f | sort)"
out="$(printf '{"hook_event_name":"SubagentStart","session_id":"../../etc/evil","agent_id":"a-bad","agent_type":"Explore"}' |
  bash "$checkpoint_hook")"
assert_zero_bytes "Path traversal session_id" "$out"
[[ ! -e "$work_dir/etc/evil.json" ]] || fail "path traversal wrote to resolved parent ($work_dir/etc/evil.json)"
[[ ! -e "$work_dir/evil.json" ]] || fail "path traversal wrote outside state dir"
after_state_files="$(find "$state_dir" -maxdepth 1 -type f | sort)"
[[ "$before_state_files" == "$after_state_files" ]] || fail "path traversal created unexpected file in state_dir"
pass "Path traversal session_id rejected cleanly with no files written"

no_jq_bin="$work_dir/no-jq-bin"
mkdir -p "$no_jq_bin"
for tool in bash cat chmod date dirname mkdir mv printf rm rmdir sleep tr python3; do
  tool_path="$(command -v "$tool" || true)"
  if [[ -n "$tool_path" ]]; then
    ln -sf "$tool_path" "$no_jq_bin/$tool"
  fi
done

PATH="$no_jq_bin" bash "$checkpoint_hook" \
  <<<'{"hook_event_name":"SubagentStart","session_id":"sess-py","agent_id":"py-1","agent_type":"Explore","agent_transcript_path":"/tmp/py-1.jsonl"}' >/dev/null
PATH="$no_jq_bin" bash "$stop_failure_hook" \
  <<<'{"hook_event_name":"StopFailure","session_id":"sess-py","error_type":"rate_limit"}' >/dev/null
py_out="$(PATH="$no_jq_bin" bash "$resume_hook" \
  <<<'{"hook_event_name":"SessionStart","source":"resume","session_id":"sess-py"}')"
py_lines="$(printf '%s\n' "$py_out" | wc -l | tr -d ' ')"
((py_lines <= 4)) || fail "python3 fallback exceeded 4 lines: $py_out"
[[ "$py_out" == *"py-1"* && "$py_out" == *"/tmp/py-1.jsonl"* ]] || fail "python3 fallback missing subagent details: $py_out"
[[ ! -e "$state_dir/sess-py.json" ]] || fail "python3 fallback did not delete checkpoint"
pass "Python3 fallback path works identically when jq is absent"

mock_claude="$work_dir/mock-claude"
mock_args_log="$work_dir/mock-claude-args.log"
mock_acct_file="$work_dir/mock-active-account.txt"
printf 'acct-one@example.test\n' >"$mock_acct_file"

cat >"$mock_claude" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
if [[ "${1:-}" == "auth" && "${2:-}" == "status" ]]; then
  if [[ -n "${MOCK_AUTH_EMPTY:-}" ]]; then
    printf '{}\n'
    exit 0
  fi
  acct="$(cat "$MOCK_ACCT_FILE")"
  printf '{"email":"%s"}\n' "$acct"
  exit 0
fi

printf '%s\n' "$*" >>"$MOCK_ARGS_LOG"
if [[ "${MOCK_ZERO_EXIT:-0}" == "1" ]]; then
  exit 0
fi

if [[ "$*" == *"--session-id"* ]]; then
  printf 'Error: rate_limit (429 spend_limit_reached)\n' >&2
  if [[ -n "${MOCK_ON_RATE_LIMIT_CMD:-}" ]]; then
    bash -c "$MOCK_ON_RATE_LIMIT_CMD" &
  else
    (sleep 0.2; printf 'acct-two@example.test\n' >"$MOCK_ACCT_FILE") &
  fi
  exit 1
fi

if [[ "$*" == *"--resume"* && "$*" == *"--allow-account-switch"* ]]; then
  if [[ -n "${MOCK_REQUIRE_FILE_SUBSTR:-}" && -n "${MOCK_CHECK_FILE:-}" ]]; then
    grep -q -- "$MOCK_REQUIRE_FILE_SUBSTR" "$MOCK_CHECK_FILE" || {
      printf 'premature resume before expected side switched\n' >&2
      exit 3
    }
  fi
  printf 'resumed-ok\n'
  exit 0
fi

exit 2
SH
chmod +x "$mock_claude"

wrapper_out="$(
  MOCK_ACCT_FILE="$mock_acct_file" \
    MOCK_ARGS_LOG="$mock_args_log" \
    CCAR_INSTANCE_URL_FILE="$work_dir/no-leader/instance.url" \
    bash "$loop_wrapper" \
    --session-id "11111111-2222-3333-4444-555555555555" \
    --poll-interval 1 \
    --wait-timeout 10 \
    --claude-bin "$mock_claude" \
    --prompt "Initial workflow prompt" \
    -- --disallowedTools Bash --max-budget-usd 2.50 --permission-mode plan 2>/dev/null
)"
[[ "$wrapper_out" == "resumed-ok" ]] || fail "loop wrapper did not resume cleanly, got: $wrapper_out"
first_call="$(sed -n '1p' "$mock_args_log")"
resume_call="$(sed -n '2p' "$mock_args_log")"
[[ "$first_call" == *"--session-id 11111111-2222-3333-4444-555555555555"* ]] || fail "missing --session-id on first call: $first_call"
[[ "$first_call" == *"--disallowedTools Bash"* ]] || fail "missing --disallowedTools on first call: $first_call"
[[ "$first_call" == *"--max-budget-usd 2.50"* ]] || fail "missing --max-budget-usd on first call: $first_call"
[[ "$resume_call" == *"--resume 11111111-2222-3333-4444-555555555555 --allow-account-switch"* ]] || fail "missing --resume --allow-account-switch on retry: $resume_call"
[[ "$resume_call" == *"--disallowedTools Bash"* ]] || fail "missing --disallowedTools on --resume call: $resume_call"
[[ "$resume_call" == *"--max-budget-usd 2.50"* ]] || fail "missing --max-budget-usd on --resume call: $resume_call"
[[ "$resume_call" == *"--permission-mode plan"* ]] || fail "missing --permission-mode on --resume call: $resume_call"
pass "Loop wrapper preserves --disallowedTools, --max-budget-usd, and --permission-mode across --resume"

set +e
bash "$loop_wrapper" \
  --claude-bin "$mock_claude" \
  -- --disallowedTools Bash "Ambiguous prompt" >/dev/null 2>&1
ambiguous_rc=$?
set -e
[[ "$ambiguous_rc" -eq 2 ]] || fail "expected exit 2 when flags passed without --prompt, got $ambiguous_rc"
pass "Loop wrapper refuses ambiguous flags without --prompt (exit 2)"

if ((mock_leader_running == 1)); then
  status_req_file="$work_dir/status-req.json"
  status_port_file="$work_dir/status-port.txt"
  status_json="$work_dir/api-status.json"
  cat >"$status_json" <<'JSON'
{
  "machineId": "desktop-01",
  "localSide": "windows",
  "activeSides": [
    {"machineId": "laptop-01", "side": "wsl", "account": "remote-wsl@example.test"},
    {"machineId": "desktop-01", "side": "windows", "account": "win-one@example.test"},
    {"machineId": "desktop-01", "side": "wsl", "account": "wsl-one@example.test"}
  ]
}
JSON

  start_mock_leader "$status_req_file" "$status_port_file" --status-file "$status_json" --max-requests 0
  if [[ -n "$REPLY" ]]; then
    status_pid="$REPLY"
    status_instance="$work_dir/status-instance.url"
    write_instance_file "$status_port_file" "$status_instance"
    status_args_log="$work_dir/status-args.log"

    switch_script="$work_dir/switch-status.sh"
    cat >"$switch_script" <<SH
sleep 0.1
cat >"$status_json.tmp" <<'JSON'
{
  "machineId": "desktop-01",
  "localSide": "windows",
  "activeSides": [
    {"machineId": "laptop-01", "side": "wsl", "account": "remote-wsl-2@example.test"},
    {"machineId": "desktop-01", "side": "windows", "account": "win-two@example.test"},
    {"machineId": "desktop-01", "side": "wsl", "account": "wsl-one@example.test"}
  ]
}
JSON
mv -f "$status_json.tmp" "$status_json"
sleep 1.2
cat >"$status_json.tmp" <<'JSON'
{
  "machineId": "desktop-01",
  "localSide": "windows",
  "activeSides": [
    {"machineId": "laptop-01", "side": "wsl", "account": "remote-wsl-2@example.test"},
    {"machineId": "desktop-01", "side": "windows", "account": "win-two@example.test"},
    {"machineId": "desktop-01", "side": "wsl", "account": "wsl-two@example.test"}
  ]
}
JSON
mv -f "$status_json.tmp" "$status_json"
SH

    status_out="$(
      MOCK_AUTH_EMPTY=1 \
        MOCK_ARGS_LOG="$status_args_log" \
        MOCK_ON_RATE_LIMIT_CMD="bash '$switch_script'" \
        MOCK_CHECK_FILE="$status_json" \
        MOCK_REQUIRE_FILE_SUBSTR="wsl-two@example.test" \
        bash "$loop_wrapper" \
        --session-id "22222222-3333-4444-5555-666666666666" \
        --poll-interval 1 \
        --wait-timeout 10 \
        --instance-file "$status_instance" \
        --side wsl \
        --claude-bin "$mock_claude" \
        -- "Track WSL side from /api/status" 2>/dev/null
    )"
    stop_mock_leader "$status_pid"
    [[ "$status_out" == "resumed-ok" ]] || fail "loop wrapper failed /api/status activeSides --side wsl test: $status_out"
    pass "Loop wrapper detects real /api/status activeSides switch for --side wsl and ignores Windows/remote switches"
  fi

  winonly_req_file="$work_dir/winonly-req.json"
  winonly_port_file="$work_dir/winonly-port.txt"
  winonly_status="$work_dir/winonly-status.json"
  winonly_dash="$work_dir/winonly-dash.json"
  printf '{"machineId":"desktop-01","localSide":"windows","activeSides":[{"machineId":"desktop-01","side":"windows","account":"win-only@example.test"}]}\n' \
    >"$winonly_status"
  printf '{"localSide":"windows","liveAccount":{"email":"win-only@example.test"}}\n' \
    >"$winonly_dash"

  start_mock_leader "$winonly_req_file" "$winonly_port_file" \
    --status-file "$winonly_status" \
    --dashboard-file "$winonly_dash" \
    --max-requests 0
  if [[ -n "$REPLY" ]]; then
    winonly_pid="$REPLY"
    winonly_instance="$work_dir/winonly-instance.url"
    write_instance_file "$winonly_port_file" "$winonly_instance"
    printf 'wsl-auth-one@example.test\n' >"$mock_acct_file"
    winonly_args_log="$work_dir/winonly-args.log"

    winonly_out="$(
      MOCK_ACCT_FILE="$mock_acct_file" \
        MOCK_ARGS_LOG="$winonly_args_log" \
        bash "$loop_wrapper" \
        --session-id "33333333-4444-5555-6666-777777777777" \
        --poll-interval 1 \
        --wait-timeout 10 \
        --instance-file "$winonly_instance" \
        --side wsl \
        --claude-bin "$mock_claude" \
        -- "Fallback to claude auth status on WSL" 2>/dev/null
    )"
    stop_mock_leader "$winonly_pid"
    [[ "$winonly_out" == "resumed-ok" ]] || fail "WSL side failed fallback to claude auth status when leader only has Windows side: $winonly_out"
    pass "WSL wrapper falls back to claude auth status when Windows leader omits WSL side"
  fi

  dash_req_file="$work_dir/dash-req.json"
  dash_port_file="$work_dir/dash-port.txt"
  dash_json="$work_dir/api-dash.json"
  printf '{"localSide":"windows","liveAccount":{"email":"dash-one@example.test"}}\n' >"$dash_json"

  start_mock_leader "$dash_req_file" "$dash_port_file" --dashboard-file "$dash_json" --max-requests 0
  if [[ -n "$REPLY" ]]; then
    dash_pid="$REPLY"
    dash_instance="$work_dir/dash-instance.url"
    write_instance_file "$dash_port_file" "$dash_instance"
    dash_args_log="$work_dir/dash-args.log"
    dash_switch_cmd="sleep 0.2; printf '{\"localSide\":\"windows\",\"liveAccount\":{\"email\":\"dash-two@example.test\"}}\n' >'$dash_json.tmp' && mv -f '$dash_json.tmp' '$dash_json'"

    dash_out="$(
      MOCK_AUTH_EMPTY=1 \
        MOCK_ARGS_LOG="$dash_args_log" \
        MOCK_ON_RATE_LIMIT_CMD="$dash_switch_cmd" \
        bash "$loop_wrapper" \
        --session-id "44444444-5555-6666-7777-888888888888" \
        --poll-interval 1 \
        --wait-timeout 10 \
        --instance-file "$dash_instance" \
        --side windows \
        --claude-bin "$mock_claude" \
        -- "Fallback to /api/dashboard liveAccount" 2>/dev/null
    )"
    stop_mock_leader "$dash_pid"
    [[ "$dash_out" == "resumed-ok" ]] || fail "loop wrapper failed /api/dashboard liveAccount fallback: $dash_out"
    pass "Loop wrapper detects /api/dashboard liveAccount.email when /api/status is unavailable"
  fi
fi

mkdir -p "$state_dir"
timeout_sid="55555555-6666-7777-8888-999999999999"
printf '{"session_id":"%s","interrupted":true,"error_type":"rate_limit","active_subagents":[]}\n' "$timeout_sid" \
  >"$state_dir/$timeout_sid.json"
printf 'stuck@example.test\n' >"$mock_acct_file"
timeout_args_log="$work_dir/timeout-args.log"

set +e
MOCK_ZERO_EXIT=1 \
  MOCK_ACCT_FILE="$mock_acct_file" \
  MOCK_ARGS_LOG="$timeout_args_log" \
  CCAR_INSTANCE_URL_FILE="$work_dir/no-leader/instance.url" \
  bash "$loop_wrapper" \
  --session-id "$timeout_sid" \
  --poll-interval 1 \
  --wait-timeout 1 \
  --max-retries 2 \
  --claude-bin "$mock_claude" \
  -- "Interrupted exit-0 timeout test" >/dev/null 2>&1
timeout_rc=$?
set -e
[[ "$timeout_rc" -eq 1 ]] || fail "expected non-zero exit 1 on interrupted exit-0 wait timeout, got $timeout_rc"

set +e
MOCK_ZERO_EXIT=1 \
  MOCK_ACCT_FILE="$mock_acct_file" \
  MOCK_ARGS_LOG="$timeout_args_log" \
  CCAR_INSTANCE_URL_FILE="$work_dir/no-leader/instance.url" \
  bash "$loop_wrapper" \
  --session-id "$timeout_sid" \
  --poll-interval 1 \
  --wait-timeout 1 \
  --max-retries 0 \
  --claude-bin "$mock_claude" \
  -- "Interrupted exit-0 max-retries test" >/dev/null 2>&1
max_retry_rc=$?
set -e
rm -f "$state_dir/$timeout_sid.json"
[[ "$max_retry_rc" -eq 1 ]] || fail "expected non-zero exit 1 on interrupted exit-0 max retries, got $max_retry_rc"
pass "Loop wrapper exits non-zero (1) on exit-0 interrupted checkpoint timeout and max retries"

if command -v python3 >/dev/null 2>&1; then
  py_remote="$(printf '{"machineId":"desktop-01","localSide":"windows","activeSides":[{"machineId":"laptop-01","side":"windows","account":"remote@example.test"}]}' | python3 "$script_dir/resolve-active-account.py")"
  [[ -z "$py_remote" ]] || fail "resolve-active-account.py leaked remote side: $py_remote"
  py_local="$(printf '{"machineId":"desktop-01","localSide":"windows","activeSides":[{"machineId":"laptop-01","side":"windows","account":"remote@example.test"},{"machineId":"desktop-01","side":"windows","account":"local@example.test"},{"machineId":"desktop-01","side":"wsl","account":"wsl@example.test"}]}' | python3 "$script_dir/resolve-active-account.py")"
  [[ "$py_local" == "local@example.test" ]] || fail "resolve-active-account.py expected local@example.test, got: $py_local"
  py_wsl="$(printf '{"machineId":"desktop-01","localSide":"windows","activeSides":[{"machineId":"desktop-01","side":"windows","account":"local@example.test"},{"machineId":"desktop-01","side":"wsl","account":"wsl@example.test"}]}' | python3 "$script_dir/resolve-active-account.py" --side wsl)"
  [[ "$py_wsl" == "wsl@example.test" ]] || fail "resolve-active-account.py --side wsl expected wsl@example.test, got: $py_wsl"
  py_wsl_miss="$(printf '{"machineId":"desktop-01","localSide":"windows","liveAccount":{"email":"win@example.test"},"activeSides":[{"machineId":"desktop-01","side":"windows","account":"win@example.test"}]}' | python3 "$script_dir/resolve-active-account.py" --side wsl)"
  [[ -z "$py_wsl_miss" ]] || fail "resolve-active-account.py --side wsl leaked Windows account: $py_wsl_miss"
  pass "resolve-active-account.py filters activeSides by machineId and --side cleanly"
fi

pids=()
for i in $(seq 1 20); do
  printf '{"hook_event_name":"SubagentStart","session_id":"sess-concurrent","agent_id":"agent-%02d","agent_type":"worker"}' "$i" |
    bash "$checkpoint_hook" >/dev/null &
  pids+=("$!")
done
for pid in "${pids[@]}"; do
  wait "$pid"
done

[[ -f "$state_dir/sess-concurrent.json" ]] || fail "concurrent checkpoint file missing"
concurrent_count="$(jq '.active_subagents | length' "$state_dir/sess-concurrent.json")"
[[ "$concurrent_count" == "20" ]] || fail "expected 20 concurrent active subagents, got $concurrent_count"
for i in $(seq 1 20); do
  expected_id="$(printf 'agent-%02d' "$i")"
  jq -e --arg aid "$expected_id" '.active_subagents | any(.agent_id == $aid)' "$state_dir/sess-concurrent.json" >/dev/null ||
    fail "concurrent checkpoint missing $expected_id"
done

pids=()
for i in $(seq 1 20); do
  printf '{"hook_event_name":"SubagentStop","session_id":"sess-concurrent","agent_id":"agent-%02d","agent_type":"worker"}' "$i" |
    bash "$checkpoint_hook" >/dev/null &
  pids+=("$!")
done
for pid in "${pids[@]}"; do
  wait "$pid"
done
[[ ! -e "$state_dir/sess-concurrent.json" ]] || fail "concurrent checkpoint not deleted after all 20 stops"
pass "20-way concurrent SubagentStart and SubagentStop serialize cleanly without lost updates"

printf 'not json\n' >"$state_dir/sess-corrupt.json"
printf '{"hook_event_name":"SubagentStart","session_id":"sess-corrupt","agent_id":"c-1","agent_type":"Explore","agent_transcript_path":"/tmp/c-1.jsonl"}' |
  bash "$checkpoint_hook" >/dev/null
corrupt_doc="$(jq -c 'del(.active_subagents[].started_at)' "$state_dir/sess-corrupt.json")"
[[ "$corrupt_doc" == '{"session_id":"sess-corrupt","interrupted":false,"error_type":null,"interrupted_at":null,"active_subagents":[{"agent_id":"c-1","agent_type":"Explore","agent_transcript_path":"/tmp/c-1.jsonl"}]}' ]] ||
  fail "corrupt checkpoint was not replaced by a new one: $corrupt_doc"
rm -f "$state_dir/sess-corrupt.json"
pass "SubagentStart replaces a corrupt checkpoint"

expected_recovery() {
  local header='[ccar-recovery] Previous turn stopped (rate_limit at 2026-01-02T03:04:05Z);'
  local line_one='- r-1 (Explore) transcript=/tmp/r-1.jsonl'
  local many_footer='Verify partial results or re-run interrupted subagents before continuing.'
  case "$1" in
    1) printf '%s\n' "$header 1 interrupted subagent:" "$line_one" 'Verify partial results or re-run the interrupted subagent before continuing.' ;;
    2) printf '%s\n' "$header 2 interrupted subagents:" "$line_one" '- r-2 (unknown)' "$many_footer" ;;
    *) printf '%s\n' "$header 4 interrupted subagents:" "$line_one" '- r-2 (unknown) (+2 more: r-3(worker):/tmp/r-3.jsonl, unknown(worker))' "$many_footer" ;;
  esac
}

for recovery_path in "$PATH" "$no_jq_bin"; do
  for recovery_count in 1 2 4; do
    jq -nc --argjson count "$recovery_count" '{
      session_id: "sess-text", interrupted: true, error_type: "rate_limit", interrupted_at: "2026-01-02T03:04:05Z",
      active_subagents: [
        {agent_id: "r-1", agent_type: "Explore", agent_transcript_path: "/tmp/r-1.jsonl"},
        {agent_id: "r-2"},
        {agent_id: "r-3", agent_type: "worker", agent_transcript_path: "/tmp/r-3.jsonl"},
        {agent_type: "worker", agent_transcript_path: ""}
      ][:$count]
    }' >"$state_dir/sess-text.json"
    recovery_text="$(PATH="$recovery_path" bash "$resume_hook" <<<'{"source":"resume","session_id":"sess-text"}')"
    expected_text="$(set -e && expected_recovery "$recovery_count")"
    [[ "$recovery_text" == "$expected_text" ]] ||
      fail "unexpected recovery text for $recovery_count subagents: $recovery_text"
    [[ ! -e "$state_dir/sess-text.json" ]] || fail "recovery for $recovery_count subagents kept the checkpoint"
  done
done
pass "Recovery text is identical with jq and with the python3 fallback for 1, 2, and 4 subagents"

for agent in py-a py-b; do
  PATH="$no_jq_bin" bash "$checkpoint_hook" \
    <<<"{\"hook_event_name\":\"SubagentStart\",\"session_id\":\"sess-py-stop\",\"agent_id\":\"$agent\"}"
done
PATH="$no_jq_bin" bash "$checkpoint_hook" \
  <<<'{"hook_event_name":"SubagentStop","session_id":"sess-py-stop","agent_id":"py-a"}'
py_remaining="$(jq -r '[.active_subagents[].agent_id] | join(",")' "$state_dir/sess-py-stop.json")"
[[ "$py_remaining" == "py-b" ]] || fail "python3 fallback kept the wrong subagents after a stop: $py_remaining"
PATH="$no_jq_bin" bash "$checkpoint_hook" \
  <<<'{"hook_event_name":"SubagentStop","session_id":"sess-py-stop","agent_id":"py-b"}'
[[ ! -e "$state_dir/sess-py-stop.json" ]] || fail "python3 fallback kept the checkpoint after the last stop"
pass "Python3 fallback removes stopped subagents and the empty checkpoint"

sides_json='{"localSide":"windows","sides":[{"side":"windows","account":"remote@example.test"},{"side":"wsl","current":true,"account":"wsl@example.test"},{"side":"windows","isLocal":true,"account":"","email":"local@example.test"}]}'
py_sides="$(python3 "$script_dir/resolve-active-account.py" <<<"$sides_json")"
[[ "$py_sides" == "local@example.test" ]] || fail "resolve-active-account.py sides expected local@example.test, got: $py_sides"
py_sides_wsl="$(python3 "$script_dir/resolve-active-account.py" --side wsl <<<"$sides_json")"
[[ "$py_sides_wsl" == "wsl@example.test" ]] || fail "resolve-active-account.py sides --side wsl expected wsl@example.test, got: $py_sides_wsl"
pass "resolve-active-account.py reads the local entry from sides"

printf '\nAll %d hook smoke tests passed.\n' "$passed"
