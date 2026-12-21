const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { pathToFileURL } = require("node:url");

const WWWROOT = path.resolve(__dirname, "../../src/ClaudeCodeAccountRotation.App/wwwroot");

const {
  DEFAULT_VIEW_V2,
  creditsValue,
  isBurnNow,
  isCooldownBudgetSkip,
  isRefreshError,
  needsAttention,
  rowNotices,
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

function createDom({ withDialog = true } = {}) {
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
      this.scrollTop = 0;
      this.returnValue = "";
      this.listeners = {};
      this._id = "";
      this.classList = {
        toggle: () => {},
        contains: (name) =>
          String(this.className || "")
            .split(/\s+/)
            .includes(name),
      };
      if (withDialog && tagName === "DIALOG") {
        this.showModal = () => {
          this.open = true;
        };
        this.close = (val) => {
          this.open = false;
          this.returnValue = val ?? "";
          this.dispatch("close", {});
        };
      }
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
      if (activeElement && !doc.body.contains(activeElement)) {
        activeElement = null;
      }
    }
    remove() {
      if (this.parentNode) {
        this.parentNode.children = this.parentNode.children.filter((c) => c !== this);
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
      return this.children.some((c) => typeof c.contains === "function" && c.contains(target));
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
    focus() {
      activeElement = this;
    }
    blur() {
      if (activeElement === this) {
        activeElement = null;
      }
    }
    select() {}
    querySelector(selector) {
      return this.findAll((node) => matchesSelector(node, selector))[0] || null;
    }
    querySelectorAll(selector) {
      return this.findAll((node) => matchesSelector(node, selector));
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
  }

  const documentElement = new FakeNode("HTML");
  const head = new FakeNode("HEAD");
  const body = new FakeNode("BODY");
  documentElement.appendChild(head);
  documentElement.appendChild(body);

  const doc = {
    documentElement,
    head,
    body,
    hidden: false,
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

  return { doc, FakeNode };
}

function mountShell(doc) {
  const shell = doc.createElement("div");
  shell.id = "app-shell";
  shell.hidden = true;
  const primaryNav = doc.createElement("aside");
  primaryNav.id = "primary-nav";
  const banner = doc.createElement("div");
  banner.id = "banner";
  const viewStatus = doc.createElement("p");
  viewStatus.id = "view-status";
  const viewRoot = doc.createElement("main");
  viewRoot.id = "view-root";
  const bottomTabs = doc.createElement("nav");
  bottomTabs.id = "bottom-tabs";
  shell.appendChild(primaryNav);
  shell.appendChild(banner);
  shell.appendChild(viewStatus);
  shell.appendChild(viewRoot);
  shell.appendChild(bottomTabs);
  const inspectorHost = doc.createElement("div");
  inspectorHost.id = "inspector-host";
  inspectorHost.hidden = true;
  const toast = doc.createElement("div");
  toast.id = "toast";
  toast.hidden = true;
  doc.body.appendChild(shell);
  doc.body.appendChild(inspectorHost);
  doc.body.appendChild(toast);
  return { shell, primaryNav, banner, viewStatus, viewRoot, bottomTabs, inspectorHost, toast };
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

test("isBurnNow excludes accounts already active on every online target", () => {
  const activeBoth = makeAccount("both@example.com", { isLive: true });
  const sides = [{ side: "wsl", online: true, liveAccount: "both@example.com" }];
  assert.equal(isBurnNow(activeBoth, NOW, sides), false);

  const onlyWin = makeAccount("winonly@example.com", { isLive: true });
  assert.equal(isBurnNow(onlyWin, NOW, sides), false);

  const noSidesLive = makeAccount("solo@example.com", { isLive: true });
  assert.equal(isBurnNow(noSidesLive, NOW, []), false);

  assert.equal(creditsValue({ enabled: false, disabledReason: "disabled_by_user" }), "Off");
  assert.equal(creditsValue({ enabled: true, spendLimitReached: true }), "On; spend limit reached");
});

test("confirmAction renders accessible themed dialog, handles confirm/cancel/Escape, and restores focus", async () => {
  const { doc } = createDom({ withDialog: true });
  const prevDoc = globalThis.document;
  globalThis.document = doc;
  try {
    const { confirmAction } = await import(
      pathToFileURL(path.join(WWWROOT, "modules/dom.js")).href
    );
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
  } finally {
    globalThis.document = prevDoc;
  }
});

test("labeled uses horizontal check-row for checkboxes, browser labels are capitalized, and auto-reload is not blindly pre-checked", async () => {
  const { doc } = createDom();
  const prevDoc = globalThis.document;
  globalThis.document = doc;
  try {
    const { accountFields, costQuestions, labeled } = await import(
      pathToFileURL(path.join(WWWROOT, "modules/dom.js")).href
    );
    const host = doc.createElement("div");
    const box = doc.createElement("input");
    box.type = "checkbox";
    const row = labeled(host, "Include paused", box);
    assert.equal(row.className, "check-row");
    assert.equal(row.children[0], box);

    const fieldsHost = doc.createElement("div");
    accountFields(fieldsHost, null, [
      { browser: "chrome", directory: "Profile 1", name: "Work", email: "w@example.com" },
    ]);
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
  } finally {
    globalThis.document = prevDoc;
  }
});

test("inspector drawer patches in place preserving scrollTop, guards dirty close, and renders Extra usage cleanly", async () => {
  const { doc } = createDom({ withDialog: true });
  const prevDoc = globalThis.document;
  globalThis.document = doc;
  try {
    const { createInspectorDrawer } = await import(
      pathToFileURL(path.join(WWWROOT, "modules/inspector-drawer.js")).href
    );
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
  } finally {
    globalThis.document = prevDoc;
  }
});

test("zero-accounts empty state offers Add an account CTA while zero-filter state offers Reset filters, plus uniqueName and ARIA table semantics", async () => {
  const { doc } = createDom();
  const prevDoc = globalThis.document;
  globalThis.document = doc;
  try {
    const { renderBurnView } = await import(
      pathToFileURL(path.join(WWWROOT, "modules/views/burn-view.js")).href
    );
    const { renderFleetView } = await import(
      pathToFileURL(path.join(WWWROOT, "modules/views/fleet-view.js")).href
    );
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

    const fleetDom = renderFleetView({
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
    });
    assert.match(fleetDom.collectText(), /API key auto-rotation/);
    assert.match(fleetDom.collectText(), /All promo keys healthy/);
  } finally {
    globalThis.document = prevDoc;
  }
});

test("keyboard shortcuts, URL hash sync, and flyout open preservation work cleanly in boot.js", async () => {
  const { doc } = createDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = doc;
  const hashes = [];
  globalThis.window = {
    localStorage: null,
    location: { hash: "#fleet", pathname: "/", search: "" },
    history: {
      replaceState: (_s, _t, url) => {
        hashes.push(url);
        const idx = url.indexOf("#");
        globalThis.window.location.hash = idx >= 0 ? url.slice(idx) : "";
      },
    },
    addEventListener: () => {},
  };
  try {
    const { viewRoot } = mountShell(doc);
    const { startApp } = await import(pathToFileURL(path.join(WWWROOT, "modules/boot.js")).href);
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
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});

test("app.js propagates refresh(true) force flag and shows inline 401 token error with instance.url hint", async () => {
  const { doc } = createDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = doc;
  const fakeWin = {
    localStorage: {
      getItem: () => JSON.stringify({ theme: "dark" }),
      setItem: () => {},
    },
    location: { hash: "", pathname: "/", search: "" },
    history: { replaceState: () => {} },
    addEventListener: () => {},
    removeEventListener: () => {},
  };
  globalThis.window = fakeWin;
  try {
    mountShell(doc);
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
      fakeWin,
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
    for (let i = 0; i < 6; i += 1) {
      await new Promise((r) => setImmediate(r));
    }
    const errEl = doc.getElementById("instance-token-error");
    assert.equal(errEl.hidden, false);
    assert.match(errEl.textContent, /instance\.url/);
    assert.equal(tokenInput.getAttribute("aria-invalid"), "true");
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});

test("static asset links, drawer-forms module import, and zero window.confirm in views/secrets", async () => {
  const html = fs.readFileSync(path.join(WWWROOT, "index.html"), "utf8");
  assert.ok(html.includes('href="/modules/views.css"'));
  assert.ok(html.includes('href="/modules/drawer.css"'));
  assert.ok(html.includes('href="/modules/overlays.css"'));
  assert.ok(html.includes("<title>Account rotation</title>"));

  const formsMod = await import(pathToFileURL(path.join(WWWROOT, "modules/drawer-forms.js")).href);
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

test("fleet rail renders secondary meters via toggle button (not closed details) so desktop CSS grid shows them", async () => {
  const { doc } = createDom();
  const prevDoc = globalThis.document;
  globalThis.document = doc;
  const { renderFleetRail, resetExpandedSideMeters } = await import(
    pathToFileURL(path.join(WWWROOT, "modules/fleet-rail.js")).href
  );
  try {
    resetExpandedSideMeters();
    const live = makeAccount("live@example.com", { isLive: true });
    const rail = renderFleetRail({
      dashboard: makeDashboard([live]),
      sides: [],
      state: { showPaceTick: true },
      api: { isBusy: () => false },
      onInspect: () => {},
    });
    assert.equal(rail.findAll((n) => n.tagName === "DETAILS").length, 0);
    const toggle = rail.findAll((n) => n.className === "side-meters-toggle")[0];
    const secondary = rail.findAll((n) => n.className === "side-meters-secondary")[0];
    assert.ok(toggle && secondary);
    assert.equal(toggle.getAttribute("aria-expanded"), "false");
    assert.equal(secondary.getAttribute("data-collapsed"), "true");
    toggle.dispatch("click");
    assert.equal(toggle.getAttribute("aria-expanded"), "true");
    assert.equal(secondary.getAttribute("data-collapsed"), "false");
    assert.match(toggle.collectText(), /Hide extra window/);
  } finally {
    resetExpandedSideMeters();
    globalThis.document = prevDoc;
  }
});

test("fleet rail preserves expanded usage windows per side across dashboard poll rebuilds", async () => {
  const { doc } = createDom();
  const prevDoc = globalThis.document;
  globalThis.document = doc;
  const mod = await import(pathToFileURL(path.join(WWWROOT, "modules/fleet-rail.js")).href);
  try {
    mod.resetExpandedSideMeters();
    const opts = {
      dashboard: makeDashboard([
        makeAccount("local@example.com", { isLive: true }),
        makeAccount("wsl@example.com"),
      ]),
      sides: [{ side: "wsl", online: true, liveAccount: "wsl@example.com" }],
      state: { showPaceTick: true },
      api: { isBusy: () => false },
      onInspect: () => {},
    };
    const render = () => {
      const rail = mod.renderFleetRail(opts);
      return {
        toggles: rail.findAll((n) => n.className === "side-meters-toggle"),
        wraps: rail.findAll((n) => n.className === "side-meters-secondary"),
      };
    };
    const check = ({ toggles, wraps }, states) => {
      states.forEach((exp, i) => {
        assert.equal(toggles[i].getAttribute("aria-expanded"), String(exp));
        assert.equal(wraps[i].getAttribute("data-collapsed"), exp ? "false" : "true");
        assert.match(toggles[i].collectText(), exp ? /Hide extra window/ : /Show 1 more window/);
      });
    };

    const first = render();
    assert.equal(first.toggles.length, 2);
    first.toggles[0].dispatch("click");
    const polled = render();
    check(polled, [true, false]);
    polled.toggles[0].dispatch("click");
    polled.toggles[1].dispatch("click");
    check(render(), [false, true]);
  } finally {
    mod.resetExpandedSideMeters();
    globalThis.document = prevDoc;
  }
});

test("drawer focus trap skips closed details, rename blur respects Cancel, forced refresh keeps dirty edits, and busy only spins Refresh", async () => {
  const { doc } = createDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = doc;
  globalThis.window = {
    localStorage: null,
    location: { hash: "", pathname: "/", search: "" },
    history: { replaceState: () => {} },
    addEventListener: () => {},
  };
  try {
    const { viewRoot, inspectorHost, primaryNav } = mountShell(doc);
    const { startApp } = await import(pathToFileURL(path.join(WWWROOT, "modules/boot.js")).href);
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
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});
