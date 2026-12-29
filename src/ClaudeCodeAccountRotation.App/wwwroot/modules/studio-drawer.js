import {
  actionButton,
  confirmAction,
  el,
  iconTextButton,
  restoreFocus,
  syncAppShellInert,
  trapDrawerTab,
} from "./dom.js";
import { passState, pluralize } from "./domain.js";
import { icon } from "./icons.js";
import {
  CI_POLICY_RANGES,
  DEFAULT_ACCENT_HUE,
  DEFAULT_AUTOMATION_POLICY,
  DEFAULT_RADIUS_LG,
  LOCAL_POLICY_RANGES,
  parseAutomationPolicy,
  uiPreferencesFromState,
} from "./store.js";

const RADIUS_MD_MIN = 4;
const RADIUS_MD_STEP = 4;
const RADIUS_SM_MIN = 3;
const RADIUS_SM_STEP = 6;
const PRESET_HUE_ANTHROPIC = 38;
const PRESET_HUE_OBSIDIAN = 245;
const PRESET_HUE_FOREST = 145;
const PRESET_HUE_HIGH_CONTRAST = 45;

export const NAV_TABS = [
  { id: "burn", label: "Burn queue", shortLabel: "Burn", iconName: "flame", shortcut: "1" },
  { id: "assign", label: "Assign roles", shortLabel: "Assign", iconName: "layers", shortcut: "2" },
  { id: "fleet", label: "Fleet", shortLabel: "Fleet", iconName: "server", shortcut: "3" },
  { id: "accounts", label: "Accounts", shortLabel: "Accounts", iconName: "users", shortcut: "4" },
];

export function buildNavLink(tab, active, badgeCount, compact, onSelect) {
  const btn = el("button", `nav-item${active ? " active" : ""}`);
  btn.type = "button";
  btn.dataset.tab = tab.id;
  btn.setAttribute("aria-current", active ? "page" : "false");
  btn.title = `${tab.label} (press ${tab.shortcut})`;
  btn.appendChild(icon(tab.iconName, { size: 16 }));
  btn.appendChild(el("span", "nav-label", compact ? tab.shortLabel : tab.label));
  if (badgeCount > 0) {
    const badge = btn.appendChild(el("span", "nav-badge", String(badgeCount)));
    badge.title = pluralize(badgeCount, "attention item");
  }
  btn.addEventListener("click", () => onSelect(tab.id));
  return btn;
}

function buildViewSegControl(choices, current, labelId, onPick) {
  const seg = el("div", "seg-control");
  seg.setAttribute("role", "group");
  if (labelId) {
    seg.setAttribute("aria-labelledby", labelId);
  }
  for (const [value, label, iconName] of choices) {
    const active = current === value;
    const btn = iconTextButton(label, iconName, `seg-choice${active ? " active" : ""}`, (event) => {
      event?.stopPropagation?.();
      onPick(value);
    });
    btn.dataset.focusKey = `view-pref:${labelId}:${value}`;
    btn.setAttribute("aria-pressed", String(active));
    seg.appendChild(btn);
  }
  return seg;
}

export function buildViewSettingsPopover(state, onStateChange, wasOpen, onOpenStudio) {
  const details = el("details", "settings-flyout");
  details.open = Boolean(wasOpen);
  const summary = el("summary", "btn quiet sm icon-inline");
  summary.appendChild(icon("sliders", { size: 14 }));
  summary.appendChild(el("span", "settings-label", "View"));
  summary.setAttribute("aria-label", "View and theme settings");
  summary.title = "View and theme settings";
  details.appendChild(summary);

  const pop = el("div", "flyout-popover settings-popover");
  pop.addEventListener("click", (event) => event.stopPropagation());

  const layoutHead = el("p", "flyout-heading", "Navigation layout");
  layoutHead.id = "view-nav-layout-heading";
  pop.appendChild(layoutHead);
  const shells = [
    ["sidebar", "Sidebar", "sidebar"],
    ["topbar", "Top bar", "topbar"],
  ];
  pop.appendChild(
    buildViewSegControl(shells, state.shell, layoutHead.id, (shell) => onStateChange({ shell })),
  );

  const themeHead = el("p", "flyout-heading", "Theme");
  themeHead.id = "view-theme-heading";
  pop.appendChild(themeHead);
  const themes = [
    ["system", "Auto", "monitor"],
    ["light", "Light", "sun"],
    ["dark", "Dark", "moon"],
  ];
  pop.appendChild(
    buildViewSegControl(themes, state.theme, themeHead.id, (theme) => onStateChange({ theme })),
  );

  if (onOpenStudio) {
    const studioFoot = el("div", "flyout-foot");
    const openBtn = el("button", "btn primary sm", "Theme & policy studio");
    openBtn.type = "button";
    openBtn.addEventListener("click", () => {
      details.open = false;
      onOpenStudio();
    });
    studioFoot.appendChild(openBtn);
    pop.appendChild(studioFoot);
  }

  details.appendChild(pop);
  return details;
}

export function formatPassCaption(dashboard) {
  const pass = passState(dashboard);
  if (pass) {
    return pass.charAt(0).toUpperCase() + pass.slice(1);
  }
  const stamp = new Date(dashboard.capturedAt).toLocaleTimeString([], {
    hour: "numeric",
    minute: "2-digit",
  });
  return `Updated ${stamp}`;
}

export function applyUiPreferences(stateOrTheme) {
  const root = document.documentElement;
  const st = typeof stateOrTheme === "string" ? { theme: stateOrTheme } : stateOrTheme || {};
  const theme = st.theme || "system";
  const current = root.getAttribute("data-theme") || "system";
  if (current !== theme) {
    root.setAttribute("data-theme-switching", "");
  }
  if (theme === "system") {
    root.removeAttribute("data-theme");
  } else {
    root.setAttribute("data-theme", theme);
  }
  if (st.preset) {
    root.setAttribute("data-preset", st.preset);
  }
  if (st.density) {
    root.setAttribute("data-density", st.density);
  }
  if (st.typography) {
    root.setAttribute("data-typography", st.typography);
  }
  if (Number.isFinite(Number(st.accentHue)) && root.style?.setProperty) {
    root.style.setProperty("--hue", String(st.accentHue));
  }
  if (Number.isFinite(Number(st.radiusLg)) && root.style?.setProperty) {
    const rad = Number(st.radiusLg);
    root.style.setProperty("--radius-lg", `${rad}px`);
    root.style.setProperty("--radius-md", `${Math.max(RADIUS_MD_MIN, rad - RADIUS_MD_STEP)}px`);
    root.style.setProperty("--radius-sm", `${Math.max(RADIUS_SM_MIN, rad - RADIUS_SM_STEP)}px`);
  }
  if (current !== theme) {
    void root.offsetHeight;
    root.removeAttribute("data-theme-switching");
  }
}

function findSpinner(btn) {
  return Array.from(btn.children || []).find((child) =>
    String(child.className || "").includes("spinner"),
  );
}

function hasBaseDisabled(btn) {
  if (typeof btn.hasAttribute === "function") {
    return btn.hasAttribute("data-base-disabled");
  }
  return btn.getAttribute?.("data-base-disabled") != null;
}

function syncSingleActionButton(btn, activeActions) {
  const key = btn.dataset?.actionKey || btn.getAttribute?.("data-action-key");
  if (!key) {
    return;
  }
  const inFlight = Boolean(activeActions?.has?.(key) || activeActions?.has?.(`${key}:preview`));
  if (inFlight) {
    const wasBusy = btn.getAttribute?.("aria-busy") === "true";
    if (!wasBusy && btn.disabled && !hasBaseDisabled(btn)) {
      btn.setAttribute("data-base-disabled", "true");
    }
    btn.disabled = true;
    btn.setAttribute("aria-busy", "true");
    if (!findSpinner(btn) && typeof btn.insertBefore === "function") {
      const spin = el("span", "spinner");
      spin.setAttribute("aria-hidden", "true");
      btn.insertBefore(spin, btn.firstChild || null);
    }
    return;
  }
  if (btn.getAttribute?.("aria-busy") === "true") {
    btn.removeAttribute("aria-busy");
    btn.disabled = hasBaseDisabled(btn);
    findSpinner(btn)?.remove?.();
  }
}

export function syncActionButtons(activeActions) {
  if (typeof document.querySelectorAll !== "function") {
    return;
  }
  /** @type {NodeListOf<HTMLButtonElement>} */
  const actionButtons = document.querySelectorAll("[data-action-key]");
  for (const btn of actionButtons) {
    syncSingleActionButton(btn, activeActions);
  }
}

export function renderServiceBanner(banner, dashboard, connectionError, onRetry) {
  if (dashboard?.banner) {
    banner.hidden = false;
    banner.className = "banner";
    banner.setAttribute("role", "status");
    banner.replaceChildren(el("b", null, "Switching is off"), el("span", null, dashboard.banner));
    return;
  }
  if (connectionError) {
    banner.hidden = false;
    banner.className = "banner reconnect";
    banner.setAttribute("role", "alert");
    const retryBtn = actionButton("Retry now", "btn secondary sm", onRetry);
    banner.replaceChildren(
      el("b", null, "Reconnecting"),
      el("span", null, `Dashboard polling paused (${connectionError}). Retrying automatically.`),
      retryBtn,
    );
    return;
  }
  banner.hidden = true;
  banner.className = "banner";
  banner.setAttribute("role", "status");
  banner.replaceChildren();
}

const PRESETS = [
  ["anthropic", "Anthropic warm", PRESET_HUE_ANTHROPIC],
  ["obsidian", "Obsidian cobalt", PRESET_HUE_OBSIDIAN],
  ["forest", "Forest terminal", PRESET_HUE_FOREST],
  ["high-contrast", "High-contrast ops", PRESET_HUE_HIGH_CONTRAST],
];

const CI_SLIDERS = [
  ["rotateThresholdPercent", "ci-threshold", "CI default threshold", "%"],
  ["fiveHourThresholdPercent", "ci-five-hour", "CI 5-hour threshold", "%", "5-hour"],
  ["sevenDayThresholdPercent", "ci-seven-day", "CI 7-day threshold", "%", "7-day"],
  ["staleThresholdMinutes", "stale-min", "Stale warning after", "m"],
  ["burnNowWindowHours", "burn-hours", "Burn-now urgency window", "h"],
];
const CI_AUTOMATION_SLIDERS = [
  ["overlapMaxUsedPercent", "ci-overlap", "CI overlap ceiling", "%"],
  ["activeRefreshIntervalMinutes", "ci-interval", "CI refresh interval", "m"],
];
const LOCAL_SLIDERS = [
  ["fiveHourThresholdPercent", "local-five-hour", "Local 5-hour exit threshold", "%"],
  ["sevenDayThresholdPercent", "local-seven-day", "Local 7-day exit threshold", "%"],
  [
    "admitFiveHourMaxPercent",
    "local-admit-five-hour",
    "Local 5-hour spare ceiling",
    "%",
    "fiveHourThresholdPercent",
  ],
  [
    "admitSevenDayMaxPercent",
    "local-admit-seven-day",
    "Local 7-day spare ceiling",
    "%",
    "sevenDayThresholdPercent",
  ],
  ["activeRefreshIntervalMinutes", "local-interval", "Local refresh interval", "m"],
  ["cooldownMinutes", "local-cooldown", "Cooldown per side", "m"],
];

const CI_TOGGLES = [
  [
    "avoidLocalLiveHolders",
    "Avoid live local holders in CI",
    "Block CI roles from colliding with active local sides",
  ],
  ["apiKeyAutoRotationEnabled", "Auto-rotate CI API keys", "Commercial terms, off by default"],
  [
    "oauthCiAutoRotationEnabled",
    "Auto-rotate CI OAuth roles (opt-in)",
    "Unattended overnight failover, off by default",
  ],
  [
    "requeueLimitFailedRuns",
    "Auto-requeue limit-failed runs",
    "Re-run org Actions killed by 429 after failover",
  ],
  [
    "activeRefreshEnabled",
    "Refresh active CI accounts",
    "Check CI role holders, including parked logins.",
  ],
  [
    "statuslineFailoverEnabled",
    "Use statusline for CI failover",
    "Let statusline updates trigger enabled CI rotations.",
  ],
  [
    "allowOverlapFallback",
    "Allow CI overlap fallback",
    "When no spare qualifies, allow a live account below the ceiling.",
  ],
  ["allowMcpSmartRotate", "Allow MCP CI rotation", "Permit smart_rotate_ci to move CI roles."],
];
const LOCAL_TOGGLES = [
  [
    "enabled",
    "Auto-switch local sides",
    "Refresh active accounts and switch to a free account at either threshold.",
  ],
  [
    "includeRemotePeers",
    "Include remote sides",
    "Extend automatic switching to online peers with full operator access.",
  ],
  [
    "allowMcpLocalSwitch",
    "Allow MCP side switches",
    "Permit switch_side to execute a switch. Previews are always available.",
  ],
  [
    "allowMcpPolicyUpdates",
    "Allow MCP policy changes",
    "Permit only numeric thresholds, intervals and cooldowns.",
  ],
];

function buildSegmentedGroup(ariaLabel, choices, onPick) {
  const seg = el("div", "seg-control");
  seg.setAttribute("role", "group");
  seg.setAttribute("aria-label", ariaLabel);
  const buttons = new Map();
  for (const [val, label] of choices) {
    const btn = actionButton(label, "seg-choice", () => onPick(val));
    btn.setAttribute("aria-pressed", "false");
    buttons.set(val, btn);
    seg.appendChild(btn);
  }
  return {
    node: seg,
    sync(currentValue) {
      for (const [val, btn] of buttons) {
        const active = currentValue === val;
        btn.className = `seg-choice${active ? " active" : ""}`;
        btn.setAttribute("aria-pressed", String(active));
      }
    },
  };
}

function buildRangeControl(options) {
  const { id, label, min, max, step = 1, unit, onInput } = options;
  const wrap = el("div", "studio-field");
  const head = el("div", "studio-field-head");
  const labelNode = el("label", null, label);
  labelNode.htmlFor = id;
  labelNode.setAttribute("for", id);
  head.appendChild(labelNode);
  const valNode = el("span", "mono", `${min}${unit}`);
  head.appendChild(valNode);
  wrap.appendChild(head);

  const input = el("input", "studio-range");
  input.id = id;
  input.type = "range";
  input.min = String(min);
  input.max = String(max);
  input.step = String(step);
  input.value = String(min);
  input.setAttribute("aria-valuetext", `${min}${unit}`);
  input.addEventListener("input", () => {
    const next = Number(input.value);
    const formatted = `${next}${unit}`;
    valNode.textContent = formatted;
    input.setAttribute("aria-valuetext", formatted);
    onInput(next);
  });
  wrap.appendChild(input);
  return {
    node: wrap,
    head,
    sync(value) {
      const text = String(value);
      if (String(input.value) !== text) {
        input.value = text;
      }
      const formatted = `${value}${unit}`;
      valNode.textContent = formatted;
      input.setAttribute("aria-valuetext", formatted);
    },
  };
}

function buildSwitchRow(options) {
  const { id, title, sub, onToggle } = options;
  const row = el("div", "studio-switch-row");
  const copy = el("div", "studio-switch-copy");
  copy.appendChild(el("span", "studio-switch-title", title));
  const subNode = el("span", "studio-switch-sub", sub);
  if (id) {
    subNode.id = `studio-switch-sub-${id}`;
  }
  copy.appendChild(subNode);
  row.appendChild(copy);

  const btn = el("button", "switch-btn");
  btn.type = "button";
  btn.setAttribute("role", "switch");
  btn.setAttribute("aria-checked", "false");
  btn.setAttribute("aria-label", title);
  if (subNode.id) {
    btn.setAttribute("aria-describedby", subNode.id);
  }
  btn.appendChild(el("span", "switch-thumb"));
  btn.addEventListener("click", () => onToggle());
  row.appendChild(btn);
  return {
    node: row,
    sync(checked) {
      btn.setAttribute("aria-checked", String(Boolean(checked)));
    },
  };
}

function resolveSaveFlags(saved, sendUi) {
  if (saved && typeof saved === "object") {
    return { clearUi: Boolean(saved.uiSaved), clearPolicy: Boolean(saved.policySaved) };
  }
  const ok = saved ?? true;
  return { clearUi: Boolean(ok && sendUi), clearPolicy: Boolean(ok) };
}

export function createStudioDrawer(host, options = {}) {
  const { onStateChange, onPolicyChange, onSaveServer, api } = options;
  let openState = false;
  let policy = parseAutomationPolicy(DEFAULT_AUTOMATION_POLICY);
  let savedPolicy = parseAutomationPolicy(DEFAULT_AUTOMATION_POLICY);
  let uiDirty = false;
  /** @type {any} */
  let lastState = null;
  /** @type {any} */
  let openerEl = null;
  /** @type {any} */
  let backdrop = null;
  /** @type {any} */
  let drawer = null;
  /** @type {any} */
  let bodyEl = null;
  /** @type {any} */
  let closeBtn = null;
  /** @type {any} */
  let saveBtn = null;
  /** @type {any} */
  let dirtyPill = null;
  /** @type {any} */
  let controls = null;
  const lifecycle = typeof AbortController === "function" ? new AbortController() : null;

  function syncDirtyUi() {
    const policyDirty = isPolicyDirty();
    const anyDirty = uiDirty || policyDirty;
    if (dirtyPill) {
      dirtyPill.hidden = !policyDirty;
    }
    if (saveBtn) {
      if (anyDirty) {
        saveBtn.removeAttribute("data-base-disabled");
      } else {
        saveBtn.setAttribute("data-base-disabled", "true");
      }
      if (saveBtn.getAttribute("aria-busy") !== "true") {
        saveBtn.disabled = !anyDirty;
      }
    }
  }

  function ensureShell() {
    if (drawer && backdrop && host.contains(drawer)) {
      return;
    }
    controls = null;
    backdrop = el("div", "studio-backdrop");
    backdrop.setAttribute("aria-hidden", "true");
    backdrop.addEventListener("click", () => void close());

    drawer = el("aside", "studio-drawer");
    drawer.id = "studio-drawer";
    drawer.setAttribute("role", "dialog");
    drawer.setAttribute("aria-modal", "true");
    drawer.setAttribute("aria-labelledby", "studio-drawer-title");
    drawer.setAttribute("aria-hidden", "true");
    drawer.inert = true;

    const head = el("div", "studio-head");
    const titles = el("div");
    const h2 = el("h2", "studio-title", "Theme & policy studio");
    h2.id = "studio-drawer-title";
    titles.appendChild(h2);
    titles.appendChild(
      el("p", "studio-sub", "Theme updates live; click Save settings to persist policy."),
    );
    dirtyPill = el("span", "badge warn studio-dirty-pill", "Unsaved policy changes");
    dirtyPill.hidden = true;
    titles.appendChild(dirtyPill);
    head.appendChild(titles);

    closeBtn = actionButton("Close", "btn quiet sm", () => void close());
    closeBtn.setAttribute("aria-label", "Close Theme & policy studio");
    head.appendChild(closeBtn);
    drawer.appendChild(head);

    bodyEl = el("div", "studio-body");
    drawer.appendChild(bodyEl);

    const foot = el("div", "studio-foot");
    const copyBtn = actionButton("Copy JSON", "btn secondary sm", async () => {
      const jsonText = buildExportJson(lastState, policy);
      const clipboard = typeof navigator === "undefined" ? null : navigator.clipboard;
      if (typeof clipboard?.writeText === "function") {
        try {
          await clipboard.writeText(jsonText);
          api?.showToast?.("Copied theme and policy JSON to clipboard.", "ok");
          return;
        } catch {
          api?.showToast?.("Clipboard unavailable; copy JSON from the preview box.", "warn");
          return;
        }
      }
      api?.showToast?.("Clipboard unavailable; copy JSON from the preview box.", "warn");
    });
    foot.appendChild(copyBtn);

    saveBtn = actionButton("Save settings", "btn primary sm", handleSaveServer);
    saveBtn.dataset.actionKey = "settings:save";
    saveBtn.disabled = true;
    saveBtn.setAttribute("data-base-disabled", "true");
    foot.appendChild(saveBtn);
    drawer.appendChild(foot);

    host.replaceChildren(backdrop, drawer);
  }

  function buildExportJson(state, currentPolicy) {
    const parsedPolicy = parseAutomationPolicy(currentPolicy);
    const { webhookUrl, localAutomation, ...ciAutomation } = parsedPolicy;
    return JSON.stringify(
      {
        ui: uiPreferencesFromState(state || {}),
        ciAutomation,
        localAutomation,
      },
      null,
      2,
    );
  }

  function buildSegField(title, ariaLabel, items, onSelect) {
    const field = el("div", "studio-field");
    field.appendChild(el("span", "muted", title));
    const group = buildSegmentedGroup(ariaLabel, items, onSelect);
    field.appendChild(group.node);
    return { node: field, sync: group.sync };
  }

  function buildAppearanceSection(refs) {
    const appearance = el("section", "studio-section");
    appearance.appendChild(el("h3", "studio-section-title", "Appearance & layout"));

    const presetField = el("div", "studio-field");
    presetField.appendChild(el("span", "muted", "Color palette preset"));
    const presetGrid = el("div", "studio-preset-grid");
    refs.presets = new Map();
    for (const [key, label, defaultHue] of PRESETS) {
      const btn = actionButton(label, "btn sm secondary", () =>
        updateAppearance({ preset: key, accentHue: defaultHue }),
      );
      btn.setAttribute("aria-pressed", "false");
      refs.presets.set(key, btn);
      presetGrid.appendChild(btn);
    }
    presetField.appendChild(presetGrid);
    appearance.appendChild(presetField);

    const row1 = el("div", "studio-two-col");
    refs.theme = buildSegField(
      "Mode",
      "Color mode",
      [
        ["system", "Auto"],
        ["dark", "Dark"],
        ["light", "Light"],
      ],
      (theme) => updateAppearance({ theme }),
    );
    row1.appendChild(refs.theme.node);

    refs.shell = buildSegField(
      "Navigation shell",
      "Navigation shell",
      [
        ["sidebar", "Sidebar"],
        ["topbar", "Top bar"],
      ],
      (shell) => updateAppearance({ shell }),
    );
    row1.appendChild(refs.shell.node);
    appearance.appendChild(row1);

    const row2 = el("div", "studio-two-col");
    refs.density = buildSegField(
      "Row density",
      "Row density",
      [
        ["comfortable", "Comfortable"],
        ["compact", "Compact"],
      ],
      (density) => updateAppearance({ density }),
    );
    row2.appendChild(refs.density.node);

    refs.typography = buildSegField(
      "Headings",
      "Heading typography",
      [
        ["serif", "Lora serif"],
        ["sans", "Clean sans"],
      ],
      (typography) => updateAppearance({ typography }),
    );
    row2.appendChild(refs.typography.node);
    appearance.appendChild(row2);

    refs.accentHue = buildRangeControl({
      id: "studio-hue",
      label: "Accent hue (OKLCH)",
      min: 0,
      max: 360,
      unit: "\u00b0",
      onInput: (accentHue) => updateAppearance({ accentHue }),
    });
    appearance.appendChild(refs.accentHue.node);

    refs.radiusLg = buildRangeControl({
      id: "studio-radius",
      label: "Corner radius",
      min: 4,
      max: 16,
      unit: "px",
      onInput: (radiusLg) => updateAppearance({ radiusLg }),
    });
    appearance.appendChild(refs.radiusLg.node);
    return appearance;
  }

  function appendPolicySlider(section, spec, context) {
    const [key, name, label, unit, override] = spec;
    const { ranges, local, current, change, policySync } = context;
    const slider = buildRangeControl({
      id: `studio-${name}`,
      label,
      ...ranges[key],
      unit,
      onInput: (value) => change(key, value),
    });
    section.appendChild(slider.node);
    const defaultLabel = local ? "Match exit" : "Use CI default";
    const inheritedLabel = local ? "Matches exit" : "CI default";
    const reset = override
      ? actionButton(defaultLabel, "btn quiet sm", () => change(key, null))
      : null;
    if (reset) {
      reset.setAttribute(
        "aria-label",
        local ? `Match exit threshold for ${label}` : `Use CI default for ${override} threshold`,
      );
      slider.head.appendChild(reset);
    }
    policySync.add(() => {
      const value = current()[key];
      const fallback = local
        ? (current()[override] ?? ranges[key].fallback)
        : policy.rotateThresholdPercent;
      slider.sync(value ?? fallback);
      if (reset) {
        reset.disabled = value == null;
        reset.textContent = value == null ? inheritedLabel : defaultLabel;
      }
    });
  }

  function buildPolicySection(refs, title, sliders, toggles, local = false) {
    const section = el("section", "studio-section");
    section.appendChild(el("h3", "studio-section-title", title));
    const ranges = local ? LOCAL_POLICY_RANGES : CI_POLICY_RANGES;
    const current = () => (local ? policy.localAutomation : policy);
    const change = (key, value) =>
      updatePolicy(local ? { localAutomation: { [key]: value } } : { [key]: value });
    const context = { ranges, local, current, change, policySync: refs.policySync };
    for (const spec of sliders) {
      appendPolicySlider(section, spec, context);
    }
    for (const [key, toggleTitle, sub] of toggles) {
      const row = buildSwitchRow({
        id: key,
        title: toggleTitle,
        sub,
        onToggle: () => change(key, !current()[key]),
      });
      refs.policySync.add(() => row.sync(current()[key]));
      section.appendChild(row.node);
    }
    return section;
  }

  function ensureBody() {
    if (!bodyEl || (controls && bodyEl.children.length)) {
      return;
    }
    const refs = { policySync: new Set() };
    bodyEl.appendChild(buildAppearanceSection(refs));
    bodyEl.appendChild(buildPolicySection(refs, "Policy thresholds", CI_SLIDERS, []));
    bodyEl.appendChild(
      buildPolicySection(refs, "CI automation", CI_AUTOMATION_SLIDERS, CI_TOGGLES),
    );
    bodyEl.appendChild(
      buildPolicySection(refs, "Local automation", LOCAL_SLIDERS, LOCAL_TOGGLES, true),
    );

    const interaction = el("section", "studio-section");
    interaction.appendChild(el("h3", "studio-section-title", "Accessibility & shortcuts"));
    refs.keyboardShortcuts = buildSwitchRow({
      id: "keyboardShortcuts",
      title: "Keyboard shortcuts",
      sub: "Single-key shortcuts (1-4 switch tabs, / search, r refresh)",
      onToggle: () =>
        updateAppearance({ keyboardShortcuts: !(lastState?.keyboardShortcuts ?? true) }),
    });
    interaction.appendChild(refs.keyboardShortcuts.node);
    bodyEl.appendChild(interaction);

    const jsonSec = el("section", "studio-section");
    jsonSec.appendChild(el("h3", "studio-section-title", "Configuration JSON (read-only)"));
    refs.jsonPre = el("pre", "studio-json-pre", "");
    jsonSec.appendChild(refs.jsonPre);
    bodyEl.appendChild(jsonSec);
    controls = refs;
  }

  function syncAppearanceControls(state) {
    const activePreset = state.preset || "anthropic";
    for (const [key, btn] of controls.presets) {
      const active = activePreset === key;
      btn.className = `btn sm${active ? " primary" : " secondary"}`;
      btn.setAttribute("aria-pressed", String(active));
    }
    controls.theme.sync(state.theme || "system");
    controls.shell.sync(state.shell || "sidebar");
    controls.density.sync(state.density || "comfortable");
    controls.typography.sync(state.typography || "serif");
    controls.accentHue.sync(state.accentHue ?? DEFAULT_ACCENT_HUE);
    controls.radiusLg.sync(state.radiusLg ?? DEFAULT_RADIUS_LG);
    controls.keyboardShortcuts?.sync(state.keyboardShortcuts ?? true);
  }

  function syncBody(state) {
    if (!bodyEl || !state) {
      return;
    }
    ensureBody();
    if (!controls) {
      return;
    }
    syncAppearanceControls(state);
    for (const sync of controls.policySync) {
      sync();
    }
    syncDirtyUi();
    controls.jsonPre.textContent = buildExportJson(state, policy);
  }

  function mergePolicy(base, patch) {
    return parseAutomationPolicy({
      ...base,
      ...patch,
      localAutomation: { ...base.localAutomation, ...patch.localAutomation },
    });
  }

  async function handleSaveServer() {
    if (typeof onSaveServer !== "function") {
      return;
    }
    const changes = getPolicyPatch();
    const policyPatch = Object.keys(changes).length ? changes : null;
    const sendUi = uiDirty || !policyPatch;
    const uiPayload = sendUi ? uiPreferencesFromState(lastState) : null;
    const { clearUi, clearPolicy } = resolveSaveFlags(
      await onSaveServer(uiPayload, policyPatch),
      sendUi,
    );
    if (clearUi) {
      uiDirty = false;
    }
    if (clearPolicy && policyPatch) {
      savedPolicy = mergePolicy(savedPolicy, policyPatch);
    }
    syncDirtyUi();
  }

  function updateAppearance(patch) {
    uiDirty = true;
    syncDirtyUi();
    onStateChange?.(patch);
  }

  function getPolicyPatch() {
    const { localAutomation, webhookUrl, webhookConfigured, ...ci } = policy;
    const patch = Object.fromEntries(
      Object.entries(ci).filter(([key, value]) => value !== savedPolicy[key]),
    );
    const local = Object.entries(localAutomation).filter(
      ([key, value]) => value !== savedPolicy.localAutomation[key],
    );
    return local.length ? { ...patch, localAutomation: Object.fromEntries(local) } : patch;
  }

  function isPolicyDirty() {
    return Object.keys(getPolicyPatch()).length > 0;
  }

  function updatePolicy(patch) {
    policy = mergePolicy(policy, patch);
    syncDirtyUi();
    if (openState && lastState) {
      syncBody(lastState);
    }
    onPolicyChange?.(policy);
  }

  function syncOpenClasses() {
    if (!drawer || !backdrop) {
      return;
    }
    drawer.className = `studio-drawer${openState ? " open" : ""}`;
    backdrop.className = `studio-backdrop${openState ? " open" : ""}`;
    drawer.setAttribute("aria-hidden", String(!openState));
    drawer.inert = !openState;
    syncAppShellInert();
  }

  function render(state) {
    lastState = state || lastState;
    ensureShell();
    syncOpenClasses();
    syncDirtyUi();
    if (openState && lastState) {
      syncBody(lastState);
    }
  }

  function open(state) {
    openerEl = document.activeElement;
    openState = true;
    render(state || lastState);
    closeBtn?.focus?.({ preventScroll: true });
    if (typeof api?.fetchAutomationSettings === "function" && !isPolicyDirty()) {
      void api
        .fetchAutomationSettings()
        .then((res) => {
          if (res?.ok && res.data && setPolicy(res.data, { fromServer: true })) {
            onPolicyChange?.(policy);
          }
        })
        .catch(() => null);
    }
  }

  async function close(closeOpts = {}) {
    if (!openState) {
      return;
    }
    if (!closeOpts.force && isPolicyDirty()) {
      const ask = api?.confirm || confirmAction;
      const discard = await ask({
        title: "Discard unsaved policy changes?",
        body: "You have unsaved policy changes in Theme & policy studio. Closing now discards them.",
        confirmLabel: "Discard changes",
        tone: "danger",
      });
      if (!discard) {
        return;
      }
      policy = parseAutomationPolicy(savedPolicy);
      syncDirtyUi();
      onPolicyChange?.(policy);
    }
    openState = false;
    syncOpenClasses();
    const target = openerEl;
    openerEl = null;
    restoreFocus(target);
  }

  function setPolicy(nextPolicy, opts = {}) {
    if (opts.fromServer && isPolicyDirty()) {
      return false;
    }
    policy = parseAutomationPolicy(nextPolicy);
    savedPolicy = parseAutomationPolicy(policy);
    syncDirtyUi();
    if (openState && lastState) {
      syncBody(lastState);
    }
    return true;
  }

  function handleKeyDown(event) {
    if (!openState || document.querySelector?.("dialog[open]")) {
      return;
    }
    if (event.key === "Escape") {
      event.preventDefault();
      void close();
      return;
    }
    if (event.key === "Tab" && drawer) {
      trapDrawerTab(drawer, event);
    }
  }

  const keyOptions = lifecycle ? { signal: lifecycle.signal } : undefined;
  document.addEventListener("keydown", handleKeyDown, keyOptions);

  function destroy() {
    if (lifecycle) {
      lifecycle.abort();
    } else {
      document.removeEventListener?.("keydown", handleKeyDown);
    }
    if (openState) {
      openState = false;
      syncOpenClasses();
    }
  }

  return {
    render,
    open,
    close,
    destroy,
    isOpen: () => openState,
    isUiDirty: () => uiDirty,
    isPolicyDirty,
    getPolicy: () => policy,
    getPolicyPatch,
    setPolicy,
  };
}
