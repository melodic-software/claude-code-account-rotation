import { actionButton, confirmAction, el, iconTextButton } from "../dom.js";
import {
  historyEntryParts,
  oldCredentialLine,
  oldCredentialQuestion,
  pluralize,
} from "../domain.js";
import {
  buildActiveFilterPills,
  buildArrangedItems,
  buildFiltersFlyout,
  buildMachineFilterControl,
  buildSearchBox,
  buildStatusChips,
} from "../ledger-filters.js";
import { renderLedgerGrid } from "../ledger-grid.js";
import { filterCounts, refused } from "../roles.js";

const HISTORY_PAGE_LIMIT = 25;
const HISTORY_LOOKBACK_DAYS = 30;
const HISTORY_FILTER_DEBOUNCE_MS = 120;
const MS_PER_DAY = 86400000;

function oldCredentialReadLine(entries) {
  if (!Array.isArray(entries)) {
    const suffix = typeof entries?.failed === "number" ? ` (HTTP ${entries.failed})` : "";
    return `Could not read old credential files${suffix}. Click Reload to try again.`;
  }
  return entries.length ? null : "No old credential files found.";
}

function normalizeHistoryBatch(payload) {
  if (Array.isArray(payload)) {
    return { ok: true, entries: payload, nextCursor: null, hasMore: false };
  }
  if (payload && typeof payload === "object" && Array.isArray(payload.entries)) {
    const nextCursor = payload.nextCursor || null;
    return {
      ok: true,
      entries: payload.entries,
      nextCursor,
      hasMore: Boolean(payload.hasMore && nextCursor),
    };
  }
  return { ok: true, entries: [], nextCursor: null, hasMore: false };
}

function buildHistoryUrl(since, cursor) {
  const params = new URLSearchParams({
    since,
    limit: String(HISTORY_PAGE_LIMIT),
    order: "desc",
  });
  if (cursor) {
    params.set("cursor", cursor);
  }
  return `/api/lane-history?${params.toString()}`;
}

async function fetchHistoryPage(api, cursor) {
  const since = new Date(Date.now() - HISTORY_LOOKBACK_DAYS * MS_PER_DAY).toISOString();
  if (typeof api?.send === "function") {
    try {
      const res = await api.send(buildHistoryUrl(since, cursor), "GET", null);
      if (!res?.ok) {
        return { ok: false, status: res?.status || 0 };
      }
      return normalizeHistoryBatch(res.body);
    } catch {
      return { ok: false, status: 0 };
    }
  }
  if (typeof api?.fetchLaneHistory === "function") {
    try {
      const res = await api.fetchLaneHistory({
        limit: HISTORY_PAGE_LIMIT,
        order: "desc",
        cursor,
      });
      if (!res?.ok) {
        return { ok: false, status: res?.status || 0 };
      }
      return normalizeHistoryBatch(res.entries ?? res);
    } catch {
      return { ok: false, status: 0 };
    }
  }
  return { ok: false, status: 0 };
}

function matchesHistoryFilter(entry, parts, needle) {
  if (!needle) {
    return true;
  }
  const role = entry?.role || {};
  const haystack = [
    parts.secretName,
    parts.where,
    parts.moved,
    parts.half,
    parts.via,
    entry?.account || "",
    entry?.previous || "",
    role.name || "",
    role.prefix || "",
    role.organization || "",
    role.repository || "",
  ]
    .join(" ")
    .toLowerCase();
  return haystack.includes(needle);
}

function buildHistoryRow(entry) {
  const parts = historyEntryParts(entry);
  const li = el("li");
  li.appendChild(el("span", "mono", parts.stamp));
  li.appendChild(document.createTextNode(" \u00b7 "));
  li.appendChild(el("span", "mono", parts.secretName));
  li.appendChild(
    document.createTextNode(` in ${parts.where} ${parts.half}: ${parts.moved} (${parts.via})`),
  );
  return li;
}

function compareHistoryDesc(a, b) {
  const ta = Date.parse(a?.at || "");
  const tb = Date.parse(b?.at || "");
  if (Number.isNaN(ta) && Number.isNaN(tb)) {
    return 0;
  }
  if (Number.isNaN(ta)) {
    return 1;
  }
  if (Number.isNaN(tb)) {
    return -1;
  }
  return tb - ta;
}

function historyEntryKey(entry) {
  const role = entry?.role || {};
  return [
    entry?.at || "",
    role.organization || "",
    role.repository || "",
    role.prefix || "",
    role.name || "",
    role.tokenSecret || "",
    role.apiKeySecret || "",
    entry?.half || "",
    entry?.account || "",
    entry?.previous || "",
    entry?.via || "",
  ]
    .join("|")
    .toLowerCase();
}

function mergeDeduplicatedHistory(primary, secondary) {
  const seen = new Set();
  const combined = [];
  for (const entry of [...(primary || []), ...(secondary || [])]) {
    const key = historyEntryKey(entry);
    if (!seen.has(key)) {
      seen.add(key);
      combined.push(entry);
    }
  }
  return combined.sort(compareHistoryDesc);
}

function populateHistoryList(list, historyState, historyFilter, onClearFilter) {
  if (!historyState?.ok) {
    const suffix = historyState?.status ? ` (HTTP ${historyState.status})` : "";
    list.appendChild(
      el("li", null, `Could not read role activity history${suffix}. Click Reload to try again.`),
    );
    return;
  }
  const entries = historyState.entries || [];
  if (!entries.length) {
    list.appendChild(el("li", "muted", "No role changes in the last 30 days."));
    return;
  }
  const needle = historyFilter.trim().toLowerCase();
  const matched = entries
    .slice()
    .sort(compareHistoryDesc)
    .filter((entry) => matchesHistoryFilter(entry, historyEntryParts(entry), needle));
  if (!matched.length) {
    const emptyMsg = historyState.hasMore
      ? "No match in the loaded entries. Load more to search older changes."
      : "No role changes match the current filter.";
    const li = el("li", "muted history-empty");
    li.appendChild(el("span", null, emptyMsg));
    if (needle && onClearFilter) {
      li.appendChild(document.createTextNode(" "));
      li.appendChild(actionButton("Clear filter", "btn quiet sm", onClearFilter));
    }
    list.appendChild(li);
    return;
  }
  for (const entry of matched) {
    list.appendChild(buildHistoryRow(entry));
  }
}

function buildCleanupItem(entry, selectedPaths, onSelectionChange) {
  const li = el("li", "cleanup-row");
  const label = el("label", "check-row");
  const box = el("input");
  box.type = "checkbox";
  box.value = entry.path;
  box.dataset.area = entry.area;
  box.checked = selectedPaths.has(entry.path);
  box.addEventListener("change", () => {
    if (box.checked) {
      selectedPaths.add(entry.path);
    } else {
      selectedPaths.delete(entry.path);
    }
    onSelectionChange();
  });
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
  return li;
}

async function fetchOldCredsPayload(api, signal) {
  if (typeof api?.fetchOldCredentials === "function") {
    return {
      ok: true,
      value: await api.fetchOldCredentials(signal ? { signal } : undefined),
    };
  }
  if (typeof api?.send !== "function") {
    return { ok: false, value: null };
  }
  try {
    const res = signal
      ? await api.send("/api/old-credentials", "GET", null, { signal })
      : await api.send("/api/old-credentials", "GET", null);
    return {
      ok: true,
      value: res?.ok ? res.body : { failed: res?.status || true },
    };
  } catch {
    return signal?.aborted ? { ok: false, value: null } : { ok: true, value: { failed: true } };
  }
}

function collectSelectedOldCreds(list, entries, selectedOldCredPaths) {
  const checkedBoxes = Array.from(list.querySelectorAll?.("input:checked") || []);
  if (checkedBoxes.length) {
    return checkedBoxes.map((box) => ({
      path: box.value,
      area: box.dataset.area,
    }));
  }
  return entries
    .filter((entry) => selectedOldCredPaths.has(entry.path))
    .map((entry) => ({ path: entry.path, area: entry.area }));
}

function reportDeleteOldCredsOutcome(api, res) {
  if (!res.ok) {
    api.showToast(refused(res.body), "error");
    return;
  }
  const deletedCount = res.body.deleted.length;
  const kept = res.body.refused.length;
  const keptPart = kept ? `; ${kept} could not be deleted` : "";
  api.showToast(
    `Deleted ${pluralize(deletedCount, "old credential file")}${keptPart}.`,
    kept ? "error" : "ok",
  );
}

async function submitDeleteOldCreds(api, paths, actionKey) {
  let handledOutcome = false;
  try {
    const result = await api.mutate(
      "/api/old-credentials/delete",
      "POST",
      { paths, confirm: true },
      (res) => {
        handledOutcome = true;
        reportDeleteOldCredsOutcome(api, res);
      },
      actionKey,
    );
    if (result?.skipped) {
      api.showToast("Delete is already in progress. Try again in a moment.", "error");
      return false;
    }
    if (result?.failed && !handledOutcome) {
      api.showToast("Could not delete the selected old credential files.", "error");
      return false;
    }
    return true;
  } catch (error) {
    if (!handledOutcome) {
      const reason = error instanceof Error ? error.message : String(error);
      api.showToast(`Could not delete the selected old credential files: ${reason}`, "error");
    }
    return false;
  }
}

export function createAccountsView() {
  /** @type {any} */
  let oldCreds = null;
  let oldCredsLoaded = false;
  /** @type {AbortController | null} */
  let oldCredsAbort = null;
  let oldCredsGen = 0;
  /** @type {any} */
  let historyState = null;
  let historyLoaded = false;
  let historyTailLoaded = false;
  let historyFilter = "";
  /** @type {ReturnType<typeof setTimeout> | null} */
  let historyFilterTimer = null;
  let historyLoadingMore = false;
  let historyGen = 0;
  let invalidationInFlight = false;
  let invalidationQueued = false;
  /** @type {any} */
  let lastApi = null;
  /** @type {any} */
  let lastBackgroundRerender = null;
  const selectedOldCredPaths = new Set();

  function pruneSelectedOldCreds() {
    const valid = new Set((Array.isArray(oldCreds) ? oldCreds : []).map((entry) => entry.path));
    for (const path of Array.from(selectedOldCredPaths)) {
      if (!valid.has(path)) {
        selectedOldCredPaths.delete(path);
      }
    }
  }

  async function reloadOldCreds(api) {
    oldCredsAbort?.abort?.();
    oldCredsAbort = typeof AbortController === "function" ? new AbortController() : null;
    const signal = oldCredsAbort?.signal;
    oldCredsGen += 1;
    const gen = oldCredsGen;
    const fetched = await fetchOldCredsPayload(api, signal);
    if (gen !== oldCredsGen || signal?.aborted) {
      return;
    }
    if (fetched.ok) {
      oldCreds = fetched.value;
    }
    oldCredsLoaded = true;
    pruneSelectedOldCreds();
  }

  function mergeFirstHistoryPage(page) {
    if (!page.ok) {
      historyState ??= page;
      return;
    }
    const existing = historyState?.ok ? historyState.entries : null;
    if (!existing?.length) {
      historyTailLoaded = false;
      historyState = page;
      return;
    }
    const cursorSource = historyTailLoaded ? historyState : page;
    historyState = {
      ok: true,
      entries: mergeDeduplicatedHistory(page.entries, existing),
      nextCursor: cursorSource.nextCursor,
      hasMore: cursorSource.hasMore,
    };
  }

  function applyFirstHistoryPage(page, preserveTail) {
    if (preserveTail) {
      mergeFirstHistoryPage(page);
    } else {
      historyTailLoaded = false;
      historyState = page;
    }
    historyLoaded = true;
  }

  async function reloadHistoryFirstPage(api, options = {}) {
    historyGen += 1;
    const gen = historyGen;
    const page = await fetchHistoryPage(api, null);
    if (gen !== historyGen) {
      return;
    }
    applyFirstHistoryPage(page, Boolean(options?.preserveTail));
  }

  function mergeHistoryPage(nextPage, api) {
    if (!nextPage.ok) {
      api.showToast?.(
        `Could not load more history${nextPage.status ? ` (HTTP ${nextPage.status})` : ""}. Try again.`,
        "error",
      );
      return;
    }
    historyTailLoaded = true;
    historyState = {
      ok: true,
      entries: mergeDeduplicatedHistory(historyState.entries, nextPage.entries),
      nextCursor: nextPage.nextCursor,
      hasMore: nextPage.hasMore,
    };
  }

  async function loadMoreHistory(api, onRerender) {
    if (historyLoadingMore || !historyState?.hasMore || !historyState.nextCursor) {
      return;
    }
    const gen = historyGen;
    historyLoadingMore = true;
    onRerender();
    try {
      const nextPage = await fetchHistoryPage(api, historyState.nextCursor);
      if (gen === historyGen) {
        mergeHistoryPage(nextPage, api);
      }
    } finally {
      historyLoadingMore = false;
      (gen === historyGen ? onRerender : lastBackgroundRerender)?.();
    }
  }

  function invalidateHousekeeping() {
    if (!lastApi || (!oldCredsLoaded && !historyLoaded)) {
      return Promise.resolve();
    }
    if (invalidationInFlight) {
      invalidationQueued = true;
      return Promise.resolve();
    }
    invalidationInFlight = true;
    const tasks = [];
    if (oldCredsLoaded) {
      tasks.push(reloadOldCreds(lastApi));
    }
    if (historyLoaded) {
      tasks.push(reloadHistoryFirstPage(lastApi, { preserveTail: true }));
    }
    return Promise.all(tasks)
      .then(() => {
        lastBackgroundRerender?.();
      })
      .catch(() => null)
      .finally(() => {
        invalidationInFlight = false;
        if (invalidationQueued) {
          invalidationQueued = false;
          void invalidateHousekeeping();
        }
      });
  }

  function buildCleanupFooter(entries, list, api, onRerender) {
    const foot = el("div", "cleanup-foot");
    const countLabel = el("span", "muted cleanup-count");
    const deleteActionKey = "accounts:delete-old-creds";
    let deleting = Boolean(api?.isActionInFlight?.(deleteActionKey));

    const delBtn = el("button", "btn danger sm");
    delBtn.type = "button";
    delBtn.dataset.actionKey = deleteActionKey;
    const setDeleteBusy = (busy) => {
      deleting = busy;
      delBtn.replaceChildren();
      if (busy) {
        delBtn.setAttribute("aria-busy", "true");
        const spin = el("span", "spinner");
        spin.setAttribute("aria-hidden", "true");
        delBtn.appendChild(spin);
      } else {
        delBtn.removeAttribute("aria-busy");
      }
      delBtn.appendChild(el("span", null, "Delete selected"));
    };
    setDeleteBusy(deleting);

    function currentSelectedCount() {
      const checkedCount = list.querySelectorAll
        ? list.querySelectorAll("input:checked").length
        : selectedOldCredPaths.size;
      return checkedCount || selectedOldCredPaths.size;
    }

    function updateCount() {
      const count = currentSelectedCount();
      countLabel.textContent = `${count} selected`;
      const noneSelected = count === 0;
      delBtn.toggleAttribute("data-base-disabled", noneSelected);
      delBtn.disabled = noneSelected || deleting;
      delBtn.title = noneSelected
        ? "Select files to delete"
        : `Delete ${pluralize(count, "selected old credential file")}`;
    }

    delBtn.addEventListener("click", async () => {
      const chosen = collectSelectedOldCreds(list, entries, selectedOldCredPaths);
      const paths = chosen.map((entry) => entry.path);
      if (!paths.length) {
        api.showToast("Select files to delete first.", "error");
        return;
      }
      const ask = api.confirm || confirmAction;
      const ok = await ask({
        title: `Delete ${pluralize(chosen.length, "old credential file")}?`,
        body: oldCredentialQuestion(chosen),
        confirmLabel: chosen.length === 1 ? "Delete file" : "Delete files",
        tone: "danger",
      });
      if (!ok) {
        return;
      }
      setDeleteBusy(true);
      updateCount();
      try {
        if (await submitDeleteOldCreds(api, paths, deleteActionKey)) {
          await reloadOldCreds(api);
        }
      } finally {
        setDeleteBusy(false);
        updateCount();
        onRerender();
      }
    });

    updateCount();
    foot.appendChild(countLabel);
    foot.appendChild(delBtn);
    return { foot, updateCount };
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
        loadBtn.setAttribute("aria-busy", "true");
        try {
          await reloadOldCreds(api);
        } finally {
          loadBtn.disabled = false;
          loadBtn.removeAttribute("aria-busy");
          onRerender();
        }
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
    list.dataset.scrollKey = "accounts-cleanup-list";
    const readMsg = oldCredentialReadLine(oldCreds);
    if (readMsg) {
      list.appendChild(el("li", "muted", readMsg));
    }
    const entries = Array.isArray(oldCreds) ? oldCreds : [];
    const { foot, updateCount } = buildCleanupFooter(entries, list, api, onRerender);
    for (const entry of entries) {
      list.appendChild(buildCleanupItem(entry, selectedOldCredPaths, updateCount));
    }
    card.appendChild(list);

    if (entries.length) {
      updateCount();
      card.appendChild(foot);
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
        loadBtn.setAttribute("aria-busy", "true");
        try {
          await reloadHistoryFirstPage(api);
        } finally {
          loadBtn.disabled = false;
          loadBtn.removeAttribute("aria-busy");
          onRerender();
        }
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
    list.dataset.scrollKey = "accounts-history-list";

    const toolbar = el("div", "history-toolbar");
    const filterInput = el("input", "history-filter-input");
    filterInput.type = "search";
    filterInput.setAttribute("data-focus-key", "accounts-history-filter");
    filterInput.placeholder = "Filter by role, account, or org";
    filterInput.setAttribute("aria-label", "Filter role activity log");
    filterInput.value = historyFilter;

    const refreshHistoryList = () => {
      if (typeof document === "undefined") {
        return;
      }
      list.replaceChildren();
      populateHistoryList(list, historyState, historyFilter, () => {
        clearTimeout(historyFilterTimer ?? undefined);
        historyFilter = "";
        filterInput.value = "";
        refreshHistoryList();
        filterInput.focus?.({ preventScroll: true });
      });
    };

    filterInput.addEventListener("input", () => {
      historyFilter = filterInput.value;
      clearTimeout(historyFilterTimer ?? undefined);
      historyFilterTimer = setTimeout(refreshHistoryList, HISTORY_FILTER_DEBOUNCE_MS);
    });
    toolbar.appendChild(filterInput);
    card.appendChild(toolbar);

    refreshHistoryList();
    card.appendChild(list);

    if (historyState?.ok && historyState.hasMore && historyState.nextCursor) {
      const foot = el("div", "history-foot");
      const moreBtn = actionButton(
        historyLoadingMore ? "Loading..." : "Load more",
        "btn secondary sm",
        () => {
          void loadMoreHistory(api, onRerender);
        },
      );
      moreBtn.disabled = historyLoadingMore;
      foot.appendChild(moreBtn);
      card.appendChild(foot);
    }
    return card;
  }

  function render(ctx) {
    clearTimeout(historyFilterTimer ?? undefined);
    const {
      dashboard,
      sides,
      state,
      policy,
      api,
      onStateChange,
      onInspect,
      onAddAccount,
      onRerender,
      onBackgroundRerender,
      filterFlyoutOpen,
    } = ctx;
    lastApi = api;
    lastBackgroundRerender = onBackgroundRerender || onRerender;
    const accounts = dashboard.accounts || [];
    const at = new Date(dashboard.capturedAt).getTime();
    const counts = filterCounts(accounts, at, dashboard, policy);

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
    actions.appendChild(iconTextButton("Add an account", "plus", "btn primary sm", onAddAccount));
    header.appendChild(actions);
    root.appendChild(header);

    const toolbar = el("div", "view-toolbar");
    toolbar.appendChild(
      buildSearchBox(state, onStateChange, {
        focusKey: "accounts-search",
        placeholder: "Search accounts, emails, or notes (/)",
        label: "Search accounts directory",
      }),
    );

    const controls = el("div", "toolbar-controls");
    controls.appendChild(buildStatusChips(state, counts, onStateChange));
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

    const items = buildArrangedItems(accounts, state, at, dashboard, policy);
    root.appendChild(
      renderLedgerGrid({
        items,
        dashboard,
        sides,
        state,
        policy,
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

  return { render, invalidateHousekeeping };
}
