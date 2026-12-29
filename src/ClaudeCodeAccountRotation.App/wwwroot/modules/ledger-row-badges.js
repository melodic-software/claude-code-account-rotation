import { actionButton, el } from "./dom.js";
import {
  accountDiagnostic,
  ago,
  compactNotice,
  credentialBlocked,
  formatStaleAge,
  loginExpired,
  loginOffered,
  loginSoon,
  MS_PER_SECOND,
  multiActiveBadge,
  normalizeKey,
  percentText,
  staleThresholdSeconds,
  stateChip,
  usageAge,
} from "./domain.js";
import {
  accountHolders,
  compactHolderLabel,
  formatHolderLabel,
  hasPeerPullForLocalSwitch,
  isOnlineHolder,
  localMachineLabel,
  sharedHoldersTooltip,
} from "./fleet-domain.js";
import { icon } from "./icons.js";
import { ciRoleBadges, ciSummary } from "./roles.js";

export function statusGlyph(tone, burnNow, isPaused) {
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

export function computeRowTone(account, say, alerted, at, dashboard) {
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
  const subStatus = account.roster?.subscriptionStatus;
  if (subStatus === "on_hold") {
    badgeRow.appendChild(el("span", "badge paused", "On hold"));
  } else if (subStatus === "canceled") {
    badgeRow.appendChild(el("span", "badge paused", "Canceled"));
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

export function buildRowBadges(options) {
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

export function resolveRowSubline(options) {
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

export function resolveSublineTitle(account, subline, notices) {
  if (notices.length) {
    return notices.join(" \u00b7 ");
  }
  if (account.browserProfileWarning) {
    return account.browserProfileWarning;
  }
  return subline.text || account.email;
}
