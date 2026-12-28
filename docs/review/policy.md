# Review policy

Repository-specific review policy for `melodic-software/claude-code-account-rotation` (public local .NET loopback executable for Claude Code account switching, quota visibility, and OS-store-backed CI credential assignment). Inherits the organization four-axis baseline and owner stop contract in [`standards/review/policy-defaults.md`](https://github.com/melodic-software/standards/blob/main/standards/review/policy-defaults.md).

## Risk

- **Move-never-copy credential posture:** Refresh-token credential pairs must only be moved, never copied, so at most one reachable copy exists at any instant. Between local files on one machine that is a rename, or, across WSL volumes, a staged, fingerprint-verified, promoted, and deleted hand-off under a journal. A pair may leave the machine only as a hand-off between paired peers (a remote switch or a parked-login pull) that takes it out of its slot first, seals it to the receiving peer's pinned key, verifies its fingerprint on arrival, and recovers from a crash without leaving two usable copies. A hand-off never offers a login that is expired, rejected, waiting for recovery, or in use by a running login.
- **OS credential-store exclusivity:** Console API keys and `claude setup-token` CI tokens must live exclusively in Windows Credential Manager (local-machine scoped) or Linux Secret Service (`libsecret`). Never write them to repo/app files, logs, HTML pages, JSON API responses, or command-line arguments. Account or key removal must fail closed when the store is unreachable unless `?keepStoredKey=true` is explicitly requested.
- **Opt-in rotation and refresh boundary (default-off):** All autonomous switching, CI failover, active-only refresh, and outbound notifications remain **strictly opt-in (`false` / `null` by default)** — with default configuration, subscription switches remain explicit human actions, no background usage-polling timer runs, and no credential or CI secret is mutated automatically. This boundary supersedes the rule that scheduled, active-only refresh is off by default ([ADR 0001](../adr/0001-opt-in-proactive-fleet-rotation-and-active-sensing.md)) only when the opt-in flags below are enabled; any implementing PR must update the `README.md` sections Posture and "Automation API, CLI, MCP and observability" (with Proactive rotation), and `PostureContractTests` together. When explicitly opted in by the owner via Studio UI or `config.json`:
  - `localAutomation` (`enabled: false`, `includeRemotePeers: false`, `allowMcpLocalSwitch: false`, `allowMcpPolicyUpdates: false` by default) may proactively switch active native, WSL, and (if `includeRemotePeers` is enabled) `FullOperator` peer sides before split 5-hour/7-day thresholds using `ProactiveRotationPolicy`, while preserving move-never-copy and single-coordinator cooldown guarantees.
  - `ciAutomation` (`apiKeyAutoRotationEnabled: false`, `oauthCiAutoRotationEnabled: false`, `activeRefreshEnabled: false`, `statuslineFailoverEnabled: false`, `allowOverlapFallback: false`, `allowMcpSmartRotate: false` by default) may rotate eligible CI role secrets on threshold breach (including opt-in tiered overlap fallback with anti-ping-pong cooldown and ceiling checks) and run bounded active-only usage refreshes (`ActiveUsageRefreshLoop`, refreshing only active CI-role accounts and active sides lacking fresh statusline tee data, strictly respecting `RefreshBudget` and 429 backoff; never polling the full parked roster). Parked OAuth tokens outside active CI-role accounts are refreshed only inside a requested read or switch.
  - `ciAutomation` and `apiKeyAutoRotation` never switch local CLI logins; only `localAutomation.enabled` (or an explicit MCP switch under `allowMcpLocalSwitch`) may do so.
  - `apiKeyAutoRotation` (`enabled: false` by default) must stay strictly scoped to non-fork `key-credit-stop-*` artifacts, `*_CLAUDE_API_KEY` secrets, and `METERED_API_KEYS_ENABLED`. `requeueLimitFailedRuns` defaults to `true` after any successful CI rotation; optional `webhookUrl` / `observability.otlpEndpoint` default to `null` (without embedded credentials, requiring `https://` for non-loopback hosts, and hashing account emails by default).
  - **MCP policy allowlist:** With `allowMcpPolicyUpdates`, MCP callers may modify only named non-gate numeric tuning values (thresholds, refresh intervals, and cooldowns within validated bounds). Every opt-in or enable flag, `allowMcp*` grant, `includeRemotePeers`, `webhookUrl`, and `observability.otlpEndpoint` may be changed only through Studio UI or `config.json`.
- **Unmodified client and honest requests:** Never call model APIs outside the unmodified `claude` binary, and keep loopback server authentication/origin guards intact.

## Architecture

- **Single-executable .NET invariants:** Preserve clean separation across `src/` and `tests/` under `ClaudeCodeAccountRotation.slnx`, and keep `dotnet test ClaudeCodeAccountRotation.slnx -c Release` plus `biome` and `ast-grep` checks passing.

## Decisions

- Escalate any change to credential-storage semantics, auto-rotation scope or defaults, cross-volume journaling guarantees, or loopback security posture.
- Routine quota-ranking fixes, UI polish, diagnostic improvements, and test coverage additions within the documented posture proceed autonomously.

## Break-glass

- Red-`main` recovery reverts and urgent credential-handling or security hotfixes labeled `break-glass` may bypass non-security ceremony once the full Release test suite passes.
- Break-glass never relaxes OS credential-store exclusivity, move-never-copy guarantees, non-fork auto-rotation guards, or `docs/review/policy.md` self-edit review.
