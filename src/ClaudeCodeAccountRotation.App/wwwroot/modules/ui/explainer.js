import { el } from "../dom.js";

const DEFAULT_ROTATE_THRESHOLD = 95;
const DEFAULT_BURN_WINDOW_HOURS = 36;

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
  pop.setAttribute("popover", "auto");
  pop.setAttribute("role", "note");
  pop.setAttribute("aria-label", heading);
  if (topic) {
    pop.dataset.explainerTopic = String(topic);
    pop.dataset.testid = `explainer-popover-${topic}`;
  }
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

export function buildThresholdsExplainer(policy, options = {}) {
  const rotateThreshold = policy?.rotateThresholdPercent ?? DEFAULT_ROTATE_THRESHOLD;
  const burnWindow = policy?.burnNowWindowHours ?? DEFAULT_BURN_WINDOW_HOURS;
  return createExplainerButton({
    id: options.id || "explainer-thresholds",
    topic: "thresholds",
    title: "How thresholds work",
    lines: [
      "5-hour alerts: 50% warn / 75% crit",
      "7-day alerts: 70% warn / 90% crit",
      `CI auto-rotate: ${rotateThreshold}%`,
      `Burn now: unused >=25% within ${burnWindow}h or >=30pp behind weekly pace`,
    ],
    linkLabel: options.linkLabel,
    onLink: options.onLink,
  });
}

export function buildMatrixLegendExplainer(options = {}) {
  return createExplainerButton({
    id: options.id || "explainer-matrix-legend",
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
    id: options.id || "explainer-assign-guard",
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
    id: options.id || "explainer-shared-profile",
    topic: "shared-profile",
    title: "Shared browser profile",
    lines: [
      "Chromium browsers (Chrome, Edge, Brave) keep one claude.ai session cookie per profile directory.",
      "Sharing one profile across two accounts can cross-link OAuth sign-ins or log out the other account.",
      "Create a dedicated non-synced Chrome or Edge profile (Profile menu -> Add -> Continue without an account), then click Reload profiles in Edit roster settings.",
    ],
  });
}
