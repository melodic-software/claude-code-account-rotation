import { el, restoreFocus } from "../dom.js";

const DEFAULT_ROTATE_THRESHOLD = 95;
const DEFAULT_BURN_WINDOW_HOURS = 36;
const DEFAULT_SESSION_WARN = 50;
const DEFAULT_SESSION_CRIT = 75;
const DEFAULT_WEEKLY_WARN = 70;
const DEFAULT_WEEKLY_CRIT = 90;

let explainerSeq = 0;

function resolveExplainerId(id, topic) {
  if (id) {
    return String(id);
  }
  explainerSeq += 1;
  const stem = topic ? String(topic).replace(/[^a-z0-9_-]/gi, "-") : "topic";
  return `explainer-${stem}-${explainerSeq}`;
}

export function createExplainerButton(options) {
  const { id, topic, title, lines, linkLabel, onLink } = options || {};
  const popId = resolveExplainerId(id, topic);
  const heading = String(title || "More information");

  const wrap = el("span", "explainer-wrap");
  const trigger = el("button", "explainer-trigger");
  trigger.type = "button";
  trigger.setAttribute("popovertarget", popId);
  trigger.setAttribute("aria-expanded", "false");
  trigger.setAttribute("aria-label", heading);
  trigger.title = heading;
  if (topic) {
    trigger.dataset.explainerTopic = String(topic);
    trigger.dataset.testid = `explainer-trigger-${topic}`;
  }
  const glyph = el("span", null, "?");
  glyph.setAttribute("aria-hidden", "true");
  trigger.appendChild(glyph);
  trigger.addEventListener("click", (event) => {
    event.stopPropagation();
  });

  const pop = el("div", "explainer-popover");
  pop.id = popId;
  pop.tabIndex = -1;
  pop.setAttribute("popover", "auto");
  pop.setAttribute("role", "note");
  pop.setAttribute("aria-label", heading);
  if (topic) {
    pop.dataset.explainerTopic = String(topic);
    pop.dataset.testid = `explainer-popover-${topic}`;
  }
  pop.addEventListener("toggle", (event) => {
    const isOpen = event?.newState === "open";
    trigger.setAttribute("aria-expanded", String(isOpen));
    if (isOpen) {
      restoreFocus(pop);
    } else if (pop.contains?.(document.activeElement) || document.activeElement === pop) {
      restoreFocus(trigger);
    }
  });
  pop.appendChild(el("p", "explainer-title", heading));

  const items = Array.isArray(lines) ? lines.filter(Boolean) : [];
  if (items.length) {
    const list = el("ul", "explainer-list");
    for (const line of items) {
      list.appendChild(el("li", null, String(line)));
    }
    pop.appendChild(list);
  }

  if (linkLabel && typeof onLink === "function") {
    const linkBtn = el("button", "btn quiet sm explainer-link", String(linkLabel));
    linkBtn.type = "button";
    linkBtn.addEventListener("click", (event) => {
      event.stopPropagation();
      pop.hidePopover?.();
      onLink();
    });
    pop.appendChild(linkBtn);
  }

  wrap.appendChild(trigger);
  wrap.appendChild(pop);
  return wrap;
}

function readAlertPair(thresholds, fallbackWarn, fallbackCrit) {
  if (Array.isArray(thresholds) && thresholds.length >= 2) {
    const warn = Number(thresholds[0]);
    const crit = Number(thresholds[thresholds.length - 1]);
    if (Number.isFinite(warn) && Number.isFinite(crit)) {
      return [Math.round(warn), Math.round(crit)];
    }
  }
  return [fallbackWarn, fallbackCrit];
}

export function buildThresholdsExplainer(policy, options = {}) {
  const rotateThreshold = policy?.rotateThresholdPercent ?? DEFAULT_ROTATE_THRESHOLD;
  const burnWindow = policy?.burnNowWindowHours ?? DEFAULT_BURN_WINDOW_HOURS;
  const rawThresholds = options.alertThresholds ?? options.dashboard?.alertThresholds;
  const [sessionWarn, sessionCrit] = readAlertPair(
    rawThresholds?.session ?? rawThresholds?.fiveHour,
    DEFAULT_SESSION_WARN,
    DEFAULT_SESSION_CRIT,
  );
  const [weeklyWarn, weeklyCrit] = readAlertPair(
    Array.isArray(rawThresholds)
      ? rawThresholds
      : (rawThresholds?.weekly ?? rawThresholds?.sevenDay),
    DEFAULT_WEEKLY_WARN,
    DEFAULT_WEEKLY_CRIT,
  );
  return createExplainerButton({
    id: options.id,
    topic: "thresholds",
    title: "How thresholds work",
    lines: [
      `5-hour alerts: ${sessionWarn}% warn / ${sessionCrit}% crit`,
      `7-day alerts: ${weeklyWarn}% warn / ${weeklyCrit}% crit`,
      `CI auto-rotate: ${rotateThreshold}%`,
      `Burn now: at least 25% unused within ${burnWindow}h, or 30% behind weekly pace`,
    ],
    linkLabel: options.linkLabel,
    onLink: options.onLink,
  });
}

export function buildMatrixLegendExplainer(options = {}) {
  return createExplainerButton({
    id: options.id,
    topic: "matrix-legend",
    title: "Switch matrix legend",
    lines: [
      "\u2713 Active: account is currently live on that side.",
      "\u2199 Peer handoff: pulls a parked token family from another machine before switching.",
      "+ Add token family: sign in again to add a concurrent session family.",
      "Click an active secondary or remote side to release it back to the parked store.",
    ],
  });
}

export function buildAssignGuardExplainer(options = {}) {
  return createExplainerButton({
    id: options.id,
    topic: "assign-guard",
    title: "Avoid live holders",
    lines: [
      "Manual Assign roles guard: warns and skips accounts currently active on a local or remote side during Smart fill and manual Smart rotate CI.",
      "You can still pick any live account explicitly in a row if you want to override it.",
      "Unattended background CI auto-rotation is configured separately in Theme & policy studio.",
    ],
    linkLabel: options.linkLabel,
    onLink: options.onLink,
  });
}

export function buildSharedProfileExplainer(options = {}) {
  return createExplainerButton({
    id: options.id,
    topic: "shared-profile",
    title: "Shared browser profile",
    lines: [
      "Chromium browsers (Chrome, Edge, Brave) keep one claude.ai session cookie per profile directory.",
      "Sharing one profile across two accounts can cross-link OAuth sign-ins or log out the other account.",
      "Create a dedicated non-synced Chrome or Edge profile (Profile menu \u2192 Add \u2192 Continue without an account), then click Reload profiles in Edit roster settings.",
    ],
  });
}
