import { actionButton, el, iconButton, usageMeter } from "./dom.js";
import {
  countdown,
  headroom,
  multiActiveBadge,
  recommended,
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
  bestRemoteCandidate,
  buildFleetMachineGroups,
  compactAgo,
  isActiveOnAnyLane,
  isOnlineHolder,
  sameEmail,
} from "./fleet-domain.js";
import { icon } from "./icons.js";
import { confirmAndReleaseRemoteSide, laneTitleOf } from "./matrix-cells.js";
import { meterTicks, toastResult } from "./roles.js";

export function bestLocalCandidate(sideName, accounts, dashboard, sides, at) {
  const nonLive = (accounts || []).filter(
    (account) => !account.roster?.paused && !isActiveOnAnyLane(account, dashboard, sides),
  );
  const takes = sideName ? takesOn(sideName) : takesHere;
  return recommended(nonLive, takes, at);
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

  const label = laneTitleOf(lane);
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
  const laneTitle = laneTitleOf(lane);
  const btn = actionButton(`Switch to ${targetName}`, "btn secondary lane-action-btn", () => {
    if (lane.isLocal && lane.isNative) {
      api.switchTo(candidate.email);
    } else if (lane.isLocal) {
      api.switchSide(lane.side, candidate.email);
    } else {
      void switchRemotePeerSide(api, lane.machineId, lane.side, candidate.email, (res) =>
        toastResult(api, res, `Switched ${laneTitle} to ${targetName}`),
      );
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
  const laneTitle = laneTitleOf(lane);
  const btn = iconButton(icon("x", { size: 13 }), null, "btn quiet lane-release-btn", (event) => {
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
  btn.setAttribute("aria-label", `Release ${laneTitle}`);
  btn.title = `Release ${accountName} from ${laneTitle}`;
  btn.disabled = Boolean(dashboard?.banner) || Boolean(api.isBusy());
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

  const onlineHolders = accountHolders(account, dashboard).filter((holder) =>
    isOnlineHolder(holder, dashboard),
  );
  const multi = multiActiveBadge(account);
  if (onlineHolders.length >= 2 || multi) {
    const count = Math.max(2, onlineHolders.length);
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
  foot.appendChild(
    usageMeter(weekly, at, {
      className: "bar lane-bar",
      ticks: meterTicks(account, dashboard.alertThresholds),
      showPaceTick,
    }),
  );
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
  const say = account ? sentence(account, at, dashboard) : null;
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
  chip.setAttribute("aria-label", laneTitleOf(lane));
  chip.appendChild(buildChipHead(lane, account, say, hasPrompt));
  chip.appendChild(
    buildChipMain({ lane, account, accounts, dashboard, sides, at, api, onInspect, needsSwitch }),
  );
  chip.appendChild(buildChipFoot(lane, account, dashboard, at, showPaceTick));
  return chip;
}

function buildEmptyPeerChip(group, at) {
  const peer = group.peer || {};
  const chip = el("article", `lane-chip remote empty-peer${group.online ? "" : " offline"}`);
  chip.dataset.machine = group.machineId;
  chip.dataset.emptyPeer = "true";
  chip.setAttribute("aria-label", group.machineLabel);

  const head = el("div", "lane-chip-head");
  const left = el("div", "lane-chip-where");
  const beaconCls =
    group.paused || peer.lastSyncError ? "dot warn" : group.online ? "dot idle" : "dot offline";
  const beacon = el("span", beaconCls);
  beacon.setAttribute("aria-hidden", "true");
  left.appendChild(beacon);
  const titleEl = el("span", "lane-chip-title", group.machineLabel);
  titleEl.title = group.machineLabel;
  left.appendChild(titleEl);
  if (group.versionDrift) {
    const drift = el("span", "badge drift lane-drift", group.versionDrift);
    drift.title = `Version drift (${group.versionDrift})`;
    left.appendChild(drift);
  }
  head.appendChild(left);
  const statText = group.paused ? "Paused" : group.online ? "Unsynced" : "Offline";
  head.appendChild(el("span", "lane-chip-stat muted", statText));
  chip.appendChild(head);

  const main = el("div", "lane-chip-main");
  main.appendChild(el("span", "lane-account-empty muted", "No lanes reported yet"));
  chip.appendChild(main);

  const foot = el("div", "lane-chip-foot");
  foot.appendChild(
    el(
      "span",
      "lane-foot-caption",
      resolveIdleCaption({ peer, paused: group.paused, online: group.online }, at),
    ),
  );
  chip.appendChild(foot);
  return chip;
}

function scrollTrackBy(track, delta) {
  if (typeof track.scrollBy === "function") {
    track.scrollBy({ left: delta, behavior: "smooth" });
    return;
  }
  track.scrollLeft = Math.max(0, Number(track.scrollLeft || 0) + delta);
}

function buildScrollButton(track, dir) {
  const back = dir === "prev";
  const button = iconButton(
    icon(back ? "chevronLeft" : "chevronRight", { size: 14 }),
    null,
    "btn quiet icon-btn fleet-strip-scroll",
    () => scrollTrackBy(track, back ? -280 : 280),
  );
  button.dataset.dir = dir;
  button.setAttribute("aria-label", `Scroll fleet strip ${back ? "left" : "right"}`);
  return button;
}

function buildStripHeaderBar(machineCount, totalLanes, track) {
  const bar = el("div", "fleet-strip-bar");
  const machineText = `${machineCount} ${machineCount === 1 ? "machine" : "machines"}`;
  const laneText = `${totalLanes} ${totalLanes === 1 ? "lane" : "lanes"}`;
  bar.appendChild(el("span", "fleet-strip-summary", `${machineText} \u00b7 ${laneText}`));

  const nav = el("div", "fleet-strip-nav");
  nav.appendChild(buildScrollButton(track, "prev"));
  nav.appendChild(buildScrollButton(track, "next"));
  bar.appendChild(nav);
  return bar;
}

function appendGroupChips(container, group, chipCtx) {
  if (!group.lanes.length) {
    container.appendChild(buildEmptyPeerChip(group, chipCtx.at));
    return;
  }
  for (const lane of group.lanes) {
    container.appendChild(buildLaneChip(lane, chipCtx));
  }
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
  const showRemote = state?.showRemotePeersInRail ?? true;
  const allGroups = buildFleetMachineGroups(dashboard, sideList);
  const groups = showRemote ? allGroups : allGroups.filter((group) => group.isLocal);
  const totalLanes = groups.reduce((sum, group) => sum + group.lanes.length, 0);
  const totalChips = groups.reduce((sum, group) => sum + Math.max(1, group.lanes.length), 0);
  const isCarousel = totalChips >= 5;

  const cols = Math.min(4, Math.max(1, totalChips));
  if (typeof host.style?.setProperty === "function") {
    host.style.setProperty("--lane-count", String(cols));
  } else if (host.style) {
    host.style["--lane-count"] = String(cols);
  }
  host.dataset.laneCount = String(totalLanes);
  host.dataset.chipCount = String(totalChips);
  host.dataset.machineCount = String(groups.length);
  host.dataset.layout = isCarousel ? "carousel" : "grid";
  host.setAttribute("data-lane-count", String(totalLanes));
  host.setAttribute("data-chip-count", String(totalChips));
  host.setAttribute("data-layout", isCarousel ? "carousel" : "grid");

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

  if (isCarousel) {
    host.className = "fleet-strip fleet-strip-grouped";
    const track = el("div", "fleet-strip-track");
    for (const group of groups) {
      const box = el("div", "lane-machine-group");
      box.setAttribute("role", "group");
      box.setAttribute("aria-label", `${group.machineLabel} lanes`);
      box.dataset.machine = group.machineId;
      appendGroupChips(box, group, chipCtx);
      track.appendChild(box);
    }
    host.appendChild(buildStripHeaderBar(groups.length, totalLanes, track));
    host.appendChild(track);
    return host;
  }

  for (const group of groups) {
    appendGroupChips(host, group, chipCtx);
  }
  return host;
}
