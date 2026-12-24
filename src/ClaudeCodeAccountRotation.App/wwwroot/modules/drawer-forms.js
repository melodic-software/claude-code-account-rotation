import { accountFields, actionButton, appendFact, el, labeled } from "./dom.js";
import { hasRemoteHolder, loginOffered, sideLabel } from "./domain.js";
import {
  accountHolders,
  formatHolderLabel,
  hasPeerPullForLocalSwitch,
  localMachineLabel,
  sharedHoldersTooltip,
} from "./fleet-domain.js";
import { buildDrawerFleetLanes } from "./matrix-cells.js";
import { refused, toastResult } from "./roles.js";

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
    (result) => toastResult(api, result, `${verb}${account.email}`),
  );
}

function lockedActionButton(options) {
  const { label, className, actionKey, api, onClick, disabled = false } = options;
  const inFlight =
    typeof api?.isActionInFlight === "function"
      ? Boolean(actionKey && api.isActionInFlight(actionKey))
      : false;
  const btn = el("button", className);
  btn.type = "button";
  if (actionKey) {
    btn.dataset.actionKey = actionKey;
  }
  btn.disabled = Boolean(disabled || inFlight);
  if (inFlight) {
    btn.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    btn.appendChild(spin);
    btn.appendChild(el("span", null, label));
  } else {
    btn.textContent = label;
  }
  btn.addEventListener("click", (event) => {
    if (!btn.disabled) {
      onClick(event);
    }
  });
  return btn;
}

function buildLoginQuickButton(options) {
  const { account, dashboard, at, api, onLoginSession } = options;
  const roster = account.roster;
  if (!roster) {
    return null;
  }
  if (account.loggedOutOn) {
    return lockedActionButton({
      label: `Sign in on ${sideLabel(account.loggedOutOn)}`,
      className: "btn secondary sm fix",
      actionKey: `release:${account.loggedOutOn}`,
      api,
      onClick: () =>
        api.loginFromSide(account.loggedOutOn, account.email, (session) =>
          onLoginSession(account.email, session),
        ),
    });
  }
  if (account.isLive || account.heldAway || account.liveOn || hasRemoteHolder(account, dashboard)) {
    return null;
  }
  const offered = loginOffered(account, at, dashboard);
  if (!offered && !account.hasCredentials) {
    return null;
  }
  return lockedActionButton({
    label: account.hasCredentials ? "Sign in again" : "Sign in",
    className: `btn secondary sm${offered ? " fix" : ""}`,
    actionKey: `login:${account.email}`,
    api,
    onClick: () =>
      api.startLogin(account.email, (session) => onLoginSession(account.email, session)),
  });
}

function appendRosterQuickButtons(quickBtns, account, api) {
  const paused = Boolean(account.roster?.paused);
  quickBtns.appendChild(
    lockedActionButton({
      label: "Open claude.ai",
      className: "btn secondary sm",
      actionKey: `console-page:${account.email}:claude-ai`,
      api,
      onClick: () => api.openAccountPage(account.email, "claude-ai", "claude.ai"),
    }),
  );
  quickBtns.appendChild(
    lockedActionButton({
      label: "Open Console",
      className: "btn secondary sm",
      actionKey: `console-page:${account.email}:keys`,
      api,
      onClick: () => api.openAccountPage(account.email, "keys", "the Console's API keys page"),
    }),
  );
  quickBtns.appendChild(
    lockedActionButton({
      label: paused ? "Resume rotation" : "Pause rotation",
      className: "btn secondary sm",
      actionKey: `pause:${account.email}`,
      api,
      onClick: () => api.setPaused(account.email, !paused),
    }),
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

  const refreshLocked = Boolean(
    dashboard?.refresh?.inProgress ||
      (dashboard?.refresh?.lockedUntil && Date.parse(dashboard.refresh.lockedUntil) > at),
  );
  quickBtns.appendChild(
    lockedActionButton({
      label: "Refresh usage",
      className: "btn secondary sm",
      actionKey: `refresh:${account.email}`,
      api,
      onClick: () => api.refreshAccount(account.email),
      disabled: refreshLocked,
    }),
  );
  if (!roster && account.isLive) {
    quickBtns.appendChild(
      lockedActionButton({
        label: "Adopt onto roster",
        className: "btn primary sm",
        actionKey: `adopt:${account.email}`,
        api,
        onClick: () => api.adopt(account.email),
      }),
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
        lockedActionButton({
          label: "Check API key",
          className: "btn secondary sm",
          actionKey: `check-api-key:${account.email}`,
          api,
          onClick: () => api.checkApiKey(account.email),
        }),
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
      lockedActionButton({
        label: "Delete CI token",
        className: "btn danger sm",
        actionKey: `clear-ci-token:${account.email}`,
        api,
        onClick: () => api.clearCiTokenValue(account.email),
      }),
    );
  }
  if (roster?.consoleApiKeySetOn) {
    dangerBtns.push(
      lockedActionButton({
        label: "Delete API key",
        className: "btn danger sm",
        actionKey: `clear-key:${account.email}:api`,
        api,
        onClick: () => api.clearApiKey(account.email, false),
      }),
    );
  }
  if (roster?.adminKeySetOn) {
    dangerBtns.push(
      lockedActionButton({
        label: "Delete Admin key",
        className: "btn danger sm",
        actionKey: `clear-key:${account.email}:admin`,
        api,
        onClick: () => api.clearApiKey(account.email, true),
      }),
    );
  }
  if (!account.isLive) {
    const legacyBusy =
      typeof api?.isActionInFlight === "function" ? false : Boolean(api?.isBusy?.());
    const rem = lockedActionButton({
      label: "Remove account",
      className: "btn danger sm",
      actionKey: `remove-account:${account.email}`,
      api,
      onClick: () => api.removeAccount(account.email),
      disabled: Boolean(account.heldAway) || legacyBusy,
    });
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
  return api.mutate("/api/accounts", "POST", { email: account.email }, (res) =>
    toastResult(api, res, `${account.email} is back on the roster`),
  );
}

function uniqueMachineLabels(localPresent, localLabel, peers) {
  return [...new Set([...(localPresent ? [localLabel] : []), ...peers])];
}

function appendFleetHoldersRow(list, holders) {
  if (!holders.length) {
    return;
  }
  const dd = appendFact(list, "Active holders", undefined, "drawer-fleet-holders");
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
    appendFact(list, "Signed in on", loggedInMachines.join(", "));
  }

  const hasLocalSecret = Boolean(
    account.roster?.ciTokenStoredOn ||
      account.roster?.consoleApiKeySetOn ||
      account.roster?.adminKeySetOn,
  );
  const secretHosts = uniqueMachineLabels(hasLocalSecret, localLabel, peerSecrets);
  if (secretHosts.length) {
    appendFact(list, "Stored CI secrets", `Stored on ${secretHosts.join(", ")}`);
  }

  if (hasPullHint) {
    appendFact(
      list,
      "Peer pull",
      `Available via ${account.peerPullAvailableFrom} (switching a side of this machine pulls a parked token family)`,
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
