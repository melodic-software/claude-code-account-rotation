import { actionButton, el, restoreFocus } from "./dom-core.js";

const TOAST_LONG_MS = 8000;
const TOAST_DEFAULT_MS = 6000;

let confirmSeq = 0;

function buildConfirmDialog(dialog, { title, body, confirmLabel, cancelLabel, tone }) {
  confirmSeq += 1;
  const titleId = `confirm-title-${confirmSeq}`;
  const bodyId = `confirm-body-${confirmSeq}`;
  dialog.className = "confirm-dialog";
  dialog.setAttribute("aria-labelledby", titleId);
  if (body) {
    dialog.setAttribute("aria-describedby", bodyId);
  }

  const form = el("form", "confirm-dialog-form");
  form.method = "dialog";
  const heading = el("h2", "confirm-dialog-title", title);
  heading.id = titleId;
  form.appendChild(heading);

  if (body) {
    const bodyBox = el("div", "confirm-dialog-body");
    bodyBox.id = bodyId;
    for (const para of String(body).split(/\n\n+/)) {
      if (para.trim()) {
        bodyBox.appendChild(el("p", null, para));
      }
    }
    form.appendChild(bodyBox);
  }

  const actions = el("div", "confirm-dialog-actions");
  const cancelBtn = el("button", "btn quiet sm", cancelLabel);
  cancelBtn.type = "button";
  const confirmBtn = el(
    "button",
    `btn ${tone === "danger" ? "danger-solid" : "primary"} sm`,
    confirmLabel,
  );
  confirmBtn.type = "submit";
  actions.appendChild(cancelBtn);
  actions.appendChild(confirmBtn);
  form.appendChild(actions);
  dialog.appendChild(form);
  return { dialog, form, cancelBtn, confirmBtn };
}

function trapDialogTab(event, focusable) {
  if (event.key !== "Tab") {
    return;
  }
  const idx = focusable.indexOf(document.activeElement);
  if (event.shiftKey && idx <= 0) {
    event.preventDefault();
    focusable[focusable.length - 1].focus();
  } else if (!event.shiftKey && idx === focusable.length - 1) {
    event.preventDefault();
    focusable[0].focus();
  }
}

export function confirmAction(options) {
  const opts = typeof options === "string" ? { title: "Confirm action", body: options } : options;
  const cfg = {
    title: opts?.title || "Confirm action",
    body: opts?.body || "",
    confirmLabel: opts?.confirmLabel || "Confirm",
    cancelLabel: opts?.cancelLabel || "Cancel",
    tone: opts?.tone || "primary",
  };

  const dialog = document.createElement("dialog");
  if (typeof dialog.showModal !== "function") {
    const text = cfg.body ? `${cfg.title}\n\n${cfg.body}` : cfg.title;
    const ok =
      typeof window !== "undefined" && typeof window.confirm === "function"
        ? Boolean(window.confirm(text))
        : false;
    return Promise.resolve(ok);
  }

  const opener = document.activeElement;
  const { form, cancelBtn, confirmBtn } = buildConfirmDialog(dialog, cfg);

  return new Promise((resolve) => {
    let settled = false;
    function finish(confirmed) {
      if (settled) {
        return;
      }
      settled = true;
      dialog.remove();
      restoreFocus(opener);
      resolve(confirmed);
    }

    cancelBtn.addEventListener("click", () => dialog.close("cancel"));
    form.addEventListener("submit", (event) => {
      event.preventDefault();
      dialog.close("confirm");
    });
    dialog.addEventListener("click", (event) => {
      if (event.target === dialog) {
        dialog.close("cancel");
      }
    });
    dialog.addEventListener("cancel", (event) => {
      event.preventDefault();
      dialog.close("cancel");
    });
    dialog.addEventListener("keydown", (event) => trapDialogTab(event, [cancelBtn, confirmBtn]));
    dialog.addEventListener("close", () => finish(dialog.returnValue === "confirm"));

    document.body.appendChild(dialog);
    dialog.showModal();
    (cfg.tone === "danger" ? cancelBtn : confirmBtn).focus();
  });
}

const MAX_TOASTS = 4;
const toastDismissMap = new WeakMap();
const ASSERTIVE_LIVE_ID = "ccar-live-assertive";

function announceAssertive(text) {
  if (typeof document === "undefined" || !document.body || !text) {
    return;
  }
  const existing = document.getElementById?.(ASSERTIVE_LIVE_ID);
  /** @type {HTMLElement} */
  let liveRegion;
  if (existing) {
    liveRegion = existing;
  } else {
    liveRegion = el("p", "visually-hidden");
    liveRegion.id = ASSERTIVE_LIVE_ID;
    liveRegion.setAttribute("role", "alert");
    liveRegion.setAttribute("aria-live", "assertive");
    liveRegion.setAttribute("aria-atomic", "true");
    document.body.appendChild(liveRegion);
  }
  liveRegion.textContent = "";
  queueMicrotask(() => {
    liveRegion.textContent = text;
  });
}

function evictExcessToasts(host) {
  while (host.children.length > MAX_TOASTS) {
    const oldest = host.firstChild || host.children[0];
    const evict = oldest ? toastDismissMap.get(oldest) : null;
    if (evict) {
      evict();
    } else {
      oldest?.remove?.();
    }
  }
}

export function pushToast(host, text, kind, options) {
  if (!host) {
    return;
  }
  host.hidden = false;
  const item = el("div", `toast-item${kind ? ` ${kind}` : ""}`);
  item.setAttribute("role", "status");
  item.appendChild(el("span", "toast-text", text));

  const actions = el("div", "toast-actions");
  const duration =
    options?.duration || (kind === "error" || options?.onAction ? TOAST_LONG_MS : TOAST_DEFAULT_MS);
  /** @type {ReturnType<typeof setTimeout> | null} */
  let timer = null;
  let dismissed = false;

  function dismiss() {
    if (dismissed) {
      return;
    }
    dismissed = true;
    clearTimeout(timer ?? undefined);
    toastDismissMap.delete(item);
    item.remove();
  }

  function armTimer() {
    clearTimeout(timer ?? undefined);
    timer = setTimeout(dismiss, duration);
  }

  toastDismissMap.set(item, dismiss);

  if (options?.actionLabel && typeof options?.onAction === "function") {
    const actionBtn = actionButton(options.actionLabel, "toast-action-btn", () => {
      options.onAction();
      dismiss();
    });
    actions.appendChild(actionBtn);
  }

  const closeBtn = actionButton("\u00d7", "toast-dismiss", dismiss);
  closeBtn.setAttribute("aria-label", "Dismiss notification");
  actions.appendChild(closeBtn);
  item.appendChild(actions);

  item.addEventListener("mouseenter", () => clearTimeout(timer ?? undefined));
  item.addEventListener("mouseleave", armTimer);
  item.addEventListener("focusin", () => clearTimeout(timer ?? undefined));
  item.addEventListener("focusout", armTimer);

  host.appendChild(item);
  evictExcessToasts(host);
  if (kind === "error") {
    announceAssertive(text);
  }
  armTimer();
}
