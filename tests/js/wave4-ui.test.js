const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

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
        showHolder: false,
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
      showHolder: false,
      showRoles: false,
      showPaceTick: false,
      assignGuard: false,
      group: false,
      tab: "assign",
    },
  );
  assert.equal(parseViewV2(JSON.stringify({ pageSize: "all" })).pageSize, "all");
  assert.equal(parseViewV2(JSON.stringify({ pageSize: 99 })).pageSize, 8);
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
  assert.equal(direct.pageSize, 8);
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
    "fleet-rail.js",
    "ledger-grid.js",
    "drawer-secrets.js",
    "inspector-drawer.js",
    "boot.js",
    "views/burn-view.js",
    "views/assign-view.js",
    "views/fleet-view.js",
    "views/accounts-view.js",
  ];
  for (const mod of mods) {
    const loaded = await import(path.join(WWWROOT, "modules", mod));
    assert.ok(Object.keys(loaded).length > 0, `module ${mod} must export symbols`);
  }
});

function createFakeDom() {
  class FakeNode {
    constructor(tagName) {
      this.tagName = tagName;
      this.children = [];
      this.attributes = {};
      this.dataset = {};
      this.style = {};
      this.className = "";
      this.textContent = "";
      this.hidden = false;
      this.disabled = false;
      this.value = "";
      this.checked = false;
      this.listeners = {};
      this.classList = {
        toggle: () => {},
        contains: () => false,
      };
    }
    appendChild(child) {
      this.children.push(child);
      return child;
    }
    insertBefore(child) {
      this.children.unshift(child);
      return child;
    }
    replaceChildren(...nodes) {
      this.children = nodes;
    }
    remove() {}
    setAttribute(k, v) {
      this.attributes[k] = String(v);
    }
    getAttribute(k) {
      return this.attributes[k] ?? null;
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
    querySelector() {
      return null;
    }
    querySelectorAll() {
      return [];
    }
    focus() {}
    select() {}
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

  const docListeners = {};
  const fakeDocument = {
    createElement: (tag) => new FakeNode(tag.toUpperCase()),
    createElementNS: (_ns, tag) => new FakeNode(tag.toLowerCase()),
    createTextNode: (text) => ({ textContent: String(text) }),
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
      import(path.join(WWWROOT, "modules/views/burn-view.js")),
      import(path.join(WWWROOT, "modules/views/assign-view.js")),
      import(path.join(WWWROOT, "modules/views/fleet-view.js")),
      import(path.join(WWWROOT, "modules/views/accounts-view.js")),
      import(path.join(WWWROOT, "modules/inspector-drawer.js")),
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
