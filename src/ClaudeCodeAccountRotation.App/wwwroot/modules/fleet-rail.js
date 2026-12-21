import { actionButton, el, wrappableEmail } from "./dom.js";
import {
  ago,
  asOf,
  barWidth,
  cellReading,
  elapsedWeekPercent,
  headroom,
  meterTone,
  multiActiveBadge,
  percentText,
  promptWording,
  reading,
  recommended,
  resetLine,
  resetTitle,
  sentence,
  shortSideLabel,
  sideLabel,
  stale,
  switchBlocked,
  switchPrompts,
  takesHere,
  takesOn,
  tier,
  unbroken,
  uniqueName,
  unverified,
  unverifiedLine,
} from "./domain.js";
import { switchRemotePeerSide } from "./fleet-api.js";
import { compactAgo, formatSideShort, shortVersion } from "./fleet-domain.js";
import { icon } from "./icons.js";
import { ciTag, meterTicks, refused } from "./roles.js";

function buildTrackSummary(limit, at, ticks, showPaceTick) {
  const parts = [`${limit.label}: ${reading(limit)}`];
  const reset = resetLine(limit, at);
  if (reset) {
    parts.push(reset);
  }
  if (showPaceTick && limit.kind === "weekly_all") {
    const pace = elapsedWeekPercent(limit.resetsAt, at);
    if (pace !== null) {
      parts.push(`elapsed week pace ${percentText(pace)}`);
    }
  }
  if ((ticks || []).length) {
    parts.push(`CI alert at ${ticks.map(percentText).join(", ")}`);
  }
  return parts.join(" \u00b7 ");
}

function renderMeter(limit, at, ticks, showPaceTick) {
  const box = el("div", "meter");
  const line = el("div", "meter-line");
  line.appendChild(el("span", "meter-label", limit.label));
  const figure = cellReading(limit);
  const pct = line.appendChild(
    el("span", `pct ${meterTone(limit)}`, figure.muted ? figure.text : `${figure.text} used`),
  );
  if (figure.title) {
    pct.title = figure.title;
  }
  box.appendChild(line);

  const track = el("div", "bar");
  const summary = buildTrackSummary(limit, at, ticks, showPaceTick);
  track.title = summary;
  track.setAttribute("role", "meter");
  track.setAttribute("aria-label", summary);
  track.setAttribute("aria-valuemin", "0");
  track.setAttribute("aria-valuemax", "100");
  if (limit.known && !limit.windowReset && limit.percent !== null) {
    track.setAttribute("aria-valuenow", String(Math.round(limit.percent)));
  }

  const width = barWidth(limit);
  const fill = el("i", meterTone(limit));
  fill.style.width = `${width}%`;
  if (width > 0) {
    fill.dataset.nonzero = "";
  }
  track.appendChild(fill);

  if (showPaceTick && limit.kind === "weekly_all") {
    const pace = elapsedWeekPercent(limit.resetsAt, at);
    if (pace !== null) {
      const marker = el("b", "pace-tick");
      marker.style.left = `${pace}%`;
      track.appendChild(marker);
    }
  }
  for (const percent of ticks || []) {
    const tick = el("b", "tick");
    tick.style.left = `${percent}%`;
    track.appendChild(tick);
  }
  box.appendChild(track);

  const reset = resetLine(limit, at);
  if (reset) {
    const small = box.appendChild(el("small", null, unbroken(reset)));
    small.title = `${reset}\n${resetTitle(limit.resetsAt)}`;
  }
  return box;
}

function buildTakeButton(label, target, at, options) {
  const button = actionButton(
    "",
    `btn lg ${options.primary ? "primary" : "secondary"}`,
    options.onClick,
  );
  button.dataset.target = target.email;
  const titleSpan = button.appendChild(el("span", null, label));
  titleSpan.title = label;
  const weekly = target.usage.limits.find((limit) => limit.kind === "weekly_all");
  if (weekly?.known) {
    const reset = resetLine(weekly, at);
    const caption = `7-day at ${reading(weekly)}${reset ? `, ${reset}` : ""}`;
    button.appendChild(el("small", null, unbroken(caption)));
  }
  button.disabled = Boolean(options.busy || options.blocked);
  if (options.blocked) {
    button.setAttribute("data-blocked", "");
  }
  return button;
}

function sideVersionDrift(side, dashboard) {
  if (!side) {
    return null;
  }
  if (side.versionDrift) {
    return typeof side.versionDrift === "string"
      ? side.versionDrift
      : `Version drift (${side.version || "peer"})`;
  }
  if (side.version && dashboard.version && side.version !== dashboard.version) {
    return `Version ${side.version}`;
  }
  return null;
}

function machineLabel(side, dashboard) {
  const host = side?.machineLabel || side?.machine || dashboard.machineLabel || "Desktop";
  const sideText = side ? shortSideLabel(side.side) : "Win";
  return `${host} \u00b7 ${sideText}`;
}

function appendRefreshFallback(go, ctx, takes) {
  const { accounts, at, api, wording, urgent } = ctx;
  const old = unverified(accounts, takes, at);
  if (!old) {
    return;
  }
  if (!wording) {
    go.appendChild(el("p", "prompt", unverifiedLine(old, accounts, at)));
  }
  go.appendChild(
    actionButton("Refresh usage", `btn lg ${urgent ? "primary" : "secondary"}`, () =>
      api.refreshAll(),
    ),
  );
}

function buildLocalActions(go, ctx) {
  const { dashboard, accounts, at, api, wording, urgent } = ctx;
  const here = recommended(accounts, takesHere, at);
  if (!here) {
    appendRefreshFallback(go, ctx, takesHere);
    return;
  }
  const label = wording ? wording.button : `Switch to ${uniqueName(here, accounts)}`;
  go.appendChild(
    buildTakeButton(label, here, at, {
      primary: urgent,
      blocked: switchBlocked(here, dashboard, false),
      busy: api.isBusy(),
      onClick: () => api.switchTo(here.email),
    }),
  );
}

function buildOnlinePeerActions(go, ctx) {
  const { side, account, dashboard, accounts, at, api, wording, urgent } = ctx;
  if (account?.roster && account.loggedOutOn === side.side) {
    go.appendChild(
      actionButton(`Sign in again on ${sideLabel(side.side)}`, "btn secondary lg fix", () =>
        api.loginFromSide(side.side, account.email),
      ),
    );
  }
  const there = recommended(accounts, takesOn(side.side), at);
  if (there) {
    const label = wording
      ? wording.button
      : `Switch ${sideLabel(side.side)} to ${uniqueName(there, accounts)}`;
    go.appendChild(
      buildTakeButton(label, there, at, {
        primary: urgent,
        blocked: Boolean(dashboard.banner),
        busy: api.isBusy(),
        onClick: () => api.switchSide(side.side, there.email),
      }),
    );
  } else {
    appendRefreshFallback(go, ctx, takesOn(side.side));
  }
  if (side.liveAccount) {
    go.appendChild(
      actionButton("Release", "btn quiet sm hand-back", () =>
        api.releaseSide(side.side, side.liveAccount),
      ),
    );
  }
}

function buildCardActions(ctx) {
  const { side, api } = ctx;
  const go = el("div", "side-actions");
  if (!side) {
    buildLocalActions(go, ctx);
    return go;
  }
  if (side.online) {
    buildOnlinePeerActions(go, ctx);
    return go;
  }
  if (side.canStart) {
    go.appendChild(
      actionButton(`Start ${sideLabel(side.side)} side`, "btn secondary sm", () =>
        api.startSide(side.side),
      ),
    );
  }
  return go;
}

function buildSideIdentity(ctx) {
  const { side, account, accounts, onInspect } = ctx;
  const frag = [];
  if (!account) {
    const emptyText =
      side && !side.online ? "Not answering" : side?.liveAccount || "Holding nothing";
    frag.push(el("h3", "side-empty", emptyText));
    return frag;
  }
  const label = uniqueName(account, accounts || [account]);
  const nameBtn = el("button", "side-account-btn");
  nameBtn.type = "button";
  nameBtn.title = `Inspect ${label}`;
  nameBtn.appendChild(el("span", "side-account-name", label));
  nameBtn.appendChild(icon("chevronRight", { size: 14, className: "side-chevron" }));
  nameBtn.addEventListener("click", () => onInspect(account.email));
  frag.push(nameBtn);

  const addr = el("div", "side-email");
  addr.title = account.email;
  addr.appendChild(wrappableEmail(account.email));
  const tag = ciTag(account.roster);
  if (tag) {
    addr.appendChild(el("span", "badge ci-tag", tag));
  }
  frag.push(addr);
  return frag;
}

function buildSideHeader(ctx, say, active) {
  const { side, account, dashboard } = ctx;
  const head = el("div", "side-head");
  const who = el("div", "side-who");
  const where = el("div", "side-where");
  const beacon = el("span", `beacon ${active ? "live" : ""}${say?.kind ? ` ${say.kind}` : ""}`);
  beacon.setAttribute("aria-hidden", "true");
  where.appendChild(beacon);
  where.appendChild(el("span", "side-machine", machineLabel(side, dashboard)));

  const drift = sideVersionDrift(side, dashboard);
  if (drift) {
    const badge = where.appendChild(el("span", "badge drift", drift));
    badge.title = "Non-blocking version drift between leader and peer";
  }
  const multi = account ? multiActiveBadge(account) : null;
  if (multi) {
    const badge = where.appendChild(el("span", "badge multi-active", multi.text));
    badge.title = multi.title;
  }
  if (side?.detail) {
    const detail = where.appendChild(el("span", "side-detail", side.detail));
    detail.title = side.detail;
  }
  who.appendChild(where);
  for (const node of buildSideIdentity(ctx)) {
    who.appendChild(node);
  }
  head.appendChild(who);

  const room = account ? headroom(account) : null;
  if (room !== null) {
    const figure = el("div", "side-headroom");
    figure.appendChild(el("span", `n ${tier(100 - room)}`, `${room}%`));
    figure.appendChild(el("span", "n-sub", "left"));
    head.appendChild(figure);
  }
  return head;
}

const expandedSideMeters = new Set();
let remoteRailExpanded = true;

export function resetExpandedSideMeters() {
  expandedSideMeters.clear();
  remoteRailExpanded = true;
}

function applyExpandedState(toggle, wrap, labelSpan, expanded, labels) {
  const collapsedStr = expanded ? "false" : "true";
  wrap.dataset.collapsed = collapsedStr;
  wrap.setAttribute("data-collapsed", collapsedStr);
  toggle.setAttribute("aria-expanded", String(expanded));
  labelSpan.textContent = expanded ? labels.hide : labels.show;
}

function appendSecondaryMeters(meters, secondary, ctx) {
  const { account, dashboard, at, showPaceTick } = ctx;
  const sideKey = ctx.side ? `peer:${ctx.side.side}` : "local";
  const labels = {
    show: secondary.length === 1 ? "Show 1 more window" : `Show ${secondary.length} more windows`,
    hide: secondary.length === 1 ? "Hide extra window" : "Hide extra windows",
  };
  const secondaryId = `side-meters-${sideKey.replace(/[^a-z0-9_-]/gi, "-")}`;
  const toggle = el("button", "side-meters-toggle");
  toggle.type = "button";
  toggle.setAttribute("aria-controls", secondaryId);
  const labelSpan = el("span", null, "");
  toggle.appendChild(labelSpan);
  toggle.appendChild(icon("chevronDown", { size: 13, className: "toggle-chevron" }));

  const secondaryWrap = el("div", "side-meters-secondary");
  secondaryWrap.id = secondaryId;
  for (const limit of secondary) {
    const ticks = limit.kind === "weekly_all" ? meterTicks(account, dashboard.alertThresholds) : [];
    secondaryWrap.appendChild(renderMeter(limit, at, ticks, showPaceTick));
  }

  applyExpandedState(toggle, secondaryWrap, labelSpan, expandedSideMeters.has(sideKey), labels);

  toggle.addEventListener("click", () => {
    const nextExpanded = secondaryWrap.dataset.collapsed !== "false";
    if (nextExpanded) {
      expandedSideMeters.add(sideKey);
    } else {
      expandedSideMeters.delete(sideKey);
    }
    applyExpandedState(toggle, secondaryWrap, labelSpan, nextExpanded, labels);
  });

  meters.appendChild(toggle);
  meters.appendChild(secondaryWrap);
}

function appendAccountTelemetry(card, ctx, say) {
  const { account, dashboard, at, showPaceTick } = ctx;
  card.appendChild(el("p", `say ${say.kind}`, unbroken(say.text)));
  if (account.cliLoggedOut) {
    card.appendChild(el("p", "cli-logout", account.cliLoggedOut));
  }
  const meters = el("div", "side-meters");
  const shownLimits = account.usage.limits.filter(
    (limit) => limit.known || limit.kind === "session" || limit.kind === "weekly_all",
  );
  const primary =
    shownLimits.find((limit) => limit.kind === "weekly_all") || shownLimits[0] || null;
  const secondary = shownLimits.filter((limit) => limit !== primary);
  if (primary) {
    const ticks =
      primary.kind === "weekly_all" ? meterTicks(account, dashboard.alertThresholds) : [];
    meters.appendChild(renderMeter(primary, at, ticks, showPaceTick));
  }
  if (secondary.length) {
    appendSecondaryMeters(meters, secondary, ctx);
  }
  card.appendChild(meters);
  for (const limit of account.usage.limits) {
    if (limit.source && stale(limit.capturedAt, at)) {
      const staleEl = card.appendChild(
        el(
          "p",
          "source stale",
          `${limit.label} read ${ago(limit.capturedAt, at)}, may be out of date`,
        ),
      );
      staleEl.title = `${limit.label} ${asOf(limit.capturedAt, limit.source, at)}`;
    }
  }
}

function buildSideCard(ctx) {
  const { side, account, dashboard, accounts, sides, at } = ctx;
  const name = side ? side.side : null;
  const say = account ? sentence(account, at) : null;
  const prompt = switchPrompts(accounts, sides, at).find((candidate) => candidate.side === name);
  const wording = prompt ? promptWording(prompt, accounts, at) : null;
  const urgent = Boolean(wording) || say?.kind === "crit";
  const online = !side || side.online;
  const active = Boolean(account && online && !account.cliLoggedOut);

  const card = el("section", `side-card${urgent ? " attention" : ""}${online ? "" : " offline"}`);
  card.setAttribute("aria-label", machineLabel(side, dashboard));
  card.appendChild(buildSideHeader(ctx, say, active));

  if (account) {
    appendAccountTelemetry(card, ctx, say);
  }
  if (wording) {
    card.appendChild(el("p", "prompt", wording.text));
  }
  const actions = buildCardActions({ ...ctx, wording, urgent });
  if (actions.children.length) {
    card.appendChild(actions);
  }
  return card;
}

function remoteSyncText(peer, sideOnline, at) {
  if (peer.paused) {
    return "Paused";
  }
  if (peer.online && sideOnline) {
    const rel = compactAgo(peer.lastSyncedAt || peer.lastSeenAt, at);
    return rel ? `Synced ${rel}` : "Online";
  }
  const seen = compactAgo(peer.lastSeenAt, at);
  return seen ? `Offline \u00b7 last seen ${seen}` : "Offline \u00b7 not synced yet";
}

function bestRemoteCandidate(peer, side, accounts, at) {
  const peerLabelLower = String(peer.label || "").toLowerCase();
  const eligible = (accounts || []).filter(
    (account) =>
      account.email !== side.liveAccount &&
      !account.roster?.paused &&
      account.standing === "usable",
  );
  const peerReady = recommended(
    eligible,
    (account) =>
      (account.peerLoggedInMachines || []).some(
        (machine) => String(machine || "").toLowerCase() === peerLabelLower,
      ),
    at,
  );
  if (peerReady) {
    return peerReady;
  }
  return recommended(
    eligible,
    (account) => Boolean(account.hasCredentials && Number(account.parkedSessionCount || 0) > 0),
    at,
  );
}

function buildRemotePeerFoot(options) {
  const { peer, side, sideOnline, title, accounts, dashboard, at, api } = options;
  const foot = el("div", "remote-peer-foot");
  foot.appendChild(el("span", "remote-peer-sync", remoteSyncText(peer, sideOnline, at)));

  const canRemoteSwitch =
    Boolean(peer.canRemoteSwitch ?? true) && !dashboard.syncPaused && !peer.paused && sideOnline;
  if (!canRemoteSwitch) {
    return foot;
  }
  const candidate = bestRemoteCandidate(peer, side, accounts, at);
  if (!candidate) {
    return foot;
  }
  const targetName = uniqueName(candidate, accounts);
  const swBtn = actionButton(`Switch to ${targetName}`, "btn secondary sm", () =>
    switchRemotePeerSide(api, peer.machineId, side.side, candidate.email, (res) => {
      api.showToast?.(
        res.ok ? `Switched ${title} to ${targetName}` : refused(res.body),
        res.ok ? "ok" : "error",
      );
    }),
  );
  swBtn.disabled = Boolean(dashboard.banner) || api.isBusy();
  foot.appendChild(swBtn);
  return foot;
}

function remoteBeaconClass(sideOnline, account, peer) {
  if (sideOnline && account) {
    return "beacon live";
  }
  return `beacon ${peer.paused ? "paused" : "warn"}`;
}

function buildRemotePeerCard(options) {
  const { peer, side, account, accounts, dashboard, at, api, onInspect } = options;
  const sideOnline = Boolean(peer.online && !peer.paused && side.online);
  const title = `${peer.label || peer.machineId} \u00b7 ${formatSideShort(side.side)}`;
  const card = el("section", `side-card remote-peer-card${sideOnline ? "" : " offline"}`);
  card.setAttribute("aria-label", title);

  const head = el("div", "side-head");
  const who = el("div", "side-who");
  const where = el("div", "side-where");
  const beacon = el("span", remoteBeaconClass(sideOnline, account, peer));
  beacon.setAttribute("aria-hidden", "true");
  where.appendChild(beacon);
  where.appendChild(el("span", "side-machine", title));
  if (peer.versionDrift) {
    const drift = where.appendChild(
      el("span", "badge drift", `Version ${shortVersion(peer.version) || "drift"}`),
    );
    drift.title = peer.version || "Version drift";
  }
  who.appendChild(where);
  for (const node of buildSideIdentity({
    side: { ...side, online: sideOnline },
    account,
    accounts,
    onInspect,
  })) {
    who.appendChild(node);
  }
  head.appendChild(who);

  const room = account ? headroom(account) : null;
  if (room !== null) {
    const figure = el("div", "side-headroom");
    figure.appendChild(el("span", `n ${tier(100 - room)}`, `${room}%`));
    figure.appendChild(el("span", "n-sub", "left"));
    head.appendChild(figure);
  }
  card.appendChild(head);
  card.appendChild(
    buildRemotePeerFoot({ peer, side, sideOnline, title, accounts, dashboard, at, api }),
  );
  return card;
}

function buildRemotePeersSection(options) {
  const { dashboard, accounts, at, api, onInspect } = options;
  const peers = dashboard.remotePeers || [];
  if (!peers.length) {
    return null;
  }
  const section = el("section", "fleet-rail-remote");
  section.setAttribute("aria-label", "Paired remote machines");

  const onlineCount = peers.filter((peer) => peer.online && !peer.paused).length;
  const toggle = el("button", "remote-rail-toggle");
  toggle.type = "button";
  toggle.setAttribute("aria-controls", "remote-rail-grid");
  toggle.setAttribute("aria-expanded", String(remoteRailExpanded));
  toggle.appendChild(
    el("span", null, `Paired machines \u00b7 ${onlineCount}/${peers.length} online`),
  );
  toggle.appendChild(icon("chevronDown", { size: 13, className: "toggle-chevron" }));

  const grid = el("div", "remote-rail-grid");
  grid.id = "remote-rail-grid";
  grid.dataset.collapsed = remoteRailExpanded ? "false" : "true";
  grid.setAttribute("data-collapsed", remoteRailExpanded ? "false" : "true");

  const findAccount = (email) => accounts.find((candidate) => candidate.email === email) || null;
  for (const peer of peers) {
    const peerSides = peer.sides?.length ? peer.sides : [{ side: "windows", online: false }];
    for (const side of peerSides) {
      grid.appendChild(
        buildRemotePeerCard({
          peer,
          side,
          account: side.liveAccount ? findAccount(side.liveAccount) : null,
          accounts,
          dashboard,
          at,
          api,
          onInspect,
        }),
      );
    }
  }

  toggle.addEventListener("click", () => {
    remoteRailExpanded = !remoteRailExpanded;
    toggle.setAttribute("aria-expanded", String(remoteRailExpanded));
    const collapsedStr = remoteRailExpanded ? "false" : "true";
    grid.dataset.collapsed = collapsedStr;
    grid.setAttribute("data-collapsed", collapsedStr);
  });

  section.appendChild(toggle);
  section.appendChild(grid);
  return section;
}

export function renderFleetRail(options) {
  const { dashboard, sides, state, api, onInspect } = options;
  const host = el("div", "fleet-rail");
  host.id = "now";
  if (!dashboard) {
    return host;
  }
  const accounts = dashboard.accounts || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const findAccount = (email) => accounts.find((candidate) => candidate.email === email) || null;
  const liveHere = accounts.find((account) => account.isLive) || null;

  host.appendChild(
    buildSideCard({
      side: null,
      account: liveHere,
      dashboard,
      accounts,
      sides: sides || [],
      at,
      api,
      showPaceTick: state.showPaceTick,
      onInspect,
    }),
  );

  for (const side of sides || []) {
    host.appendChild(
      buildSideCard({
        side,
        account: side.liveAccount ? findAccount(side.liveAccount) : null,
        dashboard,
        accounts,
        sides: sides || [],
        at,
        api,
        showPaceTick: state.showPaceTick,
        onInspect,
      }),
    );
  }

  if ((state?.showRemotePeersInRail ?? true) && (dashboard.remotePeers || []).length > 0) {
    const remoteSection = buildRemotePeersSection({
      dashboard,
      accounts,
      at,
      api,
      onInspect,
    });
    if (remoteSection) {
      host.appendChild(remoteSection);
    }
  }

  return host;
}
