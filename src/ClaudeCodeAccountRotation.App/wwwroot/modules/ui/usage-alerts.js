import { confirmAction, el } from "../dom.js";
import { pluralize } from "../domain.js";
import { icon } from "../icons.js";
import { alertLines, alertRole, bestSpareActions, refused, roleTitle } from "../roles.js";
import { usageAlertKey } from "./change-tracker.js";

const DEFAULT_ROTATE_THRESHOLD = 95;
const MAX_INLINE_ALERT_ROLES = 2;
const DEFAULT_WEEKLY_THRESHOLDS = [70, 90];
const DEFAULT_SESSION_THRESHOLDS = [50, 75];

function formatThresholdPair(pair, fallback) {
  if (Array.isArray(pair) && pair.length >= 2) {
    return `${Math.round(Number(pair[0]))}%/${Math.round(Number(pair[pair.length - 1]))}%`;
  }
  return `${fallback[0]}%/${fallback[1]}%`;
}

export function buildSmartRotateConfirmBody(options) {
  const { count, targetAccount, policy, dashboard } = options || {};
  const threshold = policy?.rotateThresholdPercent ?? DEFAULT_ROTATE_THRESHOLD;
  const raw = dashboard?.alertThresholds;
  const weekly = formatThresholdPair(
    Array.isArray(raw) ? raw : (raw?.weekly ?? raw?.sevenDay),
    DEFAULT_WEEKLY_THRESHOLDS,
  );
  const session = formatThresholdPair(raw?.session ?? raw?.fiveHour, DEFAULT_SESSION_THRESHOLDS);
  return `No CI role is at or above the ${threshold}% auto-rotate threshold yet (alerts warn earlier at ${weekly} 7-day and ${session} 5-hour). Force-rotate ${pluralize(count, "CI role")} now onto ${targetAccount}?`;
}

export function buildSmartRotatePayload(alertEmail, alertRoles, extra = {}) {
  const cleanedRoles = Array.isArray(alertRoles) ? alertRoles.filter(Boolean) : [];
  if (!alertEmail) {
    return { ...extra };
  }
  return cleanedRoles.length > 0
    ? {
        sourceAccount: alertEmail,
        expectedCurrentAccount: alertEmail,
        roles: cleanedRoles,
        ...extra,
      }
    : {
        sourceAccount: alertEmail,
        expectedCurrentAccount: alertEmail,
        ...extra,
      };
}

export async function previewAndSmartRotateCi(options) {
  const { api, baseBody = {}, policy } = options || {};
  if (!api) {
    return;
  }
  if (typeof api.send !== "function") {
    await api.smartRotateCi?.(baseBody);
    return;
  }
  const preview = await api.send("/api/ci/smart-rotate", "POST", { ...baseBody, dryRun: true });
  if (!preview?.ok || Number(preview.body?.rotatedCount || 0) > 0) {
    await api.smartRotateCi?.(baseBody);
    return;
  }
  const forced = await api.send("/api/ci/smart-rotate", "POST", {
    ...baseBody,
    force: true,
    dryRun: true,
  });
  if (!forced?.ok) {
    api.showToast?.(refused(forced?.body), "error");
    return;
  }
  const count = Number(forced.body?.rotatedCount || 0);
  const targetAccount = forced.body?.targetAccount;
  if (!count || !targetAccount) {
    api.showToast?.(
      forced.body?.message ||
        "No CI roles are eligible to rotate right now. Check Assign roles or refresh usage to verify current limits.",
      "warn",
    );
    return;
  }
  const ask = api.confirm || confirmAction;
  const confirmed = await ask({
    title: "Rotate CI roles now?",
    body: buildSmartRotateConfirmBody({
      count,
      targetAccount,
      policy,
      dashboard: options?.dashboard,
    }),
    confirmLabel: "Rotate CI roles",
    tone: "primary",
  });
  if (confirmed) {
    await api.smartRotateCi?.({ ...baseBody, force: true, targetAccount });
  }
}

function buildBusyAlertButton(options) {
  const { cls, actionKey, label, api, onClick, testId } = options;
  const busy = Boolean(
    api?.isActionInFlight?.(actionKey) || api?.isActionInFlight?.(`${actionKey}:preview`),
  );
  const btn = el("button", cls);
  btn.type = "button";
  btn.dataset.actionKey = actionKey;
  if (testId) {
    btn.dataset.testid = testId;
  }
  btn.disabled = busy;
  if (busy) {
    btn.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    btn.appendChild(spin);
  }
  btn.appendChild(document.createTextNode(label));
  btn.addEventListener("click", () => {
    if (!btn.disabled) {
      onClick();
    }
  });
  return btn;
}

function maxAlertPercentForAccount(dashboard, alertEmail) {
  if (!alertEmail) {
    return null;
  }
  const matches = (dashboard?.alerts || []).filter((item) => item.account === alertEmail);
  if (!matches.length) {
    return null;
  }
  return matches.reduce((worst, item) => Math.max(worst, Number(item.percent || 0)), 0);
}

function buildAlertSmartRotateButton(alert, dashboard, api, policy) {
  if (typeof api?.smartRotateCi !== "function") {
    return null;
  }
  const alertEmail = alert.account || dashboard?.alerts?.[alert.first]?.account || null;
  const alertAccount = alertEmail
    ? (dashboard?.accounts || []).find((candidate) => candidate.email === alertEmail)
    : null;
  const alertRoles = (alertAccount?.roster?.ciRoles || [])
    .map((role) => role.prefix || role.name || role.tokenSecret)
    .filter(Boolean);
  const smartKey = alertEmail ? `ci:smart-rotate:${alertEmail}` : "ci:smart-rotate";
  const threshold = policy?.rotateThresholdPercent ?? DEFAULT_ROTATE_THRESHOLD;
  const maxPct = maxAlertPercentForAccount(dashboard, alertEmail);
  const needsPreviewConfirm =
    typeof api.send === "function" && maxPct !== null && maxPct < threshold;

  return buildBusyAlertButton({
    cls: "btn primary sm",
    actionKey: smartKey,
    label: "Smart rotate CI",
    api,
    testId: "smart-rotate-btn",
    onClick: () => {
      if (needsPreviewConfirm) {
        const previewBody = buildSmartRotatePayload(alertEmail, alertRoles);
        const work = () =>
          previewAndSmartRotateCi({ api, baseBody: previewBody, policy, dashboard });
        if (typeof api.runAction === "function") {
          void api.runAction(`${smartKey}:preview`, work);
        } else {
          void work();
        }
        return;
      }
      const directPayload = buildSmartRotatePayload(alertEmail, alertRoles, { force: true });
      void api.smartRotateCi(directPayload);
    },
  });
}

function buildMoveRoleButton(action, api) {
  const actionKey = `assign-spare:${action.spare}:${action.body?.role?.tokenSecret || action.label || ""}`;
  const btn = buildBusyAlertButton({
    cls: "btn secondary sm",
    actionKey,
    label: `Move ${roleTitle(alertRole(action.label))}`,
    api,
    onClick: () => api.assignToBestSpare(action),
  });
  btn.title = action.label;
  btn.setAttribute("aria-label", action.label);
  return btn;
}

function buildAlertRowItem(options) {
  const { alert, spareActions, dashboard, api, policy, isCard } = options;
  const alertEmail = alert.account || dashboard?.alerts?.[alert.first]?.account || alert.first;
  const item = el("li", `${isCard ? "notice-row" : "alert-item"} ${alert.kind}`);
  item.dataset.alertKey = usageAlertKey(alertEmail, alert.kind);
  item.dataset.testid = "usage-alert-row";

  const main = el("div", "alert-item-main");
  const displayText = alert.text.replace(/(\d)-(day|hour)/g, "$1\u2011$2");
  const text = el("p", isCard ? `say ${alert.kind}` : "alert-text", displayText);
  text.title = `${alert.title}\n${alert.text}`;
  main.appendChild(text);

  const actions = spareActions[alert.first] || [];
  const primaryActions = el("div", "alert-roles");
  const smartBtn = buildAlertSmartRotateButton(alert, dashboard, api, policy);
  if (smartBtn) {
    primaryActions.appendChild(smartBtn);
  }
  if (actions.length <= MAX_INLINE_ALERT_ROLES) {
    for (const action of actions) {
      primaryActions.appendChild(buildMoveRoleButton(action, api));
    }
  }
  if (primaryActions.children.length) {
    main.appendChild(primaryActions);
  }
  item.appendChild(main);

  if (actions.length > MAX_INLINE_ALERT_ROLES) {
    const details = el("details", "alert-individual-roles");
    details.dataset.disclosureKey = `alert-roles:${alertEmail}:${alert.kind}`;
    details.appendChild(el("summary", null, `Move individual roles (${actions.length})`));
    const roleBtns = el("div", "alert-roles");
    for (const action of actions) {
      roleBtns.appendChild(buildMoveRoleButton(action, api));
    }
    details.appendChild(roleBtns);
    item.appendChild(details);
  }
  return item;
}

export function buildUsageAlertsSection(options) {
  const { variant = "ribbon", dashboard, api, policy } = options || {};
  const alerts = alertLines(dashboard?.alerts, dashboard?.accounts);
  if (!alerts.length) {
    return null;
  }
  const spareActions = bestSpareActions(dashboard?.alerts, dashboard?.accounts);
  const isCard = variant === "card";
  const titleText = `Usage alerts \u00b7 ${alerts.length}`;

  const section = el("section", isCard ? "surface-card" : "alerts-ribbon");
  section.setAttribute("aria-label", "Usage alerts");
  if (isCard) {
    section.appendChild(el("h2", "card-title", titleText));
  } else {
    const head = el("div", "ribbon-head");
    head.appendChild(icon("alertTriangle", { size: 14, className: "glyph warn" }));
    head.appendChild(el("h2", "ribbon-title", titleText));
    section.appendChild(head);
  }

  const list = el("ul", isCard ? "notice-list" : "ribbon-list");
  list.dataset.scrollKey = isCard ? "fleet-alerts-list" : "burn-alerts-list";
  for (const alert of alerts) {
    list.appendChild(
      buildAlertRowItem({
        alert,
        spareActions,
        dashboard,
        api,
        policy,
        isCard,
      }),
    );
  }
  section.appendChild(list);
  return section;
}
