(() => {
  if (typeof document === "undefined") {
    const domain = require("./modules/domain.js");
    const roles = require("./modules/roles.js");
    const store = require("./modules/store.js");
    module.exports = { ...domain, ...roles, ...store };
    return;
  }

  const POLL_MS = 10000;
  const RESTART =
    "Start it again with claude-code-account-rotation --open, or on Windows from the Start-menu shortcut.";

  applySavedThemeSync();

  let instanceToken = readInstanceToken();
  let tokenAttempted = false;
  let busy = false;
  let polling = null;
  let retryTimer = null;
  let booted = false;
  let lastDashboard = null;
  let lastSides = [];
  let lastRoleCheck = null;
  let profileCatalog = [];
  let hooks = null;

  const toast = document.getElementById("toast");

  function applySavedThemeSync() {
    try {
      const storage = window.localStorage;
      if (!storage) {
        return;
      }
      const raw = storage.getItem("ccar.view.v2") || storage.getItem("ccar.view.v1");
      if (!raw) {
        return;
      }
      const parsed = JSON.parse(raw);
      if (parsed && (parsed.theme === "light" || parsed.theme === "dark")) {
        document.documentElement.setAttribute("data-theme", parsed.theme);
      }
    } catch {
      return;
    }
  }

  function setBusy(next) {
    busy = Boolean(next);
    hooks?.onBusyChange?.(busy);
  }

  function readInstanceToken() {
    const meta = document.querySelector('meta[name="ccar-instance-token"]');
    return meta ? (meta.getAttribute("content") || "").trim() : "";
  }

  function takeTokenFromHash(loc, hist) {
    if (loc.hash.indexOf("#t=") !== 0) {
      return "";
    }
    const raw = loc.hash.slice(3);
    hist.replaceState(null, "", loc.pathname + loc.search);
    try {
      return decodeURIComponent(raw).trim();
    } catch {
      return "";
    }
  }

  function withBearer(headers) {
    headers.Authorization = `Bearer ${instanceToken}`;
    return headers;
  }

  function refused(body) {
    if (hooks?.refused) {
      return hooks.refused(body);
    }
    return `Refused: ${body?.message || body?.error || body?.refusal || "unknown reason"}`;
  }

  function keptKeyToast(done, result) {
    if (hooks?.keptKeyToast) {
      return hooks.keptKeyToast(done, result);
    }
    if (!result.ok) {
      return { text: refused(result.body), kind: "error" };
    }
    const warning = result.body?.warning;
    return warning ? { text: `${done}. ${warning}`, kind: "warn" } : { text: done, kind: "ok" };
  }

  function switchedToast(body) {
    if (hooks?.switchedToast) {
      return hooks.switchedToast(body);
    }
    return { text: `Switched to ${body.now}`, kind: "ok" };
  }

  function remoteControlQuestion(remoteControl, name) {
    if (hooks?.remoteControlQuestion) {
      return hooks.remoteControlQuestion(remoteControl, name);
    }
    if (!remoteControl || remoteControl.running === null || remoteControl.running === undefined) {
      return `Switch to ${name}? Remote Control's state could not be read. If it is running, it restarts under ${name}; live Remote Control sessions on this machine drop and reopen in ${name}'s Claude app.`;
    }
    if (!remoteControl.running) {
      return null;
    }
    return `Switch to ${name}? Remote Control restarts under ${name}; live Remote Control sessions on this machine drop and reopen in ${name}'s Claude app.`;
  }

  function askConfirm(options) {
    if (hooks?.confirmAction) {
      return hooks.confirmAction(options);
    }
    const text =
      typeof options === "string"
        ? options
        : [options?.title, options?.body].filter(Boolean).join("\n\n");
    const ok =
      typeof window !== "undefined" && typeof window.confirm === "function"
        ? Boolean(window.confirm(text))
        : false;
    return Promise.resolve(ok);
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

  function accountPath(email, suffix) {
    return `/api/accounts/${encodeURIComponent(email)}${suffix || ""}`;
  }

  function sidePath(side, suffix) {
    return `/api/sides/${encodeURIComponent(side)}${suffix}`;
  }

  function loseToken(rejected) {
    instanceToken = "";
    showTokenForm(
      rejected
        ? "That token was rejected. Copy the current token from instance.url (line 2) or reopen with --open."
        : "",
    );
  }

  function showTokenForm(errorText) {
    const shell = document.getElementById("app-shell");
    if (shell) {
      shell.hidden = true;
    }
    let form = document.getElementById("instance-token");
    if (!form) {
      form = document.createElement("form");
      form.id = "instance-token";
      form.className = "roster-form instance-token";
      const title = document.createElement("h1");
      title.textContent = "Account rotation";
      form.appendChild(title);
      const copy = document.createElement("p");
      copy.className = "muted";
      copy.textContent =
        "Paste the instance token from instance.url (line 2) to open the dashboard.";
      form.appendChild(copy);

      const label = document.createElement("label");
      label.className = "field";
      const span = document.createElement("span");
      span.textContent = "Instance token";
      const input = document.createElement("input");
      input.id = "instance-token-input";
      input.type = "text";
      input.autocomplete = "off";
      input.spellcheck = false;
      input.placeholder = "Paste the instance token";
      label.appendChild(span);
      label.appendChild(input);
      form.appendChild(label);

      const errorEl = document.createElement("p");
      errorEl.id = "instance-token-error";
      errorEl.className = "field-error";
      errorEl.setAttribute("role", "alert");
      errorEl.hidden = true;
      form.appendChild(errorEl);

      const button = document.createElement("button");
      button.type = "submit";
      button.className = "btn primary";
      button.textContent = "Continue";
      form.appendChild(button);

      form.addEventListener("submit", (event) => {
        event.preventDefault();
        const value = input.value.trim();
        input.value = "";
        if (!value) {
          errorEl.textContent = "Paste the instance token from instance.url before continuing.";
          errorEl.hidden = false;
          input.setAttribute("aria-invalid", "true");
          input.setAttribute("aria-describedby", errorEl.id);
          return;
        }
        errorEl.hidden = true;
        errorEl.textContent = "";
        input.removeAttribute("aria-invalid");
        tokenAttempted = true;
        instanceToken = value;
        form.hidden = true;
        void bootstrap();
      });
      document.body.insertBefore(form, document.body.firstChild);
    }
    const errNode = document.getElementById("instance-token-error");
    const inputNode = document.getElementById("instance-token-input");
    if (errNode) {
      if (errorText) {
        errNode.textContent = errorText;
        errNode.hidden = false;
        inputNode?.setAttribute("aria-invalid", "true");
        inputNode?.setAttribute("aria-describedby", errNode.id);
      } else {
        errNode.textContent = "";
        errNode.hidden = true;
        inputNode?.removeAttribute("aria-invalid");
      }
    }
    form.hidden = false;
  }

  async function readResponsePayload(response) {
    if (typeof response.text === "function") {
      const raw = await response.text();
      if (!raw) {
        return {};
      }
      try {
        return JSON.parse(raw);
      } catch {
        return { error: raw.slice(0, 200) || `HTTP ${response.status}` };
      }
    }
    try {
      return await response.json();
    } catch {
      return { error: `HTTP ${response.status}` };
    }
  }

  async function send(path, method, body) {
    if (!instanceToken) {
      showTokenForm();
      return { ok: false, body: { error: "unauthorized" } };
    }
    const options = {
      method,
      headers: withBearer({
        "X-Claude-Code-Account-Rotation": "1",
        Accept: "application/json",
      }),
    };
    if (body) {
      options.headers["Content-Type"] = "application/json";
      options.body = JSON.stringify(body);
    }
    const response = await fetch(path, options);
    if (response.status === 401) {
      loseToken(tokenAttempted);
    }
    const payload = await readResponsePayload(response);
    return { ok: response.ok, status: response.status, body: payload };
  }

  function mutate(path, method, body, onDone) {
    setBusy(true);
    return send(path, method, body)
      .then((result) => {
        if (onDone) {
          return onDone(result);
        }
        if (!result.ok) {
          showToast(refused(result.body), "error");
        }
        return null;
      })
      .catch((error) => {
        showToast(`Request failed: ${error}`, "error");
      })
      .then(() => {
        setBusy(false);
        return refresh(true);
      });
  }

  function switchTo(email, displayLabel) {
    const accounts = lastDashboard?.accounts || [];
    const account = accounts.find((c) => c.email === email);
    const name =
      displayLabel ||
      (account && hooks?.formatUniqueName
        ? hooks.formatUniqueName(account, accounts)
        : account?.roster?.alias || email);
    setBusy(true);
    return send("/api/remote-control", "GET")
      .then(
        (res) => remoteControlQuestion(res.ok ? res.body : null, name),
        () => remoteControlQuestion(null, name),
      )
      .then(async (question) => {
        if (question) {
          const ok = await askConfirm({
            title: `Switch to ${name}?`,
            body: question,
            confirmLabel: "Switch",
          });
          if (!ok) {
            setBusy(false);
            return null;
          }
        }
        return mutate(accountPath(email, "/switch"), "POST", null, async (result) => {
          if (!result.ok) {
            if (result.body?.needsAdditionalSession) {
              const addSession = await askConfirm({
                title: "Add another session login?",
                body: `${result.body.message}\n\nStart an additional session login for ${email} now?`,
                confirmLabel: "Add session login",
              });
              if (addSession) {
                return startSessionLogin(email);
              }
            }
            showToast(refused(result.body), "error");
            return null;
          }
          const msg = switchedToast(result.body);
          showToast(msg.text, msg.kind);
          return null;
        });
      });
  }

  function switchSide(side, email) {
    if (!email) {
      return Promise.resolve();
    }
    return mutate(
      sidePath(side, `/accounts/${encodeURIComponent(email)}/switch`),
      "POST",
      null,
      async (res) => {
        if (!res.ok) {
          if (res.body?.needsAdditionalSession) {
            const addSession = await askConfirm({
              title: "Add another session login?",
              body: `${res.body.message}\n\nStart an additional session login for ${email} now?`,
              confirmLabel: "Add session login",
            });
            if (addSession) {
              return startSessionLogin(email);
            }
          }
          showToast(refused(res.body), "error");
          return null;
        }
        let text = `The ${res.body.side} side now holds ${res.body.now}`;
        if (res.body.parkedAs) {
          text += `; parked ${res.body.parkedAs}`;
        }
        if (res.body.loggedOut) {
          text += `; its CLI had logged out of ${res.body.loggedOut}, which needs sign-in`;
        }
        showToast(text, "ok");
        return null;
      },
    );
  }

  async function releaseSide(side, holding) {
    const ok = await askConfirm({
      title: `Release ${holding} from ${side}?`,
      body: `Hand ${holding} back to the store from the ${side} side?\n\nThat side keeps no login afterwards; the account is parked here and either side can take it.`,
      confirmLabel: "Release",
    });
    if (!ok) {
      return;
    }
    return mutate(sidePath(side, "/release"), "POST", null, async (result) => {
      if (!result.ok) {
        if (result.body.refusal === "ForeignFamily") {
          const quarantine = await askConfirm({
            title: "Quarantine superseded session?",
            body: `${result.body.message}\n\nHand it back into quarantine? The family that side holds is kept there and never used, and the one in the store stays as it is.`,
            confirmLabel: "Quarantine and release",
            tone: "danger",
          });
          if (quarantine) {
            return mutate(
              `${sidePath(side, "/release")}?quarantineForeignFamily=true`,
              "POST",
              null,
              (retry) => {
                const msg = retry.ok
                  ? `The ${retry.body.side} side holds nothing; a superseded family was quarantined at ${retry.body.quarantinedAt}`
                  : refused(retry.body);
                showToast(msg, retry.ok ? "warn" : "error");
              },
            );
          }
        }
        showToast(refused(result.body), "error");
        return null;
      }
      const msg = result.body.loggedOut
        ? `The ${result.body.side} side holds nothing; its CLI had logged out of ${result.body.loggedOut}, which needs sign-in`
        : `The ${result.body.side} side holds nothing; ${result.body.parkedAs || holding} is parked here`;
      showToast(msg, "ok");
      return null;
    });
  }

  function startSide(side) {
    return mutate(sidePath(side, "/start"), "POST", null, null);
  }

  function startLogin(email, onSession) {
    setBusy(true);
    const handle = onSession || ((session) => hooks?.onOpenLoginSession(email, session));
    return send(accountPath(email, "/login"), "POST", null)
      .then(async (result) => {
        if (result.ok) {
          handle(result.body);
          return null;
        }
        if (result.body.refusal === "HeldByOtherSide") {
          const supersede = await askConfirm({
            title: `Sign in to ${email} here anyway?`,
            body: `${result.body.message}\n\nSign in again here anyway? That side keeps the login it has, so ${email} will have two. The one it keeps is quarantined when that side is switched off the account.`,
            confirmLabel: "Sign in anyway",
            tone: "danger",
          });
          if (supersede) {
            const forced = await send(
              `${accountPath(email, "/login")}?supersede=true`,
              "POST",
              null,
            );
            if (forced.ok) {
              handle(forced.body);
            } else {
              showToast(refused(forced.body), "error");
            }
            return null;
          }
        }
        showToast(refused(result.body), "error");
        return null;
      })
      .catch((error) => showToast(`Request failed: ${error}`, "error"))
      .then(() => {
        setBusy(false);
      });
  }

  function startSessionLogin(email, onSession) {
    setBusy(true);
    const handle = onSession || ((session) => hooks?.onOpenLoginSession(email, session));
    return send(accountPath(email, "/sessions/login"), "POST", null)
      .then((result) => {
        if (result.ok) {
          handle(result.body);
          return null;
        }
        showToast(refused(result.body), "error");
        return null;
      })
      .catch((error) => showToast(`Request failed: ${error}`, "error"))
      .then(() => {
        setBusy(false);
      });
  }

  async function removeSessionFamily(email, familyId) {
    const ok = await askConfirm({
      title: `Remove session ${familyId}?`,
      body: `Remove idle session ${familyId} for ${email}?`,
      confirmLabel: "Remove session",
      tone: "danger",
    });
    if (!ok) {
      return;
    }
    return mutate(
      accountPath(email, `/sessions/${encodeURIComponent(familyId)}`),
      "DELETE",
      null,
      (result) => {
        showToast(
          result.ok ? `Removed session ${familyId} for ${email}` : refused(result.body),
          result.ok ? "ok" : "error",
        );
      },
    );
  }

  function loginFromSide(side, email, onSession) {
    let released = false;
    return mutate(sidePath(side, "/release"), "POST", null, (result) => {
      released = result.ok;
      if (!released) {
        showToast(refused(result.body), "error");
      }
    }).then(() => (released ? startLogin(email, onSession) : null));
  }

  async function handleRemoveAccountResult(email, result) {
    if (result.ok) {
      const suffix = result.body.warning ? `. ${result.body.warning}` : " and logged out";
      showToast(`${email} removed${suffix}`, result.body.warning ? "warn" : "ok");
      return null;
    }
    const refusal = result.body.refusal;
    if (refusal === "LogoutFailed") {
      const forceDelete = await askConfirm({
        title: "Delete profile folder anyway?",
        body: `${result.body.message}\n\nDelete the folder anyway, without logging out?`,
        confirmLabel: "Delete folder",
        tone: "danger",
      });
      if (forceDelete) {
        const forced = await send(`${accountPath(email)}?logout=false`, "DELETE", null);
        showToast(
          forced.ok ? `${email} removed. ${forced.body.warning}` : refused(forced.body),
          forced.ok ? "warn" : "error",
        );
        return null;
      }
    }
    if (refusal === "StoredKeyKept") {
      const keepKey = await askConfirm({
        title: "Remove account and keep stored key?",
        body: `${result.body.message}\n\nRemove the account anyway and leave the key in the OS store?`,
        confirmLabel: "Remove account",
        tone: "danger",
      });
      if (keepKey) {
        const forced = await send(`${accountPath(email)}?keepStoredKey=true`, "DELETE", null);
        const msg = keptKeyToast(`${email} removed`, forced);
        showToast(msg.text, msg.kind);
        return null;
      }
    }
    showToast(refused(result.body), "error");
    return null;
  }

  async function removeAccount(email) {
    const ok = await askConfirm({
      title: `Remove ${email}?`,
      body: "The tool runs claude auth logout and deletes its profile folder. Its refresh token may stay valid server-side until its login expires.",
      confirmLabel: "Remove account",
      tone: "danger",
    });
    if (!ok) {
      return;
    }
    return mutate(accountPath(email), "DELETE", null, (result) =>
      handleRemoveAccountResult(email, result),
    );
  }

  async function clearApiKey(email, admin) {
    const path = admin ? "/admin-key" : "/api-key";
    const title = admin ? "Admin key" : "Console API key";
    const label = admin ? "Admin key" : "API key";
    const ok = await askConfirm({
      title: `Delete ${title}?`,
      body: `Delete ${email}'s ${title} from this machine's OS store?`,
      confirmLabel: `Delete ${label}`,
      tone: "danger",
    });
    if (!ok) {
      return;
    }
    return mutate(accountPath(email, path), "DELETE", null, async (result) => {
      if (!result.ok && result.body.refusal === "StoredKeyKept") {
        const forget = await askConfirm({
          title: `Forget ${label} here?`,
          body: `${result.body.message}\n\nForget it here and leave it in the OS store?`,
          confirmLabel: `Forget ${label}`,
          tone: "danger",
        });
        if (forget) {
          const forced = await send(
            `${accountPath(email, path)}?keepStoredKey=true`,
            "DELETE",
            null,
          );
          const msg = keptKeyToast(`${label} forgotten here for ${email}`, forced);
          showToast(msg.text, msg.kind);
          return null;
        }
      }
      showToast(
        result.ok ? `${label} deleted for ${email}` : refused(result.body),
        result.ok ? "ok" : "error",
      );
      return null;
    });
  }

  async function clearCiTokenValue(email) {
    const ok = await askConfirm({
      title: "Delete stored CI token?",
      body: `Delete ${email}'s CI token from this machine's OS store? Secrets it was sent to keep it.`,
      confirmLabel: "Delete CI token",
      tone: "danger",
    });
    if (!ok) {
      return;
    }
    return mutate(accountPath(email, "/ci-token-value"), "DELETE", null, (result) => {
      showToast(
        result.ok ? `CI token deleted for ${email}` : refused(result.body),
        result.ok ? "ok" : "error",
      );
    });
  }

  async function stopService() {
    const names = lastSides.map((side) => side.side);
    const also = names.length ? ` and its ${names.join(", ")} side` : "";
    const ok = await askConfirm({
      title: `Stop Account rotation${also}?`,
      body: `The page cannot restart the tool. ${RESTART}`,
      confirmLabel: "Stop service",
      tone: "danger",
    });
    if (!ok) {
      return;
    }
    setBusy(true);
    send("/api/stop", "POST", null)
      .then((result) => {
        if (!result.ok) {
          showToast(refused(result.body), "error");
          return;
        }
        clearInterval(polling);
        hooks?.onStopped(result.body.sides || [], RESTART);
      })
      .catch((error) => showToast(`Request failed: ${error}`, "error"))
      .then(() => {
        setBusy(false);
      });
  }

  function followAssignJob(job, show) {
    let gone = false;
    const leave = () => {
      gone = true;
    };
    window.addEventListener("pagehide", leave);
    return new Promise((resolve) => {
      function lost(reason) {
        showToast(`Stopped following the role changes: ${reason}`, "error");
        resolve(null);
      }
      function step(current) {
        show(current);
        if (current.done) {
          resolve(current);
          return;
        }
        setTimeout(() => {
          if (gone) {
            resolve(null);
            return;
          }
          send(`/api/assign/${encodeURIComponent(job.id)}`, "GET").then((result) => {
            if (!result.ok) {
              lost(refused(result.body));
              return;
            }
            step(result.body);
          }, lost);
        }, 1000);
      }
      step(job);
    }).then((done) => {
      window.removeEventListener("pagehide", leave);
      if (gone) {
        return null;
      }
      return refresh(true).then(() => done);
    });
  }

  async function fetchJson(path) {
    const response = await fetch(path, { headers: withBearer({ Accept: "application/json" }) });
    if (response.status === 401) {
      loseToken(tokenAttempted);
      return { ok: false, unauthorized: true };
    }
    if (!response.ok) {
      return { ok: false, unauthorized: false, status: response.status };
    }
    return { ok: true, unauthorized: false, data: await readResponsePayload(response) };
  }

  async function refresh(force = false) {
    if (!instanceToken) {
      return;
    }
    try {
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
      const sidesRes = await fetchJson("/api/sides");
      if (sidesRes.unauthorized) {
        return;
      }
      lastSides = sidesRes.ok && Array.isArray(sidesRes.data) ? sidesRes.data : [];
      hooks?.onDashboard(lastDashboard, lastSides, undefined, Boolean(force));
    } catch (error) {
      hooks?.onConnectionState?.(false, String(error?.message || error));
    }
  }

  function handleApiKeyCheckResult(res) {
    if (hooks?.formatApiKeyCheck) {
      const toastMsg = hooks.formatApiKeyCheck(res);
      showToast(toastMsg.text, toastMsg.kind);
      return;
    }
    showToast(res.ok ? "API key checked" : refused(res.body), res.ok ? "ok" : "error");
  }

  const api = {
    isBusy: () => busy,
    confirm: askConfirm,
    send,
    mutate,
    showToast,
    refresh,
    refreshAll: () =>
      mutate("/api/refresh", "POST", null, (res) =>
        showToast(res.ok ? "Refresh started" : refused(res.body), res.ok ? "ok" : "error"),
      ),
    refreshAccount: (email) =>
      mutate(accountPath(email, "/refresh"), "POST", null, (res) =>
        showToast(res.ok ? "Refresh started" : refused(res.body), res.ok ? "ok" : "error"),
      ),
    switchTo,
    switchSide,
    releaseSide,
    startSide,
    startLogin,
    startSessionLogin,
    removeSessionFamily,
    loginFromSide,
    removeAccount,
    clearApiKey,
    clearCiTokenValue,
    stopService,
    followAssignJob,
    adopt: (email) =>
      mutate(accountPath(email, "/adopt-live"), "POST", null, (res) =>
        showToast(
          res.ok ? `${email} is on the roster` : refused(res.body),
          res.ok ? "ok" : "error",
        ),
      ),
    setPaused: (email, paused) =>
      mutate(accountPath(email), "PATCH", { paused }, (res) => {
        const msg = paused ? `${email} is out of the rotation` : `${email} is back in the rotation`;
        showToast(res.ok ? msg : refused(res.body), res.ok ? "ok" : "error");
      }),
    openAccountPage: (email, page, title) =>
      mutate(accountPath(email, "/console-page"), "POST", { page }, (res) =>
        showToast(
          res.ok ? `Opened ${title} in ${email}'s browser profile.` : refused(res.body),
          res.ok ? "ok" : "error",
        ),
      ),
    assignToBestSpare: (action) =>
      mutate(accountPath(action.spare, "/assign"), "POST", action.body, (res) =>
        showToast(
          res.ok ? res.body.message : refused(res.body),
          res.ok ? (res.body.failed ? "warn" : "ok") : "error",
        ),
      ),
    checkApiKey: (email) =>
      mutate(accountPath(email, "/api-key/check"), "POST", null, handleApiKeyCheckResult),
    checkRoles: (organization) =>
      send("/api/roles/check", "POST", { organization: String(organization || "").trim() }).then(
        (res) => {
          if (res.ok) {
            lastRoleCheck = res.body;
          }
          return res;
        },
      ),
    getLastRoleCheck: () => lastRoleCheck,
    updateKillSwitch: (updated) => {
      if (!updated || !Array.isArray(lastRoleCheck?.killSwitches)) {
        return;
      }
      const scope = String(updated.scope || "").toLowerCase();
      const owner = String(updated.owner || "").toLowerCase();
      const name = String(updated.name || "").toLowerCase();
      const index = lastRoleCheck.killSwitches.findIndex(
        (item) =>
          String(item.scope || "").toLowerCase() === scope &&
          String(item.owner || "").toLowerCase() === owner &&
          String(item.name || "").toLowerCase() === name,
      );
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
    fetchOldCredentials: async () => {
      const res = await fetchJson("/api/old-credentials");
      if (res.unauthorized) {
        return null;
      }
      return res.ok ? res.data : { failed: res.status || true };
    },
    fetchLaneHistory: async () => {
      const since = new Date(Date.now() - 30 * 86400000).toISOString();
      const res = await fetchJson(`/api/lane-history?since=${encodeURIComponent(since)}`);
      if (res.unauthorized) {
        return { ok: false };
      }
      return res.ok ? { ok: true, entries: res.data } : { ok: false, status: res.status };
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
    for (const id of ["instance-token", "token-form"]) {
      const form = document.getElementById(id);
      if (form) {
        form.hidden = true;
      }
    }
  }

  function ensurePolling() {
    if (polling) {
      return;
    }
    polling = setInterval(() => {
      if (document.hidden) {
        return;
      }
      void refresh(false);
    }, POLL_MS);
    document.addEventListener("visibilitychange", () => {
      if (!document.hidden && booted) {
        void refresh(false);
      }
    });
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
      return { unauthorized: true, error: null };
    }
    if (!dashRes.ok) {
      return { unauthorized: false, error: `HTTP ${dashRes.status || "error"}` };
    }
    const [sidesRes, profilesRes, rcRes] = await Promise.all([
      fetchJson("/api/sides"),
      fetchJson("/api/browser-profiles"),
      fetchJson("/api/remote-control"),
    ]);
    return {
      unauthorized: false,
      error: null,
      dashboard: dashRes.data,
      sides: sidesRes.ok && Array.isArray(sidesRes.data) ? sidesRes.data : [],
      profiles: profilesRes.ok && Array.isArray(profilesRes.data) ? profilesRes.data : [],
      remoteControl: rcRes.ok ? rcRes.data : null,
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
      ensurePolling();
    } catch (error) {
      scheduleBootstrapRetry(error);
    }
  }

  const fromHash = takeTokenFromHash(window.location, window.history);
  if (!instanceToken && fromHash) {
    instanceToken = fromHash;
  }
  if (instanceToken) {
    void bootstrap();
  } else {
    showTokenForm();
  }
})();
