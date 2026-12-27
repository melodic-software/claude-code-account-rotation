import { actionButton, el } from "../dom.js";
import { formatLocalTime } from "../format.js";

const TELEMETRY_FLUSH_MS = 2000;
const TELEMETRY_MAX_BYTES = 16384;
const TELEMETRY_KEEPALIVE_BUDGET = 65536;
const TELEMETRY_MAX_BATCH = 50;

const TRACE_ID_BYTES = 16;
const SPAN_ID_BYTES = 8;
const HEX_RADIX = 16;
const HEX_PAD = 2;
const BYTE_MASK = 255;
const FALLBACK_HASH_MULT = 2654435761;
const FALLBACK_LCG_MULT = 1664525;
const FALLBACK_LCG_INC = 1013904223;
const TOP_BYTE_SHIFT = 24;
const MAX_QUEUE_FACTOR = 2;
const MAX_RECENT_TOASTS = 10;
const MAX_JS_ERRORS = 25;
const MAX_SUMMARY_CHARS = 240;
const UTF16_WORST_BYTES_PER_CHAR = 2;
const SHORT_TRACE_CHARS = 8;
const HTTP_BAD_REQUEST = 400;
const HTTP_SERVER_ERROR = 500;

const ALLOWED_UI_KINDS = new Set([
  "ui.click",
  "ui.action",
  "ui.tab",
  "ui.confirm",
  "ui.toast",
  "ui.error",
  "ui.state",
]);

const SENSITIVE_KEY_PATTERN = /(token|secret|password|authorization|cookie|apikey|api_key)/i;
const TOKEN_VALUE_PATTERN =
  /\b(?:sk-ant-[A-Za-z0-9_-]{8,}|Bearer\s+[A-Za-z0-9._~+/=-]{8,}|gh[pousr]_[A-Za-z0-9_]{8,}|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{6,})\b/gi;
const EMAIL_VALUE_PATTERN = /[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}/g;
const WIN_PATH_VALUE_PATTERN = /[A-Za-z]:\\[^\s"'<>|]+/g;
const POSIX_PATH_VALUE_PATTERN = /\/(?:home|Users|tmp|var|opt|root|etc)\/[^\s"'<>|]+/g;

function redactTelemetryText(value, limit = MAX_SUMMARY_CHARS) {
  const raw = trimText(value, limit * 2);
  if (raw === undefined) {
    return undefined;
  }
  const redacted = raw
    .replace(TOKEN_VALUE_PATTERN, "[redacted-token]")
    .replace(EMAIL_VALUE_PATTERN, ":account")
    .replace(WIN_PATH_VALUE_PATTERN, ":path")
    .replace(POSIX_PATH_VALUE_PATTERN, ":path");
  return trimText(redacted, limit);
}

let fallbackSeq = 0;

function fillFallbackBytes(bytes) {
  fallbackSeq += 1;
  let state = (Date.now() ^ Math.imul(fallbackSeq, FALLBACK_HASH_MULT)) >>> 0;
  for (let i = 0; i < bytes.length; i += 1) {
    state = (Math.imul(state, FALLBACK_LCG_MULT) + FALLBACK_LCG_INC) >>> 0;
    bytes[i] = (state >>> TOP_BYTE_SHIFT) & BYTE_MASK;
  }
}

function randomHex(byteLength, cryptoObj) {
  const bytes = new Uint8Array(byteLength);
  if (typeof cryptoObj?.getRandomValues === "function") {
    cryptoObj.getRandomValues(bytes);
  } else {
    fillFallbackBytes(bytes);
  }
  if (bytes.every((byte) => byte === 0)) {
    bytes[byteLength - 1] = 1;
  }
  return Array.from(bytes, (byte) => byte.toString(HEX_RADIX).padStart(HEX_PAD, "0")).join("");
}

export function mintTraceContext(cryptoObj = globalThis.crypto) {
  const traceId = randomHex(TRACE_ID_BYTES, cryptoObj);
  const spanId = randomHex(SPAN_ID_BYTES, cryptoObj);
  return {
    traceId,
    spanId,
    traceparent: `00-${traceId}-${spanId}-01`,
  };
}

function byteSizeOf(text) {
  if (typeof TextEncoder === "function") {
    return new TextEncoder().encode(text).length;
  }
  return text.length * UTF16_WORST_BYTES_PER_CHAR;
}

function trimText(value, limit = MAX_SUMMARY_CHARS) {
  if (value === null || value === undefined) {
    return undefined;
  }
  const text = String(value).trim();
  if (!text) {
    return undefined;
  }
  return text.length > limit ? text.slice(0, limit) : text;
}

function scrubData(raw) {
  if (!raw || typeof raw !== "object" || Array.isArray(raw)) {
    return undefined;
  }
  const clean = {};
  let hasAny = false;
  for (const [key, val] of Object.entries(raw)) {
    if (SENSITIVE_KEY_PATTERN.test(key) || val === undefined || val === null) {
      continue;
    }
    clean[key] = typeof val === "string" ? redactTelemetryText(val) || "" : String(val);
    hasAny = true;
  }
  return hasAny ? clean : undefined;
}

function normalizeEvent(input, activeTab) {
  if (!input || !ALLOWED_UI_KINDS.has(input.kind)) {
    return null;
  }
  const item = { kind: input.kind };
  const fields = [
    ["action", redactTelemetryText(input.action)],
    ["target", redactTelemetryText(input.target)],
    ["tab", trimText(input.tab || activeTab)],
    ["level", trimText(input.level)],
    ["summary", redactTelemetryText(input.summary)],
    ["traceId", trimText(input.traceId)],
    ["spanId", trimText(input.spanId)],
    ["source", redactTelemetryText(input.source)],
  ];
  for (const [key, val] of fields) {
    if (val !== undefined) {
      item[key] = val;
    }
  }
  if (Number.isFinite(input.durationMs) && input.durationMs >= 0) {
    item.durationMs = Math.round(input.durationMs);
  }
  const cleanData = scrubData(input.data);
  if (cleanData) {
    item.data = cleanData;
  }
  if (Array.isArray(input.renderedAlerts)) {
    item.renderedAlerts = input.renderedAlerts
      .map((entry) => redactTelemetryText(entry))
      .filter(Boolean);
  }
  if (input.lastToast && typeof input.lastToast === "object") {
    const message = redactTelemetryText(input.lastToast.message);
    if (message) {
      item.lastToast = { level: trimText(input.lastToast.level) || "info", message };
    }
  }
  return item;
}

function fitChunkToByteCap(queue, maxBatch, maxBytes) {
  let count = Math.min(queue.length, maxBatch);
  while (count > 0) {
    const candidate = JSON.stringify({ events: queue.slice(0, count) });
    if (byteSizeOf(candidate) <= maxBytes) {
      queue.splice(0, count);
      return candidate;
    }
    count -= 1;
  }
  const first = queue.shift();
  const compact = { kind: first.kind, summary: trimText(first.summary, MAX_SUMMARY_CHARS) };
  const fallback = JSON.stringify({ events: [compact] });
  return byteSizeOf(fallback) <= maxBytes ? fallback : null;
}

function findClickTarget(node) {
  let current = node;
  while (current && typeof current === "object") {
    const tag = String(current.tagName || "").toUpperCase();
    const actionKey = current.dataset?.actionKey || current.getAttribute?.("data-action-key");
    if (actionKey || tag === "BUTTON" || tag === "SUMMARY" || tag === "A") {
      return {
        action: actionKey || trimText(current.getAttribute?.("aria-label") || current.textContent),
        target: tag.toLowerCase(),
      };
    }
    current = current.parentNode;
  }
  return null;
}

export function createClientTelemetry(options = {}) {
  const sendBatch = options.sendBatch;
  const flushMs = Number.isFinite(options.flushMs) ? options.flushMs : TELEMETRY_FLUSH_MS;
  const maxBytes = Number.isFinite(options.maxBytes) ? options.maxBytes : TELEMETRY_MAX_BYTES;
  const maxBatch = Number.isFinite(options.maxBatch) ? options.maxBatch : TELEMETRY_MAX_BATCH;
  const getTab = options.getTab;
  const win = options.win ?? (typeof window === "undefined" ? null : window);
  const doc = options.doc ?? (typeof document === "undefined" ? null : document);

  const queue = [];
  const lastToasts = [];
  const jsErrors = [];
  /** @type {ReturnType<typeof setTimeout> | null} */
  let timer = null;
  let started = false;
  let lastStateKey = "";

  function armTimer() {
    if (timer !== null || !queue.length) {
      return;
    }
    timer = setTimeout(() => {
      timer = null;
      flush({ keepalive: false });
    }, flushMs);
  }

  function pushBounded(list, item, cap) {
    list.push(item);
    while (list.length > cap) {
      list.shift();
    }
  }

  function record(rawEvent) {
    const normalized = normalizeEvent(rawEvent, getTab?.());
    if (!normalized) {
      return false;
    }
    const nowIso = new Date().toISOString();
    if (normalized.kind === "ui.toast" && normalized.summary) {
      pushBounded(
        lastToasts,
        Object.freeze({
          level: normalized.level || "info",
          message: normalized.summary,
          timestamp: nowIso,
        }),
        MAX_RECENT_TOASTS,
      );
    } else if (normalized.kind === "ui.error") {
      pushBounded(
        jsErrors,
        Object.freeze({
          timestamp: nowIso,
          message: normalized.summary || "Unhandled UI error",
          source: normalized.source || normalized.target || null,
          traceId: normalized.traceId || null,
        }),
        MAX_JS_ERRORS,
      );
    }
    queue.push(normalized);
    const maxQueue = maxBatch * MAX_QUEUE_FACTOR;
    while (queue.length > maxQueue) {
      queue.shift();
    }
    armTimer();
    return true;
  }

  function sendSingleChunk(keepalive) {
    const body = fitChunkToByteCap(queue, maxBatch, maxBytes);
    if (!body) {
      return 0;
    }
    const ctx = mintTraceContext();
    try {
      const pending = sendBatch(body, {
        keepalive,
        traceparent: ctx.traceparent,
      });
      void Promise.resolve(pending).catch(() => null);
    } catch {
      return 0;
    }
    return byteSizeOf(body);
  }

  function flushKeepaliveRemainder(initialBytes) {
    let sentBytes = initialBytes;
    while (queue.length && sentBytes + maxBytes <= TELEMETRY_KEEPALIVE_BUDGET) {
      const nextBytes = sendSingleChunk(true);
      if (!nextBytes) {
        break;
      }
      sentBytes += nextBytes;
    }
  }

  function flush(flushOptions = {}) {
    if (timer !== null) {
      clearTimeout(timer ?? undefined);
      timer = null;
    }
    if (!queue.length || typeof sendBatch !== "function") {
      return false;
    }
    const keepalive = Boolean(flushOptions.keepalive);
    const sentBytes = sendSingleChunk(keepalive);
    if (sentBytes && keepalive) {
      flushKeepaliveRemainder(sentBytes);
    }
    armTimer();
    return sentBytes > 0;
  }

  function handleWindowError(event) {
    const message = trimText(event?.message || event?.error?.message || "Window error");
    const source = trimText(event?.filename);
    record({
      kind: "ui.error",
      level: "error",
      summary: message,
      source,
      target: source,
    });
  }

  function handleUnhandledRejection(event) {
    const reason = event?.reason;
    const message = trimText(reason?.message || reason || "Unhandled promise rejection");
    record({
      kind: "ui.error",
      level: "error",
      summary: message,
      source: "unhandledrejection",
      target: "promise",
    });
  }

  function handlePageHide() {
    flush({ keepalive: true });
  }

  function handleVisibilityChange() {
    if (doc?.visibilityState === "hidden" || doc?.hidden) {
      flush({ keepalive: true });
    }
  }

  function handleClick(event) {
    const picked = findClickTarget(event?.target);
    if (!picked) {
      return;
    }
    record({
      kind: "ui.click",
      action: picked.action,
      target: picked.target,
    });
  }

  function start() {
    if (started) {
      return;
    }
    started = true;
    win?.addEventListener?.("error", handleWindowError);
    win?.addEventListener?.("unhandledrejection", handleUnhandledRejection);
    win?.addEventListener?.("pagehide", handlePageHide);
    doc?.addEventListener?.("visibilitychange", handleVisibilityChange);
    doc?.addEventListener?.("click", handleClick);
  }

  function stop() {
    if (!started) {
      return;
    }
    started = false;
    if (timer !== null) {
      clearTimeout(timer ?? undefined);
      timer = null;
    }
    win?.removeEventListener?.("error", handleWindowError);
    win?.removeEventListener?.("unhandledrejection", handleUnhandledRejection);
    win?.removeEventListener?.("pagehide", handlePageHide);
    doc?.removeEventListener?.("visibilitychange", handleVisibilityChange);
    doc?.removeEventListener?.("click", handleClick);
  }

  function recordState(snapshot) {
    const key = JSON.stringify([snapshot?.tab || "", snapshot?.renderedAlerts || []]);
    if (key === lastStateKey) {
      return false;
    }
    lastStateKey = key;
    return record({
      kind: "ui.state",
      tab: snapshot?.tab,
      renderedAlerts: snapshot?.renderedAlerts,
      lastToast: lastToasts.length ? lastToasts[lastToasts.length - 1] : undefined,
    });
  }

  return {
    start,
    stop,
    record,
    flush,
    recordToast: (message, level = "info") => record({ kind: "ui.toast", level, summary: message }),
    recordAction: (action, target, extra = {}) =>
      record({
        kind: "ui.action",
        action,
        target,
        level: Object.hasOwn(extra, "ok") && !extra.ok ? "error" : "info",
        summary: extra.summary,
        traceId: extra.traceId,
        spanId: extra.spanId,
        durationMs: extra.durationMs,
      }),
    recordTab: (tab) => record({ kind: "ui.tab", tab, target: tab }),
    recordConfirm: (title, confirmed) =>
      record({
        kind: "ui.confirm",
        action: confirmed ? "confirmed" : "cancelled",
        summary: title,
      }),
    recordState,
    getJsErrors: () => Object.freeze(jsErrors.slice()),
    getLastToasts: () => Object.freeze(lastToasts.slice()),
    getPendingCount: () => queue.length,
  };
}

function countSelector(root, selector) {
  if (!root || typeof root.querySelectorAll !== "function") {
    return 0;
  }
  return root.querySelectorAll(selector).length;
}

export function createInspectBridge(options) {
  const { getStateSnapshot, getDomRoot, getInspectorRoot, getBannerRoot, getToastRoot } = options;

  function getState() {
    const raw = getStateSnapshot();
    return Object.freeze({
      tab: raw.tab || null,
      filters: Object.freeze({ ...(raw.filters || {}) }),
      drawerMode: raw.drawerMode || null,
      inspectorEmail: raw.inspectorEmail || null,
      busyActions: Object.freeze(Array.isArray(raw.busyActions) ? raw.busyActions.slice() : []),
      lastDashboardCapturedAt: raw.lastDashboardCapturedAt || null,
      renderedAlerts: Object.freeze(
        Array.isArray(raw.renderedAlerts) ? raw.renderedAlerts.slice() : [],
      ),
      lastToasts: Object.freeze(Array.isArray(raw.lastToasts) ? raw.lastToasts.slice() : []),
      sseConnected: Boolean(raw.sseConnected),
      jsErrors: Object.freeze(Array.isArray(raw.jsErrors) ? raw.jsErrors.slice() : []),
    });
  }

  function getDomSummary() {
    const viewRoot = getDomRoot?.();
    const inspector = getInspectorRoot?.();
    const banner = getBannerRoot?.();
    const toast = getToastRoot?.();
    const doc = typeof document === "undefined" ? null : document;
    return Object.freeze({
      accountCards: countSelector(viewRoot, "[data-account-key]"),
      sideChips: countSelector(viewRoot, "[data-side-key]"),
      alerts: countSelector(viewRoot, "[data-alert-key]"),
      notices: countSelector(viewRoot, ".notice-card, .notice-row"),
      buttons: countSelector(viewRoot, "button"),
      openDialogs: countSelector(doc, "dialog[open]"),
      drawerOpen: Boolean(inspector && !inspector.hidden),
      bannerVisible: Boolean(banner && !banner.hidden),
      toastsVisible: toast && !toast.hidden ? countSelector(toast, ".toast-item") : 0,
    });
  }

  return Object.freeze({ getState, getDomSummary });
}

function actionStatusTone(entry) {
  const code = Number(entry.statusCode || 0);
  if (code >= HTTP_SERVER_ERROR || entry.outcome === "error") {
    return "crit";
  }
  if (code >= HTTP_BAD_REQUEST || entry.outcome === "refused") {
    return "warn";
  }
  return "ok";
}

function buildTimelineRow(entry, selectedTraceId, onSelectTrace) {
  const li = el("li", "action-timeline-row");
  const stamp = formatLocalTime(entry.timestamp);
  if (stamp) {
    const stampNode = el("span", "muted mono", stamp);
    stampNode.title = String(entry.timestamp || "");
    li.appendChild(stampNode);
  }
  li.appendChild(el("span", "badge", entry.actor || "auto"));
  const label = el("span", "mono", entry.action || entry.path || "action");
  label.title = entry.summary || entry.path || "";
  li.appendChild(label);
  const statusText = entry.statusCode ? String(entry.statusCode) : entry.outcome || "ok";
  li.appendChild(el("span", `say ${actionStatusTone(entry)}`, statusText));
  const elapsed = Number(entry.durationMs);
  li.appendChild(
    el("span", "mono muted", `${Number.isFinite(elapsed) ? Math.round(elapsed) : 0}ms`),
  );
  if (entry.traceId) {
    const active = selectedTraceId === entry.traceId;
    const shortId = entry.traceId.slice(0, SHORT_TRACE_CHARS);
    const chip = actionButton(shortId, `action-trace-chip mono${active ? " active" : ""}`, () =>
      onSelectTrace(entry.traceId),
    );
    chip.title = `Filter spans and logs for trace ${entry.traceId}`;
    chip.setAttribute("aria-label", `Filter trace ${shortId}`);
    chip.setAttribute("aria-pressed", String(active));
    li.appendChild(chip);
  }
  return li;
}

function buildTraceInspection(diagState, buildLogRow) {
  const { selectedTraceId, traceDetail, tracesData, onClearTrace } = diagState;
  const box = el("div", "diag-trace-detail");
  const head = el("div", "card-head-row");
  head.appendChild(el("strong", "mono", `Trace ${selectedTraceId.slice(0, SHORT_TRACE_CHARS)}`));
  head.appendChild(actionButton("Clear filter", "btn quiet sm", onClearTrace));
  box.appendChild(head);
  if (traceDetail?.loading) {
    box.appendChild(el("p", "muted", "Loading correlated spans and logs..."));
    return box;
  }
  const spans = Array.isArray(traceDetail?.spans)
    ? traceDetail.spans
    : (tracesData || []).filter((span) => span.traceId === selectedTraceId);
  const logs = Array.isArray(traceDetail?.logs) ? traceDetail.logs : [];
  if (!spans.length && !logs.length) {
    box.appendChild(
      el("p", "muted", "No correlated spans or log entries recorded for this trace."),
    );
    return box;
  }
  const list = el("ul", "diag-ring-list");
  list.dataset.scrollKey = "fleet-trace-detail";
  list.setAttribute("data-scroll-key", "fleet-trace-detail");
  for (const span of spans) {
    const li = el("li", "diag-ring-entry");
    li.appendChild(el("span", "badge", span.kind || "span"));
    li.appendChild(
      el("span", `say ${span.status === "error" ? "crit" : "ok"}`, span.status || "ok"),
    );
    li.appendChild(el("span", "mono", span.name || span.spanId || "span"));
    li.appendChild(el("span", "mono muted", `${Math.round(Number(span.durationMs || 0))}ms`));
    list.appendChild(li);
  }
  for (const logEntry of logs) {
    list.appendChild(buildLogRow(logEntry));
  }
  box.appendChild(list);
  return box;
}

export function appendActionTimeline(card, diagState, buildLogRow) {
  const { actionsData, tracesData, selectedTraceId, onSelectTrace } = diagState;
  if (!Array.isArray(actionsData) && !Array.isArray(tracesData)) {
    return;
  }
  const rows = (actionsData || []).filter(
    (entry) => !selectedTraceId || entry.traceId === selectedTraceId,
  );
  const head = el("div", "card-head-row");
  head.appendChild(el("h3", "card-title", `Action & trace timeline (${rows.length})`));
  card.appendChild(head);
  const list = el("ul", "action-timeline-list");
  list.dataset.scrollKey = "fleet-action-timeline";
  list.setAttribute("data-scroll-key", "fleet-action-timeline");
  list.setAttribute("data-testid", "diag-timeline");
  if (rows.length) {
    for (const entry of rows) {
      list.appendChild(buildTimelineRow(entry, selectedTraceId, onSelectTrace));
    }
  } else {
    list.appendChild(el("li", "muted", "No recent operator actions recorded."));
  }
  card.appendChild(list);
  if (selectedTraceId) {
    card.appendChild(buildTraceInspection(diagState, buildLogRow));
  }
}
