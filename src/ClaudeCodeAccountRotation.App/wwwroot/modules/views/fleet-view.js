import { actionButton, addOption, el, iconTextButton } from "../dom.js";
import { BYTES_PER_KB, passState, recommended, sideLabel, takesOn, uniqueName } from "../domain.js";
import { fetchFleetConfig } from "../fleet-api.js";
import { sameEmail, shortVersion } from "../fleet-domain.js";
import { renderActionableNotices } from "../notices.js";
import { appendActionTimeline } from "../ui/client-telemetry.js";
import { buildUsageAlertsSection } from "../ui/usage-alerts.js";
import { buildPairedMachinesCard, buildThisMachineCard } from "./fleet-peers.js";

function remoteControlLabel(remoteControl) {
  if (remoteControl.error) {
    return `Unknown (${remoteControl.error})`;
  }
  if (typeof remoteControl.running !== "boolean") {
    return "Not configured";
  }
  return remoteControl.running ? `Running (${remoteControl.task || "task"})` : "Stopped";
}

function buildFleetHeader() {
  const header = el("div", "view-header");
  const titles = el("div", "view-titles");
  titles.appendChild(el("h1", "view-title", "Fleet"));
  titles.appendChild(
    el(
      "p",
      "view-subtitle",
      "Machine health, peer side controls, version drift, diagnostics, and service notices.",
    ),
  );
  header.appendChild(titles);
  return header;
}

function buildServiceCard(dashboard, remoteControl, api) {
  const serviceCard = el("section", "surface-card");
  const head = el("div", "card-head-row");
  head.appendChild(el("h2", "card-title", "Service and refresh state"));
  const stopBtn = iconTextButton("Stop service", "power", "btn danger sm", () => api.stopService());
  stopBtn.dataset.actionKey = "stop-service";
  stopBtn.disabled = Boolean(
    api?.isActionInFlight?.("stop-service") ||
      (api?.isActionInFlight === undefined && api?.isBusy?.()),
  );
  head.appendChild(stopBtn);
  serviceCard.appendChild(head);

  const kv = el("dl", "kv-list");
  if (dashboard.machineLabel) {
    kv.appendChild(el("dt", null, "Machine"));
    kv.appendChild(el("dd", null, dashboard.machineLabel));
  }
  kv.appendChild(el("dt", null, "Last updated"));
  kv.appendChild(el("dd", "mono", new Date(dashboard.capturedAt).toLocaleTimeString()));
  kv.appendChild(el("dt", null, "Refresh status"));
  const pass = passState(dashboard);
  kv.appendChild(el("dd", null, pass ? pass.charAt(0).toUpperCase() + pass.slice(1) : "Idle"));
  if (dashboard.version) {
    kv.appendChild(el("dt", null, "Leader version"));
    const dd = el("dd", "mono", shortVersion(dashboard.version));
    dd.title = dashboard.version;
    kv.appendChild(dd);
  }
  if (remoteControl) {
    kv.appendChild(el("dt", null, "Remote Control"));
    kv.appendChild(el("dd", null, remoteControlLabel(remoteControl)));
  }
  serviceCard.appendChild(kv);
  return serviceCard;
}

function rankLocalSideCandidates(accounts, side) {
  const canTake = takesOn(side.side);
  return (accounts || []).filter(
    (acct) => !sameEmail(acct.email, side.liveAccount) && !acct.roster?.paused && canTake(acct),
  );
}

function appendLocalSideSwitch(ctrl, options) {
  const { side, accounts, dashboard, policy, at, api, selectedLocalTargets } = options;
  const candidates = rankLocalSideCandidates(accounts, side);
  if (!candidates.length) {
    return;
  }
  const select = el("select", "remote-side-select");
  select.setAttribute("aria-label", `Switch target for ${sideLabel(side.side)}`);
  for (const candidate of candidates) {
    addOption(select, candidate.email, uniqueName(candidate, accounts));
  }
  const saved = selectedLocalTargets?.get(side.side);
  const validSaved = saved && candidates.find((c) => sameEmail(c.email, saved))?.email;
  if (saved && !validSaved) {
    selectedLocalTargets?.delete(side.side);
  }
  const preferred = recommended(candidates, takesOn(side.side), at, policy?.staleThresholdMinutes);
  select.value = validSaved || preferred?.email || candidates[0].email;
  const swBtn = actionButton("Switch", "btn secondary sm", () =>
    api.switchSide(side.side, select.value),
  );
  const syncKey = () => {
    const key = `switch:${side.side}:${select.value}`;
    swBtn.dataset.actionKey = key;
    swBtn.disabled = Boolean(dashboard?.banner) || Boolean(api?.isActionInFlight?.(key));
  };
  select.addEventListener("change", () => {
    selectedLocalTargets?.set(side.side, select.value);
    syncKey();
  });
  syncKey();
  ctrl.appendChild(select);
  ctrl.appendChild(swBtn);
}

function buildPeerRow(options) {
  const { side, accounts, dashboard, policy, at, api, selectedLocalTargets } = options;
  const li = el("li", "peer-row");
  li.dataset.sideKey = side.side;
  li.setAttribute("data-side-key", side.side);
  const meta = el("div", "peer-meta");
  const titleLine = el("div", "peer-title-line");
  titleLine.appendChild(el("span", `dot ${side.online ? "ok" : "warn"}`));
  titleLine.appendChild(el("strong", null, sideLabel(side.side)));
  titleLine.appendChild(el("span", "badge", side.online ? "Online" : "Offline"));
  if (side.version) {
    const badge = el("span", "badge mono", shortVersion(side.version));
    badge.title = side.version;
    titleLine.appendChild(badge);
  }
  if (side.versionDrift) {
    titleLine.appendChild(el("span", "badge drift", "Version drift"));
  }
  meta.appendChild(titleLine);
  const detailText = side.liveAccount
    ? `Holding ${side.liveAccount}${side.detail ? ` \u00b7 ${side.detail}` : ""}`
    : side.detail || "Holding nothing";
  meta.appendChild(el("p", "muted", detailText));
  li.appendChild(meta);

  const ctrl = el("div", "peer-actions");
  if (side.online) {
    appendLocalSideSwitch(ctrl, {
      side,
      accounts,
      dashboard,
      policy,
      at,
      api,
      selectedLocalTargets,
    });
  }
  if (side.online && side.liveAccount) {
    const btn = actionButton("Release", "btn secondary sm", () =>
      api.releaseSide(side.side, side.liveAccount),
    );
    btn.dataset.actionKey = `release:${side.side}`;
    btn.disabled =
      Boolean(dashboard?.banner) || Boolean(api?.isActionInFlight?.(`release:${side.side}`));
    ctrl.appendChild(btn);
  } else if (!side.online && side.canStart) {
    const btn = actionButton(`Start ${sideLabel(side.side)}`, "btn primary sm", () =>
      api.startSide(side.side),
    );
    btn.dataset.actionKey = `start:${side.side}`;
    btn.disabled = Boolean(api?.isActionInFlight?.(`start:${side.side}`));
    ctrl.appendChild(btn);
  }
  li.appendChild(ctrl);
  return li;
}

function buildPeersCard({ sides, dashboard, policy, at, api, selectedLocalTargets }) {
  const peersCard = el("section", "surface-card");
  peersCard.appendChild(el("h2", "card-title", "Configured sides"));
  if (!(sides || []).length) {
    peersCard.appendChild(el("p", "muted", "No peer sides configured on this machine."));
    return peersCard;
  }
  const accounts = dashboard.accounts || [];
  const list = el("ul", "peer-list");
  for (const side of sides) {
    list.appendChild(
      buildPeerRow({ side, accounts, dashboard, policy, at, api, selectedLocalTargets }),
    );
  }
  peersCard.appendChild(list);
  return peersCard;
}

const BYTES_PER_MB = BYTES_PER_KB * BYTES_PER_KB;
const DEFAULT_LOG_CAP_MB = 35;
const DEFAULT_LOG_CAP_BYTES = DEFAULT_LOG_CAP_MB * BYTES_PER_MB;
const ISO_TIME_START = 11;
const ISO_TIME_END = 19;
const DIAG_RING_MAX_ENTRIES = 40;
const TIMELINE_LIMIT = 30;
const HTTP_UNAUTHORIZED = 401;
const HTTP_NOT_FOUND = 404;

function formatBytes(bytes) {
  const n = Number(bytes);
  if (!Number.isFinite(n) || n < 0) {
    return "0 B";
  }
  if (n < BYTES_PER_KB) {
    return `${n} B`;
  }
  if (n < BYTES_PER_MB) {
    return `${(n / BYTES_PER_KB).toFixed(1)} KB`;
  }
  return `${(n / BYTES_PER_MB).toFixed(1)} MB`;
}

function buildRetentionSummary(retention, data) {
  const kv = el("dl", "kv-list");
  kv.appendChild(el("dt", null, "Rolling JSONL logs"));
  const used = formatBytes(retention.totalBytes ?? retention.bytes ?? 0);
  const cap = formatBytes(retention.maxTotalBytes ?? retention.capBytes ?? DEFAULT_LOG_CAP_BYTES);
  kv.appendChild(el("dd", "mono", `${used} / ${cap}`));
  if (retention.otlpEndpoint !== undefined) {
    kv.appendChild(el("dt", null, "OTLP export"));
    const otlpText = retention.otlpEndpoint
      ? retention.otlpEndpointSource
        ? `${retention.otlpEndpoint} (${retention.otlpEndpointSource})`
        : String(retention.otlpEndpoint)
      : "Opt-in (off)";
    kv.appendChild(el("dd", null, otlpText));
  }
  if (data?.webhookConfigured !== undefined) {
    kv.appendChild(el("dt", null, "Webhook"));
    const webhookText = data.webhookConfigured
      ? data.webhookSource
        ? `Configured (${data.webhookSource})`
        : "Configured"
      : "Opt-in (off)";
    kv.appendChild(el("dd", null, webhookText));
  }
  return kv;
}

function diagToneForLevel(lvl) {
  if (lvl === "error") {
    return "crit";
  }
  if (lvl === "warn" || lvl === "warning") {
    return "warn";
  }
  return "ok";
}

function buildDiagRingEntry(entry) {
  const li = el("li", "diag-ring-entry");
  const ts = entry.timestamp || entry.at || "";
  const lvl = String(entry.level || "info").toLowerCase();
  const cat = entry.category || entry.span || entry.source || "app";
  const msg = entry.message || entry.detail || JSON.stringify(entry);
  if (ts) {
    li.appendChild(
      el("span", "muted", String(ts).slice(ISO_TIME_START, ISO_TIME_END) || String(ts)),
    );
  }
  li.appendChild(el("span", `say ${diagToneForLevel(lvl)}`, lvl));
  li.appendChild(el("span", "badge", cat));
  li.appendChild(el("span", null, msg));
  return li;
}

function appendDiagnosticsBody(card, data) {
  const retention = data.logs || data.retention;
  if (retention) {
    card.appendChild(buildRetentionSummary(retention, data));
  }
  const entries = Array.isArray(data.entries)
    ? data.entries
    : Array.isArray(data.events)
      ? data.events
      : [];
  if (!entries.length) {
    card.appendChild(el("p", "muted", "Diagnostics ring-buffer is clear (no recent warnings)."));
    return;
  }
  const list = el("ul", "diag-ring-list");
  list.dataset.scrollKey = "fleet-diag-ring";
  list.setAttribute("data-scroll-key", "fleet-diag-ring");
  for (const entry of entries.slice(0, DIAG_RING_MAX_ENTRIES)) {
    list.appendChild(buildDiagRingEntry(entry));
  }
  card.appendChild(list);
}

function buildDiagnosticsCard(diagState) {
  const { data, error, loading, statusData, statusError, onReload, onLoadStatus } = diagState;
  const card = el("section", "surface-card diag-telemetry-card");
  const head = el("div", "card-head-row");
  head.appendChild(el("h2", "card-title", "Live diagnostics & telemetry"));
  const actions = el("div", "header-actions");
  const btnText = loading ? "Loading..." : data ? "Refresh diagnostics" : "Load diagnostics";
  const loadBtn = actionButton(btnText, "btn secondary sm", onReload);
  loadBtn.disabled = Boolean(loading);
  actions.appendChild(loadBtn);
  actions.appendChild(actionButton("Inspect /api/status", "btn quiet sm", onLoadStatus));
  head.appendChild(actions);
  card.appendChild(head);

  if (error) {
    card.appendChild(el("p", "say warn", error));
  } else if (data) {
    appendDiagnosticsBody(card, data);
  } else {
    card.appendChild(
      el(
        "p",
        "muted",
        "Inspect bounded rolling JSONL logs, recent warnings, correlated actions, and trace spans.",
      ),
    );
  }

  appendActionTimeline(card, diagState, buildDiagRingEntry);

  if (statusError) {
    card.appendChild(el("p", "say warn", statusError));
  } else if (statusData) {
    card.appendChild(el("pre", "diag-status-pre", JSON.stringify(statusData, null, 2)));
  }

  return card;
}

function renderFleetRoot(ctx, peerState) {
  const { dashboard, sides, api, remoteControl, policy } = ctx;
  const at = new Date(dashboard.capturedAt).getTime();
  const root = el("div", "view-fleet");

  root.appendChild(buildFleetHeader());

  if (peerState.configError) {
    const errCard = el("section", "surface-card inline-notice");
    errCard.setAttribute("role", "alert");
    errCard.appendChild(
      el("p", "say warn", `Fleet configuration could not be loaded: ${peerState.configError}`),
    );
    errCard.appendChild(actionButton("Retry", "btn secondary sm", peerState.reloadConfig));
    root.appendChild(errCard);
  }

  const manageGrid = el("div", "fleet-manage-grid");
  manageGrid.appendChild(
    buildThisMachineCard({
      config: peerState.config,
      dashboard,
      api,
      onConfigChanged: peerState.reloadConfig,
      onAutomationChanged: peerState.onAutomationChanged,
      bundlePreviewOpen: peerState.bundlePreviewOpen,
      onToggleBundlePreview: peerState.setBundlePreviewOpen,
    }),
  );
  manageGrid.appendChild(
    buildPairedMachinesCard({
      config: peerState.config,
      dashboard,
      sides,
      policy,
      api,
      at,
      testResults: peerState.testResults,
      selectedRemoteTargets: peerState.selectedRemoteTargets,
      onTestResult: peerState.setTestResult,
      onConfigChanged: peerState.reloadConfig,
    }),
  );
  root.appendChild(manageGrid);

  const healthGrid = el("div", "fleet-health-grid");
  healthGrid.appendChild(buildServiceCard(dashboard, remoteControl, api));
  healthGrid.appendChild(
    buildPeersCard({
      sides,
      dashboard,
      policy,
      at,
      api,
      selectedLocalTargets: peerState.selectedLocalTargets,
    }),
  );
  root.appendChild(healthGrid);

  root.appendChild(buildDiagnosticsCard(peerState.diagState));

  const alertsCard = buildUsageAlertsSection({ variant: "card", dashboard, api, policy });
  if (alertsCard) {
    root.appendChild(alertsCard);
  }

  const noticesSection = renderActionableNotices({
    warnings: dashboard.warnings,
    api,
    expandedIds: peerState.expandedNoticeIds,
    onToggleExpand: peerState.toggleNoticeExpand,
  });
  if (noticesSection) {
    root.appendChild(noticesSection);
  }

  if (dashboard.setup) {
    const setupCard = el("section", "surface-card setup-card");
    setupCard.appendChild(el("h2", "card-title", "Setup guidance"));
    setupCard.appendChild(el("p", "muted", dashboard.setup));
    root.appendChild(setupCard);
  }

  return root;
}

const CONFIG_RETRY_COOLDOWN_MS = 15000;

function readOptionalEndpoint(api, path) {
  if (!api || typeof api.send !== "function") {
    return Promise.resolve({ ok: false, status: 0 });
  }
  return api
    .send(path, "GET", null)
    .then((res) => ({ ok: Boolean(res?.ok), status: res?.status || 0, data: res?.body }))
    .catch(() => ({ ok: false, status: 0 }));
}

export function createFleetView() {
  let config = null;
  let configError = "";
  let loading = false;
  let reloadQueued = false;
  let reloadQueuedBackground = true;
  let nextRetryAt = 0;
  let bundlePreviewOpen = false;
  let lastRerender = null;
  let lastBackgroundRerender = null;
  let lastOnAutomationChanged = null;
  let lastApi = null;
  let diagData = null;
  let diagError = "";
  let diagLoading = false;
  let diagReloadQueued = false;
  let diagReloadBackground = true;
  let actionsData = null;
  let tracesData = null;
  let selectedTraceId = null;
  let traceDetail = null;
  let statusData = null;
  let statusError = "";
  const testResults = {};
  const expandedNoticeIds = new Set();
  const selectedLocalTargets = new Map();
  const selectedRemoteTargets = new Map();

  const notifyRerender = (background) =>
    background ? lastBackgroundRerender?.() : lastRerender?.();

  function reloadConfig(options = {}) {
    const background = Boolean(options?.background);
    if (!lastApi || typeof lastApi.send !== "function") {
      return;
    }
    if (loading) {
      reloadQueued = true;
      reloadQueuedBackground = reloadQueuedBackground && background;
      return;
    }
    loading = true;
    void fetchFleetConfig(lastApi)
      .then((res) => {
        if (res?.ok && res.body) {
          config = res.body;
          configError = "";
        } else if (res && !res.ok && res.status !== HTTP_UNAUTHORIZED) {
          configError = res.body?.message || res.body?.error || `HTTP ${res.status || "error"}`;
        }
      })
      .catch((error) => {
        configError = String(error?.message || error || "request failed");
      })
      .finally(() => {
        loading = false;
        nextRetryAt = Date.now() + CONFIG_RETRY_COOLDOWN_MS;
        if (reloadQueued) {
          const nextBg = reloadQueuedBackground;
          reloadQueued = false;
          reloadQueuedBackground = true;
          reloadConfig({ background: nextBg });
          return;
        }
        notifyRerender(background);
      });
  }

  function loadTraceDetail(traceId, options = {}) {
    const background = Boolean(options?.background);
    if (!traceId || !lastApi) {
      return;
    }
    const q = encodeURIComponent(traceId);
    traceDetail = { traceId, spans: null, logs: null, loading: true };
    notifyRerender(background);
    void Promise.all([
      readOptionalEndpoint(lastApi, `/api/traces?limit=${TIMELINE_LIMIT}&traceId=${q}`),
      readOptionalEndpoint(lastApi, `/api/logs/recent?limit=${TIMELINE_LIMIT}&traceId=${q}`),
    ]).then(([tracesRes, logsRes]) => {
      if (selectedTraceId !== traceId) {
        return;
      }
      traceDetail = {
        traceId,
        spans: tracesRes.ok && Array.isArray(tracesRes.data?.spans) ? tracesRes.data.spans : [],
        logs: logsRes.ok && Array.isArray(logsRes.data?.entries) ? logsRes.data.entries : [],
        loading: false,
      };
      notifyRerender(background);
    });
  }

  function selectTrace(traceId) {
    if (!traceId || selectedTraceId === traceId) {
      selectedTraceId = null;
      traceDetail = null;
      lastRerender?.();
      return;
    }
    selectedTraceId = traceId;
    loadTraceDetail(traceId);
  }

  function loadDiagnostics(options = {}) {
    const background = Boolean(options?.background);
    if (!lastApi || typeof lastApi.fetchDiagnostics !== "function") {
      return;
    }
    if (diagLoading) {
      diagReloadQueued = true;
      diagReloadBackground = diagReloadBackground && background;
      return;
    }
    diagLoading = true;
    diagError = "";
    notifyRerender(background);
    void Promise.all([
      lastApi.fetchDiagnostics(),
      readOptionalEndpoint(lastApi, `/api/actions?limit=${TIMELINE_LIMIT}`),
      readOptionalEndpoint(lastApi, `/api/traces?limit=${TIMELINE_LIMIT}`),
    ])
      .then(([res, actionsRes, tracesRes]) => {
        if (res?.ok) {
          diagData = res.data;
          diagError = "";
        } else if (res?.status === HTTP_NOT_FOUND) {
          diagError = "Diagnostics endpoint is not enabled on this server version yet.";
        } else {
          diagError = `Could not load diagnostics (HTTP ${res?.status || "error"}).`;
        }
        if (actionsRes.ok && Array.isArray(actionsRes.data?.entries)) {
          actionsData = actionsRes.data.entries;
        }
        if (tracesRes.ok && Array.isArray(tracesRes.data?.spans)) {
          tracesData = tracesRes.data.spans;
        }
      })
      .catch((error) => {
        diagError = `Could not load diagnostics (${error?.message || error}).`;
      })
      .finally(() => {
        diagLoading = false;
        if (diagReloadQueued) {
          const nextBg = diagReloadBackground;
          diagReloadQueued = false;
          diagReloadBackground = true;
          loadDiagnostics({ background: nextBg });
          return;
        }
        if (selectedTraceId) {
          loadTraceDetail(selectedTraceId, { background });
        } else {
          notifyRerender(background);
        }
      });
  }

  function invalidateDiagnostics() {
    if (diagData === null && !diagLoading) {
      return;
    }
    loadDiagnostics({ background: true });
  }

  function loadCompactStatus() {
    if (!lastApi || typeof lastApi.fetchCompactStatus !== "function") {
      return;
    }
    statusError = "";
    void lastApi
      .fetchCompactStatus()
      .then((res) => {
        if (res?.ok) {
          statusData = res.data;
        } else if (res?.status === HTTP_NOT_FOUND) {
          statusError = "Compact /api/status endpoint is not enabled on this server version yet.";
        } else {
          statusError = `Could not load /api/status (HTTP ${res?.status || "error"}).`;
        }
      })
      .catch((error) => {
        statusError = `Could not load /api/status (${error?.message || error}).`;
      })
      .finally(() => {
        lastRerender?.();
      });
  }

  function render(ctx) {
    lastApi = ctx.api;
    lastRerender = ctx.onRerender;
    lastBackgroundRerender = ctx.onBackgroundRerender || ctx.onRerender;
    lastOnAutomationChanged = ctx.onAutomationChanged || null;
    if (!config && !loading && Date.now() >= nextRetryAt) {
      reloadConfig({ background: true });
    }
    return renderFleetRoot(ctx, {
      config,
      configError,
      bundlePreviewOpen,
      testResults,
      expandedNoticeIds,
      selectedLocalTargets,
      selectedRemoteTargets,
      reloadConfig: () => reloadConfig({ background: false }),
      onAutomationChanged: () => lastOnAutomationChanged?.(),
      toggleNoticeExpand(id) {
        if (expandedNoticeIds.has(id)) {
          expandedNoticeIds.delete(id);
        } else {
          expandedNoticeIds.add(id);
        }
        lastRerender?.();
      },
      setBundlePreviewOpen(next) {
        bundlePreviewOpen = Boolean(next);
        lastRerender?.();
      },
      setTestResult(machine, outcome) {
        testResults[machine] = outcome;
        lastRerender?.();
      },
      diagState: {
        data: diagData,
        error: diagError,
        loading: diagLoading,
        actionsData,
        tracesData,
        selectedTraceId,
        traceDetail,
        statusData,
        statusError,
        onReload: () => loadDiagnostics({ background: false }),
        onLoadStatus: loadCompactStatus,
        onSelectTrace: selectTrace,
        onClearTrace: () => selectTrace(null),
      },
    });
  }

  return { render, reloadConfig, invalidateDiagnostics };
}
