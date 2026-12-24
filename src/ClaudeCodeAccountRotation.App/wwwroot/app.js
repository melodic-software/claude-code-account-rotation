(() => {
  if (typeof document === "undefined") {
    const domain = require("./modules/domain.js");
    const roles = require("./modules/roles.js");
    const store = require("./modules/store.js");
    module.exports = { ...domain, ...roles, ...store, takeTokenFromHash };
    return;
  }

  const POLL_MS = 10000;
  const FAST_POLL_MS = 2000;
  const READ_TIMEOUT_MS = 15000;
  const MUTATION_TIMEOUT_MS = 90000;
  const MS_PER_SECOND = 1000;
  const SECONDS_PER_MINUTE = 60;
  const ASSIGN_JOB_MAX_MINUTES = 5;
  const ASSIGN_JOB_MAX_MS = ASSIGN_JOB_MAX_MINUTES * SECONDS_PER_MINUTE * MS_PER_SECOND;
  const ASSIGN_JOB_POLL_MS = 1000;
  const HUE_MAX = 360;
  const ERROR_PREVIEW_CHARS = 200;
  const HTTP_UNAUTHORIZED = 401;
  const HTTP_NOT_FOUND = 404;
  const RESTART =
    "Start it again with claude-code-account-rotation --open, or on Windows from the Start-menu shortcut.";

  applySavedThemeSync();

  let instanceToken = readInstanceToken();
  let tokenAttempted = false;
  const inFlightActions = new Map();
  let actionSeq = 0;
  let polling = null;
  let currentPollMs = POLL_MS;
  let refreshInFlight = false;
  let refreshPending = false;
  let retryTimer = null;
  let booted = false;
  let lastDashboard = null;
  let lastSides = [];
  let lastRoleCheck = null;
  let profileCatalog = [];
  let hooks = null;
  const toast = document.getElementById("toast");

  function applySavedPrefs(root, p) {
    const mode = p.theme || p.mode;
    if (mode === "light" || mode === "dark") {
      root.setAttribute("data-theme", mode);
    }
    if (["anthropic", "obsidian", "forest", "high-contrast"].includes(p.preset)) {
      root.setAttribute("data-preset", p.preset);
    }
    if (Number.isFinite(Number(p.accentHue)) && root.style?.setProperty) {
      const hue = Math.max(0, Math.min(HUE_MAX, Math.round(Number(p.accentHue))));
      root.style.setProperty("--hue", String(hue));
    }
  }

  function applySavedThemeSync() {
    try {
      const raw =
        window.localStorage?.getItem("ccar.view.v2") ||
        window.localStorage?.getItem("ccar.view.v1");
      const p = raw ? JSON.parse(raw) : null;
      if (p && typeof p === "object") {
        applySavedPrefs(document.documentElement, p);
      }
    } catch {
      return;
    }
  }

  function readInstanceToken() {
    const meta = document.querySelector('meta[name="ccar-instance-token"]');
    return meta ? (meta.getAttribute("content") || "").trim() : "";
  }

  function takeTokenFromHash(loc, hist) {
    const prefix = "#t=";
    if (loc.hash.indexOf(prefix) !== 0) {
      return "";
    }
    const raw = loc.hash.slice(prefix.length);
    hist.replaceState(null, "", loc.pathname + loc.search);
    try {
      return decodeURIComponent(raw).trim();
    } catch {
      return "";
    }
  }

  const notifyBusy = () => hooks?.onBusyChange?.(inFlightActions.size > 0, inFlightActions);
  const withBearer = (headers) => ({ ...headers, Authorization: `Bearer ${instanceToken}` });
  const refused = (body) =>
    hooks?.refused?.(body) ||
    `Refused: ${body?.message || body?.error || body?.refusal || "unknown reason"}`;
  const toastResult = (res, okText, okKind = "ok") =>
    showToast(res.ok ? okText : refused(res.body), res.ok ? okKind : "error");
  const errorMessage = (error) => String(error?.message || error);
  const keptKeyToast = (done, result) =>
    hooks?.keptKeyToast?.(done, result) ||
    (result.ok
      ? {
          text: result.body?.warning ? `${done}. ${result.body.warning}` : done,
          kind: result.body?.warning ? "warn" : "ok",
        }
      : { text: refused(result.body), kind: "error" });
  const switchedToast = (body) =>
    hooks?.switchedToast?.(body) || { text: `Switched to ${body.now}`, kind: "ok" };
  const remoteControlQuestion = (rc, name) => {
    if (hooks?.remoteControlQuestion) {
      return hooks.remoteControlQuestion(rc, name);
    }
    if (typeof rc?.running !== "boolean") {
      return `Switch to ${name}? Remote Control's state could not be read. If it is running, it restarts under ${name}; live Remote Control sessions on this machine drop and reopen in ${name}'s Claude app.`;
    }
    return rc.running
      ? `Switch to ${name}? Remote Control restarts under ${name}; live Remote Control sessions on this machine drop and reopen in ${name}'s Claude app.`
      : null;
  };
  const accountPath = (email, suffix = "") => `/api/accounts/${encodeURIComponent(email)}${suffix}`;
  const sidePath = (side, suffix) => `/api/sides/${encodeURIComponent(side)}${suffix}`;

  function askConfirm(options) {
    if (hooks?.confirmAction) {
      return hooks.confirmAction(options);
    }
    const text =
      typeof options === "string"
        ? options
        : [options?.title, options?.body].filter(Boolean).join("\n\n");
    return Promise.resolve(
      typeof window !== "undefined" && typeof window.confirm === "function"
        ? Boolean(window.confirm(text))
        : false,
    );
  }

  function showToast(text, kind, options) {
    if (!toast) {
      return;
    }
    if (hooks?.pushToast) {
      hooks.pushToast(toast, text, kind, options);
      return;
    }
    const item = document.createElement("div");
    item.className = `toast-item${kind ? ` ${kind}` : ""}`;
    item.setAttribute("role", kind === "error" ? "alert" : "status");
    item.textContent = text;
    toast.replaceChildren(item);
    if (typeof Element === "undefined" || !(toast instanceof Element)) {
      toast.textContent = text;
    }
    toast.hidden = false;
  }

  function loseToken(rejected) {
    instanceToken = "";
    showTokenForm(
      rejected
        ? "That token was rejected. Copy the current token from instance.url (line 2) or reopen with --open."
        : "",
    );
  }

  function setTokenFormError(errNode, inputNode, text) {
    if (!errNode) {
      return;
    }
    errNode.textContent = text || "";
    errNode.hidden = !text;
    if (text) {
      inputNode?.setAttribute("aria-invalid", "true");
      inputNode?.setAttribute("aria-describedby", errNode.id);
    } else {
      inputNode?.removeAttribute("aria-invalid");
    }
  }

  function buildTokenForm() {
    const node = (tag, props = {}) => Object.assign(document.createElement(tag), props);
    const form = node("form", { id: "instance-token", className: "roster-form instance-token" });
    const label = node("label", { className: "field" });
    const input = node("input", {
      id: "instance-token-input",
      type: "text",
      autocomplete: "off",
      spellcheck: false,
      placeholder: "Paste the instance token",
    });
    const errorEl = node("p", {
      id: "instance-token-error",
      className: "field-error",
      hidden: true,
    });
    errorEl.setAttribute("role", "alert");
    label.appendChild(node("span", { textContent: "Instance token" }));
    label.appendChild(input);
    const intro = "Paste the instance token from instance.url (line 2) to open the dashboard.";
    for (const child of [
      node("h1", { textContent: "Account rotation" }),
      node("p", { className: "muted", textContent: intro }),
      label,
      errorEl,
      node("button", { type: "submit", className: "btn primary", textContent: "Continue" }),
    ]) {
      form.appendChild(child);
    }
    form.addEventListener("submit", (event) => {
      event.preventDefault();
      const value = input.value.trim();
      input.value = "";
      if (!value) {
        setTokenFormError(
          errorEl,
          input,
          "Paste the instance token from instance.url before continuing.",
        );
        return;
      }
      setTokenFormError(errorEl, input, "");
      tokenAttempted = true;
      instanceToken = value;
      form.hidden = true;
      void bootstrap();
    });
    document.body.insertBefore(form, document.body.firstChild);
    return form;
  }

  function showTokenForm(errorText) {
    const shell = document.getElementById("app-shell");
    if (shell) {
      shell.hidden = true;
    }
    const form = document.getElementById("instance-token") || buildTokenForm();
    setTokenFormError(
      document.getElementById("instance-token-error"),
      document.getElementById("instance-token-input"),
      errorText,
    );
    form.hidden = false;
  }

  async function readResponsePayload(response) {
    if (typeof response.text !== "function") {
      return response.json().catch(() => ({ error: `HTTP ${response.status}` }));
    }
    const raw = await response.text();
    if (!raw) {
      return {};
    }
    try {
      return JSON.parse(raw);
    } catch {
      return { error: raw.slice(0, ERROR_PREVIEW_CHARS) || `HTTP ${response.status}` };
    }
  }

  async function fetchWithTimeout(path, options, timeoutMs) {
    const ms = Number.isFinite(timeoutMs) && timeoutMs > 0 ? timeoutMs : READ_TIMEOUT_MS;
    if (typeof AbortController !== "function") {
      return fetch(path, options);
    }
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), ms);
    try {
      return await fetch(path, { ...options, signal: controller.signal });
    } catch (error) {
      if (error?.name === "AbortError") {
        throw new Error(`Request timed out after ${Math.round(ms / MS_PER_SECOND)} s`);
      }
      throw error;
    } finally {
      clearTimeout(timer);
    }
  }

  async function send(path, method, body, timeoutMs) {
    if (!instanceToken) {
      showTokenForm();
      return { ok: false, status: 401, body: { error: "unauthorized" } };
    }
    const isRead = method === "GET" || method === "HEAD";
    const headers = withBearer({
      "X-Claude-Code-Account-Rotation": "1",
      Accept: "application/json",
    });
    const options = { method, headers };
    if (body) {
      headers["Content-Type"] = "application/json";
      options.body = JSON.stringify(body);
    }
    const response = await fetchWithTimeout(
      path,
      options,
      timeoutMs || (isRead ? READ_TIMEOUT_MS : MUTATION_TIMEOUT_MS),
    );
    if (response.status === HTTP_UNAUTHORIZED) {
      loseToken(tokenAttempted);
    }
    return { ok: response.ok, status: response.status, body: await readResponsePayload(response) };
  }

  function runAction(key, work) {
    if (key && inFlightActions.has(key)) {
      return Promise.resolve({ skipped: true });
    }
    actionSeq += 1;
    const lockKey = key || `action:${actionSeq}`;
    inFlightActions.set(lockKey, Date.now());
    notifyBusy();
    return Promise.resolve()
      .then(work)
      .catch((error) => {
        showToast(`Request failed: ${errorMessage(error)}`, "error");
        return { failed: true };
      })
      .finally(() => {
        inFlightActions.delete(lockKey);
        notifyBusy();
      });
  }

  function mutate(path, method, body, onDone, actionKey) {
    return runAction(actionKey || `${method}:${path}`, () =>
      send(path, method, body).then((result) => {
        if (onDone) {
          return onDone(result);
        }
        if (!result.ok) {
          showToast(refused(result.body), "error");
        }
        return null;
      }),
    ).then((outcome) => (outcome?.skipped ? outcome : refresh(true)));
  }

  async function confirmAndMutate(confirmOpts, req) {
    if (!(await askConfirm(confirmOpts))) {
      return;
    }
    return mutate(req.path, req.method, req.body ?? null, req.onDone, req.actionKey);
  }

  async function maybeStartAdditionalSession(email, body) {
    if (!body?.needsAdditionalSession) {
      return false;
    }
    const ok = await askConfirm({
      title: "Add another token family?",
      body: `${body.message}\n\nSign in to ${email} once more now?`,
      confirmLabel: "Add token family",
    });
    if (!ok) {
      return false;
    }
    await startSessionLogin(email);
    return true;
  }

  function switchTo(email, displayLabel) {
    const accounts = lastDashboard?.accounts || [];
    const account = accounts.find((c) => c.email === email);
    const name =
      displayLabel ||
      (account && hooks?.formatUniqueName
        ? hooks.formatUniqueName(account, accounts)
        : account?.roster?.alias || email);
    return runAction(`switch:local:${email}`, async () => {
      const rcRes = await send("/api/remote-control", "GET").catch(() => ({
        ok: false,
        body: null,
      }));
      const question = remoteControlQuestion(rcRes.ok ? rcRes.body : null, name);
      if (
        question &&
        !(await askConfirm({ title: `Switch to ${name}?`, body: question, confirmLabel: "Switch" }))
      ) {
        return { cancelled: true };
      }
      const result = await send(accountPath(email, "/switch"), "POST", null);
      if (!result.ok) {
        if (!(await maybeStartAdditionalSession(email, result.body))) {
          showToast(refused(result.body), "error");
        }
        return null;
      }
      const msg = switchedToast(result.body);
      showToast(msg.text, msg.kind);
      return null;
    }).then((outcome) => (outcome?.skipped || outcome?.cancelled ? outcome : refresh(true)));
  }

  function formatSideSwitchToast(body) {
    const parts = [`The ${body.side} side now holds ${body.now}`];
    if (body.parkedAs) {
      parts.push(`parked ${body.parkedAs}`);
    }
    if (body.loggedOut) {
      parts.push(`its CLI had logged out of ${body.loggedOut}, which needs sign-in`);
    }
    if (body.quarantinedAt) {
      parts.push(`a superseded family was quarantined at ${body.quarantinedAt}`);
    }
    return parts.join("; ");
  }

  async function quarantineRetry(path, body, confirmLabel, formatOk) {
    const ok = await askConfirm({
      title: "Quarantine superseded token family?",
      body,
      confirmLabel,
      tone: "danger",
    });
    if (!ok) {
      return false;
    }
    const retry = await send(`${path}?quarantineForeignFamily=true`, "POST", null);
    toastResult(retry, formatOk(retry.body || {}), "warn");
    return true;
  }

  function switchSide(side, email) {
    if (!email) {
      return Promise.resolve();
    }
    const path = sidePath(side, `/accounts/${encodeURIComponent(email)}/switch`);
    return mutate(
      path,
      "POST",
      null,
      async (res) => {
        if (res.ok) {
          showToast(formatSideSwitchToast(res.body), "ok");
          return null;
        }
        const handled =
          (res.body?.refusal === "ForeignFamily" &&
            (await quarantineRetry(
              path,
              `${res.body.message}\n\nQuarantine the superseded family on ${side} and switch to ${email}?`,
              "Quarantine and switch",
              (b) => formatSideSwitchToast({ side, now: email, ...b }),
            ))) ||
          (await maybeStartAdditionalSession(email, res.body));
        if (!handled) {
          showToast(refused(res.body), "error");
        }
        return null;
      },
      `switch:${side}:${email}`,
    );
  }

  function releaseSide(side, holding) {
    const path = sidePath(side, "/release");
    return confirmAndMutate(
      {
        title: `Release ${holding} from ${side}?`,
        body: `Hand ${holding} back to the store from the ${side} side?\n\nThat side keeps no login afterwards; the account is parked here and any side can take it.`,
        confirmLabel: "Release",
      },
      {
        path,
        method: "POST",
        actionKey: `release:${side}`,
        onDone: async (result) => {
          if (!result.ok) {
            const handled =
              result.body?.refusal === "ForeignFamily" &&
              (await quarantineRetry(
                path,
                `${result.body.message}\n\nHand it back into quarantine? The family that side holds is kept there and never used, and the one in the store stays as it is.`,
                "Quarantine and release",
                (b) =>
                  `The ${b.side} side holds nothing; a superseded family was quarantined at ${b.quarantinedAt}`,
              ));
            if (!handled) {
              showToast(refused(result.body), "error");
            }
            return null;
          }
          const msg = result.body.loggedOut
            ? `The ${result.body.side} side holds nothing; its CLI had logged out of ${result.body.loggedOut}, which needs sign-in`
            : `The ${result.body.side} side holds nothing; ${result.body.parkedAs || holding} is parked here`;
          showToast(msg, "ok");
          return null;
        },
      },
    );
  }

  const startSide = (side) => mutate(sidePath(side, "/start"), "POST", null, null, `start:${side}`);
  const openLoginSession = (email) => (session) => hooks?.onOpenLoginSession(email, session);

  const dangerConfirm = (title, body, confirmLabel) => ({
    title,
    body,
    confirmLabel,
    tone: "danger",
  });

  async function trySupersedeLogin(email, message, onSession) {
    const msg = `${message}\n\nSign in again here anyway? That side keeps the login it has, so ${email} will have two. The one it keeps is quarantined when that side is switched off the account.`;
    if (
      !(await askConfirm(dangerConfirm(`Sign in to ${email} here anyway?`, msg, "Sign in anyway")))
    ) {
      return false;
    }
    const forced = await send(`${accountPath(email, "/login")}?supersede=true`, "POST", null);
    if (forced.ok) {
      onSession(forced.body);
    } else {
      showToast(refused(forced.body), "error");
    }
    return true;
  }

  function startLogin(email, onSession = openLoginSession(email)) {
    return runAction(`login:${email}`, async () => {
      const result = await send(accountPath(email, "/login"), "POST", null);
      if (result.ok) {
        onSession(result.body);
        return;
      }
      if (
        result.body?.refusal === "HeldByOtherSide" &&
        (await trySupersedeLogin(email, result.body.message, onSession))
      ) {
        return;
      }
      showToast(refused(result.body), "error");
    });
  }

  const startSessionLogin = (email, onSession = openLoginSession(email)) =>
    runAction(`session-login:${email}`, async () => {
      const res = await send(accountPath(email, "/sessions/login"), "POST", null);
      if (res.ok) {
        onSession(res.body);
      } else {
        showToast(refused(res.body), "error");
      }
    });

  function loginFromSide(side, email, onSession) {
    let released = false;
    return mutate(
      sidePath(side, "/release"),
      "POST",
      null,
      (res) => {
        released = res.ok;
        if (!released) {
          showToast(refused(res.body), "error");
        }
      },
      `release:${side}`,
    ).then(async () => (released ? startLogin(email, onSession) : null));
  }

  async function retryRemoveOnRefusal(email, body) {
    const r = body?.refusal;
    const map = {
      LogoutFailed: [
        "Delete profile folder anyway?",
        `${body?.message}\n\nDelete the folder anyway, without logging out?`,
        "Delete folder",
        "logout=false",
      ],
      StoredKeyKept: [
        "Remove account and keep stored key?",
        `${body?.message}\n\nRemove the account anyway and leave the key in the OS store?`,
        "Remove account",
        "keepStoredKey=true",
      ],
    };
    if (!r || !Object.hasOwn(map, r)) {
      return false;
    }
    const [title, text, btn, query] = map[r];
    if (!(await askConfirm(dangerConfirm(title, text, btn)))) {
      return false;
    }
    const forced = await send(`${accountPath(email)}?${query}`, "DELETE", null);
    const msg = keptKeyToast(`${email} removed`, forced);
    showToast(msg.text, msg.kind);
    return true;
  }

  const removeAccount = (email) =>
    confirmAndMutate(
      dangerConfirm(
        `Remove ${email}?`,
        "The tool runs claude auth logout and deletes its profile folder. Its refresh token may stay valid server-side until its login expires.",
        "Remove account",
      ),
      {
        path: accountPath(email),
        method: "DELETE",
        actionKey: `remove-account:${email}`,
        onDone: async (res) => {
          if (res.ok) {
            const done = res.body.loggedOut
              ? `${email} removed and logged out`
              : `${email} removed`;
            const msg = keptKeyToast(done, res);
            showToast(msg.text, msg.kind);
            return null;
          }
          if (!(await retryRemoveOnRefusal(email, res.body))) {
            showToast(refused(res.body), "error");
          }
          return null;
        },
      },
    );

  async function stopService() {
    const names = lastSides.map((s) => s.side);
    const also = names.length
      ? ` and its ${names.join(", ")} ${names.length === 1 ? "side" : "sides"}`
      : "";
    const ok = await askConfirm(
      dangerConfirm(
        `Stop Account rotation${also}?`,
        `The page cannot restart the tool. ${RESTART}`,
        "Stop service",
      ),
    );
    if (!ok) {
      return;
    }
    return runAction("stop-service", async () => {
      const result = await send("/api/stop", "POST", null);
      if (!result.ok) {
        showToast(refused(result.body), "error");
        return;
      }
      clearInterval(polling);
      document.removeEventListener("visibilitychange", refreshWhenVisible);
      polling = null;
      hooks?.onStopped(result.body.sides || [], RESTART);
    });
  }

  function followAssignJob(job, show, options) {
    let gone = false;
    const maxMs = Number(options?.maxMs) > 0 ? Number(options.maxMs) : ASSIGN_JOB_MAX_MS;
    const startedAt = Date.now();
    const leave = () => {
      gone = true;
    };
    window.addEventListener("pagehide", leave);
    return new Promise((resolve) => {
      const lost = (reason) => {
        showToast(`Stopped following the role changes: ${reason}`, "error");
        resolve(null);
      };
      const step = (current) => {
        show(current);
        if (current.done) {
          resolve(current);
          return;
        }
        if (Date.now() - startedAt >= maxMs) {
          lost("timed out waiting for role changes to finish");
          return;
        }
        setTimeout(() => {
          if (gone) {
            resolve(null);
            return;
          }
          send(`/api/assign/${encodeURIComponent(job.id)}`, "GET").then(
            (res) => (res.ok ? step(res.body) : lost(refused(res.body))),
            lost,
          );
        }, ASSIGN_JOB_POLL_MS);
      };
      step(job);
    }).then((done) => {
      window.removeEventListener("pagehide", leave);
      return gone ? null : refresh(true).then(() => done);
    });
  }

  async function fetchJson(path, timeoutMs) {
    const response = await fetchWithTimeout(
      path,
      { headers: withBearer({ Accept: "application/json" }) },
      timeoutMs || READ_TIMEOUT_MS,
    );
    if (response.status === HTTP_UNAUTHORIZED) {
      loseToken(tokenAttempted);
      return { ok: false, unauthorized: true, status: HTTP_UNAUTHORIZED };
    }
    return response.ok
      ? {
          ok: true,
          unauthorized: false,
          status: response.status,
          data: await readResponsePayload(response),
        }
      : { ok: false, unauthorized: false, status: response.status };
  }

  const pollTick = () => !document.hidden && !refreshInFlight && void refresh(false);

  function syncPollCadence(fast) {
    const targetMs = fast ? FAST_POLL_MS : POLL_MS;
    if (!polling || targetMs === currentPollMs) {
      return;
    }
    clearInterval(polling);
    currentPollMs = targetMs;
    polling = setInterval(pollTick, currentPollMs);
  }

  async function loadAndPublishDashboard(force) {
    const dash = await fetchJson("/api/dashboard");
    if (dash.unauthorized) {
      return;
    }
    if (!dash.ok) {
      hooks?.onConnectionState?.(false, `HTTP ${dash.status || "error"}`);
      return;
    }
    hooks?.onConnectionState?.(true, "");
    lastDashboard = dash.data;
    syncPollCadence(Boolean(lastDashboard?.refresh?.inProgress));
    const sidesRes = await fetchJson("/api/sides");
    if (!sidesRes.unauthorized) {
      lastSides = sidesRes.ok && Array.isArray(sidesRes.data) ? sidesRes.data : [];
      hooks?.onDashboard(lastDashboard, lastSides, undefined, Boolean(force));
    }
  }

  async function refresh(force = false) {
    if (!instanceToken) {
      return;
    }
    if (refreshInFlight) {
      refreshPending = refreshPending || Boolean(force);
      return;
    }
    refreshInFlight = true;
    try {
      await loadAndPublishDashboard(force);
    } catch (error) {
      hooks?.onConnectionState?.(false, errorMessage(error));
    } finally {
      refreshInFlight = false;
      if (refreshPending) {
        refreshPending = false;
        void refresh(true);
      }
    }
  }

  const postToast = (path, okText, actionKey) =>
    mutate(path, "POST", null, (res) => toastResult(res, okText), actionKey);
  const killSwitchKey = (item) =>
    `${String(item.scope || "").toLowerCase()}|${String(item.owner || "").toLowerCase()}|${String(item.name || "").toLowerCase()}`;

  const api = {
    isBusy: () => inFlightActions.size > 0,
    isActionInFlight: (key) => inFlightActions.has(key),
    getInFlightActions: () => Array.from(inFlightActions.keys()),
    runAction,
    confirm: askConfirm,
    send,
    mutate,
    showToast,
    refresh,
    refreshAll: () => postToast("/api/refresh", "Refresh started", "refresh:all"),
    refreshAccount: (e) => postToast(accountPath(e, "/refresh"), "Refresh started", `refresh:${e}`),
    switchTo,
    switchSide,
    releaseSide,
    startSide,
    startLogin,
    startSessionLogin,
    loginFromSide,
    removeAccount,
    stopService,
    followAssignJob,
    adopt: (e) => postToast(accountPath(e, "/adopt-live"), `${e} is on the roster`, `adopt:${e}`),
    setPaused: (e, paused) =>
      mutate(
        accountPath(e),
        "PATCH",
        { paused },
        (r) =>
          toastResult(r, paused ? `${e} is out of the rotation` : `${e} is back in the rotation`),
        `pause:${e}`,
      ),
    openAccountPage: (e, page, title) =>
      mutate(
        accountPath(e, "/console-page"),
        "POST",
        { page },
        (r) => toastResult(r, `Opened ${title} in ${e}'s browser profile.`),
        `console-page:${e}:${page}`,
      ),
    assignToBestSpare: (a) =>
      mutate(
        accountPath(a.spare, "/assign"),
        "POST",
        a.body,
        (r) =>
          showToast(
            r.ok ? r.body.message : refused(r.body),
            r.ok ? (r.body.failed ? "warn" : "ok") : "error",
          ),
        `assign-spare:${a.spare}:${a.body?.role?.tokenSecret || a.label || ""}`,
      ),
    checkRoles: (org) =>
      send("/api/roles/check", "POST", { organization: String(org || "").trim() }).then((res) => {
        if (res.ok) {
          lastRoleCheck = res.body;
        }
        return res;
      }),
    getLastRoleCheck: () => lastRoleCheck,
    updateKillSwitch: (updated) => {
      if (!updated || !Array.isArray(lastRoleCheck?.killSwitches)) {
        return;
      }
      const key = killSwitchKey(updated);
      const index = lastRoleCheck.killSwitches.findIndex((item) => killSwitchKey(item) === key);
      if (index >= 0) {
        lastRoleCheck.killSwitches[index] = updated;
      }
    },
    getProfiles: () => profileCatalog,
    updateCatalog: (cat) => {
      if (lastDashboard) {
        lastDashboard.laneCatalog = cat;
      }
    },
    setHooks: (nextHooks) => {
      hooks = nextHooks;
    },
  };

  function revealAppShell() {
    const shell = document.getElementById("app-shell");
    if (shell) {
      shell.hidden = false;
    }
    const form = document.getElementById("instance-token");
    if (form) {
      form.hidden = true;
    }
  }

  function refreshWhenVisible() {
    if (!document.hidden && booted) {
      void refresh(false);
    }
  }

  function ensurePolling() {
    if (polling) {
      return;
    }
    currentPollMs = lastDashboard?.refresh?.inProgress ? FAST_POLL_MS : POLL_MS;
    polling = setInterval(pollTick, currentPollMs);
    document.addEventListener("visibilitychange", refreshWhenVisible);
    send("/api/refresh", "POST", null).then(
      () => refresh(false),
      () => null,
    );
  }

  function scheduleBootstrapRetry(reason) {
    showToast(`Dashboard unavailable: ${reason}`, "error");
    const loading = document.querySelector("#view-root .loading");
    if (loading) {
      loading.textContent = "Dashboard unavailable. Retrying...";
    }
    revealAppShell();
    if (!retryTimer) {
      retryTimer = setTimeout(() => {
        retryTimer = null;
        void bootstrap();
      }, POLL_MS);
    }
  }

  async function loadBootstrapState() {
    const dashRes = await fetchJson("/api/dashboard");
    if (dashRes.unauthorized) {
      return { unauthorized: true };
    }
    if (!dashRes.ok) {
      return { error: `HTTP ${dashRes.status || "error"}` };
    }
    const readSafe = (p) =>
      fetchJson(p).then(
        (res) => ({ ...res, error: "" }),
        (e) => ({
          ok: false,
          unauthorized: false,
          status: 0,
          data: null,
          error: errorMessage(e),
        }),
      );
    const [sidesRes, profilesRes, rcRes] = await Promise.all([
      readSafe("/api/sides"),
      readSafe("/api/browser-profiles"),
      readSafe("/api/remote-control"),
    ]);
    const partialFailures = [
      { name: "sides", res: sidesRes, allow404: false },
      { name: "browser profiles", res: profilesRes, allow404: false },
      { name: "remote control", res: rcRes, allow404: true },
    ]
      .filter(
        ({ res, allow404 }) =>
          !res.ok && !res.unauthorized && (!allow404 || res.status !== HTTP_NOT_FOUND),
      )
      .map(({ name, res }) => `${name} (${res.error || `HTTP ${res.status || "error"}`})`);
    return {
      dashboard: dashRes.data,
      sides: sidesRes.ok && Array.isArray(sidesRes.data) ? sidesRes.data : [],
      profiles: profilesRes.ok && Array.isArray(profilesRes.data) ? profilesRes.data : [],
      remoteControl: rcRes.ok ? rcRes.data : null,
      partialFailures,
    };
  }

  async function bootstrap() {
    if (!instanceToken) {
      showTokenForm();
      return;
    }
    try {
      const loaded = await loadBootstrapState();
      if (loaded.unauthorized) {
        return;
      }
      if (loaded.error) {
        scheduleBootstrapRetry(loaded.error);
        return;
      }
      tokenAttempted = false;
      clearTimeout(retryTimer);
      retryTimer = null;
      lastDashboard = loaded.dashboard;
      lastSides = loaded.sides;
      profileCatalog = loaded.profiles;
      revealAppShell();
      if (booted) {
        hooks?.onConnectionState?.(true, "");
        hooks?.onDashboard(lastDashboard, lastSides, loaded.remoteControl, true);
      } else {
        const boot = await import("/modules/boot.js");
        boot.startApp({
          api,
          initialDashboard: lastDashboard,
          initialSides: lastSides,
          initialRemoteControl: loaded.remoteControl,
        });
        booted = true;
      }
      if (loaded.partialFailures?.length) {
        showToast(
          `Loaded with partial data: could not read ${loaded.partialFailures.join(", ")}.`,
          "warn",
        );
      }
      ensurePolling();
    } catch (error) {
      scheduleBootstrapRetry(errorMessage(error));
    }
  }

  const fromHash = takeTokenFromHash(window.location, window.history);
  instanceToken = instanceToken || fromHash;
  if (instanceToken) {
    void bootstrap();
  } else {
    showTokenForm();
  }
})();
