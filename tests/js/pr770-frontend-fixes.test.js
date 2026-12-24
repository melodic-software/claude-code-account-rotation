import assert from "node:assert/strict";
import fs from "node:fs";
import { createRequire } from "node:module";
import path from "node:path";
import test from "node:test";

import { loadMod, WWWROOT, withFakeDom } from "./fleet-test-harness.js";

const require = createRequire(import.meta.url);
const {
  createFakeDom,
  makeAccount,
  makeSampleDashboard,
  makeStubApi,
  mountShellDom,
  NOW,
} = require("./wave4-test-harness.js");

function makeMemoryStorage(initial = {}) {
  const map = new Map(Object.entries(initial));
  return {
    getItem: (k) => (map.has(k) ? map.get(k) : null),
    setItem: (k, v) => {
      map.set(k, String(v));
    },
    removeItem: (k) => {
      map.delete(k);
    },
    dump: () => Object.fromEntries(map.entries()),
  };
}

function flushTicks(count = 8) {
  return Array.from({ length: count }).reduce(
    (chain) => chain.then(() => new Promise((resolve) => setImmediate(resolve))),
    Promise.resolve(),
  );
}

function makeHtmlCollectionLike(items) {
  const col = Object.create(null);
  col.length = items.length;
  for (let i = 0; i < items.length; i += 1) {
    col[i] = items[i];
  }
  col[Symbol.iterator] = function* () {
    for (let i = 0; i < items.length; i += 1) {
      yield items[i];
    }
  };
  return col;
}

test("app.js always strips #t= fragment via replaceState even when meta tag already has a token (#6/#20)", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;

  try {
    mountShellDom(fakeDocument);
    const meta = fakeDocument.createElement("meta");
    meta.setAttribute("name", "ccar-instance-token");
    meta.setAttribute("content", "meta-token-123");
    fakeDocument.head.appendChild(meta);

    const replaceCalls = [];
    const authHeaders = [];
    const fakeWin = {
      localStorage: null,
      location: { hash: "#t=hash-token-leaked", pathname: "/", search: "?tab=burn" },
      history: {
        replaceState(state, title, url) {
          replaceCalls.push({ state, title, url });
          fakeWin.location.hash = "";
        },
      },
      addEventListener: () => {},
      removeEventListener: () => {},
    };
    globalThis.window = fakeWin;

    const appSource = fs
      .readFileSync(path.join(WWWROOT, "app.js"), "utf8")
      .replace('import("/modules/boot.js")', "Promise.resolve({ startApp() {} })");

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

    const fakeFetch = async (url, opts) => {
      authHeaders.push({ url, auth: opts?.headers?.Authorization || "" });
      if (url === "/api/dashboard") {
        return {
          ok: true,
          status: 200,
          text: async () => JSON.stringify(makeSampleDashboard([makeAccount("a@example.com")])),
        };
      }
      if (url === "/api/remote-control") {
        return { ok: true, status: 200, text: async () => '{"running":false}' };
      }
      return { ok: true, status: 200, text: async () => "[]" };
    };

    runApp(
      fakeDocument,
      fakeWin,
      fakeFetch,
      () => 1,
      () => {},
      () => 1,
      () => {},
    );
    await flushTicks();

    assert.deepEqual(replaceCalls, [{ state: null, title: "", url: "/?tab=burn" }]);
    assert.equal(fakeWin.location.hash, "");
    assert.ok(authHeaders.length > 0);
    assert.equal(authHeaders[0].auth, "Bearer meta-token-123");
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});

test("boot.js startup UI settings hydration does not clobber existing localStorage when server UI is unconfigured (#21)", async () => {
  const { statePatchFromUiPreferences, VIEW_KEY_V2 } = await import(
    "../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/store.js"
  );
  const { startApp } = await loadMod("boot.js");

  assert.equal(statePatchFromUiPreferences({ configured: false, mode: "dark" }), null);
  assert.equal(
    statePatchFromUiPreferences({
      preset: null,
      mode: null,
      accentHue: null,
      shell: null,
      density: null,
      typography: null,
      radiusLg: null,
    }),
    null,
  );

  async function runBootScenario(localInitial, serverUiResponse) {
    const { fakeDocument } = createFakeDom();
    const prevDoc = globalThis.document;
    const prevWin = globalThis.window;
    const storage = makeMemoryStorage(localInitial);
    globalThis.document = fakeDocument;
    globalThis.window = {
      localStorage: storage,
      location: { hash: "", pathname: "/", search: "" },
      history: { replaceState: () => {} },
      addEventListener: () => {},
      removeEventListener: () => {},
    };
    try {
      const { shell } = mountShellDom(fakeDocument);
      const api = makeStubApi({
        fetchUiSettings: async () => serverUiResponse,
        fetchAutomationSettings: async () => ({ ok: true, status: 200, data: {} }),
      });
      startApp({
        api,
        initialDashboard: makeSampleDashboard([makeAccount("a@example.com")]),
        initialSides: [],
        initialRemoteControl: null,
      });
      await flushTicks();
      return {
        storage: storage.dump(),
        shellAttr: shell.dataset.shell,
        themeAttr: fakeDocument.documentElement.getAttribute("data-theme"),
        presetAttr: fakeDocument.documentElement.getAttribute("data-preset"),
      };
    } finally {
      globalThis.document = prevDoc;
      globalThis.window = prevWin;
    }
  }

  const savedLocal = {
    [VIEW_KEY_V2]: JSON.stringify({
      theme: "light",
      shell: "topbar",
      preset: "forest",
      accentHue: 145,
    }),
  };

  const unconfigured = await runBootScenario(savedLocal, {
    ok: true,
    status: 200,
    data: {
      configured: false,
      preset: "anthropic",
      mode: "system",
      shell: "sidebar",
      accentHue: 38,
      density: "comfortable",
      typography: "serif",
      radiusLg: 12,
    },
  });
  assert.equal(unconfigured.themeAttr, "light");
  assert.equal(unconfigured.shellAttr, "topbar");
  assert.equal(unconfigured.presetAttr, "forest");
  const persistedUnconfigured = JSON.parse(unconfigured.storage[VIEW_KEY_V2]);
  assert.equal(persistedUnconfigured.theme, "light");
  assert.equal(persistedUnconfigured.shell, "topbar");

  const legacyUnflagged = await runBootScenario(savedLocal, {
    ok: true,
    status: 200,
    data: { preset: "anthropic", mode: "dark", shell: "sidebar" },
  });
  assert.equal(legacyUnflagged.themeAttr, "light");
  assert.equal(legacyUnflagged.shellAttr, "topbar");

  const configured = await runBootScenario(savedLocal, {
    ok: true,
    status: 200,
    data: {
      configured: true,
      preset: "obsidian",
      mode: "dark",
      shell: "sidebar",
      accentHue: 245,
    },
  });
  assert.equal(configured.themeAttr, "dark");
  assert.equal(configured.shellAttr, "sidebar");
  assert.equal(configured.presetAttr, "obsidian");
});

test("isRefreshError and needsAttention ignore benign RefreshFailureReason codes and flag real failure states (#22)", async () => {
  const { isRefreshError } = await loadMod("domain.js");
  const { needsAttention, rowNotices } = await loadMod("roles.js");

  const benignCases = [
    {
      label: "paused",
      account: makeAccount("paused@example.com", {
        standing: "paused",
        roster: { alias: "Paused", paused: true, ciRoles: [] },
        refresh: { state: "skipped", failureReason: "paused", message: "Paused on the roster" },
      }),
    },
    {
      label: "skipped (busy gate)",
      account: makeAccount("skipped@example.com", {
        refresh: { state: "skipped", failureReason: "skipped", message: "Skipped while busy" },
      }),
    },
    {
      label: "held_elsewhere",
      account: makeAccount("remote@example.com", {
        refresh: { state: "held-elsewhere", failureReason: "held_elsewhere" },
      }),
    },
    {
      label: "session_will_refresh",
      account: makeAccount("live-session@example.com", {
        refresh: { state: "session-will-refresh", failureReason: "session_will_refresh" },
      }),
    },
    {
      label: "cooldown budget_refused",
      account: makeAccount("cool@example.com", {
        refresh: {
          state: "budget-refused",
          failureReason: "budget_refused",
          message: "read 30 s ago",
        },
      }),
    },
  ];

  const benignDashboard = makeSampleDashboard(benignCases.map((c) => c.account));
  for (const { label, account } of benignCases) {
    assert.equal(isRefreshError(account), false, `${label} must not be a refresh error`);
    assert.equal(
      needsAttention(account, NOW, benignDashboard.accounts, benignDashboard),
      false,
      `${label} must not require attention`,
    );
    assert.deepEqual(
      rowNotices(account, benignDashboard, NOW, benignDashboard.accounts),
      [],
      `${label} must not emit a row notice`,
    );
  }

  const errorReasons = [
    "stranded",
    "lost",
    "token_refresh_failed",
    "read_failed",
    "login_dead",
    "login_presumed_dead",
    "rate_limited",
    "TokenRefreshFailed",
    "LoginPresumedDead",
  ];
  for (const reason of errorReasons) {
    const acct = makeAccount("err@example.com", {
      refresh: { state: "other", failureReason: reason, message: "failed" },
    });
    const dash = makeSampleDashboard([acct]);
    assert.equal(isRefreshError(acct), true, `${reason} must be a refresh error`);
    assert.equal(needsAttention(acct, NOW, [acct], dash), true, `${reason} must need attention`);
  }

  const spentBudget = makeAccount("spent@example.com", {
    refresh: {
      state: "budget-refused",
      failureReason: "budget_refused",
      message: "the read budget for this account is spent for now",
    },
  });
  assert.equal(isRefreshError(spentBudget), true);
});

test("syncActionButtons handles genuine non-Array HTMLCollection-like children across start, repeat notify, and finish (#23)", async () => {
  await withFakeDom(async (doc) => {
    const { syncActionButtons } = await loadMod("studio-drawer.js");
    const items = [];
    const label = doc.createElement("span");
    label.textContent = "Save settings";
    items.push(label);

    const btn = {
      tagName: "BUTTON",
      disabled: false,
      dataset: { actionKey: "settings:save" },
      attributes: new Map([["data-action-key", "settings:save"]]),
      get children() {
        return makeHtmlCollectionLike(items);
      },
      get firstChild() {
        return items[0] || null;
      },
      getAttribute(k) {
        return this.attributes.has(k) ? this.attributes.get(k) : null;
      },
      setAttribute(k, v) {
        this.attributes.set(k, String(v));
      },
      removeAttribute(k) {
        this.attributes.delete(k);
      },
      insertBefore(node, ref) {
        node.remove = () => {
          const idx = items.indexOf(node);
          if (idx >= 0) {
            items.splice(idx, 1);
          }
        };
        const idx = items.indexOf(ref);
        items.splice(idx < 0 ? items.length : idx, 0, node);
        return node;
      },
    };

    assert.equal(Array.isArray(btn.children), false);
    assert.equal(btn.children.some, undefined);
    assert.equal(btn.children.find, undefined);

    doc.querySelectorAll = (sel) => (sel === "[data-action-key]" ? [btn] : []);

    syncActionButtons(new Set(["settings:save"]));
    assert.equal(btn.disabled, true);
    assert.equal(btn.getAttribute("aria-busy"), "true");
    assert.equal(
      items.filter((n) => String(n.className || "").includes("spinner")).length,
      1,
      "first busy notify inserts one spinner",
    );

    syncActionButtons(new Set(["settings:save"]));
    assert.equal(
      items.filter((n) => String(n.className || "").includes("spinner")).length,
      1,
      "repeat busy notify must not insert a duplicate spinner",
    );

    syncActionButtons(new Set());
    assert.equal(btn.disabled, false);
    assert.equal(btn.getAttribute("aria-busy"), null);
    assert.equal(
      items.filter((n) => String(n.className || "").includes("spinner")).length,
      0,
      "finish must remove the spinner",
    );
  });
});

test("studio drawer skips PUT /api/settings/automation on theme-only save, sends partial policy patch, and reloads on open and Fleet toggle (#30)", async () => {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  const storage = makeMemoryStorage();
  globalThis.document = fakeDocument;
  globalThis.window = {
    localStorage: storage,
    location: { hash: "", pathname: "/", search: "" },
    history: { replaceState: () => {} },
    addEventListener: () => {},
    removeEventListener: () => {},
  };

  try {
    mountShellDom(fakeDocument);
    const { startApp } = await loadMod("boot.js");

    let serverAutomation = {
      avoidLocalLiveHolders: true,
      apiKeyAutoRotationEnabled: true,
      oauthCiAutoRotationEnabled: false,
      rotateThresholdPercent: 95,
      requeueLimitFailedRuns: true,
      staleThresholdMinutes: 30,
      burnNowWindowHours: 36,
      webhookUrl: null,
    };
    const requests = [];

    const routes = {
      "GET /api/settings/ui": () => ({ configured: false }),
      "PUT /api/settings/ui": (body) => body,
      "GET /api/settings/automation": () => ({ ...serverAutomation }),
      "PUT /api/settings/automation": (body) => {
        serverAutomation = { ...serverAutomation, ...body };
        return { ...serverAutomation };
      },
      "GET /api/fleet/config": () => ({
        machineId: "workstation-01",
        machineLabel: "Workstation",
        syncPaused: false,
        apiKeyAutoRotationEnabled: serverAutomation.apiKeyAutoRotationEnabled,
        peers: [],
      }),
      "PATCH /api/fleet/machine": (body) => {
        if (body?.apiKeyAutoRotationEnabled !== undefined) {
          serverAutomation = {
            ...serverAutomation,
            apiKeyAutoRotationEnabled: body.apiKeyAutoRotationEnabled,
          };
        }
        return {};
      },
    };

    const api = makeStubApi({
      send: async (url, method, body) => {
        requests.push({ url, method, body });
        const handler = routes[`${method} ${url}`];
        return { ok: true, status: 200, body: handler ? handler(body) : {} };
      },
      mutate: async (url, method, body, onDone) => {
        const res = await api.send(url, method, body);
        onDone?.(res);
      },
      runAction: async (_key, work) => work(),
    });

    startApp({
      api,
      initialDashboard: makeSampleDashboard([makeAccount("a@example.com")]),
      initialSides: [],
      initialRemoteControl: null,
    });
    await flushTicks();

    const fleetTab = fakeDocument.body.findAll((n) => n.dataset?.tab === "fleet")[0];
    fleetTab.dispatch("click");
    await flushTicks();

    const autoRotToggle = fakeDocument.body
      .findAll((n) => n.tagName === "LABEL" && String(n.className).includes("fleet-toggle-row"))
      .find((lbl) => lbl.collectText().includes("API key auto-rotation"))
      ?.findAll((n) => n.tagName === "INPUT")[0];
    assert.ok(autoRotToggle, "Fleet API key auto-rotation toggle should render");

    requests.length = 0;
    autoRotToggle.checked = false;
    autoRotToggle.dispatch("change");
    await flushTicks();

    assert.ok(
      requests.some((r) => r.url === "/api/fleet/machine" && r.method === "PATCH"),
      "Fleet toggle should PATCH /api/fleet/machine",
    );
    assert.ok(
      requests.some((r) => r.url === "/api/settings/automation" && r.method === "GET"),
      "Fleet toggle must reload /api/settings/automation after change",
    );

    serverAutomation.oauthCiAutoRotationEnabled = true;
    requests.length = 0;
    const studioBtn = fakeDocument.body.findAll((n) =>
      String(n.className || "").includes("studio-open-btn"),
    )[0];
    studioBtn.dispatch("click");
    await flushTicks();

    assert.ok(
      requests.some((r) => r.url === "/api/settings/automation" && r.method === "GET"),
      "Opening Studio drawer must reload /api/settings/automation",
    );

    const studioHost = fakeDocument.getElementById("studio-host");
    const jsonPre = studioHost.findAll((n) => n.className === "studio-json-pre")[0];
    assert.match(jsonPre.textContent, /"apiKeyAutoRotationEnabled": false/);
    assert.match(jsonPre.textContent, /"oauthCiAutoRotationEnabled": true/);

    requests.length = 0;
    const lightBtn = studioHost.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Light",
    )[0];
    lightBtn.dispatch("click");
    const saveBtn = studioHost.findAll((n) => n.dataset?.actionKey === "settings:save")[0];
    saveBtn.dispatch("click");
    await flushTicks();

    assert.equal(
      requests.filter((r) => r.url === "/api/settings/ui" && r.method === "PUT").length,
      1,
      "theme-only save should PUT /api/settings/ui once",
    );
    assert.equal(
      requests.filter((r) => r.url === "/api/settings/automation" && r.method === "PUT").length,
      0,
      "theme-only save must NEVER send PUT /api/settings/automation",
    );

    requests.length = 0;
    const thresholdInput = studioHost.findAll((n) => n.id === "studio-ci-threshold")[0];
    thresholdInput.value = "88";
    thresholdInput.dispatch("input");
    saveBtn.dispatch("click");
    await flushTicks();

    const policyPuts = requests.filter(
      (r) => r.url === "/api/settings/automation" && r.method === "PUT",
    );
    assert.equal(policyPuts.length, 1, "dirty policy save should PUT /api/settings/automation");
    assert.deepEqual(
      policyPuts[0].body,
      { rotateThresholdPercent: 88 },
      "policy PUT must send ONLY the changed fields",
    );
    assert.equal(
      requests.filter((r) => r.url === "/api/settings/ui" && r.method === "PUT").length,
      0,
      "policy-only save must not resend PUT /api/settings/ui",
    );
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
});
