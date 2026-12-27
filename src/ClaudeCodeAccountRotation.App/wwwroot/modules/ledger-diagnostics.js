import { actionButton, el } from "./dom.js";
import { accountDiagnostic, ago, MS_PER_SECOND, usageAge } from "./domain.js";
import { accountHolders, formatHolderLabel } from "./fleet-domain.js";
import { buildSmartRotatePayload } from "./ui/usage-alerts.js";

export function buildLedgerCell(className) {
  const cell = el("div", className);
  cell.setAttribute("role", "cell");
  return cell;
}

function buildDiagLockBtn(opts) {
  const btn = el("button", opts.cls);
  btn.type = "button";
  btn.dataset.actionKey = opts.actionKey;
  btn.disabled = opts.busy || opts.locked;
  if (opts.locked) {
    btn.setAttribute("data-base-disabled", "true");
  }
  if (opts.title) {
    btn.title = opts.title;
  }
  if (opts.busy) {
    btn.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    btn.appendChild(spin);
  }
  btn.appendChild(el("span", null, opts.label));
  btn.addEventListener("click", (event) => {
    event.stopPropagation();
    opts.onClick();
  });
  return btn;
}

function buildDiagActions({ account, dashboard, at, api, onInspect }) {
  const actCol = el("div", "diag-actions");
  const refreshKey = `refresh:${account.email}`;
  const refreshLocked = Boolean(
    dashboard.refresh?.inProgress ||
      (dashboard.refresh?.lockedUntil && Date.parse(dashboard.refresh.lockedUntil) > at),
  );
  actCol.appendChild(
    buildDiagLockBtn({
      cls: "btn primary sm",
      actionKey: refreshKey,
      busy: Boolean(api?.isActionInFlight?.(refreshKey)),
      locked: refreshLocked,
      title: refreshLocked
        ? "Refresh already running or cooling down"
        : "Refresh usage for this account",
      label: "Refresh usage",
      onClick: () => api?.refreshAccount?.(account.email),
    }),
  );
  if ((account.roster?.ciRoles || []).length > 0 && typeof api?.smartRotateCi === "function") {
    const rotateKey = `ci:smart-rotate:${account.email}`;
    const roles = account.roster.ciRoles
      .map((role) => role.prefix || role.name || role.tokenSecret)
      .filter(Boolean);
    actCol.appendChild(
      buildDiagLockBtn({
        cls: "btn secondary sm",
        actionKey: rotateKey,
        busy: Boolean(api.isActionInFlight?.(rotateKey)),
        locked: false,
        label: "Rotate CI roles",
        onClick: () => void api.smartRotateCi(buildSmartRotatePayload(account.email, roles)),
      }),
    );
  }
  actCol.appendChild(
    actionButton("Open inspector", "btn quiet sm", (event) => {
      event.stopPropagation();
      onInspect?.(account.email);
    }),
  );
  return actCol;
}

export function buildDiagnosticPane(options) {
  const { account, dashboard, at, diagId, colSpan } = options;
  const diag = accountDiagnostic(account, dashboard, at);
  const holders = accountHolders(account, dashboard);
  const age = usageAge(account, at);
  const pane = el("div", "ledger-diag-pane");
  pane.id = diagId;
  pane.setAttribute("role", "row");

  const grid = buildLedgerCell("diag-grid");
  grid.setAttribute("aria-colspan", String(colSpan));

  const statusCol = el("div");
  statusCol.appendChild(el("div", "diag-label", "Diagnostic status"));
  statusCol.appendChild(el("div", "diag-title", diag ? diag.label : "Healthy, usage up to date"));
  const capturedAt =
    age === null
      ? null
      : account.usage?.capturedAt || new Date(at - age * MS_PER_SECOND).toISOString();
  const healthyDetail =
    capturedAt === null
      ? "No usage snapshot captured yet."
      : `Last usage read ${ago(capturedAt, at)}.`;
  const diagHintEl = el("div", "diag-hint", diag ? diag.hint : healthyDetail);
  if (!diag && capturedAt) {
    diagHintEl.dataset.liveAgo = capturedAt;
    diagHintEl.dataset.liveAgoPrefix = "Last usage read ";
    diagHintEl.dataset.liveAgoSuffix = ".";
  }
  statusCol.appendChild(diagHintEl);
  grid.appendChild(statusCol);

  const techCol = el("div");
  techCol.appendChild(el("div", "diag-label", "Technical code & holder"));
  const holderSummary = holders.length
    ? holders.map(formatHolderLabel).join(", ")
    : account.hasCredentials
      ? "Parked locally"
      : "No local credentials";
  techCol.appendChild(el("div", "diag-code", `${diag ? diag.code : "ok"} \u00b7 ${holderSummary}`));
  const ciSummaryText = account.roster?.ciTokenStoredOn
    ? `CI token stored (${account.roster.ciTokenStoredOn})`
    : "No CI token stored on this machine";
  techCol.appendChild(el("div", "diag-hint", ciSummaryText));
  grid.appendChild(techCol);

  grid.appendChild(buildDiagActions(options));
  pane.appendChild(grid);
  return pane;
}
