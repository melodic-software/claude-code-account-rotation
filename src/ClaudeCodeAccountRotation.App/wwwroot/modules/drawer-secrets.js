import {
  actionButton,
  appendTextWithCode,
  checkLimitStops,
  confirmAction,
  costQuestions,
  el,
  labeled,
  profileCardLabel,
} from "./dom.js";
import {
  clearInvalidOnInput,
  createPanelStatus,
  pollCiTokenSettlement,
  setStatusError,
  setStatusInfo,
} from "./drawer-sessions.js";
import {
  apiCreditNotice,
  apiKeyBody,
  assignHalves,
  assignTargets,
  catalogNotice,
  ciNoRolesWords,
  ciPanelChecked,
  ciPanelWords,
  ciTokenValueBody,
  costSettingsBody,
  jobRowView,
  jobSummary,
  keyRoleChoices,
  keyStoredWords,
  limitStopSources,
  newRoleItem,
  refused,
  typedRoleNeedsKey,
} from "./roles.js";

const CONSOLE_KEY_NAME = "github-actions";
const CI_SESSION_POLL_MS = 2000;
const CI_SETTLE_MAX_MS = 300000;
const NETWORK_ERROR_COPY =
  "Could not reach the local service. Ensure Account rotation is running and try again.";

function keyKind(admin) {
  return admin
    ? {
        path: "/admin-key",
        title: "Admin key",
        label: "admin key",
        page: { name: "admin-keys", title: "Admin keys" },
      }
    : {
        path: "/api-key",
        title: "Console API key",
        label: "API key",
        page: { name: "keys", title: "API keys" },
      };
}

function submitRow(form, label, onCancel) {
  const actions = el("div", "form-actions");
  const submit = el("button", "btn primary sm", label);
  submit.type = "submit";
  actions.appendChild(submit);
  actions.appendChild(actionButton("Cancel", "btn quiet sm", onCancel));
  form.appendChild(actions);
  return submit;
}

function signInNodes(session) {
  const link = el("a", "drawer-link", "Open the sign-in page");
  link.href = session.signInUrl;
  link.target = "_blank";
  link.rel = "noopener noreferrer";
  if (!session.browserError) {
    return [link];
  }
  return [
    link,
    el(
      "p",
      "muted",
      `The mapped browser did not open: ${session.browserError} Use the link above.`,
    ),
  ];
}

function buildCodeForm(onCancel) {
  const form = el("form", "roster-form");
  const code = el("input");
  code.type = "text";
  code.autocomplete = "off";
  code.placeholder = "Paste the code here";
  labeled(form, "Sign-in code", code);
  return { form, code, submit: submitRow(form, "Submit code", onCancel) };
}

export function buildLoginCodePanel(email, session, api, onDone) {
  const panel = el("section", "drawer-subpanel");
  const title = session.sessionFamily
    ? `Adding token family ${session.sessionFamily} for ${email}`
    : `Signing ${email} in`;
  panel.appendChild(el("h3", "subpanel-title", title));

  for (const node of signInNodes(session)) {
    panel.appendChild(node);
  }

  const status = createPanelStatus(
    "Sign in, then paste the code that page shows. This login expires in ten minutes.",
  );
  panel.appendChild(status);

  const { form, code, submit } = buildCodeForm(onDone);
  clearInvalidOnInput(code);
  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const trimmed = code.value.trim();
    if (!trimmed) {
      setStatusError(status, "Paste the sign-in code from the browser page first.", code);
      return;
    }
    setStatusInfo(status, "Checking that code...", code);
    submit.disabled = true;
    try {
      const result = await api.send(
        `/api/login-sessions/${encodeURIComponent(session.id)}/code`,
        "POST",
        { code: trimmed },
      );
      if (!result.ok) {
        setStatusError(status, refused(result.body), code);
        return;
      }
      code.value = "";
      if (result.body.state !== "Completed") {
        setStatusInfo(status, result.body.message || "Still waiting on the sign-in page.", code);
        return;
      }
      api.showToast(result.body.message || `${email} is logged in`, "ok");
      onDone();
      await api.refresh(true);
    } catch {
      setStatusError(status, NETWORK_ERROR_COPY, code);
    } finally {
      submit.disabled = false;
    }
  });
  panel.appendChild(form);
  queueMicrotask(() => code.focus());
  return panel;
}

function buildCatalogLoader(notice, api, onReload) {
  const box = el("div", "inline-notice");
  box.appendChild(el("p", "muted", notice));
  const status = createPanelStatus();
  const btn = actionButton("Load lane catalog", "btn secondary sm", async () => {
    btn.disabled = true;
    setStatusInfo(status, "Reading the lane catalog...");
    try {
      const result = await api.send("/api/lane-catalog/refresh", "POST");
      if (!result.ok) {
        setStatusError(status, refused(result.body));
        return;
      }
      api.updateCatalog(result.body);
      onReload();
    } catch {
      setStatusError(status, NETWORK_ERROR_COPY);
    } finally {
      btn.disabled = false;
    }
  });
  box.appendChild(btn);
  box.appendChild(status);
  return box;
}

function buildInlineRoleCheck(api, onReload) {
  const box = el("form", "roster-form inline-notice");
  box.appendChild(el("p", "muted", ciNoRolesWords(api.getLastRoleCheck())));
  const org = el("input");
  org.type = "text";
  org.autocomplete = "off";
  org.placeholder = "octo-org";
  labeled(box, "Organization (optional when a role names one)", org);
  const check = el("button", "btn secondary sm", "Check roles");
  check.type = "submit";
  box.appendChild(check);
  const status = createPanelStatus();
  box.appendChild(status);
  box.addEventListener("submit", async (event) => {
    event.preventDefault();
    check.disabled = true;
    setStatusInfo(status, "Reading GitHub secrets...");
    try {
      const result = await api.checkRoles(org.value);
      if (!result.ok) {
        setStatusError(status, refused(result.body));
        return;
      }
      onReload();
    } catch {
      setStatusError(status, NETWORK_ERROR_COPY);
    } finally {
      check.disabled = false;
    }
  });
  return box;
}

async function resolveGenerateCiPayload(options) {
  const { roles, boxes, prefix, where, cost, account, dashboard, api } = options;
  const keyedPicked = roles.some((role, index) => boxes[index].checked && role.keyed);
  const picked = roles.filter((_, index) => boxes[index].checked).map((role) => role.item);
  const created = newRoleItem(
    prefix.value,
    where.value,
    api.getLastRoleCheck(),
    dashboard.tokenOnlyRolePrefixes,
  );
  if (created?.error) {
    return { error: created.error };
  }
  if (created) {
    const ask = api.confirm || confirmAction;
    const ok = await ask({
      title: "Create organization role?",
      body: created.confirm,
      confirmLabel: "Create role",
    });
    if (!ok) {
      return null;
    }
    picked.push(created.item);
  }
  if (!picked.length) {
    return { error: "Pick at least one role." };
  }
  const body = { roles: picked };
  if (cost && (keyedPicked || created)) {
    const reading = cost.read();
    const answered = costSettingsBody(reading.autoReload, reading.extraUsage, account.email);
    if (answered.error && keyedPicked) {
      return { error: answered.error };
    }
    if (!answered.error) {
      body.costSettings = answered.costSettings;
    }
  }
  return { body, picked };
}

function mountCiTokenCodeStage(options) {
  const { panel, status, session, account, api, onSettle, onClose } = options;
  for (const node of signInNodes(session)) {
    panel.insertBefore(node, status);
  }
  setStatusInfo(
    status,
    `Sign in as ${account.email}, then paste the code that page shows. This expires in ten minutes.`,
  );
  const { form, code, submit } = buildCodeForm(onClose);
  clearInvalidOnInput(code);
  form.addEventListener("submit", async (ev) => {
    ev.preventDefault();
    const trimmed = code.value.trim();
    if (!trimmed) {
      setStatusError(status, "Paste the sign-in code from the browser page first.", code);
      return;
    }
    submit.disabled = true;
    setStatusInfo(status, "Checking that code and setting the secret...", code);
    try {
      const codeRes = await api.send(
        `/api/ci-token-sessions/${encodeURIComponent(session.id)}/code`,
        "POST",
        { code: trimmed },
      );
      if (!codeRes.ok) {
        setStatusError(status, refused(codeRes.body), code);
        return;
      }
      code.value = "";
      form.remove();
      await onSettle(session.id, codeRes.body);
    } catch {
      setStatusError(status, NETWORK_ERROR_COPY, code);
    } finally {
      submit.disabled = false;
    }
  });
  panel.appendChild(form);
  code.focus();
}

export function buildGenerateCiTokenPanel(ctx) {
  const { account, dashboard, api, activeSession, onSessionStarted, onClose, onRerender, signal } =
    ctx;
  let activeSettleController = null;
  const abortSettle = () => {
    activeSettleController?.abort();
    activeSettleController = null;
  };
  const win = typeof window === "undefined" ? null : window;
  const handleClose = () => {
    abortSettle();
    win?.removeEventListener?.("pagehide", abortSettle);
    onClose?.();
  };
  signal?.addEventListener?.("abort", abortSettle, { once: true });
  win?.addEventListener?.("pagehide", abortSettle, { once: true });
  const panel = el("section", "drawer-subpanel");
  panel.appendChild(el("h3", "subpanel-title", `Generate CI token for ${account.email}`));

  const roster = account.roster;
  const profileLabel =
    roster?.browser && roster?.browserProfileDirectory
      ? profileCardLabel(api.getProfiles(), roster.browser, roster.browserProfileDirectory)
      : null;
  const words = ciPanelWords(roster, profileLabel);
  panel.appendChild(el("p", "subpanel-copy", words.intro));
  const detailPara = el("p", "muted subpanel-copy");
  appendTextWithCode(detailPara, words.detail, ["claude setup-token"]);
  panel.appendChild(detailPara);

  const catalog = dashboard.laneCatalog;
  const cataloged = Boolean(catalog?.roles?.length);
  const roles = assignTargets(dashboard.accounts, api.getLastRoleCheck(), catalog);
  const notice = catalogNotice(catalog, Date.now());
  if (notice) {
    panel.appendChild(buildCatalogLoader(notice, api, onRerender));
  } else if (!roles.length) {
    panel.appendChild(buildInlineRoleCheck(api, onRerender));
  }

  const form = el("form", "roster-form");
  const checked = ciPanelChecked(roles, account.email);
  const boxes = roles.map((role, index) => {
    const box = el("input");
    box.type = "checkbox";
    box.checked = checked[index];
    labeled(form, role.label, box);
    return box;
  });

  const prefix = el("input");
  prefix.type = "text";
  prefix.placeholder = "INTAKE";
  const where = el("input");
  where.type = "text";
  where.placeholder = "octo-org";
  if (!cataloged) {
    labeled(form, "New role (prefix, optional)", prefix);
    labeled(form, "New role's organization", where);
  }

  const needsCostCheck = roles.some((role) => role.keyed) || !cataloged;
  const cost = needsCostCheck ? costQuestions(form, account) : null;
  const start = submitRow(form, words.start, handleClose);

  function syncCost() {
    if (!cost) {
      start.disabled = false;
      return;
    }
    const keyedChecked = roles.some((role, index) => boxes[index].checked && role.keyed);
    const typedKeyed =
      !cataloged && typedRoleNeedsKey(prefix.value, dashboard.tokenOnlyRolePrefixes);
    const needsKey = keyedChecked || typedKeyed;
    cost.container.hidden = !needsKey;
    start.disabled = needsKey && cost.blocked;
  }

  for (const box of boxes) {
    box.addEventListener("change", syncCost);
  }
  if (!cataloged) {
    prefix.addEventListener("input", syncCost);
  }
  syncCost();

  const status = createPanelStatus();
  const maxSettleMs = Number(ctx.maxSettleMs) > 0 ? Number(ctx.maxSettleMs) : CI_SETTLE_MAX_MS;
  const pollIntervalMs =
    Number(ctx.pollIntervalMs) > 0 ? Number(ctx.pollIntervalMs) : CI_SESSION_POLL_MS;
  const settleCiToken = (id, initialSession) => {
    abortSettle();
    activeSettleController = typeof AbortController === "function" ? new AbortController() : null;
    const settleSignal =
      signal && activeSettleController && typeof AbortSignal?.any === "function"
        ? AbortSignal.any([signal, activeSettleController.signal])
        : activeSettleController?.signal || signal;
    return pollCiTokenSettlement({
      id,
      initialSession,
      status,
      account,
      api,
      maxSettleMs,
      pollIntervalMs,
      signal: settleSignal,
      onClose: handleClose,
    });
  };

  async function startSession(body) {
    start.disabled = true;
    setStatusInfo(status, "Starting claude setup-token...");
    try {
      const result = await api.send(
        `/api/accounts/${encodeURIComponent(account.email)}/ci-token`,
        "POST",
        body,
      );
      if (!result.ok) {
        setStatusError(status, refused(result.body));
        return;
      }
      const session = result.body;
      onSessionStarted?.(session);
      form.remove();
      mountCiTokenCodeStage({
        panel,
        status,
        session,
        account,
        api,
        onSettle: settleCiToken,
        onClose: handleClose,
      });
    } catch {
      setStatusError(status, NETWORK_ERROR_COPY);
    } finally {
      syncCost();
    }
  }

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const resolved = await resolveGenerateCiPayload({
      roles,
      boxes,
      prefix,
      where,
      cost,
      account,
      dashboard,
      api,
    });
    if (!resolved) {
      return;
    }
    if (resolved.error) {
      setStatusError(status, resolved.error);
      return;
    }
    const sources = limitStopSources(resolved.picked, dashboard.accounts, account.email);
    void checkLimitStops({
      sources,
      accounts: dashboard.accounts,
      host: panel,
      anchor: status,
      onProceed: () => {
        void startSession(resolved.body);
      },
    });
  });

  if (activeSession) {
    panel.appendChild(status);
    mountCiTokenCodeStage({
      panel,
      status,
      session: activeSession,
      account,
      api,
      onSettle: settleCiToken,
      onClose: handleClose,
    });
    return panel;
  }

  panel.appendChild(form);
  panel.appendChild(status);
  return panel;
}

export function buildStoreCiTokenPanel(account, api, onClose) {
  const panel = el("section", "drawer-subpanel");
  panel.appendChild(el("h3", "subpanel-title", `Store CI token for ${account.email}`));
  const copy = el("p", "muted subpanel-copy");
  appendTextWithCode(
    copy,
    "Paste a token from claude setup-token for this account. It is kept only in this machine's OS store and never shown again.",
    ["claude setup-token"],
  );
  panel.appendChild(copy);
  const form = el("form", "roster-form");
  const field = el("input");
  field.type = "password";
  field.autocomplete = "off";
  field.spellcheck = false;
  labeled(form, "CI token", field);
  const save = submitRow(form, "Store", onClose);
  const status = createPanelStatus();
  clearInvalidOnInput(field);
  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const body = ciTokenValueBody(field.value);
    if (!body) {
      setStatusError(status, "Paste the token first.", field);
      return;
    }
    setStatusInfo(status, "Storing CI token...", field);
    save.disabled = true;
    try {
      await api.mutate(
        `/api/accounts/${encodeURIComponent(account.email)}/ci-token-value`,
        "PUT",
        body,
        (result) => {
          if (!result.ok) {
            setStatusError(status, refused(result.body), field);
            return;
          }
          field.value = "";
          onClose();
          api.showToast(`CI token stored for ${account.email} in ${result.body.storedIn}.`, "ok");
        },
      );
    } finally {
      save.disabled = false;
    }
  });
  panel.appendChild(form);
  panel.appendChild(status);
  queueMicrotask(() => field.focus());
  return panel;
}

function resolveApiKeySubmission(options) {
  const { choices, boxes, cost, field, stored, email } = options;
  const picked = choices.filter((_, index) => boxes[index].checked);
  const reading = cost && !cost.container.hidden ? cost.read() : null;
  const answered = reading ? costSettingsBody(reading.autoReload, reading.extraUsage, email) : null;
  if (picked.length && answered?.error) {
    return { error: answered.error };
  }
  const body = apiKeyBody(field.value);
  if (body && answered?.costSettings) {
    body.costSettings = answered.costSettings;
  }
  if (!body && !stored) {
    return { error: "Paste the key first.", field: "key" };
  }
  if (!body && !picked.length) {
    return {
      error: "Paste a new key, or pick a role to send the stored one to.",
      field: "key",
    };
  }
  return { picked, body, costSettings: answered?.costSettings };
}

function apiKeyLimitSources(picked, email) {
  const sources = [];
  for (const choice of picked) {
    if (choice.holder && choice.holder !== email && !sources.includes(choice.holder)) {
      sources.push(choice.holder);
    }
  }
  return sources;
}

async function executeApiKeySubmit(options) {
  const {
    account,
    admin,
    key,
    body,
    picked,
    costSettings,
    field,
    save,
    status,
    api,
    onClose,
    syncCost,
  } = options;
  save.disabled = true;
  const said = [];
  try {
    const saved = body
      ? await api.send(`/api/accounts/${encodeURIComponent(account.email)}${key.path}`, "PUT", body)
      : { ok: true, body: null };
    if (!saved.ok) {
      setStatusError(status, refused(saved.body), field);
      return;
    }
    field.value = "";
    if (saved.body) {
      said.push(keyStoredWords(saved.body, admin));
    }
    const allOk = await pushSelectedApiKeyRoles(account.email, picked, costSettings, api, said);
    api.showToast(said.join(" "), allOk ? "ok" : "warn");
    onClose();
    await api.refresh(true);
  } catch {
    setStatusError(status, NETWORK_ERROR_COPY, field);
  } finally {
    syncCost();
  }
}

async function pushSelectedApiKeyRoles(email, picked, costSettings, api, said) {
  if (!picked.length) {
    return true;
  }
  const pushed = await api.send(`/api/accounts/${encodeURIComponent(email)}/api-key/push`, "POST", {
    roles: picked.map((choice) => choice.item),
    costSettings,
  });
  if (!pushed.ok) {
    said.push(refused(pushed.body));
    return false;
  }
  said.push(pushed.body.message);
  return !pushed.body.failed;
}

function buildOpenConsoleButton(account, key, status, api) {
  const keyName = `console-page:${account.email}:${key.page.name}`;
  const btn = actionButton("Open Console", "btn secondary sm", async () => {
    if (btn.disabled) {
      return;
    }
    const work = async () => {
      setStatusInfo(status, "Opening the Console...");
      try {
        const res = await api.send(
          `/api/accounts/${encodeURIComponent(account.email)}/console-page`,
          "POST",
          { page: key.page.name },
          { actionKey: keyName },
        );
        if (res.ok) {
          setStatusInfo(
            status,
            `Opened the Console's ${key.page.title} page in this account's browser profile. Create a key there, then paste it here.`,
          );
        } else {
          setStatusError(status, refused(res.body));
        }
      } catch {
        setStatusError(status, NETWORK_ERROR_COPY);
      }
    };
    if (typeof api.runAction === "function") {
      await api.runAction(keyName, work);
      return;
    }
    btn.disabled = true;
    btn.setAttribute("aria-busy", "true");
    try {
      await work();
    } finally {
      btn.disabled = false;
      btn.removeAttribute("aria-busy");
    }
  });
  btn.dataset.actionKey = keyName;
  if (api?.isActionInFlight?.(keyName)) {
    btn.disabled = true;
    btn.setAttribute("aria-busy", "true");
  }
  return btn;
}

export function buildApiKeyPanel(ctx) {
  const { account, admin, dashboard, api, onClose, onRerender, onSwitchToAdmin } = ctx;
  const key = keyKind(admin);
  const roster = account.roster || {};
  const stored = !admin && Boolean(roster.consoleApiKeySetOn);
  const panel = el("section", "drawer-subpanel");
  panel.appendChild(el("h3", "subpanel-title", `${key.title} for ${account.email}`));
  const keyCopy = el("p", "muted subpanel-copy");
  appendTextWithCode(
    keyCopy,
    admin
      ? "Used only when you click Check API key. Kept only in this machine's OS store and never shown again."
      : `Name the key ${CONSOLE_KEY_NAME} in Console. Kept only in this machine's OS store and never shown again.`,
    admin ? [] : [CONSOLE_KEY_NAME],
  );
  panel.appendChild(keyCopy);

  const catalog = dashboard.laneCatalog;
  const notice = catalogNotice(catalog, Date.now());
  if (!admin && notice) {
    panel.appendChild(buildCatalogLoader(notice, api, onRerender));
  }

  const form = el("form", "roster-form");
  const field = el("input");
  field.type = "password";
  field.autocomplete = "off";
  field.spellcheck = false;
  labeled(form, stored ? `${key.label} (blank keeps the stored key)` : key.label, field);

  const choices = admin ? [] : keyRoleChoices(dashboard.accounts, catalog, account.email);
  const boxes = choices.map((choice) => {
    const box = el("input");
    box.type = "checkbox";
    box.checked = choice.checked;
    labeled(form, choice.label, box);
    return box;
  });

  const cost = admin ? null : costQuestions(form, account);
  const actions = el("div", "form-actions");
  const save = el("button", "btn primary sm", choices.length ? "Save and send" : "Save");
  save.type = "submit";
  actions.appendChild(save);

  const status = createPanelStatus();
  clearInvalidOnInput(field);

  function syncCost() {
    const anyPicked = boxes.some((box) => box.checked);
    const autoRot = Boolean(dashboard.apiKeyAutoRotation?.enabled);
    if (cost) {
      cost.container.hidden = !anyPicked && !autoRot;
    }
    save.textContent = anyPicked ? "Save and send" : "Save";
    save.disabled = anyPicked && Boolean(cost?.blocked);
  }
  for (const box of boxes) {
    box.addEventListener("change", syncCost);
  }
  syncCost();

  actions.appendChild(buildOpenConsoleButton(account, key, status, api));
  actions.appendChild(actionButton("Cancel", "btn quiet sm", onClose));
  form.appendChild(actions);

  form.addEventListener("submit", (event) => {
    event.preventDefault();
    const resolved = resolveApiKeySubmission({
      choices,
      boxes,
      cost,
      field,
      stored,
      email: account.email,
    });
    if (resolved.error) {
      if (resolved.field !== "key") {
        field.removeAttribute("aria-invalid");
        field.removeAttribute("aria-describedby");
      }
      setStatusError(status, resolved.error, resolved.field === "key" ? field : null);
      return;
    }
    setStatusInfo(status, "", field);
    const sources = apiKeyLimitSources(resolved.picked, account.email);
    void checkLimitStops({
      sources,
      accounts: dashboard.accounts,
      host: panel,
      anchor: status,
      onProceed: () => {
        void executeApiKeySubmit({
          account,
          admin,
          key,
          body: resolved.body,
          picked: resolved.picked,
          costSettings: resolved.costSettings,
          field,
          save,
          status,
          api,
          onClose,
          syncCost,
        });
      },
    });
  });

  panel.appendChild(form);
  if (!admin && !roster.adminKeySetOn) {
    const adminRow = el("p", "muted panel-link");
    adminRow.appendChild(
      actionButton("Set admin key (Console organizations only)", "btn quiet sm", onSwitchToAdmin),
    );
    panel.appendChild(adminRow);
  }
  const creditMsg = apiCreditNotice(roster);
  if (creditMsg) {
    panel.appendChild(el("p", "say warn", creditMsg));
  }
  panel.appendChild(status);
  queueMicrotask(() => field.focus());
  return panel;
}

async function postQuickAssignWithConflictRetry(api, body, account, role) {
  const first = await api.send("/api/assign", "POST", body);
  if (first.ok || first.body?.refusal !== "LiveHolderConflict") {
    return first;
  }
  const ask = api.confirm || confirmAction;
  const retry = await ask({
    title: "Assign live account anyway?",
    body: `${first.body.message || `${account.email} is currently held live.`}\n\nAssign ${account.email} to ${role.label} anyway?`,
    confirmLabel: "Assign anyway",
    tone: "danger",
  });
  return retry ? api.send("/api/assign", "POST", { ...body, allowLiveOverlap: true }) : first;
}

export function buildQuickAssignPanel(ctx) {
  const { account, dashboard, api, onClose, onRerender } = ctx;
  const panel = el("section", "drawer-subpanel");
  panel.appendChild(el("h3", "subpanel-title", `Assign ${account.email} to a role`));

  const catalog = dashboard.laneCatalog;
  const notice = catalogNotice(catalog, Date.now());
  if (notice) {
    panel.appendChild(buildCatalogLoader(notice, api, onRerender));
  }
  const roles = assignTargets(dashboard.accounts, api.getLastRoleCheck(), catalog);
  if (!roles.length) {
    panel.appendChild(buildInlineRoleCheck(api, onRerender));
  }

  const form = el("form", "roster-form");
  const picker = el("select");
  roles.forEach((role, index) => {
    const option = el("option", null, role.label);
    option.value = String(index);
    picker.appendChild(option);
  });
  labeled(form, "Role", picker);

  const halves = el("select");
  labeled(form, "Send", halves);

  const note = el("p", "muted");
  note.hidden = true;
  form.appendChild(note);

  const cost = costQuestions(form, account);
  const assignBtn = submitRow(form, "Assign", onClose);

  const status = createPanelStatus();
  let running = false;

  function syncCost() {
    const needsKey = Boolean(halves.value) && halves.value !== "token";
    cost.container.hidden = !needsKey;
    assignBtn.disabled = running || !halves.value || (needsKey && cost.blocked);
  }

  function redraw() {
    const role = roles[Number(picker.value)];
    const offered = assignHalves(account.roster || {}, role);
    halves.replaceChildren();
    for (const choice of offered.choices) {
      const option = el("option", null, choice.label);
      option.value = choice.value;
      halves.appendChild(option);
    }
    note.textContent = offered.why ? `Not offered: ${offered.why}.` : "";
    note.hidden = !offered.why;
    syncCost();
  }

  picker.addEventListener("change", redraw);
  halves.addEventListener("change", syncCost);
  redraw();

  form.addEventListener("submit", (event) => {
    event.preventDefault();
    const role = roles[Number(picker.value)];
    if (!role || !halves.value) {
      setStatusError(status, "Pick a role and what to send.");
      return;
    }
    const body = {
      rows: [{ account: account.email, role: role.item, halves: halves.value }],
      costSettings: {},
    };
    if (halves.value !== "token") {
      const reading = cost.read();
      const answered = costSettingsBody(reading.autoReload, reading.extraUsage, account.email);
      if (answered.error) {
        setStatusError(status, answered.error);
        return;
      }
      body.costSettings[account.email] = answered.costSettings;
    }
    const go = async () => {
      running = true;
      syncCost();
      try {
        const res = await postQuickAssignWithConflictRetry(api, body, account, role);
        if (!res.ok) {
          setStatusError(status, refused(res.body));
          return;
        }
        const done = await api.followAssignJob(res.body, (job) => {
          const view = jobRowView(job.rows[0]);
          status.textContent = view.title || view.text;
          status.className = `panel-status say ${view.tone}`;
          status.setAttribute("role", view.tone === "crit" ? "alert" : "status");
        });
        if (done) {
          const summary = jobSummary(done);
          api.showToast(summary.text, summary.tone);
        }
      } catch {
        setStatusError(status, NETWORK_ERROR_COPY);
      } finally {
        running = false;
        syncCost();
      }
    };
    const sources = limitStopSources([role.item], dashboard.accounts, account.email);
    void checkLimitStops({
      sources,
      accounts: dashboard.accounts,
      host: panel,
      anchor: status,
      onProceed: () => {
        void go();
      },
    });
  });

  panel.appendChild(form);
  panel.appendChild(status);
  return panel;
}
