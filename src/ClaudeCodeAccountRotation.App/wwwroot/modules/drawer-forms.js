import { actionButton, appendFact, el, labeled } from "./dom.js";
import {
  capitalizeBrowser,
  hasRemoteHolder,
  loginOffered,
  normalizeKey,
  pluralize,
  sameEmail,
  sideLabel,
  uniqueName,
} from "./domain.js";
import {
  accountHolders,
  formatHolderLabel,
  hasPeerPullForLocalSwitch,
  localMachineLabel,
  sharedHoldersTooltip,
} from "./fleet-domain.js";
import { buildDrawerFleetLanes } from "./matrix-cells.js";
import { refused, toastResult } from "./roles.js";
import { buildSharedProfileExplainer } from "./ui/explainer.js";

const BROWSER_CHOICES = ["", "chrome", "edge", "brave"];
const OTHER_PROFILE = "other";

function profileUsageKey(browser, directory) {
  return `${normalizeKey(browser)}|${normalizeKey(directory)}`;
}

function buildProfileUsageMap(accounts, currentEmail) {
  const map = new Map();
  for (const other of accounts || []) {
    if (currentEmail && sameEmail(other.email, currentEmail)) {
      continue;
    }
    const browser = other.roster?.browser;
    const directory = other.roster?.browserProfileDirectory;
    if (!browser || !directory) {
      continue;
    }
    const key = profileUsageKey(browser, directory);
    const label = uniqueName(other, accounts || [other]);
    const list = map.get(key) || [];
    if (!list.includes(label)) {
      list.push(label);
    }
    map.set(key, list);
  }
  return map;
}

function indexOfCatalogProfile(catalog, browser, directory) {
  return catalog.findIndex(
    (found) =>
      normalizeKey(found.browser) === normalizeKey(browser) &&
      normalizeKey(found.directory) === normalizeKey(directory),
  );
}

function populateProfileSelect(select, catalog, usageMap) {
  select.replaceChildren();
  const none = el("option", null, "No browser profile mapped");
  none.value = "";
  select.appendChild(none);
  const groups = {};
  catalog.forEach((found, index) => {
    if (!groups[found.browser]) {
      groups[found.browser] = el("optgroup");
      groups[found.browser].label = capitalizeBrowser(found.browser);
      select.appendChild(groups[found.browser]);
    }
    const usedBy = usageMap.get(profileUsageKey(found.browser, found.directory)) || [];
    const usedSuffix = usedBy.length ? ` (used by ${usedBy.join(", ")})` : "";
    const emailPart = found.email ? ` <${found.email}>` : "";
    const label = `${found.name}${emailPart} (${found.directory})${usedSuffix}`;
    const option = el("option", null, label);
    option.value = String(index);
    groups[found.browser].appendChild(option);
  });
  const other = el("option", null, "Another profile (type the directory)");
  other.value = OTHER_PROFILE;
  select.appendChild(other);
}

async function fetchUpdatedProfiles(api) {
  if (typeof api?.refreshBrowserProfiles === "function") {
    const refreshed = await api.refreshBrowserProfiles();
    if (Array.isArray(refreshed)) {
      return refreshed;
    }
    const fromGetter = api.getProfiles?.();
    return Array.isArray(fromGetter) ? fromGetter : null;
  }
  if (typeof api?.send === "function") {
    const res = await api.send("/api/browser-profiles", "GET", null);
    if (res?.ok && Array.isArray(res.body)) {
      return res.body;
    }
  }
  return null;
}

export function buildAccountRosterFields(options) {
  const { container, entry, currentEmail, accounts, api } = options || {};
  const values = entry || {};
  let catalog = Array.isArray(api?.getProfiles?.()) ? api.getProfiles().slice() : [];
  const usageMap = buildProfileUsageMap(accounts, currentEmail);

  const alias = el("input");
  alias.type = "text";
  alias.className = "alias";
  alias.placeholder = "Short display name, e.g. weekly";
  alias.value = values.alias || "";
  labeled(container, "Display name", alias);

  const browser = el("select");
  for (const name of BROWSER_CHOICES) {
    const option = el("option", null, name === "" ? "No browser mapped" : capitalizeBrowser(name));
    option.value = name;
    browser.appendChild(option);
  }
  browser.value = values.browser || "";
  labeled(container, "Browser", browser);

  const profile = el("select");
  profile.id = "roster-profile-select";
  populateProfileSelect(profile, catalog, usageMap);
  const profileField = el("div", "field");
  const profileLabel = el("label", null, "Browser profile");
  profileLabel.htmlFor = "roster-profile-select";
  profileLabel.setAttribute("for", "roster-profile-select");
  profileField.appendChild(profileLabel);
  const profilePicker = el("div", "profile-picker-row");
  profilePicker.appendChild(profile);
  const reloadBtn = el("button", "btn quiet sm", "Reload profiles");
  reloadBtn.type = "button";
  reloadBtn.dataset.actionKey = "refresh-browser-profiles";
  profilePicker.appendChild(reloadBtn);
  profileField.appendChild(profilePicker);
  container.appendChild(profileField);

  const typed = el("input");
  typed.type = "text";
  typed.placeholder = "e.g. Profile 3";
  const typedRow = labeled(container, "Profile directory", typed);

  const ackBox = el("input");
  ackBox.type = "checkbox";
  ackBox.checked = Boolean(values.acknowledgeSharedBrowserProfile);
  ackBox.dataset.testid = "ack-shared-profile";
  const ackRow = el("div", "say-with-explainer");
  labeled(ackRow, "Acknowledge shared browser profile", ackBox);
  ackRow.appendChild(buildSharedProfileExplainer());
  container.appendChild(ackRow);

  function applyProfileSelection(targetBrowser, targetDir) {
    const mapped = targetDir ? indexOfCatalogProfile(catalog, targetBrowser || "", targetDir) : -1;
    if (mapped >= 0) {
      profile.value = String(mapped);
    } else if (targetDir) {
      profile.value = OTHER_PROFILE;
      typed.value = targetDir;
    } else {
      profile.value = "";
    }
    typedRow.hidden = profile.value !== OTHER_PROFILE;
  }

  applyProfileSelection(values.browser, values.browserProfileDirectory);

  let handPicked = false;
  const selectedProfile = () =>
    profile.value !== "" && profile.value !== OTHER_PROFILE
      ? catalog[Number(profile.value)] || null
      : null;

  function sync() {
    typedRow.hidden = profile.value !== OTHER_PROFILE;
  }

  profile.addEventListener("change", () => {
    handPicked = true;
    const found = selectedProfile();
    if (found) {
      browser.value = found.browser;
    }
    sync();
  });

  reloadBtn.addEventListener("click", () => {
    if (reloadBtn.disabled) {
      return;
    }
    const current = selectedProfile();
    const currentDir = current
      ? current.directory
      : profile.value === OTHER_PROFILE
        ? typed.value.trim()
        : "";
    const currentBrowser = current ? current.browser : browser.value;
    reloadBtn.disabled = true;
    reloadBtn.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    reloadBtn.replaceChildren(spin, el("span", null, "Reloading..."));
    void fetchUpdatedProfiles(api)
      .then((nextCatalog) => {
        if (nextCatalog) {
          catalog = nextCatalog.slice();
          populateProfileSelect(profile, catalog, usageMap);
          applyProfileSelection(currentBrowser, currentDir);
          api?.showToast?.(`Reloaded ${pluralize(catalog.length, "browser profile")}.`, "ok");
        }
      })
      .finally(() => {
        reloadBtn.disabled = false;
        reloadBtn.removeAttribute("aria-busy");
        reloadBtn.replaceChildren(document.createTextNode("Reload profiles"));
      });
  });

  return {
    read() {
      const found = selectedProfile();
      return {
        alias: alias.value.trim() || null,
        browser: browser.value || null,
        browserProfileDirectory: found
          ? found.directory
          : profile.value === OTHER_PROFILE
            ? typed.value.trim() || null
            : null,
        acknowledgeSharedBrowserProfile: Boolean(ackBox.checked),
      };
    },
    autoMatch(address) {
      if (handPicked) {
        return;
      }
      const wanted = normalizeKey(address);
      const index = wanted ? catalog.findIndex((item) => normalizeKey(item.email) === wanted) : -1;
      profile.value = index < 0 ? "" : String(index);
      if (index >= 0) {
        browser.value = catalog[index].browser;
      }
      sync();
    },
    reset() {
      handPicked = false;
      alias.value = values.alias || "";
      browser.value = values.browser || "";
      typed.value = "";
      ackBox.checked = Boolean(values.acknowledgeSharedBrowserProfile);
      applyProfileSelection(values.browser, values.browserProfileDirectory);
      sync();
    },
  };
}

export function buildAddAccountBody(api, onClose, onDirty, dashboard) {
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
  const fields = buildAccountRosterFields({
    container: fieldsBox,
    entry: null,
    currentEmail: null,
    accounts: dashboard?.accounts || [],
    api,
  });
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
    `api-credit:${account.email}`,
  );
}

function lockedActionButton(options) {
  const { label, className, actionKey, api, onClick, disabled = false, title } = options;
  const inFlight =
    typeof api?.isActionInFlight === "function"
      ? Boolean(actionKey && api.isActionInFlight(actionKey))
      : false;
  const btn = el("button", className);
  btn.type = "button";
  if (actionKey) {
    btn.dataset.actionKey = actionKey;
  }
  if (disabled) {
    btn.setAttribute("data-base-disabled", "true");
  }
  if (title) {
    btn.title = title;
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
      title: refreshLocked ? "Usage refresh is in progress or cooling down" : undefined,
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
      lockedActionButton({
        label: roster.apiCreditExhausted ? "Clear API credit stop" : "Mark API credit spent",
        className: "btn secondary sm",
        actionKey: `api-credit:${account.email}`,
        api,
        onClick: () => toggleApiCreditExhausted(account, api),
      }),
    );
  }
  if (roster.adminKeySetOn) {
    ciBtns.appendChild(
      actionButton("Replace admin key", "btn secondary sm", () => openSubpanel("admin-key")),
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
        label: "Delete admin key",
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
  return api.mutate(
    "/api/accounts",
    "POST",
    { email: account.email },
    (res) => toastResult(api, res, `${account.email} is back on the roster`),
    `restore-roster:${account.email}`,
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
  const legacyBusy = typeof api?.isActionInFlight === "function" ? false : Boolean(api?.isBusy?.());
  const addBackBtn = lockedActionButton({
    label: "Add back to roster",
    className: "btn primary sm",
    actionKey: account.isLive ? `adopt:${account.email}` : `restore-roster:${account.email}`,
    api,
    disabled: legacyBusy,
    onClick: () => {
      void restoreOffRosterAccount(account, api);
    },
  });
  acts.appendChild(addBackBtn);

  const removeBlocked = Boolean(account.isLive || account.heldAway);
  const removeBtn = lockedActionButton({
    label: "Remove local credentials",
    className: "btn danger sm",
    actionKey: `remove-account:${account.email}`,
    api,
    disabled: removeBlocked || legacyBusy,
    title: account.isLive
      ? "Switch this machine to another account before removing local credentials"
      : account.heldAway
        ? "Release this account from the other side before removing local credentials"
        : undefined,
    onClick: () => {
      void api.removeAccount(account.email);
    },
  });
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
