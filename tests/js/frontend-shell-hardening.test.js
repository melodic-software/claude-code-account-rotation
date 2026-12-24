const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const {
  WWWROOT,
  makeAccount,
  createFakeDom,
  makeStubApi,
  mountShellDom,
  mountInstanceToken,
  runAppSource,
  loadMod,
  makeSampleDashboard,
} = require("./wave4-test-harness.js");

const flushMicrotasks = () => new Promise((resolve) => setImmediate(resolve));

const makeWindow = () => ({
  location: { hash: "", pathname: "/", search: "" },
  history: { replaceState() {} },
  localStorage: null,
  addEventListener() {},
  removeEventListener() {},
  scrollY: 0,
  scrollTo() {},
});

function matchFocusable(node, selector) {
  const cls = String(node.className || "").split(/\s+/);
  if (selector.includes("button:not([disabled])")) {
    return ["BUTTON", "INPUT", "SELECT", "TEXTAREA"].includes(node.tagName) && !node.disabled;
  }
  const attrMap = {
    "[data-action-key]": ["actionKey", "data-action-key"],
    "[data-email]": ["email", "data-email"],
    "[data-account-key]": ["accountKey", "data-account-key"],
  };
  if (attrMap[selector]) {
    const [prop, attr] = attrMap[selector];
    return Boolean(node.dataset?.[prop] || node.getAttribute?.(attr));
  }
  if (selector === ".account-open-btn" || selector === ".limit-stops") {
    return cls.includes(selector.slice(1));
  }
  return (
    selector === "button, a, input, select, summary" &&
    ["BUTTON", "A", "INPUT", "SELECT", "SUMMARY"].includes(node.tagName)
  );
}

async function withFakeDom(run) {
  const { fakeDocument } = createFakeDom({ matches: matchFocusable });
  const fakeWindow = makeWindow();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = fakeWindow;
  try {
    return await run(fakeDocument, fakeWindow);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
}

test("format.js fixes joinNames(1), backs pluralize with Intl.PluralRules, and formats local time", async () => {
  const { joinNames, pluralize, formatLocalTime } = await loadMod("format.js");
  assert.equal(joinNames([]), "");
  assert.equal(joinNames(["alpha"]), "alpha");
  assert.equal(joinNames(["alpha", "beta"]), "alpha and beta");
  assert.equal(joinNames(["alpha", "beta", "gamma"]), "alpha, beta, and gamma");
  assert.equal(pluralize(1, "role"), "1 role");
  assert.equal(pluralize(2, "role"), "2 roles");
  assert.equal(pluralize(0, "run"), "0 runs");
  assert.equal(formatLocalTime(""), "");
  assert.equal(formatLocalTime("not-a-date"), "");
  assert.match(formatLocalTime("2026-12-24T12:34:56Z"), /^\d{2}:\d{2}:\d{2}$/);
});

test("icons.js adds arrowDownLeft, non-scaling-stroke, and snaps icon sizes to 12/14/16px", async () => {
  await withFakeDom(async () => {
    const { icon } = await loadMod("icons.js");
    const small = icon("arrowDownLeft", { size: 11 });
    assert.equal(small.getAttribute("width"), "12");
    assert.equal(small.getAttribute("height"), "12");
    assert.equal(small.getAttribute("vector-effect"), "non-scaling-stroke");
    assert.equal(small.children.length, 2);
    assert.equal(small.children[0].getAttribute("vector-effect"), "non-scaling-stroke");

    assert.equal(icon("check", { size: 13 }).getAttribute("width"), "14");
    assert.equal(icon("sliders", { size: 15 }).getAttribute("width"), "16");
  });
});

test("fleet-api.js humanizes URL and pinned public key validation errors", async () => {
  const { parsePairingBundleText } = await loadMod("fleet-api.js");
  const badProto = parsePairingBundleText({
    machine: "peer-1",
    baseUrl: "http://peer.example.test:48215",
    pinnedPublicKey: "v1:abcdefghijklmnopqrstuvwxyz",
  });
  assert.equal(badProto.ok, false);
  assert.equal(badProto.error, "Base URL must use https://.");

  const badKey = parsePairingBundleText({
    machine: "peer-1",
    baseUrl: "https://peer.example.test:48215",
    pinnedPublicKey: "invalid",
  });
  assert.equal(badKey.ok, false);
  assert.match(badKey.error, /^Missing pinned public key/);
});

test("studio-api.js pluralizes smart-rotate counts with arrow, returns {uiSaved,policySaved}, and explains token removal", async () => {
  const { smartRotateCi, saveServerSettings, attachStudioApi } = await loadMod("studio-api.js");
  const toasts = [];
  const confirms = [];
  const api = {
    mutate: async (_p, _m, _b, onDone) =>
      onDone({
        ok: true,
        status: 200,
        body: {
          rotatedCount: 1,
          requeuedRuns: 1,
          targetAccount: "spare@example.com",
        },
      }),
    showToast: (text, kind) => toasts.push({ text, kind }),
    confirm: async (opts) => {
      confirms.push(opts);
      return false;
    },
    saveUiSettings: async () => ({
      ok: false,
      status: 500,
      body: { error: "disk full" },
    }),
    saveAutomationSettings: async () => ({ ok: true, status: 200, body: {} }),
  };

  await smartRotateCi(api, {});
  assert.equal(
    toasts[0].text,
    "Smart rotate CI complete (1 role) \u2192 spare@example.com, requeued 1 run.",
  );

  const outcome = await saveServerSettings(api, { theme: "dark" }, { rotateThresholdPercent: 90 });
  assert.deepEqual(outcome, { uiSaved: false, policySaved: true });

  attachStudioApi(api);
  await api.removeSessionFamily("a@example.com", "fam-2");
  assert.match(confirms[0].body, /sign in again to add another concurrent session/i);
});

test("notices.js omits role=status on notice-card, emits aria-controls only when expanded, and labels buttons per item", async () => {
  await withFakeDom(async () => {
    const { renderActionableNotices } = await loadMod("notices.js");
    const warning = "Quarantined superseded family for alice@example.com at /tmp/quarantine/a.json";
    const collapsed = renderActionableNotices({
      warnings: [warning],
      api: makeStubApi(),
      expandedIds: new Set(),
      onToggleExpand: () => {},
    });
    const card = collapsed.findAll((n) => n.className.includes("notice-card"))[0];
    assert.equal(card.getAttribute("role"), null);
    const [toggleBtn, delBtn] = card.findAll((n) => n.tagName === "BUTTON");
    assert.equal(toggleBtn.getAttribute("aria-controls"), null);
    assert.match(toggleBtn.getAttribute("aria-label"), /^Inspect path for alice@example\.com/);
    assert.match(
      delBtn.getAttribute("aria-label"),
      /^Delete old credential for alice@example\.com/,
    );

    const expanded = renderActionableNotices({
      warnings: [warning],
      api: makeStubApi(),
      expandedIds: new Set(["notice-0"]),
      onToggleExpand: () => {},
    });
    const expToggle = expanded.findAll((n) => n.tagName === "BUTTON")[0];
    assert.equal(expToggle.getAttribute("aria-controls"), "notice-path-notice-0");
  });
});

test("explainer.js guarantees unique IDs, syncs aria-expanded on toggle, uses arrow, and reads alertThresholds", async () => {
  await withFakeDom(async (doc) => {
    const { buildThresholdsExplainer, buildSharedProfileExplainer } =
      await loadMod("ui/explainer.js");
    const e1 = buildThresholdsExplainer(
      { rotateThresholdPercent: 92, burnNowWindowHours: 24 },
      { alertThresholds: { session: [45, 70], weekly: [65, 85] } },
    );
    const e2 = buildThresholdsExplainer({});
    const pop1 = e1.findAll((n) => n.className === "explainer-popover")[0];
    const pop2 = e2.findAll((n) => n.className === "explainer-popover")[0];
    const trigger1 = e1.findAll((n) => n.className === "explainer-trigger")[0];
    assert.notEqual(pop1.id, pop2.id);
    assert.match(pop1.collectText(), /5-hour alerts: 45% warn \/ 70% crit/);
    assert.match(pop1.collectText(), /7-day alerts: 65% warn \/ 85% crit/);
    assert.match(pop1.collectText(), /at least 25% unused within 24h/);

    assert.equal(trigger1.getAttribute("aria-expanded"), "false");
    pop1.dispatch("toggle", { newState: "open" });
    assert.equal(trigger1.getAttribute("aria-expanded"), "true");
    assert.equal(doc.activeElement, pop1);
    pop1.dispatch("toggle", { newState: "closed" });
    assert.equal(trigger1.getAttribute("aria-expanded"), "false");
    assert.equal(doc.activeElement, trigger1);

    const shared = buildSharedProfileExplainer();
    assert.match(
      shared.collectText(),
      /Profile menu \u2192 Add \u2192 Continue without an account/,
    );
  });
});

test("dom.js keeps #toast mounted without nested role=alert, supports fallback focus keys, and writes --sticky-nav-h on #app-shell", async () => {
  await withFakeDom(async (doc) => {
    const {
      pushToast,
      captureFocusState,
      restoreFocusState,
      observeStickyNavHeight,
      checkLimitStops,
    } = await loadMod("dom.js");

    const toastHost = doc.createElement("div");
    toastHost.id = "toast";
    doc.body.appendChild(toastHost);
    pushToast(toastHost, "Something failed", "error", { duration: 10000 });
    assert.equal(toastHost.hidden, false);
    const item = toastHost.children[0];
    assert.equal(item.getAttribute("role"), "status");
    const assertive = doc.getElementById("ccar-live-assertive");
    assert.ok(assertive);
    assert.equal(assertive.getAttribute("role"), "alert");
    const dismissBtn = item.findAll((n) => n.className === "toast-dismiss")[0];
    dismissBtn.dispatch("click");
    assert.equal(toastHost.children.length, 0);
    assert.equal(toastHost.hidden, false, "#toast must remain mounted when empty");

    const view = doc.createElement("div");
    const actionBtn = doc.createElement("button");
    actionBtn.dataset.actionKey = "refresh:alpha@example.com";
    view.appendChild(actionBtn);
    doc.body.appendChild(view);
    actionBtn.focus();
    const saved = captureFocusState(view);
    assert.equal(saved.actionKey, "refresh:alpha@example.com");

    const rebuilt = doc.createElement("div");
    const newBtn = doc.createElement("button");
    newBtn.dataset.actionKey = "refresh:alpha@example.com";
    rebuilt.appendChild(newBtn);
    restoreFocusState(rebuilt, saved);
    assert.equal(doc.activeElement, newBtn);

    const shellProps = {};
    const shell = {
      dataset: { shell: "topbar" },
      style: { setProperty: (k, v) => (shellProps[k] = v) },
    };
    const navHost = {
      closest: (s) => (s === "#app-shell" ? shell : null),
      getBoundingClientRect: () => ({ height: 58, width: 1200 }),
    };
    const handle = observeStickyNavHeight(navHost);
    assert.equal(shellProps["--sticky-nav-h"], "58px");
    handle.disconnect();

    const stopHost = doc.createElement("div");
    doc.body.appendChild(stopHost);
    const holder = makeAccount("beta@example.com", { usage: { limits: [] } });
    const pending = checkLimitStops({
      sources: ["beta@example.com"],
      accounts: [holder],
      host: stopHost,
      onProceed: () => {},
    });
    const alertBox = stopHost.findAll((n) => n.className === "limit-stops")[0];
    assert.equal(alertBox.getAttribute("role"), "alert");
    alertBox.findAll((n) => n.textContent === "Cancel")[0].dispatch("click");
    await pending;
  });
});

test("studio-drawer traps Tab, toggles #app-shell.inert, guards dirty policy close, snapshots in-flight policyPatch, and honors data-base-disabled + preview locks", async () => {
  await withFakeDom(async (doc) => {
    const { createStudioDrawer, syncActionButtons } = await loadMod("studio-drawer.js");
    const { DEFAULT_VIEW_V2 } = await loadMod("store.js");

    const shell = doc.createElement("div");
    shell.id = "app-shell";
    doc.body.appendChild(shell);
    const opener = doc.createElement("button");
    opener.textContent = "Studio";
    shell.appendChild(opener);
    opener.focus();

    const host = doc.createElement("div");
    doc.body.appendChild(host);
    const confirms = [];
    let confirmAnswer = false;
    let resolveSave;
    const savedPatches = [];
    const studio = createStudioDrawer(host, {
      api: {
        confirm: async (opts) => {
          confirms.push(opts);
          return confirmAnswer;
        },
        showToast: () => {},
      },
      onStateChange: () => {},
      onPolicyChange: () => {},
      onSaveServer: (_ui, policyPatch) => {
        savedPatches.push(policyPatch);
        return new Promise((resolve) => {
          resolveSave = resolve;
        });
      },
    });

    studio.open({ ...DEFAULT_VIEW_V2 });
    const drawerEl = doc.getElementById("studio-drawer");
    assert.equal(drawerEl.getAttribute("aria-labelledby"), "studio-drawer-title");
    assert.equal(drawerEl.getAttribute("aria-label"), null);
    assert.equal(shell.inert, true);

    const saveBtn = drawerEl.findAll((n) => n.textContent === "Save settings")[0];
    const dirtyPill = drawerEl.findAll((n) => n.className.includes("studio-dirty-pill"))[0];
    assert.equal(saveBtn.disabled, true);
    assert.equal(dirtyPill.hidden, true);

    const ranges = drawerEl.findAll((n) => n.type === "range");
    assert.ok(ranges.every((r) => Boolean(r.getAttribute("aria-valuetext"))));
    const switches = drawerEl.findAll((n) => n.getAttribute("role") === "switch");
    assert.ok(switches.every((sw) => Boolean(sw.getAttribute("aria-describedby"))));

    const ciSlider = doc.getElementById("studio-ci-threshold");
    ciSlider.value = "88";
    ciSlider.dispatch("input");
    assert.equal(dirtyPill.hidden, false);
    assert.equal(saveBtn.disabled, false);

    saveBtn.dispatch("click");
    assert.deepEqual(savedPatches, [{ rotateThresholdPercent: 88 }]);

    ciSlider.value = "80";
    ciSlider.dispatch("input");
    switches[1].dispatch("click");
    resolveSave({ uiSaved: false, policySaved: true });
    await flushMicrotasks();
    assert.equal(dirtyPill.hidden, false);
    assert.equal(saveBtn.disabled, false);

    doc.dispatch("keydown", { key: "Escape", preventDefault: () => {} });
    await flushMicrotasks();
    assert.equal(confirms.length, 1);
    assert.equal(studio.isOpen(), true);

    let prevented = false;
    doc.dispatch("keydown", {
      key: "Tab",
      shiftKey: true,
      preventDefault: () => {
        prevented = true;
      },
    });
    assert.equal(prevented, true);

    confirmAnswer = true;
    await studio.close();
    assert.equal(studio.isOpen(), false);
    assert.equal(shell.inert, false);
    assert.equal(studio.getPolicy().rotateThresholdPercent, 88);
    assert.equal(studio.getPolicy().apiKeyAutoRotationEnabled, false);
    studio.destroy();

    const lockedBtn = doc.createElement("button");
    lockedBtn.dataset.actionKey = "ci:smart-rotate";
    lockedBtn.setAttribute("data-base-disabled", "true");
    lockedBtn.disabled = true;
    doc.body.appendChild(lockedBtn);

    syncActionButtons(new Set(["ci:smart-rotate:preview"]));
    assert.equal(lockedBtn.getAttribute("aria-busy"), "true");
    assert.equal(lockedBtn.disabled, true);

    syncActionButtons(new Set());
    assert.equal(lockedBtn.getAttribute("aria-busy"), null);
    assert.equal(lockedBtn.disabled, true, "must preserve data-base-disabled after completion");
  });
});

test("inspector-drawer & drawer-forms fix Browser profile label, mount shared explainer, block rename-on-blur, and preserve subpanel unsaved state", async () => {
  await withFakeDom(async (doc) => {
    const { createInspectorDrawer } = await loadMod("inspector-drawer.js");
    const shell = doc.createElement("div");
    shell.id = "app-shell";
    const viewRoot = doc.createElement("main");
    viewRoot.id = "view-root";
    const row = doc.createElement("div");
    row.dataset.email = "alpha@example.com";
    const triggerBtn = doc.createElement("button");
    triggerBtn.className = "account-open-btn";
    row.appendChild(triggerBtn);
    viewRoot.appendChild(row);
    shell.appendChild(viewRoot);
    doc.body.appendChild(shell);

    const host = doc.createElement("div");
    host.id = "inspector-host";
    host.hidden = true;
    doc.body.appendChild(host);

    const mutations = [];
    const api = makeStubApi({
      mutate: async (...args) => {
        mutations.push(args);
        return { ok: true, body: {} };
      },
    });
    const account = makeAccount("alpha@example.com", {
      roster: { alias: "Alpha", consoleApiKeySetOn: "2026-12-01", ciRoles: [] },
    });
    const dashboard = makeSampleDashboard([account]);

    triggerBtn.focus();
    const drawer = createInspectorDrawer(host);
    drawer.render({
      mode: "account",
      email: account.email,
      dashboard,
      sides: [],
      api,
      onClose: () => drawer.render({ mode: null }),
    });
    assert.equal(shell.inert, true);

    const profileSelect = host.findAll((n) => n.id === "roster-profile-select")[0];
    assert.ok(profileSelect);
    const profileLabel = host.findAll(
      (n) => n.tagName === "LABEL" && n.getAttribute("for") === "roster-profile-select",
    )[0];
    assert.ok(profileLabel);
    assert.equal(profileLabel.findAll((n) => n.tagName === "BUTTON").length, 0);

    const ackExplainers = host.findAll((n) => n.dataset?.explainerTopic === "shared-profile");
    assert.ok(ackExplainers.length >= 1);

    const renameBtn = host.findAll(
      (n) => n.tagName === "BUTTON" && n.collectText().trim() === "Rename",
    )[0];
    renameBtn.dispatch("click");
    const renameInput = host.findAll((n) => n.className === "rename-input")[0];
    renameInput.value = "Renamed";
    renameInput.dispatch("blur", { relatedTarget: null });
    await flushMicrotasks();
    assert.equal(mutations.length, 0, "blur must not fire PATCH mutation during inline rename");

    const notesArea = host.findAll((n) => n.tagName === "TEXTAREA")[0];
    const resetBtn = host.findAll((n) => n.tagName === "BUTTON" && n.textContent === "Reset")[0];
    assert.equal(resetBtn.disabled, true);
    notesArea.value = "draft note";
    notesArea.parentNode.parentNode.dispatch("input");
    assert.equal(resetBtn.disabled, false);
    resetBtn.dispatch("click");
    assert.equal(notesArea.value, "");
    assert.equal(resetBtn.disabled, true);

    const storeBtn = host.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Store CI token",
    )[0];
    storeBtn.dispatch("click");
    assert.equal(drawer.hasUnsavedState(), true);

    viewRoot.replaceChildren();
    const rebuiltRow = doc.createElement("div");
    rebuiltRow.dataset.email = "alpha@example.com";
    const rebuiltBtn = doc.createElement("button");
    rebuiltBtn.className = "account-open-btn";
    rebuiltRow.appendChild(rebuiltBtn);
    viewRoot.appendChild(rebuiltRow);
    triggerBtn.isConnected = false;

    drawer.close();
    assert.equal(shell.inert, false);
    assert.equal(doc.activeElement, rebuiltBtn);
    drawer.destroy();
  });
});

test("drawer-secrets preserves input on validation/server error and aborts settleCiToken cleanly", async () => {
  await withFakeDom(async () => {
    const { buildStoreCiTokenPanel, buildGenerateCiTokenPanel } =
      await loadMod("drawer-secrets.js");
    const account = makeAccount("alpha@example.com");
    const failApi = makeStubApi({
      mutate: async (_p, _m, _b, onDone) => onDone({ ok: false, body: { error: "bad token" } }),
    });
    const storePanel = buildStoreCiTokenPanel(account, failApi, () => {});
    const input = storePanel.findAll((n) => n.tagName === "INPUT")[0];
    const status = storePanel.findAll((n) => n.className.includes("panel-status"))[0];
    const form = storePanel.findAll((n) => n.tagName === "FORM")[0];
    assert.equal(status.getAttribute("role"), "status");
    assert.equal(status.getAttribute("aria-live"), "polite");

    form.dispatch("submit", { preventDefault: () => {} });
    await flushMicrotasks();
    assert.equal(input.getAttribute("aria-invalid"), "true");
    assert.equal(status.getAttribute("role"), "alert");

    input.value = "sk-ant-oat01-preserve-me";
    form.dispatch("submit", { preventDefault: () => {} });
    await flushMicrotasks();
    assert.equal(input.value, "sk-ant-oat01-preserve-me");
    assert.match(status.className, /say crit/);

    let pollCalls = 0;
    const ac = new AbortController();
    const genApi = makeStubApi({
      send: async (url) => {
        if (url.endsWith("/code")) {
          return { ok: true, body: { state: "Pending" } };
        }
        pollCalls += 1;
        return { ok: true, body: { state: "Pending" } };
      },
    });
    const genPanel = buildGenerateCiTokenPanel({
      account,
      dashboard: makeSampleDashboard([account]),
      api: genApi,
      activeSession: { id: "s1", signInUrl: "https://example.com" },
      signal: ac.signal,
      pollIntervalMs: 10,
      maxSettleMs: 500,
      onClose: () => {},
      onRerender: () => {},
    });
    const codeInput = genPanel.findAll((n) => n.tagName === "INPUT")[0];
    codeInput.value = "code-123";
    genPanel
      .findAll((n) => n.tagName === "FORM")[0]
      .dispatch("submit", { preventDefault: () => {} });
    await flushMicrotasks();
    ac.abort();
    await new Promise((r) => setTimeout(r, 30));
    assert.equal(pollCalls, 0, "aborted signal must stop settleCiToken polling");
  });
});

test("client-telemetry redacts PII/paths/tokens, flushes on visibilitychange hidden, and labels trace chips", async () => {
  await withFakeDom(async () => {
    const { createClientTelemetry, appendActionTimeline } = await loadMod("ui/client-telemetry.js");
    const docListeners = new Map();
    const fakeDoc = {
      visibilityState: "visible",
      hidden: false,
      addEventListener: (t, fn) => docListeners.set(t, fn),
      removeEventListener: (t) => docListeners.delete(t),
    };
    const sent = [];
    const telemetry = createClientTelemetry({
      flushMs: 60000,
      doc: fakeDoc,
      win: { addEventListener() {}, removeEventListener() {} },
      sendBatch: (body, opts) => sent.push({ body, opts }),
    });
    telemetry.start();
    const samplePath = ["", "home", "alice", "secret.json"].join("/");
    telemetry.recordAction(`delete-cred:${samplePath}`, "alice@example.com", {
      summary: "Bearer abcdef1234567890 failed for alice@example.com",
    });
    telemetry.recordToast("Token sk-ant-api03-secretvalue123456 for alice@example.com", "error");

    fakeDoc.visibilityState = "hidden";
    fakeDoc.hidden = true;
    docListeners.get("visibilitychange")?.();
    assert.equal(sent.length, 1);
    assert.equal(sent[0].opts.keepalive, true);
    assert.equal(sent[0].body.includes("alice@example.com"), false);
    assert.equal(sent[0].body.includes(samplePath), false);
    assert.equal(sent[0].body.includes("sk-ant-api03-secretvalue123456"), false);
    assert.equal(sent[0].body.includes("abcdef1234567890"), false);
    telemetry.stop();

    const card = globalThis.document.createElement("div");
    appendActionTimeline(
      card,
      {
        actionsData: [
          {
            timestamp: "2026-12-24T12:34:56Z",
            actor: "ui",
            action: "refresh",
            statusCode: 200,
            durationMs: 12,
            traceId: "abcdef1234567890abcdef1234567890",
          },
        ],
        tracesData: [],
        selectedTraceId: null,
        onSelectTrace: () => {},
      },
      () => globalThis.document.createElement("li"),
    );
    const chip = card.findAll((n) => n.className.includes("action-trace-chip"))[0];
    assert.equal(chip.getAttribute("aria-label"), "Filter trace abcdef12");
  });
});

test("app.js restores shell/density/typography/radius sync before reveal and wraps #instance-token in <main>", () => {
  const { fakeDocument } = createFakeDom();
  const fakeWindow = makeWindow();
  const rootProps = {};
  fakeDocument.documentElement.style.setProperty = (k, v) => {
    rootProps[k] = v;
  };
  const shell = fakeDocument.createElement("div");
  shell.id = "app-shell";
  shell.setAttribute("data-shell", "sidebar");
  shell.hidden = true;
  fakeDocument.body.appendChild(shell);

  fakeWindow.localStorage = {
    getItem: (key) =>
      key === "ccar.view.v2"
        ? JSON.stringify({
            theme: "dark",
            preset: "obsidian",
            shell: "topbar",
            density: "compact",
            typography: "sans",
            accentHue: 210,
            radiusLg: 8,
          })
        : null,
  };

  const code = fs.readFileSync(path.join(WWWROOT, "app.js"), "utf8");
  vm.runInNewContext(code, {
    document: fakeDocument,
    window: fakeWindow,
    globalThis: fakeWindow,
    fetch: async () => ({ ok: false, status: 401, text: async () => "{}" }),
    setTimeout,
    clearTimeout,
    setInterval,
    clearInterval,
    Uint8Array,
    crypto: globalThis.crypto,
  });

  assert.equal(fakeDocument.documentElement.getAttribute("data-theme"), "dark");
  assert.equal(fakeDocument.documentElement.getAttribute("data-density"), "compact");
  assert.equal(fakeDocument.documentElement.getAttribute("data-typography"), "sans");
  assert.equal(shell.getAttribute("data-shell"), "topbar");
  assert.equal(rootProps["--radius-lg"], "8px");
  assert.equal(rootProps["--radius-md"], "4px");

  const tokenMain = fakeDocument.getElementById("instance-token-main");
  assert.ok(tokenMain);
  assert.equal(tokenMain.tagName, "MAIN");
  assert.ok(tokenMain.findAll((n) => n.id === "instance-token").length === 1);
});

test("boot.js scopes Fleet badge to fleet issues, honors keyboardShortcuts=false, updates document.title, and adds Retry now on reconnect", async () => {
  await withFakeDom(async (doc) => {
    const { primaryNav: nav, banner, toast } = mountShellDom(doc);

    const { startApp } = await loadMod("boot.js");
    const account = makeAccount("alpha@example.com");
    const dashboard = {
      ...makeSampleDashboard([account]),
      alerts: [
        {
          account: "alpha@example.com",
          window: "7-day",
          level: "warning",
          percent: 80,
          threshold: 70,
        },
      ],
      warnings: [],
    };
    let hooks = null;
    let refreshCalls = 0;
    const api = makeStubApi({
      setHooks: (h) => {
        hooks = h;
      },
      refresh: async () => {
        refreshCalls += 1;
      },
    });
    startApp({ api, initialDashboard: dashboard, initialSides: [], initialRemoteControl: null });

    assert.equal(toast.hidden, false, "#toast unhidden at boot");
    assert.equal(doc.title, "Burn queue - Account rotation");
    const fleetNav = nav.findAll((n) => n.dataset?.tab === "fleet")[0];
    assert.equal(fleetNav.findAll((n) => n.className === "nav-badge").length, 0);
    fleetNav.dispatch("click");
    assert.equal(doc.title, "Fleet - Account rotation");

    hooks.onConnectionState(false, "HTTP 503");
    assert.equal(banner.getAttribute("role"), "alert");
    const retryBtn = banner.findAll(
      (n) => n.tagName === "BUTTON" && n.textContent === "Retry now",
    )[0];
    assert.ok(retryBtn);
    retryBtn.dispatch("click");
    assert.equal(refreshCalls, 1);
    hooks.onStopCleanup();
    await flushMicrotasks();
  });
});

test("boot.js restores SSE via onBootstrapSuccess after onAuthLost and keeps non-editable button focus live", async () => {
  const prevEventSource = globalThis.EventSource;
  const createdSources = [];
  class FakeEventSource {
    constructor(url) {
      this.url = url;
      this.closed = false;
      this.readyState = 1;
      createdSources.push(this);
    }
    addEventListener() {}
    close() {
      this.closed = true;
      this.readyState = 2;
    }
  }
  globalThis.EventSource = FakeEventSource;
  try {
    await withFakeDom(async (doc) => {
      const { viewRoot } = mountShellDom(doc);

      const { startApp } = await loadMod("boot.js");
      const alpha = makeAccount("alpha@example.com", {
        roster: { alias: "Alpha v1", ciRoles: [] },
      });
      let hooks = null;
      const api = makeStubApi({
        setHooks: (h) => {
          hooks = h;
        },
      });
      startApp({
        api,
        initialDashboard: makeSampleDashboard([alpha]),
        initialSides: [],
        initialRemoteControl: null,
      });

      assert.equal(createdSources.length, 1);
      hooks.onBootstrapSuccess();
      assert.equal(createdSources.length, 1, "idempotent when stream is already running");
      hooks.onAuthLost();
      assert.equal(createdSources[0].closed, true);
      hooks.onBootstrapSuccess();
      assert.equal(createdSources.length, 2);

      const inspectBtn = viewRoot.findAll(
        (n) => n.tagName === "BUTTON" && n.className.includes("account-open-btn"),
      )[0];
      assert.ok(inspectBtn);
      inspectBtn.focus();
      const alphaV2 = makeAccount("alpha@example.com", {
        roster: { alias: "Alpha v2", ciRoles: [] },
      });
      hooks.onDashboard(makeSampleDashboard([alphaV2]), [], null, false);
      assert.match(viewRoot.collectText(), /Alpha v2/);
      const rebuiltInspectBtn = viewRoot.findAll(
        (n) => n.tagName === "BUTTON" && n.className.includes("account-open-btn"),
      )[0];
      assert.equal(doc.activeElement, rebuiltInspectBtn);

      const searchInput = viewRoot.findAll((n) => n.tagName === "INPUT")[0];
      assert.ok(searchInput);
      searchInput.focus();
      const alphaV3 = makeAccount("alpha@example.com", {
        roster: { alias: "Alpha v3", ciRoles: [] },
      });
      hooks.onDashboard(makeSampleDashboard([alphaV3]), [], null, false);
      assert.doesNotMatch(viewRoot.collectText(), /Alpha v3/);

      doc.dispatch("focusout", { relatedTarget: rebuiltInspectBtn });
      await new Promise((r) => setTimeout(r, 10));
      assert.doesNotMatch(viewRoot.collectText(), /Alpha v3/);

      searchInput.blur();
      doc.dispatch("focusout", { relatedTarget: null });
      await new Promise((r) => setTimeout(r, 10));
      assert.match(viewRoot.collectText(), /Alpha v3/);

      hooks.onStopCleanup();
      await flushMicrotasks();
    });
  } finally {
    globalThis.EventSource = prevEventSource;
  }
});

test("inspector-drawer tracks inline rename unsaved state and recovers when mutate resolves {failed:true} without onDone", async () => {
  await withFakeDom(async (doc) => {
    const { createInspectorDrawer } = await loadMod("inspector-drawer.js");
    const host = doc.createElement("div");
    host.id = "inspector-host";
    host.hidden = true;
    doc.body.appendChild(host);

    let mode = "failed";
    let calls = 0;
    const api = makeStubApi({
      mutate: async (_p, _m, _b, onDone) => {
        calls += 1;
        if (mode === "failed") return { failed: true };
        onDone?.({ ok: true, body: {} });
        return undefined;
      },
    });
    const account = makeAccount("alpha@example.com", { roster: { alias: "Alpha", ciRoles: [] } });
    const drawer = createInspectorDrawer(host);
    drawer.render({
      mode: "account",
      email: account.email,
      dashboard: makeSampleDashboard([account]),
      sides: [],
      api,
      onClose: () => drawer.render({ mode: null }),
    });

    const clickRename = () =>
      host
        .findAll((n) => n.tagName === "BUTTON" && n.collectText().trim() === "Rename")[0]
        .dispatch("click");
    const renameControls = () => ({
      input: host.findAll((n) => n.className === "rename-input")[0],
      saveBtn: host.findAll((n) => n.tagName === "BUTTON" && n.textContent === "Save")[0],
      cancelBtn: host.findAll((n) => n.tagName === "BUTTON" && n.textContent === "Cancel")[0],
    });

    assert.equal(drawer.hasUnsavedState(), false);
    clickRename();
    assert.equal(drawer.hasUnsavedState(), true);
    renameControls().cancelBtn.dispatch("click");
    assert.equal(drawer.hasUnsavedState(), false);

    clickRename();
    const first = renameControls();
    first.input.value = "Beta Name";
    first.saveBtn.dispatch("click");
    await flushMicrotasks();
    assert.equal(calls, 1);
    assert.equal(first.saveBtn.disabled, false);
    assert.equal(first.cancelBtn.disabled, false);
    assert.equal(first.input.value, "Beta Name");
    assert.equal(drawer.hasUnsavedState(), true);

    mode = "ok";
    first.saveBtn.dispatch("click");
    await flushMicrotasks();
    assert.equal(calls, 2);
    assert.equal(account.roster.alias, "Beta Name");
    assert.equal(drawer.hasUnsavedState(), false);

    clickRename();
    const second = renameControls();
    second.input.value = "Gamma Name";
    mode = "failed";
    second.saveBtn.dispatch("click");
    await flushMicrotasks();
    second.cancelBtn.dispatch("click");
    assert.equal(drawer.hasUnsavedState(), false);
    drawer.destroy();
  });
});

test("restoreFocusState matches ledger row buttons by exact aria-label priority rather than first button", async () => {
  await withFakeDom(async (doc) => {
    const { captureFocusState, restoreFocusState } = await loadMod("dom.js");
    const mkBtn = (label, cls = "") => {
      const b = doc.createElement("button");
      if (cls) b.className = cls;
      b.setAttribute("aria-label", label);
      return b;
    };
    const buildLedgerRow = () => {
      const container = doc.createElement("div");
      const row = doc.createElement("div");
      row.dataset.email = "alpha@example.com";
      const diagBtn = mkBtn("Toggle diagnostics for Alpha");
      const inspectBtn = mkBtn("Inspect Alpha", "account-open-btn");
      const assignBtn = mkBtn("Assign Alpha");
      for (const b of [diagBtn, inspectBtn, assignBtn]) row.appendChild(b);
      container.appendChild(row);
      return { container, diagBtn, inspectBtn, assignBtn };
    };

    const before = buildLedgerRow();
    doc.body.appendChild(before.container);
    before.assignBtn.focus();
    const saved = captureFocusState(before.container);
    assert.equal(saved.ariaLabel, "Assign Alpha");

    const after = buildLedgerRow();
    doc.body.appendChild(after.container);
    restoreFocusState(after.container, saved);
    assert.equal(doc.activeElement, after.assignBtn);
    assert.notEqual(doc.activeElement, after.diagBtn);

    const missingLabelRow = buildLedgerRow();
    missingLabelRow.assignBtn.setAttribute("aria-label", "Different action");
    doc.body.appendChild(missingLabelRow.container);
    restoreFocusState(missingLabelRow.container, saved);
    assert.equal(doc.activeElement, missingLabelRow.inspectBtn);
  });
});

test("app.js keeps bootstrap single-flight across rapid Retry now clicks and preserves mutate failure/skip outcomes", async () => {
  const { fakeDocument } = createFakeDom();
  mountShellDom(fakeDocument);
  mountInstanceToken(fakeDocument, "tok-single-flight");

  let dashCalls = 0;
  let resolveSecondDash;
  let startAppCalls = 0;
  let capturedApi = null;
  let failMutate = false;
  let releasePendingMutate;
  const sampleDash = { ...makeSampleDashboard([makeAccount("a@example.com")]), sides: [] };

  runAppSource({
    document: fakeDocument,
    fetch: async (url) => {
      if (url === "/api/dashboard") {
        dashCalls += 1;
        if (dashCalls === 1) return { ok: false, status: 503, text: async () => "{}" };
        if (dashCalls === 2) {
          return new Promise((resolve) => {
            resolveSecondDash = resolve;
          });
        }
        return { ok: true, status: 200, text: async () => JSON.stringify(sampleDash) };
      }
      if (url === "/api/fail-op" && failMutate) throw new Error("network down");
      if (url === "/api/hold-op") {
        return new Promise((resolve) => {
          releasePendingMutate = resolve;
        });
      }
      return { ok: true, status: 200, text: async () => "[]" };
    },
    loadBoot: async () => ({
      startApp: ({ api }) => {
        startAppCalls += 1;
        capturedApi = api;
      },
    }),
  });

  await flushMicrotasks();
  await flushMicrotasks();
  const retryBtn = fakeDocument.getElementById("bootstrap-retry-btn");
  assert.ok(retryBtn);
  assert.equal(retryBtn.disabled, false);

  retryBtn.dispatch("click");
  assert.equal(retryBtn.disabled, true);
  retryBtn.dispatch("click");
  assert.equal(dashCalls, 2);

  resolveSecondDash({ ok: true, status: 200, text: async () => JSON.stringify(sampleDash) });
  await flushMicrotasks();
  await flushMicrotasks();
  assert.equal(startAppCalls, 1);

  failMutate = true;
  assert.deepEqual(await capturedApi.mutate("/api/fail-op", "POST", null, () => {}, "op:fail"), {
    failed: true,
  });
  const held = capturedApi.mutate("/api/hold-op", "POST", null, null, "op:hold");
  assert.deepEqual(await capturedApi.mutate("/api/hold-op", "POST", null, null, "op:hold"), {
    skipped: true,
  });
  releasePendingMutate({ ok: true, status: 200, text: async () => "{}" });
  await held;
});
