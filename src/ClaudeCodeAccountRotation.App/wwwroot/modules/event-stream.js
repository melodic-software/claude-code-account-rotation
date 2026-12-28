import { refused } from "./roles.js";

export const SSE_DEBOUNCE_MS = 200;
const EVENT_SOURCE_CLOSED = 2;
const RECONNECT_BASE_MS = 1000;
const RECONNECT_MAX_MS = 30000;
const JITTER_MIN = 0.8;
const JITTER_SPAN = 0.4;

export const SSE_INVALIDATION_EVENTS = Object.freeze([
  "roster_changed",
  "quota_updated",
  "quota_merged",
  "refresh_state",
  "refresh_failed",
  "local_threshold_hit",
  "local_rotation_failed",
  "ci_rotation_failed",
  "overlap_fallback_used",
  "fleet_exhausted",
  "alerts_changed",
  "peer_synced",
  "peer_online",
  "peer_offline",
  "side_changed",
  "settings_changed",
  "credentials_changed",
  "ci_rotated",
  "account_switched",
  "resync_required",
]);

const HOUSEKEEPING_EVENTS = new Set([
  "roster_changed",
  "credentials_changed",
  "ci_rotated",
  "account_switched",
  "resync_required",
]);

const FLEET_CONFIG_EVENTS = new Set([
  "peer_synced",
  "peer_online",
  "peer_offline",
  "side_changed",
  "settings_changed",
  "resync_required",
]);

export function classifyInvalidationEvents(eventTypes) {
  const list = Array.isArray(eventTypes) ? eventTypes : [];
  return {
    settings: list.includes("settings_changed"),
    housekeeping: list.some((type) => HOUSEKEEPING_EVENTS.has(type)),
    fleetConfig: list.some((type) => FLEET_CONFIG_EVENTS.has(type)),
    diagnostics: list.length > 0,
  };
}

export function createEventStream(options = {}) {
  const url = options.url || "/api/events";
  const debounceMs = Number.isFinite(options.debounceMs) ? options.debounceMs : SSE_DEBOUNCE_MS;
  const reconnectBaseMs = Number.isFinite(options.reconnectBaseMs)
    ? options.reconnectBaseMs
    : RECONNECT_BASE_MS;
  const reconnectMaxMs = Number.isFinite(options.reconnectMaxMs)
    ? options.reconnectMaxMs
    : RECONNECT_MAX_MS;
  const onInvalidate = options.onInvalidate;
  const onConnectionChange = options.onConnectionChange;
  const win = options.win ?? (typeof window === "undefined" ? null : window);
  const doc = options.doc ?? (typeof document === "undefined" ? null : document);

  /** @type {any} */
  let source = null;
  let connected = false;
  let hasConnectedOnce = false;
  let sawError = false;
  let stopped = false;
  let listenersBound = false;
  /** @type {ReturnType<typeof setTimeout> | null} */
  let debounceTimer = null;
  /** @type {ReturnType<typeof setTimeout> | null} */
  let reconnectTimer = null;
  let reconnectAttempt = 0;
  const pendingTypes = new Set();

  function flush() {
    debounceTimer = null;
    if (!pendingTypes.size) {
      return;
    }
    const types = Array.from(pendingTypes);
    pendingTypes.clear();
    onInvalidate?.(types);
  }

  function schedule(eventType) {
    pendingTypes.add(eventType);
    clearTimeout(debounceTimer ?? undefined);
    debounceTimer = setTimeout(flush, debounceMs);
  }

  function scheduleReconnect() {
    if (stopped || reconnectTimer) {
      return;
    }
    const baseDelay = Math.min(reconnectMaxMs, reconnectBaseMs * 2 ** reconnectAttempt);
    const jittered = Math.round(baseDelay * (JITTER_MIN + Math.random() * JITTER_SPAN));
    const delay = Math.max(1, Math.min(reconnectMaxMs, jittered));
    reconnectAttempt += 1;
    reconnectTimer = setTimeout(() => {
      reconnectTimer = null;
      if (!stopped) {
        start();
      }
    }, delay);
  }

  function handlePageHide() {
    if (source) {
      source.close?.();
      source = null;
    }
    if (connected) {
      connected = false;
      onConnectionChange?.(false, { isReconnect: false });
    }
  }

  function handleVisibilityChange() {
    if (stopped || doc?.hidden) {
      return;
    }
    if (!source || source.readyState === EVENT_SOURCE_CLOSED) {
      if (source) {
        source.close?.();
        source = null;
      }
      start();
    }
  }

  function bindLifecycleListeners() {
    if (listenersBound) {
      return;
    }
    listenersBound = true;
    win?.addEventListener?.("pagehide", handlePageHide);
    doc?.addEventListener?.("visibilitychange", handleVisibilityChange);
  }

  function unbindLifecycleListeners() {
    if (!listenersBound) {
      return;
    }
    listenersBound = false;
    win?.removeEventListener?.("pagehide", handlePageHide);
    doc?.removeEventListener?.("visibilitychange", handleVisibilityChange);
  }

  function handleOpen() {
    clearTimeout(reconnectTimer ?? undefined);
    reconnectTimer = null;
    reconnectAttempt = 0;
    const isReconnect = hasConnectedOnce || sawError;
    hasConnectedOnce = true;
    sawError = false;
    connected = true;
    onConnectionChange?.(true, { isReconnect });
  }

  function handleError() {
    sawError = true;
    connected = false;
    onConnectionChange?.(false, { isReconnect: false });
    if (source && source.readyState === EVENT_SOURCE_CLOSED) {
      source.close?.();
      source = null;
      scheduleReconnect();
    }
  }

  function start() {
    stopped = false;
    clearTimeout(reconnectTimer ?? undefined);
    reconnectTimer = null;
    bindLifecycleListeners();
    if (source) {
      return true;
    }
    const Ctor = options.EventSourceCtor || globalThis.EventSource;
    if (typeof Ctor !== "function") {
      return false;
    }
    source = new Ctor(url);
    source.onopen = handleOpen;
    source.onerror = handleError;
    for (const eventType of SSE_INVALIDATION_EVENTS) {
      source.addEventListener?.(eventType, () => schedule(eventType));
    }
    return true;
  }

  function stop() {
    stopped = true;
    unbindLifecycleListeners();
    clearTimeout(debounceTimer ?? undefined);
    debounceTimer = null;
    clearTimeout(reconnectTimer ?? undefined);
    reconnectTimer = null;
    reconnectAttempt = 0;
    pendingTypes.clear();
    if (source) {
      source.close?.();
      source = null;
    }
    if (connected) {
      connected = false;
      onConnectionChange?.(false, { isReconnect: false });
    }
  }

  function isConnected() {
    return connected;
  }

  return { start, stop, isConnected, flush };
}

const accountPath = (email, suffix = "") => `/api/accounts/${encodeURIComponent(email)}${suffix}`;
const sidePath = (side, suffix) => `/api/sides/${encodeURIComponent(side)}${suffix}`;
const killSwitchKey = (item) =>
  `${String(item.scope || "").toLowerCase()}|${String(item.owner || "").toLowerCase()}|${String(item.name || "").toLowerCase()}`;

export function attachViewApi(api) {
  if (!api || typeof api !== "object") {
    return api;
  }
  /** @type {any} */
  let lastRoleCheck = null;
  const toastResult = (res, okText, okKind = "ok") =>
    api.showToast?.(res.ok ? okText : refused(res.body), res.ok ? okKind : "error");
  const postToast = (path, okText, key) =>
    api.mutate(path, "POST", null, (res) => toastResult(res, okText), key);

  const methods = {
    startSide: (side) => api.mutate(sidePath(side, "/start"), "POST", null, null, `start:${side}`),
    loginFromSide: (side, email, onSession) => {
      let released = false;
      return api
        .mutate(
          sidePath(side, "/release"),
          "POST",
          null,
          (res) => {
            released = res.ok;
            if (!released) {
              api.showToast?.(refused(res.body), "error");
            }
          },
          `release:${side}`,
        )
        .then(() => (released ? api.startLogin(email, onSession) : null));
    },
    refreshAll: () => postToast("/api/refresh", "Refresh started", "refresh:all"),
    refreshAccount: (e) => postToast(accountPath(e, "/refresh"), "Refresh started", `refresh:${e}`),
    adopt: (e) => postToast(accountPath(e, "/adopt-live"), `${e} is on the roster`, `adopt:${e}`),
    setPaused: (e, paused) =>
      api.mutate(
        accountPath(e),
        "PATCH",
        { paused },
        (r) =>
          toastResult(r, paused ? `${e} is out of the rotation` : `${e} is back in the rotation`),
        `pause:${e}`,
      ),
    openAccountPage: (e, page, title) =>
      api.mutate(
        accountPath(e, "/console-page"),
        "POST",
        { page },
        (r) => toastResult(r, `Opened ${title} in ${e}'s browser profile.`),
        `console-page:${e}:${page}`,
      ),
    assignToBestSpare: (a) =>
      api.mutate(
        accountPath(a.spare, "/assign"),
        "POST",
        a.body,
        (r) =>
          api.showToast?.(
            r.ok ? r.body.message : refused(r.body),
            r.ok ? (r.body.failed ? "warn" : "ok") : "error",
          ),
        `assign-spare:${a.spare}:${a.body?.role?.tokenSecret || a.label || ""}`,
      ),
    checkRoles: (org) =>
      api
        .send("/api/roles/check", "POST", { organization: String(org || "").trim() })
        .then((res) => {
          if (res.ok) {
            lastRoleCheck = res.body;
          }
          return res;
        }),
    getLastRoleCheck: () => lastRoleCheck,
    updateKillSwitch: (updated) => {
      if (!updated || !Array.isArray(lastRoleCheck?.killSwitches)) {
        return;
      }
      const key = killSwitchKey(updated);
      const index = lastRoleCheck.killSwitches.findIndex((item) => killSwitchKey(item) === key);
      if (index >= 0) {
        lastRoleCheck.killSwitches[index] = updated;
      }
    },
  };
  for (const [name, fn] of Object.entries(methods)) {
    if (typeof api[name] !== "function") {
      api[name] = fn;
    }
  }
  return api;
}
