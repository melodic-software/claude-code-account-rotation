# Opt-in proactive fleet rotation and active usage sensing

## Context

Unattended overnight Claude Code sessions across multiple sides (native Windows, WSL, and paired remote machines) and organization GitHub Actions CI roles can exhaust 5-hour or 7-day windows before an operator checks the dashboard. Previously, `claude-code-account-rotation` had no proactive local/remote side switcher, applied a single `rotateThresholdPercent` across both windows for CI failover, ranked accounts up to 100% used as eligible spares, and had no live file watcher for `rate-limits.json` or bounded active-only refresh loop.

## Decision

Introduce strictly opt-in (`false` by default) proactive fleet rotation and active usage sensing anchored by these one-way doors:

1. **Persisted configuration schema (`config.json`):**
   - Add `localAutomation` (`enabled: false`, `fiveHourThresholdPercent: 88`, `sevenDayThresholdPercent: 94`, `activeRefreshIntervalMinutes: 5`, `cooldownMinutes: 5`, `includeRemotePeers: true`, `allowMcpLocalSwitch: false`, `allowMcpPolicyUpdates: false`).
   - Extend `ciAutomation` with backward-compatible `fiveHourThresholdPercent` (optional override over `rotateThresholdPercent`), `sevenDayThresholdPercent` (optional override over `rotateThresholdPercent`), `allowOverlapFallback` (`false` default), `overlapMaxUsedPercent` (`96` default), `activeRefreshEnabled` (`false` default), and `activeRefreshIntervalMinutes` (`5` default).
   - Add optional `leaderInstanceFile` so follower-side CLI/MCP invocations can locate a paired leader's `instance.url` without hardcoding host paths.
2. **Pure-core tiered fallback policy (`ProactiveRotationPolicy`):**
   - Evaluate open `five_hour` and `seven_day` windows against split thresholds.
   - Filter candidate spares strictly below target thresholds (preventing rotation onto already-near-limit accounts).
   - Tier 1: disjoint spare in `BurnOrderPlanner` order (`Burn Now` / earliest weekly reset + headroom).
   - Tier 2 (CI only, when `allowOverlapFallback` is enabled): highest-headroom eligible account strictly below `overlapMaxUsedPercent` even if held live locally; emit `overlap_fallback_used`. Local sides never steal a single token family from another online side.
   - Tier 3: fail closed when no eligible account below `overlapMaxUsedPercent` exists; emit `fleet_exhausted`.
3. **Hybrid usage sensing:**
   - Live `FileSystemWatcher` on `<liveConfigDirectory>/statusline/rate-limits.json` (zero Anthropic API calls for interactive local sessions) plus follower usage push.
   - Opt-in bounded `ActiveUsageRefreshLoop` refreshing only active CI-role accounts and active local sides lacking a fresh tee snapshot, strictly respecting `RefreshBudget` and backing off on any HTTP 429 lockout.
4. **Escalation event taxonomy (`AppEventBus` / SSE / webhooks):**
   - Add webhook-allowed escalation event types: `local_threshold_hit`, `local_rotation_failed`, `ci_rotation_failed`, `overlap_fallback_used`, and `fleet_exhausted`.
5. **White-box MCP safety gates:**
   - Expose `switch_side` (gated by `localAutomation.allowMcpLocalSwitch`, default `false`, `dryRun: true` default) and `get_automation_policy` / `update_automation_policy` (writes gated by `localAutomation.allowMcpPolicyUpdates`, default `false`).

## Consequences

- Default out-of-the-box behavior stays 100% manual (`enabled: false`), preserving backward compatibility for existing users.
- Operators opting in accept the updated Posture trade-off documented in `README.md` (opt-in local/CI auto-rotation and bounded active-only refresh) while retaining unmodified `claude` CLI execution, honest User-Agent identification, and strict `RefreshBudget` bounds.
- A single designated leader (e.g., Desktop) acts as the fleet coordinator over Peer v2 (`FullOperator`), avoiding multi-leader split-brain races.
