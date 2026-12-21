import { actionButton, el } from "../dom.js";
import { localStamps, passState, sideLabel, unbroken } from "../domain.js";
import { fetchFleetConfig } from "../fleet-api.js";
import { shortVersion } from "../fleet-domain.js";
import { renderFleetRail } from "../fleet-rail.js";
import { icon } from "../icons.js";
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
      "Machine health, peer side controls, version drift, and service notices.",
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
  stopBtn.appendChild(icon("power", { size: 14 }));
  stopBtn.appendChild(el("span", null, "Stop service"));
  stopBtn.disabled = api.isBusy();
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

function buildAutoRotationCard(autoRot) {
  if (!autoRot) {
    return null;
  }
  const card = el("section", "surface-card auto-rotation-card");
  card.appendChild(el("h2", "card-title", "API key auto-rotation"));
  const kv = el("dl", "kv-list");
  kv.appendChild(el("dt", null, "Status"));
  const statusText = autoRot.enabled
    ? autoRot.inProgress
      ? "Checking now"
      : `Enabled (every ${autoRot.pollIntervalMinutes} min)`
    : "Off";
  kv.appendChild(el("dd", autoRot.enabled ? "say ok" : "muted", statusText));
  if (autoRot.lastCheckedAt) {
    kv.appendChild(el("dt", null, "Last checked"));
    kv.appendChild(el("dd", "mono", new Date(autoRot.lastCheckedAt).toLocaleString()));
  }
  if (autoRot.lastSummary) {
    kv.appendChild(el("dt", null, "Last result"));
    kv.appendChild(el("dd", null, autoRot.lastSummary));
  }
  if (autoRot.lastError) {
    kv.appendChild(el("dt", null, "Last error"));
    kv.appendChild(el("dd", "say crit", autoRot.lastError));
  }
  if (autoRot.disabledOrganizations?.length) {
    kv.appendChild(el("dt", null, "Paused orgs"));
    kv.appendChild(el("dd", "say warn", autoRot.disabledOrganizations.join(", ")));
  }
  card.appendChild(kv);
  return card;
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
    ctrl.appendChild(
      actionButton("Release", "btn secondary sm", () =>
        api.releaseSide(side.side, side.liveAccount),
      ),
    );
  } else if (!side.online && side.canStart) {
    ctrl.appendChild(
      actionButton(`Start ${sideLabel(side.side)}`, "btn primary sm", () =>
        api.startSide(side.side),
      ),
    );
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
    const li = el("li", `notice-row ${alert.kind}`);
    li.appendChild(el("p", `say ${alert.kind}`, alert.text));
    const acts = spareActions[alert.first] || [];
    if (acts.length) {
      const row = el("div", "alert-roles");
      for (const action of acts) {
        row.appendChild(
          actionButton(`Move ${roleTitle(alertRole(action.label))}`, "btn secondary sm", () =>
            api.assignToBestSpare(action),
          ),
        );
      }
      li.appendChild(row);
    }
    list.appendChild(li);
  }
  alertCard.appendChild(list);
  return alertCard;
}

function renderFleetRoot(ctx, peerState) {
  const { dashboard, sides, state, api, onInspect, remoteControl } = ctx;
  const at = new Date(dashboard.capturedAt).getTime();
  const root = el("div", "view-fleet");

  root.appendChild(buildFleetHeader());
  root.appendChild(renderFleetRail({ dashboard, sides, state, api, onInspect }));

  const manageGrid = el("div", "fleet-manage-grid");
  manageGrid.appendChild(
    buildThisMachineCard({
      config: peerState.config,
      dashboard,
      api,
      onConfigChanged: peerState.reloadConfig,
      bundlePreviewOpen: peerState.bundlePreviewOpen,
      onToggleBundlePreview: peerState.setBundlePreviewOpen,
    }),
  );
  manageGrid.appendChild(
    buildPairedMachinesCard({
      config: peerState.config,
      dashboard,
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
  const autoRotCard = buildAutoRotationCard(dashboard.apiKeyAutoRotation);
  if (autoRotCard) {
    healthGrid.appendChild(autoRotCard);
  }
  root.appendChild(healthGrid);

  const alertsCard = buildFleetAlertsCard(dashboard, api);
  if (alertsCard) {
    root.appendChild(alertsCard);
  }

  if (dashboard.warnings?.length) {
    const warnCard = el("section", "surface-card");
    warnCard.appendChild(el("h2", "card-title", `Notices \u00b7 ${dashboard.warnings.length}`));
    const ul = el("ul", "notice-list");
    for (const warning of dashboard.warnings) {
      ul.appendChild(el("li", "notice-row warn", unbroken(localStamps(warning))));
    }
    warnCard.appendChild(ul);
    root.appendChild(warnCard);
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
  let loaded = false;
  let loading = false;
  let reloadQueued = false;
  let nextRetryAt = 0;
  let bundlePreviewOpen = false;
  let lastRerender = null;
  let lastApi = null;
  const testResults = {};

  function reloadConfig() {
    if (!lastApi || typeof lastApi.send !== "function") {
      return;
    }
    if (loading) {
      reloadQueued = true;
      return;
    }
    loading = true;
    reloadQueued = false;
    let succeeded = false;
    void fetchFleetConfig(lastApi)
      .then((res) => {
        if (res?.ok && res.body) {
          config = res.body;
          loaded = true;
          nextRetryAt = 0;
          succeeded = true;
        }
      })
      .catch(() => null)
      .finally(() => {
        loading = false;
        if (!succeeded) {
          nextRetryAt = Date.now() + CONFIG_RETRY_COOLDOWN_MS;
        }
        if (reloadQueued) {
          reloadQueued = false;
          reloadConfig();
          return;
        }
        lastRerender?.();
      });
  }

  function render(ctx) {
    lastApi = ctx.api;
    lastRerender = ctx.onRerender;
    const canAutoLoad = !loaded && !loading && Date.now() >= nextRetryAt;
    if (canAutoLoad && typeof ctx.api?.send === "function") {
      reloadConfig();
    }
    return renderFleetRoot(ctx, {
      config,
      bundlePreviewOpen,
      testResults,
      reloadConfig,
      setBundlePreviewOpen(next) {
        bundlePreviewOpen = Boolean(next);
        lastRerender?.();
      },
      setTestResult(machine, outcome) {
        testResults[machine] = outcome;
        lastRerender?.();
      },
    });
  }

  return { render, reloadConfig };
}

export function renderFleetView(ctx) {
  return renderFleetRoot(ctx, {
    config: null,
    bundlePreviewOpen: false,
    testResults: {},
    reloadConfig: () => {},
    setBundlePreviewOpen: () => {},
    setTestResult: () => {},
  });
}
