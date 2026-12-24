# Official Claude Code Recovery Hooks & Headless Loop Wrapper

Zero-noise, local-only Claude Code hooks and an optional headless workflow supervisor built strictly on official, documented Claude Code hooks (`SubagentStart`, `SubagentStop`, `StopFailure`, `SessionStart`) and CLI flags (`--session-id`, `--resume`, `--continue`, `--allow-account-switch`).

## Safety & Signal-to-Noise Guarantees

- **Official interfaces only:** Never patches binaries, never inspects private internals, and never bypasses consent or security prompts.
- **Zero prompt bloat on normal runs:** Emits **0 stdout bytes** on `SubagentStart`, `SubagentStop`, `StopFailure`, normal `SessionStart` startups, and clean resumes.
- **Single-shot recovery summary:** Injects a concise `<= 4`-line summary **once** on `SessionStart` (`resume` or `fork`) only when an interrupted subagent checkpoint exists, then deletes the checkpoint immediately.
- **Zero secret exposure:** Checkpoint files record only `session_id`, `agent_id`, `agent_type`, timestamps, `error_type`, and `agent_transcript_path` (when provided). Loopback `Bearer` tokens from `instance.url` are validated against an anchored loopback-only origin (`^http://(127\.0\.0\.1|localhost|\[::1\])(:[0-9]+)?/?$`), sent with `--noproxy '*'` (`-NoProxy` in PowerShell) so tokens never leave loopback via `http_proxy`, and passed on stdin (`curl -H @-`), never in process arguments.

## Files

| File | Hook / Role | Behavior |
| --- | --- | --- |
| `subagent-checkpoint.sh` / `.ps1` | `SubagentStart`, `SubagentStop` | Tracks active subagents per session; deletes checkpoint when the last subagent completes. Zero stdout. |
| `stop-failure-notify.sh` / `.ps1` | `StopFailure` | Marks active subagents as `interrupted: true` and best-effort `POST`s `/api/events/stop-failure` to the local leader (`2s` timeout). Zero stdout. |
| `session-resume-recover.sh` / `.ps1` | `SessionStart` (`resume\|fork`) | Emits `0` bytes unless interrupted subagents exist; emits a `<= 4`-line summary once and deletes the checkpoint. |
| `claude-loop-wrapper.sh` / `.ps1` | Headless `-p` supervisor | Wraps `claude -p --session-id <uuid>`, waits for an account switch after a stop-failure, and resumes with `claude -p --resume <uuid> --allow-account-switch`. |
| `resolve-active-account.jq` / `.py` | Active-account filter | Resolves the local side's active account from `/api/status` or `/api/dashboard` JSON for `claude-loop-wrapper.sh`. |
| `settings.snippet.json` | `~/.claude/settings.json` fragment | Copy-pasteable Linux/WSL hook configuration. |
| `test-hooks.sh` | Self-contained smoke test | Verifies lifecycle, 0-byte clean startups, `<= 4`-line single-shot recovery, leader notification, and loop resume in isolated temp directories. |

## Step 1: Verify Installed Claude Code Version & Flags

Run these checks on every **side** (Desktop Windows, Desktop WSL, Laptop Windows, Laptop WSL) before relying on version-gated flags:

### Linux / WSL

```bash
claude --version
claude --help | grep -E 'allow-account-switch|session-id|resume|continue'
command -v jq python3 curl
```

### Windows (PowerShell)

```powershell
claude --version
claude --help | Select-String -Pattern 'allow-account-switch|session-id|resume|continue'
```

Feature availability by Claude Code version:

- `StopFailure` hook and `spend_limit_reached` error type: **v2.1.333+**
- `CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG=1` (optional interactive dialog opt-out): **v2.1.339+** — verify behavior on your installed binary before enabling; opt-in only.
- `--allow-account-switch` for headless `claude -p --resume` / `--continue`: **v2.1.341+**

## Step 2: Configure `~/.claude/settings.json`

### Linux / WSL (`~/.claude/settings.json`)

Ensure scripts are executable:

```bash
chmod +x /path/to/claude-code-account-rotation/hooks/claude-code/*.sh
```

Merge [`settings.snippet.json`](./settings.snippet.json) into `~/.claude/settings.json`, replacing `/path/to/claude-code-account-rotation` with your checkout path:

```json
{
  "hooks": {
    "SubagentStart": [
      {
        "hooks": [
          {
            "type": "command",
            "command": "/path/to/claude-code-account-rotation/hooks/claude-code/subagent-checkpoint.sh",
            "timeout": 5
          }
        ]
      }
    ],
    "SubagentStop": [
      {
        "hooks": [
          {
            "type": "command",
            "command": "/path/to/claude-code-account-rotation/hooks/claude-code/subagent-checkpoint.sh",
            "timeout": 5
          }
        ]
      }
    ],
    "StopFailure": [
      {
        "matcher": "rate_limit|authentication_failed|billing_error|spend_limit_reached",
        "hooks": [
          {
            "type": "command",
            "command": "/path/to/claude-code-account-rotation/hooks/claude-code/stop-failure-notify.sh",
            "timeout": 5
          }
        ]
      }
    ],
    "SessionStart": [
      {
        "matcher": "resume|fork",
        "hooks": [
          {
            "type": "command",
            "command": "/path/to/claude-code-account-rotation/hooks/claude-code/session-resume-recover.sh",
            "timeout": 5
          }
        ]
      }
    ]
  }
}
```

### Windows (`%USERPROFILE%\.claude\settings.json`)

Use `pwsh` (PowerShell 7, recommended) or `powershell.exe` (Windows PowerShell 5.1) and replace `C:\path\to\claude-code-account-rotation` with your local path:

```json
{
  "hooks": {
    "SubagentStart": [
      {
        "hooks": [
          {
            "type": "command",
            "command": "pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"C:\\path\\to\\claude-code-account-rotation\\hooks\\claude-code\\subagent-checkpoint.ps1\"",
            "timeout": 5
          }
        ]
      }
    ],
    "SubagentStop": [
      {
        "hooks": [
          {
            "type": "command",
            "command": "pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"C:\\path\\to\\claude-code-account-rotation\\hooks\\claude-code\\subagent-checkpoint.ps1\"",
            "timeout": 5
          }
        ]
      }
    ],
    "StopFailure": [
      {
        "matcher": "rate_limit|authentication_failed|billing_error|spend_limit_reached",
        "hooks": [
          {
            "type": "command",
            "command": "pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"C:\\path\\to\\claude-code-account-rotation\\hooks\\claude-code\\stop-failure-notify.ps1\"",
            "timeout": 5
          }
        ]
      }
    ],
    "SessionStart": [
      {
        "matcher": "resume|fork",
        "hooks": [
          {
            "type": "command",
            "command": "pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"C:\\path\\to\\claude-code-account-rotation\\hooks\\claude-code\\session-resume-recover.ps1\"",
            "timeout": 5
          }
        ]
      }
    ]
  }
}
```

## Checkpoint Storage & Leader Discovery

- **Linux / WSL checkpoints:** `${XDG_STATE_HOME:-$HOME/.local/state}/ccar-claude-hooks/<session_id>.json` (`0700` directory; overridable with `CCAR_HOOK_STATE_DIR`).
- **Windows checkpoints:** `%LOCALAPPDATA%\ccar-claude-hooks\<session_id>.json` (overridable with `CCAR_HOOK_STATE_DIR`).
- **Leader discovery:** `stop-failure-notify` reads line 1 (loopback URL) and line 2 (Bearer token) from:
  - `CCAR_INSTANCE_URL_FILE` if set
  - `%LOCALAPPDATA%\claude-code-account-rotation\instance.url` on Windows
  - `${XDG_DATA_HOME:-$HOME/.local/share}/claude-code-account-rotation/instance.url` on Linux/WSL
- **WSL follower sides:** The WSL follower does not serve `/api/events/stop-failure` or `/api/status`. Export `CCAR_INSTANCE_URL_FILE=/mnt/c/Users/<user>/AppData/Local/claude-code-account-rotation/instance.url` in your WSL shell or hook command when Windows loopback is reachable from WSL (WSL2 localhost forwarding or mirrored networking) so `stop-failure-notify.sh` and `claude-loop-wrapper.sh` talk directly to the Windows leader.
- **Windows vs. WSL side matching (`--side` / `-Side` / `CCAR_SIDE`):** When `claude-loop-wrapper.sh` runs inside WSL (`WSL_DISTRO_NAME`, `WSL_INTEROP`, or `/proc/version`), it automatically defaults `--side wsl` so `/api/status` `activeSides` is filtered strictly to `side == "wsl"` on the local machine rather than tracking the Windows native side. If the Windows leader does not report a local `wsl` entry in `activeSides`, the wrapper refuses to read Windows' top-level `liveAccount` and automatically falls back to `claude auth status` on WSL (which reports the actual WSL side account). Pass `--side <name>` (`.sh`), `-Side <name>` (`.ps1`), or `CCAR_SIDE=<name>` to target a specific side explicitly.
- If the local rotation leader is not running, the hook still updates the checkpoint and exits `0` silently.

## Step 3: Optional Headless Loop Wrapper

For scripted `claude -p` runs that should pause on a rate limit and resume once you switch accounts on that side, pass `--prompt <text>` (`.sh`) or `-Prompt <text>` (`.ps1`) whenever you supply Claude CLI flags (`--disallowedTools`, `--permission-mode`, `--settings`, `--max-turns`, `--max-budget-usd`, `--model`, `--output-format`, etc.) so **every** flag is replayed verbatim on each `--resume` invocation. (Passing ambiguous flags without `--prompt` / `-Prompt` is rejected with exit code `2` so safety limits are never silently dropped across switches.)

### Linux / WSL Wrapper Example

```bash
./hooks/claude-code/claude-loop-wrapper.sh \
  --max-retries 5 \
  --poll-interval 15 \
  --side wsl \
  --prompt "Run the repository test suite and fix failing assertions." \
  -- --disallowedTools Bash --max-budget-usd 2.50 --permission-mode plan
```

When passing no extra Claude CLI flags, a single positional prompt after `--` is also accepted:

```bash
./hooks/claude-code/claude-loop-wrapper.sh \
  --max-retries 5 \
  --poll-interval 15 \
  -- "Run the repository test suite and fix failing assertions."
```

### Windows Wrapper Example

Invoke the script in-process inside PowerShell so array parameters such as `-ClaudeFlags` are preserved verbatim (PowerShell's `-File` CLI parameter flattens arrays):

```powershell
& .\hooks\claude-code\claude-loop-wrapper.ps1 `
  -MaxRetries 5 `
  -PollIntervalSeconds 15 `
  -Side windows `
  -Prompt "Run the repository test suite and fix failing assertions." `
  -ClaudeFlags @('--disallowedTools', 'Bash', '--max-budget-usd', '2.50', '--permission-mode', 'plan')
```

Pass `--disable-account-dialog` (`.sh`) or `-DisableAccountDialog` (`.ps1`) only if you have verified `CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG=1` on your installed Claude Code version (v2.1.339+).

## Fleet Setup Checklist

1. Configure each **side** independently (`Desktop Win`, `Desktop WSL`, `Laptop Win`, `Laptop WSL`) with paths local to that OS filesystem (never invoke Windows `/mnt/c/...` binaries from WSL hooks).
2. Run `bash hooks/claude-code/test-hooks.sh` on Linux/WSL sides to confirm local dependencies (`jq` or `python3`, `curl`) pass the isolated smoke test.
3. Verify `claude --version` and `claude --help` on every side so `--allow-account-switch` availability is confirmed before relying on the headless loop wrapper.
4. Keep separate interactive sign-ins / token families per side rather than copying `.credentials.json` across machines or across Windows and WSL.

## Official Documentation

- [Claude Code Hooks Reference](https://code.claude.com/docs/en/hooks)
- [Claude Code CLI Reference](https://code.claude.com/docs/en/cli-reference)
- [Claude Code Subagents](https://code.claude.com/docs/en/sub-agents)
- [Claude Code Authentication](https://code.claude.com/docs/en/authentication)
- [Claude Code Environment Variables](https://code.claude.com/docs/en/env-vars)
