import { restoreFocus } from "./dom-core.js";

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
    recordScrollPosition(saved, seen, container.querySelector(selector), {
      selector,
    });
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

const DRAWER_FOCUSABLE_SELECTOR =
  'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), summary, [tabindex]:not([tabindex="-1"])';

function isStyleHidden(node) {
  if (typeof globalThis.getComputedStyle !== "function") {
    return false;
  }
  try {
    const style = globalThis.getComputedStyle(node);
    return style?.display === "none" || style?.visibility === "hidden";
  } catch {
    return false;
  }
}

function hasHiddenAncestor(node) {
  let cur = node.parentNode;
  while (cur) {
    if (cur.hidden || cur.inert) {
      return true;
    }
    if (cur.tagName === "DETAILS" && !cur.open) {
      const isDirectSummary = node.tagName === "SUMMARY" && node.parentNode === cur;
      if (!isDirectSummary) {
        return true;
      }
    }
    cur = cur.parentNode;
  }
  return false;
}

function isVisibleFocusable(node) {
  if (!node || node.hidden || node.disabled || node.inert) {
    return false;
  }
  if (typeof node.closest === "function" && node.closest("[inert]")) {
    return false;
  }
  return !isStyleHidden(node) && !hasHiddenAncestor(node);
}

export function trapDrawerTab(panel, event) {
  if (!panel || !event || event.key !== "Tab" || typeof panel.querySelectorAll !== "function") {
    return;
  }
  const focusables = Array.from(panel.querySelectorAll(DRAWER_FOCUSABLE_SELECTOR)).filter(
    isVisibleFocusable,
  );
  if (!focusables.length) {
    return;
  }
  const first = focusables[0];
  const last = focusables[focusables.length - 1];
  const activeIdx = focusables.indexOf(document.activeElement);
  if (event.shiftKey && activeIdx <= 0) {
    event.preventDefault();
    last.focus();
  } else if (!event.shiftKey && (activeIdx === -1 || activeIdx === focusables.length - 1)) {
    event.preventDefault();
    first.focus();
  }
}

export function syncAppShellInert() {
  if (typeof document === "undefined") {
    return;
  }
  const shell = document.getElementById?.("app-shell");
  if (!shell) {
    return;
  }
  const inspector = document.getElementById?.("inspector-host");
  const studio = document.getElementById?.("studio-drawer");
  const inspectorOpen = Boolean(inspector && !inspector.hidden);
  const studioOpen = Boolean(
    studio &&
      String(studio.className || "")
        .split(/\s+/)
        .includes("open") &&
      !studio.inert,
  );
  shell.inert = inspectorOpen || studioOpen;
}

function closestEmailRow(node) {
  let cur = node;
  while (cur && typeof cur === "object") {
    const email =
      cur.dataset?.email ||
      cur.getAttribute?.("data-email") ||
      cur.dataset?.accountKey ||
      cur.getAttribute?.("data-account-key");
    if (email) {
      return { email: String(email), row: cur };
    }
    cur = cur.parentNode;
  }
  return null;
}

function captureFocusLocator(activeEl) {
  const focusKey = activeEl.getAttribute?.("data-focus-key") || activeEl.dataset?.focusKey;
  if (focusKey) {
    return { focusKey: String(focusKey) };
  }
  const actionKey = activeEl.getAttribute?.("data-action-key") || activeEl.dataset?.actionKey;
  if (actionKey) {
    return { actionKey: String(actionKey) };
  }
  const tab = activeEl.getAttribute?.("data-tab") || activeEl.dataset?.tab;
  if (tab) {
    return { tab: String(tab) };
  }
  if (activeEl.id) {
    return { id: String(activeEl.id) };
  }
  const emailHost = closestEmailRow(activeEl);
  if (emailHost) {
    const role = activeEl.getAttribute?.("role") || "";
    const ariaLabel = activeEl.getAttribute?.("aria-label") || "";
    const tag = String(activeEl.tagName || "").toUpperCase();
    const isAccountOpen = String(activeEl.className || "").includes("account-open-btn");
    return { email: emailHost.email, role, ariaLabel, tag, isAccountOpen };
  }
  return null;
}

function findAttrMatch(container, attrName, dataKey, value) {
  const nodes = container.querySelectorAll?.(`[${attrName}]`) || [];
  for (const node of nodes) {
    const found = node.getAttribute?.(attrName) || node.dataset?.[dataKey];
    if (found === value) {
      return node;
    }
  }
  return null;
}

function matchEmailCandidate(candidates, saved) {
  if (saved.ariaLabel) {
    const byLabel = candidates.find(
      (node) => node.getAttribute?.("aria-label") === saved.ariaLabel,
    );
    if (byLabel) {
      return byLabel;
    }
  }
  if (saved.role) {
    const byRole = candidates.find((node) => node.getAttribute?.("role") === saved.role);
    if (byRole) {
      return byRole;
    }
  }
  if (!saved.ariaLabel && saved.tag) {
    const byTag = candidates.find((node) => String(node.tagName || "").toUpperCase() === saved.tag);
    if (byTag) {
      return byTag;
    }
  }
  return null;
}

function findEmailControlMatch(container, saved) {
  const row =
    findAttrMatch(container, "data-email", "email", saved.email) ||
    findAttrMatch(container, "data-account-key", "accountKey", saved.email);
  if (!row) {
    return null;
  }
  if (saved.isAccountOpen) {
    const openBtn = row.querySelector?.(".account-open-btn");
    if (openBtn) {
      return openBtn;
    }
  }
  const candidates = Array.from(row.querySelectorAll?.("button, a, input, select, summary") || []);
  return matchEmailCandidate(candidates, saved) || row.querySelector?.(".account-open-btn") || null;
}

function resolveFocusTarget(container, saved) {
  if (saved.focusKey) {
    return (
      container.querySelector?.(`[data-focus-key="${saved.focusKey}"]`) ||
      findAttrMatch(container, "data-focus-key", "focusKey", saved.focusKey)
    );
  }
  if (saved.actionKey) {
    return findAttrMatch(container, "data-action-key", "actionKey", saved.actionKey);
  }
  if (saved.tab) {
    return findAttrMatch(container, "data-tab", "tab", saved.tab);
  }
  if (saved.id) {
    return container.querySelector?.(`#${saved.id}`) || document.getElementById?.(saved.id);
  }
  if (saved.email) {
    return findEmailControlMatch(container, saved);
  }
  return null;
}

export function captureFocusState(container) {
  const activeEl = document.activeElement;
  if (!activeEl || !container?.contains?.(activeEl)) {
    return null;
  }
  const locator = captureFocusLocator(activeEl);
  if (!locator) {
    return null;
  }
  return {
    ...locator,
    selectionStart: "selectionStart" in activeEl ? activeEl.selectionStart : null,
    selectionEnd: "selectionEnd" in activeEl ? activeEl.selectionEnd : null,
    selectionDirection: ("selectionDirection" in activeEl && activeEl.selectionDirection) || "none",
  };
}

export function restoreFocusState(container, saved) {
  if (!saved || !container || typeof container.querySelector !== "function") {
    return;
  }
  const target = resolveFocusTarget(container, saved);
  if (!target || typeof target.focus !== "function") {
    return;
  }
  restoreFocus(target);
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
