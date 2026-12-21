import { actionButton, el } from "./dom.js";
import { multiActiveBadge } from "./domain.js";
import { icon } from "./icons.js";

const MAX_SESSION_FAMILIES = 8;

function sessionStateMeta(family) {
  if (family.state === "active") {
    return {
      text: family.heldBy ? `Active on ${family.heldBy}` : "Active",
      className: "badge live",
    };
  }
  if (family.state === "transit") {
    return {
      text: family.heldBy ? `In transit (${family.heldBy})` : "In transit",
      className: "badge drift",
    };
  }
  return { text: "Parked", className: "badge" };
}

function buildFamilyRow(account, family, api) {
  const row = el("li", "session-family-row");
  const info = el("div", "session-family-info");
  info.appendChild(el("span", "session-family-id", family.id));
  const meta = sessionStateMeta(family);
  info.appendChild(el("span", meta.className, meta.text));
  row.appendChild(info);

  if (family.id !== "default" && family.state === "parked") {
    const removeBtn = actionButton("Remove", "btn quiet sm", () =>
      api.removeSessionFamily(account.email, family.id),
    );
    removeBtn.disabled = api.isBusy();
    removeBtn.setAttribute("aria-label", `Remove session ${family.id}`);
    row.appendChild(removeBtn);
  }
  return row;
}

export function buildSessionsSection(account, dashboard, api, onLoginSession) {
  const families = Array.isArray(account.sessionFamilies) ? account.sessionFamilies : [];
  const count = Number(account.sessionFamilyCount || families.length);
  const canAdd = Boolean(account.roster) && count < MAX_SESSION_FAMILIES;
  if (!families.length && !canAdd) {
    return null;
  }

  const sec = el("section", "drawer-section sessions-section");
  const head = el("div", "sessions-head");
  head.appendChild(
    el("h3", "section-label", count > 0 ? `Session families (${count})` : "Session families"),
  );
  const multi = multiActiveBadge(account);
  if (multi) {
    const pill = head.appendChild(el("span", "badge multi-active", multi.text));
    pill.title = multi.title;
  }
  sec.appendChild(head);

  if (multi) {
    sec.appendChild(el("p", "say warn", `${multi.title}.`));
  }

  if (families.length) {
    const list = el("ul", "session-family-list");
    for (const family of families) {
      list.appendChild(buildFamilyRow(account, family, api));
    }
    sec.appendChild(list);
  } else {
    sec.appendChild(
      el("p", "muted subpanel-copy", "No active or parked session families recorded yet."),
    );
  }

  if (canAdd) {
    const actions = el("div", "action-grid");
    const addBtn = el("button", "btn secondary sm icon-inline");
    addBtn.type = "button";
    addBtn.disabled = Boolean(dashboard.banner) || api.isBusy();
    addBtn.appendChild(icon("plus", { size: 14 }));
    addBtn.appendChild(el("span", null, "Add session login"));
    addBtn.title =
      "Create an independent session login so multiple lanes can use this account together";
    addBtn.addEventListener("click", () =>
      api.startSessionLogin(account.email, (session) => onLoginSession(account.email, session)),
    );
    actions.appendChild(addBtn);
    sec.appendChild(actions);
  }

  return sec;
}
