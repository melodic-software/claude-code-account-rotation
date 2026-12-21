import { actionButton, el } from "./dom.js";
import {
  barWidth,
  countdown,
  elapsedWeekPercent,
  headroom,
  meterTone,
  multiActiveBadge,
  percentText,
  reading,
  recommended,
  resetLine,
  resetTitle,
  secondsUntil,
  sentence,
  spent,
  switchBlocked,
  switchPrompts,
  takesHere,
  takesOn,
  tier,
  unbroken,
  uniqueName,
} from "./domain.js";
import { switchRemotePeerSide } from "./fleet-api.js";
import {
  accountHolders,
  compactAgo,
  findRemoteTargetForSide,
  isActiveOnAnyLane,
  isNativeSideName,
  localNativeSideName,
  sameEmail,
  shortSideLabel,
  shortVersion,
} from "./fleet-domain.js";
import { icon } from "./icons.js";
import { confirmAndReleaseRemoteSide } from "./matrix-cells.js";
import { meterTicks, refused } from "./roles.js";

function findRemoteTarget(account, peer, side) {
  return findRemoteTargetForSide(account, peer.machineId || peer.machine, side.side);
}

export function bestLocalCandidate(sideName, accounts, dashboard, sides, at) {
  const nonLive = (accounts || []).filter(
    (account) => !account.roster?.paused && !isActiveOnAnyLane(account, dashboard, sides),
  );
  const takes = sideName ? takesOn(sideName) : takesHere;
  return recommended(nonLive, takes, at);
}

export function bestRemoteCandidate(options) {
  const { peer, side, accounts, dashboard, sides, at } = options;
  const peerLabelLower = String(peer.label || "").toLowerCase();
  const eligible = (accounts || []).filter(
    (account) =>
      !sameEmail(account.email, side.liveAccount) &&
      !account.roster?.paused &&
      account.standing === "usable" &&
      !isActiveOnAnyLane(account, dashboard, sides),
  );
  const peerReady = recommended(
    eligible,
    (account) => {
      const target = findRemoteTarget(account, peer, side);
      if (target) {
        return target.state === "local" && target.canSwitch;
      }
      return (account.peerLoggedInMachines || []).some(
        (machine) => String(machine || "").toLowerCase() === peerLabelLower,
      );
    },
    at,
  );
  if (peerReady) {
    return peerReady;
  }
  return recommended(
    eligible,
    (account) => {
      const target = findRemoteTarget(account, peer, side);
      if (target) {
        return target.state === "handoff" && target.canSwitch;
      }
      return Boolean(account.hasCredentials && Number(account.parkedSessionCount || 0) > 0);
    },
    at,
  );
}

function buildLocalLanes(dashboard, sides) {
  const accounts = dashboard.accounts || [];
  const liveHere = accounts.find((account) => account.isLive) || null;
  const localLabel = dashboard.machineLabel || "Desktop";
  const nativeSide = localNativeSideName(dashboard);
  const lanes = [
    {
      isLocal: true,
      isNative: true,
      machineId: dashboard.machineId || "local",
      machineLabel: localLabel,
      side: nativeSide,
      label: shortSideLabel(nativeSide),
      online: true,
      paused: false,
      liveAccount: liveHere?.email || null,
      canRelease: false,
      canSwitch: true,
      canStart: false,
      versionDrift: null,
      peer: null,
      sideObj: null,
    },
  ];
  for (const side of sides || []) {
    const driftText =
      typeof side.versionDrift === "string"
        ? side.versionDrift
        : `Version ${shortVersion(side.version) || "drift"}`;
    lanes.push({
      isLocal: true,
      isNative: false,
      machineId: dashboard.machineId || "local",
      machineLabel: localLabel,
      side: side.side,
      label: shortSideLabel(side.side),
      online: Boolean(side.online),
      paused: false,
      liveAccount: side.liveAccount || null,
      canRelease: Boolean(side.online && side.liveAccount),
      canSwitch: Boolean(side.online),
      canStart: Boolean(side.canStart),
      versionDrift: side.versionDrift ? driftText : null,
      peer: null,
      sideObj: side,
    });
  }
  return lanes;
}

function canReleaseRemoteLane(peer, side, accounts, canControl) {
  if (!side.liveAccount) {
    return false;
  }
  const liveAcct = accounts.find((candidate) => sameEmail(candidate.email, side.liveAccount));
  const target = liveAcct ? findRemoteTarget(liveAcct, peer, side) : null;
  return target ? Boolean(target.canRelease) : Boolean(canControl && side.canRelease);
}

function buildRemoteLaneEntry(peer, side, dashboard, accounts) {
  const peerLabel = peer.label || peer.machineId;
  const drift = peer.versionDrift ? shortVersion(peer.version) || "drift" : null;
  const online = Boolean(peer.online && !peer.paused && side.online);
  const canControl = Boolean(
    (peer.canRemoteSwitch ?? true) && !dashboard.syncPaused && !peer.paused && online,
  );
  return {
    isLocal: false,
    isNative: isNativeSideName(side.side),
    machineId: peer.machineId,
    machineLabel: peerLabel,
    side: side.side,
    label: shortSideLabel(side.side),
    online,
    paused: Boolean(peer.paused),
    liveAccount: side.liveAccount || null,
    canRelease: canReleaseRemoteLane(peer, side, accounts, canControl),
    canSwitch: canControl,
    canStart: false,
    versionDrift: drift,
    peer,
    sideObj: side,
  };
}

function buildRemoteLanes(dashboard) {
  const accounts = dashboard.accounts || [];
  const lanes = [];
  for (const peer of dashboard.remotePeers || []) {
    const rawSides = peer.sides?.length
      ? peer.sides
      : [{ side: "windows", online: false, liveAccount: null, canRelease: false }];
    for (const side of rawSides) {
      lanes.push(buildRemoteLaneEntry(peer, side, dashboard, accounts));
    }
  }
  return lanes;
}

function collectStripLanes(dashboard, sides, showRemote) {
  const local = buildLocalLanes(dashboard, sides);
  return showRemote ? local.concat(buildRemoteLanes(dashboard)) : local;
}

function resolveLaneBeaconClass(lane, account, say, hasPrompt) {
  if (lane.paused || lane.peer?.lastSyncError) {
    return "dot warn";
  }
  if (!lane.online) {
    return "dot offline";
  }
  if (!account && !lane.liveAccount) {
    return "dot idle";
  }
  if (account?.cliLoggedOut || say?.kind === "crit") {
    return "beacon live crit";
  }
  if (hasPrompt || say?.kind === "warn" || say?.kind === "high") {
    return `beacon live ${say?.kind || "warn"}`;
  }
  return "beacon live";
}

function buildChipHead(lane, account, say, hasPrompt) {
  const head = el("div", "lane-chip-head");
  const left = el("div", "lane-chip-where");
  const beacon = el("span", resolveLaneBeaconClass(lane, account, say, hasPrompt));
  beacon.setAttribute("aria-hidden", "true");
  left.appendChild(beacon);

  const label = `${lane.machineLabel} \u00b7 ${lane.label}`;
  const titleEl = el("span", "lane-chip-title", label);
  titleEl.title = label;
  left.appendChild(titleEl);

  if (lane.versionDrift) {
    const drift = el("span", "badge drift lane-drift", lane.versionDrift);
    drift.title = `Version drift (${lane.versionDrift})`;
    left.appendChild(drift);
  }
  head.appendChild(left);

  const stat = el("span", "lane-chip-stat");
  if (lane.paused) {
    stat.className = "lane-chip-stat muted";
    stat.textContent = "Paused";
  } else if (!lane.online) {
    stat.className = "lane-chip-stat muted";
    stat.textContent = "Offline";
  } else if (!account && !lane.liveAccount) {
    stat.className = "lane-chip-stat muted";
    stat.textContent = "Idle";
  } else {
    const room = account ? headroom(account) : null;
    if (room === null) {
      stat.className = "lane-chip-stat muted";
      stat.textContent = "Live";
    } else {
      stat.className = `lane-chip-stat pct ${tier(100 - room)}`;
      stat.textContent = `${room}%`;
      stat.title = `${room}% headroom left`;
    }
  }
  head.appendChild(stat);
  return head;
}

function buildQuickSwitchButton(lane, candidate, accounts, dashboard, api) {
  const targetName = uniqueName(candidate, accounts);
  const laneTitle = `${lane.machineLabel} \u00b7 ${lane.label}`;
  const btn = actionButton(`Switch to ${targetName}`, "btn secondary lane-action-btn", () => {
    if (lane.isLocal && lane.isNative) {
      api.switchTo(candidate.email);
    } else if (lane.isLocal) {
      api.switchSide(lane.side, candidate.email);
    } else {
      void switchRemotePeerSide(api, lane.machineId, lane.side, candidate.email, (res) => {
        api.showToast?.(
          res.ok ? `Switched ${laneTitle} to ${targetName}` : refused(res.body),
          res.ok ? "ok" : "error",
        );
      });
    }
  });
  btn.title = `Switch ${laneTitle} to ${targetName}`;
  btn.disabled =
    lane.isLocal && lane.isNative
      ? switchBlocked(candidate, dashboard, api.isBusy())
      : Boolean(dashboard.banner) || api.isBusy();
  return btn;
}

function buildReleaseIconButton(lane, accountName, dashboard, api) {
  const laneTitle = `${lane.machineLabel} \u00b7 ${lane.label}`;
  const btn = el("button", "btn quiet lane-release-btn");
  btn.type = "button";
  btn.setAttribute("aria-label", `Release ${laneTitle}`);
  btn.title = `Release ${accountName} from ${laneTitle}`;
  btn.disabled = Boolean(dashboard?.banner) || Boolean(api.isBusy());
  btn.appendChild(icon("x", { size: 13 }));
  btn.addEventListener("click", (event) => {
    event.stopPropagation();
    if (lane.isLocal) {
      api.releaseSide(lane.side, lane.liveAccount);
    } else {
      void confirmAndReleaseRemoteSide({
        machineId: lane.machineId,
        machineLabel: lane.machineLabel,
        side: lane.side,
        accountName,
        api,
      });
    }
  });
  return btn;
}

function candidateForLane(lane, accounts, dashboard, sides, at) {
  if (lane.isLocal) {
    return bestLocalCandidate(lane.isNative ? null : lane.side, accounts, dashboard, sides, at);
  }
  return bestRemoteCandidate({
    peer: lane.peer,
    side: lane.sideObj,
    accounts,
    dashboard,
    sides,
    at,
  });
}

function buildActiveChipMain(main, options) {
  const { lane, account, accounts, dashboard, sides, at, api, onInspect, needsSwitch } = options;
  const label = uniqueName(account, accounts);
  const openBtn = el("button", "lane-account-btn");
  openBtn.type = "button";
  openBtn.title = `Inspect ${label}`;
  openBtn.appendChild(el("span", "lane-account-name", label));
  openBtn.addEventListener("click", () => onInspect(account.email));
  main.appendChild(openBtn);

  const holders = accountHolders(account, dashboard);
  const multi = multiActiveBadge(account);
  if (holders.length >= 2 || multi) {
    const count = Math.max(2, holders.length);
    const pill = el("span", "badge multi-active lane-2x", `${count}x`);
    pill.title = multi?.title || `Active on ${count} lanes`;
    main.appendChild(pill);
  }

  const actions = el("div", "lane-chip-actions");
  if (needsSwitch && lane.canSwitch) {
    const candidate = candidateForLane(lane, accounts, dashboard, sides, at);
    if (candidate) {
      actions.appendChild(buildQuickSwitchButton(lane, candidate, accounts, dashboard, api));
    }
  }
  if (lane.canRelease) {
    actions.appendChild(buildReleaseIconButton(lane, label, dashboard, api));
  }
  if (actions.children.length) {
    main.appendChild(actions);
  }
}

function buildIdleChipMain(main, options) {
  const { lane, accounts, dashboard, sides, at, api } = options;
  if (lane.liveAccount) {
    main.appendChild(el("span", "lane-account-empty", lane.liveAccount));
    if (lane.canRelease) {
      main.appendChild(buildReleaseIconButton(lane, lane.liveAccount, dashboard, api));
    }
    return;
  }
  if (!lane.online && lane.isLocal && lane.canStart) {
    main.appendChild(
      actionButton(`Start ${lane.label}`, "btn secondary lane-action-btn", () =>
        api.startSide(lane.side),
      ),
    );
    return;
  }
  if (lane.online && lane.canSwitch) {
    const candidate = candidateForLane(lane, accounts, dashboard, sides, at);
    if (candidate) {
      main.appendChild(buildQuickSwitchButton(lane, candidate, accounts, dashboard, api));
      return;
    }
  }
  const idleText = lane.paused
    ? "Sync paused"
    : lane.online
      ? "No account active"
      : "Not answering";
  main.appendChild(el("span", "lane-account-empty muted", idleText));
}

function buildChipMain(options) {
  const main = el("div", "lane-chip-main");
  if (options.account) {
    buildActiveChipMain(main, options);
  } else {
    buildIdleChipMain(main, options);
  }
  return main;
}

function buildWeeklyTrack(weekly, account, dashboard, at, showPaceTick) {
  const track = el("div", "bar lane-bar");
  const pace =
    showPaceTick && weekly.kind === "weekly_all" ? elapsedWeekPercent(weekly.resetsAt, at) : null;
  const summaryParts = [
    `${weekly.label}: ${reading(weekly)}`,
    resetLine(weekly, at),
    pace === null ? null : `elapsed week pace ${percentText(pace)}`,
  ].filter(Boolean);
  const summary = summaryParts.join(" \u00b7 ");
  track.title = summary;
  track.setAttribute("role", "meter");
  track.setAttribute("aria-label", summary);
  track.setAttribute("aria-valuemin", "0");
  track.setAttribute("aria-valuemax", "100");
  if (weekly.known && !weekly.windowReset && weekly.percent !== null) {
    track.setAttribute("aria-valuenow", String(Math.round(weekly.percent)));
  }
  const width = barWidth(weekly);
  const fill = el("i", meterTone(weekly));
  fill.style.width = `${width}%`;
  if (width > 0) {
    fill.dataset.nonzero = "";
  }
  track.appendChild(fill);
  if (pace !== null) {
    const marker = el("b", "pace-tick");
    marker.style.left = `${pace}%`;
    track.appendChild(marker);
  }
  for (const tickPct of meterTicks(account, dashboard.alertThresholds)) {
    const tick = el("b", "tick");
    tick.style.left = `${tickPct}%`;
    track.appendChild(tick);
  }
  return track;
}

function resolveIdleCaption(lane, at) {
  if (!lane.peer) {
    return lane.online ? "Ready for assignment" : lane.sideObj?.detail || "Offline";
  }
  if (lane.paused) {
    return "Peer paused";
  }
  if (lane.peer.lastSyncError) {
    return lane.peer.lastSyncError;
  }
  if (lane.online) {
    const rel = compactAgo(lane.peer.lastSyncedAt || lane.peer.lastSeenAt, at);
    return rel ? `Synced ${rel}` : "Online";
  }
  const seen = compactAgo(lane.peer.lastSeenAt, at);
  return seen ? `Last seen ${seen}` : "Not synced yet";
}

function buildChipFoot(lane, account, dashboard, at, showPaceTick) {
  const foot = el("div", "lane-chip-foot");
  const weekly = account
    ? account.usage.limits.find((limit) => limit.kind === "weekly_all") ||
      account.usage.limits[0] ||
      null
    : null;
  if (!weekly) {
    foot.appendChild(el("span", "lane-foot-caption", resolveIdleCaption(lane, at)));
    return foot;
  }
  foot.appendChild(buildWeeklyTrack(weekly, account, dashboard, at, showPaceTick));
  const timer = el("span", "lane-reset");
  const hasFutureReset =
    Boolean(weekly.resetsAt) && !weekly.windowReset && Date.parse(weekly.resetsAt) > at;
  if (hasFutureReset) {
    timer.textContent = unbroken(countdown(secondsUntil(weekly.resetsAt, at)));
    timer.title = `7-day reset, ${resetTitle(weekly.resetsAt)}`;
  } else {
    timer.textContent = "\u2013";
    timer.className = "lane-reset muted";
  }
  foot.appendChild(timer);
  return foot;
}

function buildLaneChip(lane, ctx) {
  const { accounts, dashboard, sides, prompts, at, api, onInspect, showPaceTick } = ctx;
  const account = lane.liveAccount
    ? accounts.find((candidate) => sameEmail(candidate.email, lane.liveAccount)) || null
    : null;
  const say = account ? sentence(account, at) : null;
  const promptKey = lane.isLocal ? (lane.isNative ? null : lane.side) : undefined;
  const hasPrompt =
    promptKey !== undefined && prompts.some((candidate) => candidate.side === promptKey);
  const needsSwitch = Boolean(hasPrompt || say?.kind === "crit" || (account && spent(account)));
  const isIdle = !account && !lane.liveAccount && lane.online;
  const cls = [
    "lane-chip",
    lane.isLocal ? "local" : "remote",
    lane.online ? "" : "offline",
    isIdle ? "idle" : "",
    needsSwitch ? "attention" : "",
  ]
    .filter(Boolean)
    .join(" ");
  const chip = el("article", cls);
  chip.dataset.machine = lane.machineId;
  chip.dataset.side = lane.side;
  chip.setAttribute("aria-label", `${lane.machineLabel} \u00b7 ${lane.label}`);
  chip.appendChild(buildChipHead(lane, account, say, hasPrompt));
  chip.appendChild(
    buildChipMain({ lane, account, accounts, dashboard, sides, at, api, onInspect, needsSwitch }),
  );
  chip.appendChild(buildChipFoot(lane, account, dashboard, at, showPaceTick));
  return chip;
}

export function renderFleetStrip(options) {
  const { dashboard, sides, state, api, onInspect } = options;
  const host = el("section", "fleet-strip");
  host.id = "now";
  host.setAttribute("aria-label", "Active fleet lanes");
  if (!dashboard) {
    return host;
  }
  const accounts = dashboard.accounts || [];
  const sideList = sides || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const prompts = switchPrompts(accounts, sideList, at);
  const lanes = collectStripLanes(dashboard, sideList, state?.showRemotePeersInRail ?? true);
  const cols = Math.min(4, Math.max(1, lanes.length));
  if (typeof host.style?.setProperty === "function") {
    host.style.setProperty("--lane-count", String(cols));
  } else if (host.style) {
    host.style["--lane-count"] = String(cols);
  }
  host.dataset.laneCount = String(lanes.length);

  const chipCtx = {
    accounts,
    dashboard,
    sides: sideList,
    prompts,
    at,
    api,
    onInspect,
    showPaceTick: Boolean(state?.showPaceTick),
  };
  for (const lane of lanes) {
    host.appendChild(buildLaneChip(lane, chipCtx));
  }
  return host;
}
