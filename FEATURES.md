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
| `claude-code-account-rotation rotate-ci [--account <email>] [--roles <csv>] [--role <name>] [--dry-run] [--force] [--requeue] [--no-requeue] [--allow-overlap]` | Calls `POST /api/ci/smart-rotate` on the running leader to preview or execute burn-order CI failover |
| `claude-code-account-rotation diagnostics [--limit <n>] [--json]` | Reads `GET /api/diagnostics` from the running leader's in-memory structured ring buffer |
| `claude-code-account-rotation mcp [--config <path>]` | Runs a stdio JSON-RPC 2.0 MCP server exposing `get_status`, `get_diagnostics`, `get_burn_plan`, `refresh_account`, and `smart_rotate_ci` backed by the running leader |
| `claude-code-account-rotation --version` | Prints informational version and exits `0` |
| `claude-code-account-rotation --help` | Prints CLI usage and exits `0` |

## HTTP Endpoints

Mapped in [AppComposition.cs](src/ClaudeCodeAccountRotation.App/Hosting/AppComposition.cs) and `Endpoints/*`.

| Method & Path | Mode | Auth | Contract |
|---|---|---|---|
| `GET /healthz[?format=json]` | Both | Open (loopback Host only) | `200 text/plain` body `Healthy` (or JSON diagnostics summary when `format=json`), `Cache-Control: no-store` |
| `GET /` | Leader | Open (loopback Host only) | `200 text/html` dashboard shell; `<meta name="ccar-instance-token">` populated only when authenticated, empty otherwise |
| `GET /app.js`, `/app.css`, `/favicon.svg`, `/modules/{views,drawer,overlays,fleet-peers,studio}.css` | Leader | Open (loopback Host only) | `200` same-origin static assets (not mapped in follower mode) |
| `GET /api/dashboard` | Leader | Bearer or cookie | `DashboardView` JSON (`liveAccount`, `accounts`, `warnings`, `capturedAt`, `refresh`, `alerts`, `alertThresholds`, `laneCatalog`) |
| `GET /api/status` | Leader | Bearer or cookie | Compact fleet health, active sides (`activeSides`), alerts, burn-now, stale, and error counters; emits strong `ETag` and honors `If-None-Match` with `304 Not Modified` |
| `GET /api/recommendations` | Leader | Bearer or cookie | SSOT `BurnOrderPlanner` ranking for local sides and CI roles |
| `GET /api/diagnostics` | Leader | Bearer or cookie | Recent structured diagnostic entries from `DiagnosticsRingBuffer` |
| `GET /api/events` | Leader | Bearer or cookie | Server-Sent Events stream of live refresh, switch, failover, and stop-failure events |
| `POST /api/events/stop-failure` | Leader | Bearer or cookie + Same-Origin | Records a local Claude Code `StopFailure` hook notification and publishes an event |
| `GET` / `PUT /api/settings/ui`, `GET` / `PUT /api/settings/automation` | Leader | Bearer or cookie (+ Same-Origin on `PUT`) | Reads or persists `ui` and `ciAutomation` sections in `config.json` |
| `POST /api/refresh[?wait=true]`, `POST /api/accounts/{email}/refresh[?wait=true]`, `POST /api/machines/{machine}/refresh` | Leader | Bearer or cookie + Same-Origin | Starts an on-demand refresh pass locally or via paired-peer proxy; optional bounded `?wait=true` |
| `POST /api/ci/smart-rotate` | Leader | Bearer or cookie + Same-Origin | Previews (`dryRun`) or executes burn-order CI role failover while avoiding active local holders |
| `POST /api/peer/refresh` | Leader | Signed request + `X-Ccar-Protocol-Version: 2` | Remote mesh refresh proxy for accounts held on a paired peer |
| `GET /api/sides`, `/api/sides/{side}` | Leader | Bearer or cookie | State of each other side of this machine |
| `GET /api/lane-catalog`, `/api/lane-history` | Leader | Bearer or cookie | Configured CI role catalog and lane assignment history |
| `GET /api/browser-profiles`, `/api/remote-control` | Leader | Bearer or cookie | Local browser profiles and Remote Control task status |
| `GET /api/dashboard` | Follower | Bearer or cookie | `FollowerDashboardView` JSON (`role: "follower"`, `side`, `liveAccount`, `liveLoginDead`) |
| `GET /api/import-status` | Follower | Bearer or cookie | `ImportStatusView` JSON (`imported`, `journalStep`, `detail`) |
| `POST`/`PUT`/`PATCH`/`DELETE /api/*` (not `/api/peer/*`) | Mode-specific | Bearer or cookie + Same-Origin | Mutations guarded by `SameOriginMutationFilter` |
| `/api/peer/*` | Leader | Signed request + `X-Ccar-Protocol-Version: 2` | Fleet sync, hand-offs and control between paired machines, limited by each peer's scope |

## Security and Runtime Invariants

1. **Loopback Host Guard** ([LoopbackHostMiddleware.cs](src/ClaudeCodeAccountRotation.App/Security/LoopbackHostMiddleware.cs) & `HostFilteringOptions`): Only `localhost`, `127.0.0.1`, `[::1]`, and `::1` `Host` headers are permitted; any other `Host` fails closed with `400`, except on `/api/peer/*`, which also accepts the configured `machine.meshListenAddress` host.
2. **Loopback Token Auth** ([LoopbackTokenMiddleware.cs](src/ClaudeCodeAccountRotation.App/Security/LoopbackTokenMiddleware.cs)): Unauthenticated requests to `/api/*` (and `/` in follower mode) fail closed with `401` `{"error":"unauthorized"}`. `/api/peer/*` takes a signed request from a paired machine with `X-Ccar-Protocol-Version: 2` instead of the token.
3. **Security Headers** ([SecurityHeadersMiddleware.cs](src/ClaudeCodeAccountRotation.App/Security/SecurityHeadersMiddleware.cs)): Responses include `X-Content-Type-Options: nosniff` and `Content-Security-Policy: default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'`.
4. **No Token Exposure on Dashboard Views** ([DashboardViews.cs](src/ClaudeCodeAccountRotation.App/Dashboard/DashboardViews.cs)): Dashboard payloads carry account metadata and refresh telemetry without raw secret tokens.
5. **Bounded Loopback Latency**: Loopback `/healthz` and read API probes complete within `--max-latency-ms` (default `2000` ms).
6. **No Timed Usage Reads or Token Refreshes** ([RefreshRequest.cs](src/ClaudeCodeAccountRotation.App/Quota/RefreshRequest.cs)): Only a request route starts a refresh pass. No background service reads usage or refreshes a parked login, so a usage alert comes only after a read that someone or the optional stop hook started.

## Live Verification Gate

```bash
# Against a running instance with its instance.url file
node eng/verify-live.mjs --instance-file <path-to-instance.url>

# Full linux-x64 publish + follower boot + Layer 6 probe suite
bash eng/smoke-linux-publish.sh

# Pure validator and argument unit tests
node --test tests/js/*.test.js
```
