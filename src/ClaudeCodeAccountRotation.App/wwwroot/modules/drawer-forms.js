import { accountFields, actionButton, el, labeled } from "./dom.js";
import { loginOffered, sideLabel } from "./domain.js";
import {
  accountHolders,
  formatHolderLabel,
  hasPeerPullForLocalSwitch,
  isOnlineHolder,
  localMachineLabel,
  sharedHoldersTooltip,
} from "./fleet-domain.js";
import { buildDrawerFleetLanes } from "./matrix-cells.js";
import { refused } from "./roles.js";

export function buildAddAccountBody(api, onClose, onDirty) {
  const wrap = el("div", "drawer-body");
  const form = el("form", "roster-form");
  const markDirty = () => onDirty?.(true);
  form.addEventListener("input", markDirty);
  form.addEventListener("change", markDirty);
  const email = el("input");
  email.id = "add-email";
  email.name = "email";
  email.type = "email";
  email.required = true;
  email.autocomplete = "off";
  email.placeholder = "you@example.com";
  labeled(form, "Email", email);

  const emailError = el("p", "field-error");
  emailError.id = "add-email-error";
  emailError.setAttribute("role", "alert");
  emailError.hidden = true;
  form.appendChild(emailError);

  const fieldsBox = el("div", "fields");
  const fields = accountFields(fieldsBox, null, api.getProfiles());
  form.appendChild(fieldsBox);
  email.addEventListener("input", () => {
    emailError.hidden = true;
    email.removeAttribute("aria-invalid");
    fields.autoMatch(email.value);
  });

  const actions = el("div", "form-actions");
  const submit = el("button", "btn primary", "Add an account");
  submit.type = "submit";
  actions.appendChild(submit);
  actions.appendChild(actionButton("Cancel", "btn quiet", onClose));
  form.appendChild(actions);

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const body = fields.read();
    body.email = email.value.trim();
    if (!body.email) {
      emailError.textContent = "Enter an email address first.";
      emailError.hidden = false;
      email.setAttribute("aria-invalid", "true");
      email.setAttribute("aria-describedby", emailError.id);
      email.focus();
      return;
    }
    submit.disabled = true;
    try {
      await api.mutate("/api/accounts", "POST", body, (result) => {
        if (result.ok) {
          onDirty?.(false);
          api.showToast(`${body.email} added; sign in before switching to it`, "ok");
          onClose();
        } else {
          api.showToast(refused(result.body), "error");
        }
      });
    } finally {
      submit.disabled = false;
    }
  });

  wrap.appendChild(form);
  queueMicrotask(() => email.focus());
  return wrap;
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

function buildLoginQuickButton(options) {
  const { account, dashboard, at, api, onLoginSession } = options;
  const roster = account.roster;
  if (!roster) {
    return null;
  }
  if (account.loggedOutOn) {
    return actionButton(
      `Sign in on ${sideLabel(account.loggedOutOn)}`,
      "btn secondary sm fix",
      () =>
        api.loginFromSide(account.loggedOutOn, account.email, (session) =>
          onLoginSession(account.email, session),
        ),
    );
  }
  const heldRemotely = (account.holders || []).some(
    (holder) => !holder.isLocal && isOnlineHolder(holder, dashboard),
  );
  if (account.isLive || account.heldAway || account.liveOn || heldRemotely) {
    return null;
  }
  if (loginOffered(account, at, dashboard)) {
    return actionButton(
      account.hasCredentials ? "Sign in again" : "Sign in",
      "btn secondary sm fix",
      () => api.startLogin(account.email, (session) => onLoginSession(account.email, session)),
    );
  }
  if (account.hasCredentials) {
    return actionButton("Sign in again", "btn secondary sm", () =>
      api.startLogin(account.email, (session) => onLoginSession(account.email, session)),
    );
  }
  return null;
}

function appendRosterQuickButtons(quickBtns, account, api) {
  const paused = Boolean(account.roster?.paused);
  quickBtns.appendChild(
    actionButton("Open claude.ai", "btn secondary sm", () =>
      api.openAccountPage(account.email, "claude-ai", "claude.ai"),
    ),
  );
  quickBtns.appendChild(
    actionButton("Open Console", "btn secondary sm", () =>
      api.openAccountPage(account.email, "keys", "the Console's API keys page"),
    ),
  );
  quickBtns.appendChild(
    actionButton(paused ? "Resume rotation" : "Pause rotation", "btn secondary sm", () =>
      api.setPaused(account.email, !paused),
    ),
  );
}

export function buildQuickActionsSection(ctx, at, onLoginSession) {
  const { account, dashboard, sides, api } = ctx;
  const roster = account.roster;
  const wrap = el("div", "drawer-quick-wrap");
  wrap.appendChild(buildDrawerFleetLanes({ account, dashboard, sides, api, onLoginSession }));

  const quick = el("section", "drawer-section");
  quick.appendChild(el("h3", "section-label", "Quick actions"));
  const quickBtns = el("div", "action-grid");

  quickBtns.appendChild(
    actionButton("Refresh usage", "btn secondary sm", () => api.refreshAccount(account.email)),
  );
  if (!roster && account.isLive) {
    quickBtns.appendChild(
      actionButton("Adopt onto roster", "btn primary sm", () => api.adopt(account.email)),
    );
  }
  const loginBtn = buildLoginQuickButton({ account, dashboard, at, api, onLoginSession });
  if (loginBtn) {
    quickBtns.appendChild(loginBtn);
  }
  if (roster) {
    appendRosterQuickButtons(quickBtns, account, api);
  }
  quick.appendChild(quickBtns);
  wrap.appendChild(quick);
  return wrap;
}

export function buildCiSecretsSection(account, api, openSubpanel) {
  const roster = account.roster;
  const ciSec = el("section", "drawer-section");
  ciSec.appendChild(el("h3", "section-label", "CI tokens and API keys"));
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
      "btn secondary sm",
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
        "btn secondary sm",
        () => toggleApiCreditExhausted(account, api),
      ),
    );
  }
  if (roster.adminKeySetOn) {
    ciBtns.appendChild(
      actionButton("Replace Admin key", "btn secondary sm", () => openSubpanel("admin-key")),
    );
    if (roster.consoleApiKeySetOn) {
      ciBtns.appendChild(
        actionButton("Check API key", "btn secondary sm", () => api.checkApiKey(account.email)),
      );
    }
  }
  ciSec.appendChild(ciBtns);
  return ciSec;
}

export function buildDangerZoneSection(account, api) {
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
    if (account.heldAway) {
      rem.title = "Release this account from the other side before removing it";
    }
    dangerBtns.push(rem);
  }
  if (!dangerBtns.length) {
    return null;
  }
  const dangerSec = el("section", "drawer-section danger-zone");
  dangerSec.appendChild(el("h3", "section-label", "Danger zone"));
  const row = el("div", "action-grid");
  for (const b of dangerBtns) {
    row.appendChild(b);
  }
  dangerSec.appendChild(row);
  return dangerSec;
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

export function buildAcrossFleetSection(account, dashboard, api) {
  const holders = accountHolders(account, dashboard);
  const localLabel = localMachineLabel(dashboard);
  const peerLogins = Array.isArray(account.peerLoggedInMachines)
    ? account.peerLoggedInMachines
    : [];
  const peerSecrets = Array.isArray(account.peerStoredSecrets) ? account.peerStoredSecrets : [];
  const hasPullHint = hasPeerPullForLocalSwitch(account);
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
        `Available via ${account.peerPullAvailableFrom} (switching a local lane pulls a spare parked login)`,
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
