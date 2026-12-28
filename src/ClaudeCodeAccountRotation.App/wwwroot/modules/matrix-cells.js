import { confirmAction, el } from "./dom.js";
import { canOfferTokenFamilyLoginForSide, switchBlocked, uniqueName } from "./domain.js";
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

export const sideTitleOf = (sideEntry) => `${sideEntry.machineLabel} \u00b7 ${sideEntry.label}`;

export async function confirmAndReleaseRemoteSide(options) {
  const { machineId, machineLabel, side, accountName, api, onDone } = options;
  const sideText = shortSideLabel(side);
  const sideTitle = `${machineLabel} \u00b7 ${sideText}`;
  const ask = api.confirm || confirmAction;
  const ok = await ask({
    title: `Release ${sideTitle}?`,
    body: `Hand ${accountName} back to ${machineLabel}'s parked store from ${sideTitle}?\n\nThat side will keep no active login afterwards until you switch it again.`,
    confirmLabel: "Release",
  });
  if (!ok) {
    return false;
  }
  await releaseRemotePeerSide(api, machineId, side, (res) => {
    const parked = res.body?.parkedAs ? ` (parked ${res.body.parkedAs})` : "";
    toastResult(api, res, `Released ${sideTitle}${parked}`);
    onDone?.(res);
  });
  return true;
}

export function switchSide(api, sideEntry, email, accountName) {
  if (sideEntry.isLocal && sideEntry.isNative) {
    api.switchTo(email);
  } else if (sideEntry.isLocal) {
    api.switchSide(sideEntry.side, email);
  } else {
    void switchRemotePeerSide(api, sideEntry.machineId, sideEntry.side, email, (res) =>
      toastResult(api, res, `Switched ${sideTitleOf(sideEntry)} to ${accountName}`),
    );
  }
}

export function releaseSide(api, sideEntry, email, accountName) {
  if (sideEntry.isLocal) {
    api.releaseSide(sideEntry.side, email);
    return;
  }
  const { machineId, machineLabel, side } = sideEntry;
  void confirmAndReleaseRemoteSide({ machineId, machineLabel, side, accountName, api });
}

function disabledLocalReason(account, dashboard, sideTitle) {
  if (dashboard.banner) {
    return "Switching is off";
  }
  if (account.cliLoggedOut) {
    return "Sign in again before switching";
  }
  if (!account.hasCredentials && !account.peerPullAvailableFrom) {
    return "Sign in first so credentials are parked here";
  }
  return `Unavailable on ${sideTitle}`;
}

function disabledCell(sideTitle, name, title) {
  return {
    state: "disabled",
    canRelease: false,
    disabled: true,
    prefix: null,
    title,
    ariaLabel: `${name} unavailable on ${sideTitle}`,
    action: null,
  };
}

function addSessionCell(sideTitle, name, dashboard, isBusy) {
  return {
    state: "needs-session",
    canRelease: false,
    disabled: Boolean(dashboard.banner) || isBusy,
    prefix: "plus",
    title: dashboard.banner
      ? "Switching is off"
      : `Add a token family to use ${name} on ${sideTitle} at the same time`,
    ariaLabel: `Add a token family for ${name} on ${sideTitle}`,
    action: "add-session",
  };
}

function readyLocalCell(account, sideTitle, name, action) {
  const isHandoff = hasPeerPullForLocalSwitch(account);
  return {
    state: isHandoff ? "handoff" : "ready",
    canRelease: false,
    disabled: false,
    prefix: isHandoff ? "handoff" : null,
    title: isHandoff
      ? `Pull a parked token family from ${account.peerPullAvailableFrom} and switch ${sideTitle}`
      : `Switch ${sideTitle} to ${name}`,
    ariaLabel: `Switch ${sideTitle} to ${name}`,
    action,
  };
}

function resolveLocalNativeCell(account, sideEntry, dashboard, name, isBusy) {
  const sideTitle = sideTitleOf(sideEntry);
  const isActive = Boolean(account.isLive && !account.cliLoggedOut);
  if (isActive) {
    return {
      state: "active",
      canRelease: false,
      disabled: true,
      prefix: "check",
      title: `Active on ${sideTitle}`,
      ariaLabel: `${name} is active on ${sideTitle}`,
      action: null,
    };
  }
  if (!account.canSwitchHere && canOfferTokenFamilyLoginForSide(account, true)) {
    return addSessionCell(sideTitle, name, dashboard, isBusy);
  }
  if (!switchBlocked(account, dashboard, isBusy)) {
    return readyLocalCell(account, sideTitle, name, "switch-local");
  }
  return disabledCell(sideTitle, name, disabledLocalReason(account, dashboard, sideTitle));
}

function resolveActiveSecondaryCell(rawSide, sideTitle, name, dashboard, isBusy) {
  const canRelease = Boolean(rawSide?.online);
  return {
    state: "active",
    canRelease,
    disabled: !canRelease || Boolean(dashboard.banner) || isBusy,
    prefix: "check",
    title: canRelease
      ? `Active on ${sideTitle}. Click to release ${name} back to parked store`
      : `Active on ${sideTitle} (offline)`,
    ariaLabel: canRelease
      ? `Release ${name} from ${sideTitle}`
      : `${name} is active on ${sideTitle}`,
    action: canRelease ? "release-local" : null,
  };
}

function resolveLocalSecondaryCell(account, sideEntry, dashboard, name, isBusy) {
  const rawSide = sideEntry.sideObj;
  const sideTitle = sideTitleOf(sideEntry);
  if (sameEmail(rawSide?.liveAccount, account.email)) {
    return resolveActiveSecondaryCell(rawSide, sideTitle, name, dashboard, isBusy);
  }
  const refusedSide = !(account.offeredTo || []).includes(rawSide.side);
  if (refusedSide && canOfferTokenFamilyLoginForSide(account, rawSide.online)) {
    return addSessionCell(sideTitle, name, dashboard, isBusy);
  }
  if (!refusedSide && !dashboard.banner && !isBusy) {
    return readyLocalCell(account, sideTitle, name, "switch-local-side");
  }
  const reason = dashboard.banner
    ? "Switching is off"
    : rawSide.online
      ? `Unavailable on ${sideTitle}`
      : `${sideTitle} is offline`;
  return disabledCell(sideTitle, name, reason);
}

function disabledTarget(reason) {
  return { state: "disabled", canSwitch: false, canRelease: false, reason };
}

function fallbackRemoteTarget(account, sideEntry, dashboard) {
  const peer = sideEntry.peer;
  const rawSide = sideEntry.sideObj;
  const sideTitle = sideTitleOf(sideEntry);
  if (sameEmail(rawSide?.liveAccount, account.email)) {
    const canRel = Boolean(
      rawSide.canRelease &&
        sideEntry.online &&
        !dashboard.syncPaused &&
        (peer?.canRemoteSwitch ?? true),
    );
    return { state: "active", canSwitch: false, canRelease: canRel, reason: null };
  }
  if (!peer?.online) {
    return disabledTarget(`${sideEntry.machineLabel} is offline`);
  }
  if (!sideEntry.online) {
    return disabledTarget(`${sideTitle} is offline`);
  }
  if (dashboard.syncPaused || peer.paused) {
    return disabledTarget("Sync is paused");
  }
  if (!(peer.canRemoteSwitch ?? true)) {
    return disabledTarget(`${sideEntry.machineLabel} is read-only`);
  }
  const onPeer = isLoggedInOnPeer(account, sideEntry.machineId, sideEntry.machineLabel);
  if (onPeer) {
    return {
      state: "local",
      canSwitch: true,
      canRelease: false,
      reason: `Parked on ${sideEntry.machineLabel}`,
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
    reason: `No free parked token family on ${sideEntry.machineLabel} or this machine`,
  };
}

function findRemoteTarget(account, sideEntry, dashboard) {
  const match = findRemoteTargetForSide(account, sideEntry.machineId, sideEntry.side);
  if (match) {
    return match;
  }
  return fallbackRemoteTarget(account, sideEntry, dashboard);
}

function resolveActiveRemoteCell(target, sideEntry, name, dashboard, isBusy) {
  const sideTitle = sideTitleOf(sideEntry);
  const canRelease = Boolean(target.canRelease);
  return {
    state: "active",
    canRelease,
    disabled: !canRelease || Boolean(dashboard.banner) || isBusy,
    prefix: "check",
    title: canRelease
      ? `Active on ${sideTitle}. Click to release ${name} back to ${sideEntry.machineLabel}'s parked store`
      : `Active on ${sideTitle}`,
    ariaLabel: canRelease
      ? `Release ${name} from ${sideTitle}`
      : `${name} is active on ${sideTitle}`,
    action: canRelease ? "release-remote" : null,
  };
}

function resolveSwitchableRemoteCell(target, sideTitle, name, dashboard, isBusy) {
  const isHandoff = target.state === "handoff";
  const blocked = !target.canSwitch || Boolean(dashboard.banner) || isBusy;
  const prefixReason = target.reason ? `${target.reason} \u00b7 ` : "";
  return {
    state: isHandoff ? "handoff" : "ready",
    canRelease: false,
    disabled: blocked,
    prefix: isHandoff ? "handoff" : null,
    title: dashboard.banner ? "Switching is off" : `${prefixReason}Switch ${sideTitle} to ${name}`,
    ariaLabel: `Switch ${sideTitle} to ${name}`,
    action: blocked ? null : "switch-remote",
  };
}

function resolveRemoteCell(ctx) {
  const { account, sideEntry, dashboard, name, isBusy, inDrawer } = ctx;
  const target = findRemoteTarget(account, sideEntry, dashboard);
  const sideTitle = sideTitleOf(sideEntry);
  if (target.state === "active") {
    return resolveActiveRemoteCell(target, sideEntry, name, dashboard, isBusy);
  }
  if (target.state === "local" || target.state === "handoff") {
    return resolveSwitchableRemoteCell(target, sideTitle, name, dashboard, isBusy);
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
        ? `Add a token family for ${name} for ${sideTitle}`
        : `Add a token family or inspect ${name} for ${sideTitle}`,
      action: canInspectOrAdd ? "inspect-or-add-session" : null,
    };
  }
  return disabledCell(sideTitle, name, target.reason || `Unavailable on ${sideTitle}`);
}

function actionKeyForCell(action, account, sideEntry) {
  if (action === "switch-local") {
    return `switch:local:${account.email}`;
  }
  if (action === "switch-local-side") {
    return `switch:${sideEntry.side}:${account.email}`;
  }
  if (action === "release-local") {
    return `release:${sideEntry.side}`;
  }
  if (action === "add-session" || action === "inspect-or-add-session") {
    return `token-family-login:${account.email}`;
  }
  if (action === "switch-remote") {
    return `switch:${sideEntry.machineId}:${sideEntry.side}:${account.email}`;
  }
  if (action === "release-remote") {
    return `release:${sideEntry.machineId}:${sideEntry.side}`;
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
  const { account, sideEntry, dashboard, name, api, inDrawer } = ctx;
  const legacyBusy = typeof api?.isActionInFlight === "function" ? false : Boolean(api?.isBusy?.());
  let spec;
  if (sideEntry.isLocal && sideEntry.isNative) {
    spec = resolveLocalNativeCell(account, sideEntry, dashboard, name, legacyBusy);
  } else if (sideEntry.isLocal) {
    spec = resolveLocalSecondaryCell(account, sideEntry, dashboard, name, legacyBusy);
  } else {
    spec = resolveRemoteCell({ account, sideEntry, dashboard, name, isBusy: legacyBusy, inDrawer });
  }
  const actionKey = actionKeyForCell(spec.action, account, sideEntry);
  const inFlight = isActionBusy(api, actionKey);
  if (inFlight && actionKey) {
    return { ...spec, actionKey, inFlight: true, disabled: true };
  }
  return { ...spec, actionKey, inFlight: false };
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

function startTokenFamilyLoginAction(account, api, onLoginSession) {
  if (onLoginSession) {
    api.startTokenFamilyLogin(account.email, (session) => onLoginSession(account.email, session));
  } else {
    api.startTokenFamilyLogin(account.email);
  }
}

function runCellAction(spec, options) {
  const { account, sideEntry, name, api, onInspect, onLoginSession } = options;
  const switchHere = () => switchSide(api, sideEntry, account.email, name);
  const release = () => releaseSide(api, sideEntry, account.email, name);
  const handlers = {
    "switch-local": switchHere,
    "switch-local-side": switchHere,
    "switch-remote": switchHere,
    "release-local": release,
    "release-remote": release,
    "add-session": () => startTokenFamilyLoginAction(account, api, onLoginSession),
    "inspect-or-add-session": () =>
      onInspect
        ? onInspect(account.email)
        : startTokenFamilyLoginAction(account, api, onLoginSession),
  };
  handlers[spec.action]?.();
}

function buildMatrixCellButton(options) {
  const { account, sideEntry, dashboard, name, api, onInspect, onLoginSession, inDrawer } = options;
  const spec = resolveCellWithContext({
    account,
    sideEntry,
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
  btn.dataset.machine = sideEntry.machineId;
  btn.dataset.side = sideEntry.side;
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
  btn.appendChild(el("span", "seg-label", sideEntry.label));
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
      runCellAction(spec, { account, sideEntry, name, api, onInspect, onLoginSession });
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
      `${group.machineLabel}: ${group.sides.map((sideEntry) => sideEntry.label).join(", ")}`,
    );
    box.dataset.machine = group.machineId;
    const inner = el("div", "matrix-head-group-inner");
    const sideCount = String(group.sides.length);
    inner.setAttribute("data-sides", sideCount);
    inner.style?.setProperty?.("--group-sides", sideCount);
    const machineEl = el("span", "matrix-machine-label", group.machineLabel);
    machineEl.title = group.online ? group.machineLabel : `${group.machineLabel} (offline)`;
    inner.appendChild(machineEl);
    const sidesRow = el("span", "matrix-side-labels");
    sidesRow.setAttribute("aria-hidden", "true");
    for (const sideEntry of group.sides) {
      sidesRow.appendChild(el("span", "matrix-side-label", sideEntry.label));
    }
    inner.appendChild(sidesRow);
    box.appendChild(inner);
    wrap.appendChild(box);
  }
  return wrap;
}

function buildSideSegment(group, cellOptions) {
  const seg = el("div", `seg-switch${group.isLocal ? " local" : " remote"}`);
  const sideCount = String(group.sides.length);
  seg.setAttribute("data-sides", sideCount);
  seg.setAttribute("role", "group");
  seg.setAttribute("aria-label", `${group.machineLabel} sides`);
  for (const sideEntry of group.sides) {
    seg.appendChild(buildMatrixCellButton({ ...cellOptions, sideEntry }));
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
    const seg = buildSideSegment(group, { account, dashboard, name, api, onInspect });
    seg.dataset.machine = group.machineId;
    slot.appendChild(seg);
    wrap.appendChild(slot);
  }
  return wrap;
}

export function buildDrawerFleetSides(options) {
  const { account, dashboard, sides, api, onLoginSession } = options;
  const groups = buildFleetMachineGroups(dashboard, sides);
  const name = uniqueName(account, dashboard?.accounts || [account]);
  const sec = el("section", "drawer-section drawer-sides-section");
  sec.setAttribute("data-drawer-sides", "true");
  sec.appendChild(el("h3", "section-label", "Assign across fleet"));

  const list = el("div", "drawer-side-groups");
  for (const group of groups) {
    const row = el("div", "drawer-side-row");
    const labelWrap = el("div", "drawer-side-host");
    const dot = el("span", `dot ${group.online ? "ok" : "offline"}`);
    dot.setAttribute("aria-hidden", "true");
    labelWrap.appendChild(dot);
    labelWrap.appendChild(el("span", "drawer-side-name", group.machineLabel));
    if (group.paused) {
      labelWrap.appendChild(el("span", "muted", "Paused"));
    } else if (!group.online) {
      labelWrap.appendChild(el("span", "muted", "Offline"));
    }
    row.appendChild(labelWrap);

    if (!group.sides.length) {
      row.appendChild(el("span", "muted drawer-side-empty", "No sides synced yet"));
      list.appendChild(row);
      continue;
    }

    const segWrap = el("div", "drawer-side-seg-wrap");
    const seg = buildSideSegment(group, {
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
