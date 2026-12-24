import { confirmAction, el } from "./dom.js";
import { canOfferSessionLoginForSide, switchBlocked, uniqueName } from "./domain.js";
import { releaseRemotePeerSide, switchRemotePeerSide } from "./fleet-api.js";
import {
  buildFleetMachineGroups,
  findRemoteTargetForSide,
  hasPeerPullForLocalSwitch,
  isLoggedInOnPeer,
  sameEmail,
  shortSideLabel,
} from "./fleet-domain.js";
import { icon } from "./icons.js";
import { toastResult } from "./roles.js";

export const laneTitleOf = (lane) => `${lane.machineLabel} \u00b7 ${lane.label}`;

export async function confirmAndReleaseRemoteSide(options) {
  const { machineId, machineLabel, side, accountName, api, onDone } = options;
  const sideText = shortSideLabel(side);
  const laneTitle = `${machineLabel} \u00b7 ${sideText}`;
  const ask = api.confirm || confirmAction;
  const ok = await ask({
    title: `Release ${laneTitle}?`,
    body: `Hand ${accountName} back to ${machineLabel}'s parked store from ${laneTitle}?\n\nThat side will keep no active login afterwards until you switch it again.`,
    confirmLabel: "Release",
  });
  if (!ok) {
    return false;
  }
  await releaseRemotePeerSide(api, machineId, side, (res) => {
    const parked = res.body?.parkedAs ? ` (parked ${res.body.parkedAs})` : "";
    toastResult(api, res, `Released ${laneTitle}${parked}`);
    onDone?.(res);
  });
  return true;
}

export function switchLane(api, lane, email, accountName) {
  if (lane.isLocal && lane.isNative) {
    api.switchTo(email);
  } else if (lane.isLocal) {
    api.switchSide(lane.side, email);
  } else {
    void switchRemotePeerSide(api, lane.machineId, lane.side, email, (res) =>
      toastResult(api, res, `Switched ${laneTitleOf(lane)} to ${accountName}`),
    );
  }
}

export function releaseLane(api, lane, email, accountName) {
  if (lane.isLocal) {
    api.releaseSide(lane.side, email);
    return;
  }
  const { machineId, machineLabel, side } = lane;
  void confirmAndReleaseRemoteSide({ machineId, machineLabel, side, accountName, api });
}

function disabledLocalReason(account, dashboard, laneTitle) {
  if (dashboard.banner) {
    return "Switching is off";
  }
  if (account.cliLoggedOut) {
    return "Sign in again before switching";
  }
  if (!account.hasCredentials && !account.peerPullAvailableFrom) {
    return "Sign in first so credentials are parked here";
  }
  return `Unavailable on ${laneTitle}`;
}

function disabledCell(laneTitle, name, title) {
  return {
    state: "disabled",
    canRelease: false,
    disabled: true,
    prefix: null,
    title,
    ariaLabel: `${name} unavailable on ${laneTitle}`,
    action: null,
  };
}

function addSessionCell(laneTitle, name, dashboard, isBusy) {
  return {
    state: "needs-session",
    canRelease: false,
    disabled: Boolean(dashboard.banner) || isBusy,
    prefix: "plus",
    title: dashboard.banner
      ? "Switching is off"
      : `Add a token family to use ${name} on ${laneTitle} at the same time`,
    ariaLabel: `Add a token family for ${name} on ${laneTitle}`,
    action: "add-session",
  };
}

function readyLocalCell(account, laneTitle, name, action) {
  const isHandoff = hasPeerPullForLocalSwitch(account);
  return {
    state: isHandoff ? "handoff" : "ready",
    canRelease: false,
    disabled: false,
    prefix: isHandoff ? "handoff" : null,
    title: isHandoff
      ? `Pull a parked token family from ${account.peerPullAvailableFrom} and switch ${laneTitle}`
      : `Switch ${laneTitle} to ${name}`,
    ariaLabel: `Switch ${laneTitle} to ${name}`,
    action,
  };
}

function resolveLocalNativeCell(account, lane, dashboard, name, isBusy) {
  const laneTitle = laneTitleOf(lane);
  const isActive = Boolean(account.isLive && !account.cliLoggedOut);
  if (isActive) {
    return {
      state: "active",
      canRelease: false,
      disabled: true,
      prefix: "check",
      title: `Active on ${laneTitle}`,
      ariaLabel: `${name} is active on ${laneTitle}`,
      action: null,
    };
  }
  if (!account.canSwitchHere && canOfferSessionLoginForSide(account, true)) {
    return addSessionCell(laneTitle, name, dashboard, isBusy);
  }
  if (!switchBlocked(account, dashboard, isBusy)) {
    return readyLocalCell(account, laneTitle, name, "switch-local");
  }
  return disabledCell(laneTitle, name, disabledLocalReason(account, dashboard, laneTitle));
}

function resolveActiveSecondaryCell(side, laneTitle, name, dashboard, isBusy) {
  const canRelease = Boolean(side?.online);
  return {
    state: "active",
    canRelease,
    disabled: !canRelease || Boolean(dashboard.banner) || isBusy,
    prefix: "check",
    title: canRelease
      ? `Active on ${laneTitle}. Click to release ${name} back to parked store`
      : `Active on ${laneTitle} (offline)`,
    ariaLabel: canRelease
      ? `Release ${name} from ${laneTitle}`
      : `${name} is active on ${laneTitle}`,
    action: canRelease ? "release-local" : null,
  };
}

function resolveLocalSecondaryCell(account, lane, dashboard, name, isBusy) {
  const side = lane.sideObj;
  const laneTitle = laneTitleOf(lane);
  if (sameEmail(side?.liveAccount, account.email)) {
    return resolveActiveSecondaryCell(side, laneTitle, name, dashboard, isBusy);
  }
  const refusedSide = !(account.offeredTo || []).includes(side.side);
  if (refusedSide && canOfferSessionLoginForSide(account, side.online)) {
    return addSessionCell(laneTitle, name, dashboard, isBusy);
  }
  if (!refusedSide && !dashboard.banner && !isBusy) {
    return readyLocalCell(account, laneTitle, name, "switch-local-side");
  }
  const reason = dashboard.banner
    ? "Switching is off"
    : side.online
      ? `Unavailable on ${laneTitle}`
      : `${laneTitle} is offline`;
  return disabledCell(laneTitle, name, reason);
}

function disabledTarget(reason) {
  return { state: "disabled", canSwitch: false, canRelease: false, reason };
}

function fallbackRemoteTarget(account, lane, dashboard) {
  const peer = lane.peer;
  const side = lane.sideObj;
  const laneTitle = laneTitleOf(lane);
  if (sameEmail(side?.liveAccount, account.email)) {
    const canRel = Boolean(
      side.canRelease && lane.online && !dashboard.syncPaused && (peer?.canRemoteSwitch ?? true),
    );
    return { state: "active", canSwitch: false, canRelease: canRel, reason: null };
  }
  if (!peer?.online) {
    return disabledTarget(`${lane.machineLabel} is offline`);
  }
  if (!lane.online) {
    return disabledTarget(`${laneTitle} is offline`);
  }
  if (dashboard.syncPaused || peer.paused) {
    return disabledTarget("Sync is paused");
  }
  if (!(peer.canRemoteSwitch ?? true)) {
    return disabledTarget(`${lane.machineLabel} is read-only`);
  }
  const onPeer = isLoggedInOnPeer(account, lane.machineId, lane.machineLabel);
  if (onPeer) {
    return {
      state: "local",
      canSwitch: true,
      canRelease: false,
      reason: `Parked on ${lane.machineLabel}`,
    };
  }
  if (account.hasCredentials && Number(account.parkedSessionCount || 0) > 0 && !account.heldAway) {
    return {
      state: "handoff",
      canSwitch: true,
      canRelease: false,
      reason: "Hands off a parked token family from this machine",
    };
  }
  return {
    state: "needs-session",
    canSwitch: false,
    canRelease: false,
    reason: `No free parked token family on ${lane.machineLabel} or this machine`,
  };
}

function findRemoteTarget(account, lane, dashboard) {
  const match = findRemoteTargetForSide(account, lane.machineId, lane.side);
  if (match) {
    return match;
  }
  return fallbackRemoteTarget(account, lane, dashboard);
}

function resolveActiveRemoteCell(target, lane, name, dashboard, isBusy) {
  const laneTitle = laneTitleOf(lane);
  const canRelease = Boolean(target.canRelease);
  return {
    state: "active",
    canRelease,
    disabled: !canRelease || Boolean(dashboard.banner) || isBusy,
    prefix: "check",
    title: canRelease
      ? `Active on ${laneTitle}. Click to release ${name} back to ${lane.machineLabel}'s parked store`
      : `Active on ${laneTitle}`,
    ariaLabel: canRelease
      ? `Release ${name} from ${laneTitle}`
      : `${name} is active on ${laneTitle}`,
    action: canRelease ? "release-remote" : null,
  };
}

function resolveSwitchableRemoteCell(target, laneTitle, name, dashboard, isBusy) {
  const isHandoff = target.state === "handoff";
  const blocked = !target.canSwitch || Boolean(dashboard.banner) || isBusy;
  const prefixReason = target.reason ? `${target.reason} \u00b7 ` : "";
  return {
    state: isHandoff ? "handoff" : "ready",
    canRelease: false,
    disabled: blocked,
    prefix: isHandoff ? "handoff" : null,
    title: dashboard.banner ? "Switching is off" : `${prefixReason}Switch ${laneTitle} to ${name}`,
    ariaLabel: `Switch ${laneTitle} to ${name}`,
    action: blocked ? null : "switch-remote",
  };
}

function resolveRemoteCell(ctx) {
  const { account, lane, dashboard, name, isBusy, inDrawer } = ctx;
  const target = findRemoteTarget(account, lane, dashboard);
  const laneTitle = laneTitleOf(lane);
  if (target.state === "active") {
    return resolveActiveRemoteCell(target, lane, name, dashboard, isBusy);
  }
  if (target.state === "local" || target.state === "handoff") {
    return resolveSwitchableRemoteCell(target, laneTitle, name, dashboard, isBusy);
  }
  if (target.state === "needs-session") {
    const canInspectOrAdd = Boolean(account.roster && !account.cliLoggedOut && !dashboard.banner);
    const nextStep = inDrawer
      ? "Click to add a token family"
      : "Open inspector to add a token family or release a side";
    return {
      state: "needs-session",
      canRelease: false,
      disabled: !canInspectOrAdd || isBusy,
      prefix: "plus",
      title: `${target.reason || "No free parked token family"} \u00b7 ${nextStep}`,
      ariaLabel: inDrawer
        ? `Add a token family for ${name} for ${laneTitle}`
        : `Add a token family or inspect ${name} for ${laneTitle}`,
      action: canInspectOrAdd ? "inspect-or-add-session" : null,
    };
  }
  return disabledCell(laneTitle, name, target.reason || `Unavailable on ${laneTitle}`);
}

function actionKeyForCell(action, account, lane) {
  if (action === "switch-local") {
    return `switch:local:${account.email}`;
  }
  if (action === "switch-local-side") {
    return `switch:${lane.side}:${account.email}`;
  }
  if (action === "release-local") {
    return `release:${lane.side}`;
  }
  if (action === "add-session" || action === "inspect-or-add-session") {
    return `session-login:${account.email}`;
  }
  if (action === "switch-remote") {
    return `switch:${lane.machineId}:${lane.side}:${account.email}`;
  }
  if (action === "release-remote") {
    return `release:${lane.machineId}:${lane.side}`;
  }
  return null;
}

function isActionBusy(api, actionKey) {
  if (typeof api?.isActionInFlight === "function") {
    return Boolean(actionKey && api.isActionInFlight(actionKey));
  }
  return Boolean(api?.isBusy?.());
}

function resolveCellWithContext(ctx) {
  const { account, lane, dashboard, name, api, inDrawer } = ctx;
  const legacyBusy = typeof api?.isActionInFlight === "function" ? false : Boolean(api?.isBusy?.());
  let spec;
  if (lane.isLocal && lane.isNative) {
    spec = resolveLocalNativeCell(account, lane, dashboard, name, legacyBusy);
  } else if (lane.isLocal) {
    spec = resolveLocalSecondaryCell(account, lane, dashboard, name, legacyBusy);
  } else {
    spec = resolveRemoteCell({ account, lane, dashboard, name, isBusy: legacyBusy, inDrawer });
  }
  const actionKey = actionKeyForCell(spec.action, account, lane);
  const inFlight = isActionBusy(api, actionKey);
  if (inFlight && actionKey) {
    return { ...spec, actionKey, inFlight: true, disabled: true };
  }
  return { ...spec, actionKey, inFlight: false };
}

export function resolveMatrixCell(account, lane, dashboard, accounts, api) {
  const name = uniqueName(account, accounts || [account]);
  return resolveCellWithContext({ account, lane, dashboard, name, api, inDrawer: false });
}

function appendCellPrefix(btn, prefix) {
  if (prefix === "check") {
    btn.appendChild(icon("check", { size: 12, className: "seg-check" }));
  } else if (prefix === "handoff") {
    const glyph = el("span", "seg-glyph", "\u2199");
    glyph.setAttribute("aria-hidden", "true");
    btn.appendChild(glyph);
  } else if (prefix === "plus") {
    btn.appendChild(icon("plus", { size: 12, className: "seg-glyph" }));
  }
}

function startSessionLoginAction(account, api, onLoginSession) {
  if (onLoginSession) {
    api.startSessionLogin(account.email, (session) => onLoginSession(account.email, session));
  } else {
    api.startSessionLogin(account.email);
  }
}

function runCellAction(spec, options) {
  const { account, lane, name, api, onInspect, onLoginSession } = options;
  const switchHere = () => switchLane(api, lane, account.email, name);
  const release = () => releaseLane(api, lane, account.email, name);
  const handlers = {
    "switch-local": switchHere,
    "switch-local-side": switchHere,
    "switch-remote": switchHere,
    "release-local": release,
    "release-remote": release,
    "add-session": () => startSessionLoginAction(account, api, onLoginSession),
    "inspect-or-add-session": () =>
      onInspect ? onInspect(account.email) : startSessionLoginAction(account, api, onLoginSession),
  };
  handlers[spec.action]?.();
}

function buildMatrixCellButton(options) {
  const { account, lane, dashboard, name, api, onInspect, onLoginSession, inDrawer } = options;
  const spec = resolveCellWithContext({
    account,
    lane,
    dashboard,
    name,
    api,
    inDrawer: Boolean(inDrawer),
  });
  const classes = [
    "seg-opt",
    spec.state === "active" ? "active" : "",
    spec.canRelease ? "releasable" : "",
    spec.state === "handoff" ? "handoff" : "",
    spec.state === "needs-session" ? "needs-session" : "",
  ]
    .filter(Boolean)
    .join(" ");
  const btn = el("button", classes);
  btn.type = "button";
  btn.dataset.machine = lane.machineId;
  btn.dataset.side = lane.side;
  btn.dataset.state = spec.state;
  if (spec.actionKey) {
    btn.dataset.actionKey = spec.actionKey;
  }
  if (spec.inFlight) {
    btn.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    btn.appendChild(spin);
  } else {
    appendCellPrefix(btn, spec.prefix);
  }
  btn.appendChild(el("span", "seg-label", lane.label));
  btn.setAttribute("aria-pressed", String(spec.state === "active"));
  btn.setAttribute("aria-label", spec.ariaLabel);
  btn.title = spec.title;
  btn.disabled = spec.disabled;
  if (spec.action) {
    btn.addEventListener("click", (event) => {
      event.stopPropagation();
      if (btn.disabled) {
        return;
      }
      runCellAction(spec, { account, lane, name, api, onInspect, onLoginSession });
    });
  }
  return btn;
}

export function buildMatrixHeaderGroups(groups) {
  const wrap = el("div", "matrix-head-groups");
  for (const group of groups) {
    const box = el("div", `matrix-head-group${group.online ? "" : " offline"}`);
    box.setAttribute("role", "group");
    box.setAttribute(
      "aria-label",
      `${group.machineLabel}: ${group.lanes.map((lane) => lane.label).join(", ")}`,
    );
    box.dataset.machine = group.machineId;
    const inner = el("div", "matrix-head-group-inner");
    const laneCount = String(group.lanes.length);
    inner.setAttribute("data-lanes", laneCount);
    inner.style?.setProperty?.("--group-lanes", laneCount);
    const machineEl = el("span", "matrix-machine-label", group.machineLabel);
    machineEl.title = group.online ? group.machineLabel : `${group.machineLabel} (offline)`;
    inner.appendChild(machineEl);
    const sidesRow = el("span", "matrix-side-labels");
    sidesRow.setAttribute("aria-hidden", "true");
    for (const lane of group.lanes) {
      sidesRow.appendChild(el("span", "matrix-side-label", lane.label));
    }
    inner.appendChild(sidesRow);
    box.appendChild(inner);
    wrap.appendChild(box);
  }
  return wrap;
}

function buildLaneSegment(group, cellOptions) {
  const seg = el("div", `seg-switch${group.isLocal ? " local" : " remote"}`);
  const laneCount = String(group.lanes.length);
  seg.setAttribute("data-lanes", laneCount);
  seg.setAttribute("role", "group");
  seg.setAttribute("aria-label", `${group.machineLabel} sides`);
  for (const lane of group.lanes) {
    seg.appendChild(buildMatrixCellButton({ ...cellOptions, lane }));
  }
  return seg;
}

export function buildMatrixRowGroups(options) {
  const { account, groups, dashboard, accounts, api, onInspect } = options;
  const name = uniqueName(account, accounts || [account]);
  const wrap = el("div", "matrix-groups");
  for (const group of groups) {
    const slot = el("div", "matrix-row-group");
    slot.dataset.machine = group.machineId;
    const seg = buildLaneSegment(group, { account, dashboard, name, api, onInspect });
    seg.dataset.machine = group.machineId;
    slot.appendChild(seg);
    wrap.appendChild(slot);
  }
  return wrap;
}

export function buildDrawerFleetLanes(options) {
  const { account, dashboard, sides, api, onLoginSession } = options;
  const groups = buildFleetMachineGroups(dashboard, sides);
  const name = uniqueName(account, dashboard?.accounts || [account]);
  const sec = el("section", "drawer-section drawer-lanes-section");
  sec.setAttribute("data-drawer-lanes", "true");
  sec.appendChild(el("h3", "section-label", "Assign across fleet"));

  const list = el("div", "drawer-lane-groups");
  for (const group of groups) {
    const row = el("div", "drawer-lane-row");
    const labelWrap = el("div", "drawer-lane-host");
    const dot = el("span", `dot ${group.online ? "ok" : "offline"}`);
    dot.setAttribute("aria-hidden", "true");
    labelWrap.appendChild(dot);
    labelWrap.appendChild(el("span", "drawer-lane-name", group.machineLabel));
    if (group.paused) {
      labelWrap.appendChild(el("span", "muted", "Paused"));
    } else if (!group.online) {
      labelWrap.appendChild(el("span", "muted", "Offline"));
    }
    row.appendChild(labelWrap);

    if (!group.lanes.length) {
      row.appendChild(el("span", "muted drawer-lane-empty", "No sides synced yet"));
      list.appendChild(row);
      continue;
    }

    const segWrap = el("div", "drawer-lane-seg-wrap");
    const seg = buildLaneSegment(group, {
      account,
      dashboard,
      name,
      api,
      onInspect: null,
      onLoginSession,
      inDrawer: true,
    });
    segWrap.appendChild(seg);
    row.appendChild(segWrap);
    list.appendChild(row);
  }
  sec.appendChild(list);
  return sec;
}
