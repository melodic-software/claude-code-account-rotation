export const VIEW_KEY_V1 = "ccar.view.v1";
export const VIEW_KEY_V2 = "ccar.view.v2";

const VIEW_ORDERS = ["burn", "reset7", "reset5", "left", "name"];
const VIEW_SHOWS = ["all", "usable", "attention", "spent", "paused"];
const VIEW_DENSITIES = ["compact", "detailed"];
const VIEW_THEMES = ["system", "light", "dark"];
const VIEW_SHELLS = ["sidebar", "topbar"];
export const VIEW_PAGE_SIZES = ["all", 8, 15, 25];
const RETIRED_PAGE_SIZES = { 5: 8, 13: "all" };
const VIEW_LOCATIONS = ["all", "live", "parked", "ci"];
const VIEW_TABS = ["burn", "assign", "fleet", "accounts"];
const MACHINE_FILTER_BUILTINS = ["all", "local", "ready-here", "needs-login-here"];
export const MACHINE_ID_PATTERN = /^[a-z0-9](?:[a-z0-9_-]{0,62}[a-z0-9])?$/;

function pick(list, value) {
  return list.includes(value) ? value : list[0];
}

function parseMachineFilter(value) {
  if (typeof value !== "string") {
    return "all";
  }
  const trimmed = value.trim();
  if (MACHINE_FILTER_BUILTINS.includes(trimmed)) {
    return trimmed;
  }
  return MACHINE_ID_PATTERN.test(trimmed) ? trimmed : "all";
}

function parseJsonObject(raw) {
  let stored = null;
  try {
    stored = JSON.parse(raw);
  } catch {
    stored = null;
  }
  if (!stored || typeof stored !== "object" || Array.isArray(stored)) {
    return null;
  }
  return stored;
}

function parsePageSize(value) {
  if (value === "all") {
    return "all";
  }
  const numeric = Number(value);
  if (Object.hasOwn(RETIRED_PAGE_SIZES, numeric)) {
    return RETIRED_PAGE_SIZES[numeric];
  }
  return VIEW_PAGE_SIZES.includes(numeric) ? numeric : "all";
}

function parsePage(value) {
  const numeric = Number(value);
  return Number.isInteger(numeric) && numeric >= 1 ? numeric : 1;
}

export function parseView(raw) {
  const stored = parseJsonObject(raw) || {};
  return {
    order: pick(VIEW_ORDERS, stored.order),
    group: typeof stored.group === "boolean" ? stored.group : true,
    show: pick(VIEW_SHOWS, stored.show),
    density: pick(VIEW_DENSITIES, stored.density),
    theme: pick(VIEW_THEMES, stored.theme),
  };
}

export function readView(storage) {
  try {
    return parseView(storage ? storage.getItem(VIEW_KEY_V1) : null);
  } catch {
    return parseView(null);
  }
}

export function writeView(storage, view) {
  try {
    storage.setItem(VIEW_KEY_V1, JSON.stringify(parseView(JSON.stringify(view))));
    return true;
  } catch {
    return false;
  }
}

export const DEFAULT_VIEW_V2 = Object.freeze({
  shell: "sidebar",
  theme: "system",
  page: 1,
  pageSize: "all",
  sort: "burn",
  statusFilter: "all",
  locationFilter: "all",
  machineFilter: "all",
  showHolder: true,
  showRemoteHolders: true,
  showRemotePeersInRail: true,
  showRoles: true,
  showPaceTick: true,
  assignGuard: true,
  group: true,
  tab: "burn",
});

export function parseViewV2(raw) {
  const stored = parseJsonObject(raw) || {};
  return {
    shell: pick(VIEW_SHELLS, stored.shell),
    theme: pick(VIEW_THEMES, stored.theme),
    page: parsePage(stored.page),
    pageSize: parsePageSize(stored.pageSize),
    sort: pick(VIEW_ORDERS, stored.sort),
    statusFilter: pick(VIEW_SHOWS, stored.statusFilter),
    locationFilter: pick(VIEW_LOCATIONS, stored.locationFilter),
    machineFilter: parseMachineFilter(stored.machineFilter),
    showHolder: typeof stored.showHolder === "boolean" ? stored.showHolder : true,
    showRemoteHolders:
      typeof stored.showRemoteHolders === "boolean" ? stored.showRemoteHolders : true,
    showRemotePeersInRail:
      typeof stored.showRemotePeersInRail === "boolean" ? stored.showRemotePeersInRail : true,
    showRoles: typeof stored.showRoles === "boolean" ? stored.showRoles : true,
    showPaceTick: typeof stored.showPaceTick === "boolean" ? stored.showPaceTick : true,
    assignGuard: typeof stored.assignGuard === "boolean" ? stored.assignGuard : true,
    group: typeof stored.group === "boolean" ? stored.group : true,
    tab: pick(VIEW_TABS, stored.tab),
  };
}

export function migrateV1ToV2(v1Raw) {
  const v1 = parseView(v1Raw);
  const detailed = v1.density === "detailed";
  return parseViewV2(
    JSON.stringify({
      ...DEFAULT_VIEW_V2,
      theme: v1.theme,
      sort: v1.order,
      statusFilter: v1.show,
      group: v1.group,
      showRoles: true,
      showHolder: detailed ? true : DEFAULT_VIEW_V2.showHolder,
      pageSize: detailed ? 8 : DEFAULT_VIEW_V2.pageSize,
    }),
  );
}

export function readViewV2(storage) {
  if (!storage) {
    return { ...DEFAULT_VIEW_V2 };
  }
  try {
    const rawV2 = storage.getItem(VIEW_KEY_V2);
    if (rawV2 !== null && rawV2 !== undefined) {
      return parseViewV2(rawV2);
    }
    const rawV1 = storage.getItem(VIEW_KEY_V1);
    if (rawV1 !== null && rawV1 !== undefined) {
      return migrateV1ToV2(rawV1);
    }
    return { ...DEFAULT_VIEW_V2 };
  } catch {
    return { ...DEFAULT_VIEW_V2 };
  }
}

export function writeViewV2(storage, state) {
  if (!storage) {
    return false;
  }
  try {
    const clean = parseViewV2(JSON.stringify(state));
    storage.setItem(VIEW_KEY_V2, JSON.stringify(clean));
    return true;
  } catch {
    return false;
  }
}

export function createStore(storage) {
  let state = {
    ...readViewV2(storage),
    search: "",
    inspector: null,
  };
  const listeners = new Set();

  function getState() {
    return state;
  }

  function setState(patch) {
    const next = { ...state, ...patch };
    const persistedKeysChanged = Object.keys(DEFAULT_VIEW_V2).some(
      (key) => next[key] !== state[key],
    );
    state = next;
    if (persistedKeysChanged) {
      writeViewV2(storage, state);
    }
    for (const listener of listeners) {
      listener(state);
    }
  }

  function subscribe(listener) {
    listeners.add(listener);
    return () => listeners.delete(listener);
  }

  return { getState, setState, subscribe };
}
