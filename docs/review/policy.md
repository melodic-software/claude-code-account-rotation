# Review policy

Repository-specific review policy for `melodic-software/claude-code-account-rotation` (public local .NET loopback executable for Claude Code account switching, quota visibility, and OS-store-backed CI credential assignment). Inherits the organization four-axis baseline and owner stop contract in [`standards/review/policy-defaults.md`](https://github.com/melodic-software/standards/blob/main/standards/review/policy-defaults.md).

## Risk

- **Move-never-copy credential posture:** Refresh-token credential pairs must only be moved, never copied, so at most one reachable copy exists at any instant. Between local files on one machine that is a rename, or, across WSL volumes, a staged, fingerprint-verified, promoted, and deleted hand-off under a journal. A pair may leave the machine only as a hand-off between paired peers (a remote switch or a parked-login pull) that takes it out of its slot first, seals it to the receiving peer's pinned key, verifies its fingerprint on arrival, and recovers from a crash without leaving two usable copies. A hand-off never offers a login that is expired, rejected, waiting for recovery, or in use by a running login.
- **OS credential-store exclusivity:** Console API keys and `claude setup-token` CI tokens must live exclusively in Windows Credential Manager (local-machine scoped) or Linux Secret Service (`libsecret`). Never write them to repo/app files, logs, HTML pages, JSON API responses, or command-line arguments. Account or key removal must fail closed when the store is unreachable unless `?keepStoredKey=true` is explicitly requested.
- **Human-click rotation boundary:** Subscription switches must remain explicit human actions. A parked login's OAuth tokens may be refreshed only inside a usage read or switch that a person asked for, never on a timer; usage alerts never act autonomously, except that opt-in `ciAutomation` failover (`apiKeyAutoRotationEnabled`, `oauthCiAutoRotationEnabled`, and `allowMcpSmartRotate`, all `false` by default) may move eligible CI role secrets after a requested usage read crosses the configured threshold. Opt-in `apiKeyAutoRotation` (`enabled: false` by default) must stay strictly scoped to non-fork `key-credit-stop-*` artifacts, `*_CLAUDE_API_KEY` secrets, and `METERED_API_KEYS_ENABLED`. Under `ciAutomation`, `requeueLimitFailedRuns` defaults to `true` and applies after any successful CI rotation (manual or automatic), while `apiKeyAutoRotationEnabled`, `oauthCiAutoRotationEnabled`, and `allowMcpSmartRotate` all default to `false` (opt-in), and optional `webhookUrl` / `observability.otlpEndpoint` both default to `null` (without embedded credentials, requiring `https://` for non-loopback hosts, and hashing account emails by default). None of these controls introduce background usage-polling timers, switch local CLI logins, or act on CI OAuth roles / emit outbound events without explicit owner configuration.
- **Unmodified client and honest requests:** Never call model APIs outside the unmodified `claude` binary, and keep loopback server authentication/origin guards intact.

## Architecture

- **Single-executable .NET invariants:** Preserve clean separation across `src/` and `tests/` under `ClaudeCodeAccountRotation.slnx`, adhere to `FEATURES.md`, and keep `dotnet test ClaudeCodeAccountRotation.slnx -c Release` plus `biome` and `ast-grep` checks passing.

## Decisions

- Escalate any change to credential-storage semantics, auto-rotation scope or defaults, cross-volume journaling guarantees, or loopback security posture.
- Routine quota-ranking fixes, UI polish, diagnostic improvements, and test coverage additions within the documented posture proceed autonomously.

## Break-glass

- Red-`main` recovery reverts and urgent credential-handling or security hotfixes labeled `break-glass` may bypass non-security ceremony once the full Release test suite passes.
- Break-glass never relaxes OS credential-store exclusivity, move-never-copy guarantees, non-fork auto-rotation guards, or `docs/review/policy.md` self-edit review.
