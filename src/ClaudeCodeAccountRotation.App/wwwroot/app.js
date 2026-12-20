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

  let instanceToken = readInstanceToken();
  let busy = false;
  let polling = null;
  let retryTimer = null;
  let booted = false;
  let lastDashboard = null;
  let lastSides = [];
  let lastRoleCheck = null;
  let profileCatalog = [];
  let toastTimer = null;
  let hooks = null;

  const toast = document.getElementById("toast");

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

  function showToast(text, kind) {
    if (!toast) {
      return;
    }
    toast.textContent = text;
    toast.className = `toast ${kind || ""}`;
    toast.hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => {
      toast.hidden = true;
    }, 6000);
  }

  function refused(body) {
    return `Refused: ${body.message || body.error || body.refusal || "unknown reason"}`;
  }

  function accountPath(email, suffix) {
    return `/api/accounts/${encodeURIComponent(email)}${suffix || ""}`;
  }

  function sidePath(side, suffix) {
    return `/api/sides/${encodeURIComponent(side)}${suffix}`;
  }

  function loseToken() {
    instanceToken = "";
    showTokenForm();
  }

  function showTokenForm() {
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
      copy.textContent = "Paste the instance token to open the dashboard.";
      form.appendChild(copy);

      const label = document.createElement("label");
      label.className = "field";
      const span = document.createElement("span");
      span.textContent = "Instance token";
      const input = document.createElement("input");
      input.type = "text";
      input.autocomplete = "off";
      input.spellcheck = false;
      input.placeholder = "Paste the instance token";
      label.appendChild(span);
      label.appendChild(input);
      form.appendChild(label);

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
          return;
        }
        instanceToken = value;
        form.hidden = true;
        void bootstrap();
      });
      document.body.insertBefore(form, document.body.firstChild);
    }
    form.hidden = false;
  }

  function send(path, method, body) {
    if (!instanceToken) {
      showTokenForm();
      return Promise.resolve({ ok: false, body: { error: "unauthorized" } });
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
    return fetch(path, options).then((response) => {
      if (response.status === 401) {
        loseToken();
      }
      return response.json().then((payload) => ({ ok: response.ok, body: payload }));
    });
  }

  function mutate(path, method, body, onDone) {
    busy = true;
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
        busy = false;
        return refresh(true);
      });
  }

  function remoteControlQuestion(remoteControl, name) {
    if (!remoteControl || remoteControl.running === null || remoteControl.running === undefined) {
      return `Switch to ${name}? Remote Control's state could not be read. If it is running, it restarts under ${name}; live Remote Control sessions on this machine drop and reopen in ${name}'s Claude app.`;
    }
    if (!remoteControl.running) {
      return null;
    }
    return `Switch to ${name}? Remote Control restarts under ${name}; live Remote Control sessions on this machine drop and reopen in ${name}'s Claude app.`;
  }

  function switchedToast(body) {
    let text = `Switched to ${body.now}`;
    if (body.parkedAs) {
      text += `; parked ${body.parkedAs}`;
    }
    if (body.identityMismatchWarning) {
      text += `. The CLI reports ${body.cliEmail}; check /status`;
    }
    if (body.cliError) {
      text += `. The CLI did not confirm the login: ${body.cliError}; check /status`;
    }
    if (body.remoteControlRestarted) {
      text += ". Remote Control restarted.";
    }
    if (body.remoteControlWarning) {
      text += `. ${body.remoteControlWarning}`;
    }
    const warned = body.identityMismatchWarning || body.cliError || body.remoteControlWarning;
    return { text, kind: warned ? "warn" : "ok" };
  }

  function keptKeyToast(done, result) {
    if (!result.ok) {
      return { text: refused(result.body), kind: "error" };
    }
    const warning = result.body?.warning;
    return warning ? { text: `${done}. ${warning}`, kind: "warn" } : { text: done, kind: "ok" };
  }

  function switchTo(email, displayLabel) {
    const accounts = lastDashboard?.accounts || [];
    const account = accounts.find((c) => c.email === email);
    const name =
      displayLabel ||
      (account && hooks?.formatUniqueName
        ? hooks.formatUniqueName(account, accounts)
        : account?.roster?.alias || email);
    busy = true;
    return send("/api/remote-control", "GET")
      .then(
        (res) => remoteControlQuestion(res.ok ? res.body : null, name),
        () => remoteControlQuestion(null, name),
      )
      .then((question) => {
        if (question && !window.confirm(question)) {
          busy = false;
          return null;
        }
        return mutate(accountPath(email, "/switch"), "POST", null, (result) => {
          if (!result.ok) {
            if (
              result.body?.needsAdditionalSession &&
              window.confirm(
                `${result.body.message}\n\nStart an additional session login for ${email} now?`,
              )
            ) {
              return startSessionLogin(email);
            }
            showToast(refused(result.body), "error");
            return null;
          }
          const msg = switchedToast(result.body);
          showToast(msg.text, msg.kind);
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
      (res) => {
        if (!res.ok) {
          if (
            res.body?.needsAdditionalSession &&
            window.confirm(
              `${res.body.message}\n\nStart an additional session login for ${email} now?`,
            )
          ) {
            return startSessionLogin(email);
          }
          showToast(refused(res.body), "error");
          return null;
        }
        let text = `The ${res.body.side} side now holds ${res.body.now}`;
        if (res.body.parkedAs) {
          text += `; parked ${res.body.parkedAs}`;
        }
        if (res.body.loggedOut) {
          text += `; its CLI had logged out of ${res.body.loggedOut}, which needs a login`;
        }
        showToast(text, "ok");
      },
    );
  }

  function releaseSide(side, holding) {
    const confirmMsg = `Hand ${holding} back to the store from the ${side} side?\n\nThat side keeps no login afterwards; the account is parked here and either side can take it.`;
    if (!window.confirm(confirmMsg)) {
      return Promise.resolve();
    }
    return mutate(sidePath(side, "/release"), "POST", null, (result) => {
      if (!result.ok) {
        const foreignMsg = `${result.body.message}\n\nHand it back into quarantine? The family that side holds is kept there and never used, and the one in the store stays as it is.`;
        if (result.body.refusal === "ForeignFamily" && window.confirm(foreignMsg)) {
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
        showToast(refused(result.body), "error");
        return null;
      }
      const msg = result.body.loggedOut
        ? `The ${result.body.side} side holds nothing; its CLI had logged out of ${result.body.loggedOut}, which needs a login`
        : `The ${result.body.side} side holds nothing; ${result.body.parkedAs || holding} is parked here`;
      showToast(msg, "ok");
      return null;
    });
  }

  function startSide(side) {
    return mutate(sidePath(side, "/start"), "POST", null, null);
  }

  function startLogin(email, onSession) {
    busy = true;
    const handle = onSession || ((session) => hooks?.onOpenLoginSession(email, session));
    return send(accountPath(email, "/login"), "POST", null)
      .then((result) => {
        if (result.ok) {
          handle(result.body);
          return null;
        }
        const supersedeQuestion = `${result.body.message}\n\nLog in again here anyway? That side keeps the login it has, so ${email} will have two. The one it keeps is quarantined when that side is switched off the account.`;
        if (result.body.refusal === "HeldByOtherSide" && window.confirm(supersedeQuestion)) {
          return send(`${accountPath(email, "/login")}?supersede=true`, "POST", null).then(
            (forced) => {
              if (forced.ok) {
                handle(forced.body);
              } else {
                showToast(refused(forced.body), "error");
              }
            },
          );
        }
        showToast(refused(result.body), "error");
        return null;
      })
      .catch((error) => showToast(`Request failed: ${error}`, "error"))
      .then(() => {
        busy = false;
      });
  }

  function startSessionLogin(email, onSession) {
    busy = true;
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
        busy = false;
      });
  }

  function removeSessionFamily(email, familyId) {
    const question = `Remove idle session ${familyId} for ${email}?`;
    if (!window.confirm(question)) {
      return Promise.resolve();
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

  function handleRemoveAccountResult(email, result) {
    if (result.ok) {
      const suffix = result.body.warning ? `. ${result.body.warning}` : " and logged out";
      showToast(`${email} removed${suffix}`, result.body.warning ? "warn" : "ok");
      return null;
    }
    const refusal = result.body.refusal;
    if (
      refusal === "LogoutFailed" &&
      window.confirm(`${result.body.message}\n\nDelete the folder anyway, without logging out?`)
    ) {
      return send(`${accountPath(email)}?logout=false`, "DELETE", null).then((forced) => {
        showToast(
          forced.ok ? `${email} removed. ${forced.body.warning}` : refused(forced.body),
          forced.ok ? "warn" : "error",
        );
      });
    }
    if (
      refusal === "StoredKeyKept" &&
      window.confirm(
        `${result.body.message}\n\nRemove the account anyway and leave the key in the OS store?`,
      )
    ) {
      return send(`${accountPath(email)}?keepStoredKey=true`, "DELETE", null).then((forced) => {
        const msg = keptKeyToast(`${email} removed`, forced);
        showToast(msg.text, msg.kind);
      });
    }
    showToast(refused(result.body), "error");
    return null;
  }

  function removeAccount(email) {
    const question = `Remove ${email}? The tool runs claude auth logout and deletes its profile folder. Its refresh token may stay valid server-side until its login expires.`;
    if (!window.confirm(question)) {
      return Promise.resolve();
    }
    return mutate(accountPath(email), "DELETE", null, (result) =>
      handleRemoveAccountResult(email, result),
    );
  }

  function clearApiKey(email, admin) {
    const path = admin ? "/admin-key" : "/api-key";
    const title = admin ? "Admin key" : "Console API key";
    const label = admin ? "Admin key" : "API key";
    if (!window.confirm(`Delete ${email}'s ${title} from this machine's OS store?`)) {
      return Promise.resolve();
    }
    return mutate(accountPath(email, path), "DELETE", null, (result) => {
      if (
        !result.ok &&
        result.body.refusal === "StoredKeyKept" &&
        window.confirm(`${result.body.message}\n\nForget it here and leave it in the OS store?`)
      ) {
        return send(`${accountPath(email, path)}?keepStoredKey=true`, "DELETE", null).then(
          (forced) => {
            const msg = keptKeyToast(`${label} forgotten here for ${email}`, forced);
            showToast(msg.text, msg.kind);
          },
        );
      }
      showToast(
        result.ok ? `${label} deleted for ${email}` : refused(result.body),
        result.ok ? "ok" : "error",
      );
      return null;
    });
  }

  function clearCiTokenValue(email) {
    const question = `Delete ${email}'s CI token from this machine's OS store? Secrets it was sent to keep it.`;
    if (!window.confirm(question)) {
      return Promise.resolve();
    }
    return mutate(accountPath(email, "/ci-token-value"), "DELETE", null, (result) => {
      showToast(
        result.ok ? `CI token deleted for ${email}` : refused(result.body),
        result.ok ? "ok" : "error",
      );
    });
  }

  function stopService() {
    const names = lastSides.map((side) => side.side);
    const also = names.length ? ` and its ${names.join(", ")} side` : "";
    if (
      !window.confirm(
        `Stop claude-code-account-rotation${also}?\n\nThe page cannot restart the tool. ${RESTART}`,
      )
    ) {
      return;
    }
    busy = true;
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
        busy = false;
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
      loseToken();
      return { ok: false, unauthorized: true };
    }
    if (!response.ok) {
      return { ok: false, unauthorized: false, status: response.status };
    }
    return { ok: true, unauthorized: false, data: await response.json() };
  }

  async function refresh() {
    if (!instanceToken) {
      return;
    }
    try {
      const dash = await fetchJson("/api/dashboard");
      if (dash.unauthorized || !dash.ok) {
        return;
      }
      lastDashboard = dash.data;
      const sidesRes = await fetchJson("/api/sides");
      if (sidesRes.unauthorized) {
        return;
      }
      lastSides = sidesRes.ok && Array.isArray(sidesRes.data) ? sidesRes.data : [];
      hooks?.onDashboard(lastDashboard, lastSides);
    } catch (error) {
      showToast(`Dashboard unavailable: ${error}`, "error");
    }
  }

  function handleApiKeyCheckResult(res) {
    if (hooks?.formatApiKeyCheck) {
      const toastMsg = hooks.formatApiKeyCheck(res);
      showToast(toastMsg.text, toastMsg.kind);
      return;
    }
    if (!res.ok) {
      showToast(refused(res.body), "error");
      return;
    }
    const v = res.body;
    const msg =
      v.outcome === "found"
        ? `The Console API key${v.name ? ` "${v.name}"` : ""} is ${v.flag || v.status}.`
        : `Cannot tell which listed key is this account's Console API key: ${v.reason}.`;
    showToast(msg, v.outcome === "found" && !v.flag ? "ok" : "warn");
  }

  const api = {
    isBusy: () => busy,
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
      void refresh();
    }, POLL_MS);
    send("/api/refresh", "POST", null).then(
      () => refresh(),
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
      clearTimeout(retryTimer);
      retryTimer = null;
      lastDashboard = loaded.dashboard;
      lastSides = loaded.sides;
      profileCatalog = loaded.profiles;

      revealAppShell();
      if (booted) {
        hooks?.onDashboard(lastDashboard, lastSides, loaded.remoteControl);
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
