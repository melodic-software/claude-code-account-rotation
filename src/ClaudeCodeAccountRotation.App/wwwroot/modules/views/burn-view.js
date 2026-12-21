import { actionButton, el } from "../dom.js";
import {
  ago,
  figuresAsOf,
  fleetSummary,
  localStamps,
  matchesLocation,
  matchesSearch,
  multiActiveBadge,
  resetIn,
  resetTitle,
  unbroken,
  uniqueName,
} from "../domain.js";
import { accountHolders, machineFilterLabel, matchesMachineFilter } from "../fleet-domain.js";
import { renderFleetRail } from "../fleet-rail.js";
import { icon } from "../icons.js";
import { renderLedgerGrid } from "../ledger-grid.js";
import {
  alertLines,
  alertRole,
  arrange,
  bestSpareActions,
  filterCounts,
  roleTitle,
} from "../roles.js";

function buildFleetSummaryBar(dashboard) {
  const accounts = dashboard.accounts || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const summary = fleetSummary(accounts, at);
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
  const sharedAccounts = accounts.filter(
    (account) =>
      accountHolders(account, dashboard).length >= 2 || Boolean(multiActiveBadge(account)),
  );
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

function buildAlertsRibbon(dashboard, api) {
  const alerts = alertLines(dashboard.alerts, dashboard.accounts);
  if (!alerts.length) {
    return null;
  }
  const spareActions = bestSpareActions(dashboard.alerts, dashboard.accounts);
  const box = el("section", "alerts-ribbon");
  box.setAttribute("aria-label", "Usage alerts");

  const head = el("div", "ribbon-head");
  head.appendChild(icon("alertTriangle", { size: 15, className: "glyph warn" }));
  head.appendChild(el("span", "ribbon-title", `Usage alerts \u00b7 ${alerts.length}`));
  box.appendChild(head);

  const list = el("ul", "ribbon-list");
  for (const alert of alerts) {
    const item = el("li", `alert-item ${alert.kind}`);
    const text = el("p", "alert-text", alert.text.replace(/(\d)-(day|hour)/g, "$1\u2011$2"));
    text.title = `${alert.title}\n${alert.text}`;
    item.appendChild(text);

    const actions = spareActions[alert.first] || [];
    if (actions.length) {
      const roles = el("div", "alert-roles");
      for (const action of actions) {
        const btn = actionButton(
          `Move ${roleTitle(alertRole(action.label))}`,
          "btn secondary sm",
          () => api.assignToBestSpare(action),
        );
        btn.title = action.label;
        btn.setAttribute("aria-label", action.label);
        roles.appendChild(btn);
      }
      item.appendChild(roles);
    }
    list.appendChild(item);
  }
  box.appendChild(list);
  return box;
}

export function activeFilterCount(state) {
  let count = 0;
  if (state.statusFilter !== "all") {
    count += 1;
  }
  if (state.locationFilter !== "all") {
    count += 1;
  }
  if (state.machineFilter && state.machineFilter !== "all") {
    count += 1;
  }
  if (!state.group) {
    count += 1;
  }
  return count;
}

export function buildMachineChips(dashboard, state, onStateChange) {
  const group = el("div", "chip-group");
  const current = state.machineFilter || "all";
  const choices = [
    ["all", "All"],
    ["local", "This machine"],
    ["ready-here", "Ready here"],
    ["needs-login-here", "Needs login here"],
  ];
  for (const peer of dashboard?.remotePeers || []) {
    choices.push([peer.machineId, peer.label || peer.machineId]);
  }
  for (const [val, label] of choices) {
    const active = current === val;
    const btn = actionButton(label, `filter-chip${active ? " active" : ""}`, () =>
      onStateChange({ machineFilter: val, page: 1 }),
    );
    btn.setAttribute("aria-pressed", String(active));
    group.appendChild(btn);
  }
  return group;
}

function appendDisplayToggles(pop, dashboard, state, onStateChange, includeRailToggle) {
  pop.appendChild(el("p", "flyout-heading", "Display options"));
  const toggles = [
    ["group", "Group by standing"],
    ["showHolder", "Show holder badges"],
    ["showRoles", "Show CI role pills"],
    ["showPaceTick", "Show elapsed-week pace tick"],
  ];
  if ((dashboard?.remotePeers || []).length > 0) {
    toggles.splice(2, 0, ["showRemoteHolders", "Show remote machine holders"]);
    if (includeRailToggle) {
      toggles.push(["showRemotePeersInRail", "Show remote peers in rail"]);
    }
  }
  for (const [key, label] of toggles) {
    const row = el("label", "check-row");
    const box = el("input");
    box.type = "checkbox";
    box.checked = Boolean(state[key]);
    box.addEventListener("change", () => onStateChange({ [key]: box.checked }));
    row.appendChild(box);
    row.appendChild(el("span", null, label));
    pop.appendChild(row);
  }
}

export function buildFiltersFlyout(options) {
  const { dashboard, state, onStateChange, filterFlyoutOpen, counts, includeRailToggle } = options;
  const flyout = el("details", "filter-flyout");
  flyout.open = Boolean(filterFlyoutOpen);
  const summary = el("summary", "btn secondary sm");
  summary.appendChild(icon("filter", { size: 14 }));
  summary.appendChild(el("span", null, "Filters"));
  const badgeCount = activeFilterCount(state);
  if (badgeCount > 0) {
    summary.appendChild(el("span", "pill-count", String(badgeCount)));
  }
  flyout.appendChild(summary);

  const pop = el("div", "flyout-popover");
  pop.appendChild(el("p", "flyout-heading", "Status"));
  const statusGroup = el("div", "chip-group");
  const statuses = [
    ["all", "All"],
    ["usable", "Usable"],
    ["attention", "Needs attention"],
    ["spent", "Spent"],
    ["paused", "Paused"],
  ];
  for (const [val, label] of statuses) {
    const active = state.statusFilter === val;
    const btn = actionButton(
      `${label} (${counts[val] ?? 0})`,
      `filter-chip${active ? " active" : ""}`,
      () => onStateChange({ statusFilter: val, page: 1 }),
    );
    btn.setAttribute("aria-pressed", String(active));
    statusGroup.appendChild(btn);
  }
  pop.appendChild(statusGroup);

  pop.appendChild(el("p", "flyout-heading", "Location and role"));
  const locGroup = el("div", "chip-group");
  for (const [val, label] of [
    ["all", "All"],
    ["live", "Active now"],
    ["parked", "Parked"],
    ["ci", "CI enabled"],
  ]) {
    const active = state.locationFilter === val;
    const btn = actionButton(label, `filter-chip${active ? " active" : ""}`, () =>
      onStateChange({ locationFilter: val, page: 1 }),
    );
    btn.setAttribute("aria-pressed", String(active));
    locGroup.appendChild(btn);
  }
  pop.appendChild(locGroup);

  pop.appendChild(el("p", "flyout-heading", "Machine and readiness"));
  pop.appendChild(buildMachineChips(dashboard, state, onStateChange));

  appendDisplayToggles(pop, dashboard, state, onStateChange, includeRailToggle);

  const resetRow = el("div", "flyout-foot");
  resetRow.appendChild(
    actionButton("Reset filters", "btn quiet sm", () =>
      onStateChange({
        statusFilter: "all",
        locationFilter: "all",
        machineFilter: "all",
        search: "",
        group: true,
        page: 1,
      }),
    ),
  );
  pop.appendChild(resetRow);
  flyout.appendChild(pop);
  return flyout;
}

function buildToolbar(dashboard, state, onStateChange, filterFlyoutOpen) {
  const accounts = dashboard.accounts || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const counts = filterCounts(accounts, at);

  const bar = el("div", "view-toolbar");
  const searchWrap = el("label", "search-box");
  searchWrap.appendChild(icon("search", { size: 15, className: "search-icon" }));
  const search = el("input");
  search.type = "search";
  search.dataset.focusKey = "burn-search";
  search.setAttribute("data-focus-key", "burn-search");
  search.placeholder = "Search accounts, emails, or roles (press /)";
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
    const opt = el("option", null, label);
    opt.value = val;
    sort.appendChild(opt);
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

export function buildArrangedItems(accounts, state, at, dashboard) {
  const arranged = arrange(
    accounts,
    { order: state.sort, group: state.group, show: state.statusFilter },
    at,
  );
  const items = [];
  let currentGroup = null;
  for (const entry of arranged) {
    if (entry.group) {
      currentGroup = { ...entry.group, count: 0 };
      continue;
    }
    const visible =
      !entry.hidden &&
      matchesLocation(entry.account, state.locationFilter) &&
      matchesMachineFilter(entry.account, state.machineFilter, dashboard) &&
      matchesSearch(entry.account, state.search);
    if (visible && currentGroup) {
      currentGroup.count += 1;
    }
    items.push({
      account: entry.account,
      hidden: !visible,
      resetAt: entry.resetAt,
      groupHeading: currentGroup,
    });
  }
  return items;
}

export function buildActiveFilterPills(state, onStateChange, dashboard) {
  const statusNames = {
    usable: "Status: Usable",
    attention: "Status: Needs attention",
    spent: "Status: Spent",
    paused: "Status: Paused",
  };
  const locationNames = {
    live: "Location: Active now",
    parked: "Location: Parked",
    ci: "Location: CI enabled",
  };
  const pills = [];
  if (state.statusFilter !== "all") {
    pills.push({
      label: statusNames[state.statusFilter] || state.statusFilter,
      onClear: () => onStateChange({ statusFilter: "all", page: 1 }),
    });
  }
  if (state.locationFilter !== "all") {
    pills.push({
      label: locationNames[state.locationFilter] || state.locationFilter,
      onClear: () => onStateChange({ locationFilter: "all", page: 1 }),
    });
  }
  if (state.machineFilter && state.machineFilter !== "all") {
    pills.push({
      label: machineFilterLabel(state.machineFilter, dashboard),
      onClear: () => onStateChange({ machineFilter: "all", page: 1 }),
    });
  }
  if (state.search?.trim()) {
    pills.push({
      label: `Search: "${state.search.trim()}"`,
      onClear: () => onStateChange({ search: "", page: 1 }),
    });
  }
  if (!state.group) {
    pills.push({
      label: "Ungrouped",
      onClear: () => onStateChange({ group: true }),
    });
  }
  if (!pills.length) {
    return null;
  }
  const bar = el("div", "active-filters");
  bar.setAttribute("aria-label", "Active filters");
  for (const item of pills) {
    const btn = el("button", "active-filter-pill");
    btn.type = "button";
    btn.appendChild(el("span", null, item.label));
    btn.appendChild(icon("x", { size: 12 }));
    btn.setAttribute("aria-label", `Remove filter ${item.label}`);
    btn.addEventListener("click", item.onClear);
    bar.appendChild(btn);
  }
  bar.appendChild(
    actionButton("Reset all", "btn quiet sm", () =>
      onStateChange({
        statusFilter: "all",
        locationFilter: "all",
        machineFilter: "all",
        search: "",
        group: true,
        page: 1,
      }),
    ),
  );
  return bar;
}

function buildBurnNoticesRibbon(dashboard) {
  if (!dashboard.warnings?.length) {
    return null;
  }
  const box = el("section", "alerts-ribbon");
  box.setAttribute("aria-label", "Service notices");
  const head = el("div", "ribbon-head");
  head.appendChild(icon("info", { size: 15, className: "glyph warn" }));
  head.appendChild(el("span", "ribbon-title", `Notices \u00b7 ${dashboard.warnings.length}`));
  box.appendChild(head);
  const list = el("ul", "ribbon-list");
  for (const warning of dashboard.warnings) {
    const item = el("li", "alert-item");
    item.appendChild(el("p", "alert-text", unbroken(localStamps(warning))));
    list.appendChild(item);
  }
  box.appendChild(list);
  return box;
}

export function renderBurnView(ctx) {
  const { dashboard, sides, state, api, onStateChange, onInspect, onAddAccount, filterFlyoutOpen } =
    ctx;
  const root = el("div", "view-burn");

  const header = el("div", "view-header");
  const titleWrap = el("div", "view-titles");
  titleWrap.appendChild(el("h1", "view-title", "Burn queue"));
  titleWrap.appendChild(
    el("p", "view-subtitle", "Active machine slots and next accounts ranked by reset urgency."),
  );
  header.appendChild(titleWrap);
  root.appendChild(header);

  if (dashboard.setup) {
    const setupBar = el("div", "setup-banner");
    setupBar.appendChild(el("span", null, dashboard.setup));
    if (onAddAccount && dashboard.setup.includes("Add an account")) {
      setupBar.appendChild(actionButton("Add an account", "btn primary sm", onAddAccount));
    }
    root.appendChild(setupBar);
  }

  root.appendChild(renderFleetRail({ dashboard, sides, state, api, onInspect }));

  const alertsRibbon = buildAlertsRibbon(dashboard, api);
  if (alertsRibbon) {
    root.appendChild(alertsRibbon);
  }
  const noticesRibbon = buildBurnNoticesRibbon(dashboard);
  if (noticesRibbon) {
    root.appendChild(noticesRibbon);
  }

  root.appendChild(buildFleetSummaryBar(dashboard));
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
      api,
      onStateChange,
      onInspect,
      onAddAccount,
    }),
  );

  return root;
}
