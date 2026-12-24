const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");
const { pathToFileURL } = require("node:url");
const {
  WWWROOT,
  makeAccount,
  createFakeDom,
  makeStubApi,
  makeSampleDashboard,
} = require("./wave4-test-harness.js");

const loadMod = (rel) => import(pathToFileURL(path.join(WWWROOT, "modules", rel)).href);

const HTTP_OK = 200;
const FLASH_TEST_MS = 35;
const WAIT_FLASH_MS = 70;
const NOW = Date.parse("2026-12-20T12:00:00Z");

function attrToDataKey(attr) {
  if (!attr.startsWith("data-")) {
    return null;
  }
  return attr.slice(5).replace(/-([a-z])/g, (_, ch) => ch.toUpperCase());
}

function matchSingleSelector(node, selector) {
  const attrVal = /^\[([a-z0-9-]+)="([^"]+)"\]$/i.exec(selector);
  if (attrVal) {
    const dataKey = attrToDataKey(attrVal[1]);
    return (
      node.attributes?.[attrVal[1]] === attrVal[2] ||
      (Boolean(dataKey) && node.dataset?.[dataKey] === attrVal[2])
    );
  }
  const attrOnly = /^\[([a-z0-9-]+)\]$/i.exec(selector);
  if (attrOnly) {
    const dataKey = attrToDataKey(attrOnly[1]);
    return (
      Object.hasOwn(node.attributes || {}, attrOnly[1]) ||
      (Boolean(dataKey) && Object.hasOwn(node.dataset || {}, dataKey))
    );
  }
  if (selector.startsWith(".")) {
    return String(node.className || "")
      .split(/\s+/)
      .includes(selector.slice(1));
  }
  return false;
}

const createSelectorMatcher = () => (node, selector) =>
  selector
    .split(",")
    .map((s) => s.trim())
    .some((part) => matchSingleSelector(node, part));

async function withFakeDoc(fn) {
  const { fakeDocument } = createFakeDom({ matches: createSelectorMatcher() });
  const prevDoc = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    return await fn(fakeDocument);
  } finally {
    globalThis.document = prevDoc;
  }
}

test("change-tracker stamps data-flash, data-entering, data-pending and auto-cleans on animationend and timer", async () => {
  const { createChangeTracker, usageAlertKey } = await loadMod("ui/change-tracker.js");
  const { fakeDocument } = createFakeDom({ matches: createSelectorMatcher() });

  const root = fakeDocument.createElement("div");
  const acctNode = fakeDocument.createElement("tr");
  acctNode.setAttribute("data-account-key", "alpha@example.com");
  acctNode.dataset.accountKey = "alpha@example.com";
  const sideNode = fakeDocument.createElement("div");
  sideNode.setAttribute("data-side-key", "wsl");
  sideNode.dataset.sideKey = "wsl";
  const alertNode = fakeDocument.createElement("li");
  const expectedAlertKey = usageAlertKey("alpha@example.com", "crit");
  alertNode.setAttribute("data-alert-key", expectedAlertKey);
  alertNode.dataset.alertKey = expectedAlertKey;
  root.appendChild(acctNode);
  root.appendChild(sideNode);
  root.appendChild(alertNode);

  const tracker = createChangeTracker({ durationMs: FLASH_TEST_MS });
  const acct1 = makeAccount("alpha@example.com", { standing: "usable" });
  const dash1 = { ...makeSampleDashboard([acct1]), alerts: [] };
  const sides1 = [{ side: "wsl", online: true, liveAccount: null }];

  const first = tracker.diff(dash1, sides1);
  assert.equal(first.accountFlashes.size, 0);
  assert.equal(first.sideFlashes.size, 0);
  assert.equal(first.enteringAlerts.size, 0);

  const acct2 = makeAccount("alpha@example.com", { standing: "limited" });
  const dash2 = {
    ...makeSampleDashboard([acct2]),
    alerts: [{ account: "alpha@example.com", window: "7-day", level: "critical", percent: 95 }],
  };
  const sides2 = [{ side: "wsl", online: true, liveAccount: "alpha@example.com" }];

  const second = tracker.diff(dash2, sides2);
  tracker.applyToRoot(root, second, ["switch:wsl:alpha@example.com"]);

  assert.equal(acctNode.getAttribute("data-flash"), "warn");
  assert.equal(sideNode.getAttribute("data-flash"), "ok");
  assert.equal(alertNode.getAttribute("data-entering"), "true");
  assert.equal(acctNode.getAttribute("data-pending"), "true");
  assert.equal(sideNode.getAttribute("data-pending"), "true");

  acctNode.dispatch("animationend");
  assert.equal(acctNode.getAttribute("data-flash"), null);

  await new Promise((r) => setTimeout(r, WAIT_FLASH_MS));
  assert.equal(sideNode.getAttribute("data-flash"), null);
  assert.equal(alertNode.getAttribute("data-entering"), null);

  tracker.syncPendingState(root, []);
  assert.equal(acctNode.getAttribute("data-pending"), null);
  assert.equal(sideNode.getAttribute("data-pending"), null);

  const exhaustTracker = createChangeTracker({ durationMs: FLASH_TEST_MS });
  exhaustTracker.diff(
    makeSampleDashboard([makeAccount("alpha@example.com", { standing: "usable" })]),
    [],
  );
  const toExhausted = exhaustTracker.diff(
    makeSampleDashboard([makeAccount("alpha@example.com", { standing: "exhausted" })]),
    [],
  );
  assert.equal(toExhausted.accountFlashes.get("alpha@example.com"), "warn");

  exhaustTracker.diff(
    makeSampleDashboard([makeAccount("alpha@example.com", { standing: "usable" })]),
    [],
  );
  const toModelLimited = exhaustTracker.diff(
    makeSampleDashboard([makeAccount("alpha@example.com", { standing: "model-limited" })]),
    [],
  );
  assert.equal(toModelLimited.accountFlashes.get("alpha@example.com"), "warn");
});

test("change-tracker diffAndMark and syncPendingState match real DOM chips rendered by renderFleetStrip and honor policy staleThresholdMinutes", async () => {
  const { fakeDocument } = createFakeDom({ matches: createSelectorMatcher() });
  const prevDoc = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    const { createChangeTracker } = await loadMod("ui/change-tracker.js");
    const { renderFleetStrip } = await loadMod("fleet-strip.js");

    const alpha = makeAccount("alpha@example.com", { isLive: true });
    const beta = makeAccount("beta@example.com");
    const gamma = makeAccount("gamma@example.com");

    const dash1 = {
      ...makeSampleDashboard([alpha, beta, gamma]),
      machineId: "desk",
      machineLabel: "Desk",
      localSide: "windows",
      remotePeers: [
        {
          machineId: "laptop",
          label: "Laptop",
          online: true,
          paused: false,
          canRemoteSwitch: true,
          sides: [{ side: "macos", online: true, liveAccount: "gamma@example.com" }],
        },
      ],
    };
    const sides1 = [{ side: "wsl", online: true, liveAccount: "beta@example.com" }];

    const tracker = createChangeTracker({ durationMs: FLASH_TEST_MS });
    const strip1 = renderFleetStrip({
      dashboard: dash1,
      sides: sides1,
      state: { selectedMachine: "all", showRemotePeersInRail: true },
      api: makeStubApi(),
      onInspect: () => {},
    });
    tracker.diffAndMark(strip1, dash1, sides1, []);

    const dash2 = {
      ...dash1,
      accounts: [
        makeAccount("alpha@example.com", { isLive: false }),
        makeAccount("beta@example.com", { isLive: true }),
        gamma,
      ],
      remotePeers: [
        {
          ...dash1.remotePeers[0],
          sides: [{ side: "macos", online: true, liveAccount: "alpha@example.com" }],
        },
      ],
    };
    const sides2 = [{ side: "wsl", online: true, liveAccount: "gamma@example.com" }];

    const strip2 = renderFleetStrip({
      dashboard: dash2,
      sides: sides2,
      state: { selectedMachine: "all", showRemotePeersInRail: true },
      api: makeStubApi(),
      onInspect: () => {},
    });
    tracker.diffAndMark(strip2, dash2, sides2, []);

    const findChip = (root, key) =>
      root.findAll((n) => n.tagName === "ARTICLE" && n.dataset?.sideKey === key)[0];
    const nativeChip = findChip(strip2, "desk:windows");
    const wslChip = findChip(strip2, "desk:wsl");
    const remoteChip = findChip(strip2, "laptop:macos");
    assert.ok(nativeChip && wslChip && remoteChip);
    assert.equal(nativeChip.getAttribute("data-flash"), "ok");
    assert.equal(wslChip.getAttribute("data-flash"), "ok");
    assert.equal(remoteChip.getAttribute("data-flash"), "ok");

    tracker.syncPendingState(strip2, ["switch:local:alpha@example.com"]);
    assert.equal(nativeChip.getAttribute("data-pending"), "true");
    assert.equal(wslChip.getAttribute("data-pending"), null);
    assert.equal(remoteChip.getAttribute("data-pending"), null);

    tracker.syncPendingState(strip2, ["switch:wsl:alpha@example.com"]);
    assert.equal(nativeChip.getAttribute("data-pending"), null);
    assert.equal(wslChip.getAttribute("data-pending"), "true");

    tracker.syncPendingState(strip2, ["release:wsl"]);
    assert.equal(wslChip.getAttribute("data-pending"), "true");

    tracker.syncPendingState(strip2, ["switch:laptop:macos:beta@example.com"]);
    assert.equal(remoteChip.getAttribute("data-pending"), "true");

    tracker.syncPendingState(strip2, ["release:laptop:macos"]);
    assert.equal(remoteChip.getAttribute("data-pending"), "true");

    const agedCapture = new Date(NOW - 45 * 60 * 1000).toISOString();
    const spare45m = makeAccount("spare45@example.com", {
      usage: { ...makeAccount("spare45@example.com").usage, capturedAt: agedCapture },
    });
    const idleDash = {
      ...makeSampleDashboard([spare45m]),
      capturedAt: new Date(NOW).toISOString(),
    };
    const stripDefault30 = renderFleetStrip({
      dashboard: idleDash,
      sides: [],
      state: { selectedMachine: "local" },
      policy: { staleThresholdMinutes: 30 },
      api: makeStubApi(),
      onInspect: () => {},
    });
    const stripPolicy60 = renderFleetStrip({
      dashboard: idleDash,
      sides: [],
      state: { selectedMachine: "local" },
      policy: { staleThresholdMinutes: 60 },
      api: makeStubApi(),
      onInspect: () => {},
    });
    assert.equal(
      stripDefault30.findAll((n) => n.tagName === "BUTTON" && n.textContent.includes("Switch to"))
        .length,
      0,
      "45m-old spare must not be quick-switch candidate under 30m policy",
    );
    assert.equal(
      stripPolicy60.findAll((n) => n.tagName === "BUTTON" && n.textContent.includes("Switch to"))
        .length,
      1,
      "45m-old spare must be quick-switch candidate under 60m policy",
    );
  } finally {
    globalThis.document = prevDoc;
  }
});

test("stampEnteringAlerts matches REAL DOM nodes from buildUsageAlertsSection and renderActionableNotices", async () => {
  const { fakeDocument } = createFakeDom({ matches: createSelectorMatcher() });
  const prevDoc = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    const { createChangeTracker, stampEnteringAlerts } = await import(
      "../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/ui/change-tracker.js"
    );
    const { buildUsageAlertsSection } = await loadMod("ui/usage-alerts.js");
    const { renderActionableNotices } = await loadMod("notices.js");

    const tracker = createChangeTracker({ durationMs: FLASH_TEST_MS });
    const alpha = makeAccount("alpha@example.com");
    const existingWarn = "Existing notice at 2026-12-20T10:00:00Z";
    const newWarn =
      "Quarantined superseded token family for alpha@example.com at 2026-12-20T11:30:00Z quarantine/superseded/a.json";

    const dash1 = { ...makeSampleDashboard([alpha]), alerts: [], warnings: [existingWarn] };
    tracker.diff(dash1, []);

    const dash2 = {
      ...makeSampleDashboard([alpha]),
      alerts: [
        {
          account: "alpha@example.com",
          window: "7-day",
          level: "warning",
          percent: 75,
          threshold: 70,
        },
        {
          account: "alpha@example.com",
          window: "5-hour",
          level: "critical",
          percent: 92,
          threshold: 75,
        },
      ],
      warnings: [newWarn, existingWarn],
    };
    const changes = tracker.diff(dash2, []);

    const container = fakeDocument.createElement("div");
    container.appendChild(
      buildUsageAlertsSection({
        variant: "ribbon",
        dashboard: dash2,
        api: makeStubApi(),
        policy: {},
      }),
    );
    container.appendChild(
      renderActionableNotices({ warnings: dash2.warnings, api: makeStubApi() }),
    );

    stampEnteringAlerts(container, changes.enteringAlerts, FLASH_TEST_MS);

    const alertRow = container.findAll((n) => n.dataset?.testid === "usage-alert-row")[0];
    assert.equal(alertRow.getAttribute("data-entering"), "true");
    assert.equal(alertRow.getAttribute("data-flash"), "warn");

    const noticeCards = container.findAll((n) =>
      String(n.className).split(/\s+/).includes("notice-card"),
    );
    assert.equal(noticeCards.length, 2);
    assert.equal(noticeCards[0].getAttribute("data-entering"), "true");
    assert.equal(noticeCards[1].getAttribute("data-entering"), null);
  } finally {
    globalThis.document = prevDoc;
  }
});

test("dom.js generalizes captureScrollState/restoreScrollState for all [data-scroll-key] and legacy containers", async () => {
  const { captureScrollState, restoreScrollState } = await loadMod("dom.js");
  const { fakeDocument } = createFakeDom({ matches: createSelectorMatcher() });

  const container = fakeDocument.createElement("div");
  const timeline = fakeDocument.createElement("ul");
  timeline.setAttribute("data-scroll-key", "fleet-action-timeline");
  timeline.dataset.scrollKey = "fleet-action-timeline";
  timeline.scrollTop = 140;
  const assignWrap = fakeDocument.createElement("div");
  assignWrap.className = "assign-table-wrap";
  assignWrap.scrollLeft = 88;
  container.appendChild(timeline);
  container.appendChild(assignWrap);

  const saved = captureScrollState(container);
  assert.equal(saved.length, 2);

  const nextContainer = fakeDocument.createElement("div");
  const nextTimeline = fakeDocument.createElement("ul");
  nextTimeline.setAttribute("data-scroll-key", "fleet-action-timeline");
  nextTimeline.dataset.scrollKey = "fleet-action-timeline";
  nextTimeline.scrollTop = 0;
  const nextAssignWrap = fakeDocument.createElement("div");
  nextAssignWrap.className = "assign-table-wrap";
  nextAssignWrap.scrollLeft = 0;
  nextContainer.appendChild(nextTimeline);
  nextContainer.appendChild(nextAssignWrap);

  restoreScrollState(nextContainer, saved);
  assert.equal(nextTimeline.scrollTop, 140);
  assert.equal(nextAssignWrap.scrollLeft, 88);
});

test("fleet-view filters local side Switch by takesOn, disables when banner is set, renders Action & Trace Timeline, and uses onBackgroundRerender", async () => {
  await withFakeDoc(async () => {
    const { createFleetView } = await loadMod("views/fleet-view.js");
    const fleetView = createFleetView();
    const switched = [];
    let forceRenderCount = 0;
    let bgRenderCount = 0;
    const traceA = "0123456789abcdef0123456789abcdef";
    const traceB = "fedcba9876543210fedcba9876543210";

    const sendMap = {
      "/api/actions?limit=30": {
        entries: [
          {
            timestamp: "2026-12-24T05:01:02Z",
            actor: "ui",
            action: "switch:local",
            path: "/api/accounts/:account/switch",
            statusCode: 200,
            durationMs: 42,
            outcome: "ok",
            traceId: traceA,
          },
          {
            timestamp: "2026-12-24T05:02:03Z",
            actor: "mcp",
            action: "ci:smart-rotate",
            path: "/api/ci/smart-rotate",
            statusCode: 409,
            durationMs: 18,
            outcome: "refused",
            traceId: traceB,
          },
        ],
      },
      "/api/traces?limit=30": { spans: [] },
      [`/api/traces?limit=30&traceId=${traceA}`]: {
        spans: [
          {
            traceId: traceA,
            spanId: "1111222233334444",
            name: "POST /api/accounts/:account/switch",
            kind: "server",
            status: "ok",
            durationMs: 42,
          },
        ],
      },
      [`/api/logs/recent?limit=30&traceId=${traceA}`]: {
        entries: [
          {
            timestamp: "2026-12-24T05:01:02Z",
            level: "info",
            category: "Switch",
            message: "Switched local account",
          },
        ],
      },
    };
    const api = makeStubApi({
      switchSide: (side, email) => switched.push({ side, email }),
      fetchDiagnostics: async () => ({
        ok: true,
        status: HTTP_OK,
        data: {
          entries: [
            {
              timestamp: "2026-12-24T05:00:00Z",
              level: "info",
              category: "diag",
              message: "Healthy",
            },
          ],
        },
      }),
      send: async (url) => ({
        ok: true,
        status: HTTP_OK,
        body: sendMap[url] || { remotePeers: [] },
      }),
    });

    const accounts = [
      makeAccount("alpha@example.com", {
        isLive: true,
        offeredTo: ["wsl"],
        roster: { alias: "Alpha", ciRoles: [] },
      }),
      makeAccount("beta@example.com", {
        offeredTo: ["wsl"],
        roster: { alias: "Beta", ciRoles: [] },
      }),
      makeAccount("not-offered@example.com", {
        offeredTo: [],
        roster: { alias: "NotOffered", ciRoles: [] },
      }),
    ];
    const sides = [{ side: "wsl", online: true, liveAccount: "beta@example.com" }];
    const ctx = {
      dashboard: makeSampleDashboard(accounts),
      sides,
      remoteControl: null,
      api,
      onRerender: () => {
        forceRenderCount += 1;
      },
      onBackgroundRerender: () => {
        bgRenderCount += 1;
      },
    };

    const dom1 = fleetView.render(ctx);
    const sideRow = dom1.findAll((n) => n.dataset?.sideKey === "wsl")[0];
    assert.ok(sideRow);
    const optionValues = sideRow.findAll((n) => n.tagName === "OPTION").map((n) => n.value);
    assert.deepEqual(optionValues, ["alpha@example.com"]);
    const switchBtn = sideRow.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Switch",
    )[0];
    assert.equal(switchBtn.disabled, false);
    switchBtn.dispatch("click");
    assert.deepEqual(switched, [{ side: "wsl", email: "alpha@example.com" }]);

    const bannerDom = fleetView.render({
      ...ctx,
      dashboard: { ...ctx.dashboard, banner: "Switching paused" },
    });
    const bannerBtn = bannerDom
      .findAll((n) => n.dataset?.sideKey === "wsl")[0]
      .findAll((n) => n.tagName === "BUTTON" && n.textContent === "Switch")[0];
    assert.equal(bannerBtn.disabled, true);

    dom1
      .findAll((n) => n.tagName === "BUTTON" && n.textContent === "Load diagnostics")[0]
      .dispatch("click");
    await new Promise((r) => setTimeout(r, 15));

    const dom2 = fleetView.render(ctx);
    const timeline = dom2.findAll((n) => n.getAttribute("data-testid") === "diag-timeline")[0];
    assert.equal(timeline.findAll((n) => n.className === "action-timeline-row").length, 2);

    const traceChip = timeline.findAll((n) => n.className.includes("action-trace-chip"))[0];
    assert.equal(traceChip.textContent, traceA.slice(0, 8));
    traceChip.dispatch("click");
    await new Promise((r) => setTimeout(r, 15));

    const dom3 = fleetView.render(ctx);
    assert.match(dom3.collectText(), /POST \/api\/accounts\/:account\/switch/);
    assert.match(dom3.collectText(), /Switched local account/);
    dom3
      .findAll((n) => n.tagName === "BUTTON" && n.textContent === "Clear filter")[0]
      .dispatch("click");

    const beforeForce = forceRenderCount;
    const beforeBg = bgRenderCount;
    fleetView.invalidateDiagnostics();
    await new Promise((r) => setTimeout(r, 15));
    assert.equal(forceRenderCount, beforeForce);
    assert.ok(bgRenderCount > beforeBg);
  });
});

test("fleet-view persists local and remote side-switch select across re-renders and queues in-flight invalidateDiagnostics", async () => {
  const { fakeDocument } = createFakeDom({ matches: createSelectorMatcher() });
  const prevDoc = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    const { createFleetView } = await loadMod("views/fleet-view.js");
    const fleetView = createFleetView();
    const localSwitched = [];
    const remoteSwitched = [];
    let diagCalls = 0;
    let resolveFirstDiag;
    const firstDiagGate = new Promise((resolve) => {
      resolveFirstDiag = resolve;
    });

    const api = makeStubApi({
      switchSide: (side, email) => localSwitched.push({ side, email }),
      mutate: async (url, _method, body, onDone, actionKey) => {
        remoteSwitched.push({ url, body, actionKey });
        onDone?.({ ok: true, body: {} });
      },
      fetchDiagnostics: async () => {
        diagCalls += 1;
        if (diagCalls === 1) {
          await firstDiagGate;
        }
        return { ok: true, status: HTTP_OK, data: { entries: [] } };
      },
      send: async (url) => {
        if (url === "/api/fleet/config") {
          return {
            ok: true,
            status: HTTP_OK,
            body: {
              syncPaused: false,
              remotePeers: [
                { machine: "laptop-01", label: "Laptop", scope: "fullOperator", paused: false },
              ],
            },
          };
        }
        return { ok: true, status: HTTP_OK, body: { entries: [], spans: [] } };
      },
    });

    const accounts = [
      makeAccount("alpha@example.com", {
        offeredTo: ["wsl"],
        usage: {
          ...makeAccount("alpha@example.com").usage,
          limits: [
            { kind: "weekly_all", label: "7-day", percent: 10, known: true, windowReset: false },
          ],
        },
      }),
      makeAccount("beta@example.com", {
        offeredTo: ["wsl"],
        usage: {
          ...makeAccount("beta@example.com").usage,
          limits: [
            { kind: "weekly_all", label: "7-day", percent: 40, known: true, windowReset: false },
          ],
        },
      }),
    ];
    const ctx = {
      dashboard: {
        ...makeSampleDashboard(accounts),
        remotePeers: [
          {
            machineId: "laptop-01",
            label: "Laptop",
            online: true,
            paused: false,
            canRemoteSwitch: true,
            sides: [{ side: "macos", online: true, liveAccount: null, canRelease: false }],
          },
        ],
      },
      sides: [{ side: "wsl", online: true, liveAccount: null }],
      remoteControl: null,
      api,
      onRerender: () => {},
    };

    const dom1 = fleetView.render(ctx);
    const localSelect = dom1
      .findAll((n) => n.dataset?.sideKey === "wsl")[0]
      .findAll((n) => n.tagName === "SELECT")[0];
    assert.equal(localSelect.value, "alpha@example.com");
    localSelect.value = "beta@example.com";
    localSelect.dispatch("change");

    const remoteSelect = dom1
      .findAll((n) => String(n.className).includes("remote-side-switch"))[0]
      .findAll((n) => n.tagName === "SELECT")[0];
    assert.equal(remoteSelect.value, "alpha@example.com");
    remoteSelect.value = "beta@example.com";
    remoteSelect.dispatch("change");

    const dom2 = fleetView.render(ctx);
    const localRow2 = dom2.findAll((n) => n.dataset?.sideKey === "wsl")[0];
    assert.equal(localRow2.findAll((n) => n.tagName === "SELECT")[0].value, "beta@example.com");
    localRow2
      .findAll((n) => n.tagName === "BUTTON" && n.textContent === "Switch")[0]
      .dispatch("click");
    assert.deepEqual(localSwitched, [{ side: "wsl", email: "beta@example.com" }]);

    const remoteWrap2 = dom2.findAll((n) => String(n.className).includes("remote-side-switch"))[0];
    assert.equal(remoteWrap2.findAll((n) => n.tagName === "SELECT")[0].value, "beta@example.com");
    const remoteBtn2 = remoteWrap2.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Switch",
    )[0];
    assert.equal(remoteBtn2.dataset.actionKey, "switch:laptop-01:macos:beta@example.com");
    remoteBtn2.dispatch("click");
    assert.equal(remoteSwitched.length, 1);
    assert.equal(remoteSwitched[0].body.email, "beta@example.com");

    const loadDiagBtn = dom2.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Load diagnostics",
    )[0];
    loadDiagBtn.dispatch("click");
    assert.equal(diagCalls, 1);
    fleetView.invalidateDiagnostics();
    fleetView.invalidateDiagnostics();
    assert.equal(diagCalls, 1);
    resolveFirstDiag();
    await new Promise((r) => setTimeout(r, 20));
    assert.equal(diagCalls, 2);
  } finally {
    globalThis.document = prevDoc;
  }
});

test("fleet-view preserves server burn order for local side Switch even with lower headroom and preselects recommended", async () => {
  await withFakeDoc(async () => {
    const { createFleetView } = await loadMod("views/fleet-view.js");
    const api = makeStubApi({
      send: async () => ({ ok: true, status: HTTP_OK, body: { remotePeers: [] } }),
    });
    const freshAt = new Date(NOW - 5 * 60 * 1000).toISOString();
    const staleAt = new Date(NOW - 90 * 60 * 1000).toISOString();
    const mkUsage = (capturedAt, sPct, wPct) => ({
      source: "refresh",
      capturedAt,
      limits: [
        { kind: "session", label: "5-hour", percent: sPct, known: true, windowReset: false },
        { kind: "weekly_all", label: "7-day", percent: wPct, known: true, windowReset: false },
      ],
    });
    const burnFirst = makeAccount("burn-first@example.com", {
      offeredTo: ["wsl"],
      usage: mkUsage(freshAt, 20, 65),
    });
    const highHeadroom = makeAccount("high-headroom@example.com", {
      offeredTo: ["wsl"],
      usage: mkUsage(freshAt, 5, 10),
    });
    const renderSelect = (accts) =>
      createFleetView()
        .render({
          dashboard: { ...makeSampleDashboard(accts), capturedAt: new Date(NOW).toISOString() },
          sides: [{ side: "wsl", online: true, liveAccount: null }],
          policy: { staleThresholdMinutes: 30 },
          remoteControl: null,
          api,
          onRerender: () => {},
        })
        .findAll((n) => n.dataset?.sideKey === "wsl")[0]
        .findAll((n) => n.tagName === "SELECT")[0];

    const select = renderSelect([burnFirst, highHeadroom]);
    assert.deepEqual(
      select.findAll((n) => n.tagName === "OPTION").map((n) => n.value),
      ["burn-first@example.com", "high-headroom@example.com"],
    );
    assert.equal(select.value, "burn-first@example.com");

    const staleFirst = makeAccount("stale-first@example.com", {
      offeredTo: ["wsl"],
      usage: mkUsage(staleAt, 20, 65),
    });
    assert.equal(renderSelect([staleFirst, highHeadroom]).value, "high-headroom@example.com");
  });
});

test("accounts-view guards loadMoreHistory with historyGen, catches network errors cleanly, and uses onBackgroundRerender", async () => {
  const { fakeDocument } = createFakeDom({ matches: createSelectorMatcher() });
  const prevDoc = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    const { createAccountsView } = await loadMod("views/accounts-view.js");
    const { DEFAULT_VIEW_V2 } = await loadMod("store.js");
    let failNext = true;
    let releasePage2 = null;
    let forceRerenders = 0;
    let bgRerenders = 0;

    const api = makeStubApi({
      send: async (url) => {
        if (!url.startsWith("/api/lane-history")) {
          return { ok: true, body: {} };
        }
        assert.match(url, /order=desc/);
        if (failNext) {
          failNext = false;
          throw new Error("network down");
        }
        if (url.includes("cursor=c2")) {
          await new Promise((resolve) => {
            releasePage2 = resolve;
          });
          return {
            ok: true,
            body: {
              entries: [
                {
                  at: "2026-12-18T10:00:00Z",
                  role: { tokenSecret: "STALE_PAGE2_TOKEN", organization: "acme" },
                  half: "token",
                  previous: "a@x",
                  account: "b@x",
                  via: "assign",
                },
              ],
              nextCursor: null,
              hasMore: false,
            },
          };
        }
        return {
          ok: true,
          body: {
            entries: [
              {
                at: "2026-12-19T12:00:00Z",
                role: { tokenSecret: "FRESH_PAGE1_TOKEN", organization: "octo" },
                half: "token",
                previous: "c@x",
                account: "d@x",
                via: "assign",
              },
            ],
            nextCursor: "c2",
            hasMore: true,
          },
        };
      },
    });

    const view = createAccountsView();
    const render = () =>
      view.render({
        dashboard: makeSampleDashboard([makeAccount("alpha@example.com")]),
        sides: [],
        state: { ...DEFAULT_VIEW_V2 },
        policy: {},
        api,
        onStateChange: () => {},
        onInspect: () => {},
        onAddAccount: () => {},
        onRerender: () => {
          forceRerenders += 1;
        },
        onBackgroundRerender: () => {
          bgRerenders += 1;
        },
        filterFlyoutOpen: false,
      });

    let dom = render();
    const loadBtn = dom.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Load history",
    )[0];
    loadBtn.dispatch("click");
    await new Promise((r) => setTimeout(r, 15));
    assert.equal(
      loadBtn.disabled,
      false,
      "network error must not leave Load history stuck disabled",
    );

    dom = render();
    const reloadBtn = dom.findAll((n) => n.tagName === "BUTTON" && n.textContent === "Reload")[0];
    reloadBtn.dispatch("click");
    await new Promise((r) => setTimeout(r, 15));

    dom = render();
    const moreBtn = dom.findAll((n) => n.tagName === "BUTTON" && n.textContent === "Load more")[0];
    assert.ok(moreBtn);
    moreBtn.dispatch("click");
    await new Promise((r) => setImmediate(r));

    const beforeForce = forceRerenders;
    const beforeBg = bgRerenders;
    await view.invalidateHousekeeping();
    assert.equal(
      forceRerenders,
      beforeForce,
      "invalidateHousekeeping must not call forced onRerender",
    );
    assert.ok(bgRerenders > beforeBg, "invalidateHousekeeping must call onBackgroundRerender");

    releasePage2();
    await new Promise((r) => setTimeout(r, 15));

    dom = render();
    const text = dom.collectText();
    assert.match(text, /FRESH_PAGE1_TOKEN/);
    assert.equal(
      text.includes("STALE_PAGE2_TOKEN"),
      false,
      "stale loadMoreHistory response must not merge after concurrent invalidateHousekeeping reset",
    );
  } finally {
    globalThis.document = prevDoc;
  }
});

test("accounts-view shows hasMore empty filter hint, preserves loaded tail/cursor on SSE invalidation, keeps prior state on failure, and replaces on explicit Reload", async () => {
  await withFakeDoc(async () => {
    const { createAccountsView } = await loadMod("views/accounts-view.js");
    const { DEFAULT_VIEW_V2 } = await loadMod("store.js");
    let page1Mode = "initial";
    const mkEntry = (at, tokenSecret, org) => ({
      at,
      role: { tokenSecret, organization: org },
      half: "token",
      previous: "old@x",
      account: "new@x",
      via: "assign",
    });
    const api = makeStubApi({
      send: async (url) => {
        if (!url.startsWith("/api/lane-history")) {
          return { ok: true, body: {} };
        }
        if (url.includes("cursor=c2")) {
          return {
            ok: true,
            body: {
              entries: [mkEntry("2026-12-18T10:00:00Z", "TAIL_PAGE2_TOKEN", "acme")],
              nextCursor: "c3",
              hasMore: true,
            },
          };
        }
        if (page1Mode === "fail") {
          return { ok: false, status: 503, body: { error: "down" } };
        }
        if (page1Mode === "sse-new") {
          return {
            ok: true,
            body: {
              entries: [
                mkEntry("2026-12-20T12:00:00Z", "SSE_NEW_TOP_TOKEN", "octo"),
                mkEntry("2026-12-19T12:00:00Z", "PAGE1_TOKEN", "octo"),
              ],
              nextCursor: "c2-fresh",
              hasMore: true,
            },
          };
        }
        return {
          ok: true,
          body: {
            entries: [mkEntry("2026-12-19T12:00:00Z", "PAGE1_TOKEN", "octo")],
            nextCursor: "c2",
            hasMore: true,
          },
        };
      },
    });
    const view = createAccountsView();
    const render = () =>
      view.render({
        dashboard: makeSampleDashboard([makeAccount("alpha@example.com")]),
        sides: [],
        state: { ...DEFAULT_VIEW_V2 },
        policy: {},
        api,
        onStateChange: () => {},
        onInspect: () => {},
        onAddAccount: () => {},
        onRerender: () => {},
        onBackgroundRerender: () => {},
        filterFlyoutOpen: false,
      });

    let dom = render();
    dom
      .findAll((n) => n.tagName === "BUTTON" && n.textContent === "Load history")[0]
      .dispatch("click");
    await new Promise((r) => setTimeout(r, 15));
    dom = render();

    const filterInput = dom.findAll((n) => n.className === "history-filter-input")[0];
    filterInput.value = "does-not-match";
    filterInput.dispatch("input");
    dom = render();
    assert.match(
      dom.collectText(),
      /No match in the loaded entries\. Load more to search older changes\./,
    );
    filterInput.value = "";
    filterInput.dispatch("input");
    dom = render();

    dom
      .findAll((n) => n.tagName === "BUTTON" && n.textContent === "Load more")[0]
      .dispatch("click");
    await new Promise((r) => setTimeout(r, 15));
    dom = render();
    assert.match(dom.collectText(), /TAIL_PAGE2_TOKEN/);

    page1Mode = "fail";
    await view.invalidateHousekeeping();
    dom = render();
    assert.match(dom.collectText(), /PAGE1_TOKEN/);
    assert.match(dom.collectText(), /TAIL_PAGE2_TOKEN/);

    page1Mode = "sse-new";
    await view.invalidateHousekeeping();
    dom = render();
    const mergedItems = dom.findAll((n) => n.dataset?.scrollKey === "accounts-history-list")[0]
      .children;
    assert.equal(
      mergedItems.length,
      3,
      "fresh page 1 must merge & deduplicate on top of loaded tail",
    );
    assert.match(mergedItems[0].collectText(), /SSE_NEW_TOP_TOKEN/);
    assert.match(mergedItems[1].collectText(), /PAGE1_TOKEN/);
    assert.match(mergedItems[2].collectText(), /TAIL_PAGE2_TOKEN/);
    assert.ok(
      dom.findAll((n) => n.tagName === "BUTTON" && n.textContent === "Load more").length === 1,
      "tail cursor hasMore must be preserved",
    );

    dom.findAll((n) => n.tagName === "BUTTON" && n.textContent === "Reload")[0].dispatch("click");
    await new Promise((r) => setTimeout(r, 15));
    dom = render();
    const replacedText = dom.collectText();
    assert.match(replacedText, /SSE_NEW_TOP_TOKEN/);
    assert.equal(
      replacedText.includes("TAIL_PAGE2_TOKEN"),
      false,
      "explicit Reload must replace full list",
    );
  });
});
