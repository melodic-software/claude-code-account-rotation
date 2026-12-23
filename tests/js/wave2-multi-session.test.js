const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");
const { pathToFileURL } = require("node:url");

const WWWROOT = path.resolve(__dirname, "../../src/ClaudeCodeAccountRotation.App/wwwroot");

const {
  multiActiveBadge,
  canOfferSessionLoginForSide,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

function createFakeElement(tag) {
  const node = {
    tagName: tag.toUpperCase(),
    className: "",
    id: "",
    textContent: "",
    title: "",
    type: "",
    disabled: false,
    hidden: false,
    dataset: {},
    style: {},
    attributes: {},
    children: [],
    listeners: {},
    parentNode: null,
    appendChild(child) {
      child.parentNode = this;
      this.children.push(child);
      return child;
    },
    replaceChildren(...nodes) {
      this.children = [];
      for (const item of nodes) {
        this.appendChild(item);
      }
    },
    setAttribute(name, value) {
      this.attributes[name] = String(value);
      if (name === "class") {
        this.className = String(value);
      }
    },
    getAttribute(name) {
      return this.attributes[name] ?? null;
    },
    addEventListener(type, handler) {
      if (!this.listeners[type]) {
        this.listeners[type] = [];
      }
      this.listeners[type].push(handler);
    },
    click() {
      for (const handler of this.listeners.click || []) {
        handler({ stopPropagation() {}, preventDefault() {}, target: this });
      }
    },
    focus() {},
    closest() {
      return null;
    },
  };
  return node;
}

function findAll(root, predicate, acc = []) {
  if (!root || typeof root !== "object") {
    return acc;
  }
  if (predicate(root)) {
    acc.push(root);
  }
  for (const child of root.children || []) {
    findAll(child, predicate, acc);
  }
  return acc;
}

function textOf(node) {
  if (!node) {
    return "";
  }
  if (node.nodeType === 3) {
    return node.textContent || "";
  }
  const own = node.textContent || "";
  const nested = (node.children || []).map(textOf).join(" ");
  return `${own} ${nested}`.trim();
}

function withFakeDom(fn) {
  const previousDocument = globalThis.document;
  globalThis.document = {
    createElement: createFakeElement,
    createElementNS: (_ns, tag) => createFakeElement(tag),
    createTextNode: (text) => ({ nodeType: 3, textContent: String(text), children: [] }),
    body: createFakeElement("body"),
  };
  return Promise.resolve()
    .then(fn)
    .finally(() => {
      globalThis.document = previousDocument;
    });
}

function makeAccount(overrides = {}) {
  return {
    email: "alice@example.com",
    isLive: true,
    hasCredentials: true,
    standing: "usable",
    canSwitchHere: false,
    offeredTo: [],
    heldAway: false,
    sessionFamilyCount: 1,
    parkedSessionCount: 0,
    activeHolders: ["Win"],
    isMultiActive: false,
    sessionFamilies: [{ id: "default", state: "active", heldBy: "Win" }],
    refresh: { state: "read" },
    roster: { alias: "Alice", notes: null, paused: false, ciRoles: [] },
    usage: {
      source: "refresh",
      capturedAt: "2026-12-20T11:55:00Z",
      limits: [
        {
          kind: "session",
          label: "5-hour",
          percent: 20,
          known: true,
          windowReset: false,
          resetsAt: "2026-12-20T15:00:00Z",
        },
        {
          kind: "weekly_all",
          label: "7-day",
          percent: 30,
          known: true,
          windowReset: false,
          resetsAt: "2026-12-23T12:00:00Z",
        },
      ],
    },
    ...overrides,
  };
}

test("multiActiveBadge and canOfferSessionLoginForSide compute shared-burn copy and offer gating", () => {
  assert.equal(multiActiveBadge(makeAccount()), null);

  const shared = multiActiveBadge(
    makeAccount({
      isMultiActive: true,
      activeHolders: ["Win", "WSL"],
    }),
  );
  assert.deepEqual(shared, {
    text: "2x active",
    title: "Active on Win and WSL; both share this account's quota",
  });

  assert.equal(canOfferSessionLoginForSide(makeAccount(), true), true);
  assert.equal(canOfferSessionLoginForSide(makeAccount(), false), false);
  assert.equal(canOfferSessionLoginForSide(makeAccount({ parkedSessionCount: 1 }), true), false);
  assert.equal(canOfferSessionLoginForSide(makeAccount({ sessionFamilyCount: 8 }), true), false);
  assert.equal(
    canOfferSessionLoginForSide(
      makeAccount({ sessionFamilies: [{ id: "default", state: "transit", heldBy: "WSL" }] }),
      true,
    ),
    false,
  );
});

test("ledger-grid lights up both Win and WSL toggles for multi-active accounts and triggers session login when no parked family remains", async () => {
  await withFakeDom(async () => {
    const { renderLedgerGrid } = await import(
      pathToFileURL(path.join(WWWROOT, "modules/ledger-grid.js")).href
    );
    const calls = [];
    const api = {
      isBusy: () => false,
      switchTo: (email) => calls.push(["switchTo", email]),
      switchSide: (side, email) => calls.push(["switchSide", side, email]),
      startSessionLogin: (email) => calls.push(["startSessionLogin", email]),
    };

    const dualActive = makeAccount({
      email: "dual@example.com",
      isLive: true,
      sessionFamilyCount: 2,
      parkedSessionCount: 0,
      activeHolders: ["Win", "WSL"],
      isMultiActive: true,
      sessionFamilies: [
        { id: "default", state: "active", heldBy: "Win" },
        { id: "s2", state: "active", heldBy: "WSL" },
      ],
    });
    const needsSession = makeAccount({
      email: "single@example.com",
      isLive: true,
      offeredTo: [],
      sessionFamilyCount: 1,
      parkedSessionCount: 0,
      activeHolders: ["Win"],
      isMultiActive: false,
    });
    const hasFreeSession = makeAccount({
      email: "ready@example.com",
      isLive: true,
      offeredTo: ["wsl"],
      sessionFamilyCount: 2,
      parkedSessionCount: 1,
      activeHolders: ["Win"],
      isMultiActive: false,
    });

    const sides = [{ side: "wsl", online: true, liveAccount: "dual@example.com" }];
    const dashboard = {
      capturedAt: "2026-12-20T12:00:00Z",
      machineLabel: "Desktop",
      localSide: "windows",
      accounts: [dualActive, needsSession, hasFreeSession],
      alerts: [],
      alertThresholds: [],
    };
    const state = {
      page: 1,
      pageSize: "all",
      sort: "burn",
      group: false,
      showHolder: true,
      showRoles: false,
      showPaceTick: false,
      inspector: null,
    };
    const grid = renderLedgerGrid({
      items: dashboard.accounts.map((account) => ({ account, hidden: false })),
      dashboard,
      sides,
      state,
      api,
      onStateChange: () => {},
      onInspect: () => {},
    });

    const rows = findAll(grid, (node) => node.className.includes("ledger-row"));
    assert.equal(rows.length, 3);

    const dualSegs = findAll(rows[0], (node) => node.className.includes("seg-opt"));
    assert.equal(dualSegs.length, 2);
    assert.ok(dualSegs[0].className.includes("active"));
    assert.ok(dualSegs[1].className.includes("active"));
    const holderBadges = findAll(rows[0], (node) => node.className.includes("badge live"));
    assert.equal(holderBadges.length, 2);
    assert.equal(holderBadges[0].textContent, "D:Win");
    assert.equal(holderBadges[1].textContent, "D:WSL");
    assert.equal(
      holderBadges[0].title,
      "Shared quota burn across Desktop \u00b7 Win and Desktop \u00b7 WSL",
    );
    assert.equal(
      holderBadges[1].title,
      "Shared quota burn across Desktop \u00b7 Win and Desktop \u00b7 WSL",
    );

    const singleWslBtn = findAll(rows[1], (node) => node.className.includes("seg-opt"))[1];
    assert.equal(singleWslBtn.disabled, false);
    assert.ok(singleWslBtn.className.includes("needs-session"));
    singleWslBtn.click();

    const readyWslBtn = findAll(rows[2], (node) => node.className.includes("seg-opt"))[1];
    assert.equal(readyWslBtn.disabled, false);
    readyWslBtn.click();

    assert.deepEqual(calls, [
      ["startSessionLogin", "single@example.com"],
      ["switchSide", "wsl", "ready@example.com"],
    ]);
  });
});

test("drawer-sessions lists session families, adds sessions, and removes idle extra parked families", async () => {
  await withFakeDom(async () => {
    const { buildSessionsSection } = await import(
      pathToFileURL(path.join(WWWROOT, "modules/drawer-sessions.js")).href
    );
    const { buildLoginCodePanel } = await import(
      pathToFileURL(path.join(WWWROOT, "modules/drawer-secrets.js")).href
    );

    const calls = [];
    const api = {
      isBusy: () => false,
      startSessionLogin: (email, cb) => {
        calls.push(["startSessionLogin", email]);
        cb({ id: "sess-1", sessionFamily: "s3", signInUrl: "https://example.com/oauth/authorize" });
      },
      removeSessionFamily: (email, id) => calls.push(["removeSessionFamily", email, id]),
    };

    const account = makeAccount({
      sessionFamilyCount: 3,
      parkedSessionCount: 1,
      activeHolders: ["Win", "WSL"],
      isMultiActive: true,
      sessionFamilies: [
        { id: "default", state: "active", heldBy: "Win" },
        { id: "s2", state: "active", heldBy: "WSL" },
        { id: "s3", state: "parked", heldBy: null },
      ],
    });
    const opened = [];
    const section = buildSessionsSection(account, { banner: null }, api, (email, session) =>
      opened.push([email, session.sessionFamily]),
    );

    const rows = findAll(section, (node) => node.className === "session-family-row");
    assert.equal(rows.length, 3);

    const removeButtons = findAll(
      section,
      (node) => node.tagName === "BUTTON" && textOf(node).includes("Remove"),
    );
    assert.equal(removeButtons.length, 1);
    removeButtons[0].click();

    const addButtons = findAll(
      section,
      (node) => node.tagName === "BUTTON" && textOf(node).includes("Add token family"),
    );
    assert.equal(addButtons.length, 1);
    addButtons[0].click();

    assert.deepEqual(calls, [
      ["removeSessionFamily", "alice@example.com", "s3"],
      ["startSessionLogin", "alice@example.com"],
    ]);
    assert.deepEqual(opened, [["alice@example.com", "s3"]]);

    const panel = buildLoginCodePanel(
      "alice@example.com",
      { id: "sess-1", sessionFamily: "s3", signInUrl: "https://example.com/oauth/authorize" },
      api,
      () => {},
    );
    const heading = findAll(panel, (node) => node.className === "subpanel-title")[0];
    assert.equal(heading.textContent, "Adding token family s3 for alice@example.com");
  });
});
