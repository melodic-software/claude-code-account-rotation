import { actionButton, el, labeled, restoreFocus } from "./dom-core.js";
import {
  ago,
  barWidth,
  elapsedWeekPercent,
  extraUsageStatus,
  formatStaleAge,
  MS_PER_SECOND,
  meterTone,
  percentText,
  reading,
  resetLine,
  unbroken,
} from "./domain.js";
import { icon } from "./icons.js";
import { limitStopGate } from "./roles.js";

export {
  actionButton,
  appendTextWithCode,
  el,
  labeled,
  restoreFocus,
  wrappableEmail,
} from "./dom-core.js";
export { confirmAction, pushToast } from "./dom-dialogs.js";
export {
  captureFocusState,
  captureScrollState,
  restoreFocusState,
  restoreScrollState,
  syncAppShellInert,
  syncMatrixScrollHints,
  trapDrawerTab,
} from "./dom-focus-scroll.js";

export function iconTextButton(label, iconName, className, onClick) {
  const button = el("button", className);
  button.type = "button";
  button.appendChild(icon(iconName, { size: 14 }));
  button.appendChild(el("span", null, label));
  button.addEventListener("click", onClick);
  return button;
}

export function appendFilterChips(container, choices, current, onPick) {
  for (const [value, label] of choices) {
    const active = current === value;
    const chip = actionButton(label, `filter-chip${active ? " active" : ""}`, () => onPick(value));
    chip.setAttribute("aria-pressed", String(active));
    container.appendChild(chip);
  }
  return container;
}

export function buildMeterBar(limit, at, options) {
  const { className = "bar", ticks = [], showPaceTick, note = null } = options;
  const track = el("div", className);
  const pace =
    showPaceTick && limit.kind === "weekly_all" ? elapsedWeekPercent(limit.resetsAt, at) : null;
  const summary = [
    `${limit.label}: ${reading(limit)}`,
    resetLine(limit, at),
    pace === null ? null : `elapsed week pace ${percentText(pace)}`,
    note,
  ]
    .filter(Boolean)
    .join(" \u00b7 ");
  track.title = summary;
  track.setAttribute("role", "meter");
  track.setAttribute("aria-label", summary);
  track.setAttribute("aria-valuemin", "0");
  track.setAttribute("aria-valuemax", "100");
  if (limit.known && !limit.windowReset && limit.percent !== null) {
    track.setAttribute("aria-valuenow", String(Math.round(limit.percent)));
  }
  const width = barWidth(limit);
  const fill = el("i", meterTone(limit));
  fill.style.width = `${width}%`;
  if (width > 0) {
    fill.dataset.nonzero = "";
  }
  track.appendChild(fill);
  if (pace !== null) {
    const marker = el("b", "pace-tick");
    marker.style.left = `${pace}%`;
    track.appendChild(marker);
  }
  for (const percent of ticks) {
    const tick = el("b", "tick");
    tick.style.left = `${percent}%`;
    track.appendChild(tick);
  }
  return track;
}

export function addOption(select, value, label) {
  const option = el("option", null, label);
  option.value = value;
  select.appendChild(option);
}

export function appendFact(list, term, text, className) {
  list.appendChild(el("dt", null, term));
  return list.appendChild(el("dd", className, text));
}

function indexOfProfile(profileCatalog, browser, directory) {
  return profileCatalog.findIndex(
    (found) => found.browser === browser && found.directory === directory,
  );
}

export function profileCardLabel(profileCatalog, browser, directory) {
  const index = indexOfProfile(profileCatalog, browser, directory);
  return index >= 0 ? `${profileCatalog[index].name} (${directory})` : directory;
}

export function costQuestions(form, account) {
  const box = el("div", "cost-gate");
  box.appendChild(el("span", "cost-gate-title", "Billing safety check (API key)"));
  const autoBox = el("input");
  autoBox.type = "checkbox";
  autoBox.checked = Boolean(account?.roster?.costSettingsConfirmedOn);
  labeled(box, "Auto-reload is off in Console Billing", autoBox);
  const confirmedOn = account?.roster?.costSettingsConfirmedOn;
  if (confirmedOn) {
    box.appendChild(el("p", "cost-gate-meta", `Last confirmed off on ${confirmedOn}`));
  }
  const extra = extraUsageStatus(account);
  /** @type {any} */
  let extraBox = null;
  if (extra.state === "off") {
    box.appendChild(el("p", "cost-gate-status ok", extra.text));
  } else if (extra.state === "on") {
    box.appendChild(el("p", "cost-gate-status crit", extra.text));
  } else {
    extraBox = el("input");
    extraBox.type = "checkbox";
    extraBox.checked = false;
    labeled(box, extra.text, extraBox);
  }
  form.appendChild(box);
  return {
    container: box,
    blocked: extra.state === "on",
    read() {
      return {
        autoReload: autoBox.checked ? "off" : "on",
        extraUsage: extraBox ? (extraBox.checked ? "off" : "") : extra.state,
      };
    },
  };
}

export function checkLimitStops(options) {
  const { sources, accounts, host, anchor, onProceed } = options;
  const existing = host.querySelector(".limit-stops");
  if (existing) {
    existing.remove();
  }
  if (!sources.length) {
    onProceed();
    return Promise.resolve();
  }
  const ask = (notice) =>
    new Promise((resolve) => {
      const box = el("div", "limit-stops");
      box.setAttribute("role", "alert");
      box.tabIndex = -1;
      for (const line of notice) {
        box.appendChild(el("p", `say ${line.kind}`, line.text));
      }
      const close = (answer) => {
        box.remove();
        resolve(answer);
      };
      const actions = el("div", "form-actions");
      const proceedBtn = actionButton("Move anyway", "btn primary sm", () => close(true));
      actions.appendChild(proceedBtn);
      actions.appendChild(actionButton("Cancel", "btn quiet sm", () => close(false)));
      box.appendChild(actions);
      host.insertBefore(box, anchor || null);
      if (box.scrollIntoView) {
        box.scrollIntoView({ block: "nearest" });
      }
      restoreFocus(proceedBtn);
    });
  return limitStopGate(sources, accounts, ask).then((proceed) => {
    if (proceed) {
      onProceed();
    }
  });
}

function readDisclosureKey(node) {
  return node?.dataset?.disclosureKey || node?.getAttribute?.("data-disclosure-key") || "";
}

export function safeStorage() {
  try {
    return window.localStorage;
  } catch {
    return null;
  }
}

export function readTabFromHash(tabIds) {
  const hash = String(window.location?.hash || "").replace(/^#/, "");
  if (!hash || hash.startsWith("t=")) {
    return null;
  }
  return tabIds.includes(hash) ? hash : null;
}

export function syncTabHash(tab) {
  if (!window.location || typeof window.history?.replaceState !== "function") {
    return;
  }
  const current = String(window.location.hash || "");
  if (current.startsWith("#t=")) {
    return;
  }
  const target = `#${tab}`;
  if (current !== target) {
    window.history.replaceState(
      null,
      "",
      `${window.location.pathname}${window.location.search}${target}`,
    );
  }
}

export function isEditableControl(element) {
  if (!element) {
    return false;
  }
  return (
    element.tagName === "INPUT" ||
    element.tagName === "TEXTAREA" ||
    element.tagName === "SELECT" ||
    Boolean(element.isContentEditable)
  );
}

function readLiveAgoAttr(node, dataKey, attrName) {
  if (node?.dataset && Object.hasOwn(node.dataset, dataKey)) {
    return String(node.dataset[dataKey] ?? "");
  }
  return String(node?.getAttribute?.(attrName) ?? "");
}

export function refreshLiveAgoNodes(root = document, now = Date.now()) {
  if (!root || typeof root.querySelectorAll !== "function") {
    return 0;
  }
  let updated = 0;
  /** @type {NodeListOf<HTMLElement>} */
  const nodes = root.querySelectorAll("[data-live-ago]");
  for (const node of nodes) {
    const iso = readLiveAgoAttr(node, "liveAgo", "data-live-ago");
    const parsed = Date.parse(iso);
    if (!iso || Number.isNaN(parsed)) {
      continue;
    }
    const mode = readLiveAgoAttr(node, "liveAgoMode", "data-live-ago-mode");
    const prefix = readLiveAgoAttr(node, "liveAgoPrefix", "data-live-ago-prefix");
    const suffix = readLiveAgoAttr(node, "liveAgoSuffix", "data-live-ago-suffix");
    const ageText =
      mode === "stale"
        ? formatStaleAge(Math.max(0, Math.round((now - parsed) / MS_PER_SECOND)))
        : ago(iso, now);
    node.textContent = unbroken(`${prefix}${ageText}${suffix}`);
    if (mode === "stale") {
      node.title = `Last usage read ${ago(iso, now)}`;
    }
    updated += 1;
  }
  return updated;
}

const VERTICAL_SIDEBAR_MIN_HEIGHT = 180;

export function observeStickyNavHeight(navHost) {
  const setStickyVar = (shell, value) => {
    shell?.style?.setProperty?.("--sticky-nav-h", value);
    document.documentElement?.style?.setProperty?.("--sticky-nav-h", value);
  };
  const sync = () => {
    if (!navHost) {
      return;
    }
    const shell = navHost.closest?.("#app-shell") || document.getElementById?.("app-shell");
    const rect = navHost.getBoundingClientRect?.();
    const height = Math.round(rect?.height || navHost.offsetHeight || 0);
    const width = Math.round(rect?.width || navHost.offsetWidth || 0);
    const isVerticalSidebar =
      shell?.dataset?.shell === "sidebar" &&
      (height > VERTICAL_SIDEBAR_MIN_HEIGHT || (width > 0 && height > width));
    if (isVerticalSidebar) {
      setStickyVar(shell, "0px");
      return;
    }
    if (height > 0) {
      setStickyVar(shell, `${height}px`);
    }
  };
  /** @type {any} */
  let resizeObserver = null;
  /** @type {any} */
  let shellObserver = null;
  const shell = navHost?.closest?.("#app-shell") || document.getElementById?.("app-shell");
  if (typeof globalThis.ResizeObserver === "function" && navHost) {
    resizeObserver = new globalThis.ResizeObserver(sync);
    resizeObserver.observe(navHost);
  }
  if (typeof globalThis.MutationObserver === "function" && shell) {
    shellObserver = new globalThis.MutationObserver(sync);
    shellObserver.observe(shell, {
      attributes: true,
      attributeFilter: ["data-shell"],
    });
  }
  sync();
  return {
    sync,
    disconnect: () => {
      resizeObserver?.disconnect?.();
      shellObserver?.disconnect?.();
    },
  };
}

export function keepOpenDisclosures(container) {
  if (!container) {
    return () => {};
  }
  const keyed = () => [...(container.querySelectorAll?.("details[data-disclosure-key]") || [])];
  const open = new Set(
    keyed()
      .filter((node) => node.open)
      .map(readDisclosureKey),
  );
  return () => {
    for (const node of keyed()) {
      if (open.has(readDisclosureKey(node))) {
        node.open = true;
      }
    }
  };
}
