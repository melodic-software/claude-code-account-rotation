import { el } from "../dom.js";
import { passState, promptWording, sameEmail, switchBlocked, switchPrompts } from "../domain.js";
import { isUnavailableLocalCandidate } from "../fleet-domain.js";
import { icon } from "../icons.js";

function isRefreshLocked(dashboard, at) {
  const lockedUntil = dashboard?.refresh?.lockedUntil;
  return Boolean(lockedUntil && Date.parse(lockedUntil) > at);
}

function isActionBusy(api, actionKey) {
  if (typeof api?.isActionInFlight === "function") {
    return Boolean(actionKey && api.isActionInFlight(actionKey));
  }
  return Boolean(api?.isBusy?.());
}

function buildPromptActionButton(options) {
  const { cls, label, actionKey, busy, baseDisabled, title, testId, targetEmail, onClick } =
    options;
  const btn = el("button", cls);
  btn.type = "button";
  btn.dataset.actionKey = actionKey;
  if (testId) {
    btn.dataset.testid = testId;
  }
  if (targetEmail) {
    btn.dataset.target = targetEmail;
  }
  if (title) {
    btn.title = title;
  }
  if (baseDisabled) {
    btn.setAttribute("data-base-disabled", "true");
  }
  btn.disabled = Boolean(baseDisabled || busy);
  if (busy) {
    btn.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    btn.appendChild(spin);
  }
  btn.appendChild(document.createTextNode(label));
  btn.addEventListener("click", () => {
    if (!btn.disabled) {
      onClick();
    }
  });
  return btn;
}

function buildSwitchNowButton(prompt, wording, accounts, dashboard, api) {
  const target = accounts.find((account) => sameEmail(account.email, prompt.to)) || null;
  const actionKey = prompt.side
    ? `switch:${prompt.side}:${prompt.to}`
    : `switch:local:${prompt.to}`;
  const busy = isActionBusy(api, actionKey);
  const baseDisabled = prompt.side
    ? Boolean(dashboard?.banner)
    : target
      ? switchBlocked(target, dashboard, false)
      : Boolean(dashboard?.banner);
  return buildPromptActionButton({
    cls: "btn primary sm switch-prompt-btn",
    label: wording.button,
    actionKey,
    busy,
    baseDisabled,
    title: wording.button,
    testId: "switch-now-btn",
    targetEmail: prompt.to,
    onClick: () => {
      if (prompt.side) {
        api?.switchSide?.(prompt.side, prompt.to);
      } else {
        api?.switchTo?.(prompt.to);
      }
    },
  });
}

function buildRefreshUsageButton(dashboard, at, api) {
  const actionKey = "refresh:all";
  const locked = isRefreshLocked(dashboard, at);
  const busy = Boolean(isActionBusy(api, actionKey) || dashboard?.refresh?.inProgress);
  const title = locked ? passState(dashboard) : "Refresh usage for all accounts";
  return buildPromptActionButton({
    cls: "btn primary sm switch-prompt-refresh-btn",
    label: "Refresh usage",
    actionKey,
    busy,
    baseDisabled: locked,
    title,
    testId: "switch-prompt-refresh-btn",
    onClick: () => api?.refreshAll?.(),
  });
}

function buildPromptRowItem(options) {
  const { prompt, accounts, dashboard, at, staleThresholdMinutes, api } = options;
  const wording = promptWording(prompt, accounts, at, staleThresholdMinutes);
  const item = el("li", "switch-prompt-item");
  item.dataset.promptSide = prompt.side || "local";
  item.dataset.testid = "switch-prompt-row";

  const main = el("div", "switch-prompt-main");
  const text = el("p", "switch-prompt-text", wording.text);
  main.appendChild(text);

  const actions = el("div", "switch-prompt-actions");
  if (prompt.to && wording.button) {
    actions.appendChild(buildSwitchNowButton(prompt, wording, accounts, dashboard, api));
  } else if (prompt.unverified) {
    actions.appendChild(buildRefreshUsageButton(dashboard, at, api));
  }
  if (actions.children.length) {
    main.appendChild(actions);
  }
  item.appendChild(main);
  return item;
}

export function buildSwitchPromptsSection(options) {
  const { dashboard, sides, policy, api } = options || {};
  if (!dashboard) {
    return null;
  }
  const accounts = dashboard.accounts || [];
  const sideList = sides || [];
  const at = new Date(dashboard.capturedAt).getTime();
  const staleThresholdMinutes = policy?.staleThresholdMinutes;
  const prompts = switchPrompts(accounts, sideList, at, staleThresholdMinutes, {
    excludeCandidate: (account) => isUnavailableLocalCandidate(account, dashboard, sideList),
  });
  if (!prompts.length) {
    return null;
  }

  const section = el("section", "switch-prompts-ribbon");
  section.setAttribute("role", "region");
  section.setAttribute("aria-label", "Switch prompts");
  section.dataset.testid = "switch-prompts-ribbon";

  const head = el("div", "ribbon-head");
  head.appendChild(icon("alertTriangle", { size: 14, className: "glyph crit" }));
  const titleText = prompts.length === 1 ? "Switch now" : `Switch now \u00b7 ${prompts.length}`;
  head.appendChild(el("h2", "ribbon-title", titleText));
  section.appendChild(head);

  const list = el("ul", "ribbon-list switch-prompt-list");
  list.dataset.scrollKey = "burn-switch-prompts-list";
  for (const prompt of prompts) {
    list.appendChild(
      buildPromptRowItem({
        prompt,
        accounts,
        dashboard,
        at,
        staleThresholdMinutes,
        api,
      }),
    );
  }
  section.appendChild(list);
  return section;
}
