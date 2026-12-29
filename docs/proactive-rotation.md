# Proactive Rotation

Configure one leader for the fleet in **Theme & policy studio**. Statusline snapshots (see
[docs/statusline-usage-state.md](statusline-usage-state.md) for the versioned `usageStateDirectory`
format, defaults, legacy transition, and real-time follower push) can start an evaluation without an API
call when `account.email` is present.

## Local sides (`localAutomation`)

- Either open window at or above its exit threshold (by default 88% of the 5-hour and 94% of the 7-day
  window) can start a switch when `localAutomation.enabled` is true.
- Optional admission ceilings (`admitFiveHourMaxPercent` and `admitSevenDayMaxPercent`) separate exit
  from spare admission so hysteresis prevents thrashing into near-limit spares.
- The leader picks a usable parked login in burn order, preferring fresh spares over stale ones (falling
  back to the best stale spare plus a targeted background refresh only when no fresh spare exists),
  excluding online sides, active CI OAuth token holders, paused/on-hold/canceled subscriptions, and
  accounts with failed quota reads.
- `cooldownMinutes` applies per side. Escalation alerts (`local_threshold_hit`, `fleet_exhausted`,
  `local_rotation_failed`) latch per breach window and refusal while switches keep retrying after each
  cooldown.
- A paired remote side also needs `includeRemotePeers` and an online, unpaused `FullOperator` peer that
  permits it.

## Scheduled active reads

- Local rotation refreshes online sides without a fresh figure.
- Only `ciAutomation.activeRefreshEnabled` reads CI role holders (which can refresh parked logins).
- When both are enabled, the shorter `activeRefreshIntervalMinutes` applies.
- Reads share the manual budget, stop at HTTP 429, and skip paused, on-hold, and canceled subscriptions.

## CI roles (`ciAutomation`)

- A secret write needs `oauthCiAutoRotationEnabled` or `apiKeyAutoRotationEnabled`, and an evaluation on
  a statusline change needs `statuslineFailoverEnabled`.
- Unset window thresholds inherit `rotateThresholdPercent`.
- Failover first looks for a spare that no local side holds, below both thresholds, excluding paused,
  on-hold, canceled, and failed-read accounts.
- With `allowOverlapFallback`, failover may take the account with the most headroom below
  `overlapMaxUsedPercent`, provided its highest usage is at least 5 percentage points lower than the
  current account's. Each role moved via overlap waits `localAutomation.cooldownMinutes`.
- Escalation alerts latch until the refusal, role assignment, or window changes, or a rotation succeeds.

## Dry-run previews

- `switch --dry-run` previews what automatic switching would choose.
- `rotate-ci --dry-run` previews a manual rotation: it ignores automation grants, cooldowns, overlap
  fallback, and `METERED_API_KEYS_ENABLED`, and avoids accounts held by online sides unless
  `--allow-overlap` is set.
