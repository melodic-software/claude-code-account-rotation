import { actionButton, confirmAction, el, labeled } from "../dom.js";
import { killSwitchRows, refused, roleCheckLines, roleTitle, toggleKillSwitch } from "../roles.js";

const SERVICE_UNREACHABLE_MSG =
  "Could not reach the local service. Ensure Account rotation is running and try again.";

function killSwitchLabel(name) {
  const stripped = String(name || "").replace(/_(?:DISABLED|ENABLED)$/i, "");
  return (stripped || String(name || ""))
    .toLowerCase()
    .split("_")
    .filter(Boolean)
    .map((part, idx) =>
      part === "api" || part === "pr" || part === "ci"
        ? part.toUpperCase()
        : idx === 0
          ? part.charAt(0).toUpperCase() + part.slice(1)
          : part,
    )
    .join(" ");
}

function killSwitchActionKey(row) {
  return `kill-switch:${row.owner || "org"}:${row.name || "var"}`;
}

function setButtonBusy(btn, busy, label) {
  btn.disabled = busy;
  if (busy) {
    btn.setAttribute("aria-busy", "true");
    btn.replaceChildren();
    const spin = el("span", "spinner");
    spin.setAttribute("aria-hidden", "true");
    btn.appendChild(spin);
    btn.appendChild(el("span", null, label));
  } else {
    btn.removeAttribute("aria-busy");
    btn.textContent = label;
  }
}

async function handleKillSwitchToggle(row, toggleBtn, api, onRerender) {
  const actionKey = killSwitchActionKey(row);
  const isPause = row.toggle.verb === "Pause" || row.toggle.label.startsWith("Pause");
  const ask = api.confirm || confirmAction;
  const runToggle = async () => {
    setButtonBusy(toggleBtn, true, row.toggle.label);
    try {
      const res = await toggleKillSwitch(
        row.toggle,
        (question) =>
          ask({
            title: `${row.toggle.label}?`,
            body: question,
            confirmLabel: row.toggle.label,
            tone: isPause ? "danger" : "primary",
          }),
        (path, method, body) => api.send(path, method, body),
      );
      if (!res) {
        return;
      }
      if (!res.ok) {
        api.showToast(refused(res.body), "error");
        return;
      }
      api.updateKillSwitch?.(res.body);
      onRerender();
    } catch {
      api.showToast(SERVICE_UNREACHABLE_MSG, "error");
    } finally {
      setButtonBusy(toggleBtn, false, row.toggle.label);
    }
  };
  if (typeof api.runAction === "function") {
    await api.runAction(actionKey, runToggle);
    return;
  }
  await runToggle();
}

function buildKillSwitchToggleButton(row, scopeLabel, api, onRerender) {
  const isPause = row.toggle.verb === "Pause" || row.toggle.label.startsWith("Pause");
  const actionKey = killSwitchActionKey(row);
  const toggleBtn = actionButton(
    row.toggle.label,
    isPause ? "btn secondary sm" : "btn primary sm",
    () => {
      if (!toggleBtn.disabled) {
        void handleKillSwitchToggle(row, toggleBtn, api, onRerender);
      }
    },
  );
  toggleBtn.dataset.actionKey = actionKey;
  toggleBtn.setAttribute(
    "aria-label",
    row.owner ? `${row.toggle.label} in ${scopeLabel}` : row.toggle.label,
  );
  if (api?.isActionInFlight?.(actionKey)) {
    setButtonBusy(toggleBtn, true, row.toggle.label);
  }
  return toggleBtn;
}

function buildKillSwitchMeta(row, scopeLabel) {
  const meta = el("div", "ks-row-meta");
  if (row.owner) {
    meta.appendChild(el("span", "muted", scopeLabel));
  }
  const badgeTone = row.kind === "crit" ? "error" : row.kind === "warn" ? "overlap" : "peer-pull";
  const statusBadge = el("span", `badge ${badgeTone}`, row.statusText || row.state || "OK");
  if (row.statusDetail) {
    statusBadge.title = row.statusDetail;
  }
  meta.appendChild(statusBadge);
  if (!row.writable) {
    meta.appendChild(el("span", "badge", "Read-only"));
  }
  return meta;
}

function buildKillSwitchItem(row, api, onRerender) {
  const item = el("li", `ks-row ${row.kind === "ok" ? "" : `ks-${row.kind}`}`.trim());
  const info = el("div", "ks-row-info");
  const titleLine = el("div", "ks-row-title");
  titleLine.appendChild(el("span", "ks-label", row.label || killSwitchLabel(row.name || row.text)));
  if (row.name) {
    const code = el("code", "ks-var", row.name);
    if (row.statusDetail) {
      code.title = row.statusDetail;
    }
    titleLine.appendChild(code);
  }
  info.appendChild(titleLine);

  const scopeLabel = row.scope === "repository" ? row.owner : `org ${row.owner}`;
  info.appendChild(buildKillSwitchMeta(row, scopeLabel));
  if ((row.error || row.kind === "crit") && row.statusDetail) {
    info.appendChild(el("p", "say crit ks-error-detail", row.statusDetail));
  }
  item.appendChild(info);

  if (row.toggle) {
    item.appendChild(buildKillSwitchToggleButton(row, scopeLabel, api, onRerender));
  }
  return item;
}

export function buildKillSwitchesCard(options) {
  const { lastCheck, checkOrg, api, onRerender, onClose } = options;
  const card = el("section", "surface-card ks-panel");
  const head = el("div", "card-head-row");
  const titles = el("div", "card-head");
  titles.appendChild(el("h2", "card-title", "Kill switches"));
  titles.appendChild(
    el(
      "p",
      "muted",
      "Pause or resume GitHub organization automation variables without editing workflow files.",
    ),
  );
  head.appendChild(titles);

  const actions = el("div", "header-actions");
  const refreshLabel = lastCheck?.killSwitches?.length ? "Refresh" : "Load kill switches";
  const refreshBtn = actionButton(refreshLabel, "btn secondary sm", async () => {
    setButtonBusy(refreshBtn, true, refreshLabel);
    try {
      const res = await api.checkRoles(checkOrg);
      if (!res.ok) {
        api.showToast(refused(res.body), "error");
      }
      onRerender();
    } catch {
      api.showToast(SERVICE_UNREACHABLE_MSG, "error");
    } finally {
      setButtonBusy(refreshBtn, false, refreshLabel);
    }
  });
  actions.appendChild(refreshBtn);
  actions.appendChild(actionButton("Hide", "btn quiet sm", onClose));
  head.appendChild(actions);
  card.appendChild(head);

  const rows = lastCheck ? killSwitchRows(lastCheck) : [];
  if (!rows.length) {
    card.appendChild(
      el(
        "p",
        "muted",
        "No kill switches loaded yet. Use Load kill switches to read organization variables from GitHub.",
      ),
    );
    return card;
  }

  const writable = rows.filter((row) => row.writable);
  const readOnly = rows.filter((row) => !row.writable);
  if (writable.length) {
    const list = el("ul", "ks-list");
    list.dataset.scrollKey = "assign-ks-list";
    for (const ks of writable) {
      list.appendChild(buildKillSwitchItem(ks, api, onRerender));
    }
    card.appendChild(list);
  }
  if (readOnly.length) {
    const details = el("details", "ks-readonly-details");
    details.dataset.disclosureKey = "ks-readonly";
    details.appendChild(el("summary", null, `Read-only repository overrides (${readOnly.length})`));
    const roList = el("ul", "ks-list");
    roList.dataset.scrollKey = "assign-ks-readonly-list";
    for (const ks of readOnly) {
      roList.appendChild(buildKillSwitchItem(ks, api, onRerender));
    }
    details.appendChild(roList);
    card.appendChild(details);
  }
  return card;
}

function buildRoleCheckRow(line) {
  const li = el("li", `role-check-row ${line.kind === "ok" ? "" : `check-${line.kind}`}`.trim());
  if (!line.roleName) {
    const span = li.appendChild(el("span", `check-text say ${line.kind}`, line.text));
    if (line.title) {
      span.title = line.title;
    }
    return li;
  }
  const main = el("div", "role-check-main");
  const titleEl = el("span", "role-check-name", roleTitle(line.roleName));
  if (line.title) {
    titleEl.title = line.title;
  }
  main.appendChild(titleEl);
  main.appendChild(el("span", "muted", `org ${line.organization}`));
  main.appendChild(el("span", "badge", line.halves));
  li.appendChild(main);

  const meta = el("div", "role-check-meta");
  meta.appendChild(el("span", "role-check-holder", line.holder));
  const badgeTone = line.kind === "crit" ? "error" : line.kind === "warn" ? "overlap" : "peer-pull";
  meta.appendChild(el("span", `badge ${badgeTone}`, line.verdictSummary));
  li.appendChild(meta);
  return li;
}

export function buildRoleCheckCard(options) {
  const { api, checkOrg, checkStatus, onOrgChange, onStatusChange, onRerender } = options;
  const card = el("section", "surface-card role-check-card");
  const head = el("div", "card-head");
  head.appendChild(el("h2", "card-title", "Check GitHub role secrets"));
  head.appendChild(
    el(
      "p",
      "muted",
      "Verify GitHub organization secrets match the recorded holders on this machine.",
    ),
  );
  card.appendChild(head);

  const form = el("form", "inline-form");
  const orgInput = el("input");
  orgInput.type = "text";
  orgInput.setAttribute("data-focus-key", "assign-org");
  orgInput.autocomplete = "off";
  orgInput.placeholder = "octo-org (optional)";
  orgInput.value = checkOrg;
  orgInput.addEventListener("input", () => onOrgChange(orgInput.value));
  labeled(form, "Organization", orgInput);

  const runBtn = el("button", "btn secondary sm", "Check roles");
  runBtn.type = "submit";
  form.appendChild(runBtn);
  card.appendChild(form);

  const status = el("p", "muted panel-status", checkStatus);
  status.setAttribute("role", "status");
  status.setAttribute("aria-live", "polite");
  card.appendChild(status);

  const resultsList = el("ul", "check-results");
  resultsList.dataset.scrollKey = "assign-check-results";
  const last = api.getLastRoleCheck();
  if (last) {
    for (const line of roleCheckLines(last)) {
      resultsList.appendChild(buildRoleCheckRow(line));
    }
  }
  card.appendChild(resultsList);

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    runBtn.disabled = true;
    runBtn.setAttribute("aria-busy", "true");
    const reading = "Reading GitHub secrets...";
    onStatusChange(reading);
    status.textContent = reading;
    try {
      const result = await api.checkRoles(orgInput.value);
      if (!result.ok) {
        const err = refused(result.body);
        onStatusChange(err);
        status.textContent = err;
        return;
      }
      const lines = roleCheckLines(result.body);
      const doneMsg = lines.length
        ? `Checked ${new Date(result.body.checkedAt).toLocaleString()}`
        : "No role secrets found.";
      onStatusChange(doneMsg);
      onRerender();
    } catch {
      onStatusChange(SERVICE_UNREACHABLE_MSG);
      status.textContent = SERVICE_UNREACHABLE_MSG;
    } finally {
      runBtn.disabled = false;
      runBtn.removeAttribute("aria-busy");
    }
  });

  return card;
}
