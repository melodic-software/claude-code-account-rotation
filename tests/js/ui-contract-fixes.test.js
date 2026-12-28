const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const test = require("node:test");

const { loadMod, WWWROOT } = require("./fleet-test-harness.js");

const NOW = Date.parse("2026-12-23T12:00:00Z");

class FakeNode {
  constructor(tag, text = "") {
    this.tagName = tag.toUpperCase();
    this.className = "";
    this.textContent = text;
    this.children = [];
    this.attributes = new Map();
    this.dataset = {};
    this.style = {
      setProperty(k, v) {
        this[k] = v;
      },
    };
    this.disabled = false;
    this.hidden = false;
    this.title = "";
    this.value = "";
    this.checked = false;
    this.type = "";
    this.listeners = new Map();
    this.parentNode = null;
    this.classList = {
      toggle: (cls, force) => {
        const parts = new Set(this.className.split(/\s+/).filter(Boolean));
        const add = force === undefined ? !parts.has(cls) : Boolean(force);
        if (add) {
          parts.add(cls);
        } else {
          parts.delete(cls);
        }
        this.className = Array.from(parts).join(" ");
        return add;
      },
    };
  }
  appendChild(child) {
    if (child && typeof child === "object") {
      child.parentNode = this;
      this.children.push(child);
    }
    return child;
  }
  replaceChildren(...nodes) {
    this.children = [];
    for (const node of nodes) {
      this.appendChild(node);
    }
  }
  setAttribute(name, value) {
    this.attributes.set(name, String(value));
    if (name === "id") {
      this.id = String(value);
    }
  }
  getAttribute(name) {
    return this.attributes.has(name) ? this.attributes.get(name) : null;
  }
  removeAttribute(name) {
    this.attributes.delete(name);
  }
  toggleAttribute(name, force) {
    const has = this.attributes.has(name);
    const set = force === undefined ? !has : Boolean(force);
    if (set) {
      this.setAttribute(name, "");
    } else {
      this.removeAttribute(name);
    }
    return set;
  }
  addEventListener(name, fn) {
    this.listeners.set(name, [...(this.listeners.get(name) || []), fn]);
  }
  dispatch(name, event = {}) {
    for (const fn of this.listeners.get(name) || []) {
      fn({ target: this, stopPropagation() {}, preventDefault() {}, ...event });
    }
  }
  click() {
    if (!this.disabled) {
      this.dispatch("click");
    }
  }
  querySelector() {
    return null;
  }
  findAll(pred, out = []) {
    if (pred(this)) {
      out.push(this);
    }
    for (const child of this.children) {
      if (child instanceof FakeNode) {
        child.findAll(pred, out);
      }
    }
    return out;
  }
  collectText() {
    if (this.tagName === "#TEXT") {
      return this.textContent;
    }
    const parts = this.textContent ? [this.textContent] : [];
    for (const child of this.children) {
      if (child instanceof FakeNode) {
        const text = child.collectText();
        if (text) {
          parts.push(text);
        }
      }
    }
    return parts.join(" ");
  }
}

async function withFakeDom(fn) {
  const prevDoc = globalThis.document;
  globalThis.document = {
    activeElement: null,
    documentElement: new FakeNode("html"),
    head: new FakeNode("head"),
    body: new FakeNode("body"),
    createElement: (tag) => new FakeNode(tag),
    createElementNS: (_ns, tag) => new FakeNode(tag),
    createTextNode: (text) => new FakeNode("#text", text),
    addEventListener() {},
    querySelector: () => null,
    querySelectorAll: () => [],
  };
  try {
    return await fn();
  } finally {
    globalThis.document = prevDoc;
  }
}

test("notices resolve old-credential paths against GET /api/old-credentials and surface exact refusal reasons", async () => {
  await withFakeDom(async () => {
    const { normalizeOldCredentialPath, resolveOldCredentialPath, renderActionableNotices } =
      await import("../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/notices.js");

    assert.equal(
      normalizeOldCredentialPath(
        "D:\\appdata\\ccar\\quarantine\\superseded\\alice@example.com\\id\\.credentials.json",
      ),
      "quarantine/superseded/alice@example.com/id/.credentials.json",
    );
    assert.equal(
      normalizeOldCredentialPath("/var/lib/ccar/recovery/stale/bob@example.com/.credentials.json"),
      "recovery/stale/bob@example.com/.credentials.json",
    );

    const listedRel = "quarantine/superseded/alice@example.com/7376710642f1/.credentials.json";
    const resolvedFromApi = await resolveOldCredentialPath(
      "D:\\appdata\\ccar\\quarantine\\superseded\\alice@example.com\\7376710642f1\\.credentials.json",
      {
        fetchOldCredentials: async () => [{ path: listedRel, area: "superseded" }],
      },
    );
    assert.equal(resolvedFromApi, listedRel);

    const rawWarning =
      "A superseded token family is quarantined at /tmp/ccar-appdata/quarantine/superseded/alice@example.com/7376710642f1/.credentials.json.";
    const toasts = [];
    const mutated = [];
    const fallbackApi = {
      isActionInFlight: () => false,
      confirm: async () => true,
      fetchOldCredentials: async () => [{ path: listedRel, area: "superseded" }],
      mutate: async (url, method, body, onDone) => {
        mutated.push({ url, method, body });
        onDone({
          ok: true,
          body: {
            deleted: [],
            refused: [{ path: body.paths[0], reason: "NotListed" }],
          },
        });
      },
      showToast: (text, kind) => toasts.push({ text, kind }),
    };

    const node = renderActionableNotices({
      warnings: [rawWarning],
      api: fallbackApi,
      expandedIds: new Set(),
      onToggleExpand: () => {},
    });
    const delBtn = node.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Delete old credential"),
    )[0];
    delBtn.click();
    await new Promise((r) => setImmediate(r));

    assert.deepEqual(mutated, [
      {
        url: "/api/old-credentials/delete",
        method: "POST",
        body: { paths: [listedRel], confirm: true },
      },
    ]);
    assert.equal(toasts.length, 1);
    assert.equal(toasts[0].kind, "error");
    assert.match(toasts[0].text, /NotListed/);
  });
});

test("assign-view passes allowLiveOverlap based on assignGuard, boot saveServerSettings checks both endpoints with settings:save lock, and store clamps align with backend", async () => {
  const { batchBody } = await loadMod("assign-logic.js");
  const { parseAutomationPolicy, DEFAULT_VIEW_V2 } = await loadMod("store.js");
  const { saveServerSettings } = await import(
    "../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/studio-api.js"
  );

  const highPolicy = parseAutomationPolicy({
    staleThresholdMinutes: 1440,
    burnNowWindowHours: 168,
  });
  assert.equal(highPolicy.staleThresholdMinutes, 1440);
  assert.equal(highPolicy.burnNowWindowHours, 168);

  const lowPolicy = parseAutomationPolicy({
    staleThresholdMinutes: 1,
    burnNowWindowHours: 0,
  });
  assert.equal(lowPolicy.staleThresholdMinutes, 5);
  assert.equal(lowPolicy.burnNowWindowHours, 1);

  const overPolicy = parseAutomationPolicy({
    staleThresholdMinutes: 5000,
    burnNowWindowHours: 999,
  });
  assert.equal(overPolicy.staleThresholdMinutes, 1440);
  assert.equal(overPolicy.burnNowWindowHours, 168);

  const sampleRow = {
    changed: true,
    chosen: "live@example.com",
    halves: "token",
    role: {
      item: {
        prefix: "REVIEWS",
        organization: "octo",
        tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
      },
    },
  };
  assert.equal(batchBody([sampleRow], {}, { allowLiveOverlap: true }).allowLiveOverlap, true);
  assert.equal(batchBody([sampleRow], {}, { allowLiveOverlap: false }).allowLiveOverlap, false);

  await withFakeDom(async () => {
    const { createAssignView } = await loadMod("views/assign-view.js");
    const liveAcct = {
      email: "live@example.com",
      isLive: true,
      hasCredentials: true,
      standing: "usable",
      holders: [],
      roster: {
        email: "live@example.com",
        alias: "Live",
        paused: false,
        ciRoles: [],
        ciTokenStoredOn: "2026-12-01",
      },
      usage: { limits: [] },
    };
    const sentPayloads = [];
    const assignDom = createAssignView().render({
      dashboard: {
        capturedAt: new Date(NOW).toISOString(),
        machineId: "workstation-01",
        machineLabel: "Workstation",
        localSide: "windows",
        accounts: [liveAcct],
        remotePeers: [],
        laneCatalog: {
          organization: "octo",
          roles: [
            {
              prefix: "REVIEWS",
              organization: "octo",
              tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
              keyed: false,
            },
          ],
        },
      },
      sides: [],
      state: { ...DEFAULT_VIEW_V2, assignGuard: false },
      api: {
        isBusy: () => false,
        isActionInFlight: () => false,
        getLastRoleCheck: () => null,
        mutate: (_url, _method, body) => {
          sentPayloads.push(body);
        },
        showToast: () => {},
      },
      onStateChange: () => {},
      onRerender: () => {},
    });
    const selects = assignDom.findAll((n) => n.tagName === "SELECT");
    const rowSelect = selects.find((s) => s.getAttribute("aria-label")?.startsWith("Move "));
    rowSelect.value = "live@example.com";
    rowSelect.dispatch("change");
    const form = assignDom.findAll((n) => n.tagName === "FORM")[0];
    form.dispatch("submit");
    assert.equal(sentPayloads.length, 1);
    assert.equal(sentPayloads[0].allowLiveOverlap, true);
  });

  const toasts = [];
  const trackedKeys = [];
  const partialApi = {
    runAction: async (key, work) => {
      trackedKeys.push(key);
      return work();
    },
    saveUiSettings: async () => ({ ok: true, status: 200 }),
    saveAutomationSettings: async () => ({
      ok: false,
      status: 400,
      body: { error: "bad threshold" },
    }),
    showToast: (text, kind) => toasts.push({ text, kind }),
  };
  await saveServerSettings(partialApi, {}, {});
  assert.deepEqual(trackedKeys, ["settings:save"]);
  assert.equal(toasts.at(-1).kind, "warn");
  assert.match(toasts.at(-1).text, /Saved theme, but failed to save policy \(bad threshold\)/);

  const failToasts = [];
  await saveServerSettings(
    {
      saveUiSettings: async () => ({ ok: false, status: 500, body: { error: "disk full" } }),
      saveAutomationSettings: async () => ({
        ok: false,
        status: 500,
        body: { error: "disk full" },
      }),
      showToast: (text, kind) => failToasts.push({ text, kind }),
    },
    {},
    {},
  );
  assert.equal(failToasts.at(-1).kind, "error");
  assert.match(failToasts.at(-1).text, /Could not save settings/);
});

test("studio drawer patches range inputs in place, guards server hydration, and preserves webhookUrl", async () => {
  const { createStudioDrawer } = await loadMod("studio-drawer.js");
  const { DEFAULT_VIEW_V2, parseAutomationPolicy } = await loadMod("store.js");

  const parsed = parseAutomationPolicy({
    rotateThresholdPercent: 92,
    webhookUrl: "  https://hooks.example.test/notify  ",
  });
  assert.equal(parsed.rotateThresholdPercent, 92);
  assert.equal(parsed.webhookUrl, "https://hooks.example.test/notify");
  assert.equal(parseAutomationPolicy({ webhookUrl: "   " }).webhookUrl, null);

  await withFakeDom(async () => {
    const doc = globalThis.document;
    const host = doc.createElement("div");
    doc.body.appendChild(host);
    let state = { ...DEFAULT_VIEW_V2 };
    const studio = createStudioDrawer(host, {
      onStateChange: (patch) => {
        state = { ...state, ...patch };
        studio.render(state);
      },
      onPolicyChange: () => {},
    });
    studio.open(state);
    studio.setPolicy({ rotateThresholdPercent: 95, webhookUrl: "https://hooks.example.test/a" });

    const thresholdInputBefore = host.findAll((n) => n.id === "studio-ci-threshold")[0];
    assert.ok(thresholdInputBefore, "threshold range input should render");
    thresholdInputBefore.value = "88";
    thresholdInputBefore.dispatch("input");

    const thresholdInputAfter = host.findAll((n) => n.id === "studio-ci-threshold")[0];
    assert.equal(
      thresholdInputAfter,
      thresholdInputBefore,
      "input tick must patch DOM in place instead of rebuilding range controls",
    );
    assert.equal(studio.getPolicy().rotateThresholdPercent, 88);
    assert.equal(studio.isPolicyDirty(), true);

    const clobbered = studio.setPolicy({ rotateThresholdPercent: 99 }, { fromServer: true });
    assert.equal(clobbered, false, "late server hydration must not clobber dirty edits");
    assert.equal(studio.getPolicy().rotateThresholdPercent, 88);

    const preview = host.findAll((n) => n.className === "studio-json-pre")[0];
    assert.match(preview.textContent, /"webhookConfigured": true/);
    assert.doesNotMatch(preview.textContent, /"webhookUrl"/);
    assert.doesNotMatch(preview.textContent, /https:\/\/hooks\.example\.test\/a/);
    assert.equal(studio.getPolicy().webhookUrl, "https://hooks.example.test/a");
  });
});

test("notices show index of total, burn alerts scope Smart rotate CI per account, and toast CSS clears studio drawer", async () => {
  const { renderActionableNotices } = await loadMod("notices.js");
  const { renderBurnView } = await loadMod("views/burn-view.js");
  const { DEFAULT_VIEW_V2 } = await loadMod("store.js");

  await withFakeDom(async () => {
    const notices = renderActionableNotices({
      warnings: [
        "Superseded credential for alpha@example.com kept in /tmp/quarantine/a.json",
        "Superseded credential for beta@example.com kept in /tmp/quarantine/b.json",
      ],
      api: { isActionInFlight: () => false },
      expandedIds: new Set(),
      onToggleExpand: () => {},
    });
    const badges = notices.findAll((n) => n.className.includes("badge")).map((n) => n.textContent);
    assert.deepEqual(badges, ["Notice 1 of 2", "Notice 2 of 2"]);

    const rotatedPayloads = [];
    const burnDom = renderBurnView({
      dashboard: {
        capturedAt: new Date(NOW).toISOString(),
        machineId: "desktop-01",
        machineLabel: "Desktop",
        localSide: "windows",
        accounts: [
          {
            email: "ci-hot@example.com",
            isLive: false,
            hasCredentials: true,
            standing: "usable",
            holders: [],
            roster: {
              email: "ci-hot@example.com",
              alias: "hot",
              paused: false,
              backsCiRole: true,
              ciRoles: [{ prefix: "REVIEWS", name: "REVIEWS", tokenSecret: "REVIEWS_TOKEN" }],
            },
            refresh: { state: "read", message: null },
            usage: { limits: [] },
          },
        ],
        alerts: [
          {
            account: "ci-hot@example.com",
            level: "critical",
            window: "7-day",
            percent: 96,
            threshold: 90,
          },
        ],
        warnings: [],
        remotePeers: [],
      },
      sides: [],
      state: { ...DEFAULT_VIEW_V2 },
      policy: {},
      api: {
        isActionInFlight: () => false,
        smartRotateCi: (payload) => rotatedPayloads.push(payload),
      },
      onStateChange: () => {},
      onInspect: () => {},
      onAddAccount: () => {},
      onRerender: () => {},
      filterFlyoutOpen: false,
    });
    const smartBtn = burnDom.findAll(
      (n) => n.dataset?.actionKey === "ci:smart-rotate:ci-hot@example.com",
    )[0];
    assert.ok(smartBtn, "alert row Smart rotate CI must carry per-account actionKey");
    smartBtn.click();
    assert.deepEqual(rotatedPayloads, [
      {
        sourceAccount: "ci-hot@example.com",
        roles: ["REVIEWS"],
        expectedCurrentAccount: "ci-hot@example.com",
        force: true,
      },
    ]);
  });

  const overlaysCss = fs.readFileSync(path.join(WWWROOT, "modules/overlays.css"), "utf8");
  assert.match(overlaysCss, /body:has\([^)]*\.studio-drawer\.open\)\s+\.toast-stack/);
  assert.match(overlaysCss, /body:has\(#inspector-host:not\(\[hidden\]\)\)\s+\.toast-stack/);
});

test("smartRotateCi toasts total failure, partial failure, rate limit, dry-run, and non-rotated states accurately", async () => {
  const { smartRotateCi } = await import(
    "../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/studio-api.js"
  );
  const cases = [
    {
      label: "total failure",
      body: {
        rotatedCount: 0,
        rotatedRoles: [],
        failed: 2,
        skippedRoles: ["REVIEWS", "EVALS"],
        rateLimited: false,
        message: "No CI roles were rotated.",
      },
      expectedKind: "error",
      expectedPattern: /2 failed.*skipped: REVIEWS, EVALS/,
    },
    {
      label: "partial failure",
      body: {
        rotatedCount: 1,
        rotatedRoles: ["REVIEWS"],
        failed: 1,
        skippedRoles: ["EVALS"],
        rateLimited: false,
        message: "Rotated 1 role(s) to spare@example.com.",
      },
      expectedKind: "warn",
      expectedPattern: /1 failed.*skipped: EVALS/,
    },
    {
      label: "rate limited with zero rotated",
      body: {
        rotatedCount: 0,
        rotatedRoles: [],
        failed: 1,
        skippedRoles: ["REVIEWS"],
        rateLimited: true,
        message: "No CI roles were rotated.",
      },
      expectedKind: "error",
      expectedPattern: /GitHub rate limit hit/,
    },
    {
      label: "requeue errors after rotation",
      body: {
        rotatedCount: 1,
        rotatedRoles: ["REVIEWS"],
        failed: 0,
        skippedRoles: [],
        rateLimited: false,
        requeueErrors: ["octo/repo: HTTP 502"],
        message: "Rotated 1 role(s) to spare@example.com.",
      },
      expectedKind: "warn",
      expectedPattern: /requeue errors \(1\): octo\/repo: HTTP 502/,
    },
    {
      label: "dry run preview",
      body: {
        dryRun: true,
        rotatedCount: 1,
        rotatedRoles: ["REVIEWS"],
        failed: 0,
        skippedRoles: [],
        rateLimited: false,
        message: "Dry run: would rotate 1 role(s) to spare@example.com.",
      },
      expectedKind: "warn",
      expectedPattern: /Dry run: would rotate 1 role/,
    },
    {
      label: "non-rotated 200",
      body: {
        rotated: false,
        rotatedCount: 0,
        rotatedRoles: [],
        failed: 0,
        skippedRoles: [],
        rateLimited: false,
        message: "No CI roles need rotation right now.",
      },
      expectedKind: "warn",
      expectedPattern: /No CI roles need rotation/,
    },
    {
      label: "clean rotation",
      body: {
        rotatedCount: 1,
        rotatedRoles: ["REVIEWS"],
        failed: 0,
        skippedRoles: [],
        rateLimited: false,
        message: "Rotated 1 role(s) to spare@example.com.",
      },
      expectedKind: "ok",
      expectedPattern: /Rotated 1 role\(s\) to spare@example\.com\./,
    },
  ];

  for (const tc of cases) {
    const toasts = [];
    const api = {
      showToast: (text, kind) => toasts.push({ text, kind }),
      mutate: (_path, _method, _body, onDone) => onDone({ ok: true, status: 200, body: tc.body }),
    };
    smartRotateCi(api, {});
    assert.equal(toasts.length, 1, `${tc.label}: expected 1 toast`);
    assert.equal(toasts[0].kind, tc.expectedKind, `${tc.label}: wrong toast kind`);
    assert.match(toasts[0].text, tc.expectedPattern, `${tc.label}: wrong toast text`);
  }
});

test("studio drawer omits webhookUrl and exports only webhookConfigured in JSON preview and Copy JSON", async () => {
  const { createStudioDrawer } = await loadMod("studio-drawer.js");
  const { DEFAULT_VIEW_V2 } = await loadMod("store.js");

  await withFakeDom(async () => {
    const doc = globalThis.document;
    const host = doc.createElement("div");
    doc.body.appendChild(host);
    const copied = [];
    const prevNav = globalThis.navigator;
    Object.defineProperty(globalThis, "navigator", {
      value: { clipboard: { writeText: async (txt) => copied.push(txt) } },
      configurable: true,
    });
    try {
      const studio = createStudioDrawer(host, {
        onStateChange: () => {},
        onPolicyChange: () => {},
      });
      studio.open({ ...DEFAULT_VIEW_V2 });
      studio.setPolicy({
        webhookUrl: "https://hooks.example.test/services/T000/B000/super-secret?token=xyz999",
      });

      const preview = host.findAll((n) => n.className === "studio-json-pre")[0];
      assert.match(preview.textContent, /"webhookConfigured": true/);
      assert.doesNotMatch(preview.textContent, /"webhookUrl"/);
      assert.doesNotMatch(preview.textContent, /super-secret/);
      assert.doesNotMatch(preview.textContent, /xyz999/);

      const copyBtn = host.findAll(
        (n) => n.tagName === "BUTTON" && n.textContent === "Copy JSON",
      )[0];
      assert.ok(copyBtn, "Copy JSON button should render");
      await copyBtn.dispatch("click");
      assert.equal(copied.length, 1);
      const exported = JSON.parse(copied[0]);
      assert.equal(exported.ciAutomation.webhookConfigured, true);
      assert.equal(Object.hasOwn(exported.ciAutomation, "webhookUrl"), false);
      assert.doesNotMatch(copied[0], /super-secret/);
      assert.doesNotMatch(copied[0], /xyz999/);
    } finally {
      Object.defineProperty(globalThis, "navigator", {
        value: prevNav,
        configurable: true,
      });
    }
  });
});

function makeSimpleAccount(email, rosterOverrides = {}) {
  return {
    email,
    isLive: false,
    hasCredentials: true,
    standing: "usable",
    holders: [],
    roster: {
      email,
      paused: false,
      ciRoles: [],
      ciTokenStoredOn: "2026-12-01",
      consoleApiKeySetOn: "2026-12-01",
      ...rosterOverrides,
    },
    refresh: { state: "read", message: null },
    usage: {
      limits: [
        {
          kind: "weekly_all",
          label: "7-day",
          known: true,
          percent: 0,
          resetsAt: "2026-12-25T00:00:00Z",
        },
      ],
    },
  };
}

test("smartFillAssignments packs all keyed and token-only CI roles onto the single top burn-order account", async () => {
  const { smartFillAssignments } = await loadMod("assign-logic.js");
  const burnFirst = makeSimpleAccount("burn-first@example.com");
  const second = makeSimpleAccount("second@example.com");
  const third = makeSimpleAccount("third@example.com");
  const roles = [
    { name: "REVIEWS", keyed: true, where: "org octo", item: { tokenSecret: "A" } },
    { name: "ISSUE_LANE", keyed: true, where: "org octo", item: { tokenSecret: "B" } },
    { name: "AUTOMATIONS", keyed: true, where: "org octo", item: { tokenSecret: "C" } },
    { name: "EVALS", keyed: true, where: "org octo", item: { tokenSecret: "D" } },
    {
      name: "CLAUDE_CODE_OAUTH_TOKEN",
      keyed: false,
      where: "org octo",
      item: { tokenSecret: "E" },
    },
    { name: "FALLBACK", keyed: false, where: "org octo", item: { tokenSecret: "F" } },
  ];
  const dashboard = {
    ciRecommendations: {
      avoidLiveHolders: {
        keyedAccount: "burn-first@example.com",
        tokenOnlyAccount: "second@example.com",
      },
      allowLiveOverlap: {
        keyedAccount: "burn-first@example.com",
        tokenOnlyAccount: "burn-first@example.com",
      },
    },
  };
  const picks = smartFillAssignments([burnFirst, second, third], roles, [], true, dashboard);
  assert.deepEqual(picks, [
    "burn-first@example.com",
    "burn-first@example.com",
    "burn-first@example.com",
    "burn-first@example.com",
    "burn-first@example.com",
    "burn-first@example.com",
  ]);

  const splitDashboard = {
    ciRecommendations: {
      avoidLiveHolders: {
        keyedAccount: null,
        tokenOnlyAccount: "second@example.com",
      },
      allowLiveOverlap: {
        keyedAccount: null,
        tokenOnlyAccount: "second@example.com",
      },
    },
  };
  const splitPicks = smartFillAssignments(
    [burnFirst, second, third],
    roles,
    [],
    true,
    splitDashboard,
  );
  assert.deepEqual(splitPicks, [
    null,
    null,
    null,
    null,
    "second@example.com",
    "second@example.com",
  ]);
});

test("assign-view toggles Kill switches in place without duplicating them in Check GitHub role secrets", async () => {
  await withFakeDom(async () => {
    const { createAssignView } = await loadMod("views/assign-view.js");
    const { DEFAULT_VIEW_V2 } = await loadMod("store.js");
    const lastCheck = {
      checkedAt: "2026-12-23T22:00:00Z",
      roles: [
        {
          prefix: "REVIEWS",
          name: "reviews",
          organization: "octo",
          tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
          keySecret: "REVIEWS_CLAUDE_API_KEY",
          hasToken: true,
          hasKey: true,
          holder: "ci@example.com",
          token: "ok",
          key: "ok",
        },
      ],
      killSwitches: [
        {
          name: "AUTOMATION_LANES_ENABLED",
          owner: "octo",
          scope: "organization",
          exists: true,
          value: "true",
          state: "running",
          writable: true,
          toggleValue: "false",
        },
        {
          name: "PR_REVIEW_DISABLED",
          owner: "octo/repo",
          scope: "repository",
          exists: false,
          state: "running",
          writable: false,
        },
      ],
    };
    const assignView = createAssignView();
    const ctx = {
      dashboard: {
        accounts: [makeSimpleAccount("ci@example.com")],
        laneCatalog: { configured: false, roles: [] },
        remotePeers: [],
      },
      sides: [],
      state: { ...DEFAULT_VIEW_V2 },
      api: {
        getLastRoleCheck: () => lastCheck,
        checkRoles: async () => ({ ok: true, body: lastCheck }),
        showToast: () => {},
        isBusy: () => false,
      },
      onStateChange: () => {},
      onRerender: () => {},
    };

    const closedDom = assignView.render(ctx);
    assert.equal(closedDom.findAll((n) => n.className.includes("ks-panel")).length, 0);
    assert.equal(closedDom.findAll((n) => n.className.includes("ks-row")).length, 0);
    const checkCard = closedDom.findAll((n) => n.className.includes("role-check-card"))[0];
    assert.equal(checkCard.findAll((n) => n.className.includes("role-check-row")).length, 1);
    assert.equal(checkCard.findAll((n) => n.className.includes("ks-row")).length, 0);

    const ksBtn = closedDom.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().includes("Kill switches"),
    )[0];
    assert.ok(ksBtn, "Kill switches toggle button must exist");
    ksBtn.click();

    const openDom = assignView.render(ctx);
    assert.equal(openDom.findAll((n) => n.className.includes("ks-panel")).length, 1);
    assert.equal(openDom.findAll((n) => n.className.includes("ks-readonly-details")).length, 1);
    const openCheckCard = openDom.findAll((n) => n.className.includes("role-check-card"))[0];
    assert.equal(openCheckCard.findAll((n) => n.className.includes("ks-row")).length, 0);
  });
});

async function clickSmartRotate({ replies, confirmAnswer = true }) {
  const calls = { previews: [], rotations: [], prompts: [], toasts: [], keys: [] };
  await withFakeDom(async () => {
    const { createAssignView } = await loadMod("views/assign-view.js");
    const { DEFAULT_VIEW_V2 } = await loadMod("store.js");
    const api = {
      getLastRoleCheck: () => null,
      isBusy: () => false,
      showToast: (text, kind) => calls.toasts.push({ text, kind }),
      runAction: (key, work) => {
        calls.keys.push(key);
        return work().catch((error) => api.showToast(`Request failed: ${error.message}`, "error"));
      },
      send: async (_path, _method, body) => {
        calls.previews.push(body);
        return replies(body);
      },
      confirm: async (options) => {
        calls.prompts.push(options.body);
        return confirmAnswer;
      },
      smartRotateCi: async (body) => calls.rotations.push(body),
    };
    const dom = createAssignView().render({
      dashboard: { accounts: [], laneCatalog: { configured: false, roles: [] }, remotePeers: [] },
      sides: [],
      state: { ...DEFAULT_VIEW_V2 },
      api,
      onStateChange: () => {},
      onRerender: () => {},
    });
    dom
      .findAll((n) => n.tagName === "BUTTON" && n.collectText().includes("Smart rotate CI"))[0]
      .click();
    await new Promise((resolve) => setImmediate(resolve));
  });
  return calls;
}

const forcedPreviewReplies = (body) => ({
  ok: true,
  body: body.force
    ? { rotatedCount: 2, targetAccount: "next@example.com" }
    : { rotatedCount: 0, targetAccount: "current@example.com" },
});

test("smart rotate prompt names the forced preview target and confirming rotates onto it", async () => {
  const calls = await clickSmartRotate({ replies: forcedPreviewReplies });

  assert.equal(calls.prompts.length, 1);
  assert.match(calls.prompts[0], /2 CI roles now onto next@example\.com/);
  assert.equal(calls.prompts[0].includes("current@example.com"), false);
  assert.equal(calls.rotations.length, 1);
  assert.equal(calls.rotations[0].force, true);
  assert.equal(calls.rotations[0].targetAccount, "next@example.com");
  assert.deepEqual(calls.keys, ["ci:smart-rotate:preview"]);
});

test("smart rotate sends no rotation when the prompt is cancelled", async () => {
  const calls = await clickSmartRotate({ replies: forcedPreviewReplies, confirmAnswer: false });

  assert.equal(calls.prompts.length, 1);
  assert.equal(calls.rotations.length, 0);
});

test("smart rotate shows a refused forced preview instead of prompting", async () => {
  const calls = await clickSmartRotate({
    replies: (body) =>
      body.force
        ? { ok: false, body: { message: "No eligible account." } }
        : { ok: true, body: { rotatedCount: 0 } },
  });

  assert.equal(calls.prompts.length, 0);
  assert.equal(calls.rotations.length, 0);
  assert.deepEqual(calls.toasts, [{ text: "No eligible account.", kind: "error" }]);
});

test("smart rotate shows a toast when the preview request rejects", async () => {
  const calls = await clickSmartRotate({
    replies: () => {
      throw new Error("Request timed out after 90 s");
    },
  });

  assert.equal(calls.rotations.length, 0);
  assert.deepEqual(calls.toasts, [
    { text: "Request failed: Request timed out after 90 s", kind: "error" },
  ]);
});
