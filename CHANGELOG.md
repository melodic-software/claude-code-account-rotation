# Changelog

All notable changes to this project are documented in this file. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project adheres to
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Fixed

- **A switch of the WSL side no longer replaces a login whose copy failed its check:** the app saves a copy of the
  login that leaves that side before it replaces it. If the copy was wrong and that side also did not cancel, the app
  replaced the login anyway, and the account had to sign in again. The app now leaves the login alone, tries again by
  itself, and says what happened and what to do. API callers see the new refusals `AbortNotConfirmed` and
  `CommitNotConfirmed` (#970).
- **A damaged `roster.json` is no longer overwritten:** if the file could not be read in full or listed an account
  twice, the next change saved it without some of its entries. The app now refuses changes to the roster until the file
  is corrected, and the dashboard names the problem and what to do. API callers see `409 RosterUnreadable` (#972).
- **Checks of documents before a merge:** a pull request that changes only documents now runs the tests that look for
  personal addresses, private host names and rejected terms. Before, it was merged without them. The app itself does
  not change (#971).

## [4.2.0] - 2026-12-30

### Added

- **Leader bridge for MCP clients in WSL:** the release now has `claude-code-account-rotation-leader-bridge.mjs`, a
  Node.js script that starts the Windows leader's program from WSL, or the local one when there is no such leader, and
  waits while an installer replaces it.

## [4.1.0] - 2026-12-29

### Added

- **Versioned XDG statusline usage directory (`usageStateDirectory`):** defined
  `docs/schemas/usage-state.schema.json` (`schema_version: 1` + `config_directory`), added pure
  `UsageStateDirectoryResolver` (`config.json` -> absolute `$XDG_STATE_HOME/claude-statusline` ->
  `%LOCALAPPDATA%\claude-statusline\state` on Windows or `~/.local/state/claude-statusline` on
  Linux/WSL/macOS), stopped creating `rate-limits/` or `statusline/` folders inside
  `liveConfigDirectory`, and kept reading existing legacy files by newest `captured_at` during the
  transition (#928).
- **Event-driven follower statusline push:** followers now watch their statusline usage files and push
  observations in real time to the leader's `POST /api/sides/{side}/usage-observation` endpoint so WSL
  quota breaches trigger evaluation immediately instead of waiting for periodic refresh ticks.
- **Account subscription lifecycle status (`active`, `on_hold`, `canceled`):** persisted on `RosterEntry`
  with backward-compatible `active` default, CRDT-synced across peers, editable via API and UI, and
  excluded from burn-order recommendations, rotation, and active refresh loops (#924).
- **Local rotation hysteresis, stale-spare preference, and key-only CI eligibility:** added optional
  `localAutomation.admitFiveHourMaxPercent` and `localAutomation.admitSevenDayMaxPercent` admission
  ceilings, preferred fresh spares over stale spares (falling back to stale + background refresh when no
  fresh spare exists), and allowed key-only CI accounts (`!HasTokenHalf`) to participate in local
  subscription rotation.

### Changed

- **Vertical architecture decomposition:** decomposed all 17 multi-file `partial` classes exceeding
  1,000 aggregate lines across peer sync/handover, runtime orchestration, dashboard projection,
  HTTP endpoints, sandbox adapters, CLI commands, and DI composition into single-file, cohesive
  collaborators with zero public contract or route changes (#915, #917, #918, #919).

### Fixed

- **Failed quota read disqualification:** accounts with `read_failed`, `login_dead`,
  `login_presumed_dead`, `stranded`, `lost`, `token_refresh_failed`, or `needs_login` are disqualified
  from burn-order selection, local/CI rotation, and `bestSpare` recommendations until a subsequent
  refresh succeeds (#923).
- **Automation reliability:** latched `LocalAutoRotator` escalation events per breach window/refusal
  while preserving post-cooldown switch retries, gated `overlap_fallback_used` on an actual written role
  secret, counted skipped `ReadAccessAsync` failures in `CiFailoverRunner` so partial preparation
  failures emit `ci_rotation_failed`, allowed flat-100% statusline heartbeats to re-enter CI failover
  after `AutoRetryBackoff`, and fixed `ActiveUsageRefreshLoop` boundary skew so active sides are not
  skipped on alternate ticks (#925).
- **Peer authentication middleware (`CodeQL` `cs/user-controlled-bypass`):** removed the duplicate
  pre-auth `ContentLength` check and `EnableBuffering` call from `LoopbackTokenMiddleware` so peer body
  size enforcement runs in `PeerRequestAuthenticator` after header/key/timestamp validation (#926).
- **Security headers on every refusal of a wrong `Host`:** the `400` from ASP.NET's host filter now carries
  `Content-Security-Policy` and `X-Content-Type-Options` like every other answer.
- **README:** a leader stopped with `POST /api/shutdown` also ends the follower it started. The README said
  that only the leader stopped.

## [4.0.0] - 2026-12-28

### Added

- **Opt-in proactive fleet rotation, active-only usage sensing, and white-box CLI/MCP parity:**
  - Added pure-core `ProactiveRotationPolicy`, `LocalAutomationOptions`, and extended
    `CiAutomationOptions` (all default-off) with split live-tunable 5-hour/7-day thresholds,
    threshold-filtered burn-order selection, tiered fallback (disjoint spare -> opt-in CI/local
    overlap with headroom gain + per-role cooldown -> fail-closed exhaustion), and ADR 0001.
  - Added hybrid usage sensing: `RateLimitsTeeWatcher` (`statusline/rate-limits.json`) and opt-in
    bounded `ActiveUsageRefreshLoop` respecting `RefreshBudget` and 429 backoff without full-roster
    polling.
  - Added `LocalAutoRotator`, upgraded `CiFailoverRunner` with latched failure/exhaustion events
    and opt-in `statuslineFailoverEnabled`, added `POST /api/local/smart-switch`, CLI `switch` and
    `automation`, MCP `switch_side` / `get_automation_policy` / `update_automation_policy` (numeric
    tuning allowlist only), `leaderInstanceFile` / `CCAR_INSTANCE_FILE` resolution, Studio controls,
    and 5 webhook-allowed escalation events (`local_threshold_hit`, `local_rotation_failed`,
    `ci_rotation_failed`, `overlap_fallback_used`, `fleet_exhausted`).
- **Linux ARM64 release binary (`linux-arm64`):** `eng/publish-release-binaries.sh` now publishes
  `claude-code-account-rotation-linux-arm64` alongside `linux-x64` and `win-x64`, and
  `follower-log` selects the architecture-matching sibling binary (falling back to the neutral
  `claude-code-account-rotation` name) when invoked without `--follower`. Leader-started WSL
  sides continue to launch their configured `launch.executablePath`.

### Changed

- **CI role keying defaults (`tokenOnlyRolePrefixes`):** Removed hardcoded built-in token-only role
  prefixes (`REVIEWS`, `REVIEWS_SECURITY`, `ISSUE_LANE`) so roles without a configured `laneCatalog`
  now fail closed as token-only unless `tokenOnlyRolePrefixes` is explicitly configured in
  `config.json`. To restore the previous no-catalog behavior, set
  `"tokenOnlyRolePrefixes": ["REVIEWS", "REVIEWS_SECURITY", "ISSUE_LANE"]` (or `[]` to opt all
  prefixed roles into keyed writes without a catalog).

### Removed

- **Claude Code recovery hooks (`hooks/claude-code/`):** Removed the subagent checkpoint, stop-failure
  and resume hooks, and the headless loop wrapper. Subagents that a person interrupted stayed in the
  checkpoint file, so a later resume could report them as cut off by a rate limit. Remove their entries
  from `~/.claude/settings.json` before you delete installed copies. `hooks/rate-limit-stop.sh` stays.
- **Stop-failure event:** Removed `POST /api/events/stop-failure`, the `stop_failure` event and webhook
  type, and the `stop_failures_total` counter. Only the removed hooks sent it.

### Fixed

- **WSL side restart loop:** A start request while the old WSL build was still installed made the leader
  restart the follower every 30 seconds. The leader now starts no wait for an exit that its own stop
  caused, and still brings the side up later if it stopped the follower and could not start it again.

## [3.19.0] - 2026-12-24

### Added

- **Accessibility, keyboard focus, and modal hardening:**
  - Added shared modal focus trapping (`trapDrawerTab`) and `#app-shell.inert` background
    isolation for both Studio and Account Inspector drawers, persisted WCAG 2.1.4 keyboard
    shortcut toggle (`keyboardShortcuts`), `tabindex="-1"` skip-link target, scroll-padding
    against sticky/fixed overlays, `>= 24x24px` interactive target sizing, `forced-colors`
    switch/selection parity, and accessible `aria-label`/`aria-describedby`/`aria-colspan`
    semantics across views, popovers, and forms.
- **API, CLI, and MCP observability ergonomics:**
  - Added `minLevel` (`>=` severity threshold) filtering on `GET /api/logs/recent` and
    `get_recent_logs` MCP tool, explicit 200-entry default bound on bare `GET /api/lane-history`,
    16 KiB body cap on `POST /api/events/stop-failure`, `ReadOnlyAnnotations` on read-only MCP
    tools, and updated `docs/automation-and-observability.md`.

### Fixed

- **Backend OpenTelemetry, CRDT sync, and CLI diagnostics:**
  - Enriched ASP.NET Core's `HttpRequestIn` server span in-place instead of emitting duplicate
    root server spans with mismatched `traceId`s, aligned HTTP server span status with OpenTelemetry
    semantic conventions (`Unset` for 1xx-4xx, `Error` for 5xx), and subscribed `OtlpJsonExporter`
    to `Microsoft.AspNetCore`.
  - Fixed the 15-second no-op CRDT `peer_merge` loop (`RosterCrDT`, `RosterFile`, `PeerSyncService`)
    that emitted spurious `roster_changed` and `peer_synced` events, batched `usage-cache.json`
    writes only for changed snapshots, excluded successful `/api/peer/sync` and `/api/telemetry/ui`
    heartbeats from flooding JSONL rolling logs and `/api/actions`, resolved blank `""` legacy roles
    in `laneAttribution`, preserved non-zero CLI exit codes in `Program.cs`, and routed CLI config
    notices and HTTP errors to `stderr`.
- **Visual craft, responsive layout, zero-CLS, and interaction reliability:**
  - Fixed translucent `.explainer-popover` bleed-through, clipped `Reset filters` in `.flyout-popover`,
    sidebar `.settings-popover` clipping, topbar overflow below `1360px`, shadowed `--sticky-nav-h`,
    boot-time theme/shell/density restoration, `Pair a machine` modal scrolling, `320px`-`1440px`
    reflow, WCAG 2.2 AA contrast on pace/alert ticks, borders, and light-theme bars, unified
    `<select>` heights/alignment, and compact density parity in matrix-scroll mode.
  - Eliminated double-negative kill-switch copy, preserved billing-safety checkboxes, draft labels,
    pasted secrets, scroll position, and focus across live SSE updates, fixed `syncActionButtons`
    and in-flight locks across all tabs and drawers, added Studio unsaved-policy dirty guards,
    redacted PII/paths in client telemetry, and standardized `Intl` pluralization and local-time
    formatting.

## [3.18.0] - 2026-12-24

### Added

- **Reactive SSE frontend push, W3C traceparent, and Fleet Action & Trace Timeline:**
  - Added `modules/event-stream.js` connecting `EventSource("/api/events")` with `Last-Event-ID`
    resume, backoff reconnection on closed streams, domain-scoped invalidations, and fast polling
    while refresh passes are running.
  - Added `modules/ui/client-telemetry.js` minting W3C `traceparent` headers on mutations,
    batching UI telemetry to `POST /api/telemetry/ui`, exposing read-only `window.__CCAR_INSPECT__`,
    and rendering `Fleet -> Action & trace timeline` with trace drill-down and `Configured sides`
    switch controls.
- **Bounded scrollbars, motion-safe feedback, policy explainers, and shared-profile UX:**
  - Bounded `Role activity log (last 30 days)` to `420px` with inline search and newest-first
    cursor pagination (`Load more`), pinned `Old credentials cleanup` actions, prevented sibling
    card stretching (`align-items: start`), and added thin themed scrollbars across bounded lists.
  - Added `modules/ui/change-tracker.js` snapshot row/side flash highlights (`[data-flash]`),
    entering-alert animations, 4-tier staleness decay with a 30s live-ago ticker, and accessible
    `popover="auto"` policy explainers (`modules/ui/explainer.js`).
  - Unified usage-alert rendering and `Smart rotate CI` preview (`modules/ui/usage-alerts.js`),
    added `Reload profiles`, `(used by ...)` profile annotations, `Acknowledge shared browser
    profile`, proactive Fleet Strip `Rotate`, persisted side-switch dropdown choices across
    re-renders, and `tests/js/architecture.test.js` guardrails.

### Fixed

- Fixed vertical sidebar mode pushing `.ledger-head` to the bottom via `--sticky-nav-h`, long
  `<select>` profile labels overflowing the Inspector drawer, tab-switch ghosting, Latin-1 encoding
  on `X-CCAR-Action` headers, and `needsAttention` threshold parity between badges and visible rows.

## [3.17.0] - 2026-12-24

### Added

- **Live usage alerts and reactive SSE event stream:**
  - Evaluated usage alerts live from current merged quota state and configured `BurnPolicy` /
    `ConflictPolicy` across `/api/dashboard` and `/api/status`, including stored-CI-token-aware
    `bestSpare` recommendations and `acknowledgeSharedBrowserProfile` roster suppression.
  - Added reactive SSE event publishing for `roster_changed`, `quota_updated`, `ci_rotated`,
    `alerts_changed`, and `resync_required`, with `Last-Event-ID` replay support and sequence-gap
    detection on `GET /api/events`.
- **Zero-black-box OpenTelemetry, operator action ring, UI telemetry, and MCP observability tools:**
  - Added `RequestTelemetryMiddleware` to extract and echo W3C `traceparent` and `X-Trace-Id`
    headers, log mutations/failures/slow reads, and capture operator actions into
    `OperatorActionRing` while raising default `Microsoft.AspNetCore` logging to `Warning`.
  - Added in-process `LocalSpanRingBuffer`, `UiTelemetryStore`, OTLP JSON export fan-out for logs
    and UI telemetry, and `eng/dev-otel-dashboard.sh` for local Aspire dashboard inspection.
  - Added read/ingest observability routes (`GET /api/actions`, `GET /api/traces`,
    `GET /api/logs/recent`, `GET /api/events/recent`, `GET /api/ui/state`, `POST /api/telemetry/ui`),
    structured start/completion logging in `CiFailoverCoordinator.SmartRotateAsync`, and 5 read-only
    MCP tools (`get_recent_actions`, `get_traces`, `get_recent_logs`, `get_recent_events`,
    `get_ui_snapshot`).
- **Non-destructive `--sandbox` mode and `snapshot-redacted` CLI subcommand:**
  - Added `--sandbox <dir> [--provider fake|replay] [--scenario <file>]` with fail-closed
    `SandboxPathGuard` isolation, deterministic fake adapters (`ISecretStore`, `ICiSecretWriter`,
    `IGhVariableWriter`, `IGhApiReader`, `IGhActionsRerunClient`, `IClaudeCli*`,
    `IUsageEndpointClient`, `IBrowser*`, `IDesktopNotifier`), ephemeral port `0` binding, and
    sandbox-only control routes (`GET /api/__sandbox/side-effects`, `POST /api/__sandbox/scenario`).
  - Added the read-only `snapshot-redacted` CLI subcommand to export an anonymized sandbox scenario
    JSON snapshot from a running leader instance.

## [3.16.0] - 2026-12-24

### Added

- **On-demand peer machine parity for MCP, CLI, and automation HTTP reads:**
  - Added optional `machine` targeting to `get_status` and `get_diagnostics` in `McpStdioServer`,
    `--machine <id>` to `status` and `diagnostics` in `CliCommands`, and `?machine=<id>` to
    `GET /api/status` and `GET /api/diagnostics` in `AutomationEndpoints` (#793).
  - Added authenticated, sanitized peer-to-peer read endpoints `GET /api/peer/status` and
    `GET /api/peer/diagnostics` (`SyncRead` capability, `X-Ccar-Protocol-Version: 2`) that run
    strictly on demand with zero background polling overhead, omit host-local paths/endpoints,
    preserve stable ETag/304 semantics across remote peers, and refuse version-drift 404 or
    secret-bearing responses cleanly.

## [3.15.0] - 2026-12-23

### Fixed

- **Burn-first single-account Smart Fill and actionable Smart Rotate CI:**
  - Updated `smartFillAssignments` to pack all CI roles (both keyed and token-only) onto the
    single top burn-order eligible account instead of round-robin splitting roles across multiple
    accounts, preventing parallel drain and eliminating redundant stacked billing-safety cards.
  - Updated the `Burn queue` usage-alert `Smart rotate CI` action to pass `force: true` for the
    alerted account so clicking it on an active alert (for example at 77%, past a 70% alert
    threshold) rotates immediately instead of returning a no-op; added a clean confirmation flow on
    `Assign roles` when no role is above the 95% auto-rotate threshold yet.
  - Collapsed large (`> 2`) per-role `Move ...` alert buttons into a `Move individual roles`
    disclosure below the primary `Smart rotate CI` action.
- **Deduplicated Kill Switches & consistent typography/spacing across all four views:**
  - Removed duplicate rendering of kill switches inside `Check roles`; the `Kill switches` header
    button now toggles a single structured panel in place (zero scroll jump), separating writable
    organization switches from collapsed read-only repository overrides.
  - Unified typography scale (matching `.mono` and `--text-sm` x-height across `Fleet` key-value
    grids and diagnostics), aligned `Paired machines` side rows with fixed-track controls,
    eliminated double-bordered billing-safety cards, harmonized dark/light toast contrast, and
    capped content width at `1440px` for consistent margins across all four views.

## [3.14.0] - 2026-12-23

### Changed

- **Unversioned `/api/peer/*` mesh routes with `X-Ccar-Protocol-Version: 2` header negotiation:**
  - Moved all peer-to-peer mesh HTTP routes from `/api/peer/v2/*` to `/api/peer/*` across server
    routing (`PeerV2Endpoints`), loopback/mesh middlewares (`LoopbackHostMiddleware`,
    `LoopbackTokenMiddleware`), `DirectMeshHttpsTransport`, `RemotePeerDrainClient`, and all
    outbound fleet callers.
  - Added the `X-Ccar-Protocol-Version: 2` header (`PeerAuthHeaders.ProtocolVersionHeader`) to
    every outbound peer HTTP request and enforced it in `PeerRequestAuthenticator`, rejecting
    missing or incompatible protocol versions with `426 Upgrade Required` and malformed values with
    `400 Bad Request`.
  - Hardened parked-family pull ack recovery (`ParkedFamilyHandoffService`) to discard a staged
    credential pair only on explicit hand-off refusals (`handoffRefusal: true`, `reclaimed: true`,
    or `retired: true`), preserving quarantined logins across mixed-version upgrade windows if a
    peer returns a host/routing `400`, `404`, or `426` during replay.
  - Preserved all existing cryptographic domain separators (`ccar-peer-v2:*`, `peer-v2-import:*`,
    `peer-v2-export:*`, `peer-v2-family-pull:*`) and local state filenames
    (`state/peer-v2-pending-patch.json`, `state/peer-v2-import-receipts.json`) unchanged so existing
    Desktop ↔ Laptop paired keys and on-disk state remain valid across upgrade.
  - **Upgrade note:** Because `/api/peer/v2/*` routes are removed cleanly in this release, allow any
    in-flight parked-family hand-offs to finish and upgrade paired machines (such as Desktop and
    Laptop) together to `v3.14.0`.

## [3.13.0] - 2026-12-23

### Added

- **Observability, automation API, CLI subcommands, and built-in MCP server:**
  - Added rolling JSONL file logging (`<appDataDirectory>/logs/`), an in-memory structured
    `DiagnosticsRingBuffer`, OpenTelemetry `ActivitySource`/`Meter` instrumentation with optional
    OTLP JSON export (`observability.otlpEndpoint`, off by default), and an `AppEventBus` powering
    Server-Sent Events (`GET /api/events`) plus optional outbound webhooks (`ciAutomation.webhookUrl`,
    off by default).
  - Added `GET /api/status` (with strong `ETag` and `If-None-Match` `304 Not Modified`),
    `GET /api/recommendations`, `GET /api/diagnostics`, `POST /api/events/stop-failure`,
    `POST /api/machines/{machine}/refresh`, `GET`/`PUT /api/settings/{ui,automation}`,
    `POST /api/ci/smart-rotate`, `POST /api/peer/v2/refresh`, bounded `POST /api/refresh?wait=true`,
    and `GET /healthz?format=json`.
  - Added 6 CLI subcommands (`status`, `refresh`, `plan`, `rotate-ci`, `diagnostics`, `mcp`) and an
    embedded stdio JSON-RPC 2.0 MCP server (`claude-code-account-rotation mcp`) exposing
    `get_status`, `get_diagnostics`, `get_burn_plan`, `refresh_account`, and `smart_rotate_ci`.
- **Single-source-of-truth burn-order planner and CI failover controls:**
  - Added `BurnOrderPlanner` unifying account ranking across dashboard, CLI, MCP, and CI failover
    with configurable `ciAutomation` thresholds (`rotateThresholdPercent`, `staleThresholdMinutes`,
    `burnNowWindowHours`, `avoidLocalLiveHolders`), opt-in `oauthCiAutoRotationEnabled` (`false` by
    default), and `GhActionsRequeueService` for requeuing rate-limit-failed GitHub Actions runs
    after failover.
- **Cockpit UI overhaul & Theme & Policy Studio:**
  - Added the machine cockpit switcher (`This machine` / paired machines / `All machines`),
    per-action button locks with inline spinners, actionable quarantine/recovery notice cards
    (`Notice i of N`, expandable paths, one-click delete), the live **Theme & policy studio**
    drawer (`studio-drawer.js`, `studio.css`) with in-place DOM updates and `config.json`
    persistence, and Diagnostics / Smart Rotate CI integration across views.
- **Official Claude Code subagent recovery hooks (`hooks/claude-code/`):**
  - Added cross-platform `.sh` and `.ps1` hooks (`SubagentStart`, `SubagentStop`, `StopFailure`,
    `SessionStart`) with 0-byte normal-turn output and single-shot `<= 4`-line interrupted-subagent
    recovery summaries, plus an optional headless loop wrapper (`claude-loop-wrapper.{sh,ps1}`)
    supporting `--resume --allow-account-switch`, local-only lane filtering, and
    `CCAR_INSTANCE_URL_FILE` for WSL sides.

### Fixed

- **On-demand usage refresh & remote mesh proxy (preserving v3.12.0 no-timer posture):**
  - Preserved `CapturedAt` across follower live CLI usage reads, avoided HTTP fallback on expired
    follower live access tokens (`SessionWillRefresh`), proxied on-demand refreshes for accounts
    held on paired peers via `POST /api/peer/v2/refresh`, surfaced structured `RefreshFailureReason`
    and recovery hints on dashboard cards, stamped `hasCompletedOnboarding: true` on live directory
    switches, separated peer HTTP timeouts (`15s` sync/probe, `30s` default, `90s` long mutations),
    moved WSL reconciliation to a debounced non-blocking background scheduler, and logged corrupt
    cache/roster JSON warnings instead of swallowing them.
- **Studio drawer, toast overlap, and scoped alert actions:**
  - Eliminated mid-drag range-slider teardown, double drawer renders, and late async hydration
    clobbering in `studio-drawer.js` / `boot.js`, omitted `webhookUrl` from Studio JSON exports
    (keeping only `webhookConfigured` so pasted JSON cannot clobber a configured webhook URL or
    leak secret tokens), shifted `.toast-stack` clear of the open studio drawer, scoped Burn-view
    alert `Smart rotate CI` buttons per account, and pruned resolved notice IDs from expanded state.

## [3.12.1] - 2026-12-23

### Fixed

- **Symlink & reparse-point safety on peer-v2 imports:** Validates incoming profile folders before
  staging or swapping credentials, checks `DirectoryLinks.ProfileOrSessionSlot` before creating
  newly allocated secondary slots (`sessions/sN`), and skips linked profile folders with a warning
  during post-swap slot bookkeeping so a pre-existing link cannot strand a committed swap or block
  startup recovery.
- **Remote hand-off vs sync causal race:** Re-stamps the incoming remote `holder.json` `Since`
  timestamp on hand-off completion (`CompleteParkAsync`) before clearing
  `remote-switch-journal.json`, and skips remote-holder reconciliation for any outbound sync or
  probe initiated while a remote hand-off journal was open or unreadable (`IOException`,
  `UnauthorizedAccessException`, `JsonException`) so local journal corruption cannot break peer
  probes.

## [3.12.0] - 2026-12-23

### Removed

- **Timed usage reads:** The leader no longer reads the usage of CI-role accounts every 15 minutes, or
  of a roster account just after a usage window resets. Usage is read when the page opens, on Refresh,
  for `--read-ci-usage`, and, for the live account, when the rate-limit stop hook fires. A parked
  login's tokens are refreshed only inside a read or switch that someone asked for. Usage alerts and
  their desktop notifications come only from reads that someone starts.
- **Unused switches:** the CI check no longer reads or shows `LOCAL_CODEX_RUNNER_ENABLED`,
  `LOCAL_GEMINI_RUNNER_ENABLED` and `GOOGLE_PROVIDER_DISABLED`. The CI lanes have no Codex or
  Gemini runner and no Google provider.

## [3.11.2] - 2026-12-23

### Fixed

- **Peer-v2 import local slot & holder tracking (`SideLiveAccountAmbiguous`):** Records a free
  local session-family slot (`default` or `sessions/sN`), `holder.json`, `profile.json`, and
  `live-owner.json` `sessionFamily` when a remote peer imports credentials onto this machine's
  local or child (WSL) side, releases stale local outgoing holders on commit, preserves
  `IncomingAccount` on child-side commits, and backfills untracked active peer-v2 receipt holders
  on startup so switching both sides away from a peer-pushed account no longer deadlocks with
  `SideLiveAccountAmbiguous`.
- **Stale remote-machine `holder.json` reconciliation:** Drops stale remote-machine `holder.json`
  records (and prunes now-empty idle secondary slot directories) during peer sync and probes once
  fresh online telemetry confirms the remote side moved to another account, while preserving
  holders whenever the remote side is offline, still live on the account, or has an open remote
  switch journal.
- **Remote vs local side collision in multi-session assignment:** Preserves `HeldByMachine` on
  `SessionFamilySlot` so a remote machine holding `windows` or `wsl` no longer collides with the
  local machine's `SideName` to produce a false `AlreadyOnTarget` refusal, and labels remote
  holders with their machine prefix.
- **Fleet pull availability for held-away accounts:** Allows the dashboard and local switch
  endpoint to pull a spare parked family from an online peer even when another local or remote
  side already holds a session family for that account.

## [3.11.1] - 2026-12-21

### Fixed

- **Adaptive matrix scroll hint accuracy:** Hides the `"Scroll right -> to reach all peers"`
  helper caption automatically when a 3+ machine ledger fits cleanly inside the current viewport
  without horizontal overflow, and updates live on viewport resize.
- **Automated PR review/merge OIDC broker wiring:** Passes `LANES_BROKER_URL` and
  `LANES_BROKER_AUDIENCE` through `on-pull-request-review.yml` so unattended `Merge Pull Request`
  mints scoped `melodic-automation-lanes` tokens instead of falling back to read-only
  `GITHUB_TOKEN`.

## [3.11.0] - 2026-12-21

### Added

- **Cross-OS fleet decoupling & bidirectional ACLs (Wave 1):**
  - Replaced Windows-centric side assumptions with OS-specific native side names (`windows`,
    `macos`, `linux`, `local`), split bidirectional peer trust scopes cleanly so incoming and
    outgoing remote capabilities are enforced independently, unified local machine label SSOT
    across backend configuration and dashboard payloads, ensured offline/paused peer telemetry
    does not pollute active holders, and parallelized multi-peer sync execution.
- **N-machine / M-side adaptive UI scaling (Wave 2):**
  - Upgraded `.fleet-strip` to scale from 1 to 10+ machines via `@container stage` breakpoints:
    standalone `1M/1L` caps chip width at `460px`, `2-4` lanes preserve the compact 1-row grid,
    and `5+` lanes render machine-grouped `.lane-machine-group` containers inside a horizontal
    snap-scroll strip with an `"N machines · M lanes"` header bar and accessible left/right
    scroll controls.
  - Added CSS-spec-safe adaptive sticky-account matrix scrolling (`data-matrix-scroll="true"`)
    for `5+` lanes using `.ledger-scroll-wrap` (`overflow: auto; max-block-size: min(74dvh, 760px)`),
    sticky header row (`z-index: 6`), sticky Status + Account columns (`z-index: 4`, top-left
    corner `z-index: 9`), and a scroll hint bar while keeping `<= 4` lanes viewport-sticky.
  - Upgraded machine filters to hide the redundant `"This machine"` chip when standalone,
    auto-upgrade to a `<select>` dropdown at `5+` total machines (`4+` paired peers), and
    auto-prune stale `machineFilter` values when a paired peer is removed.

### Changed

- **Inline fix pills, zero frontend hardcoding, and SOLID/SSOT cleanup:**
  - Moved row-level `Sign in`, `Sign in again`, and `Adopt` actions out of `.cell-actions` into
    `.account-badges` as compact inline action pills, reclaiming `+105px` of horizontal matrix
    budget across all viewports and eliminating `1280px` / `1200px` / `768px` 2M/4L clipping.
  - Eliminated all hardcoded `"Desktop"` literals and fabricated `{ side: "windows" }` peer
    fallbacks, fixed `shortSideLabel` for multi-distro sides (`wsl-ubuntu` -> `Ubu`, `wsl-debian`
    -> `Deb`, `linux-arch` -> `Arc`), and upgraded `compactHolderLabel` to compute minimal unique
    machine prefixes (`De:Win` vs `Dv:Win`, `St:Mac` vs `Se:Lin`).
  - Consolidated `localMachineLabel`, `buildFleetMachineGroups`, `bestRemoteCandidate`, and
    `isOnlineHolder` in `fleet-domain.js`, extracted neutral `ledger-filters.js` to break
    view-to-view coupling between `accounts-view.js` and `burn-view.js`, unified `VIEW_PAGE_SIZES`
    (migrating retired `5` -> `8` and `13` -> `"all"`), `MAX_SESSION_FAMILIES`, `MACHINE_ID_PATTERN`
    (aligned with C# `MachineId.Parse`), and `releaseRemotePeerSide`, and deleted dead Wave-1
    `fleet-rail.js`, `renderFleetView`, and unused rail/chevron CSS (~900 lines removed).

### Fixed

- **Offline/paused remote-holder truthfulness & narrow-viewport polish:**
  - Stopped offline or paused remote peer holders from blocking Smart Fill, suppressing
    `Burn now`, hiding login actions, or misclassifying accounts in `Active now` vs `Parked`
    location filters.
  - Widened single-lane matrix headers and switches (`data-lanes="1"`, `84px` min) to prevent
    machine-name truncation, added horizontal scroll wrapping to `.drawer-lane-row` switches for
    `5+` sides on `320px` sheets, hid desktop-irrelevant mobile holder checkboxes above `760px`,
    renamed `"Show remote peers in rail"` to `"Show remote peers in strip"`, and fixed plural
    peer/side copy.

## [3.10.0] - 2026-12-21

### Added

- **Unified multi-machine assignment matrix & remote side release (Waves 1 & 2):**
  - Added per-account `remoteTargets` readiness contract (`active`, `local`, `handoff`,
    `needs-session`, `disabled`), `localSide` metadata, `canRelease` side flags, truthful remote
    `ActiveHolders`, and `POST /api/machines/{machine}/sides/{side}/release` control-plane release.
  - Replaced the stacked Burn queue hero rail with a compact 1-row 4-lane fleet strip (`~64-72px`
    tall) featuring neutral online-idle indicators, 7-day pace meters, non-live switch
    recommendations, and one-click local/remote secondary lane release with confirmation dialogs.
  - Upgraded the Burn queue and Accounts ledger into a grouped multi-machine assignment matrix
    (`Desktop`, `Laptop`, etc.) with color-independent, `forced-colors`-safe check, handoff arrow,
    and plus signifiers, dynamic local side labels (`Win`, `WSL`, `Mac`, `Linux`, `Local`), unified
    all-machine lane controls in the Inspector drawer, and a mobile 1-tap `Assign` button.

### Changed

- **Burn queue defaults & truthfulness:** Defaulted `pageSize` to `"all"` (with `All`, `8`, `15`,
  `25` choices and hidden 1-of-1 pagination navigation), suppressed `Burn now` for accounts active
  on any local or remote lane, suppressed duplicate stacked email sublines, updated `Assign roles`
  live-holder guards and `Fill every row` defaults to respect all fleet holders, and deduplicated
  `Fleet` sections (local sides, remote peer sides, and API key auto-rotation).

### Fixed

- **CSS cascade, responsive layout, and WCAG 2.2 accessibility:** Moved responsive and
  `forced-colors` rules in `fleet-peers.css` into `@layer layout` and `@layer overrides`,
  eliminated mobile row text collision and `.nav-sync-pill` crushing, kept tablet (`<= 1024px`)
  navigation on a single `52px` sticky row, aligned sticky `.ledger-head` under `--sticky-nav-h`,
  removed `:focus-visible` ring clipping on `.seg-switch`, upgraded interactive control borders to
  `--line-strong` (`>= 3:1` non-text contrast), replaced `.btn.primary:disabled` opacity fading
  with high-legibility tokens, and fixed conflicting login actions on remote-held accounts in the
  Inspector drawer.

## [3.9.2] - 2026-12-21

### Fixed

- **One-click peer-pull switching and ready state on paired peers:** Enabled `CanSwitchHere` and
  `OfferedTo` in `DashboardAssembler` for roster accounts backed by an online peer's pullable
  parked login (`PeerPullAvailableFrom`), cleared the first-run setup banner when pullable peer
  accounts exist, and treated peer-pullable accounts as ready in `domain.js` / `ledger-grid.js` so
  a freshly synced peer shows accurate ready counts and active `[Win | WSL]` switch buttons with
  peer-pull tooltips instead of false `"Needs login"` warnings.

## [3.9.1] - 2026-12-21

### Fixed

- **Mobile navigation sync pill overlap & sidebar fit:** Sized `.nav-sync-pill` cleanly with
  `min-inline-size: 0`, tightened sidebar pill padding/font so `Synced with <Peer> · <age>` fits
  without clipping, and collapsed `.brand-text` beside `.nav-sync-pill` at `<= 760px` so the
  brand icon and sync pill never overlap on narrow `360px` viewports.
- **ViewTransition rapid-tab-switch rejection:** Attached `.catch(() => null)` handlers to
  `document.startViewTransition()` `.ready` and `.finished` promises so rapid tab switches do not
  emit unhandled `AbortError` promise rejections.

## [3.9.0] - 2026-12-21

### Added

- **Peer-to-peer autonomous fleet architecture (Waves 1 to 3):** Replaced the `primary` plus
  read-only `edge` and 2-slot `Travel Reserve` model with a local-first, peer-to-peer mesh where
  every paired machine runs at full local capability online or offline and reconciles state
  automatically over P-256 + SPKI HTTPS.
  - **Local-first CRDT roster, usage, and history sync (Wave 1):** Added `MachineRole.Peer`
    (accepting legacy `"primary"` / `"edge"` configs and ignoring legacy `travelReserve` without
    startup errors), per-field LWW `RosterCrDT` with 90-day deletion tombstones, silent peer roster
    merges, per-bucket `QuotaState` / `UsageSnapshotCache` merges preserving Ultra sessionless
    `n/a`, `CiUsageSchedule` freshness checks, and bounded cursor sync for `lane-history.jsonl`.
  - **Peer sync engine, parked-family handoff, hybrid CI, and management API (Wave 2):** Added
    background `PeerSyncWorker` / `PeerSyncService` (`POST /api/peer/v2/sync`, 4s per-peer timeout,
    15s cadence plus mutation triggers), on-demand `ParkedFamilyHandoffService`
    (`POST /api/peer/v2/families/pull`) wired into local switching, smart hybrid CI routing across
    peers holding stored secrets, token-free remote switches on
    `POST /api/machines/{machine}/sides/{side}/switch`, and loopback fleet management routes
    (`/api/fleet/config`, `/api/fleet/machine`, `/api/fleet/peers*`) with atomic `config.json`
    persistence and live registry / TLS hot-reload.
  - **Multi-machine UI surfaces and in-app peer pairing (Wave 3):**
    - Replaced opaque `"2x active"` badge suppression in the ledger with explicit machine-qualified
      holder pills (`Desktop · Win`, `Desktop · WSL`, `Laptop · Win`, `Laptop · WSL`) with shared
      quota burn tooltips and `Available via <Peer>` cues when a peer holds a pullable spare login.
    - Extended `ccar.view.v2` preferences with `machineFilter`, `showRemoteHolders`, and
      `showRemotePeersInRail`, adding dynamic **Machine and readiness** filters and full filter /
      toggle parity across both **Burn queue** and **Accounts** views.
    - Added collapsible remote peer cards with live status and one-click remote switching in the
      Fleet Rail, plus a non-blocking nav sync status pill (`Synced with <Peer>`, `<Peer> offline ·
      local mode`, `Isolated mode`, `Peer sync paused`).
    - Added **This machine** (editable label, mesh listen address, **Work isolated** toggle,
      **API key auto-rotation** toggle, **Copy pairing bundle**) and **Paired machines**
      (`Sync now`, themed **`+ Pair a machine`** modal with live JSON validation and explicit trust
      scope selection, inline scope selector, `Test`, `Pause/Resume`, `Remove`, and remote side
      switching) in the **Fleet** view.
    - Added an **Across fleet** section to the Inspector drawer showing active holders, local
      logins, stored CI secret hosts, peer-pull hints, and one-click **Add back to roster** /
      **Remove local credentials** actions for `"Not on roster"` local leftovers.

### Removed

- **Legacy Edge lockout and Travel Reserve modules:** Removed `TravelReservePolicy`,
  `TravelReserveSlot`, `TravelReserveCoordinator`, `FleetEdgeProxyService`, `EdgeConnectionState`,
  `EdgeProxyEndpoints`, and all `503 primary leader is offline` intercepts.

## [3.8.1] - 2026-12-20

### Fixed

- **Fleet view version badge overflow:** Shortened 40-character build metadata SHAs to a 7-character
  prefix (`3.8.1+<short>`) with the full version string in the `title` tooltip across `Service and
  refresh state` and `Configured sides`, and added `min-inline-size: 0` / wrapping flex rules on
  `.peer-row` and `.peer-meta` so the `Release` button never clips outside its card.

## [3.8.0] - 2026-12-20

### Added

- **Full-stack 14-pillar UX polish across the web dashboard and API contract.**
  - **Dashboard and side metadata:** `GET /api/dashboard` and `GET /api/sides` now emit
    `machineLabel` (configured `machine.label` or `"Desktop"` fallback) and build `version` so
    fleet cards, holder badges, and service status display accurate host and version metadata.
  - **Themed accessible confirmation dialogs:** Replaced all 17 native `window.confirm()` calls
    with a shared `<dialog class="confirm-dialog">` featuring verb-first destructive labels,
    dark/light parity, Escape/backdrop dismissal, Tab focus trapping, and focus restoration.
  - **Keyboard shortcuts and URL hash navigation:** Added `/` (focus search), `1-4` (switch views),
    and `r` (refresh) shortcuts alongside `#burn`, `#assign`, `#fleet`, and `#accounts` hash sync
    (preserving `#t=` token extraction) and reduced-motion-aware View Transitions.
  - **Stackable dismissible toasts and reconnect resilience:** Upgraded `#toast` into a
    hover-pausing, dismissible toast stack with `role="alert"` on errors, Undo action support on
    `Smart fill`, a reconnecting banner on transient fetch failures, `document.hidden` poll pause,
    and inline 401 token recovery guidance pointing to `instance.url`.
  - **Compact mobile Fleet Rail and empty states:** Collapsed secondary meters on `<= 760px` so the
    Burn queue peeks above the fold, restored mobile row chevrons, expanded coarse-pointer touch
    targets, differentiated zero-accounts onboarding (`Add an account`) from zero-filter results
    (`Reset filters`), surfaced `setup` / `warnings` on Burn and `apiKeyAutoRotation` on Fleet, and
    added dismissible active-filter pills and pace/alert micro-legends.

### Changed

- **Typography, color, and CSS architecture:** Paired bundled `Lora` serif headings with `Poppins`
  UI copy and `--mono` technical values (session IDs, credential paths, timestamps, secret names),
  unified light/dark `oklch()` tokens with WCAG AA contrast (`--accent-ink`, `--accent-press`,
  `--line-strong`), added `@media (forced-colors: active)` support, extracted overlay/dialog/toast
  styles into statically linked `modules/overlays.css`, and added container-query column folding
  plus critically damped drawer motion.
- **Signal hygiene and uniform UX writing:** Distinguished fresh cooldown skips (`"read N s ago"`)
  from spent-budget errors so healthy accounts report `"all up to date"` instead of inflating
  attention badges; reserved `"Burn now"` pills for accounts not yet active on every target;
  standardized `Sign in` / `Sign in again`, `Needs attention`, `Token + key`, capitalized browser
  names, sentence-case badges, and `"Edit roster settings and notes"` collision warnings.

### Fixed

- **Boot FOUC, drawer scroll loss, and interaction polish:** Statically linked all stylesheets in
  `index.html` with a layout-matched skeleton and synchronous saved-theme boot; patched the open
  inspector drawer in place (preserving scrollTop, adding `aria-labelledby`, focus trap, dirty/session
  close guards, touch `Save`/`Cancel` on rename, and `aria-invalid` validation); fixed
  `refresh(true)` force propagation, checkbox `.check-row` layout, unconfirmed billing safety
  checkbox defaults, multi-active holder badges, orange high-usage beacon pulses, and duplicate
  `Extra usage` labels.

## [3.7.1] - 2026-12-20

### Fixed

- **Consistent casing in holder badges and alert move buttons.** Ledger holder pills now render
  peer-held accounts as `Desktop · WSL` (matching `Desktop · Win`) rather than lowercase
  `in use by wsl`, and usage-alert move buttons format role names through `roleTitle` (e.g.
  `Move Issue lane`).
- **Eliminated console log noise in `AppFactory` integration tests.** Cleared default console
  logging providers before attaching the in-memory test log provider in `AppFactory`, cutting test
  stdout noise by ~99.5% while preserving full `Logs` capture.

## [3.7.0] - 2026-12-20

### Added

- **Core fleet foundation and tier policy (#661).** Added `ProviderId`, `SubscriptionTierPolicy`
  (covering `max_20x` / Ultra alongside existing tiers), `MachineId`, `TargetId`, `PeerScope`,
  `ProtocolVersion`, and machine-qualified `HolderRecord` identity with clean dependency-inversion
  ports in `Core`.
- **Modular task-driven Fleet UI (#665).** Rebuilt the dashboard around four task-focused views
  (`Burn`, `Assign`, `Fleet`, `Accounts`) with Auto/Light/Dark Anthropic warm `oklch()` themes,
  equal-width `Win | WSL` toggles, CSS `subgrid` alignment, burn-pace ticks, paging, flyout filters,
  uniform sentence-case copy, and a responsive mobile bottom tab bar with bottom-sheet inspector.
- **Multi-session OAuth families for simultaneous Win + WSL use (#668).** Accounts now support
  multiple independent single-holder refresh-token session families (`1..8`) so the same account can
  run concurrently on Windows and WSL with clear shared-burn badges and per-session management in
  the inspector drawer.
- **Direct mesh E2E peer sync and peer-v2 control plane (#664).** Added P-256 signed, E2E-sealed
  `/api/peer/v2/*` routes with pre-routing identity verification, group-level fail-closed
  `RequiredPeerCapability` enforcement, two-phase credential hand-off with durable per-caller
  receipts, and prepare/commit fleet drain coordination.
- **Local Edge Proxy, token-free offline cache, and single-holder Travel Reserve (#666).** Edge
  hosts now proxy live fleet views and control-plane actions to the primary over `/api/peer/v2/*`,
  fall back cleanly to a token-free `FleetSnapshotCache` when offline, and support single-holder
  Travel Reserve checkout, offline local switching, and verified checkin behind dedicated
  `PeerCapability.TravelReserve` and `reserve`-side authorization.
- **Old credentials can be deleted from the page.** An Old credentials disclosure lists the files
  in `quarantine/`, `quarantine/superseded/` and `recovery/stale/` by name, age and size, and
  deletes the ones you tick once you confirm. `GET /api/old-credentials` returns the same list, and
  `POST /api/old-credentials/delete` deletes only the listed files its `paths` name, and only with
  `"confirm": true`. Nothing else under the app data directory can be deleted this way, and a
  file's contents are never read or shown. Nothing deletes these files on its own.

### Changed

- **Canonical switch catalog and fail-closed review gate.** Removed retired `legacyAliases` and
  `invertedLegacyAliases` fields from embedded `switches.json`, and updated
  `.github/workflows/on-pull-request-review.yml` to require
  `AUTOMATION_LANES_REPO_ENABLED == 'true'` instead of `!= 'false'` (Check roles still warns
  `not set, or not visible to this sign-in` when GitHub answers 404).

### Fixed

- **Lane history no longer grows without bound.** An append that finds `lane-history.jsonl` at
  1 MiB or more first renames it to `lane-history.jsonl.1`, replacing the one before, so the history
  takes at most two files. `GET /api/lane-history` and the History disclosure read both, oldest
  first. A rename that fails is logged as a warning and the entry is still appended.
- **Hardening: API key auto-rotation reports an unexpected switch value.** When
  `METERED_API_KEYS_ENABLED` holds anything other than `true` or `false`, the pass records an error for
  that organization. It can still disable keys when no credit is left, but it does not rotate keys. It
  also does not turn keys back on that were disabled before or during that state, even after the value
  is corrected; turn those back on by hand once credit is available. A desktop notification appears when
  a rotation was held back. Use lowercase `true` or `false`.
- **Hardening: API key auto-rotation gives way to a change made during its pass.** It reads the switch
  again before each key it pushes and before it turns the switch on, and stops when it changed. It
  records a disable as its own only when nothing changed and the record was saved. A disable it can't
  confirm is still written, and keys then have to be turned back on by hand.
- **Hardening: API key auto-rotation notifies when keys need attention.** A desktop notification appears
  when a disable fails in two checks in a row, and when the record of an earlier disable can't be used,
  so keys have to be turned back on by hand.
- **No documented credential variable replaces the login of the folder a `claude` command runs
  under.** Status, login, logout and `setup-token` no longer inherit `CLAUDE_CODE_OAUTH_TOKEN`,
  `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN` or the variables of a Claude Code session the tool was
  started from, as the live usage read already did not. No command, the usage read included,
  inherits a refresh token, an Anthropic profile or its folder, a federation rule or a cloud
  provider selection any more.
- **A folder with no login reads as logged out instead of as a failed command.** `claude auth
  status` answers that with exit code 1, which the tool took for an error. Every other non-zero
  exit is still a failure, and a switch that ends with no login writes a warning to the log.
- **A switch the CLI did not confirm shows as a warning with the reason.** With Remote Control not
  running, the page reported a plain success even when the CLI answered that nobody is logged in or
  named no account. The log warns about a login with no account too.
- **The check after a switch reads the live folder the configuration names.** It ran under whatever
  `CLAUDE_CONFIG_DIR` the tool was started with, so with `liveConfigDirectory` set it could report
  on another folder.
- **Remote Control restarts after a switch only when the CLI reports a login for the new account.**
  Before, the address alone was enough.
- **Check roles shows a missing repository lane switch as its own state.**
  `AUTOMATION_LANES_REPO_ENABLED` shows as `not set, or not visible to this sign-in`, as a warning. To
  stop a repository, set it to `false`.
- **A switch with any value other than `true` or `false` shows `unexpected value`,** as a warning, and
  an organization switch then offers only Stop. Use lowercase `true` or `false`.
- `/api/roles/check` and `/api/kill-switches` have a new `state` value, `unexpected value`.
  `/api/roles/check` also has `not set`, for `AUTOMATION_LANES_REPO_ENABLED`.

## [3.6.0] - 2026-12-09

### Changed

- **The lane catalog re-reads itself and keeps token writes moving when a re-read fails.** A write
  that needs the catalog reads it again once the held one is more than 10 minutes old. If that
  read fails, Generate CI token and Assign still send a token alone by the last catalog read,
  while any write that sends an API key half, Push API key and unattended key rotation refuse as
  before. The page names the catalog in use and the failed re-read. Load lane catalog is no
  longer needed after a transient failure.

## [3.5.0] - 2026-12-09

### Added

- **Check roles releases retired roles from the roster.** A role the lane catalog no longer lists,
  that is not an extra token secret, and has neither of its secrets left in the organization is
  dropped from every account that held it, and the check names each one. A catalog read alone
  never releases a role. Retired roles no longer show as `missing` on the status page.

## [3.4.2] - 2026-12-09

### Fixed

- **Generate CI token no longer offers roles the lane catalog has dropped.** Its role list now
  matches the assign surfaces, so a token is never written to a role secret no lane reads.

## [3.4.1] - 2026-12-09

### Changed

- **Kill switches read and toggle the `FACTORY_*` variables (#603).** Check roles and
  `/api/kill-switches` now use `FACTORY_LANES_ENABLED`, `FACTORY_LANES_REPO_ENABLED`,
  `FACTORY_REVIEW_DISABLED` and `FACTORY_SECURITY_REVIEW_DISABLED` in place of the `CLAUDE_*`
  switches, beside `CLAUDE_API_KEYS_DISABLED`. The two `*_ENABLED` switches run on `true`, so the
  server now tells the page which value stops and which starts each switch.

### Fixed

- **Assign roles no longer offers roles the lane catalog has dropped (#607).** A role still held
  on the roster but gone from the catalog was listed as a row, and the server refused the whole
  batch over it, so no row was saved. Both assign surfaces now offer only the catalog's roles and
  the `extraTokenSecrets`.

## [3.4.0] - 2026-12-06

### Added

- **Opt-in CI Console API key auto-rotation and per-account credit exhaustion tracking (#598).**
  Behind `apiKeyAutoRotation` (`enabled: false` by default, `pollIntervalMinutes`: `15`, range
  `5`–`1440`) in `config.json`, the leader clears accounts whose monthly promo API credit reset has
  passed, polls non-fork `key-credit-stop-<SECRET>` artifacts across `laneRepositories`, rotates
  exhausted accounts' keyed roles to the soonest-expiring eligible spare, stamps
  `KEY_CREDIT_RESET_AT`, sets `CLAUDE_API_KEYS_DISABLED=true` when zero eligible spares remain, and
  promotes + re-enables `CLAUDE_API_KEYS_DISABLED=false` on reset when auto-rotation itself disabled
  it (never overriding a manual disable). Unattended promotion enforces fail-closed zero-billing
  checks (stored Console key, not paused, not exhausted, `costSettingsConfirmedOn` recorded, and a
  usage read confirming `extraUsage` is off). Subscription switches and OAuth tokens remain
  human-click-only.
- **Per-account API credit reset day (`1`–`31`), manual mark/clear controls, and on-demand trigger.**
  Edit panels accept `apiCreditResetDay` (with a 1-day UTC settlement buffer and a 31-day automatic
  fallback when unset), row menus offer **Mark API credit spent** / **Clear API credit stop**,
  exhausted cards display their reset date, `PUT /api/accounts/{email}/api-key` accepts optional
  `costSettings` confirmation when saving a key, and `POST /api/key-credit/check` runs one pass on
  demand.
- **`CLAUDE_API_KEYS_DISABLED` in Check roles / Kill switches.** Check roles now reads and lets the
  operator toggle `CLAUDE_API_KEYS_DISABLED` alongside the other organization kill switches.

## [3.3.4] - 2026-12-03

### Fixed

- **A switch right after a login finishes is no longer refused as "another credential change is
  in progress".** A login now shows its result only once it has let go of the lock that switches
  take, so a switch made as soon as the result appears goes ahead.
- **A second WSL follower no longer starts beside a running one on Ubuntu 26.04.** Its `mkdir`
  (uutils 0.10) reports success when it loses the race for `follower.lock`, so the lock now
  counts as taken only once its `pid` file is created under `noclobber`.

## [3.3.3] - 2026-12-02

### Fixed

- **A CLI login on the WSL side no longer locks an account out.** When `/login` in a WSL CLI
  replaces the account the leader handed that side, a Refresh now drops the leader's stale
  "in use by WSL" record for it, so its card offers Log in here. If the new login is a
  second family of an account still parked here, the Refresh records it, and a WSL switch is
  refused as a foreign family and quarantines that family when you switch with quarantine,
  instead of refusing every switch as ambiguous. The ambiguous refusal now says to Refresh, or to
  log out of Claude Code on that side and switch, rather than to restart sessions.

## [3.3.2] - 2026-12-02

### Changed

- **Assign roles reads more easily.** Roles are grouped into token and key, and token only, with
  readable names (PR verify, Fallback) and the secret name on hover; the org shows once in the
  subtitle. A long holder name is cut with its full name on hover. Fill every row sits above the
  table, a row's status shows under its Move to (a sent row says Sent, with the secrets it set on
  hover), and the footer counts the changes by what each
  sends. The dialog fades in, unless the system asks for reduced motion.

### Fixed

- **Generate CI token resets the key-credit gate.** When it sets a role's key, it now stamps
  `KEY_CREDIT_RESET_AT` as Push API key and Assign roles do, so CI tries the new key on the next
  run instead of waiting out the old key's credit stop.

## [3.3.1] - 2026-12-02

### Changed

- **Assign roles picks what each row sends.** A keyed role's row has a Send select: Token + key
  (the default), Token only or Key only, so a token can move without a stored key. The Every role
  row's Set all fills Send too, leaving token-only roles alone for Key only. A row is changed, and
  blocks Apply for a missing half, only by the halves its Send includes.
- **Assign roles opens as a dialog.** The header's Assign roles button opens a modal with a table
  (Role, Current holder, Account, Send, Status) in place of the popover, so every select lines up;
  the Every role row and the Apply footer stay in view while the rows scroll, and a narrow window
  shows each row as a card.

## [3.3.0] - 2026-12-02

### Added

- **Assign roles moves several CI roles at once.** The header's Assign roles panel lists every
  role with one account dropdown each, starting at Keep, and Set all points every row at one
  account. Apply sends only the rows that change who holds a role, asks the cost questions once
  per account that sends a key, and runs the limit-stop check first. Every row is checked before
  anything is sent; then one secret at a time is sent in the background, and each row shows
  pending, sending, sent, failed or not sent as it goes. A rate limit, or a row the roster cannot
  record, leaves every later row not sent.
- **`POST /api/assign` and `GET /api/assign/{id}`.** The batch route takes
  `{"rows":[{"account","role","halves"}],"costSettings":{"<email>":{...}}}`, refuses before
  anything is sent with the same answers as `POST /api/accounts/{email}/assign`, and otherwise
  answers 202 with a job id. `GET /api/assign/{id}` returns `done`, each row's `state` and
  `message`, and `failedRows`; a job is kept 10 minutes after it is done.

### Changed

- **Assign to role shows its progress.** The card's Assign to role panel sends through
  `POST /api/assign` and shows the row's state while it sends.
- **The `KEY_CREDIT_RESET_AT` mark runs after the answer.** Push API key, Assign to role and
  Assign roles start the mark after their writes and answer without waiting for its read and
  PATCH.
- **Stop and `/api/shutdown` refuse while an Assign roles job is sending.** On the leader, both
  answer 409 with `an assign job is running` until the job is done.

## [3.2.1] - 2026-12-02

### Fixed

- **The WSL follower comes back after `wsl --shutdown`.** When the follower exits with any code
  other than the upgrade exit, the leader waits for the side's distribution to run again,
  checking every 30 seconds with `wsl.exe --list --running --quiet`, and then starts it. The
  check never boots the distribution, so WSL kept off for maintenance stays off. Before, only
  the upgrade exit started the follower again, and any other exit left it down until the
  leader restarted or Start WSL side was pressed.

## [3.2.0] - 2026-11-27

### Added

- **A warning on dashboard rows that share a browser profile.** When two or more roster entries
  name the same browser and browser profile directory, each row warns and names the other address
  so the operator can change one in Edit before logging in. Entries on different profiles or with
  no profile set show no warning.

### Changed

- **Dashboard UX/UI quality pass and task-oriented billing safety check.**
  - **Billing safety check on API-key writes:** `Assign to role`, `Set API key` / `API key & roles`,
    and `Generate CI token` now hide the billing safety check whenever no Console API key is being
    sent (such as `Token only` roles). When the account's latest usage read confirms extra usage is
    off, the panel shows that verification instead of asking again (and still refuses whenever the
    read says extra usage is on); Console Billing auto-reload uses a pre-checked confirmation
    showing the last confirmed date instead of an unselected dropdown.
  - **Layout and theme polish:** Account names stay visible on chip-heavy rows at medium widths
    instead of collapsing to zero width; switching between System, Light, and Dark (now in the
    page header so the ledger view bar fits cleanly on one line) no longer flashes split-speed
    button fades; active segmented options have clear contrast in Dark mode; side-by-side Now
    strips match height; and the WSL strip omits its separator when detail text is absent.
  - **Panels, copy, and row menus:** `Assign to role`, `Set API key`, `Generate CI token`,
    `Store CI token`, and `Login` panels now share `Edit`'s sans-serif typography, horizontal
    primary/cancel button layout, and subtle open animation. Compact `Status` notices lead with the
    expiry date or stale age so deadlines are not clipped, Detailed mode drops the duplicate model
    line and humanizes `disabled_by_user`, and the `···` menu merges duplicate `Push API key`,
    moves first-time `Set Admin key` into `Set API key`, adds menu ARIA roles, and flips upward
    near the bottom of the viewport.

### Fixed

- **CI token sessions work with Claude Code 2.1.330 and later.** That release draws a shortened
  sign-in URL without the `code_challenge` and `state` parameters, so a CI token session showed no
  sign-in link. Every command the tool starts now sets `CLAUDE_CODE_FULL_SIGN_IN_LINK=1`, which
  makes the CLI draw the whole authorize URL again, for logins as well.

- **On Windows, a CI token session's temporary config directory is removed when the session
  ends.** Ending the session now waits for every CLI process to exit before the directory is
  deleted. Before, a CLI process could still hold its lock file there, and the directory was left
  behind.

- **Messages, logs, and documentation no longer promise server-side revocation on `claude auth logout`.**
  Anthropic's documentation claims revocation only for keyless Console sign-ins, not claude.ai
  OAuth logins, and whether `claude auth logout` revokes a claude.ai refresh token server-side is
  unverified. Account removal prompts, refusal messages, refused non-Max login messages, audit logs
  (`logout for <account> completed`), and the README now report `claude auth logout` and note that
  the refresh token may stay valid server-side until its login expires.

## [3.1.3] - 2026-11-15

### Added

- **A Theme choice on the view bar: System, Light or Dark.** System follows the operating
  system's setting, as before. The choice is kept with the other view settings in the browser's
  local storage. The page applies it when its script runs, so a reload under a theme that differs
  from the system's can show the system's for an instant.

### Changed

- **Role history reads as a record.** Its lines were drawn in the warning color; they are body
  text on the page's surface, and each time says it is UTC.
- **A duration no longer breaks across lines.** In Detailed rows `2 d 1 h` and `19 d` wrap as one
  word, and the reset line under the model-weekly and 5-hour meters wraps instead of being cut
  off with an ellipsis.

- **Row chips are all lowercase.** `Next up` reads `next up`, like `live here` and `in use by wsl`.
- **Both Now strips' switch buttons are one size.** The switch spans the strip on each, and Hand
  back is a small button under it instead of a tall one beside it.

### Removed

- **The Re-issue token button on a CI-role account's row.** Generate CI token in the row's menu
  opens the same panel with the account's roles ticked.

## [3.1.2] - 2026-11-15

### Fixed

- **A login that signs in as a different account than its row is refused.** When the row's browser
  profile was signed in to another account, the login completed as that account and its
  credentials were kept in the row's folder. Now the login ends failed, the message names the
  address that signed in, and the credentials it wrote are deleted. They are not revoked:
  `claude auth logout` is never run against another account's login, so that refresh token stays
  valid until its login expires. A row that already held a login keeps that login. A login the CLI
  reports no address for is refused the same way as one whose tier cannot be read.

## [3.1.1] - 2026-11-15

### Fixed

- **A row that offers both Log in again and Re-issue token no longer draws them over each other.**
  The row's fix slot holds one button: the login stays on the row and Re-issue token moves into
  that row's menu.

## [3.1.0] - 2026-11-15

### Changed

- **The dashboard fits a fleet on one screen.** From 1600 px wide the Now strips, the usage alerts
  and the warnings sit in a rail beside the ledger, and each account is one compact row: name and
  address, status sentence, 7-day bar, reset countdown, model-weekly and 5-hour bars, and the
  switch buttons at one place on every row. A row keeps its warnings on its face; `Detailed` shows
  every line it had before. The 5-hour column drops when no account has the window. Fleet of 13 at
  1920x1080: every row visible without scrolling, against one before.
- **Reset countdowns print days and hours** (`2 d 1 h`) from 24 hours up, and whole days from a
  week, with the reset's weekday and time on hover. Before, every reset from 48 to 59 hours read
  `2 d`.
- **The usage alerts take one line per account**, and the move to the best spare is one short
  button per role.

### Added

- **A view bar on the ledger**: order, group by status, a filter with counts, and compact or
  detailed rows, kept in the browser's local storage. `accounts[]` from `/api/dashboard`, `Next
  up` and every switch keep the server's order.
- Group headers that say what each group's time means, a fleet summary line, and a sticky column
  head.
- Rows slide to their new places when the order changes, and menus and popovers open with a short
  fade. Under reduced motion nothing moves; the fades stay.

### Fixed

- The list no longer re-announces itself to screen readers on every poll; a view change is
  announced once. A poll that redraws the rows keeps keyboard focus on the same control.
- Escape closes Add an account, Check roles and the row menu, and returns focus to the button that
  opened it. The sign-in code fields have a label, and Edit-panel checkboxes sit beside their
  labels.
- The focus ring is an outline that shows on the switch buttons and under Windows contrast themes,
  at 3:1 or better in both schemes. Disabled buttons read muted instead of dimmed.
- A hovered row no longer blinks on each poll.

## [3.0.0] - 2026-11-13

### Changed

- **Breaking for machines without the `rate-limits` plugin:** live-session quota is read from the
  `rate-limits` plugin's directory. The tee path is now
  `rate-limits/rate-limits.json` inside the live config directory, where the `rate-limits` plugin
  writes it. Until that plugin runs on a machine, the file is absent there, which the dashboard
  treats as it always has: the live card shows no tee figures and no note, and figures from Refresh
  and the other usage reads still show. The `1.0.0` entry for live-session quota now names the
  `rate-limits` tee file.

## [2.16.1] - 2026-11-08

### Fixed

- **A usage read with an unreadable percent no longer counts as 0% used.** A 5-hour, 7-day or
  scoped window whose `percent` is missing or not a number made the read count that window as 0%
  used, so the dashboard could recommend an account whose window may be spent. Such a read now
  fails as malformed and the account keeps its last good figures. A window kind this release does
  not know is skipped when it has no readable percent, so it never blocks a read.

## [2.16.0] - 2026-11-06

### Added

- **A key push resets CI's key-credit backoff.** After Push API key, or Assign to role with the
  key half, sets an organization key secret, the tool sets the organization variable
  `KEY_CREDIT_RESET_AT` to the current UTC time (`yyyy-MM-ddTHH:mm:ssZ`), so CI's key-credit gate
  (ci-workflows `check-key-credit`, input `reset-at`) drops the key's earlier credit stops and the
  next lane run tries the new key. It is the kill switches' PATCH: `gh api --method PATCH
  orgs/<org>/actions/variables/KEY_CREDIT_RESET_AT`, the visibility read just before and sent
  back, one per organization. Nothing is written when that read fails, and the variable is never
  created: when it does not exist the tool logs that and the push still succeeds. No failure here
  changes the push's answer, and nothing is sent after a rate limit stopped the push. A key set by
  hand with `gh secret set` writes no stamp, so the lanes wait out the gate's current backoff step,
  at most 24 hours.

## [2.15.1] - 2026-10-31

### Fixed

- **An account whose plan has no 5-hour window can be recommended.** An Ultra plan has no 5-hour
  window, and its usage read lists only the weekly rows. The card showed the 5-hour row as unknown,
  so the page never recommended the account. When the account's newest usage read since the
  dashboard started lists no 5-hour window and nothing newer carries one, the row now reads a dimmed "n/a", the card can say
  "Usable now", and the account can be recommended while that read is under 30 minutes old. A
  5-hour figure taken before that read no longer counts toward the account's standing. A 5-hour
  window missing only from the statusline, or from a read restored from the usage cache, still
  reads unknown and still blocks the recommendation until the next usage read.
  A CLI answer whose 5-hour window is present but has no readable figure is not taken as a plan
  without one: the usage endpoint is read instead.
  `--read-ci-usage` prints the row as `5-hour n/a`.

## [2.15.0] - 2026-10-28

### Added

- **Record several role claims in one Edit save.** Edit's "Repair a role record" lists each role
  whose token the last Check roles found unclaimed, unticked, beside the secret-name fields. Save
  records every role ticked or named on that card, each with its token set on the date above, in
  one roster write; one refused role records none. Nothing reads GitHub beyond Check roles, and
  nothing is recorded without the save. `PATCH /api/accounts/{email}` takes
  `"ciTokenSecrets":[...]` beside `"ciTokenSecret"` (#386).

## [2.14.0] - 2026-10-28

### Added

- **Assign to best spare on a usage alert.** A CI-role account's alert line carries a button per
  role whose token half it holds; a click runs Assign to role on the best spare the notification
  names, token half only. No button when no spare qualifies or the spare stores no CI token.
  Nothing assigns without the click (#255).

### Changed

- **Switch retries a paused login first.** A parked login the token endpoint refused with three
  unexplained 400s in a row is paused for 6 hours rather than dead, and its card now reads
  "login paused" and keeps Switch, on this side and the other. Switch, from either side, first
  retries that pair's refresh once, before it takes the mutation gate and through the same request
  budget, lockouts and write-back a refresh pass uses. A rotated pair clears the pause and the
  switch goes on. Another refusal refuses the switch with `TargetLoginExpired`: `invalid_grant` or
  a 401 makes the mark permanent, and another 400 renews the pause. When the budget, a lockout,
  another credential change or an unanswering endpoint stops the retry, the switch is refused with
  `LoginRetryNotSent` and a sentence naming those. A login refused outright is still refused with
  no request sent.
- **The live account's usage is read through the `claude` binary.** On each side, the live
  account is read with the binary's `get_usage` control request, in safe mode and with
  `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC` removed, from an empty folder in the app data. An
  answer older than the run is refused. Parked accounts, and any live read the binary cannot
  answer, still go to the usage endpoint, and the log says why
  ([#220](https://github.com/melodic-software/claude-code-account-rotation/issues/220)).

### Fixed

- **Generate CI token submits a real sign-in code.** `claude setup-token` took a code of 63
  characters or more, typed with its Enter in one burst, as pasted text and never submitted it;
  every real code is about 130 characters. The code now goes in as a bracketed paste, then Enter.

## [2.13.0] - 2026-10-28

### Changed

- **Outbound HTTP request lines are logged from Warning.** The `System.Net.Http.HttpClient`
  categories default to Warning, so routine peer polls no longer write a start and an end line
  each to the leader's log.

### Fixed

- **A login the token endpoint rejects is marked dead instead of handed out.** A 400
  `invalid_grant` (flat, or as the `type` of Anthropic's error envelope) or a 401 to a parked
  pair's token refresh was reported as a transport failure and retried on every pass, and a switch
  could still move that pair live, leaving the other side at "Login expired · Please run /login".
  The refusal is now its own outcome: the log names the OAuth error code, the card reads "login
  expired" and offers Log in again, no refresh is sent for that pair again until a new login
  replaces it, and a switch to it on either side is refused with `TargetLoginExpired`. Any other
  400 is retried and logged with its code and a count. The third in a row on one pair marks its
  login dead for 6 hours, after which it is tried again, even when every account gets the same
  400. The marks are held in memory; after a restart the next refusal sets them again.
- **A dead parked pair no longer blocks a switch of the other side.** When that side is live on an
  account through a login made there, and the pair still parked in that account's slot is one the
  token endpoint rejected with `invalid_grant` or a 401, the switch moves the dead pair to the superseded quarantine and parks
  that side's pair in its place, instead of refusing with `SideLiveAccountAmbiguous`. A parked pair
  nothing has rejected is still refused as before. While an online side is live on an account,
  that account's card here offers no login, which would put a second live family beside that
  side's; a rejected pair parked here says the next switch sets it aside.

## [2.12.0] - 2026-10-28

### Added

- **Every roster account is read again once its usage window resets.** The leader reads an
  account once, about a minute after a 5-hour, 7-day or model window its last figure was captured
  in resets, whether or not it backs a CI role, so an account a role is waiting to move to stops
  showing a spent window. The time comes from the reset instants the reads already hold; it is one
  read per reset, through the same pass, once-a-minute budget and lockouts as every other read.
  CI-role accounts keep their 15-minute read, and get the same one read when a reset falls between
  two of those.
- **`--read-ci-usage --all-accounts`** prints every roster account by index, not only the CI-role
  ones. Only the CI-role accounts are read; the rest show their last figures. E-mail addresses
  still appear only with `--emails`.

## [2.11.1] - 2026-10-27

### Fixed

- **`--read-ci-usage` names the legacy role.** An account backing the bare
  `CLAUDE_CODE_OAUTH_TOKEN` printed an empty role (`REVIEWS,`); the table now names each role the
  way the page does, `legacy (review lanes)` for that one.

## [2.11.0] - 2026-10-27

### Changed

- **`--read-ci-usage` waits and prints the table.** It now waits, up to 3 minutes, for the pass it
  started, then prints one line per account backing a CI role: its roster index, role prefixes,
  read outcome, and each window's percent and reset time. No e-mail address is printed unless
  `--emails` is added. The instance signals the end itself: `POST /api/refresh/ci-roles?wait=true`
  answers when the pass ends (200 with the table) or when the wait runs out (202, nonzero exit);
  without `wait` the route still answers 202 at once. No file format changes.

## [2.10.0] - 2026-10-26

### Changed

- **The 5-hour window alerts earlier.** A CI-role account's 5-hour window now warns at 50% and is
  critical at 75%, since the steepest measured climb was about 22 points per 15-minute read
  (lane-funding 24 h usage analysis, 2026-10-26); 70 to 90 left less than one read to act. The
  7-day and model weekly windows stay at 70% and 90%. `alert-latch.json` from 2.9.x still loads.

## [2.9.1] - 2026-10-26

### Fixed

- **`--read-ci-usage` on the follower.** The WSL follower maps no refresh route, so the flag
  failed there with a bare 404. It now refuses before sending and says to run it with the leader's
  executable.
- **Assign to role says why a stored key is not offered.** For a role the lane catalog marks
  token-only, the Send list offers the token alone; the panel now says the key is left out because
  that role's lanes read a token only.

## [2.9.0] - 2026-10-26

### Added

- **Usage reads of CI-role accounts every 15 minutes.** By owner decision, the leader reads the
  usage of every account that backs a CI role every 15 minutes, in the existing refresh pass and
  under its budget and lockouts. `--read-ci-usage` (`POST /api/refresh/ci-roles`) asks the running
  instance for that read at once.
- **Usage alerts on every window, with desktop notifications.** Alerts now cover the 5-hour, 7-day
  and each model's weekly window at 70% and 90%, and each threshold raises one desktop notification
  per window (a toast on Windows, `notify-send` on Linux) naming the account, its CI roles and the
  best spare account. Fired thresholds are kept in `alert-latch.json`. The dashboard's `alerts[]`
  entries gain `window`.

## [2.8.0] - 2026-10-26

### Added

- **CI tokens are stored like Console keys.** By owner decision, an account's `claude setup-token`
  token is kept in the OS store (Credential Manager, or the Secret Service), once per account:
  Generate CI token keeps the token it makes, even when `gh` refuses every write, and Store CI
  token pastes one made by hand (`PUT`/`DELETE /api/accounts/{email}/ci-token-value`). The roster
  records only the day (`ciTokenStoredOn`). Earlier releases never stored a CI token.
- **Assign to role.** One action sends an account's stored token, stored key, or both to one
  role's secrets, with no sign-in, and records the move on the roster and in the lane history
  (`POST /api/accounts/{email}/assign`). It refuses before any write when a half is not stored or
  the role takes no key.
- **`extraTokenSecrets`** in `config.json`: token-only targets beyond the lane catalog's roles, in
  its organization. The default is `CLAUDE_CODE_OAUTH_TOKEN` and
  `FALLBACK_CLAUDE_CODE_OAUTH_TOKEN`. A role on the roster named by one of them now never takes a
  key, so a `FALLBACK` role recorded with a key half before this release is token only.

### Fixed

- **Generate CI token no longer waits ten minutes on a code it gets no answer to.** When
  `claude setup-token` shows no token, no error and does not exit within the 30-second reply
  wait after Submit code, the session ends at once as failed, with the last rows of its screen
  in the message (the code's echo and anything token-shaped replaced by `[redacted]`). Any
  failure word on the screen after the code (error, failed, invalid, expired, denied, retry) now
  ends it too, quoting what the CLI said; before, only "OAuth error" and "to retry" did (#334).
- **CI drives the real CLI through code entry.** The contract test types a made-up code into the
  real `claude setup-token` on Linux and Windows and expects the CLI's own refusal, which proves
  the code was received. The CLI pin moves from 2.1.290 to 2.1.310.

## [2.7.0] - 2026-10-23

### Changed

- **The limit-stop check reads usage, not GitHub.** Before Start sign-in or Save and send moves a
  role off other accounts, the page checks those accounts' 5-hour and 7-day figures from the
  last dashboard. At 90% or more it names the account, the figure and its reset, with Move anyway
  and Cancel. It makes no GitHub call and starts at once. The 2.6.0 check read a week of failed
  lane runs, about 50 calls and 3.5 minutes per click, from the hourly allowance CI shares (#320).
  Credit stops on Console keys are not checked: no local figure shows them.

### Removed

- **`POST /api/roles/limit-stops`** and its run and annotation reads through `gh api graphql`.

## [2.6.0] - 2026-10-23

### Added

- **Sign-in links name the account.** The sign-in URL that Start sign-in and Log in again open,
  and the link the panel shows, carry `login_hint` with the account's address, so a signed-out
  browser fills in the email box. The Console's own login page ignores the hint, so Open Console is
  unchanged.
- **A lane catalog decides which roles are keyed.** `laneCatalog` in `config.json` names a
  version-1 lane-funding file by repository, path and optional ref. The tool reads it with one
  `gh api` call on Load lane catalog or the first Generate CI token or Push API key that needs it.
  A role is keyed when the catalog says so or when a lane still lists its key secret. The Generate
  CI token panel then lists the catalog's roles and hides the free-text row. A configured catalog
  that cannot be read refuses Generate CI token and Push API key. `GET /api/lane-catalog` shows
  what is held and `POST /api/lane-catalog/refresh` reads it again.
- **Set API key picks the roles a key backs.** The Console key panel lists the keyed roles (the
  catalog's, when one is read) with who sets each key now. Tick them, paste the key once (or keep
  the stored one) and Save and send: the key goes to each role's `<PREFIX>_CLAUDE_API_KEY`
  organization secret and that key half moves off its previous account. A limit stop on that
  account in the last 7 days is shown first. Push API key opens the same panel. The push body
  takes an optional `roles` list, keyed roles only, and only roles the catalog lists when one is
  configured. The panel says to name the Console key `github-actions`.
- **A key goes live only with auto-reload and extra usage off.** Push API key, and Generate CI
  token for a keyed role, ask the owner whether the account's auto-reload and extra usage are off,
  before any secret is read or token made. No API this tool can call reads auto-reload, so the
  answer is required on every such write (`costSettings: {"autoReload": "off", "extraUsage":
  "off"}`). An answer that is missing or unknown refuses, either setting on refuses, and a usage
  read that says extra usage is on refuses whatever the answer. The roster records the day both
  were last confirmed off (`costSettingsConfirmedOn`) and clears it when either is said to be on.

### Changed

- **No secret is written to one repository, whatever its name.** Every secret the tool sets is a
  CI credential, so the refusal goes by scope: a repository secret named `LANE_TOKEN` or
  `ANTHROPIC_API_KEY` is refused like a role's.

- **A Claude role secret is never written to one repository.** `gh secret set` is refused, before
  gh starts, for `CLAUDE_CODE_OAUTH_TOKEN` or a name ending in `_CLAUDE_CODE_OAUTH_TOKEN` or
  `_CLAUDE_API_KEY` in a repository, and so is a Generate CI token request naming one (a role, or
  the 2.1.0 `secretName` body). No option skips it. Push API key skips a repository role an
  earlier roster recorded, and the panel's free-text row takes an organization only.
- **Token-only roles get no key.** `REVIEWS`, `REVIEWS_SECURITY` and `ISSUE_LANE` run on
  claude-code-action and read a token only, so Generate CI token no longer asks for a
  Console key for them or writes their `_CLAUDE_API_KEY`, and Push API key sends them nothing.

### Fixed

- **The limit-stop check reads runs again.** One GraphQL batch of 100 check suites went over
  GitHub's resource limits on claude-code-plugins, so the check read no runs and always answered
  partial (#318). It now reads 50 suites a batch and reads a batch GitHub cuts off again in halves
  for the rest of its page. The check stops at 60 calls instead of 30. On claude-code-plugins,
  which logs about 1,500 failed runs a week, one check read all 7 days in 52 calls and took about
  3.5 minutes, which Start sign-in waits for.

## [2.5.0] - 2026-10-22

### Added

- **Open claude.ai and Open Console in a card's ··· menu.** Each opens that page, claude.ai or the
  Console's API keys page, in the account's mapped browser profile, so you need not recall which
  profile is signed in as it. `POST /api/accounts/{email}/console-page` takes `"page": "claude-ai"`
  beside `keys` and `admin-keys`.

## [2.4.0] - 2026-10-22

Org usage from an Admin key's Cost Report is not in this release; it is deferred to a later one.

### Added

- **The limit-stop check says how far back it read.** Its answer carries `coverage` per lane
  repository and the `calls` it made, and a check that stopped early names, for each repository
  it did not finish, "checked in part, covered back to `<time>`" or "not reached".
- **The limit-stop check reads the lane-outcome JSON record.** It reads the record after
  `lane-outcome` and a space in an annotation, and the legacy `class=` and `credential=` tokens from older
  ci-workflows. `credit-stop` counts as a limit stop beside `rate-limit`.
- **Usage alerts for CI-role accounts.** When an account that backs a CI role reaches 70% of its
  7-day window, a line above the cards says so, and from 90% the line is red. Alerts never act.
  `GET /api/dashboard` carries them as `alerts`, with `alertsComputedAt` and `alertThresholds`,
  and each roster entry as `backsCiRole`.
- **Alert-threshold ticks on a CI-role account's 7-day meter.**
- **A Re-issue token button beside a CI-role account's meters.** It opens the Generate CI token
  panel with that account's roles ticked.
- **Open Console in the Set API key and Set Admin key panels.** It opens the Console page where
  that kind of key is created, in the account's mapped browser profile, so the key is made while
  signed in as that account.
- **Check roles inside the Generate CI token panel** when no role is known yet; the panel redraws
  its role list from what it finds.

### Changed

- **The limit-stop check covers the last 7 days within 30 calls.** It lists failed runs 100 to a
  page, narrowing the date range when GitHub's 1,000-result cap is reached, and reads every
  attempt's check runs and every job's annotations, not only failed jobs', in one GraphQL batch
  per page through `gh api graphql`. It used to read the newest 30 failed runs, about 2 days. It
  stops at 30 calls, at a rate limit, or when a batch leaves fewer than 1,000 GraphQL points; a
  GraphQL error or a cut-off read reads as partial, never clean. Runs from forks are not read,
  so a fork's pull request cannot mark an account as limit-stopped; the answer counts them in
  `skipped`.
- **The Generate CI token panel's Start button names the browser profile it opens**, or says you
  will get a link when no browser is mapped.
- **After a key is stored, its panel stays open and says where the key is kept** (Credential
  Manager or the Secret Service) and what sends it to GitHub: Push API key with the key secrets it
  sends to, or Generate CI token with a role that has a key half.
- **Edit's "CI secret name" and "CI secret in" are folded under "Repair a role record"**, with a
  sentence on when to use them.
- **Storing a Console or Admin key answers with more than the roster entry.** The answer to
  `PUT /api/accounts/{email}/api-key` and `/admin-key` is now `{"roster", "storedIn", "pushesTo"}`:
  the entry moves under `roster`, `storedIn` names the OS store, and `pushesTo` lists the key
  secrets Push API key would send a Console key to (empty for an Admin key).

### Fixed

- **A legacy credential token ending in punctuation is read.** `credential=NAME)` or
  `credential=NAME.` now yields `NAME`, and a credential that is no secret name is ignored.

## [2.3.2] - 2026-10-21

### Fixed

- **A switch no longer leaves the old Remote Control server running beside the new one.** When
  the task's `conhost.exe` and `pwsh.exe` had exited but its `claude.exe` server had not, the
  restart could not find the server by walking down from the task, found the task stopped, and
  ran it again: two servers, the old one still under the previous account. A `claude.exe` with
  exactly the task's `remote-control` arguments whose parent has exited (or whose parent id now
  belongs to a later process) is now the task's too, and is ended before the task runs; if it
  cannot be ended, the task is not run and the result says so. A server whose parent is still
  running, such as one in an open terminal, is not touched. Before ending a recorded process the
  restart checks its start time as well as its name: an id now held by a later process is left
  alone, and the task is not run. A task found stopped while such a server still runs counts as
  running for the switch, so the server is ended and the task run under the new account. The
  restart's outcome is now written to the leader's log.

## [2.3.1] - 2026-10-21

### Fixed

- **A Windows leader no longer hangs on shutdown.** Stopping the leader after `/api/shutdown` had
  already stopped the WSL side could wait forever: disposing the `wsl.exe` child and handling its
  exit took the same two locks in opposite order. The leader now releases its own lock before it
  kills or disposes the child, so an upgrade no longer stalls after "Application is shutting
  down...".

## [2.3.0] - 2026-10-21

### Added

- **Token expiry by role.** In the last 30 days of a token's year, and after it, a card says on
  which date which roles fall back to their API key only (any account holds the key half, the
  other side of a split included) and which roles, with no key half anywhere, stop.
- **CI roles.** The roster records the CI funding roles an account backs: a prefix plus its
  organization or repository, with token secret `<PREFIX>_CLAUDE_CODE_OAUTH_TOKEN` and key secret
  `<PREFIX>_CLAUDE_API_KEY`, and the date each half was set. The bare `CLAUDE_CODE_OAUTH_TOKEN` is
  the `legacy (review lanes)` role, with a token half only. One account backs each role, and an
  account can back several. Claiming a role half takes that half off its previous holder whatever
  either's dates; the other half stays with whoever set it. On an account that backs a token half,
  `ciTokenGeneratedOn` is always its newest token half's date, so it drops when that role is taken
  off and clears with the last token half (#259).
- `roster.json` entries carry `ciRoles` and `consoleApiKeySetOn`; `GET /api/dashboard` returns
  them as `accounts[].roster.ciRoles` and `accounts[].roster.consoleApiKeySetOn`, and still returns
  `ciTokenSecret` (the token secret set last) and `ciTokenGeneratedOn`. `consoleApiKeySetOn` is
  the day the account's Console API key was stored (see the next entry).
  `PATCH /api/accounts/{email}` takes `removeCiRoles`, the roles to take off that account only.
  It also accepts `ciRoles`, the whole list, but only to leave out roles or halves: a half the
  account does not hold with the same dates and instants is refused with 409 (#259).
- **Console API key in the OS store.** Set API key on a card keeps the account's Console API key in
  Windows Credential Manager (this computer only) or, on Linux, the Secret Service through
  libsecret. `PUT /api/accounts/{email}/api-key` takes the key in the body and
  `DELETE /api/accounts/{email}/api-key` removes it; both answer with the roster entry, whose
  `consoleApiKeySetOn` is the only trace on the page. No route returns the key, and the tool never
  logs it or writes it to a file of its own. With no usable store (no libsecret, no Secret Service provider, a
  locked collection, or libsecret's file backend) the PUT is refused with the cause. Removing an
  account also deletes its stored keys. When the roster records a key the store cannot delete,
  both deletes answer 409 with the cause and keep the roster entry and its key record; `?keepStoredKey=true` goes ahead and
  names the key left in the store and the command that removes it (#259).
- **Check API key, with an optional Admin key.** Set Admin key on a card keeps an Admin key in the
  OS store like the Console key (`PUT` and `DELETE /api/accounts/{email}/admin-key`; the roster
  records `adminKeySetOn`, returned as `accounts[].roster.adminKeySetOn`). Check API key
  (`POST /api/accounts/{email}/api-key/check`) lists the organization's keys through the Admin API,
  only on that click, finds the stored Console key by its partial hint, and says whether it is
  archived, inactive, expired or expires within 30 days, or that it cannot tell which key it is.
  A 401 or 403 says the Admin API is unavailable for this account. It is not a model API call, and
  neither key reaches a response, a log or a file (#259).
- **Check roles.** A header button lists the GitHub Actions secrets of every organization a role
  names, and of one you type, through `gh api`, only when clicked. It lists each role found from
  the secret names with its holder, says whether each half the roster records is `ok`, `changed
  outside the tool`, `unknown` or `missing`, and lists roles no account backs as `unclaimed`. The
  first rate-limit answer ends the check with no retry. The route is `POST /api/roles/check`
  (#259).
- **Assign roles.** Generate CI token now picks the roles an account is to back (every role an
  account backs, those Check roles found, or a new one, after a confirmation) and says first that
  Start sign-in opens Anthropic's sign-in in the account's browser profile. One `claude
  setup-token` run sets each role's token secret, and the account's stored Console key its key
  secret, one at a time and at least a second apart. Each existing organization secret's
  visibility is read first and passed back, since `gh secret set` otherwise makes it private; a
  new secret is visible to all repositories. A role with a key half is refused before sign-in
  until the OS store holds the account's Console key (read on the click, not only the roster's
  record). When only some halves are set, the roster records those, the account that set a half
  that failed keeps that half, and both cards show the role as `split`, naming the account behind
  each half; the message names every half not set. Every claim moves only the halves it sets:
  re-sending one half of a split role (Push API key, or a new token) or naming one token secret
  (the 2.1.0 body, or the Edit repair) leaves another account that role's other half. Edit only
  takes roles off: it names just the roles you untick, and sends the CI token date only when you
  change it, so a form opened before another account took a role cannot take it back. The Edit
  repair, a CI secret named by hand, is the one way Edit claims a role, and it is refused (409)
  when another account holds that token half set on a later day, or through the tool that day.
  `POST /api/accounts/{email}/ci-token` takes `roles`; the 2.1.0 single-secret body still works
  and writes the token half only (#259).
- **Push API key.** `POST /api/accounts/{email}/api-key/push`, on the card's ··· menu, re-sends
  the stored Console key to the key secret of every role the account backs, with no sign-in, and
  logs `push` in the lane history (#259).
- **Lane history.** Every change of which account backs a role half is appended to
  `lane-history.jsonl` under app data (time, role, token or key, account, previous account, route),
  names and dates only. `GET /api/lane-history?since=` returns it, and a History disclosure on the
  page reads the last 30 days when opened, each line naming the role's organization or
  repository (#259).
- **Kill switches.** Check roles also reads the organization variables `CLAUDE_LANES_DISABLED`,
  `CLAUDE_REVIEW_DISABLED` and `CLAUDE_SECURITY_REVIEW_DISABLED`, and `CLAUDE_LANES_REPO_DISABLED`
  of each repository in the new optional `config.json` key `laneRepositories` (absent means none),
  and shows each as running or stopped. Each organization switch has a Stop or Start button that
  asks first and changes only the variable's value (`POST /api/kill-switches` runs
  `gh api --method PATCH orgs/<org>/actions/variables/<name> -f value=<true|false>` with the
  visibility, and any selected repository ids, read just before, and nothing when that read
  fails); it never
  creates a variable, and the repository switch is read-only. Each toggle logs the switch, the
  organization, the value asked for and the outcome (#259).
- **Limit-stop warning.** Before Start sign-in moves roles off other accounts, the page asks
  `POST /api/roles/limit-stops` once with `{"from": [<emails>]}`, which reads the failed runs of
  the last 7 days in each `laneRepositories` repository (at most 30 runs in all, newest first),
  their failed jobs and those jobs' annotations. A `class=rate-limit` annotation naming a half an
  account backed when the run started is a "subscription limit" (token) or "credit stop" (key).
  The panel says "This account hit a limit in the last 7 days." with Move anyway and Cancel, and
  never blocks the move. With no `laneRepositories` it says the check did not run; the first rate-limit answer
  ends the check as partial, with no retry (#259).

### Changed

- A card shows one CI badge per role, such as `automations · token+key`, and Edit lists the roles
  with a tick box each. The side strip's tag reads `CI` (was `CI token`) and also shows for an
  account that backs only a key half. Generate CI token records the instant the token was set
  (#259).
- `roster.json` writes `ciTokenSecret` as the token secret set last, beside `ciRoles`, which wins
  when both are there. A file written by 2.1.0 or 2.2.0 reads its `ciTokenSecret` as one role: a
  name ending `_CLAUDE_CODE_OAUTH_TOKEN` gives the prefix before it, the bare name the legacy
  role, and any other name a token-only role under that name, set on `ciTokenGeneratedOn`.
  Downgrading to 2.2.0 drops `ciRoles` on its next roster write, and 2.2.0 keeps one account per
  `ciTokenSecret`; upgrading again reads back from it each account's role whose token was set
  last, with that token half only. 2.2.0 also drops `consoleApiKeySetOn` and `adminKeySetOn`
  while the keys stay in the OS store, so an account removed under 2.2.0 leaves its keys there:
  remove them by hand with `cmdkey /delete:claude-code-account-rotation:<kind>:<email>` on
  Windows, or on Linux unlock the keyring and run `secret-tool clear kind <kind> email <email>`,
  where `<kind>` is `console-api-key` or `admin-key`. After upgrading again a card shows no key
  until it is pasted again. Role changes made under 2.2.0 never reach `lane-history.jsonl`
  (#259).
- `POST /api/accounts/{email}/ci-token` with one organization `secretName` and no `visibility` now
  reads the secret's visibility from GitHub and passes it back, where 2.1.0 made it private. A
  secret that does not exist yet is still created private, unless its name ends in
  `CLAUDE_CODE_OAUTH_TOKEN`, a role's, which is created visible to all repositories (#259).
- The manual commands a failed CI token names now tell you to pass the secret's current visibility
  to `gh secret set --org` (`--visibility all`, `--visibility private`, or `--repos a,b`), since gh
  otherwise makes it private. Every gh write, secret sets and kill-switch toggles alike, now runs
  one at a time through one gate, at least a second after the last one ended, and a rate-limit
  answer to `gh secret set` is named as one (#259).

## [2.2.0] - 2026-10-20

### Added

- **Remote Control follows a switch.** A Switch clicked for the Windows side restarts the
  `claude-remote-control` scheduled task once the CLI reports the new account, because Claude Code
  stops a Remote Control session when the signed-in account changes. Ending a scheduled task ends
  only its root process, so the restart also ends the `pwsh.exe` and `claude.exe` recorded under
  that task's process tree, and nothing else, before running it again. While the task is running,
  the dashboard asks before switching. A failed restart is a warning with the manual steps, never
  a failed switch. WSL switches and
  Linux restart nothing. The new `config.json` key `remoteControlTask` names the task; `null` or
  `""` turns this off, and a file without the key uses the default (#234).
- `GET /api/remote-control` returns the task's name and whether it is running, and the switch
  result carries `remoteControlRestarted` and `remoteControlWarning` (#234).

## [2.1.0] - 2026-10-20

### Added

- **Generate CI token.** A card's ··· menu has "Generate CI token". It runs `claude setup-token`
  for that account. You sign in on Anthropic's page in the account's mapped browser profile and
  paste the code, as with Login. The tool then pipes the token to `gh secret set` for the
  repository or organization secret you chose. The token is never shown, logged, stored, or put
  on a command line. The card then names the secret it backs and warns in the last 30 days of the
  token's one year. `setup-token` needs a terminal, so the tool runs it under a pseudo-terminal:
  ConPTY on Windows, a POSIX pseudo-terminal on Linux (macOS is not supported). It needs `gh`
  on PATH and signed in, and
  checks that before a token is made (#221).
- `POST /api/accounts/{email}/ci-token`, `POST /api/ci-token-sessions/{id}/code` and
  `GET /api/ci-token-sessions/{id}`, the routes behind that action (#221).
- `roster.json` entries can carry `ciTokenSecret` (`name` plus `repository` or `organization`),
  and `GET /api/dashboard` returns it as `accounts[].roster.ciTokenSecret`. Edit and
  `PATCH /api/accounts/{email}` can set it by hand, which is the repair when the secret was set
  but the roster write failed. A roster an earlier release wrote reads as before (#221).

### Changed

- **A release can be installed on either side first, and both sides end up running it with no
  click.** When the leader starts, it starts each side with `peers[].launch`. A side already on
  the leader's version is left alone. A side on another version is stopped through its own
  `/api/shutdown` and started again. The leader hands the follower its version through
  `WSLENV`. A follower whose binary is replaced by a build of that version stops when no import
  is in flight, with exit code 75, and the leader starts the new build. A refused stop leaves
  the side running and shows it as incompatible. Only one of these passes runs at a time per
  side. No account moves. "Upgrading a release" in the README covers both orders (#173).
- Start WSL side, and `POST /api/sides/{side}/start`, now also stop and start a side on another
  version. Before, they did nothing for a side that was running. The 200 answer carries a
  `detail` (#173).
- Upgrading onto this release with Windows first needs one Start WSL side click after both
  installs, because older followers do not stop for a new build. Installing WSL first needs none.
- One account backs each CI secret, not one account in all. Marking an account clears the marker
  only from the account that backed the same secret. Markers set by hand in Edit, which name no
  secret, still replace each other as before (#221).
- Docs: the README has a terms of service and compliance section under Posture, with sources, an
  operator checklist, and how the tool compares.
- Docs: the README says Claude Desktop is out of scope, and why: Desktop keeps its own login,
  swapping its files would park a full claude.ai web session, and a data folder per account rests
  on an undocumented launch option (#219).

## [2.0.7] - 2026-10-02

### Changed

- **An account at its Fable weekly limit is no longer recommended.** Its card says "Fable weekly
  limit reached, resets in ..." instead of "Usable now". The "Next up" badge, each side's switch
  button, and the "switch now" prompt (also shown after the rate-limit stop hook) skip it, and it
  is listed after every account with Fable headroom, ahead of the 5-hour-limited ones. You can
  still switch to it by hand for work on another model. The tool cannot know which model a
  session runs, so the rule applies to every session. The same holds for any other model's weekly
  window the usage endpoint reports (#191).
- A side whose account reaches its Fable weekly limit now gets the "switch now" prompt, as it
  already did at the 5-hour and 7-day limits (#191).
- A card's Fable figure now counts toward the age of its figures. A card whose Fable figure is
  older than 30 minutes is unverified and not recommended, even when a session has just updated
  its 5-hour and 7-day figures (#191).
- `GET /api/dashboard`: `accounts[].standing` has a new value, `model-limited`, and a card in it
  carries `accounts[].limitedModel`, the window's label (#191).

### Fixed

- The README no longer says the leader reads no usage for an account the other side holds; since
  2.0.5, Refresh usage asks that side to read it (#191).

## [2.0.6] - 2026-10-02

### Fixed

- **The page recommends only accounts whose usage figures are current.** The
  "Next up" badge, each side's switch button, and the "switch now" prompt (also
  shown after the rate-limit stop hook) used to name the first usable account
  however old its figures were, so the page could send you to an account that
  was already rate-limited. They now name only an account whose 5-hour and
  7-day figures were read in the last 30 minutes, ranked ahead of any that were
  not. When none is current, the page names no target: it says which account is
  unverified and how old its figures are, and offers Refresh usage (#188).
- A card whose windows have reset since an old read no longer says "Usable now".
  The reset means the old figure no longer applies. It does not mean the account
  is unused now, so the card shows the read's age and is not recommended (#188).
- A card with a 5-hour or 7-day figure that no source carried no longer says
  "Usable now" and is not recommended. It reads "Not verified" and names the
  missing window, because that window may be the spent one (#188).

## [2.0.5] - 2026-10-02

### Fixed

- **Refresh now reads accounts held by the WSL side.** "Refresh all accounts"
  and a card's own Refresh used to skip them. The leader now asks the WSL side
  to read the usage itself with its live access token. The WSL side never
  renews a token, and it reads only when the leader asks. If an account still
  cannot be read, its card says why: the side is offline, its session has to
  refresh first, it no longer holds the account, or a hand-off is in flight
  (#185).
- **Every usage figure shows its age.** A figure older than 30 minutes is marked
  "may be out of date", and the card no longer says "Usable now" on figures
  that old (#185).
- **A switch keeps the usage already known for an account.** After a switch, a
  card keeps its last figures, from Refresh or from a session on either side,
  until fresher ones arrive. Before, a card for an account the WSL side held
  showed only "unknown". A WSL session still on the outgoing account no longer
  puts that account's figures on the incoming account's card. An account in use
  with no figures yet is listed right after the usable ones, not at the bottom
  (#184).
- **A Windows CLI logout no longer stops the whole refresh pass.** The live
  account is reported as logged out and every other account is still read
  (#186).

- The WSL side now repairs its own state file when a Claude Code session that
  started under an earlier account writes that account's identity back. Before,
  only Windows did this, so the WSL side kept the wrong name and every WSL
  switch was refused as "live identity unverified" until the file was edited by
  hand. The repair restores the identity recorded with the live pair at import
  and runs at start and on every change to the file. Before it names the
  account that is leaving, an import now first corrects the name (#182).
- A stale name no longer blocks a switch when the credentials show which
  account is really live:
  - **WSL:** when the WSL side's live pair matches the pair this store handed it
    for an account, the leader treats that account as live there, whatever name
    the WSL side reports. The leader also no longer writes an identity block
    naming a different account into the slot it parks a pair in.
  - **Windows:** a Windows switch repairs a stale name itself before it plans.
  - **When neither applies:** the switch is refused with its own reason,
    `LiveNameStale` or `SideLiveAccountAmbiguous`, instead of "see the banner"
    when no banner explains it (#183).

## [2.0.4] - 2026-10-02

### Fixed

- A switch away from an account that was logged in from the CLI itself, while
  that account's earlier pair was still parked, answered 500 and left the switch
  journal open, so every later switch was refused as "live identity unverified"
  and Stop was refused until the leader was killed. The switch now moves the
  older pair to the superseded quarantine, where it is kept and never used, and
  goes ahead. A file in that folder that it cannot set aside is refused before
  anything is journaled or moved, as `OutgoingSlotHoldsPair` (#180).

## [2.0.3] - 2026-09-29

### Changed

- A release is published when a dated CHANGELOG heading reaches `main`: the
  release workflow tags the merge commit and publishes in the same run, and does
  nothing when that version already has a published release. Pushing a `v*` tag
  by hand still publishes (#173).

### Fixed

- A dashboard poll that found the credential gate held, for a moment by the
  state-file watcher's repair, while it finished a hand-off answered 500. It now
  leaves the "in transit" line up and the next poll finishes the hand-off (#175).
- Both Now strips are headed by the display name over the address, whether or
  not another account shares the name, so their meters line up. A window with no
  reset to show keeps its line, so the strips' switch buttons line up too (#175).
- An address wraps only after its `@` or a dot, never mid-word; a row's browser
  line stays on one line, cut short with the whole of it on hover (#175).
- The orange switch button's subtitle is drawn at full strength: 5.9:1 against
  the orange, up from 4.45:1, which was under WCAG AA (#175).

## [2.0.2] - 2026-09-29

### Fixed

- The Refresh button reads the live account again. The page's own refresh, sent
  milliseconds after the button's request, briefly took the credential gate, and
  the pass then skipped the live account as "live identity unverified" without a
  log line. The pass now waits for the gate as long as its other gated steps do;
  if a credential change still holds it, the card says "a credential change was
  running; refresh again" and the skip is logged.
- A row's Rename button names the account the way its switch and menu buttons do,
  so rows that share a display name read distinctly to a screen reader.

## [2.0.1] - 2026-09-29

### Fixed

- The "near the limit" sentence names the fuller of the 5-hour and 7-day windows,
  not the first one at orange or red; a tie names the 7-day.
- A display name that another account shares, such as one local part at two mail
  providers, gives way to the full address wherever no address is shown beside it:
  the Now strip heading, its switch button, the "switch now" prompt, and the rows'
  switch and menu labels.
- A row's chips always sit on their own line under the name; a short name no
  longer pulls them up beside it.
- The page carries its own icon, open like the stylesheet, so the browser's
  `/favicon.ico` request no longer answers 401 before the cookie is set and 404
  after it.

## [2.0.0] - 2026-09-28

### Added

- The Edit panel marks one enrolled account as the holder of the CI org secret
  `CLAUDE_CODE_OAUTH_TOKEN`, with the date its token was generated (#145).
  Marking an account clears the marker from whichever other account carried
  it, so at most one card shows the "CI token" badge beside its 5h/7d
  headroom. The date is the operator's own record; nothing here reads GitHub
  or the token value.
- A Stop button in the dashboard header stops the tool gracefully, with the 45 s drain (#138).
  After a confirmation it calls the new leader route `POST /api/stop`, which takes the leader's
  mutation gate, sends the WSL follower its own `POST /api/shutdown`, then stops the leader. A
  409 from either side stops nothing and the page says why. A follower that does not answer
  does not block the stop. On success the page says how to start the tool again.
  `POST /api/shutdown` is unchanged and still stops only the process it is sent to.
- The README says how to rotate `CLAUDE_CODE_OAUTH_TOKEN` and mark the new
  holder on the dashboard (#149).
- A Claude Code `StopFailure` hook with matcher `rate_limit`
  (`hooks/rate-limit-stop.sh`) calls the new `POST /api/hooks/rate-limit`, which
  reads the live account's usage once, at most once a minute per account (#148).
- The dashboard shows a "switch now" prompt when a side's account is at 100% of
  its 5-hour or 7-day window, naming the first usable account in its order.
  Nothing switches until the operator clicks it (#148).
- The README documents a supported read-only subset of `GET /api/dashboard` for
  scripts; changes to it are breaking changes from now on (#148).

### Changed

- Opening the dashboard reads every account's usage once, the same pass Refresh all
  starts (#161). The ten-second poll still reads only local files, and nothing reads
  the usage or token endpoint on a timer. A Refresh inside an account's one-minute
  gap sends nothing and leaves the last reading and its "as of" time on the card.
  The gap is taken before a parked account's token request too, so a login whose
  refresh keeps failing costs the token host one request a minute at most.
- A running refresh no longer disables Switch or Refresh. A switch ends the pass in
  flight and then goes through; accounts already read keep their numbers.
- **Breaking for scripts:** an account is `exhausted` only when its 7-day window is at
  100% (Q34). The old rule that also called a 5-hour window at 90% exhausted is gone. A
  5-hour window at 100% with 7-day quota left is the new standing `limited`, keyed by the
  5-hour reset and ordered after `usable` and before `exhausted`.
- The dashboard is redesigned (#50): a Now strip per side with its live account, its
  headroom (both windows run to 100%) and a one-click switch to the next account, over a
  ledger of every account with one-click switch buttons per side and a menu for Edit,
  Refresh, Pause and Remove. The side picker is replaced by those buttons, and the #148
  "switch now" prompt sits in its side's strip. Usage is colored in the statusline's
  tiers (50/75/90%) in the Anthropic palette, with Poppins and Lora served from the app
  under the OFL; `GET /fonts/*` answers without the instance token, like the stylesheet.

### Removed

- A full refresh no longer spends a token request renewing a paused account whose
  login is within seven days of expiring (#161). A refresh does not extend the fixed
  28-day login, so the request bought nothing; a paused account now sends nothing at
  all. Switching to a parked account whose access token has expired still works: the
  session it is handed to refreshes it.

### Fixed

- A WSL side whose CLI logged out, leaving a live credential file with an empty
  `refreshToken` or no `claudeAiOauth` block, is reported as a dead login
  (`liveLoginDead`) instead of refusing every switch with `LiveIdentityUnverified`
  (#130). A switch or a release from that side finishes in one click: the dead
  file is replaced or removed, the holder record naming that side goes, and the
  account's card needs a login. Before that, the card says the CLI on that side
  logged out and its "Log in again" releases the side and starts the login. A
  file whose Claude login still holds a refresh token is never removed.
- A 5-hour window at 100% whose reset has passed no longer raises a switch prompt, and the
  ranked-queue note says only `Usable` accounts are offered next; `Limited` never is.

## [1.2.0] - 2026-09-23

### Changed

- On Windows, `--open` with no instance running starts the leader as a separate process with
  no window, waits up to 30 seconds for it to accept its own token, opens the signed-in
  dashboard, and exits (#135). The leader outlives the terminal that started it, unless that
  terminal runs in a job object that kills its processes on close. The launcher's standard
  handles are not inherited, so a caller capturing `--open`'s output is not held open by the
  leader. If another launch's leader wins the start, that leader is opened. If the port is
  taken, or the leader exits or does not answer in time, `--open` exits non-zero and says so.
  Every argument except `--open` is passed to the leader. The README describes stopping it
  through `POST /api/shutdown`. Without `--open`, and on Linux and
  macOS, the process still runs in the foreground of its console.

## [1.1.0] - 2026-09-23

### Added

- `--open` opens the dashboard in the default browser already signed in (#129). With an
  instance already running it opens that one and exits; otherwise the process starts as usual
  and opens its own page once listening. The token travels in a `#t=` fragment, which the
  browser never sends and the page removes from the address bar once read.

### Changed

- A follower restart keeps the previous log by renaming `follower.log` to `follower.log.1`
  (and shifting `.1` and `.2`), drops older files so at most three previous files remain and
  their total stays within 1 MiB except that the log just rotated is kept for that one start,
  and the R2 grep covers that set (#123). A start whose `follower.lock` names a process
  that is still running does not rotate and does not start a second follower. A lock whose
  process is gone is taken, so a crashed follower does not stick.

### Fixed

- A live credential file that had a parsed pair and then lacks an access token or a refresh
  token is recorded once, at Error, as the CLI logging out (#21). The line names the account
  when the state file or the last known owner still has an address. A later read that still
  lacks those tokens does not log again and does not move the time. The live card says the CLI
  logged out at that UTC time, and Switch is not offered while that stands, including a
  switch onto another side and a switch attempted after the live file is removed. When the
  state file names no account, that same sentence is a warning. A missing file and a
  half-written file do not record a logout. A later pair clears the record, so a following
  disappearance is recorded once more.
- A fresh distro that received a hand-off opened Claude Code's first-run login wizard
  even though its credentials and `oauthAccount` block were already valid (#119). The
  follower now sets `hasCompletedOnboarding` to true when it applies an incoming account
  and that flag is absent or not already true. The write shares the state-file splice
  with the account block, so other keys stay as they are and a concurrent rewrite is
  retried the same way. A root object that already ends with a trailing comma keeps
  that comma instead of gaining a second one. A flag that is already true is left untouched,
  `lastOnboardingVersion` is not written, and a release does not add the flag. A switch
  on the leader still patches only the account block.

## [1.0.1] - 2026-09-22

### Changed

- An empty dashboard names the next step in `setup`, one sentence beside the reconciliation
  banner (#34). It is shown while the roster has no account that is not paused and is either
  live or already logged in. It says to click Adopt when the live account is not on the roster,
  to click Login when a roster card needs a login, and otherwise to use Add an account, then
  Login. A live Team or Enterprise account is not offered Adopt, because that admission is
  already refused. One such account clears the sentence. The sentence sits outside the cards,
  so the ten-second poll can replace it without wiping an open Edit, Login, or rename field,
  and it disables nothing: Switch stays on the existing rule.
- The README posture section states that the tool never calls the model API, that it reads the
  undocumented usage endpoint with its own User-Agent (the research rates that read GRAY, with no
  Anthropic statement either way, not ALLOWED), that a parked-pair refresh presents Claude Code's
  public OAuth `client_id`, and that the loop lanes (`work-loop`, `babysit-loop`, `attend-queue`)
  stay outside V1 while reader-side invalidation of a latched window is still an open problem
  (#31). The status line records that a tagged release exists.
- A rostered card is renamed by clicking its heading, which edits the display name in place, and
  the Edit panel carries notes so a warning has a home other than the name (#48). Leaving that
  field by pressing Switch, Refresh, Pause, Remove, or Edit runs that control; the rename is
  saved after the click, and opening Edit does not rebuild the card. The heading stays
  the display name with the address on the line beneath. An account with no alias shows the local
  part of the address as that heading and still shows the full address beneath it.
- The README now says how to move from one release to the next and how to uninstall (#36, #37).
  An upgrade disables the logon task from melodic-software/provisioning#552 when that task is
  installed, stops the leader and the follower, replaces both release binaries after their
  SHA256SUMS check, and leaves `config.json`, `roster.json`, and `state/live-owner.json`
  untouched. Uninstall starts each side first so an open journal can be reconciled and a
  recovery file can be restored, even when no card warned about it, then removes each side's
  app data and the installed executables, and leaves the profiles root, the live directory,
  and Claude Code's state file.

### Added

- A login, a server-side logout, and a credential-folder deletion each leave an audit entry naming
  the account and the outcome (#42). A login that expires and is then admitted records both, and a
  profile whose email is not text does not keep its folder from being deleted. The console log
  stamps every line with a UTC timestamp, so the entry says when.
- The leader starts the follower through a wrapper which truncates `follower.log` under the
  follower's app data directory, running the executable `peers[].launch.executablePath` names
  and using the same app-data default the application uses when that key is absent (#92).
- `POST /api/shutdown` stops the leader or the follower with exit code 0, and refuses while a
  switch or import journal is open (#91).
- The tag release uploads two more assets, five in all (#31): the
  `claude-code-account-rotation-follower-log` wrapper the leader execs beside the Linux binary, and
  `config.template.json`, alongside the two executables and `SHA256SUMS` v1.0.0 already published.
  The README install section says how to download that
  release, mark the Linux binary
  executable (`chmod +x`, because a release download does not keep that bit), place it on
  `PATH` or make a shortcut, run it once so a missing config is written from the embedded
  template, and add accounts: Adopt when the live card is not on the roster, otherwise Add
  and then Login. The process prints `Dashboard:` and the bound URL and opens no
  browser. The default port is 48211, and `--port 0` asks the operating system for a free port.
- A machine with nothing configured writes `config.json` on first run from the embedded
  `config.template.json`, filling every path from the user profile at runtime, and prints
  that path (#30). The template itself carries no drive letter and no user path.
  `--help` lists every flag, including `-h` and `/?`. The process prints the dashboard
  URL and opens nothing. `--port 0` asks the operating system for a free port, and the
  printed URL is the address that was bound. Mutations accept that bound port as their
  own origin; the port written in the file stays the configured one.

### Fixed

- The loopback API requires the per-process token on the second line of `instance.url` (#7).
  A request without it is refused with 401, including shutdown. `GET /healthz`, `GET /app.js`,
  and `GET /app.css` stay open. The dashboard page still loads so the token can be pasted
  there; the token is not part of the address and the process does not print it.
- Containment and volume checks follow junctions and symbolic links before comparing
  paths. A profiles root, a profile folder, or the app data directory that is itself a
  link is refused, and a link whose target is missing is refused, so a credential pair
  cannot be moved through a link onto a sync folder or another volume (#8).
- The refresh lock refreshes its directory mtime every five seconds while it is held. A switch
  holds that lock across the journal, the profile and owner writes, and the state-file patch
  retries, which can run past the 60-second steal window. Refreshing the mtime keeps the hold
  exclusive. Aborting on a deadline would leave the journal open (#9).
- Replacing an existing file is one `File.Move` with overwrite, on Windows as well. `File.Replace`
  with no backup deletes the destination before the new file is renamed, so a sharing failure can
  leave the state file missing once the retry budget runs out. A destination another process holds
  is retried for those same two seconds, including the access-denied result that move returns (#9).
- Startup reconciliation logs a busy mutation gate and lets the host start. The recovery sweep
  takes that same gate, and a busy one leaves a stranded pair where it is instead of writing it
  beside the mutation that holds the gate. A torn parked credential
  file is skipped and left in place during that scan, so it no longer fails host startup. A torn
  live credential file no longer fails `GET /api/dashboard`: the live card comes back without a
  login expiry. An unreadable parked file warns once per folder, not on every ten-second poll (#9).
- The dashboard sends `Content-Security-Policy` (`default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'`)
  and `X-Content-Type-Options: nosniff`. The ten-second poll still reads local files only (#9).
- A login whose reader failed unexpectedly stayed pending for the whole ten minutes, and the
  failure never reached the log (#41). The session now reports that failure at once, and the
  exception is written to the log without being copied onto the page. Shutdown waits a short,
  bounded time for the reader to leave the child process before disposing it. A finished session
  stays readable for ten minutes, the same window the login itself is given, so a reload can still
  see how it ended, and is then dropped. That drop is armed when the login leaves pending, so it
  happens even when nothing asks about the session again.
- The dashboard publishes its reconciliation report, hand-off line, and pre-switch windows as one
  snapshot, swapped in as a single reference. A poll can no longer show a report from one
  publication beside windows or a hand-off line from another (#18). Clearing the pre-switch
  marker matches the instance that poll observed, so a later switch that published the same two
  reset times keeps its marker.
- On Linux, a credential rename compares device ids and then moves with `renameat2`
  (`RENAME_NOREPLACE`). A profiles root on a different mount is refused, including a bind mount or
  two btrfs subvolumes that share a device id: `rename(2)` returns `EXDEV` for those, and that is a
  refusal. The path-root check let a cross-mount move through, because that root is `/` for every
  absolute path. `File.Move` is not used for the Linux move: across volumes it copies the file and
  then deletes it, per its documentation, and that window is a second holder of the refresh token (#17).
- A release whose live pair rotated before export parks the pair the follower actually holds.
  The follower exports that pair and names its fingerprint, and the leader parks the verified
  fingerprint into the slot. A re-issued release still matches that completed record by the
  fingerprint the request named, so a leader whose journal was lost is answered from the record
  rather than told there is nothing to hand back. A rotation after export, while the release is
  stopped at Exported, still unwinds and does not park the pre-rotation export (#83).
- A side row names the account that side holds, alias first the way a card does (#86): `holding`
  plus the alias and the address when the roster has an alias, the address alone when it does not,
  and `holding nothing` only when that side answered and holds none. An offline side whose
  dashboard could not be read does not claim to hold nothing.
- After a side hands its account back, its picker returns to `choose an account` instead of the
  first account in the list, including the account just released. Switch is disabled in that same
  turn, and the request's re-enable does not turn it back on while the picker is empty (#85).
- A failing `claude` command no longer hands the page the CLI's own text (#11).
  The string a switch toast can show stays a short classified sentence: the command
  timed out, it exited with a code, or `auth status` printed no JSON object. The
  parser's message is left out, because for an invalid literal it quotes the
  document. What the child printed is logged and cut off at 400 characters with an
  explicit truncation marker. After a timeout kill, both pipes are awaited for up
  to two seconds on a fresh cancellation source, so a partial print is logged and
  the reads are not abandoned. A status JSON with `loggedIn` false stays a normal
  logged-out status.
- The usage and token clients no longer follow redirects (#16). A 307 or 308 would resend the
  request, including the refresh-token POST body, to the host the endpoint named. Both clients now
  install a primary handler that refuses redirects, and any 3xx stays the transport failure the
  status mapping already returns. The handler keeps the two-minute pooled connection lifetime the
  factory's default primary handler sets, so DNS changes are still respected (Microsoft Learn,
  IHttpClientFactory, HTTP handler lifetime).
- When `config.json` sets `liveConfigDirectory` and leaves `stateFilePath` unset, the state file is
  `<dir>/.claude.json`, the same place the defaults put it when `CLAUDE_CONFIG_DIR` is set. It used
  to stay at the home default, so the watcher and the stale-identity repair patched `~/.claude.json`
  instead of the file beside the overridden live directory (#19). An explicit `stateFilePath` is
  still kept.

## [1.0.0] - 2026-09-21

### Changed

- A card for an account whose hand-off is in flight says which way its own pair is going:
  `in transit from wsl` for one coming back to the store, `in transit to wsl` for one going out,
  read off the suffix of its file in the mailbox rather than off the holder record, which names the
  same side either way. During a switch's export window one pair is moving each way and each card
  now says its own direction.
- The three states the shared store could only be talked out of by hand are controls (#72). A slot
  the other side holds can be logged in again here with `POST /api/accounts/{email}/login?supersede=true`
  while that side is unreachable, which is the one place an account is allowed a second token
  family: the slot records the family left behind in `superseded.json`, and every dashboard poll
  says so until it is dealt with. A hand-off that would give that family back is refused
  `ForeignFamily`, and `?quarantineForeignFamily=true` runs it anyway and moves the returning pair
  into `<appdata>/quarantine/superseded/`, where it is never used and never deleted. A hand-off
  nobody can finish now carries a banner whenever its journal is still open, says how long once it
  passes twenty-four hours, and can be given up with `POST /api/sides/transit/cancel`, which takes
  a claim back only after that side answers a definite "not imported". Nothing clears an in-transit
  state on a timer. All of it is behind `store.shared`.
- Each dashboard card leads with the roster alias as its heading, the address on its own line
  beneath (#46). One state chip, `live`, `paused`, `needs login`, `login expired`, `error`, or
  `ready`, first match wins, now says whether the operator can switch to the card at all, in place
  of the conditional badges that used to say so piecemeal; `not on roster` still stays beside it as
  a second badge. The standing line is left off a paused card and off a non-live card whose login
  has expired, since the chip has already said so, and `Switch` is disabled once a login has
  expired. `Log in again` stays in the action row only while the card needs it, no credentials, an
  expired login, or a login inside the seven-day warning window, and otherwise moves into the Edit
  panel. `Remove` moves into its own group after the action row, and every row of cards is as tall
  as the tallest card, so the action rows line up.
- Each dashboard account says where it stands and when it frees up (#47). Every card in
  `GET /api/dashboard` gains `standing` (`usable`, `exhausted`, `unread`, or `paused`) and
  `nextResetAt`, the instant it was ordered by, null when there is no wait that can be dated. The
  page's ten-second re-render now holds off only when the pointer or the keyboard focus is inside
  the card list and the arriving order would move a card: the order follows figures a pass can
  change, and a poll that reordered the cards under an aimed cursor would send a Switch, which asks
  for no confirmation, to the wrong account. An unchanged order moves nothing, so the cards are
  redrawn in place and keep landing during a refresh pass. The header, the banner, and the warnings
  above the cards update on every poll, and an action's own re-render always runs.
- The dashboard payload carries usage where it carried quota (#52). Each card's `quota` and
  `quotaNote` are replaced by `usage` (the source the newest figures came from, when they were
  taken, one row per bucket, and the usage-credits block) and `usageNote`, and each card gains a
  `refresh` object holding how its last turn in a pass went; the dashboard itself gains a `refresh`
  object with whether a pass is running, the lockout that is still standing, and one line on what
  the last pass came to. A card is merged per bucket across every source that has numbers for that
  account rather than letting the newest whole reading win, so a live session's statusline write can
  no longer blank a scoped row an on-demand read found. Nothing else in the repository read the old
  fields.
- Discovered browser profiles are listed in the order an operator reads them: `Default` first, then
  `Profile N` by the number, then any other directory name, within each browser. The browser's own
  `Local State` lists them in whatever order it wrote them, which is a deletion history (the directory
  counter never goes down), so the picker used to show `Profile 10` before `Profile 2` and every gap
  as if it meant something. Nothing about the persisted mapping changes: the roster still stores the
  directory name and the launcher still passes it verbatim.
- The roster card names the mapped browser profile the way the browser does (`edge / Personal
  (Profile 4)`) when the discovered catalog can resolve the pair, and shows the bare directory as
  before when it cannot.
- The read-only `GET /api/login-sessions/{id}` route records in code why it sits outside the
  same-origin mutation filter, beside the other reads (#43). No behavior change.
- `GET /healthz` is served by the framework's own health-check middleware rather than a hand-rolled
  route, with no checks registered: it is a liveness probe and nothing more. The body is now the
  status word `Healthy` as `text/plain` instead of a small JSON object, and the response carries the
  `Cache-Control: no-store, no-cache` headers the middleware writes, so an intermediary never answers
  the probe from a cache. Nothing in the repository parsed the old body.
- Renamed the project to `claude-code-account-rotation` (#5): the repository, the executable, the
  User-Agent product token, the per-user app data directory, the mutation header
  (`X-Claude-Code-Account-Rotation`), the solution and project names, and the
  `ClaudeCodeAccountRotation.*` namespaces. An existing app data directory named `account-rotation`
  is moved by hand once; see the README's upgrading note.

### Added

- A tag matching `v*` builds and uploads three assets (#31): the two executables
  `claude-code-account-rotation-win-x64.exe` and `claude-code-account-rotation-linux-x64`, and
  `SHA256SUMS`.
- The other side can hand an account back to the store without taking another one
  (`POST /api/sides/{side}/release`), and the side panel carries `Hand back` beside `Switch` for it.
  Until now a pair only came back as the outgoing half of a switch to a different account, so a
  fleet where WSL holds exactly one account had no way out: that side could not be emptied, and
  Windows pulling the pair back is refused `HeldByOtherSide` by design. The release is the same
  hand-off in the other direction and reuses all of it — the same journal, the same crash table, the
  same export gate with its native read-back on the store's own volume, the same twenty-second
  commit budget, the same refresh-lock heartbeat, the same park by rename — with the incoming half
  of the request empty. Three things differ because there is no incoming pair, and only these
  three: nothing is claimed, so a refused or cancelled release clears the journal and keeps the
  slot's holder record, which is the store's only statement of where the pair is; the step that
  ends it removes that side's live pair rather than replacing it, after the gate has verified the
  export natively; and its state file is cleared, so that side reports holding nothing. A release
  of a side that holds nothing is refused `NothingToRelease`, a superseded family comes back to
  `quarantine/superseded/` on the same second click a switch uses, and nothing in the path clears an
  in-transit state or deletes a parked, quarantined or superseded file. All of it is behind
  `store.shared`.
- Each card in `GET /api/dashboard` gains `loginExpiresAt` and `loggedInAt` (#49). The first is
  when the account's credential pair, live or parked, says its refresh token runs out; the second
  is the `profileFetchedAt` the CLI already stamped on the account block, read from the state file
  for the live account or from a parked account's own `profile.json`. Either is null when the
  account has no login yet, its source carries no such instant, or that source cannot be read. The
  usage block gains a `login-expiry` line at its foot, `logged in N d ago · login expires in N d`,
  in the warn color inside seven days of expiry and reading `login expired` once past. A parked
  credential file that is torn or unreadable blanks that one card's expiry and logs a warning
  instead of failing the whole payload.
- The dashboard lists the accounts in the order they free up, and every card says what its place in
  that order means (#47). The accounts that can be worked now come first, ordered by the weekly
  reset that ends them; then the spent ones, ordered by the reset that actually frees them; then the
  ones nothing has been read from; then the ones the operator paused. Under each card's figures one
  line names which of those it is: `usable now`, `usable in 2 h 14 min`, `no usage read yet`, or
  `paused`. The operator pays for each subscription by the week whether or not it is spent, so the
  account to work next is the one whose window turns over soonest: anything left in that window when
  it resets is lost, and anything left in the others is not.
- Every card says what its account has left (#52). The five-hour window, the seven-day window, and
  every scoped window the endpoint reports each get a row with its percentage, its reset time, and a
  line naming the source the figures came from and the time they were captured. A bucket no source
  has ever carried says `unknown` rather than showing a zero it does not know, and a bucket whose
  window has reset since it was captured says so instead of showing a figure that now measures
  nothing: a card that silently shows a stale number is worse than one that admits it is stale.
  `Refresh all` in the header reads every account that has credentials (a paused one is only
  renewed, never read), one read each, the one read longest ago first; a card's own `Refresh` reads
  that one account. Both are routes in the same-origin mutation group, `POST /api/refresh` and
  `POST /api/accounts/{email}/refresh`, and both answer at once and leave the pass to a hosted
  background worker, because a browser navigating away must never interrupt a credential operation;
  the page's ten-second poll is what shows each card land. Reads are paced and budgeted, and a 429
  from either host ends the pass and refuses every later read until its `Retry-After` has expired,
  which each waiting card reports as `rate limited, retry in N s` while keeping its place at the
  head of the next pass.
- A parked account's login is refreshed as a matter of course while its usage is read (#52). Its
  access token has almost always expired by the time a pass reaches it, so refreshing it is the
  normal path rather than the exception: one token request, and the rotated pair written back under
  the credential mutation gate by compare-and-swap against the fingerprint the folder still holds,
  with every sibling key left as it was. The live account is never refreshed by this tool, because
  the running session owns that lineage and renews it itself. A write-back that cannot land after
  its retries parks the rotated pair in an owner-only file under the app data directory's
  `recovery/`, since the old refresh token dies the moment the token endpoint answers and that file
  is then the only copy of a working login: the card reads `credentials stranded in recovery`, a
  switch to that folder is refused by the server rather than only grayed out on the page, removing
  the account is refused until the file is resolved, and the next start and the next per-card
  refresh both try the restore through the same compare-and-swap. A recovery file whose folder was
  legitimately rewritten since is moved to `recovery/stale/` and named in a warning instead of
  overwriting the newer pair. `tests/acceptance/check-single-holder.sh` counts and names what those
  two directories hold, on a `recovery=` line of its own, because a recovery file is a second
  on-disk holder of a lineage for as long as it stands.
- The figures survive a restart, and a paused account's login no longer lapses unnoticed (#52).
  Every successful read is kept in `state/usage-cache.json` under the app data directory and loaded
  back at start, so installing a build costs no reads and each card renders `via cached` with the
  time it was originally captured rather than falling back to `unknown`. A cached row whose window
  has reset since then still blanks through the same rule, which is what keeps `via cached` from
  meaning "a number from nowhere". The file holds percentages, reset times, bucket names, and
  account addresses, and no token of any kind; a missing or unreadable one loads nothing rather than
  delaying the start. A paused account is read by no pass, which is what used to let its login run
  out unnoticed until a switch to it failed, so `Refresh all` now renews the login of a paused
  account that is within a week of expiring — one token request and the same write-back, no usage
  read, nothing taken from the read budget, and not again for a day.
- A repo-level `nuget.config` that clears every inherited package source and names nuget.org as the
  only one, for restore, audit, and package-source mapping alike. `dotnet restore --locked-mode`
  then resolves the same way on a developer machine whose user-level NuGet configuration enables
  other feeds as it does on CI, instead of failing with NU1507 because more than one source could
  serve a package. The committed lock files record package identities, not sources, so they are
  unchanged.
- The browser profiles this machine already has are discovered rather than typed. Each
  Chromium-family browser publishes its own profiles in its `Local State` file: the profile
  directory, the name the browser shows for it, and usually the address signed into it. A new port
  and adapter read that for Chrome, Edge and Brave, `GET /api/browser-profiles` returns it, and the
  roster's browser-profile field is a grouped select instead of a free-text box asking for a
  directory name nobody knows. Typing an account's e-mail into the Add form pre-selects the profile
  already signed into that address, and its browser with it, which is the mapping for almost every
  account an operator adds; the selection stays overridable, and a profile the enumeration missed
  is still typeable. Each option names the display name, the signed-in address, and the directory,
  because the first two are what the operator recognizes and only the last one starts a browser:
  Edge writes a profile whose directory is `Default` and whose display name is `Profile 1`. The
  read is read-only and forgiving in every direction: an absent file, an unreadable one, malformed
  JSON, and a file with no profile cache all mean "no profiles for that browser", so a browser the
  operator never installed cannot take down the page for the ones they did.
- Browser-assisted login, so a parked account is logged in from the page instead of from a hand-run
  `/login` in a terminal. Login runs the unmodified CLI under that account's own folder as its
  `CLAUDE_CONFIG_DIR`, captures the sign-in URL it prints, and opens that URL in the browser profile
  the roster maps to the account, with the address already filled in. The operator pastes the
  one-time code into the card; a rejected code is a retry inside the session's ten-minute expiry
  rather than a dead session, and the child process is killed on expiry, on cancel, and at shutdown.
  A login the browser could not be opened for still hands back the URL to open by hand.
- Completing a login rewrites the folder's `profile.json` from the state file that login just wrote,
  and only then prunes the residue, so a folder logged in a second time as a different account can
  never keep the first account's name. The rewrite happens once the CLI has ended, not while it is
  running, and a login whose state file names no account leaves the folder exactly as it is rather
  than pruning away the only copy of its identity.
- The account roster and its page controls: Add, Pause, Remove, and Adopt, so getting the other
  accounts onto a machine never means editing a file or reaching for curl. Add creates the profile
  folder and the card says "needs login"; Pause takes an account out of the ranked queue without
  taking it off the page; Adopt puts the account the machine is already logged in as on the roster;
  Edit remaps an account's alias, browser, and browser profile directory. Only Max accounts join: a
  Team or Enterprise seat is refused with its reason, because that seat exposes no usage buckets and
  is never rotated. An account with no login to read yet joins as "needs login" rather than being
  refused. The roster lives in `roster.json` under app data and is written through the same atomic
  path as every other file the tool owns.
- Removing an account revokes its login by default (`DELETE /api/accounts/{email}?logout=`). A
  deleted folder leaves recoverable bytes holding a refresh token valid for the rest of its 28 days,
  so revocation is what removal means: a failed logout refuses the delete rather than stranding a
  live token, and `logout=false` is the operator's deliberate override, with the response saying
  plainly that the token was not revoked. A folder holding no credential pair skips the logout,
  since there is nothing to revoke. Removing the live account is refused.
- A browser launcher for the Chromium family: the executable resolves from the new
  `browserExecutables` configuration overrides first, then from the platform's known install
  locations for Chrome, Edge, and Brave, and the profile directory and the URL are passed as an
  argument array rather than a command line, so ten accounts get ten browser profiles and no URL is
  ever parsed by a shell.
- Quota reads: the usage response's generic `limits[]` array and `extra_usage` block are parsed into
  card-ready types, so the five-hour, weekly all-models, and any weekly scoped bucket render without
  code changes when Anthropic adds or renames one.
- Live-session quota from the `rate-limits` tee file, the free tier of the refresh contract. A
  card shows a snapshot only when the snapshot names that card's account, so the outgoing account's
  windows are never read as the incoming account's after a switch. The tee path is derived from the
  live config directory, so it follows wherever that is set.
- A per-account refresh budget: six usage reads per five minutes with a sixty-second minimum gap and
  a lockout honored from the endpoint's own `Retry-After`, driven by an injectable clock.
- The two outbound adapters, for the usage endpoint and the OAuth token endpoint, each sending an
  honest User-Agent naming the tool, its version, and its home, with a twenty-second timeout and
  typed failures. The token refresh returns the rotated tokens to its caller and writes nothing.
- Solution skeleton: `ClaudeCodeAccountRotation.Core` (BCL only), `ClaudeCodeAccountRotation.App` (Kestrel on loopback),
  and their test projects under the org's strict analyzer posture.
- Machine-wide account switch: the loopback page lists the live account and every parked profile,
  and Switch parks the live credential pair, unparks the chosen one under Claude Code's own refresh
  lock, patches only the state file's account block, and verifies with `claude auth status`. Every
  open Claude Code session follows on its next request.
- Startup reconciliation: duplicate credential lineages are quarantined under app data, and a switch
  a crash left half done is finished or unwound from the journal.
- Configuration under the per-user app data directory with every path derived at runtime, refusing
  a profiles root on another volume, inside the live directory, or under a sync folder.
- Acceptance runbook and scripts under `tests/acceptance/` for the criteria that need real sessions.

### Fixed

- A login opens one browser, the profile the roster maps to the account. The CLI's own OAuth flow
  was opening its callback URL in the machine's default browser at the same time, so the operator
  got two windows on two URLs and could sign in through the wrong one. Every CLI command now runs
  with `BROWSER=true`, the CLI's own no-browser sentinel, so only this tool opens a browser.
- The tool no longer exits when it reads the state file in the middle of Claude Code's rewrite of it.
  Claude Code truncates `~/.claude.json` and writes it again in place, so the watcher's read could
  land on zero bytes or half a document, and the parse failure took the background service, and with
  it the whole host, down. Such a read is now refused as the torn read it is: the watcher
  logs a warning and repairs on the next change, and a switch fails cleanly rather than splicing an
  account block into bytes that are not a whole document.
- A swept temporary file is classified by the name it was going to take rather than by parsing it, so
  a write a crash truncated is quarantined rather than deleted: those bytes can be the only copy of a
  rotated refresh token. A 401 refund is remembered for the rest of the window, so a rejected token
  cannot loop against the endpoint without bound. A `Retry-After` is clamped to an hour.
- Files this tool creates are readable by their owner alone on Windows as well as on Unix, and a
  temporary file a crash left behind is swept at startup: one holding a credential pair moves to
  quarantine, where the lineage scan and the operator can both see it, and any other is deleted
  (#10).
- `check-single-holder.sh` fingerprints every dotfile temp beside a credential or state file, not
  just the settled `.credentials.json`, so a crash temp holding a duplicate refresh token can no
  longer hide behind its filename and print a false `duplicates=0`; a temp too damaged to parse is
  counted as `unreadable` and fails the run instead of being silently skipped (#20). The state-temp
  scan follows `CLAUDE_CONFIG_DIR` the same way the app does, so a stale temp left at the home root
  by an old default-root install no longer fails a clean run under a custom config root.
- Two accounts can no longer normalize onto one profile folder. `a<b@x.com` and `a>b@x.com` both
  became `a_b@x.com`, and `user@example.com.` was trimmed onto `user@example.com`, so the second
  account's login overwrote the first account's pair and removing either revoked the other's token.
  The e-mail rule refuses every character that collapsed, and a dot at either end.
- A removal takes the one credential mutation gate, re-reads the live account under it rather than
  before it, and runs the logout and the delete under a cancellation-proof token, so it can no
  longer land inside a switch and leave the pair in neither place. It also refuses while a login is
  running against that folder, which used to leave the "removed" account reappearing with a fresh,
  unrevoked token as soon as the operator pasted the code.
- Two logins can no longer start against one profile folder: the check and the registration are one
  step under the gate rather than a scan followed by a spawn. A second code pasted while the first
  is still being checked is refused instead of overwriting the first caller's completion signal and
  leaving it to wait out its whole reply budget.
- A switch refuses, rather than races, while a login is running against either folder it would
  move. The login's live-account check is also re-read under the gate at the moment the child is
  spawned, so a switch completing in between can no longer leave one account holding two valid
  credential pairs.
- A failing `claude auth status` or `claude auth logout` reports its exit code to the caller and
  sends what the child printed to the log, instead of returning that output in the message the page
  renders.

### Security

- `POST /api/accounts` and `PATCH /api/accounts/{email}` refuse a `browserProfileDirectory` that is
  not a single plain directory name (a path separator or another character no directory name can
  hold, `.` or `..` or a trailing dot, a control character, a reserved device name, leading or
  trailing whitespace, or more than 255 characters) with a 400 and store nothing, and the browser
  launcher holds the same rule for a name the roster file already carries, refusing the launch with
  the reason instead of emitting the switch (#43). The value becomes `--profile-directory=<value>`
  verbatim, which the browser appends to its own user-data directory without normalizing it, so a
  dot-segment walks elsewhere and a trailing dot or an NTFS stream suffix aliases a sibling profile on
  Windows.
- A Team or Enterprise seat could reach the rotation through the login. The tier was judged only when
  an account was added or adopted, and an account with no folder yet has nothing to judge, so it
  joined as "needs login"; whichever account was then picked at the browser step was accepted with no
  second look. One address can carry both an Enterprise seat and a personal Max account, and the
  browser offers both, so a single misclick put the seat that is never rotated into the rotation. The
  tier is now judged again once a login has written its credentials and its `profile.json`, under
  that account's own folder and against the same admission the roster admits by. Anything but Max is
  refused, including a tier that could not be read: the login is revoked with `claude auth logout`
  under that folder, the pair it wrote is deleted (a switch admits any folder holding one, whatever
  its token is worth), and the session's message names the subscription the CLI reported and says the
  credentials were revoked. The roster entry stays, so the account can be logged in again and the Max
  account picked instead. A revocation that fails still deletes the pair and says so. The judgment
  takes no identity the folder records, because a folder logged in before carries the earlier
  login's `profile.json` and a login whose tidy-up could not run leaves its state file behind, so
  nothing on disk proves which login wrote a block naming a Max tier. And the guard discards only a
  pair the login is proven to have written: the credential file is read before the CLI starts and
  again when it ends, the same bytes are the earlier login left untouched (the session ends the way
  a login that wrote nothing does), and a pair that was rewritten but whose tier cannot be read is
  kept, with the message saying to remove the account before switching to it, rather than deleted;
  that kept folder is left exactly as the CLI left it, with no `profile.json` rewritten and no
  residue pruned, and a fault while judging is settled the same way rather than left pending.
- Command injection through the `cmd.exe` shim used for an npm-installed CLI. Arguments were joined
  with a space and no quoting, so an account e-mail carrying `&` was read as a command separator and
  the rest of it ran as a second command. Every argument is now one quoted operand at the shared
  construction point, and the two characters quoting cannot neutralize, a quote and a percent sign,
  are refused there. The account e-mail rule is an allowlist rather than a blocklist as well:
  letters, digits, and `. _ - + @`, with no dot at either end.
- The same-origin check on every mutating route compares the `Origin` header against this instance's
  configured listen address rather than against the request's own `Host`, which the same request
  supplies. `AllowedHosts` is set to the three loopback names, so the framework's host filter refuses
  a rebound name before the pipeline reaches a route.
