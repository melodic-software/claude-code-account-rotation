const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { pathToFileURL } = require("node:url");
const {
  WWWROOT,
  NOW,
  makeAccount,
  createFakeDom,
  makeStubApi,
  mountShellDom,
  makeSampleDashboard,
} = require("./wave4-test-harness.js");
const { DEFAULT_VIEW_V2 } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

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
      pathToFileURL(path.join(WWWROOT, "modules/ledger-filters.js")).href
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
