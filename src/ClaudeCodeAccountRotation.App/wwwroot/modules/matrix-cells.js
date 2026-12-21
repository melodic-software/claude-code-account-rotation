import { confirmAction, el } from "./dom.js";
import { canOfferSessionLoginForSide, switchBlocked, uniqueName } from "./domain.js";
import { releaseRemoteSide, switchRemotePeerSide } from "./fleet-api.js";
import {
  findRemoteTargetForSide,
  hasPeerPullForLocalSwitch,
  isNativeSideName,
  localNativeSideName,
  sameEmail,
  shortSideLabel,
} from "./fleet-domain.js";
import { icon } from "./icons.js";
import { refused } from "./roles.js";

export function buildMachineLaneGroups(dashboard, sides) {
  const localMachineId = dashboard?.machineId || "local";
  const localMachineLabel = dashboard?.machineLabel || "Desktop";
  const nativeSide = localNativeSideName(dashboard);
  const localLanes = [
    {
      isLocal: true,
      isNative: true,
      machineId: localMachineId,
      machineLabel: localMachineLabel,
      side: nativeSide,
      label: shortSideLabel(nativeSide),
      online: true,
      sideObj: null,
      peer: null,
      canRelease: false,
    },
  ];
  for (const side of sides || []) {
    localLanes.push({
      isLocal: true,
      isNative: false,
      machineId: localMachineId,
      machineLabel: localMachineLabel,
      side: side.side,
      label: shortSideLabel(side.side),
      online: Boolean(side.online),
      sideObj: side,
      peer: null,
      canRelease: Boolean(side.online && side.liveAccount),
    });
  }
  const localGroup = {
    machineId: localMachineId,
    machineLabel: localMachineLabel,
    isLocal: true,
    online: true,
    lanes: localLanes,
  };
  const remoteGroups = (dashboard?.remotePeers || []).map((peer) => {
    const peerLabel = peer.label || peer.machineId;
    const rawSides = peer.sides?.length
      ? peer.sides
      : [{ side: "windows", online: false, liveAccount: null, canRelease: false }];
    const lanes = rawSides.map((side) => ({
      isLocal: false,
      isNative: isNativeSideName(side.side),
      machineId: peer.machineId,
      machineLabel: peerLabel,
      side: side.side,
      label: shortSideLabel(side.side),
      online: Boolean(peer.online && !peer.paused && side.online),
      sideObj: side,
      peer,
      canRelease: Boolean(side.canRelease),
    }));
    return {
      machineId: peer.machineId,
      machineLabel: peerLabel,
      isLocal: false,
      online: Boolean(peer.online && !peer.paused),
      lanes,
    };
  });
  return [localGroup, ...remoteGroups];
}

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
  await releaseRemoteSide(api, machineId, side, (res) => {
    const parked = res.body?.parkedAs ? ` (parked ${res.body.parkedAs})` : "";
    api.showToast?.(
      res.ok ? `Released ${laneTitle}${parked}` : refused(res.body),
      res.ok ? "ok" : "error",
    );
    onDone?.(res);
  });
  return true;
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

function resolveLocalNativeCell(account, lane, dashboard, name, isBusy) {
  const laneTitle = `${lane.machineLabel} \u00b7 ${lane.label}`;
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
    return {
      state: "needs-session",
      canRelease: false,
      disabled: Boolean(dashboard.banner) || isBusy,
      prefix: "plus",
      title: dashboard.banner
        ? "Switching is off"
        : `Add session login to use ${name} on ${laneTitle} at the same time`,
      ariaLabel: `Add session login for ${name} on ${laneTitle}`,
      action: "add-session",
    };
  }
  if (!switchBlocked(account, dashboard, isBusy)) {
    const isHandoff = hasPeerPullForLocalSwitch(account);
    return {
      state: isHandoff ? "handoff" : "ready",
      canRelease: false,
      disabled: false,
      prefix: isHandoff ? "handoff" : null,
      title: isHandoff
        ? `Pull spare login from ${account.peerPullAvailableFrom} and switch ${laneTitle}`
        : `Switch ${laneTitle} to ${name}`,
      ariaLabel: `Switch ${laneTitle} to ${name}`,
      action: "switch-local",
    };
  }
  return {
    state: "disabled",
    canRelease: false,
    disabled: true,
    prefix: null,
    title: disabledLocalReason(account, dashboard, laneTitle),
    ariaLabel: `${name} unavailable on ${laneTitle}`,
    action: null,
  };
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

function resolveReadySecondaryCell(account, laneTitle, name) {
  const isHandoff = hasPeerPullForLocalSwitch(account);
  return {
    state: isHandoff ? "handoff" : "ready",
    canRelease: false,
    disabled: false,
    prefix: isHandoff ? "handoff" : null,
    title: isHandoff
      ? `Pull spare login from ${account.peerPullAvailableFrom} and switch ${laneTitle}`
      : `Switch ${laneTitle} to ${name}`,
    ariaLabel: `Switch ${laneTitle} to ${name}`,
    action: "switch-local-side",
  };
}

function resolveLocalSecondaryCell(account, lane, dashboard, name, isBusy) {
  const side = lane.sideObj;
  const laneTitle = `${lane.machineLabel} \u00b7 ${lane.label}`;
  if (sameEmail(side?.liveAccount, account.email)) {
    return resolveActiveSecondaryCell(side, laneTitle, name, dashboard, isBusy);
  }
  const refusedSide = !(account.offeredTo || []).includes(side.side);
  if (refusedSide && canOfferSessionLoginForSide(account, side.online)) {
    return {
      state: "needs-session",
      canRelease: false,
      disabled: Boolean(dashboard.banner) || isBusy,
      prefix: "plus",
      title: dashboard.banner
        ? "Switching is off"
        : `Add session login to use ${name} on ${laneTitle} at the same time`,
      ariaLabel: `Add session login for ${name} on ${laneTitle}`,
      action: "add-session",
    };
  }
  if (!refusedSide && !dashboard.banner && !isBusy) {
    return resolveReadySecondaryCell(account, laneTitle, name);
  }
  const reason = dashboard.banner
    ? "Switching is off"
    : side.online
      ? `Unavailable on ${laneTitle}`
      : `${laneTitle} is offline`;
  return {
    state: "disabled",
    canRelease: false,
    disabled: true,
    prefix: null,
    title: reason,
    ariaLabel: `${name} unavailable on ${laneTitle}`,
    action: null,
  };
}

function fallbackRemoteTarget(account, lane, dashboard) {
  const peer = lane.peer;
  const side = lane.sideObj;
  const laneTitle = `${lane.machineLabel} \u00b7 ${lane.label}`;
  if (sameEmail(side?.liveAccount, account.email)) {
    const canRel = Boolean(
      side.canRelease && lane.online && !dashboard.syncPaused && (peer?.canRemoteSwitch ?? true),
    );
    return { state: "active", canSwitch: false, canRelease: canRel, reason: null };
  }
  if (!peer?.online) {
    return {
      state: "disabled",
      canSwitch: false,
      canRelease: false,
      reason: `${lane.machineLabel} is offline`,
    };
  }
  if (!lane.online) {
    return {
      state: "disabled",
      canSwitch: false,
      canRelease: false,
      reason: `${laneTitle} is offline`,
    };
  }
  if (dashboard.syncPaused || peer.paused) {
    return { state: "disabled", canSwitch: false, canRelease: false, reason: "Sync is paused" };
  }
  if (!(peer.canRemoteSwitch ?? true)) {
    return {
      state: "disabled",
      canSwitch: false,
      canRelease: false,
      reason: `${lane.machineLabel} is read-only`,
    };
  }
  const peerLower = lane.machineLabel.toLowerCase();
  const onPeer = (account.peerLoggedInMachines || []).some(
    (label) => String(label || "").toLowerCase() === peerLower,
  );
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
      reason: "Hands off a parked session from this machine",
    };
  }
  return {
    state: "needs-session",
    canSwitch: false,
    canRelease: false,
    reason: `No free parked session on ${lane.machineLabel} or this machine`,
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
  const laneTitle = `${lane.machineLabel} \u00b7 ${lane.label}`;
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
  const laneTitle = `${lane.machineLabel} \u00b7 ${lane.label}`;
  if (target.state === "active") {
    return resolveActiveRemoteCell(target, lane, name, dashboard, isBusy);
  }
  if (target.state === "local" || target.state === "handoff") {
    return resolveSwitchableRemoteCell(target, laneTitle, name, dashboard, isBusy);
  }
  if (target.state === "needs-session") {
    const canInspectOrAdd = Boolean(account.roster && !account.cliLoggedOut && !dashboard.banner);
    const nextStep = inDrawer
      ? "Click to add a session login"
      : "Open inspector to add a session login or release an active lane";
    return {
      state: "needs-session",
      canRelease: false,
      disabled: !canInspectOrAdd || isBusy,
      prefix: "plus",
      title: `${target.reason || "No free parked session"} \u00b7 ${nextStep}`,
      ariaLabel: inDrawer
        ? `Add session login for ${name} for ${laneTitle}`
        : `Add session or inspect ${name} for ${laneTitle}`,
      action: canInspectOrAdd ? "inspect-or-add-session" : null,
    };
  }
  return {
    state: "disabled",
    canRelease: false,
    disabled: true,
    prefix: null,
    title: target.reason || `Unavailable on ${laneTitle}`,
    ariaLabel: `${name} unavailable on ${laneTitle}`,
    action: null,
  };
}

function resolveCellWithContext(ctx) {
  const { account, lane, dashboard, accounts, api, inDrawer } = ctx;
  const name = uniqueName(account, accounts || [account]);
  const isBusy = Boolean(api?.isBusy?.());
  if (lane.isLocal && lane.isNative) {
    return resolveLocalNativeCell(account, lane, dashboard, name, isBusy);
  }
  if (lane.isLocal) {
    return resolveLocalSecondaryCell(account, lane, dashboard, name, isBusy);
  }
  return resolveRemoteCell({ account, lane, dashboard, name, isBusy, inDrawer });
}

export function resolveMatrixCell(account, lane, dashboard, accounts, api) {
  return resolveCellWithContext({ account, lane, dashboard, accounts, api, inDrawer: false });
}

function appendCellPrefix(btn, prefix) {
  if (prefix === "check") {
    btn.appendChild(icon("check", { size: 11, className: "seg-check" }));
  } else if (prefix === "handoff") {
    const glyph = el("span", "seg-glyph", "\u2199");
    glyph.setAttribute("aria-hidden", "true");
    btn.appendChild(glyph);
  } else if (prefix === "plus") {
    const glyph = el("span", "seg-glyph", "+");
    glyph.setAttribute("aria-hidden", "true");
    btn.appendChild(glyph);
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
  const { account, lane, accounts, api, onInspect, onLoginSession } = options;
  const name = uniqueName(account, accounts || [account]);
  const laneTitle = `${lane.machineLabel} \u00b7 ${lane.label}`;
  const handlers = {
    "switch-local": () => api.switchTo(account.email),
    "switch-local-side": () => api.switchSide(lane.side, account.email),
    "release-local": () => api.releaseSide(lane.side, account.email),
    "add-session": () => startSessionLoginAction(account, api, onLoginSession),
    "inspect-or-add-session": () =>
      onInspect ? onInspect(account.email) : startSessionLoginAction(account, api, onLoginSession),
    "switch-remote": () =>
      void switchRemotePeerSide(api, lane.machineId, lane.side, account.email, (res) => {
        api.showToast?.(
          res.ok ? `Switched ${laneTitle} to ${name}` : refused(res.body),
          res.ok ? "ok" : "error",
        );
      }),
    "release-remote": () =>
      void confirmAndReleaseRemoteSide({
        machineId: lane.machineId,
        machineLabel: lane.machineLabel,
        side: lane.side,
        accountName: name,
        api,
      }),
  };
  handlers[spec.action]?.();
}

export function buildMatrixCellButton(options) {
  const { account, lane, dashboard, accounts, api, onInspect, onLoginSession, inDrawer } = options;
  const spec = resolveCellWithContext({
    account,
    lane,
    dashboard,
    accounts,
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
  appendCellPrefix(btn, spec.prefix);
  btn.appendChild(el("span", "seg-label", lane.label));
  btn.setAttribute("aria-pressed", String(spec.state === "active"));
  btn.setAttribute("aria-label", spec.ariaLabel);
  btn.title = spec.title;
  btn.disabled = spec.disabled;
  if (spec.action) {
    btn.addEventListener("click", (event) => {
      event.stopPropagation();
      runCellAction(spec, { account, lane, accounts, api, onInspect, onLoginSession });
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
    if (typeof inner.style?.setProperty === "function") {
      inner.style.setProperty("--group-lanes", String(group.lanes.length));
    } else if (inner.style) {
      inner.style["--group-lanes"] = String(group.lanes.length);
    }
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

export function buildMatrixRowGroups(options) {
  const { account, groups, dashboard, accounts, api, onInspect, onLoginSession } = options;
  const wrap = el("div", "matrix-groups");
  for (const group of groups) {
    const slot = el("div", "matrix-row-group");
    slot.dataset.machine = group.machineId;
    const seg = el("div", `seg-switch${group.isLocal ? " local" : " remote"}`);
    seg.dataset.cols = String(group.lanes.length);
    seg.dataset.machine = group.machineId;
    seg.setAttribute("role", "group");
    seg.setAttribute("aria-label", `${group.machineLabel} lanes`);
    for (const lane of group.lanes) {
      seg.appendChild(
        buildMatrixCellButton({
          account,
          lane,
          dashboard,
          accounts,
          api,
          onInspect,
          onLoginSession,
        }),
      );
    }
    slot.appendChild(seg);
    wrap.appendChild(slot);
  }
  return wrap;
}

export function buildDrawerFleetLanes(options) {
  const { account, dashboard, sides, api, onLoginSession } = options;
  const groups = buildMachineLaneGroups(dashboard, sides);
  const accounts = dashboard?.accounts || [account];
  const sec = el("section", "drawer-section drawer-lanes-section");
  sec.dataset.drawerLanes = "true";
  sec.setAttribute("data-drawer-lanes", "true");
  sec.appendChild(el("h3", "section-label", "Assign across fleet"));

  const list = el("div", "drawer-lane-groups");
  for (const group of groups) {
    const row = el("div", "drawer-lane-row");
    const labelWrap = el("div", "drawer-lane-host");
    labelWrap.appendChild(el("span", `dot ${group.online ? "ok" : "offline"}`));
    labelWrap.appendChild(el("span", "drawer-lane-name", group.machineLabel));
    if (!group.online) {
      labelWrap.appendChild(el("span", "muted", "Offline"));
    }
    row.appendChild(labelWrap);

    const seg = el("div", `seg-switch${group.isLocal ? " local" : " remote"}`);
    seg.dataset.cols = String(group.lanes.length);
    seg.setAttribute("role", "group");
    seg.setAttribute("aria-label", `${group.machineLabel} lanes`);
    for (const lane of group.lanes) {
      seg.appendChild(
        buildMatrixCellButton({
          account,
          lane,
          dashboard,
          accounts,
          api,
          onInspect: null,
          onLoginSession,
          inDrawer: true,
        }),
      );
    }
    row.appendChild(seg);
    list.appendChild(row);
  }
  sec.appendChild(list);
  return sec;
}
