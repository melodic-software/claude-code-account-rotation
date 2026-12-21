import { actionButton, el } from "../dom.js";
import {
  ago,
  figuresAsOf,
  fleetSummary,
  localStamps,
  multiActiveBadge,
  resetIn,
  resetTitle,
  unbroken,
  uniqueName,
} from "../domain.js";
import { accountHolders, isOnlineHolder } from "../fleet-domain.js";
import { renderFleetStrip } from "../fleet-strip.js";
import { icon } from "../icons.js";
import {
  buildActiveFilterPills,
  buildArrangedItems,
  buildFiltersFlyout,
} from "../ledger-filters.js";
import { renderLedgerGrid } from "../ledger-grid.js";
import { alertLines, alertRole, bestSpareActions, filterCounts, roleTitle } from "../roles.js";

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

function buildToolbar(dashboard, state, onStateChange, filterFlyoutOpen) {
  const accounts = dashboard.accounts || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const counts = filterCounts(accounts, at, dashboard);

  const bar = el("div", "view-toolbar");
  const searchWrap = el("label", "search-box");
  searchWrap.appendChild(icon("search", { size: 15, className: "search-icon" }));
  const search = el("input");
  search.type = "search";
  search.dataset.focusKey = "burn-search";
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

  const header = el("div", "view-header burn-header");
  const titleWrap = el("div", "view-titles");
  titleWrap.appendChild(el("h1", "view-title", "Burn queue"));
  header.appendChild(titleWrap);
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
  const noticesRibbon = buildBurnNoticesRibbon(dashboard);
  if (noticesRibbon) {
    root.appendChild(noticesRibbon);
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
      api,
      onStateChange,
      onInspect,
      onAddAccount,
    }),
  );

  return root;
}
