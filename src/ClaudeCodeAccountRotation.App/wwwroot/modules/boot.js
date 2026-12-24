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
import { remoteControlQuestion, switchedToast, uniqueName, viewAnnouncement } from "./domain.js";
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
import {
  applyUiPreferences,
  buildNavLink,
  buildViewSettingsPopover,
  createStudioDrawer,
  formatPassCaption,
  NAV_TABS,
  renderServiceBanner,
  syncActionButtons,
} from "./studio-drawer.js";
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
const TAB_IDS = NAV_TABS.map((tab) => tab.id);

export function startApp(runtime) {
  const { api, initialDashboard, initialSides, initialRemoteControl } = runtime;
  attachViewApi(api);
  attachStudioApi(api);
  const toastEl = document.getElementById?.("toast");
  if (toastEl) {
    toastEl.hidden = false;
  }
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
  const lifecycle = typeof AbortController === "function" ? new AbortController() : null;
  const listenerOpts = lifecycle ? { signal: lifecycle.signal } : undefined;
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
  let announceTimer = null;
  let focusFlushTimer = null;
  let uiDirty = false;
  let pendingViewRender = false;
  let pendingNavRender = false;
  let pendingDrawerRender = false;
  const staleDomains = {
    housekeeping: false,
    fleetConfig: false,
    diagnostics: false,
  };

  function pruneStaleMachineFilter(nextDashboard) {
    if (!Array.isArray(nextDashboard?.remotePeers)) {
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
    const r = currentDashboard?.refresh;
    if (!r) {
      return false;
    }
    const at = Date.parse(currentDashboard.capturedAt) || Date.now();
    return Boolean(r.inProgress || (r.lockedUntil && Date.parse(r.lockedUntil) > at));
  }

  pruneStaleMachineFilter(dashboard);

  function flushStaleTabDomains(tab) {
    if (tab === "accounts" && staleDomains.housekeeping) {
      staleDomains.housekeeping = false;
      void accountsView.invalidateHousekeeping?.();
    }
    if (tab !== "fleet") {
      return;
    }
    if (staleDomains.fleetConfig) {
      staleDomains.fleetConfig = false;
      fleetView.reloadConfig?.({ background: true });
    }
    if (staleDomains.diagnostics) {
      staleDomains.diagnostics = false;
      fleetView.invalidateDiagnostics?.();
    }
  }

  function routeDomainInvalidation(flag, domainKey, activeTab, ownerTab, runNow) {
    if (!flag) {
      return;
    }
    if (activeTab === ownerTab) {
      runNow();
    } else {
      staleDomains[domainKey] = true;
    }
  }

  function handleDomainInvalidated(eventTypes) {
    const domains = classifyInvalidationEvents(eventTypes);
    const activeTab = store.getState().tab;
    if (domains.settings) {
      void reloadAutomationSettings();
    }
    routeDomainInvalidation(domains.housekeeping, "housekeeping", activeTab, "accounts", () => {
      void accountsView.invalidateHousekeeping?.();
    });
    routeDomainInvalidation(domains.fleetConfig, "fleetConfig", activeTab, "fleet", () => {
      fleetView.reloadConfig?.({ background: true });
    });
    routeDomainInvalidation(domains.diagnostics, "diagnostics", activeTab, "fleet", () => {
      fleetView.invalidateDiagnostics?.();
    });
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
    onAuthLost: () => eventStream.stop(),
    onBootstrapSuccess: () => eventStream.start(),
    onStopCleanup: () => {
      lifecycle?.abort();
      clearInterval(liveAgoTimer);
      clearTimeout(uiSyncTimer);
      clearTimeout(announceTimer);
      clearTimeout(focusFlushTimer);
      drawer.destroy?.();
      studio.destroy?.();
      changeTracker.destroy?.();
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
        const msg = `The ${side.side} side: ${side.detail}. Start it from the page once the tool is running again.`;
        page.appendChild(el("p", "muted", msg));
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
    clearTimeout(announceTimer);
    viewStatus.textContent = "";
    announceTimer = setTimeout(() => {
      announceTimer = null;
      viewStatus.textContent = text;
    }, ANNOUNCE_DELAY_MS);
  }

  function syncDocumentTitle(tabId) {
    const tab = NAV_TABS.find((item) => item.id === tabId);
    if (tab && typeof document !== "undefined") {
      document.title = `${tab.label} - Account rotation`;
    }
    return tab;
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
      const tab = syncDocumentTitle(st.tab);
      if (tab) {
        announce(`${tab.label} view`);
      }
      flushStaleTabDomains(st.tab);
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

  const openDrawerMode = (mode, email, focusLanes) => {
    const proceed = () => {
      drawerMode = mode;
      drawerFocusLanes = Boolean(focusLanes);
      store.setState({ inspector: email });
      renderDrawer();
    };
    const changing =
      drawerMode && (mode === "add" ? drawerMode !== "add" : store.getState().inspector !== email);
    if (changing) {
      void drawer.confirmDiscardIfNeeded(proceed);
      return;
    }
    proceed();
  };
  const openInspector = (email, options) => openDrawerMode("account", email, options?.focusLanes);
  const openAddAccount = () => openDrawerMode("add", null, false);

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
    const restore = keepOpenDisclosures(inspectorHost);
    drawer.render(buildDrawerCtx());
    restore();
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

  const mkTool = (label, ico, cls, fn, tip = label) => {
    const btn = iconTextButton(label, ico, cls, fn);
    btn.setAttribute("aria-label", tip);
    btn.title = tip;
    return btn;
  };

  function buildNavTools(state, settingsWasOpen) {
    const tools = el("div", "nav-tools");
    const refreshLocked = isRefreshLocked(dashboard);
    const refreshBusy = Boolean(isNavActionBusy("refresh:all") || dashboard?.refresh?.inProgress);
    const refreshBtn = mkTool(
      "Refresh",
      "refresh",
      "btn secondary sm icon-inline nav-busy-target nav-refresh-btn",
      () => {
        if (!refreshBtn.disabled) {
          api.refreshAll();
        }
      },
      "Refresh all accounts",
    );
    refreshBtn.dataset.actionKey = "refresh:all";
    if (refreshLocked) {
      refreshBtn.setAttribute("data-base-disabled", "true");
    }
    refreshBtn.disabled = refreshBusy || refreshLocked;
    refreshBtn.setAttribute("aria-busy", String(refreshBusy));
    refreshBtn.title = refreshLocked
      ? formatPassCaption(dashboard)
      : "Refresh all accounts (press r)";
    tools.appendChild(refreshBtn);
    tools.appendChild(mkTool("Add an account", "plus", "btn quiet sm icon-inline", openAddAccount));
    tools.appendChild(
      mkTool(
        "Studio",
        "sparkles",
        "btn quiet sm icon-inline studio-open-btn",
        () => studio.open(store.getState()),
        "Theme & policy studio",
      ),
    );
    tools.appendChild(
      buildViewSettingsPopover(state, onStateChange, settingsWasOpen, () =>
        studio.open(store.getState()),
      ),
    );
    const stopBtn = mkTool(
      "Stop",
      "power",
      "btn quiet sm icon-inline stop-btn nav-busy-target",
      () => api.stopService(),
      "Stop service",
    );
    stopBtn.dataset.actionKey = "stop-service";
    stopBtn.disabled = isNavActionBusy("stop-service");
    tools.appendChild(stopBtn);
    return tools;
  }

  const selectTab = (id) => onStateChange({ tab: id });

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
      const syncDot = el("span", `dot ${syncInfo.tone === "muted" ? "paused" : syncInfo.tone}`);
      syncDot.setAttribute("aria-hidden", "true");
      syncPill.appendChild(syncDot);
      syncPill.appendChild(el("span", "nav-sync-label", syncInfo.label));
      syncPill.addEventListener("click", () => selectTab("fleet"));
      inner.appendChild(syncPill);
    }

    const links = el("div", "nav-links");
    links.setAttribute("role", "navigation");
    links.setAttribute("aria-label", "Primary navigation");
    for (const tab of NAV_TABS) {
      links.appendChild(
        buildNavLink(tab, state.tab === tab.id, badges[tab.id] || 0, false, selectTab),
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

    if (navBusy) {
      pendingNavRender = true;
    } else {
      pendingNavRender = false;
      const savedNavFocus = captureFocusState(navHost);
      populatePrimaryNav(state, badges, settingsWasOpen);
      stickyNav.sync();
      restoreFocusState(navHost, savedNavFocus);
    }

    const bottomBusy = !force && Boolean(activeEl) && bottomNavHost.contains(activeEl);
    if (!bottomBusy) {
      bottomNavHost.replaceChildren();
      for (const tab of NAV_TABS) {
        bottomNavHost.appendChild(
          buildNavLink(tab, state.tab === tab.id, badges[tab.id] || 0, true, selectTab),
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

  function isViewInteractionBusy() {
    const activeEl = document.activeElement;
    const filterOpen = Boolean(viewRoot.querySelector("details.filter-flyout[open]"));
    const hasLimitStops = Boolean(viewRoot.querySelector(".limit-stops"));
    const editingInView =
      Boolean(activeEl) && viewRoot.contains(activeEl) && isEditableControl(activeEl);
    return filterOpen || hasLimitStops || hasOpenExplainer(viewRoot) || editingInView;
  }

  function restoreViewScroll(tabChanged, savedScroll, savedWindowY) {
    if (tabChanged) {
      globalThis.scrollTo?.(0, 0);
      return;
    }
    restoreScrollState(viewRoot, savedScroll);
    if (savedWindowY && savedWindowY > 0) {
      globalThis.scrollTo?.(0, savedWindowY);
    }
  }

  function renderView(force) {
    if (!dashboard) {
      viewRoot.replaceChildren(el("p", "loading", "Loading accounts..."));
      return;
    }
    const filterWasOpen = Boolean(viewRoot.querySelector("details.filter-flyout[open]"));
    if (!force && isViewInteractionBusy()) {
      pendingViewRender = true;
      return;
    }
    pendingViewRender = false;
    const state = store.getState();
    const savedFocus = captureFocusState(viewRoot);
    const sameTab = renderedTab === state.tab;
    const savedScroll = sameTab ? captureScrollState(viewRoot) : null;
    const savedWindowY = sameTab ? Number(globalThis.scrollY || 0) : null;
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
    const tabChanged = renderedTab !== null && !sameTab;
    renderedTab = state.tab;
    restoreDisclosures();
    changeTracker.applyToRoot(viewRoot, changes, api.getInFlightActions?.());
    restoreViewScroll(tabChanged, savedScroll, savedWindowY);
    syncMatrixScrollHints(viewRoot);
    restoreFocusState(viewRoot, savedFocus);
    telemetry.recordState({
      tab: state.tab,
      renderedAlerts: (dashboard.alerts || []).map(
        (alert) => `${alert.account || ""}:${alert.window || ""}:${alert.level || ""}`,
      ),
    });
  }

  const renderBanner = () =>
    renderServiceBanner(banner, dashboard, connectionError, () => void api.refresh?.(true));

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
      pendingDrawerRender = false;
      renderDrawer();
    } else if (drawerMode) {
      pendingDrawerRender = true;
      drawer.updateContext(buildDrawerCtx());
    }
    if (!options.skipStudio) {
      studio.render(store.getState());
    }
  }

  function flushPendingRenders() {
    if (pendingNavRender) {
      renderNav(false);
    }
    if (pendingViewRender) {
      renderView(false);
    }
    if (pendingDrawerRender && shouldRefreshDrawer(false)) {
      pendingDrawerRender = false;
      renderDrawer();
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
          renderAll(false, { skipStudio: true });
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
          renderAll(false);
        }
      })
      .catch(() => null);
  }
  void reloadAutomationSettings();

  const hasOpenDialog = () => Boolean(document.querySelector("dialog[open]"));
  /** @returns {NodeListOf<HTMLDetailsElement>} */
  const openFlyouts = () =>
    document.querySelectorAll("details.filter-flyout[open], details.settings-flyout[open]");

  document.addEventListener(
    "click",
    ({ target }) => {
      let closedAny = false;
      for (const flyout of openFlyouts()) {
        if (!(target instanceof Node && flyout.contains(target))) {
          flyout.open = false;
          closedAny = true;
        }
      }
      if (closedAny) {
        flushPendingRenders();
      }
    },
    listenerOpts,
  );

  const inInteractiveHost = (node) =>
    Boolean(
      node && (navHost.contains(node) || viewRoot.contains(node) || inspectorHost.contains(node)),
    );

  document.addEventListener(
    "focusout",
    (event) => {
      if (inInteractiveHost(event?.relatedTarget)) {
        return;
      }
      clearTimeout(focusFlushTimer);
      focusFlushTimer = setTimeout(() => {
        focusFlushTimer = null;
        if (!inInteractiveHost(document.activeElement)) {
          flushPendingRenders();
        }
      }, 0);
    },
    listenerOpts,
  );
  document.addEventListener(
    "toggle",
    () => queueMicrotask(flushPendingRenders),
    lifecycle ? { capture: true, signal: lifecycle.signal } : true,
  );

  function closeOpenFlyouts() {
    for (const flyout of openFlyouts()) {
      flyout.open = false;
      const summary = flyout.querySelector("summary");
      summary?.focus?.({ preventScroll: true });
    }
    flushPendingRenders();
  }

  function isShortcutBlocked(event) {
    return (
      !(store.getState().keyboardShortcuts ?? true) ||
      event.metaKey ||
      event.ctrlKey ||
      event.altKey ||
      shellRoot.hidden ||
      !inspectorHost.hidden ||
      studio.isOpen() ||
      hasOpenDialog() ||
      openFlyouts().length > 0 ||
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

  document.addEventListener(
    "keydown",
    (event) => {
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
    },
    listenerOpts,
  );

  if (typeof window.addEventListener === "function") {
    window.addEventListener(
      "hashchange",
      () => {
        const next = readTabFromHash(TAB_IDS);
        if (next && next !== store.getState().tab) {
          onStateChange({ tab: next });
        }
      },
      listenerOpts,
    );
    window.addEventListener("resize", () => syncMatrixScrollHints(viewRoot), listenerOpts);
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
  syncDocumentTitle(store.getState().tab);
  renderAll(true);
  eventStream.start();
}
