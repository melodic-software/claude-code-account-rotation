# Statusline Usage State

`claude-code-account-rotation` reads rate-limit snapshots written by a Claude Code status line without
calling the usage endpoint and without creating folders inside `liveConfigDirectory`.

## File format

Every versioned file must conform to [docs/schemas/usage-state.schema.json](schemas/usage-state.schema.json):

- `schema_version`: integer `1` (files with an unknown `schema_version` are ignored and logged)
- `config_directory`: absolute path of the Claude Code `liveConfigDirectory` that produced the snapshot
- `captured_at`: UTC instant (ISO 8601 string or Unix epoch seconds)
- `account.email`: account email that owns the snapshot
- `rate_limits.five_hour` / `rate_limits.seven_day`: `used_percentage` (`0`–`100`) and `resets_at`

## Directory resolution

Files live at `<usageStateDirectory>/instances/<key>/rate-limits.json`, where `<key>` is opaque and the
reader matches `config_directory` against `liveConfigDirectory` (case-insensitive on Windows). The
directory resolves by first match:

1. `usageStateDirectory` in `config.json`
2. `$XDG_STATE_HOME/claude-statusline` when `XDG_STATE_HOME` is an absolute path on any OS
3. Windows: `%LOCALAPPDATA%\claude-statusline\state`
4. Linux, WSL, and macOS: `~/.local/state/claude-statusline`

## Transition and follower push

During the transition, existing `rate-limits/rate-limits.json` and `statusline/rate-limits.json` files
under `liveConfigDirectory` continue to be read (newest `captured_at` wins), and startup creates neither
folder. Followers also watch their local statusline files and push snapshots in real time to the leader's
`POST /api/sides/{side}/usage-observation` endpoint.
