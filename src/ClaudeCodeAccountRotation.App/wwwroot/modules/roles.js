import { refused } from "./assign-logic.js";
import {
  asOf,
  displayName,
  groupHeading,
  groupOf,
  headroom,
  isRefreshError,
  loginLine,
  loginSoon,
  meterTone,
  nearestLimit,
  refreshState,
  span,
  spent,
  stale,
  staleThresholdSeconds,
  stateChip,
  usageAge,
  viewShowList,
} from "./domain.js";
import { apiCreditNotice, ciExpirySentence, ciTokenExpiries } from "./roles-ci.js";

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
export {
  alertLines,
  alertRole,
  apiCreditNotice,
  assignableRoles,
  assignTargets,
  bestSpareActions,
  catalogNotice,
  changedApiCreditResetDay,
  changedCiTokenDate,
  ciExpirySentence,
  ciNoRolesWords,
  ciPanelChecked,
  ciPanelWords,
  ciRoleBadges,
  ciSecretBody,
  ciSummary,
  ciTokenExpiries,
  keyRoleChoices,
  keyStoredWords,
  limitStopGate,
  limitStopNotice,
  limitStopSources,
  meterTicks,
  newRoleItem,
  removedCiRoles,
  repairOffers,
  repairSecrets,
  typedRoleNeedsKey,
} from "./roles-ci.js";

export function toastResult(api, res, okText) {
  api.showToast?.(res.ok ? okText : refused(res.body), res.ok ? "ok" : "error");
}

export function needsAttention(account, at, accounts, dashboard, policy) {
  const age = usageAge(account, at);
  const staleLimit = staleThresholdSeconds(policy?.staleThresholdMinutes);
  const chip = stateChip(account, at, dashboard);
  const near = account.standing === "usable" ? nearestLimit(account.usage.limits) : null;
  const badChip =
    chip !== null && ["error", "needs login", "login expired", "login paused"].includes(chip);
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
