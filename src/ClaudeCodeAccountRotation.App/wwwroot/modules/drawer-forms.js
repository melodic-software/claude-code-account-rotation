import { accountFields, actionButton, el, labeled } from "./dom.js";
import {
  canOfferSessionLoginForSide,
  loginOffered,
  shortSideLabel,
  sideLabel,
  switchBlocked,
} from "./domain.js";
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

function buildLoginQuickButton(account, at, api, onLoginSession) {
  const roster = account.roster;
  if (!roster) {
    return null;
  }
  if (!account.isLive && (loginOffered(account, at) || !account.hasCredentials)) {
    return actionButton(
      account.hasCredentials ? "Sign in again" : "Sign in",
      "btn secondary sm fix",
      () => api.startLogin(account.email, (session) => onLoginSession(account.email, session)),
    );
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
  if (!account.isLive) {
    return actionButton("Sign in again", "btn secondary sm", () =>
      api.startLogin(account.email, (session) => onLoginSession(account.email, session)),
    );
  }
  return null;
}

function disabledSwitchReason(account, dashboard, targetLabel) {
  if (dashboard.banner) {
    return "Switching is off while reconciliation banner is active";
  }
  if (account.cliLoggedOut) {
    return "Sign in again before switching";
  }
  if (!account.hasCredentials) {
    return "Sign in first so credentials are parked here";
  }
  if (account.heldAway) {
    return `Currently held by another target; add a session login to use on ${targetLabel} too`;
  }
  return `Unavailable on ${targetLabel}`;
}

function buildWinSwitchButton(account, dashboard, api, onLoginSession) {
  const offerSession = !account.canSwitchHere && canOfferSessionLoginForSide(account, true);
  const sw = actionButton(
    offerSession ? "Add session for Win" : "Switch to Win",
    offerSession ? "btn secondary sm fix" : "btn primary sm",
    () =>
      offerSession
        ? api.startSessionLogin(account.email, (session) => onLoginSession(account.email, session))
        : api.switchTo(account.email),
  );
  sw.disabled = offerSession
    ? Boolean(dashboard.banner) || api.isBusy()
    : switchBlocked(account, dashboard, api.isBusy());
  if (offerSession) {
    sw.title = "Every existing session is active elsewhere; create a second login to share on Win";
  } else if (sw.disabled) {
    sw.title = disabledSwitchReason(account, dashboard, "Win");
  }
  return sw;
}

function buildSideSwitchButton(side, account, dashboard, api, onLoginSession) {
  const refusedSide = !(account.offeredTo || []).includes(side.side);
  const offerSideSession = refusedSide && canOfferSessionLoginForSide(account, side.online);
  const label = shortSideLabel(side.side);
  const swSide = actionButton(
    offerSideSession ? `Add session for ${label}` : `Switch ${label}`,
    offerSideSession ? "btn secondary sm fix" : "btn secondary sm",
    () =>
      offerSideSession
        ? api.startSessionLogin(account.email, (session) => onLoginSession(account.email, session))
        : api.switchSide(side.side, account.email),
  );
  swSide.disabled = offerSideSession
    ? Boolean(dashboard.banner) || api.isBusy()
    : refusedSide || Boolean(dashboard.banner) || api.isBusy();
  if (offerSideSession) {
    swSide.title = `Every existing session is active elsewhere; add a session login to use on ${label}`;
  } else if (swSide.disabled) {
    swSide.title = side.online
      ? disabledSwitchReason(account, dashboard, label)
      : `${sideLabel(side.side)} is offline`;
  }
  return swSide;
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
  const quick = el("section", "drawer-section");
  quick.appendChild(el("h3", "section-label", "Quick actions"));
  const quickBtns = el("div", "action-grid");

  if (!account.isLive) {
    quickBtns.appendChild(buildWinSwitchButton(account, dashboard, api, onLoginSession));
  }
  for (const side of sides || []) {
    if (side.liveAccount !== account.email) {
      quickBtns.appendChild(buildSideSwitchButton(side, account, dashboard, api, onLoginSession));
    }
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
    appendRosterQuickButtons(quickBtns, account, api);
  }
  quick.appendChild(quickBtns);
  return quick;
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
