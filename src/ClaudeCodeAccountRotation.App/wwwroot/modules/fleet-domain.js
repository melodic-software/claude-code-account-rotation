import { isOnlineHolder, recommended } from "./domain.js";
import { shortSideLabel } from "./format.js";
import { MACHINE_ID_PATTERN } from "./store.js";

const BUILD_SHA_PATTERN = /^([^+]+)\+([0-9a-f]{10,})$/i;
const CHIP_HOLDER_PATTERN = /^in use by ([^(\s]+)(?:\s*\((offline)\))?$/i;
const NATIVE_SIDE_NAMES = new Set(["windows", "win", "macos", "mac", "darwin", "linux", "local"]);

export { isOnlineHolder, MACHINE_ID_PATTERN, shortSideLabel };

export function shortVersion(version) {
  const text = String(version || "").trim();
  const match = BUILD_SHA_PATTERN.exec(text);
  return match ? `${match[1]}+${match[2].slice(0, 7)}` : text;
}

export function localMachineLabel(dashboard) {
  const label = String(dashboard?.machineLabel || "").trim();
  return label || "This machine";
}

export function peerMachineId(peer) {
  return String(peer?.machineId || peer?.machine || "").trim();
}

export function localNativeSideName(dashboard) {
  const raw = String(dashboard?.localSide || "").trim();
  return raw || "local";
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
    return localMachineLabel(dashboard);
  }
  if (dashboard?.machineId && String(dashboard.machineId).toLowerCase() === needle) {
    return dashboard.machineLabel || dashboard.machineId;
  }
  const peers = Array.isArray(dashboard?.remotePeers) ? dashboard.remotePeers : [];
  const match = peers.find((peer) => peerMachineId(peer).toLowerCase() === needle);
  return match?.label || machineId;
}

function normalizeHolder(holder, dashboard) {
  const machineId = String(
    holder.machineId || (holder.isLocal ? dashboard?.machineId || "local" : ""),
  );
  const isLocal = Boolean(holder.isLocal);
  const fallbackLabel = isLocal
    ? localMachineLabel(dashboard)
    : peerLabelForMachine(machineId, dashboard);
  const normalized = {
    machineId,
    machineLabel: String(holder.machineLabel || fallbackLabel || "This machine"),
    side: String(holder.side || localNativeSideName(dashboard)),
    isLocal,
    online: Boolean(holder.online ?? true),
  };
  normalized.online = isOnlineHolder(normalized, dashboard);
  return normalized;
}

function fallbackHolders(account, dashboard) {
  const localId = dashboard?.machineId || "local";
  const localLabel = localMachineLabel(dashboard);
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
  const machine = String(holder?.machineLabel || "").trim() || "This machine";
  const side = shortSideLabel(holder?.side);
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
    const onlineNoun = onlinePeers.length === 1 ? "peer" : "peers";
    return {
      tone: "warn",
      label: `${onlinePeers.length}/${activePeers.length} peers synced \u00b7 ${offlinePeers[0].label} offline`,
      title: `${onlinePeers.length} ${onlineNoun} online, ${offlinePeers.length} offline`,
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

function cleanMachineLetters(label) {
  const cleaned = String(label || "")
    .trim()
    .replace(/[^a-z0-9]/gi, "");
  return cleaned || "M";
}

function resolveTwoCharPrefix(letters, used) {
  const head = letters.charAt(0).toUpperCase();
  for (let i = 1; i < letters.length; i += 1) {
    const code = head + letters.charAt(i).toLowerCase();
    if (!used.has(code.toLowerCase())) {
      return code;
    }
  }
  for (let len = 3; len <= letters.length; len += 1) {
    const code = head + letters.slice(1, len).toLowerCase();
    if (!used.has(code.toLowerCase())) {
      return code;
    }
  }
  return head + letters.slice(1, 2).toLowerCase();
}

function collectUniqueMachineNames(machine, allMachines) {
  const uniqueNames = [];
  const seen = new Set();
  for (const raw of [machine, ...(Array.isArray(allMachines) ? allMachines : [])]) {
    const name = String(raw || "").trim();
    const key = name.toLowerCase();
    if (name && !seen.has(key)) {
      seen.add(key);
      uniqueNames.push(name);
    }
  }
  return uniqueNames;
}

function twoCharPrefixOf(name) {
  const letters = cleanMachineLetters(name);
  return letters.charAt(0).toUpperCase() + letters.slice(1, 2).toLowerCase();
}

function uniqueMachinePrefix(machine, allMachines) {
  const target = cleanMachineLetters(machine);
  const first = target.charAt(0).toUpperCase();
  const sameFirst = collectUniqueMachineNames(machine, allMachines).filter(
    (name) => cleanMachineLetters(name).charAt(0).toUpperCase() === first,
  );
  if (sameFirst.length <= 1) {
    return first;
  }
  const two = twoCharPrefixOf(machine);
  const sameTwo = sameFirst.filter((name) => twoCharPrefixOf(name) === two);
  if (sameTwo.length <= 1) {
    return two;
  }
  const used = new Set(sameFirst.map((name) => twoCharPrefixOf(name).toLowerCase()));
  used.delete(two.toLowerCase());
  const needle = String(machine || "")
    .trim()
    .toLowerCase();
  const sorted = sameTwo.slice().sort((a, b) => a.toLowerCase().localeCompare(b.toLowerCase()));
  for (const name of sorted) {
    const code = resolveTwoCharPrefix(cleanMachineLetters(name), used);
    used.add(code.toLowerCase());
    if (name.toLowerCase() === needle) {
      return code;
    }
  }
  return two;
}

export function compactHolderLabel(holder, allMachines) {
  const machine = String(holder?.machineLabel || "").trim() || "This machine";
  const prefix = uniqueMachinePrefix(machine, allMachines);
  const side = shortSideLabel(holder?.side);
  return `${prefix}:${side}`;
}

function hasActiveAccountHolder(account, dashboard) {
  const structuredHolders = Array.isArray(account.holders) ? account.holders : [];
  if (structuredHolders.length > 0) {
    return structuredHolders.some((holder) => isOnlineHolder(holder, dashboard));
  }
  return (account.activeHolders?.length ?? 0) > 0;
}

function isLiveOnOnlineRemotePeer(email, dashboard) {
  for (const peer of dashboard?.remotePeers || []) {
    if (!peer.online || peer.paused) {
      continue;
    }
    if ((peer.sides || []).some((side) => side.online && sameEmail(side.liveAccount, email))) {
      return true;
    }
  }
  return false;
}

export function isActiveOnAnyLane(account, dashboard, sides) {
  if (!account) {
    return false;
  }
  if ((account.isLive && !account.cliLoggedOut) || account.liveOn) {
    return true;
  }
  if (hasActiveAccountHolder(account, dashboard)) {
    return true;
  }
  const email = account.email;
  const localSideLive = (sides || []).some(
    (side) => side.online && sameEmail(side.liveAccount, email),
  );
  return localSideLive || isLiveOnOnlineRemotePeer(email, dashboard);
}

export function canReleaseRemoteLane(peer, side, accounts, canControl) {
  if (!side.liveAccount) {
    return false;
  }
  const liveAcct = accounts.find((candidate) => sameEmail(candidate.email, side.liveAccount));
  const target = liveAcct
    ? findRemoteTargetForSide(liveAcct, peerMachineId(peer), side.side)
    : null;
  return target ? Boolean(target.canRelease) : Boolean(canControl && side.canRelease);
}

function buildLocalGroup(dashboard, sides) {
  const accounts = dashboard?.accounts || [];
  const liveHere = accounts.find((account) => account.isLive) || null;
  const localId = dashboard?.machineId || "local";
  const localLabel = localMachineLabel(dashboard);
  const nativeSide = localNativeSideName(dashboard);
  const lanes = [
    {
      isLocal: true,
      isNative: true,
      machineId: localId,
      machineLabel: localLabel,
      side: nativeSide,
      label: shortSideLabel(nativeSide),
      online: true,
      paused: false,
      liveAccount: liveHere?.email || null,
      canRelease: false,
      canSwitch: true,
      canStart: false,
      versionDrift: null,
      peer: null,
      sideObj: null,
    },
  ];
  for (const side of sides || []) {
    const driftText =
      typeof side.versionDrift === "string"
        ? side.versionDrift
        : `Version ${shortVersion(side.version) || "drift"}`;
    lanes.push({
      isLocal: true,
      isNative: false,
      machineId: localId,
      machineLabel: localLabel,
      side: side.side,
      label: shortSideLabel(side.side),
      online: Boolean(side.online),
      paused: false,
      liveAccount: side.liveAccount || null,
      canRelease: Boolean(side.online && side.liveAccount),
      canSwitch: Boolean(side.online),
      canStart: Boolean(side.canStart),
      versionDrift: side.versionDrift ? driftText : null,
      peer: null,
      sideObj: side,
    });
  }
  return {
    machineId: localId,
    machineLabel: localLabel,
    isLocal: true,
    online: true,
    paused: false,
    peer: null,
    lanes,
  };
}

function buildRemoteGroup(peer, dashboard, accounts) {
  const mId = peerMachineId(peer);
  const peerLabel = peer.label || mId;
  const drift = peer.versionDrift ? shortVersion(peer.version) || "drift" : null;
  const rawSides = Array.isArray(peer.sides) ? peer.sides : [];
  const lanes = rawSides.map((side) => {
    const online = Boolean(peer.online && !peer.paused && side.online);
    const canControl = Boolean(
      (peer.canRemoteSwitch ?? true) && !dashboard?.syncPaused && !peer.paused && online,
    );
    return {
      isLocal: false,
      isNative: isNativeSideName(side.side),
      machineId: mId,
      machineLabel: peerLabel,
      side: side.side,
      label: shortSideLabel(side.side),
      online,
      paused: Boolean(peer.paused),
      liveAccount: side.liveAccount || null,
      canRelease: canReleaseRemoteLane(peer, side, accounts, canControl),
      canSwitch: canControl,
      canStart: false,
      versionDrift: drift,
      peer,
      sideObj: side,
    };
  });
  return {
    machineId: mId,
    machineLabel: peerLabel,
    isLocal: false,
    online: Boolean(peer.online && !peer.paused),
    paused: Boolean(peer.paused),
    versionDrift: drift,
    peer,
    lanes,
  };
}

export function buildFleetMachineGroups(dashboard, sides) {
  const accounts = dashboard?.accounts || [];
  const localGroup = buildLocalGroup(dashboard, sides);
  const remoteGroups = (dashboard?.remotePeers || []).map((peer) =>
    buildRemoteGroup(peer, dashboard, accounts),
  );
  return [localGroup, ...remoteGroups];
}

export function isLoggedInOnPeer(account, machineId, machineLabel) {
  const idLower = String(machineId || "")
    .trim()
    .toLowerCase();
  const labelLower = String(machineLabel || "")
    .trim()
    .toLowerCase();
  return (account?.peerLoggedInMachines || []).some((entry) => {
    const value = String(entry || "")
      .trim()
      .toLowerCase();
    return Boolean(value) && (value === idLower || (Boolean(labelLower) && value === labelLower));
  });
}

export function bestRemoteCandidate(options) {
  const { peer, side, accounts, dashboard, sides, at } = options;
  const mId = peerMachineId(peer);
  const eligible = (accounts || []).filter(
    (account) =>
      !sameEmail(account.email, side.liveAccount) &&
      !account.roster?.paused &&
      account.standing === "usable" &&
      !isActiveOnAnyLane(account, dashboard, sides),
  );
  const peerReady = recommended(
    eligible,
    (account) => {
      const target = findRemoteTargetForSide(account, mId, side.side);
      if (target) {
        return target.state === "local" && target.canSwitch;
      }
      return isLoggedInOnPeer(account, mId, peer?.label);
    },
    at,
  );
  if (peerReady) {
    return peerReady;
  }
  return recommended(
    eligible,
    (account) => {
      const target = findRemoteTargetForSide(account, mId, side.side);
      if (target) {
        return target.state === "handoff" && target.canSwitch;
      }
      return Boolean(account.hasCredentials && Number(account.parkedSessionCount || 0) > 0);
    },
    at,
  );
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
