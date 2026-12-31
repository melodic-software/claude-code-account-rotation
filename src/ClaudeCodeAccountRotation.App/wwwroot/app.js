(() => {
  if (typeof document === "undefined") {
    const domain = require("./modules/domain.js");
    const roles = require("./modules/roles.js");
    const store = require("./modules/store.js");
    module.exports = { ...domain, ...roles, ...store, takeTokenFromHash };
    return;
  }

  const POLL_MS = 10000;
  const FAST_POLL_MS = 2000;
  const SSE_HEARTBEAT_POLL_MS = 60000;
  const READ_TIMEOUT_MS = 15000;
  const MUTATION_TIMEOUT_MS = 90000;
  const MS_PER_SECOND = 1000;
  const HUE_MAX = 360;
  const RADIUS_MIN = 4;
  const RADIUS_MAX = 16;
  const RADIUS_MD_STEP = 4;
  const RADIUS_SM_MIN = 3;
  const RADIUS_SM_STEP = 6;
  const ERROR_PREVIEW_CHARS = 200;
  const HTTP_UNAUTHORIZED = 401;
  const HTTP_NOT_FOUND = 404;

  applySavedThemeSync();

  const tokenMeta = document.querySelector('meta[name="ccar-instance-token"]');
  let instanceToken = (tokenMeta?.getAttribute("content") || "").trim();
  let tokenAttempted = false;
  const inFlightActions = new Map();
  const actionOutcomes = new Map();
  let actionSeq = 0;
  let traceSeq = 0;
  /** @type {any} */
  let activeActionCtx = null;
  /** @type {ReturnType<typeof setTimeout> | null} */
  let polling = null;
  let currentPollMs = POLL_MS;
  let sseConnected = false;
  let refreshInFlight = false;
  let refreshPending = false;
  let sseRefreshPending = false;
  /** @type {ReturnType<typeof setTimeout> | null} */
  let retryTimer = null;
  /** @type {any} */
  let bootstrapInFlight = null;
  let booted = false;
  /** @type {any} */
  let lastDashboard = null;
  let lastSides = [];
  let profileCatalog = [];
  /** @type {any} */
  let hooks = null;
  const toast = document.getElementById("toast");

  function randomHex(len) {
    const bytes = new Uint8Array(len);
    if (typeof globalThis.crypto?.getRandomValues === "function") {
      globalThis.crypto.getRandomValues(bytes);
    } else {
      traceSeq += 1;
      for (let i = 0; i < len; i += 1) bytes[i] = ((Date.now() + (traceSeq + i) * 31) ^ i) & 255;
    }
    if (bytes.every((b) => b === 0)) bytes[len - 1] = 1;
    return Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
  }

  function mintTraceContext() {
    if (typeof hooks?.mintTraceContext === "function") return hooks.mintTraceContext();
    const [traceId, spanId] = [randomHex(16), randomHex(8)];
    return { traceId, spanId, traceparent: `00-${traceId}-${spanId}-01` };
  }

  function applySavedPrefs(root, p) {
    const attrs = [
      ["data-theme", p.theme || p.mode, ["light", "dark"]],
      ["data-preset", p.preset, ["anthropic", "obsidian", "forest", "high-contrast"]],
      ["data-density", p.density, ["comfortable", "compact"]],
      ["data-typography", p.typography, ["serif", "sans"]],
    ];
    for (const [name, val, allowed] of attrs) {
      if (allowed.includes(val)) root.setAttribute(name, val);
    }
    if (p.shell === "sidebar" || p.shell === "topbar") {
      document.getElementById("app-shell")?.setAttribute("data-shell", p.shell);
    }
    const setProp = root.style?.setProperty?.bind(root.style);
    if (!setProp) return;
    if (Number.isFinite(Number(p.accentHue))) {
      setProp("--hue", String(Math.max(0, Math.min(HUE_MAX, Math.round(Number(p.accentHue))))));
    }
    if (Number.isFinite(Number(p.radiusLg))) {
      const rad = Math.max(RADIUS_MIN, Math.min(RADIUS_MAX, Math.round(Number(p.radiusLg))));
      setProp("--radius-lg", `${rad}px`);
      setProp("--radius-md", `${Math.max(RADIUS_MIN, rad - RADIUS_MD_STEP)}px`);
      setProp("--radius-sm", `${Math.max(RADIUS_SM_MIN, rad - RADIUS_SM_STEP)}px`);
    }
  }

  function applySavedThemeSync() {
    try {
      const raw =
        window.localStorage?.getItem("ccar.view.v2") ||
        window.localStorage?.getItem("ccar.view.v1");
      const parsed = raw ? JSON.parse(raw) : null;
      if (parsed && typeof parsed === "object") applySavedPrefs(document.documentElement, parsed);
    } catch {
      return;
    }
  }

  function takeTokenFromHash(loc, hist) {
    const prefix = "#t=";
    if (loc.hash.indexOf(prefix) !== 0) return "";
    const raw = loc.hash.slice(prefix.length);
    hist.replaceState(null, "", loc.pathname + loc.search);
    try {
      return decodeURIComponent(raw).trim();
    } catch {
      return "";
    }
  }

  const notifyBusy = () => hooks?.onBusyChange?.(inFlightActions.size > 0, inFlightActions);
  const withBearer = (headers) => ({ ...headers, Authorization: `Bearer ${instanceToken}` });
  const refused = (b) =>
    hooks?.refused?.(b) || `Refused: ${b?.message || b?.error || b?.refusal || "unknown reason"}`;
  const errorMessage = (error) => String(error?.message || error);
  const askConfirm = (options) => {
    const text =
      typeof options === "string"
        ? options
        : [options?.title, options?.body].filter(Boolean).join("\n\n");
    const decision = hooks?.confirmAction
      ? hooks.confirmAction(options)
      : typeof window !== "undefined" && Boolean(window.confirm?.(text));
    return Promise.resolve(decision).then((confirmed) => {
      hooks?.onConfirm?.(options, Boolean(confirmed));
      return confirmed;
    });
  };

  function showToast(text, kind, options) {
    hooks?.onToast?.(text, kind || "info");
    if (!toast) return;
    if (hooks?.pushToast) {
      hooks.pushToast(toast, text, kind, options);
      return;
    }
    const item = mk("div", { className: `toast-item${kind ? ` ${kind}` : ""}`, textContent: text });
    item.setAttribute("role", "status");
    toast.replaceChildren(item);
    toast.hidden = false;
  }

  const mk = (tag, props = {}) => Object.assign(document.createElement(tag), props);
  const addChildren = (parent, items) => {
    for (const item of items) parent.appendChild(item);
  };
  const loseToken = (rejected) => {
    instanceToken = "";
    hooks?.onAuthLost?.();
    showTokenForm(
      rejected
        ? "That token was rejected. Copy the current token from instance.url (line 2) or reopen with --open."
        : "",
    );
  };

  function setTokenFormError(errNode, inputNode, text) {
    if (!errNode) return;
    errNode.textContent = text || "";
    errNode.hidden = !text;
    if (text) {
      inputNode?.setAttribute("aria-invalid", "true");
      inputNode?.setAttribute("aria-describedby", errNode.id);
    } else {
      inputNode?.removeAttribute("aria-invalid");
    }
  }

  function buildTokenForm() {
    const main = mk("main", { id: "instance-token-main", className: "instance-token-main" });
    const form = mk("form", { id: "instance-token", className: "roster-form instance-token" });
    const label = mk("label", { className: "field" });
    const input = mk("input", {
      id: "instance-token-input",
      type: "text",
      autocomplete: "off",
      spellcheck: false,
      placeholder: "Paste the instance token",
    });
    const err = mk("p", { id: "instance-token-error", className: "field-error", hidden: true });
    err.setAttribute("role", "alert");
    addChildren(label, [mk("span", { textContent: "Instance token" }), input]);
    addChildren(form, [
      mk("h1", { textContent: "Account rotation" }),
      mk("p", {
        className: "muted",
        textContent: "Paste the instance token from instance.url (line 2) to open the dashboard.",
      }),
      label,
      err,
      mk("button", { type: "submit", className: "btn primary", textContent: "Continue" }),
    ]);
    form.addEventListener("submit", (event) => {
      event.preventDefault();
      const value = input.value.trim();
      if (!value) {
        setTokenFormError(
          err,
          input,
          "Paste the instance token from instance.url before continuing.",
        );
        input.focus?.();
        return;
      }
      setTokenFormError(err, input, "");
      tokenAttempted = true;
      instanceToken = value;
      form.hidden = true;
      main.hidden = true;
      void bootstrap();
    });
    main.appendChild(form);
    document.body.insertBefore(main, document.body.firstChild);
    return form;
  }

  const byId = (id) => document.getElementById(id);
  const setHidden = (id, hidden) => {
    const node = byId(id);
    if (node) node.hidden = hidden;
  };
  const revealAppShell = () => {
    setHidden("app-shell", false);
    setHidden("instance-token", true);
    setHidden("instance-token-main", true);
  };
  const showTokenForm = (errorText) => {
    setHidden("app-shell", true);
    const form = byId("instance-token") || buildTokenForm();
    setTokenFormError(byId("instance-token-error"), byId("instance-token-input"), errorText);
    setHidden("instance-token-main", false);
    form.hidden = false;
  };

  async function readResponsePayload(response) {
    if (typeof response.text !== "function") {
      return response.json().catch(() => ({ error: `HTTP ${response.status}` }));
    }
    const raw = await response.text();
    try {
      return raw ? JSON.parse(raw) : {};
    } catch {
      return { error: raw.slice(0, ERROR_PREVIEW_CHARS) || `HTTP ${response.status}` };
    }
  }

  const isTimeoutAbort = (error, controller, callerSignal) =>
    error instanceof Error &&
    error.name === "AbortError" &&
    controller.signal.aborted &&
    !callerSignal?.aborted;

  async function fetchWithTimeout(path, options, timeoutMs) {
    const ms = Number.isFinite(timeoutMs) && timeoutMs > 0 ? timeoutMs : READ_TIMEOUT_MS;
    if (typeof AbortController !== "function") return fetch(path, options);
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), ms);
    const callerSignal = options?.signal;
    const signal =
      callerSignal && typeof AbortSignal?.any === "function"
        ? AbortSignal.any([callerSignal, controller.signal])
        : controller.signal;
    try {
      return await fetch(path, { ...options, signal });
    } catch (error) {
      if (isTimeoutAbort(error, controller, callerSignal)) {
        throw new Error(`Request timed out after ${Math.round(ms / MS_PER_SECOND)} s`);
      }
      throw error;
    } finally {
      clearTimeout(timer ?? undefined);
    }
  }

  const MAX_ACTION_HEADER_LEN = 80;
  const SAFE_TOKEN = /[^A-Za-z0-9._-]/g;
  const clampAction = (s) => s.slice(0, MAX_ACTION_HEADER_LEN);

  function sanitizeRoutePath(path) {
    return String(path || "")
      .replace(/\?.*/s, "")
      .replace(/\/(?:api\/)?accounts\/[^/]+/gi, (m) =>
        m.toLowerCase().startsWith("/api/") ? "/api/accounts/:account" : "/accounts/:account",
      )
      .replace(/[^/]*(@|%40|%2540)[^/]*/gi, ":account")
      .replace(/[^ -~]/g, "");
  }

  function sanitizeColonAction(raw, colon) {
    const head = raw.slice(0, colon).replace(SAFE_TOKEN, "") || "action";
    const rest = raw.slice(colon + 1);
    if (/^[A-Za-z]:[\\/]|[\\/]|[^ -~]/.test(rest)) return `${head}:target`;
    const second = rest.split(":")[0];
    const safe = /(@|%40)/i.test(second) ? "target" : second.replace(SAFE_TOKEN, "") || "target";
    return clampAction(`${head}:${safe}`);
  }

  function sanitizeActionHeader(action, method, path) {
    const raw = String(action || "").trim();
    if (!raw) {
      const verb = String(method || "GET").toUpperCase();
      return clampAction(`${verb} ${sanitizeRoutePath(path)}`.trim()) || "request";
    }
    const route = /^(GET|POST|PUT|PATCH|DELETE|HEAD)[:\s]+(\/.*)$/i.exec(raw);
    if (route) return clampAction(`${route[1]?.toUpperCase()} ${sanitizeRoutePath(route[2])}`);
    const colon = raw.indexOf(":");
    if (colon > 0) return sanitizeColonAction(raw, colon);
    return /(@|%40|[\\/]|[^ -~])/i.test(raw)
      ? "action"
      : clampAction(raw.replace(SAFE_TOKEN, "")) || "request";
  }

  function recordActionOutcome(tp, opts, res) {
    const tracked = tp && !opts.skipActionTrack ? actionOutcomes.get(tp) : null;
    if (tracked) {
      tracked.lastHttp = {
        ok: res.ok,
        status: res.status,
        summary: res.ok ? undefined : refused(res.body),
      };
    }
  }

  function buildSendInit(path, method, body, opts, traceparent) {
    const extra = opts.omitSameOrigin ? {} : { "X-Claude-Code-Account-Rotation": "1" };
    if (body) extra["Content-Type"] = "application/json";
    const headers = withBearer({
      Accept: "application/json",
      traceparent: traceparent || mintTraceContext().traceparent,
      "X-CCAR-Action": sanitizeActionHeader(opts.actionKey || activeActionCtx?.key, method, path),
      ...extra,
    });
    return {
      method,
      headers,
      ...(body ? { body: typeof body === "string" ? body : JSON.stringify(body) } : {}),
      ...(opts.keepalive ? { keepalive: true } : {}),
      ...(opts.signal ? { signal: opts.signal } : {}),
    };
  }

  const normalizeSendOpts = (t) => (t && typeof t === "object" ? t : { timeoutMs: t });

  async function send(path, method, body, timeoutOrOptions) {
    const opts = normalizeSendOpts(timeoutOrOptions);
    if (!instanceToken) {
      if (!opts.silent) showTokenForm();
      return { ok: false, status: HTTP_UNAUTHORIZED, body: { error: "unauthorized" } };
    }
    const tp = opts.traceparent || activeActionCtx?.traceparent;
    const defaultMs = method === "GET" || method === "HEAD" ? READ_TIMEOUT_MS : MUTATION_TIMEOUT_MS;
    const init = buildSendInit(path, method, body, opts, tp);
    const response = await fetchWithTimeout(path, init, opts.timeoutMs || defaultMs);
    if (response.status === HTTP_UNAUTHORIZED && !opts.silent) loseToken(tokenAttempted);
    const res = {
      ok: response.ok,
      status: response.status,
      body: await readResponsePayload(response),
    };
    recordActionOutcome(tp, opts, res);
    return res;
  }

  function runAction(key, work) {
    if (key && inFlightActions.has(key)) {
      return Promise.resolve({ skipped: true });
    }
    actionSeq += 1;
    const lockKey = key || `action:${actionSeq}`;
    const trace = mintTraceContext();
    const startedAt = Date.now();
    /** @type {{ lastHttp: any }} */
    const outcomeEntry = { lastHttp: null };
    inFlightActions.set(lockKey, startedAt);
    actionOutcomes.set(trace.traceparent, outcomeEntry);
    notifyBusy();
    const prevCtx = activeActionCtx;
    activeActionCtx = { key: lockKey, ...trace };
    let pending;
    try {
      pending = Promise.resolve(work(trace));
    } catch (error) {
      pending = Promise.reject(error);
    } finally {
      activeActionCtx = prevCtx;
    }
    const emit = (ok, summary) => {
      const { traceId, spanId } = trace;
      const durationMs = Date.now() - startedAt;
      hooks?.onActionComplete?.({ action: lockKey, traceId, spanId, durationMs, ok, summary });
    };
    return pending
      .then((outcome) => {
        const http = outcomeEntry.lastHttp;
        emit(http ? http.ok : true, http && !http.ok ? http.summary : undefined);
        return outcome;
      })
      .catch((error) => {
        const msg = errorMessage(error);
        emit(false, msg);
        showToast(`Request failed: ${msg}`, "error");
        return { failed: true };
      })
      .finally(() => {
        actionOutcomes.delete(trace.traceparent);
        inFlightActions.delete(lockKey);
        notifyBusy();
      });
  }

  function mutate(path, method, body, onDone, actionKey) {
    return runAction(actionKey || `${method}:${path}`, (trace) =>
      send(path, method, body, { actionKey, traceparent: trace?.traceparent }).then((result) => {
        if (onDone) return onDone(result, trace);
        if (!result.ok) showToast(refused(result.body), "error");
        return null;
      }),
    ).then((outcome) =>
      outcome?.skipped
        ? outcome
        : refresh(true).then(() => (outcome?.failed ? outcome : undefined)),
    );
  }

  async function fetchJson(path, timeoutMs) {
    const res = await send(path, "GET", null, {
      timeoutMs,
      actionKey: `GET ${path}`,
      omitSameOrigin: true,
    });
    const unauthorized = res.status === HTTP_UNAUTHORIZED;
    return {
      ok: !unauthorized && res.ok,
      unauthorized,
      status: res.status,
      data: res.ok ? res.body : undefined,
    };
  }

  const pollTick = () => !document.hidden && !refreshInFlight && void refresh(false);
  const refreshWhenVisible = () => !document.hidden && booted && void refresh(false);
  const desiredPollMs = () =>
    lastDashboard?.refresh?.inProgress
      ? FAST_POLL_MS
      : sseConnected
        ? SSE_HEARTBEAT_POLL_MS
        : POLL_MS;

  function syncPollCadence() {
    const nextMs = desiredPollMs();
    if (!polling || nextMs === currentPollMs) return;
    clearInterval(polling ?? undefined);
    currentPollMs = nextMs;
    polling = setInterval(pollTick, currentPollMs);
  }

  const okArray = (res) => (res.ok && Array.isArray(res.data) ? res.data : []);
  const failRead = (error = "") => ({ ok: false, status: 0, data: null, error });
  const readSafe = (p) => fetchJson(p).catch((e) => failRead(errorMessage(e)));

  async function loadAndPublishDashboard(force) {
    const dash = await fetchJson("/api/dashboard");
    if (dash.unauthorized) return;
    if (!dash.ok) {
      hooks?.onConnectionState?.(false, `HTTP ${dash.status || "error"}`);
      return;
    }
    hooks?.onConnectionState?.(true, "");
    lastDashboard = dash.data;
    syncPollCadence();
    if (Array.isArray(lastDashboard?.sides)) {
      lastSides = lastDashboard.sides;
    } else {
      const sidesRes = await fetchJson("/api/sides");
      if (sidesRes.unauthorized) return;
      lastSides = okArray(sidesRes);
    }
    hooks?.onDashboard(lastDashboard, lastSides, undefined, Boolean(force));
  }

  async function refresh(force = false) {
    if (!instanceToken) return;
    if (refreshInFlight) {
      refreshPending = refreshPending || Boolean(force);
      return;
    }
    refreshInFlight = true;
    try {
      await loadAndPublishDashboard(force);
    } catch (error) {
      hooks?.onConnectionState?.(false, errorMessage(error));
    } finally {
      refreshInFlight = false;
      if (refreshPending || sseRefreshPending) {
        const nextForce = refreshPending;
        refreshPending = false;
        sseRefreshPending = false;
        void refresh(nextForce);
      }
    }
  }

  function queueSseRefresh() {
    if (refreshInFlight) sseRefreshPending = true;
    else void refresh(false);
  }

  const api = {
    isBusy: () => inFlightActions.size > 0,
    isActionInFlight: (key) => inFlightActions.has(key),
    getInFlightActions: () => Array.from(inFlightActions.keys()),
    runAction,
    confirm: askConfirm,
    send,
    mutate,
    showToast,
    refresh,
    getProfiles: () => profileCatalog,
    refreshBrowserProfiles: async () => {
      const res = await fetchJson("/api/browser-profiles").catch(() => failRead());
      if (res.ok && Array.isArray(res.data)) {
        profileCatalog = res.data;
      } else if (!res.ok && !res.unauthorized) {
        showToast(
          `Could not reload browser profiles (${res.status ? `HTTP ${res.status}` : "request failed"}).`,
          "error",
        );
      }
      return profileCatalog;
    },
    setSseState: (connected, opts) => {
      sseConnected = Boolean(connected);
      syncPollCadence();
      if (sseConnected && opts?.isReconnect) queueSseRefresh();
    },
    isSseConnected: () => sseConnected,
    handleSseInvalidation: (types) => {
      queueSseRefresh();
      hooks?.onDomainInvalidated?.(types);
    },
    updateCatalog: (cat) => {
      if (lastDashboard) lastDashboard.laneCatalog = cat;
    },
    setHooks: (nextHooks) => {
      hooks = nextHooks;
    },
  };

  function ensurePolling() {
    if (polling) return;
    currentPollMs = desiredPollMs();
    polling = setInterval(pollTick, currentPollMs);
    document.addEventListener("visibilitychange", refreshWhenVisible);
    send("/api/refresh", "POST", null).then(
      () => refresh(false),
      () => null,
    );
  }

  const setRetryBtnDisabled = (disabled) => {
    const btn = byId("bootstrap-retry-btn");
    if (btn && "disabled" in btn) btn.disabled = disabled;
  };

  function scheduleBootstrapRetry(reason) {
    showToast(`Dashboard unavailable: ${reason}`, "error");
    const skeleton = document.querySelector("#view-root .boot-skeleton");
    skeleton?.setAttribute("aria-busy", "false");
    const loading = document.querySelector("#view-root .loading");
    if (loading) loading.textContent = "Dashboard unavailable. Retrying automatically.";
    const retryHost = skeleton || byId("view-root");
    if (retryHost && !byId("bootstrap-retry-btn")) {
      const btn = mk("button", {
        id: "bootstrap-retry-btn",
        type: "button",
        className: "btn secondary sm",
        textContent: "Retry now",
      });
      btn.addEventListener("click", () => {
        clearTimeout(retryTimer ?? undefined);
        retryTimer = null;
        skeleton?.setAttribute("aria-busy", "true");
        if (loading) loading.textContent = "Retrying...";
        void bootstrap();
      });
      retryHost.appendChild(btn);
    }
    setRetryBtnDisabled(false);
    revealAppShell();
    retryTimer ??= setTimeout(() => {
      retryTimer = null;
      void bootstrap();
    }, POLL_MS);
  }

  const collectPartialFailures = (sidesRes, profilesRes, rcRes) =>
    [
      ["sides", sidesRes, false],
      ["browser profiles", profilesRes, false],
      ["remote control", rcRes, true],
    ]
      .filter(([, r, ok404]) => !r.ok && !r.unauthorized && (!ok404 || r.status !== HTTP_NOT_FOUND))
      .map(([name, r]) => `${name} (${r.error || `HTTP ${r.status || "error"}`})`);

  async function loadBootstrapState() {
    const dash = await fetchJson("/api/dashboard");
    if (dash.unauthorized) return { unauthorized: true };
    if (!dash.ok) return { error: `HTTP ${dash.status || "error"}` };
    const embedded = dash.data?.sides;
    const sidesReq = Array.isArray(embedded)
      ? Promise.resolve({ ok: true, status: 200, data: embedded })
      : readSafe("/api/sides");
    const [sidesRes, profilesRes, rcRes] = await Promise.all([
      sidesReq,
      readSafe("/api/browser-profiles"),
      readSafe("/api/remote-control"),
    ]);
    return {
      dashboard: dash.data,
      sides: okArray(sidesRes),
      profiles: okArray(profilesRes),
      remoteControl: rcRes.ok ? rcRes.data : null,
      partialFailures: collectPartialFailures(sidesRes, profilesRes, rcRes),
    };
  }

  async function publishBootstrapped(loaded) {
    lastDashboard = loaded.dashboard;
    lastSides = loaded.sides;
    profileCatalog = loaded.profiles;
    revealAppShell();
    if (booted) {
      hooks?.onConnectionState?.(true, "");
      hooks?.onDashboard(lastDashboard, lastSides, loaded.remoteControl, true);
    } else {
      const boot = await import("/modules/boot.js");
      boot.attachAppActions?.(api, {
        getLastDashboard: () => lastDashboard,
        getLastSides: () => lastSides,
        getHooks: () => hooks,
        win: window,
        setTimeoutFn: setTimeout,
        stopPolling: () => {
          clearInterval(polling ?? undefined);
          document.removeEventListener("visibilitychange", refreshWhenVisible);
          polling = null;
        },
      });
      boot.startApp({
        api,
        initialDashboard: lastDashboard,
        initialSides: lastSides,
        initialRemoteControl: loaded.remoteControl,
      });
      booted = true;
    }
    if (loaded.partialFailures?.length) {
      showToast(
        `Loaded with partial data: could not read ${loaded.partialFailures.join(", ")}.`,
        "warn",
      );
    }
    ensurePolling();
    hooks?.onBootstrapSuccess?.();
  }
  async function runBootstrapOnce() {
    try {
      const loaded = await loadBootstrapState();
      if (loaded.unauthorized || loaded.error) {
        if (loaded.error) scheduleBootstrapRetry(loaded.error);
        return;
      }
      tokenAttempted = false;
      const tokenInput = byId("instance-token-input");
      if (tokenInput && "value" in tokenInput) tokenInput.value = "";
      clearTimeout(retryTimer ?? undefined);
      retryTimer = null;
      await publishBootstrapped(loaded);
    } catch (error) {
      scheduleBootstrapRetry(errorMessage(error));
    } finally {
      bootstrapInFlight = null;
    }
  }
  function bootstrap() {
    if (!instanceToken) return Promise.resolve(showTokenForm());
    if (bootstrapInFlight !== null) return bootstrapInFlight;
    setRetryBtnDisabled(true);
    bootstrapInFlight = runBootstrapOnce();
    return bootstrapInFlight;
  }
  const fromHash = takeTokenFromHash(window.location, window.history);
  instanceToken = instanceToken || fromHash;
  if (instanceToken) void bootstrap();
  else showTokenForm();
})();
