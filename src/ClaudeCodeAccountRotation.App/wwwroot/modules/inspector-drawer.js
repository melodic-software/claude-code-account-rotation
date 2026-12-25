import {
  actionButton,
  appendFact,
  captureFocusState,
  captureScrollState,
  confirmAction,
  el,
  labeled,
  profileCardLabel,
  restoreFocus,
  restoreFocusState,
  restoreScrollState,
  syncAppShellInert,
  trapDrawerTab,
  wrappableEmail,
} from "./dom.js";
import {
  asOfParts,
  browserLine,
  capitalizeBrowser,
  creditsValue,
  isAccountWindow,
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
  uniqueName,
} from "./domain.js";
import {
  buildAccountRosterFields,
  buildAcrossFleetSection,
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
import { buildSessionsSection, cancelActiveDrawerSessions } from "./drawer-sessions.js";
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
  removedCiRoles,
  repairOffers,
  repairSecrets,
  toastResult,
} from "./roles.js";
import { buildSharedProfileExplainer } from "./ui/explainer.js";

function capitalizeFirst(text) {
  const raw = String(text || "");
  if (!raw) {
    return raw;
  }
  return raw.charAt(0).toUpperCase() + raw.slice(1);
}

function buildCiRolesCheckboxes(form, ciRoles) {
  const ciKeep = [];
  if (!ciRoles.length) {
    return ciKeep;
  }
  const places = [...new Set(ciRoles.map(roleWhere))];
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
  return ciKeep;
}

function buildEditForm(account, dashboard, api, onSaved, onDirty) {
  const form = el("form", "roster-form edit-form");
  let dirty = false;
  let dirtyBadge = null;
  let resetBtn = null;

  function setDirty(nextDirty) {
    dirty = Boolean(nextDirty);
    if (dirtyBadge) {
      dirtyBadge.hidden = !dirty;
    }
    if (resetBtn) {
      resetBtn.disabled = !dirty;
    }
    onDirty?.(dirty);
  }

  const markDirty = () => setDirty(true);
  form.addEventListener("input", markDirty);
  form.addEventListener("change", markDirty);

  const fields = buildAccountRosterFields({
    container: form,
    entry: account.roster,
    currentEmail: account.email,
    accounts: dashboard?.accounts || [],
    api,
  });

  const NOTES_TEXTAREA_ROWS = 3;
  const notes = el("textarea");
  notes.rows = NOTES_TEXTAREA_ROWS;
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
  const ciKeep = buildCiRolesCheckboxes(form, ciRoles);

  const repair = el("details", "repair");
  repair.dataset.disclosureKey = "drawer-repair-role";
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

  resetBtn = actionButton("Reset", "btn quiet sm", () => {
    fields.reset();
    notes.value = account.roster?.notes || "";
    ciToken.value = account.roster?.ciTokenGeneratedOn || "";
    resetDay.value = account.roster?.apiCreditResetDay
      ? String(account.roster.apiCreditResetDay)
      : "";
    resetDayError.hidden = true;
    resetDayError.textContent = "";
    resetDay.removeAttribute("aria-invalid");
    resetDay.removeAttribute("aria-describedby");
    for (const box of ciKeep) {
      box.checked = true;
    }
    for (const offer of offerBoxes) {
      offer.box.checked = false;
    }
    ciSecretName.value = "";
    ciSecretWhere.value = "";
    setDirty(false);
  });
  resetBtn.disabled = true;
  actions.appendChild(resetBtn);

  dirtyBadge = el("span", "badge warn", "Unsaved changes");
  dirtyBadge.hidden = true;
  actions.appendChild(dirtyBadge);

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
    save.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    save.replaceChildren(spin, el("span", null, "Saving..."));
    try {
      await api.mutate(
        `/api/accounts/${encodeURIComponent(account.email)}`,
        "PATCH",
        body,
        (res) => {
          toastResult(api, res, `${account.email} updated`);
          if (res.ok) {
            setDirty(false);
            onSaved?.();
          }
        },
      );
    } finally {
      save.disabled = false;
      save.removeAttribute("aria-busy");
      save.replaceChildren(document.createTextNode("Save changes"));
    }
  });

  return form;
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

function buildTelemetrySection(account, dashboard, at, profiles, policy) {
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

function applyRenameResult(account, alias, showName, api, res) {
  if (res.ok && account.roster) {
    account.roster.alias = alias;
  }
  showName();
  toastResult(api, res, `${account.email} renamed`);
}

function buildCloseButton(label, onClose) {
  const btn = el("button", "btn quiet icon-btn");
  btn.type = "button";
  btn.setAttribute("aria-label", label);
  btn.appendChild(icon("x", { size: 16 }));
  btn.addEventListener("click", onClose);
  return btn;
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
  head.appendChild(buildCloseButton("Close drawer", onClose));
  return head;
}

export function createInspectorDrawer(host) {
  let currentSubpanel = null;
  let activeLoginSession = null;
  let activeCiGenSession = null;
  let editDirty = false;
  let renaming = false;
  let lastCtx = null;
  let lastRenderedKey = null;
  let panelNode = null;
  let backdropNode = null;
  let openerEl = null;
  let openerLocator = null;
  let subpanelController = null;
  const lifecycle = typeof AbortController === "function" ? new AbortController() : null;

  function abortSubpanelWork() {
    subpanelController?.abort();
    subpanelController = null;
  }

  function restoreOpenerFocus() {
    const target = openerEl;
    const locator = openerLocator;
    openerEl = null;
    openerLocator = null;
    if (target && (target.isConnected ?? true)) {
      restoreFocus(target);
      return;
    }
    const viewRoot = document.getElementById?.("view-root") || document.body;
    if (locator && viewRoot) {
      restoreFocusState(viewRoot, locator);
      return;
    }
    restoreFocus(target);
  }

  function clearDrawerState() {
    abortSubpanelWork();
    currentSubpanel = null;
    activeLoginSession = null;
    activeCiGenSession = null;
    editDirty = false;
    renaming = false;
    lastRenderedKey = null;
    panelNode = null;
    backdropNode = null;
  }

  function closeNow() {
    clearDrawerState();
    if (lastCtx?.onClose) {
      lastCtx.onClose();
    }
    restoreOpenerFocus();
  }

  async function confirmDiscardIfNeeded(proceed) {
    if (activeLoginSession || activeCiGenSession) {
      const ok = await confirmAction({
        title: "Leave sign-in in progress?",
        body: "A sign-in session is waiting for a code. Leaving now cancels it so you can start a new one later.",
        confirmLabel: "Cancel sign-in",
        tone: "danger",
      });
      if (!ok) {
        return false;
      }
      await cancelActiveDrawerSessions(lastCtx?.api, activeLoginSession, activeCiGenSession);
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
    return Boolean(
      editDirty ||
        renaming ||
        currentSubpanel ||
        activeLoginSession ||
        activeCiGenSession ||
        panelNode?.querySelector?.(".rename-input"),
    );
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

  function renderAccountHeader(account, accounts, api) {
    const head = el("header", "drawer-head");
    const titles = el("div", "drawer-titles");
    const nameRow = el("div", "drawer-name-row");

    function showName(focusRename = false) {
      renaming = false;
      nameRow.replaceChildren();
      const h2 = el("h2", "drawer-title", uniqueName(account, accounts || [account]));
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
        if (focusRename) {
          restoreFocus(renameBtn);
        }
      }
    }

    function beginRename() {
      renaming = true;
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
      const saveBtn = actionButton("Save", "btn primary sm", () => void finish(true));
      saveBtn.addEventListener("mousedown", (event) => event.preventDefault());
      const cancelBtn = actionButton("Cancel", "btn quiet sm", () => void finish(false));
      cancelBtn.addEventListener("mousedown", (event) => event.preventDefault());

      async function runRenameMutation(alias) {
        let done = false;
        try {
          await api.mutate(
            `/api/accounts/${encodeURIComponent(account.email)}`,
            "PATCH",
            { alias },
            (res) => {
              done = true;
              applyRenameResult(account, alias, () => showName(true), api, res);
            },
          );
        } catch {
          return false;
        }
        return done;
      }

      async function finish(save) {
        if (settled) return;
        settled = true;
        const alias = input.value.trim() || null;
        if (!save || alias === (account.roster?.alias || null)) {
          showName(true);
          return;
        }
        saveBtn.disabled = true;
        cancelBtn.disabled = true;
        input.blur?.();
        if (!(await runRenameMutation(alias))) {
          settled = false;
          saveBtn.disabled = false;
          cancelBtn.disabled = false;
        }
      }

      controls.appendChild(saveBtn);
      controls.appendChild(cancelBtn);
      nameRow.appendChild(controls);

      input.focus();
      input.select();
      input.addEventListener("keydown", (event) => {
        if (event.key === "Escape") {
          event.preventDefault();
          event.stopPropagation();
          void finish(false);
        } else if (event.key === "Enter") {
          event.preventDefault();
          void finish(true);
        }
      });
    }

    showName();
    titles.appendChild(nameRow);
    const addr = titles.appendChild(el("p", "drawer-email"));
    addr.appendChild(wrappableEmail(account.email));
    head.appendChild(titles);

    head.appendChild(buildCloseButton("Close inspector", requestClose));
    return head;
  }

  function renderAccountBody(ctx) {
    const { account, dashboard, api } = ctx;
    const at = new Date(dashboard.capturedAt).getTime();
    const body = el("div", "drawer-body");

    if (currentSubpanel && !subpanelController && typeof AbortController === "function") {
      subpanelController = new AbortController();
    }
    const subpanelNode = buildActiveSubpanel({
      subpanel: currentSubpanel,
      loginSession: activeLoginSession,
      ciGenSession: activeCiGenSession,
      ctx,
      signal: subpanelController?.signal,
      onSessionStarted: (session) => {
        activeCiGenSession = { email: account.email, session };
      },
      onCloseSubpanel: () => {
        abortSubpanelWork();
        if (currentSubpanel === "login") {
          activeLoginSession = null;
        }
        if (currentSubpanel === "generate-ci") {
          activeCiGenSession = null;
        }
        currentSubpanel = null;
        rerenderCurrent();
        const closeButton = panelNode?.querySelector?.("button[aria-label]");
        restoreFocus(closeButton || panelNode);
      },
      onRerender: rerenderCurrent,
      onSwitchToAdmin: () => {
        abortSubpanelWork();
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
    body.appendChild(buildTelemetrySection(account, dashboard, at, api.getProfiles(), ctx.policy));

    if (account.roster) {
      body.appendChild(
        buildCiSecretsSection(account, api, (name) => {
          currentSubpanel = name;
          rerenderCurrent();
        }),
      );
      const editDetails = el("details", "drawer-accordion");
      editDetails.dataset.disclosureKey = "drawer-edit-roster";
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
    abortSubpanelWork();
    currentSubpanel = null;
    editDirty = false;
    renaming = false;
    if (activeLoginSession?.email !== email) {
      activeLoginSession = null;
    }
    if (activeCiGenSession?.email !== email) {
      activeCiGenSession = null;
    }
    lastRenderedKey = targetKey;
    return false;
  }

  function ensureShell(email) {
    if (panelNode && backdropNode && host.contains(panelNode)) {
      return false;
    }
    openerEl = document.activeElement;
    const viewRoot = document.getElementById?.("view-root") || document.body;
    openerLocator = captureFocusState(viewRoot) || (email ? { email, isAccountOpen: true } : null);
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
    clearDrawerState();
    host.hidden = true;
    host.replaceChildren();
    syncAppShellInert();
  }

  function resolveDrawerContent(ctx) {
    const { mode, email, dashboard, api } = ctx;
    if (mode === "add") {
      return {
        head: buildAddDrawerHeader(requestClose),
        body: buildAddAccountBody(
          api,
          closeNow,
          (dirty) => {
            editDirty = dirty;
          },
          dashboard,
        ),
      };
    }
    const account = (dashboard?.accounts || []).find((candidate) => candidate.email === email);
    if (!account) {
      return null;
    }
    return {
      head: renderAccountHeader(account, dashboard?.accounts || [account], api),
      body: renderAccountBody({ ...ctx, account }),
    };
  }

  function focusDrawerOnOpen(content, ctx) {
    if (ctx.mode === "add") {
      return;
    }
    const laneBtn = ctx.focusLanes
      ? content.body.querySelector?.('[data-drawer-lanes="true"] button:not([disabled])')
      : null;
    const closeButton = content.head.querySelector?.("button[aria-label]");
    (laneBtn || closeButton || panelNode).focus?.({ preventScroll: true });
  }

  function applyDrawerPostRender(content, ctx, state) {
    if (state.savedScrollTop > 0) {
      content.body.scrollTop = state.savedScrollTop;
    }
    if (state.savedNestedScroll) {
      restoreScrollState(panelNode, state.savedNestedScroll);
    }
    host.hidden = false;
    syncAppShellInert();
    if (state.freshlyOpened) {
      focusDrawerOnOpen(content, ctx);
    } else if (state.savedFocus) {
      restoreFocusState(panelNode, state.savedFocus);
    }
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
    const freshlyOpened = ensureShell(email);
    const prevBody = panelNode.querySelector?.(".drawer-body");
    const postState = {
      freshlyOpened,
      savedScrollTop: sameTarget && prevBody ? prevBody.scrollTop || 0 : 0,
      savedNestedScroll: sameTarget ? captureScrollState(panelNode) : null,
      savedFocus: sameTarget ? captureFocusState(panelNode) : null,
    };
    panelNode.replaceChildren(el("div", "sheet-handle"), content.head, content.body);
    applyDrawerPostRender(content, ctx, postState);
  }

  function handleKeyDown(event) {
    if (host.hidden || !panelNode || document.querySelector?.("dialog[open]")) {
      return;
    }
    if (event.key === "Escape") {
      if (document.querySelector?.(".explainer-popover:popover-open")) {
        return;
      }
      requestClose();
      return;
    }
    if (event.key === "Tab") {
      trapDrawerTab(panelNode, event);
    }
  }

  const keyOptions = lifecycle ? { signal: lifecycle.signal } : undefined;
  document.addEventListener("keydown", handleKeyDown, keyOptions);

  function destroy() {
    if (lifecycle) {
      lifecycle.abort();
    } else {
      document.removeEventListener?.("keydown", handleKeyDown);
    }
    resetDrawerState();
  }

  return {
    render,
    updateContext,
    openLoginSession,
    close: requestClose,
    destroy,
    confirmDiscardIfNeeded,
    hasActiveSubpanel,
    hasUnsavedState,
  };
}
