import { buildMeterBar, el } from "./dom.js";
import {
  countdown,
  headroom,
  multiActiveBadge,
  PERCENT_MAX,
  passState,
  pluralize,
  promptWording,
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
import {
  accountHolders,
  bestRemoteCandidate,
  buildFleetMachineGroups,
  compactAgo,
  isOnlineHolder,
  isUnavailableLocalCandidate,
  sameEmail,
  scopeMachineGroups,
} from "./fleet-domain.js";
import { icon } from "./icons.js";
import { laneTitleOf, releaseLane, switchLane } from "./matrix-cells.js";
import { meterTicks } from "./roles.js";

function bestLocalCandidate(options) {
  const { sideName, accounts, dashboard, sides, at, staleThresholdMinutes } = options;
  const nonLive = (accounts || []).filter(
    (account) => !isUnavailableLocalCandidate(account, dashboard, sides),
  );
  const takes = sideName ? takesOn(sideName) : takesHere;
  return recommended(nonLive, takes, at, staleThresholdMinutes);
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

function buildChipWhere(beaconClass, label, versionDrift) {
  const where = el("div", "lane-chip-where");
  const beacon = el("span", beaconClass);
  beacon.setAttribute("aria-hidden", "true");
  where.appendChild(beacon);
  const title = el("span", "lane-chip-title", label);
  title.title = label;
  where.appendChild(title);
  if (versionDrift) {
    const drift = el("span", "badge drift lane-drift", versionDrift);
    drift.title = `Version drift (${versionDrift})`;
    where.appendChild(drift);
  }
  return where;
}

function buildChipHead(lane, account, say, hasPrompt) {
  const head = el("div", "lane-chip-head");
  head.appendChild(
    buildChipWhere(
      resolveLaneBeaconClass(lane, account, say, hasPrompt),
      laneTitleOf(lane),
      lane.versionDrift,
    ),
  );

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
      stat.className = `lane-chip-stat pct ${tier(PERCENT_MAX - room)}`;
      stat.textContent = `${room}%`;
      stat.title = `${room}% headroom left`;
    }
  }
  head.appendChild(stat);
  return head;
}

function isLaneActionBusy(api, actionKey) {
  if (typeof api?.isActionInFlight === "function") {
    return Boolean(actionKey && api.isActionInFlight(actionKey));
  }
  return Boolean(api?.isBusy?.());
}

function sideKeyOf(lane) {
  return `${lane.machineId}:${lane.side}`;
}

function laneSwitchActionKey(lane, email) {
  if (lane.isLocal && lane.isNative) {
    return `switch:local:${email}`;
  }
  if (lane.isLocal) {
    return `switch:${lane.side}:${email}`;
  }
  return `switch:${lane.machineId}:${lane.side}:${email}`;
}

function isBetterBurnCandidate(candidate, currentAccount, accounts) {
  if (!candidate || !currentAccount || sameEmail(candidate.email, currentAccount.email)) {
    return false;
  }
  const candIdx = (accounts || []).findIndex((item) => sameEmail(item.email, candidate.email));
  const curIdx = (accounts || []).findIndex((item) => sameEmail(item.email, currentAccount.email));
  return candIdx >= 0 && curIdx >= 0 && candIdx < curIdx;
}

function buildLaneSwitchButton({
  lane,
  candidate,
  accounts,
  dashboard,
  api,
  variant,
  labelOverride = null,
}) {
  const isRotate = variant === "rotate";
  const targetName = uniqueName(candidate, accounts);
  const laneTitle = laneTitleOf(lane);
  const label = isRotate ? "Rotate" : labelOverride || `Switch to ${targetName}`;
  const cls = isRotate
    ? "btn quiet sm lane-action-btn side-rotate-btn"
    : "btn secondary lane-action-btn";
  const actionKey = laneSwitchActionKey(lane, candidate.email);
  const inFlight = isLaneActionBusy(api, actionKey);
  const btn = el("button", cls);
  btn.type = "button";
  btn.dataset.actionKey = actionKey;
  btn.dataset.sideKey = sideKeyOf(lane);
  if (inFlight) {
    btn.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    btn.appendChild(spin);
    btn.appendChild(el("span", null, label));
  } else {
    btn.textContent = label;
  }
  btn.addEventListener("click", (event) => {
    if (isRotate) {
      event.stopPropagation();
    }
    if (btn.disabled) {
      return;
    }
    switchLane(api, lane, candidate.email, targetName);
  });
  const tip = `${isRotate ? "Rotate" : "Switch"} ${laneTitle} to ${targetName}`;
  btn.title = tip;
  if (isRotate) {
    btn.setAttribute("aria-label", tip);
  }
  btn.disabled =
    lane.isLocal && lane.isNative
      ? switchBlocked(candidate, dashboard, inFlight)
      : Boolean(dashboard.banner) || inFlight;
  return btn;
}

function buildReleaseIconButton(lane, accountName, dashboard, api) {
  const laneTitle = laneTitleOf(lane);
  const actionKey = lane.isLocal
    ? `release:${lane.side}`
    : `release:${lane.machineId}:${lane.side}`;
  const inFlight = isLaneActionBusy(api, actionKey);
  const btn = el("button", "btn quiet lane-release-btn");
  btn.type = "button";
  btn.dataset.actionKey = actionKey;
  btn.dataset.sideKey = sideKeyOf(lane);
  btn.setAttribute("aria-label", `Release ${laneTitle}`);
  btn.title = `Release ${accountName} from ${laneTitle}`;
  btn.disabled = Boolean(dashboard?.banner) || inFlight;
  if (inFlight) {
    btn.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    btn.appendChild(spin);
  } else {
    btn.appendChild(icon("x", { size: 12 }));
  }
  btn.addEventListener("click", (event) => {
    event.stopPropagation();
    if (btn.disabled) {
      return;
    }
    releaseLane(api, lane, lane.liveAccount, accountName);
  });
  return btn;
}

function candidateForLane(options) {
  const { lane, accounts, dashboard, sides, at, staleThresholdMinutes } = options;
  if (lane.isLocal) {
    return bestLocalCandidate({
      sideName: lane.isNative ? null : lane.side,
      accounts,
      dashboard,
      sides,
      at,
      staleThresholdMinutes,
    });
  }
  return bestRemoteCandidate({
    peer: lane.peer,
    side: lane.sideObj,
    accounts,
    dashboard,
    sides,
    at,
    staleThresholdMinutes,
  });
}

function buildLaneRefreshButton({ lane, dashboard, at, api }) {
  const actionKey = "refresh:all";
  const locked = Boolean(
    dashboard?.refresh?.lockedUntil && Date.parse(dashboard.refresh.lockedUntil) > at,
  );
  const inFlight = Boolean(isLaneActionBusy(api, actionKey) || dashboard?.refresh?.inProgress);
  const label = "Refresh usage";
  const btn = el("button", "btn secondary lane-action-btn lane-refresh-btn");
  btn.type = "button";
  btn.dataset.actionKey = actionKey;
  btn.dataset.sideKey = sideKeyOf(lane);
  btn.dataset.testid = "lane-refresh-usage-btn";
  if (locked) {
    btn.setAttribute("data-base-disabled", "true");
  }
  btn.disabled = locked || inFlight;
  btn.title = locked ? passState(dashboard) : "Refresh usage for all accounts";
  if (inFlight) {
    btn.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    btn.appendChild(spin);
    btn.appendChild(el("span", null, label));
  } else {
    btn.textContent = label;
  }
  btn.addEventListener("click", (event) => {
    event.stopPropagation();
    if (!btn.disabled) {
      api?.refreshAll?.();
    }
  });
  return btn;
}

function appendMultiActiveBadge(main, account, dashboard) {
  const onlineHolders = accountHolders(account, dashboard).filter((holder) =>
    isOnlineHolder(holder, dashboard),
  );
  const multi = multiActiveBadge(account);
  if (onlineHolders.length < 2 && !multi) {
    return;
  }
  const count = Math.max(2, onlineHolders.length);
  const pill = el("span", "badge multi-active lane-2x", `${count}x`);
  pill.title = multi?.title || `Active on ${count} sides`;
  main.appendChild(pill);
}

function buildActiveChipPrimaryAction(options) {
  const {
    lane,
    account,
    accounts,
    dashboard,
    sides,
    at,
    staleThresholdMinutes,
    api,
    needsSwitch,
    prompt,
    wording,
  } = options;
  if (!lane.canSwitch || !lane.online) {
    return null;
  }
  const candidate = candidateForLane({
    lane,
    accounts,
    dashboard,
    sides,
    at,
    staleThresholdMinutes,
  });
  if (needsSwitch && candidate) {
    const labelOverride =
      prompt?.to && sameEmail(prompt.to, candidate.email) ? wording?.button : null;
    return buildLaneSwitchButton({
      lane,
      candidate,
      accounts,
      dashboard,
      api,
      variant: "switch",
      labelOverride,
    });
  }
  if (prompt && !prompt.to && prompt.unverified) {
    return buildLaneRefreshButton({ lane, dashboard, at, api });
  }
  if (candidate && isBetterBurnCandidate(candidate, account, accounts)) {
    return buildLaneSwitchButton({ lane, candidate, accounts, dashboard, api, variant: "rotate" });
  }
  return null;
}

function buildActiveChipMain(main, options) {
  const { lane, account, accounts, dashboard, api, onInspect } = options;
  const label = uniqueName(account, accounts);
  const openBtn = el("button", "lane-account-btn");
  openBtn.type = "button";
  openBtn.title = `Inspect ${label}`;
  openBtn.appendChild(el("span", "lane-account-name", label));
  openBtn.addEventListener("click", () => onInspect(account.email));
  main.appendChild(openBtn);

  appendMultiActiveBadge(main, account, dashboard);

  const actions = el("div", "lane-chip-actions");
  const primaryAction = buildActiveChipPrimaryAction(options);
  if (primaryAction) {
    actions.appendChild(primaryAction);
  }
  if (lane.canRelease) {
    actions.appendChild(buildReleaseIconButton(lane, label, dashboard, api));
  }
  if (actions.children.length) {
    main.appendChild(actions);
  }
}

function buildIdleChipMain(main, options) {
  const { lane, accounts, dashboard, sides, at, staleThresholdMinutes, api } = options;
  if (lane.liveAccount) {
    main.appendChild(el("span", "lane-account-empty", lane.liveAccount));
    if (lane.canRelease) {
      main.appendChild(buildReleaseIconButton(lane, lane.liveAccount, dashboard, api));
    }
    return;
  }
  if (!lane.online && lane.isLocal && lane.canStart) {
    const startKey = `start:${lane.side}`;
    const inFlight = isLaneActionBusy(api, startKey);
    const label = `Start ${lane.label}`;
    const btn = el("button", "btn secondary lane-action-btn");
    btn.type = "button";
    btn.dataset.actionKey = startKey;
    btn.dataset.sideKey = sideKeyOf(lane);
    btn.disabled = inFlight;
    if (inFlight) {
      btn.setAttribute("aria-busy", "true");
      const spin = el("span", "spinner");
      spin.setAttribute("aria-hidden", "true");
      btn.appendChild(spin);
      btn.appendChild(el("span", null, label));
    } else {
      btn.textContent = label;
    }
    btn.addEventListener("click", () => {
      if (!btn.disabled) {
        api.startSide(lane.side);
      }
    });
    main.appendChild(btn);
    return;
  }
  if (lane.online && lane.canSwitch) {
    const candidate = candidateForLane({
      lane,
      accounts,
      dashboard,
      sides,
      at,
      staleThresholdMinutes,
    });
    if (candidate) {
      main.appendChild(
        buildLaneSwitchButton({ lane, candidate, accounts, dashboard, api, variant: "switch" }),
      );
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
  const ticks = meterTicks(account, dashboard.alertThresholds);
  foot.appendChild(buildMeterBar(weekly, at, { className: "bar lane-bar", ticks, showPaceTick }));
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

function resolveLanePrompt(lane, prompts) {
  if (!lane.isLocal) {
    return null;
  }
  const promptKey = lane.isNative ? null : lane.side;
  return prompts.find((candidate) => candidate.side === promptKey) || null;
}

function buildLaneChip(lane, ctx) {
  const {
    accounts,
    dashboard,
    sides,
    prompts,
    at,
    staleThresholdMinutes,
    api,
    onInspect,
    showPaceTick,
  } = ctx;
  const account = lane.liveAccount
    ? accounts.find((candidate) => sameEmail(candidate.email, lane.liveAccount)) || null
    : null;
  const say = account ? sentence(account, at, dashboard, staleThresholdMinutes) : null;
  const prompt = resolveLanePrompt(lane, prompts);
  const wording = prompt ? promptWording(prompt, accounts, at, staleThresholdMinutes) : null;
  const hasPrompt = Boolean(prompt);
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
  chip.dataset.sideKey = sideKeyOf(lane);
  chip.setAttribute("aria-label", laneTitleOf(lane));
  chip.appendChild(buildChipHead(lane, account, say, hasPrompt));
  chip.appendChild(
    buildChipMain({
      lane,
      account,
      accounts,
      dashboard,
      sides,
      at,
      staleThresholdMinutes,
      api,
      onInspect,
      needsSwitch,
      prompt,
      wording,
    }),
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
  const beaconCls =
    group.paused || peer.lastSyncError ? "dot warn" : group.online ? "dot idle" : "dot offline";
  head.appendChild(buildChipWhere(beaconCls, group.machineLabel, group.versionDrift));
  const statText = group.paused ? "Paused" : group.online ? "Unsynced" : "Offline";
  head.appendChild(el("span", "lane-chip-stat muted", statText));
  chip.appendChild(head);

  const main = el("div", "lane-chip-main");
  main.appendChild(el("span", "lane-account-empty muted", "No sides reported yet"));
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
    const reducedMotion = Boolean(
      globalThis.window?.matchMedia?.("(prefers-reduced-motion: reduce)")?.matches,
    );
    track.scrollBy({ left: delta, behavior: reducedMotion ? "auto" : "smooth" });
    return;
  }
  track.scrollLeft = Math.max(0, Number(track.scrollLeft || 0) + delta);
}

const STRIP_SCROLL_STEP_PX = 280;
const CAROUSEL_MIN_CHIPS = 5;
const STRIP_MAX_COLUMNS = 4;

function buildScrollButton(track, dir) {
  const [side, iconName, delta] =
    dir === "prev"
      ? ["left", "chevronLeft", -STRIP_SCROLL_STEP_PX]
      : ["right", "chevronRight", STRIP_SCROLL_STEP_PX];
  const btn = el("button", "btn quiet icon-btn fleet-strip-scroll");
  btn.type = "button";
  btn.dataset.dir = dir;
  btn.setAttribute("aria-label", `Scroll fleet strip ${side}`);
  btn.appendChild(icon(iconName, { size: 14 }));
  btn.addEventListener("click", () => scrollTrackBy(track, delta));
  return btn;
}

function buildStripHeaderBar(machineCount, totalLanes, track) {
  const bar = el("div", "fleet-strip-bar");
  const summary = `${pluralize(machineCount, "machine")} \u00b7 ${pluralize(totalLanes, "side")}`;
  bar.appendChild(el("span", "fleet-strip-summary", summary));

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
  const { dashboard, sides, state, policy, api, onInspect } = options;
  const host = el("section", "fleet-strip");
  host.id = "now";
  host.setAttribute("aria-label", "Active fleet sides");
  if (!dashboard) {
    return host;
  }
  const accounts = dashboard.accounts || [];
  const sideList = sides || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const staleThresholdMinutes = policy?.staleThresholdMinutes;
  const prompts = switchPrompts(accounts, sideList, at, staleThresholdMinutes, {
    excludeCandidate: (account) => isUnavailableLocalCandidate(account, dashboard, sideList),
  });
  const showRemote = state?.showRemotePeersInRail ?? true;
  const allGroups = buildFleetMachineGroups(dashboard, sideList);
  const visibleGroups = showRemote ? allGroups : allGroups.filter((group) => group.isLocal);
  const groups =
    state?.selectedMachine === undefined
      ? visibleGroups
      : scopeMachineGroups(visibleGroups, state.selectedMachine);
  const totalLanes = groups.reduce((sum, group) => sum + group.lanes.length, 0);
  const totalChips = groups.reduce((sum, group) => sum + Math.max(1, group.lanes.length), 0);
  const isCarousel = totalChips >= CAROUSEL_MIN_CHIPS;

  const cols = Math.min(STRIP_MAX_COLUMNS, Math.max(1, totalChips));
  if (typeof host.style?.setProperty === "function") {
    host.style.setProperty("--lane-count", String(cols));
  } else if (host.style) {
    host.style["--lane-count"] = String(cols);
  }
  host.dataset.laneCount = String(totalLanes);
  host.dataset.chipCount = String(totalChips);
  host.dataset.machineCount = String(groups.length);
  host.dataset.layout = isCarousel ? "carousel" : "grid";

  const chipCtx = {
    accounts,
    dashboard,
    sides: sideList,
    prompts,
    at,
    staleThresholdMinutes,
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
      box.setAttribute("aria-label", `${group.machineLabel} sides`);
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
