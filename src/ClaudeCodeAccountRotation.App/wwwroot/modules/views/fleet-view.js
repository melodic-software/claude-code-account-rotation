import { actionButton, el } from "../dom.js";
import { BYTES_PER_KB, passState, sideLabel } from "../domain.js";
import { fetchFleetConfig } from "../fleet-api.js";
import { shortVersion } from "../fleet-domain.js";
import { icon } from "../icons.js";
import { renderActionableNotices } from "../notices.js";
import { alertLines, alertRole, bestSpareActions, roleTitle } from "../roles.js";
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
  const stopBtn = el("button", "btn danger sm");
  stopBtn.type = "button";
  stopBtn.dataset.actionKey = "stop-service";
  stopBtn.appendChild(icon("power", { size: 14 }));
  stopBtn.appendChild(el("span", null, "Stop service"));
  stopBtn.disabled = Boolean(
    api?.isActionInFlight?.("stop-service") ||
      (api?.isActionInFlight === undefined && api?.isBusy?.()),
  );
  stopBtn.addEventListener("click", () => api.stopService());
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

function buildPeerRow(side, api) {
  const li = el("li", "peer-row");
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
  if (side.online && side.liveAccount) {
    const btn = actionButton("Release", "btn secondary sm", () =>
      api.releaseSide(side.side, side.liveAccount),
    );
    btn.dataset.actionKey = `release:${side.side}`;
    btn.disabled = Boolean(api?.isActionInFlight?.(`release:${side.side}`));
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

function buildPeersCard(sides, api) {
  const peersCard = el("section", "surface-card");
  peersCard.appendChild(el("h2", "card-title", "Configured sides"));
  if (!(sides || []).length) {
    peersCard.appendChild(el("p", "muted", "No peer sides configured on this machine."));
    return peersCard;
  }
  const list = el("ul", "peer-list");
  for (const side of sides) {
    list.appendChild(buildPeerRow(side, api));
  }
  peersCard.appendChild(list);
  return peersCard;
}

const MAX_INLINE_FLEET_ALERT_ROLES = 2;

function buildFleetMoveRoleBtn(action, api) {
  const key = `assign-spare:${action.spare}:${action.body?.role?.tokenSecret || action.label || ""}`;
  const btn = actionButton(`Move ${roleTitle(alertRole(action.label))}`, "btn secondary sm", () =>
    api.assignToBestSpare(action),
  );
  btn.dataset.actionKey = key;
  btn.disabled = Boolean(api?.isActionInFlight?.(key));
  return btn;
}

function buildFleetAlertRow(alert, alertEmail, acts, api) {
  const li = el("li", `notice-row ${alert.kind}`);
  const main = el("div", "alert-item-main");
  main.appendChild(el("p", `say ${alert.kind}`, alert.text));
  const primary = el("div", "alert-roles");
  if (typeof api?.smartRotateCi === "function") {
    const smartKey = alertEmail ? `ci:smart-rotate:${alertEmail}` : "ci:smart-rotate";
    const smartBtn = actionButton("Smart rotate CI", "btn primary sm", () => {
      void api.smartRotateCi(
        alertEmail
          ? { sourceAccount: alertEmail, expectedCurrentAccount: alertEmail, force: true }
          : { force: true },
      );
    });
    smartBtn.dataset.actionKey = smartKey;
    smartBtn.disabled = Boolean(api?.isActionInFlight?.(smartKey));
    primary.appendChild(smartBtn);
  }
  if (acts.length <= MAX_INLINE_FLEET_ALERT_ROLES) {
    for (const action of acts) {
      primary.appendChild(buildFleetMoveRoleBtn(action, api));
    }
  }
  if (primary.children.length) {
    main.appendChild(primary);
  }
  li.appendChild(main);
  if (acts.length > MAX_INLINE_FLEET_ALERT_ROLES) {
    const details = el("details", "alert-individual-roles");
    details.dataset.disclosureKey = `alert-roles:${alertEmail || alert.first}:${alert.kind}`;
    details.appendChild(el("summary", null, `Move individual roles (${acts.length})`));
    const row = el("div", "alert-roles");
    for (const action of acts) {
      row.appendChild(buildFleetMoveRoleBtn(action, api));
    }
    details.appendChild(row);
    li.appendChild(details);
  }
  return li;
}

function buildFleetAlertsCard(dashboard, api) {
  const alerts = alertLines(dashboard.alerts, dashboard.accounts);
  if (!alerts.length) {
    return null;
  }
  const spareActions = bestSpareActions(dashboard.alerts, dashboard.accounts);
  const alertCard = el("section", "surface-card");
  alertCard.appendChild(el("h2", "card-title", `Usage alerts \u00b7 ${alerts.length}`));
  const list = el("ul", "notice-list");
  for (const alert of alerts) {
    const alertEmail = dashboard.alerts?.[alert.first]?.account || null;
    const acts = spareActions[alert.first] || [];
    list.appendChild(buildFleetAlertRow(alert, alertEmail, acts, api));
  }
  alertCard.appendChild(list);
  return alertCard;
}

const BYTES_PER_MB = BYTES_PER_KB * BYTES_PER_KB;
const DEFAULT_LOG_CAP_MB = 35;
const DEFAULT_LOG_CAP_BYTES = DEFAULT_LOG_CAP_MB * BYTES_PER_MB;
const ISO_TIME_START = 11;
const ISO_TIME_END = 19;
const DIAG_RING_MAX_ENTRIES = 40;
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
        "Inspect bounded rolling JSONL logs, recent warnings, and 409 refusal diagnostics.",
      ),
    );
  }

  if (statusError) {
    card.appendChild(el("p", "say warn", statusError));
  } else if (statusData) {
    card.appendChild(el("pre", "diag-status-pre", JSON.stringify(statusData, null, 2)));
  }

  return card;
}

function renderFleetRoot(ctx, peerState) {
  const { dashboard, sides, api, remoteControl } = ctx;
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
      api,
      at,
      testResults: peerState.testResults,
      onTestResult: peerState.setTestResult,
      onConfigChanged: peerState.reloadConfig,
    }),
  );
  root.appendChild(manageGrid);

  const healthGrid = el("div", "fleet-health-grid");
  healthGrid.appendChild(buildServiceCard(dashboard, remoteControl, api));
  healthGrid.appendChild(buildPeersCard(sides, api));
  root.appendChild(healthGrid);

  root.appendChild(buildDiagnosticsCard(peerState.diagState));

  const alertsCard = buildFleetAlertsCard(dashboard, api);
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

export function createFleetView() {
  let config = null;
  let configError = "";
  let loading = false;
  let reloadQueued = false;
  let nextRetryAt = 0;
  let bundlePreviewOpen = false;
  let lastRerender = null;
  let lastOnAutomationChanged = null;
  let lastApi = null;
  let diagData = null;
  let diagError = "";
  let diagLoading = false;
  let statusData = null;
  let statusError = "";
  const testResults = {};
  const expandedNoticeIds = new Set();

  function reloadConfig() {
    if (!lastApi || typeof lastApi.send !== "function") {
      return;
    }
    if (loading) {
      reloadQueued = true;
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
          reloadQueued = false;
          reloadConfig();
          return;
        }
        lastRerender?.();
      });
  }

  function loadDiagnostics() {
    if (!lastApi || typeof lastApi.fetchDiagnostics !== "function" || diagLoading) {
      return;
    }
    diagLoading = true;
    diagError = "";
    lastRerender?.();
    void lastApi
      .fetchDiagnostics()
      .then((res) => {
        if (res?.ok) {
          diagData = res.data;
          diagError = "";
        } else if (res?.status === HTTP_NOT_FOUND) {
          diagError = "Diagnostics endpoint is not enabled on this server version yet.";
        } else {
          diagError = `Could not load diagnostics (HTTP ${res?.status || "error"}).`;
        }
      })
      .catch((error) => {
        diagError = `Could not load diagnostics (${error?.message || error}).`;
      })
      .finally(() => {
        diagLoading = false;
        lastRerender?.();
      });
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
    lastOnAutomationChanged = ctx.onAutomationChanged || null;
    if (!config && !loading && Date.now() >= nextRetryAt) {
      reloadConfig();
    }
    return renderFleetRoot(ctx, {
      config,
      configError,
      bundlePreviewOpen,
      testResults,
      expandedNoticeIds,
      reloadConfig,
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
        statusData,
        statusError,
        onReload: loadDiagnostics,
        onLoadStatus: loadCompactStatus,
      },
    });
  }

  return { render, reloadConfig };
}
