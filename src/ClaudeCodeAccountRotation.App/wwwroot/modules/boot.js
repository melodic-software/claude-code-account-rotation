import { confirmAction, el, pushToast } from "./dom.js";
import {
  passState,
  pluralize,
  remoteControlQuestion,
  switchedToast,
  uniqueName,
  viewAnnouncement,
} from "./domain.js";
import { fleetSyncSummary } from "./fleet-domain.js";
import { icon } from "./icons.js";
import { createInspectorDrawer } from "./inspector-drawer.js";
import { resolveEffectiveMachineFilter } from "./ledger-filters.js";
import { apiKeyCheckToast, filterCounts, keptKeyToast, refused } from "./roles.js";
import { createStore } from "./store.js";
import { createAccountsView } from "./views/accounts-view.js";
import { createAssignView } from "./views/assign-view.js";
import { renderBurnView } from "./views/burn-view.js";
import { createFleetView } from "./views/fleet-view.js";

const NAV_TABS = [
  { id: "burn", label: "Burn queue", shortLabel: "Burn", iconName: "flame", shortcut: "1" },
  { id: "assign", label: "Assign roles", shortLabel: "Assign", iconName: "layers", shortcut: "2" },
  { id: "fleet", label: "Fleet", shortLabel: "Fleet", iconName: "server", shortcut: "3" },
  { id: "accounts", label: "Accounts", shortLabel: "Accounts", iconName: "users", shortcut: "4" },
];
const TAB_IDS = NAV_TABS.map((tab) => tab.id);

function safeStorage() {
  try {
    return window.localStorage;
  } catch {
    return null;
  }
}

function readTabFromHash() {
  const hash = String(window.location?.hash || "").replace(/^#/, "");
  if (!hash || hash.startsWith("t=")) {
    return null;
  }
  return TAB_IDS.includes(hash) ? hash : null;
}

function syncTabHash(tab) {
  if (!window.location || typeof window.history?.replaceState !== "function") {
    return;
  }
  const current = String(window.location.hash || "");
  if (current.startsWith("#t=")) {
    return;
  }
  const target = `#${tab}`;
  if (current !== target) {
    window.history.replaceState(
      null,
      "",
      `${window.location.pathname}${window.location.search}${target}`,
    );
  }
}

function prefersReducedMotion() {
  return (
    typeof window !== "undefined" &&
    typeof window.matchMedia === "function" &&
    window.matchMedia("(prefers-reduced-motion: reduce)").matches
  );
}

function runWithViewTransition(fn) {
  if (typeof document.startViewTransition === "function" && !prefersReducedMotion()) {
    const transition = document.startViewTransition(fn);
    void transition?.ready?.catch(() => null);
    void transition?.finished?.catch(() => null);
    return;
  }
  fn();
}

function applyTheme(theme) {
  const root = document.documentElement;
  const current = root.getAttribute("data-theme") || "system";
  if (current !== theme) {
    root.setAttribute("data-theme-switching", "");
  }
  if (theme === "system") {
    root.removeAttribute("data-theme");
  } else {
    root.setAttribute("data-theme", theme);
  }
  if (current !== theme) {
    void root.offsetHeight;
    root.removeAttribute("data-theme-switching");
  }
}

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

function buildViewSettingsPopover(state, onStateChange, wasOpen) {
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
  const shellSeg = el("div", "seg-control");
  for (const [val, label, ic] of [
    ["sidebar", "Sidebar", "sidebar"],
    ["topbar", "Top bar", "topbar"],
  ]) {
    const active = state.shell === val;
    const btn = el("button", `seg-choice${active ? " active" : ""}`);
    btn.type = "button";
    btn.setAttribute("aria-pressed", String(active));
    btn.appendChild(icon(ic, { size: 14 }));
    btn.appendChild(el("span", null, label));
    btn.addEventListener("click", () => onStateChange({ shell: val }));
    shellSeg.appendChild(btn);
  }
  pop.appendChild(shellSeg);

  pop.appendChild(el("p", "flyout-heading", "Theme"));
  const themeSeg = el("div", "seg-control");
  for (const [val, label, ic] of [
    ["system", "Auto", "monitor"],
    ["light", "Light", "sun"],
    ["dark", "Dark", "moon"],
  ]) {
    const active = state.theme === val;
    const btn = el("button", `seg-choice${active ? " active" : ""}`);
    btn.type = "button";
    btn.setAttribute("aria-pressed", String(active));
    btn.appendChild(icon(ic, { size: 14 }));
    btn.appendChild(el("span", null, label));
    btn.addEventListener("click", () => onStateChange({ theme: val }));
    themeSeg.appendChild(btn);
  }
  pop.appendChild(themeSeg);

  details.appendChild(pop);
  return details;
}

function isEditableControl(element) {
  if (!element) {
    return false;
  }
  return (
    element.tagName === "INPUT" ||
    element.tagName === "TEXTAREA" ||
    element.tagName === "SELECT" ||
    Boolean(element.isContentEditable)
  );
}

const PRESERVED_SCROLL_SELECTORS = [".ledger-scroll-wrap", ".fleet-strip-track"];

function captureScrollState(container) {
  if (!container || typeof container.querySelector !== "function") {
    return null;
  }
  const saved = [];
  for (const selector of PRESERVED_SCROLL_SELECTORS) {
    const node = container.querySelector(selector);
    if (!node) {
      continue;
    }
    const left = Number(node.scrollLeft || 0);
    const top = Number(node.scrollTop || 0);
    if (left > 0 || top > 0) {
      saved.push({ selector, left, top });
    }
  }
  return saved.length ? saved : null;
}

function restoreScrollState(container, saved) {
  if (!saved || !container || typeof container.querySelector !== "function") {
    return;
  }
  for (const entry of saved) {
    const node = container.querySelector(entry.selector);
    if (!node) {
      continue;
    }
    if (entry.left > 0) {
      node.scrollLeft = entry.left;
    }
    if (entry.top > 0) {
      node.scrollTop = entry.top;
    }
  }
}

function syncMatrixScrollHints(container) {
  if (!container || typeof container.querySelector !== "function") {
    return;
  }
  const hint = container.querySelector(".ledger-scroll-hint");
  const wrap = container.querySelector(".ledger-scroll-wrap");
  if (!hint || !wrap) {
    return;
  }
  const clientWidth = Number(wrap.clientWidth || 0);
  const scrollWidth = Number(wrap.scrollWidth || 0);
  if (clientWidth > 0) {
    hint.hidden = scrollWidth <= clientWidth + 2;
  }
}

function captureFocusState(container) {
  const activeEl = document.activeElement;
  if (!activeEl || !container.contains(activeEl)) {
    return null;
  }
  const focusKey = activeEl.dataset?.focusKey || activeEl.getAttribute?.("data-focus-key");
  if (!focusKey) {
    return null;
  }
  return {
    focusKey,
    selectionStart: activeEl.selectionStart ?? null,
    selectionEnd: activeEl.selectionEnd ?? null,
    selectionDirection: activeEl.selectionDirection || "none",
  };
}

function restoreFocusState(container, saved) {
  if (!saved) {
    return;
  }
  const target = container.querySelector(`[data-focus-key="${saved.focusKey}"]`);
  if (!target) {
    return;
  }
  target.focus({ preventScroll: true });
  if (
    typeof target.setSelectionRange === "function" &&
    saved.selectionStart !== null &&
    saved.selectionEnd !== null
  ) {
    try {
      target.setSelectionRange(saved.selectionStart, saved.selectionEnd, saved.selectionDirection);
    } catch {
      return;
    }
  }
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
  ]) {
    if (!document.querySelector(`link[href="${href}"]`)) {
      const sheet = document.createElement("link");
      sheet.rel = "stylesheet";
      sheet.href = href;
      document.head.appendChild(sheet);
    }
  }
  const { api, initialDashboard, initialSides, initialRemoteControl } = runtime;
  const store = createStore(safeStorage());
  const hashTab = readTabFromHash();
  if (hashTab && hashTab !== store.getState().tab) {
    store.setState({ tab: hashTab });
  }
  syncTabHash(store.getState().tab);

  const assignView = createAssignView();
  const fleetView = createFleetView();
  const accountsView = createAccountsView();

  const shellRoot = document.getElementById("app-shell");
  const navHost = document.getElementById("primary-nav");
  const bottomNavHost = document.getElementById("bottom-tabs");
  const viewRoot = document.getElementById("view-root");
  const banner = document.getElementById("banner");
  const viewStatus = document.getElementById("view-status");
  const inspectorHost = document.getElementById("inspector-host");
  const drawer = createInspectorDrawer(inspectorHost);

  let dashboard = initialDashboard;
  let sides = initialSides || [];
  let remoteControl = initialRemoteControl || null;
  let drawerMode = null;
  let drawerFocusLanes = false;
  let connectionError = "";
  let renderedTab = null;

  function pruneStaleMachineFilter(nextDashboard) {
    if (!nextDashboard || !Array.isArray(nextDashboard.remotePeers)) {
      return;
    }
    const current = store.getState().machineFilter;
    const effective = resolveEffectiveMachineFilter(current, nextDashboard);
    if (effective !== current) {
      store.setState({ machineFilter: effective });
    }
  }

  pruneStaleMachineFilter(dashboard);

  api.setHooks({
    confirmAction,
    pushToast,
    refused,
    remoteControlQuestion,
    switchedToast,
    keptKeyToast,
    formatApiKeyCheck: apiKeyCheckToast,
    formatUniqueName: uniqueName,
    onConnectionState(connected, reason) {
      const next = connected ? "" : reason || "connection lost";
      if (next !== connectionError) {
        connectionError = next;
        renderBanner();
      }
    },
    onBusyChange(isBusy) {
      for (const btn of navHost.querySelectorAll("button.nav-busy-target")) {
        btn.disabled = Boolean(isBusy);
      }
      for (const btn of navHost.querySelectorAll("button.nav-refresh-btn")) {
        btn.setAttribute("aria-busy", String(Boolean(isBusy)));
      }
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

  function announce(text) {
    if (!viewStatus) {
      return;
    }
    viewStatus.textContent = "";
    setTimeout(() => {
      viewStatus.textContent = text;
    }, 50);
  }

  function onStateChange(patch) {
    const prevTab = store.getState().tab;
    store.setState(patch);
    const st = store.getState();
    applyTheme(st.theme);
    const tabChanged = Boolean(patch.tab && patch.tab !== prevTab);
    if (tabChanged) {
      syncTabHash(st.tab);
      runWithViewTransition(() => renderAll(true));
    } else {
      renderAll(true);
    }
    if (dashboard && (patch.sort || patch.statusFilter || patch.group !== undefined)) {
      const counts = filterCounts(
        dashboard.accounts,
        new Date(dashboard.capturedAt).getTime(),
        dashboard,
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
    if (drawerMode && store.getState().inspector !== email && drawer.confirmDiscardIfNeeded) {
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
    if (drawerMode && drawerMode !== "add" && drawer.confirmDiscardIfNeeded) {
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
      api,
      onClose: closeDrawer,
    };
  }

  function renderDrawer() {
    drawer.render(buildDrawerCtx());
  }

  function attentionBadges() {
    if (!dashboard) {
      return {};
    }
    const at = new Date(dashboard.capturedAt).getTime();
    const counts = filterCounts(dashboard.accounts || [], at, dashboard);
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

    const tools = el("div", "nav-tools");
    const refreshBtn = el("button", "btn secondary sm icon-inline nav-busy-target nav-refresh-btn");
    refreshBtn.type = "button";
    refreshBtn.disabled = api.isBusy();
    refreshBtn.setAttribute("aria-busy", String(api.isBusy()));
    refreshBtn.setAttribute("aria-label", "Refresh all accounts");
    refreshBtn.appendChild(icon("refresh", { size: 14 }));
    refreshBtn.appendChild(el("span", null, "Refresh"));
    refreshBtn.title = "Refresh all accounts (press r)";
    refreshBtn.addEventListener("click", () => api.refreshAll());
    tools.appendChild(refreshBtn);

    const addBtn = el("button", "btn quiet sm icon-inline");
    addBtn.type = "button";
    addBtn.setAttribute("aria-label", "Add an account");
    addBtn.title = "Add an account";
    addBtn.appendChild(icon("plus", { size: 14 }));
    addBtn.appendChild(el("span", null, "Add an account"));
    addBtn.addEventListener("click", openAddAccount);
    tools.appendChild(addBtn);

    tools.appendChild(buildViewSettingsPopover(state, onStateChange, settingsWasOpen));

    const stopBtn = el("button", "btn quiet sm icon-inline stop-btn nav-busy-target");
    stopBtn.type = "button";
    stopBtn.disabled = api.isBusy();
    stopBtn.setAttribute("aria-label", "Stop service");
    stopBtn.title = "Stop service";
    stopBtn.appendChild(icon("power", { size: 14 }));
    stopBtn.appendChild(el("span", null, "Stop"));
    stopBtn.addEventListener("click", () => api.stopService());
    tools.appendChild(stopBtn);
    inner.appendChild(tools);
    navHost.appendChild(inner);
  }

  function renderNav(force) {
    const state = store.getState();
    shellRoot.dataset.shell = state.shell;
    applyTheme(state.theme);
    const activeEl = document.activeElement;
    const settingsWasOpen = Boolean(navHost.querySelector("details.settings-flyout[open]"));
    const navBusy =
      !force && (settingsWasOpen || (Boolean(activeEl) && navHost.contains(activeEl)));
    const badges = attentionBadges();

    if (!navBusy) {
      populatePrimaryNav(state, badges, settingsWasOpen);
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
        (Boolean(activeEl) && viewRoot.contains(activeEl) && isEditableControl(activeEl)));
    if (isTypingInView) {
      return;
    }
    const state = store.getState();
    const savedFocus = captureFocusState(viewRoot);
    const savedScroll = renderedTab === state.tab ? captureScrollState(viewRoot) : null;
    const ctx = {
      dashboard,
      sides,
      remoteControl,
      state,
      api,
      onStateChange,
      onInspect: openInspector,
      onAddAccount: openAddAccount,
      onRerender: () => renderAll(true),
      filterFlyoutOpen: filterWasOpen,
    };

    const renderers = {
      assign: assignView.render,
      fleet: fleetView.render,
      accounts: accountsView.render,
      burn: renderBurnView,
    };
    const renderTab = renderers[state.tab] || renderBurnView;
    viewRoot.replaceChildren(renderTab(ctx));
    renderedTab = state.tab;
    restoreScrollState(viewRoot, savedScroll);
    syncMatrixScrollHints(viewRoot);
    restoreFocusState(viewRoot, savedFocus);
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
    if (drawerMode === "add") {
      return false;
    }
    if (drawer.hasUnsavedState()) {
      return false;
    }
    if (force) {
      return true;
    }
    const activeEl = document.activeElement;
    const isTypingInDrawer =
      Boolean(activeEl) && inspectorHost.contains(activeEl) && isEditableControl(activeEl);
    const hasOpenEditAccordion = Boolean(
      inspectorHost.querySelector("details.drawer-accordion[open]"),
    );
    return !isTypingInDrawer && !hasOpenEditAccordion && !drawer.hasActiveSubpanel();
  }

  function renderAll(force) {
    renderBanner();
    renderNav(force);
    renderView(force);
    if (shouldRefreshDrawer(force)) {
      renderDrawer();
    } else if (drawerMode) {
      drawer.updateContext(buildDrawerCtx());
    }
  }

  function hasOpenDialog() {
    return Boolean(document.querySelector("dialog[open]"));
  }

  document.addEventListener("click", (event) => {
    for (const open of document.querySelectorAll(
      "details.filter-flyout[open], details.settings-flyout[open]",
    )) {
      if (!open.contains(event.target)) {
        open.open = false;
      }
    }
  });

  function closeOpenFlyouts() {
    for (const open of document.querySelectorAll(
      "details.filter-flyout[open], details.settings-flyout[open]",
    )) {
      open.open = false;
      const summary = open.querySelector("summary");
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
      hasOpenDialog() ||
      isEditableControl(document.activeElement)
    );
  }

  function focusActiveSearch(event) {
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
    const idx = Number(event.key) - 1;
    if (event.key >= "1" && event.key <= "4" && NAV_TABS[idx]) {
      event.preventDefault();
      onStateChange({ tab: NAV_TABS[idx].id });
      return;
    }
    if (event.key === "r" && !api.isBusy()) {
      event.preventDefault();
      api.refreshAll();
    }
  });

  if (typeof window.addEventListener === "function") {
    window.addEventListener("hashchange", () => {
      const next = readTabFromHash();
      if (next && next !== store.getState().tab) {
        onStateChange({ tab: next });
      }
    });
    window.addEventListener("resize", () => syncMatrixScrollHints(viewRoot));
  }

  shellRoot.hidden = false;
  renderAll(true);
}
