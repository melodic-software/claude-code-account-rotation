import { actionButton, el, restoreFocus } from "./dom.js";
import {
  DEFAULT_ACCENT_HUE,
  DEFAULT_AUTOMATION_POLICY,
  DEFAULT_RADIUS_LG,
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

export function syncActionButtons(activeActions) {
  if (typeof document.querySelectorAll !== "function") {
    return;
  }
  /** @type {NodeListOf<HTMLButtonElement>} */
  const actionButtons = document.querySelectorAll("[data-action-key]");
  for (const btn of actionButtons) {
    const key = btn.dataset?.actionKey || btn.getAttribute?.("data-action-key");
    if (!key) {
      continue;
    }
    const inFlight = Boolean(activeActions?.has?.(key));
    if (inFlight) {
      btn.disabled = true;
      btn.setAttribute("aria-busy", "true");
      if (!findSpinner(btn) && typeof btn.insertBefore === "function") {
        const spin = el("span", "spinner");
        spin.setAttribute("aria-hidden", "true");
        btn.insertBefore(spin, btn.firstChild || null);
      }
    } else if (btn.getAttribute?.("aria-busy") === "true") {
      btn.removeAttribute("aria-busy");
      btn.disabled = false;
      findSpinner(btn)?.remove?.();
    }
  }
}

const PRESETS = [
  ["anthropic", "Anthropic warm", PRESET_HUE_ANTHROPIC],
  ["obsidian", "Obsidian cobalt", PRESET_HUE_OBSIDIAN],
  ["forest", "Forest terminal", PRESET_HUE_FOREST],
  ["high-contrast", "High-contrast ops", PRESET_HUE_HIGH_CONTRAST],
];

const POLICY_TOGGLES = [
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
  const wrap = el("label", "studio-field");
  const head = el("div", "studio-field-head");
  head.appendChild(el("span", null, label));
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
  input.setAttribute("aria-label", label);
  input.addEventListener("input", () => {
    const next = Number(input.value);
    valNode.textContent = `${next}${unit}`;
    onInput(next);
  });
  wrap.appendChild(input);
  return {
    node: wrap,
    sync(value) {
      const text = String(value);
      if (String(input.value) !== text) {
        input.value = text;
      }
      valNode.textContent = `${value}${unit}`;
    },
  };
}

function buildSwitchRow(options) {
  const { title, sub, onToggle } = options;
  const row = el("div", "studio-switch-row");
  const copy = el("div", "studio-switch-copy");
  copy.appendChild(el("span", "studio-switch-title", title));
  copy.appendChild(el("span", "studio-switch-sub", sub));
  row.appendChild(copy);

  const btn = el("button", "switch-btn");
  btn.type = "button";
  btn.setAttribute("role", "switch");
  btn.setAttribute("aria-checked", "false");
  btn.setAttribute("aria-label", title);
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
  let uiDirty = false;
  const dirtyPolicyKeys = new Set();
  let lastState = null;
  let openerEl = null;
  let backdrop = null;
  let drawer = null;
  let bodyEl = null;
  let closeBtn = null;
  let saveBtn = null;
  let controls = null;

  function ensureShell() {
    if (drawer && backdrop && host.contains(drawer)) {
      return;
    }
    controls = null;
    backdrop = el("div", "studio-backdrop");
    backdrop.setAttribute("aria-hidden", "true");
    backdrop.addEventListener("click", () => close());

    drawer = el("aside", "studio-drawer");
    drawer.id = "studio-drawer";
    drawer.setAttribute("role", "dialog");
    drawer.setAttribute("aria-modal", "true");
    drawer.setAttribute("aria-label", "Theme and policy studio");
    drawer.setAttribute("aria-labelledby", "studio-title");
    drawer.setAttribute("aria-hidden", "true");
    drawer.inert = true;

    const head = el("div", "studio-head");
    const titles = el("div");
    const h2 = el("h2", "studio-title", "Theme & policy studio");
    h2.id = "studio-title";
    titles.appendChild(h2);
    titles.appendChild(el("p", "studio-sub", "Applies live and saves to config.json"));
    head.appendChild(titles);

    closeBtn = actionButton("Close", "btn quiet sm", () => close());
    closeBtn.setAttribute("aria-label", "Close theme and policy studio");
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
    foot.appendChild(saveBtn);
    drawer.appendChild(foot);

    host.replaceChildren(backdrop, drawer);
  }

  function buildExportJson(state, currentPolicy) {
    const parsedPolicy = parseAutomationPolicy(currentPolicy);
    const { webhookUrl, ...restPolicy } = parsedPolicy;
    return JSON.stringify(
      {
        ui: uiPreferencesFromState(state || {}),
        ciAutomation: {
          ...restPolicy,
          webhookConfigured: Boolean(webhookUrl),
        },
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
        ["topbar", "Topbar"],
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

  function buildThresholdsSection(refs) {
    const thresholds = el("section", "studio-section");
    thresholds.appendChild(el("h3", "studio-section-title", "Policy thresholds"));

    refs.rotateThresholdPercent = buildRangeControl({
      id: "studio-ci-threshold",
      label: "CI rotate threshold",
      min: 70,
      max: 100,
      unit: "%",
      onInput: (rotateThresholdPercent) => updatePolicy({ rotateThresholdPercent }),
    });
    thresholds.appendChild(refs.rotateThresholdPercent.node);

    refs.staleThresholdMinutes = buildRangeControl({
      id: "studio-stale-min",
      label: "Stale warning after",
      min: 5,
      max: 1440,
      unit: "m",
      onInput: (staleThresholdMinutes) => updatePolicy({ staleThresholdMinutes }),
    });
    thresholds.appendChild(refs.staleThresholdMinutes.node);

    refs.burnNowWindowHours = buildRangeControl({
      id: "studio-burn-hours",
      label: "Burn-now urgency window",
      min: 1,
      max: 168,
      unit: "h",
      onInput: (burnNowWindowHours) => updatePolicy({ burnNowWindowHours }),
    });
    thresholds.appendChild(refs.burnNowWindowHours.node);
    return thresholds;
  }

  function ensureBody() {
    if (!bodyEl || (controls && bodyEl.children.length)) {
      return;
    }
    const refs = { switches: new Map() };
    bodyEl.appendChild(buildAppearanceSection(refs));
    bodyEl.appendChild(buildThresholdsSection(refs));

    const automation = el("section", "studio-section");
    automation.appendChild(el("h3", "studio-section-title", "CI automation & guard toggles"));
    for (const [key, title, sub] of POLICY_TOGGLES) {
      const row = buildSwitchRow({
        title,
        sub,
        onToggle: () => updatePolicy({ [key]: !policy[key] }),
      });
      refs.switches.set(key, row);
      automation.appendChild(row.node);
    }
    bodyEl.appendChild(automation);

    const jsonSec = el("section", "studio-section");
    jsonSec.appendChild(el("h3", "studio-section-title", "Configurable JSON"));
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
  }

  function syncPolicyControls() {
    controls.rotateThresholdPercent.sync(policy.rotateThresholdPercent);
    controls.staleThresholdMinutes.sync(policy.staleThresholdMinutes);
    controls.burnNowWindowHours.sync(policy.burnNowWindowHours);
    for (const [key, row] of controls.switches) {
      row.sync(policy[key]);
    }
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
    syncPolicyControls();
    controls.jsonPre.textContent = buildExportJson(state, policy);
  }

  async function handleSaveServer() {
    if (typeof onSaveServer !== "function") {
      return;
    }
    const sendUi = uiDirty || dirtyPolicyKeys.size === 0;
    const uiPayload = sendUi ? uiPreferencesFromState(lastState) : null;
    const policyPatch = dirtyPolicyKeys.size > 0 ? getPolicyPatch() : null;
    const { clearUi, clearPolicy } = resolveSaveFlags(
      await onSaveServer(uiPayload, policyPatch),
      sendUi,
    );
    if (clearUi) {
      uiDirty = false;
    }
    if (clearPolicy) {
      dirtyPolicyKeys.clear();
    }
  }

  function updateAppearance(patch) {
    uiDirty = true;
    onStateChange?.(patch);
  }

  function getPolicyPatch() {
    const patch = {};
    for (const key of dirtyPolicyKeys) {
      patch[key] = policy[key];
    }
    return patch;
  }

  function updatePolicy(patch) {
    const next = parseAutomationPolicy({ ...policy, ...patch });
    for (const key of Object.keys(patch || {})) {
      if (Object.hasOwn(next, key)) {
        dirtyPolicyKeys.add(key);
      }
    }
    policy = next;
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
  }

  function render(state) {
    lastState = state || lastState;
    ensureShell();
    syncOpenClasses();
    if (openState && lastState) {
      syncBody(lastState);
    }
  }

  function open(state) {
    openerEl = document.activeElement;
    openState = true;
    render(state || lastState);
    closeBtn?.focus?.({ preventScroll: true });
    if (typeof api?.fetchAutomationSettings === "function" && dirtyPolicyKeys.size === 0) {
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

  function close() {
    if (!openState) {
      return;
    }
    openState = false;
    syncOpenClasses();
    const target = openerEl;
    openerEl = null;
    restoreFocus(target);
  }

  function setPolicy(nextPolicy, opts = {}) {
    if (opts.fromServer && dirtyPolicyKeys.size > 0) {
      return false;
    }
    policy = parseAutomationPolicy(nextPolicy);
    if (opts.fromServer) {
      dirtyPolicyKeys.clear();
    }
    if (openState && lastState) {
      syncBody(lastState);
    }
    return true;
  }

  document.addEventListener("keydown", (event) => {
    if (event.key === "Escape" && openState) {
      event.preventDefault();
      close();
    }
  });

  return {
    render,
    open,
    close,
    isOpen: () => openState,
    isUiDirty: () => uiDirty,
    isPolicyDirty: () => dirtyPolicyKeys.size > 0,
    getPolicy: () => policy,
    getPolicyPatch,
    setPolicy,
  };
}
