const FLASH_DURATION_MS = 1400;

const WARN_USAGE_PERCENT = 80;
const WARN_STANDINGS = new Set(["limited", "model-limited", "exhausted", "paused"]);

function limitPercent(account, kind) {
  const limits = account?.usage?.limits;
  if (!Array.isArray(limits)) {
    return null;
  }
  const found = limits.find((item) => item?.kind === kind);
  if (!found?.known || found.windowReset) {
    return null;
  }
  const value = found.percent ?? found.utilization;
  return Number.isFinite(Number(value)) ? Number(value) : null;
}

function buildHoldersKey(account) {
  const holders = Array.isArray(account?.holders)
    ? account.holders
        .map((holder) => `${holder.machineId || ""}:${holder.side || ""}`)
        .sort((a, b) => a.localeCompare(b))
        .join(",")
    : "";
  const active = Array.isArray(account?.activeHolders)
    ? account.activeHolders
        .slice()
        .sort((a, b) => a.localeCompare(b))
        .join(",")
    : "";
  return `${Boolean(account?.isLive)}|${holders}|${active}`;
}

function buildCiRolesKey(account) {
  const roles = account?.roster?.ciRoles;
  if (!Array.isArray(roles) || !roles.length) {
    return "";
  }
  return roles
    .map((role) => `${role.prefix || role.name || ""}:${role.tokenSecret || ""}`)
    .sort((a, b) => a.localeCompare(b))
    .join(",");
}

function extractAccountSignature(account) {
  return {
    standing: String(account?.standing || ""),
    weeklyPct: limitPercent(account, "weekly_all"),
    sessionPct: limitPercent(account, "session"),
    holdersKey: buildHoldersKey(account),
    ciRolesKey: buildCiRolesKey(account),
  };
}

function classifyUsageFlash(prev, next) {
  if (prev.weeklyPct === next.weeklyPct && prev.sessionPct === next.sessionPct) {
    return null;
  }
  const nextWeekly = next.weeklyPct ?? 0;
  const nextSession = next.sessionPct ?? 0;
  const rose = nextWeekly > (prev.weeklyPct ?? 0) || nextSession > (prev.sessionPct ?? 0);
  if (!rose) {
    return "ok";
  }
  return nextWeekly >= WARN_USAGE_PERCENT || nextSession >= WARN_USAGE_PERCENT ? "warn" : "info";
}

function classifyAccountFlash(prev, next) {
  if (!prev) {
    return "info";
  }
  if (prev.standing !== next.standing) {
    if (WARN_STANDINGS.has(next.standing)) {
      return "warn";
    }
    return next.standing === "usable" ? "ok" : "info";
  }
  if (prev.holdersKey !== next.holdersKey || prev.ciRolesKey !== next.ciRolesKey) {
    return "ok";
  }
  return classifyUsageFlash(prev, next);
}

export function usageAlertKey(email, kind) {
  const normalizedKind = kind === "critical" || kind === "crit" ? "crit" : "warn";
  return `${String(email || "")
    .trim()
    .toLowerCase()}:${normalizedKind}`;
}

export function noticeAlertKey(text) {
  return `notice:${String(text || "").trim()}`;
}

function localNativeSide(dashboard) {
  const raw = String(dashboard?.localSide || "").trim();
  return raw || "local";
}

function addLocalSides(sidesMap, localId, sides) {
  for (const side of sides || []) {
    if (!side?.side) {
      continue;
    }
    const holder = side.liveAccount || "";
    sidesMap.set(side.side, holder);
    sidesMap.set(`local:${side.side}`, holder);
    sidesMap.set(`${localId}:${side.side}`, holder);
  }
}

function addRemotePeerSides(sidesMap, peers) {
  for (const peer of peers || []) {
    const machineId = peer?.machineId || peer?.machine;
    if (!machineId) {
      continue;
    }
    for (const side of peer.sides || []) {
      if (!side?.side) {
        continue;
      }
      const holder = side.liveAccount || "";
      sidesMap.set(`remote:${machineId}:${side.side}`, holder);
      sidesMap.set(`${machineId}:${side.side}`, holder);
    }
  }
}

function buildSidesMap(dashboard, sides) {
  const sidesMap = new Map();
  const localId = dashboard?.machineId || "local";
  const nativeSide = localNativeSide(dashboard);
  const localLive =
    dashboard?.liveAccount?.email ||
    (dashboard?.accounts || []).find((account) => account?.isLive)?.email ||
    "";
  sidesMap.set("local", localLive);
  sidesMap.set(nativeSide, localLive);
  sidesMap.set(`local:${nativeSide}`, localLive);
  sidesMap.set(`${localId}:${nativeSide}`, localLive);
  addLocalSides(sidesMap, localId, sides);
  addRemotePeerSides(sidesMap, dashboard?.remotePeers);
  return sidesMap;
}

function buildAlertKeys(dashboard) {
  const keys = new Set();
  const byAccount = new Map();
  for (const alert of dashboard?.alerts || []) {
    const email = String(alert?.account || "").trim();
    if (!email) {
      continue;
    }
    const kind = alert.level === "critical" || alert.level === "crit" ? "crit" : "warn";
    if (kind === "crit" || !byAccount.has(email)) {
      byAccount.set(email, kind);
    }
  }
  for (const [email, kind] of byAccount.entries()) {
    keys.add(usageAlertKey(email, kind));
  }
  for (const warning of dashboard?.warnings || []) {
    keys.add(noticeAlertKey(warning));
  }
  return keys;
}

function readAttr(node, dataKey, attrName) {
  return node?.dataset?.[dataKey] || node?.getAttribute?.(attrName) || "";
}

function clearAttr(node, dataKey, attrName) {
  node.removeAttribute?.(attrName);
  if (node.dataset) {
    delete node.dataset[dataKey];
  }
}

function setAttr(node, dataKey, attrName, value) {
  node.setAttribute?.(attrName, value);
  if (node.dataset) {
    node.dataset[dataKey] = value;
  }
}

function stampTemporaryAttr(node, attrSpec, durationMs, timerSet) {
  const { dataKey, attrName, value } = attrSpec;
  setAttr(node, dataKey, attrName, value);
  let cleared = false;
  /** @type {ReturnType<typeof setTimeout> | null} */
  let timer = null;
  function cleanup() {
    if (cleared) {
      return;
    }
    cleared = true;
    if (timer !== null) {
      clearTimeout(timer ?? undefined);
      timerSet?.delete(timer);
    }
    clearAttr(node, dataKey, attrName);
  }
  node.addEventListener?.("animationend", cleanup, { once: true });
  timer = setTimeout(cleanup, durationMs);
  timerSet?.add(timer);
}

function normalizeActionList(inFlightActions) {
  if (!inFlightActions) {
    return [];
  }
  if (Array.isArray(inFlightActions)) {
    return inFlightActions;
  }
  if (typeof inFlightActions.keys === "function") {
    return Array.from(inFlightActions.keys());
  }
  return [];
}

function matchesAccountAction(actions, email) {
  if (!email) {
    return false;
  }
  const needle = email.toLowerCase();
  return actions.some((raw) => {
    const key = String(raw).toLowerCase();
    return key === needle || key.endsWith(`:${needle}`) || key.includes(`:${needle}:`);
  });
}

function matchesLocalSideAction(actions, sideName, machineId, isNative) {
  return actions.some((raw) => {
    const key = String(raw).toLowerCase();
    if (isNative && key.startsWith("switch:local:")) {
      return true;
    }
    return (
      key === `release:${sideName}` ||
      key === `start:${sideName}` ||
      key.startsWith(`switch:${sideName}:`) ||
      key === `release:${machineId}:${sideName}` ||
      key.startsWith(`switch:${machineId}:${sideName}:`)
    );
  });
}

function matchesRemoteSideAction(actions, machineId, sideName) {
  const composite = `${machineId}:${sideName}`;
  return actions.some((raw) => {
    const key = String(raw).toLowerCase();
    return (
      key === `release:${composite}` ||
      key.startsWith(`switch:${composite}:`) ||
      key === `remote-release:${composite}` ||
      key === `remote-switch:${composite}` ||
      key.startsWith(`remote-switch:${composite}:`)
    );
  });
}

function matchesSideAction(actions, sideKey, localMeta) {
  if (!sideKey) {
    return false;
  }
  const raw = sideKey.toLowerCase();
  const normalized = raw.startsWith("remote:") ? raw.slice("remote:".length) : raw;
  const colonIdx = normalized.indexOf(":");
  if (colonIdx === -1) {
    const isNative = normalized === "local" || normalized === localMeta.nativeSide;
    return matchesLocalSideAction(actions, normalized, localMeta.machineId, isNative);
  }
  const machineId = normalized.slice(0, colonIdx);
  const sideName = normalized.slice(colonIdx + 1);
  if (machineId === "local" || machineId === localMeta.machineId) {
    const isNative = sideName === localMeta.nativeSide;
    return matchesLocalSideAction(actions, sideName, localMeta.machineId, isNative);
  }
  return matchesRemoteSideAction(actions, machineId, sideName);
}

function buildAccountsMap(accounts) {
  const map = new Map();
  for (const account of accounts || []) {
    if (account?.email) {
      map.set(account.email, extractAccountSignature(account));
    }
  }
  return map;
}

function collectAccountFlashes(prevAccounts, nextAccounts) {
  const flashes = new Map();
  for (const [email, sig] of nextAccounts.entries()) {
    const tone = classifyAccountFlash(prevAccounts.get(email), sig);
    if (tone) {
      flashes.set(email, tone);
    }
  }
  return flashes;
}

function collectSideFlashes(prevSides, nextSides) {
  const flashes = new Map();
  for (const [sideKey, holder] of nextSides.entries()) {
    if (prevSides.has(sideKey) && prevSides.get(sideKey) !== holder) {
      flashes.set(sideKey, holder ? "ok" : "info");
    }
  }
  return flashes;
}

function collectEnteringAlerts(prevAlerts, nextAlerts) {
  const entering = new Set();
  for (const key of nextAlerts) {
    if (!prevAlerts.has(key)) {
      entering.add(key);
    }
  }
  return entering;
}

const ACCOUNT_TARGET = {
  selector: "[data-account-key]",
  dataKey: "accountKey",
  attrName: "data-account-key",
};
const SIDE_TARGET = {
  selector: "[data-side-key]",
  dataKey: "sideKey",
  attrName: "data-side-key",
};

function stampKeyedFlashMap(root, target, flashMap, durationMs, timerSet) {
  if (!flashMap?.size) {
    return;
  }
  for (const node of root.querySelectorAll(target.selector)) {
    const tone = flashMap.get(readAttr(node, target.dataKey, target.attrName));
    if (tone) {
      stampTemporaryAttr(
        node,
        { dataKey: "flash", attrName: "data-flash", value: tone },
        durationMs,
        timerSet,
      );
    }
  }
}

export function stampEnteringAlerts(
  root,
  enteringAlerts,
  durationMs = FLASH_DURATION_MS,
  timerSet,
) {
  if (!root || typeof root.querySelectorAll !== "function" || !enteringAlerts?.size) {
    return;
  }
  for (const node of root.querySelectorAll("[data-alert-key]")) {
    const alertKey = readAttr(node, "alertKey", "data-alert-key");
    if (enteringAlerts.has(alertKey)) {
      stampTemporaryAttr(
        node,
        { dataKey: "entering", attrName: "data-entering", value: "true" },
        durationMs,
        timerSet,
      );
      stampTemporaryAttr(
        node,
        { dataKey: "flash", attrName: "data-flash", value: "warn" },
        durationMs,
        timerSet,
      );
    }
  }
}

export function createChangeTracker(options = {}) {
  const durationMs = Number.isFinite(options.durationMs) ? options.durationMs : FLASH_DURATION_MS;
  let prevAccounts = new Map();
  let prevSides = new Map();
  let prevAlerts = new Set();
  let hasSnapshot = false;
  let localMeta = { machineId: "local", nativeSide: "local" };
  const activeTimers = new Set();

  function clearActiveTimers() {
    for (const timer of activeTimers) {
      clearTimeout(timer ?? undefined);
    }
    activeTimers.clear();
  }

  function diff(dashboard, sides) {
    localMeta = {
      machineId: String(dashboard?.machineId || "local").toLowerCase(),
      nativeSide: localNativeSide(dashboard).toLowerCase(),
    };
    const nextAccounts = buildAccountsMap(dashboard?.accounts);
    const nextSides = buildSidesMap(dashboard, sides);
    const nextAlerts = buildAlertKeys(dashboard);

    if (!hasSnapshot) {
      prevAccounts = nextAccounts;
      prevSides = nextSides;
      prevAlerts = nextAlerts;
      hasSnapshot = true;
      return {
        accountFlashes: new Map(),
        sideFlashes: new Map(),
        enteringAlerts: new Set(),
      };
    }

    const result = {
      accountFlashes: collectAccountFlashes(prevAccounts, nextAccounts),
      sideFlashes: collectSideFlashes(prevSides, nextSides),
      enteringAlerts: collectEnteringAlerts(prevAlerts, nextAlerts),
    };
    prevAccounts = nextAccounts;
    prevSides = nextSides;
    prevAlerts = nextAlerts;
    return result;
  }

  function syncPendingState(root, inFlightActions) {
    if (!root || typeof root.querySelectorAll !== "function") {
      return;
    }
    const actions = normalizeActionList(inFlightActions);
    for (const node of root.querySelectorAll("[data-account-key]")) {
      const email = readAttr(node, "accountKey", "data-account-key");
      if (matchesAccountAction(actions, email)) {
        setAttr(node, "pending", "data-pending", "true");
      } else {
        clearAttr(node, "pending", "data-pending");
      }
    }
    for (const node of root.querySelectorAll("[data-side-key]")) {
      const sideKey = readAttr(node, "sideKey", "data-side-key");
      if (matchesSideAction(actions, sideKey, localMeta)) {
        setAttr(node, "pending", "data-pending", "true");
      } else {
        clearAttr(node, "pending", "data-pending");
      }
    }
  }

  function applyToRoot(root, changes, inFlightActions) {
    clearActiveTimers();
    if (!root || typeof root.querySelectorAll !== "function") {
      return;
    }
    stampKeyedFlashMap(root, ACCOUNT_TARGET, changes?.accountFlashes, durationMs, activeTimers);
    stampKeyedFlashMap(root, SIDE_TARGET, changes?.sideFlashes, durationMs, activeTimers);
    stampEnteringAlerts(root, changes?.enteringAlerts, durationMs, activeTimers);
    syncPendingState(root, inFlightActions);
  }

  function diffAndMark(root, dashboard, sides, inFlightActions) {
    const changes = diff(dashboard, sides);
    applyToRoot(root, changes, inFlightActions);
    return changes;
  }

  return { diff, applyToRoot, syncPendingState, diffAndMark, destroy: clearActiveTimers };
}
