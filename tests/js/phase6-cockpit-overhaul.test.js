import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import test from "node:test";

import { loadMod, WWWROOT, withFakeDom } from "./fleet-test-harness.js";

const NOW = Date.parse("2026-12-23T12:00:00Z");

function makeAccount(email, overrides = {}) {
  return {
    email,
    isLive: false,
    hasCredentials: true,
    standing: "usable",
    canSwitchHere: true,
    offeredTo: ["wsl"],
    heldAway: false,
    cliLoggedOut: null,
    loginDead: false,
    loginPaused: false,
    sessionFamilyCount: 1,
    parkedSessionCount: 1,
    activeHolders: [],
    isMultiActive: false,
    holders: [],
    peerLoggedInMachines: [],
    peerStoredSecrets: [],
    peerPullAvailableFrom: null,
    remoteTargets: [],
    roster: {
      email,
      alias: email.split("@")[0],
      paused: false,
      ciRoles: [],
      ciTokenStoredOn: "2026-12-01",
      consoleApiKeySetOn: "2026-12-01",
    },
    refresh: { state: "read", message: null },
    usage: {
      source: "refresh",
      capturedAt: new Date(NOW - 5 * 60000).toISOString(),
      limits: [
        {
          kind: "weekly_all",
          label: "7-day",
          percent: 35,
          resetsAt: new Date(NOW + 20 * 3600000).toISOString(),
          known: true,
          windowReset: false,
        },
        {
          kind: "session",
          label: "5-hour",
          percent: 12,
          resetsAt: new Date(NOW + 3 * 3600000).toISOString(),
          known: true,
          windowReset: false,
        },
      ],
    },
    ...overrides,
  };
}

function makeFleetDashboard(accounts, overrides = {}) {
  return {
    capturedAt: new Date(NOW).toISOString(),
    machineId: "workstation-01",
    machineLabel: "Workstation",
    localSide: "windows",
    version: "3.12.0",
    syncPaused: false,
    refresh: { inProgress: false, lockedUntil: null, summary: "All up to date" },
    accounts,
    alerts: [],
    alertThresholds: [80, 90],
    warnings: [],
    remotePeers: [
      {
        machineId: "laptop-01",
        label: "Laptop",
        online: true,
        paused: false,
        canRemoteSwitch: true,
        lastSeenAt: new Date(NOW - 4000).toISOString(),
        lastSyncedAt: new Date(NOW - 4000).toISOString(),
        sides: [
          { side: "windows", online: true, liveAccount: "remote@example.com", canRelease: false },
          { side: "wsl", online: true, liveAccount: null, canRelease: true },
        ],
      },
    ],
    ...overrides,
  };
}

function bootAppHarness(fetchHandler, options = {}) {
  const state = {
    toasts: [],
    confirms: [],
    intervals: [],
    clearedIntervals: [],
    timeouts: [],
    clearedTimeouts: [],
    busyEvents: [],
    api: null,
  };
  const toastEl = { hidden: true, replaceChildren() {}, setAttribute() {}, textContent: "" };
  const shellEl = { hidden: true };
  const doc = {
    hidden: false,
    documentElement: { setAttribute() {}, getAttribute: () => null, style: { setProperty() {} } },
    body: { firstChild: null, insertBefore() {} },
    getElementById(id) {
      return id === "toast" ? toastEl : id === "app-shell" ? shellEl : null;
    },
    querySelector(sel) {
      return sel === 'meta[name="ccar-instance-token"]' ? { getAttribute: () => "tok-123" } : null;
    },
    createElement: (tag) => new FakeNode(tag),
    addEventListener() {},
  };
  const win = {
    localStorage: null,
    location: { hash: "", pathname: "/", search: "" },
    history: { replaceState() {} },
    addEventListener() {},
    removeEventListener() {},
  };
  const appSource = fs
    .readFileSync(path.join(WWWROOT, "app.js"), "utf8")
    .replace('import("/modules/boot.js")', "Promise.resolve({ startApp(rt) { __capture(rt); } })");
  const runApp = new Function(
    "document",
    "window",
    "fetch",
    "setInterval",
    "clearInterval",
    "setTimeout",
    "clearTimeout",
    "__capture",
    appSource,
  );
  let booted = false;
  const bootDash = options.initialDashboard || {
    accounts: [{ email: "a@example.com", roster: { alias: "A" } }],
    refresh: { inProgress: false },
  };
  const bootResponses = {
    "/api/dashboard": JSON.stringify(bootDash),
    "/api/sides": "[]",
    "/api/browser-profiles": "[]",
    "/api/remote-control": '{"running":false}',
    "/api/refresh": "{}",
  };
  const fakeFetch = async (url, opts) => {
    if (!booted && Object.hasOwn(bootResponses, url)) {
      return { ok: true, status: 200, text: async () => bootResponses[url] };
    }
    return fetchHandler(url, opts);
  };
  let nextIntervalId = 100;
  let nextTimeoutId = 500;
  const setIntervalFn = (fn, ms) => {
    const id = ++nextIntervalId;
    state.intervals.push({ id, fn, ms });
    return id;
  };
  const clearIntervalFn = (id) => {
    state.clearedIntervals.push(id);
  };
  const setTimeoutFn = options.useRealTimers
    ? setTimeout
    : (fn, ms) => {
        const id = ++nextTimeoutId;
        state.timeouts.push({ id, fn, ms });
        return id;
      };
  const clearTimeoutFn = options.useRealTimers
    ? clearTimeout
    : (id) => {
        state.clearedTimeouts.push(id);
      };

  runApp(
    doc,
    win,
    fakeFetch,
    setIntervalFn,
    clearIntervalFn,
    setTimeoutFn,
    clearTimeoutFn,
    (rt) => {
      state.api = rt.api;
      state.api.setHooks({
        confirmAction: async (opts) => {
          state.confirms.push(opts);
          return options.confirmAnswers?.length ? options.confirmAnswers.shift() : true;
        },
        pushToast: (_host, text, kind) => state.toasts.push({ text, kind }),
        onBusyChange: (busy, map) => state.busyEvents.push({ busy, keys: Array.from(map.keys()) }),
        onDashboard: () => {},
        onConnectionState: () => {},
      });
    },
  );

  return {
    state,
    async ready() {
      await Array.from({ length: 12 }).reduce(
        (chain) => chain.then(() => new Promise((r) => setImmediate(r))),
        Promise.resolve(),
      );
      booted = true;
      state.toasts.length = 0;
      state.confirms.length = 0;
      state.busyEvents.length = 0;
      return state.api;
    },
  };
}

test("selectedMachine defaults to local, scopes fleet strip (2-up) and matrix columns while preserving full roster and cross-machine badges", async () => {
  const { DEFAULT_VIEW_V2, parseViewV2, uiPreferencesFromState, statePatchFromUiPreferences } =
    await import("../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/store.js");
  assert.equal(DEFAULT_VIEW_V2.selectedMachine, "local");
  assert.equal(DEFAULT_VIEW_V2.preset, "anthropic");
  assert.equal(DEFAULT_VIEW_V2.accentHue, 38);
  assert.equal(DEFAULT_VIEW_V2.density, "comfortable");
  assert.equal(DEFAULT_VIEW_V2.typography, "serif");
  assert.equal(DEFAULT_VIEW_V2.radiusLg, 12);

  const parsed = parseViewV2(
    JSON.stringify({
      preset: "obsidian",
      mode: "light",
      accentHue: 245,
      density: "compact",
      typography: "sans",
      radiusLg: 8,
      selectedMachine: "laptop-01",
    }),
  );
  assert.equal(parsed.preset, "obsidian");
  assert.equal(parsed.theme, "light");
  assert.equal(parsed.accentHue, 245);
  assert.equal(parsed.density, "compact");
  assert.equal(parsed.typography, "sans");
  assert.equal(parsed.radiusLg, 8);
  assert.equal(parsed.selectedMachine, "laptop-01");
  assert.deepEqual(uiPreferencesFromState(parsed), {
    preset: "obsidian",
    mode: "light",
    accentHue: 245,
    shell: "sidebar",
    density: "compact",
    typography: "sans",
    radiusLg: 8,
  });
  assert.deepEqual(
    statePatchFromUiPreferences({ preset: "forest", mode: "dark", accentHue: 145 }),
    { preset: "forest", theme: "dark", accentHue: 145 },
  );

  await withFakeDom(async () => {
    const { renderBurnView } = await loadMod("views/burn-view.js");
    const localAcct = makeAccount("local@example.com", {
      isLive: true,
      holders: [
        {
          machineId: "workstation-01",
          machineLabel: "Workstation",
          side: "windows",
          isLocal: true,
          online: true,
        },
      ],
    });
    const remoteAcct = makeAccount("remote@example.com", {
      holders: [
        {
          machineId: "laptop-01",
          machineLabel: "Laptop",
          side: "windows",
          isLocal: false,
          online: true,
        },
      ],
    });
    const dashboard = makeFleetDashboard([localAcct, remoteAcct]);
    const sides = [{ side: "wsl", online: true, liveAccount: null }];
    const changes = [];
    const api = { isBusy: () => false, isActionInFlight: () => false };

    const localView = renderBurnView({
      dashboard,
      sides,
      state: { ...DEFAULT_VIEW_V2, selectedMachine: "local", group: false },
      api,
      onStateChange: (patch) => changes.push(patch),
      onInspect: () => {},
      onRerender: () => {},
    });

    const switcherBtns = localView.findAll(
      (n) =>
        n.tagName === "BUTTON" &&
        n.dataset.machine !== undefined &&
        n.className.includes("seg-choice"),
    );
    assert.deepEqual(
      switcherBtns.map((b) => [b.dataset.machine, b.getAttribute("aria-pressed")]),
      [
        ["local", "true"],
        ["laptop-01", "false"],
        ["all", "false"],
      ],
    );
    const strip = localView.findAll((n) => n.id === "now")[0];
    assert.equal(strip.dataset.laneCount, "2");
    assert.equal(strip.style["--lane-count"], "2");

    const rows = localView.findAll((n) => n.className.includes("ledger-row"));
    assert.equal(rows.length, 2, "full account roster stays visible when scoped to local");
    const matrixHeaders = localView
      .findAll((n) => n.className === "matrix-machine-label")
      .map((n) => n.textContent);
    assert.deepEqual(matrixHeaders, ["Workstation"]);

    const remoteRow = rows.find((r) => r.dataset.email === "remote@example.com");
    const crossBadges = remoteRow.findAll((n) => n.className === "cross-machine-badges");
    assert.equal(crossBadges.length, 1);
    assert.match(crossBadges[0].collectText(), /L:Win/);

    switcherBtns[1].click();
    assert.deepEqual(changes[0], { selectedMachine: "laptop-01" });

    const allView = renderBurnView({
      dashboard,
      sides,
      state: { ...DEFAULT_VIEW_V2, selectedMachine: "all", group: false },
      api,
      onStateChange: () => {},
      onInspect: () => {},
      onRerender: () => {},
    });
    assert.equal(allView.findAll((n) => n.id === "now")[0].dataset.laneCount, "4");
    assert.deepEqual(
      allView.findAll((n) => n.className === "matrix-machine-label").map((n) => n.textContent),
      ["Workstation", "Laptop"],
    );
  });
});

test("keyed inFlightActions prevents double-click spam, renders spinner on active cell, and recovers on AbortController timeout", async () => {
  let resolveSwitch;
  let switchCalls = 0;
  const harness = bootAppHarness(async (url, opts) => {
    if (url === "/api/remote-control") {
      return { ok: true, status: 200, text: async () => '{"running":false}' };
    }
    if (url.endsWith("/switch")) {
      switchCalls += 1;
      return new Promise((resolve, reject) => {
        if (opts?.signal) {
          opts.signal.addEventListener("abort", () => {
            const err = new Error("Aborted");
            err.name = "AbortError";
            reject(err);
          });
        }
        resolveSwitch = resolve;
      });
    }
    return { ok: true, status: 200, text: async () => '{"accounts":[]}' };
  });

  const api = await harness.ready();
  const first = api.switchTo("a@example.com");
  await new Promise((r) => setImmediate(r));
  assert.equal(api.isActionInFlight("switch:local:a@example.com"), true);

  const dup = await api.switchTo("a@example.com");
  assert.equal(dup.skipped, true, "duplicate click suppressed while action is in flight");
  assert.equal(switchCalls, 1);

  resolveSwitch({ ok: true, status: 200, text: async () => '{"now":"a@example.com"}' });
  await first;
  assert.equal(api.isActionInFlight("switch:local:a@example.com"), false);

  const timeoutHarness = bootAppHarness(
    async (_url, opts) =>
      new Promise((_resolve, reject) => {
        opts.signal.addEventListener("abort", () => {
          const err = new Error("Aborted");
          err.name = "AbortError";
          reject(err);
        });
      }),
    { useRealTimers: true },
  );
  const timeoutApi = await timeoutHarness.ready();
  await assert.rejects(() => timeoutApi.send("/api/dashboard", "GET", null, 25), /timed out/i);

  await withFakeDom(async () => {
    const { buildMatrixRowGroups } = await loadMod("matrix-cells.js");
    const acct = makeAccount("a@example.com");
    const dash = makeFleetDashboard([acct]);
    const group = {
      machineId: "workstation-01",
      machineLabel: "Workstation",
      isLocal: true,
      online: true,
      lanes: [
        {
          isLocal: true,
          isNative: true,
          machineId: "workstation-01",
          machineLabel: "Workstation",
          side: "windows",
          label: "Win",
          online: true,
        },
      ],
    };
    const row = buildMatrixRowGroups({
      account: acct,
      groups: [group],
      dashboard: dash,
      accounts: [acct],
      api: {
        isBusy: () => true,
        isActionInFlight: (k) => k === "switch:local:a@example.com",
      },
      onInspect: () => {},
    });
    const btn = row.findAll((n) => n.tagName === "BUTTON")[0];
    assert.equal(btn.disabled, true);
    assert.equal(btn.getAttribute("aria-busy"), "true");
    assert.equal(btn.findAll((n) => n.className === "spinner").length, 1);
  });
});

test("non-stacking poll guard prevents overlapping ticks, accelerates to 2s during active refresh, and switchSide handles ForeignFamily + followAssignJob timeout cap", async () => {
  let dashCalls = 0;
  let pauseDash = true;
  let releaseDash;
  let dashResponse = { accounts: [], refresh: { inProgress: true } };
  const harness = bootAppHarness(
    async (url) => {
      if (url === "/api/dashboard") {
        dashCalls += 1;
        if (pauseDash) {
          return new Promise((resolve) => {
            releaseDash = () =>
              resolve({ ok: true, status: 200, text: async () => JSON.stringify(dashResponse) });
          });
        }
        return { ok: true, status: 200, text: async () => JSON.stringify(dashResponse) };
      }
      if (url === "/api/sides") {
        return { ok: true, status: 200, text: async () => "[]" };
      }
      if (url === "/api/sides/wsl/accounts/a%40example.com/switch") {
        return {
          ok: false,
          status: 409,
          text: async () => JSON.stringify({ refusal: "ForeignFamily", message: "Superseded" }),
        };
      }
      if (url === "/api/sides/wsl/accounts/a%40example.com/switch?quarantineForeignFamily=true") {
        return {
          ok: true,
          status: 200,
          text: async () =>
            JSON.stringify({ side: "wsl", now: "a@example.com", quarantinedAt: "2026-12-23" }),
        };
      }
      return { ok: true, status: 200, text: async () => "{}" };
    },
    { confirmAnswers: [true] },
  );

  const api = await harness.ready();
  assert.equal(harness.state.intervals[0].ms, 10000);

  const poll1 = api.refresh(false);
  const poll2 = api.refresh(false);
  assert.equal(dashCalls, 1, "in-flight poll blocks stacking refresh calls");
  releaseDash();
  await Promise.all([poll1, poll2]);

  const fastInterval = harness.state.intervals.at(-1);
  assert.equal(fastInterval.ms, 2000, "switches to 2s polling while dashboard.refresh.inProgress");

  pauseDash = false;
  dashResponse = { accounts: [], refresh: { inProgress: false } };
  await api.switchSide("wsl", "a@example.com");
  assert.ok(
    harness.state.toasts.some((t) => t.text.includes("quarantined at 2026-12-23")),
    "switchSide retries with quarantineForeignFamily=true on ForeignFamily refusal",
  );
  assert.equal(
    harness.state.intervals.at(-1).ms,
    10000,
    "returns to 10s polling once dashboard.refresh.inProgress becomes false",
  );

  const jobHarness = bootAppHarness(async (url) => {
    if (url.startsWith("/api/assign/")) {
      return { ok: true, status: 200, text: async () => '{"id":"job-1","done":false,"rows":[]}' };
    }
    return { ok: true, status: 200, text: async () => '{"accounts":[]}' };
  });
  const jobApi = await jobHarness.ready();
  const jobPromise = jobApi.followAssignJob({ id: "job-1", done: false, rows: [] }, () => {}, {
    maxMs: 5,
  });
  await new Promise((r) => setTimeout(r, 10));
  const pollTimer = jobHarness.state.timeouts.find((t) => t.ms === 1000);
  assert.ok(pollTimer, "followAssignJob scheduled next poll timer");
  pollTimer.fn();
  const capped = await jobPromise;
  assert.equal(capped, null);
  assert.ok(jobHarness.state.toasts.some((t) => t.text.includes("timed out")));
});

test("Sentence-case diagnostic dictionary prevents raw PascalCase leakage and ledger-grid renders expandable inline diagnostics", async () => {
  const { formatDiagnostic, formatStaleAge } = await loadMod("format.js");
  const { accountDiagnostic } = await loadMod("domain.js");

  const cases = [
    ["SessionWillRefresh", "Idle session refresh needed", "session_will_refresh"],
    ["HeldElsewhere", "Held on another machine", "held_elsewhere"],
    ["LoginDead", "Sign-in expired", "login_dead"],
    ["LoginPresumedDead", "Sign-in likely expired", "login_presumed_dead"],
    ["RateLimited", "Rate limited", "rate_limited"],
    ["CustomBackendFailure", "Custom backend failure", "custom_backend_failure"],
  ];
  for (const [raw, expectedLabel, expectedSnake] of cases) {
    const out = formatDiagnostic(raw);
    assert.equal(out.label, expectedLabel);
    assert.equal(out.code, expectedSnake);
    assert.equal(out.label.includes(raw), false, `must not leak raw enum ${raw}`);
  }
  assert.equal(formatStaleAge(47 * 60), "47m stale");

  await withFakeDom(async () => {
    const { renderLedgerGrid } = await loadMod("ledger-grid.js");
    const staleAcct = makeAccount("stale-ci@example.com", {
      roster: {
        email: "stale-ci@example.com",
        alias: "Stale CI Account",
        paused: false,
        ciRoles: [{ name: "evals", tokenSecret: "EVALS_TOKEN", organization: "octo" }],
        ciTokenStoredOn: "2026-11-01",
      },
      refresh: { state: "read-failed", failureReason: "SessionWillRefresh" },
      usage: {
        source: "refresh",
        capturedAt: new Date(NOW - 47 * 60000).toISOString(),
        limits: [
          {
            kind: "weekly_all",
            label: "7-day",
            percent: 49,
            resetsAt: new Date(NOW + 22 * 3600000).toISOString(),
            known: true,
            windowReset: false,
          },
          {
            kind: "session",
            label: "5-hour",
            percent: 12,
            resetsAt: new Date(NOW + 2 * 3600000).toISOString(),
            known: true,
            windowReset: false,
          },
        ],
      },
    });
    const dashboard = makeFleetDashboard([staleAcct]);
    assert.equal(accountDiagnostic(staleAcct, dashboard, NOW).code, "session_will_refresh");

    const rotatedPayloads = [];
    let refreshed = 0;
    let toggledState = null;
    const api = {
      isBusy: () => false,
      isActionInFlight: () => false,
      refreshAccount: () => {
        refreshed += 1;
      },
      smartRotateCi: (payload) => {
        rotatedPayloads.push(payload);
      },
    };

    const grid = renderLedgerGrid({
      items: [{ account: staleAcct, hidden: false }],
      dashboard,
      sides: [],
      state: {
        page: 1,
        pageSize: "all",
        sort: "burn",
        group: false,
        showRoles: true,
        selectedMachine: "local",
        expandedEmail: "stale-ci@example.com",
      },
      api,
      onStateChange: (patch) => {
        toggledState = patch;
      },
      onInspect: () => {},
    });

    const text = grid.collectText();
    assert.match(text, /Burn now/);
    assert.match(text, /47m stale/);
    assert.match(text, /Idle session refresh needed/);
    assert.equal(text.includes("SessionWillRefresh"), false, "no raw PascalCase enum in UI");
    assert.match(
      text,
      /session_will_refresh/,
      "snake_case code shown inside expandable diagnostics",
    );

    const expandBtn = grid.findAll((n) => n.className === "row-expand-btn")[0];
    assert.equal(expandBtn.getAttribute("aria-expanded"), "true");
    assert.equal(expandBtn.getAttribute("aria-controls"), "diag-row-0");
    expandBtn.click();
    assert.deepEqual(toggledState, { expandedEmail: null });

    const diagPane = grid.findAll((n) => n.id === "diag-row-0")[0];
    assert.ok(diagPane);
    const refreshBtn = diagPane.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Refresh usage"),
    )[0];
    const rotateBtn = diagPane.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Rotate CI roles"),
    )[0];
    refreshBtn.click();
    rotateBtn.click();
    assert.equal(refreshed, 1);
    assert.deepEqual(rotatedPayloads, [
      {
        sourceAccount: "stale-ci@example.com",
        roles: ["evals"],
        expectedCurrentAccount: "stale-ci@example.com",
      },
    ]);
  });
});

test("actionable Notices parse quarantine paths with Inspect path toggle and 1-click Delete old credential", async () => {
  await withFakeDom(async () => {
    const { parseNotice, renderActionableNotices } = await import(
      "../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/notices.js"
    );
    const rawWarning =
      "Superseded token family quarantined for alice@example.com at /tmp/ccar-test/quarantine/superseded/alice@example.com/7376710642f1/.credentials.json";
    const parsed = parseNotice(rawWarning, 0);
    assert.equal(parsed.isQuarantine, true);
    assert.equal(parsed.email, "alice@example.com");
    assert.ok(parsed.path.endsWith(".credentials.json"));
    assert.equal(parsed.summary, "Superseded token family quarantined for alice@example.com");

    const expanded = new Set();
    const deleted = [];
    const api = {
      isActionInFlight: () => false,
      confirm: async () => true,
      deleteOldCredential: async (p) => {
        deleted.push(p);
      },
    };

    const collapsedNode = renderActionableNotices({
      warnings: [rawWarning],
      api,
      expandedIds: expanded,
      onToggleExpand: (id) => expanded.add(id),
    });
    assert.equal(collapsedNode.findAll((n) => n.className.includes("notice-path-box")).length, 0);
    const inspectBtn = collapsedNode.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Inspect path",
    )[0];
    assert.equal(inspectBtn.getAttribute("aria-expanded"), "false");
    inspectBtn.click();
    assert.equal(expanded.has("notice-0"), true);

    const expandedNode = renderActionableNotices({
      warnings: [rawWarning],
      api,
      expandedIds: expanded,
      onToggleExpand: () => {},
    });
    const pathBox = expandedNode.findAll((n) => n.className.includes("notice-path-box"))[0];
    assert.ok(pathBox);
    assert.equal(pathBox.textContent, parsed.path);

    const delBtn = expandedNode.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Delete old credential"),
    )[0];
    delBtn.click();
    await new Promise((r) => setImmediate(r));
    assert.deepEqual(deleted, [
      "quarantine/superseded/alice@example.com/7376710642f1/.credentials.json",
    ]);
  });
});

test("Theme & policy studio drawer, CI Smart Rotate, attribution, fleet config error surfacing, and WCAG CSS tokens hold", async () => {
  const appCss = fs.readFileSync(path.join(WWWROOT, "app.css"), "utf8");
  const studioCss = fs.readFileSync(path.join(WWWROOT, "modules/studio.css"), "utf8");
  assert.ok(appCss.includes("min-block-size: 100dvh;"));
  assert.ok(appCss.includes("--faint: light-dark(oklch(0.49 0.01 85), oklch(0.67 0.01 82));"));
  assert.ok(appCss.includes(':root[data-preset="obsidian"]'));
  assert.ok(appCss.includes(':root[data-preset="forest"]'));
  assert.ok(appCss.includes(':root[data-preset="high-contrast"]'));
  assert.ok(studioCss.includes("inline-size: 44px;"));
  assert.ok(studioCss.includes("min-block-size: 24px;"));
  assert.ok(studioCss.includes("visibility: hidden;"));

  await withFakeDom(async (doc) => {
    const { createStudioDrawer } = await loadMod("studio-drawer.js");
    const { createAssignView } = await loadMod("views/assign-view.js");
    const { createFleetView } = await loadMod("views/fleet-view.js");
    const { DEFAULT_VIEW_V2 } = await loadMod("store.js");

    const host = doc.createElement("div");
    doc.body.appendChild(host);
    const opener = doc.createElement("button");
    doc.body.appendChild(opener);
    opener.focus();

    const patches = [];
    let savedArgs = null;
    const studio = createStudioDrawer(host, {
      onStateChange: (p) => patches.push(p),
      onSaveServer: async (ui, pol) => {
        savedArgs = { ui, pol };
      },
      api: { showToast: () => {} },
    });
    studio.render(DEFAULT_VIEW_V2);
    const drawerEl = host.findAll((n) => n.id === "studio-drawer")[0];
    assert.equal(drawerEl.getAttribute("role"), "dialog");
    assert.equal(drawerEl.getAttribute("aria-modal"), "true");
    assert.equal(drawerEl.getAttribute("aria-hidden"), "true");
    assert.equal(drawerEl.inert, true);

    studio.open(DEFAULT_VIEW_V2);
    assert.equal(drawerEl.getAttribute("aria-hidden"), "false");
    assert.equal(drawerEl.inert, false);

    const switches = drawerEl.findAll((n) => n.getAttribute("role") === "switch");
    assert.equal(switches.length, 4);
    assert.equal(switches[0].getAttribute("aria-checked"), "true");
    switches[0].click();
    assert.equal(studio.getPolicy().avoidLocalLiveHolders, false);

    const saveBtn = drawerEl.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Save settings",
    )[0];
    saveBtn.click();
    await new Promise((r) => setImmediate(r));
    assert.equal(savedArgs.pol.avoidLocalLiveHolders, false);

    doc.dispatch("keydown", { key: "Escape" });
    assert.equal(studio.isOpen(), false);
    assert.equal(drawerEl.inert, true);
    assert.equal(opener.focused, true);

    let smartRotateCalls = 0;
    const assignDom = createAssignView().render({
      dashboard: makeFleetDashboard([makeAccount("a@example.com")], {
        ciLaneAttribution: [{ role: "evals", pctShare: 54, runs7d: 19 }],
      }),
      sides: [],
      state: { ...DEFAULT_VIEW_V2 },
      api: {
        isBusy: () => false,
        isActionInFlight: () => false,
        getLastRoleCheck: () => null,
        smartRotateCi: () => {
          smartRotateCalls += 1;
        },
      },
      onStateChange: () => {},
      onRerender: () => {},
    });
    assert.match(assignDom.collectText(), /7-day quota share by CI lane/);
    assert.match(assignDom.collectText(), /evals \(19 runs\)/);
    const smartBtn = assignDom.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Smart rotate CI"),
    )[0];
    smartBtn.click();
    assert.equal(smartRotateCalls, 1);

    let rerenders = 0;
    const fleetView = createFleetView();
    const failApi = {
      isBusy: () => false,
      isActionInFlight: () => false,
      send: async () => ({ ok: false, status: 503, body: { error: "mesh unavailable" } }),
      fetchDiagnostics: async () => ({ ok: false, status: 404 }),
      fetchCompactStatus: async () => ({
        ok: true,
        data: { machine: "W", activeSides: [], notices: 0 },
      }),
    };
    const renderFleet = () =>
      fleetView.render({
        dashboard: makeFleetDashboard([]),
        sides: [],
        remoteControl: null,
        state: { ...DEFAULT_VIEW_V2 },
        api: failApi,
        onRerender: () => {
          rerenders += 1;
        },
      });
    renderFleet();
    await new Promise((r) => setImmediate(r));
    const afterFail = renderFleet();
    assert.ok(rerenders >= 1);
    assert.match(
      afterFail.collectText(),
      /Fleet configuration could not be loaded: mesh unavailable/,
    );

    const diagBtn = afterFail.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Load diagnostics",
    )[0];
    diagBtn.click();
    await new Promise((r) => setImmediate(r));
    const afterDiag = renderFleet();
    assert.match(afterDiag.collectText(), /Diagnostics endpoint is not enabled/);
  });
});
