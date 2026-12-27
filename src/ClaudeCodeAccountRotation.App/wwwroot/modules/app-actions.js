import { remoteControlQuestion, switchedToast } from "./domain.js";
import { keptKeyToast } from "./roles.js";

const MS_PER_SECOND = 1000;
const ASSIGN_JOB_MAX_MS = 300000;
const RESTART =
  "Start it again with claude-code-account-rotation --open, or on Windows from the Start-menu shortcut.";

const accountPath = (email, suffix = "") => `/api/accounts/${encodeURIComponent(email)}${suffix}`;
const sidePath = (side, suffix) => `/api/sides/${encodeURIComponent(side)}${suffix}`;

export function attachAppActions(api, ctx) {
  const refused = (b) =>
    ctx.getHooks()?.refused?.(b) ||
    `Refused: ${b?.message || b?.error || b?.refusal || "unknown reason"}`;
  const toastResult = (res, okText, okKind = "ok") =>
    api.showToast(res.ok ? okText : refused(res.body), res.ok ? okKind : "error");

  const confirmAndMutate = async (confirmOpts, req) =>
    (await api.confirm(confirmOpts))
      ? api.mutate(req.path, req.method, req.body ?? null, req.onDone, req.actionKey)
      : undefined;

  async function maybeStartAdditionalSession(email, body) {
    if (!body?.needsAdditionalSession) return false;
    const ok = await api.confirm({
      title: "Add another token family?",
      body: `${body.message}\n\nSign in to ${email} once more now?`,
      confirmLabel: "Add token family",
    });
    if (!ok) return false;
    await startTokenFamilyLogin(email);
    return true;
  }

  function switchTo(email, displayLabel) {
    const accounts = ctx.getLastDashboard()?.accounts || [];
    const account = accounts.find((c) => c.email === email);
    const name =
      displayLabel ||
      (account && ctx.getHooks()?.formatUniqueName
        ? ctx.getHooks().formatUniqueName(account, accounts)
        : account?.roster?.alias || email);
    return api
      .runAction(`switch:local:${email}`, async (trace) => {
        const rcRes = await api
          .send("/api/remote-control", "GET", null, { skipActionTrack: true })
          .catch(() => ({ ok: false, body: null }));
        const question = remoteControlQuestion(rcRes.ok ? rcRes.body : null, name);
        if (
          question &&
          !(await api.confirm({
            title: `Switch to ${name}?`,
            body: question,
            confirmLabel: "Switch",
          }))
        ) {
          return { cancelled: true };
        }
        const result = await api.send(accountPath(email, "/switch"), "POST", null, {
          traceparent: trace?.traceparent,
        });
        if (!result.ok) {
          if (!(await maybeStartAdditionalSession(email, result.body))) {
            api.showToast(refused(result.body), "error");
          }
          return null;
        }
        const msg = switchedToast(result.body);
        api.showToast(msg.text, msg.kind);
        return null;
      })
      .then((outcome) => (outcome?.skipped || outcome?.cancelled ? outcome : api.refresh(true)));
  }

  function formatSideSwitchToast(body) {
    return [
      `The ${body.side} side now holds ${body.now}`,
      body.parkedAs ? `parked ${body.parkedAs}` : null,
      body.loggedOut ? `its CLI had logged out of ${body.loggedOut}, which needs sign-in` : null,
      body.quarantinedAt ? `a superseded family was quarantined at ${body.quarantinedAt}` : null,
    ]
      .filter(Boolean)
      .join("; ");
  }

  async function quarantineRetry(path, body, confirmLabel, formatOk, traceparent) {
    if (
      !(await api.confirm(dangerConfirm("Quarantine superseded token family?", body, confirmLabel)))
    ) {
      return false;
    }
    const retry = await api.send(`${path}?quarantineForeignFamily=true`, "POST", null, {
      traceparent,
    });
    toastResult(retry, formatOk(retry.body || {}), "warn");
    return true;
  }

  function switchSide(side, email) {
    if (!email) return Promise.resolve();
    const path = sidePath(side, `/accounts/${encodeURIComponent(email)}/switch`);
    const onDone = async (res, trace) => {
      if (res.ok) {
        api.showToast(formatSideSwitchToast(res.body), "ok");
        return;
      }
      const qMsg = `${res.body?.message}\n\nQuarantine the superseded family on ${side} and switch to ${email}?`;
      const fmt = (b) => formatSideSwitchToast({ side, now: email, ...b });
      const quarantined =
        res.body?.refusal === "ForeignFamily" &&
        (await quarantineRetry(path, qMsg, "Quarantine and switch", fmt, trace?.traceparent));
      if (!quarantined && !(await maybeStartAdditionalSession(email, res.body))) {
        api.showToast(refused(res.body), "error");
      }
    };
    return api.mutate(path, "POST", null, onDone, `switch:${side}:${email}`);
  }

  function releaseSide(side, holding) {
    const path = sidePath(side, "/release");
    const confirmOpts = {
      title: `Release ${holding} from ${side}?`,
      body: `Hand ${holding} back to the store from the ${side} side?\n\nThat side keeps no login afterwards; the account is parked here and any side can take it.`,
      confirmLabel: "Release",
    };
    const onDone = async (result, trace) => {
      if (result.ok) {
        const tail = result.body.loggedOut
          ? `its CLI had logged out of ${result.body.loggedOut}, which needs sign-in`
          : `${result.body.parkedAs || holding} is parked here`;
        api.showToast(`The ${result.body.side} side holds nothing; ${tail}`, "ok");
        return;
      }
      const qBody = `${result.body?.message}\n\nHand it back into quarantine? The family that side holds is kept there and never used, and the one in the store stays as it is.`;
      const fmt = (b) =>
        `The ${b.side} side holds nothing; a superseded family was quarantined at ${b.quarantinedAt}`;
      const ok =
        result.body?.refusal === "ForeignFamily" &&
        (await quarantineRetry(path, qBody, "Quarantine and release", fmt, trace?.traceparent));
      if (!ok) api.showToast(refused(result.body), "error");
    };
    return confirmAndMutate(confirmOpts, {
      path,
      method: "POST",
      actionKey: `release:${side}`,
      onDone,
    });
  }

  const openLoginSession = (email) => (session) =>
    ctx.getHooks()?.onOpenLoginSession(email, session);
  const dangerConfirm = (title, body, confirmLabel) => ({
    title,
    body,
    confirmLabel,
    tone: "danger",
  });
  const askDanger = (title, body, confirmLabel) =>
    api.confirm(dangerConfirm(title, body, confirmLabel));
  const deliverLogin = (res, onSession) =>
    res.ok ? onSession(res.body) : api.showToast(refused(res.body), "error");

  async function retryReplaceIfInProgress(res, path, email, traceparent) {
    if (res.ok || res.body?.refusal !== "LoginInProgress") return res;
    const msg = `${res.body.message}\n\nCancel the running sign-in and start a new one now?`;
    if (!(await askDanger(`Cancel running sign-in for ${email}?`, msg, "Cancel and start new")))
      return res;
    const next = `${path}${path.includes("?") ? "&" : "?"}replace=true`;
    return api.send(next, "POST", null, { traceparent });
  }
  async function sendLoginStart(path, email, onSession, traceparent, allowSupersede) {
    let res = await api.send(path, "POST", null, { traceparent });
    if (!res.ok && allowSupersede && res.body?.refusal === "HeldByOtherSide") {
      const msg = `${res.body.message}\n\nSign in again here anyway? That side keeps the login it has, so ${email} will have two. The one it keeps is quarantined when that side is switched off the account.`;
      if (!(await askDanger(`Sign in to ${email} here anyway?`, msg, "Sign in anyway")))
        return api.showToast(refused(res.body), "error");
      path = `${path}?supersede=true`;
      res = await api.send(path, "POST", null, { traceparent });
    }
    deliverLogin(await retryReplaceIfInProgress(res, path, email, traceparent), onSession);
  }
  const startLogin = (email, onSession = openLoginSession(email)) =>
    api.runAction(`login:${email}`, (t) =>
      sendLoginStart(accountPath(email, "/login"), email, onSession, t?.traceparent, true),
    );
  const startTokenFamilyLogin = (email, onSession = openLoginSession(email)) =>
    api.runAction(`token-family-login:${email}`, (t) => {
      const p = accountPath(email, "/sessions/login");
      return sendLoginStart(p, email, onSession, t?.traceparent, false);
    });

  const REMOVE_REFUSALS = {
    LogoutFailed: [
      "Delete profile folder anyway?",
      "Delete the folder anyway, without logging out?",
      "Delete folder",
      "logout=false",
    ],
    StoredKeyKept: [
      "Remove account and keep stored key?",
      "Remove the account anyway and leave the key in the OS store?",
      "Remove account",
      "keepStoredKey=true",
    ],
  };

  async function retryRemoveOnRefusal(email, body, traceparent) {
    const r = body?.refusal;
    if (!r || !Object.hasOwn(REMOVE_REFUSALS, r)) return false;
    const [title, suffix, btn, query] = REMOVE_REFUSALS[r];
    if (!(await askDanger(title, `${body?.message}\n\n${suffix}`, btn))) return false;
    const del = await api.send(`${accountPath(email)}?${query}`, "DELETE", null, { traceparent });
    const msg = keptKeyToast(`${email} removed`, del);
    api.showToast(msg.text, msg.kind);
    return true;
  }

  const removeAccount = (email) => {
    const body =
      "The tool runs claude auth logout and deletes its profile folder. Its refresh token may stay valid server-side until its login expires.";
    const onDone = async (res, trace) => {
      if (res.ok) {
        const msg = keptKeyToast(
          `${email} ${res.body.loggedOut ? "removed and logged out" : "removed"}`,
          res,
        );
        return api.showToast(msg.text, msg.kind);
      }
      if (!(await retryRemoveOnRefusal(email, res.body, trace?.traceparent))) {
        api.showToast(refused(res.body), "error");
      }
    };
    return confirmAndMutate(dangerConfirm(`Remove ${email}?`, body, "Remove account"), {
      path: accountPath(email),
      method: "DELETE",
      actionKey: `remove-account:${email}`,
      onDone,
    });
  };

  async function stopService() {
    const names = ctx.getLastSides().map((s) => s.side);
    const also = names.length
      ? ` and its ${names.join(", ")} ${names.length === 1 ? "side" : "sides"}`
      : "";
    if (
      !(await askDanger(
        `Stop Account rotation${also}?`,
        `The page cannot restart the tool. ${RESTART}`,
        "Stop service",
      ))
    ) {
      return;
    }
    return api.runAction("stop-service", async (trace) => {
      const result = await api.send("/api/stop", "POST", null, { traceparent: trace?.traceparent });
      if (!result.ok) {
        api.showToast(refused(result.body), "error");
        return;
      }
      ctx.stopPolling();
      ctx.getHooks()?.onStopCleanup?.();
      ctx.getHooks()?.onStopped(result.body.sides || [], RESTART);
    });
  }

  function followAssignJob(job, show, options) {
    let gone = false;
    const maxMs = Number(options?.maxMs) > 0 ? Number(options.maxMs) : ASSIGN_JOB_MAX_MS;
    const startedAt = Date.now();
    const win = ctx.win || globalThis.window;
    const scheduleTimeout = ctx.setTimeoutFn || globalThis.setTimeout;
    const leave = () => {
      gone = true;
    };
    win?.addEventListener?.("pagehide", leave);
    return new Promise((resolve) => {
      const lost = (reason) => {
        api.showToast(`Stopped following the role changes: ${reason}`, "error");
        resolve(null);
      };
      const step = (current) => {
        show(current);
        if (current.done) return resolve(current);
        if (Date.now() - startedAt >= maxMs)
          return lost("timed out waiting for role changes to finish");
        scheduleTimeout(() => {
          if (gone) return resolve(null);
          api
            .send(`/api/assign/${encodeURIComponent(job.id)}`, "GET")
            .then((res) => (res.ok ? step(res.body) : lost(refused(res.body))), lost);
        }, MS_PER_SECOND);
      };
      step(job);
    }).then((done) => {
      win?.removeEventListener?.("pagehide", leave);
      return gone ? null : api.refresh(true).then(() => done);
    });
  }

  Object.assign(api, {
    switchTo,
    switchSide,
    releaseSide,
    startLogin,
    startTokenFamilyLogin,
    removeAccount,
    stopService,
    followAssignJob,
  });
  return api;
}
