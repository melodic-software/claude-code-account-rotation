import { el } from "./dom.js";
import { passState, uniqueName, viewAnnouncement } from "./domain.js";
import { icon } from "./icons.js";
import { createInspectorDrawer } from "./inspector-drawer.js";
import { apiKeyCheckToast, filterCounts } from "./roles.js";
import { createStore } from "./store.js";
import { createAccountsView } from "./views/accounts-view.js";
import { createAssignView } from "./views/assign-view.js";
import { renderBurnView } from "./views/burn-view.js";
import { renderFleetView } from "./views/fleet-view.js";

const NAV_TABS = [
  { id: "burn", label: "Burn queue", shortLabel: "Burn", iconName: "flame" },
  { id: "assign", label: "Assign roles", shortLabel: "Assign", iconName: "layers" },
  { id: "fleet", label: "Fleet", shortLabel: "Fleet", iconName: "server" },
  { id: "accounts", label: "Accounts", shortLabel: "Accounts", iconName: "users" },
];

function safeStorage() {
  try {
    return window.localStorage;
  } catch {
    return null;
  }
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
  btn.appendChild(icon(tab.iconName, { size: 16 }));
  btn.appendChild(el("span", "nav-label", compact ? tab.shortLabel : tab.label));
  if (badgeCount > 0) {
    const badge = btn.appendChild(el("span", "nav-badge", String(badgeCount)));
    badge.title = `${badgeCount} attention items`;
  }
  btn.addEventListener("click", () => onSelect(tab.id));
  return btn;
}

function buildViewSettingsPopover(state, onStateChange) {
  const details = el("details", "settings-flyout");
  const summary = el("summary", "btn quiet sm icon-inline");
  summary.appendChild(icon("sliders", { size: 15 }));
  summary.appendChild(el("span", "settings-label", "View"));
  summary.setAttribute("aria-label", "View and theme settings");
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
  return (
    element.tagName === "INPUT" || element.tagName === "TEXTAREA" || element.tagName === "SELECT"
  );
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

export function startApp(runtime) {
  for (const href of ["/modules/views.css", "/modules/drawer.css"]) {
    if (!document.querySelector(`link[href="${href}"]`)) {
      const sheet = document.createElement("link");
      sheet.rel = "stylesheet";
      sheet.href = href;
      document.head.appendChild(sheet);
    }
  }
  const { api, initialDashboard, initialSides, initialRemoteControl } = runtime;
  const store = createStore(safeStorage());
  const assignView = createAssignView();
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

  api.setHooks({
    formatApiKeyCheck: apiKeyCheckToast,
    formatUniqueName: uniqueName,
    onDashboard(nextDashboard, nextSides, nextRemote) {
      dashboard = nextDashboard;
      if (nextSides !== undefined) {
        sides = nextSides;
      }
      if (nextRemote !== undefined) {
        remoteControl = nextRemote;
      }
      renderAll(false);
    },
    onOpenLoginSession(email, session) {
      drawerMode = "account";
      store.setState({ inspector: email });
      renderDrawer();
      drawer.openLoginSession(email, session);
    },
    onStopped(stoppedSides, restartHint) {
      const page = el("main", "stopped");
      page.appendChild(el("h1", null, "claude-code-account-rotation is stopped"));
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
    store.setState(patch);
    const st = store.getState();
    applyTheme(st.theme);
    renderAll(true);
    if (dashboard && (patch.sort || patch.statusFilter || patch.group !== undefined)) {
      const counts = filterCounts(dashboard.accounts, new Date(dashboard.capturedAt).getTime());
      const shown = counts[st.statusFilter] ?? dashboard.accounts.length;
      announce(viewAnnouncement(st, shown, dashboard.accounts.length));
    }
  }

  function openInspector(email) {
    drawerMode = "account";
    store.setState({ inspector: email });
    renderDrawer();
  }

  function openAddAccount() {
    drawerMode = "add";
    store.setState({ inspector: null });
    renderDrawer();
  }

  function closeDrawer() {
    drawerMode = null;
    if (store.getState().inspector) {
      store.setState({ inspector: null });
    }
    renderDrawer();
  }

  function buildDrawerCtx() {
    return {
      mode: drawerMode,
      email: store.getState().inspector,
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
    const counts = filterCounts(dashboard.accounts || [], at);
    const fleetIssues =
      (dashboard.alerts || []).length +
      (dashboard.warnings || []).length +
      (sides || []).filter((side) => !side.online || side.versionDrift).length;
    return {
      burn: counts.attention || 0,
      fleet: fleetIssues,
    };
  }

  function populatePrimaryNav(state, badges) {
    navHost.replaceChildren();
    const brand = el("div", "nav-brand");
    const mark = el("span", "brand-mark");
    mark.appendChild(icon("flame", { size: 16 }));
    brand.appendChild(mark);
    const brandText = el("div", "brand-text");
    brandText.appendChild(el("span", "brand-title", "Account rotation"));
    if (dashboard) {
      const pass = passState(dashboard);
      const stamp = new Date(dashboard.capturedAt).toLocaleTimeString([], {
        hour: "numeric",
        minute: "2-digit",
      });
      brandText.appendChild(el("span", "brand-sub", pass || `Updated ${stamp}`));
    }
    brand.appendChild(brandText);
    navHost.appendChild(brand);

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
    navHost.appendChild(links);

    const tools = el("div", "nav-tools");
    const refreshBtn = el("button", "btn secondary sm icon-inline");
    refreshBtn.type = "button";
    refreshBtn.disabled = api.isBusy();
    refreshBtn.appendChild(icon("refresh", { size: 14 }));
    refreshBtn.appendChild(el("span", null, "Refresh"));
    refreshBtn.title = "Refresh all accounts";
    refreshBtn.addEventListener("click", () => api.refreshAll());
    tools.appendChild(refreshBtn);

    const addBtn = el("button", "btn quiet sm icon-inline");
    addBtn.type = "button";
    addBtn.appendChild(icon("plus", { size: 14 }));
    addBtn.appendChild(el("span", null, "Add an account"));
    addBtn.addEventListener("click", openAddAccount);
    tools.appendChild(addBtn);

    tools.appendChild(buildViewSettingsPopover(state, onStateChange));

    const stopBtn = el("button", "btn quiet sm icon-inline stop-btn");
    stopBtn.type = "button";
    stopBtn.disabled = api.isBusy();
    stopBtn.appendChild(icon("power", { size: 14 }));
    stopBtn.appendChild(el("span", null, "Stop"));
    stopBtn.addEventListener("click", () => api.stopService());
    tools.appendChild(stopBtn);
    navHost.appendChild(tools);
  }

  function renderNav(force) {
    const state = store.getState();
    shellRoot.dataset.shell = state.shell;
    applyTheme(state.theme);
    const activeEl = document.activeElement;
    const navBusy =
      !force &&
      (Boolean(navHost.querySelector("details.settings-flyout[open]")) ||
        (Boolean(activeEl) && navHost.contains(activeEl)));
    const badges = attentionBadges();

    if (!navBusy) {
      populatePrimaryNav(state, badges);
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
    const isTypingInView =
      !force && Boolean(activeEl) && viewRoot.contains(activeEl) && isEditableControl(activeEl);
    if (isTypingInView) {
      return;
    }
    const savedFocus = captureFocusState(viewRoot);

    const state = store.getState();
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
    };

    let content;
    if (state.tab === "assign") {
      content = assignView.render(ctx);
    } else if (state.tab === "fleet") {
      content = renderFleetView(ctx);
    } else if (state.tab === "accounts") {
      content = accountsView.render(ctx);
    } else {
      content = renderBurnView(ctx);
    }
    viewRoot.replaceChildren(content);
    restoreFocusState(viewRoot, savedFocus);
  }

  function renderBanner() {
    if (!dashboard?.banner) {
      banner.hidden = true;
      banner.replaceChildren();
      return;
    }
    banner.hidden = false;
    banner.replaceChildren(el("b", null, "Switching is off"), el("span", null, dashboard.banner));
  }

  function shouldRefreshDrawer(force) {
    if (!drawerMode) {
      return false;
    }
    if (force) {
      return true;
    }
    if (drawerMode === "add") {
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

  document.addEventListener("click", (event) => {
    for (const open of document.querySelectorAll(
      "details.filter-flyout[open], details.settings-flyout[open]",
    )) {
      if (!open.contains(event.target)) {
        open.open = false;
      }
    }
  });

  document.addEventListener("keydown", (event) => {
    if (event.key !== "Escape") {
      return;
    }
    for (const open of document.querySelectorAll(
      "details.filter-flyout[open], details.settings-flyout[open]",
    )) {
      open.open = false;
    }
  });

  shellRoot.hidden = false;
  renderAll(true);
}
