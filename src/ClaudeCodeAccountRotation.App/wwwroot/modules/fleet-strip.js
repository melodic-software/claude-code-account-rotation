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
import { releaseSide, sideTitleOf, switchSide } from "./matrix-cells.js";
import { meterTicks } from "./roles.js";

function bestLocalCandidate(options) {
  const { sideName, accounts, dashboard, sides, at, staleThresholdMinutes } = options;
  const nonLive = (accounts || []).filter(
    (account) => !isUnavailableLocalCandidate(account, dashboard, sides),
  );
  const takes = sideName ? takesOn(sideName) : takesHere;
  return recommended(nonLive, takes, at, staleThresholdMinutes);
}

function resolveSideBeaconClass(sideEntry, account, say, hasPrompt) {
  if (sideEntry.paused || sideEntry.peer?.lastSyncError) {
    return "dot warn";
  }
  if (!sideEntry.online) {
    return "dot offline";
  }
  if (!account && !sideEntry.liveAccount) {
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
  const where = el("div", "side-chip-where");
  const beacon = el("span", beaconClass);
  beacon.setAttribute("aria-hidden", "true");
  where.appendChild(beacon);
  const title = el("span", "side-chip-title", label);
  title.title = label;
  where.appendChild(title);
  if (versionDrift) {
    const drift = el("span", "badge drift side-drift", versionDrift);
    drift.title = `Version drift (${versionDrift})`;
    where.appendChild(drift);
  }
  return where;
}

function buildChipHead(sideEntry, account, say, hasPrompt) {
  const head = el("div", "side-chip-head");
  head.appendChild(
    buildChipWhere(
      resolveSideBeaconClass(sideEntry, account, say, hasPrompt),
      sideTitleOf(sideEntry),
      sideEntry.versionDrift,
    ),
  );

  const stat = el("span", "side-chip-stat");
  if (sideEntry.paused) {
    stat.className = "side-chip-stat muted";
    stat.textContent = "Paused";
  } else if (!sideEntry.online) {
    stat.className = "side-chip-stat muted";
    stat.textContent = "Offline";
  } else if (!account && !sideEntry.liveAccount) {
    stat.className = "side-chip-stat muted";
    stat.textContent = "Idle";
  } else {
    const room = account ? headroom(account) : null;
    if (room === null) {
      stat.className = "side-chip-stat muted";
      stat.textContent = "Live";
    } else {
      stat.className = `side-chip-stat pct ${tier(PERCENT_MAX - room)}`;
      stat.textContent = `${room}%`;
      stat.title = `${room}% headroom left`;
    }
  }
  head.appendChild(stat);
  return head;
}

function isSideActionBusy(api, actionKey) {
  if (typeof api?.isActionInFlight === "function") {
    return Boolean(actionKey && api.isActionInFlight(actionKey));
  }
  return Boolean(api?.isBusy?.());
}

function sideKeyOf(sideEntry) {
  return `${sideEntry.machineId}:${sideEntry.side}`;
}

function sideSwitchActionKey(sideEntry, email) {
  if (sideEntry.isLocal && sideEntry.isNative) {
    return `switch:local:${email}`;
  }
  if (sideEntry.isLocal) {
    return `switch:${sideEntry.side}:${email}`;
  }
  return `switch:${sideEntry.machineId}:${sideEntry.side}:${email}`;
}

function isBetterBurnCandidate(candidate, currentAccount, accounts) {
  if (!candidate || !currentAccount || sameEmail(candidate.email, currentAccount.email)) {
    return false;
  }
  const candIdx = (accounts || []).findIndex((item) => sameEmail(item.email, candidate.email));
  const curIdx = (accounts || []).findIndex((item) => sameEmail(item.email, currentAccount.email));
  return candIdx >= 0 && curIdx >= 0 && candIdx < curIdx;
}

function buildSideSwitchButton({
  sideEntry,
  candidate,
  accounts,
  dashboard,
  api,
  variant,
  labelOverride = null,
}) {
  const isRotate = variant === "rotate";
  const targetName = uniqueName(candidate, accounts);
  const sideTitle = sideTitleOf(sideEntry);
  const label = isRotate ? "Rotate" : labelOverride || `Switch to ${targetName}`;
  const cls = isRotate
    ? "btn quiet sm side-action-btn side-rotate-btn"
    : "btn secondary side-action-btn";
  const actionKey = sideSwitchActionKey(sideEntry, candidate.email);
  const inFlight = isSideActionBusy(api, actionKey);
  const btn = el("button", cls);
  btn.type = "button";
  btn.dataset.actionKey = actionKey;
  btn.dataset.sideKey = sideKeyOf(sideEntry);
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
    switchSide(api, sideEntry, candidate.email, targetName);
  });
  const tip = `${isRotate ? "Rotate" : "Switch"} ${sideTitle} to ${targetName}`;
  btn.title = tip;
  if (isRotate) {
    btn.setAttribute("aria-label", tip);
  }
  btn.disabled =
    sideEntry.isLocal && sideEntry.isNative
      ? switchBlocked(candidate, dashboard, inFlight)
      : Boolean(dashboard.banner) || inFlight;
  return btn;
}

function buildReleaseIconButton(sideEntry, accountName, dashboard, api) {
  const sideTitle = sideTitleOf(sideEntry);
  const actionKey = sideEntry.isLocal
    ? `release:${sideEntry.side}`
    : `release:${sideEntry.machineId}:${sideEntry.side}`;
  const inFlight = isSideActionBusy(api, actionKey);
  const btn = el("button", "btn quiet side-release-btn");
  btn.type = "button";
  btn.dataset.actionKey = actionKey;
  btn.dataset.sideKey = sideKeyOf(sideEntry);
  btn.setAttribute("aria-label", `Release ${sideTitle}`);
  btn.title = `Release ${accountName} from ${sideTitle}`;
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
    releaseSide(api, sideEntry, sideEntry.liveAccount, accountName);
  });
  return btn;
}

function candidateForSide(options) {
  const { sideEntry, accounts, dashboard, sides, at, staleThresholdMinutes } = options;
  if (sideEntry.isLocal) {
    return bestLocalCandidate({
      sideName: sideEntry.isNative ? null : sideEntry.side,
      accounts,
      dashboard,
      sides,
      at,
      staleThresholdMinutes,
    });
  }
  return bestRemoteCandidate({
    peer: sideEntry.peer,
    side: sideEntry.sideObj,
    accounts,
    dashboard,
    sides,
    at,
    staleThresholdMinutes,
  });
}

function buildSideRefreshButton({ sideEntry, dashboard, at, api }) {
  const actionKey = "refresh:all";
  const locked = Boolean(
    dashboard?.refresh?.lockedUntil && Date.parse(dashboard.refresh.lockedUntil) > at,
  );
  const inFlight = Boolean(isSideActionBusy(api, actionKey) || dashboard?.refresh?.inProgress);
  const label = "Refresh usage";
  const btn = el("button", "btn secondary side-action-btn side-refresh-btn");
  btn.type = "button";
  btn.dataset.actionKey = actionKey;
  btn.dataset.sideKey = sideKeyOf(sideEntry);
  btn.dataset.testid = "side-refresh-usage-btn";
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
  const pill = el("span", "badge multi-active side-2x", `${count}x`);
  pill.title = multi?.title || `Active on ${count} sides`;
  main.appendChild(pill);
}

function buildActiveChipPrimaryAction(options) {
  const {
    sideEntry,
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
  if (!sideEntry.canSwitch || !sideEntry.online) {
    return null;
  }
  const candidate = candidateForSide({
    sideEntry,
    accounts,
    dashboard,
    sides,
    at,
    staleThresholdMinutes,
  });
  if (needsSwitch && candidate) {
    const labelOverride =
      prompt?.to && sameEmail(prompt.to, candidate.email) ? wording?.button : null;
    return buildSideSwitchButton({
      sideEntry,
      candidate,
      accounts,
      dashboard,
      api,
      variant: "switch",
      labelOverride,
    });
  }
  if (prompt && !prompt.to && prompt.unverified) {
    return buildSideRefreshButton({ sideEntry, dashboard, at, api });
  }
  if (candidate && isBetterBurnCandidate(candidate, account, accounts)) {
    return buildSideSwitchButton({
      sideEntry,
      candidate,
      accounts,
      dashboard,
      api,
      variant: "rotate",
    });
  }
  return null;
}

function buildActiveChipMain(main, options) {
  const { sideEntry, account, accounts, dashboard, api, onInspect } = options;
  const label = uniqueName(account, accounts);
  const openBtn = el("button", "side-account-btn");
  openBtn.type = "button";
  openBtn.title = `Inspect ${label}`;
  openBtn.appendChild(el("span", "side-account-name", label));
  openBtn.addEventListener("click", () => onInspect(account.email));
  main.appendChild(openBtn);

  appendMultiActiveBadge(main, account, dashboard);

  const actions = el("div", "side-chip-actions");
  const primaryAction = buildActiveChipPrimaryAction(options);
  if (primaryAction) {
    actions.appendChild(primaryAction);
  }
  if (sideEntry.canRelease) {
    actions.appendChild(buildReleaseIconButton(sideEntry, label, dashboard, api));
  }
  if (actions.children.length) {
    main.appendChild(actions);
  }
}

function buildIdleChipMain(main, options) {
  const { sideEntry, accounts, dashboard, sides, at, staleThresholdMinutes, api } = options;
  if (sideEntry.liveAccount) {
    main.appendChild(el("span", "side-account-empty", sideEntry.liveAccount));
    if (sideEntry.canRelease) {
      main.appendChild(buildReleaseIconButton(sideEntry, sideEntry.liveAccount, dashboard, api));
    }
    return;
  }
  if (!sideEntry.online && sideEntry.isLocal && sideEntry.canStart) {
    const startKey = `start:${sideEntry.side}`;
    const inFlight = isSideActionBusy(api, startKey);
    const label = `Start ${sideEntry.label}`;
    const btn = el("button", "btn secondary side-action-btn");
    btn.type = "button";
    btn.dataset.actionKey = startKey;
    btn.dataset.sideKey = sideKeyOf(sideEntry);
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
        api.startSide(sideEntry.side);
      }
    });
    main.appendChild(btn);
    return;
  }
  if (sideEntry.online && sideEntry.canSwitch) {
    const candidate = candidateForSide({
      sideEntry,
      accounts,
      dashboard,
      sides,
      at,
      staleThresholdMinutes,
    });
    if (candidate) {
      main.appendChild(
        buildSideSwitchButton({
          sideEntry,
          candidate,
          accounts,
          dashboard,
          api,
          variant: "switch",
        }),
      );
      return;
    }
  }
  const idleText = sideEntry.paused
    ? "Sync paused"
    : sideEntry.online
      ? "No account active"
      : "Not answering";
  main.appendChild(el("span", "side-account-empty muted", idleText));
}

function buildChipMain(options) {
  const main = el("div", "side-chip-main");
  if (options.account) {
    buildActiveChipMain(main, options);
  } else {
    buildIdleChipMain(main, options);
  }
  return main;
}

function resolveIdleCaption(sideEntry, at) {
  if (!sideEntry.peer) {
    return sideEntry.online ? "Ready for assignment" : sideEntry.sideObj?.detail || "Offline";
  }
  if (sideEntry.paused) {
    return "Peer paused";
  }
  if (sideEntry.peer.lastSyncError) {
    return sideEntry.peer.lastSyncError;
  }
  if (sideEntry.online) {
    const rel = compactAgo(sideEntry.peer.lastSyncedAt || sideEntry.peer.lastSeenAt, at);
    return rel ? `Synced ${rel}` : "Online";
  }
  const seen = compactAgo(sideEntry.peer.lastSeenAt, at);
  return seen ? `Last seen ${seen}` : "Not synced yet";
}

function buildChipFoot(sideEntry, account, dashboard, at, showPaceTick) {
  const foot = el("div", "side-chip-foot");
  const weekly = account
    ? account.usage.limits.find((limit) => limit.kind === "weekly_all") ||
      account.usage.limits[0] ||
      null
    : null;
  if (!weekly) {
    foot.appendChild(el("span", "side-foot-caption", resolveIdleCaption(sideEntry, at)));
    return foot;
  }
  const ticks = meterTicks(account, dashboard.alertThresholds);
  foot.appendChild(buildMeterBar(weekly, at, { className: "bar side-bar", ticks, showPaceTick }));
  const timer = el("span", "side-reset");
  const hasFutureReset =
    Boolean(weekly.resetsAt) && !weekly.windowReset && Date.parse(weekly.resetsAt) > at;
  if (hasFutureReset) {
    timer.textContent = unbroken(countdown(secondsUntil(weekly.resetsAt, at)));
    timer.title = `7-day reset, ${resetTitle(weekly.resetsAt)}`;
  } else {
    timer.textContent = "\u2013";
    timer.className = "side-reset muted";
  }
  foot.appendChild(timer);
  return foot;
}

function resolveSidePrompt(sideEntry, prompts) {
  if (!sideEntry.isLocal) {
    return null;
  }
  const promptKey = sideEntry.isNative ? null : sideEntry.side;
  return prompts.find((candidate) => candidate.side === promptKey) || null;
}

function buildSideChip(sideEntry, ctx) {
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
  const account = sideEntry.liveAccount
    ? accounts.find((candidate) => sameEmail(candidate.email, sideEntry.liveAccount)) || null
    : null;
  const say = account ? sentence(account, at, dashboard, staleThresholdMinutes) : null;
  const prompt = resolveSidePrompt(sideEntry, prompts);
  const wording = prompt ? promptWording(prompt, accounts, at, staleThresholdMinutes) : null;
  const hasPrompt = Boolean(prompt);
  const needsSwitch = Boolean(hasPrompt || say?.kind === "crit" || (account && spent(account)));
  const isIdle = !account && !sideEntry.liveAccount && sideEntry.online;
  const cls = [
    "side-chip",
    sideEntry.isLocal ? "local" : "remote",
    sideEntry.online ? "" : "offline",
    isIdle ? "idle" : "",
    needsSwitch ? "attention" : "",
  ]
    .filter(Boolean)
    .join(" ");
  const chip = el("article", cls);
  chip.dataset.machine = sideEntry.machineId;
  chip.dataset.side = sideEntry.side;
  chip.dataset.sideKey = sideKeyOf(sideEntry);
  chip.setAttribute("aria-label", sideTitleOf(sideEntry));
  chip.appendChild(buildChipHead(sideEntry, account, say, hasPrompt));
  chip.appendChild(
    buildChipMain({
      sideEntry,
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
  chip.appendChild(buildChipFoot(sideEntry, account, dashboard, at, showPaceTick));
  return chip;
}

function buildEmptyPeerChip(group, at) {
  const peer = group.peer || {};
  const chip = el("article", `side-chip remote empty-peer${group.online ? "" : " offline"}`);
  chip.dataset.machine = group.machineId;
  chip.dataset.emptyPeer = "true";
  chip.setAttribute("aria-label", group.machineLabel);

  const head = el("div", "side-chip-head");
  const beaconCls =
    group.paused || peer.lastSyncError ? "dot warn" : group.online ? "dot idle" : "dot offline";
  head.appendChild(buildChipWhere(beaconCls, group.machineLabel, group.versionDrift));
  const statText = group.paused ? "Paused" : group.online ? "Unsynced" : "Offline";
  head.appendChild(el("span", "side-chip-stat muted", statText));
  chip.appendChild(head);

  const main = el("div", "side-chip-main");
  main.appendChild(el("span", "side-account-empty muted", "No sides reported yet"));
  chip.appendChild(main);

  const foot = el("div", "side-chip-foot");
  foot.appendChild(
    el(
      "span",
      "side-foot-caption",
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

function buildStripHeaderBar(machineCount, totalSides, track) {
  const bar = el("div", "fleet-strip-bar");
  const summary = `${pluralize(machineCount, "machine")} \u00b7 ${pluralize(totalSides, "side")}`;
  bar.appendChild(el("span", "fleet-strip-summary", summary));

  const nav = el("div", "fleet-strip-nav");
  nav.appendChild(buildScrollButton(track, "prev"));
  nav.appendChild(buildScrollButton(track, "next"));
  bar.appendChild(nav);
  return bar;
}

function appendGroupChips(container, group, chipCtx) {
  if (!group.sides.length) {
    container.appendChild(buildEmptyPeerChip(group, chipCtx.at));
    return;
  }
  for (const sideEntry of group.sides) {
    container.appendChild(buildSideChip(sideEntry, chipCtx));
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
  const totalSides = groups.reduce((sum, group) => sum + group.sides.length, 0);
  const totalChips = groups.reduce((sum, group) => sum + Math.max(1, group.sides.length), 0);
  const isCarousel = totalChips >= CAROUSEL_MIN_CHIPS;

  const cols = Math.min(STRIP_MAX_COLUMNS, Math.max(1, totalChips));
  if (typeof host.style?.setProperty === "function") {
    host.style.setProperty("--side-count", String(cols));
  } else if (host.style) {
    host.style["--side-count"] = String(cols);
  }
  host.dataset.sideCount = String(totalSides);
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
      const box = el("div", "side-machine-group");
      box.setAttribute("role", "group");
      box.setAttribute("aria-label", `${group.machineLabel} sides`);
      box.dataset.machine = group.machineId;
      appendGroupChips(box, group, chipCtx);
      track.appendChild(box);
    }
    host.appendChild(buildStripHeaderBar(groups.length, totalSides, track));
    host.appendChild(track);
    return host;
  }

  for (const group of groups) {
    appendGroupChips(host, group, chipCtx);
  }
  return host;
}
