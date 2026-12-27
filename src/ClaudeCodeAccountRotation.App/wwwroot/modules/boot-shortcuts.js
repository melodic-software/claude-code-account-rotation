import { isEditableControl, readTabFromHash, syncMatrixScrollHints } from "./dom.js";
import { NAV_TABS } from "./studio-drawer.js";
import { createInspectBridge } from "./ui/client-telemetry.js";

export function bindBootShortcuts({
  shellRoot,
  inspectorHost,
  viewRoot,
  banner,
  store,
  api,
  studio,
  telemetry,
  eventStream,
  getDashboard,
  getDrawerMode,
  isRefreshLocked,
  hasOpenDialog,
  openFlyouts,
  flushPendingRenders,
  onStateChange,
  listenerOpts,
  tabIds,
}) {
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
      if (event.key === "r" && !api.isBusy() && !isRefreshLocked(getDashboard())) {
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
        const next = readTabFromHash(tabIds);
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
        drawerMode: getDrawerMode(),
        inspectorEmail: st.inspector || null,
        busyActions: api.getInFlightActions?.() || [],
        lastDashboardCapturedAt: getDashboard()?.capturedAt || null,
        renderedAlerts: (getDashboard()?.alerts || []).map(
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
}
