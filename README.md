# claude-code-account-rotation

Account switching and quota dashboard for Claude Code.

A single local executable that serves a loopback web page showing every one of your Claude Max
accounts with its 5-hour and 7-day headroom, ranks them by earliest weekly reset, and switches one
[OS installation](https://github.com/melodic-software/dotfiles/blob/main/GLOSSARY.md#os-installation) of a machine to the account you pick, with no browser step. Every Claude
Code session open on it follows the switch on its next request. The [glossary](GLOSSARY.md) explains easily misread words.

## Posture

- Nothing calls the model API outside the unmodified `claude` binary.
- Credential pairs are moved between your own files on your own machines, never copied, so each
  refresh token exists in exactly one place. Handing an account to the other side of the same
  machine (a WSL distribution) crosses a volume, where a rename does not exist: there the pair is
  staged, verified by fingerprint, promoted and deleted under a journal, so at most one *reachable*
  copy exists at every instant. When a Switch finds no usable login on this machine, it may move an
  idle parked one from a machine you paired with full operator access: the pair is staged out of its
  slot there, sealed to this machine, and deleted from the source once this machine confirms it.
- An account's two CI credentials, its Console API key and its `claude setup-token` CI token, are
  kept only in the OS store (Windows Credential Manager, persisted for this computer only, or the
  Secret Service through libsecret on Linux), once per account, so Assign to role can send either
  to any role without a new sign-in. You paste the key once per machine; the token is kept when
  Generate CI token makes it, or pasted with Store CI token. The tool never writes either to a
  file of its own, a log, a page or a command line, and never copies one to another machine. Each
  belongs to your user on this machine, so setting or removing it needs your interactive sign-in:
  an SSH or service session has no credential store (Windows error 1312). With no usable store,
  setting a key is refused with the cause. A store that does not answer within 15 s is reported as
  a failure, but the write or delete may still complete.
- Removing an account, or its key, deletes the stored key. If the roster records a key and the
  store cannot be reached or refuses, the removal is refused with the cause and the account stays
  on the roster with its key record (a removed account's login and folder are already handled);
  `?keepStoredKey=true` goes ahead and names the key left behind and the command that removes it
  (`cmdkey /delete:<target>` on Windows; on Linux, unlock the keyring first, since `secret-tool
  clear` removes only unlocked items).
- The tool identifies itself honestly on every request it makes.
- Automatic switching, scheduled usage reads and CI failover are **off by default**, each with its own
  opt-in. Read [Proactive rotation](#proactive-rotation) before you enable one: a switch affects open
  sessions and can restart Remote Control. The [CI API key schedule](#opt-in-ci-api-key-auto-rotation)
  handles credit stops.
- The live account on each side (Windows, and a WSL follower) is read through the unmodified
  `claude` binary: one `get_usage` control request over `--input-format stream-json`, which makes
  no model call, run under that side's own live config directory, from an empty folder in the
  tool's app data, in `--safe-mode` so none of your hooks, plugins or MCP servers start for it.
  The tool removes `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC` from that child's environment,
  because with it set the binary answers with its last saved figures as if they were current
  ([#220](https://github.com/melodic-software/claude-code-account-rotation/issues/220)). Without
  that flag the binary may also send its own telemetry and check for updates, on every live read.
  An answer captured more than a minute before the run started, or
  carrying no capture time, is refused. A parked account is never handed to the binary: its
  folder holds the only copy of its refresh token, and only the tool refreshes it.
- Every other read, and a live read the binary could not answer (no CLI, a CLI too old for the
  request, a refused or stale answer, or a live account that changed while it ran, each logged
  with the reason), goes to the undocumented usage endpoint with the tool's own User-Agent, which
  no Anthropic statement allows or forbids. A binary that sent its own request and then failed
  makes that turn two requests. It reads when the dashboard is opened, Refresh is pressed, the
  rate-limit stop hook fires, `--read-ci-usage` asks, or the opt-in active pass runs, at most once a minute
  per account. It reads GitHub only through `gh api`, with gh's
  own User-Agent and sign-in, and only when you click Load lane catalog, Check roles, Generate CI
  token, Assign to role (or an alert's Move button), Assign roles' Apply, Push API key, or a
  kill switch's Stop or Start, when the opt-in `apiKeyAutoRotation` described above runs a check,
  or when a CI smart rotation runs: from Smart rotate CI, an account's Rotate CI roles, `rotate-ci`,
  `POST /api/ci/smart-rotate`, the MCP `smart_rotate_ci` tool, or the opt-in failover above.
  Those read the lane catalog, secret names, dates and visibility, never a secret's value, and
  the kill switches' values; an `apiKeyAutoRotation` check also lists `key-credit-stop-*` artifacts.
  After a smart rotation moves a role, `requeueLimitFailedRuns` (on by default; `--no-requeue`
  skips it once) reads the recent failed Actions runs in `laneRepositories`, with their artifacts,
  jobs and annotations, and asks GitHub to re-run the failed jobs of those that hit a limit.
  Stop or Start reads the variable's visibility first and reads the switch back
  after the write. The limit-stop check before a role moves makes no GitHub call. The first
  rate-limit answer stops what was clicked, and nothing retries it; it also ends an
  `apiKeyAutoRotation` check or an opt-in failover, and the next check or requested read starts
  afresh. Writes go one at a time, at least a second apart. It changes a lane kill switch's value only when you confirm its toggle, except that
  `apiKeyAutoRotation` may set `METERED_API_KEYS_ENABLED`, the only switch it changes. It never
  creates one.
- The parked-pair refresh presents Claude Code's public OAuth `client_id`. It does not extend the
  login, which [ends on its own date](https://code.claude.com/docs/en/authentication#check-when-a-stored-login-ends).
- An optional Admin key, stored per account like the Console key, lets Check API key read the
  organization's key list from the Admin API (`GET /v1/organizations/api_keys`) and say whether
  the stored Console key is archived, inactive, expired or near its expiry. This is not a model API
  call: it reads key metadata, only on that click, with the tool's own User-Agent, and the first
  rate-limit answer ends it. It finds the key by the list's partial hint and says "cannot tell"
  when the hint is missing or fits more than one key. Individual accounts have no Admin API.
- Open Console, in the Set API key and Set Admin key panels, opens the Console page where that
  kind of key is created in the account's mapped browser profile. Open claude.ai and Open Console,
  in the account's inspector (select its row), open claude.ai and the Console's API keys page there.
  Each only starts the browser: it reads nothing from GitHub or Anthropic, and it opens only the
  three fixed pages the tool holds (`AnthropicEndpoints.AccountPages`). An account not on the
  roster, no mapped browser, or a failed launch is a 409 with the reason; a bad page name or email
  is a 400.
- The loop lanes (`work-loop`, `babysit-loop`, `attend-queue`) follow a switch: a lane paused on a
  usage window reads the live account from `.claude.json`, and when it differs from the account the
  pause latched, re-evaluates against the new account's windows and drops the pause when they are
  below the threshold.

### Terms of service and compliance

Last reviewed: 2026-12-23.

This is the maintainer's reading of public sources, not legal advice. Anthropic "reserves the right
to take measures to enforce these restrictions and may do so without prior notice"
([legal and compliance](https://code.claude.com/docs/en/legal-and-compliance)), and it can change
its terms at any time.

#### Sources

| Source | URL | Effective or checked |
| --- | --- | --- |
| Consumer Terms | <https://www.anthropic.com/legal/consumer-terms> | effective 2025-10-08, checked 2026-12-23 |
| Commercial Terms | <https://www.anthropic.com/legal/commercial-terms> | effective 2025-06-17, checked 2026-12-23 |
| Usage Policy | <https://www.anthropic.com/legal/aup> | effective 2026-12-08, checked 2026-12-23 |
| Claude Code legal and compliance | <https://code.claude.com/docs/en/legal-and-compliance> | checked 2026-12-23 |
| Claude Code authentication | <https://code.claude.com/docs/en/authentication> | checked 2026-12-23 |
| Claude Code GitHub Actions | <https://code.claude.com/docs/en/github-actions> | checked 2026-12-23 |
| Claude Code desktop app | <https://code.claude.com/docs/en/desktop> | checked 2026-12-23 |
| Log in to your Claude account | <https://support.claude.com/en/articles/13189465-log-in-to-your-claude-account> | checked 2026-12-23 |
| Supported regions | <https://www.anthropic.com/legal/supported-regions> | effective 2026-11-12, checked 2026-12-23 |
| Safeguards warnings and appeals | <https://support.claude.com/en/articles/8241253-safeguards-warnings-and-appeals> | checked 2026-12-23 |

#### What the terms say

- Consumer Terms §2: "You may not share your Account login information, Anthropic API key, or
  Account credentials with anyone else." and "You also may not make your Account available to
  anyone else."
- Consumer Terms §3 forbids access "through automated or non-human means, whether through a bot,
  script, or otherwise", "Except when you are accessing our Services via an Anthropic API Key or
  where we otherwise explicitly permit it".
- Legal and compliance: "Advertised usage limits for Pro, Max, and Ultra plans assume ordinary,
  individual usage of Claude Code and the Agent SDK."
- Legal and compliance: "developers may not collect, store, or intermediate Claude.ai credentials
  or session tokens — sign-in to a Claude account must complete through Anthropic's own flow".
- Legal and compliance: the restriction does not "prevent an end user from signing in to the
  unmodified Claude Code binary with their own Claude subscription".
- [Usage Policy](https://www.anthropic.com/legal/aup), "Do Not Abuse Our Platform": do not use several
  accounts to avoid detection or get around guardrails, or another account to get around a ban.
- Authentication docs: "To stay signed in to multiple accounts at once, such as work and personal
  accounts, give each account its own configuration directory."
- GitHub Actions docs: a `CLAUDE_CODE_OAUTH_TOKEN` from `claude setup-token` works on Pro, Max,
  Ultra, Team and Enterprise plans. For a secret shared across repositories the docs say to use an
  API key and to avoid an OAuth token, because it is tied to one person's subscription.
- No term in these sources limits how many subscriptions one person may hold, and none names
  usage-limit or rate-limit circumvention.

#### Operator checklist

- [ ] Every account in the roster belongs to you and is paid by you. Never share, lend or pool
  accounts or credentials: [Consumer Terms §2](https://www.anthropic.com/legal/consumer-terms).
- [ ] Keep Team and Enterprise seats out of the roster; the tool refuses them
  ([`SubscriptionTierPolicy.cs`](src/ClaudeCodeAccountRotation.Core/Accounts/SubscriptionTierPolicy.cs)), and
  they fall under the [Commercial Terms](https://www.anthropic.com/legal/commercial-terms).
- [ ] Use only the unmodified `claude` binary for model requests, with no proxy and no third-party
  harness on subscription credentials: the
  [legal page](https://code.claude.com/docs/en/legal-and-compliance) allows signing in to "the
  unmodified Claude Code binary".
- [ ] Sign in through Claude Code's own login flow (`claude auth login`), never by pasting tokens
  taken from somewhere else: sign-in "must complete through Anthropic's own flow"
  ([legal page](https://code.claude.com/docs/en/legal-and-compliance)).
- [ ] Leave proactive rotation and scheduled refresh off unless you have reviewed the
  [Posture](#posture) trade-offs and your account terms. Choose just one leader for remote
  automation. Use `switch --dry-run` to inspect a selection before making a change.
- [ ] Keep the tool's own User-Agent and never imitate Claude Code's: Anthropic has banned tools
  that spoofed the Claude Code client ([public report](https://x.com/trq212/status/2009689809875591565)).
- [ ] Read usage only inside the read budget the [Posture](#posture) read bullet sets. The usage
  endpoint is undocumented.
- [ ] CI: role secrets are organization secrets visible to all of the organization's repositories,
  on purpose ([Assigning accounts to CI roles](#assigning-accounts-to-ci-roles)). Re-read the
  [GitHub Actions docs](https://code.claude.com/docs/en/github-actions), which advise an API key for
  a secret shared across repositories.
- [ ] Use Claude only from a [supported country or region](https://www.anthropic.com/legal/supported-regions),
  and avoid VPN exits that change your region: account creation from an unsupported location is a
  listed [suspension reason](https://support.claude.com/en/articles/8241253-safeguards-warnings-and-appeals).
- [ ] On the 1st of each month, confirm on every account that Console Billing auto-reload
  (`platform.claude.com/settings/billing`) and `claude.ai` extra usage (`Settings > Usage`) remain
  **off**, and record one dated line per account (`YYYY-MM-DD <account email> auto-reload off,
  extra usage off`) in your personal rotation record or in that account's **Notes** field:
  auto-reload triggers on your purchased balance even while included credits remain
  ([API credits for subscribers](https://platform.claude.com/docs/en/about-claude/api-credits-for-subscribers)),
  and no API reads Console auto-reload.
- [ ] Re-check the sources table whenever Anthropic announces a terms, limits or enforcement
  change, and at least once a quarter, then update the "Last reviewed" date above.

#### How this tool compares

| Behavior | Does it? | Where |
| --- | --- | --- |
| Model inference outside `claude` | No | [Posture](#posture), first bullet |
| Proxy between `claude` and Anthropic | No | [Posture](#posture), first bullet |
| Scheduled reads | Off by default. Local rotation checks stale online sides. CI active refresh checks CI holders | [ActiveUsageRefreshLoop.cs](src/ClaudeCodeAccountRotation.App/Quota/ActiveUsageRefreshLoop.cs) |
| Proactive rotation | Off by default. Local and remote sides use disjoint spares and a per-side cooldown. CI has a separate opt-in overlap fallback. The CI key credit-stop schedule remains independent | [LocalAutoRotator.cs](src/ClaudeCodeAccountRotation.App/Switching/LocalAutoRotator.cs), [CiFailoverRunner.cs](src/ClaudeCodeAccountRotation.App/Accounts/CiFailoverRunner.cs) |
| Refreshes a parked token | During a requested read or switch, an opted-in switch, or a scheduled read of a CI role holder. Idle spares receive no scheduled refresh | [QuotaRefresh.cs](src/ClaudeCodeAccountRotation.App/Quota/QuotaRefresh.cs), [OAuthRefreshLock.cs](src/ClaudeCodeAccountRotation.App/Adapters/FileSystem/OAuthRefreshLock.cs) |
| Usage reads | Statusline observations are passive. Active reads use the existing one-minute per-account budget and respect rate-limit lockouts | [RefreshBudget.cs](src/ClaudeCodeAccountRotation.Core/Quota/RefreshBudget.cs) |
| Usage alerts | Informational by default. Automation uses separate thresholds for the two windows | [Usage alerts](#usage-alerts) |
| User-Agent | Its own on every Anthropic request; GitHub reads and writes go through `gh`, with gh's own | [`AnthropicEndpoints.cs`](src/ClaudeCodeAccountRotation.App/Adapters/Http/AnthropicEndpoints.cs), [`GhProcess.cs`](src/ClaudeCodeAccountRotation.App/Adapters/Process/GhProcess.cs) |
| Admin API reads | Only on Check API key, with a stored Admin key: the organization's key list, metadata only, never a model call | [Posture](#posture); [`AnthropicAdminKeysClient.cs`](src/ClaudeCodeAccountRotation.App/Adapters/Http/AnthropicAdminKeysClient.cs) |
| OAuth `client_id` for parked refreshes | Claude Code's public one | [Posture](#posture); [`AnthropicEndpoints.cs`](src/ClaudeCodeAccountRotation.App/Adapters/Http/AnthropicEndpoints.cs) |
| CI tokens | Only on a click: the unmodified `claude setup-token` makes the token, you sign in on Anthropic's page and paste the code, and the token goes from the CLI's output to the OS store and `gh secret set`, never to a file, a log, or the page | [Assigning accounts to CI roles](#assigning-accounts-to-ci-roles); [`ClaudeCliSetupTokenRunner.cs`](src/ClaudeCodeAccountRotation.App/Accounts/ClaudeCliSetupTokenRunner.cs) |
| Console API keys | Kept only in the OS store, per machine; read only to hand to `gh secret set` on its standard input | [Posture](#posture); [`ApiKeyEndpoints.cs`](src/ClaudeCodeAccountRotation.App/Endpoints/ApiKeyEndpoints.cs) |
| GitHub reads | On a click, on a CI smart rotation, or on the timer of the opt-in `apiKeyAutoRotation` (off by default), through `gh api`: the lane catalog, secret names, dates and visibility, never a secret's value, the kill switches' values, for `apiKeyAutoRotation`, `key-credit-stop-*` artifacts, and, after a smart rotation, recent failed Actions runs with their artifacts, jobs and annotations; on a kill switch's Stop or Start, its visibility first and the switch read back after; the limit-stop check reads nothing from GitHub | [Posture](#posture); [`GhApiReader.cs`](src/ClaudeCodeAccountRotation.App/Adapters/Process/GhApiReader.cs) |

Three points are gray:

- Consumer Terms §3, quoted above, forbids automated access without an API key unless Anthropic
  permits it. No source above permits or names a tool that reads usage or refreshes logins.
- The usage endpoint is undocumented. No Anthropic statement allows or forbids reading it. Only
  parked accounts, and a live read the binary could not answer, use it.
- The [legal page](https://code.claude.com/docs/en/legal-and-compliance) says "developers may not
  collect, store, or intermediate Claude.ai credentials or session tokens". The tool stores and
  moves your own tokens between your own folders, and refreshes parked ones with Claude Code's
  `client_id`, which no source above names. The closest rule is on the log-in page, which prohibits
  "third-party tools that misrepresent their identity to Anthropic's servers". The legal page's rule
  is about offering Claude to others, which this tool does not do. Neither names your own credentials.

#### Known enforcement (public reports)

- Anthropic confirmed in January 2026 that it banned use of third-party tools that spoofed the
  Claude Code client: <https://x.com/trq212/status/2009689809875591565>.
- Account creation from an unsupported location is a listed reason for suspension:
  [safeguards warnings and appeals](https://support.claude.com/en/articles/8241253-safeguards-warnings-and-appeals).

#### Claude Desktop is out of scope

Last checked: 2026-10-06.

The tool switches the Claude Code CLI only. A switch leaves the Claude Desktop app, including its
Code tab, on whatever account it last signed in to. To change Desktop's account, sign out and back
in from Desktop itself.

What Desktop does:

- **It has its own login, not the CLI's.** The authentication docs say "Claude Desktop and cloud
  sessions do not call `apiKeyHelper` or read these environment variables: they use OAuth"
  ([authentication](https://code.claude.com/docs/en/authentication)). Desktop and the CLI share
  settings, MCP servers and `CLAUDE.md`, and the docs list no shared login
  ([desktop](https://code.claude.com/docs/en/desktop#coming-from-the-cli)). A request to share the
  CLI's login with Desktop was closed as not planned
  ([anthropics/claude-code#62206](https://github.com/anthropics/claude-code/issues/62206)).
- **Its Code tab counts against Desktop's account.** Desktop's usage ring shows the plan
  usage, which all Claude Code surfaces share
  ([desktop](https://code.claude.com/docs/en/desktop#check-usage)).
- **Anthropic documents one account switch only.** An individual account and a Team or Enterprise
  account on the same email can be switched from the initials menu
  ([log in to your Claude account](https://support.claude.com/en/articles/13189465-log-in-to-your-claude-account)).
  Desktop has no documented counterpart to the CLI's per-account configuration directory.

Community tools take two approaches:

- **Swapping Desktop's files.** These tools save and restore Desktop's stored login while it is
  closed: its cookie file, which holds the claude.ai web session, and the sign-in token entries in
  its `config.json`. Some also decrypt those tokens to read usage on a timer, or switch accounts
  automatically.
- **One data folder per account.** These tools start the official app with Chromium's
  `--user-data-dir` launch option, so each account signs in and refreshes inside its own folder and
  the tool never touches a credential. Anthropic does not document the option for Desktop. An open
  report in its tracker says a sign-in started in a second instance completes in the first one
  ([anthropics/claude-code#98549](https://github.com/anthropics/claude-code/issues/98549)).

Why the tool does neither:

- **Swapping files parks more than the CLI does.** Moving the CLI's credential files is already
  gray (see [How this tool compares](#how-this-tool-compares)). Desktop's cookie is a full claude.ai
  web session, the "Claude.ai credentials or session tokens" the
  [legal page](https://code.claude.com/docs/en/legal-and-compliance) names, and its storage layout
  is undocumented and can change with any Desktop update.
- **A data folder per account rests on an undocumented launch option.** It keeps credentials inside
  the official app, so it is the lower-risk route, but it has no Anthropic statement behind it and
  has open sign-in bugs. It stays out of scope until Anthropic documents it.
- **No public report ties a ban to either approach, and no Anthropic source allows either.** The
  absence of reports is weak evidence: these tools have few users.

## Install

Download the release from
<https://github.com/melodic-software/claude-code-account-rotation/releases/latest>.
The assets are `claude-code-account-rotation-win-x64.exe` (the Windows leader),
`claude-code-account-rotation-linux-x64` and `claude-code-account-rotation-linux-arm64`
(the Linux binaries, including the follower the WSL side runs),
`claude-code-account-rotation-follower-log` (the wrapper the leader starts in its
place), `claude-code-account-rotation-leader-bridge.mjs` ([for MCP clients in WSL](#automation-api-cli-mcp-and-observability)),
`SHA256SUMS`, and `config.template.json` (the template the executable embeds).

Check each binary against the digest `SHA256SUMS` lists for it. A release download does not keep
the executable bit, so on Linux run `chmod +x` on the matching Linux binary
(`claude-code-account-rotation-linux-x64` or `claude-code-account-rotation-linux-arm64`) and
`claude-code-account-rotation-follower-log` before the first run. Place the executable on `PATH`,
or make a shortcut to it, and run it once.

A missing `config.json` is written on that first run from the embedded template. The written file
fills its paths from the user profile. It sits in the app data directory unless `--config` pointed
somewhere else. That directory is `%LOCALAPPDATA%\claude-code-account-rotation` on Windows, and
`claude-code-account-rotation` under the local application data directory (`~/.local/share` unless
`XDG_DATA_HOME` is set) on Linux and macOS.

The process prints `Dashboard:` and the bound URL. The default port is 48211. `--port 0` asks the
operating system for a free port for that launch. Without `--open` no browser opens: open the
printed URL, and paste line 2 of `instance.url` when the page asks for the instance token.

With `--open`, the dashboard opens in the default browser already signed in. If an instance is
already running, `--open` opens that instance's dashboard and exits. Otherwise, on Windows,
`--open` starts the leader as a separate process with no window, waits up to 30 seconds for it
to listen, opens its dashboard, and exits. If it does not come up, `--open` exits non-zero and
says why; run the same command without `--open` to watch it start in the console. On Linux and
macOS, `--open` with no instance running starts the process in the foreground as usual and opens
its own dashboard once it is listening.

The leader `--open` starts has its own hidden console, so closing an ordinary terminal window
does not stop it. A launcher running inside a job object that kills its processes on close still
takes the leader down with it; some IDE terminals and Win32-OpenSSH sessions do that. The
Start-menu shortcut and the logon task are not affected.

Stop the tool with the Stop button in the dashboard's navigation. It stops the WSL side first and
then the leader, letting a rotation in flight finish. While a switch or import
is in progress on either side, or an [Assign roles](#assign-roles) job is still sending
on the leader, it refuses with 409, says why, and keeps the leader running. With more than one
side in `peers[]` it refuses before stopping anything; stop each process with `POST /api/shutdown`
instead. Those refusals are the
only things that block the stop: any other follower answer, or none within 10 s, lets the leader
stop, and the page shows what the follower said. The page cannot start
the tool again: run `claude-code-account-rotation --open`, or on Windows use the Start-menu
shortcut.

When the leader starts, it brings up every side that has `peers[].launch` set. It leaves a side
that is on its own version alone. It starts a side that is not running. A side on another
version is stopped and started again. It moves no account. If a side cannot be brought up, the
leader logs why and keeps running, and the side reads offline, incompatible, or `Version drift`.
`POST /api/sides/wsl/start` on the leader tries again, as does the page's Start WSL button, which
appears while the side is not online. [Upgrade](#upgrade) says how this lets
either side be installed first.

Scripts use routes. `POST /api/shutdown` stops the process it is sent to. A leader that stops this way also
ends the follower it started, but not one that was already running when the leader came up. `POST /api/stop`
on the leader is the Stop button: send it in place of `/api/shutdown` below to stop both sides either way.
Both answer 409 while a switch or import is in progress, and on the leader while an Assign roles job is
still sending:

```powershell
$instance = Get-Content "$env:LOCALAPPDATA\claude-code-account-rotation\instance.url"
Invoke-RestMethod -Method Post -Uri "$($instance[0])/api/shutdown" `
  -Headers @{ Authorization = "Bearer $($instance[1])"; 'X-Claude-Code-Account-Rotation' = '1' }
```

`Stop-Process -Name claude-code-account-rotation` or Task Manager is a last resort: a hard kill
skips that drain, and a token refresh cut off mid-write can leave an account's rotated
credentials stranded. The follower keeps running after a hard kill or crash of the leader.

If a row says it is not on the roster, click Adopt. Adopt is only offered for the live account, and
only an admitted tier (Max or Ultra by default) can join. Otherwise use Add an account, then Sign in
on the row that needs a login. For switching, `profilesRoot` is the only setting you may need to
edit in `config.json`; restart the tool after editing it.

## Rate-limit stop hook

When a session stops on a usage limit, Claude Code waits for the reset. The optional hook
`hooks/rate-limit-stop.sh` tells the running dashboard, which reads the live account's usage once
(at most once a minute per account). When a side's account is at 100% of its 5-hour or 7-day
window, or of a model's weekly window such as Fable's, the dashboard shows a "switch now" prompt
naming the first usable account in its order whose usage was read in the last 30 minutes. An
account at its Fable weekly limit is never named, because the tool cannot know which model a
session will run; you can still switch to it by hand. When every usable account's figures are
older than that, the prompt names none: it says which account is unverified and how old its
figures are, and offers Refresh usage. Nothing switches until you click it.

Install it on the side the leader runs on. The follower has no hook route, and the hook reads only
the account the leader's side is logged in as. For an account the other side holds, Refresh usage
asks that side to read it with its own access token, and its card also shows that side's
statusline figures.

1. Save `hooks/rate-limit-stop.sh` from the release tag you run, and on Linux run `chmod +x` on it.
   It needs `bash` and `curl`. On Windows, Git Bash is required: without it Claude Code runs
   hooks in PowerShell, where `bash` can resolve to WSL's `bash.exe` and the hook does nothing.
2. Add the hook to `~/.claude/settings.json`, with the path where you saved the script
   (Claude Code 2.1.78 or later):

   ```json
   {
     "hooks": {
       "StopFailure": [
         {
           "matcher": "rate_limit",
           "hooks": [{ "type": "command", "command": "bash /path/to/rate-limit-stop.sh", "timeout": 10 }]
         }
       ]
     }
   }
   ```

The script reads `instance.url` from the default app data directory and exits quietly when the
app is not running. It posts to `POST /api/hooks/rate-limit` with the headers `POST /api/shutdown`
takes. It answers 202 when a read started, or 409 with one of these `refusal` values:
`NoLiveAccount` (no account is logged in on this side), `RateLimited` (the account was read inside
the last minute, or the usage endpoint's lockout is still running), or `RefreshInProgress` (a
refresh is already running).

## Usage alerts

An account that backs a CI role spends its windows on CI runs as well as on your sessions, often
while nobody is watching its card. Scheduled reads are optional. A window that has reset
shows no figure until the next observation. `claude-code-account-rotation --read-ci-usage` asks the
running instance to read every such account at once (`POST /api/refresh/ci-roles?wait=true`, with the headers
`POST /api/shutdown` takes), for example when a CI run reports its subscription is warning. It is
the same refresh pass the page starts, under the same once-a-minute budget and lockouts; an account
the WSL side holds is read there. The instance answers when the pass ends, and the command prints
one line per account backing a CI role: its index in `roster.json`'s `accounts`, its role prefixes,
how its read went, and each window's percent and reset time (UTC), as its card shows them:

```text
#  Roles               Read  Usage
1  AUTOMATIONS,REVIEW  read  5-hour 42% resets 2026-10-27 14:30Z, 7-day 61% resets 2026-10-30 09:00Z, Fable 18% resets 2026-10-30 09:00Z
```

It prints no e-mail address unless `--emails` is added, which adds that column. `--all-accounts`
prints every roster account, not only the CI-role ones (`all=true` on the route); only the CI-role
accounts are read, and the rest show their last figures, with `-` for their roles. It exits
non-zero with the reason when nothing is running, the read is refused, the pass has not ended
after 3 minutes (it keeps running, and the dashboard shows it land), or it runs on the follower,
which has no refresh route: run it with the leader's executable. Without `?wait=true` the route
answers 202 at once.

When one of those accounts reaches the warning threshold of its 5-hour window, its 7-day window,
or a model's weekly window (such as Fable's), a line above the cards says so; from the critical
threshold the line is red. The 5-hour window warns at 50% and is critical at 75%, since a busy CI
account can climb about 22 points in 15 minutes; the 7-day and model windows warn
at 70% and are critical at 90%. The thresholds are set in
[`UsageAlerts.cs`](src/ClaudeCodeAccountRotation.Core/Routing/UsageAlerts.cs). Each threshold also
raises one desktop notification per window: it names the account, the CI roles it backs, and the
best spare, the other roster account with the most headroom (the lowest figure across its open
windows; a paused, unread or spent account is never named). A window fires again only after it
resets. Which thresholds have fired is kept in `alert-latch.json` under the app data directory, so
a restart does not repeat them. On Windows the notification is a toast shown through Windows
PowerShell under its own Start entry, since a desktop app's toast needs a Start shortcut's
AppUserModelID; on Linux it is `notify-send` when that is on PATH. A notification that cannot be
shown is logged, and the line on the page still shows.

When the best spare has a CI token stored on this machine, the account's first alert line carries
a Move button (for example `Move Issue lane`) for each role whose token half the account holds. A
click runs [Assign to role](#assign-to-role) on the spare for that role with `halves` set to
`token`: the alerted windows are the subscription's, which the CI token spends, and a key half would
need the cost questions. The click is the approval, so it does not ask the limit-stop question; the
alert line already names the figure. The spare is picked again from the figures the cards show on
every dashboard poll, so a spare paused since the pass is not offered. With no spare, or a spare
with no stored CI token, the line has no button.

Each CI-role account's 7-day meter carries a tick at each threshold. Generate CI token in that
account's inspector opens with its roles already ticked, which re-issues its token. To move a role
off the account instead, open Generate CI token on the account that is to take it.

The alerts are computed at the end of a full refresh pass (page open, Refresh) and of each
CI-role pass, which only `--read-ci-usage` starts. The 10-second poll only shows the last result and its time, and a card's own
Refresh usage leaves the alerts as they were. They use the figures the cards show, so a window
that has reset since it was read raises nothing. Alert buttons still require a click.
[Proactive rotation](#proactive-rotation) acts independently
on usage events when enabled.

## Remote Control after a switch

A Remote Control session belongs to the account signed in when it started, and Claude Code stops
it once that account changes; nothing restarts it
([docs](https://code.claude.com/docs/en/errors#remote-control-stopped-because-the-signed-in-account-changed)).
So when you click Switch for the Windows side and the scheduled task named by `remoteControlTask`
(default `claude-remote-control`) is running, the dashboard first asks:
"Switch to X? Remote Control restarts under X; live Remote Control sessions on this machine drop
and reopen in X's Claude app." After the switch, and once `claude auth status` reports the new
account, the tool restarts the task:

1. It records the task's process tree: the process whose command line carries the task action's
   arguments, and everything under it (`conhost.exe`, `pwsh.exe`, then the `claude.exe` server).
   A `claude remote-control` you started in a terminal is not under that process and is not
   touched while the terminal runs. A `claude.exe` with exactly the task's `remote-control`
   arguments whose parent has exited is taken for the task's server left behind and is recorded
   too, even if a terminal you have since closed started it; one whose parent is still running
   is not.
2. It ends the task. That ends only the root process, so it then ends the recorded processes
   still running, `claude.exe` first. A task that had already stopped is not ended, but a server
   it left behind still is.
3. It waits up to 15 seconds for the task to stop, then runs it again.

- A task that was not running is left alone, and the switch asks nothing, unless a server it
  left behind (as in step 1) is still running: then the switch asks, ends that server, and runs
  the task. When the page cannot
  read the task's state, it still asks, as a condition. The state comes from
  `Get-ScheduledTask`, whose state is a number, so it reads the same in every display language.
- A task whose state could not be read before the switch is restarted only if its processes are
  found; one found stopped is not started, and the result says so.
- A second switch sent while the first one's restart is running is refused (`MutationInProgress`).
- A switch of the WSL side, and any switch on Linux, restarts nothing.
- The task runs with its own environment, not the tool's. When `stateFilePath` in `config.json` is
  inside `liveConfigDirectory`, even if that folder is `~/.claude`, set `CLAUDE_CONFIG_DIR` to the
  full path of `liveConfigDirectory` inside the task's own command, before
  `claude remote-control` (in PowerShell, `$env:CLAUDE_CONFIG_DIR='<full path>'; claude remote-control`),
  then restart the task. When `stateFilePath` is `~/.claude.json`, leave the variable unset there.
  Otherwise the result can say Remote Control restarted under X while it uses another folder's account.
- A restart that fails never fails the switch. A process that cannot be ended stops the restart
  before the task runs again, so two servers never run. The leader's log records each restart,
  each server ended after its parent exited, and why a restart failed. A running task whose processes cannot be
  identified is neither ended nor run. The result says why and what to run by
  hand: `Stop-ScheduledTask claude-remote-control`, end the `claude.exe` running `remote-control`
  that it leaves behind, then `Start-ScheduledTask claude-remote-control`.
- `remoteControlTask` names a task in the Task Scheduler root folder; a path or a wildcard
  (`\ / * ? [ ]`) is refused at startup.
- Set `remoteControlTask` to `null` or `""` in `config.json` to turn this off. A file without the
  key uses the default.

## Reading the dashboard from scripts

`GET /api/dashboard`, sent with `Authorization: Bearer` and the token on the second line of
`instance.url`, returns more than the page needs. Only these fields are supported for scripts;
a change to any of them is a breaking change in the CHANGELOG. Everything else may change
without notice.

- `accounts[]`, in the server's order: grouped `usable`, then `model-limited`, then `limited`,
  then `exhausted`, then `unread`, then `paused`. Within a group, accounts sort by `nextResetAt` (the weekly reset for a
  usable account), earliest first, with an undated one after every dated one, then by e-mail.
  The order and filter the page shows are kept in the browser and never change this array.
- `accounts[].email`.
- `accounts[].standing`: `usable`, `model-limited` (a model's weekly window, such as Fable's, is at
  100% and the 5-hour and 7-day are not; `nextResetAt` is that window's reset and
  `accounts[].limitedModel` names it), `limited` (the 5-hour window is at 100% and the 7-day is not;
  `nextResetAt` is the 5-hour reset), `exhausted` (the 7-day window is at 100%), `unread`, or
  `paused`.
- `accounts[].nextResetAt`: when the account frees up (ISO 8601), or null when there is no wait
  or none that can be dated.
- `accounts[].usage.limits[]` where `kind` is `session` (5-hour) or `weekly_all` (7-day):
  `percent` (null when unknown or the window has reset since the read) and `resetsAt`.
  `notApplicable` is true on the `session` row when the account's newest usage read since the
  dashboard started lists no 5-hour window and nothing newer carries one (an Ultra plan has none);
  `known` is then false. A read restored from the usage cache never sets it.
- `accounts[].isLive`: true for the account this side is logged in as.
- `accounts[].slot`: where the account's pair is when the store is shared with another side:
  `held-here`, `held-elsewhere`, `parked` (in the store, free for any side to take), `in-transit`
  (a hand-off between the store and a side has not settled), or `never-logged-in` (the store has no
  pair and no record of a side that holds one: nobody logged in yet, or the account was removed);
  null when the store is not shared.

Which side holds a `held-elsewhere` account comes from `GET /api/sides`, sent the same way. It
returns one entry per configured side (an empty list when none is). Supported fields:

- `[].side`: the side's name, for example `wsl`.
- `[].online`: whether that side answered.
- `[].liveAccount`: the account that side is logged in as, or null when it holds none. It is also
  null when the side did not answer, and that side may then still hold an account.

## Assigning accounts to CI roles

GitHub Actions lanes run Claude Code on a [CI role](GLOSSARY.md#ci-role)'s secrets. A role is a prefix plus its
organization: its token secret is `<PREFIX>_CLAUDE_CODE_OAUTH_TOKEN` and its key secret
`<PREFIX>_CLAUDE_API_KEY`. The bare `CLAUDE_CODE_OAUTH_TOKEN` is the `legacy (review lanes)` role,
with a token secret only, and any other name the roster kept from an earlier release is a role
with a token secret only. A role is keyed (its key half is written and pushed) as the lane
catalog says, below; with no catalog configured, roles fail closed as token-only unless
`tokenOnlyRolePrefixes` is explicitly configured in `config.json` (an empty array `[]` opts into
treating all prefixed roles as keyed without a catalog, while listing prefixes marks those roles
token-only). The lane launcher spends a role's API key first and falls back to its token. An
organization role's new secrets are created visible to all repositories, on purpose; existing ones
keep their visibility.

The tool never writes a secret to one repository, whatever its name, and no option or setting
changes that: every secret it sets is a CI credential, set on an organization. A role in a
repository that an earlier release recorded is still read and shown; Generate CI token refuses it
and Push API key skips it.

The lane catalog is a JSON file in a repository, named in `config.json` as
`"laneCatalog": {"repository": "owner/name", "path": ".github/lane-funding.json", "ref": "main"}`
(`ref` is optional and defaults to the repository's default branch; absent or null means no
catalog). It lists the organization and each role's `secretPrefix`, `tokenSecret`, `keySecret`,
`keyed` flag and lanes, each lane with the `currentSecrets` it reads today. A role is keyed when
the catalog says `"keyed": true`, or when any lane in the catalog still lists its key secret in
`currentSecrets`, so a key a lane reads keeps being refreshed until that lane moves off it. The
tool reads the catalog with one `gh api` call, through the contents API, on Load lane catalog in
the Generate CI token panel, or when a write that needs it (Generate CI token, Assign, Push API
key, unattended key rotation) finds none held or the held one read more than 10 minutes ago. With
a catalog read, the panel lists its roles and hides the free-text row. When such a re-read fails,
the last catalog read stays in charge of writes that send a token alone, and every write that
sends an API key half refuses with the reason until a read succeeds; the page says which catalog
it is using and why the re-read failed. With no catalog ever read, a failed read refuses every
write rather than guessing which roles are keyed. `GET /api/lane-catalog` returns what is held,
with no read; `POST /api/lane-catalog/refresh` reads it again.

One account backs each role half, and an account can back several roles. Both halves normally
come from the same account: the token from that account's `claude setup-token`, the key from that
account's Console API key, which you paste once per machine with Set API key and which stays in
the OS store (see [Posture](#posture)); when one half fails to send, the role is split (below). A
row shows one `CI · N roles` chip, and the account's inspector shows one badge per role, such as
`automations · token+key` (hover it for the secret names and dates). A token badge warns in the last
30 days of the token's one year and says when it has expired, and the page lists, per expiry date,
which roles fall back to their API key only (any account holds the key half) and which stop. CI
draws on that account's 5-hour and 7-day limits alongside your interactive sessions on it.

Prerequisite: the GitHub CLI (`gh`) on PATH, signed in (`gh auth login`) as someone who may write
those secrets (`admin:org` for organization secrets). The tool checks this before a token is made.

1. Pick the account with the most 7-day headroom and select its row to open its inspector. If any
   role you will pick has a key half, store the account's Console API key first (Set API key).
   Before you make the key, turn the account's auto-reload (Console) and extra usage (claude.ai)
   off. Open Console, in that panel, opens the Console's API keys page in the account's mapped
   browser profile, so you create the key signed in as that account; name it `github-actions` (the
   Set Admin key panel opens the Admin keys page). The panel lists the keyed roles, the catalog's
   when one is read, each with the account that sets its key now. Tick the roles the key is to back,
   answer Auto-reload and Extra usage, paste the key, and choose Save and send. The key is stored
   and sent to each ticked role's key secret, and that key half moves off the account that set it
   before, after the limit-stop check below. With a key already stored, the button reads API key and
   roles, and leaving the field blank sends the stored one (Push API key). With no role ticked, Save
   only stores the key.

   The key is sent only when auto-reload and extra usage are both off. When the account's latest
   usage read already confirms extra usage is off, the panel shows that verification instead of
   asking again (and still refuses whenever the read says extra usage is on; turn it off, refresh
   the account's usage, and try again). No API this tool can call reads Console auto-reload, so
   panels that send a key show an auto-reload confirmation, ticked in advance only when you
   confirmed it off before (with that date), and hide the billing check when no key is being sent,
   except that the API key panel always shows it while `apiKeyAutoRotation` is enabled. The roster
   records the day you last confirmed both off.
2. In its inspector, choose Generate CI token. Tick the roles it is to back, and for a keyed role
   answer Auto-reload and Extra usage as above. With a lane catalog
   read, the list holds the catalog's roles, then any other role an account backs. Without one, it
   holds every role an account backs and, after Check roles, every role the organization's
   secrets name; when no role is known yet, the panel offers Check roles itself and redraws the
   list from what it finds, and to create a role you type its prefix and organization, and the
   page asks before it creates the secrets. Choose Start sign-in: the button names the browser and profile it opens, or says
   you will get a link when no browser is mapped.
3. Anthropic's sign-in page opens in the account's mapped browser profile, with the account's
   address in its email box when the profile is signed out. Sign in as that account, then paste
   the code it shows into the card and choose Submit code.
4. The tool sets each role's token secret from the new token, then its key secret from the stored
   key, one at a time and at least a second apart. Before any token is made it reads who may see
   each existing secret and passes that back (`--visibility all`, `private`, or `--repos` with the
   selected repositories), since `gh secret set` otherwise makes a secret private; a new secret is
   visible to all repositories. Each half set from this account is taken off the account that
   backed it.

The token is kept in the OS store beside the key, so Assign to role can send it again. Neither is
shown, logged, written to a file, or passed as an argument. When `gh` refuses every write the token
is still kept, and the message says to send it with Assign to role. Any other failure before a
token exists (a rejected code, or a CLI release whose screen the tool cannot read) ends the session
without storing anything, and the message gives the manual commands. A CLI that shows no token
within 30 seconds of Submit code ends the session then, and the message quotes the last rows of its
screen with the code and anything token-shaped replaced by `[redacted]`. The manual commands are:
`claude setup-token`, then `gh secret set <name> --org <org>`
with the secret's current visibility (`--visibility all`, `--visibility private`, or `--repos a,b`
for selected repositories). When some halves are set and others are not, the roster records the
halves that were set and the message names each one that was not. A role whose token was set but
whose key failed, or whose key was set but whose token failed, is `split` (token from one account,
key from another): the account that set the half that failed keeps it, and both cards say `split`
and name both accounts until that half is re-sent. Every claim moves only the halves it sets. Push
API key (API key and roles in the inspector, with the field left blank) sends the stored key to the
key secret of the roles you tick, with no sign-in. Use it after replacing a Console key too. The
first rate-limit answer from GitHub stops every write after it, and nothing retries it.

The same start is `POST /api/accounts/{email}/ci-token` with `{"roles":[{"prefix":"PR_VERIFY",
"organization":"octo"}],"costSettings":{"autoReload":"off","extraUsage":"off"}}` (`tokenSecret`
in place of `prefix` for a token-only role, which needs no `costSettings`). The 2.1.0
body, one `secretName` with its organization, `visibility` and `repositories`, still works: it
writes the token half only, to that one secret, and refuses a repository. With an organization and no `visibility`, it keeps the visibility the secret has;
a secret that does not exist yet is created visible to all repositories when its name ends in
`CLAUDE_CODE_OAUTH_TOKEN` (a role's), and private otherwise, as gh's default made it.
Push is `POST /api/accounts/{email}/api-key/push` with the same `costSettings` and an optional
`roles` list in the same shape: keyed roles only, and only roles the catalog lists when one is
configured. With no `roles`, it sends the key to every keyed role the account backs.

### Assign roles

Assign roles, in the navigation, is a view that moves several roles at once from the tokens and
keys this machine holds (see [Assign to role](#assign-to-role)). Its table lists the roles the
Assign to role panel lists, grouped into roles that take a token and a key and roles that take a
token only, with columns Role, Current holder, Move to and Send. Move to starts at Keep current.
Send, on a keyed role only, picks Token + key (the default), Token only or Key only; a token-only
role always sends its token. Fill every row, above the table, sets every row's Move to and Send
when you press Fill rows; with Key only it leaves the token-only roles as they are. A row counts as changed when it names an account that does not
already hold every half its Send includes, and only changed rows are sent, each with the halves
its Send names. A changed row whose account has not stored a half its Send includes (a CI token,
or an API key) on this machine says which is missing under its Move to, and Apply stays off until you pick another
account, another Send, or store it. The cost questions are asked once per account that sends a
key. The limit-stop check below covers every account a changed row takes a role off. The footer
counts the changed rows by what each sends. Below a narrow width each row shows as a card.

Apply checks every row before anything is sent: the first refusal answers for the whole change,
shown in the panel, and nothing is sent. Once every row passes, the tool sends one secret at a
time in the background, and each row shows its state as it goes: pending, sending, sent, failed,
or not sent, with what was set and what was not. A failed row does not stop the rest, except a
rate limit, or a row the roster cannot record, which leaves every later row not sent. Switching
to another view does not stop the sends. Leaving the page
stops the page watching them, not the sends. The Stop button and `/api/shutdown` refuse while a job is
still sending. Once a stop has passed that check, a new Assign roles request is refused with 409
`Stopping` and nothing is sent; if the stop is then refused, Assign roles works again.

The route is `POST /api/assign` with
`{"rows":[{"account":"you@example.com","role":{"prefix":"PR_VERIFY","organization":"octo"},"halves":"both"}],"costSettings":{"you@example.com":{"autoReload":"off","extraUsage":"off"}}}`.
Each row's `role` and `halves` take the shapes [Assign to role](#assign-to-role)'s route takes,
and a role named in more than one row is refused with 400. `costSettings` holds one answer per
account whose row sends a key, keyed by its address. Every refusal answers before anything is
sent, with the same status and body as that route. A role that a job or an Assign to role is still
sending to refuses this route and Assign to role's with 409 `RoleBusy`, naming the role, before
anything is sent. A request that passes answers 202, with
`Location: /api/assign/{id}` and `{"id","rows"}`, every row `pending`.
`GET /api/assign/{id}` returns `{"id","done","rows":[{"account","role","state","message"}],"failedRows"}`:
`done` is true once no row is pending or sending; `state` is `pending`, `sending`, `sent`,
`failed` or `notSent`; `message` is empty until the row finishes; and `failedRows` counts the
rows that failed or were not sent. Jobs are kept in memory only, and a job is dropped 10 minutes
after it is done, after which the route answers 404.

### Assign to role

Each account's token and key are stored once, then sent to any role with one action. The card says
which halves this machine holds for the account (`CI token`, `API key`) and which roles it backs.

- **Store CI token** in the inspector pastes a `claude setup-token` token (`sk-ant-oat01-...`) made
  by hand; Generate CI token keeps the one it makes. **Delete CI token** removes it from the store.
  Removing the account deletes it too.
- **Assign to role** in the inspector sends the stored token, the stored key, or both, to one
  role's secrets, keeping each secret's visibility, and moves those halves to this account. It
  refuses before any write when a half asked for is not stored, when a key is asked for a role
  whose lanes read none, or when the cost questions are not answered off for a key. The panel
  sends its one row through Assign roles' route and shows the row's state as it goes. The token half
  is dated by the day the token was stored, so its expiry runs from when it was made; a pasted
  token is dated by the day of the paste.
- Beyond the catalog's roles, the targets include each secret `extraTokenSecrets` names in the
  catalog's organization, token only. By default these are `CLAUDE_CODE_OAUTH_TOKEN`, the shared
  review token other repositories read, and `FALLBACK_CLAUDE_CODE_OAUTH_TOKEN`, the central
  fallback. Set the key in `config.json` to change them, or to `[]` for none.

The routes are `PUT /api/accounts/{email}/ci-token-value` with `{"token":"..."}`, `DELETE` on the
same path, and `POST /api/accounts/{email}/assign` with `{"role":{"prefix":"PR_VERIFY",
"organization":"octo"},"halves":"both","costSettings":{"autoReload":"off","extraUsage":"off"}}`
(`halves` is `token`, `key` or `both`; `tokenSecret` in place of `prefix` for a token-only role).
That route waits for its writes and answers with the result; `POST /api/assign`, under
[Assign roles](#assign-roles), sends the same row in the background.

`claude setup-token` draws its screen only when its input is a terminal, so the tool runs it
under one: a pseudoconsole (ConPTY, Windows 10 1809 or later) on Windows, and a POSIX
pseudo-terminal on Linux. On macOS the action refuses and you run the commands by hand. The
terminal is 1,000 columns wide, so nothing on it wraps. The tool reads only two things from that
screen: the sign-in URL, which must be whole (with its `code_challenge` and `state`), and the
token, matched by its `sk-ant-oat01-` prefix. Exactly one token must appear, standing alone on
its row. CI runs the real CLI under that host on both Windows and Linux, so a release that
changes either one fails a check.

Check roles, at the bottom of the Assign roles view, lists the Actions secrets of every organization
a role on the roster names, and of one you type, with `gh api` (the `admin:org` scope reads them).
It lists each role the secret names imply, with the account that backs it, and judges each half the
roster records: `ok`; `changed outside the tool` when GitHub's `updated_at` is more than 2 minutes
after the tool's write, or, for a half recorded with a date only, on a later day in this machine's
time zone, where the tool records those dates; `unknown` for such a half updated that same day, or
one GitHub lists as older than the tool's write or with no readable time; and `missing` when the
secret is gone. A role whose secrets exist but that no account backs is `unclaimed`; Edit's
"Repair a role record" then offers each unclaimed token to record on a card. It reads only on
that click, and the first rate-limit answer ends the check with no retry.

With a lane catalog read, the same click removes a retired role from the roster: one in the
catalog's organization that the catalog no longer lists, is not in `extraTokenSecrets`, and has
neither its token nor its key secret left in the organization's listing. Both sources must agree,
so a catalog read alone never removes a role, and the check names each role it removed.

The same click reads the canonical lane kill switches from `switches.json`: every switch allowed
at organization scope for each organization it read, and every switch allowed at repository scope
for each repository listed in `laneRepositories` in `config.json` (`["owner/name", ...]`; absent
means none). Fail-closed `*_ENABLED` switches show running when `true` and stopped when `false`;
when GitHub answers 404, organization-scoped fail-closed switches show `stopped`, while
fail-closed switches read at repository scope (such as `AUTOMATION_LANES_REPO_ENABLED`,
`DEPENDABOT_REVIEW_ENABLED`, and repository overrides of `QUEUE_REUSE_ENABLED`) show `not set, or
not visible to this sign-in` as a warning (set `AUTOMATION_LANES_REPO_ENABLED` to `false` to stop
a repository).
Default-on `*_DISABLED` opt-outs and kill switches show running when `false` or absent and
stopped when `true`. Use lowercase `true` or `false`: any other value shows `unexpected value
(<value>)`, as a warning. Each organization switch that exists has a Stop or Start button that asks
first; one with an unexpected value has only Stop. The button then reads the variable's visibility
(and, when it is `selected`, the ids of its repositories), runs `gh api --method PATCH
orgs/<org>/actions/variables/<name> -f value=<true|false> -f visibility=<as read>` (plus
`-F selected_repository_ids[]=<id>` per id), and reads the switch back. GitHub's documentation
marks visibility optional but does not promise an omitted one is kept, so the tool sends back the
visibility it just read. If that read fails, nothing is written. A variable GitHub answers 404
for is reported as not set or not visible to this sign-in, and never created. The repository
switches are read-only, and no repository or environment variable is ever written. The route is
`POST /api/kill-switches` with `{"org", "name", "value"}`; any other name, or a value other than
`true` or `false`, is refused before `gh` runs.

After Push API key, Generate CI token, Assign to role with the key half, or an Assign roles job sets at least one
organization key secret, the tool sets the organization variable `KEY_CREDIT_RESET_AT` to the
current UTC time (`yyyy-MM-ddTHH:mm:ssZ`) the same way: visibility read just before, one PATCH
per organization, nothing written when that read fails, never created. CI's key-credit gate
(ci-workflows `check-key-credit`, input `reset-at`) then drops the key's earlier credit stops, so
the next lane run tries the new key. The mark starts after the writes and runs on its own: the
answer, or the job's `done`, does not wait for it. An absent variable, or a failed read or PATCH,
is logged and the key push still succeeds; when a rate limit stopped the writes, nothing is
marked. A key set by hand with
`gh secret set` writes no stamp, so the lanes wait out the gate's current backoff step, at most
24 hours.

Before Start sign-in, Save and send, Assign, or Apply moves a role off other accounts, the page
checks those accounts' usage from the last dashboard, with no request: the 5-hour and 7-day
figures of each one's last usage read. When one of them is at 90% or more (the
meters' red tier), the panel names the account, the figure and when it resets, with Move anyway
and Cancel; it never blocks the move. An account with no usage read yet is named as not checked. A Console
key's credit stop has no such figure, so the panel says credit stops are not checked. Otherwise
the move starts at once.

To mark an account by hand instead (for a token made outside the tool, or when the tool set the
secret but could not update the roster), open Edit and set "CI token generated on". Optionally
also open "Repair a role record", folded under the role list. It lists each role whose token the
last Check roles found `unclaimed` and no card has recorded since, unticked: GitHub never shows a secret's value, so the tool
cannot tell which account's token a secret holds, and you tick the ones this account's token is
in. You can also set "CI secret name" and "CI secret in" (`owner/repository`, or an
organization) for a secret Check roles did not list. Save then adds every role named, in one
roster write, each with its token set on that date, taking that token half off the account that
backed it before; the other half stays. A key half is never recorded this way. These are the only
roles Edit gives an account, and the whole save is refused (409), recording none, when another
account holds any of those token halves set on a later day, or set through the tool on the same
day: that half is newer than the token you are recording, so run Generate CI token instead.
Untick a role in Edit to take it off this account only. Edit sends the date only when you change
it and names only the roles you untick, so a form opened before another account took a role
cannot take it back. The same writes are `PATCH /api/accounts/{email}`, sent with the headers
`POST /api/shutdown` takes, with
`{"ciTokenGeneratedOn":"yyyy-MM-dd","ciTokenSecret":{"name":"...","repository":"owner/name"}}`
(or `"organization"` in place of `"repository"`) to add one role, `"ciTokenSecrets":[...]`, a
list of the same objects, to add several (a role named twice is refused with 400), and with
`"removeCiRoles":[{"prefix":"AUTOMATIONS","organization":"octo"}]` (`tokenSecret` in place of
`prefix` for a token-only role, `repository` in place of `organization`) to take roles off. The
older `"ciRoles"`, the account's whole list with each half's `tokenSetOn` and `keySetOn`
(`yyyy-MM-dd`) and their instants, can only leave out roles or halves: naming a half the account
does not hold, with the same dates and instants, is refused with 409. A marker set in Edit that
names no secret is a hand marker: hand markers keep replacing each other, so at most one account
carries one, and a role claim never clears one. Clearing the date clears every token half. On an
account that backs a token half, the date is always that of its newest token half, whatever the
request sends, so taking off the newest role lowers it and taking off the last one clears it.

Every change of which account backs a role half is appended to `lane-history.jsonl` under the app
data directory: one JSON line with the time, the role, `token` or `key`, the account and the
previous account (or null), and the route (`assign`, `push`, `edit` or `delete`). It holds names
and dates only, never a secret value, and a line that does not parse is skipped. Once the file
reaches 1 MiB, the next change renames it to `lane-history.jsonl.1` (replacing the one before) and
starts a new file, so the history keeps at most two files and reads cover both.
`GET /api/lane-history?since=<date or ISO time>` returns up to the 200 newest entries (sets
`X-Truncated: true` if truncated; use `limit`/`cursor` to page), and the Accounts view's Role
activity log reads the last 30 days on Load history, naming each role and org or repo.

### Old credentials

The tool sets credentials aside without ever deleting them: `quarantine/` holds second copies of a
[token family](GLOSSARY.md#token-family) and stranded temporaries, `quarantine/superseded/` holds
older families and dead parked logins, and `recovery/stale/` holds recovery files a folder no longer
matched. A file in `quarantine/` outside `superseded/` blocks every switch until it is gone. The
Accounts view's Old credentials cleanup card lists these files and deletes the ones you confirm, but
never while a switch or hand-off journal is open. A `*.credentials.json` directly under `recovery/`
is never listed: it can hold the account's only working token family.

### Opt-in CI API key auto-rotation

To avoid repeated CI `credit-stop` runs when a subscriber account exhausts its monthly Console API
credit, set `"apiKeyAutoRotation": { "enabled": true, "pollIntervalMinutes": 15 }` in `config.json`
(disabled by default; `pollIntervalMinutes` accepts `5`–`1440`) alongside `laneRepositories`.

- **Per-account reset tracking:** Set each account's monthly billing reset day (`1`–`31`,
  `apiCreditResetDay`) in its **Edit** panel. Exhaustion clears on the next occurrence of that day
  plus a 1-day UTC settlement buffer (month-end days clamp to shorter months), or after 31 days when
  unset. The account's inspector also offers **Mark API credit spent** and **Clear API credit
  stop**.
- **Detection and promotion:** Every poll interval (or on demand via `POST /api/key-credit/check`),
  the leader clears accounts past their reset instant, checks non-fork `key-credit-stop-<SECRET>`
  artifacts across `laneRepositories` for active keyed roles, marks any hit account exhausted, and
  rotates every keyed role backed by that account to the next eligible spare, recording `auto-rotate`
  in `lane-history.jsonl` and stamping `KEY_CREDIT_RESET_AT`.
- **Fail-closed zero-billing guard and order:** An account is eligible only when it is not paused,
  has a Console API key stored in the OS store, is not exhausted, has `costSettingsConfirmedOn`
  recorded (also stampable on `PUT /api/accounts/{email}/api-key` when `costSettings` are both off),
  and has a last usage read, however old, that says `extraUsage.isEnabled == false`.
  Eligible accounts rank by soonest upcoming credit reset (dated before undated), then fewest held keyed roles, then email.
- **Zero-pool disable and auto-re-enable:** When zero eligible spares remain and no keyed role still
  has an unexhausted holder, the leader sets `METERED_API_KEYS_ENABLED=false` (preserving visibility)
  and records that organization in `state/api-key-auto-rotation.json`. Once an exhausted account
  resets and becomes eligible again, the leader promotes its key, stamps `KEY_CREDIT_RESET_AT`, and
  sets `METERED_API_KEYS_ENABLED=true`. A `METERED_API_KEYS_ENABLED=false` set manually outside
  auto-rotation (or toggled in **Check roles**) is never overridden. When upgrading from an
  earlier state file whose recorded ownership does not include `METERED_API_KEYS_ENABLED`, the
  loader drops that stale ownership so manual disables stay intact; any organization auto-disabled
  before the upgrade needs a one-time manual `METERED_API_KEYS_ENABLED=true` start after its next
  reset. A desktop notification says so once while the switch is `false`.
- **Unexpected switch values:** Use lowercase `true` or `false` for `METERED_API_KEYS_ENABLED`. For
  any other value the pass reports an error for that organization. The credit check and the zero-pool
  disable still run. The leader does not rotate keys or turn them back on there, and a desktop
  notification appears when a rotation was held back, once until the value is normal again. It also
  gives up its record of an earlier disable, with a notification, and keeps none for a disable made in
  that state. Once the value is correct and credit is available, turn keys back on by hand.
- **Changes during a pass:** The leader reads the switch and its own record again before each key it
  pushes and before it turns the switch on. If one changed or can't be read, it stops there and reports
  it. A disable is recorded as its own only if the switch could be read again, nothing had changed, and
  the record was saved. If that can't be confirmed, the disable is still written, and keys have to be
  turned back on by hand. If the record can't be saved, nothing is written.
- **A disable that fails:** If the leader can't read or write `METERED_API_KEYS_ENABLED`, or can't save
  its record, it tries again on the next check. A desktop notification appears once if that check fails
  too.

## Automation API, CLI, MCP and observability

`--help` lists the commands, `tools/list` of the `mcp` command describes the MCP tools, and
`Endpoints/*.cs` holds the HTTP routes. What those don't say:

- **Finding the leader:** CLI and MCP use the first configured file in this order:
  `CCAR_INSTANCE_FILE`, `leaderInstanceFile` in the config, `<appDataDirectory>/instance.url`.
  Point a follower at its leader's file and keep that file private, because it holds a bearer
  token. A missing or invalid file is an error. Sandbox commands ignore the environment variable.
- **MCP client in WSL:** `node claude-code-account-rotation-leader-bridge.mjs mcp` starts the Windows leader's
  program instead of the local one. It finds the Windows home folder from `leaderInstanceFile` or `mailbox` in
  the follower's config, when they are in their default places, and otherwise starts the local program. While an
  installer replaces the Windows program, a file `upgrade-in-progress` in the leader's app data directory
  delays the start, for at most 3 minutes from the time of that file.
- **Exit codes:** `0` success, `1` runtime or HTTP failure, `2` unknown option or invalid flag.
  Errors and notices go to `stderr`, so `stdout` stays clean for `jq` and JSON-RPC.
- **MCP writes are off by default:** `switch_side` needs `localAutomation.allowMcpLocalSwitch`,
  `smart_rotate_ci` needs `ciAutomation.allowMcpSmartRotate`, and `update_automation_policy` needs
  `localAutomation.allowMcpPolicyUpdates`. That tool changes only thresholds, intervals and cooldowns and
  refuses any other patch whole. A write refused for a missing grant is recorded in the diagnostics.
- **Telemetry leaves the machine only where you send it:** `observability.otlpEndpoint`, or
  `CCAR_OTLP_ENDPOINT` when it is unset. The general `OTEL_EXPORTER_OTLP_ENDPOINT` is ignored.
- **Webhooks:** `ciAutomation.webhookUrl`, or `CCAR_WEBHOOK_URL` when it is unset, receives
  `{ id, type, timestamp, payload }` for the types that `AppEventTypes` in
  [AppEventBus.cs](src/ClaudeCodeAccountRotation.App/Observability/AppEventBus.cs) allows. E-mail
  addresses are hashed unless `observability.hashAccountEmailsInMetrics` is `false`. The URL is never shown.
- Both addresses need `https://` outside loopback and refuse embedded credentials.

### Proactive rotation

Configure one leader for the fleet in **Theme & policy studio**. A [statusline file](#statusline-files) that names its account can start an evaluation without an API call.

- **Local sides (`localAutomation.enabled`):** an open window at or above its exit threshold (by default 88% of the 5-hour and 94% of the 7-day window) can start a switch. `admitFiveHourMaxPercent` and `admitSevenDayMaxPercent` can set a lower ceiling for the spare, so that a switch never lands on an account that is nearly full. A remote side also needs `includeRemotePeers` and an online, unpaused `FullOperator` peer that permits it.
- **Choice of the spare:** the leader takes a parked login in burn order, fresh figures first. Only when no spare has fresh figures does it take the best stale one and refresh it in the background. It never takes an account that is on an online side, backs a CI role with its token, is paused, on hold or canceled, or whose last read failed.
- **CI roles (`ciAutomation`):** a secret write needs `oauthCiAutoRotationEnabled` or `apiKeyAutoRotationEnabled`, and an evaluation on a statusline change needs `statuslineFailoverEnabled`. A window without its own threshold uses `rotateThresholdPercent`. Failover first looks for a spare below both thresholds that no local side holds, that is not paused, on hold or canceled, and whose last read did not fail. With `allowOverlapFallback` it may then take the account with the most headroom below `overlapMaxUsedPercent`, if its highest usage is at least 5 percentage points below that of the current account.
- **Cooldown and alerts:** `localAutomation.cooldownMinutes` applies to each side, and to each role moved by overlap. Switches retry after each cooldown, but an alert (`local_threshold_hit`, `fleet_exhausted`, `local_rotation_failed`) is sent once per window and refusal. A CI alert is sent again only after the refusal, the role assignment or the window changes, or a rotation succeeds.
- **Scheduled reads:** local rotation refreshes online sides without a fresh figure. Only `ciAutomation.activeRefreshEnabled` also reads the accounts of CI roles, which can refresh parked logins. With both on, the shorter `activeRefreshIntervalMinutes` applies. Reads share the manual budget, stop at HTTP 429 and skip paused, on-hold and canceled subscriptions.
- **Previews:** `switch --dry-run` shows what automatic switching would choose. `rotate-ci --dry-run` previews a manual rotation: it ignores automation grants, cooldowns, overlap fallback and `METERED_API_KEYS_ENABLED`, and avoids accounts on online sides unless `--allow-overlap` is set.

#### Statusline files

A Claude Code status line writes `<usageStateDirectory>/instances/<key>/rate-limits.json` in the form of the [schema](docs/schemas/usage-state.schema.json). Any `<key>` works: the reader compares `config_directory` with `liveConfigDirectory`. The directory is the first of `usageStateDirectory` in `config.json`, `$XDG_STATE_HOME/claude-statusline` when that variable is an absolute path (on every OS), and `%LOCALAPPDATA%\claude-statusline\state` on Windows or `~/.local/state/claude-statusline` elsewhere.

The older files `rate-limits/rate-limits.json` and `statusline/rate-limits.json` under `liveConfigDirectory` are still read, and the newest `captured_at` wins. A follower pushes each change of its own files that names an account to the leader.

## Build

Requires the .NET SDK pinned in `global.json`. `lefthook install` sets up the git hooks that the
[standards hook setup](https://github.com/melodic-software/standards/blob/main/components/lefthook/README.md) describes. The
build needs them and Node: it fetches the files that `shared-files.json` records, with the
tool in the checkout that Lefthook keeps. `tsc` extends one of those files, so build or run
`eng/pre-pr-check.sh` once before running `tsc` by hand.

```bash
dotnet restore --locked-mode
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
```

## Releasing

A fix pull request that should ship dates its CHANGELOG heading: `## [x.y.z] - YYYY-MM-DD`.
When that change reaches `main`, the release workflow tags the merge commit `vx.y.z` and publishes
the release in the same run. A push to `main` whose top dated heading already has a published
release publishes nothing. Only the `melodic-release` App may create `v*` tags, so the
workflow creates the release with that App's token, and a tag pushed by hand publishes nothing.
Changes meant for one release go in one pull request, which dates the heading.

## Upgrading from `account-rotation`

The tool was named `account-rotation` until 2026-09-07 and does not migrate that app data directory.
Stop the old executable, then rename the directory once to `claude-code-account-rotation`: it is under
`%LOCALAPPDATA%` on Windows, and under `XDG_DATA_HOME` or `~/.local/share` on Linux and macOS.

## Upgrade

Releases from v1.0.0 on read the files the previous release wrote: there is no migrator and no schema bump. To upgrade, do not edit `config.json`, `roster.json`, or `state/live-owner.json`, and do not copy a template over an existing config. The app never looks for releases; compare `claude-code-account-rotation --version` with [releases/latest](https://github.com/melodic-software/claude-code-account-rotation/releases/latest).

If a tool such as chezmoi installs a pinned release, raise the pin and let that tool download and replace the files. A binary replaced by hand looks to it like a local change, which can stop its next run. On Windows, still stop the leader before the tool runs and start it afterwards, as in step 2, unless the tool does that too.

Install the two sides in either order. Neither install has to wait for the other, and neither has to stop the other side:

1. Download the files for both sides ([Install](#install) names them). Check each binary and `claude-code-account-rotation-follower-log` against `SHA256SUMS`, and replace nothing until they match. The wrapper goes in the same directory as the Linux binary.
2. **Windows:** if a scheduled task starts the leader at logon, disable it first. Stop the leader with `POST /api/shutdown` (see [Install](#install)), replace the `.exe`, start the leader, then enable the task again. A 409 means a switch or import is in flight, or an Assign roles job is still sending, so the leader was left running: try again once it finishes.
3. **WSL:** run `chmod +x` on the downloaded Linux binary and wrapper; neither starts without it. Then, while the follower runs, rename each new file over the old one. Do not copy over the running binary: Linux refuses that with "Text file busy". Leave the follower running.

**Windows first:** a follower that the old leader started stopped with it, and the new leader starts it again, still on the old build. If the follower still runs, the new leader first stops it through that side's own `/api/shutdown`. After the WSL install, the follower exits by itself within about 15 seconds, once no import is in flight, and the leader starts the new build. **WSL first:** the follower stays on the old build until the new leader starts; that leader stops it and starts the new build. Hand-offs keep working between the two installs unless the release changes the wire protocol, which the leader refuses as incompatible. A follower that refuses the stop keeps running its old version.

After any other follower exit (a crash, `wsl --shutdown`, or a stop you sent to its own `/api/shutdown`), the leader starts it again once its distribution runs. It checks every 30 seconds and never boots WSL, so WSL kept off for maintenance stays off. To keep the follower down, stop the leader with the Stop button.

Upgrading Windows first from a release before v2.1.0: the old follower does not stop for a new build by itself, so send `POST /api/sides/wsl/start` to the leader once after both installs. WSL first does not need it. When both sides are done, `--version` prints the same version on each, and the page shows the WSL side online.

## Uninstall

There is no `--uninstall` switch, no uninstall script, and no uninstall route. Remove the tool by hand, in this order:

1. If a scheduled task starts the leader at logon, disable it.
2. Start the leader and the follower if either is not running, even when you already stopped them. Startup finishes or unwinds an open switch or import journal, and restores recovery files. Do not delete a journal first: that leaves a parked pair with nothing to put it back. While both run, the page must show no blocking banner, and no switch or import may be in flight.
3. On each side, look in `recovery/`. A `*.credentials.json` outside `stale/` can hold the account's only working token family, because the token endpoint has already invalidated the refresh token in the profile folder. Restart that side, or refresh the card, so the file is restored. Do not continue while such a file remains, even when no card says `credentials stranded in recovery`.
4. In the inspector, use Delete CI token, Delete API key, and Delete admin key on every account that shows them. They delete the key from this machine's OS store, which outlives the app data directory, so do it on every machine you uninstall from. To do it by hand, run the command for each account and kind (`ci-token`, `console-api-key`, `admin-key`): `cmdkey /delete:claude-code-account-rotation:<kind>:<email>` on Windows or, with the keyring unlocked, `secret-tool clear kind <kind> email <email>` on Linux. Deleting a stored key does not revoke it, and GitHub secrets it was sent to keep it.
5. Stop the leader first, then the follower if it still runs: a leader that still runs starts a stopped follower again. Send each `POST /api/shutdown` with the token on line 2 of its own `instance.url` and the headers in [Install](#install). A 409 means a switch or import is in flight, or an Assign roles job on the leader is still sending, so that process was left running.
6. Read `appDataDirectory`, `profilesRoot`, `liveConfigDirectory`, and `stateFilePath` from the leader's `config.json`, and from the follower's when `peers[].launch.configPath` names one. Take each side's `appDataDirectory` from its own file. A path set there is the authority, not the default in [Install](#install).
7. Delete each side's app data directory, and its `config.json` when `--config` or `peers[].launch.configPath` put that file elsewhere. Then delete the executables you installed. Leave `profilesRoot` (default `~/.claude-profiles`), which holds the parked pairs, `holder.json`, `superseded.json`, and `.transit`. Leave `liveConfigDirectory` (default `~/.claude`) and `stateFilePath`, Claude Code's state file.

The app data directory takes with it the roster alias, notes, pause, and browser mapping, the quota cache, the computed queue, and quarantined families. The live Claude Code login, the parked pairs, and any key you left in the OS store in step 4 survive.

Uninstall never calls Remove account, and never runs `claude auth logout` against the live directory. Remove account, in the inspector, is the explicit per-account logout: it runs `claude auth logout` against that account's profile folder and deletes the folder. Whether that revokes a claude.ai refresh token server-side is not documented, so the token may stay valid until its login expires. After a later install, parked folders show as not on the roster, and Adopt is offered only for the live account.

## License

MIT, see `LICENSE`.
