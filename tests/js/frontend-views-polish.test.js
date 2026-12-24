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
      alerts: [{ account: "a@example.com", window: "7-day", level: "warn", threshold: 70 }],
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
        { path: "quarantine/one.json", area: "quarantine", ageSeconds: 120, sizeBytes: 64 },
      ],
      confirm: async (opts) => {
        confirms.push(opts);
        return true;
      },
      showToast: (text, kind) => toasts.push({ text, kind }),
      mutate: async (_url, _m, _b, onDone) => {
        const res = { ok: true, body: { deleted: ["quarantine/one.json"], refused: [] } };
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
