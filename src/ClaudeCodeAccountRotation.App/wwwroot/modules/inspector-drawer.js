import {
  actionButton,
  captureFocusState,
  captureScrollState,
  confirmAction,
  el,
  restoreFocus,
  restoreFocusState,
  restoreScrollState,
  syncAppShellInert,
  trapDrawerTab,
  wrappableEmail,
} from "./dom.js";
import { localPart, uniqueName } from "./domain.js";
import { buildEditForm } from "./drawer-edit-form.js";
import {
  buildAcrossFleetSection,
  buildAddAccountBody,
  buildCiSecretsSection,
  buildDangerZoneSection,
  buildQuickActionsSection,
} from "./drawer-forms.js";
import { buildSessionsSection, cancelActiveDrawerSessions } from "./drawer-sessions.js";
import { buildActiveSubpanel, buildTelemetrySection } from "./drawer-telemetry.js";
import { icon } from "./icons.js";
import { toastResult } from "./roles.js";

function applyRenameResult(account, alias, showName, api, res) {
  if (res.ok && account.roster) {
    account.roster.alias = alias;
  }
  showName();
  toastResult(api, res, `${account.email} renamed`);
}

function buildCloseButton(label, onClose) {
  const btn = el("button", "btn quiet icon-btn");
  btn.type = "button";
  btn.setAttribute("aria-label", label);
  btn.appendChild(icon("x", { size: 16 }));
  btn.addEventListener("click", onClose);
  return btn;
}

function buildAddDrawerHeader(onClose) {
  const head = el("header", "drawer-head");
  const titles = el("div", "drawer-titles");
  const title = el("h2", "drawer-title", "Add an account");
  title.id = "drawer-title";
  titles.appendChild(title);
  titles.appendChild(
    el("p", "drawer-email", "Add a roster entry, then sign in from its inspector."),
  );
  head.appendChild(titles);
  head.appendChild(buildCloseButton("Close drawer", onClose));
  return head;
}

export function createInspectorDrawer(host) {
  /** @type {any} */
  let currentSubpanel = null;
  /** @type {any} */
  let activeLoginSession = null;
  /** @type {any} */
  let activeCiGenSession = null;
  let editDirty = false;
  let renaming = false;
  /** @type {any} */
  let lastCtx = null;
  /** @type {any} */
  let lastRenderedKey = null;
  /** @type {any} */
  let panelNode = null;
  /** @type {any} */
  let backdropNode = null;
  /** @type {any} */
  let openerEl = null;
  /** @type {any} */
  let openerLocator = null;
  /** @type {AbortController | null} */
  let subpanelController = null;
  const lifecycle = typeof AbortController === "function" ? new AbortController() : null;

  function abortSubpanelWork() {
    subpanelController?.abort();
    subpanelController = null;
  }

  function restoreOpenerFocus() {
    const target = openerEl;
    const locator = openerLocator;
    openerEl = null;
    openerLocator = null;
    if (target && (target.isConnected ?? true)) {
      restoreFocus(target);
      return;
    }
    const viewRoot = document.getElementById?.("view-root") || document.body;
    if (locator && viewRoot) {
      restoreFocusState(viewRoot, locator);
      return;
    }
    restoreFocus(target);
  }

  function clearDrawerState() {
    abortSubpanelWork();
    currentSubpanel = null;
    activeLoginSession = null;
    activeCiGenSession = null;
    editDirty = false;
    renaming = false;
    lastRenderedKey = null;
    panelNode = null;
    backdropNode = null;
  }

  function closeNow() {
    clearDrawerState();
    if (lastCtx?.onClose) {
      lastCtx.onClose();
    }
    restoreOpenerFocus();
  }

  async function confirmDiscardIfNeeded(proceed) {
    if (activeLoginSession || activeCiGenSession) {
      const ok = await confirmAction({
        title: "Leave sign-in in progress?",
        body: "A sign-in session is waiting for a code. Leaving now cancels it so you can start a new one later.",
        confirmLabel: "Cancel sign-in",
        tone: "danger",
      });
      if (!ok) {
        return false;
      }
      await cancelActiveDrawerSessions(lastCtx?.api, activeLoginSession, activeCiGenSession);
      activeLoginSession = null;
      activeCiGenSession = null;
      editDirty = false;
      proceed();
      return true;
    }
    if (editDirty) {
      const ok = await confirmAction({
        title: "Discard unsaved edits?",
        body: "You have unsaved changes in Edit roster settings and notes.",
        confirmLabel: "Discard changes",
        tone: "danger",
      });
      if (!ok) {
        return false;
      }
      editDirty = false;
      proceed();
      return true;
    }
    proceed();
    return true;
  }

  function requestClose() {
    if (activeLoginSession || activeCiGenSession || editDirty) {
      void confirmDiscardIfNeeded(closeNow);
      return;
    }
    closeNow();
  }

  function hasActiveSubpanel() {
    return Boolean(currentSubpanel || activeLoginSession || activeCiGenSession);
  }

  function hasUnsavedState() {
    return Boolean(
      editDirty ||
        renaming ||
        currentSubpanel ||
        activeLoginSession ||
        activeCiGenSession ||
        panelNode?.querySelector?.(".rename-input"),
    );
  }

  function updateContext(ctx) {
    lastCtx = ctx;
  }

  function rerenderCurrent() {
    if (lastCtx) {
      render(lastCtx);
    }
  }

  function openLoginSession(email, session) {
    activeLoginSession = { email, session };
    currentSubpanel = "login";
    if (lastCtx) {
      render(lastCtx);
    }
  }

  function renderAccountHeader(account, accounts, api) {
    const head = el("header", "drawer-head");
    const titles = el("div", "drawer-titles");
    const nameRow = el("div", "drawer-name-row");

    function showName(focusRename = false) {
      renaming = false;
      nameRow.replaceChildren();
      const h2 = el("h2", "drawer-title", uniqueName(account, accounts || [account]));
      h2.id = "drawer-title";
      nameRow.appendChild(h2);
      if (account.roster) {
        const renameBtn = el("button", "btn quiet sm icon-inline");
        renameBtn.type = "button";
        renameBtn.title = "Rename this account";
        renameBtn.appendChild(icon("edit", { size: 14 }));
        renameBtn.appendChild(el("span", null, "Rename"));
        renameBtn.addEventListener("click", () => beginRename());
        nameRow.appendChild(renameBtn);
        if (focusRename) {
          restoreFocus(renameBtn);
        }
      }
    }

    function beginRename() {
      renaming = true;
      nameRow.replaceChildren();
      const controls = el("div", "rename-controls");
      const input = el("input", "rename-input");
      input.type = "text";
      input.value = account.roster?.alias || "";
      input.placeholder = localPart(account.email);
      input.setAttribute("aria-label", "Display name");
      input.autocomplete = "off";
      controls.appendChild(input);

      let settled = false;
      const saveBtn = actionButton("Save", "btn primary sm", () => void finish(true));
      saveBtn.addEventListener("mousedown", (event) => event.preventDefault());
      const cancelBtn = actionButton("Cancel", "btn quiet sm", () => void finish(false));
      cancelBtn.addEventListener("mousedown", (event) => event.preventDefault());

      async function runRenameMutation(alias) {
        let done = false;
        try {
          await api.mutate(
            `/api/accounts/${encodeURIComponent(account.email)}`,
            "PATCH",
            { alias },
            (res) => {
              done = true;
              applyRenameResult(account, alias, () => showName(true), api, res);
            },
          );
        } catch {
          return false;
        }
        return done;
      }

      async function finish(save) {
        if (settled) return;
        settled = true;
        const alias = input.value.trim() || null;
        if (!save || alias === (account.roster?.alias || null)) {
          showName(true);
          return;
        }
        saveBtn.disabled = true;
        cancelBtn.disabled = true;
        input.blur?.();
        if (!(await runRenameMutation(alias))) {
          settled = false;
          saveBtn.disabled = false;
          cancelBtn.disabled = false;
        }
      }

      controls.appendChild(saveBtn);
      controls.appendChild(cancelBtn);
      nameRow.appendChild(controls);

      input.focus();
      input.select();
      input.addEventListener("keydown", (event) => {
        if (event.key === "Escape") {
          event.preventDefault();
          event.stopPropagation();
          void finish(false);
        } else if (event.key === "Enter") {
          event.preventDefault();
          void finish(true);
        }
      });
    }

    showName();
    titles.appendChild(nameRow);
    const addr = titles.appendChild(el("p", "drawer-email"));
    addr.appendChild(wrappableEmail(account.email));
    head.appendChild(titles);

    head.appendChild(buildCloseButton("Close inspector", requestClose));
    return head;
  }

  function renderAccountBody(ctx) {
    const { account, dashboard, api } = ctx;
    const at = new Date(dashboard.capturedAt).getTime();
    const body = el("div", "drawer-body");

    if (currentSubpanel && !subpanelController && typeof AbortController === "function") {
      subpanelController = new AbortController();
    }
    const subpanelNode = buildActiveSubpanel({
      subpanel: currentSubpanel,
      loginSession: activeLoginSession,
      ciGenSession: activeCiGenSession,
      ctx,
      signal: subpanelController?.signal,
      onSessionStarted: (session) => {
        activeCiGenSession = { email: account.email, session };
      },
      onCloseSubpanel: () => {
        abortSubpanelWork();
        if (currentSubpanel === "login") {
          activeLoginSession = null;
        }
        if (currentSubpanel === "generate-ci") {
          activeCiGenSession = null;
        }
        currentSubpanel = null;
        rerenderCurrent();
        const closeButton = panelNode?.querySelector?.("button[aria-label]");
        restoreFocus(closeButton || panelNode);
      },
      onRerender: rerenderCurrent,
      onSwitchToAdmin: () => {
        abortSubpanelWork();
        currentSubpanel = "admin-key";
        rerenderCurrent();
      },
    });
    if (subpanelNode) {
      body.appendChild(subpanelNode);
    }

    body.appendChild(buildQuickActionsSection(ctx, at, openLoginSession));
    const acrossFleet = buildAcrossFleetSection(account, dashboard, api);
    if (acrossFleet) {
      body.appendChild(acrossFleet);
    }
    const sessionsSec = buildSessionsSection(account, dashboard, api, openLoginSession);
    if (sessionsSec) {
      body.appendChild(sessionsSec);
    }
    body.appendChild(buildTelemetrySection(account, dashboard, at, api.getProfiles(), ctx.policy));

    if (account.roster) {
      body.appendChild(
        buildCiSecretsSection(account, api, (name) => {
          currentSubpanel = name;
          rerenderCurrent();
        }),
      );
      const editDetails = el("details", "drawer-accordion");
      editDetails.dataset.disclosureKey = "drawer-edit-roster";
      editDetails.appendChild(el("summary", null, "Edit roster settings and notes"));
      editDetails.appendChild(
        buildEditForm(account, dashboard, api, rerenderCurrent, (dirty) => {
          editDirty = dirty;
        }),
      );
      body.appendChild(editDetails);
    }

    const dangerSec = buildDangerZoneSection(account, api);
    if (dangerSec) {
      body.appendChild(dangerSec);
    }
    return body;
  }

  function syncSubpanelTarget(mode, email) {
    const targetKey = mode === "account" ? `account:${email || ""}` : mode;
    if (targetKey === lastRenderedKey) {
      return true;
    }
    abortSubpanelWork();
    currentSubpanel = null;
    editDirty = false;
    renaming = false;
    if (activeLoginSession?.email !== email) {
      activeLoginSession = null;
    }
    if (activeCiGenSession?.email !== email) {
      activeCiGenSession = null;
    }
    lastRenderedKey = targetKey;
    return false;
  }

  function ensureShell(email) {
    if (panelNode && backdropNode && host.contains(panelNode)) {
      return false;
    }
    openerEl = document.activeElement;
    const viewRoot = document.getElementById?.("view-root") || document.body;
    openerLocator = captureFocusState(viewRoot) || (email ? { email, isAccountOpen: true } : null);
    panelNode = el("aside", "drawer-panel");
    panelNode.setAttribute("role", "dialog");
    panelNode.setAttribute("aria-modal", "true");
    panelNode.setAttribute("aria-labelledby", "drawer-title");
    panelNode.tabIndex = -1;

    backdropNode = el("div", "drawer-backdrop");
    backdropNode.addEventListener("click", (event) => {
      if (event.target === backdropNode) {
        requestClose();
      }
    });
    backdropNode.appendChild(panelNode);
    host.replaceChildren(backdropNode);
    return true;
  }

  function resetDrawerState() {
    clearDrawerState();
    host.hidden = true;
    host.replaceChildren();
    syncAppShellInert();
  }

  function resolveDrawerContent(ctx) {
    const { mode, email, dashboard, api } = ctx;
    if (mode === "add") {
      return {
        head: buildAddDrawerHeader(requestClose),
        body: buildAddAccountBody(
          api,
          closeNow,
          (dirty) => {
            editDirty = dirty;
          },
          dashboard,
        ),
      };
    }
    const account = (dashboard?.accounts || []).find((candidate) => candidate.email === email);
    if (!account) {
      return null;
    }
    return {
      head: renderAccountHeader(account, dashboard?.accounts || [account], api),
      body: renderAccountBody({ ...ctx, account }),
    };
  }

  function focusDrawerOnOpen(content, ctx) {
    if (ctx.mode === "add") {
      return;
    }
    const sideBtn = ctx.focusSides
      ? content.body.querySelector?.('[data-drawer-sides="true"] button:not([disabled])')
      : null;
    const closeButton = content.head.querySelector?.("button[aria-label]");
    (sideBtn || closeButton || panelNode).focus?.({ preventScroll: true });
  }

  function applyDrawerPostRender(content, ctx, state) {
    if (state.savedScrollTop > 0) {
      content.body.scrollTop = state.savedScrollTop;
    }
    if (state.savedNestedScroll) {
      restoreScrollState(panelNode, state.savedNestedScroll);
    }
    host.hidden = false;
    syncAppShellInert();
    if (state.freshlyOpened) {
      focusDrawerOnOpen(content, ctx);
    } else if (state.savedFocus) {
      restoreFocusState(panelNode, state.savedFocus);
    }
  }

  function render(ctx) {
    lastCtx = ctx;
    const { mode, email } = ctx;
    if (!mode) {
      resetDrawerState();
      return;
    }
    const sameTarget = syncSubpanelTarget(mode, email);
    const content = resolveDrawerContent(ctx);
    if (!content) {
      closeNow();
      return;
    }
    const freshlyOpened = ensureShell(email);
    const prevBody = panelNode.querySelector?.(".drawer-body");
    const postState = {
      freshlyOpened,
      savedScrollTop: sameTarget && prevBody ? prevBody.scrollTop || 0 : 0,
      savedNestedScroll: sameTarget ? captureScrollState(panelNode) : null,
      savedFocus: sameTarget ? captureFocusState(panelNode) : null,
    };
    panelNode.replaceChildren(el("div", "sheet-handle"), content.head, content.body);
    applyDrawerPostRender(content, ctx, postState);
  }

  function handleKeyDown(event) {
    if (host.hidden || !panelNode || document.querySelector?.("dialog[open]")) {
      return;
    }
    if (event.key === "Escape") {
      if (document.querySelector?.(".explainer-popover:popover-open")) {
        return;
      }
      requestClose();
      return;
    }
    if (event.key === "Tab") {
      trapDrawerTab(panelNode, event);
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
    resetDrawerState();
  }

  return {
    render,
    updateContext,
    openLoginSession,
    close: requestClose,
    destroy,
    confirmDiscardIfNeeded,
    hasActiveSubpanel,
    hasUnsavedState,
  };
}
