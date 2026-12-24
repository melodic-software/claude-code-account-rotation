import { headroom, pluralize } from "./domain.js";
import {
  isOnlineHolder,
  localNativeSideLabel,
  peerMachineId,
  shortSideLabel,
} from "./fleet-domain.js";

export const SEND_CHOICES = [
  { value: "both", label: "Token + key" },
  { value: "token", label: "Token only" },
  { value: "key", label: "Key only" },
];

const ROLE_ACRONYMS = { pr: "PR", ci: "CI", api: "API" };

export function refused(body) {
  const detail = String(body?.message || body?.error || body?.refusal || "").trim();
  return detail || "Could not complete action. Try again or check Fleet diagnostics.";
}

export function costSettingsBody(autoReload, extraUsage, email) {
  if (!autoReload || !extraUsage) {
    return {
      error: `Answer both: is auto-reload off, and is extra usage off, for ${email}?`,
    };
  }
  if (autoReload === "on" || extraUsage === "on") {
    return {
      error: `Turn auto-reload and extra usage off for ${email} first: no lane key is sent while either is on.`,
    };
  }
  return { costSettings: { autoReload, extraUsage } };
}

export function apiKeyBody(pasted) {
  const key = (pasted || "").trim();
  return key ? { key } : null;
}

export function ciTokenValueBody(value) {
  const token = String(value || "").trim();
  return token ? { token } : null;
}

export function keptKeyToast(done, result) {
  if (!result.ok) {
    return { text: refused(result.body), kind: "error" };
  }
  const warning = result.body?.warning;
  return warning ? { text: `${done}. ${warning}`, kind: "warn" } : { text: done, kind: "ok" };
}

export function ciTokenBadge(roster) {
  const setOn = roster?.ciTokenStoredOn;
  return setOn
    ? {
        text: "CI token",
        title: `CI token stored in this machine's OS store on ${setOn}; Assign to role can send it.`,
      }
    : null;
}

export function apiKeyBadge(roster) {
  const setOn = roster?.consoleApiKeySetOn;
  return setOn
    ? {
        text: "API key",
        title: `Console API key stored in this machine's OS store on ${setOn}.`,
      }
    : null;
}

export function apiKeyCheckToast(result) {
  if (!result.ok) {
    return { text: refused(result.body), kind: "error" };
  }
  const view = result.body;
  if (view.outcome !== "found") {
    return {
      text: `Cannot tell which listed key is this account's Console API key: ${view.reason}.`,
      kind: "warn",
    };
  }
  const named = `The Console API key${view.name ? ` "${view.name}"` : ""}`;
  const expires = view.expiresAt ? String(view.expiresAt).slice(0, 10) : null;
  if (view.flag === "archived" || view.flag === "inactive") {
    return { text: `${named} is ${view.flag}.`, kind: "error" };
  }
  if (view.flag === "expired") {
    return { text: `${named} has expired${expires ? ` (${expires})` : ""}.`, kind: "error" };
  }
  if (view.flag === "expiresSoon") {
    return { text: `${named} expires on ${expires}.`, kind: "warn" };
  }
  return {
    text: `${named} is ${view.status}${expires ? `, expiring ${expires}` : ""}.`,
    kind: "ok",
  };
}

export function assignHalves(roster, role) {
  const token = Boolean(roster?.ciTokenStoredOn);
  const key = Boolean(roster?.consoleApiKeySetOn) && Boolean(role?.keyed);
  const available = { both: token && key, token, key };
  const choices = SEND_CHOICES.filter((choice) => available[choice.value]);
  const missing = [];
  if (!token) {
    missing.push("no CI token is stored (Generate CI token or Store CI token)");
  }
  if (role?.keyed && !roster?.consoleApiKeySetOn) {
    missing.push("no API key is stored (Set API key)");
  }
  if (role && !role.keyed && roster?.consoleApiKeySetOn) {
    missing.push("the key, since this role's lanes read a token only (lane catalog)");
  }
  return { choices, why: missing.length ? missing.join("; ") : null };
}

export function roleKey(role) {
  return `${role.tokenSecret}@${role.repository || role.organization}`.toLowerCase();
}

function accountHoldsHalf(account, item, half) {
  const key = roleKey(item);
  return (account?.roster?.ciRoles || []).some(
    (held) => Boolean(held[half]) && roleKey(held) === key,
  );
}

function missingAssignHalves(chosen, roster, token, key) {
  const missing = [];
  if (!chosen) {
    return missing;
  }
  if (token && !roster.ciTokenStoredOn) {
    missing.push("no CI token stored");
  }
  if (key && !roster.consoleApiKeySetOn) {
    missing.push("no API key stored");
  }
  return missing;
}

function buildAssignRow(role, chosen, send, accounts) {
  const account = chosen ? (accounts || []).find((candidate) => candidate.email === chosen) : null;
  const roster = account?.roster || {};
  const halves = role.keyed ? send || "both" : "token";
  const token = halves !== "key";
  const key = halves !== "token";
  const missing = missingAssignHalves(chosen, roster, token, key);
  const held =
    (!token || accountHoldsHalf(account, role.item, "tokenSetOn")) &&
    (!key || accountHoldsHalf(account, role.item, "keySetOn"));
  return {
    role,
    current: role.holder || null,
    chosen,
    changed: Boolean(chosen) && !held,
    halves,
    missing,
  };
}

export function assignRows(accounts, roles, choices, sends) {
  return (roles || []).map((role, index) =>
    buildAssignRow(role, (choices || [])[index] || null, (sends || [])[index], accounts),
  );
}

export function jobRowView(row) {
  const states = {
    pending: { label: "Pending", tone: "paused" },
    sending: { label: "Sending", tone: "" },
    sent: { label: "Sent", tone: "ok" },
    failed: { label: "Failed", tone: "crit" },
    notSent: { label: "Not sent", tone: "warn" },
  };
  const state = states[row.state] || { label: row.state, tone: "" };
  const full = state.label + (row.message ? `: ${row.message}` : "");
  if (row.state === "sent") {
    return { text: state.label, tone: state.tone, title: full };
  }
  return { text: full, tone: state.tone, title: "" };
}

export function jobSummary(job) {
  const count = (job.rows || []).length;
  const only = count === 1 ? job.rows[0] : null;
  if (job.failedRows && only?.message) {
    return { text: `Role change failed: ${only.message}`, tone: "warn" };
  }
  if (job.failedRows) {
    return { text: `${job.failedRows} of ${count} role changes failed.`, tone: "warn" };
  }
  return {
    text: `Applied ${pluralize(count, "role change")}.`,
    tone: "ok",
  };
}

export function seedValue(accounts, last, liveHolders, guard) {
  const list = accounts || [];
  const emails = list.map((account) => account.email);
  if (emails.includes(last)) {
    return last;
  }
  if (guard && liveHolders) {
    const nonLive = list.filter((account) => !liveHolders[account.email]);
    const usable = nonLive
      .filter(
        (account) =>
          !account.roster?.paused &&
          !account.roster?.apiCreditExhausted &&
          account.standing === "usable",
      )
      .sort((a, b) => {
        const ciDiff =
          Number(Boolean(b.roster?.ciTokenStoredOn)) - Number(Boolean(a.roster?.ciTokenStoredOn));
        if (ciDiff !== 0) {
          return ciDiff;
        }
        return (headroom(b) ?? -1) - (headroom(a) ?? -1);
      });
    if (usable.length) {
      return usable[0].email;
    }
    if (nonLive.length) {
      return nonLive[0].email;
    }
  }
  return emails[0] || "";
}

export function applyState(rows) {
  const changed = (rows || []).filter((row) => row.changed);
  const short = changed.some((row) => row.missing.length > 0);
  return {
    count: changed.length,
    text: `Apply ${pluralize(changed.length, "change")}`,
    disabled: !changed.length || short,
  };
}

export function keyAccounts(rows) {
  const keyed = (rows || []).filter((row) => row.changed && row.halves !== "token");
  return [...new Set(keyed.map((row) => row.chosen))];
}

export function batchBody(rows, costs, options) {
  const costSettings = {};
  for (const email of keyAccounts(rows)) {
    const reading = costs?.[email] || {};
    const answered = costSettingsBody(reading.autoReload, reading.extraUsage, email);
    if (answered.error) {
      return { error: answered.error };
    }
    costSettings[email] = answered.costSettings;
  }
  const body = {
    rows: (rows || [])
      .filter((row) => row.changed)
      .map((row) => ({ account: row.chosen, role: row.role.item, halves: row.halves })),
    costSettings,
  };
  if (options && typeof options.allowLiveOverlap === "boolean") {
    body.allowLiveOverlap = options.allowLiveOverlap;
  }
  return body;
}

export function roleTitle(name) {
  const base = String(name || "").replace(/_?CLAUDE_CODE_OAUTH_TOKEN$/i, "");
  if (!base) {
    return "Default token";
  }
  const text = base
    .toLowerCase()
    .split(/[_\s]+/)
    .filter(Boolean)
    .map((word) => ROLE_ACRONYMS[word] || word)
    .join(" ");
  return text.charAt(0).toUpperCase() + text.slice(1);
}

function collectGroupIndexes(roles, where, keyed) {
  const indexes = [];
  roles.forEach((role, index) => {
    if (role.where === where && Boolean(role.keyed) === keyed) {
      indexes.push(index);
    }
  });
  return indexes;
}

export function assignGroups(roles) {
  const list = roles || [];
  const places = [...new Set(list.map((role) => role.where))];
  const groups = [];
  for (const where of places) {
    const prefix = places.length > 1 ? `${where} \u00b7 ` : "";
    for (const keyed of [true, false]) {
      const indexes = collectGroupIndexes(list, where, keyed);
      if (indexes.length) {
        groups.push({
          title: `${prefix}${keyed ? "Token + key" : "Token only"}`,
          indexes,
        });
      }
    }
  }
  return groups;
}

export function changeSummary(rows) {
  const changed = (rows || []).filter((row) => row.changed);
  if (!changed.length) {
    return "No changes yet.";
  }
  const counts = {};
  for (const row of changed) {
    counts[row.halves] = (counts[row.halves] || 0) + 1;
  }
  const parts = SEND_CHOICES.filter((choice) => counts[choice.value]).map(
    (choice) => `${counts[choice.value]} ${choice.label.toLowerCase()}`,
  );
  return `Sends ${parts.join(", ")}.`;
}

export function seededChoices(roles, email, send, prior) {
  return (roles || []).map((role, index) =>
    role.keyed || send !== "key" ? email || null : (prior || [])[index] || null,
  );
}

const ROLE_CHECK_WORDS = {
  ok: "OK",
  changed: "changed outside the tool",
  unknown: "unknown",
  missing: "missing",
  unclaimed: "unclaimed",
};

const ROLE_CHECK_REASONS = {
  noInstant: "unknown (only the day it was set is recorded, and GitHub shows that same day)",
  olderThanWrite: "unknown (GitHub lists it as older than the tool's write)",
  noListedTime: "unknown (GitHub listed no readable update time)",
};

function verdictLabel(state, reason) {
  if (state === "unknown" && ROLE_CHECK_REASONS[reason]) {
    return ROLE_CHECK_REASONS[reason];
  }
  return ROLE_CHECK_WORDS[state] || state;
}

function roleCheckKind(values) {
  if (values.some((value) => value === "changed" || value === "missing")) {
    return "crit";
  }
  if (values.some((value) => value === "unclaimed" || value === "unknown")) {
    return "warn";
  }
  return "ok";
}

function formatRoleCheckEntry(role) {
  const halves =
    [role.hasToken ? "token" : null, role.hasKey ? "key" : null].filter(Boolean).join("+") ||
    "no secrets";
  const verdicts = [
    ["token", role.token, role.tokenReason],
    ["key", role.key, role.keyReason],
  ].filter((pair) => pair[1]);
  const verdictParts = verdicts.map((pair) => `${pair[0]}: ${verdictLabel(pair[1], pair[2])}`);
  const verdictText = verdictParts.map((part) => ` \u00b7 ${part}`).join("");
  const roleName = role.prefix ? role.name.toLowerCase() : role.name;
  const text = `${roleName} in org ${role.organization} \u00b7 ${halves} \u00b7 ${role.holder || "no holder"}${verdictText}`;
  return {
    kind: roleCheckKind(verdicts.map((pair) => pair[1])),
    text,
    title: `${role.tokenSecret}${role.keySecret ? ` and ${role.keySecret}` : ""}`,
    roleName,
    organization: role.organization,
    halves,
    holder: role.holder || "No holder",
    verdictSummary: verdictParts.join(" \u00b7 ") || "OK",
  };
}

export function roleCheckLines(view) {
  const lines = (view.roles || []).map(formatRoleCheckEntry);
  for (const failure of view.failures || []) {
    lines.push({
      kind: "crit",
      text: `org ${failure.organization} could not be read: ${failure.error}`,
      title: "",
    });
  }
  for (const role of view.released || []) {
    lines.push({
      kind: "ok",
      text: `Removed ${role} from the roster: the lane catalog no longer lists it and neither of its secrets is left.`,
      title: "",
    });
  }
  return lines;
}

function killSwitchFriendlyName(name) {
  const stripped = String(name || "").replace(/_(?:DISABLED|ENABLED)$/i, "");
  return (stripped || String(name || ""))
    .toLowerCase()
    .split("_")
    .filter(Boolean)
    .map(
      (part, idx) =>
        ROLE_ACRONYMS[part] || (idx === 0 ? part.charAt(0).toUpperCase() + part.slice(1) : part),
    )
    .join(" ");
}

function killSwitchBadge(item) {
  if (item.error) {
    return "Error";
  }
  if (item.state === "running") {
    return "Running";
  }
  if (item.state === "stopped") {
    return "Stopped";
  }
  if (item.state === "not set") {
    return "Not set";
  }
  if (item.state === "unexpected value") {
    return "Unexpected value";
  }
  return item.state ? item.state.charAt(0).toUpperCase() + item.state.slice(1) : "OK";
}

function killSwitchDetail(item) {
  if (item.error) {
    return `Could not be read: ${item.error}`;
  }
  if (item.state === "not set") {
    return `${item.name} is not set, or not visible to this sign-in`;
  }
  return `${item.name}=${item.exists ? item.value : "not set"}`;
}

function killSwitchToggle(item) {
  const canToggle =
    item.writable && item.scope === "organization" && item.exists && item.state && item.toggleValue;
  if (!canToggle) {
    return null;
  }
  const verb = item.state === "stopped" ? "Resume" : "Pause";
  const friendly = killSwitchFriendlyName(item.name);
  return {
    label: `${verb} ${friendly}`,
    verb,
    question: `Sets org variable ${item.name}=${item.toggleValue} in ${item.owner} while keeping current repository visibility.`,
    body: { org: item.owner, name: item.name, value: item.toggleValue },
  };
}

function killSwitchKind(item) {
  if (item.error) {
    return "crit";
  }
  return item.state === "running" ? "ok" : "warn";
}

export function killSwitchRows(view) {
  return (view.killSwitches || []).map((item) => {
    const where = item.scope === "repository" ? ` in ${item.owner}` : ` in org ${item.owner}`;
    const readOnly = item.writable ? "" : " \u00b7 read-only";
    const statusText = killSwitchBadge(item);
    const statusDetail = killSwitchDetail(item);
    const rawValue = item.error ? "unknown" : item.exists ? item.value : "not set";
    return {
      kind: killSwitchKind(item),
      text: `${item.name}${where} \u00b7 ${statusText} (${rawValue})${readOnly}`,
      toggle: killSwitchToggle(item),
      name: item.name,
      label: killSwitchFriendlyName(item.name),
      owner: item.owner,
      scope: item.scope || "organization",
      state: item.state || (item.error ? "error" : "not set"),
      value: rawValue,
      statusText,
      statusDetail,
      error: item.error || null,
      writable: Boolean(item.writable),
    };
  });
}

export async function toggleKillSwitch(toggle, ask, post) {
  if (!toggle || !(await ask(toggle.question))) {
    return null;
  }
  return post("/api/kill-switches", "POST", toggle.body);
}

function addHolderTag(holders, email, tag) {
  if (!email || !tag) {
    return;
  }
  holders[email] = holders[email] || [];
  if (!holders[email].includes(tag)) {
    holders[email].push(tag);
  }
}

function normalizeActiveHolderTag(raw) {
  const text = String(raw || "").trim();
  if (!text) {
    return "";
  }
  return text.includes("\u00b7") ? text : shortSideLabel(text);
}

function recordAccountHolders(holders, account, nativeLabel, dashboard) {
  if (account.isLive && !account.cliLoggedOut) {
    addHolderTag(holders, account.email, nativeLabel);
  }
  const structured = Array.isArray(account.holders) ? account.holders : [];
  if (structured.length > 0) {
    for (const holder of structured) {
      if (!isOnlineHolder(holder, dashboard)) {
        continue;
      }
      const sideText = shortSideLabel(holder.side);
      const tag = holder.isLocal
        ? sideText
        : `${holder.machineLabel || holder.machineId} \u00b7 ${sideText}`;
      addHolderTag(holders, account.email, tag);
    }
    return;
  }
  for (const raw of account.activeHolders || []) {
    addHolderTag(holders, account.email, normalizeActiveHolderTag(raw));
  }
}

function recordRemotePeerHolders(holders, remotePeers) {
  for (const peer of remotePeers || []) {
    if (!peer.online || peer.paused) {
      continue;
    }
    const peerLabel = peer.label || peerMachineId(peer);
    for (const side of peer.sides || []) {
      if (side.online && side.liveAccount) {
        addHolderTag(holders, side.liveAccount, `${peerLabel} \u00b7 ${shortSideLabel(side.side)}`);
      }
    }
  }
}

export function liveHoldersMap(accounts, sides, dashboard) {
  const holders = {};
  const nativeLabel = localNativeSideLabel(dashboard);
  for (const account of accounts || []) {
    recordAccountHolders(holders, account, nativeLabel, dashboard);
  }
  for (const side of sides || []) {
    if (side.online && side.liveAccount) {
      addHolderTag(holders, side.liveAccount, shortSideLabel(side.side));
    }
  }
  recordRemotePeerHolders(holders, dashboard?.remotePeers);
  return holders;
}

export function smartFillAssignments(accounts, roles, sides, guard, dashboard) {
  const holders = liveHoldersMap(accounts, sides, dashboard);
  const roleList = roles || [];
  if (!roleList.length) {
    return [];
  }
  function isEligible(account, needsKey) {
    const roster = account.roster || {};
    if (!roster.ciTokenStoredOn) {
      return false;
    }
    if (needsKey && !roster.consoleApiKeySetOn) {
      return false;
    }
    if (roster.paused || roster.apiCreditExhausted) {
      return false;
    }
    if (guard && holders[account.email]) {
      return false;
    }
    return account.standing === "usable";
  }
  function pickBest(needsKey) {
    const candidates = (accounts || []).filter((account) => isEligible(account, needsKey));
    if (!candidates.length) {
      return null;
    }
    const ranked = candidates
      .map((account, index) => ({
        account,
        index,
        room: headroom(account) ?? -1,
      }))
      .sort((a, b) => {
        if (a.room <= 0 && b.room > 0) {
          return 1;
        }
        if (b.room <= 0 && a.room > 0) {
          return -1;
        }
        return a.index - b.index || b.room - a.room;
      });
    return ranked[0].account.email;
  }
  const hasKeyed = roleList.some((role) => role.keyed);
  const singlePack = pickBest(hasKeyed);
  if (singlePack) {
    return roleList.map(() => singlePack);
  }
  const bestKeyed = hasKeyed ? pickBest(true) : null;
  const bestToken = pickBest(false);
  return roleList.map((role) => (role.keyed ? bestKeyed : bestToken));
}
