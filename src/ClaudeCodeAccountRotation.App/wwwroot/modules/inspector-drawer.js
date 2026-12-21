import {
  accountFields,
  actionButton,
  confirmAction,
  el,
  labeled,
  profileCardLabel,
  wrappableEmail,
} from "./dom.js";
import {
  asOf,
  browserLine,
  capitalizeBrowser,
  creditsValue,
  displayName,
  localPart,
  loginLine,
  loginSoon,
  reading,
  refreshState,
  resetLine,
  resetTitle,
  roleWhere,
  sentence,
  stale,
  unbroken,
} from "./domain.js";
import {
  buildAddAccountBody,
  buildCiSecretsSection,
  buildDangerZoneSection,
  buildQuickActionsSection,
} from "./drawer-forms.js";
import {
  buildApiKeyPanel,
  buildGenerateCiTokenPanel,
  buildLoginCodePanel,
  buildQuickAssignPanel,
  buildStoreCiTokenPanel,
} from "./drawer-secrets.js";
import { buildSessionsSection } from "./drawer-sessions.js";
import { accountHolders, formatHolderLabel, sharedHoldersTooltip } from "./fleet-domain.js";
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

const FOCUSABLE_SELECTOR =
  'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), summary, [tabindex]:not([tabindex="-1"])';

function isVisibleFocusable(node) {
  if (!node || node.hidden || node.disabled) {
    return false;
  }
  let cur = node.parentNode;
  while (cur) {
    if (cur.hidden) {
      return false;
    }
    if (cur.tagName === "DETAILS" && !cur.open) {
      const isDirectSummary = node.tagName === "SUMMARY" && node.parentNode === cur;
      if (!isDirectSummary) {
        return false;
      }
    }
    cur = cur.parentNode;
  }
  return true;
}

function trapDrawerTab(event, panelNode) {
  if (typeof panelNode.querySelectorAll !== "function") {
    return;
  }
  const focusables = Array.from(panelNode.querySelectorAll(FOCUSABLE_SELECTOR)).filter(
    isVisibleFocusable,
  );
  if (!focusables.length) {
    return;
  }
  const first = focusables[0];
  const last = focusables[focusables.length - 1];
  const activeIdx = focusables.indexOf(document.activeElement);
  if (event.shiftKey && activeIdx <= 0) {
    event.preventDefault();
    last.focus();
  } else if (!event.shiftKey && (activeIdx === -1 || activeIdx === focusables.length - 1)) {
    event.preventDefault();
    first.focus();
  }
}

function buildEditForm(account, dashboard, api, onSaved, onDirty) {
  const form = el("form", "roster-form edit-form");
  const markDirty = () => onDirty?.(true);
  form.addEventListener("input", markDirty);
  form.addEventListener("change", markDirty);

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
  resetDay.inputMode = "numeric";
  resetDay.min = "1";
  resetDay.max = "31";
  resetDay.step = "1";
  resetDay.placeholder = "Billing day of month (1-31)";
  resetDay.value = account.roster?.apiCreditResetDay
    ? String(account.roster.apiCreditResetDay)
    : "";
  const resetDayRow = labeled(form, "API credit reset day", resetDay);
  const resetDayError = el("span", "field-error");
  resetDayError.id = "edit-reset-day-error";
  resetDayError.setAttribute("role", "alert");
  resetDayError.hidden = true;
  resetDayRow.appendChild(resetDayError);
  resetDay.addEventListener("input", () => {
    resetDayError.hidden = true;
    resetDayError.textContent = "";
    resetDay.removeAttribute("aria-invalid");
    resetDay.removeAttribute("aria-describedby");
  });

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
  const offered = el("div", "fields");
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

  const ciSecretName = el("input", "mono");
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
      resetDayError.textContent = dayChange.error;
      resetDayError.hidden = false;
      resetDay.setAttribute("aria-invalid", "true");
      resetDay.setAttribute("aria-describedby", resetDayError.id);
      resetDay.focus();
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
    save.disabled = true;
    try {
      await api.mutate(
        `/api/accounts/${encodeURIComponent(account.email)}`,
        "PATCH",
        body,
        (res) => {
          api.showToast(
            res.ok ? `${account.email} updated` : refused(res.body),
            res.ok ? "ok" : "error",
          );
          if (res.ok) {
            onDirty?.(false);
            onSaved?.();
          }
        },
      );
    } finally {
      save.disabled = false;
    }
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
    list.appendChild(el("dd", null, creditsValue(account.usage.credits)));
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
    list.appendChild(el("dd", null, browserLine(capitalizeBrowser(roster.browser), profileName)));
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

function restoreOffRosterAccount(account, api) {
  if (account.isLive || typeof api.mutate !== "function") {
    return api.adopt(account.email);
  }
  return api.mutate("/api/accounts", "POST", { email: account.email }, (res) => {
    api.showToast?.(
      res.ok ? `${account.email} is back on the roster` : refused(res.body),
      res.ok ? "ok" : "error",
    );
  });
}

function uniqueMachineLabels(localPresent, localLabel, peers) {
  const result = localPresent ? [localLabel] : [];
  for (const label of peers) {
    if (!result.includes(label)) {
      result.push(label);
    }
  }
  return result;
}

function appendFleetHoldersRow(list, holders) {
  if (!holders.length) {
    return;
  }
  list.appendChild(el("dt", null, "Active holders"));
  const dd = el("dd", "drawer-fleet-holders");
  const sharedTip = sharedHoldersTooltip(holders);
  for (const holder of holders) {
    const cls = holder.isLocal
      ? "badge live"
      : `badge holder-remote${holder.online ? "" : " offline"}`;
    const pill = dd.appendChild(el("span", cls, formatHolderLabel(holder)));
    if (sharedTip) {
      pill.title = sharedTip;
    }
  }
  list.appendChild(dd);
}

function buildOffRosterBox(account, api) {
  const notice = el("div", "off-roster-box");
  notice.appendChild(
    el(
      "p",
      "muted",
      "This account is not on the synced roster. Local credentials remain here until you add it back or remove them.",
    ),
  );
  const acts = el("div", "off-roster-actions");
  const addBackBtn = actionButton("Add back to roster", "btn primary sm", () => {
    void restoreOffRosterAccount(account, api);
  });
  addBackBtn.disabled = api.isBusy();
  acts.appendChild(addBackBtn);

  const removeBtn = actionButton("Remove local credentials", "btn danger sm", () => {
    void api.removeAccount(account.email);
  });
  removeBtn.disabled = Boolean(account.isLive || account.heldAway) || api.isBusy();
  if (account.isLive) {
    removeBtn.title = "Switch this machine to another account before removing local credentials";
  } else if (account.heldAway) {
    removeBtn.title = "Release this account from the other side before removing local credentials";
  }
  acts.appendChild(removeBtn);
  notice.appendChild(acts);
  return notice;
}

function buildAcrossFleetSection(account, dashboard, api) {
  const holders = accountHolders(account, dashboard);
  const localLabel = dashboard?.machineLabel || "Desktop";
  const peerLogins = Array.isArray(account.peerLoggedInMachines)
    ? account.peerLoggedInMachines
    : [];
  const peerSecrets = Array.isArray(account.peerStoredSecrets) ? account.peerStoredSecrets : [];
  const hasPullHint = !account.hasCredentials && Boolean(account.peerPullAvailableFrom);
  if (
    !holders.length &&
    !peerLogins.length &&
    !peerSecrets.length &&
    !hasPullHint &&
    account.roster
  ) {
    return null;
  }

  const sec = el("section", "drawer-section across-fleet-section");
  sec.appendChild(el("h3", "section-label", "Across fleet"));

  const list = el("dl", "kv-list");
  appendFleetHoldersRow(list, holders);

  const loggedInMachines = uniqueMachineLabels(
    Boolean(account.hasCredentials || account.isLive),
    localLabel,
    peerLogins,
  );
  if (loggedInMachines.length) {
    list.appendChild(el("dt", null, "Local logins"));
    list.appendChild(el("dd", null, loggedInMachines.join(", ")));
  }

  const hasLocalSecret = Boolean(
    account.roster?.ciTokenStoredOn ||
      account.roster?.consoleApiKeySetOn ||
      account.roster?.adminKeySetOn,
  );
  const secretHosts = uniqueMachineLabels(hasLocalSecret, localLabel, peerSecrets);
  if (secretHosts.length) {
    list.appendChild(el("dt", null, "Stored CI secrets"));
    list.appendChild(el("dd", null, `Stored on ${secretHosts.join(", ")}`));
  }

  if (hasPullHint) {
    list.appendChild(el("dt", null, "Peer pull"));
    list.appendChild(
      el(
        "dd",
        null,
        `Available via ${account.peerPullAvailableFrom} (clicking Win or WSL pulls a spare parked login)`,
      ),
    );
  }

  if (list.children.length) {
    sec.appendChild(list);
  }
  if (!account.roster) {
    sec.appendChild(buildOffRosterBox(account, api));
  }
  return sec;
}

function buildTelemetrySection(account, dashboard, at, profiles) {
  const sec = el("section", "drawer-section");
  sec.appendChild(el("h3", "section-label", "Usage and status"));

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
  const title = el("h2", "drawer-title", "Add an account");
  title.id = "drawer-title";
  titles.appendChild(title);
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
  let editDirty = false;
  let lastCtx = null;
  let lastRenderedKey = null;
  let panelNode = null;
  let backdropNode = null;
  let openerEl = null;

  function restoreOpenerFocus() {
    const target = openerEl;
    openerEl = null;
    if (target && typeof target.focus === "function") {
      try {
        target.focus({ preventScroll: true });
      } catch {
        target.focus();
      }
    }
  }

  function closeNow() {
    currentSubpanel = null;
    activeLoginSession = null;
    activeCiGenSession = null;
    editDirty = false;
    lastRenderedKey = null;
    panelNode = null;
    backdropNode = null;
    if (lastCtx?.onClose) {
      lastCtx.onClose();
    }
    restoreOpenerFocus();
  }

  async function confirmDiscardIfNeeded(proceed) {
    if (activeLoginSession || activeCiGenSession) {
      const ok = await confirmAction({
        title: "Leave sign-in in progress?",
        body: "A sign-in session is waiting for a code. Leaving now closes this panel without submitting it.",
        confirmLabel: "Leave sign-in",
        tone: "danger",
      });
      if (!ok) {
        return false;
      }
      activeLoginSession = null;
      activeCiGenSession = null;
      editDirty = false;
      proceed();
      return true;
    }
    if (editDirty) {
      const ok = await confirmAction({
        title: "Discard unsaved edits?",
        body: "You have unsaved changes in Edit roster settings and notes.",
        confirmLabel: "Discard changes",
        tone: "danger",
      });
      if (!ok) {
        return false;
      }
      editDirty = false;
      proceed();
      return true;
    }
    proceed();
    return true;
  }

  function requestClose() {
    if (activeLoginSession || activeCiGenSession || editDirty) {
      void confirmDiscardIfNeeded(closeNow);
      return;
    }
    closeNow();
  }

  function hasActiveSubpanel() {
    return Boolean(currentSubpanel || activeLoginSession || activeCiGenSession);
  }

  function hasUnsavedState() {
    return Boolean(editDirty || activeLoginSession || activeCiGenSession);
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
      h2.id = "drawer-title";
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
      const controls = el("div", "rename-controls");
      const input = el("input", "rename-input");
      input.type = "text";
      input.value = account.roster?.alias || "";
      input.placeholder = localPart(account.email);
      input.setAttribute("aria-label", "Display name");
      input.autocomplete = "off";
      controls.appendChild(input);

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

      const saveBtn = actionButton("Save", "btn primary sm", () => finish(true));
      saveBtn.addEventListener("mousedown", (event) => event.preventDefault());
      const cancelBtn = actionButton("Cancel", "btn quiet sm", () => finish(false));
      cancelBtn.addEventListener("mousedown", (event) => event.preventDefault());
      controls.appendChild(saveBtn);
      controls.appendChild(cancelBtn);
      nameRow.appendChild(controls);

      input.focus();
      input.select();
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
      input.addEventListener("blur", (event) => {
        if (event.relatedTarget && controls.contains?.(event.relatedTarget)) {
          return;
        }
        finish(true);
      });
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
    closeBtn.addEventListener("click", requestClose);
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
    const acrossFleet = buildAcrossFleetSection(account, dashboard, api);
    if (acrossFleet) {
      body.appendChild(acrossFleet);
    }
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
      editDetails.appendChild(
        buildEditForm(account, dashboard, api, rerenderCurrent, (dirty) => {
          editDirty = dirty;
        }),
      );
      body.appendChild(editDetails);
    }

    const dangerSec = buildDangerZoneSection(account, api);
    if (dangerSec) {
      body.appendChild(dangerSec);
    }
    return body;
  }

  function syncSubpanelTarget(mode, email) {
    const targetKey = mode === "account" ? `account:${email || ""}` : mode;
    if (targetKey === lastRenderedKey) {
      return true;
    }
    currentSubpanel = null;
    editDirty = false;
    if (activeLoginSession?.email !== email) {
      activeLoginSession = null;
    }
    if (activeCiGenSession?.email !== email) {
      activeCiGenSession = null;
    }
    lastRenderedKey = targetKey;
    return false;
  }

  function ensureShell() {
    if (panelNode && backdropNode && host.contains(panelNode)) {
      return false;
    }
    openerEl = document.activeElement;
    panelNode = el("aside", "drawer-panel");
    panelNode.setAttribute("role", "dialog");
    panelNode.setAttribute("aria-modal", "true");
    panelNode.setAttribute("aria-labelledby", "drawer-title");
    panelNode.tabIndex = -1;

    backdropNode = el("div", "drawer-backdrop");
    backdropNode.addEventListener("click", (event) => {
      if (event.target === backdropNode) {
        requestClose();
      }
    });
    backdropNode.appendChild(panelNode);
    host.replaceChildren(backdropNode);
    return true;
  }

  function resetDrawerState() {
    currentSubpanel = null;
    activeLoginSession = null;
    activeCiGenSession = null;
    editDirty = false;
    lastRenderedKey = null;
    panelNode = null;
    backdropNode = null;
    host.hidden = true;
    host.replaceChildren();
  }

  function resolveDrawerContent(ctx) {
    const { mode, email, dashboard, api } = ctx;
    if (mode === "add") {
      return {
        head: buildAddDrawerHeader(requestClose),
        body: buildAddAccountBody(api, closeNow, (dirty) => {
          editDirty = dirty;
        }),
      };
    }
    const account = (dashboard?.accounts || []).find((candidate) => candidate.email === email);
    if (!account) {
      return null;
    }
    return {
      head: renderAccountHeader(account, api),
      body: renderAccountBody({ ...ctx, account }),
    };
  }

  function render(ctx) {
    lastCtx = ctx;
    const { mode, email } = ctx;
    if (!mode) {
      resetDrawerState();
      return;
    }
    const sameTarget = syncSubpanelTarget(mode, email);
    const content = resolveDrawerContent(ctx);
    if (!content) {
      closeNow();
      return;
    }

    const freshlyOpened = ensureShell();
    const prevBody = panelNode.querySelector?.(".drawer-body");
    const savedScrollTop = sameTarget && prevBody ? prevBody.scrollTop || 0 : 0;

    panelNode.replaceChildren(el("div", "sheet-handle"), content.head, content.body);
    if (savedScrollTop > 0) {
      content.body.scrollTop = savedScrollTop;
    }
    host.hidden = false;

    if (freshlyOpened && mode !== "add") {
      const closeButton = content.head.querySelector?.("button[aria-label]");
      (closeButton || panelNode).focus?.({ preventScroll: true });
    }
  }

  document.addEventListener("keydown", (event) => {
    if (host.hidden || !panelNode || document.querySelector?.("dialog[open]")) {
      return;
    }
    if (event.key === "Escape") {
      requestClose();
      return;
    }
    if (event.key === "Tab") {
      trapDrawerTab(event, panelNode);
    }
  });

  return {
    render,
    updateContext,
    openLoginSession,
    close: requestClose,
    confirmDiscardIfNeeded,
    hasActiveSubpanel,
    hasUnsavedState,
  };
}
