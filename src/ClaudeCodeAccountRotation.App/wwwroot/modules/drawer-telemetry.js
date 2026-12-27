import { appendFact, el, profileCardLabel } from "./dom.js";
import {
  asOfParts,
  browserLine,
  capitalizeBrowser,
  creditsValue,
  isAccountWindow,
  loginLine,
  loginSoon,
  reading,
  refreshState,
  resetLine,
  resetTitle,
  sentence,
  stale,
  unbroken,
} from "./domain.js";
import {
  buildApiKeyPanel,
  buildGenerateCiTokenPanel,
  buildLoginCodePanel,
  buildQuickAssignPanel,
  buildStoreCiTokenPanel,
} from "./drawer-secrets.js";
import {
  apiCreditNotice,
  apiKeyBadge,
  ciExpirySentence,
  ciRoleBadges,
  ciTokenBadge,
  ciTokenExpiries,
} from "./roles.js";
import { buildSharedProfileExplainer } from "./ui/explainer.js";

function capitalizeFirst(text) {
  const raw = String(text || "");
  if (!raw) {
    return raw;
  }
  return raw.charAt(0).toUpperCase() + raw.slice(1);
}

function appendUsageLimitRows(list, limits, at) {
  for (const limit of limits) {
    if (!limit.known && !isAccountWindow(limit)) {
      continue;
    }
    const reset = resetLine(limit, at);
    const rawVal = `${reading(limit)}${reset ? ` (${reset})` : ""}`;
    const dd = appendFact(list, limit.label, unbroken(capitalizeFirst(rawVal)));
    if (limit.resetsAt) {
      dd.title = resetTitle(limit.resetsAt);
    }
  }
}

function appendAccountMetaRows({ list, account, dashboard, at, profiles, policy }) {
  if (account.usage.credits) {
    appendFact(list, "Extra usage", creditsValue(account.usage.credits));
  }
  if (account.usage.source) {
    const staleMinutes = policy?.staleThresholdMinutes;
    const parts = asOfParts(account.usage.capturedAt, account.usage.source, at, staleMinutes);
    const prefix = capitalizeFirst(parts.prefix);
    const fresh = `${prefix}${parts.ageText}${parts.suffix}`;
    const tone = stale(account.usage.capturedAt, at, staleMinutes) ? "stale" : "";
    const dd = appendFact(list, "Usage read", unbroken(fresh), tone);
    if (account.usage.capturedAt) {
      dd.dataset.liveAgo = account.usage.capturedAt;
      dd.dataset.liveAgoPrefix = prefix;
      dd.dataset.liveAgoSuffix = parts.suffix;
    }
  }
  const login = loginLine(account, at);
  if (login) {
    const dd = appendFact(
      list,
      "Login",
      unbroken(capitalizeFirst(login)),
      loginSoon(account, at) ? "warn" : "",
    );
    if (account.loginExpiresAt) {
      dd.title = new Date(account.loginExpiresAt).toLocaleString();
    }
  }
  appendRosterMetaRows(list, account, dashboard, profiles);
}

function appendRosterMetaRows(list, account, dashboard, profiles) {
  const roster = account.roster;
  if (roster?.browser) {
    const profileName = roster.browserProfileDirectory
      ? profileCardLabel(profiles, roster.browser, roster.browserProfileDirectory)
      : null;
    appendFact(list, "Browser", browserLine(capitalizeBrowser(roster.browser), profileName));
  }
  const rState = refreshState(account, dashboard);
  if (rState) {
    appendFact(list, "Refresh", rState);
  }
  if (roster?.notes) {
    appendFact(list, "Notes", roster.notes);
  }
}

function appendTelemetryBadges(sec, account, dashboard, at) {
  const roster = account.roster;
  const badges = el("div", "drawer-badges");
  for (const b of ciRoleBadges(roster, at, dashboard.accounts, account.email)) {
    const pill = badges.appendChild(el("span", `badge ci ${b.kind}`, b.text));
    pill.title = b.title;
  }
  for (const storedBadge of [ciTokenBadge(roster), apiKeyBadge(roster)]) {
    if (storedBadge) {
      const pill = badges.appendChild(el("span", "badge stored", storedBadge.text));
      pill.title = storedBadge.title;
    }
  }
  if (badges.children.length) {
    sec.appendChild(badges);
  }
}

export function buildTelemetrySection(account, dashboard, at, profiles, policy) {
  const sec = el("section", "drawer-section");
  sec.appendChild(el("h3", "section-label", "Usage and status"));

  const say = sentence(account, at, dashboard, policy?.staleThresholdMinutes);
  sec.appendChild(el("p", `say ${say.kind}`, unbroken(say.text)));
  if (account.cliLoggedOut) {
    sec.appendChild(el("p", "cli-logout", account.cliLoggedOut));
  }

  const list = el("dl", "kv-list");
  appendUsageLimitRows(list, account.usage.limits, at);
  appendAccountMetaRows({ list, account, dashboard, at, profiles, policy });
  sec.appendChild(list);

  if (account.browserProfileWarning) {
    const warnRow = el("div", "say-with-explainer");
    warnRow.appendChild(el("p", "say warn", account.browserProfileWarning));
    warnRow.appendChild(buildSharedProfileExplainer());
    sec.appendChild(warnRow);
  }
  const creditNotice = apiCreditNotice(account.roster);
  if (creditNotice) {
    sec.appendChild(el("p", "say warn", creditNotice));
  }
  for (const expiry of ciTokenExpiries(account.roster, at, dashboard.accounts, account.email)) {
    sec.appendChild(el("p", `say ${expiry.tone}`, ciExpirySentence(expiry)));
  }
  appendTelemetryBadges(sec, account, dashboard, at);
  return sec;
}

export function buildActiveSubpanel(options) {
  const {
    subpanel,
    loginSession,
    ciGenSession,
    ctx,
    onSessionStarted,
    onCloseSubpanel,
    onRerender,
    onSwitchToAdmin,
    signal,
  } = options;
  const { account, dashboard, api } = ctx;
  if (subpanel === "login" && loginSession?.email === account.email) {
    return buildLoginCodePanel(account.email, loginSession.session, api, onCloseSubpanel);
  }
  if (subpanel === "generate-ci") {
    return buildGenerateCiTokenPanel({
      account,
      dashboard,
      api,
      activeSession: ciGenSession?.email === account.email ? ciGenSession.session : null,
      onSessionStarted,
      onClose: onCloseSubpanel,
      onRerender,
      signal,
    });
  }
  if (subpanel === "store-ci") {
    return buildStoreCiTokenPanel(account, api, onCloseSubpanel);
  }
  if (subpanel === "api-key" || subpanel === "admin-key") {
    return buildApiKeyPanel({
      account,
      admin: subpanel === "admin-key",
      dashboard,
      api,
      onClose: onCloseSubpanel,
      onRerender,
      onSwitchToAdmin,
    });
  }
  if (subpanel === "quick-assign") {
    return buildQuickAssignPanel({
      account,
      dashboard,
      api,
      onClose: onCloseSubpanel,
      onRerender,
    });
  }
  return null;
}
