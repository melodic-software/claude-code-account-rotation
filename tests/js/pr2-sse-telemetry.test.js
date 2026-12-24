const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const { pathToFileURL } = require("node:url");
const {
  WWWROOT,
  makeAccount,
  createFakeDom,
  makeStubApi,
  mountShellDom,
  makeSampleDashboard,
} = require("./wave4-test-harness.js");

const loadMod = (rel) => import(pathToFileURL(path.join(WWWROOT, "modules", rel)).href);

const TRACEPARENT_PATTERN = /^00-[0-9a-f]{32}-[0-9a-f]{16}-01$/;
const HTTP_OK = 200;
const HTTP_CONFLICT = 409;
const FAST_POLL_MS = 2000;
const SSE_HEARTBEAT_MS = 60000;
const FALLBACK_POLL_MS = 10000;
const DEBOUNCE_TEST_MS = 25;
const WAIT_DEBOUNCE_MS = 60;
const TELEMETRY_TEST_FLUSH_MS = 25;
const TELEMETRY_MAX_TEST_BYTES = 16384;
const OVERSIZED_BYTES = 2000;
const OVERSIZED_COUNT = 45;
const RECONNECT_TEST_BASE_MS = 20;
const RECONNECT_TEST_MAX_MS = 80;
const EVENT_SOURCE_CLOSED = 2;

function attrToDataKey(attr) {
  if (!attr.startsWith("data-")) {
    return null;
  }
  return attr.slice(5).replace(/-([a-z])/g, (_, ch) => ch.toUpperCase());
}

function matchAttr(node, selector) {
  const m = /^\[([a-z0-9-]+)(?:="([^"]+)")?\]$/i.exec(selector);
  if (!m) {
    return false;
  }
  const dk = attrToDataKey(m[1]);
  if (m[2] !== undefined) {
    return node.attributes?.[m[1]] === m[2] || (Boolean(dk) && node.dataset?.[dk] === m[2]);
  }
  return (
    Object.hasOwn(node.attributes || {}, m[1]) ||
    (Boolean(dk) && Object.hasOwn(node.dataset || {}, dk))
  );
}

function matchDetails(node, selector) {
  if (node.tagName !== "DETAILS") {
    return false;
  }
  if (selector === "details[data-disclosure-key]") {
    return Boolean(node.dataset?.disclosureKey || node.attributes?.["data-disclosure-key"]);
  }
  const cls = String(node.className || "");
  return (
    (selector === "details.settings-flyout[open]" &&
      cls.includes("settings-flyout") &&
      Boolean(node.open)) ||
    (selector === "details.drawer-accordion[open]" &&
      cls.includes("drawer-accordion") &&
      Boolean(node.open))
  );
}

function matchSingleSelector(node, selector) {
  if (matchAttr(node, selector) || matchDetails(node, selector)) {
    return true;
  }
  if (selector === ".explainer-popover:popover-open") {
    return (
      String(node.className || "")
        .split(/\s+/)
        .includes("explainer-popover") && Boolean(node.popoverOpen)
    );
  }
  if (selector === "dialog[open]") {
    return node.tagName === "DIALOG" && Boolean(node.open);
  }
  if (selector === "button") {
    return node.tagName === "BUTTON";
  }
  if (selector.startsWith(".")) {
    return String(node.className || "")
      .split(/\s+/)
      .includes(selector.slice(1));
  }
  const metaMatch = /^meta\[name="([^"]+)"\]$/.exec(selector);
  return Boolean(metaMatch && node.tagName === "META" && node.attributes?.name === metaMatch[1]);
}

const createSelectorMatcher = () => (node, selector) =>
  selector
    .split(",")
    .map((s) => s.trim())
    .some((part) => matchSingleSelector(node, part));

function createFakeEventSourceClass() {
  const instances = [];
  class FakeEventSource {
    constructor(url) {
      Object.assign(this, {
        url,
        listeners: new Map(),
        closed: false,
        readyState: 0,
        onopen: null,
        onerror: null,
      });
      instances.push(this);
    }
    addEventListener(type, fn) {
      const list = this.listeners.get(type) || [];
      list.push(fn);
      this.listeners.set(type, list);
    }
    emit(type, payload = {}) {
      for (const fn of this.listeners.get(type) || []) {
        fn(payload);
      }
    }
    open() {
      this.readyState = 1;
      this.onopen?.({});
    }
    fail(readyState = 0) {
      this.readyState = readyState;
      this.onerror?.({});
    }
    close() {
      this.readyState = EVENT_SOURCE_CLOSED;
      this.closed = true;
    }
  }
  return { FakeEventSource, instances };
}

function bootAppInSandbox(fetchHandler) {
  const { fakeDocument } = createFakeDom({ matches: createSelectorMatcher() });
  mountShellDom(fakeDocument);
  const meta = fakeDocument.createElement("meta");
  meta.setAttribute("name", "ccar-instance-token");
  meta.setAttribute("content", "tok-pr2-test");
  fakeDocument.head.appendChild(meta);

  const intervals = [];
  const clearedIntervals = [];
  const fetchCalls = [];
  let capturedRuntime = null;
  let readyResolve;
  const readyPromise = new Promise((resolve) => {
    readyResolve = resolve;
  });

  const code = fs
    .readFileSync(path.join(WWWROOT, "app.js"), "utf8")
    .replace('import("/modules/boot.js")', "Promise.resolve({ startApp(rt) { __capture(rt); } })");

  const context = {
    document: fakeDocument,
    window: {
      location: { hash: "", pathname: "/", search: "" },
      history: { replaceState() {} },
      localStorage: null,
      addEventListener() {},
      removeEventListener() {},
      confirm: () => true,
    },
    fetch: async (url, init = {}) => {
      fetchCalls.push({ url, init });
      return fetchHandler(url, init);
    },
    setInterval: (fn, ms) => {
      const id = intervals.length + 1;
      intervals.push({ id, fn, ms });
      return id;
    },
    clearInterval: (id) => clearedIntervals.push(id),
    setTimeout,
    clearTimeout,
    URLSearchParams,
    Uint8Array,
    crypto: globalThis.crypto,
    __capture: (rt) => {
      capturedRuntime = rt;
      readyResolve(rt);
    },
  };
  vm.runInNewContext(code, context);
  return {
    ready: () => readyPromise,
    getRuntime: () => capturedRuntime,
    intervals,
    clearedIntervals,
    fetchCalls,
  };
}

function parseServerEventTypes() {
  const src = fs.readFileSync(path.resolve(WWWROOT, "../Observability/AppEventBus.cs"), "utf8");
  const classMatch = /internal static class AppEventTypes\s*\{([\s\S]*?)\n\}/.exec(src);
  assert.ok(classMatch, "AppEventTypes class must exist in AppEventBus.cs");
  return [...classMatch[1].matchAll(/public const string \w+\s*=\s*"([^"]+)";/g)].map((m) => m[1]);
}

test("event-stream maintains parity with AppEventBus.cs, coalesces burst invalidations, and detects reconnects", async () => {
  const { createEventStream, classifyInvalidationEvents, SSE_INVALIDATION_EVENTS } = await import(
    "../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/event-stream.js"
  );
  const serverEvents = parseServerEventTypes();
  const webhookAlertOnly = new Set([
    "burn_now",
    "ci_threshold_hit",
    "ci_exhausted",
    "stop_failure",
  ]);
  const expectedInvalidationEvents = serverEvents
    .filter((name) => !webhookAlertOnly.has(name))
    .sort((a, b) => a.localeCompare(b));
  assert.deepEqual(
    [...SSE_INVALIDATION_EVENTS].sort((a, b) => a.localeCompare(b)),
    expectedInvalidationEvents,
    "SSE_INVALIDATION_EVENTS must match AppEventBus.cs invalidation event types",
  );
  assert.ok(SSE_INVALIDATION_EVENTS.includes("peer_offline"));
  assert.equal(classifyInvalidationEvents(["peer_offline"]).fleetConfig, true);
  assert.equal(classifyInvalidationEvents(["peer_offline"]).diagnostics, true);

  const { FakeEventSource, instances } = createFakeEventSourceClass();
  const invalidations = [];
  const connChanges = [];

  const stream = createEventStream({
    debounceMs: DEBOUNCE_TEST_MS,
    EventSourceCtor: FakeEventSource,
    onInvalidate: (types) => invalidations.push(types),
    onConnectionChange: (connected, opts) => connChanges.push({ connected, ...opts }),
  });

  assert.equal(stream.start(), true);
  assert.equal(instances.length, 1);
  assert.equal(instances[0].url, "/api/events");

  instances[0].open();
  assert.equal(stream.isConnected(), true);
  assert.deepEqual(connChanges.at(-1), { connected: true, isReconnect: false });

  instances[0].emit("quota_updated");
  instances[0].emit("alerts_changed");
  instances[0].emit("quota_updated");
  instances[0].emit("settings_changed");
  assert.equal(invalidations.length, 0);

  await new Promise((r) => setTimeout(r, WAIT_DEBOUNCE_MS));
  assert.equal(invalidations.length, 1);
  assert.deepEqual(
    invalidations[0].sort((a, b) => a.localeCompare(b)),
    ["alerts_changed", "quota_updated", "settings_changed"],
  );

  const classified = classifyInvalidationEvents(invalidations[0]);
  assert.equal(classified.settings, true);
  assert.equal(classified.fleetConfig, true);
  assert.equal(classified.diagnostics, true);
  assert.equal(classified.housekeeping, false);

  instances[0].fail();
  assert.equal(stream.isConnected(), false);
  assert.deepEqual(connChanges.at(-1), { connected: false, isReconnect: false });

  instances[0].open();
  assert.equal(stream.isConnected(), true);
  assert.deepEqual(connChanges.at(-1), { connected: true, isReconnect: true });

  stream.stop();
  assert.equal(instances[0].closed, true);
  assert.equal(stream.isConnected(), false);
});

test("event-stream reconnects with backoff when EventSource enters CLOSED (readyState=2) and cancels timer on stop", async () => {
  const { createEventStream } = await loadMod("event-stream.js");
  const { FakeEventSource, instances } = createFakeEventSourceClass();
  const connChanges = [];

  const stream = createEventStream({
    EventSourceCtor: FakeEventSource,
    reconnectBaseMs: RECONNECT_TEST_BASE_MS,
    reconnectMaxMs: RECONNECT_TEST_MAX_MS,
    onConnectionChange: (connected, opts) => connChanges.push({ connected, ...opts }),
  });

  stream.start();
  assert.equal(instances.length, 1);
  instances[0].open();
  assert.equal(stream.isConnected(), true);

  instances[0].fail(EVENT_SOURCE_CLOSED);
  assert.equal(instances[0].closed, true);
  assert.equal(stream.isConnected(), false);

  await new Promise((r) => setTimeout(r, RECONNECT_TEST_BASE_MS + 20));
  assert.equal(instances.length, 2, "CLOSED EventSource must trigger reconnect start()");
  instances[1].open();
  assert.equal(stream.isConnected(), true);
  assert.deepEqual(connChanges.at(-1), { connected: true, isReconnect: true });

  instances[1].fail(EVENT_SOURCE_CLOSED);
  stream.stop();
  await new Promise((r) => setTimeout(r, RECONNECT_TEST_MAX_MS + 20));
  assert.equal(instances.length, 2, "stop() must cancel pending reconnect timer");
});

test("app.js skips /api/sides when embedded, sanitizes X-CCAR-Action without leaking emails or non-Latin-1 chars, and manages poll cadence", async () => {
  let profileVersion = 1;
  let failProfiles = false;
  let dashboardCalls = 0;
  let refreshInProgress = true;
  const toasts = [];
  const embeddedSides = [{ side: "wsl", online: true, liveAccount: "alpha@example.com" }];

  const jsonRes = (body, status = HTTP_OK) => ({
    ok: status >= 200 && status < 300,
    status,
    text: async () => JSON.stringify(body),
  });

  const sandbox = bootAppInSandbox(async (url) => {
    if (url === "/api/dashboard") {
      dashboardCalls += 1;
      return jsonRes({
        ...makeSampleDashboard([makeAccount("alpha@example.com")]),
        refresh: { inProgress: refreshInProgress },
        sides: embeddedSides,
      });
    }
    if (url === "/api/browser-profiles") {
      if (failProfiles) {
        return jsonRes({ error: "boom" }, 500);
      }
      return jsonRes([
        { browser: "chrome", directory: `Profile ${profileVersion}`, name: `P${profileVersion}` },
      ]);
    }
    return jsonRes({});
  });

  const rt = await sandbox.ready();
  rt.api.setHooks({
    onDashboard() {},
    onToast: (text, kind) => toasts.push({ text, kind }),
  });
  assert.deepEqual(JSON.parse(JSON.stringify(rt.initialSides)), embeddedSides);
  assert.equal(sandbox.fetchCalls.filter((c) => c.url === "/api/sides").length, 0);

  for (const call of sandbox.fetchCalls) {
    assert.match(call.init.headers.traceparent, TRACEPARENT_PATTERN);
    assert.ok(call.init.headers["X-CCAR-Action"], "request must carry X-CCAR-Action header");
  }

  rt.api.setSseState(true, { isReconnect: false });
  assert.equal(rt.api.isSseConnected(), true);
  assert.equal(sandbox.intervals.at(-1).ms, FAST_POLL_MS);

  refreshInProgress = false;
  await rt.api.refresh(false);
  assert.equal(sandbox.intervals.at(-1).ms, SSE_HEARTBEAT_MS);

  rt.api.setSseState(false, { isReconnect: false });
  assert.equal(sandbox.intervals.at(-1).ms, FALLBACK_POLL_MS);

  const beforeReconnect = dashboardCalls;
  rt.api.setSseState(true, { isReconnect: true });
  await new Promise((r) => setImmediate(r));
  assert.ok(dashboardCalls > beforeReconnect, "reconnect must run catch-up refresh");

  profileVersion = 2;
  assert.equal((await rt.api.refreshBrowserProfiles())[0].directory, "Profile 2");
  failProfiles = true;
  assert.equal((await rt.api.refreshBrowserProfiles())[0].directory, "Profile 2");
  assert.ok(
    toasts.some(
      (t) => t.kind === "error" && /Could not reload browser profiles.*HTTP 500/.test(t.text),
    ),
    "failed refreshBrowserProfiles must show an error toast",
  );
  failProfiles = false;

  await rt.api.send("/api/accounts/alice%40example.com/switch", "POST", null);
  const switchHeader = sandbox.fetchCalls.at(-1).init.headers["X-CCAR-Action"];
  assert.equal(switchHeader, "POST /api/accounts/:account/switch");
  assert.equal(/alice|%40|%2540/i.test(switchHeader), false);

  await rt.api.send("/api/accounts/alpha%40example.com/refresh", "POST", null, {
    actionKey: "refresh:alpha@example.com",
  });
  const refreshHeader = sandbox.fetchCalls.at(-1).init.headers["X-CCAR-Action"];
  assert.equal(refreshHeader, "refresh:target");
  assert.equal(refreshHeader.includes("alpha"), false);

  await rt.api.send(
    "/api/old-credentials/delete",
    "POST",
    { paths: [] },
    { actionKey: "delete-cred:quarantine/Łukasz/a.json" },
  );
  const unicodeCall = sandbox.fetchCalls.at(-1);
  assert.equal(unicodeCall.init.headers["X-CCAR-Action"], "delete-cred:target");
  assert.doesNotThrow(() => new Headers(unicodeCall.init.headers));

  const fallbackSandbox = bootAppInSandbox(async (url) => {
    if (url === "/api/dashboard") {
      return jsonRes({
        ...makeSampleDashboard([makeAccount("alpha@example.com")]),
        refresh: { inProgress: false },
      });
    }
    if (url === "/api/sides") {
      return jsonRes([{ side: "wsl", online: false }]);
    }
    return jsonRes([]);
  });
  const fallbackRt = await fallbackSandbox.ready();
  assert.equal(fallbackRt.initialSides.length, 1);
  assert.equal(fallbackSandbox.fetchCalls.filter((c) => c.url === "/api/sides").length, 1);
});

test("app.js queues trailing unforced refresh for SSE invalidation during refreshInFlight and records HTTP refusals as ok=false", async () => {
  let dashboardCalls = 0;
  let blockDashboard = false;
  let releaseDashboard = null;
  const completedActions = [];
  const dashboardForceFlags = [];

  const sandbox = bootAppInSandbox(async (url) => {
    if (url === "/api/dashboard") {
      dashboardCalls += 1;
      if (blockDashboard) {
        blockDashboard = false;
        await new Promise((resolve) => {
          releaseDashboard = resolve;
        });
      }
      return {
        ok: true,
        status: HTTP_OK,
        text: async () =>
          JSON.stringify({
            ...makeSampleDashboard([makeAccount("alpha@example.com")]),
            refresh: { inProgress: false },
            sides: [],
          }),
      };
    }
    if (url.endsWith("/switch")) {
      return {
        ok: false,
        status: HTTP_CONFLICT,
        text: async () => JSON.stringify({ refusal: "Busy", message: "Switch already running" }),
      };
    }
    return { ok: true, status: HTTP_OK, text: async () => "[]" };
  });

  const rt = await sandbox.ready();
  await new Promise((r) => setTimeout(r, 10));
  rt.api.setHooks({
    onDashboard: (_d, _s, _rc, force) => dashboardForceFlags.push(force),
    onActionComplete: (info) => completedActions.push(info),
    confirmAction: () => true,
  });

  const before = dashboardCalls;
  blockDashboard = true;
  const firstRefresh = rt.api.refresh(false);
  assert.equal(dashboardCalls, before + 1);

  rt.api.handleSseInvalidation(["quota_updated"]);
  assert.equal(dashboardCalls, before + 1, "must wait for in-flight refresh before starting 2nd");

  releaseDashboard();
  await firstRefresh;
  await new Promise((r) => setTimeout(r, 15));
  assert.equal(
    dashboardCalls,
    before + 2,
    "queued SSE invalidation must trigger exactly one trailing unforced refresh",
  );
  assert.equal(dashboardForceFlags.at(-1), false);

  const beforePlain = dashboardCalls;
  blockDashboard = true;
  const plainRefresh = rt.api.refresh(false);
  void rt.api.refresh(false);
  releaseDashboard();
  await plainRefresh;
  await new Promise((r) => setTimeout(r, 15));
  assert.equal(
    dashboardCalls,
    beforePlain + 1,
    "plain poll refresh(false) must remain non-stacking",
  );

  await rt.api.mutate(
    "/api/accounts/alpha%40example.com/switch",
    "POST",
    null,
    null,
    "switch:local:alpha@example.com",
  );
  const refusalEvent = completedActions.at(-1);
  assert.ok(refusalEvent);
  assert.equal(refusalEvent.ok, false, "HTTP 409 refusal must emit ok: false");
  assert.match(refusalEvent.summary || "", /Switch already running/);
});

test("client-telemetry mints W3C traceparent, splits batches across 16KB cap, flushes on pagehide, and captures errors silently", async () => {
  const { createClientTelemetry, mintTraceContext } = await loadMod("ui/client-telemetry.js");

  const withCrypto = mintTraceContext(globalThis.crypto);
  assert.match(withCrypto.traceparent, TRACEPARENT_PATTERN);
  const withoutCrypto = mintTraceContext(null);
  assert.match(withoutCrypto.traceparent, TRACEPARENT_PATTERN);
  assert.notEqual(withoutCrypto.traceId, "0".repeat(32));
  assert.notEqual(withoutCrypto.spanId, "0".repeat(16));

  const winListeners = new Map();
  const fakeWin = {
    addEventListener: (type, fn) => winListeners.set(type, fn),
    removeEventListener: (type) => winListeners.delete(type),
  };
  const sent = [];
  const telemetry = createClientTelemetry({
    flushMs: TELEMETRY_TEST_FLUSH_MS,
    maxBytes: TELEMETRY_MAX_TEST_BYTES,
    getTab: () => "burn",
    win: fakeWin,
    doc: { addEventListener() {}, removeEventListener() {} },
    sendBatch: (body, opts) => {
      sent.push({ body, opts });
      return Promise.reject(new Error("offline"));
    },
  });

  telemetry.start();
  telemetry.recordTab("fleet");
  telemetry.recordToast("Switched cleanly", "ok");
  telemetry.recordConfirm("Release side?", true);
  telemetry.record({
    kind: "ui.action",
    action: "switch:local:alpha@example.com",
    data: { instanceToken: "secret-should-strip", safe: "ok" },
  });
  winListeners.get("error")?.({ message: "Boom", filename: "app.js" });
  winListeners.get("unhandledrejection")?.({ reason: new Error("Rejected") });

  assert.equal(telemetry.getLastToasts().length, 1);
  assert.equal(telemetry.getJsErrors().length, 2);

  winListeners.get("pagehide")?.();
  assert.equal(sent.length, 1);
  assert.equal(sent[0].opts.keepalive, true);
  assert.match(sent[0].opts.traceparent, TRACEPARENT_PATTERN);
  const parsed = JSON.parse(sent[0].body);
  assert.equal(parsed.events.length, 6);
  const actionEvt = parsed.events.find((e) => e.kind === "ui.action");
  assert.equal(Object.hasOwn(actionEvt.data, "instanceToken"), false);
  assert.equal(actionEvt.data.safe, "ok");

  const sentBeforeBurst = sent.length;
  for (let i = 0; i < OVERSIZED_COUNT; i += 1) {
    telemetry.record({
      kind: "ui.state",
      summary: "x".repeat(OVERSIZED_BYTES),
      renderedAlerts: [`a-${i}:${"y".repeat(OVERSIZED_BYTES)}`],
    });
  }
  telemetry.flush();
  assert.ok(telemetry.getPendingCount() > 0, "first flush must split oversized queue into chunks");
  while (telemetry.getPendingCount() > 0) {
    telemetry.flush();
  }
  const burstChunks = sent.slice(sentBeforeBurst);
  assert.ok(burstChunks.length >= 2, `expected >= 2 chunks, got ${burstChunks.length}`);
  let deliveredEvents = 0;
  for (const chunk of burstChunks) {
    const payloadBytes = new TextEncoder().encode(chunk.body).length;
    assert.ok(payloadBytes <= TELEMETRY_MAX_TEST_BYTES, `batch exceeded 16KB: ${payloadBytes}`);
    deliveredEvents += JSON.parse(chunk.body).events.length;
  }
  assert.equal(deliveredEvents, OVERSIZED_COUNT);
  telemetry.stop();
});

test("refreshLiveAgoNodes updates elapsed text while preserving prefix and suffix across views", async () => {
  const { fakeDocument } = createFakeDom({ matches: createSelectorMatcher() });
  const prevDoc = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    const { refreshLiveAgoNodes } = await loadMod("dom.js");
    const { renderBurnView } = await loadMod("views/burn-view.js");
    const { createInspectorDrawer } = await loadMod("inspector-drawer.js");
    const { DEFAULT_VIEW_V2 } = await loadMod("store.js");

    const baseNow = Date.parse("2026-12-20T12:00:00Z");
    const capturedAt = new Date(baseNow - 5 * 60 * 1000).toISOString();
    const staleCapturedAt = new Date(baseNow - 45 * 60 * 1000).toISOString();
    const oldLimitCapturedAt = new Date(baseNow - 3 * 3600 * 1000).toISOString();
    const acctFresh = makeAccount("fresh@example.com", {
      usage: { ...makeAccount("fresh@example.com").usage, capturedAt },
    });
    const acctStale = makeAccount("stale@example.com", {
      usage: { ...makeAccount("stale@example.com").usage, capturedAt: staleCapturedAt },
    });
    const acctMixedStale = makeAccount("mixed@example.com", {
      usage: {
        ...makeAccount("mixed@example.com").usage,
        capturedAt,
        limits: makeAccount("mixed@example.com").usage.limits.map((limit) =>
          limit.kind === "weekly_all" ? { ...limit, capturedAt: oldLimitCapturedAt } : limit,
        ),
      },
    });
    const dashboard = {
      ...makeSampleDashboard([acctFresh, acctStale, acctMixedStale]),
      capturedAt: new Date(baseNow).toISOString(),
    };

    const burnDom = renderBurnView({
      dashboard,
      sides: [],
      state: { ...DEFAULT_VIEW_V2, expandedEmail: "fresh@example.com" },
      policy: { staleThresholdMinutes: 30 },
      api: makeStubApi(),
      onStateChange: () => {},
      onInspect: () => {},
      onAddAccount: () => {},
      onRerender: () => {},
      filterFlyoutOpen: false,
    });

    const host = fakeDocument.createElement("div");
    const drawer = createInspectorDrawer(host);
    drawer.render({
      mode: "account",
      email: "fresh@example.com",
      dashboard,
      sides: [],
      policy: { staleThresholdMinutes: 30 },
      api: makeStubApi(),
      onClose: () => {},
    });

    const wrap = fakeDocument.createElement("div");
    wrap.appendChild(burnDom);
    wrap.appendChild(host);

    const later = baseNow + 10 * 60 * 1000;
    const count = refreshLiveAgoNodes(wrap, later);
    assert.ok(count >= 4, `expected at least 4 live-ago nodes updated, got ${count}`);

    const figuresNode = burnDom.findAll((n) => n.className === "figures-asof")[0];
    assert.match(figuresNode.textContent, /^Figures as of .+ · 15\u00a0min ago$/);

    const staleBadges = burnDom.findAll((n) => String(n.className).includes("stale-badge"));
    assert.equal(staleBadges[0].textContent, "55m stale");
    assert.equal(staleBadges[1].textContent, "3h stale");
    assert.match(staleBadges[1].title, /3\s*h/);

    const diagHint = burnDom.findAll(
      (n) => n.className === "diag-hint" && Boolean(n.dataset?.liveAgo),
    )[0];
    assert.equal(diagHint.textContent, "Last usage read 15\u00a0min ago.");

    const usageReadDd = host.findAll((n) => Boolean(n.dataset?.liveAgo))[0];
    assert.match(usageReadDd.textContent, /^As of .+, 15\u00a0min ago via refresh$/);
  } finally {
    globalThis.document = prevDoc;
  }
});

test("boot.js exposes frozen secret-free __CCAR_INSPECT__, preserves open drawer disclosures across re-render, and wires real SSE events", async () => {
  const { fakeDocument } = createFakeDom({ matches: createSelectorMatcher() });
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  const prevES = globalThis.EventSource;
  const prevRO = globalThis.ResizeObserver;
  const prevInspect = globalThis.__CCAR_INSPECT__;

  const { FakeEventSource, instances } = createFakeEventSourceClass();
  let observedNav = null;
  let roCallback = null;
  class FakeResizeObserver {
    constructor(cb) {
      roCallback = cb;
    }
    observe(el) {
      observedNav = el;
    }
    disconnect() {}
  }

  const cssVars = {};
  fakeDocument.documentElement.style = {
    setProperty(k, v) {
      cssVars[k] = v;
    },
  };
  globalThis.document = fakeDocument;
  globalThis.window = {
    localStorage: null,
    location: { hash: "", pathname: "/", search: "" },
    history: { replaceState() {} },
    addEventListener() {},
    removeEventListener() {},
  };
  globalThis.EventSource = FakeEventSource;
  globalThis.ResizeObserver = FakeResizeObserver;

  try {
    const { primaryNav, viewRoot, inspectorHost } = mountShellDom(fakeDocument);
    primaryNav.getBoundingClientRect = () => ({ height: 64 });
    const { startApp } = await loadMod("boot.js");
    const { SSE_DEBOUNCE_MS } = await import(
      "../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/event-stream.js"
    );

    const sentinelSecret = "sk-ant-sentinel-secret-9999";
    let automationFetches = 0;
    let sseRefreshCalls = 0;
    let sseOpenFlag = false;
    const api = makeStubApi({
      instanceToken: sentinelSecret,
      getInFlightActions: () => ["refresh:alpha@example.com"],
      isSseConnected: () => sseOpenFlag,
      setSseState: (connected) => {
        sseOpenFlag = connected;
      },
      refresh: () => {
        sseRefreshCalls += 1;
        return Promise.resolve();
      },
      fetchAutomationSettings: async () => {
        automationFetches += 1;
        return { ok: true, data: { rotateThresholdPercent: 95 } };
      },
    });
    const account = makeAccount("alpha@example.com", {
      isLive: true,
      roster: { alias: "Alpha", ciRoles: [], apiKey: sentinelSecret },
    });
    const dashboard = { ...makeSampleDashboard([account]), instanceToken: sentinelSecret };
    startApp({
      api,
      initialDashboard: dashboard,
      initialSides: [],
      initialRemoteControl: null,
      instanceToken: sentinelSecret,
    });

    assert.equal(observedNav, primaryNav);
    roCallback?.();
    assert.equal(cssVars["--sticky-nav-h"], "64px");

    assert.equal(instances.length, 1);
    instances[0].open();
    assert.equal(sseOpenFlag, true);

    const inspect = globalThis.__CCAR_INSPECT__;
    assert.ok(inspect && Object.isFrozen(inspect));
    const state = inspect.getState();
    assert.ok(Object.isFrozen(state));
    assert.equal(state.tab, "burn");
    assert.equal(state.sseConnected, true);
    assert.deepEqual(state.busyActions, ["refresh:alpha@example.com"]);
    assert.equal(Object.hasOwn(state, "instanceToken"), false);
    assert.equal(JSON.stringify(state).includes(sentinelSecret), false);

    const inspectBtn = viewRoot.findAll((n) => n.className === "lane-account-btn")[0];
    assert.ok(inspectBtn);
    inspectBtn.dispatch("click");
    assert.equal(inspect.getDomSummary().drawerOpen, true);

    const findEditDetails = () =>
      inspectorHost.findAll(
        (n) => n.tagName === "DETAILS" && n.dataset?.disclosureKey === "drawer-edit-roster",
      )[0];
    const editDetails = findEditDetails();
    assert.ok(editDetails);
    editDetails.open = true;

    api.getHooks().onDashboard(dashboard, [], null, true);
    assert.equal(
      findEditDetails()?.open,
      true,
      "forced re-render must preserve open keyed <details>",
    );

    const viewPopover = viewRoot.findAll((n) =>
      String(n.className || "")
        .split(/\s+/)
        .includes("explainer-popover"),
    )[0];
    assert.ok(viewPopover, "burn view must contain an explainer popover");
    viewPopover.popoverOpen = true;
    const viewChildBefore = viewRoot.children[0];
    api.getHooks().onDashboard(dashboard, [], null, false);
    assert.equal(
      viewRoot.children[0],
      viewChildBefore,
      "non-forced view render must skip while explainer popover is open",
    );
    viewPopover.popoverOpen = false;
    api.getHooks().onDashboard(dashboard, [], null, false);
    assert.notEqual(
      viewRoot.children[0],
      viewChildBefore,
      "non-forced view render must resume once explainer popover closes",
    );

    const drawerPopover = fakeDocument.createElement("div");
    drawerPopover.className = "explainer-popover";
    drawerPopover.popoverOpen = true;
    inspectorHost.appendChild(drawerPopover);
    api.getHooks().onDashboard(dashboard, [], null, false);
    assert.ok(
      inspectorHost.children.includes(drawerPopover),
      "non-forced drawer render must skip while explainer popover is open inside drawer",
    );

    const beforeAuto = automationFetches;
    const beforeRefresh = sseRefreshCalls;
    instances[0].emit("settings_changed");
    await new Promise((r) => setTimeout(r, SSE_DEBOUNCE_MS + 40));
    assert.ok(sseRefreshCalls > beforeRefresh);
    assert.ok(automationFetches > beforeAuto);

    api.getHooks().onStopCleanup();
    assert.equal(instances[0].closed, true);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
    globalThis.EventSource = prevES;
    globalThis.ResizeObserver = prevRO;
    globalThis.__CCAR_INSPECT__ = prevInspect;
  }
});
