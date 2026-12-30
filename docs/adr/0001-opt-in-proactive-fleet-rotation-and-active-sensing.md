# Opt-in proactive fleet rotation and active usage sensing

One leader evaluates usage and switches accounts only with operator approval for each kind of automation. Remote switching, scheduled CI reads and statusline-triggered CI failover require separate opt-ins because each affects accounts or credentials beyond a local session. CI prefers a disjoint spare and permits overlap only with a headroom gain and a per-role cooldown to prevent repeated moves. The [automation settings](../../README.md#proactive-rotation) reserve grants and enable flags for operators so an MCP client can tune policy without expanding its authority.

## Considered options

- **Keep local switching manual-only and poll full rosters on a timer:** risks overnight 100% blockages or Anthropic usage-endpoint 429 lockouts.
- **Allow multi-leader autonomous switching on every machine:** introduces split-brain races on shared spare accounts.
- **Keep a single threshold across 5-hour and 7-day windows:** either triggers early on slow weekly windows or misses fast parallel 5-hour bursts.
- **Tie escalation events to each retry** would send duplicate webhooks while the fleet remains exhausted.

## Consequences

- Default out-of-the-box behavior stays 100% manual; opting in requires explicit config flags and accepts the updated `README.md` Posture.
- Persisted `localAutomation`, extended `ciAutomation`, `leaderInstanceFile`, escalation event names, and MCP tool gates become versioned one-way-door contracts.

## Confirmation

- Default-off opt-in configuration and runtime boundaries: [`NewOptionsConfigurationTests.cs`](../../tests/ClaudeCodeAccountRotation.App.Tests/Configuration/NewOptionsConfigurationTests.cs), [`PostureContractTests.cs`](../../tests/ClaudeCodeAccountRotation.App.Tests/PostureContractTests.cs).
- Split 5-hour/7-day thresholds, disjoint spares, overlap fallback, and cooldowns: [`ProactiveRotationPolicyTests.cs`](../../tests/ClaudeCodeAccountRotation.Core.Tests/ProactiveRotationPolicyTests.cs), [`LocalAutoRotatorTests.cs`](../../tests/ClaudeCodeAccountRotation.App.Tests/Switching/LocalAutoRotatorTests.cs), [`ProactiveCiFailoverTests.cs`](../../tests/ClaudeCodeAccountRotation.App.Tests/Accounts/ProactiveCiFailoverTests.cs).
- Bounded active-only usage refresh and MCP numeric-only policy allowlist: [`ActiveUsageRefreshLoopTests.cs`](../../tests/ClaudeCodeAccountRotation.App.Tests/Quota/ActiveUsageRefreshLoopTests.cs), [`AutomationSettingsTests.cs`](../../tests/ClaudeCodeAccountRotation.App.Tests/Endpoints/AutomationSettingsTests.cs).
