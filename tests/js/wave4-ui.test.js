const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { pathToFileURL } = require("node:url");

const WWWROOT = path.resolve(__dirname, "../../src/ClaudeCodeAccountRotation.App/wwwroot");

const {
  VIEW_KEY_V1,
  VIEW_KEY_V2,
  DEFAULT_VIEW_V2,
  parseViewV2,
  migrateV1ToV2,
  readViewV2,
  writeViewV2,
  createStore,
  elapsedWeekPercent,
  isBurnNow,
  paginateItems,
  matchesLocation,
  matchesSearch,
  liveHoldersMap,
  smartFillAssignments,
  assignableRoles,
  extraUsageStatus,
  oldCredentialLine,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

const NOW = Date.parse("2026-12-20T12:00:00Z");

function makeAccount(email, overrides = {}) {
  return {
    email,
    isLive: false,
    standing: "usable",
    canSwitchHere: true,
    offeredTo: ["wsl"],
    hasCredentials: true,
    refresh: { state: "read" },
    roster: {
      alias: null,
      notes: null,
      paused: false,
      ciRoles: [],
      ciTokenStoredOn: "2026-11-01",
      consoleApiKeySetOn: "2026-11-01",
    },
    usage: {
      source: "refresh",
      capturedAt: new Date(NOW - 5 * 60000).toISOString(),
      limits: [
        {
          kind: "session",
          label: "5-hour",
          percent: 10,
          known: true,
          windowReset: false,
          resetsAt: new Date(NOW + 3 * 3600000).toISOString(),
        },
        {
          kind: "weekly_all",
          label: "7-day",
          percent: 25,
          known: true,
          windowReset: false,
          resetsAt: new Date(NOW + 36 * 3600000).toISOString(),
        },
      ],
    },
    ...overrides,
  };
}

function walkFiles(dir) {
  const results = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      results.push(...walkFiles(full));
    } else {
      results.push(full);
    }
  }
  return results;
}

test("ccar.view.v2 validates all fields, rejects unknown values, and drops foreign keys", () => {
  assert.deepEqual(parseViewV2(null), DEFAULT_VIEW_V2);
  assert.deepEqual(parseViewV2("{broken"), DEFAULT_VIEW_V2);
  assert.deepEqual(
    parseViewV2(
      JSON.stringify({
        shell: "topbar",
        theme: "dark",
        page: 3,
        pageSize: 13,
        sort: "left",
        statusFilter: "attention",
        locationFilter: "ci",
        machineFilter: "laptop-01",
        showHolder: false,
        showRemoteHolders: false,
        showRemotePeersInRail: false,
        showRoles: false,
        showPaceTick: false,
        assignGuard: false,
        group: false,
        tab: "assign",
        leakedSecret: "nope",
      }),
    ),
    {
      shell: "topbar",
      theme: "dark",
      page: 3,
      pageSize: 13,
      sort: "left",
      statusFilter: "attention",
      locationFilter: "ci",
      machineFilter: "laptop-01",
      showHolder: false,
      showRemoteHolders: false,
      showRemotePeersInRail: false,
      showRoles: false,
      showPaceTick: false,
      assignGuard: false,
      group: false,
      tab: "assign",
    },
  );
  assert.equal(parseViewV2(JSON.stringify({ pageSize: "all" })).pageSize, "all");
  assert.equal(parseViewV2(JSON.stringify({ pageSize: 99 })).pageSize, "all");
  assert.equal(parseViewV2(JSON.stringify({ page: 0 })).page, 1);
  assert.equal(parseViewV2(JSON.stringify({ shell: "floating" })).shell, "sidebar");
});

test("readViewV2 migrates legacy ccar.view.v1 preferences when v2 is absent and prefers v2 once written", () => {
  const backing = new Map();
  backing.set(
    VIEW_KEY_V1,
    JSON.stringify({
      order: "reset7",
      group: false,
      show: "usable",
      density: "detailed",
      theme: "dark",
    }),
  );
  const storage = {
    getItem: (k) => (backing.has(k) ? backing.get(k) : null),
    setItem: (k, v) => backing.set(k, v),
  };

  const migrated = readViewV2(storage);
  assert.equal(migrated.sort, "reset7");
  assert.equal(migrated.group, false);
  assert.equal(migrated.statusFilter, "usable");
  assert.equal(migrated.theme, "dark");
  assert.equal(migrated.pageSize, 5);
  assert.equal(migrated.shell, "sidebar");

  assert.equal(writeViewV2(storage, { ...migrated, shell: "topbar", pageSize: 13 }), true);
  assert.ok(backing.has(VIEW_KEY_V2));
  const reloaded = readViewV2(storage);
  assert.equal(reloaded.shell, "topbar");
  assert.equal(reloaded.pageSize, 13);

  const direct = migrateV1ToV2(JSON.stringify({ order: "name", density: "compact" }));
  assert.equal(direct.sort, "name");
  assert.equal(direct.pageSize, "all");
});

test("createStore notifies subscribers and persists view keys while keeping ephemeral search unpersisted", () => {
  const writes = [];
  const storage = {
    getItem: () => null,
    setItem: (k, v) => writes.push([k, JSON.parse(v)]),
  };
  const store = createStore(storage);
  const seen = [];
  const unsubscribe = store.subscribe((next) => seen.push(next.tab));

  store.setState({ search: "alpha" });
  assert.equal(writes.length, 0);
  assert.equal(store.getState().search, "alpha");

  store.setState({ tab: "fleet", shell: "topbar" });
  assert.equal(writes.length, 1);
  assert.equal(writes[0][0], VIEW_KEY_V2);
  assert.equal(writes[0][1].tab, "fleet");
  assert.equal(writes[0][1].shell, "topbar");
  assert.deepEqual(seen, ["burn", "fleet"]);

  unsubscribe();
  store.setState({ tab: "accounts" });
  assert.equal(seen.length, 2);
});

test("paginateItems slices pages for 5, 8, 13, and all while clamping out-of-range pages", () => {
  const rows = Array.from({ length: 14 }, (_, idx) => ({ id: idx + 1 }));
  const p1 = paginateItems(rows, 1, 5);
  assert.equal(p1.totalPages, 3);
  assert.equal(p1.start, 1);
  assert.equal(p1.end, 5);
  assert.equal(p1.slice.length, 5);

  const p3 = paginateItems(rows, 99, 5);
  assert.equal(p3.page, 3);
  assert.equal(p3.start, 11);
  assert.equal(p3.end, 14);
  assert.equal(p3.slice.length, 4);

  const pAll = paginateItems(rows, 2, "all");
  assert.equal(pAll.page, 1);
  assert.equal(pAll.totalPages, 1);
  assert.equal(pAll.slice.length, 14);

  const empty = paginateItems([], 1, 8);
  assert.equal(empty.start, 0);
  assert.equal(empty.end, 0);
  assert.equal(empty.totalPages, 1);
});

test("elapsedWeekPercent and isBurnNow identify expiring unused weekly headroom", () => {
  const halfWeek = new Date(NOW + 3.5 * 24 * 3600000).toISOString();
  assert.equal(elapsedWeekPercent(halfWeek, NOW), 50);
  assert.equal(elapsedWeekPercent(null, NOW), null);
  assert.equal(elapsedWeekPercent(new Date(NOW - 1000).toISOString(), NOW), null);

  const expiring = makeAccount("burn@example.com");
  assert.equal(isBurnNow(expiring, NOW), true);

  const alreadyUsed = makeAccount("full@example.com");
  alreadyUsed.usage.limits[1].percent = 90;
  assert.equal(isBurnNow(alreadyUsed, NOW), false);

  const freshWeek = makeAccount("fresh@example.com");
  freshWeek.usage.limits[1].resetsAt = new Date(NOW + 6 * 24 * 3600000).toISOString();
  freshWeek.usage.limits[1].percent = 10;
  assert.equal(isBurnNow(freshWeek, NOW), false);
});

test("location and search filters match live, parked, CI, aliases, notes, and role names", () => {
  const live = makeAccount("live@example.com", {
    isLive: true,
    roster: { alias: "Primary Desk", notes: "daily driver", ciRoles: [] },
  });
  const parked = makeAccount("parked@example.com", {
    roster: {
      alias: "Nightly",
      ciTokenStoredOn: "2026-10-01",
      ciRoles: [{ name: "REVIEWS", tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN" }],
    },
  });
  const plain = makeAccount("plain@example.com", {
    roster: { ciRoles: [], ciTokenStoredOn: null },
  });

  assert.equal(matchesLocation(live, "live"), true);
  assert.equal(matchesLocation(live, "parked"), false);
  assert.equal(matchesLocation(parked, "parked"), true);
  assert.equal(matchesLocation(parked, "ci"), true);
  assert.equal(matchesLocation(plain, "ci"), false);

  assert.equal(matchesSearch(live, "daily driver"), true);
  assert.equal(matchesSearch(parked, "reviews"), true);
  assert.equal(matchesSearch(live, "nonexistent"), false);
});

test("liveHoldersMap and smartFillAssignments detect overlap and guard live holders", () => {
  const winLive = makeAccount("win@example.com", { isLive: true });
  const wslLive = makeAccount("wsl@example.com");
  const spareHigh = makeAccount("spare-a@example.com");
  spareHigh.usage.limits[1].percent = 10;
  const spareLow = makeAccount("spare-b@example.com");
  spareLow.usage.limits[1].percent = 65;

  const accounts = [winLive, wslLive, spareHigh, spareLow];
  const sides = [{ side: "wsl", online: true, liveAccount: "wsl@example.com" }];

  assert.deepEqual(liveHoldersMap(accounts, sides), {
    "win@example.com": ["Win"],
    "wsl@example.com": ["WSL"],
  });

  const sharedLiveSides = [{ side: "wsl", online: true, liveAccount: "win@example.com" }];
  assert.deepEqual(liveHoldersMap([winLive], sharedLiveSides), {
    "win@example.com": ["Win", "WSL"],
  });

  const catalog = {
    configured: true,
    roles: [
      {
        prefix: "REVIEWS",
        organization: "octo",
        tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
        keySecret: null,
        keyed: false,
      },
      {
        prefix: "INTAKE",
        organization: "octo",
        tokenSecret: "INTAKE_CLAUDE_CODE_OAUTH_TOKEN",
        keySecret: "INTAKE_CLAUDE_API_KEY",
        keyed: true,
      },
    ],
  };
  const roles = assignableRoles(accounts, null, catalog);

  const guarded = smartFillAssignments(accounts, roles, sides, true);
  assert.deepEqual(guarded, ["spare-a@example.com", "spare-b@example.com"]);

  const unguarded = smartFillAssignments([winLive], roles, sides, false);
  assert.deepEqual(unguarded, ["win@example.com", "win@example.com"]);
});

test("all rendered UI text modules enforce zero em dashes, zero emojis, zero wire slot words, and <= 1000 line files", () => {
  const files = walkFiles(WWWROOT).filter((file) => /\.(js|css|html)$/.test(file));
  assert.ok(files.length >= 12, "expected modular wwwroot assets");

  const forbiddenSlotWords = ["held-here", "held-elsewhere", "in-transit", "never-logged-in"];
  const emojiPattern = /\p{Extended_Pictographic}/u;

  for (const file of files) {
    const content = fs.readFileSync(file, "utf8");
    const rel = path.relative(WWWROOT, file);
    const lines = content.split("\n").length;
    assert.ok(lines <= 1000, `${rel} has ${lines} lines (max 1000)`);
    assert.equal(content.includes("\u2014"), false, `${rel} contains an em dash`);
    assert.equal(content.includes("\\u2014"), false, `${rel} contains an escaped em dash`);
    assert.equal(emojiPattern.test(content), false, `${rel} contains an emoji`);
    if (file.endsWith(".js")) {
      for (const word of forbiddenSlotWords) {
        assert.equal(content.includes(word), false, `${rel} contains forbidden slot word ${word}`);
      }
    }
  }

  const extraOn = extraUsageStatus({ usage: { credits: { enabled: true } } });
  assert.equal(extraOn.text.includes("\u2014"), false);
  const staleCred = oldCredentialLine({
    path: "recovery/stale/a.json",
    area: "recovery-stale",
    ageSeconds: 3600,
    sizeBytes: 512,
  });
  assert.equal(staleCred.includes("\u2014"), false);

  const html = fs.readFileSync(path.join(WWWROOT, "index.html"), "utf8");
  assert.ok(html.includes('<script src="/app.js"></script>'));
  assert.ok(html.includes('<meta name="ccar-instance-token" content="">'));
  assert.equal(/<style[\s>]/i.test(html), false, "index.html must not contain inline style tags");
  assert.equal(/\son[a-z]+\s*=/i.test(html), false, "index.html must not contain inline handlers");
});

test("all ES modules in wwwroot/modules load cleanly via dynamic import", async () => {
  const mods = [
    "icons.js",
    "store.js",
    "format.js",
    "domain.js",
    "assign-logic.js",
    "roles.js",
    "dom.js",
    "fleet-api.js",
    "fleet-domain.js",
    "fleet-rail.js",
    "fleet-strip.js",
    "matrix-cells.js",
    "ledger-grid.js",
    "drawer-secrets.js",
    "inspector-drawer.js",
    "boot.js",
    "views/burn-view.js",
    "views/assign-view.js",
    "views/fleet-peers.js",
    "views/fleet-view.js",
    "views/accounts-view.js",
  ];
  for (const mod of mods) {
    const loaded = await import(pathToFileURL(path.join(WWWROOT, "modules", mod)).href);
    assert.ok(Object.keys(loaded).length > 0, `module ${mod} must export symbols`);
  }
});

function matchesSimpleSelector(node, selector) {
  const focusMatch = /^\[data-focus-key="([^"]+)"\]$/.exec(selector);
  if (focusMatch) {
    return (
      node.dataset?.focusKey === focusMatch[1] ||
      node.attributes?.["data-focus-key"] === focusMatch[1]
    );
  }
  if (selector === "details.settings-flyout[open]") {
    return (
      node.tagName === "DETAILS" &&
      String(node.className || "").includes("settings-flyout") &&
      Boolean(node.open)
    );
  }
  if (selector === "details.drawer-accordion[open]") {
    return (
      node.tagName === "DETAILS" &&
      String(node.className || "").includes("drawer-accordion") &&
      Boolean(node.open)
    );
  }
  if (selector === "#view-root .loading") {
    return String(node.className || "").includes("loading");
  }
  const metaMatch = /^meta\[name="([^"]+)"\]$/.exec(selector);
  if (metaMatch) {
    return node.tagName === "META" && node.attributes?.name === metaMatch[1];
  }
  return false;
}

function createFakeDom() {
  let activeElement = null;
  const elementsById = {};
  const docListeners = {};

  class FakeNode {
    constructor(tagName) {
      this.tagName = tagName;
      this.parentNode = null;
      this.children = [];
      this.attributes = {};
      this.dataset = {};
      this.style = {};
      this.className = "";
      this.textContent = "";
      this.hidden = false;
      this.disabled = false;
      this.open = false;
      this.value = "";
      this.checked = false;
      this.selectionStart = null;
      this.selectionEnd = null;
      this.selectionDirection = "none";
      this.listeners = {};
      this._id = "";
      this.classList = {
        toggle: () => {},
        contains: () => false,
      };
    }
    get id() {
      return this._id;
    }
    set id(val) {
      this._id = String(val || "");
      if (this._id) {
        elementsById[this._id] = this;
      }
    }
    get firstChild() {
      return this.children[0] || null;
    }
    appendChild(child) {
      if (child && typeof child === "object") {
        child.parentNode = this;
        if (this.tagName === "SELECT" && child.tagName === "OPTION" && !this.children.length) {
          this.value = child.value;
        }
      }
      this.children.push(child);
      return child;
    }
    insertBefore(child) {
      if (child && typeof child === "object") {
        child.parentNode = this;
      }
      this.children.unshift(child);
      return child;
    }
    replaceChildren(...nodes) {
      for (const old of this.children) {
        if (old && typeof old === "object") {
          old.parentNode = null;
        }
      }
      this.children = nodes;
      for (const node of nodes) {
        if (node && typeof node === "object") {
          node.parentNode = this;
        }
      }
      if (activeElement && !fakeDocument.body.contains(activeElement)) {
        activeElement = null;
      }
    }
    remove() {
      if (this.parentNode) {
        this.parentNode.children = this.parentNode.children.filter((c) => c !== this);
        this.parentNode = null;
      }
    }
    replaceWith(next) {
      if (!this.parentNode) {
        return;
      }
      const idx = this.parentNode.children.indexOf(this);
      if (idx >= 0) {
        this.parentNode.children[idx] = next;
        if (next && typeof next === "object") {
          next.parentNode = this.parentNode;
        }
        this.parentNode = null;
      }
    }
    contains(target) {
      if (!target) {
        return false;
      }
      if (target === this) {
        return true;
      }
      for (const child of this.children) {
        if (typeof child.contains === "function" && child.contains(target)) {
          return true;
        }
      }
      return false;
    }
    setAttribute(k, v) {
      this.attributes[k] = String(v);
      if (k === "id") {
        this.id = v;
      }
    }
    getAttribute(k) {
      return this.attributes[k] ?? null;
    }
    removeAttribute(k) {
      delete this.attributes[k];
    }
    toggleAttribute(k, force) {
      if (force) {
        this.attributes[k] = "";
      } else {
        delete this.attributes[k];
      }
    }
    addEventListener(type, fn) {
      this.listeners[type] = this.listeners[type] || [];
      this.listeners[type].push(fn);
    }
    dispatch(type, event = {}) {
      for (const fn of this.listeners[type] || []) {
        fn(event);
      }
    }
    querySelector(selector) {
      return this.findAll((node) => matchesSimpleSelector(node, selector))[0] || null;
    }
    querySelectorAll(selector) {
      return this.findAll((node) => matchesSimpleSelector(node, selector));
    }
    focus() {
      activeElement = this;
    }
    blur() {
      if (activeElement === this) {
        activeElement = null;
      }
    }
    select() {
      this.selectionStart = 0;
      this.selectionEnd = this.value.length;
    }
    setSelectionRange(start, end, direction = "none") {
      this.selectionStart = start;
      this.selectionEnd = end;
      this.selectionDirection = direction;
    }
    collectText() {
      const parts = [];
      if (this.textContent) {
        parts.push(this.textContent);
      }
      for (const child of this.children) {
        if (typeof child.collectText === "function") {
          parts.push(child.collectText());
        } else if (child.textContent) {
          parts.push(child.textContent);
        }
      }
      return parts.join(" ");
    }
    findAll(pred) {
      const out = [];
      if (pred(this)) {
        out.push(this);
      }
      for (const child of this.children) {
        if (typeof child.findAll === "function") {
          out.push(...child.findAll(pred));
        }
      }
      return out;
    }
  }

  const documentElement = new FakeNode("HTML");
  const head = new FakeNode("HEAD");
  const body = new FakeNode("BODY");
  documentElement.appendChild(head);
  documentElement.appendChild(body);

  const fakeDocument = {
    documentElement,
    head,
    body,
    get activeElement() {
      return activeElement;
    },
    set activeElement(node) {
      activeElement = node;
    },
    createElement: (tag) => new FakeNode(tag.toUpperCase()),
    createElementNS: (_ns, tag) => new FakeNode(tag.toLowerCase()),
    createTextNode: (text) => ({ textContent: String(text) }),
    getElementById: (id) => elementsById[id] || null,
    querySelector: (selector) => documentElement.querySelector(selector),
    querySelectorAll: (selector) => documentElement.querySelectorAll(selector),
    addEventListener: (type, fn) => {
      docListeners[type] = docListeners[type] || [];
      docListeners[type].push(fn);
    },
    dispatch: (type, event) => {
      for (const fn of docListeners[type] || []) {
        fn(event);
      }
    },
  };
  return { FakeNode, fakeDocument };
}

function makeStubApi(overrides = {}) {
  let hooks = null;
  const toasts = [];
  const api = {
    isBusy: () => false,
    getLastRoleCheck: () => null,
    getProfiles: () => [],
    showToast: (text, kind) => toasts.push({ text, kind }),
    switchTo: () => {},
    switchSide: () => {},
    releaseSide: () => {},
    startSide: () => {},
    startLogin: () => {},
    loginFromSide: () => {},
    adopt: () => {},
    refreshAll: () => {},
    refreshAccount: () => {},
    openAccountPage: () => {},
    setPaused: () => {},
    removeAccount: () => {},
    clearApiKey: () => {},
    clearCiTokenValue: () => {},
    stopService: () => {},
    checkApiKey: () => {},
    mutate: () => Promise.resolve(),
    send: () => Promise.resolve({ ok: true, body: {} }),
    refresh: () => Promise.resolve(),
    setHooks: (nextHooks) => {
      hooks = nextHooks;
    },
    getHooks: () => hooks,
    toasts,
    ...overrides,
  };
  return api;
}

function mountShellDom(fakeDocument) {
  const shell = fakeDocument.createElement("div");
  shell.id = "app-shell";
  shell.hidden = true;
  const primaryNav = fakeDocument.createElement("aside");
  primaryNav.id = "primary-nav";
  const banner = fakeDocument.createElement("div");
  banner.id = "banner";
  const viewStatus = fakeDocument.createElement("p");
  viewStatus.id = "view-status";
  const viewRoot = fakeDocument.createElement("main");
  viewRoot.id = "view-root";
  const loading = fakeDocument.createElement("p");
  loading.className = "loading";
  loading.textContent = "Loading accounts...";
  viewRoot.appendChild(loading);
  const bottomTabs = fakeDocument.createElement("nav");
  bottomTabs.id = "bottom-tabs";
  shell.appendChild(primaryNav);
  shell.appendChild(banner);
  shell.appendChild(viewStatus);
  shell.appendChild(viewRoot);
  shell.appendChild(bottomTabs);
  const inspectorHost = fakeDocument.createElement("div");
  inspectorHost.id = "inspector-host";
  inspectorHost.hidden = true;
  const toast = fakeDocument.createElement("div");
  toast.id = "toast";
  toast.hidden = true;
  fakeDocument.body.appendChild(shell);
  fakeDocument.body.appendChild(inspectorHost);
  fakeDocument.body.appendChild(toast);
  return { shell, primaryNav, banner, viewStatus, viewRoot, bottomTabs, inspectorHost, toast };
}

function makeSampleDashboard(accounts) {
  return {
    capturedAt: new Date(NOW).toISOString(),
    version: "2.0.0",
    accounts,
    alerts: [],
    warnings: [],
    setup: null,
    banner: null,
    refresh: { inProgress: false, summary: "All up to date" },
    alertThresholds: [80, 90],
    laneCatalog: {
      configured: true,
      organization: "octo",
      roles: [
        {
          prefix: "REVIEWS",
          organization: "octo",
          tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
          keySecret: null,
          keyed: false,
        },
      ],
    },
  };
}

test("all 4 views and inspector drawer render cleanly with sentence-case copy, versionDrift badge, and Escape close", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    const [
      { renderBurnView },
      { createAssignView },
      { renderFleetView },
      { createAccountsView },
      { createInspectorDrawer },
    ] = await Promise.all([
      import(pathToFileURL(path.join(WWWROOT, "modules/views/burn-view.js")).href),
      import(pathToFileURL(path.join(WWWROOT, "modules/views/assign-view.js")).href),
      import(pathToFileURL(path.join(WWWROOT, "modules/views/fleet-view.js")).href),
      import(pathToFileURL(path.join(WWWROOT, "modules/views/accounts-view.js")).href),
      import(pathToFileURL(path.join(WWWROOT, "modules/inspector-drawer.js")).href),
    ]);

    const accounts = [
      makeAccount("alpha@example.com", {
        isLive: true,
        roster: { alias: "Alpha", ciRoles: [], ciTokenStoredOn: "2026-11-01" },
      }),
      makeAccount("beta@example.com", {
        roster: { alias: "Beta", ciRoles: [], ciTokenStoredOn: "2026-11-01" },
      }),
    ];
    accounts[0].usage.limits.push(
      {
        kind: "weekly_scoped",
        label: "Sonnet weekly",
        known: true,
        utilization: 20,
        resetsAt: new Date(NOW + 2 * 86400e3).toISOString(),
      },
      {
        kind: "weekly_scoped",
        label: "Opus weekly",
        known: true,
        utilization: 10,
        resetsAt: new Date(NOW + 2 * 86400e3).toISOString(),
      },
    );
    const dashboard = {
      capturedAt: new Date(NOW).toISOString(),
      version: "2.0.0",
      accounts,
      alerts: [],
      warnings: ["Test notice at 2026-12-20T12:00:00Z"],
      setup: null,
      banner: null,
      refresh: { inProgress: false, summary: "All up to date" },
      alertThresholds: [80, 90],
      laneCatalog: {
        configured: true,
        organization: "octo",
        roles: [
          {
            prefix: "REVIEWS",
            organization: "octo",
            tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
            keySecret: null,
            keyed: false,
          },
        ],
      },
    };
    const sides = [
      {
        side: "wsl",
        online: true,
        liveAccount: "beta@example.com",
        canStart: false,
        versionDrift: "v1.9.0",
      },
    ];
    const stubApi = {
      isBusy: () => false,
      getLastRoleCheck: () => null,
      getProfiles: () => [],
      showToast: () => {},
      switchTo: () => {},
      switchSide: () => {},
      releaseSide: () => {},
      startSide: () => {},
      startLogin: () => {},
      loginFromSide: () => {},
      adopt: () => {},
      refreshAll: () => {},
      refreshAccount: () => {},
      openAccountPage: () => {},
      setPaused: () => {},
      removeAccount: () => {},
      clearApiKey: () => {},
      clearCiTokenValue: () => {},
      stopService: () => {},
      checkApiKey: () => {},
    };
    const ctx = {
      dashboard,
      sides,
      remoteControl: { task: "ClaudeRemote", running: false },
      state: { ...DEFAULT_VIEW_V2, search: "", inspector: null },
      api: stubApi,
      onStateChange: () => {},
      onInspect: () => {},
      onAddAccount: () => {},
      onRerender: () => {},
    };

    const burnDom = renderBurnView(ctx);
    const burnText = burnDom.collectText();
    assert.match(burnText, /Burn queue/);
    assert.match(burnText, /v1\.9\.0/);
    assert.match(burnText, /7-day pace/);
    assert.equal(burnText.includes("\u2014"), false);
    assert.equal(burnDom.findAll((n) => n.className.includes("seg-opt")).length, 4);

    const assignDom = createAssignView().render(ctx);
    const assignText = assignDom.collectText();
    assert.match(assignText, /Assign roles/);
    assert.match(assignText, /Smart fill/);
    assert.match(assignText, /Check roles and kill switches/);
    assert.equal(assignText.includes("\u2014"), false);

    const fleetDom = renderFleetView(ctx);
    const fleetText = fleetDom.collectText();
    assert.match(fleetText, /Fleet/);
    assert.match(fleetText, /Version drift/);
    assert.match(fleetText, /Service and refresh state/);
    assert.equal(fleetText.includes("\u2014"), false);

    const accountsDom = createAccountsView().render(ctx);
    const accountsText = accountsDom.collectText();
    assert.match(accountsText, /Accounts/);
    assert.match(accountsText, /Old credentials cleanup/);
    assert.match(accountsText, /Role activity log/);
    assert.equal(accountsText.includes("\u2014"), false);

    const host = fakeDocument.createElement("div");
    let closed = false;
    const drawer = createInspectorDrawer(host);
    drawer.render({
      mode: "account",
      email: "alpha@example.com",
      dashboard,
      sides,
      api: stubApi,
      onClose: () => {
        closed = true;
      },
    });
    assert.equal(host.hidden, false);
    assert.match(host.collectText(), /Edit roster settings and notes/);
    const dtLabels = host.findAll((n) => n.tagName === "DT").map((n) => n.textContent);
    assert.equal(dtLabels.filter((label) => label === "Sonnet weekly").length, 1);
    assert.equal(dtLabels.filter((label) => label === "Opus weekly").length, 1);
    fakeDocument.dispatch("keydown", { key: "Escape" });
    assert.equal(closed, true);
  } finally {
    globalThis.document = prevDoc;
  }
});

test("onOpenLoginSession renders inspector from cold start and when switching from another account", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = { localStorage: null };
  try {
    const { inspectorHost } = mountShellDom(fakeDocument);
    const { startApp } = await import(pathToFileURL(path.join(WWWROOT, "modules/boot.js")).href);
    const accounts = [
      makeAccount("alpha@example.com", { roster: { alias: "Alpha", ciRoles: [] } }),
      makeAccount("beta@example.com", { roster: { alias: "Beta", ciRoles: [] } }),
    ];
    const api = makeStubApi();
    startApp({
      api,
      initialDashboard: makeSampleDashboard(accounts),
      initialSides: [],
      initialRemoteControl: null,
    });

    const hooks = api.getHooks();
    hooks.onOpenLoginSession("beta@example.com", {
      id: "sess-1",
      signInUrl: "https://example.com/login-1",
    });
    assert.equal(inspectorHost.hidden, false);
    assert.match(inspectorHost.collectText(), /Signing beta@example\.com in/);

    hooks.onOpenLoginSession("alpha@example.com", {
      id: "sess-2",
      signInUrl: "https://example.com/login-2",
    });
    assert.equal(inspectorHost.hidden, false);
    const secondText = inspectorHost.collectText();
    assert.match(secondText, /Signing alpha@example\.com in/);
    assert.equal(secondText.includes("Signing beta@example.com in"), false);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});

test("open inspector updates after dashboard refresh, preserves focused drawer edits, closes on removal, and restores header after rename", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = { localStorage: null };
  try {
    const { viewRoot, inspectorHost, primaryNav } = mountShellDom(fakeDocument);
    const { startApp } = await import(pathToFileURL(path.join(WWWROOT, "modules/boot.js")).href);
    const alpha = makeAccount("alpha@example.com", {
      roster: { alias: "Alpha", paused: false, ciRoles: [] },
    });
    const beta = makeAccount("beta@example.com", {
      roster: { alias: "Beta", paused: false, ciRoles: [] },
    });
    const api = makeStubApi({
      mutate: (_path, _method, _body, onDone) => {
        if (onDone) {
          onDone({ ok: false, body: { message: "denied" } });
        }
        return Promise.resolve();
      },
    });
    startApp({
      api,
      initialDashboard: makeSampleDashboard([alpha, beta]),
      initialSides: [],
      initialRemoteControl: null,
    });

    const openBtn = viewRoot.findAll((n) => n.className === "account-open-btn")[0];
    openBtn.dispatch("click");
    assert.equal(inspectorHost.hidden, false);
    assert.match(inspectorHost.collectText(), /Pause rotation/);

    const renameBtn = inspectorHost.findAll((n) => n.title === "Rename this account")[0];
    renameBtn.dispatch("click");
    const renameInput = inspectorHost.findAll((n) => n.className === "rename-input")[0];
    renameInput.value = "Alpha New";
    renameInput.dispatch("keydown", {
      key: "Enter",
      preventDefault: () => {},
      stopPropagation: () => {},
    });
    assert.equal(inspectorHost.findAll((n) => n.className === "rename-input").length, 0);
    assert.match(inspectorHost.collectText(), /Alpha/);

    const updatedAlpha = makeAccount("alpha@example.com", {
      roster: { alias: "Alpha Renamed", paused: true, ciRoles: [] },
    });
    const hooks = api.getHooks();
    hooks.onDashboard(makeSampleDashboard([updatedAlpha, beta]), [], null);
    const refreshedText = inspectorHost.collectText();
    assert.match(refreshedText, /Alpha Renamed/);
    assert.match(refreshedText, /Resume rotation/);

    const notesArea = inspectorHost.findAll((n) => n.tagName === "TEXTAREA")[0];
    notesArea.value = "in-progress draft";
    notesArea.focus();
    const pollAlpha = makeAccount("alpha@example.com", {
      roster: { alias: "Poll Ignored While Typing", paused: true, ciRoles: [] },
    });
    hooks.onDashboard(makeSampleDashboard([pollAlpha, beta]), [], null);
    assert.equal(fakeDocument.activeElement, notesArea);
    assert.equal(notesArea.value, "in-progress draft");

    notesArea.blur();
    const flyout = primaryNav.findAll((n) => n.className === "settings-flyout")[0];
    flyout.open = true;
    hooks.onDashboard(makeSampleDashboard([beta]), [], null);
    assert.equal(inspectorHost.hidden, true);
    assert.equal(flyout.open, true);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});

test("search input focus, selection, and filtered group counts survive input-triggered renders", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = { localStorage: null };
  try {
    const { viewRoot, primaryNav } = mountShellDom(fakeDocument);
    const { startApp } = await import(pathToFileURL(path.join(WWWROOT, "modules/boot.js")).href);
    const { buildArrangedItems } = await import(
      pathToFileURL(path.join(WWWROOT, "modules/views/burn-view.js")).href
    );
    const accounts = [
      makeAccount("alpha@example.com", { roster: { alias: "Alpha", ciRoles: [] } }),
      makeAccount("beta@example.com", { roster: { alias: "Beta", ciRoles: [] } }),
    ];
    const api = makeStubApi();
    startApp({
      api,
      initialDashboard: makeSampleDashboard(accounts),
      initialSides: [],
      initialRemoteControl: null,
    });

    const burnSearch = viewRoot.querySelector('[data-focus-key="burn-search"]');
    assert.ok(burnSearch);
    burnSearch.focus();
    burnSearch.value = "al";
    burnSearch.setSelectionRange(2, 2, "forward");
    burnSearch.dispatch("input");

    const burnSearchAfter = viewRoot.querySelector('[data-focus-key="burn-search"]');
    assert.ok(burnSearchAfter);
    assert.notEqual(burnSearchAfter, burnSearch);
    assert.equal(fakeDocument.activeElement, burnSearchAfter);
    assert.equal(burnSearchAfter.value, "al");
    assert.equal(burnSearchAfter.selectionStart, 2);
    assert.equal(burnSearchAfter.selectionEnd, 2);
    assert.equal(burnSearchAfter.selectionDirection, "forward");

    const arranged = buildArrangedItems(
      accounts,
      { ...DEFAULT_VIEW_V2, search: "al", locationFilter: "all" },
      NOW,
    );
    const visibleItems = arranged.filter((item) => !item.hidden);
    assert.equal(visibleItems.length, 1);
    assert.equal(visibleItems[0].groupHeading.count, 1);

    const assignTab = primaryNav.findAll((n) => n.dataset?.tab === "assign")[0];
    assignTab.dispatch("click");
    const assignSearch = viewRoot.querySelector('[data-focus-key="assign-search"]');
    assert.ok(assignSearch);
    assignSearch.focus();
    assignSearch.value = "rev";
    assignSearch.setSelectionRange(3, 3, "forward");
    assignSearch.dispatch("input");
    const assignSearchAfter = viewRoot.querySelector('[data-focus-key="assign-search"]');
    assert.equal(fakeDocument.activeElement, assignSearchAfter);
    assert.equal(assignSearchAfter.selectionStart, 3);

    const accountsTab = primaryNav.findAll((n) => n.dataset?.tab === "accounts")[0];
    accountsTab.dispatch("click");
    const accountsSearch = viewRoot.querySelector('[data-focus-key="accounts-search"]');
    assert.ok(accountsSearch);
    accountsSearch.focus();
    accountsSearch.value = "be";
    accountsSearch.setSelectionRange(2, 2, "forward");
    accountsSearch.dispatch("input");
    const accountsSearchAfter = viewRoot.querySelector('[data-focus-key="accounts-search"]');
    assert.equal(fakeDocument.activeElement, accountsSearchAfter);
    assert.equal(accountsSearchAfter.selectionStart, 2);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});

test("app.js unhides app-shell after 401 reauthentication and schedules retry on non-401 bootstrap failure", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = { localStorage: null };
  try {
    const { shell, viewRoot } = mountShellDom(fakeDocument);
    const meta = fakeDocument.createElement("meta");
    meta.setAttribute("name", "ccar-instance-token");
    meta.setAttribute("content", "tok-1");
    fakeDocument.head.appendChild(meta);

    let authMode = "ok";
    let dashboardFetches = 0;
    const scheduledRetries = [];
    const pollCallbacks = [];

    const bootHref = pathToFileURL(path.join(WWWROOT, "modules/boot.js")).href;
    const appSource = fs
      .readFileSync(path.join(WWWROOT, "app.js"), "utf8")
      .replace('import("/modules/boot.js")', `import(${JSON.stringify(bootHref)})`);
    const runApp = new Function(
      "document",
      "window",
      "fetch",
      "setInterval",
      "clearInterval",
      "setTimeout",
      "clearTimeout",
      appSource,
    );
    const fakeWin = {
      location: { hash: "", pathname: "/", search: "" },
      history: { replaceState: () => {} },
      confirm: () => true,
      addEventListener: () => {},
      removeEventListener: () => {},
    };
    const fakeFetch = async (url) => {
      if (authMode === "401") {
        return { ok: false, status: 401, json: async () => ({ error: "unauthorized" }) };
      }
      if (authMode === "500") {
        return { ok: false, status: 500, json: async () => ({ error: "server down" }) };
      }
      if (url === "/api/dashboard") {
        dashboardFetches += 1;
        const acct = makeAccount("reauth@example.com", {
          roster: { alias: `Pass ${dashboardFetches}`, ciRoles: [] },
        });
        return { ok: true, status: 200, json: async () => makeSampleDashboard([acct]) };
      }
      if (url === "/api/remote-control") {
        return { ok: true, status: 200, json: async () => ({ running: false }) };
      }
      return { ok: true, status: 200, json: async () => [] };
    };
    const fakeSetInterval = (fn) => {
      pollCallbacks.push(fn);
      return 1;
    };
    const fakeSetTimeout = (fn, ms) => {
      if (ms === 10000) {
        scheduledRetries.push(fn);
      }
      return 1;
    };

    runApp(
      fakeDocument,
      fakeWin,
      fakeFetch,
      fakeSetInterval,
      () => {},
      fakeSetTimeout,
      () => {},
    );
    for (let i = 0; i < 6; i += 1) {
      await new Promise((resolve) => setImmediate(resolve));
    }
    const fetchesBeforeReauth = dashboardFetches;
    assert.equal(shell.hidden, false);
    assert.match(viewRoot.collectText(), new RegExp(`Pass ${fetchesBeforeReauth}`));
    assert.equal(pollCallbacks.length, 1);

    authMode = "401";
    pollCallbacks[0]();
    for (let i = 0; i < 6; i += 1) {
      await new Promise((resolve) => setImmediate(resolve));
    }
    const tokenForm = fakeDocument.getElementById("instance-token");
    assert.ok(tokenForm);
    assert.equal(shell.hidden, true);
    assert.equal(tokenForm.hidden, false);

    authMode = "ok";
    const tokenInput = tokenForm.findAll((n) => n.tagName === "INPUT")[0];
    tokenInput.value = "tok-2";
    tokenForm.dispatch("submit", { preventDefault: () => {} });
    for (let i = 0; i < 6; i += 1) {
      await new Promise((resolve) => setImmediate(resolve));
    }
    assert.equal(shell.hidden, false);
    assert.equal(tokenForm.hidden, true);
    assert.equal(dashboardFetches, fetchesBeforeReauth + 1);
    assert.match(viewRoot.collectText(), new RegExp(`Pass ${dashboardFetches}`));

    authMode = "500";
    const { fakeDocument: retryDoc } = createFakeDom();
    const retryDom = mountShellDom(retryDoc);
    const retryMeta = retryDoc.createElement("meta");
    retryMeta.setAttribute("name", "ccar-instance-token");
    retryMeta.setAttribute("content", "tok-3");
    retryDoc.head.appendChild(retryMeta);
    runApp(
      retryDoc,
      fakeWin,
      fakeFetch,
      fakeSetInterval,
      () => {},
      fakeSetTimeout,
      () => {},
    );
    for (let i = 0; i < 6; i += 1) {
      await new Promise((resolve) => setImmediate(resolve));
    }
    assert.equal(retryDom.shell.hidden, false);
    assert.match(retryDom.toast.textContent, /Dashboard unavailable/);
    assert.equal(scheduledRetries.length >= 1, true);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});

test("inspector resets subpanel across account switches and quick-assign toasts job summary", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    const [{ createInspectorDrawer }, { buildQuickAssignPanel }] = await Promise.all([
      import(pathToFileURL(path.join(WWWROOT, "modules/inspector-drawer.js")).href),
      import(pathToFileURL(path.join(WWWROOT, "modules/drawer-secrets.js")).href),
    ]);
    const alpha = makeAccount("alpha@example.com", {
      roster: { alias: "Alpha", ciRoles: [], ciTokenStoredOn: "2026-11-01" },
    });
    const beta = makeAccount("beta@example.com", {
      roster: { alias: "Beta", ciRoles: [], ciTokenStoredOn: "2026-11-01" },
    });
    const dashboard = makeSampleDashboard([alpha, beta]);
    const api = makeStubApi({
      send: async () => ({
        ok: true,
        body: { id: "job-1", done: true, failedRows: 0, rows: [{ state: "sent", message: "ok" }] },
      }),
      followAssignJob: async (job, show) => {
        show(job);
        return job;
      },
    });
    const host = fakeDocument.createElement("div");
    const drawer = createInspectorDrawer(host);
    drawer.render({ mode: "account", email: "alpha@example.com", dashboard, sides: [], api });
    const storeBtn = host.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent.includes("CI token"),
    )[1];
    storeBtn.dispatch("click");
    assert.match(host.collectText(), /Store CI token for alpha@example\.com/);

    drawer.render({ mode: "account", email: "beta@example.com", dashboard, sides: [], api });
    assert.equal(host.collectText().includes("Store CI token for beta@example.com"), false);

    const panel = buildQuickAssignPanel({
      account: alpha,
      dashboard,
      api,
      onClose: () => {},
      onRerender: () => {},
    });
    const form = panel.findAll((n) => n.tagName === "FORM")[0];
    form.dispatch("submit", { preventDefault: () => {} });
    for (let i = 0; i < 4; i += 1) {
      await new Promise((resolve) => setImmediate(resolve));
    }
    assert.equal(api.toasts.length, 1);
    assert.match(api.toasts[0].text, /Applied 1 role change/);
    assert.equal(api.toasts[0].kind, "ok");
  } finally {
    globalThis.document = prevDoc;
  }
});

test("non-forced dashboard polls and forced theme rerenders preserve an active Generate CI token session", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = { localStorage: null };
  try {
    const { viewRoot, inspectorHost, primaryNav } = mountShellDom(fakeDocument);
    const { startApp } = await import(pathToFileURL(path.join(WWWROOT, "modules/boot.js")).href);
    const alpha = makeAccount("alpha@example.com", {
      roster: { alias: "Alpha", ciRoles: [], ciTokenStoredOn: "2026-11-01" },
    });
    const api = makeStubApi({
      send: async (url) => {
        if (url.endsWith("/ci-token")) {
          return {
            ok: true,
            body: { id: "ci-sess-1", signInUrl: "https://example.com/ci-sign-in" },
          };
        }
        return { ok: true, body: {} };
      },
    });
    startApp({
      api,
      initialDashboard: makeSampleDashboard([alpha]),
      initialSides: [],
      initialRemoteControl: null,
    });

    const openBtn = viewRoot.findAll((n) => n.className === "account-open-btn")[0];
    openBtn.dispatch("click");
    const genBtn = inspectorHost.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Generate CI token",
    )[0];
    genBtn.dispatch("click");

    const subpanel = inspectorHost.findAll((n) => n.className === "drawer-subpanel")[0];
    const roleBox = subpanel.findAll((n) => n.tagName === "INPUT" && n.type === "checkbox")[0];
    roleBox.checked = true;
    const genForm = subpanel.findAll((n) => n.tagName === "FORM")[0];
    genForm.dispatch("submit", { preventDefault: () => {} });
    for (let i = 0; i < 4; i += 1) {
      await new Promise((resolve) => setImmediate(resolve));
    }

    const signInLink = inspectorHost.findAll((n) => n.tagName === "A")[0];
    assert.ok(signInLink);
    assert.equal(signInLink.href, "https://example.com/ci-sign-in");

    signInLink.focus();
    const hooks = api.getHooks();
    hooks.onDashboard(makeSampleDashboard([alpha]), [], null);
    assert.equal(inspectorHost.findAll((n) => n.tagName === "A")[0], signInLink);
    assert.match(inspectorHost.collectText(), /paste the code that page shows/);

    signInLink.blur();
    hooks.onDashboard(makeSampleDashboard([alpha]), [], null);
    assert.equal(inspectorHost.findAll((n) => n.tagName === "A")[0], signInLink);

    const darkBtn = primaryNav.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Dark"),
    )[0];
    darkBtn.dispatch("click");
    const linkAfterForcedRender = inspectorHost.findAll((n) => n.tagName === "A")[0];
    assert.ok(linkAfterForcedRender);
    assert.equal(linkAfterForcedRender.href, "https://example.com/ci-sign-in");
    assert.match(inspectorHost.collectText(), /paste the code that page shows/);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});

test("toggling a kill switch updates cached lastRoleCheck state across subsequent assign-view rerenders", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = { localStorage: null, confirm: () => true };
  try {
    const { viewRoot, primaryNav } = mountShellDom(fakeDocument);
    const meta = fakeDocument.createElement("meta");
    meta.setAttribute("name", "ccar-instance-token");
    meta.setAttribute("content", "tok-ks");
    fakeDocument.head.appendChild(meta);

    const runningSwitch = {
      scope: "organization",
      owner: "octo",
      name: "CLAUDE_LANES_ENABLED",
      state: "running",
      exists: true,
      value: "true",
      writable: true,
      toggleValue: "false",
    };
    const stoppedSwitch = {
      ...runningSwitch,
      state: "stopped",
      value: "false",
      toggleValue: "true",
    };
    const pollCallbacks = [];
    const bootHref = pathToFileURL(path.join(WWWROOT, "modules/boot.js")).href;
    const appSource = fs
      .readFileSync(path.join(WWWROOT, "app.js"), "utf8")
      .replace('import("/modules/boot.js")', `import(${JSON.stringify(bootHref)})`);
    const runApp = new Function(
      "document",
      "window",
      "fetch",
      "setInterval",
      "clearInterval",
      "setTimeout",
      "clearTimeout",
      appSource,
    );
    const fakeWin = {
      location: { hash: "", pathname: "/", search: "" },
      history: { replaceState: () => {} },
      confirm: () => true,
      addEventListener: () => {},
      removeEventListener: () => {},
    };
    const fakeFetch = async (url) => {
      if (url === "/api/dashboard") {
        return { ok: true, status: 200, json: async () => makeSampleDashboard([]) };
      }
      if (url === "/api/remote-control") {
        return { ok: true, status: 200, json: async () => ({ running: false }) };
      }
      if (url === "/api/roles/check") {
        return {
          ok: true,
          status: 200,
          json: async () => ({
            checkedAt: new Date(NOW).toISOString(),
            roles: [],
            failures: [],
            released: [],
            killSwitches: [runningSwitch],
          }),
        };
      }
      if (url === "/api/kill-switches") {
        return { ok: true, status: 200, json: async () => stoppedSwitch };
      }
      return { ok: true, status: 200, json: async () => [] };
    };

    runApp(
      fakeDocument,
      fakeWin,
      fakeFetch,
      (fn) => {
        pollCallbacks.push(fn);
        return 1;
      },
      () => {},
      () => 1,
      () => {},
    );
    for (let i = 0; i < 6; i += 1) {
      await new Promise((resolve) => setImmediate(resolve));
    }

    const assignTab = primaryNav.findAll((n) => n.dataset?.tab === "assign")[0];
    assignTab.dispatch("click");
    const checkCard = viewRoot.findAll((n) => n.className.includes("role-check-card"))[0];
    const checkForm = checkCard.findAll((n) => n.tagName === "FORM")[0];
    checkForm.dispatch("submit", { preventDefault: () => {} });
    for (let i = 0; i < 6; i += 1) {
      await new Promise((resolve) => setImmediate(resolve));
    }

    const stopBtn = viewRoot.findAll((n) => n.tagName === "BUTTON" && n.textContent === "Stop")[0];
    assert.ok(stopBtn);
    stopBtn.dispatch("click");
    for (let i = 0; i < 6; i += 1) {
      await new Promise((resolve) => setImmediate(resolve));
    }
    assert.match(viewRoot.collectText(), /stopped \(false\)/);

    pollCallbacks[0]();
    for (let i = 0; i < 6; i += 1) {
      await new Promise((resolve) => setImmediate(resolve));
    }
    const textAfterPoll = viewRoot.collectText();
    assert.match(textAfterPoll, /stopped \(false\)/);
    assert.ok(viewRoot.findAll((n) => n.tagName === "BUTTON" && n.textContent === "Start")[0]);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});

test("assign-view keys pending edits by role identity so role reordering submits for the original role", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    const { createAssignView } = await import(
      pathToFileURL(path.join(WWWROOT, "modules/views/assign-view.js")).href
    );
    const alpha = makeAccount("alpha@example.com", {
      roster: {
        alias: "Alpha",
        ciRoles: [],
        ciTokenStoredOn: "2026-11-01",
        consoleApiKeySetOn: "2026-11-01",
      },
    });
    const roleA = {
      prefix: "REVIEWS",
      organization: "octo",
      tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
      keySecret: null,
      keyed: false,
    };
    const roleB = {
      prefix: "TRIAGE",
      organization: "octo",
      tokenSecret: "TRIAGE_CLAUDE_CODE_OAUTH_TOKEN",
      keySecret: null,
      keyed: false,
    };
    const submittedPayloads = [];
    const api = makeStubApi({
      mutate: (_path, _method, body) => {
        submittedPayloads.push(body);
        return Promise.resolve();
      },
    });
    const assignView = createAssignView();

    const dash1 = makeSampleDashboard([alpha]);
    dash1.laneCatalog.roles = [roleA, roleB];
    const dom1 = assignView.render({
      dashboard: dash1,
      sides: [],
      state: { ...DEFAULT_VIEW_V2, assignGuard: false },
      api,
      onStateChange: () => {},
      onRerender: () => {},
    });
    const selects1 = dom1.findAll(
      (n) =>
        n.tagName === "SELECT" && String(n.getAttribute("aria-label") || "").startsWith("Move "),
    );
    assert.equal(selects1.length, 2);
    selects1[1].value = "alpha@example.com";
    selects1[1].dispatch("change");

    const dash2 = makeSampleDashboard([alpha]);
    dash2.laneCatalog.roles = [roleB, roleA];
    const dom2 = assignView.render({
      dashboard: dash2,
      sides: [],
      state: { ...DEFAULT_VIEW_V2, assignGuard: false },
      api,
      onStateChange: () => {},
      onRerender: () => {},
    });
    const form2 = dom2.findAll(
      (n) => n.tagName === "FORM" && n.className === "assign-workspace",
    )[0];
    form2.dispatch("submit", { preventDefault: () => {} });

    assert.equal(submittedPayloads.length, 1);
    assert.equal(submittedPayloads[0].rows.length, 1);
    assert.equal(submittedPayloads[0].rows[0].account, "alpha@example.com");
    assert.equal(submittedPayloads[0].rows[0].role.tokenSecret, "TRIAGE_CLAUDE_CODE_OAUTH_TOKEN");
  } finally {
    globalThis.document = prevDoc;
  }
});

test("skipped non-forced drawer refresh still updates cached context for subpanel rerender callbacks", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = { localStorage: null };
  try {
    const { viewRoot, inspectorHost } = mountShellDom(fakeDocument);
    const { startApp } = await import(pathToFileURL(path.join(WWWROOT, "modules/boot.js")).href);
    const alpha = makeAccount("alpha@example.com", {
      roster: { alias: "Alpha", ciRoles: [], ciTokenStoredOn: "2026-11-01" },
    });
    const initialDash = makeSampleDashboard([alpha]);
    initialDash.laneCatalog = { configured: true, organization: "octo", roles: [] };
    const latestDash = { current: initialDash };
    const loadedCatalog = {
      configured: true,
      organization: "octo",
      roles: [
        {
          prefix: "FRESH_ROLE",
          organization: "octo",
          tokenSecret: "FRESH_ROLE_CLAUDE_CODE_OAUTH_TOKEN",
          keySecret: null,
          keyed: false,
        },
      ],
    };
    const api = makeStubApi({
      send: async (url) => {
        if (url === "/api/lane-catalog/refresh") {
          return { ok: true, body: loadedCatalog };
        }
        return { ok: true, body: {} };
      },
      updateCatalog: (cat) => {
        latestDash.current.laneCatalog = cat;
      },
    });
    startApp({
      api,
      initialDashboard: initialDash,
      initialSides: [],
      initialRemoteControl: null,
    });

    const openBtn = viewRoot.findAll((n) => n.className === "account-open-btn")[0];
    openBtn.dispatch("click");
    const genBtn = inspectorHost.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Generate CI token",
    )[0];
    genBtn.dispatch("click");
    assert.match(inspectorHost.collectText(), /Load lane catalog/);

    const freshDash = makeSampleDashboard([
      makeAccount("alpha@example.com", {
        roster: { alias: "Alpha Fresh", ciRoles: [], ciTokenStoredOn: "2026-11-01" },
      }),
    ]);
    freshDash.laneCatalog = { configured: true, organization: "octo", roles: [] };
    latestDash.current = freshDash;
    const hooks = api.getHooks();
    hooks.onDashboard(freshDash, [], null);

    const loadBtn = inspectorHost.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Load lane catalog",
    )[0];
    assert.ok(loadBtn);
    loadBtn.dispatch("click");
    for (let i = 0; i < 6; i += 1) {
      await new Promise((resolve) => setImmediate(resolve));
    }

    const updatedText = inspectorHost.collectText();
    assert.match(updatedText, /Alpha Fresh/);
    assert.match(updatedText, /fresh_role/i);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});

test("open edit accordion preserves unsaved notes across non-forced dashboard polls after blur", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = { localStorage: null };
  try {
    const { viewRoot, inspectorHost } = mountShellDom(fakeDocument);
    const { startApp } = await import(pathToFileURL(path.join(WWWROOT, "modules/boot.js")).href);
    const alpha = makeAccount("alpha@example.com", {
      roster: { alias: "Alpha", notes: "original", ciRoles: [] },
    });
    const api = makeStubApi();
    startApp({
      api,
      initialDashboard: makeSampleDashboard([alpha]),
      initialSides: [],
      initialRemoteControl: null,
    });

    const openBtn = viewRoot.findAll((n) => n.className === "account-open-btn")[0];
    openBtn.dispatch("click");
    const accordion = inspectorHost.findAll((n) => n.className === "drawer-accordion")[0];
    assert.ok(accordion);
    accordion.open = true;

    const notesArea = inspectorHost.findAll((n) => n.tagName === "TEXTAREA")[0];
    notesArea.focus();
    notesArea.value = "unsaved draft notes";
    notesArea.blur();

    const polledAlpha = makeAccount("alpha@example.com", {
      roster: { alias: "Alpha Polled", notes: "original", ciRoles: [] },
    });
    api.getHooks().onDashboard(makeSampleDashboard([polledAlpha]), [], null);

    const notesAfterPoll = inspectorHost.findAll((n) => n.tagName === "TEXTAREA")[0];
    assert.equal(notesAfterPoll, notesArea);
    assert.equal(notesAfterPoll.value, "unsaved draft notes");
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});

test("accounts view honors locationFilter and exposes filter controls with Burn parity", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    const { createAccountsView } = await import(
      pathToFileURL(path.join(WWWROOT, "modules/views/accounts-view.js")).href
    );
    const liveAcct = makeAccount("live@example.com", {
      isLive: true,
      roster: { alias: "Live One", ciRoles: [] },
    });
    const parkedAcct = makeAccount("parked@example.com", {
      isLive: false,
      roster: { alias: "Parked One", ciRoles: [] },
    });
    const dom = createAccountsView().render({
      dashboard: makeSampleDashboard([liveAcct, parkedAcct]),
      sides: [],
      state: { ...DEFAULT_VIEW_V2, locationFilter: "parked", search: "" },
      api: makeStubApi(),
      onStateChange: () => {},
      onInspect: () => {},
      onAddAccount: () => {},
      onRerender: () => {},
    });
    const text = dom.collectText();
    assert.doesNotMatch(text, /Live One/);
    assert.match(text, /Parked One/);
    assert.match(text, /Location: Parked/);
    assert.match(text, /Machine and readiness/);
  } finally {
    globalThis.document = prevDoc;
  }
});

test("app.js retries boot.js import after an initial dynamic import failure without marking booted", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = { localStorage: null };
  try {
    const { shell, viewRoot } = mountShellDom(fakeDocument);
    const meta = fakeDocument.createElement("meta");
    meta.setAttribute("name", "ccar-instance-token");
    meta.setAttribute("content", "tok-retry-import");
    fakeDocument.head.appendChild(meta);

    const bootHref = pathToFileURL(path.join(WWWROOT, "modules/boot.js")).href;
    const importState = { attempts: 0 };
    const loadBoot = async () => {
      importState.attempts += 1;
      if (importState.attempts === 1) {
        throw new Error("transient module load error");
      }
      return import(bootHref);
    };
    const appSource = fs
      .readFileSync(path.join(WWWROOT, "app.js"), "utf8")
      .replace('import("/modules/boot.js")', "loadBoot()");
    const runApp = new Function(
      "document",
      "window",
      "fetch",
      "setInterval",
      "clearInterval",
      "setTimeout",
      "clearTimeout",
      "loadBoot",
      appSource,
    );
    const retryFns = [];
    const fakeWin = {
      location: { hash: "", pathname: "/", search: "" },
      history: { replaceState: () => {} },
      confirm: () => true,
      addEventListener: () => {},
      removeEventListener: () => {},
    };
    const fakeFetch = async (url) => {
      if (url === "/api/dashboard") {
        const acct = makeAccount("recovered@example.com", {
          roster: { alias: "Recovered", ciRoles: [] },
        });
        return { ok: true, status: 200, json: async () => makeSampleDashboard([acct]) };
      }
      if (url === "/api/remote-control") {
        return { ok: true, status: 200, json: async () => ({ running: false }) };
      }
      return { ok: true, status: 200, json: async () => [] };
    };

    runApp(
      fakeDocument,
      fakeWin,
      fakeFetch,
      () => 1,
      () => {},
      (fn, ms) => {
        if (ms === 10000) {
          retryFns.push(fn);
        }
        return 1;
      },
      () => {},
      loadBoot,
    );
    for (let i = 0; i < 6; i += 1) {
      await new Promise((resolve) => setImmediate(resolve));
    }
    assert.equal(importState.attempts, 1);
    assert.equal(retryFns.length, 1);

    retryFns[0]();
    for (let i = 0; i < 6; i += 1) {
      await new Promise((resolve) => setImmediate(resolve));
    }
    assert.equal(importState.attempts, 2);
    assert.equal(shell.hidden, false);
    assert.match(viewRoot.collectText(), /Recovered/);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});

test("non-forced dashboard polls preserve an open Add Account drawer even when focus moves to body", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = { localStorage: null };
  try {
    const { inspectorHost, primaryNav } = mountShellDom(fakeDocument);
    const { startApp } = await import(pathToFileURL(path.join(WWWROOT, "modules/boot.js")).href);
    const alpha = makeAccount("alpha@example.com", { roster: { alias: "Alpha", ciRoles: [] } });
    const api = makeStubApi();
    startApp({
      api,
      initialDashboard: makeSampleDashboard([alpha]),
      initialSides: [],
      initialRemoteControl: null,
    });

    const addBtn = primaryNav.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Add an account"),
    )[0];
    assert.ok(addBtn);
    addBtn.dispatch("click");
    assert.equal(inspectorHost.hidden, false);

    const emailInput = inspectorHost.findAll((n) => n.id === "add-email")[0];
    assert.ok(emailInput);
    emailInput.focus();
    emailInput.value = "draft@example.com";
    emailInput.blur();
    assert.equal(fakeDocument.activeElement, null);

    api.getHooks().onDashboard(makeSampleDashboard([alpha]), [], null);
    const emailAfterPoll = inspectorHost.findAll((n) => n.id === "add-email")[0];
    assert.equal(emailAfterPoll, emailInput);
    assert.equal(emailAfterPoll.value, "draft@example.com");
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});
