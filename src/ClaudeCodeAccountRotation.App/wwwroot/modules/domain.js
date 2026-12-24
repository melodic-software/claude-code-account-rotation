import {
  ago,
  displayName,
  formatDiagnostic,
  isAccountWindow,
  isRawEnumCode,
  joinNames,
  LOGIN_WARN_SECONDS,
  meterTone,
  normalizeKey,
  pluralize,
  relative,
  resetIn,
  resetLine,
  STALE_SECONDS,
  secondsUntil,
  sideLabel,
  span,
  toSnakeCode,
  uniqueName,
  WEEK_MS,
} from "./format.js";

export * from "./format.js";

export const MAX_SESSION_FAMILIES = 8;

const VIEW_SHOWS = ["all", "usable", "attention", "spent", "paused"];
const REFRESH_ERRORS = [
  "stranded",
  "lost",
  "token-refresh-failed",
  "read-failed",
  "login-dead",
  "rate-limited",
];
const REFRESH_ERROR_REASONS = new Set([
  ...REFRESH_ERRORS.map((code) => code.replaceAll("-", "_")),
  "login_presumed_dead",
]);

export function switchBlocked(account, dashboard, isBusy) {
  return !account.canSwitchHere || isBusy || Boolean(dashboard.banner);
}

export function headroom(account) {
  const used = account.usage.limits
    .filter(
      (limit) =>
        isAccountWindow(limit) && limit.known && !limit.windowReset && limit.percent !== null,
    )
    .map((limit) => limit.percent);
  return used.length ? Math.max(0, Math.round(100 - Math.max(...used))) : null;
}

export function usageAge(account, from) {
  let oldest = null;
  for (const limit of account.usage.limits) {
    const trackedKind = isAccountWindow(limit) || limit.kind === "weekly_scoped";
    const usableReading = Boolean(limit.known || limit.notApplicable);
    if (!trackedKind || !usableReading) {
      continue;
    }
    const taken = limit.capturedAt || account.usage.capturedAt;
    if (!taken) {
      continue;
    }
    const age = Math.max(0, Math.round((from - new Date(taken).getTime()) / 1000));
    oldest = oldest === null || age > oldest ? age : oldest;
  }
  return oldest;
}

function unknownWindow(account) {
  const windows = [
    ["session", "5-hour"],
    ["weekly_all", "7-day"],
  ];
  const missing = windows.find(
    ([kind]) =>
      !account.usage.limits.some(
        (limit) =>
          limit.kind === kind &&
          (limit.known || (limit.kind === "session" && Boolean(limit.notApplicable))),
      ),
  );
  return missing ? missing[1] : null;
}

export function current(account, at) {
  const age = usageAge(account, at);
  return age !== null && age <= STALE_SECONDS && unknownWindow(account) === null;
}

function usableFor(accounts, takes) {
  return accounts.filter((account) => account.standing === "usable" && takes(account));
}

export function takesHere(account) {
  return account.canSwitchHere;
}

export function takesOn(side) {
  return (account) => (account.offeredTo || []).includes(side);
}

export function recommended(accounts, takes, at) {
  return usableFor(accounts, takes).find((account) => current(account, at)) || null;
}

export function unverified(accounts, takes, at) {
  return usableFor(accounts, takes).find((account) => !current(account, at)) || null;
}

export function switchPrompts(accounts, sides, at) {
  function atLimit(email) {
    const account = accounts.find((candidate) => candidate.email === email);
    if (!account) {
      return false;
    }
    if (account.standing === "model-limited") {
      return true;
    }
    return account.usage.limits.some(
      (limit) => isAccountWindow(limit) && limit.percent >= 100 && !limit.windowReset,
    );
  }
  function prompt(side, from, takes) {
    const to = recommended(accounts, takes, at);
    const old = to ? null : unverified(accounts, takes, at);
    return { side, from, to: to ? to.email : null, unverified: old ? old.email : null };
  }
  const prompts = [];
  const live = accounts.find((account) => account.isLive);
  if (live && atLimit(live.email)) {
    prompts.push(prompt(null, live.email, takesHere));
  }
  for (const side of sides) {
    if (side.online && side.liveAccount && atLimit(side.liveAccount)) {
      prompts.push(prompt(side.side, side.liveAccount, takesOn(side.side)));
    }
  }
  return prompts;
}

function unverifiedLine(account, accounts, at) {
  const age = usageAge(account, at);
  const gap = unknownWindow(account);
  const detail = gap
    ? `its ${gap} figure unknown`
    : age === null
      ? "with no figures"
      : `figures ${span(age)} old`;
  return `No account to switch to has usage read in the last ${span(STALE_SECONDS)}. ${uniqueName(account, accounts)} is unverified, ${detail}; refresh before switching.`;
}

export function promptWording(prompt, accounts, at) {
  function named(email) {
    const account = accounts.find((candidate) => candidate.email === email);
    return account ? uniqueName(account, accounts) : email;
  }
  const prefix = prompt.side ? `${prompt.side} side: ` : "";
  const line = `${prefix}${named(prompt.from)} is at its usage limit.`;
  const old = prompt.unverified
    ? accounts.find((candidate) => candidate.email === prompt.unverified)
    : null;
  const fallback = old ? unverifiedLine(old, accounts, at) : "No other account has headroom.";
  return {
    text: prompt.to ? line : `${line} ${fallback}`,
    button: prompt.to ? `Switch now to ${named(prompt.to)}` : null,
  };
}

export function remoteControlQuestion(remoteControl, name) {
  if (!remoteControl || remoteControl.running === null || remoteControl.running === undefined) {
    return `Switch to ${name}? Remote Control's state could not be read. If it is running, it restarts under ${name}; live Remote Control sessions on this machine drop and reopen in ${name}'s Claude app.`;
  }
  if (!remoteControl.running) {
    return null;
  }
  return `Switch to ${name}? Remote Control restarts under ${name}; live Remote Control sessions on this machine drop and reopen in ${name}'s Claude app.`;
}

export function switchedToast(body) {
  let text = `Switched to ${body.now}`;
  if (body.parkedAs) {
    text += `; parked ${body.parkedAs}`;
  }
  if (body.identityMismatchWarning) {
    text += `. The CLI reports ${body.cliEmail}; check /status`;
  }
  if (body.cliError) {
    text += `. The CLI did not confirm the login: ${body.cliError}; check /status`;
  }
  if (body.remoteControlRestarted) {
    text += ". Remote Control restarted.";
  }
  if (body.remoteControlWarning) {
    text += `. ${body.remoteControlWarning}`;
  }
  const warned = body.identityMismatchWarning || body.cliError || body.remoteControlWarning;
  return { text, kind: warned ? "warn" : "ok" };
}

export function loginExpired(account, at) {
  return (
    Boolean(account.loginDead) ||
    (Boolean(account.loginExpiresAt) && new Date(account.loginExpiresAt).getTime() <= at)
  );
}

export function loginSoon(account, at) {
  return (
    loginExpired(account, at) ||
    (Boolean(account.loginExpiresAt) &&
      secondsUntil(account.loginExpiresAt, at) <= LOGIN_WARN_SECONDS)
  );
}

export function loginLine(account, at) {
  const parts = [];
  if (account.loggedInAt) {
    parts.push(`logged in ${ago(account.loggedInAt, at)}`);
  }
  if (account.loginExpiresAt || account.loginDead) {
    parts.push(
      loginExpired(account, at)
        ? "login expired"
        : `login expires ${relative(account.loginExpiresAt, at)}`,
    );
  }
  return parts.length ? parts.join(" \u00b7 ") : null;
}

export function peerMachineId(peer) {
  return String(peer?.machineId || peer?.machine || "").trim();
}

export function sameEmail(left, right) {
  if (!left || !right) {
    return false;
  }
  return normalizeKey(left) === normalizeKey(right);
}

export function isOnlineHolder(holder, dashboard) {
  if (!holder || !(holder.online ?? true)) {
    return false;
  }
  if (holder.isLocal) {
    return true;
  }
  const needle = normalizeKey(holder.machineId);
  const peers = Array.isArray(dashboard?.remotePeers) ? dashboard.remotePeers : null;
  if (!needle || !peers) {
    return true;
  }
  const peer = peers.find((item) => normalizeKey(peerMachineId(item)) === needle);
  if (!peer) {
    return true;
  }
  if (!peer.online || peer.paused) {
    return false;
  }
  const sideNeedle = normalizeKey(holder.side);
  const matchingSide = (peer.sides || []).find((side) => normalizeKey(side.side) === sideNeedle);
  return matchingSide ? Boolean(matchingSide.online) : true;
}

export function hasRemoteHolder(account, dashboard) {
  return (account.holders || []).some(
    (holder) => !holder.isLocal && isOnlineHolder(holder, dashboard),
  );
}

export function loginOffered(account, at, dashboard) {
  if (account.heldAway || account.liveOn || hasRemoteHolder(account, dashboard)) {
    return false;
  }
  if (!account.hasCredentials && account.peerPullAvailableFrom && !account.loginPaused) {
    return false;
  }
  return !account.hasCredentials || Boolean(account.loginPaused) || loginSoon(account, at);
}

export function stateChip(account, at, dashboard) {
  if (account.cliLoggedOut) {
    return "logged out";
  }
  if (account.isLive) {
    return "live";
  }
  if (account.roster?.paused) {
    return "paused";
  }
  if (account.heldAway) {
    return null;
  }
  if (!account.hasCredentials) {
    if (hasRemoteHolder(account, dashboard)) {
      return null;
    }
    return account.peerPullAvailableFrom ? "ready" : "needs login";
  }
  if (loginExpired(account, at)) {
    return "login expired";
  }
  if (account.loginPaused) {
    return "login paused";
  }
  if (account.refresh.state === "stranded") {
    return "error";
  }
  return "ready";
}

export function nearestLimit(limits) {
  return limits
    .filter((limit) => {
      const tone = meterTone(limit);
      return isAccountWindow(limit) && (tone === "crit" || tone === "high");
    })
    .reduce((worst, limit) => {
      if (!worst || limit.percent > worst.percent) {
        return limit;
      }
      if (limit.percent === worst.percent && limit.kind === "weekly_all") {
        return limit;
      }
      return worst;
    }, null);
}

function standingSentence(account, chip, at) {
  if (account.standing === "exhausted") {
    const suffix = account.nextResetAt ? `, usable ${resetIn(account.nextResetAt, at)}` : "";
    return { kind: "crit", text: `Exhausted${suffix}` };
  }
  if (account.standing === "limited") {
    const suffix = account.nextResetAt ? `, resets ${resetIn(account.nextResetAt, at)}` : "";
    return { kind: "crit", text: `5-hour limit reached${suffix}` };
  }
  if (account.standing === "model-limited") {
    const suffix = account.nextResetAt ? `, resets ${resetIn(account.nextResetAt, at)}` : "";
    return {
      kind: "crit",
      text: `${account.limitedModel || "Model"} weekly limit reached${suffix}`,
    };
  }
  if (chip === "paused" || account.standing === "paused") {
    return { kind: "paused", text: "Paused" };
  }
  if (account.standing === "unread") {
    return { kind: "", text: "No usage read yet" };
  }
  return null;
}

function usageSentence(account, at) {
  const age = usageAge(account, at);
  const outOfDate =
    age !== null && age > STALE_SECONDS ? `; read ${span(age)} ago, may be out of date` : "";
  const near = nearestLimit(account.usage.limits);
  if (near) {
    const reset = resetLine(near, at);
    return {
      kind: meterTone(near),
      text: `Near the ${near.label} limit${reset ? `, ${reset}` : ""}${outOfDate}`,
    };
  }
  if (outOfDate) {
    return { kind: "warn", text: `Was usable${outOfDate}` };
  }
  const gap = unknownWindow(account);
  if (gap) {
    return { kind: "warn", text: `Not verified: ${gap} figure unknown` };
  }
  return { kind: "ok", text: "Usable now" };
}

export function sentence(account, at, dashboard) {
  if (account.cliLoggedOut) {
    const suffix = account.loggedOutOn ? ` on ${sideLabel(account.loggedOutOn)}` : "";
    return { kind: "crit", text: `Logged out${suffix}` };
  }
  const chip = stateChip(account, at, dashboard);
  if (chip === "login expired") {
    return { kind: "crit", text: "Login expired" };
  }
  if (chip === "error") {
    return { kind: "crit", text: account.refresh.message || "Refresh failed" };
  }
  if (chip === "needs login") {
    return { kind: "warn", text: "Needs login" };
  }
  return standingSentence(account, chip, at) || usageSentence(account, at);
}

export function rowStatus(account, at, dashboard) {
  const say = sentence(account, at, dashboard);
  const chip = stateChip(account, at, dashboard);
  if (account.cliLoggedOut || ["login expired", "error", "needs login"].includes(chip)) {
    return say;
  }
  if (account.standing === "exhausted") {
    return { kind: "crit", text: "Exhausted" };
  }
  if (account.standing === "limited") {
    return { kind: "crit", text: "5-hour limit reached" };
  }
  if (account.standing === "model-limited") {
    return { kind: "crit", text: `${account.limitedModel || "Model"} limit reached` };
  }
  if (say.kind === "paused" || account.standing === "unread") {
    return say;
  }
  const near = nearestLimit(account.usage.limits);
  if (near) {
    return { kind: meterTone(near), text: `Near ${near.label} limit` };
  }
  const age = usageAge(account, at);
  if (age !== null && age > STALE_SECONDS) {
    return { kind: "warn", text: "May be out of date" };
  }
  if (say.kind !== "ok") {
    return say;
  }
  if (chip === "login paused") {
    return { kind: "warn", text: "Login paused" };
  }
  return { kind: "ok", text: "" };
}

export function credentialBlocked(account, at, dashboard) {
  if (account.cliLoggedOut) {
    return true;
  }
  if (account.isLive || account.heldAway) {
    return false;
  }
  if (
    !account.hasCredentials &&
    (account.peerPullAvailableFrom || hasRemoteHolder(account, dashboard))
  ) {
    return account.refresh?.state === "stranded";
  }
  return (
    (typeof account.hasCredentials === "boolean" && !account.hasCredentials) ||
    loginExpired(account, at) ||
    account.refresh?.state === "stranded"
  );
}

export function usableNow(account, at, dashboard) {
  return account.standing === "usable" && !credentialBlocked(account, at, dashboard);
}

export function spent(account) {
  return ["limited", "model-limited", "exhausted"].includes(account.standing);
}

export function groupOf(account) {
  if (account.standing === "unread" && (account.isLive || account.heldAway)) {
    return "unread-in-use";
  }
  return account.standing;
}

export function groupHeading(key, count, order, model) {
  const usable = {
    burn: "soonest 7-day reset first",
    reset7: "soonest 7-day reset first",
    reset5: "soonest 5-hour reset first",
    left: "most left first",
    name: "by name",
  };
  const headings = {
    usable: ["Usable", usable[order]],
    "unread-in-use": ["In use, not read", "no figures yet"],
    "model-limited": [
      `${model || "Model"} limit reached`,
      `usable again at the ${model || "model's"} weekly reset`,
    ],
    limited: ["5-hour limit reached", "usable again at the 5-hour reset"],
    exhausted: ["Exhausted", "usable again at the 7-day reset"],
    unread: ["Not read", "no figures yet"],
    paused: ["Paused", "left out of rotation"],
  };
  const heading = headings[key] || [key, ""];
  const parts = [heading[0], count].concat(heading[1] ? [heading[1]] : []);
  return { key, label: heading[0], count, meaning: heading[1], text: parts.join(" \u00b7 ") };
}

function creditsText(credits, on, off) {
  const reason =
    credits.disabledReason && credits.disabledReason !== "disabled_by_user"
      ? ` (${String(credits.disabledReason).replace(/_/g, " ")})`
      : "";
  const text = credits.enabled ? on : `${off}${reason}`;
  return credits.spendLimitReached ? `${text}; spend limit reached` : text;
}

export function creditsLine(credits) {
  return `Extra usage: ${creditsText(credits, "on", "off")}`;
}

export function creditsValue(credits) {
  return creditsText(credits, "On", "Off");
}

export function extraUsageStatus(account) {
  const credits = account?.usage?.credits;
  if (typeof credits?.enabled === "boolean") {
    if (credits.enabled) {
      return {
        state: "on",
        value: "on",
        text: "Extra usage is on (last usage read); turn it off on claude.ai and refresh usage first.",
      };
    }
    return {
      state: "off",
      value: "off",
      text: "Extra usage is off (verified from last usage read)",
    };
  }
  return {
    state: "unknown",
    value: "",
    text: "Confirm extra usage is off on claude.ai (not yet read)",
  };
}

export function refreshState(account, dashboard) {
  const state = account.refresh?.state;
  const reason = account.refresh?.failureReason || account.refresh?.reason;
  if (dashboard.refresh.inProgress && state === "idle") {
    return "refreshing...";
  }
  if ((state === "idle" || state === "read") && !reason) {
    return null;
  }
  if (reason) {
    return formatDiagnostic(reason, account.refresh?.message).label;
  }
  const msg = account.refresh?.message;
  if (msg && isRawEnumCode(msg)) {
    return formatDiagnostic(msg).label;
  }
  return msg || formatDiagnostic(state).label;
}

export function accountDiagnostic(account, dashboard, at) {
  if (!account) {
    return null;
  }
  const refresh = account.refresh || {};
  const rawReason = refresh.failureReason || refresh.reason || null;
  const timestamp = refresh.failedAt || refresh.updatedAt || account.usage?.capturedAt || null;
  if (account.cliLoggedOut) {
    return {
      ...formatDiagnostic("cli_logged_out", account.cliLoggedOut),
      timestamp,
    };
  }
  if (rawReason && !isCooldownBudgetSkip(account)) {
    return {
      ...formatDiagnostic(rawReason, refresh.message),
      timestamp,
    };
  }
  if (isRefreshError(account)) {
    return {
      ...formatDiagnostic(refresh.state, refresh.message),
      timestamp,
    };
  }
  if (account.loginDead || loginExpired(account, at)) {
    return {
      ...formatDiagnostic("login_dead"),
      timestamp,
    };
  }
  if (account.loginPaused) {
    return {
      ...formatDiagnostic("login_presumed_dead"),
      timestamp,
    };
  }
  if (
    !account.hasCredentials &&
    !account.isLive &&
    !account.heldAway &&
    !account.peerPullAvailableFrom &&
    !hasRemoteHolder(account, dashboard)
  ) {
    return {
      ...formatDiagnostic("needs_login"),
      timestamp,
    };
  }
  return null;
}

export function passState(dashboard) {
  if (dashboard.refresh.inProgress) {
    return "refreshing all accounts...";
  }
  if (dashboard.refresh.lockedUntil) {
    const wait = secondsUntil(
      dashboard.refresh.lockedUntil,
      new Date(dashboard.capturedAt).getTime(),
    );
    return `rate limited, retry in ${wait} s`;
  }
  return dashboard.refresh.summary || "";
}

export function figuresAsOf(accounts) {
  const counts = {};
  for (const account of accounts) {
    const taken = account.usage.capturedAt;
    if (taken) {
      counts[taken] = (counts[taken] || 0) + 1;
    }
  }
  return Object.keys(counts).reduce((best, taken) => {
    if (!best || counts[taken] > counts[best]) {
      return taken;
    }
    if (counts[taken] === counts[best] && Date.parse(taken) > Date.parse(best)) {
      return taken;
    }
    return best;
  }, null);
}

export function extraDetailLimits(limits) {
  const list = limits || [];
  const shownScoped = list.find((limit) => limit.kind === "weekly_scoped") || null;
  return list.filter((limit) => limit.known && !isAccountWindow(limit) && limit !== shownScoped);
}

export function resetWindowOf(order, account) {
  if (order === "reset5") {
    return "5-hour";
  }
  if (order === "reset7") {
    return "7-day";
  }
  if (account.standing === "limited") {
    return "5-hour";
  }
  if (account.standing === "model-limited") {
    return `${account.limitedModel || "Model"} weekly`;
  }
  return "7-day";
}

export function fiveHourShown(accounts) {
  return accounts.some((account) =>
    account.usage.limits.some((limit) => limit.kind === "session" && !limit.notApplicable),
  );
}

export function fiveHourSparse(accounts) {
  const known = accounts.filter((account) =>
    account.usage.limits.some(
      (limit) => limit.kind === "session" && limit.known && limit.percent !== null,
    ),
  ).length;
  return known < accounts.length / 5;
}

export function modelLabel(accounts) {
  const labels = [];
  for (const account of accounts) {
    for (const limit of account.usage.limits) {
      if (
        limit.kind === "weekly_scoped" &&
        limit.known &&
        limit.label &&
        !labels.includes(limit.label)
      ) {
        labels.push(limit.label);
      }
    }
  }
  return labels.length === 1 ? labels[0] : "Model weekly";
}

export function fleetSummary(accounts, at, dashboard) {
  const usable = accounts.filter((account) => usableNow(account, at, dashboard));
  let left = null;
  for (const account of usable) {
    const weekly = account.usage.limits.find((limit) => limit.kind === "weekly_all");
    if (!weekly?.known || (!weekly.windowReset && weekly.percent === null)) {
      continue;
    }
    const remaining = weekly.windowReset ? 1 : Math.max(0, 100 - weekly.percent) / 100;
    left = (left || 0) + remaining;
  }
  function soonest(list) {
    return list
      .filter((account) => account.nextResetAt && Date.parse(account.nextResetAt) > at)
      .reduce((best, account) => {
        if (!best || Date.parse(account.nextResetAt) < Date.parse(best.resetAt)) {
          return { account, resetAt: account.nextResetAt };
        }
        return best;
      }, null);
  }
  return {
    usable: usable.length,
    total: accounts.length,
    weeklyLeft: left === null ? null : Math.round(left * 10) / 10,
    nextReset: soonest(usable),
    nextBack: soonest(accounts.filter(spent)),
  };
}

export function motionKeys(items) {
  const seen = {};
  return items.map((item) => {
    if (!item.group) {
      return `r:${item.account.email}`;
    }
    seen[item.group.key] = (seen[item.group.key] || 0) + 1;
    return `g:${item.group.key}:${seen[item.group.key]}`;
  });
}

export function motionPlan(before, after) {
  return Object.keys(after).reduce((plan, key) => {
    if (!Object.hasOwn(before, key)) {
      plan.push({ key, enter: true });
    } else if (Math.abs(before[key] - after[key]) >= 1) {
      plan.push({ key, dy: before[key] - after[key] });
    }
    return plan;
  }, []);
}

export function pickControl(labels, saved) {
  if (labels[saved.index] === saved.label) {
    return saved.index;
  }
  return labels.indexOf(saved.label);
}

export function viewAnnouncement(view, shown, total) {
  const orders = {
    burn: "burn order",
    reset7: "7-day reset",
    reset5: "5-hour reset",
    left: "most left",
    name: "name",
  };
  const filters = {
    usable: "Usable",
    attention: "Needs attention",
    spent: "Spent",
    paused: "Paused",
  };
  const orderKey = view.order || view.sort || "burn";
  const showKey = view.show || view.statusFilter || "all";
  const parts = [`Sorted by ${orders[orderKey]}`];
  if (typeof view.group === "boolean" && !view.group) {
    parts.push("not grouped");
  }
  parts.push(
    showKey === "all"
      ? `${pluralize(shown, "account")} shown`
      : `${shown} of ${total} accounts shown: ${filters[showKey]}`,
  );
  if (view.density === "detailed") {
    parts.push("detailed rows");
  }
  return parts.join(", ");
}

export function layoutKey(items, density) {
  const shown = items.filter((item) => !item.hidden);
  const key = shown.map((item) => (item.group ? `g:${item.group.key}` : item.account.email));
  if (!shown.some((item) => item.account)) {
    key.push("empty");
  }
  key.push(`d:${density}`);
  return key;
}

export function reordered(arriving, rendered) {
  if (arriving.length !== rendered.length) {
    return true;
  }
  return arriving.some((part, index) => part !== rendered[index]);
}

export function elapsedWeekPercent(resetsAt, at) {
  if (!resetsAt) {
    return null;
  }
  const resetMs = Date.parse(resetsAt);
  if (Number.isNaN(resetMs)) {
    return null;
  }
  const remainingMs = resetMs - at;
  if (remainingMs <= 0 || remainingMs > WEEK_MS) {
    return null;
  }
  const elapsed = ((WEEK_MS - remainingMs) / WEEK_MS) * 100;
  return Math.max(2, Math.min(98, Math.round(elapsed)));
}

export function hasActiveAccountHolder(account, dashboard) {
  const structuredHolders = Array.isArray(account.holders) ? account.holders : [];
  if (structuredHolders.length > 0) {
    return structuredHolders.some((holder) => isOnlineHolder(holder, dashboard));
  }
  return (account.activeHolders?.length ?? 0) > 0;
}

function isLiveOnAnySide(email, sides) {
  return (sides || []).some((side) => side.online && sameEmail(side.liveAccount, email));
}

function isLiveOnOnlineRemotePeer(email, dashboard) {
  return (dashboard?.remotePeers || []).some(
    (peer) => peer.online && !peer.paused && isLiveOnAnySide(email, peer.sides),
  );
}

export function isLiveOnLocalOrRemoteSide(email, sides, dashboard) {
  return isLiveOnAnySide(email, sides) || isLiveOnOnlineRemotePeer(email, dashboard);
}

export function isBurnNow(account, at, sides, dashboard, burnWindowHours = 36) {
  if (!usableNow(account, at, dashboard)) {
    return false;
  }
  if (
    account.isLive ||
    account.liveOn ||
    hasActiveAccountHolder(account, dashboard) ||
    isLiveOnLocalOrRemoteSide(account.email, sides, dashboard)
  ) {
    return false;
  }
  const weekly = account.usage.limits.find((limit) => limit.kind === "weekly_all");
  if (!weekly?.known || weekly.windowReset || weekly.percent === null) {
    return false;
  }
  const elapsed = elapsedWeekPercent(weekly.resetsAt, at);
  if (elapsed === null) {
    return false;
  }
  const remainingHours = secondsUntil(weekly.resetsAt, at) / 3600;
  const unused = 100 - weekly.percent;
  const hoursWindow = Number.isFinite(Number(burnWindowHours)) ? Number(burnWindowHours) : 36;
  return (remainingHours <= hoursWindow && unused >= 25) || elapsed - weekly.percent >= 30;
}

export function paginateItems(items, page, pageSize) {
  const list = items || [];
  const totalItems = list.length;
  if (pageSize === "all" || !Number.isFinite(Number(pageSize))) {
    return {
      page: 1,
      totalPages: 1,
      pageSize: "all",
      totalItems,
      start: totalItems ? 1 : 0,
      end: totalItems,
      slice: list.slice(),
    };
  }
  const size = Math.max(1, Number(pageSize));
  const totalPages = Math.max(1, Math.ceil(totalItems / size));
  const safePage = Math.max(1, Math.min(totalPages, Number(page) || 1));
  const offset = (safePage - 1) * size;
  const slice = list.slice(offset, offset + size);
  return {
    page: safePage,
    totalPages,
    pageSize: size,
    totalItems,
    start: slice.length ? offset + 1 : 0,
    end: offset + slice.length,
    slice,
  };
}

export function matchesLocation(account, locationFilter, dashboard) {
  if (!locationFilter || locationFilter === "all") {
    return true;
  }
  const hasOnlineStructuredHolder = (account.holders || []).some((holder) =>
    isOnlineHolder(holder, dashboard),
  );
  const isActive = Boolean(
    account.isLive ||
      account.liveOn ||
      account.heldAway ||
      hasOnlineStructuredHolder ||
      isLiveOnOnlineRemotePeer(account.email, dashboard),
  );
  if (locationFilter === "live") {
    return isActive;
  }
  if (locationFilter === "parked") {
    return !isActive;
  }
  if (locationFilter === "ci") {
    return Boolean(
      account.roster &&
        ((account.roster.ciRoles || []).length > 0 || account.roster.ciTokenStoredOn),
    );
  }
  return true;
}

export function matchesSearch(account, query) {
  const needle = normalizeKey(query);
  if (!needle) {
    return true;
  }
  const haystack = [
    account.email,
    displayName(account),
    account.roster?.alias || "",
    account.roster?.notes || "",
    account.chip || "",
    ...(account.roster?.ciRoles || []).map((role) => role.name || role.tokenSecret || ""),
  ]
    .join(" ")
    .toLowerCase();
  return haystack.includes(needle);
}

export function isCooldownBudgetSkip(account) {
  return (
    account?.refresh?.state === "budget-refused" &&
    typeof account?.refresh?.message === "string" &&
    account.refresh.message.startsWith("read ")
  );
}

export function isRefreshError(account) {
  const state = account.refresh?.state;
  const reason = account.refresh?.failureReason || account.refresh?.reason;
  const snake = reason ? toSnakeCode(reason) : "";
  if (state === "budget-refused" || snake === "budget_refused") {
    return !isCooldownBudgetSkip(account);
  }
  if (snake && REFRESH_ERROR_REASONS.has(snake)) {
    return true;
  }
  return REFRESH_ERRORS.includes(state);
}

export function viewShowList() {
  return VIEW_SHOWS.slice();
}

export function multiActiveBadge(account) {
  const holders = Array.isArray(account?.activeHolders) ? account.activeHolders : [];
  if (!account?.isMultiActive || holders.length < 2) {
    return null;
  }
  const pronoun = holders.length === 2 ? "both" : "all";
  return {
    text: `${holders.length}x active`,
    title: `Active on ${joinNames(holders)}; ${pronoun} share this account's quota`,
  };
}

export function canOfferSessionLoginForSide(account, targetOnline) {
  if (!targetOnline || !account.roster || account.cliLoggedOut) {
    return false;
  }
  const holders = Array.isArray(account.activeHolders) ? account.activeHolders : [];
  const parkedCount = Number(account.parkedSessionCount || 0);
  const families = Array.isArray(account.sessionFamilies) ? account.sessionFamilies : [];
  const hasTransit = families.some((family) => family.state === "transit");
  return (
    holders.length > 0 &&
    parkedCount === 0 &&
    !hasTransit &&
    Number(account.sessionFamilyCount || 0) < MAX_SESSION_FAMILIES
  );
}
