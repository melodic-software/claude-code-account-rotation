const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const test = require("node:test");

const {
  attachAppActions,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/boot.js");
const { loadMod, WWWROOT, withFakeDom } = require("./fleet-test-harness.js");

function jsonRes(body, status = 200) {
  return {
    ok: status >= 200 && status < 300,
    status,
    text: async () => JSON.stringify(body),
  };
}

const BOOT_RESPONSES = {
  "/api/dashboard": { accounts: [{ email: "a@example.com", roster: { alias: "A" } }] },
  "/api/sides": [{ side: "wsl", online: true }],
  "/api/browser-profiles": [],
  "/api/remote-control": { running: false },
  "/api/refresh": {},
};

const APP_SOURCE = fs
  .readFileSync(path.join(WWWROOT, "app.js"), "utf8")
  .replace(
    'import("/modules/boot.js")',
    "Promise.resolve({ attachAppActions: __attachAppActions, startApp(rt) { __capture(rt); } })",
  );
const runApp = new Function(
  "document",
  "window",
  "fetch",
  "setInterval",
  "clearInterval",
  "setTimeout",
  "clearTimeout",
  "__capture",
  "__attachAppActions",
  APP_SOURCE,
);

function makeAppHarness(fetchHandler, confirmAnswers = []) {
  const state = {
    toasts: [],
    confirms: [],
    openedSessions: [],
    stoppedCalls: [],
    connStates: [],
    clearedIntervals: [],
    documentListeners: new Set(),
    api: null,
  };
  const toastEl = {
    hidden: true,
    replaceChildren() {},
    setAttribute() {},
    textContent: "",
  };
  const shellEl = { hidden: true };
  const doc = {
    hidden: false,
    documentElement: { setAttribute() {}, getAttribute: () => null },
    body: { firstChild: null, insertBefore() {} },
    getElementById(id) {
      if (id === "toast") {
        return toastEl;
      }
      return id === "app-shell" ? shellEl : null;
    },
    querySelector(sel) {
      return sel === 'meta[name="ccar-instance-token"]' ? { getAttribute: () => "tok-123" } : null;
    },
    addEventListener: (_type, fn) => state.documentListeners.add(fn),
    removeEventListener: (_type, fn) => state.documentListeners.delete(fn),
  };
  const win = {
    localStorage: null,
    location: { hash: "", pathname: "/", search: "" },
    history: { replaceState() {} },
    addEventListener() {},
    removeEventListener() {},
  };
  let booted = false;
  const fakeFetch = async (url, opts) => {
    if (!booted && Object.hasOwn(BOOT_RESPONSES, url)) {
      return jsonRes(BOOT_RESPONSES[url]);
    }
    return fetchHandler(url, opts);
  };
  runApp(
    doc,
    win,
    fakeFetch,
    () => 42,
    (id) => state.clearedIntervals.push(id),
    () => 99,
    () => {},
    (rt) => {
      state.api = rt.api;
      state.api.setHooks({
        confirmAction: async (opts) => {
          state.confirms.push(opts);
          return confirmAnswers.length ? confirmAnswers.shift() : true;
        },
        pushToast: (_host, text, kind) => state.toasts.push({ text, kind }),
        onOpenLoginSession: (email, session) => state.openedSessions.push({ email, session }),
        onStopped: (sides, restart) => state.stoppedCalls.push({ sides, restart }),
        onConnectionState: (ok, reason) => state.connStates.push({ ok, reason }),
        onDashboard: () => {},
      });
    },
    attachAppActions,
  );
  return {
    state,
    async ready() {
      await Array.from({ length: 10 }).reduce(
        (chain) => chain.then(() => new Promise((r) => setImmediate(r))),
        Promise.resolve(),
      );
      booted = true;
      state.toasts.length = 0;
      state.confirms.length = 0;
      state.connStates.length = 0;
      return state.api;
    },
  };
}

function defaultBootstrapFetch(url) {
  if (url === "/api/dashboard") {
    return jsonRes({ accounts: [] });
  }
  if (url === "/api/sides") {
    return jsonRes([]);
  }
  if (url === "/api/remote-control") {
    return jsonRes({ running: false });
  }
  return null;
}

function afterBoot(handler) {
  return async (url) => defaultBootstrapFetch(url) ?? handler(url);
}

test("switchTo and switchSide handle needsAdditionalSession confirm and cancel paths", async () => {
  const confirmed = makeAppHarness(
    afterBoot((url) => {
      if (url.endsWith("/switch")) {
        return jsonRes({ needsAdditionalSession: true, message: "No idle session" }, 409);
      }
      if (url.endsWith("/sessions/login")) {
        return jsonRes({ id: "sess-add" });
      }
      throw new Error(`unexpected ${url}`);
    }),
    [true, true],
  );
  const api = await confirmed.ready();
  await api.switchTo("a@example.com");
  await api.switchSide("wsl", "a@example.com");
  assert.equal(confirmed.state.openedSessions.length, 2);
  assert.equal(confirmed.state.toasts.length, 0);
  assert.equal(api.isBusy(), false);

  const cancelled = makeAppHarness(
    afterBoot((url) => {
      if (url.endsWith("/switch")) {
        return jsonRes({ needsAdditionalSession: true, message: "No idle session" }, 409);
      }
      throw new Error(`unexpected ${url}`);
    }),
    [false, false],
  );
  const api2 = await cancelled.ready();
  await api2.switchTo("a@example.com");
  await api2.switchSide("wsl", "a@example.com");
  assert.equal(cancelled.state.openedSessions.length, 0);
  assert.deepEqual(cancelled.state.toasts, [
    { text: "Refused: No idle session", kind: "error" },
    { text: "Refused: No idle session", kind: "error" },
  ]);
});

test("releaseSide handles ForeignFamily quarantine confirm, retry failure, and cancel", async () => {
  const okCase = makeAppHarness(
    afterBoot((url) => {
      if (url === "/api/sides/wsl/release") {
        return jsonRes({ refusal: "ForeignFamily", message: "Superseded family" }, 409);
      }
      if (url === "/api/sides/wsl/release?quarantineForeignFamily=true") {
        return jsonRes({ side: "wsl", quarantinedAt: "2026-01-01" });
      }
      throw new Error(`unexpected ${url}`);
    }),
    [true, true],
  );
  await (await okCase.ready()).releaseSide("wsl", "a@example.com");
  assert.deepEqual(okCase.state.toasts, [
    {
      text: "The wsl side holds nothing; a superseded family was quarantined at 2026-01-01",
      kind: "warn",
    },
  ]);

  const failCase = makeAppHarness(
    afterBoot((url) => {
      if (url === "/api/sides/wsl/release") {
        return jsonRes({ refusal: "ForeignFamily", message: "Superseded family" }, 409);
      }
      return jsonRes({ message: "Quarantine failed" }, 500);
    }),
    [true, true],
  );
  await (await failCase.ready()).releaseSide("wsl", "a@example.com");
  assert.deepEqual(failCase.state.toasts, [{ text: "Refused: Quarantine failed", kind: "error" }]);

  const cancelCase = makeAppHarness(
    afterBoot(() => jsonRes({ refusal: "ForeignFamily", message: "Superseded family" }, 409)),
    [true, false],
  );
  await (await cancelCase.ready()).releaseSide("wsl", "a@example.com");
  assert.deepEqual(cancelCase.state.toasts, [
    { text: "Refused: Superseded family", kind: "error" },
  ]);
});

test("startLogin handles HeldByOtherSide supersede confirm, retry failure, and cancel", async () => {
  const okCase = makeAppHarness(
    async (url) => {
      if (url === "/api/accounts/a%40example.com/login") {
        return jsonRes({ refusal: "HeldByOtherSide", message: "Held on wsl" }, 409);
      }
      if (url === "/api/accounts/a%40example.com/login?supersede=true") {
        return jsonRes({ id: "sup-1" });
      }
      throw new Error(`unexpected ${url}`);
    },
    [true],
  );
  await (await okCase.ready()).startLogin("a@example.com");
  assert.deepEqual(okCase.state.openedSessions, [
    { email: "a@example.com", session: { id: "sup-1" } },
  ]);
  assert.equal(okCase.state.toasts.length, 0);

  const failCase = makeAppHarness(
    async (url) => {
      if (url === "/api/accounts/a%40example.com/login") {
        return jsonRes({ refusal: "HeldByOtherSide", message: "Held on wsl" }, 409);
      }
      return jsonRes({ message: "Supersede rejected" }, 409);
    },
    [true],
  );
  await (await failCase.ready()).startLogin("a@example.com");
  assert.deepEqual(failCase.state.toasts, [{ text: "Refused: Supersede rejected", kind: "error" }]);

  const cancelCase = makeAppHarness(
    async () => jsonRes({ refusal: "HeldByOtherSide", message: "Held on wsl" }, 409),
    [false],
  );
  await (await cancelCase.ready()).startLogin("a@example.com");
  assert.deepEqual(cancelCase.state.toasts, [{ text: "Refused: Held on wsl", kind: "error" }]);
});

test("startLogin and startTokenFamilyLogin offer to cancel and replace on LoginInProgress", async () => {
  const familyReplace = makeAppHarness(
    async (url) => {
      if (url === "/api/accounts/a%40example.com/sessions/login") {
        return jsonRes({ refusal: "LoginInProgress", message: "token family login running" }, 409);
      }
      if (url === "/api/accounts/a%40example.com/sessions/login?replace=true") {
        return jsonRes({ id: "fam-2", sessionFamily: "s2" });
      }
      throw new Error(`unexpected ${url}`);
    },
    [true],
  );
  await (await familyReplace.ready()).startTokenFamilyLogin("a@example.com");
  assert.deepEqual(familyReplace.state.openedSessions, [
    { email: "a@example.com", session: { id: "fam-2", sessionFamily: "s2" } },
  ]);
  assert.equal(familyReplace.state.toasts.length, 0);

  const familyDeclined = makeAppHarness(
    async () => jsonRes({ refusal: "LoginInProgress", message: "token family login running" }, 409),
    [false],
  );
  await (await familyDeclined.ready()).startTokenFamilyLogin("a@example.com");
  assert.deepEqual(familyDeclined.state.toasts, [
    { text: "Refused: token family login running", kind: "error" },
  ]);

  const loginReplace = makeAppHarness(
    async (url) => {
      if (url === "/api/accounts/a%40example.com/login") {
        return jsonRes({ refusal: "LoginInProgress", message: "login already running" }, 409);
      }
      if (url === "/api/accounts/a%40example.com/login?replace=true") {
        return jsonRes({ id: "log-2" });
      }
      throw new Error(`unexpected ${url}`);
    },
    [true],
  );
  await (await loginReplace.ready()).startLogin("a@example.com");
  assert.deepEqual(loginReplace.state.openedSessions, [
    { email: "a@example.com", session: { id: "log-2" } },
  ]);
});

test("removeAccount handles LogoutFailed, StoredKeyKept, prototype-name refusal, and null body", async () => {
  const logoutCase = makeAppHarness(
    afterBoot((url) => {
      if (url === "/api/accounts/a%40example.com") {
        return jsonRes({ refusal: "LogoutFailed", message: "CLI logout failed" }, 409);
      }
      return jsonRes({ warning: "Token may remain active" });
    }),
    [true, true],
  );
  await (await logoutCase.ready()).removeAccount("a@example.com");
  assert.deepEqual(logoutCase.state.toasts, [
    { text: "a@example.com removed. Token may remain active", kind: "warn" },
  ]);

  const keptCase = makeAppHarness(
    afterBoot((url) => {
      if (url === "/api/accounts/a%40example.com") {
        return jsonRes({ refusal: "StoredKeyKept", message: "Key kept" }, 409);
      }
      return jsonRes({ warning: "Key left in store" });
    }),
    [true, true],
  );
  await (await keptCase.ready()).removeAccount("a@example.com");
  assert.deepEqual(keptCase.state.toasts, [
    { text: "a@example.com removed. Key left in store", kind: "warn" },
  ]);

  const edgeCase = makeAppHarness(
    afterBoot(() => jsonRes({ refusal: "toString", message: "Proto refusal" }, 409)),
    [true],
  );
  await (await edgeCase.ready()).removeAccount("a@example.com");
  assert.equal(edgeCase.state.confirms.length, 1);
  assert.deepEqual(edgeCase.state.toasts, [{ text: "Refused: Proto refusal", kind: "error" }]);

  const nullBodyCase = makeAppHarness(
    afterBoot(() => ({ ok: false, status: 500, text: async () => "null" })),
    [true],
  );
  await (await nullBodyCase.ready()).removeAccount("a@example.com");
  assert.deepEqual(nullBodyCase.state.toasts, [{ text: "Refused: unknown reason", kind: "error" }]);
});

test("removeAccount claims a logout only when the server ran one, and adds only a warning it sent", async () => {
  const removedToast = async (...answers) => {
    const { state, ready } = makeAppHarness(async (url) =>
      url.startsWith("/api/accounts/") ? answers.shift() : defaultBootstrapFetch(url),
    );
    await (await ready()).removeAccount("a@example.com");
    return state.toasts;
  };
  const removed = { text: "a@example.com removed", kind: "ok" };
  assert.deepEqual(await removedToast(jsonRes({ loggedOut: true, warning: null })), [
    { text: "a@example.com removed and logged out", kind: "ok" },
  ]);
  assert.deepEqual(await removedToast(jsonRes({ loggedOut: false, warning: null })), [removed]);
  assert.deepEqual(
    await removedToast(
      jsonRes({ refusal: "LogoutFailed", message: "CLI logout failed" }, 409),
      jsonRes({ loggedOut: false, warning: null }),
    ),
    [removed],
  );
});

test("stopService returns a settled promise and refresh formats non-Error throws", async () => {
  const okStop = makeAppHarness(
    async (url) => {
      if (url === "/api/stop") {
        return jsonRes({ sides: ["wsl"] });
      }
      throw new Error(`unexpected ${url}`);
    },
    [true],
  );
  const api = await okStop.ready();
  assert.equal(okStop.state.documentListeners.size, 1);
  await api.stopService();
  assert.equal(okStop.state.documentListeners.size, 0);
  assert.deepEqual(okStop.state.clearedIntervals, [42]);
  assert.equal(okStop.state.stoppedCalls.length, 1);
  assert.equal(api.isBusy(), false);

  const errStop = makeAppHarness(
    async (url) => {
      if (url === "/api/stop") {
        return jsonRes({ message: "Busy" }, 409);
      }
      if (url === "/api/dashboard") {
        return Promise.reject("offline string");
      }
      throw new Error(`unexpected ${url}`);
    },
    [true],
  );
  const api2 = await errStop.ready();
  await api2.stopService();
  assert.deepEqual(errStop.state.toasts, [{ text: "Refused: Busy", kind: "error" }]);
  assert.equal(api2.isBusy(), false);
  await api2.refresh(false);
  assert.deepEqual(errStop.state.connStates, [{ ok: false, reason: "offline string" }]);
});

test("fleet strip renders local and secondary sides with distinct keys and weekly pace meters", async () => {
  const mod = await loadMod("fleet-strip.js");
  const makeAcc = (email, limits, isLive = false) => ({
    email,
    isLive,
    canSwitchHere: !isLive,
    offeredTo: [],
    roster: { alias: email.split("@")[0], ciRoles: [] },
    usage: { limits },
  });
  const baseLimits = [
    {
      kind: "weekly_all",
      label: "7-day",
      percent: 40,
      known: true,
      capturedAt: "2026-06-01T12:00:00Z",
    },
    {
      kind: "session",
      label: "5-hour",
      percent: 20,
      known: true,
      capturedAt: "2026-06-01T12:00:00Z",
    },
  ];
  await withFakeDom(async () => {
    const strip = mod.renderFleetStrip({
      dashboard: {
        capturedAt: "2026-06-01T12:05:00Z",
        machineId: "workstation-01",
        machineLabel: "Workstation",
        localSide: "windows",
        accounts: [
          makeAcc("local@example.com", baseLimits, true),
          makeAcc("peer@example.com", baseLimits, false),
        ],
        alertThresholds: [],
      },
      sides: [{ side: "wsl", online: true, liveAccount: "peer@example.com" }],
      state: { showPaceTick: true },
      api: { isBusy: () => false },
      onInspect: () => {},
    });

    const chips = strip.findAll((n) => n.className.includes("side-chip "));
    assert.equal(chips.length, 2);
    assert.notEqual(chips[0].dataset.side, chips[1].dataset.side);
    assert.match(chips[0].collectText(), /Workstation · Win/);
    assert.match(chips[1].collectText(), /Workstation · WSL/);
    assert.equal(strip.findAll((n) => n.getAttribute("role") === "meter").length, 2);
  });
});

test("fleet view shortens 40-char build SHAs while preserving the full version in title", async () => {
  const fullVersion = "3.8.1+0123456789abcdef0123456789abcdef01234567";
  await withFakeDom(async () => {
    const mod = await loadMod("views/fleet-view.js");
    const root = mod.createFleetView().render({
      dashboard: {
        capturedAt: "2026-06-01T12:05:00Z",
        machineLabel: "Workstation",
        version: fullVersion,
        refresh: { inProgress: false, summary: "all up to date" },
        accounts: [],
        alerts: [],
        alertThresholds: [],
      },
      sides: [{ side: "wsl", online: true, version: fullVersion, liveAccount: "a@example.com" }],
      state: { showPaceTick: true },
      api: { isBusy: () => false, stopService: () => {}, releaseSide: () => {} },
      onInspect: () => {},
      onRerender: () => {},
      remoteControl: null,
    });
    const monoNodes = root.findAll((n) => n.className.includes("mono") && n.title === fullVersion);
    assert.equal(monoNodes.length, 2);
    for (const node of monoNodes) {
      assert.equal(node.textContent, "3.8.1+0123456");
    }
  });
});
