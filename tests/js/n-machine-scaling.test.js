import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const REPO = path.resolve(HERE, "../..");
const WWWROOT = path.join(REPO, "src/ClaudeCodeAccountRotation.App/wwwroot");
const NOW = Date.parse("2026-12-21T16:00:00Z");

class FakeNode {
  constructor(tag, text = "") {
    this.tagName = tag.toUpperCase();
    this.className = "";
    this.textContent = text;
    this.children = [];
    this.attributes = new Map();
    this.dataset = {};
    this.style = {
      setProperty(k, v) {
        this[k] = v;
      },
    };
    this.disabled = false;
    this.hidden = false;
    this.title = "";
    this.value = "";
    this.label = "";
    this.checked = false;
    this.type = "";
    this.scrollLeft = 0;
    this.scrollTop = 0;
    this.clientWidth = 0;
    this.scrollWidth = 0;
    this.scrolledBy = [];
    this.listeners = new Map();
  }
  appendChild(child) {
    if (child && typeof child === "object") {
      this.children.push(child);
    }
    return child;
  }
  replaceChildren(...nodes) {
    this.children = [];
    for (const node of nodes) {
      this.appendChild(node);
    }
  }
  setAttribute(name, value) {
    this.attributes.set(name, String(value));
    if (name === "id") {
      this.id = String(value);
    }
  }
  getAttribute(name) {
    return this.attributes.has(name) ? this.attributes.get(name) : null;
  }
  removeAttribute(name) {
    this.attributes.delete(name);
  }
  addEventListener(name, fn) {
    if (!this.listeners.has(name)) {
      this.listeners.set(name, []);
    }
    this.listeners.get(name).push(fn);
  }
  dispatch(name, event = {}) {
    for (const fn of this.listeners.get(name) || []) {
      fn({ target: this, stopPropagation() {}, preventDefault() {}, ...event });
    }
  }
  click() {
    if (!this.disabled) {
      this.dispatch("click");
    }
  }
  scrollBy(opts) {
    this.scrolledBy.push(opts);
    this.scrollLeft = Math.max(0, this.scrollLeft + Number(opts?.left || 0));
  }
  contains(node) {
    return (
      node === this ||
      this.children.some((child) => child instanceof FakeNode && child.contains(node))
    );
  }
  querySelector(selector) {
    if (typeof selector === "string" && selector.startsWith(".")) {
      const cls = selector.slice(1);
      return this.findAll((node) => node.className.split(/\s+/).includes(cls))[0] || null;
    }
    return null;
  }
  findAll(predicate, out = []) {
    if (predicate(this)) {
      out.push(this);
    }
    for (const child of this.children) {
      if (child instanceof FakeNode) {
        child.findAll(predicate, out);
      }
    }
    return out;
  }
  collectText() {
    if (this.tagName === "#TEXT") {
      return this.textContent;
    }
    const parts = this.textContent ? [this.textContent] : [];
    for (const child of this.children) {
      if (child instanceof FakeNode) {
        const text = child.collectText();
        if (text) {
          parts.push(text);
        }
      }
    }
    return parts.join(" ");
  }
}

async function withFakeDom(fn) {
  const prevDoc = globalThis.document;
  const doc = {
    activeElement: null,
    head: new FakeNode("head"),
    body: new FakeNode("body"),
    documentElement: new FakeNode("html"),
    createElement: (tag) => new FakeNode(tag),
    createElementNS: (_ns, tag) => new FakeNode(tag),
    createTextNode: (text) => new FakeNode("#text", text),
    addEventListener: () => {},
    querySelector: () => null,
    querySelectorAll: () => [],
    getElementById(id) {
      return doc.body.findAll((n) => n.id === id)[0] || null;
    },
  };
  globalThis.document = doc;
  try {
    return await fn(doc);
  } finally {
    globalThis.document = prevDoc;
  }
}

function loadMod(rel) {
  return import(pathToFileURL(path.join(WWWROOT, "modules", rel)).href);
}

function makeAccount(email, overrides = {}) {
  return {
    email,
    isLive: false,
    hasCredentials: true,
    standing: "usable",
    canSwitchHere: true,
    offeredTo: [],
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
    refresh: { state: "idle", message: null, retryAt: null },
    usage: {
      source: "refresh",
      capturedAt: new Date(NOW - 60000).toISOString(),
      limits: [
        {
          kind: "weekly_all",
          label: "7-day",
          percent: 20,
          resetsAt: new Date(NOW + 24 * 3600000).toISOString(),
          known: true,
          windowReset: false,
          capturedAt: new Date(NOW - 60000).toISOString(),
        },
        {
          kind: "session",
          label: "5-hour",
          percent: 10,
          resetsAt: new Date(NOW + 2 * 3600000).toISOString(),
          known: true,
          windowReset: false,
          capturedAt: new Date(NOW - 60000).toISOString(),
        },
      ],
    },
    ...overrides,
  };
}

function makePeer(index, sideNames = ["windows", "wsl"], overrides = {}) {
  return {
    machineId: `peer-${index}`,
    label: `Peer ${index}`,
    online: true,
    paused: false,
    canRemoteSwitch: true,
    lastSeenAt: new Date(NOW - 10000).toISOString(),
    lastSyncedAt: new Date(NOW - 10000).toISOString(),
    sides: sideNames.map((side) => ({ side, online: true, liveAccount: null, canRelease: false })),
    ...overrides,
  };
}

function makeDash(accounts, peers = [], overrides = {}) {
  return {
    capturedAt: new Date(NOW).toISOString(),
    machineId: "studio-01",
    machineLabel: "Mac Studio",
    localSide: "macos",
    syncPaused: false,
    accounts,
    alerts: [],
    alertThresholds: [],
    warnings: [],
    remotePeers: peers,
    refresh: { inProgress: false, lockedUntil: null, summary: null },
    ...overrides,
  };
}

test("fleet-strip scales cleanly across 1M/1L, 2M/4L, 3M/6L, and 5M/10L without fabricating sides", async () => {
  await withFakeDom(async () => {
    const { renderFleetStrip } = await loadMod("fleet-strip.js");
    const acct = makeAccount("alpha@example.com", { isLive: true });
    const api = { isBusy: () => false };

    const single = renderFleetStrip({
      dashboard: makeDash([acct], []),
      sides: [],
      state: { showRemotePeersInRail: true, showPaceTick: false },
      api,
      onInspect: () => {},
    });
    assert.equal(single.dataset.layout, "grid");
    assert.equal(single.dataset.laneCount, "1");
    assert.equal(single.findAll((n) => n.className.includes("lane-machine-group")).length, 0);

    const grouped = renderFleetStrip({
      dashboard: makeDash([acct], [makePeer(1), makePeer(2), makePeer(3), makePeer(4)]),
      sides: [{ side: "wsl-ubuntu", online: true, liveAccount: null }],
      state: { showRemotePeersInRail: true, showPaceTick: false },
      api,
      onInspect: () => {},
    });
    assert.equal(grouped.dataset.layout, "carousel");
    assert.equal(grouped.dataset.laneCount, "10");
    assert.equal(grouped.dataset.machineCount, "5");
    assert.match(grouped.collectText(), /5 machines · 10 lanes/);

    const groups = grouped.findAll((n) => n.className === "lane-machine-group");
    assert.equal(groups.length, 5);
    assert.equal(groups[0].getAttribute("role"), "group");
    assert.equal(groups[0].getAttribute("aria-label"), "Mac Studio lanes");
    assert.match(groups[0].collectText(), /Mac Studio · Ubu/);

    const track = grouped.findAll((n) => n.className === "fleet-strip-track")[0];
    const nextBtn = grouped.findAll((n) => n.dataset.dir === "next")[0];
    const prevBtn = grouped.findAll((n) => n.dataset.dir === "prev")[0];
    nextBtn.click();
    assert.equal(track.scrolledBy.length, 1);
    assert.equal(track.scrolledBy[0].left, 280);
    prevBtn.click();
    assert.equal(track.scrolledBy[1].left, -280);

    const unsynced = renderFleetStrip({
      dashboard: makeDash([acct], [makePeer(9, [], { online: false })]),
      sides: [],
      state: { showRemotePeersInRail: true, showPaceTick: false },
      api,
      onInspect: () => {},
    });
    assert.equal(unsynced.dataset.laneCount, "1");
    assert.equal(unsynced.dataset.chipCount, "2");
    const emptyChip = unsynced.findAll((n) => n.dataset.emptyPeer === "true")[0];
    assert.ok(emptyChip, "peer with empty sides renders empty-peer status chip");
    assert.match(emptyChip.collectText(), /No lanes reported yet/);
    assert.equal(emptyChip.collectText().includes("Win"), false);
  });
});

test("ledger-grid places fix pills in account-badges, sets data-lanes=1, and enables sticky-account scroll at 5+ lanes", async () => {
  await withFakeDom(async () => {
    const { renderLedgerGrid } = await loadMod("ledger-grid.js");
    const { buildDrawerFleetLanes } = await loadMod("matrix-cells.js");
    const needsSignIn = makeAccount("signin@example.com", {
      hasCredentials: false,
      canSwitchHere: false,
    });
    const offRosterLive = makeAccount("adopt@example.com", {
      isLive: true,
      roster: null,
    });
    const calls = [];
    const api = {
      isBusy: () => false,
      startLogin: (email) => calls.push(["startLogin", email]),
      adopt: (email) => calls.push(["adopt", email]),
    };

    const singleDash = makeDash([needsSignIn, offRosterLive], []);
    const grid1 = renderLedgerGrid({
      items: singleDash.accounts.map((account) => ({ account, hidden: false })),
      dashboard: singleDash,
      sides: [],
      state: { page: 1, pageSize: "all", sort: "burn", group: false, showRoles: false },
      api,
      onStateChange: () => {},
      onInspect: () => {},
    });
    assert.equal(grid1.dataset.matrixScroll, undefined);
    assert.equal(grid1.findAll((n) => n.className === "ledger-scroll-hint").length, 0);
    assert.equal(grid1.findAll((n) => n.getAttribute("data-lanes") === "1").length, 3);

    const rows = grid1.findAll((n) => n.className.includes("ledger-row"));
    const badges0 = rows[0].findAll((n) => n.className === "account-badges")[0];
    const actions0 = rows[0].findAll((n) => n.className.includes("cell-actions"))[0];
    const signInBtn = badges0.findAll((n) => n.className.includes("row-inline-fix"))[0];
    assert.equal(signInBtn.textContent, "Sign in");
    assert.equal(actions0.findAll((n) => n.className.includes("fix")).length, 0);
    signInBtn.click();

    const badges1 = rows[1].findAll((n) => n.className === "account-badges")[0];
    const adoptBtn = badges1.findAll((n) => n.className.includes("row-inline-fix"))[0];
    assert.equal(adoptBtn.textContent, "Adopt");
    adoptBtn.click();
    assert.deepEqual(calls, [
      ["startLogin", "signin@example.com"],
      ["adopt", "adopt@example.com"],
    ]);

    const wideDash = makeDash([needsSignIn], [makePeer(1), makePeer(2), makePeer(3)]);
    const gridWide = renderLedgerGrid({
      items: [{ account: needsSignIn, hidden: false }],
      dashboard: wideDash,
      sides: [],
      state: { page: 1, pageSize: "all", sort: "burn", group: false, showRoles: false },
      api,
      onStateChange: () => {},
      onInspect: () => {},
    });
    assert.equal(gridWide.dataset.matrixScroll, "true");
    assert.equal(gridWide.findAll((n) => n.className === "ledger-scroll-hint").length, 1);
    assert.equal(gridWide.findAll((n) => n.className === "ledger-scroll-wrap").length, 1);

    const twoMachineFourLane = renderLedgerGrid({
      items: [{ account: needsSignIn, hidden: false }],
      dashboard: makeDash([needsSignIn], [makePeer(1, ["windows", "wsl"])]),
      sides: [{ side: "wsl", online: true, liveAccount: null }],
      state: { page: 1, pageSize: "all", sort: "burn", group: false, showRoles: false },
      api,
      onStateChange: () => {},
      onInspect: () => {},
    });
    assert.equal(twoMachineFourLane.dataset.matrixScroll, undefined);
    assert.equal(twoMachineFourLane.getAttribute("data-seg-cols"), "4");

    const fourSingleLaneMachines = renderLedgerGrid({
      items: [{ account: needsSignIn, hidden: false }],
      dashboard: makeDash(
        [needsSignIn],
        [makePeer(1, ["linux"]), makePeer(2, ["macos"]), makePeer(3, ["windows"])],
      ),
      sides: [],
      state: { page: 1, pageSize: "all", sort: "burn", group: false, showRoles: false },
      api,
      onStateChange: () => {},
      onInspect: () => {},
    });
    assert.equal(fourSingleLaneMachines.dataset.matrixScroll, "true");

    const manySidesDash = makeDash([needsSignIn], [makePeer(1, [], { online: false })]);
    const drawerLanes = buildDrawerFleetLanes({
      account: needsSignIn,
      dashboard: manySidesDash,
      sides: [
        { side: "wsl-ubuntu", online: true, liveAccount: null },
        { side: "wsl-debian", online: true, liveAccount: null },
        { side: "linux-arch", online: true, liveAccount: null },
        { side: "wsl-fedora", online: true, liveAccount: null },
      ],
      api,
    });
    assert.equal(drawerLanes.findAll((n) => n.className === "drawer-lane-seg-wrap").length, 1);
    assert.match(drawerLanes.collectText(), /No lanes synced yet/);
  });
});

test("filters hide redundant This machine chip, upgrade to select at 4+ peers, prune stale peer filters, and hide desktop zombie checkboxes", async () => {
  await withFakeDom(async (doc) => {
    const {
      buildActiveFilterPills,
      buildArrangedItems,
      buildFiltersFlyout,
      buildMachineFilterControl,
      resolveEffectiveMachineFilter,
    } = await loadMod("ledger-filters.js");
    const { startApp } = await loadMod("boot.js");
    const acct = makeAccount("a@example.com");

    const standaloneCtrl = buildMachineFilterControl(
      makeDash([acct], []),
      { machineFilter: "all" },
      () => {},
    );
    const standaloneLabels = standaloneCtrl
      .findAll((n) => n.tagName === "BUTTON")
      .map((n) => n.textContent);
    assert.equal(standaloneLabels.includes("This machine"), false);
    assert.deepEqual(standaloneLabels, ["All", "Ready here", "Needs login here"]);

    let changed = null;
    const fiveMachineDash = makeDash([acct], [makePeer(1), makePeer(2), makePeer(3), makePeer(4)]);
    const selectCtrl = buildMachineFilterControl(
      fiveMachineDash,
      { machineFilter: "peer-3" },
      (patch) => {
        changed = patch;
      },
    );
    const select = selectCtrl.findAll((n) => n.tagName === "SELECT")[0];
    assert.ok(select);
    assert.equal(select.value, "peer-3");
    select.value = "peer-4";
    select.dispatch("change");
    assert.deepEqual(changed, { machineFilter: "peer-4", page: 1 });

    assert.equal(resolveEffectiveMachineFilter("removed-peer", fiveMachineDash), "all");
    const arranged = buildArrangedItems(
      [acct],
      {
        sort: "burn",
        group: false,
        statusFilter: "all",
        locationFilter: "all",
        machineFilter: "removed-peer",
        search: "",
      },
      NOW,
      fiveMachineDash,
    );
    assert.equal(arranged.filter((i) => !i.hidden).length, 1);
    assert.equal(
      buildActiveFilterPills(
        {
          statusFilter: "all",
          locationFilter: "all",
          machineFilter: "removed-peer",
          search: "",
          group: true,
        },
        () => {},
        fiveMachineDash,
      ),
      null,
    );

    const flyout = buildFiltersFlyout({
      dashboard: fiveMachineDash,
      state: {
        statusFilter: "all",
        locationFilter: "all",
        machineFilter: "all",
        group: true,
        showHolder: true,
        showRemoteHolders: true,
        showRoles: true,
        showPaceTick: true,
        showRemotePeersInRail: true,
      },
      onStateChange: () => {},
      filterFlyoutOpen: true,
      counts: { all: 1, usable: 1, attention: 0, spent: 0, paused: 0 },
      includeRailToggle: true,
    });
    const flyoutText = flyout.collectText();
    assert.match(flyoutText, /Show remote peers in strip/);
    assert.equal(flyoutText.includes("in rail"), false);
    assert.equal(flyout.findAll((n) => n.className.includes("mobile-only-toggle")).length, 2);

    const prevWin = globalThis.window;
    const saved = new Map([["ccar.view.v2", JSON.stringify({ machineFilter: "unpaired-peer" })]]);
    globalThis.window = {
      localStorage: {
        getItem: (k) => (saved.has(k) ? saved.get(k) : null),
        setItem: (k, v) => saved.set(k, v),
      },
      location: { hash: "", pathname: "/", search: "" },
      history: { replaceState: () => {} },
      addEventListener: () => {},
    };
    try {
      const shell = doc.createElement("div");
      shell.setAttribute("id", "app-shell");
      for (const id of ["primary-nav", "view-root", "banner", "view-status", "bottom-tabs"]) {
        const child = doc.createElement("div");
        child.setAttribute("id", id);
        shell.appendChild(child);
      }
      const insp = doc.createElement("div");
      insp.setAttribute("id", "inspector-host");
      insp.hidden = true;
      doc.body.appendChild(shell);
      doc.body.appendChild(insp);

      startApp({
        api: { isBusy: () => false, setHooks: () => {} },
        initialDashboard: makeDash([acct], []),
        initialSides: [],
        initialRemoteControl: null,
      });
      const persisted = JSON.parse(saved.get("ccar.view.v2"));
      assert.equal(persisted.machineFilter, "all");
    } finally {
      globalThis.window = prevWin;
    }
  });
});

test("dynamic labels, unique compact prefixes, pluralization, and offline/paused holder truthfulness hold across domain and UI", async () => {
  const {
    accountHolders,
    bestRemoteCandidate,
    compactHolderLabel,
    fleetSyncSummary,
    formatHolderLabel,
    isActiveOnAnyLane,
    isOnlineHolder,
    localMachineLabel,
    localNativeSideName,
    shortSideLabel,
  } = await loadMod("fleet-domain.js");
  const { fleetSummary, isBurnNow, loginOffered, matchesLocation, sentence } =
    await loadMod("domain.js");
  const { arrange, filterCounts, needsAttention } = await loadMod("roles.js");
  const { liveHoldersMap, refused, smartFillAssignments } = await loadMod("assign-logic.js");
  const { buildQuickActionsSection } = await loadMod("drawer-forms.js");

  assert.equal(refused(null), "Refused: unknown reason");
  assert.equal(localMachineLabel({}), "This machine");
  assert.equal(localNativeSideName({}), "local");
  assert.equal(shortSideLabel(""), "Local");
  assert.equal(shortSideLabel("wsl-   "), "WSL-");
  assert.equal(shortSideLabel("wsl-ubuntu"), "Ubu");
  assert.equal(shortSideLabel("wsl-debian"), "Deb");
  assert.equal(shortSideLabel("linux-arch"), "Arc");

  const d1 = compactHolderLabel({ machineLabel: "Desktop", side: "windows" }, [
    "Desktop",
    "DevBox",
  ]);
  const d2 = compactHolderLabel({ machineLabel: "DevBox", side: "windows" }, ["Desktop", "DevBox"]);
  assert.equal(d1, "De:Win");
  assert.equal(d2, "Dv:Win");

  const threeWay = ["Desktop", "Destro", "DsBox"];
  const threeCodes = threeWay.map((machineLabel) =>
    compactHolderLabel({ machineLabel, side: "windows" }, threeWay),
  );
  assert.equal(
    new Set(threeCodes).size,
    3,
    `expected unique prefixes, got ${threeCodes.join(",")}`,
  );

  const s1 = compactHolderLabel({ machineLabel: "Studio", side: "macos" }, ["Studio", "Server"]);
  const s2 = compactHolderLabel({ machineLabel: "Server", side: "linux" }, ["Studio", "Server"]);
  assert.equal(s1, "St:Mac");
  assert.equal(s2, "Se:Linux");

  const summary = fleetSyncSummary(
    makeDash(
      [],
      [
        makePeer(1, ["linux"], { online: true }),
        makePeer(2, ["linux"], { online: true }),
        makePeer(3, ["linux"], { online: true }),
        makePeer(4, ["linux"], { online: false }),
        makePeer(5, ["linux"], { online: false }),
      ],
    ),
    NOW,
  );
  assert.equal(summary.title, "3 peers online, 2 offline");

  const onlinePeer = makePeer(1, ["macos"], {
    online: true,
    paused: false,
    sides: [{ side: "macos", online: true, liveAccount: "online-held@example.com" }],
  });
  const offlinePeer = makePeer(2, ["linux"], {
    online: false,
    paused: false,
    sides: [{ side: "linux", online: false, liveAccount: "offline-held@example.com" }],
  });
  const pausedPeer = makePeer(3, ["linux"], {
    online: true,
    paused: true,
    sides: [{ side: "linux", online: true, liveAccount: "paused-held@example.com" }],
  });

  const onlineHeld = makeAccount("online-held@example.com", {
    hasCredentials: false,
    holders: [
      { machineId: "peer-1", machineLabel: "Peer 1", side: "macos", isLocal: false, online: true },
    ],
  });
  const offlineHeld = makeAccount("offline-held@example.com", {
    hasCredentials: false,
    holders: [
      { machineId: "peer-2", machineLabel: "Peer 2", side: "linux", isLocal: false, online: true },
    ],
  });
  const pausedHeld = makeAccount("paused-held@example.com", {
    hasCredentials: true,
    holders: [
      { machineId: "peer-3", machineLabel: "Peer 3", side: "linux", isLocal: false, online: true },
    ],
  });
  const dash = makeDash(
    [onlineHeld, offlineHeld, pausedHeld],
    [onlinePeer, offlinePeer, pausedPeer],
  );

  assert.equal(isOnlineHolder(onlineHeld.holders[0], dash), true);
  assert.equal(isOnlineHolder(offlineHeld.holders[0], dash), false);
  assert.equal(isOnlineHolder(pausedHeld.holders[0], dash), false);

  assert.equal(isActiveOnAnyLane(onlineHeld, dash, []), true);
  assert.equal(isActiveOnAnyLane(offlineHeld, dash, []), false);
  assert.equal(isActiveOnAnyLane(pausedHeld, dash, []), false);

  assert.equal(matchesLocation(onlineHeld, "live", dash), true);
  assert.equal(matchesLocation(onlineHeld, "parked", dash), false);
  assert.equal(matchesLocation(offlineHeld, "live", dash), false);
  assert.equal(matchesLocation(offlineHeld, "parked", dash), true);
  assert.equal(matchesLocation(pausedHeld, "live", dash), false);
  assert.equal(matchesLocation(pausedHeld, "parked", dash), true);

  assert.equal(loginOffered(onlineHeld, NOW, dash), false);
  assert.equal(loginOffered(offlineHeld, NOW, dash), true);

  assert.equal(needsAttention(onlineHeld, NOW, dash.accounts, dash), false);
  assert.equal(needsAttention(offlineHeld, NOW, dash.accounts, dash), true);
  assert.equal(filterCounts(dash.accounts, NOW, dash).attention, 1);
  const attentionRows = arrange(
    dash.accounts,
    { sort: "burn", group: false, statusFilter: "attention" },
    NOW,
    dash,
  ).filter((item) => item.account && !item.hidden);
  assert.deepEqual(
    attentionRows.map((item) => item.account.email),
    ["offline-held@example.com"],
  );
  assert.equal(fleetSummary(dash.accounts, NOW, dash).usable, 2);
  assert.equal(sentence(offlineHeld, NOW, dash).text, "Needs login");
  assert.equal(sentence(onlineHeld, NOW, dash).text, "Usable now");

  const normalizedOfflineHolders = accountHolders(offlineHeld, dash);
  assert.equal(normalizedOfflineHolders[0].online, false);
  assert.match(formatHolderLabel(normalizedOfflineHolders[0]), /\(offline\)$/);

  const sideOnlyPeer = makePeer(4, ["macos"], {
    online: true,
    paused: false,
    sides: [{ side: "macos", online: true, liveAccount: "side-only@example.com" }],
  });
  const sideOnlyAcct = makeAccount("side-only@example.com", { holders: [] });
  const sideOnlyDash = makeDash([sideOnlyAcct], [sideOnlyPeer]);
  assert.equal(matchesLocation(sideOnlyAcct, "live", sideOnlyDash), true);
  assert.equal(matchesLocation(sideOnlyAcct, "parked", sideOnlyDash), false);

  const idMatchedAcct = makeAccount("id-match@example.com", {
    hasCredentials: false,
    parkedSessionCount: 0,
    peerLoggedInMachines: ["peer-1"],
  });
  const pickedByMachineId = bestRemoteCandidate({
    peer: onlinePeer,
    side: { side: "macos", online: true, liveAccount: null },
    accounts: [idMatchedAcct],
    dashboard: makeDash([idMatchedAcct], [onlinePeer]),
    sides: [],
    at: NOW,
  });
  assert.equal(pickedByMachineId?.email, "id-match@example.com");

  assert.equal(isBurnNow(pausedHeld, NOW, [], dash), true);
  assert.equal(isBurnNow({ ...onlineHeld, hasCredentials: true }, NOW, [], dash), false);

  const holdersMap = liveHoldersMap(dash.accounts, [], dash);
  assert.ok(holdersMap["online-held@example.com"]);
  assert.equal(holdersMap["offline-held@example.com"], undefined);
  assert.equal(holdersMap["paused-held@example.com"], undefined);

  const roles = [{ name: "CI", keyed: true, where: "org", item: { tokenSecret: "A" } }];
  assert.deepEqual(smartFillAssignments([onlineHeld, pausedHeld], roles, [], true, dash), [
    "paused-held@example.com",
  ]);

  await withFakeDom(async () => {
    const offlineSec = buildQuickActionsSection(
      { account: offlineHeld, dashboard: dash, sides: [], api: { isBusy: () => false } },
      NOW,
      () => {},
    );
    assert.ok(
      offlineSec.findAll((n) => n.tagName === "BUTTON" && n.textContent === "Sign in").length > 0,
    );

    const onlineSec = buildQuickActionsSection(
      { account: onlineHeld, dashboard: dash, sides: [], api: { isBusy: () => false } },
      NOW,
      () => {},
    );
    assert.equal(
      onlineSec.findAll((n) => n.tagName === "BUTTON" && /^Sign in/.test(n.textContent)).length,
      0,
    );
  });
});

test("SSOT contracts, dead-code removal, zero hardcoding, zero boolean equality, and v3.11.0 changelog hold", async () => {
  assert.equal(fs.existsSync(path.join(WWWROOT, "modules/fleet-rail.js")), false);

  const fleetViewMod = await loadMod("views/fleet-view.js");
  assert.equal("renderFleetView" in fleetViewMod, false);
  const fleetDomainMod = await loadMod("fleet-domain.js");
  assert.equal("formatSideShort" in fleetDomainMod, false);
  const fleetApiMod = await loadMod("fleet-api.js");
  assert.equal("releaseRemoteSide" in fleetApiMod, false);
  const domainMod = await loadMod("domain.js");
  assert.equal(domainMod.MAX_SESSION_FAMILIES, 8);
  const storeMod = await loadMod("store.js");
  assert.deepEqual(storeMod.VIEW_PAGE_SIZES, ["all", 8, 15, 25]);

  for (const okId of ["a", "desktop-01", "mac_studio-2", "a".repeat(64)]) {
    assert.equal(storeMod.MACHINE_ID_PATTERN.test(okId), true, `expected ${okId} valid`);
  }
  for (const badId of ["", "A", "mac.pro", "-abc", "abc-", "_abc", "abc_", "a".repeat(65)]) {
    assert.equal(storeMod.MACHINE_ID_PATTERN.test(badId), false, `expected ${badId} invalid`);
  }

  const accountsSrc = fs.readFileSync(path.join(WWWROOT, "modules/views/accounts-view.js"), "utf8");
  assert.equal(accountsSrc.includes("burn-view.js"), false);
  const fleetPeersSrc = fs.readFileSync(path.join(WWWROOT, "modules/views/fleet-peers.js"), "utf8");
  assert.equal(fleetPeersSrc.includes("fleet-strip.js"), false);

  const jsFiles = [];
  function walk(dir) {
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) {
        walk(full);
      } else if (full.endsWith(".js")) {
        jsFiles.push(full);
      }
    }
  }
  walk(WWWROOT);
  const boolEq = /[!=]==\s*(?:true|false)\b/;
  for (const file of jsFiles) {
    const src = fs.readFileSync(file, "utf8");
    const rel = path.relative(WWWROOT, file);
    assert.equal(src.includes('"Desktop"'), false, `${rel} must not hardcode "Desktop"`);
    assert.equal(boolEq.test(src), false, `${rel} must not compare to boolean literals`);
  }

  const appSrc = fs.readFileSync(path.join(WWWROOT, "app.js"), "utf8");
  assert.equal(appSrc.includes("either side"), false);
  assert.ok(appSrc.split("\n").length <= 1000, "app.js stays cleanly below 1000 lines");

  const viewsCss = fs.readFileSync(path.join(WWWROOT, "modules/views.css"), "utf8");
  assert.equal(viewsCss.includes(".fleet-rail"), false);
  assert.equal(viewsCss.includes(".row-mobile-chevron"), false);
  assert.ok(viewsCss.includes("@container stage (max-width: 940px)"));
  assert.ok(viewsCss.includes('.ledger-shell[data-matrix-scroll="true"]'));
  assert.ok(viewsCss.includes("minmax(200px, 260px)"));
  assert.ok(viewsCss.includes("align-self: stretch"));
  assert.ok(viewsCss.includes(".ledger-row.is-next .cell-slot"));

  const fleetCss = fs.readFileSync(path.join(WWWROOT, "modules/fleet-peers.css"), "utf8");
  assert.equal(fleetCss.includes(".fleet-rail-remote"), false);
  assert.ok(fleetCss.includes("@container stage (max-width: 860px)"));
  assert.ok(fleetCss.includes("@container stage (max-width: 560px)"));
  assert.ok(fleetCss.includes('[data-chip-count="1"]'));
  assert.ok(fleetCss.includes("max-inline-size: 460px"));
  assert.ok(fleetCss.includes('[data-lanes="1"]'));

  const drawerCss = fs.readFileSync(path.join(WWWROOT, "modules/drawer.css"), "utf8");
  assert.equal(drawerCss.includes(".fleet-rail"), false);
  assert.equal(drawerCss.includes(".row-mobile-chevron"), false);
  assert.ok(drawerCss.includes(".drawer-lane-seg-wrap"));
  assert.ok(drawerCss.includes("inset-block-start: var(--sticky-nav-h, 0px)"));

  const changelog = fs.readFileSync(path.join(REPO, "CHANGELOG.md"), "utf8");
  assert.ok(changelog.includes("## [3.11.0] - 2026-12-21"));
  assert.equal(changelog.slice(0, 6000).includes("\u2014"), false);
});

test("dashboard polls preserve matrix and fleet-strip scroll offsets and guard machineFilter pruning", async () => {
  await withFakeDom(async (doc) => {
    const { startApp } = await loadMod("boot.js");
    const prevWin = globalThis.window;
    const saved = new Map([["ccar.view.v2", JSON.stringify({ machineFilter: "peer-1", page: 2 })]]);
    globalThis.window = {
      localStorage: {
        getItem: (k) => (saved.has(k) ? saved.get(k) : null),
        setItem: (k, v) => saved.set(k, v),
      },
      location: { hash: "", pathname: "/", search: "" },
      history: { replaceState: () => {} },
      addEventListener: () => {},
    };
    try {
      const shell = doc.createElement("div");
      shell.setAttribute("id", "app-shell");
      for (const id of ["primary-nav", "view-root", "banner", "view-status", "bottom-tabs"]) {
        const child = doc.createElement("div");
        child.setAttribute("id", id);
        shell.appendChild(child);
      }
      const insp = doc.createElement("div");
      insp.setAttribute("id", "inspector-host");
      insp.hidden = true;
      doc.body.appendChild(shell);
      doc.body.appendChild(insp);

      const resizeListeners = [];
      globalThis.window.addEventListener = (name, fn) => {
        if (name === "resize") {
          resizeListeners.push(fn);
        }
      };

      let hooks = null;
      const acct = makeAccount("alpha@example.com");
      const peers = [
        makePeer(1, ["windows", "wsl"]),
        makePeer(2, ["linux", "wsl-ubuntu"]),
        makePeer(3, ["macos"]),
      ];
      const dash = makeDash([acct], peers);

      startApp({
        api: {
          isBusy: () => false,
          setHooks: (next) => {
            hooks = next;
          },
          refreshAll: () => {},
          stopService: () => {},
        },
        initialDashboard: dash,
        initialSides: [{ side: "wsl", online: true, liveAccount: null }],
        initialRemoteControl: null,
      });

      const viewRoot = doc.getElementById("view-root");
      const scrollWrap = viewRoot.querySelector(".ledger-scroll-wrap");
      const scrollHint = viewRoot.querySelector(".ledger-scroll-hint");
      const stripTrack = viewRoot.querySelector(".fleet-strip-track");
      assert.ok(scrollWrap, "5+ lane burn view renders .ledger-scroll-wrap");
      assert.ok(scrollHint, "5+ lane burn view renders .ledger-scroll-hint");
      assert.ok(stripTrack, "5+ lane burn view renders .fleet-strip-track");

      scrollWrap.clientWidth = 1200;
      scrollWrap.scrollWidth = 1180;
      for (const fn of resizeListeners) {
        fn();
      }
      assert.equal(scrollHint.hidden, true);

      scrollWrap.scrollWidth = 1520;
      for (const fn of resizeListeners) {
        fn();
      }
      assert.equal(scrollHint.hidden, false);

      scrollWrap.scrollLeft = 240;
      scrollWrap.scrollTop = 120;
      stripTrack.scrollLeft = 310;

      hooks.onDashboard(dash, [{ side: "wsl", online: true, liveAccount: null }], null);
      const scrollWrapAfter = viewRoot.querySelector(".ledger-scroll-wrap");
      const stripTrackAfter = viewRoot.querySelector(".fleet-strip-track");
      assert.notEqual(scrollWrapAfter, scrollWrap);
      assert.equal(scrollWrapAfter.scrollLeft, 240);
      assert.equal(scrollWrapAfter.scrollTop, 120);
      assert.equal(stripTrackAfter.scrollLeft, 310);

      const partialDash = { ...dash, remotePeers: undefined };
      hooks.onDashboard(partialDash, [], null);
      let persisted = JSON.parse(saved.get("ccar.view.v2"));
      assert.equal(persisted.machineFilter, "peer-1");
      assert.equal(persisted.page, 2);

      hooks.onDashboard(makeDash([acct], []), [], null);
      persisted = JSON.parse(saved.get("ccar.view.v2"));
      assert.equal(persisted.machineFilter, "all");
      assert.equal(persisted.page, 2);
    } finally {
      globalThis.window = prevWin;
    }
  });
});
