const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { pathToFileURL } = require("node:url");

const { NOW, WWWROOT, createFakeDom, mountShellDom } = require("./wave4-test-harness.js");
const {
  DEFAULT_VIEW_V2,
  creditsValue,
  isRefreshError,
  needsAttention,
  rowNotices,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
const {
  isCooldownBudgetSkip,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/domain.js");

function makeAccount(email, overrides = {}) {
  return {
    email,
    isLive: false,
    standing: "usable",
    canSwitchHere: true,
    offeredTo: ["wsl"],
    hasCredentials: true,
    refresh: { state: "read", message: "read just now" },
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
      credits: { enabled: false, disabledReason: "disabled_by_user", spendLimitReached: false },
      limits: [
        {
          kind: "session",
          label: "5-hour",
          percent: 12,
          known: true,
          windowReset: false,
          resetsAt: new Date(NOW + 3 * 3600000).toISOString(),
        },
        {
          kind: "weekly_all",
          label: "7-day",
          percent: 20,
          known: true,
          windowReset: false,
          resetsAt: new Date(NOW + 30 * 3600000).toISOString(),
        },
      ],
    },
    ...overrides,
  };
}

function makeDashboard(accounts, overrides = {}) {
  return {
    capturedAt: new Date(NOW).toISOString(),
    machineLabel: "Workstation",
    version: "3.8.0",
    accounts,
    alerts: [],
    warnings: [],
    setup: null,
    banner: null,
    refresh: { inProgress: false, summary: "all up to date" },
    alertThresholds: [80, 90],
    laneCatalog: { configured: true, organization: "octo", roles: [] },
    apiKeyAutoRotation: null,
    ...overrides,
  };
}

const FOCUSABLE_TAGS = ["A", "BUTTON", "INPUT", "SELECT", "TEXTAREA", "SUMMARY"];
const isOpenDetails = (n, cls) =>
  n.tagName === "DETAILS" && String(n.className || "").includes(cls) && Boolean(n.open);
const hasClass = (n, cls) => String(n.className || "").includes(cls);

const EXACT_SELECTOR_MATCHERS = {
  "details.filter-flyout[open]": (n) => isOpenDetails(n, "filter-flyout"),
  "details.settings-flyout[open]": (n) => isOpenDetails(n, "settings-flyout"),
  "details.drawer-accordion[open]": (n) => isOpenDetails(n, "drawer-accordion"),
  "dialog[open]": (n) => n.tagName === "DIALOG" && Boolean(n.open),
  summary: (n) => n.tagName === "SUMMARY",
  ".drawer-body": (n) => hasClass(n, "drawer-body"),
  "button[aria-label]": (n) => n.tagName === "BUTTON" && Boolean(n.attributes?.["aria-label"]),
  "button.nav-busy-target": (n) => n.tagName === "BUTTON" && hasClass(n, "nav-busy-target"),
  "button.nav-refresh-btn": (n) => n.tagName === "BUTTON" && hasClass(n, "nav-refresh-btn"),
  "#view-root .loading": (n) => hasClass(n, "loading"),
};

function matchesSelector(node, selector) {
  if (selector.includes(",")) {
    return selector.split(",").some((part) => matchesSelector(node, part.trim()));
  }
  if (Object.hasOwn(EXACT_SELECTOR_MATCHERS, selector)) {
    return EXACT_SELECTOR_MATCHERS[selector](node);
  }
  const fm = /^\[data-focus-key="([^"]+)"\]$/.exec(selector);
  if (fm) {
    return node.dataset?.focusKey === fm[1] || node.attributes?.["data-focus-key"] === fm[1];
  }
  const am = /^([a-z]+)\[([a-z-]+)="([^"]+)"\]$/i.exec(selector);
  if (am) {
    return node.tagName === am[1].toUpperCase() && node.attributes?.[am[2]] === am[3];
  }
  return (
    selector.includes("button:not([disabled])") &&
    !node.disabled &&
    FOCUSABLE_TAGS.includes(node.tagName)
  );
}

function loadMod(rel) {
  return import(pathToFileURL(path.join(WWWROOT, "modules", rel)).href);
}

function makeWindow(overrides = {}) {
  return {
    localStorage: null,
    location: { hash: "", pathname: "/", search: "" },
    history: { replaceState: () => {} },
    addEventListener: () => {},
    ...overrides,
  };
}

async function withDom(fn, win = globalThis.window) {
  const { fakeDocument } = createFakeDom({ withDialog: true, matches: matchesSelector });
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = win;
  try {
    await fn(fakeDocument);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
}

test("cooldown budget-refused skips do not trigger refresh errors, attention, or row notices", () => {
  const freshSkip = makeAccount("fresh@example.com", {
    refresh: { state: "budget-refused", message: "read 45 s ago" },
  });
  const spentBudget = makeAccount("spent@example.com", {
    refresh: {
      state: "budget-refused",
      message: "the read budget for this account is spent for now",
    },
  });
  const dashboard = makeDashboard([freshSkip, spentBudget]);

  assert.equal(isCooldownBudgetSkip(freshSkip), true);
  assert.equal(isRefreshError(freshSkip), false);
  assert.equal(needsAttention(freshSkip, NOW, [freshSkip]), false);
  assert.deepEqual(rowNotices(freshSkip, dashboard, NOW, [freshSkip]), []);

  assert.equal(isCooldownBudgetSkip(spentBudget), false);
  assert.equal(isRefreshError(spentBudget), true);
  assert.equal(needsAttention(spentBudget, NOW, [spentBudget]), true);
  assert.deepEqual(rowNotices(spentBudget, dashboard, NOW, [spentBudget]), [
    "the read budget for this account is spent for now",
  ]);
});

test("domain.js omits duplicated client-side isBurnNow and ledger-grid projects server-computed isBurnNow", async () => {
  const domain = await loadMod("domain.js");
  assert.equal("isBurnNow" in domain, false);

  await withDom(async () => {
    const { renderLedgerGrid } = await loadMod("ledger-grid.js");
    const burnAcct = makeAccount("burn@example.com", { isBurnNow: true, burnOrderRank: 1 });
    const liveAcct = makeAccount("live@example.com", {
      isLive: true,
      isBurnNow: false,
      burnOrderRank: 2,
    });
    const dashboard = makeDashboard([burnAcct, liveAcct]);
    const grid = renderLedgerGrid({
      items: [
        { account: burnAcct, hidden: false },
        { account: liveAcct, hidden: false },
      ],
      dashboard,
      sides: [],
      state: { ...DEFAULT_VIEW_V2, group: false },
      api: { isBusy: () => false },
      onStateChange: () => {},
      onInspect: () => {},
    });
    const rows = grid.findAll((n) => String(n.className).includes("ledger-row"));
    assert.equal(rows[0].className.includes("is-burn-now"), true);
    assert.match(rows[0].collectText(), /Burn now/);
    assert.equal(rows[1].className.includes("is-burn-now"), false);
    assert.doesNotMatch(rows[1].collectText(), /Burn now/);
  });

  const { arrange } = await loadMod("roles.js");
  const arranged = arrange(
    [
      makeAccount("usable@example.com", { standing: "usable", isInUse: false }),
      makeAccount("mmm-offline@example.com", { standing: "unread", heldAway: true, isInUse: true }),
      makeAccount("rrr-remote@example.com", {
        standing: "unread",
        isLive: false,
        heldAway: false,
        isInUse: true,
      }),
      makeAccount("zzz-loggedout@example.com", {
        standing: "unread",
        isLive: true,
        cliLoggedOut: "The CLI logged out.",
        isInUse: true,
      }),
      makeAccount("exhausted@example.com", { standing: "exhausted", isInUse: false }),
      makeAccount("aaa-idle@example.com", { standing: "unread", isInUse: false }),
    ],
    { order: "burn", show: "all", group: true },
    NOW,
    makeDashboard([]),
  );
  const headings = arranged.filter((item) => item.group).map((item) => item.group);
  assert.deepEqual(
    headings.map((heading) => [heading.key, heading.count]),
    [
      ["usable", 1],
      ["unread-in-use", 3],
      ["exhausted", 1],
      ["unread", 1],
    ],
  );

  assert.equal(creditsValue({ enabled: false, disabledReason: "disabled_by_user" }), "Off");
  assert.equal(creditsValue({ enabled: true, spendLimitReached: true }), "On; spend limit reached");
});

test("confirmAction renders accessible themed dialog, handles confirm/cancel/Escape, and restores focus", async () => {
  await withDom(async (doc) => {
    const { confirmAction } = await loadMod("dom.js");
    const opener = doc.createElement("button");
    doc.body.appendChild(opener);
    opener.focus();

    const p1 = confirmAction({
      title: "Delete API key?",
      body: "Delete alpha@example.com's key?",
      confirmLabel: "Delete API key",
      tone: "danger",
    });
    const dialog1 = doc.querySelector("dialog[open]");
    assert.ok(dialog1);
    assert.equal(dialog1.className, "confirm-dialog");
    assert.ok(dialog1.getAttribute("aria-labelledby"));
    const buttons1 = dialog1.findAll((n) => n.tagName === "BUTTON");
    assert.equal(buttons1[0].textContent, "Cancel");
    assert.equal(buttons1[1].textContent, "Delete API key");
    assert.equal(doc.activeElement, buttons1[0], "danger confirm focuses Cancel by default");
    dialog1
      .findAll((n) => n.tagName === "FORM")[0]
      .dispatch("submit", { preventDefault: () => {} });
    assert.equal(await p1, true);
    assert.equal(doc.activeElement, opener, "focus restored to opener");
    assert.equal(doc.querySelector("dialog[open]"), null);

    const p2 = confirmAction({
      title: "Stop service?",
      body: "Cannot restart from page.",
      confirmLabel: "Stop service",
      tone: "danger",
    });
    const dialog2 = doc.querySelector("dialog[open]");
    dialog2.dispatch("cancel", { preventDefault: () => {} });
    assert.equal(await p2, false);
    assert.equal(doc.activeElement, opener);
  });
});

test("labeled uses horizontal check-row for checkboxes, browser labels are capitalized, and auto-reload is not blindly pre-checked", async () => {
  await withDom(async (doc) => {
    const { costQuestions, labeled } = await loadMod("dom.js");
    const { buildAccountRosterFields } = await loadMod("drawer-forms.js");
    const host = doc.createElement("div");
    const box = doc.createElement("input");
    box.type = "checkbox";
    const row = labeled(host, "Include paused", box);
    assert.equal(row.className, "check-row");
    assert.equal(row.children[0], box);

    const fieldsHost = doc.createElement("div");
    buildAccountRosterFields({
      container: fieldsHost,
      entry: null,
      api: {
        getProfiles: () => [
          { browser: "chrome", directory: "Profile 1", name: "Work", email: "w@example.com" },
        ],
      },
    });
    const optionTexts = fieldsHost.findAll((n) => n.tagName === "OPTION").map((n) => n.textContent);
    assert.ok(optionTexts.includes("Chrome"));
    assert.ok(optionTexts.includes("Edge"));
    assert.ok(optionTexts.includes("Brave"));
    const optgroup = fieldsHost.findAll((n) => n.tagName === "OPTGROUP")[0];
    assert.equal(optgroup.label, "Chrome");

    const formUnconfirmed = doc.createElement("form");
    const unconfirmed = costQuestions(formUnconfirmed, makeAccount("a@example.com"));
    assert.equal(unconfirmed.read().autoReload, "on", "unconfirmed account starts unchecked");

    const formConfirmed = doc.createElement("form");
    const confirmed = costQuestions(
      formConfirmed,
      makeAccount("b@example.com", {
        roster: { costSettingsConfirmedOn: "2026-12-01" },
      }),
    );
    assert.equal(confirmed.read().autoReload, "off", "previously confirmed account starts checked");
  });
});

test("inspector drawer patches in place preserving scrollTop, guards dirty close, and renders Extra usage cleanly", async () => {
  await withDom(async (doc) => {
    const { createInspectorDrawer } = await loadMod("inspector-drawer.js");
    const alpha = makeAccount("alpha@example.com", {
      roster: { alias: "Alpha", browser: "chrome", notes: "hello", ciRoles: [] },
    });
    const dashboard = makeDashboard([alpha]);
    const host = doc.createElement("div");
    doc.body.appendChild(host);
    const stubApi = {
      isBusy: () => false,
      getProfiles: () => [],
      getLastRoleCheck: () => null,
      showToast: () => {},
      mutate: () => Promise.resolve(),
    };
    let closedCount = 0;
    const drawer = createInspectorDrawer(host);
    const ctx = {
      mode: "account",
      email: "alpha@example.com",
      dashboard,
      sides: [],
      api: stubApi,
      onClose: () => {
        closedCount += 1;
      },
    };
    drawer.render(ctx);

    const panel1 = host.findAll((n) => n.className === "drawer-panel")[0];
    assert.equal(panel1.getAttribute("aria-labelledby"), "drawer-title");
    const body1 = panel1.querySelector(".drawer-body");
    body1.scrollTop = 240;

    const dts = host.findAll((n) => n.tagName === "DT");
    const dds = host.findAll((n) => n.tagName === "DD");
    const extraIdx = dts.findIndex((n) => n.textContent === "Extra usage");
    assert.ok(extraIdx >= 0);
    assert.equal(dds[extraIdx].textContent, "Off");
    assert.equal(host.findAll((n) => n.tagName === "H4").length, 0, "no skipped H4 headings");

    drawer.render(ctx);
    const panel2 = host.findAll((n) => n.className === "drawer-panel")[0];
    assert.equal(panel2, panel1);
    assert.equal(panel2.querySelector(".drawer-body").scrollTop, 240);

    const editForm = host.findAll((n) => String(n.className).includes("edit-form"))[0];
    editForm.dispatch("input", {});
    doc.dispatch("keydown", { key: "Escape" });
    const confirmDlg = doc.querySelector("dialog[open]");
    assert.ok(confirmDlg, "dirty form close opens confirmation dialog");
    assert.equal(closedCount, 0);
    confirmDlg.close("cancel");
    await new Promise((r) => setImmediate(r));
    assert.equal(closedCount, 0);
  });
});

test("zero-accounts empty state offers Add an account CTA while zero-filter state offers Reset filters, plus uniqueName and ARIA table semantics", async () => {
  await withDom(async () => {
    const { renderBurnView } = await loadMod("views/burn-view.js");
    const { createFleetView } = await loadMod("views/fleet-view.js");
    const stubApi = { isBusy: () => false };

    let addClicked = 0;
    const emptyDom = renderBurnView({
      dashboard: makeDashboard([], { setup: "Use Add an account, then sign in." }),
      sides: [],
      state: { ...DEFAULT_VIEW_V2, search: "" },
      api: stubApi,
      onStateChange: () => {},
      onInspect: () => {},
      onAddAccount: () => {
        addClicked += 1;
      },
    });
    assert.match(emptyDom.collectText(), /No accounts on the roster yet/);
    const addCta = emptyDom.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Add an account",
    )[0];
    assert.ok(addCta);
    addCta.dispatch("click");
    assert.equal(addClicked, 1);

    const dupA = makeAccount("sam@alpha.example", {
      isLive: true,
      isMultiActive: true,
      activeHolders: ["Win", "WSL"],
    });
    const dupB = makeAccount("sam@beta.example");
    const filledDom = renderBurnView({
      dashboard: makeDashboard([dupA, dupB], {
        warnings: ["Test burn warning"],
        apiKeyAutoRotation: {
          enabled: true,
          pollIntervalMinutes: 15,
          inProgress: false,
          disabledOrganizations: [],
          lastCheckedAt: new Date(NOW).toISOString(),
          lastSummary: "All promo keys healthy",
          lastError: null,
        },
      }),
      sides: [{ side: "wsl", online: true, liveAccount: "sam@alpha.example", version: "3.8.0" }],
      state: { ...DEFAULT_VIEW_V2, search: "", statusFilter: "all", locationFilter: "all" },
      api: stubApi,
      onStateChange: () => {},
      onInspect: () => {},
      onAddAccount: () => {},
    });
    const names = filledDom
      .findAll((n) => n.className === "account-name")
      .map((n) => n.textContent);
    assert.deepEqual(names, ["sam@alpha.example", "sam@beta.example"]);
    assert.ok(filledDom.collectText().includes("2x active"));
    assert.equal(
      filledDom
        .findAll((n) => n.className === "badge live")
        .some((n) => n.textContent.includes("Win")),
      false,
      "multi-active row omits contradictory single-target Win holder pill",
    );
    assert.ok(filledDom.collectText().includes("Test burn warning"));
    const colHeaders = filledDom.findAll((n) => n.getAttribute("role") === "columnheader");
    assert.ok(colHeaders.length >= 5);

    const fleetDom = createFleetView().render({
      dashboard: makeDashboard([dupA], {
        apiKeyAutoRotation: {
          enabled: true,
          pollIntervalMinutes: 15,
          inProgress: false,
          disabledOrganizations: [],
          lastCheckedAt: new Date(NOW).toISOString(),
          lastSummary: "All promo keys healthy",
          lastError: null,
        },
      }),
      sides: [{ side: "wsl", online: true, liveAccount: "sam@alpha.example", version: "3.8.0" }],
      state: { ...DEFAULT_VIEW_V2 },
      api: stubApi,
      remoteControl: { task: "Remote", running: false },
      onInspect: () => {},
      onRerender: () => {},
    });
    assert.match(fleetDom.collectText(), /Auto-rotate CI API keys/);
    assert.match(fleetDom.collectText(), /All promo keys healthy/);
  });
});

test("keyboard shortcuts, URL hash sync, and flyout open preservation work cleanly in boot.js", async () => {
  const hashes = [];
  const win = makeWindow({
    location: { hash: "#fleet", pathname: "/", search: "" },
    history: {
      replaceState: (_s, _t, url) => {
        hashes.push(url);
        const idx = url.indexOf("#");
        globalThis.window.location.hash = idx >= 0 ? url.slice(idx) : "";
      },
    },
  });
  await withDom(async (doc) => {
    const { viewRoot } = mountShellDom(doc);
    const { startApp } = await loadMod("boot.js");
    let refreshCalls = 0;
    const api = {
      isBusy: () => false,
      getProfiles: () => [],
      getLastRoleCheck: () => null,
      showToast: () => {},
      refreshAll: () => {
        refreshCalls += 1;
      },
      setHooks: () => {},
    };
    startApp({
      api,
      initialDashboard: makeDashboard([makeAccount("a@example.com")]),
      initialSides: [],
      initialRemoteControl: null,
    });

    assert.match(
      viewRoot.collectText(),
      /Service and refresh state/,
      "initial #fleet hash selected Fleet tab",
    );

    doc.dispatch("keydown", { key: "1", preventDefault: () => {} });
    assert.equal(globalThis.window.location.hash, "#burn");
    assert.match(viewRoot.collectText(), /Burn queue/);

    doc.dispatch("keydown", { key: "/", preventDefault: () => {} });
    assert.equal(doc.activeElement?.getAttribute("data-focus-key"), "burn-search");

    doc.dispatch("keydown", { key: "r", preventDefault: () => {} });
    assert.equal(refreshCalls, 0);

    doc.activeElement.blur();
    doc.dispatch("keydown", { key: "r", preventDefault: () => {} });
    assert.equal(refreshCalls, 1);

    const flyout = viewRoot.findAll((n) => n.className === "filter-flyout")[0];
    flyout.open = true;
    const usableChip = flyout.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent.startsWith("Usable"),
    )[0];
    usableChip.dispatch("click");
    const flyoutAfter = viewRoot.findAll((n) => n.className === "filter-flyout")[0];
    assert.equal(flyoutAfter.open, true, "filter flyout stays open across chip selection");

    doc.dispatch("keydown", { key: "Escape" });
    assert.equal(flyoutAfter.open, false);
    assert.equal(doc.activeElement, flyoutAfter.querySelector("summary"));
  }, win);
});

test("app.js propagates refresh(true) force flag and shows inline 401 token error with instance.url hint", async () => {
  const win = makeWindow({
    localStorage: {
      getItem: () => JSON.stringify({ theme: "dark" }),
      setItem: () => {},
    },
    removeEventListener: () => {},
  });
  await withDom(async (doc) => {
    mountShellDom(doc);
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
    const fakeFetch = async () => ({
      ok: false,
      status: 401,
      text: async () => '{"error":"unauthorized"}',
    });
    runApp(
      doc,
      win,
      fakeFetch,
      () => 1,
      () => {},
      () => 1,
      () => {},
    );
    assert.equal(
      doc.documentElement.getAttribute("data-theme"),
      "dark",
      "saved theme applied synchronously before fetch",
    );

    const tokenForm = doc.getElementById("instance-token");
    assert.ok(tokenForm);
    const tokenInput = doc.getElementById("instance-token-input");
    tokenInput.value = "wrong-token";
    tokenForm.dispatch("submit", { preventDefault: () => {} });
    await Array.from({ length: 6 }).reduce(
      (chain) => chain.then(() => new Promise((r) => setImmediate(r))),
      Promise.resolve(),
    );
    const errEl = doc.getElementById("instance-token-error");
    assert.equal(errEl.hidden, false);
    assert.match(errEl.textContent, /instance\.url/);
    assert.equal(tokenInput.getAttribute("aria-invalid"), "true");
  }, win);
});

test("static asset links, drawer-forms module import, and zero window.confirm in views/secrets", async () => {
  const html = fs.readFileSync(path.join(WWWROOT, "index.html"), "utf8");
  assert.ok(html.includes('href="/modules/views.css"'));
  assert.ok(html.includes('href="/modules/drawer.css"'));
  assert.ok(html.includes('href="/modules/overlays.css"'));
  assert.ok(html.includes("<title>Account rotation</title>"));

  const formsMod = await loadMod("drawer-forms.js");
  assert.equal(typeof formsMod.buildAddAccountBody, "function");
  assert.equal(typeof formsMod.buildQuickActionsSection, "function");

  for (const rel of [
    "modules/drawer-secrets.js",
    "modules/inspector-drawer.js",
    "modules/views/assign-view.js",
    "modules/views/accounts-view.js",
    "modules/views/burn-view.js",
    "modules/views/fleet-view.js",
  ]) {
    const src = fs.readFileSync(path.join(WWWROOT, rel), "utf8");
    assert.equal(src.includes("window.confirm"), false, `${rel} must not call window.confirm`);
  }
});

test("fleet strip renders compact single-side and multi-side chips cleanly without details wrappers", async () => {
  await withDom(async () => {
    const { renderFleetStrip } = await loadMod("fleet-strip.js");
    const live = makeAccount("live@example.com", { isLive: true });
    const single = renderFleetStrip({
      dashboard: makeDashboard([live]),
      sides: [],
      state: { showPaceTick: true },
      api: { isBusy: () => false },
      onInspect: () => {},
    });
    assert.equal(single.findAll((n) => n.tagName === "DETAILS").length, 0);
    assert.equal(single.dataset.layout, "grid");
    assert.equal(single.dataset.sideCount, "1");
    assert.equal(single.findAll((n) => n.className.includes("side-chip ")).length, 1);

    const dual = renderFleetStrip({
      dashboard: makeDashboard([
        makeAccount("local@example.com", { isLive: true }),
        makeAccount("wsl@example.com"),
      ]),
      sides: [{ side: "wsl", online: true, liveAccount: "wsl@example.com" }],
      state: { showPaceTick: true },
      api: { isBusy: () => false },
      onInspect: () => {},
    });
    assert.equal(dual.dataset.layout, "grid");
    assert.equal(dual.dataset.sideCount, "2");
    assert.equal(dual.findAll((n) => n.className.includes("side-chip ")).length, 2);
  });
});

test("drawer focus trap skips closed details, rename blur respects Cancel, forced refresh keeps dirty edits, and busy only spins Refresh", async () => {
  await withDom(async (doc) => {
    const { viewRoot, inspectorHost, primaryNav } = mountShellDom(doc);
    const { startApp } = await loadMod("boot.js");
    const alpha = makeAccount("alpha@example.com", {
      roster: { alias: "Alpha", notes: "original", ciRoles: [] },
    });
    let mutateCalls = 0;
    let savedHooks = null;
    const api = {
      isBusy: () => false,
      getProfiles: () => [],
      getLastRoleCheck: () => null,
      showToast: () => {},
      mutate: async () => {
        mutateCalls += 1;
      },
      setHooks: (h) => {
        savedHooks = h;
      },
    };
    startApp({
      api,
      initialDashboard: makeDashboard([alpha]),
      initialSides: [],
      initialRemoteControl: null,
    });

    savedHooks.onBusyChange(true);
    const refreshBtn = primaryNav.findAll((n) => n.className.includes("nav-refresh-btn"))[0];
    const stopBtn = primaryNav.findAll((n) => n.className.includes("stop-btn"))[0];
    const addBtn = primaryNav.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Add an account"),
    )[0];
    assert.equal(refreshBtn.getAttribute("aria-busy"), "true");
    assert.equal(refreshBtn.getAttribute("aria-label"), "Refresh all accounts");
    assert.equal(addBtn.getAttribute("aria-label"), "Add an account");
    assert.equal(stopBtn.disabled, true);
    assert.equal(stopBtn.getAttribute("aria-busy"), null);
    savedHooks.onBusyChange(false);

    viewRoot.findAll((n) => n.className === "account-open-btn")[0].dispatch("click");
    const notesArea = inspectorHost.findAll((n) => n.tagName === "TEXTAREA")[0];
    const editForm = inspectorHost.findAll((n) => n.className.includes("edit-form"))[0];
    notesArea.value = "unsaved work";
    editForm.dispatch("input");
    savedHooks.onDashboard(makeDashboard([alpha]), [], null, true);
    assert.equal(inspectorHost.findAll((n) => n.tagName === "TEXTAREA")[0], notesArea);
    assert.equal(notesArea.value, "unsaved work");

    const renameBtn = inspectorHost.findAll((n) => n.title === "Rename this account")[0];
    renameBtn.focus();
    let prevented = false;
    doc.dispatch("keydown", {
      key: "Tab",
      shiftKey: true,
      preventDefault: () => {
        prevented = true;
      },
    });
    assert.equal(prevented, true);
    assert.notEqual(doc.activeElement, notesArea);
    assert.equal(doc.activeElement.tagName, "BUTTON");

    renameBtn.dispatch("click");
    const renameInput = inspectorHost.findAll((n) => n.className === "rename-input")[0];
    const cancelBtn = inspectorHost.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Cancel",
    )[0];
    renameInput.value = "Changed";
    renameInput.dispatch("blur", { relatedTarget: cancelBtn });
    assert.equal(mutateCalls, 0);
    cancelBtn.dispatch("click");
    assert.equal(mutateCalls, 0);
  }, makeWindow());
});
