import { shortSideLabel } from "./format.js";

const BUILD_SHA_PATTERN = /^([^+]+)\+([0-9a-f]{10,})$/i;
const CHIP_HOLDER_PATTERN = /^in use by ([^(\s]+)(?:\s*\((offline)\))?$/i;

export function shortVersion(version) {
  const text = String(version || "").trim();
  const match = BUILD_SHA_PATTERN.exec(text);
  return match ? `${match[1]}+${match[2].slice(0, 7)}` : text;
}

const NATIVE_SIDE_NAMES = new Set(["windows", "win", "macos", "mac", "darwin", "linux", "local"]);

export { shortSideLabel };

export function localNativeSideName(dashboard) {
  const raw = String(dashboard?.localSide || "").trim();
  return raw || "windows";
}

export function localNativeSideLabel(dashboard) {
  return shortSideLabel(localNativeSideName(dashboard));
}

export function isNativeSideName(side) {
  return NATIVE_SIDE_NAMES.has(
    String(side || "")
      .trim()
      .toLowerCase(),
  );
}

export function formatSideShort(side) {
  return shortSideLabel(side);
}

export function compactAgo(instant, at) {
  if (!instant) {
    return "";
  }
  const ms = Date.parse(instant);
  if (Number.isNaN(ms)) {
    return "";
  }
  const seconds = Math.max(0, Math.round((at - ms) / 1000));
  if (seconds < 5) {
    return "just now";
  }
  if (seconds < 60) {
    return `${seconds}s ago`;
  }
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) {
    return `${minutes}m ago`;
  }
  const hours = Math.round(minutes / 60);
  if (hours < 48) {
    return `${hours}h ago`;
  }
  return `${Math.round(hours / 24)}d ago`;
}

export function peerLabelForMachine(machineId, dashboard) {
  const needle = String(machineId || "")
    .trim()
    .toLowerCase();
  if (!needle) {
    return dashboard?.machineLabel || "Desktop";
  }
  if (dashboard?.machineId && String(dashboard.machineId).toLowerCase() === needle) {
    return dashboard.machineLabel || dashboard.machineId;
  }
  const peers = Array.isArray(dashboard?.remotePeers) ? dashboard.remotePeers : [];
  const match = peers.find(
    (peer) => String(peer.machineId || peer.machine || "").toLowerCase() === needle,
  );
  return match?.label || machineId;
}

function normalizeHolder(holder, dashboard) {
  const machineId = String(
    holder.machineId || (holder.isLocal ? dashboard?.machineId || "local" : ""),
  );
  const isLocal = Boolean(holder.isLocal);
  const fallbackLabel = isLocal
    ? dashboard?.machineLabel || "Desktop"
    : peerLabelForMachine(machineId, dashboard);
  return {
    machineId,
    machineLabel: String(holder.machineLabel || fallbackLabel || "Desktop"),
    side: String(holder.side || localNativeSideName(dashboard)),
    isLocal,
    online: Boolean(holder.online ?? true),
  };
}

function fallbackHolders(account, dashboard) {
  const localId = dashboard?.machineId || "local";
  const localLabel = dashboard?.machineLabel || "Desktop";
  const nativeSide = localNativeSideName(dashboard);
  const activeNames = Array.isArray(account?.activeHolders) ? account.activeHolders : [];
  if (activeNames.length > 0 && !account?.cliLoggedOut) {
    return activeNames.map((side) => ({
      machineId: localId,
      machineLabel: localLabel,
      side: String(side),
      isLocal: true,
      online: true,
    }));
  }
  if (account?.isLive && !account?.cliLoggedOut) {
    return [
      {
        machineId: localId,
        machineLabel: localLabel,
        side: nativeSide,
        isLocal: true,
        online: true,
      },
    ];
  }
  if (account?.chip && account.chip !== "parked") {
    const match = CHIP_HOLDER_PATTERN.exec(String(account.chip).trim());
    if (match) {
      return [
        {
          machineId: localId,
          machineLabel: localLabel,
          side: match[1],
          isLocal: true,
          online: !match[2],
        },
      ];
    }
  }
  return [];
}

export function accountHolders(account, dashboard) {
  if (!account) {
    return [];
  }
  if (Array.isArray(account.holders)) {
    return account.holders.map((holder) => normalizeHolder(holder, dashboard));
  }
  return fallbackHolders(account, dashboard);
}

export function formatHolderLabel(holder) {
  const machine = holder?.machineLabel || "Desktop";
  const side = formatSideShort(holder?.side);
  const offlineSuffix = (holder?.online ?? true) ? "" : " (offline)";
  return `${machine} \u00b7 ${side}${offlineSuffix}`;
}

export function sharedHoldersTooltip(holders) {
  const list = Array.isArray(holders) ? holders : [];
  if (list.length < 2) {
    return "";
  }
  const labels = list.map(formatHolderLabel);
  const joined =
    labels.length === 2
      ? `${labels[0]} and ${labels[1]}`
      : `${labels.slice(0, -1).join(", ")}, and ${labels[labels.length - 1]}`;
  return `Shared quota burn across ${joined}`;
}

function matchesPeerMachine(account, needle, peerLabel, holders) {
  if (holders.some((holder) => holder.machineId.toLowerCase() === needle)) {
    return true;
  }
  const lowerLabel = String(peerLabel || "").toLowerCase();
  const loggedIn = Array.isArray(account.peerLoggedInMachines) ? account.peerLoggedInMachines : [];
  if (
    loggedIn.some((item) => {
      const value = String(item || "").toLowerCase();
      return value === needle || (lowerLabel && value === lowerLabel);
    })
  ) {
    return true;
  }
  if (account.peerPullAvailableFrom) {
    const pullFrom = String(account.peerPullAvailableFrom).toLowerCase();
    return pullFrom === needle || (lowerLabel && pullFrom === lowerLabel);
  }
  return false;
}

export function matchesMachineFilter(account, machineFilter, dashboard) {
  const filter = String(machineFilter || "all").trim();
  if (!filter || filter === "all") {
    return true;
  }
  const holders = accountHolders(account, dashboard);
  if (filter === "local") {
    return holders.some((holder) => holder.isLocal);
  }
  const hasWorkingLocalLogin =
    Boolean(account.hasCredentials || account.isLive) &&
    !account.cliLoggedOut &&
    !account.loginDead;
  if (filter === "ready-here") {
    return hasWorkingLocalLogin;
  }
  if (filter === "needs-login-here") {
    return !hasWorkingLocalLogin;
  }
  const peerLabel = peerLabelForMachine(filter, dashboard);
  return matchesPeerMachine(account, filter.toLowerCase(), peerLabel, holders);
}

function newestSyncStamp(peers) {
  let latest = null;
  let latestMs = -1;
  for (const peer of peers) {
    const candidate = peer.lastSyncedAt || peer.lastSeenAt;
    const ms = candidate ? Date.parse(candidate) : Number.NaN;
    if (!Number.isNaN(ms) && ms > latestMs) {
      latestMs = ms;
      latest = candidate;
    }
  }
  return latest;
}

export function fleetSyncSummary(dashboard, at) {
  if (!dashboard) {
    return null;
  }
  const peers = Array.isArray(dashboard.remotePeers) ? dashboard.remotePeers : [];
  if (dashboard.syncPaused) {
    return {
      tone: "muted",
      label: "Isolated mode",
      title: "Peer sync is paused; operating fully locally",
    };
  }
  if (peers.length === 0) {
    return null;
  }
  const activePeers = peers.filter((peer) => !peer.paused);
  if (activePeers.length === 0) {
    return {
      tone: "muted",
      label: "Peer sync paused",
      title: "All paired machines are paused",
    };
  }
  const onlinePeers = activePeers.filter((peer) => peer.online);
  const offlinePeers = activePeers.filter((peer) => !peer.online);
  if (onlinePeers.length === 0) {
    const label =
      offlinePeers.length === 1
        ? `${offlinePeers[0].label} offline \u00b7 local mode`
        : `${offlinePeers.length} peers offline \u00b7 local mode`;
    return {
      tone: "warn",
      label,
      title: "Paired peers are unreachable; all local operations remain available",
    };
  }
  if (offlinePeers.length > 0) {
    return {
      tone: "warn",
      label: `${onlinePeers.length}/${activePeers.length} peers synced \u00b7 ${offlinePeers[0].label} offline`,
      title: `${onlinePeers.length} peer online, ${offlinePeers.length} offline`,
    };
  }
  const latest = newestSyncStamp(onlinePeers);
  const rel = latest ? compactAgo(latest, at) : "";
  const who = onlinePeers.length === 1 ? onlinePeers[0].label : `${onlinePeers.length} peers`;
  return {
    tone: "ok",
    label: `Synced with ${who}${rel ? ` \u00b7 ${rel}` : ""}`,
    title: "Bidirectional peer sync is active",
  };
}

export function sameEmail(left, right) {
  if (!left || !right) {
    return false;
  }
  return String(left).trim().toLowerCase() === String(right).trim().toLowerCase();
}

export function hasPeerPullForLocalSwitch(account) {
  return Boolean(
    account?.peerPullAvailableFrom &&
      (!account.hasCredentials || Number(account.parkedSessionCount || 0) === 0),
  );
}

export function findRemoteTargetForSide(account, machineId, sideName) {
  const list = Array.isArray(account?.remoteTargets) ? account.remoteTargets : null;
  if (!list) {
    return null;
  }
  const mId = String(machineId || "").toLowerCase();
  const sName = String(sideName || "").toLowerCase();
  return (
    list.find(
      (item) =>
        String(item.machineId || "").toLowerCase() === mId &&
        String(item.side || "").toLowerCase() === sName,
    ) || null
  );
}

export function compactHolderLabel(holder) {
  const machine = String(holder?.machineLabel || "Desktop").trim();
  const prefix = machine ? machine.charAt(0).toUpperCase() : "D";
  const side = formatSideShort(holder?.side);
  return `${prefix}:${side}`;
}

export function isActiveOnAnyLane(account, dashboard, sides) {
  if (!account) {
    return false;
  }
  if (account.isLive && !account.cliLoggedOut) {
    return true;
  }
  if ((account.holders?.length ?? 0) > 0 || (account.activeHolders?.length ?? 0) > 0) {
    return true;
  }
  if (account.liveOn) {
    return true;
  }
  const email = account.email;
  if ((sides || []).some((side) => side.online && sameEmail(side.liveAccount, email))) {
    return true;
  }
  for (const peer of dashboard?.remotePeers || []) {
    if ((peer.sides || []).some((side) => sameEmail(side.liveAccount, email))) {
      return true;
    }
  }
  return false;
}

export function machineFilterLabel(machineFilter, dashboard) {
  const builtins = {
    local: "Machine: This machine",
    "ready-here": "Readiness: Ready here",
    "needs-login-here": "Readiness: Needs login here",
  };
  if (builtins[machineFilter]) {
    return builtins[machineFilter];
  }
  return `Machine: ${peerLabelForMachine(machineFilter, dashboard)}`;
}
