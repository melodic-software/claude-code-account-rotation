import { actionButton, buildMeterBar, el, iconTextButton } from "./dom.js";
import {
  accountDiagnostic,
  ago,
  cellReading,
  compactNotice,
  countdown,
  credentialBlocked,
  fiveHourShown,
  formatStaleAge,
  isBurnNow,
  loginExpired,
  loginOffered,
  loginSoon,
  MS_PER_SECOND,
  meterTone,
  multiActiveBadge,
  normalizeKey,
  paginateItems,
  percentText,
  recommended,
  resetLine,
  resetTitle,
  resetWindowOf,
  rowStatus,
  secondsUntil,
  sentence,
  spent,
  staleThresholdSeconds,
  staleTier,
  stateChip,
  unbroken,
  uniqueName,
  usageAge,
} from "./domain.js";
import {
  accountHolders,
  buildFleetMachineGroups,
  compactHolderLabel,
  formatHolderLabel,
  hasPeerPullForLocalSwitch,
  isOnlineHolder,
  localMachineLabel,
  scopeMachineGroups,
  sharedHoldersTooltip,
} from "./fleet-domain.js";
import { icon } from "./icons.js";
import { buildMatrixHeaderGroups, buildMatrixRowGroups } from "./matrix-cells.js";
import { ciRoleBadges, ciSummary, meterTicks, rowNotices } from "./roles.js";
import { FILTER_RESET, VIEW_PAGE_SIZES } from "./store.js";
import { buildMatrixLegendExplainer, buildThresholdsExplainer } from "./ui/explainer.js";
import { buildSmartRotatePayload } from "./ui/usage-alerts.js";

function statusGlyph(tone, burnNow, isPaused) {
  if (tone === "crit") {
    return icon("alertCircle", {
      size: 14,
      className: "glyph crit",
      title: "Critical issue",
      label: "Critical issue",
    });
  }
  if (tone === "warn" || tone === "high") {
    return icon("alertTriangle", {
      size: 14,
      className: `glyph ${tone}`,
      title: "Needs attention",
      label: "Needs attention",
    });
  }
  if (burnNow) {
    return icon("flame", {
      size: 14,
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

function buildCell(className) {
  const cell = el("div", className);
  cell.setAttribute("role", "cell");
  return cell;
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

function appendMobileHolderBadges(badgeRow, allHolders, dashboard, state) {
  if (!(state.showHolder ?? true)) {
    return;
  }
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

function appendCrossMachineBadges(badgeRow, allHolders, dashboard, state) {
  const selected = state?.selectedMachine;
  if (!selected || selected === "all") {
    return;
  }
  const otherOnline = allHolders.filter((holder) => {
    if (!isOnlineHolder(holder, dashboard)) {
      return false;
    }
    if (selected === "local") {
      return !holder.isLocal;
    }
    return normalizeKey(holder.machineId) !== normalizeKey(selected);
  });
  if (!otherOnline.length) {
    return;
  }
  const machineNames = collectMachineNames(dashboard, allHolders);
  const sharedTip = sharedHoldersTooltip(allHolders);
  const wrap = el("span", "cross-machine-badges");
  for (const holder of otherOnline) {
    const cls = holder.isLocal ? "badge live" : "badge holder-remote";
    const pill = wrap.appendChild(el("span", cls, compactHolderLabel(holder, machineNames)));
    pill.title = sharedTip || formatHolderLabel(holder);
  }
  badgeRow.appendChild(wrap);
}

function appendStaleAndDiagBadges(badgeRow, account, at, dashboard, policy) {
  const staleLimit = staleThresholdSeconds(policy?.staleThresholdMinutes);
  const age = usageAge(account, at);
  if (age !== null && age > staleLimit) {
    const oldestCapturedAt = new Date(at - age * MS_PER_SECOND).toISOString();
    const stalePill = badgeRow.appendChild(el("span", "badge stale-badge", formatStaleAge(age)));
    stalePill.dataset.liveAgo = oldestCapturedAt;
    stalePill.dataset.liveAgoMode = "stale";
    stalePill.title = `Last usage read ${ago(oldestCapturedAt, at)}`;
  }
  const diag = accountDiagnostic(account, dashboard, at);
  if (diag && diag.code !== "needs_login" && diag.code !== "paused") {
    const diagCls = diag.tone === "crit" ? "badge diag-crit" : "badge diag-warn";
    const diagPill = badgeRow.appendChild(el("span", diagCls, diag.label));
    diagPill.title = `${diag.hint} (${diag.code})`;
  }
  return diag;
}

function appendStatusBadges(badgeRow, account, at, dashboard, policy) {
  if (hasPeerPullForLocalSwitch(account)) {
    const pullPill = badgeRow.appendChild(
      el("span", "badge peer-pull", `Available via ${account.peerPullAvailableFrom}`),
    );
    pullPill.title = `Switching a side of this machine pulls a parked token family from ${account.peerPullAvailableFrom}`;
  }
  if (account.roster?.paused) {
    badgeRow.appendChild(el("span", "badge paused", "Paused"));
  }
  const diag = appendStaleAndDiagBadges(badgeRow, account, at, dashboard, policy);
  const chip = stateChip(account, at, dashboard);
  if (chip && !["live", "ready", "paused"].includes(chip)) {
    const label = chip.charAt(0).toUpperCase() + chip.slice(1);
    const alreadyShown = diag && diag.label.toLowerCase() === label.toLowerCase();
    if (!alreadyShown) {
      badgeRow.appendChild(el("span", `badge ${chip.replace(/ /g, "-")}`, label));
    }
  }
  if (!account.roster) {
    badgeRow.appendChild(el("span", "badge off-roster", "Not on roster"));
  }
}

function appendRowFixAction(badgeRow, account, at, api, dashboard) {
  const roster = account.roster;
  if (roster && !account.isLive && loginOffered(account, at, dashboard)) {
    const key = `login:${account.email}`;
    const btn = actionButton(
      account.hasCredentials ? "Sign in again" : "Sign in",
      "btn secondary fix row-inline-fix",
      (event) => {
        event.stopPropagation();
        api.startLogin(account.email);
      },
    );
    btn.dataset.actionKey = key;
    if (api?.isActionInFlight?.(key)) {
      btn.disabled = true;
      btn.setAttribute("aria-busy", "true");
    }
    badgeRow.appendChild(btn);
    return;
  }
  if (roster && account.loggedOutOn) {
    const key = `release:${account.loggedOutOn}`;
    const btn = actionButton("Sign in again", "btn secondary fix row-inline-fix", (event) => {
      event.stopPropagation();
      api.loginFromSide(account.loggedOutOn, account.email);
    });
    btn.dataset.actionKey = key;
    if (api?.isActionInFlight?.(key)) {
      btn.disabled = true;
      btn.setAttribute("aria-busy", "true");
    }
    badgeRow.appendChild(btn);
    return;
  }
  if (!roster && account.isLive) {
    const key = `adopt:${account.email}`;
    const btn = actionButton("Adopt", "btn secondary row-inline-fix", (event) => {
      event.stopPropagation();
      api.adopt(account.email);
    });
    btn.dataset.actionKey = key;
    if (api?.isActionInFlight?.(key)) {
      btn.disabled = true;
      btn.setAttribute("aria-busy", "true");
    }
    badgeRow.appendChild(btn);
  }
}

function buildRowBadges(options) {
  const { account, accounts, dashboard, at, state, api, isNext, burnNow, policy } = options;
  const badgeRow = el("span", "account-badges");
  if (isNext) {
    badgeRow.appendChild(el("span", "badge next", "Next up"));
  }
  if (burnNow) {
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
  appendCrossMachineBadges(badgeRow, allHolders, dashboard, state);
  appendMobileHolderBadges(badgeRow, allHolders, dashboard, state);
  appendStatusBadges(badgeRow, account, at, dashboard, policy);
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
  const weeklyCell = buildCell("cell cell-7d");
  const weeklyRead = cellReading(weekly);
  const weeklyWrap = el("div", "pace-wrap");
  if (!weeklyRead.muted || weekly?.windowReset) {
    const ticks = meterTicks(account, dashboard.alertThresholds);
    const note = ticks.length ? `CI alert at ${ticks.map(percentText).join(", ")}` : null;
    weeklyWrap.appendChild(buildMeterBar(weekly, at, { ticks, showPaceTick, note }));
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
  const h5Cell = buildCell("cell cell-5h");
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
  const resetCellEl = buildCell("cell cell-reset");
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
  assignBtn.setAttribute("aria-label", `Assign a side to ${label}`);
  resetCellEl.appendChild(assignBtn);
  return resetCellEl;
}

function buildRowActionsCell(ctx) {
  const { item, groups, dashboard, accounts, api, onInspect } = ctx;
  const account = item.account;
  const actCell = buildCell("cell cell-actions");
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
  inspectBtn.appendChild(icon("chevronRight", { size: 14 }));
  inspectBtn.addEventListener("click", (event) => {
    event.stopPropagation();
    onInspect(account.email);
  });
  actCell.appendChild(inspectBtn);
  return actCell;
}

function buildDiagLockBtn(opts) {
  const btn = el("button", opts.cls);
  btn.type = "button";
  btn.dataset.actionKey = opts.actionKey;
  btn.disabled = opts.busy || opts.locked;
  if (opts.locked) {
    btn.setAttribute("data-base-disabled", "true");
  }
  if (opts.title) {
    btn.title = opts.title;
  }
  if (opts.busy) {
    btn.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    btn.appendChild(spin);
  }
  btn.appendChild(el("span", null, opts.label));
  btn.addEventListener("click", (event) => {
    event.stopPropagation();
    opts.onClick();
  });
  return btn;
}

function buildDiagActions({ account, dashboard, at, api, onInspect }) {
  const actCol = el("div", "diag-actions");
  const refreshKey = `refresh:${account.email}`;
  const refreshLocked = Boolean(
    dashboard.refresh?.inProgress ||
      (dashboard.refresh?.lockedUntil && Date.parse(dashboard.refresh.lockedUntil) > at),
  );
  actCol.appendChild(
    buildDiagLockBtn({
      cls: "btn primary sm",
      actionKey: refreshKey,
      busy: Boolean(api?.isActionInFlight?.(refreshKey)),
      locked: refreshLocked,
      title: refreshLocked
        ? "Refresh already running or cooling down"
        : "Refresh usage for this account",
      label: "Refresh usage",
      onClick: () => api?.refreshAccount?.(account.email),
    }),
  );
  if ((account.roster?.ciRoles || []).length > 0 && typeof api?.smartRotateCi === "function") {
    const rotateKey = `ci:smart-rotate:${account.email}`;
    const roles = account.roster.ciRoles
      .map((role) => role.prefix || role.name || role.tokenSecret)
      .filter(Boolean);
    actCol.appendChild(
      buildDiagLockBtn({
        cls: "btn secondary sm",
        actionKey: rotateKey,
        busy: Boolean(api.isActionInFlight?.(rotateKey)),
        locked: false,
        label: "Rotate CI roles",
        onClick: () => void api.smartRotateCi(buildSmartRotatePayload(account.email, roles)),
      }),
    );
  }
  actCol.appendChild(
    actionButton("Open inspector", "btn quiet sm", (event) => {
      event.stopPropagation();
      onInspect?.(account.email);
    }),
  );
  return actCol;
}

function buildDiagnosticPane(options) {
  const { account, dashboard, at, diagId, colSpan } = options;
  const diag = accountDiagnostic(account, dashboard, at);
  const holders = accountHolders(account, dashboard);
  const age = usageAge(account, at);
  const pane = el("div", "ledger-diag-pane");
  pane.id = diagId;
  pane.setAttribute("role", "row");

  const grid = buildCell("diag-grid");
  grid.setAttribute("aria-colspan", String(colSpan));

  const statusCol = el("div");
  statusCol.appendChild(el("div", "diag-label", "Diagnostic status"));
  statusCol.appendChild(el("div", "diag-title", diag ? diag.label : "Healthy, usage up to date"));
  const capturedAt =
    age === null
      ? null
      : account.usage?.capturedAt || new Date(at - age * MS_PER_SECOND).toISOString();
  const healthyDetail =
    capturedAt === null
      ? "No usage snapshot captured yet."
      : `Last usage read ${ago(capturedAt, at)}.`;
  const diagHintEl = el("div", "diag-hint", diag ? diag.hint : healthyDetail);
  if (!diag && capturedAt) {
    diagHintEl.dataset.liveAgo = capturedAt;
    diagHintEl.dataset.liveAgoPrefix = "Last usage read ";
    diagHintEl.dataset.liveAgoSuffix = ".";
  }
  statusCol.appendChild(diagHintEl);
  grid.appendChild(statusCol);

  const techCol = el("div");
  techCol.appendChild(el("div", "diag-label", "Technical code & holder"));
  const holderSummary = holders.length
    ? holders.map(formatHolderLabel).join(", ")
    : account.hasCredentials
      ? "Parked locally"
      : "No local credentials";
  techCol.appendChild(el("div", "diag-code", `${diag ? diag.code : "ok"} \u00b7 ${holderSummary}`));
  const ciSummaryText = account.roster?.ciTokenStoredOn
    ? `CI token stored (${account.roster.ciTokenStoredOn})`
    : "No CI token stored on this machine";
  techCol.appendChild(el("div", "diag-hint", ciSummaryText));
  grid.appendChild(techCol);

  grid.appendChild(buildDiagActions(options));
  pane.appendChild(grid);
  return pane;
}

function buildRowClassName(opts) {
  const { account, isNext, burnNow, hasAttention, paused, isExpanded, selected } = opts;
  return [
    "ledger-row",
    account.isLive && !account.cliLoggedOut ? "is-live" : "",
    isNext ? "is-next" : "",
    burnNow ? "is-burn-now" : "",
    hasAttention ? "is-attention" : "",
    spent(account) ? "is-spent" : "",
    paused ? "is-paused" : "",
    isExpanded ? "is-expanded" : "",
    selected ? "is-selected" : "",
  ]
    .filter(Boolean)
    .join(" ");
}

function resolveSublineTitle(account, subline, notices) {
  if (notices.length) {
    return notices.join(" \u00b7 ");
  }
  if (account.browserProfileWarning) {
    return account.browserProfileWarning;
  }
  return subline.text || account.email;
}

function buildAccountRow(ctx) {
  const {
    item,
    rowIndex,
    dashboard,
    sides,
    accounts,
    at,
    state,
    policy,
    api,
    nextEmail,
    show5h,
    onStateChange,
    onInspect,
  } = ctx;
  const account = item.account;
  const paused = Boolean(account.roster?.paused);
  const staleMinutes = policy?.staleThresholdMinutes;
  const say = sentence(account, at, dashboard, staleMinutes);
  const brief = rowStatus(account, at, dashboard, staleMinutes);
  const burnNow = isBurnNow(account, at, sides, dashboard, policy?.burnNowWindowHours);
  const isNext = account.email === nextEmail;
  const isExpanded = state.expandedEmail === account.email;
  const diagId = `diag-row-${rowIndex}`;
  const notices = rowNotices(account, dashboard, at, accounts, policy).filter(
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

  const rowEl = el(
    "div",
    buildRowClassName({
      account,
      isNext,
      burnNow,
      hasAttention,
      paused,
      isExpanded,
      selected: state.inspector === account.email,
    }),
  );
  rowEl.setAttribute("role", "row");
  rowEl.dataset.email = account.email;
  rowEl.dataset.accountKey = account.email;
  rowEl.dataset.staleTier = staleTier(usageAge(account, at), staleMinutes);

  const slotCell = buildCell("cell cell-slot");
  slotCell.appendChild(statusGlyph(tone, burnNow, paused));
  rowEl.appendChild(slotCell);

  const idCell = buildCell("cell cell-account");
  const nameRow = el("div", "account-name-row");
  const label = uniqueName(account, accounts);

  const expandBtn = el("button", "row-expand-btn", isExpanded ? "\u25be" : "\u25b8");
  expandBtn.type = "button";
  expandBtn.setAttribute("aria-expanded", String(isExpanded));
  if (isExpanded) {
    expandBtn.setAttribute("aria-controls", diagId);
  }
  expandBtn.setAttribute("aria-label", `Toggle diagnostics for ${label}`);
  expandBtn.title = isExpanded ? "Hide diagnostics" : "Show diagnostics";
  expandBtn.addEventListener("click", (event) => {
    event.stopPropagation();
    onStateChange?.({ expandedEmail: isExpanded ? null : account.email });
  });
  nameRow.appendChild(expandBtn);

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
    policy,
  });
  if (badgeRow.children.length) {
    nameRow.appendChild(badgeRow);
  }
  idCell.appendChild(nameRow);

  const subline = resolveRowSubline({ account, label, brief, notices, alerted, at });
  if (subline) {
    const sub = idCell.appendChild(el("p", `account-sub ${subline.kind}`, unbroken(subline.text)));
    sub.title = resolveSublineTitle(account, subline, notices);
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

  const colSpan = show5h ? 6 : 5;
  const diagPane = isExpanded
    ? buildDiagnosticPane({ account, dashboard, at, api, onInspect, diagId, colSpan })
    : null;

  return { rowEl, diagPane };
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
    const prev = iconTextButton("Prev", "chevronLeft", "btn quiet sm", () =>
      onStateChange({ page: Math.max(1, paged.page - 1) }),
    );
    prev.disabled = paged.page <= 1;
    prev.setAttribute("aria-label", "Previous page");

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
  header.appendChild(col("col-reset", resetHeading, { mobileLabel: "Sides" }));

  const actCol = el("div", "col-act");
  actCol.setAttribute("role", "columnheader");
  actCol.setAttribute(
    "aria-label",
    `Switch targets: ${groups.map((group) => group.machineLabel).join(", ")}`,
  );
  actCol.appendChild(buildMatrixHeaderGroups(groups));
  actCol.appendChild(buildMatrixLegendExplainer());
  header.appendChild(actCol);
  return header;
}

function buildGroupHeader(heading, colSpan) {
  const gh = el("div", `ledger-group ${heading.key}`);
  gh.setAttribute("role", "row");
  const cell = buildCell();
  cell.setAttribute("aria-colspan", String(colSpan));
  cell.appendChild(el("span", "g-label", heading.label));
  cell.appendChild(el("span", "g-count", ` \u00b7 ${heading.count}`));
  if (heading.meaning) {
    cell.appendChild(el("span", "g-meaning", ` \u00b7 ${heading.meaning}`));
  }
  gh.appendChild(cell);
  return gh;
}

function buildLedgerEmptyRow({ accounts, colSpan, onStateChange, onAddAccount }) {
  const empty = el("div", "ledger-empty");
  empty.setAttribute("role", "row");
  const msgCell = buildCell();
  if (accounts.length) {
    msgCell.setAttribute("aria-colspan", String(colSpan - 1));
    msgCell.appendChild(el("p", null, "No accounts match the active filters."));
    empty.appendChild(msgCell);
    const resetCell = buildCell();
    resetCell.appendChild(
      actionButton("Reset filters", "btn secondary sm", () => onStateChange({ ...FILTER_RESET })),
    );
    empty.appendChild(resetCell);
    return empty;
  }
  msgCell.setAttribute("aria-colspan", String(onAddAccount ? colSpan - 1 : colSpan));
  msgCell.appendChild(
    el(
      "p",
      null,
      "No accounts on the roster yet. Add an account to start tracking quota and switching.",
    ),
  );
  empty.appendChild(msgCell);
  if (onAddAccount) {
    const ctaCell = buildCell();
    ctaCell.appendChild(actionButton("Add an account", "btn primary sm", onAddAccount));
    empty.appendChild(ctaCell);
  }
  return empty;
}

function buildLedgerBody(ctx) {
  const { paged, accounts, dashboard, sides, groups, state, api, show5h, at, onStateChange } = ctx;
  const colSpan = show5h ? 6 : 5;
  const body = el("div", "ledger-body");
  body.setAttribute("role", "rowgroup");
  if (!paged.slice.length) {
    body.appendChild(
      buildLedgerEmptyRow({
        accounts,
        colSpan,
        onStateChange,
        onAddAccount: ctx.onAddAccount,
      }),
    );
    return body;
  }
  const next = recommended(
    accounts,
    (candidate) => candidate.canSwitchHere || (candidate.offeredTo || []).length > 0,
    at,
    ctx.policy?.staleThresholdMinutes,
  );
  const nextEmail = next ? next.email : null;
  let lastGroup = null;
  let rowIndex = 0;
  for (const item of paged.slice) {
    if (state.group && item.groupHeading && item.groupHeading.key !== lastGroup) {
      body.appendChild(buildGroupHeader(item.groupHeading, colSpan));
      lastGroup = item.groupHeading.key;
    }
    const { rowEl, diagPane } = buildAccountRow({
      item,
      rowIndex,
      groups,
      dashboard,
      sides: sides || [],
      accounts,
      at,
      state,
      policy: ctx.policy,
      api,
      nextEmail,
      show5h,
      onStateChange,
      onInspect: ctx.onInspect,
    });
    rowIndex += 1;
    body.appendChild(rowEl);
    if (diagPane) {
      body.appendChild(diagPane);
    }
  }
  return body;
}

function buildPaceLegend(state, dashboard, accounts, policy) {
  const hasPace = Boolean(state.showPaceTick);
  const hasAlertTicks =
    (dashboard.alertThresholds || []).length > 0 &&
    accounts.some((account) => Boolean(account.roster?.backsCiRole));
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
  const explainerItem = el("span", "legend-item legend-explainer");
  explainerItem.appendChild(el("span", null, "How thresholds work"));
  explainerItem.appendChild(buildThresholdsExplainer(policy));
  legend.appendChild(explainerItem);
  return legend;
}

export function renderLedgerGrid(options) {
  const { items, dashboard, sides, state, policy, api, onStateChange, onInspect, onAddAccount } =
    options;
  const accounts = dashboard.accounts || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const show5h = fiveHourShown(accounts);
  const allGroups = buildFleetMachineGroups(dashboard, sides).filter(
    (group) => group.lanes.length > 0,
  );
  const groups =
    state?.selectedMachine === undefined
      ? allGroups
      : scopeMachineGroups(allGroups, state.selectedMachine);
  const totalLanes = groups.reduce((sum, group) => sum + group.lanes.length, 0);
  const MATRIX_SCROLL_MIN_LANES = 5;
  const MATRIX_SCROLL_MIN_GROUPS = 3;
  const matrixScroll =
    totalLanes >= MATRIX_SCROLL_MIN_LANES || groups.length >= MATRIX_SCROLL_MIN_GROUPS;

  const wrapper = el("div", `ledger-shell${show5h ? "" : " no-5h"}`);
  wrapper.dataset.machineGroups = String(groups.length);
  wrapper.setAttribute("data-seg-cols", String(totalLanes));
  if (matrixScroll) {
    wrapper.dataset.matrixScroll = "true";
    const hint = el("div", "ledger-scroll-hint", "Scroll right \u2192 to reach all peers");
    hint.hidden = true;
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
      policy,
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
  const legend = buildPaceLegend(state, dashboard, accounts, policy);
  if (legend) {
    wrapper.appendChild(legend);
  }
  wrapper.appendChild(buildPager(paged, state, onStateChange));
  return wrapper;
}
