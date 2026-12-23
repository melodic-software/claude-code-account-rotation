# Features and Live Contracts

Concise feature map and runtime invariants for `claude-code-account-rotation`, anchored by the Layer 6 verification script at [verify-live.mjs](eng/verify-live.mjs).

## CLI Entrypoints

Source: [Program.cs](src/ClaudeCodeAccountRotation.App/Program.cs), [StartupArguments.cs](src/ClaudeCodeAccountRotation.App/Configuration/StartupArguments.cs)

| Invocation | Behavior |
|---|---|
| `claude-code-account-rotation [--config <path>] [--port <n>] [--open]` | Starts leader or follower dashboard server (`--port 0` binds an ephemeral loopback port) |
| `claude-code-account-rotation --read-ci-usage [--emails] [--all-accounts]` | Asks the running leader for a CI usage read, waits for it, prints the result and exits; starts nothing itself, and exits non-zero with the reason when no instance is running or when run on the follower |
| `claude-code-account-rotation --version` | Prints informational version and exits `0` |
| `claude-code-account-rotation --help` | Prints CLI usage and exits `0` |

## HTTP Endpoints

Mapped in [AppComposition.cs](src/ClaudeCodeAccountRotation.App/Hosting/AppComposition.cs) and `Endpoints/*`.

| Method & Path | Mode | Auth | Contract |
|---|---|---|---|
| `GET /healthz` | Both | Open (loopback Host only) | `200 text/plain` body `Healthy`, `Cache-Control: no-store` |
| `GET /` | Leader | Open (loopback Host only) | `200 text/html` dashboard shell; `<meta name="ccar-instance-token">` populated only when authenticated, empty otherwise |
| `GET /app.js`, `/app.css`, `/favicon.svg` | Leader | Open (loopback Host only) | `200` same-origin static assets (not mapped in follower mode) |
| `GET /api/dashboard` | Leader | Bearer or cookie | `DashboardView` JSON (`liveAccount`, `accounts`, `warnings`, `capturedAt`, `refresh`, `alerts`, `alertThresholds`, `laneCatalog`) |
| `GET /api/sides`, `/api/sides/{side}` | Leader | Bearer or cookie | State of each other side of this machine |
| `GET /api/lane-catalog`, `/api/lane-history` | Leader | Bearer or cookie | Configured CI role catalog and lane assignment history |
| `GET /api/browser-profiles`, `/api/remote-control` | Leader | Bearer or cookie | Local browser profiles and Remote Control task status |
| `GET /api/dashboard` | Follower | Bearer or cookie | `FollowerDashboardView` JSON (`role: "follower"`, `side`, `liveAccount`, `liveLoginDead`) |
| `GET /api/import-status` | Follower | Bearer or cookie | `ImportStatusView` JSON (`imported`, `journalStep`, `detail`) |
| `POST`/`PUT`/`PATCH`/`DELETE /api/*` (not `/api/peer/v2/*`) | Mode-specific | Bearer or cookie + Same-Origin | Mutations guarded by `SameOriginMutationFilter` |
| `/api/peer/v2/*` | Leader | Signed request from a paired machine | Fleet sync, hand-offs and control between paired machines, limited by each peer's scope |

## Security and Runtime Invariants

1. **Loopback Host Guard** ([LoopbackHostMiddleware.cs](src/ClaudeCodeAccountRotation.App/Security/LoopbackHostMiddleware.cs) & `HostFilteringOptions`): Only `localhost`, `127.0.0.1`, `[::1]`, and `::1` `Host` headers are permitted; any other `Host` fails closed with `400`, except on `/api/peer/v2/*`, which also accepts the configured `machine.meshListenAddress` host.
2. **Loopback Token Auth** ([LoopbackTokenMiddleware.cs](src/ClaudeCodeAccountRotation.App/Security/LoopbackTokenMiddleware.cs)): Unauthenticated requests to `/api/*` (and `/` in follower mode) fail closed with `401` `{"error":"unauthorized"}`. `/api/peer/v2/*` takes a signed request from a paired machine instead of the token.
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
