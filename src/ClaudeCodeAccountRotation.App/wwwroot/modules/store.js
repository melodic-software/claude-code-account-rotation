export const VIEW_KEY_V1 = "ccar.view.v1";
export const VIEW_KEY_V2 = "ccar.view.v2";

const VIEW_ORDERS = ["burn", "reset7", "reset5", "left", "name"];
const VIEW_SHOWS = ["all", "usable", "attention", "spent", "paused"];
const VIEW_DENSITIES = ["compact", "detailed"];
const VIEW_THEMES = ["system", "light", "dark"];
const VIEW_SHELLS = ["sidebar", "topbar"];
const UI_PRESETS = ["anthropic", "obsidian", "forest", "high-contrast"];
const UI_DENSITIES = ["comfortable", "compact"];
const UI_TYPOGRAPHIES = ["serif", "sans"];
const PAGE_SIZE_SMALL = 8;
const PAGE_SIZE_MEDIUM = 15;
const PAGE_SIZE_LARGE = 25;
export const VIEW_PAGE_SIZES = ["all", PAGE_SIZE_SMALL, PAGE_SIZE_MEDIUM, PAGE_SIZE_LARGE];
const RETIRED_PAGE_SIZES = { 5: PAGE_SIZE_SMALL, 13: "all" };
const ACTIVE_INTERVAL = { min: 2, max: 60, fallback: 5 };
const CI_OVERRIDE = { min: 70, max: 100, fallback: null };
export const CI_POLICY_RANGES = {
  rotateThresholdPercent: { ...CI_OVERRIDE, fallback: 95 },
  fiveHourThresholdPercent: CI_OVERRIDE,
  sevenDayThresholdPercent: CI_OVERRIDE,
  overlapMaxUsedPercent: { min: 80, max: 99, fallback: 96 },
  activeRefreshIntervalMinutes: ACTIVE_INTERVAL,
  staleThresholdMinutes: { min: 5, max: 1440, fallback: 30 },
  burnNowWindowHours: { min: 1, max: 168, fallback: 36 },
};
export const LOCAL_POLICY_RANGES = {
  fiveHourThresholdPercent: { min: 70, max: 99, fallback: 88 },
  sevenDayThresholdPercent: { min: 70, max: 99, fallback: 94 },
  admitFiveHourMaxPercent: { min: 50, max: 99, fallback: null },
  admitSevenDayMaxPercent: { min: 50, max: 99, fallback: null },
  activeRefreshIntervalMinutes: ACTIVE_INTERVAL,
  cooldownMinutes: { min: 1, max: 60, fallback: 5 },
};
const ACCENT_HUE_MIN = 0;
const ACCENT_HUE_MAX = 360;
export const DEFAULT_ACCENT_HUE = 38;
const RADIUS_LG_MIN = 4;
const RADIUS_LG_MAX = 16;
export const DEFAULT_RADIUS_LG = 12;
const VIEW_LOCATIONS = ["all", "live", "parked", "ci"];
const VIEW_TABS = ["burn", "assign", "fleet", "accounts"];
export const MACHINE_FILTER_BUILTINS = ["all", "local", "ready-here", "needs-login-here"];
const SELECTED_MACHINE_BUILTINS = ["local", "all"];
export const MACHINE_ID_PATTERN = /^[a-z0-9](?:[a-z0-9_-]{0,62}[a-z0-9])?$/;

function pick(list, value) {
  return list.includes(value) ? value : list[0];
}

function clampInt(value, min, max, fallback) {
  const num = Number(value);
  if (!Number.isFinite(num)) {
    return fallback;
  }
  return Math.max(min, Math.min(max, Math.round(num)));
}

function onByDefault(value) {
  return typeof value === "boolean" ? value : true;
}

function offByDefault(value) {
  return typeof value === "boolean" ? value : false;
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

function parseSelectedMachine(value) {
  if (typeof value !== "string") {
    return "local";
  }
  const trimmed = value.trim();
  if (SELECTED_MACHINE_BUILTINS.includes(trimmed)) {
    return trimmed;
  }
  return MACHINE_ID_PATTERN.test(trimmed) ? trimmed : "local";
}

function policyRange(value, { min, max, fallback }) {
  return value == null ? fallback : clampInt(value, min, max, fallback);
}

export function parseAutomationPolicy(raw) {
  const source = typeof raw === "string" ? parseJsonObject(raw) : raw;
  const ci = { ...source, ...source?.ciAutomation };
  const local = source?.localAutomation ?? {};
  const rawWebhook = typeof ci.webhookUrl === "string" ? ci.webhookUrl.trim() : "";
  return {
    rotateThresholdPercent: policyRange(
      ci.rotateThresholdPercent,
      CI_POLICY_RANGES.rotateThresholdPercent,
    ),
    fiveHourThresholdPercent: policyRange(
      ci.fiveHourThresholdPercent,
      CI_POLICY_RANGES.fiveHourThresholdPercent,
    ),
    sevenDayThresholdPercent: policyRange(
      ci.sevenDayThresholdPercent,
      CI_POLICY_RANGES.sevenDayThresholdPercent,
    ),
    overlapMaxUsedPercent: policyRange(
      ci.overlapMaxUsedPercent,
      CI_POLICY_RANGES.overlapMaxUsedPercent,
    ),
    activeRefreshIntervalMinutes: policyRange(
      ci.activeRefreshIntervalMinutes,
      CI_POLICY_RANGES.activeRefreshIntervalMinutes,
    ),
    staleThresholdMinutes: policyRange(
      ci.staleThresholdMinutes,
      CI_POLICY_RANGES.staleThresholdMinutes,
    ),
    burnNowWindowHours: policyRange(ci.burnNowWindowHours, CI_POLICY_RANGES.burnNowWindowHours),
    avoidLocalLiveHolders: onByDefault(ci.avoidLocalLiveHolders),
    apiKeyAutoRotationEnabled: offByDefault(ci.apiKeyAutoRotationEnabled),
    oauthCiAutoRotationEnabled: offByDefault(ci.oauthCiAutoRotationEnabled),
    requeueLimitFailedRuns: onByDefault(ci.requeueLimitFailedRuns),
    allowOverlapFallback: offByDefault(ci.allowOverlapFallback),
    activeRefreshEnabled: offByDefault(ci.activeRefreshEnabled),
    statuslineFailoverEnabled: offByDefault(ci.statuslineFailoverEnabled),
    allowMcpSmartRotate: offByDefault(ci.allowMcpSmartRotate),
    webhookUrl: rawWebhook || null,
    webhookConfigured: Boolean(rawWebhook) || offByDefault(ci.webhookConfigured),
    localAutomation: {
      fiveHourThresholdPercent: policyRange(
        local.fiveHourThresholdPercent,
        LOCAL_POLICY_RANGES.fiveHourThresholdPercent,
      ),
      sevenDayThresholdPercent: policyRange(
        local.sevenDayThresholdPercent,
        LOCAL_POLICY_RANGES.sevenDayThresholdPercent,
      ),
      admitFiveHourMaxPercent: policyRange(
        local.admitFiveHourMaxPercent,
        LOCAL_POLICY_RANGES.admitFiveHourMaxPercent,
      ),
      admitSevenDayMaxPercent: policyRange(
        local.admitSevenDayMaxPercent,
        LOCAL_POLICY_RANGES.admitSevenDayMaxPercent,
      ),
      activeRefreshIntervalMinutes: policyRange(
        local.activeRefreshIntervalMinutes,
        LOCAL_POLICY_RANGES.activeRefreshIntervalMinutes,
      ),
      cooldownMinutes: policyRange(local.cooldownMinutes, LOCAL_POLICY_RANGES.cooldownMinutes),
      enabled: offByDefault(local.enabled),
      includeRemotePeers: offByDefault(local.includeRemotePeers),
      allowMcpLocalSwitch: offByDefault(local.allowMcpLocalSwitch),
      allowMcpPolicyUpdates: offByDefault(local.allowMcpPolicyUpdates),
    },
  };
}

export const DEFAULT_AUTOMATION_POLICY = Object.freeze(parseAutomationPolicy({}));

export function ciThresholds(policy) {
  const base = policy?.rotateThresholdPercent ?? CI_POLICY_RANGES.rotateThresholdPercent.fallback;
  const five = policy?.fiveHourThresholdPercent ?? base;
  const seven = policy?.sevenDayThresholdPercent ?? base;
  const label = five === seven ? `${five}%` : `${five}% (5-hour) / ${seven}% (7-day)`;
  return { five, seven, label };
}

function parseJsonObject(raw) {
  /** @type {any} */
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
    group: onByDefault(stored.group),
    show: pick(VIEW_SHOWS, stored.show),
    density: pick(VIEW_DENSITIES, stored.density),
    theme: pick(VIEW_THEMES, stored.theme),
  };
}

export const FILTER_RESET = Object.freeze({
  statusFilter: "all",
  locationFilter: "all",
  machineFilter: "all",
  search: "",
  page: 1,
});

export const DEFAULT_VIEW_V2 = Object.freeze({
  shell: "sidebar",
  theme: "system",
  preset: "anthropic",
  accentHue: 38,
  density: "comfortable",
  typography: "serif",
  radiusLg: 12,
  selectedMachine: "local",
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
  keyboardShortcuts: true,
  group: true,
  tab: "burn",
});

export function parseViewV2(raw) {
  const stored = parseJsonObject(raw) || {};
  const rawTheme = stored.theme === undefined ? stored.mode : stored.theme;
  return {
    shell: pick(VIEW_SHELLS, stored.shell),
    theme: pick(VIEW_THEMES, rawTheme),
    preset: pick(UI_PRESETS, stored.preset),
    accentHue: clampInt(stored.accentHue, ACCENT_HUE_MIN, ACCENT_HUE_MAX, DEFAULT_ACCENT_HUE),
    density: pick(UI_DENSITIES, stored.density),
    typography: pick(UI_TYPOGRAPHIES, stored.typography),
    radiusLg: clampInt(stored.radiusLg, RADIUS_LG_MIN, RADIUS_LG_MAX, DEFAULT_RADIUS_LG),
    selectedMachine: parseSelectedMachine(stored.selectedMachine),
    page: parsePage(stored.page),
    pageSize: parsePageSize(stored.pageSize),
    sort: pick(VIEW_ORDERS, stored.sort),
    statusFilter: pick(VIEW_SHOWS, stored.statusFilter),
    locationFilter: pick(VIEW_LOCATIONS, stored.locationFilter),
    machineFilter: parseMachineFilter(stored.machineFilter),
    showHolder: onByDefault(stored.showHolder),
    showRemoteHolders: onByDefault(stored.showRemoteHolders),
    showRemotePeersInRail: onByDefault(stored.showRemotePeersInRail),
    showRoles: onByDefault(stored.showRoles),
    showPaceTick: onByDefault(stored.showPaceTick),
    assignGuard: onByDefault(stored.assignGuard),
    keyboardShortcuts: onByDefault(stored.keyboardShortcuts),
    group: onByDefault(stored.group),
    tab: pick(VIEW_TABS, stored.tab),
  };
}

export function uiPreferencesFromState(state) {
  return {
    preset: pick(UI_PRESETS, state?.preset),
    mode: pick(VIEW_THEMES, state?.theme ?? state?.mode),
    accentHue: clampInt(state?.accentHue, ACCENT_HUE_MIN, ACCENT_HUE_MAX, DEFAULT_ACCENT_HUE),
    shell: pick(VIEW_SHELLS, state?.shell),
    density: pick(UI_DENSITIES, state?.density),
    typography: pick(UI_TYPOGRAPHIES, state?.typography),
    radiusLg: clampInt(state?.radiusLg, RADIUS_LG_MIN, RADIUS_LG_MAX, DEFAULT_RADIUS_LG),
  };
}

const UI_ENUM_FIELDS = {
  preset: UI_PRESETS,
  shell: VIEW_SHELLS,
  density: UI_DENSITIES,
  typography: UI_TYPOGRAPHIES,
};

export function statePatchFromUiPreferences(prefs) {
  if (
    !prefs ||
    typeof prefs !== "object" ||
    (Object.hasOwn(prefs, "configured") && !prefs.configured)
  ) {
    return null;
  }
  const patch = {};
  for (const [field, allowed] of Object.entries(UI_ENUM_FIELDS)) {
    if (typeof prefs[field] === "string" && allowed.includes(prefs[field])) {
      patch[field] = prefs[field];
    }
  }
  const modeVal = prefs.mode ?? prefs.theme;
  if (typeof modeVal === "string" && VIEW_THEMES.includes(modeVal)) {
    patch.theme = modeVal;
  }
  if (prefs.accentHue !== undefined && prefs.accentHue !== null && prefs.accentHue !== "") {
    patch.accentHue = clampInt(prefs.accentHue, ACCENT_HUE_MIN, ACCENT_HUE_MAX, DEFAULT_ACCENT_HUE);
  }
  if (prefs.radiusLg !== undefined && prefs.radiusLg !== null && prefs.radiusLg !== "") {
    patch.radiusLg = clampInt(prefs.radiusLg, RADIUS_LG_MIN, RADIUS_LG_MAX, DEFAULT_RADIUS_LG);
  }
  return Object.keys(patch).length ? patch : null;
}

export function hasStoredView(storage) {
  if (!storage) {
    return false;
  }
  try {
    return storage.getItem(VIEW_KEY_V2) != null || storage.getItem(VIEW_KEY_V1) != null;
  } catch {
    return false;
  }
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
      pageSize: detailed ? PAGE_SIZE_SMALL : DEFAULT_VIEW_V2.pageSize,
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
    expandedEmail: null,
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
