import { actionButton, confirmAction, el, labeled } from "../dom.js";
import { headroom, uniqueName } from "../domain.js";
import {
  deleteRemotePeer,
  pairRemotePeer,
  parsePairingBundleText,
  patchFleetMachine,
  patchRemotePeer,
  switchRemotePeerSide,
  syncAllPeers,
  testRemotePeer,
} from "../fleet-api.js";
import {
  compactAgo,
  findRemoteTargetForSide,
  formatSideShort,
  isActiveOnAnyLane,
  sameEmail,
  shortVersion,
} from "../fleet-domain.js";
import { bestRemoteCandidate } from "../fleet-strip.js";
import { icon } from "../icons.js";
import { confirmAndReleaseRemoteSide } from "../matrix-cells.js";
import { refused } from "../roles.js";

const SCOPE_CHOICES = [
  ["fullOperator", "Full operator (sync, remote switch, parked-family pull, CI)"],
  ["readOnlyTelemetry", "Read-only telemetry (status only)"],
];

const INLINE_SCOPE_CHOICES = [
  ["fullOperator", "Full operator"],
  ["readOnlyTelemetry", "Read-only telemetry"],
];

function restoreOpenerFocus(opener) {
  if (!opener || typeof opener.focus !== "function") {
    return;
  }
  try {
    opener.focus({ preventScroll: true });
  } catch {
    opener.focus();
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
  previewBox.appendChild(el("span", "mono muted", `Key: ${pinnedPublicKey.slice(0, 32)}...`));
  submitBtn.disabled = false;
  return parsed.bundle;
}

export function openPairMachineDialog(options) {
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

  const bundleInput = el("textarea", "mono");
  bundleInput.rows = 5;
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
    const opt = el("option", null, text);
    opt.value = val;
    scopeSelect.appendChild(opt);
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
    restoreOpenerFocus(opener);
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
  const clipboard = typeof navigator === "undefined" ? null : navigator.clipboard;
  if (clipboard && typeof clipboard.writeText === "function") {
    try {
      await clipboard.writeText(bundleText);
      api.showToast?.("Pairing bundle copied to clipboard.", "ok");
      return;
    } catch {
      onShowFallback();
      api.showToast?.("Clipboard unavailable; copy the pairing bundle shown below.", "warn");
      return;
    }
  }
  onShowFallback();
  api.showToast?.("Clipboard unavailable; copy the pairing bundle shown below.", "warn");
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
  const { config, dashboard, api, onConfigChanged, bundlePreviewOpen, onToggleBundlePreview } =
    options;
  const card = el("section", "surface-card this-machine-card");
  const head = el("div", "card-head-row");
  head.appendChild(el("h2", "card-title", "This machine"));
  const machineId = config?.machineId || dashboard?.machineId || "local";
  head.appendChild(el("span", "badge mono", machineId));
  card.appendChild(head);

  const labelForm = el("form", "fleet-label-form");
  const labelInput = el("input");
  labelInput.type = "text";
  labelInput.value = config?.machineLabel || dashboard?.machineLabel || "Desktop";
  labelInput.placeholder = "Machine display label";
  labelInput.autocomplete = "off";
  labelInput.dataset.focusKey = "fleet-machine-label";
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
    await patchFleetMachine(api, { label: trimmed }, (res) => {
      api.showToast?.(
        res.ok ? `Machine label updated to ${trimmed}.` : refused(res.body),
        res.ok ? "ok" : "error",
      );
      if (res.ok) {
        onConfigChanged?.();
      }
    });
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
        void patchFleetMachine(api, { syncPaused: nextPaused }, (res) => {
          api.showToast?.(
            res.ok
              ? nextPaused
                ? "Isolated mode enabled; peer sync paused."
                : "Peer sync resumed."
              : refused(res.body),
            res.ok ? "ok" : "error",
          );
          if (res.ok) {
            onConfigChanged?.();
          }
        });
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
        void patchFleetMachine(api, { apiKeyAutoRotationEnabled: nextEnabled }, (res) => {
          api.showToast?.(
            res.ok
              ? nextEnabled
                ? "API key auto-rotation enabled on this machine."
                : "API key auto-rotation disabled on this machine."
              : refused(res.body),
            res.ok ? "ok" : "error",
          );
          if (res.ok) {
            onConfigChanged?.();
          }
        });
      },
      detailsNode: buildAutoRotationDetails(dashboard?.apiKeyAutoRotation),
    }),
  );
  card.appendChild(toggles);

  const bundleText = config?.pairingBundle ? JSON.stringify(config.pairingBundle, null, 2) : "";
  const bundleActions = el("div", "bundle-actions");
  const copyBtn = el("button", "btn secondary sm icon-inline");
  copyBtn.type = "button";
  copyBtn.disabled = !bundleText;
  copyBtn.appendChild(icon("key", { size: 14 }));
  copyBtn.appendChild(el("span", null, "Copy pairing bundle"));
  copyBtn.addEventListener("click", () => {
    void copyPairingBundle(bundleText, api, () => onToggleBundlePreview?.(true));
  });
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

function scoreRemoteCandidate(account, ctx) {
  if (ctx.preferredEmail && account.email === ctx.preferredEmail) {
    return 0;
  }
  const liveAnywhere = isActiveOnAnyLane(account, ctx.dashboard, ctx.sides);
  const onPeer = (account.peerLoggedInMachines || []).some(
    (label) => String(label || "").toLowerCase() === ctx.peerLower,
  );
  const hasParked = Boolean(account.hasCredentials && Number(account.parkedSessionCount || 0) > 0);
  if (liveAnywhere) {
    return hasParked || onPeer ? 4 : 5;
  }
  return onPeer ? 1 : hasParked ? 2 : 3;
}

function rankRemoteCandidates(candidates, preferredEmail, peer, dashboard, sides) {
  const ctx = {
    preferredEmail,
    peerLower: String(peer.label || "").toLowerCase(),
    dashboard,
    sides,
  };
  return candidates.slice().sort((a, b) => {
    const diff = scoreRemoteCandidate(a, ctx) - scoreRemoteCandidate(b, ctx);
    return diff === 0 ? (headroom(b) ?? -1) - (headroom(a) ?? -1) : diff;
  });
}

function appendRemoteSwitchControls(ctrl, options) {
  const { peer, side, rawCandidates, accounts, dashboard, sides, at, api, onConfigChanged } =
    options;
  const preferred = bestRemoteCandidate({
    peer: { ...peer, machineId: peer.machine },
    side,
    accounts,
    dashboard,
    sides,
    at,
  });
  const ranked = rankRemoteCandidates(
    rawCandidates,
    preferred?.email || null,
    peer,
    dashboard,
    sides,
  );
  const select = el("select", "remote-side-select");
  select.setAttribute(
    "aria-label",
    `Switch target for ${peer.label} ${formatSideShort(side.side)}`,
  );
  for (const candidate of ranked) {
    const opt = el("option", null, uniqueName(candidate, accounts));
    opt.value = candidate.email;
    select.appendChild(opt);
  }
  select.value = preferred?.email || ranked[0].email;
  const swBtn = actionButton("Switch", "btn secondary sm", () => {
    const targetEmail = select.value;
    void switchRemotePeerSide(api, peer.machine, side.side, targetEmail, (res) => {
      api.showToast?.(
        res.ok
          ? `Switched ${peer.label} \u00b7 ${formatSideShort(side.side)} to ${targetEmail}.`
          : refused(res.body),
        res.ok ? "ok" : "error",
      );
      if (res.ok) {
        onConfigChanged?.();
      }
    });
  });
  swBtn.disabled = api.isBusy();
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
      onDone: (res) => {
        if (res.ok) {
          onConfigChanged?.();
        }
      },
    });
  });
  relBtn.disabled = api.isBusy();
  relBtn.setAttribute("aria-label", `Release ${peer.label} ${formatSideShort(side.side)}`);
  return relBtn;
}

function canReleaseRemoteSide(peer, side, accounts, canOperate, syncPaused) {
  if (!side.liveAccount || syncPaused) {
    return false;
  }
  const liveAcct = (accounts || []).find((candidate) =>
    sameEmail(candidate.email, side.liveAccount),
  );
  const target = liveAcct ? findRemoteTargetForSide(liveAcct, peer.machine, side.side) : null;
  return target ? Boolean(target.canRelease) : Boolean(canOperate && side.canRelease);
}

function buildRemoteSideControls(options) {
  const { peer, side, accounts, dashboard, sides, syncPaused, at, api, onConfigChanged } = options;
  const row = el("div", "remote-side-line");
  const info = el("div", "remote-side-info");
  const sideOnline = Boolean(peer.online && !peer.paused && side.online);
  const dotCls = sideOnline ? (side.liveAccount ? "ok" : "idle") : "offline";
  info.appendChild(el("span", `dot ${dotCls}`));
  info.appendChild(el("strong", null, formatSideShort(side.side)));
  const liveText = side.liveAccount || (sideOnline ? "Holding nothing" : "Offline");
  info.appendChild(el("span", "muted", liveText));
  row.appendChild(info);

  const canOperate = sideOnline && peer.scope === "fullOperator" && !syncPaused;
  const rawCandidates = (accounts || []).filter(
    (acct) => !sameEmail(acct.email, side.liveAccount) && !acct.roster?.paused,
  );
  const canRelease = canReleaseRemoteSide(peer, side, accounts, canOperate, syncPaused);
  if (!canOperate || (!rawCandidates.length && !canRelease)) {
    return row;
  }

  const ctrl = el("div", "remote-side-switch");
  if (rawCandidates.length) {
    appendRemoteSwitchControls(ctrl, {
      peer,
      side,
      rawCandidates,
      accounts,
      dashboard,
      sides,
      at,
      api,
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
    const opt = el("option", null, label);
    opt.value = val;
    select.appendChild(opt);
  }
  select.value = peer.scope || "fullOperator";
  select.disabled = api.isBusy();
  select.addEventListener("change", () => {
    void patchRemotePeer(api, peer.machine, { scope: select.value }, (res) => {
      api.showToast?.(
        res.ok ? `Updated trust scope for ${peer.label}.` : refused(res.body),
        res.ok ? "ok" : "error",
      );
      if (res.ok) {
        onConfigChanged?.();
      }
    });
  });
  return select;
}

function buildPairedPeerRow(options) {
  const {
    peer,
    accounts,
    dashboard,
    sides,
    syncPaused,
    at,
    api,
    testOutcome,
    onTestResult,
    onConfigChanged,
  } = options;
  const li = el("li", "remote-peer-row");
  const head = el("div", "remote-peer-head");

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
  head.appendChild(idBox);

  const controls = el("div", "remote-peer-controls");
  controls.appendChild(buildScopeSelector(peer, api, onConfigChanged));

  const testBtn = actionButton("Test", "btn secondary sm", async () => {
    testBtn.disabled = true;
    const res = await testRemotePeer(api, peer.machine);
    testBtn.disabled = false;
    if (!res.ok) {
      const msg = refused(res.body);
      onTestResult?.(peer.machine, { kind: "crit", text: msg });
      api.showToast?.(msg, "error");
      return;
    }
    const data = res.body;
    const text = data.reachable
      ? `Reachable (${data.latencyMs} ms${data.appVersion ? ` \u00b7 ${shortVersion(data.appVersion)}` : ""})`
      : `Unreachable: ${data.error || `HTTP ${data.statusCode || "error"}`}`;
    const kind = data.reachable ? "ok" : "crit";
    onTestResult?.(peer.machine, { kind, text });
    api.showToast?.(`${peer.label}: ${text}`, data.reachable ? "ok" : "error");
  });
  testBtn.disabled = api.isBusy();
  controls.appendChild(testBtn);

  const pauseBtn = actionButton(peer.paused ? "Resume" : "Pause", "btn secondary sm", () => {
    void patchRemotePeer(api, peer.machine, { paused: !peer.paused }, (res) => {
      api.showToast?.(
        res.ok
          ? peer.paused
            ? `Resumed sync with ${peer.label}.`
            : `Paused sync with ${peer.label}.`
          : refused(res.body),
        res.ok ? "ok" : "error",
      );
      if (res.ok) {
        onConfigChanged?.();
      }
    });
  });
  pauseBtn.disabled = api.isBusy();
  controls.appendChild(pauseBtn);

  const removeBtn = actionButton("Remove", "btn danger sm", async () => {
    const ask = api.confirm || confirmAction;
    const ok = await ask({
      title: `Remove ${peer.label || peer.machine}?`,
      body: `Unpair ${peer.label || peer.machine} (${peer.machine}) from this machine. Accounts and local credentials on both machines stay untouched.`,
      confirmLabel: "Remove machine",
      tone: "danger",
    });
    if (!ok) {
      return;
    }
    void deleteRemotePeer(api, peer.machine, (res) => {
      api.showToast?.(
        res.ok ? `Removed ${peer.label || peer.machine}.` : refused(res.body),
        res.ok ? "ok" : "error",
      );
      if (res.ok) {
        onConfigChanged?.();
      }
    });
  });
  removeBtn.disabled = api.isBusy();
  controls.appendChild(removeBtn);

  head.appendChild(controls);
  li.appendChild(head);

  const liveSides = peer.liveSides || [];
  if (liveSides.length) {
    const sidesList = el("div", "remote-sides-list");
    for (const side of liveSides) {
      sidesList.appendChild(
        buildRemoteSideControls({
          peer,
          side,
          accounts,
          dashboard,
          sides,
          syncPaused,
          at,
          api,
          onConfigChanged,
        }),
      );
    }
    li.appendChild(sidesList);
  }
  return li;
}

function livePeerMap(dashboard) {
  const map = new Map();
  for (const peer of dashboard?.remotePeers || []) {
    const key = String(peer.machineId || peer.machine || "").toLowerCase();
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
      mergeLivePeer(peer, liveById.get(String(peer.machine || "").toLowerCase())),
    );
  }
  return (dashboard?.remotePeers || []).map((peer) => ({
    machine: peer.machineId,
    label: peer.label,
    scope: peer.scope || ((peer.canRemoteSwitch ?? true) ? "fullOperator" : "readOnlyTelemetry"),
    paused: Boolean(peer.paused),
    online: Boolean(peer.online),
    lastSeenAt: peer.lastSeenAt,
    lastSyncedAt: peer.lastSyncedAt,
    lastSyncError: peer.lastSyncError,
    appVersion: peer.version,
    versionDrift: Boolean(peer.versionDrift),
    liveSides: peer.sides || [],
  }));
}

export function buildPairedMachinesCard(options) {
  const { config, dashboard, sides, api, at, testResults, onTestResult, onConfigChanged } = options;
  const syncPaused = Boolean(config ? config.syncPaused : dashboard?.syncPaused);
  const peers = normalizePeersFromSources(config, dashboard);

  const card = el("section", "surface-card paired-machines-card");
  const head = el("div", "card-head-row");
  head.appendChild(el("h2", "card-title", "Paired machines"));

  const actions = el("div", "header-actions");
  const syncBtn = el("button", "btn secondary sm icon-inline");
  syncBtn.type = "button";
  syncBtn.disabled = api.isBusy() || syncPaused || peers.length === 0;
  syncBtn.appendChild(icon("refresh", { size: 14 }));
  syncBtn.appendChild(el("span", null, "Sync now"));
  syncBtn.addEventListener("click", () => {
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
  actions.appendChild(syncBtn);

  const pairBtn = el("button", "btn primary sm icon-inline");
  pairBtn.type = "button";
  pairBtn.disabled = api.isBusy();
  pairBtn.appendChild(icon("plus", { size: 14 }));
  pairBtn.appendChild(el("span", null, "Pair a machine"));
  pairBtn.addEventListener("click", () => {
    openPairMachineDialog({ api, onPaired: onConfigChanged });
  });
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
  for (const peer of peers) {
    list.appendChild(
      buildPairedPeerRow({
        peer,
        accounts: dashboard?.accounts || [],
        dashboard,
        sides: sides || [],
        syncPaused,
        at,
        api,
        testOutcome: testResults?.[peer.machine] || null,
        onTestResult,
        onConfigChanged,
      }),
    );
  }
  card.appendChild(list);
  return card;
}
