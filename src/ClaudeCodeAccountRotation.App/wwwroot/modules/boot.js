import {
  captureFocusState,
  captureScrollState,
  confirmAction,
  el,
  iconTextButton,
  isEditableControl,
  keepOpenDisclosures,
  observeStickyNavHeight,
  pushToast,
  readTabFromHash,
  refreshLiveAgoNodes,
  restoreFocusState,
  restoreScrollState,
  safeStorage,
  syncMatrixScrollHints,
  syncTabHash,
} from "./dom.js";
import {
  passState,
  pluralize,
  remoteControlQuestion,
  switchedToast,
  uniqueName,
  viewAnnouncement,
} from "./domain.js";
import { attachViewApi, classifyInvalidationEvents, createEventStream } from "./event-stream.js";
import { fleetSyncSummary, resolveSelectedMachine } from "./fleet-domain.js";
import { icon } from "./icons.js";
import { createInspectorDrawer } from "./inspector-drawer.js";
import { resolveEffectiveMachineFilter } from "./ledger-filters.js";
import { apiKeyCheckToast, filterCounts, keptKeyToast, refused } from "./roles.js";
import {
  createStore,
  hasStoredView,
  statePatchFromUiPreferences,
  uiPreferencesFromState,
} from "./store.js";
import { attachStudioApi, saveServerSettings } from "./studio-api.js";
import { applyUiPreferences, createStudioDrawer, syncActionButtons } from "./studio-drawer.js";
import { createChangeTracker } from "./ui/change-tracker.js";
import {
  createClientTelemetry,
  createInspectBridge,
  mintTraceContext,
} from "./ui/client-telemetry.js";
import { createAccountsView } from "./views/accounts-view.js";
import { createAssignView } from "./views/assign-view.js";
import { renderBurnView } from "./views/burn-view.js";
import { createFleetView } from "./views/fleet-view.js";

const LIVE_AGO_TICK_MS = 30000;
const NAV_TABS = [
  { id: "burn", label: "Burn queue", shortLabel: "Burn", iconName: "flame", shortcut: "1" },
  { id: "assign", label: "Assign roles", shortLabel: "Assign", iconName: "layers", shortcut: "2" },
  { id: "fleet", label: "Fleet", shortLabel: "Fleet", iconName: "server", shortcut: "3" },
  { id: "accounts", label: "Accounts", shortLabel: "Accounts", iconName: "users", shortcut: "4" },
];
const TAB_IDS = NAV_TABS.map((tab) => tab.id);

function buildNavLink(tab, active, badgeCount, compact, onSelect) {
  const btn = el("button", `nav-item${active ? " active" : ""}`);
  btn.type = "button";
  btn.dataset.tab = tab.id;
  btn.setAttribute("aria-current", active ? "page" : "false");
  btn.title = `${tab.label} (press ${tab.shortcut})`;
  btn.appendChild(icon(tab.iconName, { size: 16 }));
  btn.appendChild(el("span", "nav-label", compact ? tab.shortLabel : tab.label));
  if (badgeCount > 0) {
    const badge = btn.appendChild(el("span", "nav-badge", String(badgeCount)));
    badge.title = pluralize(badgeCount, "attention item");
  }
  btn.addEventListener("click", () => onSelect(tab.id));
  return btn;
}

function buildSegControl(choices, current, onPick) {
  const seg = el("div", "seg-control");
  for (const [value, label, iconName] of choices) {
    const active = current === value;
    const btn = iconTextButton(label, iconName, `seg-choice${active ? " active" : ""}`, () =>
      onPick(value),
    );
    btn.setAttribute("aria-pressed", String(active));
    seg.appendChild(btn);
  }
  return seg;
}

function buildViewSettingsPopover(state, onStateChange, wasOpen, onOpenStudio) {
  const details = el("details", "settings-flyout");
  details.open = Boolean(wasOpen);
  const summary = el("summary", "btn quiet sm icon-inline");
  summary.appendChild(icon("sliders", { size: 15 }));
  summary.appendChild(el("span", "settings-label", "View"));
  summary.setAttribute("aria-label", "View and theme settings");
  summary.title = "View and theme settings";
  details.appendChild(summary);

  const pop = el("div", "flyout-popover settings-popover");

  pop.appendChild(el("p", "flyout-heading", "Navigation layout"));
  const shells = [
    ["sidebar", "Sidebar", "sidebar"],
    ["topbar", "Top bar", "topbar"],
  ];
  pop.appendChild(buildSegControl(shells, state.shell, (shell) => onStateChange({ shell })));

  pop.appendChild(el("p", "flyout-heading", "Theme"));
  const themes = [
    ["system", "Auto", "monitor"],
    ["light", "Light", "sun"],
    ["dark", "Dark", "moon"],
  ];
  pop.appendChild(buildSegControl(themes, state.theme, (theme) => onStateChange({ theme })));

  if (onOpenStudio) {
    const studioFoot = el("div", "flyout-foot");
    const openBtn = el("button", "btn primary sm", "Theme & policy studio");
    openBtn.type = "button";
    openBtn.addEventListener("click", () => {
      details.open = false;
      onOpenStudio();
    });
    studioFoot.appendChild(openBtn);
    pop.appendChild(studioFoot);
  }

  details.appendChild(pop);
  return details;
}

function formatPassCaption(dashboard) {
  const pass = passState(dashboard);
  if (pass) {
    return pass.charAt(0).toUpperCase() + pass.slice(1);
  }
  const stamp = new Date(dashboard.capturedAt).toLocaleTimeString([], {
    hour: "numeric",
    minute: "2-digit",
  });
  return `Updated ${stamp}`;
}

export function startApp(runtime) {
  for (const href of [
    "/modules/views.css",
    "/modules/drawer.css",
    "/modules/overlays.css",
    "/modules/fleet-peers.css",
    "/modules/studio.css",
  ]) {
    if (!document.querySelector(`link[href="${href}"]`)) {
      const sheet = document.createElement("link");
      sheet.rel = "stylesheet";
      sheet.href = href;
      document.head.appendChild(sheet);
    }
  }
  const { api, initialDashboard, initialSides, initialRemoteControl } = runtime;
  attachViewApi(api);
  attachStudioApi(api);
  const storage = safeStorage();
  const hadStoredView = hasStoredView(storage);
  const store = createStore(storage);
  const hashTab = readTabFromHash(TAB_IDS);
  if (hashTab && hashTab !== store.getState().tab) {
    store.setState({ tab: hashTab });
  }
  syncTabHash(store.getState().tab);

  const assignView = createAssignView();
  const fleetView = createFleetView();
  const accountsView = createAccountsView();
  const changeTracker = createChangeTracker();
  const telemetry = createClientTelemetry({
    sendBatch: (body, opts) =>
      typeof api.send === "function"
        ? api
            .send("/api/telemetry/ui", "POST", body, {
              keepalive: Boolean(opts?.keepalive),
              silent: true,
              traceparent: opts?.traceparent,
              actionKey: "telemetry:ui",
            })
            .catch(() => null)
        : null,
    getTab: () => store.getState().tab,
  });
  telemetry.start();

  const shellRoot = document.getElementById("app-shell");
  const navHost = document.getElementById("primary-nav");
  const stickyNav = observeStickyNavHeight(navHost);
  const bottomNavHost = document.getElementById("bottom-tabs");
  const viewRoot = document.getElementById("view-root");
  const banner = document.getElementById("banner");
  const viewStatus = document.getElementById("view-status");
  const inspectorHost = document.getElementById("inspector-host");
  const drawer = createInspectorDrawer(inspectorHost);
  let studioHost = document.getElementById("studio-host");
  if (!studioHost) {
    studioHost = el("div", "studio-host");
    studioHost.id = "studio-host";
    document.body.appendChild(studioHost);
  }
  const studio = createStudioDrawer(studioHost, {
    api,
    onStateChange: (patch) => onStateChange(patch, true),
    onPolicyChange: () => renderAll(true, { skipStudio: true }),
    onSaveServer: (uiPrefs, policyPatch) => {
      if (uiPrefs != null) {
        clearTimeout(uiSyncTimer);
        uiSyncTimer = null;
      }
      return saveServerSettings(api, uiPrefs, policyPatch);
    },
  });

  let dashboard = initialDashboard;
  let sides = initialSides || [];
  let remoteControl = initialRemoteControl || null;
  let drawerMode = null;
  let drawerFocusLanes = false;
  let connectionError = "";
  let renderedTab = null;
  let uiSyncTimer = null;
  let uiDirty = false;

  function pruneStaleMachineFilter(nextDashboard) {
    if (!nextDashboard || !Array.isArray(nextDashboard.remotePeers)) {
      return;
    }
    const st = store.getState();
    const effective = resolveEffectiveMachineFilter(st.machineFilter, nextDashboard);
    const effectiveSelected = resolveSelectedMachine(st.selectedMachine, nextDashboard);
    const patch = {};
    if (effective !== st.machineFilter) {
      patch.machineFilter = effective;
    }
    if (effectiveSelected !== st.selectedMachine) {
      patch.selectedMachine = effectiveSelected;
    }
    if (Object.keys(patch).length) {
      store.setState(patch);
    }
  }

  function isRefreshLocked(currentDashboard) {
    if (!currentDashboard?.refresh) {
      return false;
    }
    if (currentDashboard.refresh.inProgress) {
      return true;
    }
    if (currentDashboard.refresh.lockedUntil) {
      const at = Date.parse(currentDashboard.capturedAt) || Date.now();
      return Date.parse(currentDashboard.refresh.lockedUntil) > at;
    }
    return false;
  }

  pruneStaleMachineFilter(dashboard);

  function handleDomainInvalidated(eventTypes) {
    const domains = classifyInvalidationEvents(eventTypes);
    if (domains.settings) {
      void reloadAutomationSettings();
    }
    if (domains.housekeeping) {
      void accountsView.invalidateHousekeeping?.();
    }
    if (domains.fleetConfig) {
      fleetView.reloadConfig?.({ background: true });
    }
    if (domains.diagnostics) {
      fleetView.invalidateDiagnostics?.();
    }
  }

  const eventStream = createEventStream({
    onInvalidate(types) {
      if (typeof api.handleSseInvalidation === "function") {
        api.handleSseInvalidation(types);
      } else {
        void api.refresh?.(false);
        handleDomainInvalidated(types);
      }
    },
    onConnectionChange(connected, opts) {
      api.setSseState?.(connected, opts);
    },
  });

  const liveAgoTimer = setInterval(() => {
    if (!document.hidden) {
      refreshLiveAgoNodes(document);
    }
  }, LIVE_AGO_TICK_MS);
  if (typeof liveAgoTimer === "object") {
    liveAgoTimer?.unref?.();
  }

  api.setHooks({
    confirmAction,
    pushToast,
    refused,
    remoteControlQuestion,
    switchedToast,
    keptKeyToast,
    formatApiKeyCheck: apiKeyCheckToast,
    formatUniqueName: uniqueName,
    mintTraceContext,
    onDomainInvalidated: handleDomainInvalidated,
    onBootstrapSuccess: () => eventStream.start(),
    onAuthLost: () => eventStream.stop(),
    onStopCleanup: () => {
      clearInterval(liveAgoTimer);
      eventStream.stop();
      stickyNav.disconnect();
      telemetry.flush({ keepalive: true });
      telemetry.stop();
    },
    onToast: (text, kind) => telemetry.recordToast(text, kind),
    onConfirm: (opts, confirmed) =>
      telemetry.recordConfirm(
        typeof opts === "string" ? opts : opts?.title || "Confirm",
        confirmed,
      ),
    onActionComplete: (info) => telemetry.recordAction(info.action, info.target, info),
    onConnectionState(connected, reason) {
      const next = connected ? "" : reason || "connection lost";
      if (next !== connectionError) {
        connectionError = next;
        renderBanner();
      }
    },
    onBusyChange(isBusy, activeActions) {
      updateNavBusyButtons(isBusy, activeActions);
      changeTracker.syncPendingState(viewRoot, api.getInFlightActions?.() || activeActions);
    },
    onDashboard(nextDashboard, nextSides, nextRemote, force = false) {
      dashboard = nextDashboard;
      pruneStaleMachineFilter(nextDashboard);
      if (nextSides !== undefined) {
        sides = nextSides;
      }
      if (nextRemote !== undefined) {
        remoteControl = nextRemote;
      }
      renderAll(Boolean(force));
    },
    onOpenLoginSession(email, session) {
      drawerMode = "account";
      store.setState({ inspector: email });
      renderDrawer();
      drawer.openLoginSession(email, session);
    },
    onStopped(stoppedSides, restartHint) {
      const page = el("main", "stopped");
      page.appendChild(el("h1", null, "Account rotation is stopped"));
      page.appendChild(el("p", null, restartHint));
      for (const side of stoppedSides || []) {
        page.appendChild(
          el(
            "p",
            "muted",
            `The ${side.side} side: ${side.detail}. Start it from the page once the tool is running again.`,
          ),
        );
      }
      document.body.replaceChildren(page);
    },
  });

  const ANNOUNCE_DELAY_MS = 50;
  const UI_SYNC_DEBOUNCE_MS = 350;
  const HTTP_NO_CONTENT = 204;

  function announce(text) {
    if (!viewStatus) {
      return;
    }
    viewStatus.textContent = "";
    setTimeout(() => {
      viewStatus.textContent = text;
    }, ANNOUNCE_DELAY_MS);
  }

  const UI_SYNC_KEYS = [
    "theme",
    "preset",
    "accentHue",
    "shell",
    "density",
    "typography",
    "radiusLg",
  ];

  function scheduleUiSync(state) {
    if (typeof api.saveUiSettings !== "function") {
      return;
    }
    clearTimeout(uiSyncTimer);
    uiSyncTimer = setTimeout(() => {
      void api.saveUiSettings(uiPreferencesFromState(state)).catch(() => null);
    }, UI_SYNC_DEBOUNCE_MS);
  }

  function onStateChange(patch, syncRemoteUi = false) {
    const prevTab = store.getState().tab;
    store.setState(patch);
    const st = store.getState();
    applyUiPreferences(st);
    stickyNav.sync();
    if (syncRemoteUi || UI_SYNC_KEYS.some((key) => Object.hasOwn(patch, key))) {
      uiDirty = true;
      scheduleUiSync(st);
    }
    const tabChanged = Boolean(patch.tab && patch.tab !== prevTab);
    if (tabChanged) {
      telemetry.recordTab(st.tab);
      syncTabHash(st.tab);
    }
    renderAll(true);
    if (dashboard && (patch.sort || patch.statusFilter || patch.group !== undefined)) {
      const counts = filterCounts(
        dashboard.accounts,
        new Date(dashboard.capturedAt).getTime(),
        dashboard,
        studio.getPolicy(),
      );
      const shown = counts[st.statusFilter] ?? dashboard.accounts.length;
      announce(viewAnnouncement(st, shown, dashboard.accounts.length));
    }
  }

  function openInspector(email, options) {
    const focusLanes = Boolean(options?.focusLanes);
    const switchTarget = () => {
      drawerMode = "account";
      drawerFocusLanes = focusLanes;
      store.setState({ inspector: email });
      renderDrawer();
    };
    if (drawerMode && store.getState().inspector !== email) {
      void drawer.confirmDiscardIfNeeded(switchTarget);
      return;
    }
    switchTarget();
  }

  function openAddAccount() {
    const open = () => {
      drawerMode = "add";
      drawerFocusLanes = false;
      store.setState({ inspector: null });
      renderDrawer();
    };
    if (drawerMode && drawerMode !== "add") {
      void drawer.confirmDiscardIfNeeded(open);
      return;
    }
    open();
  }

  function closeDrawer() {
    drawerMode = null;
    drawerFocusLanes = false;
    if (store.getState().inspector) {
      store.setState({ inspector: null });
    }
    renderDrawer();
  }

  function buildDrawerCtx() {
    return {
      mode: drawerMode,
      email: store.getState().inspector,
      focusLanes: drawerFocusLanes,
      dashboard,
      sides,
      policy: studio.getPolicy(),
      api,
      onClose: closeDrawer,
    };
  }

  function renderDrawer() {
    const restoreDrawerDisclosures = keepOpenDisclosures(inspectorHost);
    drawer.render(buildDrawerCtx());
    restoreDrawerDisclosures();
  }

  function attentionBadges() {
    if (!dashboard) {
      return {};
    }
    const at = new Date(dashboard.capturedAt).getTime();
    const counts = filterCounts(dashboard.accounts || [], at, dashboard, studio.getPolicy());
    const remotePeerIssues = dashboard.syncPaused
      ? 0
      : (dashboard.remotePeers || []).filter(
          (peer) => !peer.paused && (!peer.online || peer.versionDrift),
        ).length;
    const fleetIssues =
      (dashboard.alerts || []).length +
      (dashboard.warnings || []).length +
      (sides || []).filter((side) => !side.online || side.versionDrift).length +
      remotePeerIssues;
    return {
      burn: counts.attention || 0,
      fleet: fleetIssues,
    };
  }

  function isNavActionBusy(key) {
    return Boolean(
      api.isActionInFlight?.(key) || (api.isActionInFlight === undefined && api.isBusy()),
    );
  }

  function computeNavBusyState(isBusy, activeActions) {
    const keyed = typeof activeActions?.has === "function";
    const refreshInFlight = keyed ? activeActions.has("refresh:all") : Boolean(isBusy);
    const stopInFlight = keyed ? activeActions.has("stop-service") : Boolean(isBusy);
    return {
      keyed,
      refreshBusy: String(refreshInFlight || Boolean(dashboard?.refresh?.inProgress)),
      disabledByKey: {
        "refresh:all": refreshInFlight || isRefreshLocked(dashboard),
        "stop-service": stopInFlight,
      },
    };
  }

  function updateNavBusyButtons(isBusy, activeActions) {
    const { keyed, refreshBusy, disabledByKey } = computeNavBusyState(isBusy, activeActions);
    /** @type {NodeListOf<HTMLButtonElement>} */
    const busyTargets = navHost.querySelectorAll("button.nav-busy-target");
    for (const btn of busyTargets) {
      const key = btn.dataset?.actionKey || btn.getAttribute?.("data-action-key");
      btn.disabled = disabledByKey[key] ?? Boolean(isBusy);
    }
    for (const btn of navHost.querySelectorAll("button.nav-refresh-btn")) {
      btn.setAttribute("aria-busy", refreshBusy);
    }
    if (keyed) {
      syncActionButtons(activeActions);
    }
  }

  function buildNavTools(state, settingsWasOpen) {
    const tools = el("div", "nav-tools");
    const refreshLocked = isRefreshLocked(dashboard);
    const refreshBusy = Boolean(isNavActionBusy("refresh:all") || dashboard?.refresh?.inProgress);
    const refreshBtn = iconTextButton(
      "Refresh",
      "refresh",
      "btn secondary sm icon-inline nav-busy-target nav-refresh-btn",
      () => {
        if (!refreshBtn.disabled) {
          api.refreshAll();
        }
      },
    );
    refreshBtn.dataset.actionKey = "refresh:all";
    refreshBtn.disabled = refreshBusy || refreshLocked;
    refreshBtn.setAttribute("aria-busy", String(refreshBusy));
    refreshBtn.setAttribute("aria-label", "Refresh all accounts");
    refreshBtn.title = refreshLocked
      ? formatPassCaption(dashboard)
      : "Refresh all accounts (press r)";
    tools.appendChild(refreshBtn);

    const addBtn = iconTextButton(
      "Add an account",
      "plus",
      "btn quiet sm icon-inline",
      openAddAccount,
    );
    addBtn.setAttribute("aria-label", "Add an account");
    addBtn.title = "Add an account";
    tools.appendChild(addBtn);

    const studioBtn = iconTextButton(
      "Studio",
      "sparkles",
      "btn quiet sm icon-inline studio-open-btn",
      () => studio.open(store.getState()),
    );
    studioBtn.setAttribute("aria-label", "Theme and policy studio");
    studioBtn.title = "Theme and policy studio";
    tools.appendChild(studioBtn);

    tools.appendChild(
      buildViewSettingsPopover(state, onStateChange, settingsWasOpen, () =>
        studio.open(store.getState()),
      ),
    );

    const stopBtn = iconTextButton(
      "Stop",
      "power",
      "btn quiet sm icon-inline stop-btn nav-busy-target",
      () => api.stopService(),
    );
    stopBtn.dataset.actionKey = "stop-service";
    stopBtn.disabled = isNavActionBusy("stop-service");
    stopBtn.setAttribute("aria-label", "Stop service");
    stopBtn.title = "Stop service";
    tools.appendChild(stopBtn);
    return tools;
  }

  function populatePrimaryNav(state, badges, settingsWasOpen) {
    navHost.replaceChildren();
    const inner = el("div", "primary-nav-inner");
    const brand = el("div", "nav-brand");
    const mark = el("span", "brand-mark");
    mark.appendChild(icon("flame", { size: 16 }));
    brand.appendChild(mark);
    const brandText = el("div", "brand-text");
    brandText.appendChild(el("span", "brand-title", "Account rotation"));
    if (dashboard) {
      brandText.appendChild(el("span", "brand-sub", formatPassCaption(dashboard)));
    }
    brand.appendChild(brandText);
    inner.appendChild(brand);

    const syncInfo = dashboard
      ? fleetSyncSummary(dashboard, new Date(dashboard.capturedAt).getTime())
      : null;
    if (syncInfo) {
      const syncPill = el("button", `nav-sync-pill ${syncInfo.tone}`);
      syncPill.type = "button";
      syncPill.title = syncInfo.title;
      syncPill.setAttribute("aria-label", `${syncInfo.label}. Open Fleet settings`);
      syncPill.appendChild(
        el("span", `dot ${syncInfo.tone === "muted" ? "paused" : syncInfo.tone}`),
      );
      syncPill.appendChild(el("span", "nav-sync-label", syncInfo.label));
      syncPill.addEventListener("click", () => onStateChange({ tab: "fleet" }));
      inner.appendChild(syncPill);
    }

    const links = el("div", "nav-links");
    links.setAttribute("role", "navigation");
    links.setAttribute("aria-label", "Primary navigation");
    for (const tab of NAV_TABS) {
      links.appendChild(
        buildNavLink(tab, state.tab === tab.id, badges[tab.id] || 0, false, (id) =>
          onStateChange({ tab: id }),
        ),
      );
    }
    inner.appendChild(links);
    inner.appendChild(buildNavTools(state, settingsWasOpen));
    navHost.appendChild(inner);
  }

  function renderNav(force) {
    const state = store.getState();
    shellRoot.dataset.shell = state.shell;
    applyUiPreferences(state);
    const activeEl = document.activeElement;
    const settingsWasOpen = Boolean(navHost.querySelector("details.settings-flyout[open]"));
    const navBusy =
      !force && (settingsWasOpen || (Boolean(activeEl) && navHost.contains(activeEl)));
    const badges = attentionBadges();

    if (!navBusy) {
      populatePrimaryNav(state, badges, settingsWasOpen);
      stickyNav.sync();
    }

    const bottomBusy = !force && Boolean(activeEl) && bottomNavHost.contains(activeEl);
    if (!bottomBusy) {
      bottomNavHost.replaceChildren();
      for (const tab of NAV_TABS) {
        bottomNavHost.appendChild(
          buildNavLink(tab, state.tab === tab.id, badges[tab.id] || 0, true, (id) =>
            onStateChange({ tab: id }),
          ),
        );
      }
    }
  }

  function hasOpenExplainer(root) {
    try {
      return Boolean(root?.querySelector?.(".explainer-popover:popover-open"));
    } catch {
      return false;
    }
  }

  function renderView(force) {
    if (!dashboard) {
      viewRoot.replaceChildren(el("p", "loading", "Loading accounts..."));
      return;
    }
    const activeEl = document.activeElement;
    const filterWasOpen = Boolean(viewRoot.querySelector("details.filter-flyout[open]"));
    const isTypingInView =
      !force &&
      (filterWasOpen ||
        hasOpenExplainer(viewRoot) ||
        (Boolean(activeEl) && viewRoot.contains(activeEl) && isEditableControl(activeEl)));
    if (isTypingInView) {
      return;
    }
    const state = store.getState();
    const savedFocus = captureFocusState(viewRoot);
    const tabChanged = renderedTab !== null && renderedTab !== state.tab;
    const savedScroll = renderedTab === state.tab ? captureScrollState(viewRoot) : null;
    const restoreDisclosures = keepOpenDisclosures(viewRoot);
    const activeTab = state.tab;
    const ctx = {
      dashboard,
      sides,
      remoteControl,
      state,
      policy: studio.getPolicy(),
      api,
      onStateChange,
      onInspect: openInspector,
      onAddAccount: openAddAccount,
      onRerender: () => renderAll(true),
      onBackgroundRerender: () => {
        if (store.getState().tab === activeTab) {
          renderAll(false);
        }
      },
      onAutomationChanged: reloadAutomationSettings,
      filterFlyoutOpen: filterWasOpen,
    };

    const renderers = {
      assign: assignView.render,
      fleet: fleetView.render,
      accounts: accountsView.render,
      burn: renderBurnView,
    };
    const renderTab = renderers[state.tab] || renderBurnView;
    const changes = changeTracker.diff(dashboard, sides);
    viewRoot.replaceChildren(renderTab(ctx));
    renderedTab = state.tab;
    restoreDisclosures();
    changeTracker.applyToRoot(viewRoot, changes, api.getInFlightActions?.());
    if (tabChanged) {
      globalThis.scrollTo?.(0, 0);
    } else {
      restoreScrollState(viewRoot, savedScroll);
    }
    syncMatrixScrollHints(viewRoot);
    restoreFocusState(viewRoot, savedFocus);
    telemetry.recordState({
      tab: state.tab,
      renderedAlerts: (dashboard.alerts || []).map(
        (alert) => `${alert.account || ""}:${alert.window || ""}:${alert.level || ""}`,
      ),
    });
  }

  function renderBanner() {
    if (dashboard?.banner) {
      banner.hidden = false;
      banner.className = "banner";
      banner.replaceChildren(el("b", null, "Switching is off"), el("span", null, dashboard.banner));
      return;
    }
    if (connectionError) {
      banner.hidden = false;
      banner.className = "banner reconnect";
      banner.replaceChildren(
        el("b", null, "Reconnecting"),
        el("span", null, `Dashboard polling paused (${connectionError}). Retrying automatically.`),
      );
      return;
    }
    banner.hidden = true;
    banner.className = "banner";
    banner.replaceChildren();
  }

  function shouldRefreshDrawer(force) {
    if (!drawerMode) {
      return false;
    }
    const inspectedEmail = store.getState().inspector;
    const inspectedMissing =
      drawerMode === "account" &&
      Boolean(dashboard) &&
      !(dashboard.accounts || []).some((account) => account.email === inspectedEmail);
    if (inspectedMissing) {
      return true;
    }
    if (drawerMode === "add" || drawer.hasUnsavedState()) {
      return false;
    }
    if (force) {
      return true;
    }
    const activeEl = document.activeElement;
    const isTyping =
      Boolean(activeEl) && inspectorHost.contains(activeEl) && isEditableControl(activeEl);
    return (
      !isTyping &&
      !inspectorHost.querySelector("details.drawer-accordion[open]") &&
      !hasOpenExplainer(inspectorHost) &&
      !drawer.hasActiveSubpanel()
    );
  }

  function renderAll(force, options = {}) {
    renderBanner();
    renderNav(force);
    renderView(force);
    if (shouldRefreshDrawer(force)) {
      renderDrawer();
    } else if (drawerMode) {
      drawer.updateContext(buildDrawerCtx());
    }
    if (!options.skipStudio) {
      studio.render(store.getState());
    }
  }

  function reloadAutomationSettings() {
    if (typeof api.fetchAutomationSettings !== "function") {
      return Promise.resolve(false);
    }
    return api
      .fetchAutomationSettings()
      .then((res) => {
        if (studio.isPolicyDirty() || !res?.ok || !res.data) {
          return false;
        }
        if (studio.setPolicy(res.data, { fromServer: true })) {
          renderAll(true, { skipStudio: true });
          return true;
        }
        return false;
      })
      .catch(() => false);
  }

  if (typeof api.fetchUiSettings === "function") {
    void api
      .fetchUiSettings()
      .then((res) => {
        if (uiDirty || !res?.ok || res.status === HTTP_NO_CONTENT || !res.data) {
          return;
        }
        const skipUnconfigured = Object.hasOwn(res.data, "configured")
          ? !res.data.configured
          : hadStoredView;
        if (skipUnconfigured) {
          return;
        }
        const patch = statePatchFromUiPreferences(res.data);
        if (patch) {
          store.setState(patch);
          applyUiPreferences(store.getState());
          renderAll(true);
        }
      })
      .catch(() => null);
  }
  void reloadAutomationSettings();

  function hasOpenDialog() {
    return Boolean(document.querySelector("dialog[open]"));
  }

  /** @returns {NodeListOf<HTMLDetailsElement>} */
  function openFlyouts() {
    return document.querySelectorAll("details.filter-flyout[open], details.settings-flyout[open]");
  }

  document.addEventListener("click", ({ target }) => {
    for (const flyout of openFlyouts()) {
      if (!(target instanceof Node && flyout.contains(target))) {
        flyout.open = false;
      }
    }
  });

  function closeOpenFlyouts() {
    for (const flyout of openFlyouts()) {
      flyout.open = false;
      const summary = flyout.querySelector("summary");
      summary?.focus?.({ preventScroll: true });
    }
  }

  function isShortcutBlocked(event) {
    return (
      event.metaKey ||
      event.ctrlKey ||
      event.altKey ||
      shellRoot.hidden ||
      !inspectorHost.hidden ||
      studio.isOpen() ||
      hasOpenDialog() ||
      isEditableControl(document.activeElement)
    );
  }

  function focusActiveSearch(event) {
    /** @type {HTMLInputElement | null} */
    const search =
      viewRoot.querySelector('[data-focus-key="burn-search"]') ||
      viewRoot.querySelector('[data-focus-key="assign-search"]') ||
      viewRoot.querySelector('[data-focus-key="accounts-search"]');
    if (search) {
      event.preventDefault();
      search.focus();
    }
  }

  document.addEventListener("keydown", (event) => {
    if (event.key === "Escape") {
      if (!hasOpenDialog()) {
        closeOpenFlyouts();
      }
      return;
    }
    if (isShortcutBlocked(event)) {
      return;
    }
    if (event.key === "/") {
      focusActiveSearch(event);
      return;
    }
    const tab = NAV_TABS.find((candidate) => candidate.shortcut === event.key);
    if (tab) {
      event.preventDefault();
      onStateChange({ tab: tab.id });
      return;
    }
    if (event.key === "r" && !api.isBusy() && !isRefreshLocked(dashboard)) {
      event.preventDefault();
      api.refreshAll();
    }
  });

  if (typeof window.addEventListener === "function") {
    window.addEventListener("hashchange", () => {
      const next = readTabFromHash(TAB_IDS);
      if (next && next !== store.getState().tab) {
        onStateChange({ tab: next });
      }
    });
    window.addEventListener("resize", () => syncMatrixScrollHints(viewRoot));
  }

  globalThis.__CCAR_INSPECT__ = createInspectBridge({
    getStateSnapshot: () => {
      const st = store.getState();
      return {
        tab: st.tab,
        filters: {
          statusFilter: st.statusFilter,
          locationFilter: st.locationFilter,
          machineFilter: st.machineFilter,
          sort: st.sort,
          search: st.search || "",
          group: st.group,
        },
        drawerMode,
        inspectorEmail: st.inspector || null,
        busyActions: api.getInFlightActions?.() || [],
        lastDashboardCapturedAt: dashboard?.capturedAt || null,
        renderedAlerts: (dashboard?.alerts || []).map(
          (alert) =>
            `${alert.account || ""}:${alert.window || ""}:${alert.level || ""}:${alert.percent ?? ""}`,
        ),
        lastToasts: telemetry.getLastToasts(),
        sseConnected: Boolean(api.isSseConnected?.() || eventStream.isConnected()),
        jsErrors: telemetry.getJsErrors(),
      };
    },
    getDomRoot: () => viewRoot,
    getInspectorRoot: () => inspectorHost,
    getBannerRoot: () => banner,
    getToastRoot: () => document.getElementById("toast"),
  });

  shellRoot.hidden = false;
  renderAll(true);
  eventStream.start();
}
