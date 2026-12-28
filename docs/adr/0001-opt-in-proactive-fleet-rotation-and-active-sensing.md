# Opt-in proactive fleet rotation and active usage sensing

`claude-code-account-rotation` adds strictly opt-in (`false` by default) proactive fleet rotation and bounded active-only sensing across local Windows, WSL, paired `FullOperator` peers, and GitHub Actions CI roles. `ProactiveRotationPolicy` evaluates open 5-hour and 7-day windows against live-tunable split thresholds (`88%` / `94%` defaults), filters spares strictly below thresholds, and applies tiered selection: (1) disjoint burn-order spare, (2) opt-in CI/local overlap below `overlapMaxUsedPercent` (`96%`) with `overlap_fallback_used`, and (3) fail-closed `fleet_exhausted`. Interactive local sessions stream zero-API-cost updates via `RateLimitsTeeWatcher`; `ActiveUsageRefreshLoop` refreshes only active CI-role accounts and active sides lacking fresh tee snapshots inside `RefreshBudget`. White-box CLI, MCP (`switch_side`, `get_automation_policy`, `update_automation_policy` — mutations gated off by default), `leaderInstanceFile`, and five webhook-allowed escalation events complete the contract.

## Considered options

- **Keep local switching manual-only and poll full rosters on a timer:** risks overnight 100% blockages or Anthropic usage-endpoint 429 lockouts.
- **Allow multi-leader autonomous switching on every machine:** introduces split-brain races on shared spare accounts.
- **Keep a single threshold across 5-hour and 7-day windows:** either triggers early on slow weekly windows or misses fast parallel 5-hour bursts.

## Consequences

- Default out-of-the-box behavior stays 100% manual; opting in requires explicit config flags and accepts the updated `README.md` Posture.
- Persisted `localAutomation`, extended `ciAutomation`, `leaderInstanceFile`, escalation event names, and MCP tool gates become versioned one-way-door contracts.
