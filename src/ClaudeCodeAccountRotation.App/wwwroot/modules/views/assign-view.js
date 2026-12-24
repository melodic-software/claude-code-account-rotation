import {
  actionButton,
  addOption,
  appendFilterChips,
  checkLimitStops,
  confirmAction,
  costQuestions,
  el,
  labeled,
} from "../dom.js";
import { PERCENT_MAX, pluralize, uniqueName } from "../domain.js";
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
  roleKey,
  roleTitle,
  SEND_CHOICES,
  seededChoices,
  seedValue,
  smartFillAssignments,
  toggleKillSwitch,
} from "../roles.js";

const FILTER_CHIPS = [
  ["all", "All"],
  ["changed", "Changed"],
  ["overlap", "Live overlap"],
  ["keyed", "Token + key"],
  ["token", "Token only"],
];

function accountDisplayName(accounts, email) {
  const found = accounts.find((candidate) => candidate.email === email);
  return found ? uniqueName(found, accounts) : email;
}

function accountChoices(accounts, liveHolders) {
  return accounts.map((account) => {
    const liveTags = liveHolders[account.email];
    const tag = liveTags ? ` (Live \u00b7 ${liveTags.join("/")})` : "";
    return { value: account.email, label: `${uniqueName(account, accounts)}${tag}` };
  });
}

function createSelect(choices, ariaLabel) {
  const select = el("select");
  select.setAttribute("aria-label", ariaLabel);
  for (const choice of choices) {
    addOption(select, choice.value, choice.label);
  }
  return select;
}

function matchesFilterMode(row, filterMode, liveHolders) {
  if (filterMode === "changed") {
    return row.changed;
  }
  if (filterMode === "overlap") {
    return Boolean(liveHolders[row.chosen || row.current]);
  }
  if (filterMode === "keyed") {
    return Boolean(row.role.keyed);
  }
  if (filterMode === "token") {
    return !row.role.keyed;
  }
  return true;
}

function matchesAssignFilter(row, filterMode, needle, liveHolders) {
  if (!matchesFilterMode(row, filterMode, liveHolders)) {
    return false;
  }
  if (!needle) {
    return true;
  }
  const hay =
    `${roleTitle(row.role.name)} ${row.role.where} ${row.current || ""} ${row.chosen || ""}`.toLowerCase();
  return hay.includes(needle);
}

function formatMissingHalves(missing) {
  return missing
    .join(" or ")
    .replace(/ stored/g, "")
    .replace(/ or no /g, " or ");
}

function describeAssignRowNote(options) {
  const { row, result, sending, overlapTarget, assignGuard, accounts } = options;
  if (row.changed && row.missing.length > 0) {
    const chosenName = accountDisplayName(accounts, row.chosen);
    return {
      text: `${chosenName} has ${formatMissingHalves(row.missing)} stored here`,
      className: "assign-note say crit",
      title: "",
    };
  }
  if (result) {
    return {
      text: result.text,
      className: `assign-note say ${result.tone}`,
      title: result.title || "",
    };
  }
  if (overlapTarget && assignGuard) {
    return {
      text: `Live holder overlap (${overlapTarget.join("/")}) \u00b7 sends ${sending.label.toLowerCase()}`,
      className: "assign-note say warn",
      title: "",
    };
  }
  if (row.changed) {
    return {
      text: `Sends ${sending.label.toLowerCase()}`,
      className: "assign-note say info",
      title: "",
    };
  }
  return { text: "", className: "assign-note", title: "" };
}

function collectAssignLimitSources(rows, accounts) {
  const sources = [];
  for (const row of rows) {
    if (!row.changed) {
      continue;
    }
    for (const from of limitStopSources([row.role.item], accounts, row.chosen)) {
      if (!sources.includes(from)) {
        sources.push(from);
      }
    }
  }
  return sources;
}

function buildAssignHeader(options) {
  const { roles, state, api, onStateChange, onSmartFill, onSmartRotate, onJumpKillSwitches } =
    options;
  const header = el("div", "view-header");
  const titles = el("div", "view-titles");
  titles.appendChild(el("h1", "view-title", "Assign roles"));
  const places = roles
    .map((role) => role.where)
    .filter((where, index, all) => all.indexOf(where) === index);
  const sub = roles.length
    ? `${places.length === 1 ? `${places[0]} \u00b7 ` : ""}${pluralize(roles.length, "role")}. Only changed rows are sent.`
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

  if (typeof api?.smartRotateCi === "function") {
    const rotateKey = "ci:smart-rotate";
    const rotateBusy = Boolean(api.isActionInFlight?.(rotateKey));
    const rotateBtn = el("button", "btn primary sm");
    rotateBtn.type = "button";
    rotateBtn.dataset.actionKey = rotateKey;
    rotateBtn.disabled = rotateBusy;
    if (rotateBusy) {
      rotateBtn.setAttribute("aria-busy", "true");
      const spin = el("span", "spinner");
      spin.setAttribute("aria-hidden", "true");
      rotateBtn.appendChild(spin);
    } else {
      rotateBtn.appendChild(icon("refresh", { size: 14 }));
    }
    rotateBtn.appendChild(el("span", null, "Smart rotate CI"));
    rotateBtn.title = "Rotate exhausted CI roles to the next non-local burn-order account";
    rotateBtn.addEventListener("click", onSmartRotate);
    headerActions.appendChild(rotateBtn);
  }

  if (roles.length) {
    const smartBtn = el("button", "btn secondary sm");
    smartBtn.type = "button";
    smartBtn.appendChild(icon("sparkles", { size: 14 }));
    smartBtn.appendChild(el("span", null, "Smart fill"));
    smartBtn.title = "Fill roles with eligible CI accounts with highest headroom";
    smartBtn.addEventListener("click", onSmartFill);
    headerActions.appendChild(smartBtn);

    const ksJump = el("button", "btn quiet sm");
    ksJump.type = "button";
    ksJump.appendChild(icon("shield", { size: 14 }));
    ksJump.appendChild(el("span", null, "Kill switches"));
    ksJump.addEventListener("click", onJumpKillSwitches);
    headerActions.appendChild(ksJump);
  }
  header.appendChild(headerActions);
  return header;
}

function buildAttributionRow(item) {
  const laneName = item.role || item.lane || "CI lane";
  const rawPct = Number(item.pctShare ?? item.percentShare ?? item.deltaPercent ?? 0);
  const HIGH_SHARE_PERCENT = 50;
  const pct = Math.max(0, Math.min(PERCENT_MAX, Math.round(rawPct)));
  const runs = Number(item.runs7d ?? item.runs ?? 0);
  const row = el("div", "ci-attr-row");
  const rowHead = el("div", "ci-attr-head");
  rowHead.appendChild(
    el("span", null, `${laneName}${runs > 0 ? ` (${pluralize(runs, "run")})` : ""}`),
  );
  rowHead.appendChild(el("span", "mono", `${pct}%`));
  row.appendChild(rowHead);

  const track = el("div", "bar");
  const fill = el("i", pct >= HIGH_SHARE_PERCENT ? "high" : "ok");
  fill.style.width = `${pct}%`;
  if (pct > 0) {
    fill.dataset.nonzero = "";
  }
  track.appendChild(fill);
  row.appendChild(track);
  return row;
}

function buildCiAttributionCard(dashboard, roles) {
  const entries = Array.isArray(dashboard?.ciLaneAttribution)
    ? dashboard.ciLaneAttribution
    : Array.isArray(dashboard?.laneAttribution)
      ? dashboard.laneAttribution
      : [];
  if (!entries.length && !roles.length) {
    return null;
  }
  const card = el("section", "surface-card ci-attribution-card");
  const head = el("div", "card-head-row");
  head.appendChild(el("h2", "card-title", "7-day quota share by CI lane"));
  head.appendChild(el("span", "muted mono", "ci_lane_usage_delta_percent"));
  card.appendChild(head);

  if (!entries.length) {
    card.appendChild(
      el(
        "p",
        "muted",
        "Per-lane 7-day quota attribution appears here as CI runs complete on assigned roles.",
      ),
    );
    return card;
  }

  const list = el("div", "ci-attribution-list");
  for (const item of entries) {
    list.appendChild(buildAttributionRow(item));
  }
  card.appendChild(list);
  return card;
}

function buildCatalogNoticeCard(notice, api, onRerender) {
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
  return box;
}

function buildAssignRow(options) {
  const { role, accounts, liveHolders, moveChoices, chosen, send, onSelectChoice, onSelectSend } =
    options;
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
    wrap.appendChild(el("span", "assign-clip", accountDisplayName(accounts, role.holder)));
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
  const select = createSelect(
    [{ value: "", label: "Keep current" }, ...moveChoices],
    `Move ${roleTitle(role.name)} to`,
  );
  select.value = chosen || "";
  select.addEventListener("change", () => {
    onSelectChoice(select.value || null);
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
    sendControl = createSelect(SEND_CHOICES, `Send for ${roleTitle(role.name)}`);
    sendControl.value = send || "both";
    sendControl.addEventListener("change", () => {
      onSelectSend(sendControl.value);
    });
    sendCell.appendChild(sendControl);
  } else {
    sendCell.appendChild(el("span", "assign-fixed", "Token"));
  }
  tr.appendChild(sendCell);

  return { line: tr, select, send: sendControl, note };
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
  const item = el("li", `role-check-row ${row.kind === "ok" ? "muted" : `say ${row.kind}`}`);
  item.appendChild(el("span", "check-text mono", row.text));
  if (row.toggle) {
    const toggleBtn = actionButton(row.toggle.label, "btn secondary sm", () =>
      handleKillSwitchToggle(row, toggleBtn, api, onRerender),
    );
    item.appendChild(toggleBtn);
  }
  return item;
}

function renderCheckResults(resultsList, last, api, onRerender) {
  resultsList.replaceChildren();
  if (!last) {
    return;
  }
  for (const line of roleCheckLines(last)) {
    const li = el("li", `role-check-row ${line.kind === "ok" ? "muted" : `say ${line.kind}`}`);
    const span = li.appendChild(el("span", "check-text", line.text));
    if (line.title) {
      span.title = line.title;
    }
    resultsList.appendChild(li);
  }
  for (const ks of killSwitchRows(last)) {
    resultsList.appendChild(buildKillSwitchItem(ks, api, onRerender));
  }
}

export function createAssignView() {
  const choicesByKey = new Map();
  const sendsByKey = new Map();
  let results = {};
  let said = "";
  let seeded = null;
  let seededSend = "both";
  let running = false;
  let filterMode = "all";
  let searchQuery = "";
  let checkOrg = "";
  let checkStatus = "";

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
    for (const key of choicesByKey.keys()) {
      if (!active.has(key)) {
        choicesByKey.delete(key);
      }
    }
    for (const key of sendsByKey.keys()) {
      if (!active.has(key)) {
        sendsByKey.delete(key);
      }
    }
  }

  function buildToolbar(options) {
    const { accounts, roles, liveHolders, moveChoices, state, onRerender } = options;
    const bar = el("div", "assign-toolbar surface-card");
    const fillGroup = el("div", "assign-fill-group");
    fillGroup.appendChild(el("span", "assign-fill-label", "Fill every row with"));
    const seed = createSelect(moveChoices, "Account for every row");
    seed.value = seedValue(accounts, seeded, liveHolders, state?.assignGuard);
    seed.addEventListener("change", () => {
      seeded = seed.value;
    });
    fillGroup.appendChild(seed);

    const seedSend = createSelect(SEND_CHOICES, "Send for every row");
    seedSend.value = seededSend;
    seedSend.addEventListener("change", () => {
      seededSend = seedSend.value;
    });
    fillGroup.appendChild(seedSend);

    fillGroup.appendChild(
      actionButton("Fill rows", "btn secondary sm", () => {
        const nextChoices = seededChoices(roles, seed.value, seedSend.value, choicesFor(roles));
        storeEdits(
          roles,
          nextChoices,
          roles.map(() => seedSend.value),
        );
        onRerender();
      }),
    );
    fillGroup.appendChild(
      actionButton("Clear edits", "btn quiet sm", () => {
        choicesByKey.clear();
        sendsByKey.clear();
        said = "";
        onRerender();
      }),
    );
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
      onRerender();
    });
    filterBar.appendChild(searchInput);

    appendFilterChips(filterBar, FILTER_CHIPS, filterMode, (value) => {
      filterMode = value;
      onRerender();
    });
    bar.appendChild(filterBar);
    return bar;
  }

  function buildAssignTable(options) {
    const { accounts, roles, liveHolders, moveChoices, onChange } = options;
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

    const initialRows = assignRows(accounts, roles, choicesFor(roles), sendsFor(roles));
    const views = {};
    const needle = searchQuery.trim().toLowerCase();

    for (const group of assignGroups(roles)) {
      const visibleIndexes = group.indexes.filter((index) =>
        matchesAssignFilter(initialRows[index], filterMode, needle, liveHolders),
      );
      if (!visibleIndexes.length) {
        continue;
      }
      const tbody = el("tbody");
      const groupRow = el("tr", "assign-group");
      const groupHead = el("th", null, group.title);
      const ASSIGN_TABLE_COLSPAN = 4;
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
            if (value) {
              choicesByKey.set(key, value);
            } else {
              choicesByKey.delete(key);
            }
            onChange();
          },
          onSelectSend: (value) => {
            sendsByKey.set(key, value);
            onChange();
          },
        });
        tbody.appendChild(view.line);
        views[index] = view;
      }
      table.appendChild(tbody);
    }

    tableWrap.appendChild(table);
    return { tableWrap, views, initialRows };
  }

  function buildWorkspace(options) {
    const { accounts, roles, liveHolders, state, api, onRerender } = options;
    const form = el("form", "assign-workspace");
    const moveChoices = accountChoices(accounts, liveHolders);
    form.appendChild(
      buildToolbar({ accounts, roles, liveHolders, moveChoices, state, onRerender }),
    );

    const { tableWrap, views, initialRows } = buildAssignTable({
      accounts,
      roles,
      liveHolders,
      moveChoices,
      onChange: () => sync(),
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

    function sync(rows = assignRows(accounts, roles, choicesFor(roles), sendsFor(roles))) {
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
      const batchBusy =
        typeof api?.isActionInFlight === "function"
          ? Boolean(api.isActionInFlight("assign:batch"))
          : Boolean(api?.isBusy?.());
      applyBtn.dataset.actionKey = "assign:batch";
      applyBtn.textContent = appState.text;
      applyBtn.toggleAttribute("data-blocked", off);
      applyBtn.disabled = off || batchBusy;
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
      if (!sources.length) {
        sendAssignBatch(payload);
        return;
      }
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

  function render(ctx) {
    const { dashboard, sides, state, api, onStateChange, onRerender } = ctx;
    const accounts = dashboard.accounts || [];
    const catalog = dashboard.laneCatalog;
    const roles = assignTargets(accounts, api.getLastRoleCheck(), catalog);
    pruneEdits(roles);
    const liveHolders = liveHoldersMap(accounts, sides, dashboard);

    const root = el("div", "view-assign");
    const checkCard = buildRoleCheckAndKillSwitches(api, onRerender);
    root.appendChild(
      buildAssignHeader({
        roles,
        state,
        api,
        onStateChange,
        onSmartRotate: () => {
          void api.smartRotateCi?.({
            avoidLiveHolders: Boolean(state.assignGuard),
            allowLiveOverlap: !state.assignGuard,
          });
        },
        onJumpKillSwitches: () => {
          checkCard.scrollIntoView?.({ behavior: "smooth", block: "start" });
          const orgField = checkCard.querySelector?.('[data-focus-key="assign-org"]');
          orgField?.focus?.();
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
          storeEdits(roles, nextChoices, nextSends);
          const filled = nextChoices.filter(Boolean).length;
          api.showToast(
            filled
              ? `Smart fill matched ${pluralize(filled, "role")} of ${roles.length}.`
              : "No eligible CI accounts available for Smart fill.",
            filled ? "ok" : "warn",
            {
              actionLabel: "Undo",
              onAction: () => {
                choicesByKey.clear();
                for (const [k, v] of prevChoices) {
                  choicesByKey.set(k, v);
                }
                sendsByKey.clear();
                for (const [k, v] of prevSends) {
                  sendsByKey.set(k, v);
                }
                onRerender();
              },
            },
          );
          onRerender();
        },
      }),
    );

    const lastCheck = api.getLastRoleCheck();
    if (roles.length && lastCheck?.killSwitches?.length) {
      const quickKs = el("section", "surface-card");
      quickKs.appendChild(el("h2", "card-title", "Kill switches"));
      const ksList = el("ul", "check-results");
      for (const ks of killSwitchRows(lastCheck)) {
        ksList.appendChild(buildKillSwitchItem(ks, api, onRerender));
      }
      quickKs.appendChild(ksList);
      root.appendChild(quickKs);
    }

    const notice = catalogNotice(catalog, Date.now());
    if (notice) {
      root.appendChild(buildCatalogNoticeCard(notice, api, onRerender));
    }

    if (roles.length) {
      root.appendChild(buildWorkspace({ accounts, roles, liveHolders, state, api, onRerender }));
    } else {
      const empty = el("div", "surface-card");
      empty.appendChild(
        el("p", "muted", "No roles known yet: run Check roles below, or load the lane catalog."),
      );
      root.appendChild(empty);
    }

    const attrCard = buildCiAttributionCard(dashboard, roles);
    if (attrCard) {
      root.appendChild(attrCard);
    }

    root.appendChild(checkCard);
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
    orgInput.setAttribute("data-focus-key", "assign-org");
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
    renderCheckResults(resultsList, api.getLastRoleCheck(), api, onRerender);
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
