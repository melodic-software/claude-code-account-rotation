const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");
const { pathToFileURL } = require("node:url");
const {
  WWWROOT,
  NOW,
  makeAccount,
  createFakeDom,
  makeStubApi,
  makeSampleDashboard,
} = require("./wave4-test-harness.js");

const loadMod = (rel) => import(pathToFileURL(path.join(WWWROOT, "modules", rel)).href);

async function withDom(fn) {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = {
    localStorage: null,
    matchMedia: () => ({ matches: false }),
  };
  try {
    return await fn(fakeDocument);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
}

test("assign-view persists billing-safety checkboxes across rerenders, disables Clear edits at 0 edits, and shows zero-match empty state", async () => {
  await withDom(async () => {
    const { createAssignView } = await loadMod("views/assign-view.js");
    const { DEFAULT_VIEW_V2 } = await loadMod("store.js");
    const acct = makeAccount("ci@example.com", {
      roster: {
        alias: "CI",
        ciRoles: [],
        ciTokenStoredOn: "2026-12-01",
        consoleApiKeySetOn: "2026-12-01",
      },
      usage: {
        capturedAt: new Date(NOW).toISOString(),
        limits: [],
        credits: { enabled: null },
      },
    });
    const dashboard = {
      ...makeSampleDashboard([acct]),
      laneCatalog: {
        configured: true,
        roles: [
          {
            prefix: "INTAKE",
            organization: "octo",
            tokenSecret: "INTAKE_CLAUDE_CODE_OAUTH_TOKEN",
            keySecret: "INTAKE_CLAUDE_API_KEY",
            keyed: true,
          },
        ],
      },
    };
    const view = createAssignView();
    const render = () =>
      view.render({
        dashboard,
        sides: [],
        state: { ...DEFAULT_VIEW_V2 },
        policy: {},
        api: makeStubApi(),
        onStateChange: () => {},
        onRerender: () => {},
      });

    let dom = render();
    const clearBtn0 = dom.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Clear edits",
    )[0];
    assert.equal(clearBtn0.disabled, true);
    assert.equal(clearBtn0.title, "No unsaved edits");

    const rowSelect = dom.findAll(
      (n) =>
        n.tagName === "SELECT" && String(n.getAttribute("aria-label") || "").startsWith("Move "),
    )[0];
    rowSelect.value = "ci@example.com";
    rowSelect.dispatch("change");
    assert.equal(clearBtn0.disabled, false);

    const gateBoxes = dom
      .findAll((n) => n.className === "cost-gate")[0]
      .findAll((n) => n.tagName === "INPUT" && n.type === "checkbox");
    assert.ok(gateBoxes.length >= 1);
    gateBoxes[0].checked = true;
    gateBoxes[0].dispatch("change");

    dom = render();
    const gateBoxesAfter = dom
      .findAll((n) => n.className === "cost-gate")[0]
      .findAll((n) => n.tagName === "INPUT" && n.type === "checkbox");
    assert.equal(
      gateBoxesAfter[0].checked,
      true,
      "billing-safety checkbox must survive SSE rerender",
    );

    const search = dom.querySelector('[data-focus-key="assign-search"]');
    search.value = "does-not-exist";
    search.dispatch("input");
    dom = render();
    assert.match(dom.collectText(), /No roles match the active filter\./);
    assert.ok(dom.findAll((n) => n.tagName === "BUTTON" && n.textContent === "Reset filters")[0]);
  });
});

test("fleet-view deduplicates Usage Alerts with Burn queue link, preserves draft machine label, and wraps Pair dialog body", async () => {
  await withDom(async (doc) => {
    const { createFleetView } = await loadMod("views/fleet-view.js");
    let switchedTo = null;
    const dashboard = {
      ...makeSampleDashboard([makeAccount("a@example.com")]),
      alerts: [
        {
          account: "a@example.com",
          window: "7-day",
          level: "warn",
          threshold: 70,
        },
      ],
    };
    const view = createFleetView();
    const render = () =>
      view.render({
        dashboard,
        sides: [],
        remoteControl: { running: false },
        state: {},
        policy: {},
        api: makeStubApi(),
        onStateChange: (patch) => {
          switchedTo = patch;
        },
        onInspect: () => {},
        onRerender: () => {},
      });

    let dom = render();
    const reviewBtn = dom.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Review in Burn queue",
    )[0];
    assert.ok(reviewBtn, "Fleet shows compact Usage Alerts link instead of full duplicate card");
    reviewBtn.dispatch("click");
    assert.deepEqual(switchedTo, { tab: "burn" });

    assert.ok(
      dom.findAll((n) => n.tagName === "BUTTON" && n.textContent === "Inspect status JSON")[0],
    );

    const labelInput = dom.querySelector('[data-focus-key="fleet-machine-label"]');
    labelInput.value = "Unsaved Draft";
    labelInput.dispatch("input");
    dom = render();
    assert.equal(
      dom.querySelector('[data-focus-key="fleet-machine-label"]').value,
      "Unsaved Draft",
      "unsaved machine label must survive rerender",
    );

    const pairBtn = dom.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Pair a machine"),
    )[0];
    pairBtn.dispatch("click");
    const dialog = doc.body.findAll((n) => n.tagName === "DIALOG")[0];
    assert.ok(dialog);
    assert.equal(dialog.findAll((n) => n.className === "confirm-dialog-body").length, 1);
    assert.equal(dialog.getAttribute("aria-describedby"), "pair-dialog-intro");
  });
});

test("accounts-view disables Delete selected at 0, uses singular Delete file CTA, and adds Clear filter on history empty state", async () => {
  await withDom(async () => {
    const { createAccountsView } = await loadMod("views/accounts-view.js");
    const { DEFAULT_VIEW_V2 } = await loadMod("store.js");
    const confirms = [];
    const toasts = [];
    const api = makeStubApi({
      fetchOldCredentials: async () => [
        {
          path: "quarantine/one.json",
          area: "quarantine",
          ageSeconds: 120,
          sizeBytes: 64,
        },
      ],
      confirm: async (opts) => {
        confirms.push(opts);
        return true;
      },
      showToast: (text, kind) => toasts.push({ text, kind }),
      mutate: async (_url, _m, _b, onDone) => {
        const res = {
          ok: true,
          body: { deleted: ["quarantine/one.json"], refused: [] },
        };
        onDone?.(res);
        return res;
      },
    });
    const view = createAccountsView();
    const render = () =>
      view.render({
        dashboard: makeSampleDashboard([makeAccount("a@example.com")]),
        sides: [],
        state: { ...DEFAULT_VIEW_V2 },
        policy: {},
        api,
        onStateChange: () => {},
        onInspect: () => {},
        onAddAccount: () => {},
        onRerender: () => {},
      });

    let dom = render();
    dom
      .findAll((n) => n.tagName === "BUTTON" && n.textContent === "Scan files")[0]
      .dispatch("click");
    await new Promise((r) => setImmediate(r));
    dom = render();

    const delBtn = dom.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Delete selected"),
    )[0];
    assert.equal(delBtn.disabled, true);
    assert.equal(delBtn.title, "Select files to delete");

    const box = dom
      .findAll((n) => n.className === "cleanup-row")[0]
      .findAll((n) => n.type === "checkbox")[0];
    box.checked = true;
    box.dispatch("change");
    assert.equal(delBtn.disabled, false);

    delBtn.dispatch("click");
    await new Promise((r) => setImmediate(r));
    await new Promise((r) => setImmediate(r));
    assert.equal(confirms[0].confirmLabel, "Delete file");
    assert.equal(toasts[0].text, "Deleted 1 old credential file.");
  });
});

test("ledger-grid sets aria-colspan, omits aria-controls when collapsed, hides scroll hint initially, and fleet-strip respects reduced motion", async () => {
  await withDom(async () => {
    const { renderLedgerGrid } = await loadMod("ledger-grid.js");
    const { renderFleetStrip } = await loadMod("fleet-strip.js");
    const { buildFiltersFlyout } = await loadMod("ledger-filters.js");
    const { DEFAULT_VIEW_V2 } = await loadMod("store.js");

    const acct = makeAccount("a@example.com");
    const dash = makeSampleDashboard([acct]);
    const grid = renderLedgerGrid({
      items: [
        {
          account: acct,
          hidden: false,
          groupHeading: { key: "usable", label: "Usable", count: 1 },
        },
      ],
      dashboard: dash,
      sides: [],
      state: { ...DEFAULT_VIEW_V2, expandedEmail: null, group: true },
      policy: {},
      api: makeStubApi(),
      onStateChange: () => {},
      onInspect: () => {},
    });

    const expandBtn = grid.findAll((n) => n.className === "row-expand-btn")[0];
    assert.equal(expandBtn.getAttribute("aria-expanded"), "false");
    assert.equal(expandBtn.getAttribute("aria-controls"), null);

    const groupCell = grid.findAll((n) => n.className.includes("ledger-group"))[0].children[0];
    assert.equal(groupCell.getAttribute("aria-colspan"), "6");

    const flyout = buildFiltersFlyout({
      dashboard: dash,
      state: { ...DEFAULT_VIEW_V2 },
      onStateChange: () => {},
      filterFlyoutOpen: true,
      counts: { all: 1, usable: 1, attention: 0, spent: 0, paused: 0 },
      includeRailToggle: true,
    });
    const groups = flyout.findAll((n) => n.getAttribute("role") === "group");
    assert.ok(groups.length >= 4);
    assert.ok(groups.every((g) => Boolean(g.getAttribute("aria-labelledby"))));

    globalThis.window.matchMedia = () => ({ matches: true });
    let scrollBehavior = null;
    const peers = [1, 2, 3, 4].map((i) => ({
      machineId: `p${i}`,
      label: `Peer ${i}`,
      online: true,
      sides: [{ side: "linux", online: true, liveAccount: null }],
    }));
    const strip = renderFleetStrip({
      dashboard: { ...makeSampleDashboard([acct]), remotePeers: peers },
      sides: [{ side: "wsl", online: false, canStart: true, liveAccount: null }],
      state: { ...DEFAULT_VIEW_V2, selectedMachine: "all" },
      policy: {},
      api: makeStubApi(),
      onInspect: () => {},
    });
    const track = strip.findAll((n) => n.className === "fleet-strip-track")[0];
    track.scrollBy = (opts) => {
      scrollBehavior = opts.behavior;
    };
    const nextScrollBtn = strip.findAll((n) => n.dataset?.dir === "next")[0];
    nextScrollBtn.dispatch("click");
    assert.equal(scrollBehavior, "auto");

    const startBtn = strip.findAll((n) => n.dataset?.actionKey === "start:wsl")[0];
    assert.ok(startBtn, "Start side button has data-action-key");
  });
});

test("accounts-view Delete selected sends POST /api/old-credentials/delete once without nested runAction double-lock", async () => {
  await withDom(async () => {
    const { createAccountsView } = await loadMod("views/accounts-view.js");
    const { DEFAULT_VIEW_V2 } = await loadMod("store.js");
    const inFlight = new Set();
    const sent = [];
    const toasts = [];
    const runAction = async (key, work) => {
      if (key && inFlight.has(key)) {
        return { skipped: true };
      }
      if (key) {
        inFlight.add(key);
      }
      try {
        return await work();
      } finally {
        if (key) {
          inFlight.delete(key);
        }
      }
    };
    const api = makeStubApi({
      fetchOldCredentials: async () => [
        {
          path: "quarantine/one.json",
          area: "quarantine",
          ageSeconds: 120,
          sizeBytes: 64,
        },
      ],
      confirm: async () => true,
      showToast: (text, kind) => toasts.push({ text, kind }),
      isActionInFlight: (key) => inFlight.has(key),
      runAction,
      mutate: (url, method, body, onDone, actionKey) =>
        runAction(actionKey || `${method}:${url}`, async () => {
          sent.push({ url, method, body, actionKey });
          onDone?.({ ok: true, body: { deleted: body.paths, refused: [] } });
        }),
    });

    const view = createAccountsView();
    const render = () =>
      view.render({
        dashboard: makeSampleDashboard([makeAccount("a@example.com")]),
        sides: [],
        state: { ...DEFAULT_VIEW_V2 },
        policy: {},
        api,
        onStateChange: () => {},
        onInspect: () => {},
        onAddAccount: () => {},
        onRerender: () => {},
      });

    let dom = render();
    dom
      .findAll((n) => n.tagName === "BUTTON" && n.textContent === "Scan files")[0]
      .dispatch("click");
    await new Promise((r) => setImmediate(r));
    dom = render();

    const box = dom
      .findAll((n) => n.className === "cleanup-row")[0]
      .findAll((n) => n.type === "checkbox")[0];
    box.checked = true;
    box.dispatch("change");

    const delBtn = dom.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Delete selected"),
    )[0];
    delBtn.dispatch("click");
    await new Promise((r) => setImmediate(r));
    await new Promise((r) => setImmediate(r));

    assert.equal(sent.length, 1);
    assert.equal(sent[0].url, "/api/old-credentials/delete");
    assert.equal(sent[0].method, "POST");
    assert.equal(toasts[0].kind, "ok");

    inFlight.add("accounts:delete-old-creds");
    delBtn.dispatch("click");
    await new Promise((r) => setImmediate(r));
    await new Promise((r) => setImmediate(r));
    inFlight.delete("accounts:delete-old-creds");
    assert.equal(sent.length, 1);
    assert.equal(toasts.at(-1).kind, "error");
  });
});

test("fleet-peers preserves toggle and scope when api.mutate calls onDone({ok:true}) and resolves undefined, and re-enables Pair on reject/skip", async () => {
  await withDom(async (doc) => {
    const { buildThisMachineCard, buildPairedMachinesCard } = await loadMod("views/fleet-peers.js");
    const dashboard = makeSampleDashboard([makeAccount("a@example.com")]);
    const config = {
      machineId: "local-1",
      machineLabel: "Local",
      syncPaused: false,
      apiKeyAutoRotationEnabled: false,
      remotePeers: [
        {
          machine: "peer-1",
          label: "Peer 1",
          scope: "fullOperator",
          paused: false,
          online: true,
        },
      ],
    };

    let mode = "ok";
    const api = makeStubApi({
      mutate: async (_url, _method, _body, onDone) => {
        if (mode === "ok") {
          onDone?.({ ok: true, body: {} });
          return undefined;
        }
        if (mode === "skipped") {
          return { skipped: true };
        }
        if (mode === "reject") {
          throw new Error("network timeout");
        }
        onDone?.({ ok: false, body: { error: "denied" } });
        return undefined;
      },
    });

    const machineCard = buildThisMachineCard({ config, dashboard, api });
    const isoBox = machineCard.findAll((n) => n.tagName === "INPUT" && n.type === "checkbox")[0];
    isoBox.checked = true;
    isoBox.dispatch("change");
    await new Promise((r) => setImmediate(r));
    assert.equal(
      isoBox.checked,
      true,
      "successful toggle must stay checked when mutate resolves undefined",
    );

    mode = "fail";
    isoBox.checked = false;
    isoBox.dispatch("change");
    await new Promise((r) => setImmediate(r));
    assert.equal(isoBox.checked, true, "failed toggle must revert");

    mode = "ok";
    const peersCard = buildPairedMachinesCard({
      config,
      dashboard,
      sides: [],
      policy: {},
      api,
      at: NOW,
      testResults: {},
    });
    const scopeSelect = peersCard.findAll((n) => n.className.includes("remote-peer-scope"))[0];
    scopeSelect.value = "readOnlyTelemetry";
    scopeSelect.dispatch("change");
    await new Promise((r) => setImmediate(r));
    assert.equal(
      scopeSelect.value,
      "readOnlyTelemetry",
      "successful scope change must not revert when mutate resolves undefined",
    );

    mode = "skipped";
    scopeSelect.value = "fullOperator";
    scopeSelect.dispatch("change");
    await new Promise((r) => setImmediate(r));
    assert.equal(scopeSelect.value, "readOnlyTelemetry", "skipped scope change must revert");

    const pairBtn = peersCard.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Pair a machine"),
    )[0];
    pairBtn.dispatch("click");
    const dialog = doc.body.findAll((n) => n.tagName === "DIALOG")[0];
    const area = dialog.findAll((n) => n.tagName === "TEXTAREA")[0];
    const submitBtn = dialog.findAll((n) => n.tagName === "BUTTON" && n.type === "submit")[0];
    const form = dialog.findAll((n) => n.tagName === "FORM")[0];
    area.value = JSON.stringify({
      machine: "laptop-01",
      label: "Laptop",
      baseUrl: "https://peer-a.example.test:48215",
      pinnedPublicKey: "v1:abcdefghijklmnopqrstuvwxyz",
    });
    area.dispatch("input");
    assert.equal(submitBtn.disabled, false);

    mode = "reject";
    form.dispatch("submit", { preventDefault: () => {} });
    await new Promise((r) => setImmediate(r));
    assert.equal(submitBtn.disabled, false, "Pair submit button must re-enable after rejection");

    mode = "skipped";
    form.dispatch("submit", { preventDefault: () => {} });
    await new Promise((r) => setImmediate(r));
    assert.equal(submitBtn.disabled, false, "Pair submit button must re-enable after skipped lock");
  });
});

test("fleet-view formats local times via format.js, locks loading diagnostics buttons against syncActionButtons, shows Retrying..., and forwards status AbortSignal", async () => {
  await withDom(async (doc) => {
    const { createFleetView } = await loadMod("views/fleet-view.js");
    const { attachStudioApi } = await loadMod("studio-api.js");
    const { syncActionButtons } = await loadMod("studio-drawer.js");

    let resolveConfig;
    let resolveDiag;
    const statusSignals = [];
    let configCalls = 0;

    const getHandlers = {
      "/api/fleet/config": () => {
        configCalls += 1;
        return configCalls === 1
          ? Promise.resolve({ ok: false, status: 503, body: { error: "unavailable" } })
          : new Promise((resolve) => {
              resolveConfig = resolve;
            });
      },
      "/api/diagnostics": () =>
        new Promise((resolve) => {
          resolveDiag = resolve;
        }),
      "/api/status": (opts) => {
        statusSignals.push(opts?.signal || null);
        return new Promise(() => {});
      },
    };

    const api = makeStubApi({
      send: (url, method, _body, opts) => {
        const handler = method === "GET" ? getHandlers[url] : null;
        return handler ? handler(opts) : Promise.resolve({ ok: true, status: 200, body: {} });
      },
    });
    attachStudioApi(api);

    const view = createFleetView();
    let currentDom = null;
    const rerender = () => {
      currentDom = view.render({
        dashboard: makeSampleDashboard([makeAccount("a@example.com")]),
        sides: [],
        remoteControl: { running: false },
        state: {},
        policy: {},
        api,
        onStateChange: () => {},
        onInspect: () => {},
        onRerender: rerender,
        onBackgroundRerender: rerender,
      });
      doc.body.replaceChildren(currentDom);
    };

    rerender();
    await new Promise((r) => setImmediate(r));
    await new Promise((r) => setImmediate(r));

    const retryBtn = currentDom.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Retry",
    )[0];
    assert.ok(retryBtn);
    retryBtn.dispatch("click");
    const retryingBtn = currentDom.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Retrying...",
    )[0];
    assert.ok(retryingBtn, "foreground reloadConfig must immediately render Retrying...");
    assert.equal(retryingBtn.disabled, true);
    resolveConfig({
      ok: true,
      status: 200,
      body: { machineId: "m1", remotePeers: [] },
    });
    await new Promise((r) => setImmediate(r));

    const loadDiagBtn = currentDom.findAll((n) => n.dataset?.actionKey === "fleet:diagnostics")[0];
    loadDiagBtn.dispatch("click");
    const loadingDiagBtn = currentDom.findAll(
      (n) => n.dataset?.actionKey === "fleet:diagnostics",
    )[0];
    assert.equal(loadingDiagBtn.disabled, true);
    assert.equal(loadingDiagBtn.getAttribute("data-base-disabled"), "true");

    syncActionButtons(new Set());
    assert.equal(
      loadingDiagBtn.disabled,
      true,
      "syncActionButtons must not unlock fleet:diagnostics while local loading is active",
    );

    resolveDiag({
      ok: true,
      status: 200,
      body: {
        entries: [
          {
            timestamp: "2026-12-24T12:34:56Z",
            level: "info",
            category: "app",
            message: "ok",
          },
          {
            timestamp: "not-a-date",
            level: "warn",
            category: "app",
            message: "fallback",
          },
        ],
      },
    });
    await new Promise((r) => setImmediate(r));
    await new Promise((r) => setImmediate(r));

    const ringItems = currentDom.findAll((n) => n.className === "diag-ring-entry");
    assert.equal(ringItems.length, 2);
    assert.match(ringItems[0].children[0].textContent, /^\d{2}:\d{2}:\d{2}$/);
    assert.equal(ringItems[1].children[0].textContent, "not-a-date");

    const statusBtn = currentDom.findAll((n) => n.dataset?.actionKey === "fleet:status-json")[0];
    statusBtn.dispatch("click");
    const loadingStatusBtn = currentDom.findAll(
      (n) => n.dataset?.actionKey === "fleet:status-json",
    )[0];
    assert.equal(loadingStatusBtn.getAttribute("data-base-disabled"), "true");
    syncActionButtons(new Set());
    assert.equal(loadingStatusBtn.disabled, true);
    assert.equal(statusSignals.length, 1);
    assert.ok(statusSignals[0], "fetchCompactStatus must forward AbortSignal to api.send");
    assert.equal(statusSignals[0].aborted, false);

    loadingStatusBtn.dispatch("click");
    assert.equal(statusSignals.length, 2);
    assert.equal(
      statusSignals[0].aborted,
      true,
      "superseded status request must abort previous signal",
    );
  });
});

test("assign-view Load lane catalog leaves zero spinner and disabled=false after refused refresh with real syncActionButtons", async () => {
  await withDom(async (doc) => {
    const { createAssignView } = await loadMod("views/assign-view.js");
    const { syncActionButtons } = await loadMod("studio-drawer.js");
    const { DEFAULT_VIEW_V2 } = await loadMod("store.js");

    const origQsa = doc.querySelectorAll.bind(doc);
    doc.querySelectorAll = (selector) =>
      selector === "[data-action-key]"
        ? doc.body.findAll((n) =>
            Boolean(n.dataset?.actionKey || n.getAttribute?.("data-action-key")),
          )
        : origQsa(selector);

    const inFlight = new Set();
    const toasts = [];
    const notifyBusy = () => syncActionButtons(inFlight);
    const api = makeStubApi({
      isActionInFlight: (key) => inFlight.has(key),
      showToast: (text, kind) => toasts.push({ text, kind }),
      send: async () => ({ ok: false, status: 500, body: { error: "GitHub unavailable" } }),
      runAction: async (key, work) => {
        if (inFlight.has(key)) return { skipped: true };
        inFlight.add(key);
        notifyBusy();
        try {
          return await work();
        } finally {
          inFlight.delete(key);
          notifyBusy();
        }
      },
    });

    const dashboard = {
      ...makeSampleDashboard([makeAccount("ci@example.com")]),
      laneCatalog: { configured: true, roles: [], error: "network" },
    };
    const view = createAssignView();
    const dom = view.render({
      dashboard,
      sides: [],
      state: { ...DEFAULT_VIEW_V2 },
      policy: {},
      api,
      onStateChange: () => {},
      onRerender: () => {},
    });
    doc.body.replaceChildren(dom);

    const loadBtn = dom.findAll((n) => n.dataset?.actionKey === "assign:load-catalog")[0];
    assert.ok(loadBtn);
    loadBtn.dispatch("click");
    await new Promise((r) => setImmediate(r));
    await new Promise((r) => setImmediate(r));

    assert.equal(loadBtn.disabled, false);
    assert.equal(loadBtn.getAttribute("aria-busy"), null);
    assert.equal(
      loadBtn.findAll((n) => String(n.className || "").includes("spinner")).length,
      0,
      "refused catalog refresh must not leave a stuck .spinner child",
    );
    assert.equal(toasts[0].kind, "error");
  });
});

test("killSwitchRows reports rawValue=unknown on error and assign-checks renders statusDetail visibly", async () => {
  await withDom(async () => {
    const { killSwitchRows } = await loadMod("assign-logic.js");
    const { buildKillSwitchesCard } = await loadMod("views/assign-checks.js");

    const lastCheck = {
      killSwitches: [
        {
          name: "AUTOMATION_LANES_ENABLED",
          owner: "octo",
          scope: "organization",
          exists: false,
          value: null,
          state: null,
          error: "GitHub answered HTTP 403",
          writable: true,
          toggleValue: null,
        },
      ],
    };
    const [row] = killSwitchRows(lastCheck);
    assert.equal(row.value, "unknown");
    assert.match(row.text, /Error \(unknown\)/);

    const card = buildKillSwitchesCard({
      lastCheck,
      checkOrg: "octo",
      api: makeStubApi(),
      onRerender: () => {},
      onClose: () => {},
    });
    const detail = card.findAll((n) => String(n.className || "").includes("ks-error-detail"))[0];
    assert.ok(detail);
    assert.equal(detail.textContent, "Could not be read: GitHub answered HTTP 403");
  });
});

test("drawer-secrets API key panel attaches aria-invalid only for missing-key errors, not billing questions", async () => {
  await withDom(async (doc) => {
    const { buildApiKeyPanel } = await loadMod("drawer-secrets.js");
    const acct = makeAccount("billing@example.com", {
      roster: {
        alias: "Billing",
        ciRoles: [],
        consoleApiKeySetOn: "2026-12-01",
      },
      usage: { capturedAt: new Date(NOW).toISOString(), limits: [], credits: { enabled: null } },
    });
    const dashboard = {
      ...makeSampleDashboard([acct]),
      laneCatalog: {
        configured: true,
        roles: [
          {
            prefix: "INTAKE",
            organization: "octo",
            tokenSecret: "INTAKE_CLAUDE_CODE_OAUTH_TOKEN",
            keySecret: "INTAKE_CLAUDE_API_KEY",
            keyed: true,
          },
        ],
      },
    };
    const panel = buildApiKeyPanel({
      account: acct,
      admin: false,
      dashboard,
      api: makeStubApi(),
      onClose: () => {},
      onRerender: () => {},
      onSwitchToAdmin: () => {},
    });
    doc.body.appendChild(panel);
    const form = panel.findAll((n) => n.tagName === "FORM")[0];
    const keyInput = form.findAll((n) => n.tagName === "INPUT" && n.type === "password")[0];
    const roleBox = form.findAll((n) => n.tagName === "INPUT" && n.type === "checkbox")[0];

    form.dispatch("submit", { preventDefault: () => {} });
    assert.equal(keyInput.getAttribute("aria-invalid"), "true");

    doc.activeElement = roleBox;
    roleBox.checked = true;
    roleBox.dispatch("change");
    form.dispatch("submit", { preventDefault: () => {} });
    assert.equal(keyInput.getAttribute("aria-invalid"), null);
    assert.notEqual(doc.activeElement, keyInput);
  });
});

test("fleet-view groups usage alerts by account and avoids pre-fetch rerender on non-error reloadConfig", async () => {
  await withDom(async () => {
    const { createFleetView } = await loadMod("views/fleet-view.js");
    const acct = makeAccount("a@example.com");
    const dashboard = {
      ...makeSampleDashboard([acct]),
      alerts: [
        { account: "a@example.com", window: "5-hour", level: "warn", percent: 60, threshold: 50 },
        {
          account: "a@example.com",
          window: "7-day",
          level: "critical",
          percent: 95,
          threshold: 90,
        },
      ],
    };

    let resolveSecond;
    let configCalls = 0;
    const api = makeStubApi({
      send: (url) => {
        if (url === "/api/fleet/config") {
          configCalls += 1;
          if (configCalls === 1) {
            return Promise.resolve({
              ok: true,
              status: 200,
              body: { machineId: "m1", remotePeers: [] },
            });
          }
          return new Promise((resolve) => {
            resolveSecond = resolve;
          });
        }
        return Promise.resolve({ ok: true, status: 200, body: {} });
      },
    });

    const view = createFleetView();
    let rerenders = 0;
    const render = () =>
      view.render({
        dashboard,
        sides: [],
        remoteControl: { running: false },
        state: {},
        policy: {},
        api,
        onStateChange: () => {},
        onInspect: () => {},
        onRerender: () => {
          rerenders += 1;
        },
        onBackgroundRerender: () => {
          rerenders += 1;
        },
      });

    const dom = render();
    assert.match(dom.collectText(), /1 active usage alert\./);
    await new Promise((r) => setImmediate(r));
    await new Promise((r) => setImmediate(r));
    const beforeSaveReload = rerenders;

    view.reloadConfig();
    assert.equal(
      rerenders,
      beforeSaveReload,
      "non-error reloadConfig must not trigger immediate pre-fetch rerender",
    );
    resolveSecond({ ok: true, status: 200, body: { machineId: "m1", remotePeers: [] } });
    await new Promise((r) => setImmediate(r));
    assert.equal(rerenders, beforeSaveReload + 1);
  });
});
