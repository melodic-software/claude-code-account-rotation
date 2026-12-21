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

function keyKind(admin) {
  if (admin) {
    return {
      path: "/admin-key",
      title: "Admin key",
      label: "Admin key",
      page: { name: "admin-keys", title: "Admin keys" },
    };
  }
  return {
    path: "/api-key",
    title: "Console API key",
    label: "API key",
    page: { name: "keys", title: "API keys" },
  };
}

export function buildLoginCodePanel(email, session, api, onDone) {
  const panel = el("section", "drawer-subpanel");
  const title = session.sessionFamily
    ? `Adding session ${session.sessionFamily} for ${email}`
    : `Signing ${email} in`;
  panel.appendChild(el("h3", "subpanel-title", title));

  const link = el("a", "drawer-link", "Open the sign-in page");
  link.href = session.signInUrl;
  link.target = "_blank";
  link.rel = "noopener noreferrer";
  panel.appendChild(link);

  if (session.browserError) {
    panel.appendChild(
      el(
        "p",
        "muted",
        `The mapped browser did not open: ${session.browserError} Use the link above.`,
      ),
    );
  }

  const status = el(
    "p",
    "muted panel-status",
    "Sign in, then paste the code that page shows. This login expires in ten minutes.",
  );
  panel.appendChild(status);

  const form = el("form", "roster-form");
  const code = el("input");
  code.type = "text";
  code.autocomplete = "off";
  code.placeholder = "Paste the code here";
  labeled(form, "Sign-in code", code);

  const actions = el("div", "form-actions");
  const submit = el("button", "btn primary sm", "Submit code");
  submit.type = "submit";
  actions.appendChild(submit);
  actions.appendChild(actionButton("Cancel", "btn quiet sm", onDone));
  form.appendChild(actions);

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const trimmed = code.value.trim();
    if (!trimmed) {
      return;
    }
    status.textContent = "Checking that code...";
    submit.disabled = true;
    try {
      const result = await api.send(
        `/api/login-sessions/${encodeURIComponent(session.id)}/code`,
        "POST",
        { code: trimmed },
      );
      code.value = "";
      if (!result.ok) {
        status.textContent = refused(result.body);
        return;
      }
      if (result.body.state !== "Completed") {
        status.textContent = result.body.message || "Still waiting on the sign-in page.";
        return;
      }
      api.showToast(result.body.message || `${email} is logged in`, "ok");
      onDone();
      await api.refresh(true);
    } catch (error) {
      status.textContent = `Request failed: ${error}`;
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
  const status = el("p", "muted");
  const btn = actionButton("Load lane catalog", "btn secondary sm", async () => {
    btn.disabled = true;
    status.textContent = "Reading the lane catalog...";
    try {
      const result = await api.send("/api/lane-catalog/refresh", "POST");
      if (!result.ok) {
        status.textContent = refused(result.body);
        return;
      }
      api.updateCatalog(result.body);
      onReload();
    } catch (error) {
      status.textContent = `Request failed: ${error}`;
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
  const status = el("p", "muted");
  box.appendChild(status);
  box.addEventListener("submit", async (event) => {
    event.preventDefault();
    check.disabled = true;
    status.textContent = "Reading GitHub secrets...";
    try {
      const result = await api.checkRoles(org.value);
      if (!result.ok) {
        status.textContent = refused(result.body);
        return;
      }
      onReload();
    } catch (error) {
      status.textContent = `Request failed: ${error}`;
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
    return { cancelled: false, error: created.error };
  }
  if (created) {
    const ask = api.confirm || confirmAction;
    const ok = await ask({
      title: "Create organization role?",
      body: created.confirm,
      confirmLabel: "Create role",
    });
    if (!ok) {
      return { cancelled: true, error: null };
    }
    picked.push(created.item);
  }
  if (!picked.length) {
    return { cancelled: false, error: "Pick at least one role." };
  }
  const body = { roles: picked };
  if (cost && (keyedPicked || created)) {
    const reading = cost.read();
    const answered = costSettingsBody(reading.autoReload, reading.extraUsage, account.email);
    if (answered.error && keyedPicked) {
      return { cancelled: false, error: answered.error };
    }
    if (!answered.error) {
      body.costSettings = answered.costSettings;
    }
  }
  return { cancelled: false, error: null, body, picked };
}

function runWithLimitStopCheck(options) {
  const { sources, accounts, host, anchor, onProceed } = options;
  if (!sources.length) {
    onProceed();
    return;
  }
  void checkLimitStops({ sources, accounts, host, anchor, onProceed });
}

function mountCiTokenCodeStage(options) {
  const { panel, status, session, account, api, onSettle, onClose } = options;
  const link = el("a", "drawer-link", "Open the sign-in page");
  link.href = session.signInUrl;
  link.target = "_blank";
  link.rel = "noopener noreferrer";
  panel.insertBefore(link, status);
  if (session.browserError) {
    panel.insertBefore(
      el(
        "p",
        "muted",
        `The mapped browser did not open: ${session.browserError} Use the link above.`,
      ),
      status,
    );
  }
  status.textContent = `Sign in as ${account.email}, then paste the code that page shows. This expires in ten minutes.`;
  const codeForm = el("form", "roster-form");
  const codeInput = el("input");
  codeInput.type = "text";
  codeInput.autocomplete = "off";
  codeInput.placeholder = "Paste the code here";
  labeled(codeForm, "Sign-in code", codeInput);
  const actions = el("div", "form-actions");
  const submitBtn = el("button", "btn primary sm", "Submit code");
  submitBtn.type = "submit";
  actions.appendChild(submitBtn);
  actions.appendChild(actionButton("Cancel", "btn quiet sm", onClose));
  codeForm.appendChild(actions);
  codeForm.addEventListener("submit", async (ev) => {
    ev.preventDefault();
    const trimmed = codeInput.value.trim();
    if (!trimmed) {
      return;
    }
    submitBtn.disabled = true;
    status.textContent = "Checking that code and setting the secret...";
    try {
      const codeRes = await api.send(
        `/api/ci-token-sessions/${encodeURIComponent(session.id)}/code`,
        "POST",
        { code: trimmed },
      );
      codeInput.value = "";
      if (!codeRes.ok) {
        status.textContent = refused(codeRes.body);
        return;
      }
      codeForm.remove();
      await onSettle(session.id, codeRes.body);
    } catch (err) {
      status.textContent = `Request failed: ${err}`;
    } finally {
      submitBtn.disabled = false;
    }
  });
  panel.appendChild(codeForm);
  codeInput.focus();
}

export function buildGenerateCiTokenPanel(ctx) {
  const { account, dashboard, api, activeSession, onSessionStarted, onClose, onRerender } = ctx;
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
  const start = el("button", "btn primary sm", words.start);
  start.type = "submit";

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

  const actions = el("div", "form-actions");
  actions.appendChild(start);
  actions.appendChild(actionButton("Cancel", "btn quiet sm", onClose));
  form.appendChild(actions);

  for (const box of boxes) {
    box.addEventListener("change", syncCost);
  }
  if (!cataloged) {
    prefix.addEventListener("input", syncCost);
  }
  syncCost();

  const status = el("p", "muted panel-status");

  async function settleCiToken(id, session) {
    if (session.state === "Pending") {
      status.textContent = "Still working: waiting on claude setup-token and gh...";
      await new Promise((resolve) => setTimeout(resolve, 2000));
      const next = await api.send(`/api/ci-token-sessions/${encodeURIComponent(id)}`, "GET");
      if (!next.ok) {
        status.textContent = refused(next.body);
        return;
      }
      await settleCiToken(id, next.body);
      return;
    }
    if (session.state !== "Completed") {
      status.textContent = session.message || "That did not work. Start again.";
      await api.refresh(true);
      return;
    }
    api.showToast(session.message || `CI token set from ${account.email}`, "ok");
    onClose();
    await api.refresh(true);
  }

  async function startSession(body) {
    start.disabled = true;
    status.textContent = "Starting claude setup-token...";
    try {
      const result = await api.send(
        `/api/accounts/${encodeURIComponent(account.email)}/ci-token`,
        "POST",
        body,
      );
      if (!result.ok) {
        status.textContent = refused(result.body);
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
        onClose,
      });
    } catch (error) {
      status.textContent = `Request failed: ${error}`;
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
    if (resolved.cancelled) {
      return;
    }
    if (resolved.error) {
      status.textContent = resolved.error;
      return;
    }
    const sources = limitStopSources(resolved.picked, dashboard.accounts, account.email);
    runWithLimitStopCheck({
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
      onClose,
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
  const actions = el("div", "form-actions");
  const save = el("button", "btn primary sm", "Store");
  save.type = "submit";
  actions.appendChild(save);
  actions.appendChild(actionButton("Cancel", "btn quiet sm", onClose));
  form.appendChild(actions);
  const status = el("p", "muted panel-status");
  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const body = ciTokenValueBody(field.value);
    field.value = "";
    if (!body) {
      status.textContent = "Paste the token first.";
      return;
    }
    save.disabled = true;
    try {
      await api.mutate(
        `/api/accounts/${encodeURIComponent(account.email)}/ci-token-value`,
        "PUT",
        body,
        (result) => {
          if (!result.ok) {
            status.textContent = refused(result.body);
            return;
          }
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
    return { error: "Paste the key first." };
  }
  if (!body && !picked.length) {
    return { error: "Paste a new key, or pick a role to send the stored one to." };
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
  field.value = "";
  save.disabled = true;
  const said = [];
  try {
    const saved = body
      ? await api.send(`/api/accounts/${encodeURIComponent(account.email)}${key.path}`, "PUT", body)
      : { ok: true, body: null };
    if (!saved.ok) {
      status.textContent = refused(saved.body);
      return;
    }
    if (saved.body) {
      said.push(keyStoredWords(saved.body, admin));
    }
    const allOk = await pushSelectedApiKeyRoles(account.email, picked, costSettings, api, said);
    api.showToast(said.join(" "), allOk ? "ok" : "warn");
    onClose();
    await api.refresh(true);
  } catch (error) {
    status.textContent = `Request failed: ${error}`;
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

  const status = el("p", "muted panel-status");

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

  actions.appendChild(
    actionButton("Open Console", "btn secondary sm", async () => {
      status.textContent = "Opening the Console...";
      try {
        const result = await api.send(
          `/api/accounts/${encodeURIComponent(account.email)}/console-page`,
          "POST",
          { page: key.page.name },
        );
        status.textContent = result.ok
          ? `Opened the Console's ${key.page.title} page in this account's browser profile. Create a key there, then paste it here.`
          : refused(result.body);
      } catch (error) {
        status.textContent = `Request failed: ${error}`;
      }
    }),
  );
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
      status.textContent = resolved.error;
      return;
    }
    const sources = apiKeyLimitSources(resolved.picked, account.email);
    runWithLimitStopCheck({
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
      actionButton("Set Admin key (Console organizations only)", "btn quiet sm", onSwitchToAdmin),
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
  const actions = el("div", "form-actions");
  const assignBtn = el("button", "btn primary sm", "Assign");
  assignBtn.type = "submit";
  actions.appendChild(assignBtn);
  actions.appendChild(actionButton("Cancel", "btn quiet sm", onClose));
  form.appendChild(actions);

  const status = el("p", "muted panel-status");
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
      status.textContent = "Pick a role and what to send.";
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
        status.textContent = answered.error;
        return;
      }
      body.costSettings[account.email] = answered.costSettings;
    }
    const go = async () => {
      running = true;
      syncCost();
      try {
        const res = await api.send("/api/assign", "POST", body);
        if (!res.ok) {
          status.textContent = refused(res.body);
          status.className = "panel-status say crit";
          return;
        }
        const done = await api.followAssignJob(res.body, (job) => {
          const view = jobRowView(job.rows[0]);
          status.textContent = view.title || view.text;
          status.className = `panel-status say ${view.tone}`;
        });
        if (done) {
          const summary = jobSummary(done);
          api.showToast(summary.text, summary.tone);
        }
      } catch (error) {
        status.textContent = `Request failed: ${error}`;
        status.className = "panel-status say crit";
      } finally {
        running = false;
        syncCost();
      }
    };
    const sources = limitStopSources([role.item], dashboard.accounts, account.email);
    if (!sources.length) {
      void go();
      return;
    }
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
