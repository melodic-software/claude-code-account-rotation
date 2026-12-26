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
import {
  buildActiveFilterPills,
  buildArrangedItems,
  buildFiltersFlyout,
  buildSearchBox,
} from "../ledger-filters.js";
import { renderLedgerGrid } from "../ledger-grid.js";
import { renderActionableNotices } from "../notices.js";
import { filterCounts } from "../roles.js";
import { buildSwitchPromptsSection } from "../ui/switch-prompts.js";
import { buildUsageAlertsSection } from "../ui/usage-alerts.js";

const expandedNoticeIds = new Set();
const weeklyLeftFormatter = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 });
const SINGULAR_EPSILON = 0.05;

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
    const formatted = weeklyLeftFormatter.format(summary.weeklyLeft);
    const unit =
      Math.abs(summary.weeklyLeft - 1) < SINGULAR_EPSILON
        ? "account of 7-day quota left"
        : "accounts of 7-day quota left";
    addFigure(formatted, unit);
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
    const prefix = `Figures as of ${stamp} \u00b7 `;
    const asOfLine = el("span", "figures-asof", unbroken(`${prefix}${ago(taken, at)}`));
    asOfLine.dataset.liveAgo = taken;
    asOfLine.dataset.liveAgoPrefix = prefix;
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

function buildToolbar(dashboard, state, policy, onStateChange, filterFlyoutOpen) {
  const accounts = dashboard.accounts || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const counts = filterCounts(accounts, at, dashboard, policy);

  const bar = el("div", "view-toolbar");
  bar.appendChild(
    buildSearchBox(state, onStateChange, {
      focusKey: "burn-search",
      placeholder: "Search accounts, emails, or roles (/)",
      label: "Search accounts",
    }),
  );

  const controls = el("div", "toolbar-controls");

  const sortLabel = el("label", "inline-select");
  sortLabel.appendChild(el("span", "select-prefix", "Sort"));
  const sort = el("select");
  sort.setAttribute("data-focus-key", "burn-sort");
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

  root.appendChild(renderFleetStrip({ dashboard, sides, state, policy, api, onInspect }));

  const switchPromptsRibbon = buildSwitchPromptsSection({ dashboard, sides, policy, api });
  if (switchPromptsRibbon) {
    root.appendChild(switchPromptsRibbon);
  }

  const alertsRibbon = buildUsageAlertsSection({ variant: "ribbon", dashboard, api, policy });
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

  root.appendChild(buildToolbar(dashboard, state, policy, onStateChange, filterFlyoutOpen));
  const activePills = buildActiveFilterPills(state, onStateChange, dashboard);
  if (activePills) {
    root.appendChild(activePills);
  }

  const accounts = dashboard.accounts || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const items = buildArrangedItems(accounts, state, at, dashboard, policy);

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
