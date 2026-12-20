import {
  accountFields,
  actionButton,
  el,
  labeled,
  profileCardLabel,
  wrappableEmail,
} from "./dom.js";
import {
  asOf,
  browserLine,
  creditsLine,
  displayName,
  localPart,
  loginLine,
  loginOffered,
  loginSoon,
  reading,
  refreshState,
  resetLine,
  resetTitle,
  roleWhere,
  sentence,
  shortSideLabel,
  sideLabel,
  stale,
  switchBlocked,
  unbroken,
} from "./domain.js";
import {
  buildApiKeyPanel,
  buildGenerateCiTokenPanel,
  buildLoginCodePanel,
  buildQuickAssignPanel,
  buildStoreCiTokenPanel,
} from "./drawer-secrets.js";
import { buildSessionsSection } from "./drawer-sessions.js";
import { icon } from "./icons.js";
import {
  apiCreditNotice,
  apiKeyBadge,
  changedApiCreditResetDay,
  changedCiTokenDate,
  ciExpirySentence,
  ciRoleBadges,
  ciSecretBody,
  ciTokenBadge,
  ciTokenExpiries,
  refused,
  removedCiRoles,
  repairOffers,
  repairSecrets,
} from "./roles.js";

function buildAddAccountBody(api, onClose) {
  const wrap = el("div", "drawer-body");
  const form = el("form", "roster-form");
  const email = el("input");
  email.id = "add-email";
  email.name = "email";
  email.type = "email";
  email.required = true;
  email.autocomplete = "off";
  email.placeholder = "you@example.com";
  labeled(form, "Email", email);

  const fieldsBox = el("div", "fields");
  const fields = accountFields(fieldsBox, null, api.getProfiles());
  form.appendChild(fieldsBox);
  email.addEventListener("input", () => fields.autoMatch(email.value));

  const actions = el("div", "form-actions");
  const submit = el("button", "btn primary", "Add account");
  submit.type = "submit";
  actions.appendChild(submit);
  actions.appendChild(actionButton("Cancel", "btn quiet", onClose));
  form.appendChild(actions);

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const body = fields.read();
    body.email = email.value.trim();
    if (!body.email) {
      return;
    }
    await api.mutate("/api/accounts", "POST", body, (result) => {
      if (result.ok) {
        api.showToast(`${body.email} added; it needs a login before it can be switched to`, "ok");
        onClose();
      } else {
        api.showToast(refused(result.body), "error");
      }
    });
  });

  wrap.appendChild(form);
  queueMicrotask(() => email.focus());
  return wrap;
}

function buildEditForm(account, dashboard, api, onSaved) {
  const form = el("form", "roster-form edit-form");
  const fields = accountFields(form, account.roster, api.getProfiles());

  const notes = el("textarea");
  notes.rows = 3;
  notes.value = account.roster?.notes || "";
  notes.placeholder = "Warnings and notes belong here";
  labeled(form, "Notes", notes);

  const ciToken = el("input");
  ciToken.type = "date";
  ciToken.value = account.roster?.ciTokenGeneratedOn || "";
  labeled(form, "CI token generated on", ciToken);

  const resetDay = el("input");
  resetDay.type = "number";
  resetDay.min = "1";
  resetDay.max = "31";
  resetDay.step = "1";
  resetDay.placeholder = "Billing day of month (1-31)";
  resetDay.value = account.roster?.apiCreditResetDay
    ? String(account.roster.apiCreditResetDay)
    : "";
  labeled(form, "API credit reset day", resetDay);

  const ciRoles = account.roster?.ciRoles || [];
  const places = ciRoles.map(roleWhere).filter((place, index, all) => all.indexOf(place) === index);
  const ciKeep = [];
  if (ciRoles.length) {
    const roleBox = form.appendChild(el("div", "fields role-list"));
    roleBox.appendChild(
      el(
        "span",
        "group-label",
        places.length === 1 ? `Backs these roles in ${places[0]}` : "Backs these roles",
      ),
    );
    for (const role of ciRoles) {
      const box = el("input");
      box.type = "checkbox";
      box.checked = true;
      const roleName = role.prefix ? role.name.toLowerCase() : role.name;
      labeled(roleBox, places.length === 1 ? roleName : `${roleName} in ${roleWhere(role)}`, box);
      ciKeep.push(box);
    }
  }

  const repair = el("details", "repair");
  repair.appendChild(el("summary", null, "Repair a role record"));
  repair.appendChild(
    el(
      "p",
      "muted",
      "Tick each unclaimed role this account backs, or name a secret below, then save.",
    ),
  );
  const offered = el("div");
  let offerBoxes = [];
  repair.appendChild(offered);
  repair.addEventListener("toggle", () => {
    if (!repair.open) {
      return;
    }
    const kept = offerBoxes
      .filter((offer) => offer.box.checked)
      .map((offer) => `${offer.secret.name}@${offer.secret.organization}`);
    offered.replaceChildren();
    const offers = repairOffers(api.getLastRoleCheck(), dashboard.accounts);
    if (!offers.length) {
      offered.appendChild(
        el(
          "p",
          "muted",
          api.getLastRoleCheck()
            ? "The last role check found no unclaimed token."
            : "Run Check roles in Assign roles to list unclaimed roles here.",
        ),
      );
    }
    offerBoxes = offers.map((offer) => {
      const box = el("input");
      box.type = "checkbox";
      box.checked = kept.includes(`${offer.secret.name}@${offer.secret.organization}`);
      labeled(offered, offer.label, box);
      return { box, secret: offer.secret };
    });
  });

  const ciSecretName = el("input");
  ciSecretName.type = "text";
  ciSecretName.placeholder = "CLAUDE_CODE_OAUTH_TOKEN";
  labeled(repair, "CI secret name", ciSecretName);
  const ciSecretWhere = el("input");
  ciSecretWhere.type = "text";
  ciSecretWhere.placeholder = "owner/repository, or an organization";
  labeled(repair, "CI secret in", ciSecretWhere);
  form.appendChild(repair);

  const actions = form.appendChild(el("div", "form-actions"));
  const save = el("button", "btn primary sm", "Save changes");
  save.type = "submit";
  actions.appendChild(save);

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const body = fields.read();
    body.notes = notes.value.trim() || null;
    const date = changedCiTokenDate(account.roster, ciToken.value);
    if (date !== undefined) {
      body.ciTokenGeneratedOn = date;
    }
    const dayChange = changedApiCreditResetDay(account.roster, resetDay.value);
    if ("error" in dayChange) {
      api.showToast(dayChange.error, "error");
      return;
    }
    if (dayChange.changed) {
      body.apiCreditResetDay = dayChange.value;
    }
    const removed = removedCiRoles(
      ciRoles,
      ciKeep.map((box) => box.checked),
    );
    if (removed) {
      body.removeCiRoles = removed;
    }
    const ticked = offerBoxes.filter((offer) => offer.box.checked).map((offer) => offer.secret);
    const secrets = repairSecrets(ticked, ciSecretBody(ciSecretName.value, ciSecretWhere.value));
    if (secrets) {
      body.ciTokenSecrets = secrets;
    }
    await api.mutate(`/api/accounts/${encodeURIComponent(account.email)}`, "PATCH", body, (res) => {
      api.showToast(
        res.ok ? `${account.email} updated` : refused(res.body),
        res.ok ? "ok" : "error",
      );
      if (res.ok && onSaved) {
        onSaved();
      }
    });
  });

  return form;
}

function appendUsageLimitRows(list, limits, at) {
  for (const limit of limits) {
    if (!limit.known && limit.kind !== "session" && limit.kind !== "weekly_all") {
      continue;
    }
    const reset = resetLine(limit, at);
    const val = `${reading(limit)}${reset ? ` (${reset})` : ""}`;
    list.appendChild(el("dt", null, limit.label));
    const dd = list.appendChild(el("dd", null, unbroken(val)));
    if (limit.resetsAt) {
      dd.title = resetTitle(limit.resetsAt);
    }
  }
}

function appendAccountMetaRows(list, account, dashboard, at, profiles) {
  if (account.usage.credits) {
    list.appendChild(el("dt", null, "Extra usage"));
    list.appendChild(el("dd", null, creditsLine(account.usage.credits)));
  }
  if (account.usage.source) {
    const fresh = asOf(account.usage.capturedAt, account.usage.source, at);
    list.appendChild(el("dt", null, "Usage read"));
    list.appendChild(el("dd", stale(account.usage.capturedAt, at) ? "stale" : "", unbroken(fresh)));
  }
  const login = loginLine(account, at);
  if (login) {
    list.appendChild(el("dt", null, "Login"));
    const dd = list.appendChild(el("dd", loginSoon(account, at) ? "warn" : "", unbroken(login)));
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
    list.appendChild(el("dt", null, "Browser"));
    list.appendChild(el("dd", null, browserLine(roster.browser, profileName)));
  }
  const rState = refreshState(account, dashboard);
  if (rState) {
    list.appendChild(el("dt", null, "Refresh"));
    list.appendChild(el("dd", null, rState));
  }
  if (roster?.notes) {
    list.appendChild(el("dt", null, "Notes"));
    list.appendChild(el("dd", null, roster.notes));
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

function buildTelemetrySection(account, dashboard, at, profiles) {
  const sec = el("section", "drawer-section");
  sec.appendChild(el("h4", "section-label", "Usage and status"));

  const say = sentence(account, at);
  sec.appendChild(el("p", `say ${say.kind}`, unbroken(say.text)));
  if (account.cliLoggedOut) {
    sec.appendChild(el("p", "cli-logout", account.cliLoggedOut));
  }

  const list = el("dl", "kv-list");
  appendUsageLimitRows(list, account.usage.limits, at);
  appendAccountMetaRows(list, account, dashboard, at, profiles);
  sec.appendChild(list);

  if (account.browserProfileWarning) {
    sec.appendChild(el("p", "say warn", account.browserProfileWarning));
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

function toggleApiCreditExhausted(account, api) {
  const next = !account.roster.apiCreditExhausted;
  const verb = next ? "Marked API credit spent for " : "Cleared API credit stop for ";
  void api.mutate(
    `/api/accounts/${encodeURIComponent(account.email)}`,
    "PATCH",
    { apiCreditExhausted: next },
    (result) => {
      api.showToast(
        result.ok ? `${verb}${account.email}` : refused(result.body),
        result.ok ? "ok" : "error",
      );
    },
  );
}

function buildLoginQuickButton(account, at, api, onLoginSession) {
  const roster = account.roster;
  if (!roster) {
    return null;
  }
  if (!account.isLive && (loginOffered(account, at) || !account.hasCredentials)) {
    return actionButton(
      account.hasCredentials ? "Log in again" : "Log in",
      "btn secondary sm fix",
      () => api.startLogin(account.email, (session) => onLoginSession(account.email, session)),
    );
  }
  if (account.loggedOutOn) {
    return actionButton(`Log in on ${sideLabel(account.loggedOutOn)}`, "btn secondary sm fix", () =>
      api.loginFromSide(account.loggedOutOn, account.email, (session) =>
        onLoginSession(account.email, session),
      ),
    );
  }
  if (!account.isLive) {
    return actionButton("Re-login", "btn quiet sm", () =>
      api.startLogin(account.email, (session) => onLoginSession(account.email, session)),
    );
  }
  return null;
}

function buildQuickActionsSection(ctx, at, onLoginSession) {
  const { account, dashboard, sides, api } = ctx;
  const roster = account.roster;
  const paused = Boolean(roster?.paused);
  const quick = el("section", "drawer-section");
  quick.appendChild(el("h4", "section-label", "Quick actions"));
  const quickBtns = el("div", "action-grid");

  if (!account.isLive) {
    const sw = actionButton("Switch to Win", "btn primary sm", () => api.switchTo(account.email));
    sw.disabled = switchBlocked(account, dashboard, api.isBusy());
    quickBtns.appendChild(sw);
  }
  for (const side of sides || []) {
    if (side.liveAccount === account.email) {
      continue;
    }
    const refusedSide = !(account.offeredTo || []).includes(side.side);
    const swSide = actionButton(`Switch ${shortSideLabel(side.side)}`, "btn secondary sm", () =>
      api.switchSide(side.side, account.email),
    );
    swSide.disabled = refusedSide || Boolean(dashboard.banner) || api.isBusy();
    quickBtns.appendChild(swSide);
  }
  quickBtns.appendChild(
    actionButton("Refresh usage", "btn secondary sm", () => api.refreshAccount(account.email)),
  );
  if (!roster && account.isLive) {
    quickBtns.appendChild(
      actionButton("Adopt onto roster", "btn primary sm", () => api.adopt(account.email)),
    );
  }
  const loginBtn = buildLoginQuickButton(account, at, api, onLoginSession);
  if (loginBtn) {
    quickBtns.appendChild(loginBtn);
  }
  if (roster) {
    quickBtns.appendChild(
      actionButton("Open claude.ai", "btn quiet sm", () =>
        api.openAccountPage(account.email, "claude-ai", "claude.ai"),
      ),
    );
    quickBtns.appendChild(
      actionButton("Open Console", "btn quiet sm", () =>
        api.openAccountPage(account.email, "keys", "the Console's API keys page"),
      ),
    );
    quickBtns.appendChild(
      actionButton(paused ? "Resume rotation" : "Pause rotation", "btn quiet sm", () =>
        api.setPaused(account.email, !paused),
      ),
    );
  }
  quick.appendChild(quickBtns);
  return quick;
}

function buildCiSecretsSection(account, api, openSubpanel) {
  const roster = account.roster;
  const ciSec = el("section", "drawer-section");
  ciSec.appendChild(el("h4", "section-label", "CI tokens and API keys"));
  const ciBtns = el("div", "action-grid");
  if (roster.ciTokenStoredOn || roster.consoleApiKeySetOn) {
    ciBtns.appendChild(
      actionButton("Assign to role", "btn secondary sm", () => openSubpanel("quick-assign")),
    );
  }
  ciBtns.appendChild(
    actionButton("Generate CI token", "btn secondary sm", () => openSubpanel("generate-ci")),
  );
  ciBtns.appendChild(
    actionButton(
      roster.ciTokenStoredOn ? "Replace CI token" : "Store CI token",
      "btn quiet sm",
      () => openSubpanel("store-ci"),
    ),
  );
  ciBtns.appendChild(
    actionButton(
      roster.consoleApiKeySetOn ? "API key and roles" : "Set API key",
      "btn secondary sm",
      () => openSubpanel("api-key"),
    ),
  );
  if (roster.consoleApiKeySetOn) {
    ciBtns.appendChild(
      actionButton(
        roster.apiCreditExhausted ? "Clear API credit stop" : "Mark API credit spent",
        "btn quiet sm",
        () => toggleApiCreditExhausted(account, api),
      ),
    );
  }
  if (roster.adminKeySetOn) {
    ciBtns.appendChild(
      actionButton("Replace Admin key", "btn quiet sm", () => openSubpanel("admin-key")),
    );
    if (roster.consoleApiKeySetOn) {
      ciBtns.appendChild(
        actionButton("Check API key", "btn quiet sm", () => api.checkApiKey(account.email)),
      );
    }
  }
  ciSec.appendChild(ciBtns);
  return ciSec;
}

function buildDangerZoneSection(account, api) {
  const roster = account.roster;
  const dangerBtns = [];
  if (roster?.ciTokenStoredOn) {
    dangerBtns.push(
      actionButton("Delete CI token", "btn danger sm", () => api.clearCiTokenValue(account.email)),
    );
  }
  if (roster?.consoleApiKeySetOn) {
    dangerBtns.push(
      actionButton("Delete API key", "btn danger sm", () => api.clearApiKey(account.email, false)),
    );
  }
  if (roster?.adminKeySetOn) {
    dangerBtns.push(
      actionButton("Delete Admin key", "btn danger sm", () => api.clearApiKey(account.email, true)),
    );
  }
  if (!account.isLive) {
    const rem = actionButton("Remove account", "btn danger sm", () =>
      api.removeAccount(account.email),
    );
    rem.disabled = Boolean(account.heldAway) || api.isBusy();
    dangerBtns.push(rem);
  }
  if (!dangerBtns.length) {
    return null;
  }
  const dangerSec = el("section", "drawer-section danger-zone");
  dangerSec.appendChild(el("h4", "section-label", "Danger zone"));
  const row = el("div", "action-grid");
  for (const b of dangerBtns) {
    row.appendChild(b);
  }
  dangerSec.appendChild(row);
  return dangerSec;
}

function buildActiveSubpanel(options) {
  const {
    subpanel,
    loginSession,
    ciGenSession,
    ctx,
    onSessionStarted,
    onCloseSubpanel,
    onRerender,
    onSwitchToAdmin,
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

function applyRenameResult(account, alias, showName, api, res) {
  if (res.ok && account.roster) {
    account.roster.alias = alias;
  }
  showName();
  api.showToast(res.ok ? `${account.email} renamed` : refused(res.body), res.ok ? "ok" : "error");
}

function buildAddDrawerHeader(onClose) {
  const head = el("header", "drawer-head");
  const titles = el("div", "drawer-titles");
  titles.appendChild(el("h2", "drawer-title", "Add an account"));
  titles.appendChild(
    el("p", "drawer-email", "Add a roster entry, then sign in from its inspector."),
  );
  head.appendChild(titles);
  const closeBtn = el("button", "btn quiet icon-btn");
  closeBtn.type = "button";
  closeBtn.setAttribute("aria-label", "Close drawer");
  closeBtn.appendChild(icon("x", { size: 16 }));
  closeBtn.addEventListener("click", onClose);
  head.appendChild(closeBtn);
  return head;
}

export function createInspectorDrawer(host) {
  let currentSubpanel = null;
  let activeLoginSession = null;
  let activeCiGenSession = null;
  let lastCtx = null;
  let lastRenderedEmail = null;

  function close() {
    currentSubpanel = null;
    activeLoginSession = null;
    activeCiGenSession = null;
    lastRenderedEmail = null;
    if (lastCtx?.onClose) {
      lastCtx.onClose();
    }
  }

  function hasActiveSubpanel() {
    return Boolean(currentSubpanel || activeLoginSession || activeCiGenSession);
  }

  function updateContext(ctx) {
    lastCtx = ctx;
  }

  function rerenderCurrent() {
    if (lastCtx) {
      render(lastCtx);
    }
  }

  function openLoginSession(email, session) {
    activeLoginSession = { email, session };
    currentSubpanel = "login";
    if (lastCtx) {
      render(lastCtx);
    }
  }

  function renderAccountHeader(account, api) {
    const head = el("header", "drawer-head");
    const titles = el("div", "drawer-titles");
    const nameRow = el("div", "drawer-name-row");

    function showName() {
      nameRow.replaceChildren();
      const h2 = el("h2", "drawer-title", displayName(account));
      nameRow.appendChild(h2);
      if (account.roster) {
        const renameBtn = el("button", "btn quiet sm icon-inline");
        renameBtn.type = "button";
        renameBtn.title = "Rename this account";
        renameBtn.appendChild(icon("edit", { size: 14 }));
        renameBtn.appendChild(el("span", null, "Rename"));
        renameBtn.addEventListener("click", () => beginRename());
        nameRow.appendChild(renameBtn);
      }
    }

    function beginRename() {
      nameRow.replaceChildren();
      const input = el("input", "rename-input");
      input.type = "text";
      input.value = account.roster?.alias || "";
      input.placeholder = localPart(account.email);
      input.setAttribute("aria-label", "Display name");
      input.autocomplete = "off";
      nameRow.appendChild(input);
      input.focus();
      input.select();
      let settled = false;
      function finish(save) {
        if (settled) {
          return;
        }
        settled = true;
        const alias = input.value.trim() || null;
        const current = account.roster?.alias || null;
        if (!save || alias === current) {
          showName();
          return;
        }
        input.blur?.();
        void api.mutate(
          `/api/accounts/${encodeURIComponent(account.email)}`,
          "PATCH",
          { alias },
          (res) => applyRenameResult(account, alias, showName, api, res),
        );
      }
      input.addEventListener("keydown", (event) => {
        if (event.key === "Escape") {
          event.preventDefault();
          event.stopPropagation();
          finish(false);
        } else if (event.key === "Enter") {
          event.preventDefault();
          finish(true);
        }
      });
      input.addEventListener("blur", () => finish(true));
    }

    showName();
    titles.appendChild(nameRow);
    const addr = titles.appendChild(el("p", "drawer-email"));
    addr.appendChild(wrappableEmail(account.email));
    head.appendChild(titles);

    const closeBtn = el("button", "btn quiet icon-btn");
    closeBtn.type = "button";
    closeBtn.setAttribute("aria-label", "Close inspector");
    closeBtn.appendChild(icon("x", { size: 16 }));
    closeBtn.addEventListener("click", close);
    head.appendChild(closeBtn);
    return head;
  }

  function renderAccountBody(ctx) {
    const { account, dashboard, api } = ctx;
    const at = new Date(dashboard.capturedAt).getTime();
    const body = el("div", "drawer-body");

    const subpanelNode = buildActiveSubpanel({
      subpanel: currentSubpanel,
      loginSession: activeLoginSession,
      ciGenSession: activeCiGenSession,
      ctx,
      onSessionStarted: (session) => {
        activeCiGenSession = { email: account.email, session };
      },
      onCloseSubpanel: () => {
        if (currentSubpanel === "login") {
          activeLoginSession = null;
        }
        if (currentSubpanel === "generate-ci") {
          activeCiGenSession = null;
        }
        currentSubpanel = null;
        rerenderCurrent();
      },
      onRerender: rerenderCurrent,
      onSwitchToAdmin: () => {
        currentSubpanel = "admin-key";
        rerenderCurrent();
      },
    });
    if (subpanelNode) {
      body.appendChild(subpanelNode);
    }

    body.appendChild(buildQuickActionsSection(ctx, at, openLoginSession));
    const sessionsSec = buildSessionsSection(account, dashboard, api, openLoginSession);
    if (sessionsSec) {
      body.appendChild(sessionsSec);
    }
    body.appendChild(buildTelemetrySection(account, dashboard, at, api.getProfiles()));

    if (account.roster) {
      body.appendChild(
        buildCiSecretsSection(account, api, (name) => {
          currentSubpanel = name;
          rerenderCurrent();
        }),
      );
      const editDetails = el("details", "drawer-accordion");
      editDetails.appendChild(el("summary", null, "Edit roster settings and notes"));
      editDetails.appendChild(buildEditForm(account, dashboard, api, rerenderCurrent));
      body.appendChild(editDetails);
    }

    const dangerSec = buildDangerZoneSection(account, api);
    if (dangerSec) {
      body.appendChild(dangerSec);
    }
    return body;
  }

  function syncSubpanelTarget(mode, email) {
    if (mode === "account" && email === lastRenderedEmail) {
      return;
    }
    currentSubpanel = null;
    if (activeLoginSession?.email !== email) {
      activeLoginSession = null;
    }
    if (activeCiGenSession?.email !== email) {
      activeCiGenSession = null;
    }
    lastRenderedEmail = mode === "account" ? email || null : null;
  }

  function render(ctx) {
    lastCtx = ctx;
    const { mode, email, dashboard, api } = ctx;
    if (!mode) {
      currentSubpanel = null;
      activeLoginSession = null;
      activeCiGenSession = null;
      lastRenderedEmail = null;
      host.hidden = true;
      host.replaceChildren();
      return;
    }
    syncSubpanelTarget(mode, email);

    const panel = el("aside", "drawer-panel");
    panel.setAttribute("role", "dialog");
    panel.setAttribute("aria-modal", "true");
    panel.appendChild(el("div", "sheet-handle"));

    if (mode === "add") {
      panel.appendChild(buildAddDrawerHeader(close));
      panel.appendChild(buildAddAccountBody(api, close));
    } else {
      const account = (dashboard?.accounts || []).find((candidate) => candidate.email === email);
      if (!account) {
        close();
        return;
      }
      panel.appendChild(renderAccountHeader(account, api));
      panel.appendChild(renderAccountBody({ ...ctx, account }));
    }

    host.hidden = false;
    const backdrop = el("div", "drawer-backdrop");
    backdrop.addEventListener("click", (event) => {
      if (event.target === backdrop) {
        close();
      }
    });
    backdrop.appendChild(panel);
    host.replaceChildren(backdrop);
  }

  document.addEventListener("keydown", (event) => {
    if (event.key === "Escape" && !host.hidden) {
      close();
    }
  });

  return { render, updateContext, openLoginSession, close, hasActiveSubpanel };
}
