# Uninstalling `claude-code-account-rotation`

There is no `--uninstall` switch, no uninstall script, and no uninstall route. Remove the tool by
hand, in this order.

1. If a scheduled task starts the leader at logon, disable it.
2. Start the leader and the follower if either is not running. Startup finishes or unwinds an
   open switch or import journal, and it restores a recovery file. Do this even when you already
   stopped the processes: a journal left behind is what the next start uses to finish a move, and
   deleting it first leaves a parked pair with nothing to put it back.
3. While they are running, the page must show no blocking banner.
   No switch or import may be in flight.
4. On each side, look in `recovery/`. A `*.credentials.json` outside `stale/` can hold the account's
   only working token family: the token endpoint has already invalidated the refresh token in the
   profile folder. Restart that side, or refresh the card, so the file is restored. Do not continue
   while such a file remains, even when no card says `credentials stranded in recovery`.
5. In the inspector, use Delete CI token, Delete API key, and Delete admin key on every account that
   shows them. They delete the stored key from this machine's OS store, which outlives the app data
   directory. Do it on every machine you uninstall from. To do it by hand, run the command for each
   account and kind (`ci-token`, `console-api-key`, `admin-key`):
   `cmdkey /delete:claude-code-account-rotation:<kind>:<email>` on Windows, or, with the keyring
   unlocked, `secret-tool clear kind <kind> email <email>` on Linux. Deleting a stored key does not
   revoke it, and GitHub secrets it was sent to keep it.
6. Stop the leader and the follower with `POST /api/shutdown`, each with the token on the second
   line of its own `instance.url` and the headers in the [Install](../README.md#install) example. A 409 means
   a switch or import is still in flight, or an Assign roles job on the leader is still sending,
   so the process was left running.
7. Read `appDataDirectory`, `profilesRoot`, `liveConfigDirectory`, and `stateFilePath` from
   `config.json`. Read the leader's file, and the follower's when `peers[].launch.configPath`
   names one, and take each side's `appDataDirectory` from its own file.
8. Delete each side's app data directory. Also delete `config.json` when `--config` or
   `peers[].launch.configPath` put that file outside the app data directory.
9. Delete the executables you installed.

`config.json` and the app data directory default to the locations in [Install](../README.md#install); a file
that moved them is the authority, not these defaults. Leave `profilesRoot` (default
`~/.claude-profiles`), which holds the parked pairs, `holder.json`, `superseded.json`, and
`.transit`. Leave `liveConfigDirectory` (default `~/.claude`) and `stateFilePath`, Claude Code's
state file.

What disappears with the app data directory: the roster alias, notes, pause, and browser
mapping; the quota cache; the computed queue; and quarantined families.

What survives: the live Claude Code login, the parked pairs, and any CI token, Console API key, or
admin key you left in the OS store in step 5.

Remove account, in the inspector, is the explicit per-account logout: it runs `claude auth logout`
against that account's profile folder and deletes the folder. Whether `claude auth logout` revokes a
claude.ai refresh token server-side is not documented, so the token may stay valid until its
login expires. Uninstall never calls Remove, and never runs `claude auth logout` against the
live directory.

After a later install, parked folders show as not on the roster, and Adopt is offered only for
the live account.
