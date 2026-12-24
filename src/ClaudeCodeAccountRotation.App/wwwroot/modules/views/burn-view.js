import { actionButton, addOption, el } from "../dom.js";
import {
  ago,
  figuresAsOf,
  fleetSummary,
  multiActiveBadge,
  resetIn,
  resetTitle,
  unbroken,
  uniqueName,
} from "../domain.js";
import {
  accountHolders,
  isOnlineHolder,
  localMachineLabel,
  peerMachineId,
  resolveSelectedMachine,
} from "../fleet-domain.js";
import { renderFleetStrip } from "../fleet-strip.js";
import { icon } from "../icons.js";
import {
  buildActiveFilterPills,
  buildArrangedItems,
  buildFiltersFlyout,
} from "../ledger-filters.js";
import { renderLedgerGrid } from "../ledger-grid.js";
import { renderActionableNotices } from "../notices.js";
import { alertLines, alertRole, bestSpareActions, filterCounts, roleTitle } from "../roles.js";

const expandedNoticeIds = new Set();

function buildFleetSummaryBar(dashboard) {
  const accounts = dashboard.accounts || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const summary = fleetSummary(accounts, at, dashboard);
  const strip = el("div", "summary-strip");
  const figures = el("div", "fleet-summary");

  function addFigure(value, words, title) {
    const part = figures.appendChild(el("span", "figure"));
    part.appendChild(el("b", null, value));
    part.appendChild(document.createTextNode(` ${words}`));
    if (title) {
      part.title = title;
    }
  }

  addFigure(
    `${summary.usable} of ${summary.total}`,
    "ready",
    "Usable and logged in accounts available now",
  );
  if (summary.weeklyLeft !== null) {
    addFigure(summary.weeklyLeft.toFixed(1), "accounts of 7-day quota left");
  }
  if (summary.nextReset) {
    addFigure(
      `Next reset ${resetIn(summary.nextReset.resetAt, at)}`,
      uniqueName(summary.nextReset.account, accounts),
      resetTitle(summary.nextReset.resetAt),
    );
  }
  if (summary.nextBack) {
    addFigure(
      `Next back ${resetIn(summary.nextBack.resetAt, at)}`,
      uniqueName(summary.nextBack.account, accounts),
      resetTitle(summary.nextBack.resetAt),
    );
  }
  const sharedAccounts = accounts.filter((account) => {
    const onlineHolders = accountHolders(account, dashboard).filter((holder) =>
      isOnlineHolder(holder, dashboard),
    );
    return onlineHolders.length >= 2 || Boolean(multiActiveBadge(account));
  });
  if (sharedAccounts.length > 0) {
    const sharedNames = sharedAccounts.map((account) => uniqueName(account, accounts)).join(", ");
    addFigure(
      `${sharedAccounts.length} shared`,
      "across targets",
      `Shared quota burn on: ${sharedNames}`,
    );
  }
  strip.appendChild(figures);

  const taken = figuresAsOf(accounts);
  if (taken) {
    const stamp = new Date(taken).toLocaleTimeString([], {
      hour: "numeric",
      minute: "2-digit",
    });
    const asOfLine = el(
      "span",
      "figures-asof",
      unbroken(`Figures as of ${stamp} \u00b7 ${ago(taken, at)}`),
    );
    asOfLine.title = `Most rows were read at ${new Date(taken).toLocaleTimeString()}`;
    strip.appendChild(asOfLine);
  }
  return strip;
}

function buildMachineCockpitSwitcher(dashboard, state, onStateChange) {
  const peers = Array.isArray(dashboard?.remotePeers) ? dashboard.remotePeers : [];
  if (!peers.length) {
    return null;
  }
  const selected = resolveSelectedMachine(state?.selectedMachine, dashboard);
  const seg = el("div", "seg-control machine-cockpit-switcher");
  seg.setAttribute("role", "group");
  seg.setAttribute("aria-label", "Machine cockpit switcher");

  const localLabel = localMachineLabel(dashboard);
  const choices = [
    {
      value: "local",
      label: "This machine",
      title: `Scope to this machine (${localLabel})`,
      dot: "ok",
    },
    ...peers.map((peer) => {
      const mId = peerMachineId(peer);
      const label = peer.label || mId;
      const dot = peer.paused || peer.lastSyncError ? "warn" : peer.online ? "ok" : "offline";
      return {
        value: mId,
        label,
        title: `Scope to ${label}${peer.online ? " (online)" : " (offline)"}`,
        dot,
      };
    }),
    { value: "all", label: "All machines", title: "Show sides across all machines", dot: null },
  ];

  for (const choice of choices) {
    const active = selected === choice.value;
    const btn = el("button", `seg-choice${active ? " active" : ""}`);
    btn.type = "button";
    btn.dataset.machine = choice.value;
    btn.title = choice.title;
    btn.setAttribute("aria-pressed", String(active));
    if (choice.dot) {
      const dot = el("span", `dot ${choice.dot}`);
      dot.setAttribute("aria-hidden", "true");
      btn.appendChild(dot);
    }
    btn.appendChild(el("span", null, choice.label));
    btn.addEventListener("click", () => onStateChange?.({ selectedMachine: choice.value }));
    seg.appendChild(btn);
  }
  return seg;
}

function buildRibbon(ariaLabel, iconName, title, items) {
  const box = el("section", "alerts-ribbon");
  box.setAttribute("aria-label", ariaLabel);
  const head = el("div", "ribbon-head");
  head.appendChild(icon(iconName, { size: 15, className: "glyph warn" }));
  head.appendChild(el("span", "ribbon-title", title));
  box.appendChild(head);
  const list = el("ul", "ribbon-list");
  for (const item of items) {
    list.appendChild(item);
  }
  box.appendChild(list);
  return box;
}

function buildBusyAlertButton(cls, actionKey, label, api, onClick) {
  const busy = Boolean(api?.isActionInFlight?.(actionKey));
  const btn = el("button", cls);
  btn.type = "button";
  btn.dataset.actionKey = actionKey;
  btn.disabled = busy;
  if (busy) {
    btn.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    btn.appendChild(spin);
  }
  btn.appendChild(document.createTextNode(label));
  btn.addEventListener("click", () => {
    if (!btn.disabled) {
      onClick();
    }
  });
  return btn;
}

function buildAlertSmartRotateButton(alert, dashboard, api) {
  if (typeof api?.smartRotateCi !== "function") {
    return null;
  }
  const alertEmail = alert.account || dashboard.alerts?.[alert.first]?.account || null;
  const alertAccount = alertEmail
    ? (dashboard.accounts || []).find((candidate) => candidate.email === alertEmail)
    : null;
  const alertRoles = (alertAccount?.roster?.ciRoles || [])
    .map((role) => role.prefix || role.name || role.tokenSecret)
    .filter(Boolean);
  const smartKey = alertEmail ? `ci:smart-rotate:${alertEmail}` : "ci:smart-rotate";
  const payload = alertEmail
    ? {
        sourceAccount: alertEmail,
        roles: alertRoles,
        expectedCurrentAccount: alertEmail,
        force: true,
      }
    : { force: true };
  return buildBusyAlertButton("btn primary sm", smartKey, "Smart rotate CI", api, () => {
    void api.smartRotateCi(payload);
  });
}

const MAX_INLINE_ALERT_ROLES = 2;

function buildAlertRowItem(alert, spareActions, dashboard, api) {
  const item = el("li", `alert-item ${alert.kind}`);
  const main = el("div", "alert-item-main");
  const text = el("p", "alert-text", alert.text.replace(/(\d)-(day|hour)/g, "$1\u2011$2"));
  text.title = `${alert.title}\n${alert.text}`;
  main.appendChild(text);

  const actions = spareActions[alert.first] || [];
  const primaryActions = el("div", "alert-roles");
  const smartBtn = buildAlertSmartRotateButton(alert, dashboard, api);
  if (smartBtn) {
    primaryActions.appendChild(smartBtn);
  }
  if (actions.length <= MAX_INLINE_ALERT_ROLES) {
    for (const action of actions) {
      const actionKey = `assign-spare:${action.spare}:${action.body?.role?.tokenSecret || action.label || ""}`;
      const btn = buildBusyAlertButton(
        "btn secondary sm",
        actionKey,
        `Move ${roleTitle(alertRole(action.label))}`,
        api,
        () => api.assignToBestSpare(action),
      );
      btn.title = action.label;
      btn.setAttribute("aria-label", action.label);
      primaryActions.appendChild(btn);
    }
  }
  if (primaryActions.children.length) {
    main.appendChild(primaryActions);
  }
  item.appendChild(main);

  if (actions.length > MAX_INLINE_ALERT_ROLES) {
    const details = el("details", "alert-individual-roles");
    const alertEmail = alert.account || dashboard.alerts?.[alert.first]?.account || alert.first;
    details.dataset.disclosureKey = `alert-roles:${alertEmail}:${alert.kind}`;
    details.appendChild(el("summary", null, `Move individual roles (${actions.length})`));
    const roleBtns = el("div", "alert-roles");
    for (const action of actions) {
      const actionKey = `assign-spare:${action.spare}:${action.body?.role?.tokenSecret || action.label || ""}`;
      const btn = buildBusyAlertButton(
        "btn secondary sm",
        actionKey,
        `Move ${roleTitle(alertRole(action.label))}`,
        api,
        () => api.assignToBestSpare(action),
      );
      btn.title = action.label;
      btn.setAttribute("aria-label", action.label);
      roleBtns.appendChild(btn);
    }
    details.appendChild(roleBtns);
    item.appendChild(details);
  }
  return item;
}

function buildAlertsRibbon(dashboard, api) {
  const alerts = alertLines(dashboard.alerts, dashboard.accounts);
  if (!alerts.length) {
    return null;
  }
  const spareActions = bestSpareActions(dashboard.alerts, dashboard.accounts);
  const items = alerts.map((alert) => buildAlertRowItem(alert, spareActions, dashboard, api));
  return buildRibbon(
    "Usage alerts",
    "alertTriangle",
    `Usage alerts \u00b7 ${alerts.length}`,
    items,
  );
}

function buildToolbar(dashboard, state, onStateChange, filterFlyoutOpen) {
  const accounts = dashboard.accounts || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const counts = filterCounts(accounts, at, dashboard);

  const bar = el("div", "view-toolbar");
  const searchWrap = el("label", "search-box");
  searchWrap.appendChild(icon("search", { size: 15, className: "search-icon" }));
  const search = el("input");
  search.type = "search";
  search.setAttribute("data-focus-key", "burn-search");
  search.placeholder = "Search accounts, emails, or roles (/)";
  search.setAttribute("aria-label", "Search accounts");
  search.value = state.search || "";
  search.addEventListener("input", () => onStateChange({ search: search.value, page: 1 }));
  searchWrap.appendChild(search);
  bar.appendChild(searchWrap);

  const controls = el("div", "toolbar-controls");

  const sortLabel = el("label", "inline-select");
  sortLabel.appendChild(el("span", "select-prefix", "Sort"));
  const sort = el("select");
  sort.setAttribute("aria-label", "Sort burn queue");
  const sortChoices = [
    ["burn", "Burn queue"],
    ["reset7", "7-day reset"],
    ["reset5", "5-hour reset"],
    ["left", "Most headroom"],
    ["name", "Name"],
  ];
  for (const [val, label] of sortChoices) {
    addOption(sort, val, label);
  }
  sort.value = state.sort;
  sort.addEventListener("change", () => onStateChange({ sort: sort.value, page: 1 }));
  sortLabel.appendChild(sort);
  controls.appendChild(sortLabel);

  controls.appendChild(
    buildFiltersFlyout({
      dashboard,
      state,
      onStateChange,
      filterFlyoutOpen,
      counts,
      includeRailToggle: true,
    }),
  );

  bar.appendChild(controls);
  return bar;
}

export function renderBurnView(ctx) {
  const {
    dashboard,
    sides,
    state,
    policy,
    api,
    onStateChange,
    onInspect,
    onAddAccount,
    onRerender,
    filterFlyoutOpen,
  } = ctx;
  const root = el("div", "view-burn");

  const header = el("div", "view-header burn-header");
  const titleWrap = el("div", "view-titles");
  titleWrap.appendChild(el("h1", "view-title", "Burn queue"));
  header.appendChild(titleWrap);

  const switcher = buildMachineCockpitSwitcher(dashboard, state, onStateChange);
  if (switcher) {
    const headerActions = el("div", "burn-header-actions");
    headerActions.appendChild(switcher);
    header.appendChild(headerActions);
  }
  header.appendChild(buildFleetSummaryBar(dashboard));
  root.appendChild(header);

  if (dashboard.setup) {
    const setupBar = el("div", "setup-banner");
    setupBar.appendChild(el("span", null, dashboard.setup));
    if (onAddAccount && dashboard.setup.includes("Add an account")) {
      setupBar.appendChild(actionButton("Add an account", "btn primary sm", onAddAccount));
    }
    root.appendChild(setupBar);
  }

  root.appendChild(renderFleetStrip({ dashboard, sides, state, api, onInspect }));

  const alertsRibbon = buildAlertsRibbon(dashboard, api);
  if (alertsRibbon) {
    root.appendChild(alertsRibbon);
  }
  const activeNoticeIds = new Set(
    (dashboard.warnings || []).map((_warning, index) => `notice-${index}`),
  );
  for (const id of Array.from(expandedNoticeIds)) {
    if (!activeNoticeIds.has(id)) {
      expandedNoticeIds.delete(id);
    }
  }
  const noticesSection = renderActionableNotices({
    warnings: dashboard.warnings,
    api,
    expandedIds: expandedNoticeIds,
    onToggleExpand(id) {
      if (expandedNoticeIds.has(id)) {
        expandedNoticeIds.delete(id);
      } else {
        expandedNoticeIds.add(id);
      }
      onRerender?.();
    },
  });
  if (noticesSection) {
    root.appendChild(noticesSection);
  }

  root.appendChild(buildToolbar(dashboard, state, onStateChange, filterFlyoutOpen));
  const activePills = buildActiveFilterPills(state, onStateChange, dashboard);
  if (activePills) {
    root.appendChild(activePills);
  }

  const accounts = dashboard.accounts || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const items = buildArrangedItems(accounts, state, at, dashboard);

  root.appendChild(
    renderLedgerGrid({
      items,
      dashboard,
      sides,
      state,
      policy,
      api,
      onStateChange,
      onInspect,
      onAddAccount,
    }),
  );

  return root;
}
