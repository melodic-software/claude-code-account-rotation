import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const REPO = path.resolve(HERE, "../..");
const WWWROOT = path.join(REPO, "src/ClaudeCodeAccountRotation.App/wwwroot");
const NOW = Date.parse("2026-12-21T15:00:00Z");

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
    this.checked = false;
    this.type = "";
    this.listeners = new Map();
    this.parentNode = null;
    this.focused = false;
  }
  appendChild(child) {
    if (child && typeof child === "object") {
      child.parentNode = this;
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
  click() {
    if (this.disabled) {
      return;
    }
    const event = {
      target: this,
      stopPropagation() {},
      preventDefault() {},
    };
    for (const fn of this.listeners.get("click") || []) {
      fn(event);
    }
  }
  focus() {
    this.focused = true;
    globalThis.document.activeElement = this;
  }
  contains(node) {
    if (node === this) {
      return true;
    }
    return this.children.some((child) => child instanceof FakeNode && child.contains(node));
  }
  querySelector(selector) {
    if (selector === '[data-drawer-lanes="true"] button:not([disabled])') {
      const lanes = this.findAll((n) => n.getAttribute("data-drawer-lanes") === "true")[0];
      return lanes?.findAll((n) => n.tagName === "BUTTON" && !n.disabled)[0] || null;
    }
    if (selector === "button[aria-label]") {
      return (
        this.findAll((n) => n.tagName === "BUTTON" && Boolean(n.getAttribute("aria-label")))[0] ||
        null
      );
    }
    if (selector === ".drawer-body") {
      return this.findAll((n) => n.className.includes("drawer-body"))[0] || null;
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
    const parts = [];
    if (this.textContent) {
      parts.push(this.textContent);
    }
    for (const child of this.children) {
      if (child instanceof FakeNode) {
        const txt = child.collectText();
        if (txt) {
          parts.push(txt);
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
    body: new FakeNode("body"),
    createElement: (tag) => new FakeNode(tag),
    createElementNS: (_ns, tag) => new FakeNode(tag),
    createTextNode: (text) => new FakeNode("#text", text),
    addEventListener: () => {},
    querySelector: () => null,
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
    refresh: { state: "idle", message: null, retryAt: null },
    usage: {
      source: "refresh",
      capturedAt: new Date(NOW - 60000).toISOString(),
      limits: [
        {
          kind: "weekly_all",
          label: "7-day",
          percent: 30,
          resetsAt: new Date(NOW + 20 * 3600000).toISOString(),
          known: true,
          windowReset: false,
          capturedAt: new Date(NOW - 60000).toISOString(),
        },
        {
          kind: "session",
          label: "5-hour",
          percent: 15,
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

function makeFleetDashboard(accounts, overrides = {}) {
  return {
    capturedAt: new Date(NOW).toISOString(),
    machineId: "desktop-01",
    machineLabel: "Desktop",
    localSide: "windows",
    version: "3.9.2+abcdef123456",
    syncPaused: false,
    refresh: { inProgress: false, lockedUntil: null, summary: null },
    accounts,
    alerts: [],
    alertThresholds: [],
    warnings: [],
    remotePeers: [
      {
        machineId: "laptop-01",
        label: "Laptop",
        online: true,
        paused: false,
        lastSeenAt: new Date(NOW - 10000).toISOString(),
        lastSyncedAt: new Date(NOW - 10000).toISOString(),
        canRemoteSwitch: true,
        sides: [
          { side: "windows", online: true, liveAccount: "gamma@example.com", canRelease: false },
          { side: "wsl", online: true, liveAccount: null, canRelease: true },
        ],
      },
    ],
    ...overrides,
  };
}

test("fleet-api releaseRemotePeerSide posts to encoded remote release route", async () => {
  const { releaseRemotePeerSide } = await loadMod("fleet-api.js");
  const calls = [];
  const api = {
    mutate: (pathUrl, method, body, onDone) => {
      calls.push({ pathUrl, method, body });
      onDone?.({ ok: true, body: { parkedAs: "alpha@example.com" } });
      return Promise.resolve({ ok: true });
    },
  };
  let callbackRes = null;
  await releaseRemotePeerSide(api, "laptop 01", "wsl/dev", (res) => {
    callbackRes = res;
  });
  assert.equal(calls.length, 1);
  assert.equal(calls[0].pathUrl, "/api/machines/laptop%2001/sides/wsl%2Fdev/release");
  assert.equal(calls[0].method, "POST");
  assert.equal(calls[0].body, null);
  assert.equal(callbackRes.ok, true);
});

test("dynamic side labels map windows/wsl/macos/linux/local and eliminate hardcoded Win strings", async () => {
  const { localNativeSideName, localNativeSideLabel, shortSideLabel } =
    await loadMod("fleet-domain.js");
  assert.equal(localNativeSideName({}), "local");
  assert.equal(localNativeSideName({ localSide: "macos" }), "macos");
  assert.equal(localNativeSideLabel({ localSide: "macos" }), "Mac");
  assert.equal(localNativeSideLabel({ localSide: "linux" }), "Linux");
  assert.equal(shortSideLabel(""), "Local");
  assert.equal(shortSideLabel("windows"), "Win");
  assert.equal(shortSideLabel("wsl"), "WSL");
  assert.equal(shortSideLabel("macos"), "Mac");
  assert.equal(shortSideLabel("linux"), "Linux");
  assert.equal(shortSideLabel("local"), "Local");

  for (const rel of [
    "modules/ledger-grid.js",
    "modules/fleet-strip.js",
    "modules/drawer-forms.js",
    "modules/assign-logic.js",
  ]) {
    const src = fs.readFileSync(path.join(WWWROOT, rel), "utf8");
    assert.equal(src.includes('"Win"'), false, `${rel} must not hardcode "Win"`);
  }
});

test("store.js defaults pageSize to all and isBurnNow suppresses active accounts on any lane", async () => {
  const { DEFAULT_VIEW_V2, parseViewV2 } = await loadMod("store.js");
  const { isBurnNow } = await loadMod("domain.js");

  assert.equal(DEFAULT_VIEW_V2.pageSize, "all");
  assert.equal(parseViewV2("{}").pageSize, "all");
  assert.equal(parseViewV2(JSON.stringify({ pageSize: 15 })).pageSize, 15);
  assert.equal(parseViewV2(JSON.stringify({ pageSize: 25 })).pageSize, 25);
  assert.equal(parseViewV2(JSON.stringify({ pageSize: 999 })).pageSize, "all");

  const idleExpiring = makeAccount("idle@example.com");
  assert.equal(isBurnNow(idleExpiring, NOW, []), true);

  const localLive = makeAccount("local@example.com", { isLive: true });
  assert.equal(isBurnNow(localLive, NOW, []), false);

  const remoteHeld = makeAccount("remote@example.com", {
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
  assert.equal(isBurnNow(remoteHeld, NOW, []), false);

  const activeHolderList = makeAccount("active@example.com", { activeHolders: ["WSL"] });
  assert.equal(isBurnNow(activeHolderList, NOW, []), false);

  const sideLive = makeAccount("side@example.com");
  assert.equal(
    isBurnNow(sideLive, NOW, [{ side: "wsl", online: true, liveAccount: "side@example.com" }]),
    false,
  );
});

test("fleet-strip renders compact 4-lane strip with neutral idle dot, non-live recommendations, and release actions", async () => {
  await withFakeDom(async () => {
    const { renderFleetStrip } = await loadMod("fleet-strip.js");
    const alpha = makeAccount("alpha@example.com", {
      isLive: true,
      isMultiActive: true,
      activeHolders: ["Win", "WSL"],
      holders: [
        {
          machineId: "desktop-01",
          machineLabel: "Desktop",
          side: "windows",
          isLocal: true,
          online: true,
        },
        {
          machineId: "desktop-01",
          machineLabel: "Desktop",
          side: "wsl",
          isLocal: true,
          online: true,
        },
      ],
    });
    const gamma = makeAccount("gamma@example.com", {
      holders: [
        {
          machineId: "laptop-01",
          machineLabel: "Laptop",
          side: "windows",
          isLocal: false,
          online: true,
        },
      ],
      peerLoggedInMachines: ["Laptop"],
    });
    const spare = makeAccount("spare@example.com", {
      peerLoggedInMachines: ["Laptop"],
    });
    const dashboard = makeFleetDashboard([alpha, gamma, spare]);
    const sides = [{ side: "wsl", online: true, liveAccount: "alpha@example.com" }];

    const calls = [];
    let confirmTitle = "";
    const api = {
      isBusy: () => false,
      releaseSide: (side, email) => calls.push(["releaseLocal", side, email]),
      switchTo: (email) => calls.push(["switchTo", email]),
      switchSide: (side, email) => calls.push(["switchSide", side, email]),
      confirm: async (opts) => {
        confirmTitle = opts.title;
        return true;
      },
      mutate: (url, method, body, onDone) => {
        calls.push([method, url, body]);
        onDone?.({ ok: true, body: { parkedAs: "gamma@example.com" } });
        return Promise.resolve();
      },
      showToast: () => {},
    };

    const strip = renderFleetStrip({
      dashboard,
      sides,
      state: { showPaceTick: true, showRemotePeersInRail: true },
      api,
      onInspect: (email) => calls.push(["inspect", email]),
    });

    assert.equal(strip.dataset.laneCount, "4");
    const chips = strip.findAll((n) => n.className.includes("lane-chip "));
    assert.equal(chips.length, 4);

    const desktopWsl = chips[1];
    assert.match(desktopWsl.collectText(), /Desktop · WSL/);
    assert.match(desktopWsl.collectText(), /2x/);
    const localRelease = desktopWsl.findAll((n) => n.className.includes("lane-release-btn"))[0];
    assert.ok(localRelease);
    localRelease.click();
    assert.deepEqual(calls[0], ["releaseLocal", "wsl", "alpha@example.com"]);

    const laptopWsl = chips[3];
    const idleDot = laptopWsl.findAll((n) => n.className.includes("dot idle"))[0];
    assert.ok(idleDot, "online-idle lane must render neutral dot idle");
    assert.equal(laptopWsl.findAll((n) => n.className.includes("warn")).length, 0);
    const swBtn = laptopWsl.findAll((n) => n.className.includes("lane-action-btn"))[0];
    assert.equal(swBtn.textContent, "Switch to spare");
    swBtn.click();
    assert.equal(calls[1][1], "/api/machines/laptop-01/sides/wsl/switch");
    assert.equal(calls[1][2].email, "spare@example.com");

    const activeLaptopWslDash = makeFleetDashboard([alpha, gamma, spare], {
      remotePeers: [
        {
          ...dashboard.remotePeers[0],
          sides: [
            { side: "windows", online: true, liveAccount: "gamma@example.com", canRelease: false },
            { side: "wsl", online: true, liveAccount: "spare@example.com", canRelease: true },
          ],
        },
      ],
    });
    const strip2 = renderFleetStrip({
      dashboard: activeLaptopWslDash,
      sides,
      state: { showPaceTick: false, showRemotePeersInRail: true },
      api,
      onInspect: () => {},
    });
    const remoteRelBtn = strip2
      .findAll((n) => n.className.includes("lane-chip "))[3]
      .findAll((n) => n.className.includes("lane-release-btn"))[0];
    assert.ok(remoteRelBtn);
    remoteRelBtn.click();
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(confirmTitle, "Release Laptop \u00b7 WSL?");
    assert.equal(calls[2][1], "/api/machines/laptop-01/sides/wsl/release");
  });
});

test("unified matrix renders grouped machine headers, handles all cell states, suppresses duplicate email, and hides 1-of-1 pager nav", async () => {
  await withFakeDom(async () => {
    const { renderLedgerGrid } = await loadMod("ledger-grid.js");
    const dupEmail = makeAccount("same@example.com", {
      roster: { email: "same@example.com", alias: "same@example.com", paused: false, ciRoles: [] },
      isLive: true,
      holders: [
        {
          machineId: "desktop-01",
          machineLabel: "Desktop",
          side: "windows",
          isLocal: true,
          online: true,
        },
      ],
      remoteTargets: [
        {
          machineId: "laptop-01",
          machineLabel: "Laptop",
          side: "windows",
          state: "handoff",
          canSwitch: true,
          canRelease: false,
          reason: "Hands off a parked token family",
        },
        {
          machineId: "laptop-01",
          machineLabel: "Laptop",
          side: "wsl",
          state: "active",
          canSwitch: false,
          canRelease: true,
          reason: null,
        },
      ],
    });
    const needsSess = makeAccount("busy@example.com", {
      roster: { email: "busy@example.com", alias: "Busy", paused: false, ciRoles: [] },
      canSwitchHere: false,
      offeredTo: [],
      parkedSessionCount: 0,
      activeHolders: ["Win"],
      remoteTargets: [
        {
          machineId: "laptop-01",
          machineLabel: "Laptop",
          side: "windows",
          state: "needs-session",
          canSwitch: false,
          canRelease: false,
          reason: "No free parked token family",
        },
        {
          machineId: "laptop-01",
          machineLabel: "Laptop",
          side: "wsl",
          state: "disabled",
          canSwitch: false,
          canRelease: false,
          reason: "Laptop is read-only",
        },
      ],
    });

    const dashboard = makeFleetDashboard([dupEmail, needsSess], { localSide: "macos" });
    const sides = [{ side: "wsl", online: true, liveAccount: null }];
    const calls = [];
    const api = {
      isBusy: () => false,
      confirm: async () => true,
      switchTo: (e) => calls.push(["switchTo", e]),
      switchSide: (s, e) => calls.push(["switchSide", s, e]),
      releaseSide: (s, e) => calls.push(["releaseLocal", s, e]),
      startSessionLogin: (e) => calls.push(["startSessionLogin", e]),
      mutate: (url, method, body, onDone) => {
        calls.push([method, url, body]);
        onDone?.({ ok: true, body: {} });
        return Promise.resolve();
      },
      showToast: () => {},
    };

    const grid = renderLedgerGrid({
      items: dashboard.accounts.map((account) => ({ account, hidden: false })),
      dashboard,
      sides,
      state: {
        page: 1,
        pageSize: "all",
        sort: "burn",
        group: false,
        showHolder: true,
        showRemoteHolders: true,
        showRoles: false,
        showPaceTick: false,
      },
      api,
      onStateChange: () => {},
      onInspect: (email, opts) => calls.push(["inspect", email, opts]),
    });

    const machineHeaders = grid
      .findAll((n) => n.className === "matrix-machine-label")
      .map((n) => n.textContent);
    assert.deepEqual(machineHeaders, ["Desktop", "Laptop"]);

    const rows = grid.findAll((n) => n.className.includes("ledger-row"));
    const row0Btns = rows[0].findAll((n) => n.className.includes("seg-opt"));
    assert.equal(row0Btns.length, 4);
    assert.equal(row0Btns[0].collectText().trim(), "Mac");
    assert.equal(row0Btns[0].disabled, true);
    assert.equal(row0Btns[2].dataset.state, "handoff");
    assert.match(row0Btns[2].collectText(), /\u2199/);
    assert.equal(row0Btns[3].dataset.state, "active");
    assert.equal(row0Btns[3].disabled, false);

    row0Btns[3].click();
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(calls[0][1], "/api/machines/laptop-01/sides/wsl/release");

    assert.equal(rows[0].findAll((n) => n.className.includes("account-sub")).length, 0);
    assert.equal(
      rows[1].findAll((n) => n.className.includes("account-sub"))[0].textContent,
      "busy@example.com",
    );

    const row1Btns = rows[1].findAll((n) => n.className.includes("seg-opt"));
    assert.equal(row1Btns[2].dataset.state, "needs-session");
    assert.match(row1Btns[2].collectText(), /\+/);
    row1Btns[2].click();
    assert.equal(calls[1][0], "inspect");
    assert.equal(calls[1][1], "busy@example.com");
    assert.equal(row1Btns[3].disabled, true);
    assert.equal(row1Btns[3].title, "Laptop is read-only");

    const mobileAssign = rows[0].findAll((n) => n.className.includes("row-mobile-assign"))[0];
    assert.ok(mobileAssign);
    mobileAssign.click();
    assert.deepEqual(calls[2], ["inspect", "same@example.com", { focusLanes: true }]);

    const pagerPills = grid
      .findAll((n) => n.className.includes("pager-pill"))
      .map((n) => n.textContent);
    assert.deepEqual(pagerPills, ["All", "8", "15", "25"]);
    assert.equal(grid.findAll((n) => n.className === "pager-nav").length, 0);
  });
});

test("inspector drawer uses uniqueName heading, avoids conflicting login buttons on remote-held accounts, and renders unified fleet lanes", async () => {
  await withFakeDom(async () => {
    const { createInspectorDrawer } = await loadMod("inspector-drawer.js");
    const dup1 = makeAccount("alex@alpha.example", {
      hasCredentials: false,
      canSwitchHere: false,
      offeredTo: [],
      holders: [
        {
          machineId: "laptop-01",
          machineLabel: "Laptop",
          side: "windows",
          isLocal: false,
          online: true,
        },
      ],
      roster: { email: "alex@alpha.example", alias: "Alex", paused: false, ciRoles: [] },
      remoteTargets: [
        {
          machineId: "laptop-01",
          machineLabel: "Laptop",
          side: "windows",
          state: "active",
          canSwitch: false,
          canRelease: false,
        },
        {
          machineId: "laptop-01",
          machineLabel: "Laptop",
          side: "wsl",
          state: "local",
          canSwitch: true,
          canRelease: false,
        },
      ],
    });
    const dup2 = makeAccount("alex@beta.example", {
      roster: { email: "alex@beta.example", alias: "Alex", paused: false, ciRoles: [] },
    });
    const dashboard = makeFleetDashboard([dup1, dup2]);
    const host = document.createElement("div");
    const drawer = createInspectorDrawer(host);
    drawer.render({
      mode: "account",
      email: "alex@alpha.example",
      focusLanes: true,
      dashboard,
      sides: [{ side: "wsl", online: true, liveAccount: null }],
      api: { isBusy: () => false, getProfiles: () => [] },
      onClose: () => {},
    });

    const title = host.findAll((n) => n.className === "drawer-title")[0];
    assert.equal(title.textContent, "alex@alpha.example");

    const loginButtons = host.findAll(
      (n) => n.tagName === "BUTTON" && /^Sign in/.test(n.textContent),
    );
    assert.equal(
      loginButtons.length,
      0,
      "remote-held account must not show conflicting Sign in buttons",
    );

    const laneSec = host.findAll((n) => n.getAttribute("data-drawer-lanes") === "true")[0];
    assert.ok(laneSec);
    const laneBtns = laneSec.findAll((n) => n.className.includes("seg-opt"));
    assert.equal(laneBtns.length, 4);
    assert.equal(laneBtns[3].focused, true, "focusLanes focuses first enabled lane button");
  });
});

test("assign-logic respects all fleet live holders and defaults Fill every row to best non-live spare", async () => {
  const { liveHoldersMap, smartFillAssignments, seedValue } = await loadMod("assign-logic.js");
  const localLive = makeAccount("local@example.com", { isLive: true });
  const remoteLive = makeAccount("remote@example.com", {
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
  const spare = makeAccount("spare@example.com", {
    usage: {
      source: "refresh",
      capturedAt: new Date(NOW - 60000).toISOString(),
      limits: [
        { kind: "weekly_all", label: "7-day", percent: 10, known: true, windowReset: false },
      ],
    },
  });
  const dashboard = makeFleetDashboard([localLive, remoteLive, spare], {
    localSide: "linux",
    remotePeers: [
      {
        machineId: "laptop-01",
        label: "Laptop",
        online: true,
        sides: [{ side: "windows", online: true, liveAccount: "remote@example.com" }],
      },
    ],
  });
  const holders = liveHoldersMap(dashboard.accounts, [], dashboard);
  assert.deepEqual(holders["local@example.com"], ["Linux"]);
  assert.deepEqual(holders["remote@example.com"], ["Laptop \u00b7 Win"]);
  assert.equal(holders["spare@example.com"], undefined);

  const roles = [{ name: "CI_ROLE", keyed: true, where: "org", item: { tokenSecret: "A" } }];
  assert.deepEqual(smartFillAssignments(dashboard.accounts, roles, [], true, dashboard), [
    "spare@example.com",
  ]);
  assert.equal(seedValue(dashboard.accounts, null, holders, true), "spare@example.com");
});

test("fleet-view deduplicates WSL, Laptop sides, and API key auto-rotation, and fleet-peers selects best non-live candidate with Release", async () => {
  await withFakeDom(async () => {
    const { createFleetView } = await loadMod("views/fleet-view.js");
    const busyDesktop = makeAccount("busy@example.com", {
      isLive: true,
      isMultiActive: true,
      parkedSessionCount: 0,
      activeHolders: ["Win", "WSL"],
      holders: [
        {
          machineId: "desktop-01",
          machineLabel: "Desktop",
          side: "windows",
          isLocal: true,
          online: true,
        },
        {
          machineId: "desktop-01",
          machineLabel: "Desktop",
          side: "wsl",
          isLocal: true,
          online: true,
        },
      ],
    });
    const bestSpare = makeAccount("best@example.com", {
      peerLoggedInMachines: ["Laptop"],
    });
    const dashboard = makeFleetDashboard([busyDesktop, bestSpare], {
      apiKeyAutoRotation: {
        enabled: true,
        pollIntervalMinutes: 15,
        inProgress: false,
        disabledOrganizations: [],
        lastSummary: "All keys healthy",
      },
      remotePeers: [
        {
          machineId: "laptop-01",
          label: "Laptop",
          online: true,
          paused: false,
          canRemoteSwitch: true,
          sides: [
            { side: "windows", online: true, liveAccount: null, canRelease: false },
            { side: "wsl", online: true, liveAccount: "busy@example.com", canRelease: true },
          ],
        },
      ],
    });

    const view = createFleetView().render({
      dashboard,
      sides: [{ side: "wsl", online: true, liveAccount: "busy@example.com" }],
      remoteControl: null,
      state: { showPaceTick: false, showRemotePeersInRail: true },
      api: { isBusy: () => false, stopService: () => {}, releaseSide: () => {} },
      onInspect: () => {},
      onRerender: () => {},
    });

    const text = view.collectText();
    assert.equal(text.match(/API key auto-rotation/g).length, 1);
    assert.match(text, /All keys healthy/);
    assert.equal(view.findAll((n) => n.className.includes("fleet-rail")).length, 0);
    assert.equal(view.findAll((n) => n.className === "remote-side-line").length, 2);

    const firstSelect = view.findAll((n) => n.className === "remote-side-select")[0];
    assert.equal(firstSelect.value, "best@example.com");

    const remoteReleaseBtn = view.findAll(
      (n) => n.tagName === "BUTTON" && n.getAttribute("aria-label") === "Release Laptop WSL",
    )[0];
    assert.ok(remoteReleaseBtn);
  });
});

test("CSS cascade layers, focus rings, sticky headers, viewport safety, and <=1000-line hygiene hold", () => {
  const fleetCss = fs.readFileSync(path.join(WWWROOT, "modules/fleet-peers.css"), "utf8");
  assert.ok(fleetCss.includes("@layer layout {"));
  assert.ok(fleetCss.includes("@layer overrides {"));
  const componentsEnd = fleetCss.indexOf("@layer layout {");
  assert.equal(fleetCss.slice(0, componentsEnd).includes("@media (forced-colors: active)"), false);
  assert.equal(fleetCss.slice(0, componentsEnd).includes("@media (max-width: 760px)"), false);
  assert.ok(fleetCss.slice(0, componentsEnd).includes(".seg-switch"));
  assert.ok(fleetCss.slice(0, componentsEnd).includes(".matrix-head-group + .matrix-head-group"));
  assert.ok(fleetCss.includes("min-inline-size: 28px;"));
  assert.equal(/\.seg-switch\s*\{[^}]*overflow:\s*hidden/.test(fleetCss), false);
  assert.ok(fleetCss.includes(".seg-opt:focus-visible"));
  assert.ok(fleetCss.includes("repeat(var(--lane-count, 4), minmax(0, 1fr))"));

  const drawerCss = fs.readFileSync(path.join(WWWROOT, "modules/drawer.css"), "utf8");
  assert.ok(drawerCss.includes(".ledger-head .head-mobile"));
  assert.ok(drawerCss.includes("margin-inline-start: auto;"));

  const viewsCss = fs.readFileSync(path.join(WWWROOT, "modules/views.css"), "utf8");
  assert.ok(viewsCss.includes("inset-block-start: var(--sticky-nav-h, 0px);"));
  assert.equal(viewsCss.includes(".fleet-summary .figure + .figure::before"), false);

  const overlaysCss = fs.readFileSync(path.join(WWWROOT, "modules/overlays.css"), "utf8");
  assert.ok(overlaysCss.includes("calc(100dvh - 160px)"));

  const appCss = fs.readFileSync(path.join(WWWROOT, "app.css"), "utf8");
  assert.ok(appCss.includes("--btn-primary-disabled-bg"));
  assert.ok(appCss.includes(".seg-opt:disabled:not(.active)"));

  for (const rel of [
    "app.css",
    "modules/views.css",
    "modules/drawer.css",
    "modules/overlays.css",
    "modules/fleet-peers.css",
    "modules/fleet-api.js",
    "modules/fleet-domain.js",
    "modules/fleet-strip.js",
    "modules/ledger-filters.js",
    "modules/matrix-cells.js",
    "modules/ledger-grid.js",
    "modules/drawer-forms.js",
    "modules/drawer-sessions.js",
    "modules/inspector-drawer.js",
    "modules/assign-logic.js",
    "modules/domain.js",
    "modules/format.js",
    "modules/store.js",
    "modules/boot.js",
    "modules/views/burn-view.js",
    "modules/views/assign-view.js",
    "modules/views/fleet-peers.js",
    "modules/views/fleet-view.js",
    "modules/views/accounts-view.js",
  ]) {
    const content = fs.readFileSync(path.join(WWWROOT, rel), "utf8");
    const lines = content.split("\n").length;
    assert.ok(lines <= 1000, `${rel} has ${lines} lines (must be <= 1000)`);
    assert.equal(content.includes("\u2014"), false, `${rel} must not contain em dashes`);
  }
});

test("review regressions: remote-held login suppression, active peer-pull handoff, holder dedupe, authorized release, and matrix sub-headers", async () => {
  const { credentialBlocked, loginOffered, stateChip } = await loadMod("domain.js");
  const { liveHoldersMap } = await loadMod("assign-logic.js");
  const { renderFleetStrip } = await loadMod("fleet-strip.js");
  const { renderLedgerGrid } = await loadMod("ledger-grid.js");
  const { resolveMatrixCell } = await loadMod("matrix-cells.js");
  const makeTarget = (side, state, canSwitch, canRelease) => ({
    machineId: "laptop",
    machineLabel: "Laptop",
    side,
    state,
    canSwitch,
    canRelease,
    reason: null,
  });
  const makeHolder = (machineId, machineLabel, side, isLocal) => ({
    machineId,
    machineLabel,
    side,
    isLocal,
    online: true,
  });

  const remoteHeld = makeAccount("remote-only@example.com", {
    hasCredentials: false,
    holders: [makeHolder("laptop", "Laptop", "windows", false)],
    activeHolders: ["Laptop \u00b7 Win"],
    parkedSessionCount: 0,
    canSwitchHere: false,
    offeredTo: [],
    remoteTargets: [
      makeTarget("windows", "active", false, false),
      makeTarget("wsl", "needs-session", false, false),
    ],
  });
  assert.equal(loginOffered(remoteHeld, NOW), false);
  assert.equal(stateChip(remoteHeld, NOW), null);
  assert.equal(credentialBlocked(remoteHeld, NOW), false);

  const liveWithPeerPull = makeAccount("live-pull@example.com", {
    isLive: true,
    hasCredentials: true,
    parkedSessionCount: 0,
    peerPullAvailableFrom: "Laptop",
    offeredTo: ["wsl"],
    holders: [
      makeHolder("desktop", "Desktop", "windows", true),
      makeHolder("laptop", "Laptop", "wsl", false),
    ],
    activeHolders: ["Windows", "Laptop \u00b7 WSL"],
    remoteTargets: [
      makeTarget("windows", "local", true, false),
      makeTarget("wsl", "active", false, false),
    ],
  });
  assert.deepEqual(
    liveHoldersMap([liveWithPeerPull], [], { localSide: "windows" })["live-pull@example.com"],
    ["Win", "Laptop \u00b7 WSL"],
  );

  const sides = [{ side: "wsl", online: true, liveAccount: null }];
  const remoteSides = [
    { side: "windows", online: true, liveAccount: "REMOTE-ONLY@EXAMPLE.COM", canRelease: false },
    { side: "wsl", online: true, liveAccount: "LIVE-PULL@EXAMPLE.COM", canRelease: true },
  ];
  const dashboard = makeFleetDashboard([remoteHeld, liveWithPeerPull], {
    remotePeers: [
      {
        machineId: "laptop",
        label: "Laptop",
        online: true,
        paused: false,
        canRemoteSwitch: true,
        sides: remoteSides,
      },
    ],
  });

  const api = { isBusy: () => false, showToast: () => {} };
  const wslLane = {
    isLocal: true,
    isNative: false,
    machineId: "desktop",
    machineLabel: "Desktop",
    side: "wsl",
    label: "WSL",
    online: true,
    sideObj: sides[0],
  };
  const localWslCell = resolveMatrixCell(
    liveWithPeerPull,
    wslLane,
    dashboard,
    dashboard.accounts,
    api,
  );
  assert.equal(localWslCell.state, "handoff");
  assert.equal(localWslCell.prefix, "handoff");

  await withFakeDom(async () => {
    const strip = renderFleetStrip({
      dashboard,
      sides,
      state: { showRemotePeersInRail: true, showPaceTick: true },
      api,
      onInspect: () => {},
    });
    const laptopWslChip = strip.findAll(
      (n) => n.dataset.machine === "laptop" && n.dataset.side === "wsl",
    )[0];
    assert.ok(laptopWslChip);
    assert.equal(laptopWslChip.findAll((n) => n.className.includes("lane-release-btn")).length, 0);
    assert.match(laptopWslChip.collectText(), /70% live-pull/);

    const grid = renderLedgerGrid({
      items: dashboard.accounts.map((account) => ({ account, hidden: false })),
      dashboard,
      sides,
      state: { page: 1, pageSize: "all", sort: "burn", showHolder: true, showRemoteHolders: true },
      api,
      onStateChange: () => {},
      onInspect: () => {},
    });
    assert.deepEqual(
      grid.findAll((n) => n.className === "matrix-side-label").map((n) => n.textContent),
      ["Win", "WSL", "Win", "WSL"],
    );
    assert.deepEqual(
      grid.findAll((n) => n.className === "head-mobile").map((n) => n.textContent),
      ["7d", "Sides"],
    );
    const remoteRow = grid.findAll((n) => n.dataset.email === "remote-only@example.com")[0];
    assert.equal(remoteRow.findAll((n) => n.className.includes("fix")).length, 0);
    assert.equal(remoteRow.findAll((n) => n.className.includes("needs-login")).length, 0);
  });
});
