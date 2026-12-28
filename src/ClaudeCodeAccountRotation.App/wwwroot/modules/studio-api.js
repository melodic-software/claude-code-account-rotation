import { pluralize } from "./format.js";
import { apiKeyCheckToast, keptKeyToast, refused } from "./roles.js";

const HTTP_UNAUTHORIZED = 401;
const HTTP_NOT_FOUND = 404;
const MS_PER_DAY = 86400000;
const LANE_HISTORY_DAYS = 30;
const accountPath = (email, suffix = "") => `/api/accounts/${encodeURIComponent(email)}${suffix}`;

function toastResult(api, res, okText, okKind = "ok") {
  api.showToast?.(res.ok ? okText : refused(res.body), res.ok ? okKind : "error");
}

function readSmartRotateSummary(body) {
  const b = body || {};
  const rotated = Array.isArray(b.rotatedRoles)
    ? b.rotatedRoles.length
    : Number(b.rotatedCount || 0);
  const failed = Number(b.failed || 0);
  const rateLimited = Boolean(b.rateLimited);
  const skippedRoles = Array.isArray(b.skippedRoles) ? b.skippedRoles.filter(Boolean) : [];
  const requeueErrors = Array.isArray(b.requeueErrors) ? b.requeueErrors.filter(Boolean) : [];
  const requeued = Number(b.requeuedRuns || 0);
  const dryRun = Boolean(b.dryRun);
  const rotatedFlagFalse = typeof b.rotated === "boolean" && !b.rotated;
  return {
    message: b.message,
    targetAccount: b.targetAccount,
    rotated,
    failed,
    rateLimited,
    skippedRoles,
    requeueErrors,
    requeued,
    dryRun,
    nothingRotated: rotated === 0 || rotatedFlagFalse,
  };
}

function buildSmartRotateMessage(s) {
  if (s.message) {
    return s.message;
  }
  const target = s.targetAccount ? ` \u2192 ${s.targetAccount}` : "";
  if (s.dryRun) {
    return `Dry run: would rotate ${pluralize(s.rotated, "role")}${target}.`;
  }
  const roleCount = s.rotated ? ` (${pluralize(s.rotated, "role")})` : "";
  const requeuePart = s.requeued ? `, requeued ${pluralize(s.requeued, "run")}` : "";
  return `Smart rotate CI complete${roleCount}${target}${requeuePart}.`;
}

function buildSmartRotateDetails(s) {
  const details = [];
  if (s.failed > 0) {
    details.push(`${s.failed} failed`);
  }
  if (s.skippedRoles.length > 0) {
    details.push(`skipped: ${s.skippedRoles.join(", ")}`);
  }
  if (s.rateLimited) {
    details.push("GitHub rate limit hit");
  }
  if (s.requeueErrors.length > 0) {
    details.push(`requeue errors (${s.requeueErrors.length}): ${s.requeueErrors[0]}`);
  }
  return details;
}

function smartRotateToastKind(s) {
  const writeProblems = s.failed > 0 || s.rateLimited || s.skippedRoles.length > 0;
  if (writeProblems) {
    return !s.dryRun && s.nothingRotated ? "error" : "warn";
  }
  if (s.requeueErrors.length > 0 || s.dryRun || s.nothingRotated) {
    return "warn";
  }
  return "ok";
}

function handleSmartRotateResult(api, res) {
  if (res.status === HTTP_NOT_FOUND) {
    api.showToast?.("Smart rotate CI endpoint is not enabled on this server version yet.", "warn");
    return;
  }
  if (!res.ok) {
    api.showToast?.(refused(res.body), "error");
    return;
  }
  const summary = readSmartRotateSummary(res.body);
  const details = buildSmartRotateDetails(summary);
  const baseText = buildSmartRotateMessage(summary);
  const text = details.length
    ? `${baseText.replace(/\.+$/, "")} (${details.join("; ")}).`
    : baseText;
  api.showToast?.(text, smartRotateToastKind(summary));
}

function handleDeleteOldCredResult(api, res) {
  if (!res.ok) {
    api.showToast?.(refused(res.body), "error");
    return;
  }
  const refusedItems = Array.isArray(res.body?.refused) ? res.body.refused : [];
  if (refusedItems.length > 0) {
    const detail = refusedItems
      .map((item) =>
        typeof item === "string"
          ? item
          : [item?.path, item?.reason || item?.message].filter(Boolean).join(": "),
      )
      .filter(Boolean)
      .join("; ");
    api.showToast?.(
      detail
        ? `Could not delete the old credential file: ${detail}`
        : "Could not delete the old credential file.",
      "error",
    );
    return;
  }
  api.showToast?.("Deleted old credential file.", "ok");
}

export function smartRotateCi(api, body) {
  const actionKey = body?.sourceAccount
    ? `ci:smart-rotate:${body.sourceAccount}`
    : "ci:smart-rotate";
  return api.mutate(
    "/api/ci/smart-rotate",
    "POST",
    body || {},
    (res) => handleSmartRotateResult(api, res),
    actionKey,
  );
}

function deleteOldCredential(api, path, actionKey) {
  return api.mutate(
    "/api/old-credentials/delete",
    "POST",
    { paths: [path], confirm: true },
    (res) => handleDeleteOldCredResult(api, res),
    actionKey || `delete-cred:${path}`,
  );
}

function safeGet(api, path, opts) {
  if (typeof api.send !== "function") {
    return Promise.resolve({ ok: false, status: 0 });
  }
  const req = opts ? api.send(path, "GET", null, opts) : api.send(path, "GET", null);
  return req
    .then((res) => ({
      ok: Boolean(res?.ok),
      status: res?.status || 0,
      data: res?.body,
    }))
    .catch(() => ({ ok: false, status: 0 }));
}

function safePut(api, path, body) {
  if (typeof api.send !== "function") {
    return Promise.resolve({ ok: false, status: 0 });
  }
  return api.send(path, "PUT", body).catch((e) => ({
    ok: false,
    status: 0,
    body: { error: String(e?.message || e) },
  }));
}

async function clearApiKeyImpl(api, email, admin) {
  const path = admin ? "/admin-key" : "/api-key";
  const title = admin ? "admin key" : "Console API key";
  const label = admin ? "admin key" : "API key";
  const sentLabel = admin ? "Admin key" : "API key";
  const ok = await api.confirm({
    title: `Delete ${title}?`,
    body: `Delete ${email}'s ${title} from this machine's OS store?`,
    confirmLabel: `Delete ${label}`,
    tone: "danger",
  });
  if (!ok) {
    return;
  }
  return api.mutate(
    accountPath(email, path),
    "DELETE",
    null,
    async (res) => {
      if (!res.ok && res.body?.refusal === "StoredKeyKept") {
        const forget = await api.confirm({
          title: `Forget ${label} here?`,
          body: `${res.body.message}\n\nForget it here and leave it in the OS store?`,
          confirmLabel: `Forget ${label}`,
          tone: "danger",
        });
        if (forget) {
          const forced = await api.send(
            `${accountPath(email, path)}?keepStoredKey=true`,
            "DELETE",
            null,
          );
          const msg = keptKeyToast(`${sentLabel} forgotten here for ${email}`, forced);
          api.showToast?.(msg.text, msg.kind);
          return null;
        }
      }
      toastResult(api, res, `${sentLabel} deleted for ${email}`);
      return null;
    },
    `clear-key:${email}:${admin ? "admin" : "api"}`,
  );
}

async function clearCiTokenValueImpl(api, email) {
  const ok = await api.confirm({
    title: "Delete stored CI token?",
    body: `Delete ${email}'s CI token from this machine's OS store? Secrets it was sent to keep it.`,
    confirmLabel: "Delete CI token",
    tone: "danger",
  });
  if (!ok) {
    return;
  }
  return api.mutate(
    accountPath(email, "/ci-token-value"),
    "DELETE",
    null,
    (res) => toastResult(api, res, `CI token deleted for ${email}`),
    `clear-ci-token:${email}`,
  );
}

async function removeSessionFamilyImpl(api, email, id) {
  const ok = await api.confirm({
    title: `Remove token family ${id}?`,
    body: `Remove idle token family ${id} for ${email}? You will need to sign in again to add another concurrent session.`,
    confirmLabel: "Remove token family",
    tone: "danger",
  });
  if (!ok) {
    return;
  }
  return api.mutate(
    accountPath(email, `/sessions/${encodeURIComponent(id)}`),
    "DELETE",
    null,
    (res) => toastResult(api, res, `Removed token family ${id} for ${email}`),
    `remove-session:${email}:${id}`,
  );
}

function buildMutationMethods(api) {
  return {
    smartRotateCi: (body) => smartRotateCi(api, body),
    deleteOldCredential: (path, actionKey) => deleteOldCredential(api, path, actionKey),
    clearApiKey: (email, admin) => clearApiKeyImpl(api, email, admin),
    clearCiTokenValue: (email) => clearCiTokenValueImpl(api, email),
    removeSessionFamily: (email, id) => removeSessionFamilyImpl(api, email, id),
    checkApiKey: (email) =>
      api.mutate(
        accountPath(email, "/api-key/check"),
        "POST",
        null,
        (res) => {
          const msg = apiKeyCheckToast(res);
          api.showToast?.(msg.text, msg.kind);
        },
        `check-api-key:${email}`,
      ),
  };
}

async function fetchAutomationSettings(api, opts) {
  const res = await safeGet(api, "/api/settings/automation", opts);
  if (!res.ok || !res.data) {
    return res;
  }
  const { ciAutomation, ...flat } = res.data;
  const { webhookUrl, ...data } = { ...flat, ...ciAutomation };
  data.webhookConfigured = Boolean(data.webhookConfigured || webhookUrl?.trim());
  return { ...res, data };
}

function buildQueryMethods(api) {
  return {
    fetchOldCredentials: async (opts) => {
      const res = await safeGet(api, "/api/old-credentials", opts);
      return res.status === HTTP_UNAUTHORIZED
        ? null
        : res.ok
          ? res.data
          : { failed: res.status || true };
    },
    fetchLaneHistory: async () => {
      const since = new Date(Date.now() - LANE_HISTORY_DAYS * MS_PER_DAY).toISOString();
      const res = await safeGet(api, `/api/lane-history?since=${encodeURIComponent(since)}`);
      return res.status === HTTP_UNAUTHORIZED
        ? { ok: false }
        : res.ok
          ? { ok: true, entries: res.data }
          : { ok: false, status: res.status };
    },
    fetchUiSettings: (opts) => safeGet(api, "/api/settings/ui", opts),
    saveUiSettings: (prefs) => safePut(api, "/api/settings/ui", prefs),
    fetchAutomationSettings: (opts) => fetchAutomationSettings(api, opts),
    saveAutomationSettings: (policy) => safePut(api, "/api/settings/automation", policy),
    fetchDiagnostics: (opts) => safeGet(api, "/api/diagnostics", opts),
    fetchCompactStatus: (opts) => safeGet(api, "/api/status", opts),
  };
}

function attachMissing(api, methods) {
  for (const [name, fn] of Object.entries(methods)) {
    if (typeof api[name] !== "function") {
      api[name] = fn;
    }
  }
}

export function attachStudioApi(api) {
  if (!api || typeof api !== "object") {
    return api;
  }
  if (typeof api.mutate === "function") {
    attachMissing(api, buildMutationMethods(api));
  }
  attachMissing(api, buildQueryMethods(api));
  return api;
}

function describeSettingsFailure(item) {
  const detail =
    item.res?.body?.message ||
    item.res?.body?.error ||
    (item.res?.status ? `HTTP ${item.res.status}` : "request failed");
  return `${item.label} (${detail})`;
}

function callSucceeded(call, allowNotFound) {
  if (!call) {
    return false;
  }
  return Boolean(call.res?.ok || (allowNotFound && call.res?.status === HTTP_NOT_FOUND));
}

function reportSettingsSaveOutcome(api, calls) {
  if (!calls.length) {
    api.showToast?.("Saved locally (server settings endpoint not enabled yet).", "ok");
    return { uiSaved: true, policySaved: true };
  }
  const uiCall = calls.find((item) => item.label === "theme");
  const policyCall = calls.find((item) => item.label === "policy");
  const okCalls = calls.filter((item) => item.res?.ok);
  const failedCalls = calls.filter((item) => !item.res?.ok);
  if (!failedCalls.length) {
    const savedWhat = okCalls.length === 2 ? "theme and policy" : okCalls[0].label;
    api.showToast?.(`Saved ${savedWhat} settings to config.json.`, "ok");
    return { uiSaved: Boolean(uiCall), policySaved: Boolean(policyCall) };
  }
  if (failedCalls.every((item) => item.res?.status === HTTP_NOT_FOUND)) {
    api.showToast?.("Saved locally (server settings endpoint not enabled yet).", "ok");
    return {
      uiSaved: callSucceeded(uiCall, true),
      policySaved: callSucceeded(policyCall, true),
    };
  }
  if (okCalls.length > 0) {
    api.showToast?.(
      `Saved ${okCalls.map((item) => item.label).join(" and ")}, but failed to save ${failedCalls.map(describeSettingsFailure).join(", ")}.`,
      "warn",
    );
    return {
      uiSaved: callSucceeded(uiCall, false),
      policySaved: callSucceeded(policyCall, false),
    };
  }
  api.showToast?.(
    `Could not save settings: ${failedCalls.map(describeSettingsFailure).join(", ")}.`,
    "error",
  );
  return { uiSaved: false, policySaved: false };
}

export function saveServerSettings(api, uiPrefs, policy) {
  const work = async () => {
    const calls = [];
    if (uiPrefs != null && typeof api.saveUiSettings === "function") {
      calls.push({ label: "theme", res: await api.saveUiSettings(uiPrefs) });
    }
    if (policy != null && typeof api.saveAutomationSettings === "function") {
      calls.push({
        label: "policy",
        res: await api.saveAutomationSettings(policy),
      });
    }
    return reportSettingsSaveOutcome(api, calls);
  };
  if (typeof api.runAction === "function") {
    return api.runAction("settings:save", work);
  }
  return work();
}
