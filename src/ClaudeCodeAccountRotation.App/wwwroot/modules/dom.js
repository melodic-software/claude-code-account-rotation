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

const TOAST_LONG_MS = 8000;
const TOAST_DEFAULT_MS = 6000;

export function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) {
    node.className = className;
  }
  if (text !== undefined) {
    node.textContent = text;
  }
  return node;
}

export function wrappableEmail(address) {
  const node = el("span");
  String(address)
    .split(/(?<=[@.])/)
    .forEach((part, index) => {
      if (index) {
        node.appendChild(el("wbr"));
      }
      node.appendChild(document.createTextNode(part));
    });
  return node;
}

export function labeled(container, text, field) {
  if (field?.type === "checkbox") {
    const row = el("label", "check-row");
    row.appendChild(field);
    row.appendChild(el("span", null, text));
    container.appendChild(row);
    return row;
  }
  const row = el("label", "field");
  row.appendChild(el("span", null, text));
  row.appendChild(field);
  container.appendChild(row);
  return row;
}

export function appendTextWithCode(parent, text, phrases) {
  const list = (phrases || []).filter(Boolean);
  if (!list.length) {
    parent.appendChild(document.createTextNode(text));
    return;
  }
  const escaped = list.map((item) => item.replace(/[.*+?^${}()|[\]\\]/g, "\\$&"));
  const pattern = new RegExp(`(${escaped.join("|")})`, "g");
  const parts = String(text).split(pattern);
  for (const part of parts) {
    if (!part) {
      continue;
    }
    if (list.includes(part)) {
      parent.appendChild(el("code", null, part));
    } else {
      parent.appendChild(document.createTextNode(part));
    }
  }
}

let confirmSeq = 0;

export function restoreFocus(opener) {
  if (!opener || typeof opener.focus !== "function") {
    return;
  }
  try {
    opener.focus({ preventScroll: true });
  } catch {
    opener.focus();
  }
}

function buildConfirmDialog(dialog, { title, body, confirmLabel, cancelLabel, tone }) {
  confirmSeq += 1;
  const titleId = `confirm-title-${confirmSeq}`;
  const bodyId = `confirm-body-${confirmSeq}`;
  dialog.className = "confirm-dialog";
  dialog.setAttribute("aria-labelledby", titleId);
  if (body) {
    dialog.setAttribute("aria-describedby", bodyId);
  }

  const form = el("form", "confirm-dialog-form");
  form.method = "dialog";
  const heading = el("h2", "confirm-dialog-title", title);
  heading.id = titleId;
  form.appendChild(heading);

  if (body) {
    const bodyBox = el("div", "confirm-dialog-body");
    bodyBox.id = bodyId;
    for (const para of String(body).split(/\n\n+/)) {
      if (para.trim()) {
        bodyBox.appendChild(el("p", null, para));
      }
    }
    form.appendChild(bodyBox);
  }

  const actions = el("div", "confirm-dialog-actions");
  const cancelBtn = el("button", "btn quiet sm", cancelLabel);
  cancelBtn.type = "button";
  const confirmBtn = el(
    "button",
    `btn ${tone === "danger" ? "danger-solid" : "primary"} sm`,
    confirmLabel,
  );
  confirmBtn.type = "submit";
  actions.appendChild(cancelBtn);
  actions.appendChild(confirmBtn);
  form.appendChild(actions);
  dialog.appendChild(form);
  return { dialog, form, cancelBtn, confirmBtn };
}

function trapDialogTab(event, focusable) {
  if (event.key !== "Tab") {
    return;
  }
  const idx = focusable.indexOf(document.activeElement);
  if (event.shiftKey && idx <= 0) {
    event.preventDefault();
    focusable[focusable.length - 1].focus();
  } else if (!event.shiftKey && idx === focusable.length - 1) {
    event.preventDefault();
    focusable[0].focus();
  }
}

export function confirmAction(options) {
  const opts = typeof options === "string" ? { title: "Confirm action", body: options } : options;
  const cfg = {
    title: opts?.title || "Confirm action",
    body: opts?.body || "",
    confirmLabel: opts?.confirmLabel || "Confirm",
    cancelLabel: opts?.cancelLabel || "Cancel",
    tone: opts?.tone || "primary",
  };

  const dialog = document.createElement("dialog");
  if (typeof dialog.showModal !== "function") {
    const text = cfg.body ? `${cfg.title}\n\n${cfg.body}` : cfg.title;
    const ok =
      typeof window !== "undefined" && typeof window.confirm === "function"
        ? Boolean(window.confirm(text))
        : false;
    return Promise.resolve(ok);
  }

  const opener = document.activeElement;
  const { form, cancelBtn, confirmBtn } = buildConfirmDialog(dialog, cfg);

  return new Promise((resolve) => {
    let settled = false;
    function finish(confirmed) {
      if (settled) {
        return;
      }
      settled = true;
      dialog.remove();
      restoreFocus(opener);
      resolve(confirmed);
    }

    cancelBtn.addEventListener("click", () => dialog.close("cancel"));
    form.addEventListener("submit", (event) => {
      event.preventDefault();
      dialog.close("confirm");
    });
    dialog.addEventListener("click", (event) => {
      if (event.target === dialog) {
        dialog.close("cancel");
      }
    });
    dialog.addEventListener("cancel", (event) => {
      event.preventDefault();
      dialog.close("cancel");
    });
    dialog.addEventListener("keydown", (event) => trapDialogTab(event, [cancelBtn, confirmBtn]));
    dialog.addEventListener("close", () => finish(dialog.returnValue === "confirm"));

    document.body.appendChild(dialog);
    dialog.showModal();
    (cfg.tone === "danger" ? cancelBtn : confirmBtn).focus();
  });
}

const MAX_TOASTS = 4;

export function pushToast(host, text, kind, options) {
  if (!host) {
    return;
  }
  const item = el("div", `toast-item${kind ? ` ${kind}` : ""}`);
  item.setAttribute("role", kind === "error" ? "alert" : "status");
  item.appendChild(el("span", "toast-text", text));

  const actions = el("div", "toast-actions");
  const duration =
    options?.duration || (kind === "error" || options?.onAction ? TOAST_LONG_MS : TOAST_DEFAULT_MS);
  let timer = null;
  let dismissed = false;

  function dismiss() {
    if (dismissed) {
      return;
    }
    dismissed = true;
    clearTimeout(timer);
    item.remove();
    if (!host.children.length) {
      host.hidden = true;
    }
  }

  function armTimer() {
    clearTimeout(timer);
    timer = setTimeout(dismiss, duration);
  }

  if (options?.actionLabel && typeof options?.onAction === "function") {
    const actionBtn = actionButton(options.actionLabel, "toast-action-btn", () => {
      options.onAction();
      dismiss();
    });
    actions.appendChild(actionBtn);
  }

  const closeBtn = actionButton("\u00d7", "toast-dismiss", dismiss);
  closeBtn.setAttribute("aria-label", "Dismiss notification");
  actions.appendChild(closeBtn);
  item.appendChild(actions);

  item.addEventListener("mouseenter", () => clearTimeout(timer));
  item.addEventListener("mouseleave", armTimer);
  item.addEventListener("focusin", () => clearTimeout(timer));
  item.addEventListener("focusout", armTimer);

  host.appendChild(item);
  while (host.children.length > MAX_TOASTS) {
    host.firstChild?.remove();
  }
  if (typeof Element === "undefined" || !(host instanceof Element)) {
    host.textContent = text;
  }
  host.hidden = false;
  armTimer();
}

export function actionButton(label, className, onClick) {
  const button = el("button", className, label);
  button.type = "button";
  button.addEventListener("click", onClick);
  return button;
}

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
      for (const line of notice) {
        box.appendChild(el("p", `say ${line.kind}`, line.text));
      }
      const close = (answer) => {
        box.remove();
        resolve(answer);
      };
      const actions = el("div", "form-actions");
      actions.appendChild(actionButton("Move anyway", "btn primary sm", () => close(true)));
      actions.appendChild(actionButton("Cancel", "btn quiet sm", () => close(false)));
      box.appendChild(actions);
      host.insertBefore(box, anchor || null);
      if (box.scrollIntoView) {
        box.scrollIntoView({ block: "nearest" });
      }
    });
  return limitStopGate(sources, accounts, ask).then((proceed) => {
    if (proceed) {
      onProceed();
    }
  });
}

const PRESERVED_SCROLL_SELECTORS = [
  ".ledger-scroll-wrap",
  ".fleet-strip-track",
  ".assign-table-wrap",
];
const SCROLL_HINT_TOLERANCE_PX = 2;

function readScrollKey(node) {
  return node?.dataset?.scrollKey || node?.getAttribute?.("data-scroll-key") || "";
}

function recordScrollPosition(saved, seen, node, keyObj) {
  if (!node || seen.has(node)) {
    return;
  }
  seen.add(node);
  const left = Number(node.scrollLeft || 0);
  const top = Number(node.scrollTop || 0);
  if (left > 0 || top > 0) {
    saved.push({ ...keyObj, left, top });
  }
}

export function captureScrollState(container) {
  if (!container || typeof container.querySelector !== "function") {
    return null;
  }
  const saved = [];
  const seen = new Set();
  for (const node of container.querySelectorAll?.("[data-scroll-key]") || []) {
    const scrollKey = readScrollKey(node);
    if (scrollKey) {
      recordScrollPosition(saved, seen, node, { scrollKey });
    }
  }
  for (const selector of PRESERVED_SCROLL_SELECTORS) {
    recordScrollPosition(saved, seen, container.querySelector(selector), { selector });
  }
  return saved.length ? saved : null;
}

export function restoreScrollState(container, saved) {
  if (!saved || !container || typeof container.querySelector !== "function") {
    return;
  }
  const keyedNodes = Array.from(container.querySelectorAll?.("[data-scroll-key]") || []);
  for (const entry of saved) {
    const node = entry.scrollKey
      ? keyedNodes.find((item) => readScrollKey(item) === entry.scrollKey)
      : container.querySelector(entry.selector);
    if (!node) {
      continue;
    }
    if (entry.left > 0) {
      node.scrollLeft = entry.left;
    }
    if (entry.top > 0) {
      node.scrollTop = entry.top;
    }
  }
}

export function syncMatrixScrollHints(container) {
  if (!container || typeof container.querySelector !== "function") {
    return;
  }
  const hint = container.querySelector(".ledger-scroll-hint");
  const wrap = container.querySelector(".ledger-scroll-wrap");
  if (!hint || !wrap) {
    return;
  }
  const clientWidth = Number(wrap.clientWidth || 0);
  const scrollWidth = Number(wrap.scrollWidth || 0);
  if (clientWidth > 0) {
    hint.hidden = scrollWidth <= clientWidth + SCROLL_HINT_TOLERANCE_PX;
  }
}

export function captureFocusState(container) {
  const activeEl = document.activeElement;
  if (!activeEl || !container?.contains?.(activeEl)) {
    return null;
  }
  const focusKey = activeEl.getAttribute?.("data-focus-key");
  if (!focusKey) {
    return null;
  }
  return {
    focusKey,
    selectionStart: "selectionStart" in activeEl ? activeEl.selectionStart : null,
    selectionEnd: "selectionEnd" in activeEl ? activeEl.selectionEnd : null,
    selectionDirection: ("selectionDirection" in activeEl && activeEl.selectionDirection) || "none",
  };
}

export function restoreFocusState(container, saved) {
  if (!saved || !container || typeof container.querySelector !== "function") {
    return;
  }
  const target = container.querySelector(`[data-focus-key="${saved.focusKey}"]`);
  if (!target) {
    return;
  }
  target.focus({ preventScroll: true });
  if (
    typeof target.setSelectionRange === "function" &&
    saved.selectionStart !== null &&
    saved.selectionEnd !== null
  ) {
    try {
      target.setSelectionRange(saved.selectionStart, saved.selectionEnd, saved.selectionDirection);
    } catch {
      return;
    }
  }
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
  const sync = () => {
    if (!navHost || !document.documentElement?.style?.setProperty) {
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
      document.documentElement.style.setProperty("--sticky-nav-h", "0px");
      return;
    }
    if (height > 0) {
      document.documentElement.style.setProperty("--sticky-nav-h", `${height}px`);
    }
  };
  let resizeObserver = null;
  let shellObserver = null;
  const shell = navHost?.closest?.("#app-shell") || document.getElementById?.("app-shell");
  if (typeof globalThis.ResizeObserver === "function" && navHost) {
    resizeObserver = new globalThis.ResizeObserver(sync);
    resizeObserver.observe(navHost);
  }
  if (typeof globalThis.MutationObserver === "function" && shell) {
    shellObserver = new globalThis.MutationObserver(sync);
    shellObserver.observe(shell, { attributes: true, attributeFilter: ["data-shell"] });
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
