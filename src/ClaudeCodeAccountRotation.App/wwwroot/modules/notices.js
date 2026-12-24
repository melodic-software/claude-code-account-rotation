import { actionButton, confirmAction, el } from "./dom.js";
import { localStamps, unbroken } from "./format.js";
import { icon } from "./icons.js";
import { refused } from "./roles.js";
import { noticeAlertKey } from "./ui/change-tracker.js";

const WIN_PATH_PATTERN = /[A-Za-z]:\\[^\s"'<>|]+/;
const POSIX_PATH_PATTERN = /\/(?:home|Users|tmp|var|opt|root)\/[^\s"'<>|]+/;
const EMAIL_PATTERN = /[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}/;

function cleanPathToken(raw) {
  return String(raw || "").replace(/[.,;:)']+$/, "");
}

function extractNoticePath(text) {
  const win = WIN_PATH_PATTERN.exec(text);
  if (win) {
    return cleanPathToken(win[0]);
  }
  const posix = POSIX_PATH_PATTERN.exec(text);
  if (posix) {
    return cleanPathToken(posix[0]);
  }
  return null;
}

export function parseNotice(warning, index = 0) {
  const warningText = String(warning || "").trim();
  const rawText = unbroken(localStamps(warningText));
  const path = extractNoticePath(rawText);
  const emailMatch = EMAIL_PATTERN.exec(rawText);
  const email = emailMatch ? emailMatch[0] : null;
  const lower = rawText.toLowerCase();
  const isQuarantine = Boolean(
    path &&
      (lower.includes("quarantine") ||
        lower.includes("superseded") ||
        lower.includes("old credential") ||
        lower.includes("recovery")),
  );

  if (!isQuarantine) {
    return {
      id: `notice-${index}`,
      isQuarantine: false,
      email,
      path,
      summary: rawText,
      hint: "",
      rawText,
      warningText,
    };
  }

  const isSuperseded = lower.includes("superseded");
  const isRecovery = lower.includes("recovery");
  const subject = isSuperseded
    ? "Superseded token family quarantined"
    : isRecovery
      ? "Stale recovery credential kept on disk"
      : "Quarantined credential file on disk";
  const summary = email ? `${subject} for ${email}` : subject;
  const hint = isRecovery
    ? "May be the only remaining copy of this sign-in. Delete only if you have signed in to it since."
    : "Never used or auto-deleted. Safe to remove once that older session is logged out on the side that held it.";

  return {
    id: `notice-${index}`,
    isQuarantine: true,
    email,
    path,
    summary,
    hint,
    rawText,
    warningText,
  };
}

function deleteNoticeKey(path) {
  return `delete-cred:${path}`;
}

const RELATIVE_AREA_PATTERN = /(?:^|\/)((?:quarantine|recovery\/stale)\/.+)$/i;

export function normalizeOldCredentialPath(rawPath) {
  const normalized = String(rawPath || "")
    .replace(/\\/g, "/")
    .trim();
  const match = RELATIVE_AREA_PATTERN.exec(normalized);
  if (match) {
    return match[1]
      .replace(/^quarantine\//i, "quarantine/")
      .replace(/^recovery\/stale\//i, "recovery/stale/");
  }
  return normalized;
}

function matchListedPath(rawPath, entries) {
  if (!Array.isArray(entries) || !entries.length) {
    return null;
  }
  const normalized = String(rawPath || "")
    .replace(/\\/g, "/")
    .trim();
  const lower = normalized.toLowerCase();
  const fallbackRel = normalizeOldCredentialPath(rawPath).toLowerCase();
  for (const entry of entries) {
    const candidate = typeof entry === "string" ? entry : entry?.path;
    if (typeof candidate !== "string" || !candidate.trim()) {
      continue;
    }
    const candNorm = candidate.replace(/\\/g, "/").trim();
    const candLower = candNorm.toLowerCase();
    if (lower === candLower || fallbackRel === candLower || lower.endsWith(`/${candLower}`)) {
      return candidate;
    }
  }
  return null;
}

export async function resolveOldCredentialPath(rawPath, api) {
  try {
    let entries = null;
    if (typeof api?.fetchOldCredentials === "function") {
      entries = await api.fetchOldCredentials();
    } else if (typeof api?.send === "function") {
      const listed = await api.send("/api/old-credentials", "GET", null);
      if (listed?.ok) {
        entries = listed.body;
      }
    }
    const matched = matchListedPath(rawPath, entries);
    if (matched) {
      return matched;
    }
  } catch {
    return normalizeOldCredentialPath(rawPath);
  }
  return normalizeOldCredentialPath(rawPath);
}

function formatOldCredentialRefusals(refusals) {
  if (!Array.isArray(refusals) || !refusals.length) {
    return null;
  }
  return refusals
    .map((item) =>
      typeof item === "string"
        ? item
        : [item?.path, item?.reason || item?.message].filter(Boolean).join(": "),
    )
    .filter(Boolean)
    .join("; ");
}

async function runDeleteNotice(notice, api, actionKey) {
  const ask = api?.confirm || confirmAction;
  const ok = await ask({
    title: "Delete old credential file?",
    body: `Delete ${notice.path}? This cannot be undone.`,
    confirmLabel: "Delete old credential",
    tone: "danger",
  });
  if (!ok) {
    return;
  }
  const targetPath = await resolveOldCredentialPath(notice.path, api);
  if (typeof api?.deleteOldCredential === "function") {
    await api.deleteOldCredential(targetPath, actionKey);
    return;
  }
  if (typeof api?.mutate === "function") {
    await api.mutate(
      "/api/old-credentials/delete",
      "POST",
      { paths: [targetPath], confirm: true },
      (res) => {
        if (!res.ok) {
          api.showToast?.(refused(res.body), "error");
          return;
        }
        const refusalText = formatOldCredentialRefusals(res.body?.refused);
        if (refusalText) {
          api.showToast?.(`Could not delete old credential: ${refusalText}`, "error");
          return;
        }
        api.showToast?.(`Deleted old credential for ${notice.email || "account"}.`, "ok");
      },
      actionKey,
    );
  }
}

function buildNoticeActions(notice, api, isExpanded, onToggleExpand) {
  const controls = el("div", "notice-card-actions");
  const pathId = `notice-path-${notice.id}`;
  const targetLabel = notice.email || notice.id;
  const toggleLabel = isExpanded ? "Hide path" : "Inspect path";
  const toggleBtn = actionButton(toggleLabel, "btn quiet sm", () => onToggleExpand?.(notice.id));
  toggleBtn.setAttribute("aria-expanded", String(isExpanded));
  toggleBtn.setAttribute("aria-label", `${toggleLabel} for ${targetLabel}`);
  if (isExpanded) {
    toggleBtn.setAttribute("aria-controls", pathId);
  }
  controls.appendChild(toggleBtn);

  const actionKey = deleteNoticeKey(notice.path);
  const isBusy = Boolean(api?.isActionInFlight?.(actionKey));
  const delBtn = el("button", "btn danger sm");
  delBtn.type = "button";
  delBtn.dataset.actionKey = actionKey;
  delBtn.setAttribute("aria-label", `Delete old credential for ${targetLabel}`);
  delBtn.disabled = isBusy;
  if (isBusy) {
    delBtn.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    delBtn.appendChild(spin);
  }
  delBtn.appendChild(el("span", null, "Delete old credential"));
  delBtn.addEventListener("click", () => {
    void runDeleteNotice(notice, api, actionKey);
  });
  controls.appendChild(delBtn);
  return controls;
}

function buildNoticeCard(notice, index, totalCount, ctx) {
  const { api, expandedIds, onToggleExpand } = ctx;
  const isExpanded = Boolean(expandedIds?.has?.(notice.id));
  const card = el("div", `notice-card${notice.isQuarantine ? " actionable" : ""}`);
  card.dataset.alertKey = noticeAlertKey(notice.warningText);

  const head = el("div", "notice-card-head");
  const left = el("div", "notice-card-title");
  left.appendChild(icon("info", { size: 14, className: "glyph warn" }));
  left.appendChild(el("span", "badge drift", `Notice ${index + 1} of ${totalCount}`));
  left.appendChild(el("span", "notice-summary", notice.summary));
  head.appendChild(left);
  if (notice.path) {
    head.appendChild(buildNoticeActions(notice, api, isExpanded, onToggleExpand));
  }
  card.appendChild(head);

  if (notice.hint) {
    card.appendChild(el("p", "notice-hint", notice.hint));
  }
  if (notice.path && isExpanded) {
    const pathBox = el("div", "notice-path-box mono", notice.path);
    pathBox.id = `notice-path-${notice.id}`;
    card.appendChild(pathBox);
  }
  return card;
}

export function renderActionableNotices(options) {
  const { warnings, api, expandedIds, onToggleExpand } = options;
  if (!Array.isArray(warnings) || !warnings.length) {
    return null;
  }
  const parsed = warnings.map((warning, index) => parseNotice(warning, index));
  const section = el("section", "notices-stack");
  section.setAttribute("aria-label", "Service notices");
  section.dataset.scrollKey = "notices-stack";
  parsed.forEach((notice, index) => {
    section.appendChild(
      buildNoticeCard(notice, index, parsed.length, { api, expandedIds, onToggleExpand }),
    );
  });
  return section;
}
