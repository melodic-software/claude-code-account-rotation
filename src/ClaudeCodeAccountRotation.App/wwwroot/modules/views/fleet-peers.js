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

function reportChange(api, okText, onConfigChanged) {
  return (res) => {
    toastResult(api, res, okText);
    if (res.ok) {
      onConfigChanged?.();
    }
  };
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
    return { text: "Peer sync is paused (Isolated mode).", kind: "warn" };
  }
  const results = Array.isArray(body?.peers) ? body.peers : [];
  if (!results.length) {
    return { text: "No active paired machines to sync.", kind: "ok" };
  }
  const okCount = results.filter((item) => item.synced).length;
  const failCount = results.filter((item) => !item.synced && !item.skipped).length;
  if (failCount === 0) {
    return {
      text: `Synced ${okCount} paired ${okCount === 1 ? "machine" : "machines"}.`,
      kind: "ok",
    };
  }
  return {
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
  previewBox.appendChild(el("strong", null, `${label} (${machine})`));
  previewBox.appendChild(el("span", "mono", baseUrl));
  const PINNED_KEY_PREVIEW_LEN = 32;
  previewBox.appendChild(
    el("span", "mono muted", `Key: ${pinnedPublicKey.slice(0, PINNED_KEY_PREVIEW_LEN)}...`),
  );
  submitBtn.disabled = false;
  return parsed.bundle;
}

function openPairMachineDialog(options) {
  const { api, onPaired } = options;
  const opener = document.activeElement;
  const dialog = document.createElement("dialog");
  dialog.className = "confirm-dialog pair-dialog";
  dialog.setAttribute("aria-labelledby", "pair-dialog-title");

  const form = el("form", "confirm-dialog-form");
  form.method = "dialog";
  const heading = el("h2", "confirm-dialog-title", "Pair a machine");
  heading.id = "pair-dialog-title";
  form.appendChild(heading);
  form.appendChild(
    el(
      "p",
      "muted",
      "Paste the public pairing bundle copied from another machine's Fleet view. Private keys never leave a host.",
    ),
  );

  const BUNDLE_TEXTAREA_ROWS = 5;
  const bundleInput = el("textarea", "mono");
  bundleInput.rows = BUNDLE_TEXTAREA_ROWS;
  bundleInput.placeholder =
    '{"machine":"laptop-01","label":"Laptop","baseUrl":"https://peer-a.example.test:48215","pinnedPublicKey":"v1:..."}';
  bundleInput.setAttribute("aria-label", "Pairing bundle JSON");
  labeled(form, "Pairing bundle JSON", bundleInput);

  const previewBox = el("div", "pair-preview");
  form.appendChild(previewBox);

  const labelInput = el("input");
  labelInput.type = "text";
  labelInput.placeholder = "Leave blank to use the bundle label";
  labelInput.autocomplete = "off";
  labeled(form, "Custom display label (optional)", labelInput);

  const scopeSelect = el("select");
  scopeSelect.setAttribute("aria-label", "Trust scope");
  for (const [val, text] of SCOPE_CHOICES) {
    addOption(scopeSelect, val, text);
  }
  scopeSelect.value = "fullOperator";
  labeled(form, "Trust scope", scopeSelect);

  const errorBox = el("p", "field-error");
  errorBox.setAttribute("role", "alert");
  errorBox.hidden = true;
  form.appendChild(errorBox);

  const actions = el("div", "confirm-dialog-actions");
  const cancelBtn = el("button", "btn quiet sm", "Cancel");
  cancelBtn.type = "button";
  const submitBtn = el("button", "btn primary sm", "Pair machine");
  submitBtn.type = "submit";
  submitBtn.disabled = true;
  actions.appendChild(cancelBtn);
  actions.appendChild(submitBtn);
  form.appendChild(actions);
  dialog.appendChild(form);

  let closed = false;
  function closeDialog() {
    if (closed) {
      return;
    }
    closed = true;
    if (typeof dialog.close === "function") {
      try {
        dialog.close("cancel");
      } catch {
        dialog.open = false;
      }
    } else {
      dialog.open = false;
    }
    dialog.remove?.();
    restoreFocus(opener);
  }

  bundleInput.addEventListener("input", () => {
    errorBox.hidden = true;
    errorBox.textContent = "";
    updatePairPreview(bundleInput.value, previewBox, submitBtn, bundleInput);
  });
  updatePairPreview("", previewBox, submitBtn, bundleInput);

  cancelBtn.addEventListener("click", closeDialog);
  dialog.addEventListener("click", (event) => {
    if (event.target === dialog) {
      closeDialog();
    }
  });
  dialog.addEventListener("cancel", (event) => {
    event.preventDefault();
    closeDialog();
  });

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const parsed = updatePairPreview(bundleInput.value, previewBox, submitBtn, bundleInput);
    if (!parsed) {
      return;
    }
    submitBtn.disabled = true;
    errorBox.hidden = true;
    let pairedOk = false;
    await pairRemotePeer(
      api,
      bundleInput.value,
      { scope: scopeSelect.value, label: labelInput.value.trim() || undefined },
      (res) => {
        if (!res.ok) {
          const msg = refused(res.body);
          errorBox.textContent = msg;
          errorBox.hidden = false;
          api.showToast?.(msg, "error");
          return;
        }
        pairedOk = true;
        const peerLabel = res.body?.peer?.label || parsed.label;
        const msg = summarizeInitialSync(peerLabel, res.body?.initialSync);
        const kind = res.body?.initialSync?.error ? "warn" : "ok";
        api.showToast?.(msg, kind);
      },
    );
    if (pairedOk) {
      closeDialog();
      onPaired?.();
    } else {
      submitBtn.disabled = false;
    }
  });

  document.body.appendChild(dialog);
  if (typeof dialog.showModal === "function") {
    dialog.showModal();
  } else {
    dialog.open = true;
  }
  bundleInput.focus?.();
  return dialog;
}

async function copyPairingBundle(bundleText, api, onShowFallback) {
  if (!bundleText) {
    api.showToast?.("Pairing bundle is unavailable on this machine.", "error");
    return;
  }
  const showFallback = () => {
    onShowFallback();
    api.showToast?.("Clipboard unavailable; copy the pairing bundle shown below.", "warn");
  };
  const clipboard = typeof navigator === "undefined" ? null : navigator.clipboard;
  if (typeof clipboard?.writeText !== "function") {
    showFallback();
    return;
  }
  try {
    await clipboard.writeText(bundleText);
    api.showToast?.("Pairing bundle copied to clipboard.", "ok");
  } catch {
    showFallback();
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
  box.appendChild(el("span", autoRot.enabled ? "say ok" : "muted", statusText));
  if (autoRot.lastSummary) {
    box.appendChild(el("span", "muted", autoRot.lastSummary));
  }
  if (autoRot.lastCheckedAt) {
    box.appendChild(
      el("span", "mono muted", `Checked ${new Date(autoRot.lastCheckedAt).toLocaleString()}`),
    );
  }
  if (autoRot.lastError) {
    box.appendChild(el("span", "say crit", autoRot.lastError));
  }
  if (autoRot.disabledOrganizations?.length) {
    box.appendChild(
      el("span", "say warn", `Paused orgs: ${autoRot.disabledOrganizations.join(", ")}`),
    );
  }
  return box;
}

function buildToggleRow(options) {
  const { title, caption, checked, disabled, onChange, detailsNode } = options;
  const row = el("label", "fleet-toggle-row");
  const box = el("input");
  box.type = "checkbox";
  box.checked = Boolean(checked);
  box.disabled = Boolean(disabled);
  box.addEventListener("change", () => onChange(box.checked));
  row.appendChild(box);
  const copy = el("div", "fleet-toggle-copy");
  copy.appendChild(el("span", "fleet-toggle-title", title));
  copy.appendChild(el("span", "fleet-toggle-caption", caption));
  if (detailsNode) {
    copy.appendChild(detailsNode);
  }
  row.appendChild(copy);
  return row;
}

export function buildThisMachineCard(options) {
  const {
    config,
    dashboard,
    api,
    onConfigChanged,
    onAutomationChanged,
    bundlePreviewOpen,
    onToggleBundlePreview,
  } = options;
  const card = el("section", "surface-card this-machine-card");
  const head = el("div", "card-head-row");
  head.appendChild(el("h2", "card-title", "This machine"));
  const machineId = config?.machineId || dashboard?.machineId || "local";
  head.appendChild(el("span", "badge mono", machineId));
  card.appendChild(head);

  const labelForm = el("form", "fleet-label-form");
  const labelInput = el("input");
  labelInput.type = "text";
  labelInput.value = config?.machineLabel || localMachineLabel(dashboard);
  labelInput.placeholder = "Machine display label";
  labelInput.autocomplete = "off";
  labelInput.setAttribute("data-focus-key", "fleet-machine-label");
  labeled(labelForm, "Machine label", labelInput);
  const saveLabelBtn = el("button", "btn secondary sm", "Save");
  saveLabelBtn.type = "submit";
  saveLabelBtn.disabled = api.isBusy();
  labelForm.appendChild(saveLabelBtn);
  labelForm.addEventListener("submit", async (event) => {
    event.preventDefault();
    const trimmed = labelInput.value.trim();
    if (!trimmed) {
      api.showToast?.("Machine label cannot be empty.", "error");
      return;
    }
    await patchFleetMachine(
      api,
      { label: trimmed },
      reportChange(api, `Machine label updated to ${trimmed}.`, onConfigChanged),
    );
  });
  card.appendChild(labelForm);

  const kv = el("dl", "kv-list");
  kv.appendChild(el("dt", null, "Mesh listen address"));
  kv.appendChild(el("dd", "mono", config?.meshListenAddress || "Not configured"));
  card.appendChild(kv);

  const syncPaused = Boolean(config ? config.syncPaused : dashboard?.syncPaused);
  const autoRotEnabled = Boolean(
    config ? config.apiKeyAutoRotationEnabled : dashboard?.apiKeyAutoRotation?.enabled,
  );
  const toggles = el("div", "fleet-toggles");
  toggles.appendChild(
    buildToggleRow({
      title: "Work isolated",
      caption: "Pause peer sync and incoming remote switches; operate fully locally",
      checked: syncPaused,
      disabled: api.isBusy(),
      onChange: (nextPaused) => {
        const okText = nextPaused
          ? "Isolated mode enabled; peer sync paused."
          : "Peer sync resumed.";
        void patchFleetMachine(
          api,
          { syncPaused: nextPaused },
          reportChange(api, okText, onConfigChanged),
        );
      },
    }),
  );
  toggles.appendChild(
    buildToggleRow({
      title: "API key auto-rotation",
      caption: "Automatically rotate exhausted CI API keys on this machine",
      checked: autoRotEnabled,
      disabled: api.isBusy(),
      onChange: (nextEnabled) => {
        const okText = nextEnabled
          ? "API key auto-rotation enabled on this machine."
          : "API key auto-rotation disabled on this machine.";
        void patchFleetMachine(
          api,
          { apiKeyAutoRotationEnabled: nextEnabled },
          reportChange(api, okText, () => {
            onConfigChanged?.();
            onAutomationChanged?.();
          }),
        );
      },
      detailsNode: buildAutoRotationDetails(dashboard?.apiKeyAutoRotation),
    }),
  );
  card.appendChild(toggles);

  const bundleText = config?.pairingBundle ? JSON.stringify(config.pairingBundle, null, 2) : "";
  const bundleActions = el("div", "bundle-actions");
  const copyBtn = iconTextButton(
    "Copy pairing bundle",
    "key",
    "btn secondary sm icon-inline",
    () => {
      void copyPairingBundle(bundleText, api, () => onToggleBundlePreview?.(true));
    },
  );
  copyBtn.disabled = !bundleText;
  bundleActions.appendChild(copyBtn);

  if (bundleText) {
    bundleActions.appendChild(
      actionButton(bundlePreviewOpen ? "Hide bundle" : "Show bundle", "btn quiet sm", () =>
        onToggleBundlePreview?.(!bundlePreviewOpen),
      ),
    );
  }
  card.appendChild(bundleActions);

  if (bundlePreviewOpen && bundleText) {
    const preview = el("textarea", "bundle-preview mono");
    preview.readOnly = true;
    preview.value = bundleText;
    preview.setAttribute("aria-label", "Public pairing bundle JSON");
    card.appendChild(preview);
  }
  return card;
}

function peerStatusText(peer, at) {
  if (peer.paused) {
    return "Paused";
  }
  if (peer.online) {
    const rel = compactAgo(peer.lastSyncedAt || peer.lastSeenAt, at);
    return rel ? `Synced ${rel}` : "Online";
  }
  const seen = compactAgo(peer.lastSeenAt, at);
  return seen ? `Offline \u00b7 last seen ${seen}` : "Offline \u00b7 not synced yet";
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
  const liveAnywhere = isActiveOnAnyLane(account, ctx.dashboard, ctx.sides);
  const onPeer = isLoggedInOnPeer(account, ctx.peerId, ctx.peerLabel);
  const hasParked = Boolean(account.hasCredentials && Number(account.parkedSessionCount || 0) > 0);
  if (liveAnywhere) {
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

function candidateResetAt(account) {
  if (account?.nextResetAt) {
    return account.nextResetAt;
  }
  const weekly = (account?.usage?.limits || []).find((limit) => limit.kind === "weekly_all");
  return weekly?.resetsAt && !weekly.windowReset ? weekly.resetsAt : null;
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
  const name = uniqueName(candidate, accounts);
  const prefix = isRemoteHandoffCandidate(candidate, peer, side) ? "\u2199 " : "";
  const parts = [`${prefix}${name}`];
  const room = headroom(candidate);
  if (room !== null) {
    parts.push(`${room}% left`);
  }
  const resetAt = candidateResetAt(candidate);
  if (resetAt && Date.parse(resetAt) > at) {
    parts.push(compactResetSpan(secondsUntil(resetAt, at)));
  }
  return parts.join(" \u00b7 ");
}

function appendRemoteSwitchControls(ctrl, options) {
  const {
    peer,
    side,
    rawCandidates,
    accounts,
    dashboard,
    sides,
    policy,
    at,
    api,
    selectedRemoteTargets,
    onConfigChanged,
  } = options;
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
  const saved = selectedRemoteTargets?.get(targetKey);
  const validSaved = saved && ranked.find((candidate) => sameEmail(candidate.email, saved))?.email;
  if (saved && !validSaved) {
    selectedRemoteTargets?.delete(targetKey);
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
      reportChange(api, okText, onConfigChanged),
    );
  });
  const syncSwitchKey = () => {
    const key = peerSwitchActionKey(peer.machine, side.side, select.value);
    swBtn.dataset.actionKey = key;
    swBtn.disabled = Boolean(api.isActionInFlight?.(key) || api.isBusy());
  };
  select.addEventListener("change", () => {
    selectedRemoteTargets?.set(targetKey, select.value);
    syncSwitchKey();
  });
  syncSwitchKey();
  ctrl.appendChild(select);
  ctrl.appendChild(swBtn);
}

function buildRemoteReleaseButton(peer, side, accounts, api, onConfigChanged) {
  const acct = (accounts || []).find((candidate) => sameEmail(candidate.email, side.liveAccount));
  const holdingName = acct ? uniqueName(acct, accounts) : side.liveAccount;
  const relActionKey = `release:${peer.machine}:${side.side}`;
  const relBtn = actionButton("Release", "btn quiet sm", () => {
    void confirmAndReleaseRemoteSide({
      machineId: peer.machine,
      machineLabel: peer.label || peer.machine,
      side: side.side,
      accountName: holdingName,
      api,
      onDone: (res) => {
        if (res.ok) {
          onConfigChanged?.();
        }
      },
    });
  });
  relBtn.dataset.actionKey = relActionKey;
  relBtn.disabled = Boolean(api.isActionInFlight?.(relActionKey) || api.isBusy());
  relBtn.setAttribute("aria-label", `Release ${peer.label} ${shortSideLabel(side.side)}`);
  return relBtn;
}

function buildRemoteSideControls(options) {
  const {
    peer,
    side,
    accounts,
    dashboard,
    sides,
    policy,
    syncPaused,
    at,
    api,
    selectedRemoteTargets,
    onConfigChanged,
  } = options;
  const row = el("div", "remote-side-line");
  const info = el("div", "remote-side-info");
  const sideOnline = Boolean(peer.online && !peer.paused && side.online);
  const dotCls = sideOnline ? (side.liveAccount ? "ok" : "idle") : "offline";
  info.appendChild(el("span", `dot ${dotCls}`));
  info.appendChild(el("strong", null, shortSideLabel(side.side)));
  const liveText = side.liveAccount || (sideOnline ? "Holding nothing" : "Offline");
  info.appendChild(el("span", "muted", liveText));
  row.appendChild(info);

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
    appendRemoteSwitchControls(ctrl, {
      peer,
      side,
      rawCandidates,
      accounts,
      dashboard,
      sides,
      policy,
      at,
      api,
      selectedRemoteTargets,
      onConfigChanged,
    });
  }
  if (canRelease) {
    ctrl.appendChild(buildRemoteReleaseButton(peer, side, accounts, api, onConfigChanged));
  }
  row.appendChild(ctrl);
  return row;
}

function buildScopeSelector(peer, api, onConfigChanged) {
  const select = el("select", "remote-peer-scope");
  select.setAttribute("aria-label", `Trust scope for ${peer.label}`);
  const choices = INLINE_SCOPE_CHOICES.slice();
  if (peer.scope && !choices.some(([val]) => val === peer.scope)) {
    choices.push([peer.scope, peer.scope]);
  }
  for (const [val, label] of choices) {
    addOption(select, val, label);
  }
  select.value = peer.scope || "fullOperator";
  select.disabled = api.isBusy();
  select.addEventListener("change", () => {
    void patchRemotePeer(
      api,
      peer.machine,
      { scope: select.value },
      reportChange(api, `Updated trust scope for ${peer.label}.`, onConfigChanged),
    );
  });
  return select;
}

function buildPeerIdentityBox(peer, at, testOutcome) {
  const idBox = el("div", "remote-peer-id");
  const titleLine = el("div", "peer-title-line");
  const dotCls = peer.paused ? "paused" : peer.online ? "ok" : "warn";
  titleLine.appendChild(el("span", `dot ${dotCls}`));
  titleLine.appendChild(el("strong", null, peer.label || peer.machine));
  titleLine.appendChild(el("span", "badge mono", peer.machine));
  if (peer.appVersion) {
    const ver = el("span", "badge mono", shortVersion(peer.appVersion));
    ver.title = peer.appVersion;
    titleLine.appendChild(ver);
  }
  if (peer.versionDrift) {
    titleLine.appendChild(el("span", "badge drift", "Version drift"));
  }
  idBox.appendChild(titleLine);
  idBox.appendChild(el("p", "muted", peerStatusText(peer, at)));
  if (peer.lastSyncError) {
    idBox.appendChild(el("p", "say crit", peer.lastSyncError));
  }
  if (testOutcome) {
    idBox.appendChild(el("p", `say ${testOutcome.kind}`, testOutcome.text));
  }
  return idBox;
}

function formatPeerTestOutcome(data) {
  if (data.reachable) {
    const ver = data.appVersion ? ` \u00b7 ${shortVersion(data.appVersion)}` : "";
    return { kind: "ok", text: `Reachable (${data.latencyMs} ms${ver})` };
  }
  const reason = data.error || `HTTP ${data.statusCode || "error"}`;
  return { kind: "crit", text: `Unreachable: ${reason}` };
}

function buildPeerTestButton(peer, api, onTestResult) {
  const testKey = peerTestActionKey(peer.machine);
  const testBtn = actionButton("Test", "btn secondary sm", async () => {
    testBtn.disabled = true;
    const res = await testRemotePeer(api, peer.machine);
    testBtn.disabled = false;
    if (!res || res.skipped || res.failed) {
      return;
    }
    if (!res.ok) {
      const msg = refused(res.body);
      onTestResult?.(peer.machine, { kind: "crit", text: msg });
      api.showToast?.(msg, "error");
      return;
    }
    const outcome = formatPeerTestOutcome(res.body);
    onTestResult?.(peer.machine, outcome);
    api.showToast?.(`${peer.label}: ${outcome.text}`, outcome.kind === "ok" ? "ok" : "error");
  });
  testBtn.dataset.actionKey = testKey;
  testBtn.disabled = Boolean(api.isActionInFlight?.(testKey) || api.isBusy());
  return testBtn;
}

function buildPeerPauseButton(peer, api, onConfigChanged) {
  const patchKey = peerPatchActionKey(peer.machine);
  const pauseBtn = actionButton(peer.paused ? "Resume" : "Pause", "btn secondary sm", () => {
    const okText = `${peer.paused ? "Resumed" : "Paused"} sync with ${peer.label}.`;
    void patchRemotePeer(
      api,
      peer.machine,
      { paused: !peer.paused },
      reportChange(api, okText, onConfigChanged),
    );
  });
  pauseBtn.dataset.actionKey = patchKey;
  pauseBtn.disabled = Boolean(api.isActionInFlight?.(patchKey) || api.isBusy());
  return pauseBtn;
}

function buildPeerRemoveButton(peer, api, onConfigChanged) {
  const deleteKey = peerDeleteActionKey(peer.machine);
  const peerName = peer.label || peer.machine;
  const removeBtn = actionButton("Remove", "btn danger sm", async () => {
    const ask = api.confirm || confirmAction;
    const ok = await ask({
      title: `Remove ${peerName}?`,
      body: `Unpair ${peerName} (${peer.machine}) from this machine. Accounts and local credentials on both machines stay untouched.`,
      confirmLabel: "Remove machine",
      tone: "danger",
    });
    if (ok) {
      void deleteRemotePeer(
        api,
        peer.machine,
        reportChange(api, `Removed ${peerName}.`, onConfigChanged),
      );
    }
  });
  removeBtn.dataset.actionKey = deleteKey;
  removeBtn.disabled = Boolean(api.isActionInFlight?.(deleteKey) || api.isBusy());
  return removeBtn;
}

function buildPairedPeerRow(options) {
  const { peer, at, api, testOutcome, onTestResult, onConfigChanged } = options;
  const li = el("li", "remote-peer-row");
  const head = el("div", "remote-peer-head");
  head.appendChild(buildPeerIdentityBox(peer, at, testOutcome));

  const controls = el("div", "remote-peer-controls");
  controls.appendChild(buildScopeSelector(peer, api, onConfigChanged));
  controls.appendChild(buildPeerTestButton(peer, api, onTestResult));
  controls.appendChild(buildPeerPauseButton(peer, api, onConfigChanged));
  controls.appendChild(buildPeerRemoveButton(peer, api, onConfigChanged));
  head.appendChild(controls);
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

function livePeerMap(dashboard) {
  const map = new Map();
  for (const peer of dashboard?.remotePeers || []) {
    const key = peerMachineId(peer).toLowerCase();
    if (key) {
      map.set(key, peer);
    }
  }
  return map;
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
  const liveById = livePeerMap(dashboard);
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
  const {
    config,
    dashboard,
    sides,
    policy,
    api,
    at,
    testResults,
    selectedRemoteTargets,
    onTestResult,
    onConfigChanged,
  } = options;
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
      onConfigChanged?.();
    });
  });
  syncBtn.dataset.actionKey = "fleet:sync-all";
  syncBtn.disabled = api.isBusy() || syncPaused || peers.length === 0;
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
  for (const peer of peers) {
    list.appendChild(
      buildPairedPeerRow({
        peer,
        accounts: dashboard?.accounts || [],
        dashboard,
        sides: sides || [],
        policy,
        syncPaused,
        at,
        api,
        testOutcome: testResults?.[peer.machine] || null,
        selectedRemoteTargets,
        onTestResult,
        onConfigChanged,
      }),
    );
  }
  card.appendChild(list);
  return card;
}
