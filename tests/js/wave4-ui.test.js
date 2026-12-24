const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { pathToFileURL } = require("node:url");
const {
  WWWROOT,
  NOW,
  makeAccount,
  walkFiles,
  createFakeDom,
  makeStubApi,
  mountShellDom,
  makeSampleDashboard,
} = require("./wave4-test-harness.js");

const {
  DEFAULT_VIEW_V2,
  createStore,
  elapsedWeekPercent,
  isBurnNow,
  paginateItems,
  matchesLocation,
  matchesSearch,
  liveHoldersMap,
  smartFillAssignments,
  extraUsageStatus,
  oldCredentialLine,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
const {
  VIEW_KEY_V1,
  VIEW_KEY_V2,
  parseViewV2,
  migrateV1ToV2,
  readViewV2,
  writeViewV2,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/store.js");
const {
  assignableRoles,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/roles.js");

test("ccar.view.v2 validates all fields, rejects unknown values, and drops foreign keys", () => {
  assert.deepEqual(parseViewV2(null), DEFAULT_VIEW_V2);
  assert.deepEqual(parseViewV2("{broken"), DEFAULT_VIEW_V2);
  assert.deepEqual(
    parseViewV2(
      JSON.stringify({
        shell: "topbar",
        theme: "dark",
        page: 3,
        pageSize: 15,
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
      preset: "anthropic",
      accentHue: 38,
      density: "comfortable",
      typography: "serif",
      radiusLg: 12,
      selectedMachine: "local",
      page: 3,
      pageSize: 15,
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
  assert.equal(parseViewV2(JSON.stringify({ pageSize: 5 })).pageSize, 8);
  assert.equal(parseViewV2(JSON.stringify({ pageSize: 13 })).pageSize, "all");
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
  assert.equal(migrated.pageSize, 8);
  assert.equal(migrated.shell, "sidebar");

  assert.equal(writeViewV2(storage, { ...migrated, shell: "topbar", pageSize: 15 }), true);
  assert.ok(backing.has(VIEW_KEY_V2));
  const reloaded = readViewV2(storage);
  assert.equal(reloaded.shell, "topbar");
  assert.equal(reloaded.pageSize, 15);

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
    "win@example.com": ["Local"],
    "wsl@example.com": ["WSL"],
  });

  const sharedLiveSides = [{ side: "wsl", online: true, liveAccount: "win@example.com" }];
  assert.deepEqual(liveHoldersMap([winLive], sharedLiveSides, { localSide: "windows" }), {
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
  assert.deepEqual(guarded, ["spare-a@example.com", "spare-a@example.com"]);

  const unguarded = smartFillAssignments([winLive], roles, sides, false);
  assert.deepEqual(unguarded, ["win@example.com", "win@example.com"]);
});

test("all rendered UI text modules enforce zero em dashes, zero emojis, and zero wire slot words", () => {
  const files = walkFiles(WWWROOT).filter((file) => /\.(js|css|html)$/.test(file));
  assert.ok(files.length >= 12, "expected modular wwwroot assets");

  const forbiddenSlotWords = ["held-here", "held-elsewhere", "in-transit", "never-logged-in"];
  const emojiPattern = /\p{Extended_Pictographic}/u;

  for (const file of files) {
    const content = fs.readFileSync(file, "utf8");
    const rel = path.relative(WWWROOT, file);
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
    "fleet-strip.js",
    "ledger-filters.js",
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
  const loadedMods = await Promise.all(
    mods.map(async (mod) => ({
      mod,
      loaded: await import(pathToFileURL(path.join(WWWROOT, "modules", mod)).href),
    })),
  );
  for (const { mod, loaded } of loadedMods) {
    assert.ok(Object.keys(loaded).length > 0, `module ${mod} must export symbols`);
  }
});

test("all 4 views and inspector drawer render cleanly with sentence-case copy, versionDrift badge, and Escape close", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    const [
      { renderBurnView },
      { createAssignView },
      { createFleetView },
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
    assert.match(assignText, /Check GitHub role secrets/);
    assert.equal(assignText.includes("\u2014"), false);

    const fleetDom = createFleetView().render(ctx);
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
