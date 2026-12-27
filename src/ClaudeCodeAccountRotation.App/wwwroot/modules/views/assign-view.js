import { actionButton, appendFilterChips, checkLimitStops, el } from "../dom.js";
import { pluralize } from "../domain.js";
import {
  applyState,
  assignGroups,
  assignRows,
  assignTargets,
  batchBody,
  catalogNotice,
  changeSummary,
  jobRowView,
  jobSummary,
  keyAccounts,
  liveHoldersMap,
  refused,
  roleKey,
  SEND_CHOICES,
  seededChoices,
  seedValue,
  smartFillAssignments,
} from "../roles.js";
import { previewAndSmartRotateCi } from "../ui/usage-alerts.js";
import { buildKillSwitchesCard, buildRoleCheckCard } from "./assign-checks.js";
import {
  accountChoices,
  accountDisplayName,
  bindPersistedCostGate,
  buildAssignHeader,
  buildAssignRow,
  buildCatalogNoticeCard,
  buildCiAttributionCard,
  collectAssignLimitSources,
  createSelect,
  describeAssignRowNote,
  FILTER_CHIPS,
  matchesAssignFilter,
  restoreMap,
  runBusyRequest,
  syncApplyButton,
} from "./assign-parts.js";

const ASSIGN_SEARCH_DEBOUNCE_MS = 120;

export function createAssignView() {
  const choicesByKey = new Map();
  const sendsByKey = new Map();
  const costAnswersByEmail = new Map();
  let results = {};
  let said = "";
  /** @type {any} */
  let seeded = null;
  let seededSend = "both";
  let running = false;
  let filterMode = "all";
  let searchQuery = "";
  /** @type {ReturnType<typeof setTimeout> | null} */
  let searchTimer = null;
  let checkOrg = "";
  let checkStatus = "";
  let killSwitchesOpen = false;

  function choicesFor(roles) {
    return roles.map((role) => choicesByKey.get(roleKey(role.item)) || null);
  }

  function sendsFor(roles) {
    return roles.map(
      (role) => sendsByKey.get(roleKey(role.item)) || (role.keyed ? "both" : "token"),
    );
  }

  function storeEdits(roles, nextChoices, nextSends) {
    roles.forEach((role, index) => {
      const key = roleKey(role.item);
      const picked = nextChoices[index] || null;
      if (picked) {
        choicesByKey.set(key, picked);
      } else {
        choicesByKey.delete(key);
      }
      sendsByKey.set(key, nextSends[index]);
    });
  }

  function pruneEdits(roles) {
    const active = new Set(roles.map((role) => roleKey(role.item)));
    for (const map of [choicesByKey, sendsByKey]) {
      for (const key of map.keys()) {
        if (!active.has(key)) {
          map.delete(key);
        }
      }
    }
  }

  function buildToolbar(options) {
    const { accounts, roles, liveHolders, moveChoices, state, onRerender } = options;
    const bar = el("div", "assign-toolbar surface-card");
    const fillGroup = el("div", "assign-fill-group");
    fillGroup.appendChild(el("span", "assign-fill-label", "Fill every row with"));
    const seed = createSelect(moveChoices, "Account for every row");
    seed.setAttribute("data-focus-key", "assign-seed-account");
    seed.value = seedValue(accounts, seeded, liveHolders, state?.assignGuard);
    seed.addEventListener("change", () => {
      seeded = seed.value;
    });
    fillGroup.appendChild(seed);

    const seedSend = createSelect(SEND_CHOICES, "Send for every row");
    seedSend.setAttribute("data-focus-key", "assign-seed-send");
    seedSend.value = seededSend;
    seedSend.addEventListener("change", () => {
      seededSend = seedSend.value;
    });
    fillGroup.appendChild(seedSend);

    fillGroup.appendChild(
      actionButton("Fill rows", "btn secondary sm", () => {
        results = {};
        const nextChoices = seededChoices(roles, seed.value, seedSend.value, choicesFor(roles));
        storeEdits(
          roles,
          nextChoices,
          roles.map(() => seedSend.value),
        );
        onRerender();
      }),
    );
    const clearBtn = actionButton("Clear edits", "btn quiet sm", () => {
      choicesByKey.clear();
      sendsByKey.clear();
      costAnswersByEmail.clear();
      results = {};
      said = "";
      onRerender();
    });
    const syncClearBtn = () => {
      const noEdits = choicesByKey.size === 0 && sendsByKey.size === 0;
      clearBtn.disabled = noEdits;
      clearBtn.toggleAttribute("data-base-disabled", noEdits);
      clearBtn.title = noEdits ? "No unsaved edits" : "Clear all unsaved role edits";
    };
    syncClearBtn();
    fillGroup.appendChild(clearBtn);
    bar.appendChild(fillGroup);

    const filterBar = el("div", "assign-filters");
    const searchInput = el("input", "assign-search");
    searchInput.type = "search";
    searchInput.setAttribute("data-focus-key", "assign-search");
    searchInput.placeholder = "Filter roles or holders";
    searchInput.setAttribute("aria-label", "Filter roles");
    searchInput.value = searchQuery;
    searchInput.addEventListener("input", () => {
      searchQuery = searchInput.value;
      clearTimeout(searchTimer ?? undefined);
      searchTimer = setTimeout(() => {
        if (typeof document === "undefined") {
          return;
        }
        onRerender();
      }, ASSIGN_SEARCH_DEBOUNCE_MS);
    });
    filterBar.appendChild(searchInput);

    appendFilterChips(filterBar, FILTER_CHIPS, filterMode, (value) => {
      filterMode = value;
      onRerender();
    });
    bar.appendChild(filterBar);
    return { bar, syncClearBtn };
  }

  function buildAssignTable(options) {
    const { accounts, roles, liveHolders, moveChoices, onChange, onResetFilters } = options;
    const tableWrap = el("div", "surface-card assign-table-wrap");
    tableWrap.dataset.scrollKey = "assign-table";
    const table = el("table", "assign-table");
    const thead = el("thead");
    const headRow = el("tr");
    for (const col of ["Role", "Current holder", "Move to", "Send"]) {
      const th = el("th", null, col);
      th.scope = "col";
      headRow.appendChild(th);
    }
    thead.appendChild(headRow);
    table.appendChild(thead);

    const initialRows = assignRows(accounts, roles, choicesFor(roles), sendsFor(roles));
    const views = {};
    const needle = searchQuery.trim().toLowerCase();
    const ASSIGN_TABLE_COLSPAN = 4;
    let visibleRowCount = 0;

    for (const group of assignGroups(roles)) {
      const visibleIndexes = group.indexes.filter((index) =>
        matchesAssignFilter(initialRows[index], filterMode, needle, liveHolders),
      );
      if (!visibleIndexes.length) {
        continue;
      }
      visibleRowCount += visibleIndexes.length;
      const tbody = el("tbody");
      const groupRow = el("tr", "assign-group");
      const groupHead = el("th", null, group.title);
      groupHead.colSpan = ASSIGN_TABLE_COLSPAN;
      groupHead.scope = "rowgroup";
      groupHead.appendChild(el("span", "assign-count", String(visibleIndexes.length)));
      groupRow.appendChild(groupHead);
      tbody.appendChild(groupRow);

      for (const index of visibleIndexes) {
        const role = roles[index];
        const key = roleKey(role.item);
        const view = buildAssignRow({
          role,
          accounts,
          liveHolders,
          moveChoices,
          chosen: choicesByKey.get(key) || null,
          send: sendsByKey.get(key) || "both",
          onSelectChoice: (value) => {
            delete results[key];
            if (value) {
              choicesByKey.set(key, value);
            } else {
              choicesByKey.delete(key);
            }
            onChange();
          },
          onSelectSend: (value) => {
            delete results[key];
            sendsByKey.set(key, value);
            onChange();
          },
        });
        tbody.appendChild(view.line);
        views[index] = view;
      }
      table.appendChild(tbody);
    }

    if (visibleRowCount === 0) {
      const tbody = el("tbody");
      const emptyRow = el("tr", "assign-empty-row");
      const emptyCell = el("td");
      emptyCell.colSpan = ASSIGN_TABLE_COLSPAN;
      emptyCell.appendChild(el("p", "muted", "No roles match the active filter."));
      emptyCell.appendChild(actionButton("Reset filters", "btn secondary sm", onResetFilters));
      emptyRow.appendChild(emptyCell);
      tbody.appendChild(emptyRow);
      table.appendChild(tbody);
    }

    tableWrap.appendChild(table);
    return { tableWrap, views, initialRows };
  }

  function buildWorkspace(options) {
    const { accounts, roles, liveHolders, state, api, onRerender } = options;
    const form = el("form", "assign-workspace");
    const moveChoices = accountChoices(accounts, liveHolders);
    const { bar: toolbarEl, syncClearBtn } = buildToolbar({
      accounts,
      roles,
      liveHolders,
      moveChoices,
      state,
      onRerender,
    });
    form.appendChild(toolbarEl);

    const { tableWrap, views, initialRows } = buildAssignTable({
      accounts,
      roles,
      liveHolders,
      moveChoices,
      onChange: () => sync(),
      onResetFilters: () => {
        clearTimeout(searchTimer ?? undefined);
        searchQuery = "";
        filterMode = "all";
        onRerender();
      },
    });
    form.appendChild(tableWrap);

    const costBox = el("div", "assign-costs");
    form.appendChild(costBox);
    const gates = {};
    function gateFor(email) {
      if (!gates[email]) {
        const wrap = el("div", "surface-card assign-cost");
        wrap.appendChild(
          el("p", "popover-title", `API key from ${accountDisplayName(accounts, email)}`),
        );
        const account = accounts.find((candidate) => candidate.email === email);
        const questions = bindPersistedCostGate({ wrap, account, email, costAnswersByEmail });
        gates[email] = { wrap, questions };
        costBox.appendChild(wrap);
      }
      return gates[email];
    }

    const foot = el("div", "assign-foot surface-card");
    const status = el("p", "panel-status", said);
    status.setAttribute("role", "status");
    status.setAttribute("aria-live", "polite");
    foot.appendChild(status);
    const applyBtn = el("button", "btn primary");
    applyBtn.type = "submit";
    const applyLabel = el("span", "apply-btn-label");
    applyBtn.appendChild(applyLabel);
    foot.appendChild(applyBtn);
    form.appendChild(foot);

    function sync(rows = assignRows(accounts, roles, choicesFor(roles), sendsFor(roles))) {
      syncClearBtn();
      rows.forEach((row, index) => {
        const view = views[index];
        if (!view) {
          return;
        }
        const sending = SEND_CHOICES.find((choice) => choice.value === row.halves);
        const noteSpec = describeAssignRowNote({
          row,
          result: results[roleKey(row.role.item)],
          sending,
          overlapTarget: row.changed && liveHolders[row.chosen],
          assignGuard: state.assignGuard,
          accounts,
        });
        view.line.classList.toggle("changed", row.changed);
        view.note.textContent = noteSpec.text;
        view.note.title = noteSpec.title;
        view.note.className = noteSpec.className;
      });
      const needed = keyAccounts(rows);
      for (const email of needed) {
        gateFor(email);
      }
      for (const email of Object.keys(gates)) {
        gates[email].wrap.hidden = !needed.includes(email);
      }
      const blocked = needed.some((email) => gates[email].questions.blocked);
      const appState = applyState(rows);
      const off = appState.disabled || blocked || running;
      syncApplyButton({ applyBtn, applyLabel, appState, off, running, api });
      status.textContent = said || changeSummary(rows);
      return rows;
    }

    function sendAssignBatch(payload) {
      void api.mutate(
        "/api/assign",
        "POST",
        payload,
        (result) => {
          if (!result.ok) {
            said = refused(result.body);
            onRerender();
            return null;
          }
          running = true;
          said = "";
          return api
            .followAssignJob(result.body, (job) => {
              results = {};
              job.rows.forEach((row, index) => {
                results[roleKey(payload.rows[index].role)] = jobRowView(row);
              });
              sync();
            })
            .then((done) => {
              running = false;
              if (done) {
                choicesByKey.clear();
                sendsByKey.clear();
                costAnswersByEmail.clear();
                said = jobSummary(done).text;
              }
              onRerender();
            });
        },
        "assign:batch",
      );
    }

    form.addEventListener("submit", (event) => {
      event.preventDefault();
      const rows = sync();
      if (applyBtn.disabled) {
        return;
      }
      const readings = {};
      for (const email of keyAccounts(rows)) {
        readings[email] = gates[email].questions.read();
      }
      const payload = batchBody(rows, readings, { allowLiveOverlap: !state.assignGuard });
      if (payload.error) {
        status.textContent = payload.error;
        return;
      }
      const sources = collectAssignLimitSources(rows, accounts);
      void checkLimitStops({
        sources,
        accounts,
        host: form,
        anchor: foot,
        onProceed: () => sendAssignBatch(payload),
      });
    });

    sync(initialRows);
    return form;
  }

  async function handleSmartRotateClick(api, state, policy) {
    const baseBody = {
      avoidLiveHolders: Boolean(state.assignGuard),
      allowLiveOverlap: !state.assignGuard,
    };
    if (typeof api.send !== "function") {
      await api.smartRotateCi?.(baseBody);
      return;
    }
    await api.runAction("ci:smart-rotate:preview", () =>
      previewAndSmartRotateCi({ api, baseBody, policy }),
    );
  }

  function render(ctx) {
    clearTimeout(searchTimer ?? undefined);
    const { dashboard, sides, state, policy, api, onStateChange, onRerender } = ctx;
    const accounts = dashboard.accounts || [];
    const catalog = dashboard.laneCatalog;
    const lastCheck = api.getLastRoleCheck();
    const roles = assignTargets(accounts, lastCheck, catalog);
    pruneEdits(roles);
    const liveHolders = liveHoldersMap(accounts, sides, dashboard);
    const ksCount = (lastCheck?.killSwitches || []).filter((item) => item.writable).length;

    const root = el("div", "view-assign");
    const checkCard = buildRoleCheckCard({
      api,
      checkOrg,
      checkStatus,
      onOrgChange: (value) => {
        checkOrg = value;
      },
      onStatusChange: (value) => {
        checkStatus = value;
      },
      onRerender,
    });
    root.appendChild(
      buildAssignHeader({
        roles,
        state,
        api,
        killSwitchesOpen,
        killSwitchCount: ksCount,
        onStateChange,
        onSmartRotate: () => {
          void handleSmartRotateClick(api, state, policy);
        },
        onToggleKillSwitches: () => {
          killSwitchesOpen = !killSwitchesOpen;
          onRerender();
        },
        onSmartFill: () => {
          const prevChoices = new Map(choicesByKey);
          const prevSends = new Map(sendsByKey);
          const nextChoices = smartFillAssignments(
            accounts,
            roles,
            sides,
            state.assignGuard,
            dashboard,
          );
          const nextSends = roles.map((role) => (role.keyed ? "both" : "token"));
          choicesByKey.clear();
          sendsByKey.clear();
          results = {};
          storeEdits(roles, nextChoices, nextSends);
          const picked = nextChoices.filter(Boolean);
          const uniqueTargets = [...new Set(picked)];
          const toastText = picked.length
            ? uniqueTargets.length === 1
              ? `Smart fill packed ${pluralize(picked.length, "role")} onto ${accountDisplayName(accounts, uniqueTargets[0])} (burn-first).`
              : `Smart fill matched ${pluralize(picked.length, "role")} across ${pluralize(uniqueTargets.length, "account")}.`
            : "No eligible CI accounts available for Smart fill.";
          api.showToast(toastText, picked.length ? "ok" : "warn", {
            actionLabel: "Undo",
            onAction: () => {
              restoreMap(choicesByKey, prevChoices);
              restoreMap(sendsByKey, prevSends);
              onRerender();
            },
          });
          onRerender();
        },
      }),
    );

    if (killSwitchesOpen) {
      root.appendChild(
        buildKillSwitchesCard({
          lastCheck,
          checkOrg,
          api,
          onRerender,
          onClose: () => {
            killSwitchesOpen = false;
            onRerender();
          },
        }),
      );
    }

    const notice = catalogNotice(catalog, Date.now());
    if (notice) {
      root.appendChild(buildCatalogNoticeCard(notice, api, onRerender));
    }

    if (roles.length) {
      root.appendChild(buildWorkspace({ accounts, roles, liveHolders, state, api, onRerender }));
    } else {
      const empty = el("div", "surface-card inline-notice");
      empty.appendChild(
        el(
          "p",
          "muted",
          "No roles known yet. Check GitHub role secrets or load the lane catalog to populate assignments.",
        ),
      );
      const inlineCheckBtn = actionButton("Check roles", "btn secondary sm", () =>
        runBusyRequest(inlineCheckBtn, api, async () => {
          const result = await api.checkRoles(checkOrg);
          if (!result.ok) {
            api.showToast(refused(result.body), "error");
            return;
          }
          onRerender();
        }),
      );
      empty.appendChild(inlineCheckBtn);
      root.appendChild(empty);
    }

    const attrCard = buildCiAttributionCard(dashboard, roles);
    if (attrCard) {
      root.appendChild(attrCard);
    }

    root.appendChild(checkCard);
    return root;
  }

  return { render };
}
