# Review policy

Repository-specific review policy for `melodic-software/claude-code-account-rotation` (public local .NET loopback executable for Claude Code account switching, quota visibility, and OS-store-backed CI credential assignment). Inherits the organization four-axis baseline and owner stop contract in [`standards/review/policy-defaults.md`](https://github.com/melodic-software/standards/blob/main/standards/review/policy-defaults.md).

## Risk

- **Move-never-copy credential posture:** Refresh-token credential pairs must only be moved, never copied, so at most one reachable copy exists at any instant. Between local files on one machine that is a rename, or, across WSL volumes, a staged, fingerprint-verified, promoted, and deleted hand-off under a journal. A pair may leave the machine only as a hand-off between paired peers (a remote switch or a parked-login pull) that takes it out of its slot first, seals it to the receiving peer's pinned key, verifies its fingerprint on arrival, and recovers from a crash without leaving two usable copies. A hand-off never offers a login that is expired, rejected, waiting for recovery, or in use by a running login.
- **OS credential-store exclusivity:** Console API keys and `claude setup-token` CI tokens must live exclusively in Windows Credential Manager (local-machine scoped) or Linux Secret Service (`libsecret`). Never write them to repo/app files, logs, HTML pages, JSON API responses, or command-line arguments. Account or key removal must fail closed when the store is unreachable unless `?keepStoredKey=true` is explicitly requested.
- **Opt-in rotation and refresh boundary (default-off):** All autonomous switching, CI failover, active-only refresh, and outbound notifications remain **strictly opt-in (off by default)** — with default configuration, subscription switches remain explicit human actions, no background usage-polling timer runs, and no credential or CI secret is mutated automatically. Exact flag names and defaults live in the configuration option records (`CiAutomationOptions`, `LocalAutomationOptions`, `ObservabilityOptions`, and the API-key rotation options), while behavioral default-off boundaries are enforced by [`PostureContractTests`](../../tests/ClaudeCodeAccountRotation.App.Tests/PostureContractTests.cs). This boundary supersedes the default-off active-only refresh rule ([ADR 0001](../adr/0001-opt-in-proactive-fleet-rotation-and-active-sensing.md)) only when explicitly opted in by the owner via Studio UI or `config.json`; any implementing PR must update `README.md` and `PostureContractTests` together:
  - **Local vs. CI scope isolation:** Opt-in proactive local and peer rotation must preserve move-never-copy and single-coordinator cooldown guarantees, and remote switching is restricted to opted-in `FullOperator` peers. CI automation and API-key auto-rotation never switch local CLI logins; overlap fallback keeps its anti-ping-pong cooldown and usage ceiling checks. API-key auto-rotation stays strictly scoped to non-fork credit-stop runs, metered API-key secrets, and the `METERED_API_KEYS_ENABLED` switch, and bounded active-only refresh polls only active CI-role accounts and active sides lacking fresh statusline data while respecting the shared per-account refresh budget and 429 backoff (never polling the full parked roster; parked OAuth tokens refresh only inside a requested read or switch). Optional outbound webhook and telemetry endpoints default to off, disallow embedded credentials, require `https://` for non-loopback hosts, and hash account emails by default.
  - **MCP policy allowlist:** When MCP policy updates are explicitly enabled, MCP callers may modify only named non-gate numeric tuning values (thresholds, refresh intervals, and cooldowns within validated bounds). Every opt-in or enable flag, MCP permission grant, remote-peer scope toggle, and outbound endpoint may be changed only through Studio UI or `config.json`.
- **Unmodified client and honest requests:** Never call model APIs outside the unmodified `claude` binary, and keep loopback server authentication/origin guards intact.

## Architecture

- **Single-executable .NET invariants:** Preserve clean separation across `src/` and `tests/` under `ClaudeCodeAccountRotation.slnx`.

## Decisions

- Escalate any change to credential-storage semantics, auto-rotation scope or defaults, cross-volume journaling guarantees, or loopback security posture.
- Routine quota-ranking fixes, UI polish, diagnostic improvements, and test coverage additions within the documented posture proceed autonomously.

## Break-glass

- Red-`main` recovery reverts and urgent credential-handling or security hotfixes labeled `break-glass` may bypass non-security ceremony once the full Release test suite passes.
- Break-glass never relaxes OS credential-store exclusivity, move-never-copy guarantees, non-fork auto-rotation guards, or `docs/review/policy.md` self-edit review.
