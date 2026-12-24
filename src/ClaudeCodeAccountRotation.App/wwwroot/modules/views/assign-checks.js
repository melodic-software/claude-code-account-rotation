import { actionButton, confirmAction, el, labeled } from "../dom.js";
import { killSwitchRows, refused, roleCheckLines, roleTitle, toggleKillSwitch } from "../roles.js";

function killSwitchLabel(name) {
  return String(name || "")
    .toLowerCase()
    .split("_")
    .map((part, idx) =>
      part === "api" || part === "pr"
        ? part.toUpperCase()
        : idx === 0
          ? part.charAt(0).toUpperCase() + part.slice(1)
          : part,
    )
    .join(" ");
}

async function handleKillSwitchToggle(row, toggleBtn, api, onRerender) {
  toggleBtn.disabled = true;
  try {
    const ask = api.confirm || confirmAction;
    const res = await toggleKillSwitch(
      row.toggle,
      (question) =>
        ask({
          title: `${row.toggle.label} ${row.toggle.body.name}?`,
          body: question,
          confirmLabel: row.toggle.label,
          tone: row.toggle.label === "Stop" ? "danger" : "primary",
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
  } catch (error) {
    api.showToast(`Request failed: ${error}`, "error");
  } finally {
    toggleBtn.disabled = false;
  }
}

function buildKillSwitchItem(row, api, onRerender) {
  const item = el("li", `ks-row ${row.kind === "ok" ? "" : `ks-${row.kind}`}`.trim());
  const info = el("div", "ks-row-info");
  const titleLine = el("div", "ks-row-title");
  titleLine.appendChild(el("span", "ks-label", killSwitchLabel(row.name || row.text)));
  if (row.name) {
    titleLine.appendChild(el("code", "ks-var", row.name));
  }
  info.appendChild(titleLine);

  const meta = el("div", "ks-row-meta");
  const scopeLabel = row.scope === "repository" ? row.owner : `org ${row.owner}`;
  if (row.owner) {
    meta.appendChild(el("span", "muted", scopeLabel));
  }
  const badgeTone = row.kind === "crit" ? "error" : row.kind === "warn" ? "overlap" : "peer-pull";
  meta.appendChild(el("span", `badge ${badgeTone}`, row.statusText || row.state || "ok"));
  if (!row.writable) {
    meta.appendChild(el("span", "badge", "Read-only"));
  }
  info.appendChild(meta);
  item.appendChild(info);

  if (row.toggle) {
    const toggleBtn = actionButton(
      row.toggle.label,
      row.toggle.label === "Stop" ? "btn secondary sm" : "btn primary sm",
      () => handleKillSwitchToggle(row, toggleBtn, api, onRerender),
    );
    item.appendChild(toggleBtn);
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
  const refreshBtn = actionButton(
    lastCheck?.killSwitches?.length ? "Refresh" : "Load kill switches",
    "btn secondary sm",
    async () => {
      refreshBtn.disabled = true;
      try {
        const res = await api.checkRoles(checkOrg);
        if (!res.ok) {
          api.showToast(refused(res.body), "error");
        }
        onRerender();
      } catch (error) {
        api.showToast(`Request failed: ${error}`, "error");
      } finally {
        refreshBtn.disabled = false;
      }
    },
  );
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
        "No kill switches loaded yet. Click Load kill switches above to read organization variables from GitHub.",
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
    } catch (error) {
      const failMsg = `Request failed: ${error}`;
      onStatusChange(failMsg);
      status.textContent = failMsg;
    } finally {
      runBtn.disabled = false;
    }
  });

  return card;
}
