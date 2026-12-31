import { actionButton, appendFilterChips, el } from "./dom.js";
import { matchesLocation, matchesSearch } from "./domain.js";
import { machineFilterLabel, matchesMachineFilter, peerMachineId } from "./fleet-domain.js";
import { icon } from "./icons.js";
import { arrange } from "./roles.js";
import { FILTER_RESET, MACHINE_FILTER_BUILTINS } from "./store.js";

const MACHINE_DROPDOWN_PEER_THRESHOLD = 4;
const SEARCH_DEBOUNCE_MS = 120;
let flyoutSeq = 0;

export function resolveEffectiveMachineFilter(machineFilter, dashboard) {
  const filter = String(machineFilter || "all").trim();
  if (!filter || filter === "all") {
    return "all";
  }
  if (MACHINE_FILTER_BUILTINS.includes(filter)) {
    return filter;
  }
  const peers = Array.isArray(dashboard?.remotePeers) ? dashboard.remotePeers : [];
  const needle = filter.toLowerCase();
  const exists = peers.some((peer) => peerMachineId(peer).toLowerCase() === needle);
  return exists ? filter : "all";
}

function activeFilterCount(state, dashboard) {
  let count = 0;
  if (state.statusFilter !== "all") {
    count += 1;
  }
  if (state.locationFilter !== "all") {
    count += 1;
  }
  const machine = dashboard
    ? resolveEffectiveMachineFilter(state.machineFilter, dashboard)
    : state.machineFilter || "all";
  if (machine && machine !== "all") {
    count += 1;
  }
  if (!state.group) {
    count += 1;
  }
  return count;
}

function baseMachineChoices(hasRemotePeers) {
  const choices = [["all", "All"]];
  if (hasRemotePeers) {
    choices.push(["local", "This machine"]);
  }
  choices.push(["ready-here", "Ready here"], ["needs-login-here", "Needs login here"]);
  return choices;
}

export function buildSearchBox(state, onStateChange, { focusKey, placeholder, label }) {
  const box = el("label", "search-box");
  box.appendChild(icon("search", { size: 14, className: "search-icon" }));
  const search = el("input");
  search.type = "search";
  search.setAttribute("data-focus-key", focusKey);
  search.placeholder = placeholder;
  search.setAttribute("aria-label", label);
  search.value = state.search || "";
  /** @type {ReturnType<typeof setTimeout> | null} */
  let timer = null;
  search.addEventListener("input", () => {
    const value = search.value;
    clearTimeout(timer ?? undefined);
    timer = setTimeout(() => {
      if (typeof document === "undefined") {
        return;
      }
      onStateChange({ search: value, page: 1 });
    }, SEARCH_DEBOUNCE_MS);
  });
  box.appendChild(search);
  return box;
}

export function buildMachineFilterControl(dashboard, state, onStateChange) {
  const peers = Array.isArray(dashboard?.remotePeers) ? dashboard.remotePeers : [];
  const current = resolveEffectiveMachineFilter(state.machineFilter, dashboard);
  const baseChoices = baseMachineChoices(peers.length > 0);

  if (peers.length >= MACHINE_DROPDOWN_PEER_THRESHOLD) {
    const label = el("label", "inline-select machine-filter-dropdown");
    label.appendChild(el("span", "select-prefix", "Machine"));
    const select = el("select", "machine-filter-select");
    select.setAttribute("data-focus-key", "machine-filter-select");
    select.setAttribute("aria-label", "Filter by machine or readiness");
    for (const [val, text] of baseChoices) {
      const opt = el("option", null, text);
      opt.value = val;
      select.appendChild(opt);
    }
    const peerGroup = el("optgroup");
    peerGroup.label = "Paired machines";
    for (const peer of peers) {
      const mId = peerMachineId(peer);
      const opt = el("option", null, peer.label || mId);
      opt.value = mId;
      peerGroup.appendChild(opt);
    }
    select.appendChild(peerGroup);
    select.value = current;
    select.addEventListener("change", () =>
      onStateChange({ machineFilter: select.value, page: 1 }),
    );
    label.appendChild(select);
    return label;
  }

  const choices = baseChoices.slice();
  for (const peer of peers) {
    const mId = peerMachineId(peer);
    choices.push([mId, peer.label || mId]);
  }
  return appendFilterChips(el("div", "chip-group"), choices, current, (machineFilter) =>
    onStateChange({ machineFilter, page: 1 }),
  );
}

export function buildStatusChips(state, counts, onStateChange) {
  /** @type {[string, string][]} */
  const statuses = [
    ["all", "All"],
    ["usable", "Usable"],
    ["attention", "Needs attention"],
    ["spent", "Spent"],
    ["paused", "Paused"],
  ];
  const choices = statuses.map(([value, label]) => [value, `${label} (${counts[value] ?? 0})`]);
  return appendFilterChips(el("div", "chip-group"), choices, state.statusFilter, (statusFilter) =>
    onStateChange({ statusFilter, page: 1 }),
  );
}

function appendDisplayToggles(options) {
  const { pop, dashboard, state, onStateChange, includeRailToggle, headingId } = options;
  const heading = el("p", "flyout-heading", "Display options");
  heading.id = headingId;
  pop.appendChild(heading);
  const group = el("div", "flyout-toggle-group");
  group.setAttribute("role", "group");
  group.setAttribute("aria-labelledby", headingId);
  const hasPeers = (dashboard?.remotePeers || []).length > 0;
  /** @type {[string, string, string][]} */
  const toggles = [
    ["group", "Group by standing", ""],
    ["showHolder", "Show holder badges", "mobile-only-toggle"],
    ["showRoles", "Show CI role pills", ""],
    ["showPaceTick", "Show elapsed-week pace tick", ""],
  ];
  if (hasPeers) {
    toggles.splice(2, 0, [
      "showRemoteHolders",
      "Show remote machine holders",
      "mobile-only-toggle",
    ]);
    if (includeRailToggle) {
      toggles.push(["showRemotePeersInRail", "Show remote peers in strip", ""]);
    }
  }
  for (const [key, label, extraClass] of toggles) {
    const row = el("label", extraClass ? `check-row ${extraClass}` : "check-row");
    const box = el("input");
    box.type = "checkbox";
    box.checked = Boolean(state[key]);
    box.addEventListener("change", () => onStateChange({ [key]: box.checked }));
    row.appendChild(box);
    row.appendChild(el("span", null, label));
    group.appendChild(row);
  }
  pop.appendChild(group);
}

export function buildFiltersFlyout(options) {
  const { dashboard, state, onStateChange, filterFlyoutOpen, counts, includeRailToggle } = options;
  flyoutSeq += 1;
  const seq = flyoutSeq;
  const flyout = el("details", "filter-flyout");
  flyout.open = Boolean(filterFlyoutOpen);
  const summary = el("summary", "btn secondary sm");
  summary.appendChild(icon("filter", { size: 14 }));
  summary.appendChild(el("span", null, "Filters"));
  const badgeCount = activeFilterCount(state, dashboard);
  if (badgeCount > 0) {
    summary.appendChild(el("span", "pill-count", String(badgeCount)));
  }
  flyout.appendChild(summary);

  const pop = el("div", "flyout-popover");
  const statusHeading = el("p", "flyout-heading", "Status");
  statusHeading.id = `flyout-status-${seq}`;
  pop.appendChild(statusHeading);
  const statusGroup = buildStatusChips(state, counts, onStateChange);
  statusGroup.setAttribute("role", "group");
  statusGroup.setAttribute("aria-labelledby", statusHeading.id);
  pop.appendChild(statusGroup);

  const locHeading = el("p", "flyout-heading", "Location and role");
  locHeading.id = `flyout-loc-${seq}`;
  pop.appendChild(locHeading);
  const locations = [
    ["all", "All"],
    ["live", "Active now"],
    ["parked", "Parked"],
    ["ci", "CI enabled"],
  ];
  const locGroup = appendFilterChips(
    el("div", "chip-group"),
    locations,
    state.locationFilter,
    (locationFilter) => onStateChange({ locationFilter, page: 1 }),
  );
  locGroup.setAttribute("role", "group");
  locGroup.setAttribute("aria-labelledby", locHeading.id);
  pop.appendChild(locGroup);

  const machineHeading = el("p", "flyout-heading", "Machine and readiness");
  machineHeading.id = `flyout-machine-${seq}`;
  pop.appendChild(machineHeading);
  const machineCtrl = buildMachineFilterControl(dashboard, state, onStateChange);
  machineCtrl.setAttribute("role", "group");
  machineCtrl.setAttribute("aria-labelledby", machineHeading.id);
  pop.appendChild(machineCtrl);

  appendDisplayToggles({
    pop,
    dashboard,
    state,
    onStateChange,
    includeRailToggle,
    headingId: `flyout-display-${seq}`,
  });

  const resetRow = el("div", "flyout-foot");
  resetRow.appendChild(
    actionButton("Reset filters", "btn quiet sm", () =>
      onStateChange({ ...FILTER_RESET, group: true }),
    ),
  );
  pop.appendChild(resetRow);
  flyout.appendChild(pop);
  return flyout;
}

export function buildArrangedItems(accounts, state, at, dashboard, policy) {
  const effectiveMachine = resolveEffectiveMachineFilter(state.machineFilter, dashboard);
  const arranged = arrange(
    accounts,
    { order: state.sort, group: state.group, show: state.statusFilter },
    at,
    dashboard,
    policy,
  );
  const items = [];
  /** @type {any} */
  let currentGroup = null;
  for (const entry of arranged) {
    if (entry.group) {
      currentGroup = { ...entry.group, count: 0 };
      continue;
    }
    const visible =
      !entry.hidden &&
      matchesLocation(entry.account, state.locationFilter, dashboard) &&
      matchesMachineFilter(entry.account, effectiveMachine, dashboard) &&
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
  const effectiveMachine = resolveEffectiveMachineFilter(state.machineFilter, dashboard);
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
  if (effectiveMachine && effectiveMachine !== "all") {
    pills.push({
      label: machineFilterLabel(effectiveMachine, dashboard),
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
    pills.push({ label: "Ungrouped", onClear: () => onStateChange({ group: true }) });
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
      onStateChange({ ...FILTER_RESET, group: true }),
    ),
  );
  return bar;
}
