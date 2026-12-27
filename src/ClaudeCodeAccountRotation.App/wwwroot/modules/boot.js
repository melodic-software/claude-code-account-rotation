import {
  captureFocusState,
  captureScrollState,
  confirmAction,
  el,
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
import { resolveSelectedMachine } from "./fleet-domain.js";

export { attachAppActions } from "./app-actions.js";

import { createNavRenderer } from "./boot-nav.js";
import { bindBootShortcuts } from "./boot-shortcuts.js";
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
  createStudioDrawer,
  NAV_TABS,
  renderServiceBanner,
} from "./studio-drawer.js";
import { createChangeTracker } from "./ui/change-tracker.js";
import { createClientTelemetry, mintTraceContext } from "./ui/client-telemetry.js";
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

  /** @param {string} id @returns {HTMLElement} */
  function requireElement(id) {
    const node = document.getElementById(id);
    if (!node) {
      throw new Error(`Missing required mount element #${id}`);
    }
    return node;
  }

  const shellRoot = requireElement("app-shell");
  const navHost = requireElement("primary-nav");
  const stickyNav = observeStickyNavHeight(navHost);
  const bottomNavHost = document.getElementById("bottom-tabs");
  const viewRoot = requireElement("view-root");
  const banner = document.getElementById("banner");
  const viewStatus = document.getElementById("view-status");
  const inspectorHost = requireElement("inspector-host");
  const drawer = createInspectorDrawer(inspectorHost);
  let studioHost = document.getElementById("studio-host");
  if (!studioHost) {
    const createdStudioHost = el("div", "studio-host");
    createdStudioHost.id = "studio-host";
    document.body.appendChild(createdStudioHost);
    studioHost = createdStudioHost;
  }
  const studio = createStudioDrawer(studioHost, {
    api,
    onStateChange: (patch) => onStateChange(patch, true),
    onPolicyChange: () => renderAll(true, { skipStudio: true }),
    onSaveServer: (uiPrefs, policyPatch) => {
      if (uiPrefs != null) {
        clearTimeout(uiSyncTimer ?? undefined);
        uiSyncTimer = null;
      }
      return saveServerSettings(api, uiPrefs, policyPatch);
    },
  });

  let dashboard = initialDashboard;
  let sides = initialSides || [];
  let remoteControl = initialRemoteControl || null;
  /** @type {any} */
  let drawerMode = null;
  let drawerFocusLanes = false;
  let connectionError = "";
  /** @type {any} */
  let renderedTab = null;
  /** @type {ReturnType<typeof setTimeout> | null} */
  let uiSyncTimer = null;
  /** @type {ReturnType<typeof setTimeout> | null} */
  let announceTimer = null;
  /** @type {ReturnType<typeof setTimeout> | null} */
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
      clearInterval(liveAgoTimer ?? undefined);
      clearTimeout(uiSyncTimer ?? undefined);
      clearTimeout(announceTimer ?? undefined);
      clearTimeout(focusFlushTimer ?? undefined);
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
    clearTimeout(announceTimer ?? undefined);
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
    clearTimeout(uiSyncTimer ?? undefined);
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

  const { renderNav, updateNavBusyButtons } = createNavRenderer({
    navHost,
    bottomNavHost,
    shellRoot,
    store,
    api,
    studio,
    stickyNav,
    getDashboard: () => dashboard,
    getSides: () => sides,
    isRefreshLocked,
    openAddAccount,
    onStateChange,
    setPendingNavRender: (next) => {
      pendingNavRender = next;
    },
  });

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
      clearTimeout(focusFlushTimer ?? undefined);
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

  bindBootShortcuts({
    shellRoot,
    inspectorHost,
    viewRoot,
    banner,
    store,
    api,
    studio,
    telemetry,
    eventStream,
    getDashboard: () => dashboard,
    getDrawerMode: () => drawerMode,
    isRefreshLocked,
    hasOpenDialog,
    openFlyouts,
    flushPendingRenders,
    onStateChange,
    listenerOpts,
    tabIds: TAB_IDS,
  });

  shellRoot.hidden = false;
  syncDocumentTitle(store.getState().tab);
  renderAll(true);
  eventStream.start();
}
