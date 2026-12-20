import { actionButton, checkLimitStops, costQuestions, el, labeled } from "../dom.js";
import { uniqueName } from "../domain.js";
import { icon } from "../icons.js";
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
  killSwitchRows,
  limitStopSources,
  liveHoldersMap,
  refused,
  roleCheckLines,
  roleTitle,
  SEND_CHOICES,
  seededChoices,
  seedValue,
  smartFillAssignments,
  toggleKillSwitch,
} from "../roles.js";

function roleKey(item) {
  return `${item.tokenSecret}@${item.repository || item.organization}`.toLowerCase();
}

export function createAssignView() {
  let choices = [];
  let sends = [];
  let results = {};
  let said = "";
  let seeded = null;
  let seededSend = "both";
  let running = false;
  let filterMode = "all";
  let searchQuery = "";
  let checkOrg = "";
  let checkStatus = "";

  function render(ctx) {
    const { dashboard, sides, state, api, onStateChange, onRerender } = ctx;
    const accounts = dashboard.accounts || [];
    const catalog = dashboard.laneCatalog;
    const roles = assignTargets(accounts, api.getLastRoleCheck(), catalog);
    const liveHolders = liveHoldersMap(accounts, sides);

    const root = el("div", "view-assign");

    const header = el("div", "view-header");
    const titles = el("div", "view-titles");
    titles.appendChild(el("h1", "view-title", "Assign roles"));
    const places = roles
      .map((role) => role.where)
      .filter((where, index, all) => all.indexOf(where) === index);
    const sub = roles.length
      ? `${places.length === 1 ? `${places[0]} \u00b7 ` : ""}${roles.length} roles. Only changed rows are sent.`
      : "Manage CI role assignments, check GitHub secrets, and toggle kill switches.";
    titles.appendChild(el("p", "view-subtitle", sub));
    header.appendChild(titles);

    const headerActions = el("div", "header-actions");
    const guardLabel = el("label", "guard-toggle");
    const guardBox = el("input");
    guardBox.type = "checkbox";
    guardBox.checked = Boolean(state.assignGuard);
    guardBox.addEventListener("change", () => onStateChange({ assignGuard: guardBox.checked }));
    guardLabel.appendChild(guardBox);
    guardLabel.appendChild(el("span", null, "Avoid live holders"));
    headerActions.appendChild(guardLabel);

    if (roles.length) {
      const smartBtn = el("button", "btn secondary sm");
      smartBtn.type = "button";
      smartBtn.appendChild(icon("sparkles", { size: 14 }));
      smartBtn.appendChild(el("span", null, "Smart fill"));
      smartBtn.title = "Fill roles with eligible CI accounts with highest headroom";
      smartBtn.addEventListener("click", () => {
        choices = smartFillAssignments(accounts, roles, sides, state.assignGuard);
        sends = roles.map((role) => (role.keyed ? "both" : "token"));
        onRerender();
      });
      headerActions.appendChild(smartBtn);
    }
    header.appendChild(headerActions);
    root.appendChild(header);

    const notice = catalogNotice(catalog, Date.now());
    if (notice) {
      const box = el("div", "surface-card inline-notice");
      box.appendChild(el("p", "muted", notice));
      const loadBtn = actionButton("Load lane catalog", "btn secondary sm", async () => {
        loadBtn.disabled = true;
        const result = await api.send("/api/lane-catalog/refresh", "POST");
        loadBtn.disabled = false;
        if (!result.ok) {
          api.showToast(refused(result.body), "error");
          return;
        }
        api.updateCatalog(result.body);
        onRerender();
      });
      box.appendChild(loadBtn);
      root.appendChild(box);
    }

    function nameOf(email) {
      const found = accounts.find((candidate) => candidate.email === email);
      return found ? uniqueName(found, accounts) : email;
    }

    function accountSelect(first, ariaLabel) {
      const select = el("select");
      select.setAttribute("aria-label", ariaLabel);
      if (first) {
        const keep = el("option", null, first);
        keep.value = "";
        select.appendChild(keep);
      }
      for (const account of accounts) {
        const liveTags = liveHolders[account.email];
        const tag = liveTags ? ` (Live \u00b7 ${liveTags.join("/")})` : "";
        const option = el("option", null, `${uniqueName(account, accounts)}${tag}`);
        option.value = account.email;
        select.appendChild(option);
      }
      return select;
    }

    function sendSelect(ariaLabel) {
      const select = el("select");
      select.setAttribute("aria-label", ariaLabel);
      for (const choice of SEND_CHOICES) {
        const option = el("option", null, choice.label);
        option.value = choice.value;
        select.appendChild(option);
      }
      return select;
    }

    if (roles.length) {
      const form = el("form", "assign-workspace");

      const bar = el("div", "assign-toolbar surface-card");
      const fillGroup = el("div", "assign-fill-group");
      fillGroup.appendChild(el("span", "assign-fill-label", "Fill every row with"));
      const seed = accountSelect(null, "Account for every row");
      seed.value = seedValue(accounts, seeded);
      seed.addEventListener("change", () => {
        seeded = seed.value;
      });
      fillGroup.appendChild(seed);

      const seedSend = sendSelect("Send for every row");
      seedSend.value = seededSend;
      seedSend.addEventListener("change", () => {
        seededSend = seedSend.value;
      });
      fillGroup.appendChild(seedSend);

      fillGroup.appendChild(
        actionButton("Fill rows", "btn secondary sm", () => {
          choices = seededChoices(roles, seed.value, seedSend.value, choices);
          sends = roles.map(() => seedSend.value);
          onRerender();
        }),
      );
      fillGroup.appendChild(
        actionButton("Clear edits", "btn quiet sm", () => {
          choices = [];
          sends = [];
          said = "";
          onRerender();
        }),
      );
      bar.appendChild(fillGroup);

      const filterBar = el("div", "assign-filters");
      const searchInput = el("input", "assign-search");
      searchInput.type = "search";
      searchInput.placeholder = "Filter roles or holders";
      searchInput.setAttribute("aria-label", "Filter roles");
      searchInput.value = searchQuery;
      searchInput.addEventListener("input", () => {
        searchQuery = searchInput.value;
        onRerender();
      });
      filterBar.appendChild(searchInput);

      const chips = [
        ["all", "All"],
        ["changed", "Changed"],
        ["overlap", "Live overlap"],
        ["keyed", "Token + key"],
        ["token", "Token only"],
      ];
      for (const [val, label] of chips) {
        const active = filterMode === val;
        const btn = actionButton(label, `filter-chip${active ? " active" : ""}`, () => {
          filterMode = val;
          onRerender();
        });
        btn.setAttribute("aria-pressed", String(active));
        filterBar.appendChild(btn);
      }
      bar.appendChild(filterBar);
      form.appendChild(bar);

      const tableWrap = el("div", "surface-card assign-table-wrap");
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

      const initialRows = assignRows(accounts, roles, choices, sends);
      const views = {};
      const needle = searchQuery.trim().toLowerCase();

      function matchesFilter(row) {
        const overlap = Boolean(liveHolders[row.chosen || row.current]);
        if (filterMode === "changed" && !row.changed) {
          return false;
        }
        if (filterMode === "overlap" && !overlap) {
          return false;
        }
        if (filterMode === "keyed" && !row.role.keyed) {
          return false;
        }
        if (filterMode === "token" && row.role.keyed) {
          return false;
        }
        if (needle) {
          const hay =
            `${roleTitle(row.role.name)} ${row.role.where} ${row.current || ""} ${row.chosen || ""}`.toLowerCase();
          return hay.includes(needle);
        }
        return true;
      }

      for (const group of assignGroups(roles)) {
        const visibleIndexes = group.indexes.filter((index) => matchesFilter(initialRows[index]));
        if (!visibleIndexes.length) {
          continue;
        }
        const tbody = el("tbody");
        const groupRow = el("tr", "assign-group");
        const groupHead = el("th", null, group.title);
        groupHead.colSpan = 4;
        groupHead.scope = "rowgroup";
        groupHead.appendChild(el("span", "assign-count", String(visibleIndexes.length)));
        groupRow.appendChild(groupHead);
        tbody.appendChild(groupRow);

        for (const index of visibleIndexes) {
          const role = roles[index];
          const tr = el("tr", "assign-row");

          const roleCell = el("th", "assign-role");
          roleCell.scope = "row";
          roleCell.dataset.label = "Role";
          const nameSpan = el("span", "assign-role-name", roleTitle(role.name));
          nameSpan.title = `${role.item.tokenSecret}${role.keyed ? " and its key secret" : ""} in ${role.where}`;
          roleCell.appendChild(nameSpan);
          tr.appendChild(roleCell);

          const holderCell = el("td", "assign-holder");
          holderCell.dataset.label = "Current holder";
          if (role.holder) {
            const wrap = el("div", "holder-wrap");
            wrap.appendChild(el("span", "assign-clip", nameOf(role.holder)));
            const liveTags = liveHolders[role.holder];
            if (liveTags) {
              wrap.appendChild(el("span", "badge overlap", `Live \u00b7 ${liveTags.join("/")}`));
            }
            holderCell.appendChild(wrap);
          } else {
            holderCell.appendChild(el("span", "muted", "None"));
          }
          tr.appendChild(holderCell);

          const moveCell = el("td", "assign-account");
          moveCell.dataset.label = "Move to";
          const select = accountSelect("Keep current", `Move ${roleTitle(role.name)} to`);
          select.value = choices[index] || "";
          select.addEventListener("change", () => {
            choices[index] = select.value || null;
            sync();
          });
          const note = el("span", "assign-note");
          const moveWrap = el("div", "assign-move");
          moveWrap.appendChild(select);
          moveWrap.appendChild(note);
          moveCell.appendChild(moveWrap);
          tr.appendChild(moveCell);

          const sendCell = el("td", "assign-send");
          sendCell.dataset.label = "Send";
          let sendControl = null;
          if (role.keyed) {
            sendControl = sendSelect(`Send for ${roleTitle(role.name)}`);
            sendControl.value = sends[index] || "both";
            sendControl.addEventListener("change", () => {
              sends[index] = sendControl.value;
              sync();
            });
            sendCell.appendChild(sendControl);
          } else {
            sendCell.appendChild(el("span", "assign-fixed", "Token"));
          }
          tr.appendChild(sendCell);

          tbody.appendChild(tr);
          views[index] = { line: tr, select, send: sendControl, note };
        }
        table.appendChild(tbody);
      }

      tableWrap.appendChild(table);
      form.appendChild(tableWrap);

      const costBox = el("div", "assign-costs");
      form.appendChild(costBox);
      const gates = {};
      function gateFor(email) {
        if (!gates[email]) {
          const wrap = el("div", "surface-card assign-cost");
          wrap.appendChild(el("p", "popover-title", `API key from ${nameOf(email)}`));
          const account = accounts.find((candidate) => candidate.email === email);
          gates[email] = { wrap, questions: costQuestions(wrap, account) };
          costBox.appendChild(wrap);
        }
        return gates[email];
      }

      const foot = el("div", "assign-foot surface-card");
      const status = el("p", "panel-status", said);
      foot.appendChild(status);
      const applyBtn = el("button", "btn primary");
      applyBtn.type = "submit";
      foot.appendChild(applyBtn);
      form.appendChild(foot);

      function sync() {
        const rows = assignRows(accounts, roles, choices, sends);
        rows.forEach((row, index) => {
          const view = views[index];
          if (!view) {
            return;
          }
          const short = row.changed && row.missing.length > 0;
          const result = results[roleKey(row.role.item)];
          const sending = SEND_CHOICES.find((choice) => choice.value === row.halves);
          const overlapTarget = row.changed && liveHolders[row.chosen];
          view.line.classList.toggle("changed", row.changed);
          if (short) {
            const missingClean = row.missing
              .join(" or ")
              .replace(/ stored/g, "")
              .replace(/ or no /g, " or ");
            view.note.textContent = `${nameOf(row.chosen)} has ${missingClean} stored here`;
            view.note.className = "assign-note say crit";
          } else if (result) {
            view.note.textContent = result.text;
            view.note.title = result.title;
            view.note.className = `assign-note say ${result.tone}`;
          } else if (overlapTarget && state.assignGuard) {
            view.note.textContent = `Live holder overlap (${overlapTarget.join("/")}) \u00b7 sends ${sending.label.toLowerCase()}`;
            view.note.className = "assign-note say warn";
          } else if (row.changed) {
            view.note.textContent = `Sends ${sending.label.toLowerCase()}`;
            view.note.className = "assign-note say info";
          } else {
            view.note.textContent = "";
            view.note.className = "assign-note";
          }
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
        applyBtn.textContent = appState.text;
        applyBtn.toggleAttribute("data-blocked", off);
        applyBtn.disabled = off || api.isBusy();
        status.textContent = said || changeSummary(rows);
        return rows;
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
        const payload = batchBody(rows, readings);
        if (payload.error) {
          status.textContent = payload.error;
          return;
        }
        const go = () => {
          void api.mutate("/api/assign", "POST", payload, (result) => {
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
                  choices = [];
                  sends = [];
                  said = jobSummary(done).text;
                }
                onRerender();
              });
          });
        };
        const sources = [];
        for (const row of rows.filter((candidate) => candidate.changed)) {
          for (const from of limitStopSources([row.role.item], accounts, row.chosen)) {
            if (!sources.includes(from)) {
              sources.push(from);
            }
          }
        }
        if (!sources.length) {
          go();
          return;
        }
        void checkLimitStops({
          sources,
          accounts,
          host: form,
          anchor: foot,
          onProceed: go,
        });
      });

      sync();
      root.appendChild(form);
    } else {
      const empty = el("div", "surface-card");
      empty.appendChild(
        el("p", "muted", "No roles known yet: run Check roles below, or load the lane catalog."),
      );
      root.appendChild(empty);
    }

    root.appendChild(buildRoleCheckAndKillSwitches(api, onRerender));
    return root;
  }

  function buildRoleCheckAndKillSwitches(api, onRerender) {
    const card = el("section", "surface-card role-check-card");
    const head = el("div", "card-head");
    head.appendChild(el("h2", "card-title", "Check roles and kill switches"));
    head.appendChild(
      el(
        "p",
        "muted",
        "Verify GitHub organization secrets and manage organization lane kill switches.",
      ),
    );
    card.appendChild(head);

    const form = el("form", "inline-form");
    const orgInput = el("input");
    orgInput.type = "text";
    orgInput.autocomplete = "off";
    orgInput.placeholder = "octo-org (optional)";
    orgInput.value = checkOrg;
    orgInput.addEventListener("input", () => {
      checkOrg = orgInput.value;
    });
    labeled(form, "Organization", orgInput);

    const runBtn = el("button", "btn secondary sm", "Check roles");
    runBtn.type = "submit";
    form.appendChild(runBtn);
    card.appendChild(form);

    const status = el("p", "muted panel-status", checkStatus);
    card.appendChild(status);

    const resultsList = el("ul", "check-results");

    function killSwitchItem(row) {
      const item = el("li", `check-row ${row.kind === "ok" ? "muted" : `say ${row.kind}`}`);
      item.appendChild(el("span", "check-text", row.text));
      if (row.toggle) {
        const toggleBtn = actionButton(row.toggle.label, "btn secondary sm", async () => {
          toggleBtn.disabled = true;
          try {
            const res = await toggleKillSwitch(
              row.toggle,
              (question) => window.confirm(question),
              (path, method, body) => api.send(path, method, body),
            );
            if (!res) {
              return;
            }
            if (!res.ok) {
              api.showToast(refused(res.body), "error");
              return;
            }
            item.replaceWith(killSwitchItem(killSwitchRows({ killSwitches: [res.body] })[0]));
          } catch (error) {
            api.showToast(`Request failed: ${error}`, "error");
          } finally {
            toggleBtn.disabled = false;
          }
        });
        item.appendChild(toggleBtn);
      }
      return item;
    }

    function drawLastCheck() {
      resultsList.replaceChildren();
      const last = api.getLastRoleCheck();
      if (!last) {
        return;
      }
      const lines = roleCheckLines(last);
      for (const line of lines) {
        const li = el("li", `check-row ${line.kind === "ok" ? "muted" : `say ${line.kind}`}`);
        const span = li.appendChild(el("span", "check-text", line.text));
        if (line.title) {
          span.title = line.title;
        }
        resultsList.appendChild(li);
      }
      for (const ks of killSwitchRows(last)) {
        resultsList.appendChild(killSwitchItem(ks));
      }
    }

    drawLastCheck();
    card.appendChild(resultsList);

    form.addEventListener("submit", async (event) => {
      event.preventDefault();
      runBtn.disabled = true;
      checkStatus = "Reading GitHub secrets...";
      status.textContent = checkStatus;
      try {
        const result = await api.checkRoles(orgInput.value);
        if (!result.ok) {
          checkStatus = refused(result.body);
          status.textContent = checkStatus;
          return;
        }
        const lines = roleCheckLines(result.body);
        checkStatus = lines.length
          ? `Checked ${new Date(result.body.checkedAt).toLocaleString()}`
          : "No role secrets found.";
        onRerender();
      } catch (error) {
        checkStatus = `Request failed: ${error}`;
        status.textContent = checkStatus;
      } finally {
        runBtn.disabled = false;
      }
    });

    return card;
  }

  return { render };
}
