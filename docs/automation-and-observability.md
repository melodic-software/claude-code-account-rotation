# Automation API, CLI, MCP, and observability

The leader serves machine-readable endpoints, CLI subcommands, a built-in stdio MCP server, and
structured observability. CLI and MCP use the first configured leader file in this order —
`CCAR_INSTANCE_FILE`, `leaderInstanceFile` in config, then `<appDataDirectory>/instance.url`.
Point a follower at its leader's file. Keep that file private because it contains a bearer token.
If the selected file is missing or invalid, the command fails. Sandbox commands ignore the
environment override.

## Proactive rotation

All automatic writes and scheduled usage reads start disabled. Configure one leader for the
fleet in **Theme & policy studio**. The leader watches `statusline/rate-limits.json` and the
existing `rate-limits/rate-limits.json` under the live config directory. A changed usage window
can trigger evaluation without an API call.

- Set `localAutomation.enabled` to switch online native and WSL sides. Paired sides also require
  `includeRemotePeers` (default `false`), an online, unpaused `FullOperator` peer and permission
  for that side. Local `fiveHourThresholdPercent` and `sevenDayThresholdPercent` default to
  88 and 94. Either open window can trip a switch. The leader chooses a usable parked login
  in burn order, below both thresholds and outside online sides and CI roles. Attempts on
  each side have a `cooldownMinutes` period (default 5). Successful switches emit
  `account_switched` with `trigger` set to `auto_local`. Automatic switching waits for a running
  refresh pass to finish before selecting a spare.
- Local automation schedules live reads on online local and paired sides without a fresh
  observation or read. Only `ciAutomation.activeRefreshEnabled` (default `false`) schedules
  CI role holders and permits scheduled reads to refresh parked logins. Paused accounts and
  idle spares are skipped. Each section has an `activeRefreshIntervalMinutes` setting (default
  5, range 2–60). When both are enabled, the shorter interval applies. The worker shares the
  manual refresh budget, stops on a 429 and waits out the lockout.
- Statusline updates trigger CI evaluation only with `ciAutomation.statuslineFailoverEnabled`
  (default `false`). CI writes still require the corresponding OAuth or API key rotation grant.
- CI `fiveHourThresholdPercent` and `sevenDayThresholdPercent` each inherit
  `rotateThresholdPercent` (95) when omitted or set to `null`. Automatic failover first requires
  a disjoint spare strictly below both limits. If `allowOverlapFallback` is enabled, CI can
  instead choose the account with the most headroom below `overlapMaxUsedPercent` (96), even
  when a local side holds it. The target's highest open usage must be at least five percentage
  points lower than the source's. This emits `overlap_fallback_used`. After a successful fallback,
  each moved role waits `localAutomation.cooldownMinutes` before another automatic rotation.
  `avoidLocalLiveHolders` controls ordinary recommendations and manual CI rotation.
  When no account qualifies, the leader emits `fleet_exhausted` and `ci_rotation_failed`.
  Retries after backoff stay silent for the same account, window, reset time and refusal.
  A change of refusal or role assignment, or a successful rotation, clears that suppression.

To check a proposed switch before enabling automation, run these commands against the leader.
The preview applies the same eligibility rules as execution and leaves the live login in place.

```sh
claude-code-account-rotation automation --json
claude-code-account-rotation switch --dry-run
claude-code-account-rotation switch --machine desktop --side wsl --dry-run
```

## CLI subcommands

All CLI subcommands exit `0` on success, `1` on runtime/HTTP failure (writing error details to
`stderr` rather than `stdout`), and `2` on unknown options or invalid flags. Configuration creation
and migration notices also go to `stderr` so `stdout` stays clean for `jq` and stdio JSON-RPC.

- `claude-code-account-rotation status [--machine <id>] [--json]` — reads `GET /api/status`
  (optionally proxying on demand to a paired peer via `?machine=<id>`) and prints fleet health,
  active sides, alerts, burn-now candidates, stale accounts, and recent errors.
- `claude-code-account-rotation refresh [--account <email>] [--machine <id>] [--wait]` — triggers a
  bounded on-demand usage refresh pass locally or through a paired peer.
- `claude-code-account-rotation plan [--json]` — reads `GET /api/recommendations` to print the
  single-source-of-truth `BurnOrderPlanner` ranking.
- `claude-code-account-rotation switch [--machine <id>] [--side <name>] [--account <email>] [--dry-run]`
  selects a spare and switches unless you specify `--dry-run`.
- `claude-code-account-rotation automation [--json]` prints the redacted policy.
- `claude-code-account-rotation rotate-ci [--account <email>] [--roles <csv>] [--role <name>] [--dry-run] [--force] [--requeue|--no-requeue] [--allow-overlap]`
  — calls `POST /api/ci/smart-rotate` to preview or execute burn-order CI role failover. Unknown options fail with exit code `2`.
- `claude-code-account-rotation diagnostics [--machine <id>] [--limit <n>] [--json]` — reads
  `GET /api/diagnostics` (optionally proxying on demand to a paired peer via `?machine=<id>`) from
  the in-memory structured ring buffer.
- `claude-code-account-rotation mcp [--config <path>]` — runs an embedded stdio JSON-RPC 2.0 MCP
  server (negotiating MCP protocol versions up to `2025-11-25`) exposing eight tools.
  - Read-only tools (annotated `readOnlyHint: true`, `destructiveHint: false`):
    - `get_status` (optional `machine`, `ifNoneMatch` for `304`)
    - `get_burn_plan`
    - `get_automation_policy`
    - `get_telemetry` (required `stream`: `diagnostics`, `actions`, `traces`, `logs`, `events`, or
      `ui_snapshot`; optional `limit`, `machine` for `diagnostics`, `traceId` for
      `actions`/`traces`/`logs`, and `level`/`minLevel`/`category` for `logs`)
  - Action tools:
    - `refresh_account` (optional `email`, `machine`, `wait`; annotated `readOnlyHint: false`,
      `destructiveHint: false`, `idempotentHint: false`, `openWorldHint: true`)
    - `switch_side` accepts optional `machine`, `side` and `email`. It previews by default.
      Executing with `dryRun: false` requires `localAutomation.allowMcpLocalSwitch`.
    - `update_automation_policy` accepts numeric thresholds, intervals and cooldowns in partial
      `ciAutomation` or `localAutomation` objects. CI window overrides also accept `null` to
      inherit the CI threshold. Enable `localAutomation.allowMcpPolicyUpdates` in Studio or
      `config.json` first. Only operators can change automation flags, peer inclusion and
      `allowMcp*` grants. The MCP tool rejects fields outside its schema.
      Both new write tools request user interaction and carry `destructiveHint: true`.
    - `smart_rotate_ci` (`dryRun: true` by default; `destructiveHint: true`, `readOnlyHint: false`,
      `_meta: { "anthropic/requiresUserInteraction": true }`)

## HTTP endpoints

All `/api/*` routes require the loopback `Bearer` token from `instance.url` (or authenticated
session cookie), and mutating routes require `X-Claude-Code-Account-Rotation: 1` (same-origin
guard):

- `GET /api/status` (optional `?machine=<id>`) — compact fleet health, active sides
  (`activeSides`, including local native and WSL sides plus paired remote peers), alerts, burn-now,
  stale, and error counts with strong `ETag` and `If-None-Match` `304 Not Modified` support;
  proxies on demand to `GET /api/peer/status` when `machine` names a paired peer.
- `GET /api/recommendations` — `BurnOrderPlanner` ranking for local sides and CI roles.
- `GET /api/diagnostics` (optional `?machine=<id>&limit=<n>`) — recent structured diagnostic
  entries from `DiagnosticsRingBuffer`; proxies on demand to `GET /api/peer/diagnostics` when
  `machine` names a paired peer.
- `GET /api/actions` (optional `?limit=<n>&traceId=<id>`) — recent operator mutations and failures
  across UI, CLI, MCP, peer, and automation from `OperatorActionRing` (routine successful
  `/api/peer/sync` and `/api/telemetry/ui` calls are excluded; failures and aborts are recorded).
- `GET /api/traces` (optional `?limit=<n>&traceId=<id>`) — recent in-process OpenTelemetry spans
  captured by `LocalSpanRingBuffer` (one enriched HTTP server span per request following OTel HTTP
  server semantic conventions).
- `GET /api/logs/recent` (optional `?limit=<n>&level=<lvl>&minLevel=<lvl>&traceId=<id>&category=<substr>`) —
  recent structured JSONL entries from the rolling log store. `level` performs an exact match while
  `minLevel` filters by severity threshold (`trace < debug < info < warning < error < critical`);
  unrecognized level values return `400 Bad Request`.
- `GET /api/events/recent` (optional `?limit=<n>`) — recent events from the in-memory SSE event
  bus ring buffer.
- `GET /api/ui/state` — latest sanitized browser UI telemetry snapshot (active view, open overlays,
  rendered alerts, recent toasts, JS errors, and user actions).
- `POST /api/telemetry/ui` — accepts a single allowlisted UI telemetry event or batch of up to 50
  events (same-origin guard required, 16 KiB payload cap).
- `GET /api/events` — Server-Sent Events stream of every app event: the webhook event types listed
  under `ciAutomation` below, internal events such as `quota_updated`, and `resync_required` when
  missed events cannot be replayed.
- `POST /api/refresh?wait=true`, `POST /api/accounts/{email}/refresh?wait=true`,
  `POST /api/machines/{machine}/refresh` — bounded on-demand usage refresh passes locally or via
  paired-peer proxy; bounded wait responses include `elapsedMs` and `waitLimitSeconds` (HTTP `200`
  when completed within the bound, `202` when capped).
- `GET` / `PUT /api/settings/ui` and `GET` / `PUT /api/settings/automation` — reads or persists
  `ui` and automation settings in `config.json`. Automation accepts partial `ciAutomation`
  and `localAutomation` objects together. Legacy flat CI fields still work, with nested fields
  taking precedence. Responses keep flat CI fields and expose `webhookConfigured` in place
  of the URL. MCP writes are denied by default with `403 McpPolicyUpdatesDisabled`.
  Even with the policy grant, a flat or nested MCP patch that includes a flag, grant, webhook
  URL or other field outside numeric tuning returns HTTP 403. The leader records a refusal in
  diagnostics and leaves the whole patch unapplied.
- `POST /api/local/smart-switch` accepts `{ machine?, side?, targetAccount?, dryRun? }`.
  Defaults to this machine's native side and a burn-order selection. Specify `dryRun: true`
  to preview the previous and target account without switching. A named target must also
  qualify. The endpoint returns `409` for a refusal. MCP execution is denied by default
  with `403 McpLocalSwitchDisabled`. Both MCP write gates use `X-Ccar-Client: mcp`.
- `POST /api/ci/smart-rotate` — previews (`dryRun`) or executes burn-order CI role failover while
  avoiding active local holders.
- `GET /api/peer/status` and `GET /api/peer/diagnostics` — signed, sanitized peer-to-peer read
  endpoints (`SyncRead` capability, `X-Ccar-Protocol-Version: 2`) for on-demand remote status and
  diagnostics queries with zero background polling.
- `POST /api/peer/refresh` — signed peer-to-peer refresh proxy (`X-Ccar-Protocol-Version: 2`) for
  accounts held on a paired machine.
- `GET /healthz?format=json` — loopback health summary in JSON format.

## Configuration blocks in `config.json`

- **`observability`**: rolling JSONL logs under `<appDataDirectory>/logs/` (`logMaxFileBytes`,
  `logMaxFiles`), in-memory `diagnosticsRingCapacity`, optional `otlpEndpoint` (`null` by default;
  requires `https://` off loopback, `http://` on loopback only, and rejects embedded credentials),
  and `hashAccountEmailsInMetrics` (`true` by default). When `observability.otlpEndpoint` is unset,
  only the app-specific `CCAR_OTLP_ENDPOINT` environment variable is honored (subject to the same
  HTTPS/loopback validation); ambient `OTEL_EXPORTER_OTLP_ENDPOINT` is ignored so collectors
  configured for other tools never silently receive telemetry. The active endpoint and its source
  (`config` or `env:CCAR_OTLP_ENDPOINT`) are reported in `GET /api/diagnostics` (`logs.otlpEndpoint`
  / `logs.otlpEndpointSource`) and the Fleet diagnostics panel.
- **`leaderInstanceFile`** optionally points CLI and MCP at the leader's `instance.url`.
  Leave it unset to use the usual app data directory.
- **`localAutomation`** defaults to the following values.

  ```json
  {
    "localAutomation": {
      "enabled": false,
      "fiveHourThresholdPercent": 88,
      "sevenDayThresholdPercent": 94,
      "activeRefreshIntervalMinutes": 5,
      "cooldownMinutes": 5,
      "includeRemotePeers": false,
      "allowMcpLocalSwitch": false,
      "allowMcpPolicyUpdates": false
    }
  }
  ```

- **`ciAutomation`** starts with split overrides unset. See [Proactive rotation](#proactive-rotation)
  for the overlap and scheduled refresh defaults. Other defaults include `apiKeyAutoRotationEnabled: false`,
  `oauthCiAutoRotationEnabled: false`, `allowMcpSmartRotate: false`, `rotateThresholdPercent: 95`,
  `requeueLimitFailedRuns: true`, `avoidLocalLiveHolders: true`, `staleThresholdMinutes: 30`,
  `burnNowWindowHours: 36` and `webhookUrl: null`. `requeueLimitFailedRuns` applies after any
  successful CI rotation (manual or automatic). MCP
  `smart_rotate_ci` calls default `dryRun` to `true`, allowlist only schema-declared fields, and
  refuse non-dry-run writes unless `ciAutomation.allowMcpSmartRotate` is explicitly enabled.
  Editable live in the dashboard's **Theme & policy studio** drawer (which omits `webhookUrl` and
  exports only `webhookConfigured` in its JSON preview and Copy JSON output so pasted JSON cannot
  clobber a configured URL or leak secret tokens). When `ciAutomation.webhookUrl` is unset, the
  `CCAR_WEBHOOK_URL` environment variable is used as a fallback (`ciAutomation.webhookUrl` takes
  precedence over `CCAR_WEBHOOK_URL`); both require `https://` for non-loopback hosts (`http://`
  is accepted only for loopback hosts) and reject embedded credentials. Whether an outbound webhook
  is active and its source (`config` or `env:CCAR_WEBHOOK_URL`) are reported in
  `GET /api/diagnostics` (`webhookConfigured` / `webhookSource`) and the Fleet diagnostics panel
  without exposing the URL itself. Outbound webhooks emit only documented event types (`burn_now`,
  `ci_threshold_hit`, `ci_exhausted`, `refresh_failed`, `peer_offline`, `ci_rotated`,
  `local_threshold_hit`, `local_rotation_failed`, `ci_rotation_failed`, `overlap_fallback_used`,
  `fleet_exhausted`, `account_switched` — internal `quota_updated` events never leave the machine),
  sending `{ id, type, timestamp, payload }` with account email fields (`account`, `targetAccount`,
  `nextCiPick`, `previousAccount`, `email`) and email addresses inside all string values
  recursively SHA-256 hashed (`sha256:<16-hex>`) by default unless
  `observability.hashAccountEmailsInMetrics` is explicitly set to `false`.
- **`ui`**: persisted dashboard theme preset, mode (defaults to `system`), accent hue, shell,
  density, typography, and corner radius (`preset`, `mode`, `accentHue`, `shell`, `density`,
  `typography`, `radiusLg`).
