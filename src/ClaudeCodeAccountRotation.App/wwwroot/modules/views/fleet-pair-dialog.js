import { addOption, el, labeled, restoreFocus } from "../dom.js";
import { pairRemotePeer, parsePairingBundleText } from "../fleet-api.js";
import { refused } from "../roles.js";
import { addAll } from "./fleet-remote-controls.js";

const SCOPE_CHOICES = [
  ["fullOperator", "Full operator (sync, remote switch, parked-family pull, CI)"],
  ["readOnlyTelemetry", "Read-only telemetry (status only)"],
];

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

export function summarizeSyncAll(body) {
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

export function openPairMachineDialog({ api, onPaired }) {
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

export async function copyPairingBundle(bundleText, api, onShowFallback) {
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

export function buildAutoRotationDetails(autoRot) {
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
