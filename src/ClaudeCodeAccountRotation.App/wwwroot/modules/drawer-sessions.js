import { actionButton, el, iconTextButton, labeled } from "./dom.js";
import { MAX_SESSION_FAMILIES, multiActiveBadge } from "./domain.js";
import { refused, validateSignInCode } from "./roles.js";

const NETWORK_ERROR_COPY =
  "Could not reach the local service. Ensure Account rotation is running and try again.";

let panelStatusSeq = 0;

export function createPanelStatus(text = "") {
  panelStatusSeq += 1;
  const node = el("p", "muted panel-status", text);
  node.id = `panel-status-${panelStatusSeq}`;
  node.setAttribute("role", "status");
  node.setAttribute("aria-live", "polite");
  return node;
}

export function setStatusInfo(status, text, input) {
  status.className = "muted panel-status";
  status.setAttribute("role", "status");
  status.textContent = text;
  if (input) {
    input.removeAttribute("aria-invalid");
    input.removeAttribute("aria-describedby");
  }
}

export function setStatusError(status, text, input) {
  status.className = "panel-status say crit";
  status.setAttribute("role", "alert");
  status.textContent = text;
  if (input) {
    input.setAttribute("aria-invalid", "true");
    if (status.id) {
      input.setAttribute("aria-describedby", status.id);
    }
    input.focus?.({ preventScroll: true });
  }
}

export function clearInvalidOnInput(input) {
  input.addEventListener("input", () => {
    if (input.getAttribute("aria-invalid") === "true") {
      input.removeAttribute("aria-invalid");
      input.removeAttribute("aria-describedby");
    }
  });
}

export function cancelBackendSession(api, kind, session) {
  if (!session?.id || typeof api?.send !== "function") {
    return Promise.resolve({ ok: false });
  }
  const base = kind === "ci" ? "/api/ci-token-sessions" : "/api/login-sessions";
  return api
    .send(`${base}/${encodeURIComponent(session.id)}/cancel`, "POST", null)
    .catch(() => ({ ok: false }));
}

export async function cancelActiveDrawerSessions(api, loginSession, ciGenSession) {
  const pending = [];
  if (loginSession?.session) {
    pending.push(cancelBackendSession(api, "login", loginSession.session));
  }
  if (ciGenSession?.session) {
    pending.push(cancelBackendSession(api, "ci", ciGenSession.session));
  }
  if (pending.length) {
    await Promise.all(pending);
  }
}

export function signInNodes(session) {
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

export function buildCodeForm(onCancel) {
  const form = el("form", "roster-form");
  const code = el("input");
  code.type = "text";
  code.autocomplete = "off";
  code.spellcheck = false;
  code.placeholder = "Paste code#state from the browser";
  labeled(form, "Sign-in code", code);
  const actions = el("div", "form-actions");
  const submit = el("button", "btn primary sm", "Submit code");
  submit.type = "submit";
  const cancel = actionButton("Cancel", "btn quiet sm", onCancel);
  actions.appendChild(submit);
  actions.appendChild(cancel);
  form.appendChild(actions);
  return { form, code, submit, cancel };
}

function appendRestartRow(panel, onRestart, onDone) {
  const actions = el("div", "form-actions");
  if (onRestart) {
    actions.appendChild(actionButton("Start again", "btn primary sm", onRestart));
  }
  actions.appendChild(actionButton("Close", "btn quiet sm", onDone));
  panel.appendChild(actions);
}

async function applyLoginCodeResponse(ctx, result) {
  const { email, panel, form, code, status, api, restartFn, onDone } = ctx;
  if (!result.ok) {
    setStatusError(status, refused(result.body), code);
    return false;
  }
  code.value = "";
  if (result.body.state === "Completed") {
    api.showToast(result.body.message || `${email} is logged in`, "ok");
    onDone();
    await api.refresh(true);
    return true;
  }
  if (result.body.state && result.body.state !== "Pending") {
    setStatusError(status, result.body.message || "That sign-in ended. Start again.", code);
    form.remove();
    appendRestartRow(
      panel,
      typeof restartFn === "function" ? () => restartFn(email) : null,
      onDone,
    );
    return true;
  }
  if (result.body.message) {
    setStatusError(status, result.body.message, code);
  } else {
    setStatusInfo(status, "Still waiting on the sign-in page.", code);
  }
  return false;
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
    "Sign in, then paste the code#state that page shows. This login expires in ten minutes.",
  );
  panel.appendChild(status);

  let settled = false;
  /** @type {any} */
  let cancelBtn = null;
  const restartFn = session.sessionFamily ? api.startTokenFamilyLogin : api.startLogin;
  const { form, code, submit, cancel } = buildCodeForm(async () => {
    if (!settled) {
      cancelBtn.disabled = true;
      submit.disabled = true;
      setStatusInfo(status, "Cancelling sign-in...", code);
      await cancelBackendSession(api, "login", session);
      settled = true;
    }
    onDone();
  });
  cancelBtn = cancel;
  clearInvalidOnInput(code);
  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const checked = validateSignInCode(code.value);
    if (checked.error) {
      setStatusError(status, checked.error, code);
      return;
    }
    setStatusInfo(status, "Checking that code...", code);
    submit.disabled = true;
    try {
      const result = await api.send(
        `/api/login-sessions/${encodeURIComponent(session.id)}/code`,
        "POST",
        { code: checked.code },
      );
      if (
        await applyLoginCodeResponse(
          { email, panel, form, code, status, api, restartFn, onDone },
          result,
        )
      ) {
        settled = true;
      }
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

function waitWithAbort(ms, signal) {
  if (signal?.aborted) {
    return Promise.resolve(false);
  }
  return new Promise((resolve) => {
    const done = (ok) => {
      clearTimeout(timer ?? undefined);
      signal?.removeEventListener?.("abort", onAbort);
      resolve(ok);
    };
    const onAbort = () => done(false);
    const timer = setTimeout(() => done(true), ms);
    signal?.addEventListener?.("abort", onAbort, { once: true });
  });
}

async function pollNextCiSession(options) {
  const { id, status, api, pollIntervalMs, signal } = options;
  setStatusInfo(status, "Still working: waiting on claude setup-token and gh...");
  if (!(await waitWithAbort(pollIntervalMs, signal)) || signal?.aborted) {
    return { aborted: true };
  }
  const next = await api.send(`/api/ci-token-sessions/${encodeURIComponent(id)}`, "GET", null, {
    signal,
  });
  if (signal?.aborted) {
    return { aborted: true };
  }
  if (!next.ok) {
    setStatusError(status, refused(next.body));
    return { failed: true };
  }
  return { session: next.body };
}

export async function pollCiTokenSettlement(options) {
  const { initialSession, status, account, api, maxSettleMs, signal, onClose } = options;
  const startedAt = Date.now();
  let current = initialSession;
  while (current.state === "Pending") {
    if (signal?.aborted) {
      return;
    }
    if (Date.now() - startedAt >= maxSettleMs) {
      setStatusError(
        status,
        "Timed out waiting for claude setup-token and gh to finish. Refresh and check your secrets, then try again if needed.",
      );
      return;
    }
    const step = await pollNextCiSession(options);
    if (!step.session) {
      return;
    }
    current = step.session;
  }
  if (signal?.aborted) {
    return;
  }
  if (current.state !== "Completed") {
    setStatusError(status, current.message || "That did not work. Start again.");
    await api.refresh(true);
    return;
  }
  api.showToast(current.message || `CI token set from ${account.email}`, "ok");
  onClose();
  await api.refresh(true);
}

function sessionStateMeta(family) {
  if (family.state === "active") {
    return {
      text: family.heldBy ? `Active on ${family.heldBy}` : "Active",
      className: "badge live",
    };
  }
  if (family.state === "transit") {
    return {
      text: family.heldBy ? `In transit (${family.heldBy})` : "In transit",
      className: "badge drift",
    };
  }
  return { text: "Parked", className: "badge" };
}

function buildFamilyRow(account, family, api) {
  const row = el("li", "session-family-row");
  const info = el("div", "session-family-info");
  info.appendChild(el("span", "session-family-id", family.id));
  const meta = sessionStateMeta(family);
  info.appendChild(el("span", meta.className, meta.text));
  row.appendChild(info);

  if (family.id !== "default" && family.state === "parked") {
    const actionKey = `remove-session:${account.email}:${family.id}`;
    const inFlight =
      typeof api?.isActionInFlight === "function"
        ? Boolean(api.isActionInFlight(actionKey))
        : Boolean(api?.isBusy?.());
    const removeBtn = actionButton("Remove", "btn quiet sm", () => {
      if (!removeBtn.disabled) {
        api.removeSessionFamily(account.email, family.id);
      }
    });
    removeBtn.dataset.actionKey = actionKey;
    removeBtn.disabled = inFlight;
    if (inFlight) {
      removeBtn.setAttribute("aria-busy", "true");
    }
    removeBtn.setAttribute("aria-label", `Remove token family ${family.id}`);
    row.appendChild(removeBtn);
  }
  return row;
}

function buildAddSessionButton(account, dashboard, api, onLoginSession) {
  const actions = el("div", "action-grid");
  const actionKey = `token-family-login:${account.email}`;
  const inFlight =
    typeof api?.isActionInFlight === "function"
      ? Boolean(api.isActionInFlight(actionKey))
      : Boolean(api?.isBusy?.());
  const bannerBlocked = Boolean(dashboard.banner);
  const addBtn = iconTextButton("Add token family", "plus", "btn secondary sm icon-inline", () => {
    if (!addBtn.disabled) {
      api.startTokenFamilyLogin(account.email, (session) => onLoginSession(account.email, session));
    }
  });
  addBtn.dataset.actionKey = actionKey;
  if (bannerBlocked) {
    addBtn.setAttribute("data-base-disabled", "true");
  }
  addBtn.disabled = bannerBlocked || inFlight;
  if (inFlight) {
    addBtn.setAttribute("aria-busy", "true");
  }
  addBtn.title = bannerBlocked
    ? "Switching is currently paused"
    : "Sign in once more so several sides can use this account at the same time";
  actions.appendChild(addBtn);
  return actions;
}

export function buildSessionsSection(account, dashboard, api, onLoginSession) {
  const families = Array.isArray(account.sessionFamilies) ? account.sessionFamilies : [];
  const count = Number(account.sessionFamilyCount || families.length);
  const canAdd = Boolean(account.roster) && count < MAX_SESSION_FAMILIES;
  if (!families.length && !canAdd) {
    return null;
  }

  const sec = el("section", "drawer-section sessions-section");
  const head = el("div", "sessions-head");
  head.appendChild(
    el("h3", "section-label", count > 0 ? `Token families (${count})` : "Token families"),
  );
  const multi = multiActiveBadge(account);
  if (multi) {
    const pill = head.appendChild(el("span", "badge multi-active", multi.text));
    pill.title = multi.title;
  }
  sec.appendChild(head);

  if (multi) {
    sec.appendChild(el("p", "say warn", `${multi.title}.`));
  }

  if (families.length) {
    const list = el("ul", "session-family-list");
    list.dataset.scrollKey = "drawer-session-families";
    for (const family of families) {
      list.appendChild(buildFamilyRow(account, family, api));
    }
    sec.appendChild(list);
  } else {
    sec.appendChild(
      el("p", "muted subpanel-copy", "No active or parked token families recorded yet."),
    );
  }

  if (canAdd) {
    sec.appendChild(buildAddSessionButton(account, dashboard, api, onLoginSession));
  }

  return sec;
}
