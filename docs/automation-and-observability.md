# Automation API, CLI, MCP, and observability

The leader serves machine-readable endpoints, CLI subcommands, a built-in stdio MCP server, and
structured observability backed by the running leader's `instance.url`. None of these add
background usage-polling timers or switch local Claude Code logins on their own.

## CLI subcommands

- `claude-code-account-rotation status [--machine <id>] [--json]` — reads `GET /api/status`
  (optionally proxying on demand to a paired peer via `?machine=<id>`) and prints fleet health,
  active sides, alerts, burn-now candidates, stale accounts, and recent errors.
- `claude-code-account-rotation refresh [--account <email>] [--machine <id>] [--wait]` — triggers a
  bounded on-demand usage refresh pass locally or through a paired peer.
- `claude-code-account-rotation plan [--json]` — reads `GET /api/recommendations` to print the
  single-source-of-truth `BurnOrderPlanner` ranking.
- `claude-code-account-rotation rotate-ci [--account <email>] [--roles <csv>] [--role <name>] [--dry-run] [--force] [--requeue|--no-requeue] [--allow-overlap]`
  — calls `POST /api/ci/smart-rotate` to preview or execute burn-order CI role failover. Unknown options fail with exit code `2`.
- `claude-code-account-rotation diagnostics [--machine <id>] [--limit <n>] [--json]` — reads
  `GET /api/diagnostics` (optionally proxying on demand to a paired peer via `?machine=<id>`) from
  the in-memory structured ring buffer.
- `claude-code-account-rotation mcp [--config <path>]` — runs an embedded stdio JSON-RPC 2.0 MCP
  server exposing `get_status` (supports optional `machine` and `ifNoneMatch` for `304`),
  `get_diagnostics` (supports optional `machine` and `limit`),
  `get_burn_plan`, `refresh_account`, and `smart_rotate_ci`.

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
- `GET /api/events` — Server-Sent Events stream of `burn_now`, `ci_threshold_hit`, `ci_exhausted`,
  `refresh_failed`, `peer_offline`, `ci_rotated`, `account_switched`, and `stop_failure` events.
- `POST /api/events/stop-failure` — records a local Claude Code `StopFailure` hook notification and
  publishes an event.
- `POST /api/refresh?wait=true`, `POST /api/accounts/{email}/refresh?wait=true`,
  `POST /api/machines/{machine}/refresh` — bounded on-demand usage refresh passes locally or via
  paired-peer proxy.
- `GET` / `PUT /api/settings/ui` and `GET` / `PUT /api/settings/automation` — reads or persists
  `ui` (including `configured: false` until explicitly saved) and `ciAutomation` settings in
  `config.json`.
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
- **`ciAutomation`**: conservative defaults (`apiKeyAutoRotationEnabled: false`,
  `oauthCiAutoRotationEnabled: false`, `allowMcpSmartRotate: false`, `rotateThresholdPercent: 95`,
  `requeueLimitFailedRuns: true`, `avoidLocalLiveHolders: true`, `staleThresholdMinutes: 30`,
  `burnNowWindowHours: 36`, `webhookUrl: null`). `requeueLimitFailedRuns` applies after any
  successful CI rotation (manual or automatic), while `apiKeyAutoRotationEnabled`,
  `oauthCiAutoRotationEnabled`, and `allowMcpSmartRotate` all default to `false` (opt-in). MCP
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
  `account_switched`, `stop_failure` — internal `quota_updated` events never leave the machine),
  sending `{ id, type, timestamp, payload }` with account email fields (`account`, `targetAccount`,
  `nextCiPick`, `previousAccount`, `email`) and email addresses inside all string values
  recursively SHA-256 hashed (`sha256:<16-hex>`) by default unless
  `observability.hashAccountEmailsInMetrics` is explicitly set to `false`.
- **`ui`**: persisted dashboard theme preset, mode (defaults to `system`), accent hue, shell,
  density, typography, and corner radius (`preset`, `mode`, `accentHue`, `shell`, `density`,
  `typography`, `radiusLg`).
