const assert = require("node:assert/strict");
const test = require("node:test");

const { loadMod, withFakeDom } = require("./fleet-test-harness.js");

const NOW = Date.parse("2026-12-21T15:00:00Z");

function makeAccount(email, overrides = {}) {
  const capturedAt = new Date(NOW - 5 * 60 * 1000).toISOString();
  return {
    email,
    isLive: false,
    hasCredentials: true,
    standing: "usable",
    canSwitchHere: true,
    offeredTo: ["wsl"],
    heldAway: false,
    cliLoggedOut: null,
    loginDead: false,
    loginPaused: false,
    sessionFamilyCount: 1,
    parkedSessionCount: 1,
    activeHolders: [],
    isMultiActive: false,
    holders: [],
    peerLoggedInMachines: [],
    peerStoredSecrets: [],
    peerPullAvailableFrom: null,
    remoteTargets: [],
    roster: {
      email,
      alias: email.split("@")[0],
      paused: false,
      ciRoles: [],
      ciTokenStoredOn: null,
      consoleApiKeySetOn: null,
    },
    refresh: { state: "idle", message: null, retryAt: null },
    usage: {
      source: "refresh",
      capturedAt,
      limits: [
        {
          kind: "weekly_all",
          label: "7-day",
          percent: 25,
          resetsAt: new Date(NOW + 72 * 3600 * 1000).toISOString(),
          known: true,
          windowReset: false,
          capturedAt,
        },
        {
          kind: "session",
          label: "5-hour",
          percent: 15,
          resetsAt: new Date(NOW + 3 * 3600 * 1000).toISOString(),
          known: true,
          windowReset: false,
          capturedAt,
        },
      ],
    },
    ...overrides,
  };
}

function makeLimitedAccount(email, overrides = {}) {
  const capturedAt = new Date(NOW - 2 * 60 * 1000).toISOString();
  return makeAccount(email, {
    standing: "exhausted",
    usage: {
      source: "refresh",
      capturedAt,
      limits: [
        {
          kind: "session",
          label: "5-hour",
          known: true,
          windowReset: false,
          percent: 100,
          capturedAt,
          resetsAt: new Date(NOW + 2 * 3600 * 1000).toISOString(),
        },
        {
          kind: "weekly_all",
          label: "7-day",
          known: true,
          windowReset: false,
          percent: 100,
          capturedAt,
          resetsAt: new Date(NOW + 48 * 3600 * 1000).toISOString(),
        },
      ],
    },
    ...overrides,
  });
}

function makeStaleAccount(email, minutesOld, overrides = {}) {
  const capturedAt = new Date(NOW - minutesOld * 60 * 1000).toISOString();
  return makeAccount(email, {
    standing: "usable",
    canSwitchHere: true,
    offeredTo: ["wsl"],
    usage: {
      source: "refresh",
      capturedAt,
      limits: [
        {
          kind: "session",
          label: "5-hour",
          known: true,
          windowReset: false,
          percent: 15,
          capturedAt,
          resetsAt: new Date(NOW + 3 * 3600 * 1000).toISOString(),
        },
        {
          kind: "weekly_all",
          label: "7-day",
          known: true,
          windowReset: false,
          percent: 25,
          capturedAt,
          resetsAt: new Date(NOW + 72 * 3600 * 1000).toISOString(),
        },
      ],
    },
    ...overrides,
  });
}

function makePromptDashboard(accounts, extra = {}) {
  return {
    capturedAt: new Date(NOW).toISOString(),
    machineId: "desktop-01",
    machineLabel: "Desktop",
    localSide: "windows",
    version: "3.9.2",
    banner: null,
    setup: null,
    accounts,
    alerts: [],
    warnings: [],
    remotePeers: [],
    refresh: { inProgress: false, lockedUntil: null, summary: "" },
    alertThresholds: { weekly: [70, 90], session: [50, 75] },
    ...extra,
  };
}

function makeApiStub(overrides = {}) {
  return {
    isBusy: () => false,
    isActionInFlight: () => false,
    switchTo: () => {},
    switchSide: () => {},
    releaseSide: () => {},
    refreshAll: () => {},
    ...overrides,
  };
}

test("switch-prompts ribbon shows 'Switch now to <name>' when live account is at limit with a fresh spare", async () => {
  await withFakeDom(async () => {
    const { buildSwitchPromptsSection } = await loadMod("ui/switch-prompts.js");
    const { renderFleetStrip } = await loadMod("fleet-strip.js");

    const live = makeLimitedAccount("alpha@example.com", { isLive: true });
    const spare = makeAccount("beta@example.com");
    const dashboard = makePromptDashboard([live, spare]);

    const calls = [];
    const api = makeApiStub({
      switchTo: (email) => calls.push(["switchTo", email]),
    });

    const section = buildSwitchPromptsSection({ dashboard, sides: [], policy: null, api });
    assert.ok(section, "Switch prompts ribbon should render when live account is at limit");
    assert.equal(section.getAttribute("role"), "region");
    assert.equal(section.getAttribute("aria-label"), "Switch prompts");

    const text = section.collectText();
    assert.match(text, /Switch now/);
    assert.match(text, /alpha is at its usage limit\./);
    assert.equal(text.includes("\u2014"), false, "no em dashes in switch prompt text");

    const btn = section.findAll((n) => n.dataset?.testid === "switch-now-btn")[0];
    assert.ok(btn, "Switch now button should render");
    assert.equal(btn.collectText(), "Switch now to beta");
    assert.equal(btn.dataset.actionKey, "switch:local:beta@example.com");
    assert.equal(btn.dataset.target, "beta@example.com");
    assert.equal(calls.length, 0, "nothing switches until clicked");

    btn.click();
    assert.deepEqual(calls, [["switchTo", "beta@example.com"]]);

    const strip = renderFleetStrip({
      dashboard,
      sides: [],
      state: { selectedMachine: "local" },
      api,
      onInspect: () => {},
    });
    const chipBtn = strip.findAll((n) => n.className.includes("side-action-btn"))[0];
    assert.ok(chipBtn);
    assert.equal(chipBtn.textContent, "Switch now to beta");
  });
});

test("switch-prompts handles Fable model-limited live account and never names another model-limited account", async () => {
  await withFakeDom(async () => {
    const { buildSwitchPromptsSection } = await loadMod("ui/switch-prompts.js");

    const live = makeAccount("live@example.com", {
      isLive: true,
      standing: "model-limited",
      limitedModel: "Fable",
    });
    const alsoModelLimited = makeAccount("fable-cap@example.com", {
      standing: "model-limited",
      limitedModel: "Fable",
    });
    const cleanSpare = makeAccount("clean@example.com");
    const dashboard = makePromptDashboard([live, alsoModelLimited, cleanSpare]);

    const section = buildSwitchPromptsSection({
      dashboard,
      sides: [],
      policy: null,
      api: makeApiStub(),
    });
    assert.ok(section);
    const btn = section.findAll((n) => n.dataset?.testid === "switch-now-btn")[0];
    assert.ok(btn);
    assert.equal(btn.collectText(), "Switch now to clean");
    assert.equal(btn.dataset.target, "clean@example.com");
  });
});

test("switch-prompts names unverified account + age and offers Refresh usage when all usable spares are stale", async () => {
  await withFakeDom(async () => {
    const { buildSwitchPromptsSection } = await loadMod("ui/switch-prompts.js");
    const { renderFleetStrip } = await loadMod("fleet-strip.js");

    const live = makeLimitedAccount("alpha@example.com", { isLive: true });
    const staleSpare = makeStaleAccount("stale@example.com", 45);
    const dashboard = makePromptDashboard([live, staleSpare]);

    let refreshed = 0;
    const api = makeApiStub({
      refreshAll: () => {
        refreshed += 1;
      },
    });

    const section = buildSwitchPromptsSection({
      dashboard,
      sides: [],
      policy: { staleThresholdMinutes: 30 },
      api,
    });
    assert.ok(section);
    const text = section.collectText();
    assert.match(text, /alpha is at its usage limit\./);
    assert.match(text, /No account to switch to has usage read in the last 30 min\./);
    assert.match(text, /stale is unverified, figures 45 min old; refresh before switching\./);
    assert.equal(text.includes("\u2014"), false, "no em dashes in stale prompt text");

    assert.equal(
      section.findAll((n) => n.dataset?.testid === "switch-now-btn").length,
      0,
      "no switch-now button when every usable account is stale",
    );
    const refreshBtn = section.findAll((n) => n.dataset?.testid === "switch-prompt-refresh-btn")[0];
    assert.ok(refreshBtn, "Refresh usage button must be offered when spares are unverified");
    assert.equal(refreshBtn.collectText(), "Refresh usage");
    assert.equal(refreshBtn.dataset.actionKey, "refresh:all");
    assert.equal(refreshBtn.disabled, false);

    refreshBtn.click();
    assert.equal(refreshed, 1);

    const strip = renderFleetStrip({
      dashboard,
      sides: [],
      state: { selectedMachine: "local" },
      policy: { staleThresholdMinutes: 30 },
      api,
      onInspect: () => {},
    });
    const chipRefreshBtn = strip.findAll((n) => n.dataset?.testid === "side-refresh-usage-btn")[0];
    assert.ok(chipRefreshBtn, "affected side chip should also offer Refresh usage");
    assert.equal(chipRefreshBtn.textContent, "Refresh usage");
    chipRefreshBtn.click();
    assert.equal(refreshed, 2);

    const lockedDashboard = makePromptDashboard([live, staleSpare], {
      refresh: {
        inProgress: false,
        lockedUntil: new Date(NOW + 45 * 1000).toISOString(),
        summary: "",
      },
    });
    const lockedSection = buildSwitchPromptsSection({
      dashboard: lockedDashboard,
      sides: [],
      policy: { staleThresholdMinutes: 30 },
      api,
    });
    const lockedBtn = lockedSection.findAll(
      (n) => n.dataset?.testid === "switch-prompt-refresh-btn",
    )[0];
    assert.equal(lockedBtn.disabled, true);
    assert.equal(lockedBtn.getAttribute("data-base-disabled"), "true");
    lockedBtn.click();
    assert.equal(refreshed, 2, "locked Refresh usage button must not trigger refresh");
  });
});

test("switch-prompts handles WSL peer side switch and no-headroom fallback", async () => {
  await withFakeDom(async () => {
    const { buildSwitchPromptsSection } = await loadMod("ui/switch-prompts.js");

    const wslLive = makeLimitedAccount("wsl-acct@example.com", { isLive: false });
    const wslSpare = makeAccount("wsl-spare@example.com", { offeredTo: ["wsl"] });
    const dashboard = makePromptDashboard([wslLive, wslSpare]);
    const sides = [{ side: "wsl", online: true, liveAccount: "wsl-acct@example.com" }];

    const calls = [];
    const api = makeApiStub({
      switchSide: (side, email) => calls.push(["switchSide", side, email]),
    });

    const section = buildSwitchPromptsSection({ dashboard, sides, policy: null, api });
    assert.ok(section);
    assert.match(section.collectText(), /wsl side: wsl-acct is at its usage limit\./);
    const btn = section.findAll((n) => n.dataset?.testid === "switch-now-btn")[0];
    assert.ok(btn);
    assert.equal(btn.collectText(), "Switch now to wsl-spare");
    assert.equal(btn.dataset.actionKey, "switch:wsl:wsl-spare@example.com");
    btn.click();
    assert.deepEqual(calls, [["switchSide", "wsl", "wsl-spare@example.com"]]);

    const exhaustedOther = makeLimitedAccount("other@example.com");
    const noHeadroomDash = makePromptDashboard([
      makeLimitedAccount("alpha@example.com", { isLive: true }),
      exhaustedOther,
    ]);
    const noHeadroomSection = buildSwitchPromptsSection({
      dashboard: noHeadroomDash,
      sides: [],
      policy: null,
      api,
    });
    assert.ok(noHeadroomSection);
    assert.match(
      noHeadroomSection.collectText(),
      /alpha is at its usage limit\. No other account has headroom\./,
    );
    assert.equal(
      noHeadroomSection.findAll((n) => n.tagName === "BUTTON").length,
      0,
      "no action button when no other account has headroom",
    );
  });
});

test("renderBurnView includes switch-prompts ribbon only when a side is at limit", async () => {
  await withFakeDom(async () => {
    const { renderBurnView } = await loadMod("views/burn-view.js");
    const { DEFAULT_VIEW_V2 } = await loadMod("store.js");

    const healthyDash = makePromptDashboard([
      makeAccount("alpha@example.com", { isLive: true }),
      makeAccount("beta@example.com"),
    ]);
    const healthyView = renderBurnView({
      dashboard: healthyDash,
      sides: [],
      state: { ...DEFAULT_VIEW_V2 },
      policy: null,
      api: makeApiStub(),
      onStateChange: () => {},
      onInspect: () => {},
      onAddAccount: () => {},
      onRerender: () => {},
      filterFlyoutOpen: false,
    });
    assert.equal(
      healthyView.findAll((n) => n.dataset?.testid === "switch-prompts-ribbon").length,
      0,
      "healthy burn view must not render switch-prompts ribbon",
    );

    const limitedDash = makePromptDashboard([
      makeLimitedAccount("alpha@example.com", { isLive: true }),
      makeStaleAccount("beta@example.com", 42),
    ]);
    const limitedView = renderBurnView({
      dashboard: limitedDash,
      sides: [],
      state: { ...DEFAULT_VIEW_V2 },
      policy: { staleThresholdMinutes: 30 },
      api: makeApiStub(),
      onStateChange: () => {},
      onInspect: () => {},
      onAddAccount: () => {},
      onRerender: () => {},
      filterFlyoutOpen: false,
    });
    const ribbons = limitedView.findAll((n) => n.dataset?.testid === "switch-prompts-ribbon");
    assert.equal(ribbons.length, 1, "at-limit burn view must render switch-prompts ribbon");
    assert.match(ribbons[0].collectText(), /beta is unverified, figures 42 min old/);
    assert.equal(
      ribbons[0].findAll((n) => n.dataset?.testid === "switch-prompt-refresh-btn").length,
      1,
    );
  });
});

test("switch-prompts excludes accounts already active on another side and matches fleet-strip recommendations", async () => {
  await withFakeDom(async () => {
    const { buildSwitchPromptsSection } = await loadMod("ui/switch-prompts.js");
    const { renderFleetStrip } = await loadMod("fleet-strip.js");

    const exhaustedNative = makeLimitedAccount("native@example.com", { isLive: true });
    const activeOnWsl = makeAccount("active@example.com", {
      canSwitchHere: true,
      parkedSessionCount: 1,
    });
    const unusedSpare = makeAccount("spare@example.com");
    const sides = [{ side: "wsl", online: true, liveAccount: "active@example.com" }];
    const dashboard = makePromptDashboard([exhaustedNative, activeOnWsl, unusedSpare]);

    const section = buildSwitchPromptsSection({
      dashboard,
      sides,
      policy: { staleThresholdMinutes: 30 },
      api: makeApiStub(),
    });
    assert.ok(section);
    const ribbonBtn = section.findAll((n) => n.dataset?.testid === "switch-now-btn")[0];
    assert.ok(ribbonBtn);
    assert.equal(ribbonBtn.collectText(), "Switch now to spare");
    assert.equal(ribbonBtn.dataset.target, "spare@example.com");

    const strip = renderFleetStrip({
      dashboard,
      sides,
      state: { selectedMachine: "local" },
      policy: { staleThresholdMinutes: 30 },
      api: makeApiStub(),
      onInspect: () => {},
    });
    const nativeChip = strip.findAll((n) => n.dataset?.sideKey === "desktop-01:windows")[0];
    const chipBtn = nativeChip.findAll((n) => n.className.includes("side-action-btn"))[0];
    assert.ok(chipBtn);
    assert.equal(chipBtn.textContent, "Switch now to spare");

    const staleSpare = makeStaleAccount("stale-spare@example.com", 45);
    const staleDash = makePromptDashboard([exhaustedNative, activeOnWsl, staleSpare]);
    const staleSection = buildSwitchPromptsSection({
      dashboard: staleDash,
      sides,
      policy: { staleThresholdMinutes: 30 },
      api: makeApiStub(),
    });
    assert.ok(staleSection);
    assert.equal(
      staleSection.findAll((n) => n.dataset?.testid === "switch-now-btn").length,
      0,
      "must not recommend account already active on WSL when unused spare is stale",
    );
    assert.match(
      staleSection.collectText(),
      /stale-spare is unverified, figures 45 min old; refresh before switching\./,
    );
    assert.equal(
      staleSection.findAll((n) => n.dataset?.testid === "switch-prompt-refresh-btn").length,
      1,
    );
  });
});
