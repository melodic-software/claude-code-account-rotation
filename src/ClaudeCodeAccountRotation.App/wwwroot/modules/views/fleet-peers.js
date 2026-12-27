import { actionButton, addOption, confirmAction, el, iconTextButton, labeled } from "../dom.js";
import {
  deleteRemotePeer,
  patchFleetMachine,
  patchRemotePeer,
  peerDeleteActionKey,
  peerPatchActionKey,
  peerTestActionKey,
  syncAllPeers,
  testRemotePeer,
} from "../fleet-api.js";
import { compactAgo, localMachineLabel, peerMachineId, shortVersion } from "../fleet-domain.js";
import { refused } from "../roles.js";
import {
  buildAutoRotationDetails,
  copyPairingBundle,
  openPairMachineDialog,
  summarizeSyncAll,
} from "./fleet-pair-dialog.js";
import {
  addAll,
  buildRemoteSideControls,
  decorativeDot,
  isControlBusy,
  reportChange,
  setBusyAttr,
  wireActionBtn,
} from "./fleet-remote-controls.js";

const INLINE_SCOPE_CHOICES = [
  ["fullOperator", "Full operator"],
  ["readOnlyTelemetry", "Read-only telemetry"],
];

let toggleSeq = 0;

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
