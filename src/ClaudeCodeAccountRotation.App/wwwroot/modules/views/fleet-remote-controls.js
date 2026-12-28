import { actionButton, addOption, el } from "../dom.js";
import { compactResetSpan, headroom, secondsUntil, uniqueName } from "../domain.js";
import { peerSwitchActionKey, switchRemotePeerSide } from "../fleet-api.js";
import {
  bestRemoteCandidate,
  canReleaseRemoteSide,
  findRemoteTargetForSide,
  isActiveOnAnySide,
  isLoggedInOnPeer,
  peerMachineId,
  sameEmail,
  shortSideLabel,
} from "../fleet-domain.js";
import { confirmAndReleaseRemoteSide } from "../matrix-cells.js";
import { toastResult } from "../roles.js";

export function isControlBusy(api, key) {
  return Boolean(key && api?.isActionInFlight?.(key)) || Boolean(api?.isBusy?.());
}

export function decorativeDot(cls) {
  const dot = el("span", `dot ${cls}`);
  dot.setAttribute("aria-hidden", "true");
  return dot;
}

export function reportChange(api, okText, onConfigChanged, onSuccess) {
  return (res) => {
    toastResult(api, res, okText);
    if (res.ok) {
      onSuccess?.();
      onConfigChanged?.();
    }
  };
}

export function addAll(parent, items) {
  for (const item of items) {
    if (item) {
      parent.appendChild(item);
    }
  }
  return parent;
}

export function wireActionBtn(btn, api, key, ariaLabel) {
  btn.dataset.actionKey = key;
  btn.setAttribute("aria-label", ariaLabel);
  btn.disabled = isControlBusy(api, key);
  return btn;
}

export function setBusyAttr(node, busy) {
  node.disabled = busy;
  if (busy) {
    node.setAttribute("aria-busy", "true");
  } else {
    node.removeAttribute("aria-busy");
  }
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
  if (isActiveOnAnySide(account, ctx.dashboard, ctx.sides)) {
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

export function buildRemoteSideControls(options) {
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
  const canRelease = canReleaseRemoteSide(peer, side, accounts || [], canOperate);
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
