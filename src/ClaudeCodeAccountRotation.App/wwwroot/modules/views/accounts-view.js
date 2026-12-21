import { actionButton, confirmAction, el } from "../dom.js";
import {
  historyEntryParts,
  oldCredentialLine,
  oldCredentialQuestion,
  pluralize,
} from "../domain.js";
import { icon } from "../icons.js";
import {
  buildActiveFilterPills,
  buildArrangedItems,
  buildFiltersFlyout,
  buildMachineFilterControl,
} from "../ledger-filters.js";
import { renderLedgerGrid } from "../ledger-grid.js";
import { filterCounts, refused } from "../roles.js";

function oldCredentialReadLine(entries) {
  if (!Array.isArray(entries)) {
    const suffix = typeof entries?.failed === "number" ? ` (HTTP ${entries.failed})` : "";
    return `Could not read the old credentials${suffix}`;
  }
  return entries.length ? null : "No old credentials are kept.";
}

export function createAccountsView() {
  let oldCreds = null;
  let oldCredsLoaded = false;
  let historyState = null;
  let historyLoaded = false;

  function render(ctx) {
    const {
      dashboard,
      sides,
      state,
      api,
      onStateChange,
      onInspect,
      onAddAccount,
      onRerender,
      filterFlyoutOpen,
    } = ctx;
    const accounts = dashboard.accounts || [];
    const at = new Date(dashboard.capturedAt).getTime();
    const counts = filterCounts(accounts, at, dashboard);

    const root = el("div", "view-accounts");

    const header = el("div", "view-header");
    const titles = el("div", "view-titles");
    titles.appendChild(el("h1", "view-title", "Accounts"));
    titles.appendChild(
      el(
        "p",
        "view-subtitle",
        `${pluralize(accounts.length, "account")} total. Select any row to inspect details, edit roster settings, or manage credentials.`,
      ),
    );
    header.appendChild(titles);

    const actions = el("div", "header-actions");
    const addBtn = el("button", "btn primary sm");
    addBtn.type = "button";
    addBtn.appendChild(icon("plus", { size: 14 }));
    addBtn.appendChild(el("span", null, "Add an account"));
    addBtn.addEventListener("click", onAddAccount);
    actions.appendChild(addBtn);
    header.appendChild(actions);
    root.appendChild(header);

    const toolbar = el("div", "view-toolbar");
    const searchWrap = el("label", "search-box");
    searchWrap.appendChild(icon("search", { size: 15, className: "search-icon" }));
    const search = el("input");
    search.type = "search";
    search.dataset.focusKey = "accounts-search";
    search.setAttribute("data-focus-key", "accounts-search");
    search.placeholder = "Search accounts, emails, or notes (/)";
    search.setAttribute("aria-label", "Search accounts directory");
    search.value = state.search || "";
    search.addEventListener("input", () => onStateChange({ search: search.value, page: 1 }));
    searchWrap.appendChild(search);
    toolbar.appendChild(searchWrap);

    const controls = el("div", "toolbar-controls");
    const chips = el("div", "chip-group");
    for (const [val, label] of [
      ["all", "All"],
      ["usable", "Usable"],
      ["attention", "Needs attention"],
      ["spent", "Spent"],
      ["paused", "Paused"],
    ]) {
      const active = state.statusFilter === val;
      const btn = actionButton(
        `${label} (${counts[val] ?? 0})`,
        `filter-chip${active ? " active" : ""}`,
        () => onStateChange({ statusFilter: val, page: 1 }),
      );
      btn.setAttribute("aria-pressed", String(active));
      chips.appendChild(btn);
    }
    controls.appendChild(chips);
    controls.appendChild(
      buildFiltersFlyout({
        dashboard,
        state,
        onStateChange,
        filterFlyoutOpen,
        counts,
        includeRailToggle: false,
      }),
    );
    toolbar.appendChild(controls);
    root.appendChild(toolbar);

    const machineRow = el("div", "accounts-filter-row");
    machineRow.setAttribute("role", "group");
    machineRow.setAttribute("aria-label", "Machine and readiness filter");
    machineRow.appendChild(buildMachineFilterControl(dashboard, state, onStateChange));
    root.appendChild(machineRow);

    const activePills = buildActiveFilterPills(state, onStateChange, dashboard);
    if (activePills) {
      root.appendChild(activePills);
    }

    const items = buildArrangedItems(accounts, state, at, dashboard);
    root.appendChild(
      renderLedgerGrid({
        items,
        dashboard,
        sides,
        state,
        api,
        onStateChange,
        onInspect,
        onAddAccount,
      }),
    );

    const housekeeping = el("div", "housekeeping-grid");
    housekeeping.appendChild(buildOldCredentialsCard(api, onRerender));
    housekeeping.appendChild(buildHistoryCard(api, onRerender));
    root.appendChild(housekeeping);

    return root;
  }

  function buildOldCredentialsCard(api, onRerender) {
    const card = el("section", "surface-card");
    const head = el("div", "card-head-row");
    head.appendChild(el("h2", "card-title", "Old credentials cleanup"));
    const loadBtn = actionButton(
      oldCredsLoaded ? "Reload" : "Scan files",
      "btn secondary sm",
      async () => {
        loadBtn.disabled = true;
        oldCreds = await api.fetchOldCredentials();
        oldCredsLoaded = true;
        loadBtn.disabled = false;
        onRerender();
      },
    );
    head.appendChild(loadBtn);
    card.appendChild(head);

    if (!oldCredsLoaded) {
      card.appendChild(
        el(
          "p",
          "muted",
          "Inspect quarantined, superseded, or stale recovery credential files kept on disk.",
        ),
      );
      return card;
    }

    const list = el("ul", "cleanup-list");
    const readMsg = oldCredentialReadLine(oldCreds);
    if (readMsg) {
      list.appendChild(el("li", "muted", readMsg));
    }
    const entries = Array.isArray(oldCreds) ? oldCreds : [];
    for (const entry of entries) {
      const li = el("li", "cleanup-row");
      const label = el("label", "check-row");
      const box = el("input");
      box.type = "checkbox";
      box.value = entry.path;
      box.dataset.area = entry.area;
      label.appendChild(box);
      const textWrap = el("span");
      const fullLine = oldCredentialLine(entry);
      const pathEnd = entry.path.length;
      if (fullLine.startsWith(entry.path)) {
        textWrap.appendChild(el("span", "mono", entry.path));
        textWrap.appendChild(document.createTextNode(fullLine.slice(pathEnd)));
      } else {
        textWrap.textContent = fullLine;
      }
      label.appendChild(textWrap);
      li.appendChild(label);
      list.appendChild(li);
    }
    card.appendChild(list);

    if (entries.length) {
      const delBtn = actionButton("Delete selected", "btn danger sm", async () => {
        const chosen = Array.from(list.querySelectorAll("input:checked")).map((box) => ({
          path: box.value,
          area: box.dataset.area,
        }));
        const paths = chosen.map((entry) => entry.path);
        if (!paths.length) {
          api.showToast("Select the files to delete first.", "error");
          return;
        }
        const ask = api.confirm || confirmAction;
        const ok = await ask({
          title: `Delete ${pluralize(chosen.length, "old credential file")}?`,
          body: oldCredentialQuestion(chosen),
          confirmLabel: "Delete files",
          tone: "danger",
        });
        if (!ok) {
          return;
        }
        delBtn.disabled = true;
        await api.mutate("/api/old-credentials/delete", "POST", { paths, confirm: true }, (res) => {
          if (!res.ok) {
            api.showToast(refused(res.body), "error");
            return;
          }
          const kept = res.body.refused.length;
          const keptPart = kept ? `; ${kept} could not be deleted` : "";
          api.showToast(`Deleted ${res.body.deleted.length}${keptPart}.`, kept ? "error" : "ok");
        });
        oldCreds = await api.fetchOldCredentials();
        delBtn.disabled = false;
        onRerender();
      });
      card.appendChild(delBtn);
    }
    return card;
  }

  function buildHistoryCard(api, onRerender) {
    const card = el("section", "surface-card");
    const head = el("div", "card-head-row");
    head.appendChild(el("h2", "card-title", "Role activity log (last 30 days)"));
    const loadBtn = actionButton(
      historyLoaded ? "Reload" : "Load history",
      "btn secondary sm",
      async () => {
        loadBtn.disabled = true;
        historyState = await api.fetchLaneHistory();
        historyLoaded = true;
        loadBtn.disabled = false;
        onRerender();
      },
    );
    head.appendChild(loadBtn);
    card.appendChild(head);

    if (!historyLoaded) {
      card.appendChild(
        el("p", "muted", "View CI token and API key role changes from the last 30 days."),
      );
      return card;
    }

    const list = el("ul", "history-list");
    if (!historyState?.ok) {
      const suffix = historyState?.status ? ` (HTTP ${historyState.status})` : "";
      list.appendChild(el("li", null, `Could not read the history${suffix}`));
    } else if (historyState.entries?.length) {
      for (const entry of historyState.entries.slice().reverse()) {
        const parts = historyEntryParts(entry);
        const li = el("li");
        li.appendChild(el("span", "mono", parts.stamp));
        li.appendChild(document.createTextNode(" \u00b7 "));
        li.appendChild(el("span", "mono", parts.secretName));
        li.appendChild(
          document.createTextNode(
            ` in ${parts.where} ${parts.half}: ${parts.moved} (${parts.via})`,
          ),
        );
        list.appendChild(li);
      }
    } else {
      list.appendChild(el("li", "muted", "No role changes in the last 30 days."));
    }
    card.appendChild(list);
    return card;
  }

  return { render };
}
