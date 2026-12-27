# Upgrading a release

This is how you move from one tagged release to the next.
Releases from v1.0.0 on read the files the previous release wrote. There is no migrator and no
schema bump. Do not edit `config.json`, `roster.json`, or `state/live-owner.json`, and do not
copy a template over an existing config.

The app never looks for releases, and the dashboard has no "update available" line. Compare
`claude-code-account-rotation --version` with
<https://github.com/melodic-software/claude-code-account-rotation/releases/latest>.

If a tool such as chezmoi installs a pinned release on the machine, raise the pin and let that tool
download and replace the files. A binary replaced by hand looks to it like a local change, which can
stop its next run. On Windows, still stop the leader before the tool runs and start it afterwards,
as in step 2, unless the tool does that too.

Install the two sides in either order. Neither install has to wait for the other, and neither
has to stop the other side.

1. Download `claude-code-account-rotation-win-x64.exe`, the matching Linux binary
   (`claude-code-account-rotation-linux-x64` or `claude-code-account-rotation-linux-arm64`),
   `claude-code-account-rotation-follower-log`, and `SHA256SUMS`. Check each binary and the
   wrapper against the digest that file lists for it. Replace nothing until they match. Place
   `claude-code-account-rotation-follower-log` in the same directory as the Linux binary.
2. **Windows side.** Stop the leader with `POST /api/shutdown`, sent as in the [Install](../README.md#install)
   example, replace the `.exe`, and start the leader. A 409 means a switch or import is in flight,
   or an Assign roles job is still sending, so the leader was left running: try again once it
   finishes. If a scheduled task starts the
   leader at logon, disable it before the stop and enable it after the start.
3. **WSL side.** Run `chmod +x` on the downloaded Linux binary and wrapper: a release download does
   not keep the executable bit, and neither starts without it. Then replace both while the follower
   runs. Rename a new file over each one, as chezmoi does. Do not copy over the running binary:
   Linux refuses that with "Text file busy". Leave the follower running.

What happens after each order:

- **Windows first.** The new leader finds the follower on the old version. It stops the follower
  with that side's own `/api/shutdown` and starts it again. The Linux binary installed at that
  moment is still the old one, so the old build starts again, but now it knows the new leader's
  version. When the WSL install lands, the follower sees the new build is the leader's version.
  Within about 15 seconds, once no import is in flight, it stops with exit code 75, and the
  leader starts the new build. Hand-offs keep working between the two installs unless the
  release changes the wire protocol, which the leader refuses as incompatible.
- **WSL first.** The follower keeps running the old build, which still matches the old leader,
  so hand-offs keep working. It knows the leader runs the old version, so it does not stop for
  the new build. When the new leader starts, it finds the follower on the old version, stops it,
  and starts the new build.

Either way, a side is stopped only through its own `/api/shutdown`. A refused stop leaves that side
running on its old version, and the page shows `Version drift`, or incompatible when the wire
protocol differs. `POST /api/sides/wsl/start` on the leader tries again.
The leader runs one of these passes at a time per side, so its startup, that request, and a
follower's exit cannot overlap. Exit code 75 makes the leader start the side again at once.
Any other exit, such as `wsl --shutdown` taking the distribution down, a crash, or a stop you
sent to the follower's own `/api/shutdown`, makes the leader wait for the side's distribution
to run again and then start the side. It checks every 30 seconds with
`wsl.exe --list --running --quiet`, which never boots a distribution, so WSL kept off for
maintenance stays off. When the leader itself stops a follower on another version, it starts the
installed build at once, and waits like this only if that start fails.
The wait ends when the leader stops or the side is started another way.
To keep the follower down, stop the leader with the Stop button.

Upgrading Windows first from a release before v2.1.0: the old follower does not stop for a new
build by itself, so send `POST /api/sides/wsl/start` to the leader once after both installs.
Installing WSL first does not need it.

When both sides are done, `claude-code-account-rotation --version` prints the same version on
each, and the page shows the WSL side online.
