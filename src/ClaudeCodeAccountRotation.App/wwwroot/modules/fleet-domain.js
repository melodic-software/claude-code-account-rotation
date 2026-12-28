import {
  hasActiveAccountHolder,
  isLiveOnLocalOrRemoteSide,
  isOnlineHolder,
  peerMachineId,
  recommended,
  sameEmail,
} from "./domain.js";
import {
  HOURS_PER_DAY,
  joinNames,
  MS_PER_SECOND,
  normalizeKey,
  pluralize,
  SECONDS_PER_MINUTE,
  shortSideLabel,
} from "./format.js";

const BUILD_SHA_PATTERN = /^([^+]+)\+([0-9a-f]{10,})$/i;
const CHIP_HOLDER_PATTERN = /^in use by ([^(\s]+)(?:\s*\((offline)\))?$/i;
const NATIVE_SIDE_NAMES = new Set(["windows", "win", "macos", "mac", "darwin", "linux", "local"]);
const SHORT_SHA_LENGTH = 7;
const JUST_NOW_MAX_SECONDS = 5;
const COMPACT_AGO_HOURS_CAP = 48;

export { isOnlineHolder, peerMachineId, sameEmail, shortSideLabel };

export function shortVersion(version) {
  const text = String(version || "").trim();
  const match = BUILD_SHA_PATTERN.exec(text);
  return match ? `${match[1]}+${match[2].slice(0, SHORT_SHA_LENGTH)}` : text;
}

export function localMachineLabel(dashboard) {
  const label = String(dashboard?.machineLabel || "").trim();
  return label || "This machine";
}

export function localNativeSideName(dashboard) {
  const raw = String(dashboard?.localSide || "").trim();
  return raw || "local";
}

export function localNativeSideLabel(dashboard) {
  return shortSideLabel(localNativeSideName(dashboard));
}

function isNativeSideName(side) {
  return NATIVE_SIDE_NAMES.has(normalizeKey(side));
}

export function compactAgo(instant, at) {
  if (!instant) {
    return "";
  }
  const ms = Date.parse(instant);
  if (Number.isNaN(ms)) {
    return "";
  }
  const seconds = Math.max(0, Math.round((at - ms) / MS_PER_SECOND));
  if (seconds < JUST_NOW_MAX_SECONDS) {
    return "just now";
  }
  if (seconds < SECONDS_PER_MINUTE) {
    return `${seconds}s ago`;
  }
  const minutes = Math.round(seconds / SECONDS_PER_MINUTE);
  if (minutes < SECONDS_PER_MINUTE) {
    return `${minutes}m ago`;
  }
  const hours = Math.round(minutes / SECONDS_PER_MINUTE);
  if (hours < COMPACT_AGO_HOURS_CAP) {
    return `${hours}h ago`;
  }
  return `${Math.round(hours / HOURS_PER_DAY)}d ago`;
}

export function peerLabelForMachine(machineId, dashboard) {
  const needle = normalizeKey(machineId);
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
  const localHolder = (side, online = true) => ({
    machineId: localId,
    machineLabel: localLabel,
    side,
    isLocal: true,
    online,
  });
  const activeNames = Array.isArray(account?.activeHolders) ? account.activeHolders : [];
  if (activeNames.length > 0 && !account?.cliLoggedOut) {
    return activeNames.map((side) => localHolder(String(side)));
  }
  if (account?.isLive && !account?.cliLoggedOut) {
    return [localHolder(nativeSide)];
  }
  if (account?.chip && account.chip !== "parked") {
    const match = CHIP_HOLDER_PATTERN.exec(String(account.chip).trim());
    if (match) {
      return [localHolder(match[1], !match[2])];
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
  return `Shared quota burn across ${joinNames(list.map(formatHolderLabel))}`;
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
      title: `${pluralize(onlinePeers.length, "peer")} online, ${offlinePeers.length} offline`,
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
  const needle = normalizeKey(machine);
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

export function isActiveOnAnySide(account, dashboard, sides) {
  if (!account) {
    return false;
  }
  return Boolean(
    (account.isLive && !account.cliLoggedOut) ||
      account.liveOn ||
      hasActiveAccountHolder(account, dashboard) ||
      isLiveOnLocalOrRemoteSide(account.email, sides, dashboard),
  );
}

export function isUnavailableLocalCandidate(account, dashboard, sides) {
  return Boolean(account?.roster?.paused || isActiveOnAnySide(account, dashboard, sides));
}

export function canReleaseRemoteSide(peer, rawSide, accounts, canControl) {
  if (!rawSide.liveAccount) {
    return false;
  }
  const liveAcct = accounts.find((candidate) => sameEmail(candidate.email, rawSide.liveAccount));
  const target = liveAcct
    ? findRemoteTargetForSide(liveAcct, peerMachineId(peer), rawSide.side)
    : null;
  return target ? Boolean(target.canRelease) : Boolean(canControl && rawSide.canRelease);
}

function buildLocalGroup(dashboard, rawSides) {
  const accounts = dashboard?.accounts || [];
  const liveHere = accounts.find((account) => account.isLive) || null;
  const localId = dashboard?.machineId || "local";
  const localLabel = localMachineLabel(dashboard);
  const nativeSide = localNativeSideName(dashboard);
  const sides = [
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
  for (const rawSide of rawSides || []) {
    const driftText =
      typeof rawSide.versionDrift === "string"
        ? rawSide.versionDrift
        : `Version ${shortVersion(rawSide.version) || "drift"}`;
    sides.push({
      isLocal: true,
      isNative: false,
      machineId: localId,
      machineLabel: localLabel,
      side: rawSide.side,
      label: shortSideLabel(rawSide.side),
      online: Boolean(rawSide.online),
      paused: false,
      liveAccount: rawSide.liveAccount || null,
      canRelease: Boolean(rawSide.online && rawSide.liveAccount),
      canSwitch: Boolean(rawSide.online),
      canStart: Boolean(rawSide.canStart),
      versionDrift: rawSide.versionDrift ? driftText : null,
      peer: null,
      sideObj: rawSide,
    });
  }
  return {
    machineId: localId,
    machineLabel: localLabel,
    isLocal: true,
    online: true,
    paused: false,
    peer: null,
    sides,
  };
}

function buildRemoteGroup(peer, dashboard, accounts) {
  const mId = peerMachineId(peer);
  const peerLabel = peer.label || mId;
  const drift = peer.versionDrift ? shortVersion(peer.version) || "drift" : null;
  const rawSides = Array.isArray(peer.sides) ? peer.sides : [];
  const sides = rawSides.map((rawSide) => {
    const online = Boolean(peer.online && !peer.paused && rawSide.online);
    const canControl = Boolean(
      (peer.canRemoteSwitch ?? true) && !dashboard?.syncPaused && !peer.paused && online,
    );
    return {
      isLocal: false,
      isNative: isNativeSideName(rawSide.side),
      machineId: mId,
      machineLabel: peerLabel,
      side: rawSide.side,
      label: shortSideLabel(rawSide.side),
      online,
      paused: Boolean(peer.paused),
      liveAccount: rawSide.liveAccount || null,
      canRelease: canReleaseRemoteSide(peer, rawSide, accounts, canControl),
      canSwitch: canControl,
      canStart: false,
      versionDrift: drift,
      peer,
      sideObj: rawSide,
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
    sides,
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
  const idLower = normalizeKey(machineId);
  const labelLower = normalizeKey(machineLabel);
  return (account?.peerLoggedInMachines || []).some((entry) => {
    const value = normalizeKey(entry);
    return Boolean(value) && (value === idLower || (Boolean(labelLower) && value === labelLower));
  });
}

export function bestRemoteCandidate(options) {
  const { peer, side: rawSide, accounts, dashboard, sides, at, staleThresholdMinutes } = options;
  const mId = peerMachineId(peer);
  const eligible = (accounts || []).filter(
    (account) =>
      !sameEmail(account.email, rawSide.liveAccount) &&
      !account.roster?.paused &&
      account.standing === "usable" &&
      !isActiveOnAnySide(account, dashboard, sides),
  );
  const peerReady = recommended(
    eligible,
    (account) => {
      const target = findRemoteTargetForSide(account, mId, rawSide.side);
      if (target) {
        return target.state === "local" && target.canSwitch;
      }
      return isLoggedInOnPeer(account, mId, peer?.label);
    },
    at,
    staleThresholdMinutes,
  );
  if (peerReady) {
    return peerReady;
  }
  return recommended(
    eligible,
    (account) => {
      const target = findRemoteTargetForSide(account, mId, rawSide.side);
      if (target) {
        return target.state === "handoff" && target.canSwitch;
      }
      return Boolean(account.hasCredentials && Number(account.parkedSessionCount || 0) > 0);
    },
    at,
    staleThresholdMinutes,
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

export function resolveSelectedMachine(selectedMachine, dashboard) {
  const clean = String(selectedMachine || "local").trim();
  if (!clean || clean === "local" || clean === "all") {
    return clean || "local";
  }
  const peers = Array.isArray(dashboard?.remotePeers) ? dashboard.remotePeers : [];
  const needle = normalizeKey(clean);
  const exists = peers.some((peer) => normalizeKey(peerMachineId(peer)) === needle);
  return exists ? clean : "local";
}

export function scopeMachineGroups(groups, selectedMachine) {
  const list = Array.isArray(groups) ? groups : [];
  if (!selectedMachine || selectedMachine === "all") {
    return list;
  }
  if (selectedMachine === "local") {
    return list.filter((group) => group.isLocal);
  }
  const needle = normalizeKey(selectedMachine);
  const matched = list.filter((group) => normalizeKey(group.machineId) === needle);
  return matched.length ? matched : list.filter((group) => group.isLocal);
}
