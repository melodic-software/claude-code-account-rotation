import { actionButton, el, labeled } from "./dom.js";
import { roleWhere } from "./domain.js";
import { buildAccountRosterFields } from "./drawer-forms.js";
import {
  changedApiCreditResetDay,
  changedCiTokenDate,
  ciSecretBody,
  removedCiRoles,
  repairOffers,
  repairSecrets,
  toastResult,
} from "./roles.js";

function buildCiRolesCheckboxes(form, ciRoles) {
  const ciKeep = [];
  if (!ciRoles.length) {
    return ciKeep;
  }
  const places = [...new Set(ciRoles.map(roleWhere))];
  const roleBox = form.appendChild(el("div", "fields role-list"));
  roleBox.appendChild(
    el(
      "span",
      "group-label",
      places.length === 1 ? `Backs these roles in ${places[0]}` : "Backs these roles",
    ),
  );
  for (const role of ciRoles) {
    const box = el("input");
    box.type = "checkbox";
    box.checked = true;
    const roleName = role.prefix ? role.name.toLowerCase() : role.name;
    labeled(roleBox, places.length === 1 ? roleName : `${roleName} in ${roleWhere(role)}`, box);
    ciKeep.push(box);
  }
  return ciKeep;
}

export function buildEditForm(account, dashboard, api, onSaved, onDirty) {
  const form = el("form", "roster-form edit-form");
  let dirty = false;
  /** @type {any} */
  let dirtyBadge = null;
  /** @type {any} */
  let resetBtn = null;

  function setDirty(nextDirty) {
    dirty = Boolean(nextDirty);
    if (dirtyBadge) {
      dirtyBadge.hidden = !dirty;
    }
    if (resetBtn) {
      resetBtn.disabled = !dirty;
    }
    onDirty?.(dirty);
  }

  const markDirty = () => setDirty(true);
  form.addEventListener("input", markDirty);
  form.addEventListener("change", markDirty);

  const fields = buildAccountRosterFields({
    container: form,
    entry: account.roster,
    currentEmail: account.email,
    accounts: dashboard?.accounts || [],
    api,
  });

  const NOTES_TEXTAREA_ROWS = 3;
  const subscriptionStatus = el("select");
  for (const [value, label] of [
    ["active", "Active"],
    ["on_hold", "On hold"],
    ["canceled", "Canceled"],
  ]) {
    const opt = el("option", null, label);
    opt.value = value;
    subscriptionStatus.appendChild(opt);
  }
  subscriptionStatus.value = account.roster?.subscriptionStatus || "active";
  labeled(form, "Subscription status", subscriptionStatus);

  const notes = el("textarea");
  notes.rows = NOTES_TEXTAREA_ROWS;
  notes.value = account.roster?.notes || "";
  notes.placeholder = "Warnings and notes belong here";
  labeled(form, "Notes", notes);

  const ciToken = el("input");
  ciToken.type = "date";
  ciToken.value = account.roster?.ciTokenGeneratedOn || "";
  labeled(form, "CI token generated on", ciToken);

  const resetDay = el("input");
  resetDay.type = "number";
  resetDay.inputMode = "numeric";
  resetDay.min = "1";
  resetDay.max = "31";
  resetDay.step = "1";
  resetDay.placeholder = "Billing day of month (1-31)";
  resetDay.value = account.roster?.apiCreditResetDay
    ? String(account.roster.apiCreditResetDay)
    : "";
  const resetDayRow = labeled(form, "API credit reset day", resetDay);
  const resetDayError = el("span", "field-error");
  resetDayError.id = "edit-reset-day-error";
  resetDayError.setAttribute("role", "alert");
  resetDayError.hidden = true;
  resetDayRow.appendChild(resetDayError);
  resetDay.addEventListener("input", () => {
    resetDayError.hidden = true;
    resetDayError.textContent = "";
    resetDay.removeAttribute("aria-invalid");
    resetDay.removeAttribute("aria-describedby");
  });

  const ciRoles = account.roster?.ciRoles || [];
  const ciKeep = buildCiRolesCheckboxes(form, ciRoles);

  const repair = el("details", "repair");
  repair.dataset.disclosureKey = "drawer-repair-role";
  repair.appendChild(el("summary", null, "Repair a role record"));
  repair.appendChild(
    el(
      "p",
      "muted",
      "Tick each unclaimed role this account backs, or name a secret below, then save.",
    ),
  );
  const offered = el("div", "fields");
  let offerBoxes = [];
  repair.appendChild(offered);
  repair.addEventListener("toggle", () => {
    if (!repair.open) {
      return;
    }
    const kept = offerBoxes
      .filter((offer) => offer.box.checked)
      .map((offer) => `${offer.secret.name}@${offer.secret.organization}`);
    offered.replaceChildren();
    const offers = repairOffers(api.getLastRoleCheck(), dashboard.accounts);
    if (!offers.length) {
      offered.appendChild(
        el(
          "p",
          "muted",
          api.getLastRoleCheck()
            ? "The last role check found no unclaimed token."
            : "Run Check roles in Assign roles to list unclaimed roles here.",
        ),
      );
    }
    offerBoxes = offers.map((offer) => {
      const box = el("input");
      box.type = "checkbox";
      box.checked = kept.includes(`${offer.secret.name}@${offer.secret.organization}`);
      labeled(offered, offer.label, box);
      return { box, secret: offer.secret };
    });
  });

  const ciSecretName = el("input", "mono");
  ciSecretName.type = "text";
  ciSecretName.placeholder = "CLAUDE_CODE_OAUTH_TOKEN";
  labeled(repair, "CI secret name", ciSecretName);
  const ciSecretWhere = el("input");
  ciSecretWhere.type = "text";
  ciSecretWhere.placeholder = "owner/repository, or an organization";
  labeled(repair, "CI secret in", ciSecretWhere);
  form.appendChild(repair);

  const actions = form.appendChild(el("div", "form-actions"));
  const save = el("button", "btn primary sm", "Save changes");
  save.type = "submit";
  actions.appendChild(save);

  resetBtn = actionButton("Reset", "btn quiet sm", () => {
    fields.reset();
    subscriptionStatus.value = account.roster?.subscriptionStatus || "active";
    notes.value = account.roster?.notes || "";
    ciToken.value = account.roster?.ciTokenGeneratedOn || "";
    resetDay.value = account.roster?.apiCreditResetDay
      ? String(account.roster.apiCreditResetDay)
      : "";
    resetDayError.hidden = true;
    resetDayError.textContent = "";
    resetDay.removeAttribute("aria-invalid");
    resetDay.removeAttribute("aria-describedby");
    for (const box of ciKeep) {
      box.checked = true;
    }
    for (const offer of offerBoxes) {
      offer.box.checked = false;
    }
    ciSecretName.value = "";
    ciSecretWhere.value = "";
    setDirty(false);
  });
  resetBtn.disabled = true;
  actions.appendChild(resetBtn);

  dirtyBadge = el("span", "badge warn", "Unsaved changes");
  dirtyBadge.hidden = true;
  actions.appendChild(dirtyBadge);

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const body = fields.read();
    body.subscriptionStatus = subscriptionStatus.value || "active";
    body.notes = notes.value.trim() || null;
    const date = changedCiTokenDate(account.roster, ciToken.value);
    if (date !== undefined) {
      body.ciTokenGeneratedOn = date;
    }
    const dayChange = changedApiCreditResetDay(account.roster, resetDay.value);
    if ("error" in dayChange) {
      resetDayError.textContent = dayChange.error;
      resetDayError.hidden = false;
      resetDay.setAttribute("aria-invalid", "true");
      resetDay.setAttribute("aria-describedby", resetDayError.id);
      resetDay.focus();
      api.showToast(dayChange.error, "error");
      return;
    }
    if (dayChange.changed) {
      body.apiCreditResetDay = dayChange.value;
    }
    const removed = removedCiRoles(
      ciRoles,
      ciKeep.map((box) => box.checked),
    );
    if (removed) {
      body.removeCiRoles = removed;
    }
    const ticked = offerBoxes.filter((offer) => offer.box.checked).map((offer) => offer.secret);
    const secrets = repairSecrets(ticked, ciSecretBody(ciSecretName.value, ciSecretWhere.value));
    if (secrets) {
      body.ciTokenSecrets = secrets;
    }
    save.disabled = true;
    save.setAttribute("aria-busy", "true");
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    save.replaceChildren(spin, el("span", null, "Saving..."));
    try {
      await api.mutate(
        `/api/accounts/${encodeURIComponent(account.email)}`,
        "PATCH",
        body,
        (res) => {
          toastResult(api, res, `${account.email} updated`);
          if (res.ok) {
            setDirty(false);
            onSaved?.();
          }
        },
      );
    } finally {
      save.disabled = false;
      save.removeAttribute("aria-busy");
      save.replaceChildren(document.createTextNode("Save changes"));
    }
  });

  return form;
}
