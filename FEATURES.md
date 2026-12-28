# Features and Live Contracts

Concise feature map and runtime invariants for `claude-code-account-rotation`, anchored by the Layer 6 verification script at [verify-live.mjs](eng/verify-live.mjs).

## CLI Entrypoints

Source: [Program.cs](src/ClaudeCodeAccountRotation.App/Program.cs), [StartupArguments.cs](src/ClaudeCodeAccountRotation.App/Configuration/StartupArguments.cs)

| Invocation | Behavior |
|---|---|
| `claude-code-account-rotation [--config <path>] [--port <n>] [--open]` | Starts leader or follower dashboard server (`--port 0` binds an ephemeral loopback port) |
| `claude-code-account-rotation --read-ci-usage [--emails] [--all-accounts]` | Asks the running leader for a CI usage read, waits for it, prints the result and exits; starts nothing itself, and exits non-zero with the reason when no instance is running or when run on the follower |
| `claude-code-account-rotation status [--json]` | Reads `GET /api/status` from the running leader and prints a concise fleet status summary (or raw JSON) |
| `claude-code-account-rotation refresh [--account <email>] [--machine <id>] [--wait]` | Triggers a bounded usage refresh pass (all, one account, or one paired machine) against the running leader |
| `claude-code-account-rotation plan [--json]` | Reads `GET /api/recommendations` from the running leader to print the SSOT burn-order plan |
| `claude-code-account-rotation switch [--machine <id>] [--side <name>] [--account <email>] [--dry-run]` | Selects an eligible account for a native, WSL or paired side and previews or applies the switch |
| `claude-code-account-rotation automation [--json]` | Prints CI and local automation policy without the webhook URL |
| `claude-code-account-rotation rotate-ci [--account <email>] [--roles <csv>] [--role <name>] [--dry-run] [--force] [--requeue] [--no-requeue] [--allow-overlap]` | Calls `POST /api/ci/smart-rotate` on the running leader to preview or execute burn-order CI failover |
| `claude-code-account-rotation diagnostics [--limit <n>] [--json]` | Reads `GET /api/diagnostics` from the running leader's in-memory structured ring buffer |
| `claude-code-account-rotation mcp [--config <path>]` | Runs a stdio JSON-RPC 2.0 MCP server exposing `get_status`, `get_burn_plan`, `get_telemetry` (streams: `diagnostics`, `actions`, `traces`, `logs`, `events`, `ui_snapshot`), `refresh_account`, `smart_rotate_ci`, `switch_side`, `get_automation_policy` and `update_automation_policy` backed by the running leader |
| `claude-code-account-rotation --version` | Prints informational version and exits `0` |
| `claude-code-account-rotation --help` | Prints CLI usage and exits `0` |

## HTTP Endpoints

Source: `Endpoints/*.cs` and `Hosting/AppComposition*.cs`; [FeaturesDocParityTests.cs](tests/ClaudeCodeAccountRotation.App.Tests/FeaturesDocParityTests.cs) fails when this table and the default leader/follower mapped routes differ (sandbox-only `/api/__sandbox/*` routes are outside this table and parity check). Query and body contracts for automation and telemetry routes live in [automation-and-observability.md](docs/automation-and-observability.md); other routes follow their handlers in `Endpoints/*.cs`.

Auth by path: `GET /healthz`, the leader's `GET /`, the static assets listed below, and `GET /fonts/*` are open to a loopback `Host`; `/api/peer/*` takes a signed peer request limited by the peer's scope; `/modules/**/*.js` and every other `/api/*` route take the bearer token or cookie, and `/api/*` mutations also pass [SameOriginMutationFilter](src/ClaudeCodeAccountRotation.App/Security/SameOriginMutationFilter.cs).

| Method & Path | Mode | Contract |
|---|---|---|
| `GET /healthz[?format=json]` | Both | `200 text/plain` body `Healthy` (or JSON diagnostics summary), `Cache-Control: no-store` |
| `GET /` | Leader | Dashboard shell; `<meta name="ccar-instance-token">` is filled only when authenticated |
| `GET /app.js`, `/app.css`, `/favicon.svg`, `/modules/{views,drawer,overlays,fleet-peers,studio}.css` | Leader | Same-origin static assets |
| `GET /api/dashboard` | Leader | `DashboardView` JSON |
| `GET /api/status` | Leader | Compact fleet health with a strong `ETag`; `If-None-Match` answers `304 Not Modified` |
| `GET /api/recommendations` | Leader | `BurnOrderPlanner` ranking for local sides and CI roles |
| `GET /api/diagnostics`, `/api/actions`, `/api/traces`, `/api/logs/recent`, `/api/events/recent`, `/api/ui/state` | Leader | Recent local telemetry, also read by the MCP `get_telemetry` streams |
| `POST /api/telemetry/ui` | Leader | Stores browser UI telemetry |
| `GET /api/events` | Leader | Server-Sent Events stream of live refresh, switch and failover events |
| `GET`/`PUT /api/settings/ui`, `GET`/`PUT /api/settings/automation` | Leader | `ui`, `ciAutomation` and `localAutomation` sections of `config.json` |
| `POST /api/refresh`, `/api/accounts/{email}/refresh`, `/api/machines/{machine}/refresh`, `/api/refresh/ci-roles`, `/api/hooks/rate-limit` | Leader | On-demand usage read of all accounts, one account, a paired machine, CI-role accounts, or the live account |
| `POST /api/accounts`, `PATCH`/`DELETE /api/accounts/{email}`, `POST /api/accounts/{email}/adopt-live` | Leader | Roster edits and adoption of the live login |
| `POST /api/accounts/{email}/login`, `GET /api/login-sessions/{id}`, `POST /api/login-sessions/{id}/code`, `/api/login-sessions/{id}/cancel` | Leader | Account login session |
| `POST /api/accounts/{email}/sessions/login`, `DELETE /api/accounts/{email}/sessions/{familyId}` | Leader | Adds or removes an extra parked login of one account |
| `POST /api/accounts/{email}/switch`, `GET /api/remote-control` | Leader | Switches this side; Remote Control task status |
| `POST /api/accounts/{email}/console-page`, `GET /api/browser-profiles` | Leader | Opens an account page in its browser profile; lists local profiles |
| `POST /api/accounts/{email}/ci-token`, `GET /api/ci-token-sessions/{id}`, `POST /api/ci-token-sessions/{id}/code`, `/api/ci-token-sessions/{id}/cancel` | Leader | `claude setup-token` session |
| `PUT`/`DELETE /api/accounts/{email}/api-key`, `PUT`/`DELETE /api/accounts/{email}/admin-key`, `PUT`/`DELETE /api/accounts/{email}/ci-token-value` | Leader | Sets or removes a secret in the OS credential store |
| `POST /api/accounts/{email}/api-key/check`, `/api/accounts/{email}/api-key/push`, `/api/key-credit/check` | Leader | Checks or pushes a stored Console key; runs one opt-in key-credit pass |
| `POST /api/accounts/{email}/assign`, `/api/assign`, `GET /api/assign/{id}` | Leader | Starts and reads CI role assign jobs |
| `POST /api/local/smart-switch` | Leader | Switches a native, WSL or authorized remote side to a disjoint spare. Set `dryRun` for a preview |
| `POST /api/ci/smart-rotate` | Leader | Previews (`dryRun`) or executes burn-order CI role failover while avoiding live holders |
| `GET /api/lane-catalog`, `POST /api/lane-catalog/refresh`, `GET /api/lane-history`, `POST /api/roles/check`, `/api/kill-switches` | Leader | CI role catalog, assignment history, role checks and kill switches |
| `GET /api/old-credentials`, `POST /api/old-credentials/delete` | Leader | Lists old credential files and deletes the confirmed ones |
| `GET /api/sides`, `/api/sides/{side}`, `POST /api/sides/{side}/start`, `/api/sides/{side}/accounts/{email}/switch`, `/api/sides/{side}/release`, `/api/sides/transit/cancel` | Leader | State and control of this machine's other sides |
| `POST /api/machines/{machine}/sides/{side}/switch`, `/api/machines/{machine}/sides/{side}/release` | Leader | Switches or releases a side of a paired machine |
| `GET /api/fleet/config`, `PATCH /api/fleet/machine`, `POST /api/fleet/peers`, `PATCH`/`DELETE /api/fleet/peers/{machine}`, `POST /api/fleet/peers/sync`, `/api/fleet/peers/{machine}/test` | Leader | Machine settings and paired peers |
| `GET /api/peer/dashboard`, `/api/peer/fleet-dashboard`, `/api/peer/status`, `/api/peer/diagnostics`, `/api/peer/telemetry`, `/api/peer/roster` | Leader | Reads for a paired machine |
| `POST /api/peer/sync`, `/api/peer/families/pull`, `/api/peer/families/pull/ack` | Leader | Fleet sync and parked-login hand-off |
| `POST /api/peer/import`, `/api/peer/import/commit`, `/api/peer/import/abort`, `GET /api/peer/import-status` | Leader | Single-slot login hand-off |
| `POST /api/peer/refresh`, `/api/peer/accounts/{email}/refresh`, `/api/peer/remote-switch`, `/api/peer/remote-release` | Leader | Usage reads and side control requested by a paired machine |
| `PATCH`/`DELETE /api/peer/accounts/{email}`, `POST /api/peer/accounts/{email}/assign`, `/api/peer/assign`, `GET /api/peer/assign/{id}`, `POST /api/peer/roles/check`, `/api/peer/kill-switches`, `/api/peer/ci-secrets/check` | Leader | Roster and CI work delegated by a paired machine |
| `POST /api/stop` | Leader | Stops this leader and its configured side |
| `POST /api/shutdown` | Both | Stops only the process that receives it |
| `GET /api/dashboard`, `/api/import-status` | Follower | `FollowerDashboardView` and `ImportStatusView` JSON |
| `POST /api/import`, `/api/import/commit`, `/api/import/abort`, `/api/logout`, `/api/usage/read` | Follower | Leader-driven login hand-off, logout and live usage read |

## Security and Runtime Invariants

1. **Loopback Host Guard** ([LoopbackHostMiddleware.cs](src/ClaudeCodeAccountRotation.App/Security/LoopbackHostMiddleware.cs) & `HostFilteringOptions`): Only `localhost`, `127.0.0.1`, `[::1]`, and `::1` `Host` headers are permitted; any other `Host` fails closed with `400`, except on `/api/peer/*`, which also accepts the configured `machine.meshListenAddress` host.
2. **Loopback Token Auth** ([LoopbackTokenMiddleware.cs](src/ClaudeCodeAccountRotation.App/Security/LoopbackTokenMiddleware.cs)): Unauthenticated requests to `/api/*` (and `/` in follower mode) fail closed with `401` `{"error":"unauthorized"}`. `/api/peer/*` takes a signed request from a paired machine with `X-Ccar-Protocol-Version: 2` instead of the token.
3. **Security Headers** ([SecurityHeadersMiddleware.cs](src/ClaudeCodeAccountRotation.App/Security/SecurityHeadersMiddleware.cs)): Responses include `X-Content-Type-Options: nosniff` and `Content-Security-Policy: default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'`.
4. **No Token Exposure on Dashboard Views** ([DashboardViews.cs](src/ClaudeCodeAccountRotation.App/Dashboard/DashboardViews.cs)): Dashboard payloads carry account metadata and refresh telemetry without raw secret tokens.
5. **Bounded Loopback Latency**: Loopback `/healthz` and read API probes complete within `--max-latency-ms` (default `2000` ms).
6. **Active-only refresh** ([ActiveUsageRefreshLoop.cs](src/ClaudeCodeAccountRotation.App/Quota/ActiveUsageRefreshLoop.cs)) is off by default. Enabling local rotation or scheduled CI refresh allows the leader to refresh CI holders and stale online sides under the shared budget. The statusline watcher makes no usage request. [Proactive rotation](docs/automation-and-observability.md#proactive-rotation) has separate local, CI and MCP permissions.

## Live Verification Gate

```bash
# Against a running instance with its instance.url file
node eng/verify-live.mjs --instance-file <path-to-instance.url>

# Full linux-x64 publish + follower boot + Layer 6 probe suite
bash eng/smoke-linux-publish.sh

# Pure validator and argument unit tests
node --test tests/js/*.test.js
```
