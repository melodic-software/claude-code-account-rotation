import { actionButton, el } from "./dom.js";
import {
  barWidth,
  cellReading,
  compactNotice,
  countdown,
  credentialBlocked,
  elapsedWeekPercent,
  fiveHourShown,
  isBurnNow,
  loginExpired,
  loginOffered,
  loginSoon,
  meterTone,
  multiActiveBadge,
  paginateItems,
  percentText,
  reading,
  recommended,
  resetLine,
  resetTitle,
  resetWindowOf,
  rowStatus,
  secondsUntil,
  sentence,
  spent,
  stateChip,
  unbroken,
  uniqueName,
} from "./domain.js";
import {
  accountHolders,
  buildFleetMachineGroups,
  compactHolderLabel,
  formatHolderLabel,
  hasPeerPullForLocalSwitch,
  isOnlineHolder,
  localMachineLabel,
  sharedHoldersTooltip,
} from "./fleet-domain.js";
import { icon } from "./icons.js";
import { buildMatrixHeaderGroups, buildMatrixRowGroups } from "./matrix-cells.js";
import { ciRoleBadges, ciSummary, meterTicks, rowNotices } from "./roles.js";
import { VIEW_PAGE_SIZES } from "./store.js";

function statusGlyph(tone, burnNow, isPaused) {
  if (tone === "crit") {
    return icon("alertCircle", {
      size: 15,
      className: "glyph crit",
      title: "Critical issue",
      label: "Critical issue",
    });
  }
  if (tone === "warn" || tone === "high") {
    return icon("alertTriangle", {
      size: 15,
      className: `glyph ${tone}`,
      title: "Needs attention",
      label: "Needs attention",
    });
  }
  if (burnNow) {
    return icon("flame", {
      size: 15,
      className: "glyph burn",
      title: "Burn now: expiring headroom",
      label: "Burn now",
    });
  }
  if (isPaused) {
    return icon("pause", {
      size: 14,
      className: "glyph paused",
      title: "Paused",
      label: "Paused",
    });
  }
  const dot = el("span", `dot ${tone || "ok"}`);
  dot.setAttribute("role", "img");
  dot.setAttribute("aria-label", tone === "ok" ? "Usable" : "Status");
  return dot;
}

function buildBurnBar(limit, at, ticks, showPaceTick) {
  const track = el("div", "bar");
  const summaryParts = [`${limit.label}: ${reading(limit)}`];
  const reset = resetLine(limit, at);
  if (reset) {
    summaryParts.push(reset);
  }
  const pace =
    showPaceTick && limit.kind === "weekly_all" ? elapsedWeekPercent(limit.resetsAt, at) : null;
  if (pace !== null) {
    summaryParts.push(`elapsed week pace ${percentText(pace)}`);
  }
  if ((ticks || []).length) {
    summaryParts.push(`CI alert at ${ticks.map(percentText).join(", ")}`);
  }
  const summary = summaryParts.join(" \u00b7 ");
  track.title = summary;
  track.setAttribute("role", "meter");
  track.setAttribute("aria-label", summary);
  track.setAttribute("aria-valuemin", "0");
  track.setAttribute("aria-valuemax", "100");
  if (limit.known && !limit.windowReset && limit.percent !== null) {
    track.setAttribute("aria-valuenow", String(Math.round(limit.percent)));
  }

  const width = barWidth(limit);
  const fill = el("i", meterTone(limit));
  fill.style.width = `${width}%`;
  if (width > 0) {
    fill.dataset.nonzero = "";
  }
  track.appendChild(fill);
  if (pace !== null) {
    const marker = el("b", "pace-tick");
    marker.style.left = `${pace}%`;
    track.appendChild(marker);
  }
  for (const percent of ticks || []) {
    const tick = el("b", "tick");
    tick.style.left = `${percent}%`;
    track.appendChild(tick);
  }
  return track;
}

function computeRowTone(account, say, alerted, at, dashboard) {
  let tone = say.kind === "ok" && loginSoon(account, at) ? "warn" : say.kind;
  if (tone === "ok" && alerted) {
    tone = alerted.level === "critical" ? "crit" : "warn";
  }
  if (account.standing === "usable" && credentialBlocked(account, at, dashboard) && tone === "ok") {
    tone = "warn";
  }
  return tone;
}

function collectMachineNames(dashboard, holders) {
  const names = [localMachineLabel(dashboard)];
  for (const peer of dashboard?.remotePeers || []) {
    if (peer.label) {
      names.push(peer.label);
    }
  }
  for (const holder of holders || []) {
    if (holder.machineLabel) {
      names.push(holder.machineLabel);
    }
  }
  return names;
}

function appendMobileHolderBadges(badgeRow, account, dashboard, state) {
  if (!(state.showHolder ?? true)) {
    return;
  }
  const allHolders = accountHolders(account, dashboard);
  const visible =
    (state.showRemoteHolders ?? true) ? allHolders : allHolders.filter((holder) => holder.isLocal);
  if (!visible.length) {
    return;
  }
  const machineNames = collectMachineNames(dashboard, allHolders);
  const sharedTip = sharedHoldersTooltip(allHolders);
  const mobileWrap = el("span", "mobile-holder-badges");
  for (const holder of visible) {
    const baseCls = holder.isLocal
      ? "badge live mobile-holder"
      : `badge holder-remote mobile-holder${holder.online ? "" : " offline"}`;
    const cls = sharedTip ? `${baseCls} shared` : baseCls;
    const pill = mobileWrap.appendChild(el("span", cls, compactHolderLabel(holder, machineNames)));
    pill.title = sharedTip || formatHolderLabel(holder);
  }
  badgeRow.appendChild(mobileWrap);
}

function appendStatusBadges(badgeRow, account, at, dashboard) {
  if (hasPeerPullForLocalSwitch(account)) {
    const pullPill = badgeRow.appendChild(
      el("span", "badge peer-pull", `Available via ${account.peerPullAvailableFrom}`),
    );
    pullPill.title = `Switching a local lane pulls a spare parked login from ${account.peerPullAvailableFrom}`;
  }
  if (account.roster?.paused) {
    badgeRow.appendChild(el("span", "badge paused", "Paused"));
  }
  const chip = stateChip(account, at, dashboard);
  if (chip && !["live", "ready", "paused"].includes(chip)) {
    const label = chip.charAt(0).toUpperCase() + chip.slice(1);
    badgeRow.appendChild(el("span", `badge ${chip.replace(/ /g, "-")}`, label));
  }
  if (!account.roster) {
    badgeRow.appendChild(el("span", "badge off-roster", "Not on roster"));
  }
}

function appendRowFixAction(badgeRow, account, at, api, dashboard) {
  const roster = account.roster;
  if (roster && !account.isLive && loginOffered(account, at, dashboard)) {
    badgeRow.appendChild(
      actionButton(
        account.hasCredentials ? "Sign in again" : "Sign in",
        "btn secondary fix row-inline-fix",
        (event) => {
          event.stopPropagation();
          api.startLogin(account.email);
        },
      ),
    );
    return;
  }
  if (roster && account.loggedOutOn) {
    badgeRow.appendChild(
      actionButton("Sign in again", "btn secondary fix row-inline-fix", (event) => {
        event.stopPropagation();
        api.loginFromSide(account.loggedOutOn, account.email);
      }),
    );
    return;
  }
  if (!roster && account.isLive) {
    badgeRow.appendChild(
      actionButton("Adopt", "btn secondary row-inline-fix", (event) => {
        event.stopPropagation();
        api.adopt(account.email);
      }),
    );
  }
}

function buildRowBadges(options) {
  const { account, accounts, dashboard, at, state, api, isNext, burnNow } = options;
  const badgeRow = el("span", "account-badges");
  if (isNext) {
    badgeRow.appendChild(el("span", "badge next", "Next up"));
  }
  if (burnNow && !isNext) {
    badgeRow.appendChild(el("span", "badge burn-now", "Burn now"));
  }
  const allHolders = accountHolders(account, dashboard);
  const onlineHolders = allHolders.filter((holder) => isOnlineHolder(holder, dashboard));
  const multi = multiActiveBadge(account);
  if (multi || onlineHolders.length >= 2) {
    const count = Math.max(2, onlineHolders.length);
    const pill = badgeRow.appendChild(
      el("span", "badge multi-active", multi ? multi.text : `${count}x active`),
    );
    pill.title = multi?.title || sharedHoldersTooltip(onlineHolders);
  }
  appendMobileHolderBadges(badgeRow, account, dashboard, state);
  appendStatusBadges(badgeRow, account, at, dashboard);
  appendRowFixAction(badgeRow, account, at, api, dashboard);
  if (state.showRoles) {
    const ciBadges = ciRoleBadges(account.roster, at, accounts, account.email);
    const ciChip = ciSummary(account.roster, ciBadges);
    if (ciChip) {
      const pill = badgeRow.appendChild(el("span", `badge ci ${ciChip.kind}`, ciChip.text));
      pill.title = ciChip.title;
    }
  }
  return badgeRow;
}

function resolveRowSubline(options) {
  const { account, label, brief, notices, alerted, at } = options;
  if (brief.text) {
    return { text: brief.text, kind: brief.kind };
  }
  if (notices.length) {
    const kind = account.cliLoggedOut || loginExpired(account, at) ? "crit" : "warn";
    return { text: compactNotice(notices[0]), kind };
  }
  if (alerted) {
    return {
      text: `Past ${alerted.window} alert \u00b7 ${percentText(alerted.threshold)}`,
      kind: alerted.level === "critical" ? "crit" : "warn",
    };
  }
  if (account.browserProfileWarning) {
    return { text: account.browserProfileWarning, kind: "warn" };
  }
  if (label !== account.email) {
    return { text: account.email, kind: "muted" };
  }
  if (account.roster?.notes) {
    return { text: account.roster.notes, kind: "muted" };
  }
  return null;
}

function buildWeeklyCell(account, dashboard, at, showPaceTick) {
  const weekly = account.usage.limits.find((limit) => limit.kind === "weekly_all");
  const weeklyCell = el("div", "cell cell-7d");
  weeklyCell.setAttribute("role", "cell");
  const weeklyRead = cellReading(weekly);
  const weeklyWrap = el("div", "pace-wrap");
  if (!weeklyRead.muted || weekly?.windowReset) {
    weeklyWrap.appendChild(
      buildBurnBar(weekly, at, meterTicks(account, dashboard.alertThresholds), showPaceTick),
    );
  }
  const weeklyPct = weeklyWrap.appendChild(
    el("span", `pct ${weeklyRead.muted ? "muted" : meterTone(weekly)}`, weeklyRead.text),
  );
  if (weekly?.resetsAt) {
    const rLine = resetLine(weekly, at);
    weeklyPct.title = [weeklyRead.title, rLine, resetTitle(weekly.resetsAt)]
      .filter(Boolean)
      .join("\n");
  }
  weeklyCell.appendChild(weeklyWrap);
  return weeklyCell;
}

function buildSessionCell(account) {
  const session = account.usage.limits.find((limit) => limit.kind === "session");
  const h5Cell = el("div", "cell cell-5h");
  h5Cell.setAttribute("role", "cell");
  const h5Read = cellReading(session);
  const h5Pct = h5Cell.appendChild(
    el("span", `pct ${h5Read.muted ? "muted" : meterTone(session)}`, h5Read.text),
  );
  if (h5Read.title) {
    h5Pct.title = h5Read.title;
  }
  return h5Cell;
}

function buildResetCell(options) {
  const { item, sort, account, label, at, onInspect } = options;
  const resetCellEl = el("div", "cell cell-reset");
  resetCellEl.setAttribute("role", "cell");
  const resetWindow = resetWindowOf(sort, account);
  if (item.resetAt && Date.parse(item.resetAt) > at) {
    const when = resetCellEl.appendChild(
      el("span", "reset-when", unbroken(countdown(secondsUntil(item.resetAt, at)))),
    );
    when.title = `${resetWindow} reset, ${resetTitle(item.resetAt)}`;
  } else {
    const none = resetCellEl.appendChild(el("span", "reset-when muted", "\u2013"));
    none.title = "No reset scheduled";
  }
  const assignBtn = actionButton("Assign", "btn secondary sm row-mobile-assign", (event) => {
    event.stopPropagation();
    onInspect(account.email, { focusLanes: true });
  });
  assignBtn.setAttribute("aria-label", `Assign lanes for ${label}`);
  resetCellEl.appendChild(assignBtn);
  return resetCellEl;
}

function buildRowActionsCell(ctx) {
  const { item, groups, dashboard, accounts, api, onInspect } = ctx;
  const account = item.account;
  const actCell = el("div", "cell cell-actions");
  actCell.setAttribute("role", "cell");
  actCell.appendChild(
    buildMatrixRowGroups({
      account,
      groups,
      dashboard,
      accounts,
      api,
      onInspect,
    }),
  );

  const inspectBtn = el("button", "btn quiet icon-btn");
  inspectBtn.type = "button";
  inspectBtn.setAttribute("aria-label", `Inspect ${uniqueName(account, accounts)}`);
  inspectBtn.title = "Account details and actions";
  inspectBtn.appendChild(icon("chevronRight", { size: 15 }));
  inspectBtn.addEventListener("click", (event) => {
    event.stopPropagation();
    onInspect(account.email);
  });
  actCell.appendChild(inspectBtn);
  return actCell;
}

function buildAccountRow(ctx) {
  const { item, dashboard, sides, accounts, at, state, api, nextEmail, show5h, onInspect } = ctx;
  const account = item.account;
  const paused = Boolean(account.roster?.paused);
  const say = sentence(account, at, dashboard);
  const brief = rowStatus(account, at, dashboard);
  const burnNow = isBurnNow(account, at, sides, dashboard);
  const isNext = account.email === nextEmail;
  const notices = rowNotices(account, dashboard, at, accounts).filter(
    (text) => text !== brief.text && text !== say.text,
  );
  const alerted = (dashboard.alerts || []).find((alert) => alert.account === account.email);
  const tone = computeRowTone(account, say, alerted, at, dashboard);
  const hasAttention =
    tone === "crit" ||
    tone === "warn" ||
    burnNow ||
    Boolean(account.cliLoggedOut) ||
    loginExpired(account, at);

  const rowClasses = [
    "ledger-row",
    account.isLive && !account.cliLoggedOut ? "is-live" : "",
    isNext ? "is-next" : "",
    burnNow ? "is-burn-now" : "",
    hasAttention ? "is-attention" : "",
    spent(account) ? "is-spent" : "",
    paused ? "is-paused" : "",
    state.inspector === account.email ? "is-selected" : "",
  ]
    .filter(Boolean)
    .join(" ");

  const rowEl = el("div", rowClasses);
  rowEl.setAttribute("role", "row");
  rowEl.dataset.email = account.email;

  const slotCell = el("div", "cell cell-slot");
  slotCell.setAttribute("role", "cell");
  slotCell.appendChild(statusGlyph(tone, burnNow, paused));
  rowEl.appendChild(slotCell);

  const idCell = el("div", "cell cell-account");
  idCell.setAttribute("role", "cell");
  const nameRow = el("div", "account-name-row");
  const label = uniqueName(account, accounts);
  const openBtn = el("button", "account-open-btn");
  openBtn.type = "button";
  openBtn.title = `Inspect ${label}`;
  openBtn.appendChild(el("span", "account-name", label));
  openBtn.addEventListener("click", () => onInspect(account.email));
  nameRow.appendChild(openBtn);
  const badgeRow = buildRowBadges({
    account,
    accounts,
    dashboard,
    at,
    state,
    api,
    isNext,
    burnNow,
  });
  if (badgeRow.children.length) {
    nameRow.appendChild(badgeRow);
  }
  idCell.appendChild(nameRow);

  const subline = resolveRowSubline({ account, label, brief, notices, alerted, at });
  if (subline) {
    const sub = idCell.appendChild(el("p", `account-sub ${subline.kind}`, unbroken(subline.text)));
    sub.title = notices.length ? notices.join(" \u00b7 ") : account.email;
  }
  rowEl.appendChild(idCell);

  rowEl.appendChild(buildWeeklyCell(account, dashboard, at, state.showPaceTick));
  if (show5h) {
    rowEl.appendChild(buildSessionCell(account));
  }
  rowEl.appendChild(buildResetCell({ item, sort: state.sort, account, label, at, onInspect }));
  rowEl.appendChild(buildRowActionsCell(ctx));

  rowEl.addEventListener("click", (event) => {
    if (event.target.closest("button, a, input, select")) {
      return;
    }
    onInspect(account.email);
  });

  return rowEl;
}

function buildPager(paged, state, onStateChange) {
  const bar = el("div", "ledger-pager");
  const info = el(
    "span",
    "pager-info",
    paged.totalItems ? `Showing ${paged.start}-${paged.end} of ${paged.totalItems}` : "No accounts",
  );
  bar.appendChild(info);

  const sizeWrap = el("div", "pager-sizes");
  sizeWrap.setAttribute("role", "group");
  sizeWrap.setAttribute("aria-label", "Rows per page");
  sizeWrap.appendChild(el("span", "pager-label", "Rows"));
  for (const size of VIEW_PAGE_SIZES) {
    const label = size === "all" ? "All" : String(size);
    const active = state.pageSize === size;
    const btn = actionButton(label, `pager-pill${active ? " active" : ""}`, () =>
      onStateChange({ pageSize: size, page: 1 }),
    );
    btn.setAttribute("aria-pressed", String(active));
    sizeWrap.appendChild(btn);
  }
  bar.appendChild(sizeWrap);

  if (paged.totalPages > 1) {
    const nav = el("div", "pager-nav");
    const prev = el("button", "btn quiet sm");
    prev.type = "button";
    prev.disabled = paged.page <= 1;
    prev.setAttribute("aria-label", "Previous page");
    prev.appendChild(icon("chevronLeft", { size: 14 }));
    prev.appendChild(el("span", null, "Prev"));
    prev.addEventListener("click", () => onStateChange({ page: Math.max(1, paged.page - 1) }));

    const pageText = el("span", "pager-page", `Page ${paged.page} of ${paged.totalPages}`);

    const next = el("button", "btn quiet sm");
    next.type = "button";
    next.disabled = paged.page >= paged.totalPages;
    next.setAttribute("aria-label", "Next page");
    next.appendChild(el("span", null, "Next"));
    next.appendChild(icon("chevronRight", { size: 14 }));
    next.addEventListener("click", () =>
      onStateChange({ page: Math.min(paged.totalPages, paged.page + 1) }),
    );

    nav.appendChild(prev);
    nav.appendChild(pageText);
    nav.appendChild(next);
    bar.appendChild(nav);
  }
  return bar;
}

function buildLedgerHeader(show5h, sort, groups) {
  const header = el("div", "ledger-head");
  header.setAttribute("role", "row");
  function col(className, label, options) {
    const cell = el("span", className);
    cell.setAttribute("role", "columnheader");
    if (options?.visuallyHidden) {
      cell.appendChild(el("span", "visually-hidden", label));
    } else if (options?.mobileLabel) {
      cell.appendChild(el("span", "head-desktop", label));
      cell.appendChild(el("span", "head-mobile", options.mobileLabel));
    } else {
      cell.textContent = label;
    }
    return cell;
  }
  header.appendChild(col("col-slot", "Status", { visuallyHidden: true }));
  header.appendChild(col("col-acct", "Account"));
  header.appendChild(col("col-7d", "7-day pace", { mobileLabel: "7d" }));
  if (show5h) {
    header.appendChild(col("col-5h", "5-hour"));
  }
  const resetHeading =
    sort === "reset5" ? "5-hour reset" : sort === "reset7" ? "7-day reset" : "Next reset";
  header.appendChild(col("col-reset", resetHeading, { mobileLabel: "Lanes" }));

  const actCol = el("div", "col-act");
  actCol.setAttribute("role", "columnheader");
  actCol.setAttribute(
    "aria-label",
    `Switch targets: ${groups.map((group) => group.machineLabel).join(", ")}`,
  );
  actCol.appendChild(buildMatrixHeaderGroups(groups));
  actCol.appendChild(el("span", "matrix-head-spacer"));
  header.appendChild(actCol);
  return header;
}

function buildGroupHeader(heading) {
  const gh = el("div", `ledger-group ${heading.key}`);
  gh.setAttribute("role", "row");
  const cell = el("div");
  cell.setAttribute("role", "cell");
  cell.appendChild(el("span", "g-label", heading.label));
  cell.appendChild(el("span", "g-count", ` \u00b7 ${heading.count}`));
  if (heading.meaning) {
    cell.appendChild(el("span", "g-meaning", ` \u00b7 ${heading.meaning}`));
  }
  gh.appendChild(cell);
  return gh;
}

function buildLedgerBody(ctx) {
  const {
    paged,
    accounts,
    dashboard,
    sides,
    groups,
    state,
    api,
    show5h,
    at,
    onStateChange,
    onInspect,
    onAddAccount,
  } = ctx;
  const body = el("div", "ledger-body");
  body.setAttribute("role", "rowgroup");
  if (!paged.slice.length) {
    const empty = el("div", "ledger-empty");
    empty.setAttribute("role", "row");
    const msgCell = el("div");
    msgCell.setAttribute("role", "cell");
    if (accounts.length) {
      msgCell.appendChild(el("p", null, "No accounts match the active filters."));
      empty.appendChild(msgCell);
      const resetCell = el("div");
      resetCell.setAttribute("role", "cell");
      resetCell.appendChild(
        actionButton("Reset filters", "btn secondary sm", () =>
          onStateChange({
            statusFilter: "all",
            locationFilter: "all",
            machineFilter: "all",
            search: "",
            page: 1,
          }),
        ),
      );
      empty.appendChild(resetCell);
    } else {
      msgCell.appendChild(
        el(
          "p",
          null,
          "No accounts on the roster yet. Add an account to start tracking quota and switching.",
        ),
      );
      empty.appendChild(msgCell);
      if (onAddAccount) {
        const ctaCell = el("div");
        ctaCell.setAttribute("role", "cell");
        ctaCell.appendChild(actionButton("Add an account", "btn primary sm", onAddAccount));
        empty.appendChild(ctaCell);
      }
    }
    body.appendChild(empty);
    return body;
  }
  const next = recommended(
    accounts,
    (candidate) => candidate.canSwitchHere || (candidate.offeredTo || []).length > 0,
    at,
  );
  const nextEmail = next ? next.email : null;
  let lastGroup = null;
  for (const item of paged.slice) {
    if (state.group && item.groupHeading && item.groupHeading.key !== lastGroup) {
      body.appendChild(buildGroupHeader(item.groupHeading));
      lastGroup = item.groupHeading.key;
    }
    body.appendChild(
      buildAccountRow({
        item,
        groups,
        dashboard,
        sides: sides || [],
        accounts,
        at,
        state,
        api,
        nextEmail,
        show5h,
        onInspect,
      }),
    );
  }
  return body;
}

function buildPaceLegend(state, dashboard, accounts) {
  const hasPace = Boolean(state.showPaceTick);
  const hasAlertTicks =
    (dashboard.alertThresholds || []).length > 0 &&
    accounts.some((account) => Boolean(account.roster?.backsCiRole));
  if (!hasPace && !hasAlertTicks) {
    return null;
  }
  const legend = el("div", "pace-legend");
  if (hasPace) {
    const item = el("span", "legend-item");
    item.appendChild(el("span", "legend-swatch pace"));
    item.appendChild(el("span", null, "Elapsed week pace"));
    legend.appendChild(item);
  }
  if (hasAlertTicks) {
    const item = el("span", "legend-item");
    item.appendChild(el("span", "legend-swatch alert"));
    item.appendChild(
      el(
        "span",
        null,
        `CI alert thresholds (${dashboard.alertThresholds.map(percentText).join(", ")})`,
      ),
    );
    legend.appendChild(item);
  }
  return legend;
}

export function renderLedgerGrid(options) {
  const { items, dashboard, sides, state, api, onStateChange, onInspect, onAddAccount } = options;
  const accounts = dashboard.accounts || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const show5h = fiveHourShown(accounts);
  const groups = buildFleetMachineGroups(dashboard, sides).filter(
    (group) => group.lanes.length > 0,
  );
  const totalLanes = groups.reduce((sum, group) => sum + group.lanes.length, 0);
  const matrixScroll = totalLanes >= 5 || groups.length >= 3;

  const wrapper = el("div", `ledger-shell${show5h ? "" : " no-5h"}`);
  wrapper.dataset.segCols = String(totalLanes);
  wrapper.dataset.machineGroups = String(groups.length);
  wrapper.setAttribute("data-seg-cols", String(totalLanes));
  if (matrixScroll) {
    wrapper.dataset.matrixScroll = "true";
    wrapper.setAttribute("data-matrix-scroll", "true");
    const hint = el("div", "ledger-scroll-hint", "Scroll right \u2192 to reach all peers");
    hint.setAttribute("aria-hidden", "true");
    wrapper.appendChild(hint);
  }

  const visibleAccounts = (items || []).filter((item) => item.account && !item.hidden);
  const paged = paginateItems(visibleAccounts, state.page, state.pageSize);

  const table = el("div", "ledger-grid");
  table.setAttribute("role", "table");
  table.setAttribute("aria-label", "Accounts ledger");
  table.appendChild(buildLedgerHeader(show5h, state.sort, groups));
  table.appendChild(
    buildLedgerBody({
      paged,
      accounts,
      dashboard,
      sides,
      groups,
      state,
      api,
      show5h,
      at,
      onStateChange,
      onInspect,
      onAddAccount,
    }),
  );

  const scrollWrap = el("div", "ledger-scroll-wrap");
  scrollWrap.appendChild(table);
  wrapper.appendChild(scrollWrap);
  const legend = buildPaceLegend(state, dashboard, accounts);
  if (legend) {
    wrapper.appendChild(legend);
  }
  wrapper.appendChild(buildPager(paged, state, onStateChange));
  return wrapper;
}
