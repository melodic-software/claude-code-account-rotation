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
} = require("./wave4-test-harness.js");

function loadMod(relPath) {
  return import(pathToFileURL(path.join(WWWROOT, "modules", relPath)).href);
}

function collectNodes(root, predicate, acc = []) {
  if (!root || typeof root !== "object") {
    return acc;
  }
  if (predicate(root)) {
    acc.push(root);
  }
  for (const child of root.children || []) {
    collectNodes(child, predicate, acc);
  }
  return acc;
}

function textOf(node) {
  if (!node) {
    return "";
  }
  if (typeof node === "string") {
    return node;
  }
  const own = node.textContent || "";
  const kids = (node.children || []).map(textOf).join(" ");
  return `${own} ${kids}`.trim();
}

async function withFakeDom(fn) {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    return await fn(fakeDocument);
  } finally {
    globalThis.document = prevDoc;
  }
}

test("index.html renders skip-link as first child of body", () => {
  const html = fs.readFileSync(path.join(WWWROOT, "index.html"), "utf8");
  const bodyMatch = /<body>\s*([^\n]+)/.exec(html);
  assert.ok(bodyMatch, "body tag must exist");
  assert.equal(
    bodyMatch[1].trim(),
    '<a class="skip-link" href="#view-root">Skip to main content</a>',
  );
});

test("explainer.js creates native popover=auto triggers and invokes optional action links", async () => {
  const { createExplainerButton } = await import(
    "../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/ui/explainer.js"
  );
  await withFakeDom(() => {
    let linked = 0;
    let hidden = 0;
    const wrap = createExplainerButton({
      id: "exp-custom",
      topic: "custom",
      title: "Custom policy",
      lines: ["Line one", "Line two"],
      linkLabel: "Open Studio",
      onLink: () => {
        linked += 1;
      },
    });
    const trigger = collectNodes(wrap, (n) => n.className === "explainer-trigger")[0];
    const pop = collectNodes(wrap, (n) => n.className === "explainer-popover")[0];
    const linkBtn = collectNodes(wrap, (n) => n.className.includes("explainer-link"))[0];
    assert.ok(trigger);
    assert.ok(pop);
    assert.equal(trigger.getAttribute("popovertarget"), "exp-custom");
    assert.equal(trigger.getAttribute("aria-label"), "Custom policy");
    assert.equal(pop.id, "exp-custom");
    assert.equal(pop.getAttribute("popover"), "auto");
    assert.match(textOf(pop), /Line one/);
    assert.match(textOf(pop), /Line two/);

    let stopped = false;
    trigger.dispatch("click", {
      stopPropagation: () => {
        stopped = true;
      },
    });
    assert.equal(stopped, true);

    pop.hidePopover = () => {
      hidden += 1;
    };
    linkBtn.dispatch("click", { stopPropagation: () => {} });
    assert.equal(linked, 1);
    assert.equal(hidden, 1);
  });
});

test("4-tier staleness helpers honor policy.staleThresholdMinutes and default to 30m", async () => {
  const {
    recommended,
    switchPrompts,
    promptWording,
    stale,
    staleTier,
    staleThresholdSeconds,
    asOf,
  } = await loadMod("domain.js");
  const { arrange, filterCounts } = await loadMod("roles.js");
  const { buildArrangedItems } = await loadMod("ledger-filters.js");
  const { DEFAULT_VIEW_V2 } = await loadMod("store.js");
  assert.equal(staleThresholdSeconds(), 1800);
  assert.equal(staleThresholdSeconds(60), 3600);

  assert.equal(staleTier(10 * 60), "fresh");
  assert.equal(staleTier(20 * 60), "aging");
  assert.equal(staleTier(45 * 60), "stale");
  assert.equal(staleTier(75 * 60), "critical");

  assert.equal(staleTier(45 * 60, 60), "aging");
  assert.equal(staleTier(90 * 60, 60), "stale");
  assert.equal(staleTier(130 * 60, 60), "critical");

  const captured45m = new Date(NOW - 45 * 60 * 1000).toISOString();
  const captured20m = new Date(NOW - 20 * 60 * 1000).toISOString();
  assert.equal(stale(captured45m, NOW), true);
  assert.equal(stale(captured45m, NOW, 60), false);
  assert.match(asOf(captured45m, "refresh", NOW), /may be out of date/);
  assert.doesNotMatch(asOf(captured45m, "refresh", NOW, 60), /may be out of date/);

  const makeAged = (email, capturedAt) =>
    makeAccount(email, {
      usage: {
        source: "refresh",
        capturedAt,
        limits: [
          {
            kind: "session",
            label: "5-hour",
            percent: 10,
            known: true,
            windowReset: false,
            resetsAt: new Date(NOW + 3 * 3600 * 1000).toISOString(),
          },
          {
            kind: "weekly_all",
            label: "7-day",
            percent: 20,
            known: true,
            windowReset: false,
            resetsAt: new Date(NOW + 24 * 3600 * 1000).toISOString(),
          },
        ],
      },
    });
  const acct45m = makeAged("age45@example.com", captured45m);
  const acct20m = makeAged("age20@example.com", captured20m);
  assert.equal(
    recommended([acct45m], () => true, NOW),
    null,
  );
  assert.equal(recommended([acct45m], () => true, NOW, 60)?.email, "age45@example.com");
  const liveLimited = makeAccount("live@example.com", { isLive: true, standing: "model-limited" });
  const prompts30 = switchPrompts([liveLimited, acct45m], [], NOW, 30);
  const prompts60 = switchPrompts([liveLimited, acct45m], [], NOW, 60);
  assert.equal(prompts30[0].to, null);
  assert.equal(prompts30[0].unverified, "age45@example.com");
  assert.equal(prompts60[0].to, "age45@example.com");
  assert.match(
    promptWording(prompts30[0], [liveLimited, acct45m], NOW, 45).text,
    /usage read in the last 45 min/,
  );

  const dash45 = { capturedAt: new Date(NOW).toISOString(), accounts: [acct45m], remotePeers: [] };
  const policy60 = { staleThresholdMinutes: 60 };
  assert.equal(filterCounts([acct45m], NOW, dash45, policy60).attention, 0);
  assert.equal(
    arrange([acct45m], { show: "attention", group: false }, NOW, dash45, policy60).filter(
      (item) => item.account && !item.hidden,
    ).length,
    0,
  );
  assert.equal(
    buildArrangedItems(
      [acct45m],
      { ...DEFAULT_VIEW_V2, statusFilter: "attention", group: false },
      NOW,
      dash45,
      policy60,
    ).filter((item) => !item.hidden).length,
    0,
  );

  const dash20 = { capturedAt: new Date(NOW).toISOString(), accounts: [acct20m], remotePeers: [] };
  const policy15 = { staleThresholdMinutes: 15 };
  assert.equal(filterCounts([acct20m], NOW, dash20, policy15).attention, 1);
  assert.equal(
    arrange([acct20m], { show: "attention", group: false }, NOW, dash20, policy15).filter(
      (item) => item.account && !item.hidden,
    ).length,
    1,
  );
  assert.equal(
    buildArrangedItems(
      [acct20m],
      { ...DEFAULT_VIEW_V2, statusFilter: "attention", group: false },
      NOW,
      dash20,
      policy15,
    ).filter((item) => !item.hidden).length,
    1,
  );
});

test("ledger-grid and accounts-view honor policy staleness, stamp data attributes, preserve browserProfileWarning title, and wire explainers", async () => {
  const { createAccountsView } = await loadMod("views/accounts-view.js");
  const { DEFAULT_VIEW_V2 } = await loadMod("store.js");
  await withFakeDom(() => {
    const captured45m = new Date(NOW - 45 * 60 * 1000).toISOString();
    const sharedWarn = "Shares Chrome Default profile with other@example.com; change one in Edit.";
    const acct = makeAccount("warn@example.com", {
      browserProfileWarning: sharedWarn,
      usage: {
        source: "refresh",
        capturedAt: captured45m,
        limits: [
          {
            kind: "session",
            label: "5-hour",
            percent: 10,
            known: true,
            windowReset: false,
            resetsAt: new Date(NOW + 3 * 3600 * 1000).toISOString(),
          },
          {
            kind: "weekly_all",
            label: "7-day",
            percent: 25,
            known: true,
            windowReset: false,
            resetsAt: new Date(NOW + 24 * 3600 * 1000).toISOString(),
          },
        ],
      },
    });
    const dashboard = {
      capturedAt: new Date(NOW).toISOString(),
      accounts: [acct],
      alerts: [],
      warnings: [],
      remotePeers: [],
      alertThresholds: [70, 90],
    };
    const accountsView = createAccountsView();
    const dom = accountsView.render({
      dashboard,
      sides: [],
      state: { ...DEFAULT_VIEW_V2, group: false },
      policy: { staleThresholdMinutes: 60, rotateThresholdPercent: 92, burnNowWindowHours: 24 },
      api: makeStubApi(),
      onStateChange: () => {},
      onInspect: () => {},
      onAddAccount: () => {},
      onRerender: () => {},
      filterFlyoutOpen: false,
    });

    const row = collectNodes(dom, (n) => n.dataset?.accountKey === "warn@example.com")[0];
    assert.ok(row, "account row must stamp data-account-key");
    assert.equal(row.dataset.staleTier, "aging", "45m under 60m policy must be aging, not stale");

    const sub = collectNodes(row, (n) => n.className.includes("account-sub"))[0];
    assert.ok(sub, "subline must render browserProfileWarning");
    assert.equal(sub.title, sharedWarn, "sub.title must preserve browserProfileWarning");

    const thresholdPop = collectNodes(
      dom,
      (n) => n.dataset?.explainerTopic === "thresholds" && n.getAttribute("popover") === "auto",
    )[0];
    assert.ok(thresholdPop, "pace legend must include thresholds explainer popover");
    const thresholdText = textOf(thresholdPop);
    assert.match(thresholdText, /5-hour alerts: 50% warn \/ 75% crit/);
    assert.match(thresholdText, /7-day alerts: 70% warn \/ 90% crit/);
    assert.match(thresholdText, /CI auto-rotate: 92%/);
    assert.match(thresholdText, /within 24h/);

    const matrixPop = collectNodes(
      dom,
      (n) => n.dataset?.explainerTopic === "matrix-legend" && n.getAttribute("popover") === "auto",
    )[0];
    assert.ok(matrixPop, "matrix header must include matrix legend explainer popover");
    assert.match(textOf(matrixPop), /Peer handoff/);
    assert.match(textOf(matrixPop), /Add token family/);
  });
});

test("usage-alerts.js renders ribbon and card variants, omits empty roles, and names threshold in confirm copy", async () => {
  const { buildUsageAlertsSection, buildSmartRotateConfirmBody, buildSmartRotatePayload } =
    await import("../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/ui/usage-alerts.js");

  assert.equal(
    buildSmartRotateConfirmBody({
      count: 2,
      targetAccount: "spare@example.com",
      policy: { rotateThresholdPercent: 92 },
    }),
    "No CI role is at or above the 92% auto-rotate threshold yet (alerts warn earlier at 70%/90% 7-day and 50%/75% 5-hour). Force-rotate 2 CI roles now onto spare@example.com?",
  );

  const emptyRolesPayload = buildSmartRotatePayload("stale@example.com", [], { force: true });
  assert.equal(Object.hasOwn(emptyRolesPayload, "roles"), false);
  assert.equal(emptyRolesPayload.sourceAccount, "stale@example.com");

  await withFakeDom(async () => {
    const rotated = [];
    const prompts = [];
    const hotNoRoles = makeAccount("stale-alert@example.com", {
      roster: { alias: "StaleAlert", ciRoles: [] },
    });
    const dashboard = {
      capturedAt: new Date(NOW).toISOString(),
      accounts: [hotNoRoles],
      alerts: [
        {
          account: "stale-alert@example.com",
          level: "warning",
          window: "7-day",
          percent: 72,
          threshold: 70,
        },
      ],
    };
    const api = {
      isActionInFlight: () => false,
      send: async (_path, _method, body) => ({
        ok: true,
        body: body.force
          ? { rotatedCount: 1, targetAccount: "next@example.com" }
          : { rotatedCount: 0, targetAccount: "stale-alert@example.com" },
      }),
      confirm: async (opts) => {
        prompts.push(opts.body);
        return true;
      },
      smartRotateCi: async (payload) => {
        rotated.push(payload);
      },
      runAction: (_key, work) => work(),
    };

    const ribbon = buildUsageAlertsSection({
      variant: "ribbon",
      dashboard,
      api,
      policy: { rotateThresholdPercent: 95 },
    });
    const card = buildUsageAlertsSection({
      variant: "card",
      dashboard,
      api,
      policy: { rotateThresholdPercent: 95 },
    });
    assert.equal(ribbon.className, "alerts-ribbon");
    assert.equal(card.className, "surface-card");

    const row = collectNodes(ribbon, (n) => n.dataset?.testid === "usage-alert-row")[0];
    assert.ok(row);
    assert.equal(row.dataset.alertKey, "stale-alert@example.com:warn");

    const btn = collectNodes(ribbon, (n) => n.dataset?.testid === "smart-rotate-btn")[0];
    assert.ok(btn);
    btn.dispatch("click");
    await new Promise((resolve) => setImmediate(resolve));

    assert.equal(prompts.length, 1);
    assert.match(prompts[0], /95% auto-rotate threshold yet/);
    assert.equal(rotated.length, 1);
    assert.equal(Object.hasOwn(rotated[0], "roles"), false, "never send empty roles: []");
  });
});

test("accounts-view paginates lane history newest-first with cursor, filters inline, pins cleanup-foot, and queues in-flight invalidateHousekeeping", async () => {
  const { createAccountsView } = await loadMod("views/accounts-view.js");
  const { DEFAULT_VIEW_V2 } = await loadMod("store.js");
  await withFakeDom(async () => {
    const requestedUrls = [];
    let historyCalls = 0;
    let oldCredCalls = 0;
    let blockNextHistory = false;
    let releaseBlockedHistory = null;
    const page1Entries = [
      {
        at: "2026-12-19T12:00:00Z",
        role: { tokenSecret: "REVIEWS_NEW_TOKEN", organization: "octo" },
        half: "token",
        previous: "old1@example.com",
        account: "new1@example.com",
        via: "assign",
      },
      {
        at: "2026-12-19T10:00:00Z",
        role: { tokenSecret: "REVIEWS_OLD_TOKEN", organization: "octo" },
        half: "token",
        previous: "old2@example.com",
        account: "new2@example.com",
        via: "assign",
      },
    ];
    const page2Entries = [
      {
        at: "2026-12-18T15:00:00Z",
        role: { tokenSecret: "EVALS_NEW_TOKEN", organization: "acme" },
        half: "token",
        previous: "a1@example.com",
        account: "b1@example.com",
        via: "smart-rotate",
      },
      {
        at: "2026-12-18T10:00:00Z",
        role: { tokenSecret: "EVALS_OLD_TOKEN", organization: "acme" },
        half: "token",
        previous: "a2@example.com",
        account: "b2@example.com",
        via: "smart-rotate",
      },
    ];
    const api = {
      ...makeStubApi(),
      fetchOldCredentials: async () => {
        oldCredCalls += 1;
        return [
          {
            path: "quarantine/alpha.json",
            area: "quarantine",
            ageSeconds: 3600,
            sizeBytes: 512,
          },
          {
            path: "recovery/stale/beta.json",
            area: "recovery-stale",
            ageSeconds: 7200,
            sizeBytes: 256,
          },
        ];
      },
      send: async (url) => {
        requestedUrls.push(url);
        if (url.startsWith("/api/lane-history")) {
          historyCalls += 1;
          if (blockNextHistory) {
            blockNextHistory = false;
            await new Promise((resolve) => {
              releaseBlockedHistory = resolve;
            });
          }
          if (url.includes("cursor=tok-2")) {
            return {
              ok: true,
              body: { entries: page2Entries, nextCursor: null, hasMore: false },
            };
          }
          return {
            ok: true,
            body: { entries: page1Entries, nextCursor: "tok-2", hasMore: true },
          };
        }
        return { ok: true, body: {} };
      },
    };
    const view = createAccountsView();
    const dashboard = {
      capturedAt: new Date(NOW).toISOString(),
      accounts: [makeAccount("alpha@example.com")],
      alerts: [],
      warnings: [],
      remotePeers: [],
    };
    let rerenders = 0;
    const render = () =>
      view.render({
        dashboard,
        sides: [],
        state: { ...DEFAULT_VIEW_V2 },
        policy: {},
        api,
        onStateChange: () => {},
        onInspect: () => {},
        onAddAccount: () => {},
        onRerender: () => {
          rerenders += 1;
        },
        filterFlyoutOpen: false,
      });

    let dom = render();
    await view.invalidateHousekeeping();
    assert.equal(historyCalls, 0, "invalidateHousekeeping is a no-op before first load");

    const loadHistBtn = collectNodes(
      dom,
      (n) => n.tagName === "BUTTON" && n.textContent === "Load history",
    )[0];
    loadHistBtn.dispatch("click");
    await new Promise((resolve) => setImmediate(resolve));
    assert.match(requestedUrls[0], /\/api\/lane-history\?.*limit=25/);
    assert.match(requestedUrls[0], /order=desc/);

    dom = render();
    const histList = collectNodes(dom, (n) => n.dataset?.scrollKey === "accounts-history-list")[0];
    assert.ok(histList);
    assert.equal(histList.children.length, 2);
    assert.match(textOf(histList.children[0]), /REVIEWS_NEW_TOKEN/);
    assert.match(textOf(histList.children[1]), /REVIEWS_OLD_TOKEN/);

    const moreBtn = collectNodes(
      dom,
      (n) => n.tagName === "BUTTON" && n.textContent === "Load more",
    )[0];
    assert.ok(moreBtn, "Load more button must render when hasMore is true");
    moreBtn.dispatch("click");
    await new Promise((resolve) => setImmediate(resolve));
    assert.ok(requestedUrls.some((url) => url.includes("cursor=tok-2")));

    dom = render();
    const histList2 = collectNodes(dom, (n) => n.dataset?.scrollKey === "accounts-history-list")[0];
    assert.equal(histList2.children.length, 4);
    assert.match(textOf(histList2.children[0]), /REVIEWS_NEW_TOKEN/);
    assert.match(textOf(histList2.children[1]), /REVIEWS_OLD_TOKEN/);
    assert.match(textOf(histList2.children[2]), /EVALS_NEW_TOKEN/);
    assert.match(textOf(histList2.children[3]), /EVALS_OLD_TOKEN/);

    const filterInput = collectNodes(dom, (n) => n.className === "history-filter-input")[0];
    filterInput.value = "acme";
    filterInput.dispatch("input");
    dom = render();
    const filteredList = collectNodes(
      dom,
      (n) => n.dataset?.scrollKey === "accounts-history-list",
    )[0];
    assert.equal(filteredList.children.length, 2);
    assert.match(textOf(filteredList.children[0]), /EVALS_NEW_TOKEN/);
    assert.match(textOf(filteredList.children[1]), /EVALS_OLD_TOKEN/);

    const scanBtn = collectNodes(
      dom,
      (n) => n.tagName === "BUTTON" && n.textContent === "Scan files",
    )[0];
    scanBtn.dispatch("click");
    await new Promise((resolve) => setImmediate(resolve));
    dom = render();
    const cleanupList = collectNodes(
      dom,
      (n) => n.dataset?.scrollKey === "accounts-cleanup-list",
    )[0];
    const cleanupFoot = collectNodes(dom, (n) => n.className === "cleanup-foot")[0];
    assert.ok(cleanupList);
    assert.ok(cleanupFoot);
    assert.match(textOf(cleanupFoot), /0 selected/);
    const firstBox = collectNodes(cleanupList, (n) => n.type === "checkbox")[0];
    firstBox.checked = true;
    firstBox.dispatch("change");
    assert.match(textOf(cleanupFoot), /1 selected/);

    const prevHist = historyCalls;
    const prevCreds = oldCredCalls;
    const prevRerenders = rerenders;
    blockNextHistory = true;
    const firstReload = view.invalidateHousekeeping();
    void view.invalidateHousekeeping();
    void view.invalidateHousekeeping();
    assert.equal(
      historyCalls,
      prevHist + 1,
      "concurrent invalidations must coalesce while in flight",
    );
    releaseBlockedHistory();
    await firstReload;
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(historyCalls, prevHist + 2, "queued invalidation must run one follow-up reload");
    assert.equal(oldCredCalls, prevCreds + 2);
    assert.ok(rerenders > prevRerenders);
  });
});

test("fleet-peers enriches select options, sets no-release class, shares fleet-api action keys, and updates switch key on select change", async () => {
  const { buildPairedMachinesCard } = await loadMod("views/fleet-peers.js");
  const { peerDeleteActionKey, peerPatchActionKey, peerSwitchActionKey, peerTestActionKey } =
    await loadMod("fleet-api.js");
  await withFakeDom(async () => {
    const runActions = [];
    const alpha = makeAccount("alpha@example.com", {
      peerLoggedInMachines: ["laptop-01"],
      usage: {
        source: "refresh",
        capturedAt: new Date(NOW - 5 * 60 * 1000).toISOString(),
        limits: [
          {
            kind: "weekly_all",
            label: "7-day",
            percent: 0,
            known: true,
            windowReset: false,
            resetsAt: new Date(NOW + 20 * 3600 * 1000).toISOString(),
          },
        ],
      },
      nextResetAt: new Date(NOW + 20 * 3600 * 1000).toISOString(),
    });
    const beta = makeAccount("beta@example.com", {
      parkedSessionCount: 1,
      usage: {
        source: "refresh",
        capturedAt: new Date(NOW - 5 * 60 * 1000).toISOString(),
        limits: [
          {
            kind: "weekly_all",
            label: "7-day",
            percent: 25,
            known: true,
            windowReset: false,
            resetsAt: new Date(NOW + 36 * 3600 * 1000).toISOString(),
          },
        ],
      },
      nextResetAt: new Date(NOW + 36 * 3600 * 1000).toISOString(),
    });
    const api = makeStubApi({
      runAction: async (key, work) => {
        runActions.push(key);
        return work();
      },
      send: async () => ({ ok: true, body: { reachable: true, latencyMs: 12 } }),
    });
    const card = buildPairedMachinesCard({
      config: {
        syncPaused: false,
        remotePeers: [
          {
            machine: "laptop-01",
            label: "Laptop",
            scope: "fullOperator",
            paused: false,
          },
        ],
      },
      dashboard: {
        capturedAt: new Date(NOW).toISOString(),
        accounts: [alpha, beta],
        remotePeers: [
          {
            machineId: "laptop-01",
            label: "Laptop",
            online: true,
            paused: false,
            canRemoteSwitch: true,
            sides: [{ side: "macos", online: true, liveAccount: null, canRelease: false }],
          },
        ],
      },
      sides: [],
      api,
      at: NOW,
      testResults: {},
    });

    const peerList = collectNodes(card, (n) => n.dataset?.scrollKey === "fleet-paired-peers")[0];
    assert.ok(peerList);
    const switchWrap = collectNodes(card, (n) =>
      String(n.className).includes("remote-side-switch"),
    )[0];
    assert.ok(switchWrap.className.includes("no-release"));
    const options = collectNodes(switchWrap, (n) => n.tagName === "OPTION").map(
      (n) => n.textContent,
    );
    assert.ok(
      options.some((txt) => txt === "alpha \u00b7 100% left \u00b7 20h"),
      `unexpected options: ${options.join(" | ")}`,
    );
    assert.ok(
      options.some((txt) => txt === "\u2199 beta \u00b7 75% left \u00b7 36h"),
      `unexpected options: ${options.join(" | ")}`,
    );
    const swSelect = collectNodes(switchWrap, (n) => n.tagName === "SELECT")[0];
    const swBtn = collectNodes(switchWrap, (n) => n.tagName === "BUTTON")[0];
    assert.equal(
      swBtn.dataset.actionKey,
      peerSwitchActionKey("laptop-01", "macos", "alpha@example.com"),
    );
    swSelect.value = "beta@example.com";
    swSelect.dispatch("change");
    assert.equal(
      swBtn.dataset.actionKey,
      peerSwitchActionKey("laptop-01", "macos", "beta@example.com"),
    );

    const testBtn = collectNodes(
      card,
      (n) => n.tagName === "BUTTON" && n.textContent === "Test",
    )[0];
    const pauseBtn = collectNodes(
      card,
      (n) => n.tagName === "BUTTON" && n.textContent === "Pause",
    )[0];
    const removeBtn = collectNodes(
      card,
      (n) => n.tagName === "BUTTON" && n.textContent === "Unpair",
    )[0];
    assert.equal(testBtn.dataset.actionKey, peerTestActionKey("laptop-01"));
    assert.equal(pauseBtn.dataset.actionKey, peerPatchActionKey("laptop-01"));
    assert.equal(removeBtn.dataset.actionKey, peerDeleteActionKey("laptop-01"));

    testBtn.dispatch("click");
    await new Promise((resolve) => setImmediate(resolve));
    assert.deepEqual(runActions, [peerTestActionKey("laptop-01")]);
  });
});

test("fleet-strip renders proactive Rotate button on active healthy chip when a better burn-order candidate exists", async () => {
  const { renderFleetStrip } = await loadMod("fleet-strip.js");
  await withFakeDom(() => {
    const burnFirst = makeAccount("burn-first@example.com");
    const activeLater = makeAccount("active-later@example.com", { isLive: true });
    const switched = [];
    const api = {
      ...makeStubApi(),
      switchTo: (email) => switched.push(email),
    };
    const strip = renderFleetStrip({
      dashboard: {
        capturedAt: new Date(NOW).toISOString(),
        machineId: "desk",
        machineLabel: "Desk",
        localSide: "windows",
        accounts: [burnFirst, activeLater],
        remotePeers: [],
      },
      sides: [],
      state: { selectedMachine: "local", showPaceTick: true },
      api,
      onInspect: () => {},
    });

    const rotateBtn = collectNodes(strip, (n) =>
      String(n.className).includes("side-rotate-btn"),
    )[0];
    assert.ok(rotateBtn, "active healthy chip should show proactive Rotate button");
    assert.equal(rotateBtn.textContent, "Rotate");
    assert.equal(rotateBtn.dataset.sideKey, "desk:windows");
    assert.equal(rotateBtn.dataset.actionKey, "switch:local:burn-first@example.com");
    rotateBtn.dispatch("click", { stopPropagation: () => {} });
    assert.deepEqual(switched, ["burn-first@example.com"]);

    const stripAlreadyBest = renderFleetStrip({
      dashboard: {
        capturedAt: new Date(NOW).toISOString(),
        machineId: "desk",
        machineLabel: "Desk",
        localSide: "windows",
        accounts: [activeLater, burnFirst],
        remotePeers: [],
      },
      sides: [],
      state: { selectedMachine: "local", showPaceTick: true },
      api,
      onInspect: () => {},
    });
    assert.equal(
      collectNodes(stripAlreadyBest, (n) => String(n.className).includes("side-rotate-btn")).length,
      0,
      "no proactive Rotate when active account is already first in burn order",
    );
  });
});

test("assign-view uses plain Weekly CI usage share copy, wires Avoid live holders explainer, and stamps scroll keys", async () => {
  const { createAssignView } = await loadMod("views/assign-view.js");
  const { DEFAULT_VIEW_V2 } = await loadMod("store.js");
  await withFakeDom(() => {
    const view = createAssignView();
    const dom = view.render({
      dashboard: {
        capturedAt: new Date(NOW).toISOString(),
        accounts: [makeAccount("a@example.com")],
        laneCatalog: {
          configured: true,
          roles: [
            {
              prefix: "REVIEWS",
              organization: "octo",
              tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
              keyed: false,
            },
          ],
        },
        ciLaneAttribution: [{ role: "REVIEWS", pctShare: 42, runs7d: 5 }],
        remotePeers: [],
      },
      sides: [],
      state: { ...DEFAULT_VIEW_V2 },
      policy: { rotateThresholdPercent: 95 },
      api: makeStubApi(),
      onStateChange: () => {},
      onRerender: () => {},
    });

    const attrCard = collectNodes(dom, (n) => n.dataset?.testid === "ci-attribution-card")[0];
    assert.ok(attrCard);
    const attrText = textOf(attrCard);
    assert.match(attrText, /7-day quota share by CI lane/);
    assert.equal(attrText.includes("Weekly CI usage share"), false);
    assert.equal(attrText.includes("ci_lane_usage_delta_percent"), false);
    const meter = collectNodes(attrCard, (n) => n.getAttribute("role") === "meter")[0];
    assert.ok(meter);
    assert.equal(meter.getAttribute("aria-valuenow"), "42");

    const guardPop = collectNodes(
      dom,
      (n) => n.dataset?.explainerTopic === "assign-guard" && n.getAttribute("popover") === "auto",
    )[0];
    assert.ok(guardPop);
    assert.match(textOf(guardPop), /Theme & policy studio/);

    assert.ok(collectNodes(dom, (n) => n.dataset?.scrollKey === "assign-table")[0]);
    assert.ok(collectNodes(dom, (n) => n.dataset?.scrollKey === "assign-check-results")[0]);
  });
});

test("drawer-forms and inspector-drawer annotate shared profiles, reload profiles, send acknowledgeSharedBrowserProfile in PATCH payload, and explain shared profiles", async () => {
  const { createInspectorDrawer } = await loadMod("inspector-drawer.js");
  await withFakeDom(async (doc) => {
    const host = doc.createElement("div");
    doc.body.appendChild(host);
    const patchedBodies = [];
    let currentProfiles = [
      { browser: "chrome", directory: "Profile 1", name: "Work", email: "other@example.com" },
    ];
    let refreshCount = 0;
    const api = {
      ...makeStubApi(),
      getProfiles: () => currentProfiles,
      refreshBrowserProfiles: async () => {
        refreshCount += 1;
        currentProfiles = [
          ...currentProfiles,
          { browser: "chrome", directory: "Profile 2", name: "Fresh", email: "main@example.com" },
        ];
        return currentProfiles;
      },
      mutate: async (_path, _method, body, onDone) => {
        patchedBodies.push(body);
        onDone?.({ ok: true, body: {} });
      },
    };
    const otherAcct = makeAccount("other@example.com", {
      roster: {
        alias: "OtherAcct",
        browser: "chrome",
        browserProfileDirectory: "Profile 1",
        ciRoles: [],
      },
    });
    const mainAcct = makeAccount("main@example.com", {
      browserProfileWarning: "Shares Chrome Profile 1 with other@example.com.",
      roster: {
        alias: "MainAcct",
        browser: "chrome",
        browserProfileDirectory: "Profile 1",
        acknowledgeSharedBrowserProfile: false,
        ciRoles: [],
      },
    });
    const dashboard = {
      capturedAt: new Date(NOW).toISOString(),
      refresh: { inProgress: false },
      accounts: [mainAcct, otherAcct],
      remotePeers: [],
    };
    const drawer = createInspectorDrawer(host);
    drawer.render({
      mode: "account",
      email: "main@example.com",
      dashboard,
      sides: [],
      policy: { staleThresholdMinutes: 30 },
      api,
      onClose: () => {},
    });

    const sharedPop = collectNodes(
      host,
      (n) => n.dataset?.explainerTopic === "shared-profile" && n.getAttribute("popover") === "auto",
    )[0];
    assert.ok(sharedPop, "shared-profile explainer must render beside browserProfileWarning");
    assert.match(textOf(sharedPop), /one claude\.ai session cookie per profile directory/);

    const liveAgoDd = collectNodes(host, (n) => Boolean(n.dataset?.liveAgo))[0];
    assert.ok(liveAgoDd, "Usage read row must stamp data-live-ago");

    const optionsBefore = collectNodes(host, (n) => n.tagName === "OPTION").map(
      (n) => n.textContent,
    );
    assert.ok(
      optionsBefore.some((txt) => txt.includes("(used by OtherAcct)")),
      `expected used-by annotation in options: ${optionsBefore.join(" | ")}`,
    );

    const reloadBtn = collectNodes(
      host,
      (n) => n.dataset?.actionKey === "refresh-browser-profiles",
    )[0];
    assert.ok(reloadBtn);
    reloadBtn.dispatch("click");
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(refreshCount, 1);

    const optionsAfter = collectNodes(host, (n) => n.tagName === "OPTION").map(
      (n) => n.textContent,
    );
    assert.ok(
      optionsAfter.some((txt) => txt.includes("Fresh") && txt.includes("Profile 2")),
      `expected newly reloaded profile option: ${optionsAfter.join(" | ")}`,
    );

    const ackBox = collectNodes(host, (n) => n.dataset?.testid === "ack-shared-profile")[0];
    assert.ok(ackBox);
    ackBox.checked = true;
    const form = collectNodes(host, (n) => n.tagName === "FORM")[0];
    form.dispatch("submit", { preventDefault: () => {} });
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(patchedBodies.length, 1);
    assert.equal(patchedBodies[0].acknowledgeSharedBrowserProfile, true);
  });
});

test("observeStickyNavHeight resets --sticky-nav-h to 0px in vertical sidebar mode and measures horizontal topbar", async () => {
  await withFakeDom(async () => {
    const { observeStickyNavHeight } = await loadMod("dom.js");
    const props = {};
    globalThis.document.documentElement.style.setProperty = (key, value) => {
      props[key] = value;
    };
    const shell = { dataset: { shell: "sidebar" } };
    let rect = { height: 900, width: 224 };
    const navHost = {
      closest: (sel) => (sel === "#app-shell" ? shell : null),
      getBoundingClientRect: () => rect,
    };
    const handle = observeStickyNavHeight(navHost);
    assert.equal(props["--sticky-nav-h"], "0px");

    shell.dataset.shell = "topbar";
    rect = { height: 55, width: 1440 };
    handle.sync();
    assert.equal(props["--sticky-nav-h"], "55px");

    shell.dataset.shell = "sidebar";
    rect = { height: 53, width: 900 };
    handle.sync();
    assert.equal(props["--sticky-nav-h"], "53px");

    handle.disconnect();
  });
});
