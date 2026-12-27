import { captureFocusState, el, iconTextButton, restoreFocusState } from "./dom.js";
import { fleetSyncSummary } from "./fleet-domain.js";
import { icon } from "./icons.js";
import { filterCounts } from "./roles.js";
import {
  applyUiPreferences,
  buildNavLink,
  buildViewSettingsPopover,
  formatPassCaption,
  NAV_TABS,
  syncActionButtons,
} from "./studio-drawer.js";

export function createNavRenderer({
  navHost,
  bottomNavHost,
  shellRoot,
  store,
  api,
  studio,
  stickyNav,
  getDashboard,
  getSides,
  isRefreshLocked,
  openAddAccount,
  onStateChange,
  setPendingNavRender,
}) {
  function attentionBadges() {
    if (!getDashboard()) {
      return {};
    }
    const at = new Date(getDashboard().capturedAt).getTime();
    const counts = filterCounts(
      getDashboard().accounts || [],
      at,
      getDashboard(),
      studio.getPolicy(),
    );
    const remotePeerIssues = getDashboard().syncPaused
      ? 0
      : (getDashboard().remotePeers || []).filter(
          (peer) => !peer.paused && (!peer.online || peer.versionDrift),
        ).length;
    const fleetIssues =
      (getDashboard().warnings || []).length +
      (getSides() || []).filter((side) => !side.online || side.versionDrift).length +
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
      refreshBusy: String(refreshInFlight || Boolean(getDashboard()?.refresh?.inProgress)),
      disabledByKey: {
        "refresh:all": refreshInFlight || isRefreshLocked(getDashboard()),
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
    const refreshLocked = isRefreshLocked(getDashboard());
    const refreshBusy = Boolean(
      isNavActionBusy("refresh:all") || getDashboard()?.refresh?.inProgress,
    );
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
      ? formatPassCaption(getDashboard())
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
    if (getDashboard()) {
      brandText.appendChild(el("span", "brand-sub", formatPassCaption(getDashboard())));
    }
    brand.appendChild(brandText);
    inner.appendChild(brand);

    const syncInfo = getDashboard()
      ? fleetSyncSummary(getDashboard(), new Date(getDashboard().capturedAt).getTime())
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
      setPendingNavRender(true);
    } else {
      setPendingNavRender(false);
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

  return { renderNav, updateNavBusyButtons };
}
