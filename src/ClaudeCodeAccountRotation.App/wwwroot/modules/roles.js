import { refused, roleKey } from "./assign-logic.js";
import {
  ago,
  asOf,
  browserLine,
  displayName,
  groupHeading,
  groupOf,
  headroom,
  isAccountWindow,
  isRefreshError,
  localPart,
  loginLine,
  loginSoon,
  meterTone,
  nearestLimit,
  percentText,
  pluralize,
  refreshState,
  roleWhere,
  span,
  spent,
  stale,
  staleThresholdSeconds,
  stateChip,
  uniqueName,
  usageAge,
  viewShowList,
} from "./domain.js";

export {
  apiKeyBadge,
  apiKeyBody,
  apiKeyCheckToast,
  applyState,
  assignGroups,
  assignHalves,
  assignRows,
  batchBody,
  changeSummary,
  ciTokenBadge,
  ciTokenValueBody,
  costSettingsBody,
  jobRowView,
  jobSummary,
  keptKeyToast,
  keyAccounts,
  killSwitchRows,
  liveHoldersMap,
  refused,
  roleCheckLines,
  roleKey,
  roleTitle,
  SEND_CHOICES,
  seededChoices,
  seedValue,
  smartFillAssignments,
  toggleKillSwitch,
} from "./assign-logic.js";

export function toastResult(api, res, okText) {
  api.showToast?.(res.ok ? okText : refused(res.body), res.ok ? "ok" : "error");
}

function ciRoleLabel(role) {
  const base = role.prefix ? role.name.toLowerCase() : role.name;
  return base + (role.repository ? ` (${role.repository.split("/")[1]})` : "");
}

const MS_PER_DAY = 86400000;
const TOKEN_EXPIRY_DAYS = 365;
const TOKEN_WARN_DAYS = 30;
const MAX_RESET_DAY_OF_MONTH = 31;
const ASSIGN_ALERT_PREFIX = "Assign ";
const HIGH_LIMIT_PERCENT = 90;

function tokenLife(setOn, at) {
  const made = Date.parse(`${setOn}T00:00:00Z`);
  if (Number.isNaN(made)) {
    return null;
  }
  const expires = new Date(made + TOKEN_EXPIRY_DAYS * MS_PER_DAY);
  const days = Math.floor((expires.getTime() - at) / MS_PER_DAY);
  const tone = days < 0 ? "crit" : days <= TOKEN_WARN_DAYS ? "warn" : null;
  return { expires, days, tone };
}

function tokenExpiry(text, setOn, title, at) {
  const life = tokenLife(setOn, at);
  if (!life) {
    return null;
  }
  const fullTitle = `${title}Token generated ${setOn}; expires about ${life.expires.toISOString().slice(0, 10)}.`;
  if (life.tone === "crit") {
    return { kind: "crit", text: `${text} \u00b7 expired`, title: fullTitle };
  }
  if (life.tone === "warn") {
    return { kind: "warn", text: `${text} \u00b7 ${life.days} d left`, title: fullTitle };
  }
  return { kind: "ok", text, title: fullTitle };
}

function splitPartner(role, accounts, email) {
  if (!role.keySecret || !role.tokenSetOn === !role.keySetOn) {
    return null;
  }
  const owner = (role.repository || role.organization || "").toLowerCase();
  const found = (accounts || []).find(
    (account) =>
      account.email !== email &&
      (account.roster?.ciRoles || []).some((other) => {
        const sameSecret = other.tokenSecret.toLowerCase() === role.tokenSecret.toLowerCase();
        const sameOwner = (other.repository || other.organization || "").toLowerCase() === owner;
        const oppositeHalf = role.tokenSetOn
          ? other.keySetOn && !other.tokenSetOn
          : other.tokenSetOn && !other.keySetOn;
        return sameSecret && sameOwner && oppositeHalf;
      }),
  );
  return found ? found.email : null;
}

function splitBadgePart(role, email, partner) {
  if (partner === null) {
    return "";
  }
  const tokenFrom = role.tokenSetOn ? email : partner;
  const keyFrom = role.keySetOn ? email : partner;
  const hint = role.keySetOn
    ? "; Generate CI token re-sends the token. "
    : "; API key and roles re-sends the key. ";
  return `split: token from ${tokenFrom}, key from ${keyFrom}${hint}`;
}

function buildCiRoleBadge(role, at, accounts, email) {
  const where = roleWhere(role);
  const halves = [role.tokenSetOn ? "token" : null, role.keySetOn ? "key" : null]
    .filter(Boolean)
    .join("+");
  const partner = splitPartner(role, accounts, email);
  const split = partner !== null;
  const text = `${ciRoleLabel(role)} \u00b7 ${halves}${split ? " \u00b7 split" : ""}`;
  const keyPart = role.keySetOn ? `Key set ${role.keySetOn}. ` : "";
  const splitPart = splitBadgePart(role, email, partner);
  const secrets = `${role.tokenSecret}${role.keySecret ? ` and ${role.keySecret}` : ""}`;
  const title = `${secrets} in ${where}. ${keyPart}${splitPart}`;
  const badge = (role.tokenSetOn && tokenExpiry(text, role.tokenSetOn, title, at)) || {
    kind: "ok",
    text,
    title: title.trim(),
  };
  if (split && badge.kind === "ok") {
    badge.kind = "warn";
  }
  return badge;
}

export function ciRoleBadges(roster, at, accounts, email) {
  if (!roster) {
    return [];
  }
  const roles = roster.ciRoles || [];
  if (!roles.length) {
    const marker = roster.ciTokenGeneratedOn
      ? tokenExpiry("CI token", roster.ciTokenGeneratedOn, "", at)
      : null;
    if (marker && marker.kind === "ok") {
      marker.text += ` \u00b7 ${roster.ciTokenGeneratedOn}`;
    }
    return marker ? [marker] : [];
  }
  return roles.map((role) => buildCiRoleBadge(role, at, accounts, email));
}

export function ciTokenExpiries(roster, at, accounts, email) {
  const groups = {};
  for (const role of roster?.ciRoles || []) {
    if (!role.tokenSetOn) {
      continue;
    }
    const life = tokenLife(role.tokenSetOn, at);
    if (!life?.tone) {
      continue;
    }
    const key = life.expires.toISOString().slice(0, 10);
    if (!groups[key]) {
      groups[key] = { expiresOn: key, tone: life.tone, fallback: [], stop: [] };
    }
    const group = groups[key];
    const bucket =
      role.keySetOn || splitPartner(role, accounts, email) ? group.fallback : group.stop;
    bucket.push(ciRoleLabel(role));
  }
  return Object.keys(groups)
    .sort((a, b) => (a < b ? -1 : a > b ? 1 : 0))
    .map((key) => groups[key]);
}

export function ciExpirySentence(expiry) {
  const past = expiry.tone === "crit";
  const parts = [];
  if (expiry.fallback.length) {
    const lead = past
      ? "these roles now run on their API key only: "
      : "these roles fall back to their API key only: ";
    parts.push(`${lead}${expiry.fallback.join(", ")}`);
  }
  if (expiry.stop.length) {
    const lead = past ? "these roles stopped: " : "these roles stop: ";
    parts.push(`${lead}${expiry.stop.join(", ")}`);
  }
  const head = past
    ? `The CI token expired on ${expiry.expiresOn}; `
    : `When the CI token expires on ${expiry.expiresOn}, `;
  return `${head}${parts.join("; ")}`;
}

export function ciSummary(roster, badges) {
  const count = (roster?.ciRoles || []).length;
  if (!count) {
    return null;
  }
  const kind = badges.some((badge) => badge.kind === "crit")
    ? "crit"
    : badges.some((badge) => badge.kind === "warn")
      ? "warn"
      : "ok";
  const text = `CI \u00b7 ${pluralize(count, "role")}`;
  return {
    kind,
    text,
    title: [text, ...badges.map((badge) => badge.text)].join("\n"),
  };
}

export function removedCiRoles(roles, keep) {
  const removed = roles
    .filter((_, index) => !keep[index])
    .map((role) => ({
      tokenSecret: role.tokenSecret,
      repository: role.repository,
      organization: role.organization,
    }));
  return removed.length ? removed : null;
}

export function changedCiTokenDate(roster, value) {
  const current = roster?.ciTokenGeneratedOn || "";
  if (value === current) {
    return undefined;
  }
  return value || null;
}

export function changedApiCreditResetDay(roster, raw) {
  const trimmed = String(raw ?? "").trim();
  const current = roster?.apiCreditResetDay ?? null;
  if (!trimmed) {
    return current === null ? { changed: false } : { changed: true, value: null };
  }
  const parsed = Number(trimmed);
  if (!/^\d+$/.test(trimmed) || parsed < 1 || parsed > MAX_RESET_DAY_OF_MONTH) {
    return { error: "API credit reset day must be a whole number between 1 and 31." };
  }
  return parsed === current ? { changed: false } : { changed: true, value: parsed };
}

export function apiCreditNotice(roster) {
  if (!roster?.apiCreditExhausted) {
    return null;
  }
  if (roster.apiCreditResetsAt) {
    return `API credit spent \u00b7 resets ${roster.apiCreditResetsAt.slice(0, 10)} UTC`;
  }
  return "API credit spent";
}

export function ciSecretBody(name, where) {
  const trimmedName = (name || "").trim();
  const trimmedWhere = (where || "").trim();
  if (!trimmedName || !trimmedWhere) {
    return null;
  }
  return trimmedWhere.includes("/")
    ? { name: trimmedName, repository: trimmedWhere }
    : { name: trimmedName, organization: trimmedWhere };
}

export function repairOffers(check, accounts) {
  const held = {};
  for (const account of accounts || []) {
    for (const role of account.roster?.ciRoles || []) {
      held[roleKey(role)] = true;
    }
  }
  return (check?.roles || [])
    .filter(
      (role) =>
        role.token === "unclaimed" &&
        !held[`${role.tokenSecret}@${role.organization}`.toLowerCase()],
    )
    .map((role) => ({
      label: `Record ${role.prefix ? role.name.toLowerCase() : role.name} in org ${role.organization} (${role.tokenSecret})`,
      secret: { name: role.tokenSecret, organization: role.organization },
    }));
}

export function repairSecrets(ticked, typed) {
  const secrets = ticked.slice();
  const key = (secret) =>
    `${secret.name}@${secret.repository || secret.organization}`.toLowerCase();
  if (typed && !secrets.some((secret) => key(secret) === key(typed))) {
    secrets.push(typed);
  }
  return secrets.length ? secrets : null;
}

export function ciPanelWords(roster, profile) {
  const browser = roster?.browser;
  return {
    intro:
      "Pick the roles, then Start sign-in opens Anthropic's sign-in in this account's browser profile; paste the code it shows here.",
    detail:
      "The tool runs claude setup-token once and sets each role's token secret from it, and each role's key secret from this account's stored Console key. Neither is shown here or written to disk. A role with a key half needs the Console key stored first (Set API key).",
    start: browser
      ? `Start sign-in (opens ${browserLine(browser, profile)})`
      : "Start sign-in (no browser mapped: you will get a link)",
  };
}

export function ciNoRolesWords(check) {
  if (!check) {
    return "No roles known yet: Check roles reads your organization's role secrets from GitHub, or name a new role below.";
  }
  const failed = (check.failures || []).map(
    (failure) => `org ${failure.organization} (${failure.error})`,
  );
  return failed.length
    ? `Check roles could not read ${failed.join(", ")}: check again, or name a new role below.`
    : "Check roles found no role secrets: name a new role below.";
}

export function keyStoredWords(view, admin) {
  const stored = `Stored in ${view.storedIn} on this machine.`;
  if (admin) {
    return `${stored} It is used only when you click Check API key.`;
  }
  const target = (view.pushesTo || []).length
    ? `API key and roles sends it to ${view.pushesTo.join(", ")}.`
    : "No GitHub secret yet: use Generate CI token and pick a role with a key half.";
  return `${stored} ${target}`;
}

function findRoleHolder(accounts, role) {
  const key = `${role.tokenSecret}@${role.organization}`.toLowerCase();
  const backer = (accounts || []).find((account) =>
    (account.roster?.ciRoles || []).some((held) => roleKey(held) === key),
  );
  return backer ? backer.email : null;
}

function catalogRoleRecord(role) {
  const extra = role.category === "extra";
  return {
    name: extra ? role.tokenSecret : role.prefix,
    prefix: extra ? "" : role.prefix,
    repository: null,
    organization: role.organization,
    tokenSecret: role.tokenSecret,
    keySecret: role.keySecret,
  };
}

function roleItem(role) {
  return role.repository
    ? { tokenSecret: role.tokenSecret, repository: role.repository }
    : { tokenSecret: role.tokenSecret, organization: role.organization };
}

function buildAssignableRole(role, holder) {
  const kindTag = role.keySecret ? "token+key" : "token only";
  const holderTag = holder ? `backed by ${holder}` : "no holder";
  return {
    item: roleItem(role),
    holder,
    keyed: Boolean(role.keySecret),
    name: ciRoleLabel(role),
    where: roleWhere(role),
    label: `${ciRoleLabel(role)} in ${roleWhere(role)} \u00b7 ${kindTag} \u00b7 ${holderTag}`,
  };
}

export function assignableRoles(accounts, check, catalog) {
  const cataloged = catalog?.roles?.length ? catalog.roles : null;
  const seen = {};
  const roles = [];
  function add(role, holder) {
    const key = roleKey(role);
    if (seen[key]) {
      return;
    }
    seen[key] = true;
    roles.push(buildAssignableRole(role, holder));
  }
  for (const role of cataloged || []) {
    add(catalogRoleRecord(role), findRoleHolder(accounts, role));
  }
  for (const account of accounts || []) {
    for (const role of account.roster?.ciRoles || []) {
      add(role, account.email);
    }
  }
  if (!cataloged) {
    for (const role of check?.roles || []) {
      add(role, role.holder || null);
    }
  }
  return roles;
}

export function assignTargets(accounts, check, catalog) {
  const roles = assignableRoles(accounts, check, catalog);
  const cataloged = catalog?.roles?.length ? catalog.roles : null;
  if (!cataloged) {
    return roles;
  }
  const listed = {};
  for (const role of cataloged) {
    listed[`${role.tokenSecret}@${role.organization}`.toLowerCase()] = true;
  }
  return roles.filter((role) => !role.item.repository && listed[roleKey(role.item)]);
}

export function catalogNotice(catalog, at) {
  if (!catalog?.configured) {
    return null;
  }
  if ((catalog.roles || []).length) {
    if (catalog.error && catalog.readAt) {
      return `Using the lane catalog read ${ago(catalog.readAt, at)}; the last re-read failed (${catalog.error}), so writes that send an API key are refused until a re-read works.`;
    }
    return null;
  }
  if (catalog.error) {
    return `The lane catalog could not be read (${catalog.error}), so Generate CI token and API key and roles are refused until it is.`;
  }
  return "The lane catalog has not been read yet; load it to see the roles and which of them take a key.";
}

export function ciPanelChecked(roles, email) {
  return roles.map((role) => role.holder === email);
}

export function meterTicks(account, thresholds) {
  return account?.roster?.backsCiRole ? thresholds || [] : [];
}

export function alertLines(alerts, accounts) {
  const groups = [];
  (alerts || []).forEach((alert, index) => {
    const part = `${alert.window} ${percentText(alert.percent)}, past ${percentText(alert.threshold)}`;
    const kind = alert.level === "critical" ? "crit" : "warn";
    const group = groups.find((candidate) => candidate.account === alert.account);
    if (group) {
      group.parts.push(part);
      if (kind === "crit") {
        group.kind = "crit";
      }
      return;
    }
    const account = (accounts || []).find((candidate) => candidate.email === alert.account);
    const shared = (accounts || []).some(
      (other) =>
        other.email !== alert.account && localPart(other.email) === localPart(alert.account),
    );
    groups.push({
      account: alert.account,
      name: account && !shared ? localPart(alert.account) : alert.account,
      title: account ? displayName(account) : alert.account,
      parts: [part],
      kind,
      first: index,
    });
  });
  return groups.map((group) => ({
    kind: group.kind,
    text: `${group.name} \u00b7 ${group.parts.join(" \u00b7 ")}`,
    title: group.title,
    first: group.first,
  }));
}

export function alertRole(label) {
  const end = label.lastIndexOf(" to best spare ");
  return label.indexOf(ASSIGN_ALERT_PREFIX) === 0 && end > ASSIGN_ALERT_PREFIX.length
    ? label.slice(ASSIGN_ALERT_PREFIX.length, end)
    : label;
}

export function bestSpareActions(alerts, accounts) {
  const seen = {};
  return (alerts || []).map((alert) => {
    if (seen[alert.account]) {
      return [];
    }
    seen[alert.account] = true;
    const find = (email) => (accounts || []).find((candidate) => candidate.email === email);
    const alerted = find(alert.account);
    const spare = alert.bestSpare ? find(alert.bestSpare) : null;
    if (!alerted || !spare?.roster?.ciTokenStoredOn) {
      return [];
    }
    return (alerted.roster?.ciRoles || [])
      .filter((role) => role.tokenSetOn)
      .map((role) => ({
        spare: spare.email,
        body: { role: roleItem(role), halves: "token" },
        label: `Assign ${ciRoleLabel(role)} to best spare ${uniqueName(spare, accounts)}`,
      }));
  });
}

export function newRoleItem(prefix, where, check, tokenOnly) {
  const name = (prefix || "").trim().toUpperCase();
  const place = (where || "").trim();
  if (!name) {
    return null;
  }
  if (place.includes("/")) {
    return {
      error:
        "A role's secrets are set on the organization, never on one repository: name an organization.",
    };
  }
  const item = { prefix: name, organization: place };
  const secrets =
    Array.isArray(tokenOnly) && !tokenOnly.includes(name)
      ? [`${name}_CLAUDE_CODE_OAUTH_TOKEN`, `${name}_CLAUDE_API_KEY`]
      : [`${name}_CLAUDE_CODE_OAUTH_TOKEN`];
  const listed = (secret) =>
    (check?.roles || []).some(
      (role) =>
        (role.organization || "").toLowerCase() === place.toLowerCase() &&
        ((role.hasToken && role.tokenSecret === secret) ||
          (role.hasKey && role.keySecret === secret)),
    );
  const created = secrets.filter((secret) => !listed(secret));
  const kept = secrets.filter(listed);
  const parts = [];
  if (created.length) {
    parts.push(`creates ${created.join(" and ")}, visible to all repositories`);
  }
  if (kept.length) {
    parts.push(
      `sets ${kept.join(" and ")}, keeping who may read ${kept.length > 1 ? "them" : "it"}`,
    );
  }
  return { item, confirm: `In org ${place} this ${parts.join(", and ")}. Go ahead?` };
}

export function typedRoleNeedsKey(prefix, tokenOnly) {
  const name = (prefix || "").trim().toUpperCase();
  return Boolean(name) && Array.isArray(tokenOnly) && !tokenOnly.includes(name);
}

export function limitStopSources(picked, accounts, email) {
  function key(role) {
    const secret = role.tokenSecret || `${role.prefix}_CLAUDE_CODE_OAUTH_TOKEN`;
    return `${secret}@${role.repository || role.organization || ""}`.toLowerCase();
  }
  const wanted = (picked || []).map(key);
  const sources = [];
  for (const other of accounts || []) {
    if (other.email === email || sources.includes(other.email)) {
      continue;
    }
    const holds = (other.roster?.ciRoles || []).some(
      (role) => (role.tokenSetOn || role.keySetOn) && wanted.includes(key(role)),
    );
    if (holds) {
      sources.push(other.email);
    }
  }
  return sources;
}

function accountLimitStopLines(from, account) {
  const known = (account?.usage?.limits || []).filter(
    (limit) =>
      isAccountWindow(limit) &&
      limit.known &&
      (limit.windowReset || typeof limit.percent === "number"),
  );
  if (!known.length) {
    return [
      {
        kind: "warn",
        text: `${from}: no usage read yet, so its limits were not checked.`,
      },
    ];
  }
  const lines = [];
  for (const limit of known) {
    if (limit.windowReset || limit.percent < HIGH_LIMIT_PERCENT) {
      continue;
    }
    const reset = limit.resetsAt ? `, resets ${new Date(limit.resetsAt).toLocaleString()}` : "";
    lines.push({
      kind: "crit",
      text: `${from}: at ${limit.percent}% of its ${limit.label} limit${reset}.`,
    });
  }
  return lines;
}

export function limitStopNotice(sources, accounts) {
  const lines = [];
  for (const from of sources) {
    const account = (accounts || []).find((other) => other.email === from);
    lines.push(...accountLimitStopLines(from, account));
  }
  if (lines.length) {
    lines.push({ kind: "warn", text: "Credit stops on Console keys are not checked." });
  }
  return lines.length ? lines : null;
}

export function limitStopGate(sources, accounts, confirm) {
  const notice = limitStopNotice(sources, accounts);
  return Promise.resolve(notice ? confirm(notice) : true);
}

export function keyRoleChoices(accounts, catalog, email) {
  const cataloged = catalog?.roles?.length ? catalog.roles : null;
  const seen = {};
  const choices = [];
  function holderOf(id) {
    const found = (accounts || []).find((account) =>
      (account.roster?.ciRoles || []).some(
        (held) =>
          held.keySetOn &&
          held.keySecret &&
          `${held.keySecret}@${held.organization}`.toLowerCase() === id,
      ),
    );
    return found ? found.email : null;
  }
  function add(prefix, organization, keySecret) {
    if (!keySecret || !organization) {
      return;
    }
    const id = `${keySecret}@${organization}`.toLowerCase();
    if (seen[id]) {
      return;
    }
    seen[id] = true;
    const holder = holderOf(id);
    choices.push({
      item: { prefix, organization },
      holder,
      checked: holder === email,
      label: `${prefix} in org ${organization} \u00b7 ${keySecret} \u00b7 ${holder ? `key from ${holder}` : "no key yet"}`,
    });
  }
  if (cataloged) {
    for (const role of cataloged) {
      if (role.keyed) {
        add(role.prefix, role.organization, role.keySecret);
      }
    }
  } else {
    for (const account of accounts || []) {
      for (const role of account.roster?.ciRoles || []) {
        add(role.prefix, role.organization, role.keySecret);
      }
    }
  }
  return choices;
}

export function needsAttention(account, at, accounts, dashboard, policy) {
  const age = usageAge(account, at);
  const staleLimit = staleThresholdSeconds(policy?.staleThresholdMinutes);
  const chip = stateChip(account, at, dashboard);
  const near = account.standing === "usable" ? nearestLimit(account.usage.limits) : null;
  const badChip = ["error", "needs login", "login expired", "login paused"].includes(chip);
  const hasFlag = Boolean(
    account.cliLoggedOut || account.browserProfileWarning || account.roster?.apiCreditExhausted,
  );
  const hasHealthIssue = Boolean(
    (near && meterTone(near) === "crit") ||
      badChip ||
      loginSoon(account, at) ||
      (age !== null && age > staleLimit),
  );
  return (
    hasFlag ||
    hasHealthIssue ||
    isRefreshError(account) ||
    ciTokenExpiries(account.roster, at, accounts, account.email).length > 0
  );
}

export function shows(account, show, ctx = {}) {
  if (show === "usable") {
    return account.standing === "usable";
  }
  if (show === "spent") {
    return spent(account);
  }
  if (show === "paused") {
    return account.standing === "paused" || Boolean(account.roster?.paused);
  }
  if (show === "attention") {
    return needsAttention(account, ctx.at, ctx.accounts, ctx.dashboard, ctx.policy);
  }
  return true;
}

export function filterCounts(accounts, at, dashboard, policy) {
  const counts = {};
  const ctx = { at, accounts, dashboard, policy };
  for (const show of viewShowList()) {
    counts[show] = accounts.filter((account) => shows(account, show, ctx)).length;
  }
  return counts;
}

function windowReset(account, kind) {
  const limit = account.usage.limits.find((candidate) => candidate.kind === kind);
  return limit?.resetsAt && !limit.windowReset ? limit.resetsAt : null;
}

function orderResetAt(account, order) {
  if (order === "reset7") {
    return windowReset(account, "weekly_all");
  }
  if (order === "reset5") {
    return windowReset(account, "session");
  }
  return account.nextResetAt || null;
}

function orderRank(account, order, resetAt) {
  if (order === "reset7" || order === "reset5") {
    return resetAt ? Date.parse(resetAt) : null;
  }
  if (order === "left") {
    const room = headroom(account);
    return room === null ? null : -room;
  }
  if (order === "name") {
    return `${displayName(account).toLowerCase()}\u0000${account.email}`;
  }
  return null;
}

function compareRank(left, right) {
  if (left === right) {
    return 0;
  }
  if (left === null) {
    return 1;
  }
  if (right === null) {
    return -1;
  }
  return left < right ? -1 : 1;
}

export function arrange(accounts, view, at, dashboard, policy) {
  const order = view.order || view.sort || "burn";
  const show = view.show || view.statusFilter || "all";
  const group = !(typeof view.group === "boolean" && !view.group);
  const runs = [];
  const rows = accounts.map((account, index) => {
    const key = groupOf(account);
    if (!runs.length || runs[runs.length - 1].key !== key) {
      runs.push({ key, model: account.limitedModel || null, count: 0 });
    }
    const resetAt = orderResetAt(account, order);
    const rank = orderRank(account, order, resetAt);
    const hidden = !shows(account, show, { at, accounts, dashboard, policy });
    if (!hidden) {
      runs[runs.length - 1].count += 1;
    }
    return { account, index, run: runs.length - 1, rank, hidden, resetAt };
  });
  rows.sort(
    (a, b) => (group ? a.run - b.run : 0) || compareRank(a.rank, b.rank) || a.index - b.index,
  );
  const items = [];
  let last = -1;
  for (const row of rows) {
    if (group && row.run !== last) {
      const run = runs[row.run];
      items.push({
        group: groupHeading(run.key, run.count, order, run.model),
        hidden: run.count === 0,
      });
      last = row.run;
    }
    items.push({ account: row.account, hidden: row.hidden, resetAt: row.resetAt });
  }
  return items;
}

function staleUsageNotices(account, at, staleThresholdMinutes) {
  const age = usageAge(account, at);
  const staleLimit = staleThresholdSeconds(staleThresholdMinutes);
  if (age === null || age <= staleLimit) {
    return [];
  }
  const dated = [];
  if (account.usage.source && stale(account.usage.capturedAt, at, staleThresholdMinutes)) {
    dated.push(asOf(account.usage.capturedAt, account.usage.source, at, staleThresholdMinutes));
  }
  for (const limit of account.usage.limits) {
    if (limit.source && stale(limit.capturedAt, at, staleThresholdMinutes)) {
      dated.push(
        `${limit.label} ${asOf(limit.capturedAt, limit.source, at, staleThresholdMinutes)}`,
      );
    }
  }
  return dated.length ? dated : [`read ${span(age)} ago, may be out of date; refresh to update`];
}

const MAX_SIGN_IN_CODE_LENGTH = 256;
const EMAIL_OTP_CODE = /^\d(?:[\s-]?\d){3,7}$/;
const SIGN_IN_CODE_TOKEN = /^[A-Za-z0-9._~+/=-]+#[A-Za-z0-9._~+/=-]+$/;

function hasControlChar(text) {
  for (let i = 0; i < text.length; i += 1) {
    const code = text.charCodeAt(i);
    if (code < 32 || code === 127) {
      return true;
    }
  }
  return false;
}

export function validateSignInCode(raw) {
  const trimmed = String(raw || "").trim();
  if (!trimmed) {
    return { error: "Paste the sign-in code from the browser page first." };
  }
  if (trimmed.length > MAX_SIGN_IN_CODE_LENGTH) {
    return { error: "That is longer than any sign-in code; paste just the code." };
  }
  if (hasControlChar(trimmed)) {
    return { error: "A sign-in code holds no line breaks or control characters." };
  }
  if (EMAIL_OTP_CODE.test(trimmed)) {
    return {
      error:
        "That looks like the 6-digit email verification code. Enter it in the browser first, then paste the longer code#state shown after you sign in.",
    };
  }
  if (/^https?:\/\//i.test(trimmed)) {
    return {
      error:
        "That looks like a web address, not a sign-in code. Open it in the browser and paste the code#state shown after you sign in.",
    };
  }
  if (/\s/.test(trimmed)) {
    return {
      error: "A sign-in code contains no spaces. Paste just the code#state from the browser.",
    };
  }
  const sep = trimmed.indexOf("#");
  if (sep <= 0 || sep === trimmed.length - 1 || trimmed.indexOf("#", sep + 1) !== -1) {
    return {
      error:
        "A sign-in code has two parts separated by # (code#state). Copy the whole code from the browser.",
    };
  }
  if (!SIGN_IN_CODE_TOKEN.test(trimmed)) {
    return {
      error:
        "That does not look like a valid sign-in code. Copy just the code#state from the browser.",
    };
  }
  return { code: trimmed };
}

export function rowNotices(account, dashboard, at, accounts, policy) {
  const notices = [];
  if (account.cliLoggedOut) {
    notices.push(account.cliLoggedOut);
  }
  notices.push(...staleUsageNotices(account, at, policy?.staleThresholdMinutes));
  if (isRefreshError(account)) {
    notices.push(refreshState(account, dashboard));
  }
  const loginText = loginSoon(account, at) ? loginLine(account, at) : null;
  if (loginText) {
    notices.push(loginText);
  }
  if (account.browserProfileWarning) {
    notices.push(account.browserProfileWarning);
  }
  const creditNotice = apiCreditNotice(account.roster);
  if (creditNotice) {
    notices.push(creditNotice);
  }
  for (const expiry of ciTokenExpiries(account.roster, at, accounts, account.email)) {
    notices.push(ciExpirySentence(expiry));
  }
  return notices;
}
