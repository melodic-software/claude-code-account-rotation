import {
  actionButton,
  addOption,
  confirmAction,
  el,
  iconTextButton,
  labeled,
  restoreFocus,
} from "../dom.js";
import { compactResetSpan, headroom, secondsUntil, uniqueName } from "../domain.js";
import {
  deleteRemotePeer,
  pairRemotePeer,
  parsePairingBundleText,
  patchFleetMachine,
  patchRemotePeer,
  peerDeleteActionKey,
  peerPatchActionKey,
  peerSwitchActionKey,
  peerTestActionKey,
  switchRemotePeerSide,
  syncAllPeers,
  testRemotePeer,
} from "../fleet-api.js";
import {
  bestRemoteCandidate,
  canReleaseRemoteLane,
  compactAgo,
  findRemoteTargetForSide,
  isActiveOnAnyLane,
  isLoggedInOnPeer,
  localMachineLabel,
  peerMachineId,
  sameEmail,
  shortSideLabel,
  shortVersion,
} from "../fleet-domain.js";
import { confirmAndReleaseRemoteSide } from "../matrix-cells.js";
import { refused, toastResult } from "../roles.js";

const SCOPE_CHOICES = [
  ["fullOperator", "Full operator (sync, remote switch, parked-family pull, CI)"],
  ["readOnlyTelemetry", "Read-only telemetry (status only)"],
];

const INLINE_SCOPE_CHOICES = [
  ["fullOperator", "Full operator"],
  ["readOnlyTelemetry", "Read-only telemetry"],
];

let toggleSeq = 0;

function isControlBusy(api, key) {
  return Boolean(key && api?.isActionInFlight?.(key)) || Boolean(api?.isBusy?.());
}

function decorativeDot(cls) {
  const dot = el("span", `dot ${cls}`);
  dot.setAttribute("aria-hidden", "true");
  return dot;
}

function reportChange(api, okText, onConfigChanged, onSuccess) {
  return (res) => {
    toastResult(api, res, okText);
    if (res.ok) {
      onSuccess?.();
      onConfigChanged?.();
    }
  };
}

function addAll(parent, items) {
  for (const item of items) {
    if (item) {
      parent.appendChild(item);
    }
  }
  return parent;
}

function wireActionBtn(btn, api, key, ariaLabel) {
  btn.dataset.actionKey = key;
  btn.setAttribute("aria-label", ariaLabel);
  btn.disabled = isControlBusy(api, key);
  return btn;
}

function setBusyAttr(node, busy) {
  node.disabled = busy;
  if (busy) {
    node.setAttribute("aria-busy", "true");
  } else {
    node.removeAttribute("aria-busy");
  }
}

function summarizeInitialSync(peerLabel, initialSync) {
  if (!initialSync) {
    return `Paired ${peerLabel}.`;
  }
  if (initialSync.synced) {
    return `Paired ${peerLabel} and synced (${initialSync.durationMs} ms).`;
  }
  if (initialSync.skipped) {
    return `Paired ${peerLabel} (initial sync skipped while paused).`;
  }
  return `Paired ${peerLabel} (initial sync failed: ${initialSync.error || "peer unreachable"}).`;
}

function summarizeSyncAll(body) {
  if (body?.syncPaused) {
    return { text: "Peer sync is paused (isolated mode).", kind: "warn" };
  }
  const results = Array.isArray(body?.peers) ? body.peers : [];
  if (!results.length) {
    return { text: "No active paired machines to sync.", kind: "ok" };
  }
  const okCount = results.filter((item) => item.synced).length;
  const failCount = results.filter((item) => !item.synced && !item.skipped).length;
  return failCount === 0
    ? { text: `Synced ${okCount} paired ${okCount === 1 ? "machine" : "machines"}.`, kind: "ok" }
    : {
        text: `Synced ${okCount} of ${results.length} paired machines (${failCount} unreachable).`,
        kind: "warn",
      };
}

function updatePairPreview(rawText, previewBox, submitBtn, bundleInput) {
  previewBox.replaceChildren();
  const trimmed = String(rawText || "").trim();
  if (!trimmed) {
    previewBox.className = "pair-preview";
    previewBox.appendChild(
      el("span", "muted", "Paste a pairing bundle JSON to preview machine details."),
    );
    bundleInput.removeAttribute("aria-invalid");
    submitBtn.disabled = true;
    return null;
  }
  const parsed = parsePairingBundleText(trimmed);
  if (!parsed.ok) {
    previewBox.className = "pair-preview invalid";
    previewBox.setAttribute("role", "alert");
    previewBox.appendChild(el("span", null, parsed.error));
    bundleInput.setAttribute("aria-invalid", "true");
    submitBtn.disabled = true;
    return null;
  }
  previewBox.className = "pair-preview valid";
  previewBox.removeAttribute("role");
  bundleInput.removeAttribute("aria-invalid");
  const { machine, label, baseUrl, pinnedPublicKey } = parsed.bundle;
  const PINNED_KEY_PREVIEW_LEN = 32;
  addAll(previewBox, [
    el("strong", null, `${label} (${machine})`),
    el("span", "mono", baseUrl),
    el("span", "mono muted", `Key: ${pinnedPublicKey.slice(0, PINNED_KEY_PREVIEW_LEN)}...`),
  ]);
  submitBtn.disabled = false;
  return parsed.bundle;
}

function buildPairDialogBody() {
  const bodyBox = el("div", "confirm-dialog-body");
  const intro = el(
    "p",
    "muted",
    "Paste the public pairing bundle copied from another machine's Fleet view. Private keys never leave a host.",
  );
  intro.id = "pair-dialog-intro";
  bodyBox.appendChild(intro);
  const bundleInput = Object.assign(el("textarea", "mono"), {
    rows: 5,
    placeholder:
      '{"machine":"laptop-01","label":"Laptop","baseUrl":"https://peer-a.example.test:48215","pinnedPublicKey":"v1:..."}',
  });
  bundleInput.setAttribute("aria-label", "Pairing bundle JSON");
  bundleInput.setAttribute("aria-describedby", "pair-dialog-preview pair-dialog-error");
  labeled(bodyBox, "Pairing bundle JSON", bundleInput);
  const previewBox = el("div", "pair-preview");
  previewBox.id = "pair-dialog-preview";
  bodyBox.appendChild(previewBox);
  const labelInput = Object.assign(el("input"), {
    type: "text",
    placeholder: "Leave blank to use the bundle label",
    autocomplete: "off",
  });
  labeled(bodyBox, "Custom display label (optional)", labelInput);
  const scopeSelect = el("select");
  scopeSelect.setAttribute("aria-label", "Trust scope");
  for (const [val, text] of SCOPE_CHOICES) {
    addOption(scopeSelect, val, text);
  }
  scopeSelect.value = "fullOperator";
  labeled(bodyBox, "Trust scope", scopeSelect);
  const errorBox = Object.assign(el("p", "field-error"), { id: "pair-dialog-error", hidden: true });
  errorBox.setAttribute("role", "alert");
  bodyBox.appendChild(errorBox);
  return { bodyBox, bundleInput, previewBox, labelInput, scopeSelect, errorBox };
}

function submitPairDialog(fields, submitBtn, api, onSuccess) {
  const parsed = updatePairPreview(
    fields.bundleInput.value,
    fields.previewBox,
    submitBtn,
    fields.bundleInput,
  );
  if (!parsed) {
    return;
  }
  submitBtn.disabled = true;
  fields.errorBox.hidden = true;
  const opts = {
    scope: fields.scopeSelect.value,
    label: fields.labelInput.value.trim() || undefined,
  };
  let succeeded = false;
  void Promise.resolve(
    pairRemotePeer(api, fields.bundleInput.value, opts, (res) => {
      if (!res.ok) {
        const msg = refused(res.body);
        fields.errorBox.textContent = msg;
        fields.errorBox.hidden = false;
        api.showToast?.(msg, "error");
        return;
      }
      succeeded = true;
      const peerLabel = res.body?.peer?.label || parsed.label;
      const msg = summarizeInitialSync(peerLabel, res.body?.initialSync);
      api.showToast?.(msg, res.body?.initialSync?.error ? "warn" : "ok");
      onSuccess();
    }),
  )
    .catch(() => null)
    .finally(() => {
      if (!succeeded) {
        submitBtn.disabled = false;
      }
    });
}

function openPairMachineDialog({ api, onPaired }) {
  const opener = document.activeElement;
  const dialog = document.createElement("dialog");
  dialog.className = "confirm-dialog pair-dialog";
  dialog.setAttribute("aria-labelledby", "pair-dialog-title");
  dialog.setAttribute("aria-describedby", "pair-dialog-intro");
  const form = el("form", "confirm-dialog-form");
  form.method = "dialog";
  const heading = el("h2", "confirm-dialog-title", "Pair a machine");
  heading.id = "pair-dialog-title";
  form.appendChild(heading);

  const fields = buildPairDialogBody();
  const cancelBtn = Object.assign(el("button", "btn quiet sm", "Cancel"), { type: "button" });
  const submitBtn = Object.assign(el("button", "btn primary sm", "Pair machine"), {
    type: "submit",
    disabled: true,
  });
  const actions = addAll(el("div", "confirm-dialog-actions"), [cancelBtn, submitBtn]);
  addAll(form, [fields.bodyBox, actions]);
  dialog.appendChild(form);

  let closed = false;
  function closeDialog() {
    if (closed) {
      return;
    }
    closed = true;
    if (dialog.open) {
      dialog.close?.("cancel");
    }
    dialog.open = false;
    dialog.remove?.();
    restoreFocus(opener);
  }

  fields.bundleInput.addEventListener("input", () => {
    fields.errorBox.hidden = true;
    fields.errorBox.textContent = "";
    updatePairPreview(fields.bundleInput.value, fields.previewBox, submitBtn, fields.bundleInput);
  });
  updatePairPreview("", fields.previewBox, submitBtn, fields.bundleInput);
  cancelBtn.addEventListener("click", closeDialog);
  dialog.addEventListener("click", (event) => event.target === dialog && closeDialog());
  dialog.addEventListener("cancel", (event) => {
    event.preventDefault();
    closeDialog();
  });
  form.addEventListener("submit", (event) => {
    event.preventDefault();
    submitPairDialog(fields, submitBtn, api, () => {
      closeDialog();
      onPaired?.();
    });
  });

  document.body.appendChild(dialog);
  if (typeof dialog.showModal === "function") {
    dialog.showModal();
  } else {
    dialog.open = true;
  }
  fields.bundleInput.focus?.();
  return dialog;
}

async function copyPairingBundle(bundleText, api, onShowFallback) {
  if (!bundleText) {
    api.showToast?.("Pairing bundle is unavailable on this machine.", "error");
    return;
  }
  const fallback = () => {
    onShowFallback();
    api.showToast?.("Clipboard unavailable; copy the pairing bundle shown below.", "warn");
  };
  const writeText = typeof navigator === "undefined" ? null : navigator.clipboard?.writeText;
  if (typeof writeText !== "function") {
    return fallback();
  }
  try {
    await navigator.clipboard.writeText(bundleText);
    api.showToast?.("Pairing bundle copied to clipboard.", "ok");
  } catch {
    fallback();
  }
}

function buildAutoRotationDetails(autoRot) {
  if (!autoRot) {
    return null;
  }
  const box = el("div", "auto-rotation-details");
  const statusText = autoRot.enabled
    ? autoRot.inProgress
      ? "Checking now"
      : `Enabled (every ${autoRot.pollIntervalMinutes} min)`
    : "Off";
  const parts = [
    [autoRot.enabled ? "say ok" : "muted", statusText],
    autoRot.lastSummary && ["muted", autoRot.lastSummary],
    autoRot.lastCheckedAt && [
      "mono muted",
      `Checked ${new Date(autoRot.lastCheckedAt).toLocaleString()}`,
    ],
    autoRot.lastError && ["say crit", autoRot.lastError],
    autoRot.disabledOrganizations?.length && [
      "say warn",
      `Paused orgs: ${autoRot.disabledOrganizations.join(", ")}`,
    ],
  ];
  for (const part of parts) {
    if (part) {
      box.appendChild(el("span", part[0], part[1]));
    }
  }
  return box;
}

function buildToggleRow(options) {
  const { title, caption, checked, disabled, actionKey, onChange, detailsNode = null } = options;
  toggleSeq += 1;
  const inputId = `fleet-toggle-${toggleSeq}`;
  const captionId = `${inputId}-caption`;
  const row = el("div", "fleet-toggle-row");
  const box = Object.assign(el("input"), {
    type: "checkbox",
    id: inputId,
    checked: Boolean(checked),
    disabled: Boolean(disabled),
  });
  if (actionKey) {
    box.dataset.actionKey = actionKey;
  }
  box.setAttribute("aria-describedby", captionId);
  box.addEventListener("change", () => onChange(box.checked, box));
  const titleLabel = Object.assign(el("label", "fleet-toggle-title", title), { htmlFor: inputId });
  titleLabel.setAttribute("for", inputId);
  const captionEl = Object.assign(el("span", "fleet-toggle-caption", caption), { id: captionId });
  const copy = addAll(el("div", "fleet-toggle-copy"), [titleLabel, captionEl, detailsNode]);
  return addAll(row, [box, copy]);
}

async function runOptimisticPatch(node, revert, runPatch) {
  setBusyAttr(node, true);
  let ok = false;
  try {
    await runPatch(() => {
      ok = true;
    });
  } catch {
    ok = false;
  } finally {
    if (!ok) {
      revert();
    }
    setBusyAttr(node, false);
  }
  return ok;
}

function buildMachineLabelForm(options) {
  const { config, dashboard, api, draftMachineLabel, onDraftMachineLabelChange, onConfigChanged } =
    options;
  const labelForm = el("form", "fleet-label-form");
  const labelInput = el("input");
  labelInput.type = "text";
  labelInput.value = draftMachineLabel ?? config?.machineLabel ?? localMachineLabel(dashboard);
  labelInput.placeholder = "Machine display label";
  labelInput.autocomplete = "off";
  labelInput.setAttribute("data-focus-key", "fleet-machine-label");
  labelInput.addEventListener("input", () => onDraftMachineLabelChange?.(labelInput.value));
  labeled(labelForm, "Machine label", labelInput);
  const saveBtn = el("button", "btn secondary sm", "Save");
  saveBtn.type = "submit";
  saveBtn.dataset.actionKey = "fleet:machine";
  saveBtn.disabled = isControlBusy(api, "fleet:machine");
  labelForm.appendChild(saveBtn);
  labelForm.addEventListener("submit", async (event) => {
    event.preventDefault();
    const trimmed = labelInput.value.trim();
    if (!trimmed) {
      api.showToast?.("Machine label cannot be empty.", "error");
      return;
    }
    setBusyAttr(saveBtn, true);
    try {
      await patchFleetMachine(
        api,
        { label: trimmed },
        reportChange(api, `Machine label updated to ${trimmed}.`, onConfigChanged, () =>
          onDraftMachineLabelChange?.(null),
        ),
      );
    } finally {
      setBusyAttr(saveBtn, false);
    }
  });
  return labelForm;
}

function appendBundleSection(card, config, api, { bundlePreviewOpen, onToggleBundlePreview }) {
  const bundleText = config?.pairingBundle ? JSON.stringify(config.pairingBundle, null, 2) : "";
  const actions = el("div", "bundle-actions");
  const copyBtn = iconTextButton(
    "Copy pairing bundle",
    "key",
    "btn secondary sm icon-inline",
    () => void copyPairingBundle(bundleText, api, () => onToggleBundlePreview?.(true)),
  );
  copyBtn.disabled = !bundleText;
  if (!bundleText) {
    copyBtn.setAttribute("data-base-disabled", "true");
    copyBtn.title = "Pairing bundle unavailable until fleet config loads";
  }
  actions.appendChild(copyBtn);
  if (bundleText) {
    actions.appendChild(
      actionButton(bundlePreviewOpen ? "Hide bundle" : "Show bundle", "btn quiet sm", () =>
        onToggleBundlePreview?.(!bundlePreviewOpen),
      ),
    );
  }
  card.appendChild(actions);
  if (bundlePreviewOpen && bundleText) {
    const preview = el("textarea", "bundle-preview mono");
    preview.readOnly = true;
    preview.value = bundleText;
    preview.setAttribute("aria-label", "Public pairing bundle JSON");
    card.appendChild(preview);
  }
}

export function buildThisMachineCard(options) {
  const { config, dashboard, api, onConfigChanged, onAutomationChanged } = options;
  const card = el("section", "surface-card this-machine-card");
  const head = addAll(el("div", "card-head-row"), [
    el("h2", "card-title", "This machine"),
    el("span", "badge mono", config?.machineId || dashboard?.machineId || "local"),
  ]);
  const kv = addAll(el("dl", "kv-list"), [
    el("dt", null, "Mesh listen address"),
    el("dd", "mono", config?.meshListenAddress || "Not configured"),
  ]);
  addAll(card, [head, buildMachineLabelForm(options), kv]);

  const syncPaused = Boolean(config ? config.syncPaused : dashboard?.syncPaused);
  const autoRotEnabled = Boolean(
    config ? config.apiKeyAutoRotationEnabled : dashboard?.apiKeyAutoRotation?.enabled,
  );
  const toggles = el("div", "fleet-toggles");
  const machineBusy = isControlBusy(api, "fleet:machine");
  const togglePatch = (patch, msg, extra) => (next, box) => {
    const afterChange = () => {
      onConfigChanged?.();
      extra?.();
    };
    const revert = () => {
      box.checked = !next;
    };
    void runOptimisticPatch(box, revert, (markOk) =>
      patchFleetMachine(api, patch(next), reportChange(api, msg(next), afterChange, markOk)),
    );
  };
  toggles.appendChild(
    buildToggleRow({
      title: "Work isolated",
      caption: "Pause peer sync and incoming remote switches; operate fully locally",
      checked: syncPaused,
      disabled: machineBusy,
      actionKey: "fleet:machine",
      onChange: togglePatch(
        (next) => ({ syncPaused: next }),
        (next) => (next ? "Isolated mode enabled; peer sync paused." : "Peer sync resumed."),
      ),
    }),
  );
  toggles.appendChild(
    buildToggleRow({
      title: "Auto-rotate CI API keys",
      caption: "Automatically rotate exhausted CI API keys on this machine",
      checked: autoRotEnabled,
      disabled: machineBusy,
      actionKey: "fleet:machine",
      onChange: togglePatch(
        (next) => ({ apiKeyAutoRotationEnabled: next }),
        (next) => `Auto-rotate CI API keys ${next ? "enabled" : "disabled"} on this machine.`,
        onAutomationChanged,
      ),
      detailsNode: buildAutoRotationDetails(dashboard?.apiKeyAutoRotation),
    }),
  );
  card.appendChild(toggles);
  appendBundleSection(card, config, api, options);
  return card;
}

function peerStatusText(peer, at) {
  if (peer.paused) {
    return "Paused";
  }
  const rel = compactAgo(peer.online ? peer.lastSyncedAt || peer.lastSeenAt : peer.lastSeenAt, at);
  if (peer.online) {
    return rel ? `Synced ${rel}` : "Online";
  }
  return rel ? `Offline \u00b7 last seen ${rel}` : "Offline \u00b7 not synced yet";
}

const RANK_PEER_IDLE = 1;
const RANK_PARKED_IDLE = 2;
const RANK_OTHER_IDLE = 3;
const RANK_LIVE_WITH_SESSION = 4;
const RANK_LIVE_ONLY = 5;

function scoreRemoteCandidate(account, ctx) {
  if (ctx.preferredEmail && account.email === ctx.preferredEmail) {
    return 0;
  }
  const onPeer = isLoggedInOnPeer(account, ctx.peerId, ctx.peerLabel);
  const hasParked = Boolean(account.hasCredentials && Number(account.parkedSessionCount || 0) > 0);
  if (isActiveOnAnyLane(account, ctx.dashboard, ctx.sides)) {
    return hasParked || onPeer ? RANK_LIVE_WITH_SESSION : RANK_LIVE_ONLY;
  }
  return onPeer ? RANK_PEER_IDLE : hasParked ? RANK_PARKED_IDLE : RANK_OTHER_IDLE;
}

function rankRemoteCandidates(candidates, preferredEmail, peer, dashboard, sides) {
  const ctx = {
    preferredEmail,
    peerId: peerMachineId(peer),
    peerLabel: peer.label || "",
    dashboard,
    sides,
  };
  return candidates
    .map((account) => ({
      account,
      score: scoreRemoteCandidate(account, ctx),
      room: headroom(account) ?? -1,
    }))
    .sort((a, b) => a.score - b.score || b.room - a.room)
    .map((entry) => entry.account);
}

function isRemoteHandoffCandidate(candidate, peer, side) {
  const peerId = peerMachineId(peer);
  const target = findRemoteTargetForSide(candidate, peerId, side.side);
  if (target) {
    return target.state === "handoff";
  }
  return (
    !isLoggedInOnPeer(candidate, peerId, peer.label) &&
    Boolean(candidate.hasCredentials && Number(candidate.parkedSessionCount || 0) > 0)
  );
}

function formatRemoteCandidateOption(candidate, accounts, peer, side, at) {
  const prefix = isRemoteHandoffCandidate(candidate, peer, side) ? "\u2199 " : "";
  const parts = [`${prefix}${uniqueName(candidate, accounts)}`];
  const room = headroom(candidate);
  if (room !== null) {
    parts.push(`${room}% left`);
  }
  const weekly = (candidate?.usage?.limits || []).find((limit) => limit.kind === "weekly_all");
  const resetAt =
    candidate?.nextResetAt || (weekly?.resetsAt && !weekly.windowReset ? weekly.resetsAt : null);
  if (resetAt && Date.parse(resetAt) > at) {
    parts.push(compactResetSpan(secondsUntil(resetAt, at)));
  }
  return parts.join(" \u00b7 ");
}

function appendRemoteSwitchControls(ctrl, options) {
  const { peer, side, rawCandidates, accounts, dashboard, sides, policy, at, api } = options;
  const preferred = bestRemoteCandidate({
    peer,
    side,
    accounts,
    dashboard,
    sides,
    at,
    staleThresholdMinutes: policy?.staleThresholdMinutes,
  });
  const ranked = rankRemoteCandidates(
    rawCandidates,
    preferred?.email || null,
    peer,
    dashboard,
    sides,
  );
  const select = el("select", "remote-side-select");
  select.setAttribute("aria-label", `Switch target for ${peer.label} ${shortSideLabel(side.side)}`);
  for (const candidate of ranked) {
    addOption(
      select,
      candidate.email,
      formatRemoteCandidateOption(candidate, accounts, peer, side, at),
    );
  }
  const targetKey = `${peer.machine}:${side.side}`;
  const saved = options.selectedRemoteTargets?.get(targetKey);
  const validSaved = saved && ranked.find((candidate) => sameEmail(candidate.email, saved))?.email;
  if (saved && !validSaved) {
    options.selectedRemoteTargets?.delete(targetKey);
  }
  select.value = validSaved || preferred?.email || ranked[0].email;
  const swBtn = actionButton("Switch", "btn secondary sm", () => {
    const targetEmail = select.value;
    const okText = `Switched ${peer.label} \u00b7 ${shortSideLabel(side.side)} to ${targetEmail}.`;
    void switchRemotePeerSide(
      api,
      peer.machine,
      side.side,
      targetEmail,
      reportChange(api, okText, options.onConfigChanged),
    );
  });
  swBtn.setAttribute("aria-label", `Switch ${peer.label} ${shortSideLabel(side.side)}`);
  const syncSwitchKey = () => {
    const key = peerSwitchActionKey(peer.machine, side.side, select.value);
    swBtn.dataset.actionKey = key;
    swBtn.disabled = isControlBusy(api, key);
  };
  select.addEventListener("change", () => {
    options.selectedRemoteTargets?.set(targetKey, select.value);
    syncSwitchKey();
  });
  syncSwitchKey();
  ctrl.appendChild(select);
  ctrl.appendChild(swBtn);
}

function buildRemoteReleaseButton(peer, side, accounts, api, onConfigChanged) {
  const acct = (accounts || []).find((candidate) => sameEmail(candidate.email, side.liveAccount));
  const holdingName = acct ? uniqueName(acct, accounts) : side.liveAccount;
  const relBtn = actionButton("Release", "btn quiet sm", () => {
    void confirmAndReleaseRemoteSide({
      machineId: peer.machine,
      machineLabel: peer.label || peer.machine,
      side: side.side,
      accountName: holdingName,
      api,
      onDone: (res) => res.ok && onConfigChanged?.(),
    });
  });
  return wireActionBtn(
    relBtn,
    api,
    `release:${peer.machine}:${side.side}`,
    `Release ${peer.label} ${shortSideLabel(side.side)}`,
  );
}

function buildRemoteSideControls(options) {
  const { peer, side, accounts, syncPaused, api } = options;
  const row = el("div", "remote-side-line");
  const sideOnline = Boolean(peer.online && !peer.paused && side.online);
  const liveText = side.liveAccount || (sideOnline ? "Holding nothing" : "Offline");
  row.appendChild(
    addAll(el("div", "remote-side-info"), [
      decorativeDot(sideOnline ? (side.liveAccount ? "ok" : "idle") : "offline"),
      el("strong", null, shortSideLabel(side.side)),
      el("span", "muted", liveText),
    ]),
  );

  const canOperate = sideOnline && peer.scope === "fullOperator" && !syncPaused;
  if (!canOperate) {
    return row;
  }
  const rawCandidates = (accounts || []).filter(
    (acct) => !sameEmail(acct.email, side.liveAccount) && !acct.roster?.paused,
  );
  const canRelease = canReleaseRemoteLane(peer, side, accounts || [], canOperate);
  if (!rawCandidates.length && !canRelease) {
    return row;
  }
  const ctrl = el("div", canRelease ? "remote-side-switch" : "remote-side-switch no-release");
  if (rawCandidates.length) {
    appendRemoteSwitchControls(ctrl, { ...options, rawCandidates });
  }
  if (canRelease) {
    ctrl.appendChild(buildRemoteReleaseButton(peer, side, accounts, api, options.onConfigChanged));
  }
  row.appendChild(ctrl);
  return row;
}

function buildScopeSelector(peer, api, onConfigChanged, onClearTestResult) {
  const select = wireActionBtn(
    el("select", "remote-peer-scope"),
    api,
    peerPatchActionKey(peer.machine),
    `Trust scope for ${peer.label}`,
  );
  const choices = INLINE_SCOPE_CHOICES.slice();
  if (peer.scope && !choices.some(([val]) => val === peer.scope)) {
    choices.push([peer.scope, peer.scope]);
  }
  for (const [val, label] of choices) {
    addOption(select, val, label);
  }
  let currentScope = peer.scope || "fullOperator";
  select.value = currentScope;
  select.addEventListener("change", async () => {
    const nextScope = select.value;
    const ok = await runOptimisticPatch(
      select,
      () => {
        select.value = currentScope;
      },
      (markOk) =>
        patchRemotePeer(
          api,
          peer.machine,
          { scope: nextScope },
          reportChange(api, `Updated trust scope for ${peer.label}.`, onConfigChanged, () => {
            markOk();
            onClearTestResult?.(peer.machine);
          }),
        ),
    );
    if (ok) {
      currentScope = nextScope;
    }
  });
  return select;
}

function buildPeerIdentityBox(peer, at, testOutcome) {
  const ver = peer.appVersion
    ? Object.assign(el("span", "badge mono", shortVersion(peer.appVersion)), {
        title: peer.appVersion,
      })
    : null;
  const titleLine = addAll(el("div", "peer-title-line"), [
    decorativeDot(peer.paused ? "paused" : peer.online ? "ok" : "warn"),
    el("strong", null, peer.label || peer.machine),
    el("span", "badge mono", peer.machine),
    ver,
    peer.versionDrift && el("span", "badge drift", "Version drift"),
  ]);
  return addAll(el("div", "remote-peer-id"), [
    titleLine,
    el("p", "muted", peerStatusText(peer, at)),
    peer.lastSyncError && el("p", "say crit", peer.lastSyncError),
    testOutcome && el("p", `say ${testOutcome.kind}`, testOutcome.text),
  ]);
}

function formatPeerTestOutcome(data) {
  if (data.reachable) {
    const ver = data.appVersion ? ` \u00b7 ${shortVersion(data.appVersion)}` : "";
    return { kind: "ok", text: `Reachable (${data.latencyMs} ms${ver})` };
  }
  return {
    kind: "crit",
    text: `Unreachable: ${data.error || `HTTP ${data.statusCode || "error"}`}`,
  };
}

function buildPeerTestButton(peer, api, onTestResult) {
  const peerName = peer.label || peer.machine;
  const testBtn = actionButton("Test", "btn secondary sm", async () => {
    setBusyAttr(testBtn, true);
    try {
      const res = await testRemotePeer(api, peer.machine);
      if (!res || res.skipped || res.failed) {
        return;
      }
      const outcome = res.ok
        ? formatPeerTestOutcome(res.body)
        : { kind: "crit", text: refused(res.body) };
      onTestResult?.(peer.machine, outcome);
      api.showToast?.(
        res.ok ? `${peerName}: ${outcome.text}` : outcome.text,
        outcome.kind === "ok" ? "ok" : "error",
      );
    } finally {
      setBusyAttr(testBtn, false);
    }
  });
  return wireActionBtn(testBtn, api, peerTestActionKey(peer.machine), `Test ${peerName}`);
}

function buildPeerPauseButton(peer, api, onConfigChanged, onClearTestResult) {
  const label = peer.paused ? "Resume" : "Pause";
  const peerName = peer.label || peer.machine;
  const pauseBtn = actionButton(label, "btn secondary sm", () => {
    const okText = `${peer.paused ? "Resumed" : "Paused"} sync with ${peerName}.`;
    const onDone = reportChange(api, okText, onConfigChanged, () =>
      onClearTestResult?.(peer.machine),
    );
    void patchRemotePeer(api, peer.machine, { paused: !peer.paused }, onDone);
  });
  return wireActionBtn(pauseBtn, api, peerPatchActionKey(peer.machine), `${label} ${peerName}`);
}

function buildPeerRemoveButton(peer, api, onConfigChanged, onClearTestResult) {
  const peerName = peer.label || peer.machine;
  const removeBtn = actionButton("Unpair", "btn danger sm", async () => {
    const ask = api.confirm || confirmAction;
    const ok = await ask({
      title: `Unpair ${peerName}?`,
      body: `Unpair ${peerName} (${peer.machine}) from this machine. Accounts and local credentials on both machines stay untouched.`,
      confirmLabel: "Unpair machine",
      tone: "danger",
    });
    if (ok) {
      const onDone = reportChange(api, `Unpaired ${peerName}.`, onConfigChanged, () =>
        onClearTestResult?.(peer.machine),
      );
      void deleteRemotePeer(api, peer.machine, onDone);
    }
  });
  return wireActionBtn(removeBtn, api, peerDeleteActionKey(peer.machine), `Unpair ${peerName}`);
}

function buildPairedPeerRow(options) {
  const { peer, at, api, testOutcome, onTestResult, onClearTestResult, onConfigChanged } = options;
  const li = el("li", "remote-peer-row");
  const head = el("div", "remote-peer-head");
  const controls = addAll(el("div", "remote-peer-controls"), [
    buildScopeSelector(peer, api, onConfigChanged, onClearTestResult),
    buildPeerTestButton(peer, api, onTestResult),
    buildPeerPauseButton(peer, api, onConfigChanged, onClearTestResult),
    buildPeerRemoveButton(peer, api, onConfigChanged, onClearTestResult),
  ]);
  addAll(head, [buildPeerIdentityBox(peer, at, testOutcome), controls]);
  li.appendChild(head);

  const liveSides = peer.liveSides || [];
  if (liveSides.length) {
    const sidesList = el("div", "remote-sides-list");
    for (const side of liveSides) {
      sidesList.appendChild(buildRemoteSideControls({ ...options, side }));
    }
    li.appendChild(sidesList);
  }
  return li;
}

function mergeLivePeer(cfgPeer, livePeer) {
  if (!livePeer) {
    return cfgPeer;
  }
  return {
    ...cfgPeer,
    online: Boolean(livePeer.online),
    lastSeenAt: livePeer.lastSeenAt ?? cfgPeer.lastSeenAt,
    lastSyncedAt: livePeer.lastSyncedAt ?? cfgPeer.lastSyncedAt,
    lastSyncError: livePeer.lastSyncError ?? null,
    appVersion: livePeer.version ?? cfgPeer.appVersion,
    versionDrift: Boolean(livePeer.versionDrift),
    liveSides: Array.isArray(livePeer.sides) ? livePeer.sides : cfgPeer.liveSides || [],
  };
}

function normalizePeersFromSources(config, dashboard) {
  const liveById = new Map(
    (dashboard?.remotePeers || [])
      .map((peer) => [peerMachineId(peer).toLowerCase(), peer])
      .filter(([key]) => Boolean(key)),
  );
  if (Array.isArray(config?.remotePeers)) {
    return config.remotePeers.map((peer) =>
      mergeLivePeer(peer, liveById.get(peerMachineId(peer).toLowerCase())),
    );
  }
  return (dashboard?.remotePeers || []).map((peer) =>
    mergeLivePeer(
      {
        machine: peerMachineId(peer),
        label: peer.label,
        scope:
          peer.scope || ((peer.canRemoteSwitch ?? true) ? "fullOperator" : "readOnlyTelemetry"),
        paused: Boolean(peer.paused),
      },
      peer,
    ),
  );
}

export function buildPairedMachinesCard(options) {
  const { config, dashboard, api, testResults, onClearTestResult, onConfigChanged } = options;
  const syncPaused = Boolean(config ? config.syncPaused : dashboard?.syncPaused);
  const peers = normalizePeersFromSources(config, dashboard);
  const card = el("section", "surface-card paired-machines-card");
  const head = el("div", "card-head-row");
  head.appendChild(el("h2", "card-title", "Paired machines"));

  const actions = el("div", "header-actions");
  const syncBtn = iconTextButton("Sync now", "refresh", "btn secondary sm icon-inline", () => {
    void syncAllPeers(api, (res) => {
      if (!res.ok) {
        api.showToast?.(refused(res.body), "error");
        return;
      }
      const msg = summarizeSyncAll(res.body);
      api.showToast?.(msg.text, msg.kind);
      onClearTestResult?.(null);
      onConfigChanged?.();
    });
  });
  syncBtn.dataset.actionKey = "fleet:sync-all";
  const syncBlocked = syncPaused || peers.length === 0;
  syncBtn.disabled = isControlBusy(api, "fleet:sync-all") || syncBlocked;
  if (syncBlocked) {
    syncBtn.setAttribute("data-base-disabled", "true");
    syncBtn.title = syncPaused
      ? "Peer sync is paused in isolated mode"
      : "Pair at least one machine to sync";
  }
  actions.appendChild(syncBtn);

  const pairBtn = iconTextButton("Pair a machine", "plus", "btn primary sm icon-inline", () =>
    openPairMachineDialog({ api, onPaired: onConfigChanged }),
  );
  pairBtn.disabled = api.isBusy();
  actions.appendChild(pairBtn);
  head.appendChild(actions);
  card.appendChild(head);

  if (!peers.length) {
    card.appendChild(
      el(
        "p",
        "muted",
        "No remote machines paired yet. Copy a pairing bundle on another machine and click Pair a machine.",
      ),
    );
    return card;
  }

  const list = el("ul", "paired-peer-list");
  list.dataset.scrollKey = "fleet-paired-peers";
  const shared = {
    ...options,
    accounts: dashboard?.accounts || [],
    sides: options.sides || [],
    syncPaused,
  };
  for (const peer of peers) {
    list.appendChild(
      buildPairedPeerRow({
        ...shared,
        peer,
        testOutcome: testResults?.[peer.machine] || null,
      }),
    );
  }
  card.appendChild(list);
  return card;
}
