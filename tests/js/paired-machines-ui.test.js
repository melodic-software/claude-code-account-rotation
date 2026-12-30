const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { WWWROOT, loadMod, withFakeDom } = require("./fleet-test-harness.js");
const { loadStartShell, withFakeDom: withShellDom } = require("./shell-test-harness.js");

const NOW = Date.parse("2026-12-21T12:00:00Z");

function flush() {
  return new Promise((resolve) => setImmediate(resolve));
}

function supportModalDialogs(doc) {
  const { createElement } = doc;
  doc.createElement = (tag) => {
    const node = createElement(tag);
    if (tag === "dialog") {
      node.open = false;
      node.showModal = () => {
        node.open = true;
      };
      node.close = (value = "") => {
        node.returnValue = value;
        node.open = false;
        node.dispatch("close");
      };
    }
    return node;
  };
}

function fleetViewCtx(dashboard, api, onRerender) {
  return {
    dashboard,
    sides: [],
    remoteControl: null,
    state: { showPaceTick: false, showRemotePeersInRail: true },
    api,
    onInspect: () => {},
    onRerender,
  };
}

function makeAccount(email, overrides = {}) {
  return {
    email,
    isLive: false,
    hasCredentials: true,
    standing: "usable",
    canSwitchHere: true,
    offeredTo: ["wsl"],
    heldAway: false,
    sessionFamilyCount: 1,
    parkedSessionCount: 1,
    activeHolders: [],
    isMultiActive: false,
    holders: [],
    peerLoggedInMachines: [],
    peerStoredSecrets: [],
    peerPullAvailableFrom: null,
    refresh: { state: "read" },
    roster: { alias: email.split("@")[0], notes: null, paused: false, ciRoles: [] },
    usage: {
      source: "refresh",
      capturedAt: new Date(NOW - 30000).toISOString(),
      limits: [
        {
          kind: "session",
          label: "5-hour",
          percent: 15,
          known: true,
          windowReset: false,
          resetsAt: new Date(NOW + 3 * 3600000).toISOString(),
        },
        {
          kind: "weekly_all",
          label: "7-day",
          percent: 30,
          known: true,
          windowReset: false,
          resetsAt: new Date(NOW + 48 * 3600000).toISOString(),
        },
      ],
    },
    ...overrides,
  };
}

function makeDashboard(accounts, overrides = {}) {
  return {
    machineId: "laptop-01",
    machineLabel: "Laptop",
    syncPaused: false,
    version: "3.9.0+1234567890abcdef",
    capturedAt: new Date(NOW).toISOString(),
    accounts,
    alerts: [],
    warnings: [],
    alertThresholds: [],
    refresh: { inProgress: false, lockedUntil: null, summary: null },
    remotePeers: [
      {
        machineId: "desktop-01",
        label: "Desktop",
        online: true,
        paused: false,
        lastSeenAt: new Date(NOW - 12000).toISOString(),
        lastSyncedAt: new Date(NOW - 12000).toISOString(),
        lastSyncError: null,
        version: "3.9.0+1234567890abcdef",
        versionDrift: false,
        sides: [
          { side: "windows", online: true, liveAccount: "alpha@example.com", detail: null },
          { side: "wsl", online: true, liveAccount: null, detail: null },
        ],
      },
    ],
    ...overrides,
  };
}

test("store.js validates machineFilter, showRemoteHolders, and showRemotePeersInRail", async () => {
  const { DEFAULT_VIEW_V2, parseViewV2 } = await import(
    "../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/store.js"
  );
  assert.equal(DEFAULT_VIEW_V2.machineFilter, "all");
  assert.equal(DEFAULT_VIEW_V2.showRemoteHolders, true);
  assert.equal(DEFAULT_VIEW_V2.showRemotePeersInRail, true);

  const okIds = ["all", "local", "ready-here", "needs-login-here", "desktop-01", "mac_pro-2"];
  for (const valid of okIds) {
    assert.equal(parseViewV2(JSON.stringify({ machineFilter: valid })).machineFilter, valid);
  }
  const badIds = ["", "../etc", "bad space", "mac_pro.2", "-lead", "a".repeat(70), 42, null];
  for (const invalid of badIds) {
    assert.equal(parseViewV2(JSON.stringify({ machineFilter: invalid })).machineFilter, "all");
  }
  assert.equal(parseViewV2(JSON.stringify({ showRemoteHolders: false })).showRemoteHolders, false);
  assert.equal(
    parseViewV2(JSON.stringify({ showRemotePeersInRail: false })).showRemotePeersInRail,
    false,
  );
});

test("fleet-domain.js handles holders, machine filters, and fleetSyncSummary states", async () => {
  const {
    accountHolders,
    fleetSyncSummary,
    formatHolderLabel,
    matchesMachineFilter,
    peerLabelForMachine,
    sharedHoldersTooltip,
  } = await import("../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/fleet-domain.js");

  const dashboard = makeDashboard([]);
  assert.equal(peerLabelForMachine("desktop-01", dashboard), "Desktop");
  assert.equal(peerLabelForMachine("laptop-01", dashboard), "Laptop");

  const sharedAcct = makeAccount("alpha@example.com", {
    isLive: true,
    holders: [
      {
        machineId: "laptop-01",
        machineLabel: "Laptop",
        side: "windows",
        isLocal: true,
        online: true,
      },
      {
        machineId: "desktop-01",
        machineLabel: "Desktop",
        side: "wsl",
        isLocal: false,
        online: false,
      },
    ],
  });
  const holders = accountHolders(sharedAcct, dashboard);
  assert.equal(formatHolderLabel(holders[0]), "Laptop \u00b7 Win");
  assert.equal(formatHolderLabel(holders[1]), "Desktop \u00b7 WSL (offline)");
  assert.equal(
    sharedHoldersTooltip(holders),
    "Shared quota burn across Laptop \u00b7 Win and Desktop \u00b7 WSL (offline)",
  );

  const remotePullAcct = makeAccount("beta@example.com", {
    hasCredentials: false,
    isLive: false,
    peerLoggedInMachines: ["Desktop"],
    peerPullAvailableFrom: "Desktop",
  });
  assert.equal(matchesMachineFilter(sharedAcct, "local", dashboard), true);
  assert.equal(matchesMachineFilter(remotePullAcct, "local", dashboard), false);
  assert.equal(matchesMachineFilter(sharedAcct, "ready-here", dashboard), true);
  assert.equal(matchesMachineFilter(remotePullAcct, "ready-here", dashboard), false);
  assert.equal(matchesMachineFilter(remotePullAcct, "needs-login-here", dashboard), true);
  assert.equal(matchesMachineFilter(remotePullAcct, "desktop-01", dashboard), true);

  assert.equal(
    fleetSyncSummary(makeDashboard([], { remotePeers: [], syncPaused: false }), NOW),
    null,
  );
  assert.equal(
    fleetSyncSummary(makeDashboard([], { remotePeers: [], syncPaused: true }), NOW).label,
    "Isolated mode",
  );
  assert.equal(fleetSyncSummary(dashboard, NOW).label, "Synced with Desktop \u00b7 12s ago");
  assert.equal(
    fleetSyncSummary(
      makeDashboard([], {
        remotePeers: [{ machineId: "desktop-01", label: "Desktop", online: false, paused: false }],
      }),
      NOW,
    ).label,
    "Desktop offline \u00b7 local mode",
  );
  assert.equal(
    fleetSyncSummary(
      makeDashboard([], {
        remotePeers: [{ machineId: "desktop-01", label: "Desktop", online: false, paused: true }],
      }),
      NOW,
    ).label,
    "Peer sync paused",
  );
});

test("fleet-api.js rejects malformed bundles before network and sends explicit scope on POST", async () => {
  const { pairRemotePeer, parsePairingBundleText } = await loadMod("fleet-api.js");
  const calls = [];
  const api = {
    mutate: (url, method, body, onDone) => {
      calls.push({ url, method, body });
      const res = {
        ok: true,
        status: 201,
        body: { peer: { label: body.label }, initialSync: null },
      };
      onDone?.(res);
      return Promise.resolve(res);
    },
  };

  const malformed = await pairRemotePeer(api, "{not-json", { scope: "readOnlyTelemetry" });
  assert.equal(malformed.ok, false);
  assert.equal(calls.length, 0);

  const secretLeak = parsePairingBundleText(
    JSON.stringify({
      machine: "desktop-01",
      baseUrl: "https://peer-a.example.test:48215",
      pinnedPublicKey: "v1:abcdefghijklmnopqrstuvwxyz",
      signingPkcs8: "nope",
    }),
  );
  assert.equal(secretLeak.ok, false);

  const validJson = JSON.stringify({
    machine: "desktop-01",
    label: "Desktop",
    baseUrl: "https://peer-a.example.test:48215",
    pinnedPublicKey: "v1:abcdefghijklmnopqrstuvwxyz0123456789",
  });
  await pairRemotePeer(api, validJson, { scope: "readOnlyTelemetry", label: "Main Desktop" });
  assert.equal(calls.length, 1);
  assert.equal(calls[0].url, "/api/fleet/peers");
  assert.equal(calls[0].method, "POST");
  assert.equal(calls[0].body.scope, "readOnlyTelemetry");
  assert.equal(calls[0].body.label, "Main Desktop");
  assert.equal(calls[0].body.machine, "desktop-01");
});

test("ledger-grid renders machine-qualified holder pills, peer-pull badge, and respects showRemoteHolders", async () => {
  await withFakeDom(async () => {
    const { renderLedgerGrid } = await loadMod("ledger-grid.js");
    const alpha = makeAccount("alpha@example.com", {
      isLive: true,
      holders: [
        {
          machineId: "laptop-01",
          machineLabel: "Laptop",
          side: "windows",
          isLocal: true,
          online: true,
        },
        {
          machineId: "desktop-01",
          machineLabel: "Desktop",
          side: "windows",
          isLocal: false,
          online: true,
        },
      ],
    });
    const beta = makeAccount("beta@example.com", {
      hasCredentials: false,
      canSwitchHere: false,
      offeredTo: [],
      peerPullAvailableFrom: "Desktop",
    });
    const dashboard = makeDashboard([alpha, beta]);
    const api = { isBusy: () => false };

    const gridState = {
      page: 1,
      pageSize: "all",
      sort: "burn",
      group: false,
      showHolder: true,
      showRemoteHolders: true,
      showRoles: false,
      showPaceTick: false,
    };

    const gridAll = renderLedgerGrid({
      items: dashboard.accounts.map((account) => ({ account, hidden: false })),
      dashboard,
      sides: [{ side: "wsl", online: true, liveAccount: null }],
      state: gridState,
      api,
      onStateChange: () => {},
      onInspect: () => {},
    });
    const alphaRow = gridAll.findAll((n) => n.className.includes("ledger-row"))[0];
    const localPill = alphaRow.findAll((n) => n.className.includes("badge live"))[0];
    const remotePill = alphaRow.findAll((n) => n.className.includes("holder-remote"))[0];
    assert.equal(localPill.textContent, "L:Win");
    assert.equal(remotePill.textContent, "D:Win");
    assert.match(localPill.title, /Shared quota burn across Laptop · Win and Desktop · Win/);

    const betaRow = gridAll.findAll((n) => n.className.includes("ledger-row"))[1];
    const pullPill = betaRow.findAll((n) => n.className.includes("peer-pull"))[0];
    assert.equal(pullPill.textContent, "Available via Desktop");
    assert.match(pullPill.title, /pulls a parked token family from Desktop/);

    const gridLocalOnly = renderLedgerGrid({
      items: [{ account: alpha, hidden: false }],
      dashboard,
      sides: [],
      state: { ...gridState, showRemoteHolders: false },
      api,
      onStateChange: () => {},
      onInspect: () => {},
    });
    assert.equal(gridLocalOnly.findAll((n) => n.className.includes("holder-remote")).length, 0);
    assert.equal(gridLocalOnly.findAll((n) => n.className.includes("badge live")).length, 1);

    let resetPatch = null;
    const gridEmpty = renderLedgerGrid({
      items: [],
      dashboard,
      sides: [],
      state: { page: 1, pageSize: 8, sort: "burn", group: false, machineFilter: "desktop-01" },
      api,
      onStateChange: (patch) => {
        resetPatch = patch;
      },
      onInspect: () => {},
    });
    const resetBtn = gridEmpty.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Reset filters",
    )[0];
    resetBtn.click();
    assert.equal(resetPatch.machineFilter, "all");
  });
});

test("fleet-strip renders remote peer chips with one-click remote switch and respects showRemotePeersInRail", async () => {
  await withFakeDom(async () => {
    const { renderFleetStrip } = await loadMod("fleet-strip.js");
    const alpha = makeAccount("alpha@example.com", { isLive: true });
    const beta = makeAccount("beta@example.com", { peerLoggedInMachines: ["Desktop"] });
    const dashboard = makeDashboard([alpha, beta]);
    const calls = [];
    const api = {
      isBusy: () => false,
      mutate: (url, method, body, onDone) => {
        calls.push({ url, method, body });
        onDone?.({ ok: true, body: { now: body.email } });
        return Promise.resolve();
      },
      showToast: () => {},
    };

    const strip = renderFleetStrip({
      dashboard,
      sides: [],
      state: { showPaceTick: false, showRemotePeersInRail: true },
      api,
      onInspect: () => {},
    });
    const remoteChips = strip.findAll((n) => n.className.includes("side-chip remote"));
    assert.equal(remoteChips.length, 2);
    assert.match(remoteChips[0].collectText(), /Desktop · Win/);
    assert.match(remoteChips[1].collectText(), /Desktop · WSL/);
    assert.match(remoteChips[1].collectText(), /Synced 12s ago/);

    const swBtn = remoteChips[1].findAll(
      (n) => n.tagName === "BUTTON" && n.textContent.startsWith("Switch to "),
    )[0];
    assert.ok(swBtn);
    swBtn.click();
    assert.equal(calls.length, 1);
    assert.equal(calls[0].url, "/api/machines/desktop-01/sides/wsl/switch");
    assert.equal(calls[0].body.email, "beta@example.com");

    const hiddenStrip = renderFleetStrip({
      dashboard,
      sides: [],
      state: { showPaceTick: false, showRemotePeersInRail: false },
      api,
      onInspect: () => {},
    });
    assert.equal(hiddenStrip.findAll((n) => n.className.includes("side-chip remote")).length, 0);
  });
});

test("fleet-view and fleet-peers manage This machine, Paired machines, and Pair dialog", async () => {
  await withFakeDom(async (doc) => {
    supportModalDialogs(doc);
    const { createFleetView } = await loadMod("views/fleet-view.js");
    const calls = [];
    const fleetConfig = {
      machineId: "laptop-01",
      machineLabel: "Laptop",
      role: "peer",
      meshListenAddress: "peer-b.example.test:48215",
      syncPaused: false,
      apiKeyAutoRotationEnabled: false,
      pairingBundle: {
        machine: "laptop-01",
        label: "Laptop",
        baseUrl: "https://peer-b.example.test:48215",
        pinnedPublicKey: "v1:abcdefghijklmnopqrstuvwxyz0123456789",
      },
      remotePeers: [
        {
          machine: "desktop-01",
          label: "Desktop",
          baseUrl: "https://peer-a.example.test:48215",
          pinnedPublicKey: "v1:zyxwvutsrqponmlkjihgfedcba0123456789",
          scope: "fullOperator",
          sides: ["windows", "wsl"],
          paused: false,
          online: true,
          lastSeenAt: new Date(NOW - 10000).toISOString(),
          lastSyncedAt: new Date(NOW - 10000).toISOString(),
          lastSyncError: null,
          appVersion: "3.9.0+1234567890abcdef",
          versionDrift: false,
          liveSides: [
            { side: "windows", online: true, liveAccount: "alpha@example.com", detail: null },
          ],
        },
      ],
    };

    const api = {
      isBusy: () => false,
      showToast: () => {},
      confirm: async () => true,
      send: async (url, method) => {
        calls.push({ kind: "send", url, method });
        if (url === "/api/fleet/config") {
          return { ok: true, status: 200, body: fleetConfig };
        }
        if (url === "/api/fleet/peers/desktop-01/test") {
          return {
            ok: true,
            status: 200,
            body: { reachable: true, latencyMs: 14, appVersion: "3.9.0+1234567" },
          };
        }
        return { ok: true, status: 200, body: {} };
      },
      mutate: async (url, method, body, onDone) => {
        calls.push({ kind: "mutate", url, method, body });
        const res = {
          ok: true,
          status: 200,
          body: {
            peer: { label: body?.label || "Peer" },
            initialSync: { synced: true, durationMs: 22 },
            peers: [{ synced: true }],
          },
        };
        onDone?.(res);
        return res;
      },
    };

    const view = createFleetView();
    const dashboard = makeDashboard([
      makeAccount("alpha@example.com"),
      makeAccount("beta@example.com"),
    ]);
    const render = () => view.render(fleetViewCtx(dashboard, api, () => {}));

    render();
    await flush();
    const dom = render();
    const text = dom.collectText();
    assert.match(text, /This machine/);
    assert.match(text, /Work isolated/);
    assert.match(text, /Paired machines/);
    assert.match(text, /peer-b\.example\.test:48215/);

    const isoBox = dom.findAll((n) => n.tagName === "INPUT" && n.type === "checkbox")[0];
    isoBox.checked = true;
    isoBox.dispatch("change");
    assert.ok(
      calls.some(
        (c) => c.url === "/api/fleet/machine" && c.method === "PATCH" && Boolean(c.body.syncPaused),
      ),
    );

    const scopeSelect = dom.findAll((n) => n.className.includes("remote-peer-scope"))[0];
    scopeSelect.value = "readOnlyTelemetry";
    scopeSelect.dispatch("change");
    assert.ok(
      calls.some(
        (c) =>
          c.url === "/api/fleet/peers/desktop-01" &&
          c.method === "PATCH" &&
          c.body.scope === "readOnlyTelemetry",
      ),
    );

    const removeBtn = dom.findAll((n) => n.tagName === "BUTTON" && n.textContent === "Unpair")[0];
    removeBtn.click();
    await flush();
    assert.ok(calls.some((c) => c.url === "/api/fleet/peers/desktop-01" && c.method === "DELETE"));

    const pairBtn = dom.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Pair a machine"),
    )[0];
    pairBtn.click();
    const dialog = doc.body.findAll((n) => n.className.includes("pair-dialog"))[0];
    assert.ok(dialog?.open);
    const area = dialog.findAll((n) => n.tagName === "TEXTAREA")[0];
    const submitBtn = dialog.findAll((n) => n.tagName === "BUTTON" && n.type === "submit")[0];
    assert.equal(submitBtn.disabled, true);

    area.value = "{bad";
    area.dispatch("input");
    assert.equal(submitBtn.disabled, true);

    area.value = JSON.stringify({
      machine: "studio-02",
      label: "Studio",
      baseUrl: "https://peer-c.example.test:48215",
      pinnedPublicKey: "v1:1234567890abcdefghijklmnopqrstuvwxyz",
    });
    area.dispatch("input");
    assert.equal(submitBtn.disabled, false);

    const form = dialog.findAll((n) => n.tagName === "FORM")[0];
    form.dispatch("submit");
    await flush();
    assert.ok(
      calls.some(
        (c) =>
          c.url === "/api/fleet/peers" &&
          c.method === "POST" &&
          c.body.machine === "studio-02" &&
          c.body.scope === "fullOperator",
      ),
    );
  });
});

test("inspector-drawer renders Across fleet section and off-roster cleanup actions", async () => {
  await withFakeDom(async (doc) => {
    const { createInspectorDrawer } = await loadMod("inspector-drawer.js");
    const host = doc.createElement("div");
    doc.body.appendChild(host);
    const drawer = createInspectorDrawer(host);

    const offRosterAcct = makeAccount("leftover@example.com", {
      roster: null,
      isLive: false,
      hasCredentials: true,
      holders: [
        {
          machineId: "desktop-01",
          machineLabel: "Desktop",
          side: "windows",
          isLocal: false,
          online: true,
        },
      ],
      peerLoggedInMachines: ["Desktop"],
      peerStoredSecrets: ["Desktop"],
    });
    const dashboard = makeDashboard([offRosterAcct]);
    const calls = [];
    const api = {
      isBusy: () => false,
      getProfiles: () => [],
      adopt: (email) => calls.push(["adopt", email]),
      removeAccount: (email) => calls.push(["removeAccount", email]),
    };

    drawer.render({
      mode: "account",
      email: "leftover@example.com",
      dashboard,
      sides: [],
      api,
      onClose: () => {},
    });

    const text = host.collectText();
    assert.match(text, /Across fleet/);
    assert.match(text, /Desktop · Win/);
    assert.match(text, /Stored on Desktop/);
    assert.match(text, /Add back to roster/);
    assert.match(text, /Remove local credentials/);

    const addBack = host.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Add back to roster",
    )[0];
    const removeLocal = host.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Remove local credentials",
    )[0];
    addBack.click();
    removeLocal.click();
    assert.deepEqual(calls, [
      ["adopt", "leftover@example.com"],
      ["removeAccount", "leftover@example.com"],
    ]);
  });
});

test("boot.js renders nav sync status pill, loads fleet-peers.css, and tracks peer attention cleanly", async () => {
  const shellDomOptions = {
    window: {
      localStorage: null,
      location: { hash: "", pathname: "/", search: "" },
      history: { replaceState() {} },
      addEventListener() {},
    },
    matches: (node, selector) =>
      node.tagName === "LINK" && selector === `link[href="${node.href}"]`,
  };
  await withShellDom(shellDomOptions, async (doc) => {
    const dashboard = makeDashboard([makeAccount("alpha@example.com")], {
      remotePeers: [
        {
          machineId: "desktop-01",
          label: "Desktop",
          online: false,
          paused: false,
          lastSeenAt: new Date(NOW - 60000).toISOString(),
          versionDrift: false,
          sides: [],
        },
      ],
    });
    const api = {
      isBusy: () => false,
      setHooks: () => {},
      send: async () => ({
        ok: true,
        status: 200,
        body: { machineId: "laptop-01", remotePeers: [] },
      }),
    };

    const startShell = await loadStartShell();
    const { primaryNav: nav, viewRoot } = startShell(doc, { api, dashboard });

    assert.equal(doc.head.querySelector('link[href="/modules/fleet-peers.css"]'), null);
    const syncPill = nav.findAll((n) => n.className.includes("nav-sync-pill"))[0];
    assert.ok(syncPill);
    assert.match(syncPill.collectText(), /Desktop offline · local mode/);

    const fleetNav = nav.findAll((n) => n.dataset.tab === "fleet")[0];
    const fleetBadge = fleetNav.findAll((n) => n.className === "nav-badge")[0];
    assert.equal(fleetBadge.textContent, "1");

    syncPill.dispatch("click");
    await flush();
    assert.match(viewRoot.collectText(), /This machine/);
  });
});

test("index.html statically links fleet-peers.css and CHANGELOG.md keeps the 3.9.0 entry and starts without em dashes", () => {
  const html = fs.readFileSync(path.join(WWWROOT, "index.html"), "utf8");
  assert.ok(html.includes('href="/modules/fleet-peers.css"'));
  const changelog = fs.readFileSync(path.resolve(__dirname, "../../CHANGELOG.md"), "utf8");
  assert.ok(changelog.includes("## [3.9.0] - 2026-12-21"));
  assert.equal(changelog.slice(0, 4000).includes("\u2014"), false);
});

test("fleet-view avoids retry loop on failed config fetch and merges live dashboard telemetry", async () => {
  await withFakeDom(async () => {
    const { createFleetView } = await loadMod("views/fleet-view.js");
    let fetchCount = 0;
    const failApi = {
      isBusy: () => false,
      send: async () => {
        fetchCount += 1;
        return { ok: false, status: 500, body: { error: "offline" } };
      },
    };
    const failView = createFleetView();
    const failDash = makeDashboard([makeAccount("alpha@example.com")]);
    const renderFail = () => failView.render(fleetViewCtx(failDash, failApi, renderFail));
    renderFail();
    await flush();
    await flush();
    assert.equal(fetchCount, 1);

    const cachedConfig = {
      machineId: "laptop-01",
      machineLabel: "Laptop",
      role: "peer",
      syncPaused: false,
      apiKeyAutoRotationEnabled: false,
      remotePeers: [
        {
          machine: "desktop-01",
          label: "Desktop",
          scope: "fullOperator",
          paused: false,
          online: true,
          lastSeenAt: new Date(NOW - 60000).toISOString(),
          lastSyncedAt: new Date(NOW - 60000).toISOString(),
          lastSyncError: "old error",
          appVersion: "3.9.0+1111111",
          versionDrift: false,
          liveSides: [{ side: "windows", online: true, liveAccount: "alpha@example.com" }],
        },
      ],
    };
    const mergeView = createFleetView();
    const mergeApi = {
      isBusy: () => false,
      send: async () => ({ ok: true, status: 200, body: cachedConfig }),
    };
    const acct = makeAccount("alpha@example.com");
    mergeView.render(fleetViewCtx(makeDashboard([acct]), mergeApi, () => {}));
    await flush();

    const updatedDash = makeDashboard([acct], {
      remotePeers: [
        {
          machineId: "desktop-01",
          label: "Desktop",
          online: false,
          paused: false,
          lastSeenAt: new Date(NOW - 300000).toISOString(),
          lastSyncedAt: new Date(NOW - 300000).toISOString(),
          lastSyncError: "connection timed out",
          version: "3.9.1+2222222",
          versionDrift: true,
          canRemoteSwitch: true,
          sides: [{ side: "windows", online: false, liveAccount: "beta@example.com" }],
        },
      ],
    });
    const text = mergeView.render(fleetViewCtx(updatedDash, mergeApi, () => {})).collectText();
    assert.match(text, /Offline · last seen 5m ago/);
    assert.match(text, /connection timed out/);
    assert.match(text, /Version drift/);
    assert.match(text, /beta@example\.com/);
  });
});

test("fleet-strip hides remote switch when canRemoteSwitch is false or syncPaused is true", async () => {
  await withFakeDom(async () => {
    const { renderFleetStrip } = await loadMod("fleet-strip.js");
    const accounts = [
      makeAccount("alpha@example.com", { isLive: true }),
      makeAccount("beta@example.com", { peerLoggedInMachines: ["Desktop"] }),
    ];
    const basePeer = makeDashboard([]).remotePeers[0];
    const switchCount = (overrides) =>
      renderFleetStrip({
        dashboard: makeDashboard(accounts, overrides),
        sides: [],
        state: { showPaceTick: false, showRemotePeersInRail: true },
        api: { isBusy: () => false },
        onInspect: () => {},
      }).findAll((n) => n.tagName === "BUTTON" && n.textContent.startsWith("Switch to ")).length;

    assert.equal(switchCount({ remotePeers: [{ ...basePeer, canRemoteSwitch: false }] }), 0);
    assert.equal(
      switchCount({ syncPaused: true, remotePeers: [{ ...basePeer, canRemoteSwitch: true }] }),
      0,
    );
  });
});
