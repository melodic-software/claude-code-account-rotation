const test = require("node:test");
const assert = require("node:assert");
const {
  stateChip,
  loginLine,
  loginOffered,
  takeTokenFromHash,
  switchBlocked,
  headroom,
  recommended,
  switchPrompts,
  promptWording,
  uniqueName,
  renameLabel,
  nearestLimit,
  tier,
  asOf,
  usageAge,
  sentence,
  ciRoleBadges,
  removedCiRoles,
  changedCiTokenDate,
  ciTag,
  ciSecretBody,
  repairOffers,
  repairSecrets,
  remoteControlQuestion,
  switchedToast,
  historyLines,
  historyReadLines,
  assignableRoles,
  assignTargets,
  newRoleItem,
  ciPanelWords,
  catalogNotice,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

function limit(kind, percent, fields) {
  return Object.assign({ kind, percent, known: true, windowReset: false }, fields);
}

test("headroom runs both windows to 100% and reads the fuller one", () => {
  assert.strictEqual(
    headroom({ usage: { limits: [limit("session", 91), limit("weekly_all", 71)] } }),
    9,
  );
  assert.strictEqual(
    headroom({ usage: { limits: [limit("session", 12), limit("weekly_all", 100)] } }),
    0,
  );
});

test("headroom ignores the scoped window and rows that say nothing, and is null with no figure", () => {
  const limits = [
    limit("session", 40, { windowReset: true }),
    limit("weekly_all", null, { known: false }),
    limit("weekly_scoped", 99),
  ];
  assert.strictEqual(headroom({ usage: { limits } }), null);
  limits[1] = limit("weekly_all", 30);
  assert.strictEqual(headroom({ usage: { limits } }), 70);
});

const NOW = Date.parse("2026-10-02T20:00:00Z");

function minutesAgo(minutes) {
  return new Date(NOW - minutes * 60000).toISOString();
}

function card(email, fields, session, weekly, minutesOld) {
  return Object.assign(
    {
      email,
      isLive: false,
      standing: "usable",
      canSwitchHere: true,
      offeredTo: [],
      usage: {
        capturedAt: minutesAgo(minutesOld === undefined ? 5 : minutesOld),
        limits: [
          limit("session", session),
          limit("weekly_all", weekly),
          { kind: "weekly_scoped", percent: 100, known: true },
        ],
      },
    },
    fields,
  );
}

test("the recommended account is the first usable one in server order that the side may take", () => {
  const accounts = [
    card("a", { standing: "exhausted" }, 0, 100),
    card("b", { canSwitchHere: false }, 0, 0),
    card("c", {}, 0, 0),
    card("d", {}, 0, 0),
  ];
  assert.strictEqual(recommended(accounts, (account) => account.canSwitchHere, NOW).email, "c");
  assert.strictEqual(
    recommended(accounts, () => false, NOW),
    null,
  );
});

test("an account whose figures are past the stale threshold is never recommended, and a current one behind it is", () => {
  const accounts = [card("old@x", {}, 10, 20, 31), card("new@x", {}, 10, 20, 29)];
  assert.strictEqual(recommended(accounts, (account) => account.canSwitchHere, NOW).email, "new@x");
  assert.strictEqual(
    recommended([accounts[0]], (account) => account.canSwitchHere, NOW),
    null,
  );
});

test("one row read by another source past the threshold leaves the whole card unverified", () => {
  const account = card("a@x", {}, 10, 20, 5);
  account.usage.limits[1].capturedAt = minutesAgo(45);
  assert.strictEqual(
    recommended([account], () => true, NOW),
    null,
  );
});

test("a card with no dated 5-hour or 7-day figure is never recommended", () => {
  const account = card("a@x", {}, null, null);
  account.usage.limits[0].known = false;
  account.usage.limits[1].known = false;
  assert.strictEqual(
    recommended([account], () => true, NOW),
    null,
  );
});

function ultra(email, minutesOld) {
  const account = card(
    email,
    { hasCredentials: true, roster: null, refresh: { state: "read" } },
    null,
    0,
    minutesOld === undefined ? 1 : minutesOld,
  );
  account.usage.limits[0] = {
    kind: "session",
    label: "5-hour",
    percent: null,
    known: false,
    notApplicable: true,
    windowReset: false,
  };
  account.usage.limits[2].percent = 0;
  return account;
}

test("a card whose plan has no 5-hour window is recommended on current weekly figures and reads Usable now", () => {
  const account = ultra("ultra@example.com");
  assert.strictEqual(recommended([account], () => true, NOW).email, "ultra@example.com");
  assert.deepStrictEqual(sentence(account, NOW), { kind: "ok", text: "Usable now" });
});

test("a 5-hour row no source carried still blocks the recommendation when it is not marked not applicable (#188)", () => {
  const account = ultra("partial@example.com");
  account.usage.limits[0].notApplicable = false;
  assert.strictEqual(
    recommended([account], () => true, NOW),
    null,
  );
  assert.deepStrictEqual(sentence(account, NOW), {
    kind: "warn",
    text: "Not verified: 5-hour figure unknown",
  });
});

test("a not-applicable 5-hour row is only as current as the read that said so, and does not stand in for the 7-day row", () => {
  const old = ultra("old@example.com");
  old.usage.limits[0].capturedAt = minutesAgo(45);
  assert.strictEqual(
    recommended([old], () => true, NOW),
    null,
  );
  assert.strictEqual(usageAge(old, NOW), 45 * 60);
  const noWeekly = ultra("noweekly@example.com");
  noWeekly.usage.limits[1].known = false;
  assert.strictEqual(
    recommended([noWeekly], () => true, NOW),
    null,
  );
});

test("a current 5-hour figure with no 7-day figure is unverified: not recommended, not Usable now", () => {
  const account = card(
    "half@x",
    { hasCredentials: true, roster: null, refresh: { state: "read" } },
    10,
    null,
    1,
  );
  account.usage.limits[1].known = false;
  assert.strictEqual(
    recommended([account], () => true, NOW),
    null,
  );
  assert.deepStrictEqual(sentence(account, NOW), {
    kind: "warn",
    text: "Not verified: 7-day figure unknown",
  });
  const live = card("a@x", { isLive: true, canSwitchHere: false }, 100, 0);
  const prompts = switchPrompts([account, live], [], NOW);
  assert.deepStrictEqual(prompts, [{ side: null, from: "a@x", to: null, unverified: "half@x" }]);
  assert.match(
    promptWording(prompts[0], [account, live], NOW).text,
    /half is unverified, its 7-day figure unknown; refresh before switching\.$/,
  );
});

test("a stop at the limit with only stale accounts left names no target and says which account is unverified and how old", () => {
  const accounts = [
    card("old@x", {}, 0, 10, 125),
    card("a@x", { isLive: true, canSwitchHere: false }, 100, 0),
  ];
  const prompts = switchPrompts(accounts, [], NOW);
  assert.deepStrictEqual(prompts, [{ side: null, from: "a@x", to: null, unverified: "old@x" }]);
  assert.deepStrictEqual(promptWording(prompts[0], accounts, NOW), {
    text: "a is at its usage limit. No account to switch to has usage read in the last 30 min. old is unverified, figures 2 h 5 min old; refresh before switching.",
    button: null,
  });
});

test("the prompt for another side ranks a current account ahead of a stale one earlier in the server order", () => {
  const accounts = [
    card("old@x", { offeredTo: ["wsl"] }, 0, 0, 240),
    card("new@x", { offeredTo: ["wsl"] }, 0, 0, 1),
    card("w@x", { canSwitchHere: false, standing: "exhausted" }, 100, 0),
  ];
  assert.deepStrictEqual(
    switchPrompts(accounts, [{ side: "wsl", online: true, liveAccount: "w@x" }], NOW),
    [{ side: "wsl", from: "w@x", to: "new@x", unverified: null }],
  );
});

test("no prompt while the live account is under 100% on both windows and the server places it usable", () => {
  const accounts = [
    card("b@x", {}, 10, 10),
    card("a@x", { isLive: true, canSwitchHere: false }, 99, 99),
  ];
  assert.deepStrictEqual(switchPrompts(accounts, [], NOW), []);
});

test("the live account at 100% of either window prompts a switch to the first usable account this side can take", () => {
  for (const [session, weekly] of [
    [100, 5],
    [5, 100],
    [null, 100],
  ]) {
    const accounts = [
      card("c@x", { canSwitchHere: false }, 0, 0),
      card("b@x", {}, 0, 0),
      card("a@x", { isLive: true, canSwitchHere: false, standing: "exhausted" }, session, weekly),
    ];
    assert.deepStrictEqual(switchPrompts(accounts, [], NOW), [
      { side: null, from: "a@x", to: "b@x", unverified: null },
    ]);
  }
});

test("a prompt with no usable account left names no target", () => {
  const accounts = [
    card("b@x", { standing: "exhausted" }, 100, 0),
    card("a@x", { isLive: true, canSwitchHere: false }, 100, 0),
  ];
  assert.deepStrictEqual(switchPrompts(accounts, [], NOW), [
    { side: null, from: "a@x", to: null, unverified: null },
  ]);
});

test("another side at its limit prompts for an account offered to that side, and only while it answers", () => {
  const accounts = [
    card("b@x", {}, 0, 0),
    card("c@x", { offeredTo: ["wsl"] }, 0, 0),
    card("w@x", { canSwitchHere: false, standing: "exhausted" }, 100, 0),
  ];
  assert.deepStrictEqual(
    switchPrompts(accounts, [{ side: "wsl", online: true, liveAccount: "w@x" }], NOW),
    [{ side: "wsl", from: "w@x", to: "c@x", unverified: null }],
  );
  assert.deepStrictEqual(
    switchPrompts(accounts, [{ side: "wsl", online: false, liveAccount: "w@x" }], NOW),
    [],
  );
});

test("a limited card is never recommended or offered as a switch target, even ahead of a usable one", () => {
  const accounts = [
    card("l@x", { standing: "limited" }, 100, 0),
    card("u@x", {}, 0, 0),
    card("a@x", { isLive: true, canSwitchHere: false }, 100, 0),
  ];
  assert.strictEqual(recommended(accounts, (account) => account.canSwitchHere, NOW).email, "u@x");
  assert.deepStrictEqual(switchPrompts(accounts, [], NOW), [
    { side: null, from: "a@x", to: "u@x", unverified: null },
  ]);
});

test("a card at its Fable weekly limit is never recommended or offered by a prompt, on this side or another", () => {
  const accounts = [
    card("f@x", { standing: "model-limited", limitedModel: "Fable", offeredTo: ["wsl"] }, 0, 0),
    card("u@x", { offeredTo: ["wsl"] }, 0, 0),
    card("a@x", { isLive: true, canSwitchHere: false }, 100, 0),
    card("w@x", { canSwitchHere: false, standing: "exhausted" }, 100, 0),
  ];
  assert.strictEqual(recommended(accounts, (account) => account.canSwitchHere, NOW).email, "u@x");
  assert.deepStrictEqual(
    switchPrompts(accounts, [{ side: "wsl", online: true, liveAccount: "w@x" }], NOW),
    [
      { side: null, from: "a@x", to: "u@x", unverified: null },
      { side: "wsl", from: "w@x", to: "u@x", unverified: null },
    ],
  );
  assert.strictEqual(
    recommended([accounts[0]], () => true, NOW),
    null,
  );
});

test("a Fable row read longer ago than the threshold leaves the card unverified beside fresh 5-hour and 7-day rows", () => {
  const account = card("a@x", {}, 10, 10);
  account.usage.limits[2] = {
    kind: "weekly_scoped",
    percent: 99,
    known: true,
    capturedAt: minutesAgo(45),
  };
  assert.strictEqual(
    recommended([account], () => true, NOW),
    null,
  );
  account.usage.limits[2] = { kind: "weekly_scoped", percent: 0, known: false };
  assert.strictEqual(recommended([account], () => true, NOW).email, "a@x");
});

test("a live account at its Fable weekly limit prompts a switch to an account with Fable headroom", () => {
  const accounts = [
    card("f@x", { standing: "model-limited", limitedModel: "Fable" }, 0, 0),
    card("u@x", {}, 0, 0),
    card(
      "a@x",
      { isLive: true, canSwitchHere: false, standing: "model-limited", limitedModel: "Fable" },
      10,
      10,
    ),
  ];
  assert.deepStrictEqual(switchPrompts(accounts, [], NOW), [
    { side: null, from: "a@x", to: "u@x", unverified: null },
  ]);
});

test("a card at its Fable weekly limit says so with its reset instead of Usable now", () => {
  const account = card(
    "f@x",
    {
      standing: "model-limited",
      limitedModel: "Fable",
      nextResetAt: new Date(NOW + 3 * 3600 * 1000).toISOString(),
      hasCredentials: true,
      roster: null,
      refresh: { state: "read" },
    },
    0,
    0,
  );
  assert.deepStrictEqual(sentence(account, NOW), {
    kind: "crit",
    text: "Fable weekly limit reached, resets in 3 h 0 min",
  });
});

test("a 100% row whose window has reset raises no prompt", () => {
  const stale = card("a@x", { isLive: true, canSwitchHere: false }, 100, 5);
  stale.usage.limits[0].windowReset = true;
  assert.deepStrictEqual(switchPrompts([card("b@x", {}, 0, 0), stale], [], NOW), []);
});

test("windows that reset since an old read do not make the card current: it is not Usable now and not recommended", () => {
  const account = card(
    "a@x",
    { hasCredentials: true, roster: null, refresh: { state: "read" } },
    null,
    null,
    6 * 24 * 60,
  );
  account.usage.limits[0].windowReset = true;
  account.usage.limits[1].windowReset = true;
  assert.strictEqual(
    recommended([account], () => true, NOW),
    null,
  );
  assert.deepStrictEqual(sentence(account, NOW), {
    kind: "warn",
    text: "Was usable; read 6 d ago, may be out of date",
  });
});

function history() {
  const calls = [];
  return { calls, replaceState: (...args) => calls.push(args) };
}

test("a #t= fragment yields the token and is removed from the URL", () => {
  const hist = history();
  const token = takeTokenFromHash({ hash: "#t=abc", pathname: "/", search: "?x=1" }, hist);
  assert.strictEqual(token, "abc");
  assert.deepStrictEqual(hist.calls, [[null, "", "/?x=1"]]);
});

test("a percent-encoded token is decoded", () => {
  const hist = history();
  assert.strictEqual(
    takeTokenFromHash({ hash: "#t=a%2Db_c", pathname: "/", search: "" }, hist),
    "a-b_c",
  );
});

test("a fragment that does not decode is removed and yields nothing", () => {
  const hist = history();
  assert.strictEqual(
    takeTokenFromHash({ hash: "#t=%E0%A4%A", pathname: "/", search: "" }, hist),
    "",
  );
  assert.strictEqual(hist.calls.length, 1);
});

test("a running refresh pass does not disable Switch", () => {
  const account = { canSwitchHere: true };
  assert.strictEqual(
    switchBlocked(account, { banner: null, refresh: { inProgress: true } }, false),
    false,
  );
  assert.strictEqual(
    switchBlocked(account, { banner: "reconciling", refresh: { inProgress: false } }, false),
    true,
  );
  assert.strictEqual(
    switchBlocked(account, { banner: null, refresh: { inProgress: false } }, true),
    true,
  );
});

test("no fragment, or another one, yields nothing and leaves the URL alone", () => {
  for (const hash of ["", "#", "#other=abc"]) {
    const hist = history();
    assert.strictEqual(takeTokenFromHash({ hash, pathname: "/", search: "" }, hist), "");
    assert.strictEqual(hist.calls.length, 0);
  }
});

test("usage tiers follow the statusline: green, then yellow from 50, orange from 75, red from 90", () => {
  assert.deepStrictEqual([0, 49, 50, 74, 75, 89, 90, 100].map(tier), [
    "ok",
    "ok",
    "warn",
    "warn",
    "high",
    "high",
    "crit",
    "crit",
  ]);
});

test("the near-limit sentence names the fuller window, and a tie names the 7-day", () => {
  const near = (session, weekly) =>
    nearestLimit([
      limit("session", session),
      limit("weekly_all", weekly),
      limit("weekly_scoped", 99),
    ]);
  assert.strictEqual(near(81, 92).kind, "weekly_all");
  assert.strictEqual(near(95, 80).kind, "session");
  assert.strictEqual(near(80, 80).kind, "weekly_all");
  assert.strictEqual(near(80, 10).kind, "session");
  assert.strictEqual(near(60, 10), null);
  const reset = nearestLimit([
    limit("session", 80),
    limit("weekly_all", 95, { windowReset: true }),
  ]);
  assert.strictEqual(reset.kind, "session");
  assert.strictEqual(
    nearestLimit([limit("session", null, { known: false }), limit("weekly_all", 85)]).kind,
    "weekly_all",
  );
  assert.strictEqual(nearestLimit([limit("session", null), limit("weekly_all", null)]), null);
});

test("a name another account shares gives way to the address, in buttons and in the prompt", () => {
  const accounts = [
    card("pat@example.com", { isLive: true, canSwitchHere: false }, 100, 0),
    card("pat@example.org", {}, 0, 0),
    card("lee@example.com", { roster: { alias: "Lee" } }, 0, 0),
  ];
  assert.strictEqual(uniqueName(accounts[1], accounts), "pat@example.org");
  assert.strictEqual(uniqueName(accounts[2], accounts), "Lee");
  assert.strictEqual(uniqueName(accounts[1], accounts.slice(1)), "pat");
  const cased = [card("pat@example.net", { roster: { alias: "Pat" } }, 0, 0), accounts[1]];
  assert.strictEqual(uniqueName(cased[0], cased), "pat@example.net");
  assert.strictEqual(uniqueName(cased[1], cased), "pat@example.org");
  const four = ["com", "org", "net", "io"].map((tld) =>
    card(`pat@example.${tld}`, { roster: {} }, 0, 0),
  );
  assert.deepStrictEqual(
    four.map((account) => renameLabel(account, four)),
    [
      "Rename pat@example.com",
      "Rename pat@example.org",
      "Rename pat@example.net",
      "Rename pat@example.io",
    ],
  );
  assert.strictEqual(renameLabel(accounts[2], accounts), "Rename Lee");
  assert.deepStrictEqual(
    promptWording({ side: "wsl", from: "pat@example.com", to: "pat@example.org" }, accounts),
    {
      text: "wsl side: pat@example.com is at its usage limit.",
      button: "Switch now to pat@example.org",
    },
  );
  assert.deepStrictEqual(
    promptWording({ side: null, from: "lee@example.com", to: null }, accounts),
    {
      text: "Lee is at its usage limit. No other account has headroom.",
      button: null,
    },
  );
});

function readCard(minutesOld, session, weekly) {
  const capturedAt = new Date(NOW - minutesOld * 60000).toISOString();
  return {
    email: "a@x",
    isLive: false,
    hasCredentials: true,
    standing: "usable",
    roster: null,
    refresh: { state: "read" },
    usage: {
      source: "refresh",
      capturedAt,
      limits: [
        limit("session", session),
        limit("weekly_all", weekly),
        { kind: "weekly_scoped", known: false, percent: null },
      ],
    },
  };
}

test("every as-of line says how old its figure is", () => {
  const line = asOf(new Date(NOW - 7 * 60000).toISOString(), "refresh", NOW);
  assert.match(line, /^as of .+, 7 min ago via refresh$/);
});

test("a figure older than half an hour says it may be out of date", () => {
  assert.match(
    asOf(new Date(NOW - 31 * 60000).toISOString(), "snapshot", NOW),
    /, 31 min ago via snapshot; may be out of date$/,
  );
  assert.doesNotMatch(
    asOf(new Date(NOW - 29 * 60000).toISOString(), "snapshot", NOW),
    /out of date/,
  );
});

test("a card never reads Usable now on a stale figure", () => {
  assert.deepStrictEqual(sentence(readCard(5, 10, 20), NOW), { kind: "ok", text: "Usable now" });
  assert.deepStrictEqual(sentence(readCard(45, 10, 20), NOW), {
    kind: "warn",
    text: "Was usable; read 45 min ago, may be out of date",
  });
  assert.match(
    sentence(readCard(45, 80, 20), NOW).text,
    /^Near the .+; read 45 min ago, may be out of date$/,
  );
});

test("the oldest figure behind the standing dates the card, a row from another source by its own time", () => {
  const account = readCard(5, 10, 20);
  account.usage.limits[1].capturedAt = new Date(NOW - 50 * 60000).toISOString();
  assert.strictEqual(usageAge(account, NOW), 50 * 60);
  account.usage.limits[1].windowReset = true;
  assert.strictEqual(usageAge(account, NOW), 50 * 60);
  account.usage.limits[1].known = false;
  assert.strictEqual(usageAge(account, NOW), 5 * 60);
});

const AUTOMATIONS = {
  name: "AUTOMATIONS",
  prefix: "AUTOMATIONS",
  repository: null,
  organization: "octo",
  tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN",
  keySecret: "AUTOMATIONS_CLAUDE_API_KEY",
  tokenSetOn: "2026-01-01",
  tokenSetAt: "2026-01-01T10:00:00+00:00",
  keySetOn: "2026-01-02",
  keySetAt: null,
};
const LEGACY_LANE_ONE = {
  name: "legacy (review lanes)",
  prefix: "",
  repository: "octo/lane-one",
  organization: null,
  tokenSecret: "CLAUDE_CODE_OAUTH_TOKEN",
  keySecret: null,
  tokenSetOn: "2026-01-01",
  tokenSetAt: null,
  keySetOn: null,
  keySetAt: null,
};

test("ciRoleBadges names the role and its halves and counts the token down to the one-year expiry", () => {
  const roster = { ciTokenGeneratedOn: "2026-01-01", ciRoles: [AUTOMATIONS] };
  assert.deepStrictEqual(ciRoleBadges(roster, Date.parse("2026-06-01T00:00:00Z")), [
    {
      kind: "ok",
      text: "automations · token+key",
      title:
        "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN and AUTOMATIONS_CLAUDE_API_KEY in org octo. Key set 2026-01-02. Token generated 2026-01-01; expires about 2027-01-01.",
    },
  ]);
  assert.strictEqual(
    ciRoleBadges(roster, Date.parse("2026-12-12T00:00:00Z"))[0].text,
    "automations · token+key · 20 d left",
  );
  assert.strictEqual(ciRoleBadges(roster, Date.parse("2026-12-12T00:00:00Z"))[0].kind, "warn");
  assert.strictEqual(ciRoleBadges(roster, Date.parse("2027-01-02T00:00:00Z"))[0].kind, "crit");
  const keyOnly = {
    ciRoles: [Object.assign({}, AUTOMATIONS, { tokenSetOn: null, tokenSetAt: null })],
  };
  assert.deepStrictEqual(ciRoleBadges(keyOnly, Date.parse("2027-06-01T00:00:00Z")), [
    {
      kind: "ok",
      text: "automations · key",
      title:
        "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN and AUTOMATIONS_CLAUDE_API_KEY in org octo. Key set 2026-01-02.",
    },
  ]);
});

test("a card with two roles shows two badges", () => {
  const roster = { ciTokenGeneratedOn: "2026-01-01", ciRoles: [AUTOMATIONS, LEGACY_LANE_ONE] };
  assert.deepStrictEqual(
    ciRoleBadges(roster, Date.parse("2026-06-01T00:00:00Z")).map((badge) => badge.text),
    ["automations · token+key", "legacy (review lanes) (lane-one) · token"],
  );
});

test("removedCiRoles sends only the unticked roles, each by its token secret and where, with no dates", () => {
  assert.deepStrictEqual(removedCiRoles([AUTOMATIONS, LEGACY_LANE_ONE], [true, false]), [
    { tokenSecret: "CLAUDE_CODE_OAUTH_TOKEN", repository: "octo/lane-one", organization: null },
  ]);
  assert.deepStrictEqual(removedCiRoles([AUTOMATIONS], [false]), [
    { tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", repository: null, organization: "octo" },
  ]);
});

test("removedCiRoles sends nothing when no role was unticked", () => {
  assert.strictEqual(removedCiRoles([AUTOMATIONS, LEGACY_LANE_ONE], [true, true]), null);
  assert.strictEqual(removedCiRoles([], []), null);
});

test("an Edit sends the CI token date only when the operator changed it", () => {
  assert.strictEqual(changedCiTokenDate({ ciTokenGeneratedOn: null }, ""), undefined);
  assert.strictEqual(
    changedCiTokenDate({ ciTokenGeneratedOn: "2026-01-01" }, "2026-01-01"),
    undefined,
  );
  assert.strictEqual(
    changedCiTokenDate({ ciTokenGeneratedOn: "2026-01-01" }, "2026-02-01"),
    "2026-02-01",
  );
  assert.strictEqual(changedCiTokenDate({ ciTokenGeneratedOn: "2026-01-01" }, ""), null);
  assert.strictEqual(changedCiTokenDate({ ciTokenGeneratedOn: null }, "2026-02-01"), "2026-02-01");
});

test("repairOffers offers each role whose token Check roles found unclaimed, and no other", () => {
  const check = {
    roles: [
      {
        name: "AUTOMATIONS",
        prefix: "AUTOMATIONS",
        organization: "octo",
        tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN",
        token: "unclaimed",
        key: "unclaimed",
      },
      {
        name: "INTAKE",
        prefix: "INTAKE",
        organization: "octo",
        tokenSecret: "INTAKE_CLAUDE_CODE_OAUTH_TOKEN",
        token: null,
        key: "unclaimed",
      },
      {
        name: "REVIEWS",
        prefix: "REVIEWS",
        organization: "octo",
        tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
        holder: "a@example.com",
        token: "ok",
        key: null,
      },
      {
        name: "EXTRA_TOKEN",
        prefix: "",
        organization: "octo",
        tokenSecret: "EXTRA_TOKEN",
        token: "unclaimed",
        key: null,
      },
    ],
  };
  assert.deepStrictEqual(repairOffers(check), [
    {
      label: "Record automations in org octo (AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN)",
      secret: { name: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" },
    },
    {
      label: "Record EXTRA_TOKEN in org octo (EXTRA_TOKEN)",
      secret: { name: "EXTRA_TOKEN", organization: "octo" },
    },
  ]);
  assert.deepStrictEqual(repairOffers(null), []);
});

test("repairOffers drops an unclaimed role an account on the dashboard has recorded since the check", () => {
  const check = {
    roles: [
      {
        name: "REVIEWS",
        prefix: "REVIEWS",
        organization: "octo",
        tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
        token: "unclaimed",
        key: null,
      },
      {
        name: "ISSUE_LANE",
        prefix: "ISSUE_LANE",
        organization: "octo",
        tokenSecret: "ISSUE_LANE_CLAUDE_CODE_OAUTH_TOKEN",
        token: "unclaimed",
        key: null,
      },
    ],
  };
  const accounts = [
    {
      email: "a@example.com",
      roster: {
        ciRoles: [
          {
            tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
            repository: null,
            organization: "OCTO",
          },
        ],
      },
    },
  ];
  assert.deepStrictEqual(
    repairOffers(check, accounts).map((offer) => offer.secret.name),
    ["ISSUE_LANE_CLAUDE_CODE_OAUTH_TOKEN"],
  );
});

test("repairSecrets sends the ticked offers and a typed secret once, or nothing", () => {
  const automations = { name: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" };
  const reviews = { name: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" };
  assert.deepStrictEqual(repairSecrets([automations], reviews), [automations, reviews]);
  assert.deepStrictEqual(
    repairSecrets([automations], {
      name: "automations_claude_code_oauth_token",
      organization: "OCTO",
    }),
    [automations],
  );
  assert.deepStrictEqual(repairSecrets([], reviews), [reviews]);
  assert.strictEqual(repairSecrets([], null), null);
});

test("ciSecretBody reads a repository by its slash, an organization without one, and blank as none", () => {
  assert.deepStrictEqual(ciSecretBody(" TOKEN ", " octo/lane-one "), {
    name: "TOKEN",
    repository: "octo/lane-one",
  });
  assert.deepStrictEqual(ciSecretBody("TOKEN", "octo"), { name: "TOKEN", organization: "octo" });
  assert.strictEqual(ciSecretBody("TOKEN", "  "), null);
  assert.strictEqual(ciSecretBody("", "octo"), null);
});

test("ciRoleBadges keeps a hand-set marker readable and is empty with no marker", () => {
  assert.deepStrictEqual(
    ciRoleBadges(
      { ciTokenGeneratedOn: "2026-09-01", ciRoles: [] },
      Date.parse("2026-10-01T00:00:00Z"),
    ).map((badge) => badge.text),
    ["CI token · 2026-09-01"],
  );
  assert.deepStrictEqual(
    ciRoleBadges({ ciTokenGeneratedOn: null, ciRoles: [] }, Date.parse("2026-10-01T00:00:00Z")),
    [],
  );
  assert.deepStrictEqual(ciRoleBadges(null, Date.parse("2026-10-01T00:00:00Z")), []);
  assert.deepStrictEqual(
    ciRoleBadges({ ciTokenGeneratedOn: "2026-09-01" }, Date.parse("2026-10-01T00:00:00Z")).map(
      (badge) => badge.text,
    ),
    ["CI token · 2026-09-01"],
  );
});

test("ciTag tags the side strip CI for a role or a hand-set marker, and nothing otherwise", () => {
  assert.strictEqual(
    ciTag({
      ciTokenGeneratedOn: null,
      ciRoles: [Object.assign({}, AUTOMATIONS, { tokenSetOn: null })],
    }),
    "CI",
  );
  assert.strictEqual(ciTag({ ciTokenGeneratedOn: "2026-09-01" }), "CI");
  assert.strictEqual(ciTag({ ciTokenGeneratedOn: null, ciRoles: [] }), null);
  assert.strictEqual(ciTag({ ciTokenGeneratedOn: null }), null);
  assert.strictEqual(ciTag(null), null);
});

test("Switch asks first only while the Remote Control task is running", () => {
  assert.strictEqual(
    remoteControlQuestion({ task: "claude-remote-control", running: true }, "Work"),
    "Switch to Work? Remote Control restarts under Work; live Remote Control sessions on this machine drop and reopen in Work's Claude app.",
  );
  assert.strictEqual(
    remoteControlQuestion({ task: "claude-remote-control", running: false }, "Work"),
    null,
  );
  assert.strictEqual(remoteControlQuestion({ task: null, running: false }, "Work"), null);
});

test("a Remote Control state that could not be read still asks, as a condition", () => {
  assert.strictEqual(
    remoteControlQuestion(null, "Work"),
    "Switch to Work? Remote Control's state could not be read. If it is running, it restarts under Work; live Remote Control sessions on this machine drop and reopen in Work's Claude app.",
  );
  assert.strictEqual(
    remoteControlQuestion(
      {
        task: "claude-remote-control",
        running: null,
        error: "schtasks.exe did not finish within 20 s",
      },
      "Work",
    ),
    remoteControlQuestion(null, "Work"),
  );
});

test("the switch toast says Remote Control restarted, and a restart that failed warns with its commands", () => {
  assert.deepStrictEqual(
    switchedToast({
      now: "b@example.com",
      parkedAs: "a@example.com",
      remoteControlRestarted: true,
    }),
    {
      text: "Switched to b@example.com; parked a@example.com. Remote Control restarted.",
      kind: "ok",
    },
  );
  const warned = switchedToast({
    now: "b@example.com",
    remoteControlWarning:
      "Remote Control was not restarted: denied; restart it by hand: Stop-ScheduledTask claude-remote-control; Start-ScheduledTask claude-remote-control",
  });
  assert.strictEqual(warned.kind, "warn");
  assert.match(warned.text, /Start-ScheduledTask claude-remote-control/);
  assert.deepStrictEqual(switchedToast({ now: "b@example.com" }), {
    text: "Switched to b@example.com",
    kind: "ok",
  });
});

test("a switch the CLI did not confirm warns with the reason instead of reading as a success", () => {
  assert.deepStrictEqual(
    switchedToast({
      now: "b@example.com",
      parkedAs: "a@example.com",
      cliError: "claude auth status reports no login",
    }),
    {
      text: "Switched to b@example.com; parked a@example.com. The CLI did not confirm the login: claude auth status reports no login; check /status",
      kind: "warn",
    },
  );
  assert.strictEqual(
    switchedToast({
      now: "b@example.com",
      cliError: "claude auth status reports no login",
      remoteControlWarning: "Remote Control was not restarted",
    }).text,
    "Switched to b@example.com. The CLI did not confirm the login: claude auth status reports no login; check /status. Remote Control was not restarted",
  );
  assert.strictEqual(
    switchedToast({
      now: "b@example.com",
      identityMismatchWarning: true,
      cliEmail: "c@example.com",
      remoteControlWarning: "Remote Control was not restarted",
    }).text,
    "Switched to b@example.com. The CLI reports c@example.com; check /status. Remote Control was not restarted",
  );
});

const {
  apiKeyBody,
  apiKeyBadge,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

test("a pasted API key is sent trimmed in the body, and a blank paste sends nothing", () => {
  assert.deepStrictEqual(apiKeyBody("  sk-ant-" + "api03-abc\n"), { key: "sk-ant-" + "api03-abc" });
  assert.strictEqual(apiKeyBody(" \t\n"), null);
  assert.strictEqual(apiKeyBody(""), null);
  assert.strictEqual(apiKeyBody(undefined), null);
});

test("a keepStoredKey toast names the key left when there is one and never says null", () => {
  const { keptKeyToast } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.deepStrictEqual(keptKeyToast("a@x removed", { ok: true, body: { warning: null } }), {
    text: "a@x removed",
    kind: "ok",
  });
  assert.deepStrictEqual(
    keptKeyToast("a@x removed", { ok: true, body: { warning: "The stored key k was left." } }),
    { text: "a@x removed. The stored key k was left.", kind: "warn" },
  );
  assert.deepStrictEqual(keptKeyToast("a@x removed", { ok: false, body: { message: "locked" } }), {
    text: "Refused: locked",
    kind: "error",
  });
});

test("the API key badge shows only once the roster records a stored key, and names the day", () => {
  assert.strictEqual(apiKeyBadge(null), null);
  assert.strictEqual(apiKeyBadge({ consoleApiKeySetOn: null }), null);
  const badge = apiKeyBadge({ consoleApiKeySetOn: "2026-10-20" });
  assert.strictEqual(badge.text, "API key");
  assert.match(badge.title, /2026-10-20/);
});

test("the Check API key toast shows each status, a near expiry, a key it cannot tell, and a refusal", () => {
  const { apiKeyCheckToast } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const found = (status, flag, expiresAt) => ({
    ok: true,
    body: {
      outcome: "found",
      name: "ci",
      status: status,
      flag: flag,
      expiresAt: expiresAt || null,
    },
  });
  assert.deepStrictEqual(apiKeyCheckToast(found("archived", "archived")), {
    text: 'The Console API key "ci" is archived.',
    kind: "error",
  });
  assert.deepStrictEqual(apiKeyCheckToast(found("inactive", "inactive")), {
    text: 'The Console API key "ci" is inactive.',
    kind: "error",
  });
  assert.deepStrictEqual(apiKeyCheckToast(found("expired", "expired", "2026-10-01T00:00:00Z")), {
    text: 'The Console API key "ci" has expired (2026-10-01).',
    kind: "error",
  });
  assert.deepStrictEqual(apiKeyCheckToast(found("active", "expiresSoon", "2026-11-01T00:00:00Z")), {
    text: 'The Console API key "ci" expires on 2026-11-01.',
    kind: "warn",
  });
  assert.deepStrictEqual(apiKeyCheckToast(found("active", null)), {
    text: 'The Console API key "ci" is active.',
    kind: "ok",
  });
  assert.deepStrictEqual(
    apiKeyCheckToast({
      ok: true,
      body: { outcome: "cannotTell", reason: "2 keys fit this key's hint" },
    }),
    {
      text: "Cannot tell which listed key is this account's Console API key: 2 keys fit this key's hint.",
      kind: "warn",
    },
  );
  assert.deepStrictEqual(
    apiKeyCheckToast({
      ok: false,
      body: {
        refusal: "AdminApiUnavailable",
        message: "Admin API unavailable for this account (403).",
      },
    }),
    { text: "Refused: Admin API unavailable for this account (403).", kind: "error" },
  );
});

const { roleCheckLines } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

test("roleCheckLines names each role, its holder and its verdicts, and marks a change outside the tool", () => {
  const lines = roleCheckLines({
    checkedAt: "2026-10-20T12:00:00Z",
    roles: [
      {
        name: "AUTOMATIONS",
        prefix: "AUTOMATIONS",
        organization: "octo",
        tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN",
        keySecret: "AUTOMATIONS_CLAUDE_API_KEY",
        hasToken: true,
        hasKey: true,
        holder: "a@example.com",
        token: "changed",
        key: "ok",
      },
      {
        name: "ISSUE_LANE",
        prefix: "ISSUE_LANE",
        organization: "octo",
        tokenSecret: "ISSUE_LANE_CLAUDE_CODE_OAUTH_TOKEN",
        keySecret: "ISSUE_LANE_CLAUDE_API_KEY",
        hasToken: true,
        hasKey: false,
        holder: null,
        token: "unclaimed",
        key: null,
      },
      {
        name: "legacy (review lanes)",
        prefix: "",
        organization: "octo",
        tokenSecret: "CLAUDE_CODE_OAUTH_TOKEN",
        keySecret: null,
        hasToken: true,
        hasKey: false,
        holder: "b@example.com",
        token: "ok",
        key: null,
      },
    ],
    failures: [{ organization: "gone", error: "GitHub answered HTTP 404" }],
  });
  assert.deepStrictEqual(
    lines.map((line) => [line.kind, line.text]),
    [
      [
        "crit",
        "automations in org octo · token+key · a@example.com · token: changed outside the tool · key: ok",
      ],
      ["warn", "issue_lane in org octo · token · no holder · token: unclaimed"],
      ["ok", "legacy (review lanes) in org octo · token · b@example.com · token: ok"],
      ["crit", "org gone could not be read: GitHub answered HTTP 404"],
    ],
  );
  assert.strictEqual(
    lines[0].title,
    "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN and AUTOMATIONS_CLAUDE_API_KEY",
  );
});

test("roleCheckLines marks a missing secret critical", () => {
  const [line] = roleCheckLines({
    roles: [
      {
        name: "REVIEWS",
        prefix: "REVIEWS",
        organization: "octo",
        tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
        keySecret: "REVIEWS_CLAUDE_API_KEY",
        hasToken: false,
        hasKey: false,
        holder: "a@example.com",
        token: "missing",
        key: null,
      },
    ],
    failures: [],
  });
  assert.strictEqual(line.kind, "crit");
  assert.strictEqual(
    line.text,
    "reviews in org octo · no secrets · a@example.com · token: missing",
  );
});

test("roleCheckLines says which retired roles Check roles released from the roster", () => {
  const lines = roleCheckLines({ roles: [], failures: [], released: ["MAINTENANCE in org octo"] });
  assert.deepStrictEqual(lines, [
    {
      kind: "ok",
      text: "Released MAINTENANCE in org octo from the roster: the lane catalog no longer lists it and neither of its secrets is left.",
      title: "",
    },
  ]);
});

test("history lines run newest first and name the role half and where, both accounts and the route", () => {
  const entries = [
    {
      at: "2026-10-01T11:00:00.0000000Z",
      role: { prefix: "AUTOMATIONS", organization: "octo" },
      half: "token",
      account: "b@example.com",
      previous: "a@example.com",
      via: "push",
    },
    {
      at: "2026-10-02T09:30:00.0000000Z",
      role: { prefix: "", repository: "octo/lane-one" },
      half: "token",
      account: null,
      previous: "b@example.com",
      via: "delete",
    },
  ];
  assert.deepStrictEqual(historyLines(entries), [
    "2026-10-02 09:30 UTC \u00b7 legacy (review lanes) in octo/lane-one token: b@example.com \u2192 no account (delete)",
    "2026-10-01 11:00 UTC \u00b7 AUTOMATIONS in org octo token: a@example.com \u2192 b@example.com (push)",
  ]);
  assert.deepStrictEqual(historyLines(null), []);
});

test("a failed history read says so with the status, and only a successful empty read says there were no changes", () => {
  assert.deepStrictEqual(historyReadLines({ ok: false, status: 500 }), [
    "Could not read the history (HTTP 500)",
  ]);
  assert.deepStrictEqual(historyReadLines({ ok: false }), ["Could not read the history"]);
  assert.deepStrictEqual(historyReadLines({ ok: true, entries: [] }), [
    "No role changes in the last 30 days.",
  ]);
  assert.strictEqual(
    historyReadLines({
      ok: true,
      entries: [
        {
          at: "2026-10-01T11:00:00Z",
          role: { prefix: "A" },
          half: "key",
          account: "b@example.com",
          previous: null,
          via: "assign",
        },
      ],
    }).length,
    1,
  );
});

const {
  ciTokenExpiries,
  ciExpirySentence,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

function expiryRole(name, tokenSetOn, keySetOn, prefix) {
  return {
    name: name,
    prefix: prefix || false,
    tokenSetOn: tokenSetOn,
    keySetOn: keySetOn || null,
  };
}

test("token halves set on two dates give two expiry entries, each with its roles", () => {
  const roster = {
    ciRoles: [
      expiryRole("A", "2026-01-01", "2026-01-01"),
      expiryRole("B", "2026-01-01", "2026-01-01"),
      expiryRole("C", "2026-01-10", "2026-01-10"),
    ],
  };
  const got = ciTokenExpiries(roster, Date.parse("2026-12-20T00:00:00Z"));
  assert.deepStrictEqual(
    got.map((g) => [g.expiresOn, g.fallback]),
    [
      ["2027-01-01", ["A", "B"]],
      ["2027-01-10", ["C"]],
    ],
  );
});

test("within 30 days the sentence warns, roles with no key stop, and after the date the tone is critical", () => {
  const roster = {
    ciRoles: [
      expiryRole("A", "2026-01-01", "2026-01-01"),
      expiryRole("LEGACY", "2026-01-01", null),
    ],
  };
  const soon = ciTokenExpiries(roster, Date.parse("2026-12-20T00:00:00Z"));
  assert.strictEqual(soon.length, 1);
  assert.strictEqual(soon[0].tone, "warn");
  assert.deepStrictEqual(soon[0].stop, ["LEGACY"]);
  assert.strictEqual(
    ciExpirySentence(soon[0]),
    "When the CI token expires on 2027-01-01, these roles fall back to their API key only: A; these roles stop: LEGACY",
  );
  assert.strictEqual(ciTokenExpiries(roster, Date.parse("2027-01-02T00:00:00Z"))[0].tone, "crit");
});

test("key halves never produce an expiry entry", () => {
  const roster = { ciRoles: [expiryRole("A", null, "2026-01-01")] };
  assert.deepStrictEqual(ciTokenExpiries(roster, Date.parse("2027-06-01T00:00:00Z")), []);
});

test("outside the 30-day window no expiry entry is shown", () => {
  const roster = { ciRoles: [expiryRole("A", "2026-01-01", "2026-01-01")] };
  assert.deepStrictEqual(ciTokenExpiries(roster, Date.parse("2026-06-01T00:00:00Z")), []);
  assert.strictEqual(ciTokenExpiries(roster, Date.parse("2026-12-02T00:00:00Z")).length, 1);
  assert.deepStrictEqual(ciTokenExpiries(roster, Date.parse("2026-12-01T00:00:00Z")), []);
});

test("after the date the sentence reads in the past", () => {
  const roster = {
    ciRoles: [
      expiryRole("A", "2026-01-01", "2026-01-01"),
      expiryRole("LEGACY", "2026-01-01", null),
    ],
  };
  const [late] = ciTokenExpiries(roster, Date.parse("2027-01-02T00:00:00Z"));
  assert.strictEqual(
    ciExpirySentence(late),
    "The CI token expired on 2027-01-01; these roles now run on their API key only: A; these roles stopped: LEGACY",
  );
});

test("a split role whose key half another account holds falls back to its key rather than stopping", () => {
  const role = Object.assign({}, AUTOMATIONS, { keySetOn: null, keySetAt: null });
  const keyHolder = Object.assign({}, AUTOMATIONS, { tokenSetOn: null, tokenSetAt: null });
  const accounts = [
    { email: "a@example.com", roster: { ciRoles: [role] } },
    { email: "b@example.com", roster: { ciRoles: [keyHolder] } },
  ];
  const [split] = ciTokenExpiries(
    accounts[0].roster,
    Date.parse("2026-12-20T00:00:00Z"),
    accounts,
    "a@example.com",
  );
  assert.deepStrictEqual([split.fallback, split.stop], [["automations"], []]);
  const [alone] = ciTokenExpiries(
    accounts[0].roster,
    Date.parse("2026-12-20T00:00:00Z"),
    [accounts[0]],
    "a@example.com",
  );
  assert.deepStrictEqual([alone.fallback, alone.stop], [[], ["automations"]]);
});

test("expiry lines name a repository's role with its repository, as the badge does", () => {
  const one = Object.assign(expiryRole("tools", "2026-01-01", "2026-01-01", true), {
    repository: "octo/one",
  });
  const two = Object.assign(expiryRole("tools", "2026-01-01", "2026-01-01", true), {
    repository: "octo/two",
  });
  const [got] = ciTokenExpiries({ ciRoles: [one, two] }, Date.parse("2026-12-20T00:00:00Z"));
  assert.deepStrictEqual(got.fallback, ["tools (one)", "tools (two)"]);
});

test("roleCheckLines gives each unknown half the cause the server sent", () => {
  function unknownLine(reason) {
    return roleCheckLines({
      roles: [
        {
          name: "AUTOMATIONS",
          prefix: "AUTOMATIONS",
          organization: "octo",
          tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN",
          keySecret: null,
          hasToken: true,
          hasKey: false,
          holder: "a@example.com",
          token: "unknown",
          tokenReason: reason,
          key: null,
        },
      ],
      failures: [],
    })[0];
  }
  assert.strictEqual(
    unknownLine("noInstant").text,
    "automations in org octo · token · a@example.com · token: unknown (only the day it was set is recorded, and GitHub shows that same day)",
  );
  assert.strictEqual(
    unknownLine("olderThanWrite").text,
    "automations in org octo · token · a@example.com · token: unknown (GitHub lists it as older than the tool's write)",
  );
  assert.strictEqual(
    unknownLine("noListedTime").text,
    "automations in org octo · token · a@example.com · token: unknown (GitHub listed no readable update time)",
  );
  assert.strictEqual(unknownLine("noListedTime").kind, "warn");
  assert.strictEqual(
    unknownLine(null).text,
    "automations in org octo · token · a@example.com · token: unknown",
  );
});

test("a role whose other half another account holds reads split and names both accounts", () => {
  const tokenOnly = Object.assign({}, AUTOMATIONS, { keySetOn: null });
  const keyOnly = Object.assign({}, AUTOMATIONS, { tokenSetOn: null, tokenSetAt: null });
  const accounts = [
    { email: "b@example.com", roster: { ciRoles: [tokenOnly] } },
    { email: "a@example.com", roster: { ciRoles: [keyOnly] } },
  ];
  const at = Date.parse("2026-06-01T00:00:00Z");
  const [holder] = ciRoleBadges(accounts[0].roster, at, accounts, "b@example.com");
  assert.strictEqual(holder.text, "automations · token · split");
  assert.strictEqual(holder.kind, "warn");
  assert.match(
    holder.title,
    /split: token from b@example\.com, key from a@example\.com; Push API key re-sends the key\./,
  );
  const [previous] = ciRoleBadges(accounts[1].roster, at, accounts, "a@example.com");
  assert.strictEqual(previous.text, "automations · key · split");
  assert.match(previous.title, /split: token from b@example\.com, key from a@example\.com/);
  assert.strictEqual(
    ciRoleBadges(accounts[0].roster, at, [accounts[0]], "b@example.com")[0].text,
    "automations · token",
  );
});

test("the CI panel says what Start does before anything starts", () => {
  assert.match(
    ciPanelWords().intro,
    /^Pick the roles, then Start sign-in opens Anthropic's sign-in in this account's browser profile; paste the code it shows here\.$/,
  );
});

test("the CI panel's Start button names the browser profile it opens as the card does, or says a link comes instead", () => {
  const { browserLine } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.strictEqual(
    ciPanelWords({ browser: "brave", browserProfileDirectory: "Profile 3" }, "Work (Profile 3)")
      .start,
    "Start sign-in (opens brave / Work (Profile 3))",
  );
  assert.strictEqual(
    ciPanelWords({ browser: "edge", browserProfileDirectory: null }, null).start,
    "Start sign-in (opens edge)",
  );
  assert.strictEqual(
    ciPanelWords({ browser: null, browserProfileDirectory: null }, null).start,
    "Start sign-in (no browser mapped: you will get a link)",
  );
  assert.strictEqual(
    ciPanelWords(null, null).start,
    "Start sign-in (no browser mapped: you will get a link)",
  );
  assert.strictEqual(browserLine("brave", "Work (Profile 3)"), "brave / Work (Profile 3)");
  assert.strictEqual(browserLine("edge", null), "edge");
});

test("with no roles to offer, the CI panel points at Check roles, then says which organizations it could not read", () => {
  const { ciNoRolesWords } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.match(ciNoRolesWords(null), /^No roles known yet: Check roles reads/);
  assert.strictEqual(
    ciNoRolesWords({ roles: [], failures: [] }),
    "Check roles found no role secrets: name a new role below.",
  );
  assert.strictEqual(
    ciNoRolesWords({
      roles: [],
      failures: [
        { organization: "octo", error: "HTTP 403" },
        { organization: "acme", error: "rate limited" },
      ],
    }),
    "Check roles could not read org octo (HTTP 403), org acme (rate limited): check again, or name a new role below.",
  );
});

test("after a key is stored, the panel names the store and the push targets the server answered with", () => {
  const { keyStoredWords } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.strictEqual(
    keyStoredWords(
      {
        storedIn: "Credential Manager",
        pushesTo: [
          "AUTOMATIONS_CLAUDE_API_KEY in org octo",
          "LANE_CLAUDE_API_KEY in octo/lane-one",
        ],
      },
      false,
    ),
    "Stored in Credential Manager on this machine. Push API key sends it to AUTOMATIONS_CLAUDE_API_KEY in org octo, LANE_CLAUDE_API_KEY in octo/lane-one.",
  );
  assert.strictEqual(
    keyStoredWords({ storedIn: "the Secret Service", pushesTo: [] }, false),
    "Stored in the Secret Service on this machine. No GitHub secret yet: use Generate CI token and pick a role with a key half.",
  );
  assert.strictEqual(
    keyStoredWords({ storedIn: "Credential Manager", pushesTo: [] }, true),
    "Stored in Credential Manager on this machine. It is used only when you click Check API key.",
  );
});

test("a role's place is its repository, else its organization", () => {
  const { roleWhere } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.strictEqual(
    roleWhere({ repository: "octo/lane-one", organization: null }),
    "octo/lane-one",
  );
  assert.strictEqual(roleWhere({ repository: null, organization: "octo" }), "org octo");
});

test("assignableRoles offers each roster role once, then the unclaimed roles Check roles found", () => {
  const accounts = [
    { email: "a@example.com", roster: { ciRoles: [AUTOMATIONS] } },
    { email: "b@example.com", roster: { ciRoles: [LEGACY_LANE_ONE] } },
  ];
  const check = {
    roles: [
      {
        name: "AUTOMATIONS",
        prefix: "AUTOMATIONS",
        organization: "octo",
        tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN",
        keySecret: "AUTOMATIONS_CLAUDE_API_KEY",
        holder: "a@example.com",
      },
      {
        name: "ISSUE_LANE",
        prefix: "ISSUE_LANE",
        organization: "octo",
        tokenSecret: "ISSUE_LANE_CLAUDE_CODE_OAUTH_TOKEN",
        keySecret: "ISSUE_LANE_CLAUDE_API_KEY",
        holder: null,
      },
    ],
  };
  assert.deepStrictEqual(assignableRoles(accounts, check), [
    {
      item: { tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" },
      holder: "a@example.com",
      keyed: true,
      label: "automations in org octo · token+key · backed by a@example.com",
      name: "automations",
      where: "org octo",
    },
    {
      item: { tokenSecret: "CLAUDE_CODE_OAUTH_TOKEN", repository: "octo/lane-one" },
      holder: "b@example.com",
      keyed: false,
      label:
        "legacy (review lanes) (lane-one) in octo/lane-one · token only · backed by b@example.com",
      name: "legacy (review lanes) (lane-one)",
      where: "octo/lane-one",
    },
    {
      item: { tokenSecret: "ISSUE_LANE_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" },
      holder: null,
      keyed: true,
      label: "issue_lane in org octo · token+key · no holder",
      name: "issue_lane",
      where: "org octo",
    },
  ]);
  assert.deepStrictEqual(assignableRoles([], null), []);
});

const CATALOG = {
  configured: true,
  readAt: "2026-10-23T00:00:00Z",
  error: null,
  organization: "octo",
  roles: [
    {
      id: "reviews",
      prefix: "REVIEWS",
      organization: "octo",
      tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
      keySecret: null,
      keyed: false,
      category: "review",
      lanes: ["pr-review"],
    },
    {
      id: "automations",
      prefix: "AUTOMATIONS",
      organization: "octo",
      tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN",
      keySecret: "AUTOMATIONS_CLAUDE_API_KEY",
      keyed: true,
      category: "maintenance",
      lanes: ["judge"],
    },
  ],
};

test("with a catalog read, assignableRoles offers the catalog's roles in its order, then roster roles it does not name, and no Check roles find", () => {
  const accounts = [
    { email: "a@example.com", roster: { ciRoles: [AUTOMATIONS] } },
    { email: "b@example.com", roster: { ciRoles: [LEGACY_LANE_ONE] } },
  ];
  const check = {
    roles: [
      {
        name: "ISSUE_LANE",
        prefix: "ISSUE_LANE",
        organization: "octo",
        tokenSecret: "ISSUE_LANE_CLAUDE_CODE_OAUTH_TOKEN",
        keySecret: null,
        holder: null,
      },
    ],
  };
  assert.deepStrictEqual(assignableRoles(accounts, check, CATALOG), [
    {
      item: { tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" },
      holder: null,
      keyed: false,
      label: "reviews in org octo · token only · no holder",
      name: "reviews",
      where: "org octo",
    },
    {
      item: { tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" },
      holder: "a@example.com",
      keyed: true,
      label: "automations in org octo · token+key · backed by a@example.com",
      name: "automations",
      where: "org octo",
    },
    {
      item: { tokenSecret: "CLAUDE_CODE_OAUTH_TOKEN", repository: "octo/lane-one" },
      holder: "b@example.com",
      keyed: false,
      label:
        "legacy (review lanes) (lane-one) in octo/lane-one · token only · backed by b@example.com",
      name: "legacy (review lanes) (lane-one)",
      where: "octo/lane-one",
    },
  ]);
});

test("with a catalog read, assignTargets drops roster roles the catalog no longer lists, so one retired role cannot refuse an assign batch", () => {
  const retired = {
    name: "MAINTENANCE",
    prefix: "MAINTENANCE",
    organization: "octo",
    repository: null,
    tokenSecret: "MAINTENANCE_CLAUDE_CODE_OAUTH_TOKEN",
    keySecret: null,
  };
  const accounts = [
    { email: "a@example.com", roster: { ciRoles: [AUTOMATIONS, retired] } },
    { email: "b@example.com", roster: { ciRoles: [LEGACY_LANE_ONE] } },
  ];
  assert.deepStrictEqual(
    assignTargets(accounts, null, CATALOG).map((role) => role.item.tokenSecret),
    ["REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN"],
  );
  assert.deepStrictEqual(assignTargets(accounts, null), assignableRoles(accounts, null));
});

test("a catalog configured but not read leaves assignableRoles as it was", () => {
  const unread = { configured: true, readAt: null, error: null, organization: null, roles: [] };
  const accounts = [{ email: "a@example.com", roster: { ciRoles: [AUTOMATIONS] } }];
  assert.deepStrictEqual(assignableRoles(accounts, null, unread), assignableRoles(accounts, null));
});

test("catalogNotice says when a configured catalog is unread or unreadable, and nothing otherwise", () => {
  assert.strictEqual(catalogNotice(null), null);
  assert.strictEqual(catalogNotice({ configured: false, roles: [] }), null);
  assert.strictEqual(catalogNotice(CATALOG), null);
  assert.strictEqual(
    catalogNotice({ configured: true, error: null, roles: [] }),
    "The lane catalog has not been read yet; load it to see the roles and which of them take a key.",
  );
  assert.strictEqual(
    catalogNotice({
      configured: true,
      error: "no lane catalog at lane-funding.json in octo/lanes",
      roles: [],
    }),
    "The lane catalog could not be read (no lane catalog at lane-funding.json in octo/lanes), so Generate CI token and Push API key are refused until it is.",
  );
});

test("catalogNotice says a held catalog is in use when its last re-read failed, and that key writes are refused", () => {
  const at = new Date("2026-12-09T15:30:00Z").getTime();
  assert.strictEqual(
    catalogNotice(
      {
        configured: true,
        readAt: "2026-12-09T15:05:00Z",
        error: "GitHub answered HTTP 502",
        roles: CATALOG.roles,
      },
      at,
    ),
    "Using the lane catalog read 25 min ago; the last re-read failed (GitHub answered HTTP 502), so writes that send an API key are refused until a re-read works.",
  );
  assert.strictEqual(
    catalogNotice(
      { configured: true, readAt: "2026-12-09T15:05:00Z", error: null, roles: CATALOG.roles },
      at,
    ),
    null,
  );
});

test("newRoleItem says creates only for the secrets the last Check roles did not list, and is null with no prefix", () => {
  assert.deepStrictEqual(newRoleItem(" reviews ", "octo", null), {
    item: { prefix: "REVIEWS", organization: "octo" },
    confirm:
      "In org octo this creates REVIEWS_CLAUDE_CODE_OAUTH_TOKEN and REVIEWS_CLAUDE_API_KEY, visible to all repositories. Go ahead?",
  });
  const check = {
    roles: [
      {
        organization: "octo",
        tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
        keySecret: "REVIEWS_CLAUDE_API_KEY",
        hasToken: true,
        hasKey: false,
      },
    ],
  };
  assert.strictEqual(
    newRoleItem("reviews", "octo", check).confirm,
    "In org octo this creates REVIEWS_CLAUDE_API_KEY, visible to all repositories, and sets REVIEWS_CLAUDE_CODE_OAUTH_TOKEN, keeping who may read it. Go ahead?",
  );
  check.roles[0].hasKey = true;
  assert.strictEqual(
    newRoleItem("reviews", "octo", check).confirm,
    "In org octo this sets REVIEWS_CLAUDE_CODE_OAUTH_TOKEN and REVIEWS_CLAUDE_API_KEY, keeping who may read them. Go ahead?",
  );
  assert.strictEqual(newRoleItem("  ", "octo"), null);
});

test("newRoleItem names no key secret for a role the server calls token-only", () => {
  assert.strictEqual(
    newRoleItem("reviews", "octo", null, ["ISSUE_LANE", "REVIEWS", "REVIEWS_SECURITY"]).confirm,
    "In org octo this creates REVIEWS_CLAUDE_CODE_OAUTH_TOKEN, visible to all repositories. Go ahead?",
  );
  assert.strictEqual(
    newRoleItem("intake", "octo", null, ["ISSUE_LANE", "REVIEWS", "REVIEWS_SECURITY"]).confirm,
    "In org octo this creates INTAKE_CLAUDE_CODE_OAUTH_TOKEN and INTAKE_CLAUDE_API_KEY, visible to all repositories. Go ahead?",
  );
});

test("newRoleItem refuses a role in one repository and asks nothing", () => {
  const refused = {
    error:
      "A role's secrets are set on the organization, never on one repository: name an organization.",
  };
  assert.deepStrictEqual(newRoleItem("intake", "octo/repo", null), refused);
  assert.deepStrictEqual(newRoleItem("X", " octo/repo ", { roles: [] }), refused);
});

const {
  ciPanelChecked,
  meterTicks,
  alertLines,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

const BACKER = { email: "a@example.com", roster: { backsCiRole: true, ciRoles: [AUTOMATIONS] } };
const OTHER_BACKER = {
  email: "b@example.com",
  roster: { backsCiRole: true, ciRoles: [LEGACY_LANE_ONE] },
};
const NO_ROLE = {
  email: "c@example.com",
  roster: { backsCiRole: false, ciRoles: [], ciTokenGeneratedOn: "2026-10-01" },
};
const UNCLAIMED = {
  roles: [
    {
      name: "ISSUE_LANE",
      prefix: "ISSUE_LANE",
      organization: "octo",
      tokenSecret: "ISSUE_LANE_CLAUDE_CODE_OAUTH_TOKEN",
      keySecret: "ISSUE_LANE_CLAUDE_API_KEY",
      holder: null,
    },
  ],
};

test("the CI token panel opens with the account's own roles preselected", () => {
  const roles = assignableRoles([BACKER, OTHER_BACKER, NO_ROLE], UNCLAIMED);
  assert.deepStrictEqual(ciPanelChecked(roles, BACKER.email), [true, false, false]);
});

test("ciPanelChecked ticks exactly the roles the given account backs", () => {
  const roles = assignableRoles([BACKER, OTHER_BACKER, NO_ROLE], UNCLAIMED);
  assert.deepStrictEqual(ciPanelChecked(roles, OTHER_BACKER.email), [false, true, false]);
  assert.deepStrictEqual(ciPanelChecked(roles, NO_ROLE.email), [false, false, false]);
});

test("meterTicks marks the server's thresholds only on an account that backs a CI role", () => {
  assert.deepStrictEqual(meterTicks(BACKER, [60, 85]), [60, 85]);
  assert.deepStrictEqual(meterTicks(NO_ROLE, [60, 85]), []);
  assert.deepStrictEqual(meterTicks(BACKER, undefined), []);
});

test("alertLines writes the server's percent and threshold the way a card writes a figure", () => {
  const accounts = [{ email: "a@example.com", roster: { alias: "Work" } }];
  assert.deepStrictEqual(
    alertLines(
      [
        {
          account: "a@example.com",
          level: "critical",
          percent: 92.4,
          threshold: 85,
          window: "7-day",
        },
        {
          account: "z@example.com",
          level: "warning",
          percent: 89.6,
          threshold: 60,
          window: "Fable",
        },
      ],
      accounts,
    ),
    [
      { kind: "crit", text: "a · 7-day 92%, past 85%", title: "Work", first: 0 },
      {
        kind: "warn",
        text: "z@example.com · Fable 90%, past 60%",
        title: "z@example.com",
        first: 1,
      },
    ],
  );
  assert.deepStrictEqual(alertLines(undefined, accounts), []);
});

test("alertLines names an account by its address's local part, the full address when another account shares it", () => {
  const accounts = [
    {
      email: "long@example.com",
      roster: { alias: "Weekend overflow for the nightly batch and release-candidate lanes" },
    },
    { email: "pat@one.example", roster: null },
    { email: "pat@two.example", roster: null },
  ];
  const lines = alertLines(
    [
      {
        account: "long@example.com",
        level: "warning",
        percent: 72,
        threshold: 70,
        window: "Fable",
      },
      { account: "pat@one.example", level: "warning", percent: 72, threshold: 70, window: "7-day" },
    ],
    accounts,
  );
  assert.deepStrictEqual(
    lines.map((line) => [line.text, line.title]),
    [
      [
        "long · Fable 72%, past 70%",
        "Weekend overflow for the nightly batch and release-candidate lanes",
      ],
      ["pat@one.example · 7-day 72%, past 70%", "pat"],
    ],
  );
});

test("alertLines gives an account one line for all its windows, in the worst tone, keyed to its first alert", () => {
  const accounts = [
    { email: "a@example.com", roster: { alias: "Work" } },
    { email: "b@example.com", roster: null },
  ];
  assert.deepStrictEqual(
    alertLines(
      [
        {
          account: "a@example.com",
          level: "warning",
          percent: 100,
          threshold: 75,
          window: "5-hour",
        },
        { account: "b@example.com", level: "warning", percent: 72, threshold: 70, window: "7-day" },
        {
          account: "a@example.com",
          level: "critical",
          percent: 100,
          threshold: 90,
          window: "7-day",
        },
      ],
      accounts,
    ),
    [
      {
        kind: "crit",
        text: "a · 5-hour 100%, past 75% · 7-day 100%, past 90%",
        title: "Work",
        first: 0,
      },
      { kind: "warn", text: "b · 7-day 72%, past 70%", title: "b", first: 1 },
    ],
  );
});

const { bestSpareActions } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

const KEY_ONLY = Object.assign({}, LEGACY_LANE_ONE, { tokenSetOn: null, keySetOn: "2026-01-02" });
const ALERTED = {
  email: "a@example.com",
  roster: {
    backsCiRole: true,
    ciRoles: [
      AUTOMATIONS,
      KEY_ONLY,
      Object.assign({}, LEGACY_LANE_ONE, { repository: "octo/lane-two" }),
    ],
  },
};
const SPARE = {
  email: "s@example.com",
  roster: { alias: "Spare", ciTokenStoredOn: "2026-10-20", ciRoles: [] },
};
const TWO_WINDOWS = [
  {
    account: "a@example.com",
    level: "critical",
    percent: 80,
    threshold: 75,
    window: "5-hour",
    bestSpare: "s@example.com",
  },
  {
    account: "a@example.com",
    level: "warning",
    percent: 72,
    threshold: 70,
    window: "7-day",
    bestSpare: "s@example.com",
  },
];

test("bestSpareActions sends each role's token half the alerted account holds to the named spare, on its first line only", () => {
  const actions = bestSpareActions(TWO_WINDOWS, [ALERTED, SPARE]);
  assert.deepStrictEqual(actions, [
    [
      {
        spare: "s@example.com",
        body: {
          role: { tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" },
          halves: "token",
        },
        label: "Assign automations to best spare Spare",
      },
      {
        spare: "s@example.com",
        body: {
          role: { tokenSecret: "CLAUDE_CODE_OAUTH_TOKEN", repository: "octo/lane-two" },
          halves: "token",
        },
        label: "Assign legacy (review lanes) (lane-two) to best spare Spare",
      },
    ],
    [],
  ]);
});

test("bestSpareActions builds the role item the Assign to role panel sends", () => {
  const panelItem = assignableRoles([ALERTED], { roles: [] })[0].item;
  assert.deepStrictEqual(
    bestSpareActions(TWO_WINDOWS, [ALERTED, SPARE])[0][0].body.role,
    panelItem,
  );
});

test("bestSpareActions offers nothing without a spare, or for a spare with no stored CI token", () => {
  const noSpare = TWO_WINDOWS.map((alert) => Object.assign({}, alert, { bestSpare: null }));
  assert.deepStrictEqual(bestSpareActions(noSpare, [ALERTED, SPARE]), [[], []]);
  const tokenless = { email: "s@example.com", roster: { ciTokenStoredOn: null, ciRoles: [] } };
  assert.deepStrictEqual(bestSpareActions(TWO_WINDOWS, [ALERTED, tokenless]), [[], []]);
  assert.deepStrictEqual(bestSpareActions(TWO_WINDOWS, [ALERTED]), [[], []]);
  assert.deepStrictEqual(bestSpareActions(undefined, [ALERTED, SPARE]), []);
});

const {
  killSwitchRows,
  toggleKillSwitch,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

const LANES = {
  name: "AUTOMATION_LANES_ENABLED",
  scope: "organization",
  owner: "octo",
  exists: true,
  value: "true",
  state: "running",
  writable: true,
  error: null,
  toggleValue: "false",
};
function repoSwitch(owner, value, state) {
  return {
    name: "AUTOMATION_LANES_REPO_ENABLED",
    scope: "repository",
    owner: owner,
    exists: value !== null,
    value: value,
    state: state,
    writable: false,
    error: null,
    toggleValue: null,
  };
}

test("each lane repository shows its switch, read-only and with no toggle", () => {
  const rows = killSwitchRows({
    killSwitches: [
      LANES,
      repoSwitch("octo/lanes", "true", "running"),
      repoSwitch("octo/other", null, "not set"),
    ],
  });
  assert.strictEqual(rows.length, 3);
  assert.strictEqual(
    rows[1].text,
    "AUTOMATION_LANES_REPO_ENABLED in octo/lanes · running (true) · read-only",
  );
  assert.strictEqual(
    rows[2].text,
    "AUTOMATION_LANES_REPO_ENABLED in octo/other · not set, or not visible to this sign-in · read-only",
  );
  assert.strictEqual(rows[2].kind, "warn");
  assert.strictEqual(rows[1].toggle, null);
  assert.strictEqual(rows[2].toggle, null);
});

test("a repository value other than true or false shows as a warning with the value", () => {
  const rows = killSwitchRows({
    killSwitches: ["", "True", "1"].map((value) =>
      repoSwitch("octo/lanes", value, "unexpected value"),
    ),
  });
  assert.deepStrictEqual(
    rows.map((row) => row.text),
    [
      "AUTOMATION_LANES_REPO_ENABLED in octo/lanes · unexpected value () · read-only",
      "AUTOMATION_LANES_REPO_ENABLED in octo/lanes · unexpected value (True) · read-only",
      "AUTOMATION_LANES_REPO_ENABLED in octo/lanes · unexpected value (1) · read-only",
    ],
  );
  assert.deepStrictEqual(
    rows.map((row) => row.kind),
    ["warn", "warn", "warn"],
  );
});

test("each writable organization switch sends its polarity-aware toggleValue on Stop and Start", () => {
  const [runningLanes] = killSwitchRows({ killSwitches: [LANES] });
  assert.strictEqual(runningLanes.text, "AUTOMATION_LANES_ENABLED in org octo · running (true)");
  assert.strictEqual(runningLanes.toggle.label, "Stop");
  assert.match(runningLanes.toggle.question, /to false on GitHub/);
  assert.deepStrictEqual(runningLanes.toggle.body, {
    org: "octo",
    name: "AUTOMATION_LANES_ENABLED",
    value: "false",
  });

  const [stoppedLanes] = killSwitchRows({
    killSwitches: [
      Object.assign({}, LANES, { value: "false", state: "stopped", toggleValue: "true" }),
    ],
  });
  assert.strictEqual(stoppedLanes.text, "AUTOMATION_LANES_ENABLED in org octo · stopped (false)");
  assert.strictEqual(stoppedLanes.toggle.label, "Start");
  assert.match(stoppedLanes.toggle.question, /to true on GitHub/);
  assert.deepStrictEqual(stoppedLanes.toggle.body, {
    org: "octo",
    name: "AUTOMATION_LANES_ENABLED",
    value: "true",
  });

  const [runningReview] = killSwitchRows({
    killSwitches: [
      Object.assign({}, LANES, {
        name: "PR_REVIEW_DISABLED",
        value: "false",
        state: "running",
        toggleValue: "true",
      }),
    ],
  });
  assert.strictEqual(runningReview.toggle.label, "Stop");
  assert.deepStrictEqual(runningReview.toggle.body, {
    org: "octo",
    name: "PR_REVIEW_DISABLED",
    value: "true",
  });

  const [stoppedReview] = killSwitchRows({
    killSwitches: [
      Object.assign({}, LANES, {
        name: "PR_REVIEW_DISABLED",
        value: "true",
        state: "stopped",
        toggleValue: "false",
      }),
    ],
  });
  assert.strictEqual(stoppedReview.toggle.label, "Start");
  assert.deepStrictEqual(stoppedReview.toggle.body, {
    org: "octo",
    name: "PR_REVIEW_DISABLED",
    value: "false",
  });
});

test("an organization switch with an unexpected value warns and offers only Stop", () => {
  const rows = killSwitchRows({
    killSwitches: [
      Object.assign({}, LANES, {
        name: "METERED_API_KEYS_ENABLED",
        value: "True",
        state: "unexpected value",
        toggleValue: "false",
      }),
      Object.assign({}, LANES, {
        name: "PR_REVIEW_DISABLED",
        value: "",
        state: "unexpected value",
        toggleValue: "true",
      }),
    ],
  });
  assert.strictEqual(
    rows[0].text,
    "METERED_API_KEYS_ENABLED in org octo · unexpected value (True)",
  );
  assert.strictEqual(rows[1].text, "PR_REVIEW_DISABLED in org octo · unexpected value ()");
  assert.deepStrictEqual(
    rows.map((row) => row.kind),
    ["warn", "warn"],
  );
  assert.deepStrictEqual(
    rows.map((row) => row.toggle.label),
    ["Stop", "Stop"],
  );
  assert.match(rows[0].toggle.question, /^Stop /);
  assert.deepStrictEqual(
    rows.map((row) => row.toggle.body.value),
    ["false", "true"],
  );
});

test("a switch that is missing or could not be read has no toggle", () => {
  const rows = killSwitchRows({
    killSwitches: [
      Object.assign({}, LANES, { exists: false, value: null, state: "stopped", toggleValue: null }),
      Object.assign({}, LANES, {
        exists: false,
        value: null,
        state: null,
        error: "GitHub answered HTTP 403",
        toggleValue: null,
      }),
    ],
  });
  assert.strictEqual(rows[0].toggle, null);
  assert.strictEqual(rows[1].toggle, null);
  assert.strictEqual(rows[1].kind, "crit");
});

test("a toggle sends nothing until the page's confirmation is accepted", async () => {
  const [row] = killSwitchRows({ killSwitches: [LANES] });
  const sent = [];
  const asked = [];
  function post(path, method, body) {
    sent.push([path, method, body]);
    return Promise.resolve({ ok: true, body: {} });
  }

  const declined = await toggleKillSwitch(
    row.toggle,
    (question) => {
      asked.push(question);
      return false;
    },
    post,
  );
  assert.strictEqual(declined, null);
  assert.strictEqual(asked.length, 1);
  assert.deepStrictEqual(sent, []);

  await toggleKillSwitch(row.toggle, () => true, post);
  assert.deepStrictEqual(sent, [
    [
      "/api/kill-switches",
      "POST",
      { org: "octo", name: "AUTOMATION_LANES_ENABLED", value: "false" },
    ],
  ]);
});

test("canonical switches render with clear polarity and read-only labels", () => {
  const canonicalSwitches = [
    {
      name: "AUTOMATION_LANES_ENABLED",
      scope: "organization",
      owner: "octo",
      exists: true,
      value: "true",
      state: "running",
      writable: true,
      error: null,
      toggleValue: "false",
      kind: "safety-brake",
    },
    {
      name: "METERED_API_KEYS_ENABLED",
      scope: "organization",
      owner: "octo",
      exists: false,
      value: null,
      state: "stopped",
      writable: true,
      error: null,
      toggleValue: null,
      kind: "cost-gate",
    },
    {
      name: "PR_REVIEW_DISABLED",
      scope: "organization",
      owner: "octo",
      exists: false,
      value: null,
      state: "running",
      writable: true,
      error: null,
      toggleValue: null,
      kind: "stage-opt-out",
    },
    {
      name: "ANTHROPIC_PROVIDER_DISABLED",
      scope: "organization",
      owner: "octo",
      exists: true,
      value: "false",
      state: "running",
      writable: true,
      error: null,
      toggleValue: "true",
      kind: "circuit-breaker",
    },
    {
      name: "LOCAL_CODEX_RUNNER_ENABLED",
      scope: "repository",
      owner: "octo/lanes",
      exists: true,
      value: "true",
      state: "running",
      writable: false,
      error: null,
      toggleValue: null,
      kind: "capability-opt-in",
    },
  ];
  const rows = killSwitchRows({ killSwitches: canonicalSwitches });
  assert.strictEqual(rows.length, 5);
  assert.strictEqual(rows[0].kind, "ok");
  assert.strictEqual(rows[0].toggle.label, "Stop");
  assert.strictEqual(rows[1].kind, "warn");
  assert.strictEqual(rows[1].text, "METERED_API_KEYS_ENABLED in org octo · stopped (not set)");
  assert.strictEqual(rows[1].toggle, null);
  assert.strictEqual(rows[2].kind, "ok");
  assert.strictEqual(rows[2].text, "PR_REVIEW_DISABLED in org octo · running (not set)");
  assert.deepStrictEqual(rows[3].toggle.body, {
    org: "octo",
    name: "ANTHROPIC_PROVIDER_DISABLED",
    value: "true",
  });
  assert.strictEqual(
    rows[4].text,
    "LOCAL_CODEX_RUNNER_ENABLED in octo/lanes · running (true) · read-only",
  );
  assert.strictEqual(rows[4].toggle, null);
});

const {
  limitStopSources,
  limitStopNotice,
  limitStopGate,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

function holding(email, roles) {
  return { email: email, roster: { ciRoles: roles } };
}

const AUTOMATIONS_TOKEN = {
  prefix: "AUTOMATIONS",
  organization: "octo",
  tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN",
  keySecret: "AUTOMATIONS_CLAUDE_API_KEY",
  tokenSetOn: "2026-10-01",
  keySetOn: null,
};
const AUTOMATIONS_KEY = Object.assign({}, AUTOMATIONS_TOKEN, {
  tokenSetOn: null,
  keySetOn: "2026-10-01",
});

test("a ticked role checks each other account that holds it, once, and never this account", () => {
  const accounts = [
    holding("a@example.com", [AUTOMATIONS_TOKEN]),
    holding("me@example.com", [AUTOMATIONS_KEY]),
    holding("c@example.com", [Object.assign({}, AUTOMATIONS_TOKEN, { organization: "elsewhere" })]),
  ];
  const ticked = [{ tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" }];
  assert.deepStrictEqual(limitStopSources(ticked, accounts, "me@example.com"), ["a@example.com"]);
  assert.deepStrictEqual(
    limitStopSources(
      [{ tokenSecret: "OTHER_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" }],
      accounts,
      "me@example.com",
    ),
    [],
  );
});

test("a typed row naming a held role, in any case, checks its holder", () => {
  const accounts = [holding("a@example.com", [AUTOMATIONS_TOKEN])];
  const typed = newRoleItem("automations", "OCTO").item;
  assert.deepStrictEqual(limitStopSources([typed], accounts, "me@example.com"), ["a@example.com"]);
});

test("a split role checks the holder of each half", () => {
  const accounts = [
    holding("a@example.com", [AUTOMATIONS_TOKEN]),
    holding("b@example.com", [AUTOMATIONS_KEY]),
  ];
  const ticked = [{ tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" }];
  assert.deepStrictEqual(limitStopSources(ticked, accounts, "me@example.com"), [
    "a@example.com",
    "b@example.com",
  ]);
});

const CREDIT_NOT_CHECKED = "Credit stops on Console keys are not checked.";

function usageOf(email, limits) {
  return { email: email, usage: { source: "refresh", limits: limits } };
}

function usageLimit(kind, label, percent, severity, options = {}) {
  return {
    kind: kind,
    label: label,
    percent: percent,
    severity: severity,
    resetsAt: options.resetsAt || null,
    known: true,
    windowReset: !!options.windowReset,
  };
}

test("an account moved off at a critical 5-hour or 7-day figure is named with the figure and its reset, and asks", async () => {
  const resets = "2026-10-23T08:00:00+00:00";
  const accounts = [
    usageOf("a@example.com", [
      usageLimit("session", "5-hour", 40, "normal"),
      usageLimit("weekly_all", "7-day", 93, "critical", { resetsAt: resets }),
    ]),
    usageOf("b@example.com", [
      usageLimit("session", "5-hour", 97, "critical", { resetsAt: resets }),
      usageLimit("weekly_all", "7-day", 50, "normal"),
    ]),
  ];
  const asked = [];
  assert.strictEqual(
    await limitStopGate(["a@example.com", "b@example.com"], accounts, (lines) => {
      asked.push(lines.map((line) => line.text));
      return Promise.resolve(true);
    }),
    true,
  );
  const at = new Date(resets).toLocaleString();
  assert.deepStrictEqual(asked, [
    [
      `a@example.com: at 93% of its 7-day limit, resets ${at}.`,
      `b@example.com: at 97% of its 5-hour limit, resets ${at}.`,
      CREDIT_NOT_CHECKED,
    ],
  ]);
  assert.strictEqual(
    await limitStopGate(["a@example.com"], accounts, () => Promise.resolve(false)),
    false,
  );
});

test("no account moved off near a limit moves at once without asking", async () => {
  const accounts = [
    usageOf("a@example.com", [
      usageLimit("session", "5-hour", 85, "warning"),
      usageLimit("weekly_all", "7-day", 89, "warning"),
    ]),
  ];
  assert.strictEqual(
    await limitStopGate(["a@example.com"], accounts, () => {
      throw new Error("asked");
    }),
    true,
  );
  assert.strictEqual(
    await limitStopGate([], accounts, () => {
      throw new Error("asked");
    }),
    true,
  );
});

test("a window that already reset and a model-scoped figure do not warn", () => {
  const accounts = [
    usageOf("a@example.com", [
      usageLimit("session", "5-hour", null, null, { windowReset: true }),
      usageLimit("weekly_all", "7-day", 40, "normal"),
      usageLimit("weekly_scoped", "Fable", 99, "critical"),
    ]),
  ];
  assert.strictEqual(limitStopNotice(["a@example.com"], accounts), null);
});

test("an account whose windows both reset since its last read moves without asking", () => {
  const accounts = [
    usageOf("a@example.com", [
      usageLimit("session", "5-hour", null, null, { windowReset: true }),
      usageLimit("weekly_all", "7-day", null, null, { windowReset: true }),
    ]),
  ];
  assert.strictEqual(limitStopNotice(["a@example.com"], accounts), null);
});

test("the figure decides, not the source's severity: a statusline 95% with no severity warns", () => {
  const accounts = [
    usageOf("a@example.com", [
      usageLimit("session", "5-hour", 95, null),
      usageLimit("weekly_all", "7-day", 20, null),
    ]),
  ];
  assert.deepStrictEqual(
    limitStopNotice(["a@example.com"], accounts).map((line) => line.text),
    ["a@example.com: at 95% of its 5-hour limit.", CREDIT_NOT_CHECKED],
  );
});

test("an account with no usage read says its limits were not checked", () => {
  const unread = {
    email: "a@example.com",
    usage: {
      source: null,
      limits: [
        {
          kind: "session",
          label: "5-hour",
          percent: null,
          severity: null,
          resetsAt: null,
          known: false,
          windowReset: false,
        },
        {
          kind: "weekly_all",
          label: "7-day",
          percent: null,
          severity: null,
          resetsAt: null,
          known: false,
          windowReset: false,
        },
      ],
    },
  };
  const lines = limitStopNotice(["a@example.com", "b@example.com"], [unread]);
  assert.deepStrictEqual(
    lines.map((line) => line.text),
    [
      "a@example.com: no usage read yet, so its limits were not checked.",
      "b@example.com: no usage read yet, so its limits were not checked.",
      CREDIT_NOT_CHECKED,
    ],
  );
  assert.ok(lines.every((line) => line.text.indexOf("Anthropic support") < 0));
});

const {
  keyRoleChoices,
  costSettingsBody,
  extraUsageStatus,
  compactNotice,
  creditsLine,
  typedRoleNeedsKey,
  extraDetailLimits,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

const KEY_CATALOG = {
  configured: true,
  readAt: "2026-10-23T00:00:00Z",
  error: null,
  organization: "octo",
  roles: [
    {
      id: "reviews",
      prefix: "REVIEWS",
      organization: "octo",
      tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
      keySecret: null,
      keyed: false,
      category: "review",
      lanes: ["pr-review"],
    },
    {
      id: "pr-verify",
      prefix: "PR_VERIFY",
      organization: "octo",
      tokenSecret: "PR_VERIFY_CLAUDE_CODE_OAUTH_TOKEN",
      keySecret: "PR_VERIFY_CLAUDE_API_KEY",
      keyed: true,
      category: "pr",
      lanes: ["pr-verify"],
    },
    {
      id: "intake",
      prefix: "INTAKE",
      organization: "octo",
      tokenSecret: "INTAKE_CLAUDE_CODE_OAUTH_TOKEN",
      keySecret: "INTAKE_CLAUDE_API_KEY",
      keyed: true,
      category: "intake",
      lanes: ["intake-triage"],
    },
  ],
};

test("Set API key offers the catalog's keyed roles only, in its order, naming who sets each key now", () => {
  const accounts = [
    {
      email: "a@example.com",
      roster: {
        ciRoles: [
          {
            prefix: "INTAKE",
            organization: "octo",
            keySecret: "INTAKE_CLAUDE_API_KEY",
            keySetOn: "2026-10-01",
          },
        ],
      },
    },
    { email: "me@example.com", roster: { ciRoles: [] } },
  ];
  assert.deepStrictEqual(keyRoleChoices(accounts, KEY_CATALOG, "me@example.com"), [
    {
      item: { prefix: "PR_VERIFY", organization: "octo" },
      holder: null,
      checked: false,
      label: "PR_VERIFY in org octo · PR_VERIFY_CLAUDE_API_KEY · no key yet",
    },
    {
      item: { prefix: "INTAKE", organization: "octo" },
      holder: "a@example.com",
      checked: false,
      label: "INTAKE in org octo · INTAKE_CLAUDE_API_KEY · key from a@example.com",
    },
  ]);
  assert.ok(keyRoleChoices(accounts, KEY_CATALOG, "a@example.com")[1].checked);
  const named = {
    roles: [
      {
        id: "automations",
        prefix: "AUTOMATIONS",
        organization: "octo",
        keySecret: "AUTOMATIONS_CLAUDE_API_KEY",
        keyed: false,
      },
    ],
  };
  assert.deepStrictEqual(keyRoleChoices(accounts, named, "me@example.com"), []);
});

test("with no catalog, Set API key offers the keyed organization roles accounts back, and no token-only or repository role", () => {
  const accounts = [
    {
      email: "a@example.com",
      roster: {
        ciRoles: [
          {
            prefix: "PR_UNBLOCK",
            organization: "octo",
            keySecret: "PR_UNBLOCK_CLAUDE_API_KEY",
            keySetOn: null,
          },
          { prefix: "REVIEWS", organization: "octo", keySecret: null, keySetOn: null },
          {
            prefix: "INTAKE",
            repository: "octo/one",
            organization: null,
            keySecret: "INTAKE_CLAUDE_API_KEY",
            keySetOn: "2026-06-01",
          },
        ],
      },
    },
  ];
  assert.deepStrictEqual(
    keyRoleChoices(accounts, null, "a@example.com").map((choice) => choice.item),
    [{ prefix: "PR_UNBLOCK", organization: "octo" }],
  );
});

test("the cost answers go to the server only when both say off", () => {
  assert.ok(costSettingsBody("", "off", "a@example.com").error.startsWith("Answer both"));
  assert.ok(costSettingsBody("off", "", "a@example.com").error.startsWith("Answer both"));
  assert.ok(
    costSettingsBody("on", "off", "a@example.com").error.startsWith(
      "Turn auto-reload and extra usage off",
    ),
  );
  assert.ok(
    costSettingsBody("off", "on", "a@example.com").error.startsWith(
      "Turn auto-reload and extra usage off",
    ),
  );
  assert.deepStrictEqual(costSettingsBody("off", "off", "a@example.com"), {
    costSettings: { autoReload: "off", extraUsage: "off" },
  });
});

test("extraUsageStatus derives off/on/unknown from the account's latest usage credits read", () => {
  assert.strictEqual(
    extraUsageStatus({ usage: { credits: { enabled: false, disabledReason: "disabled_by_user" } } })
      .state,
    "off",
  );
  assert.strictEqual(extraUsageStatus({ usage: { credits: { enabled: false } } }).value, "off");
  assert.strictEqual(extraUsageStatus({ usage: { credits: { enabled: true } } }).state, "on");
  assert.strictEqual(extraUsageStatus({ usage: { credits: { enabled: true } } }).value, "on");
  assert.strictEqual(extraUsageStatus({ usage: { credits: null } }).state, "unknown");
  assert.strictEqual(extraUsageStatus(null).value, "");
});

test("typedRoleNeedsKey skips blank prefixes and token-only role prefixes", () => {
  assert.strictEqual(typedRoleNeedsKey("", ["REVIEWS"]), false);
  assert.strictEqual(typedRoleNeedsKey("reviews", ["REVIEWS", "ISSUE_LANE"]), false);
  assert.strictEqual(typedRoleNeedsKey("INTAKE", ["REVIEWS", "ISSUE_LANE"]), true);
});

test("extraDetailLimits drops the first weekly_scoped column limit but keeps second and later scoped windows", () => {
  const limits = [
    { kind: "session", label: "5-hour", known: true },
    { kind: "weekly_all", label: "7-day", known: true },
    { kind: "weekly_scoped", label: "Model A", known: true },
    { kind: "weekly_scoped", label: "Model B", known: true },
    { kind: "weekly_scoped", label: "Model C", known: false },
  ];
  assert.deepStrictEqual(
    extraDetailLimits(limits).map((l) => l.label),
    ["Model B"],
  );
});

test("compactNotice leads with the deadline or stale age so compact rows do not clip the key fact", () => {
  assert.strictEqual(
    compactNotice("logged in 55 d ago · login expires in 5 d"),
    "login expires in 5 d",
  );
  assert.strictEqual(compactNotice("login expired"), "login expired");
  assert.strictEqual(
    compactNotice(
      "When the CI token expires on 2026-12-14, these roles fall back to their API key only: maintenance",
    ),
    "CI expires Dec 14",
  );
  assert.strictEqual(
    compactNotice("The CI token expired on 2026-10-20; these roles stopped: lane"),
    "CI expired Oct 20",
  );
  assert.strictEqual(
    compactNotice("as of 2:28 PM, 50 min ago via usage endpoint; may be out of date"),
    "Read 50 min ago · stale",
  );
  assert.strictEqual(
    compactNotice("Shares browser profile with other@x; change one in Edit."),
    "Shares browser profile with other@x; change one in Edit.",
  );
});

test("creditsLine humanizes extra usage state without raw enum underscores", () => {
  assert.strictEqual(
    creditsLine({ enabled: false, disabledReason: "disabled_by_user", spendLimitReached: false }),
    "Extra usage: off",
  );
  assert.strictEqual(
    creditsLine({ enabled: false, disabledReason: "not_eligible", spendLimitReached: false }),
    "Extra usage: off (not eligible)",
  );
  assert.strictEqual(
    creditsLine({ enabled: true, disabledReason: null, spendLimitReached: false }),
    "Extra usage: on",
  );
  assert.strictEqual(
    creditsLine({ enabled: true, disabledReason: null, spendLimitReached: true }),
    "Extra usage: on; spend limit reached",
  );
});

const {
  ciTokenBadge,
  assignHalves,
  ciTokenValueBody,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

test("the CI token badge shows only the day the token was stored", () => {
  assert.strictEqual(ciTokenBadge(null), null);
  assert.strictEqual(ciTokenBadge({ ciTokenStoredOn: null }), null);
  const badge = ciTokenBadge({ ciTokenStoredOn: "2026-10-25" });
  assert.strictEqual(badge.text, "CI token");
  assert.match(badge.title, /2026-10-25/);
});

test("assign offers each stored half the role takes, and says what is missing", () => {
  const keyed = { keyed: true };
  const tokenOnly = { keyed: false };
  const both = { ciTokenStoredOn: "2026-10-01", consoleApiKeySetOn: "2026-10-02" };
  assert.deepStrictEqual(
    assignHalves(both, keyed).choices.map((choice) => choice.value),
    ["both", "token", "key"],
  );
  assert.deepStrictEqual(
    assignHalves(both, tokenOnly).choices.map((choice) => choice.value),
    ["token"],
  );
  assert.strictEqual(
    assignHalves(both, tokenOnly).why,
    "the key, since this role's lanes read a token only (lane catalog)",
  );
  assert.strictEqual(assignHalves({ ciTokenStoredOn: "2026-10-01" }, tokenOnly).why, null);
  const keyOnly = assignHalves({ consoleApiKeySetOn: "2026-10-02" }, keyed);
  assert.deepStrictEqual(
    keyOnly.choices.map((choice) => choice.value),
    ["key"],
  );
  assert.match(keyOnly.why, /no CI token is stored/);
  const tokenNoKey = assignHalves({ ciTokenStoredOn: "2026-10-01" }, keyed);
  assert.deepStrictEqual(
    tokenNoKey.choices.map((choice) => choice.value),
    ["token"],
  );
  assert.match(tokenNoKey.why, /no API key is stored/);
});

test("a pasted CI token is trimmed, and a blank one sends nothing", () => {
  assert.deepStrictEqual(ciTokenValueBody("  tok \n"), { token: "tok" });
  assert.strictEqual(ciTokenValueBody("   "), null);
});

test("an extra token secret in the catalog is offered under its own name, token only", () => {
  const catalog = {
    roles: [
      {
        prefix: "FALLBACK",
        organization: "octo",
        tokenSecret: "FALLBACK_CLAUDE_CODE_OAUTH_TOKEN",
        keySecret: null,
        keyed: false,
        category: "extra",
      },
    ],
  };
  const roles = assignableRoles([], null, catalog);
  assert.strictEqual(roles.length, 1);
  assert.deepStrictEqual(roles[0].item, {
    tokenSecret: "FALLBACK_CLAUDE_CODE_OAUTH_TOKEN",
    organization: "octo",
  });
  assert.strictEqual(roles[0].keyed, false);
  assert.match(roles[0].label, /^FALLBACK_CLAUDE_CODE_OAUTH_TOKEN in org octo · token only/);
});

test("a login the token endpoint rejected reads as expired whatever its recorded expiry says", () => {
  const future = new Date(NOW + 20 * 86400000).toISOString();
  const dead = {
    isLive: false,
    hasCredentials: true,
    loginDead: true,
    loginExpiresAt: future,
    refresh: { state: "login-dead" },
  };
  assert.strictEqual(stateChip(dead, NOW), "login expired");
  assert.strictEqual(loginLine(dead, NOW), "login expired");
  assert.strictEqual(
    loginLine(Object.assign({}, dead, { loginExpiresAt: null }), NOW),
    "login expired",
  );
  const alive = Object.assign({}, dead, { loginDead: false, refresh: { state: "read" } });
  assert.strictEqual(stateChip(alive, NOW), "ready");
});

test("no login is offered here for an account an online side is live on", () => {
  const dead = {
    isLive: false,
    hasCredentials: true,
    loginDead: true,
    loginExpiresAt: null,
    refresh: { state: "login-dead" },
  };
  assert.strictEqual(loginOffered(dead, NOW), true);
  assert.strictEqual(loginOffered(Object.assign({}, dead, { liveOn: "wsl" }), NOW), false);
  assert.strictEqual(loginOffered(Object.assign({}, dead, { heldAway: true }), NOW), false);
  assert.strictEqual(
    loginOffered({ isLive: false, hasCredentials: false, refresh: { state: "idle" } }, NOW),
    true,
  );
});

test("a paused login keeps Switch, offers the login, and says it is paused", () => {
  const paused = {
    isLive: false,
    hasCredentials: true,
    loginPaused: true,
    loginExpiresAt: null,
    refresh: { state: "login-dead" },
  };
  assert.strictEqual(stateChip(paused, NOW), "login paused");
  assert.strictEqual(loginOffered(paused, NOW), true);
  assert.strictEqual(loginOffered(Object.assign({}, paused, { liveOn: "wsl" }), NOW), false);
});

test("a stranded card without login flags reads error and offers no login", () => {
  const stranded = {
    isLive: false,
    hasCredentials: true,
    loginPaused: false,
    loginDead: false,
    loginExpiresAt: null,
    refresh: { state: "stranded" },
  };
  assert.strictEqual(stateChip(stranded, NOW), "error");
  assert.strictEqual(loginOffered(stranded, NOW), false);
});

const {
  countdown,
  resetTitle,
  parseView,
  readView,
  writeView,
  arrange,
  shows,
  needsAttention,
  filterCounts,
  fleetSummary,
  layoutKey,
  reordered,
  groupOf,
  groupHeading,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

const HOUR = 3600;

test("a reset counts down in hours and minutes under a day, days and hours to a week, whole days after", () => {
  assert.strictEqual(countdown(3 * HOUR), "3 h 0 min");
  assert.strictEqual(countdown(22 * HOUR + 14 * 60), "22 h 14 min");
  assert.strictEqual(countdown(23 * HOUR + 59 * 60 + 40), "1 d");
  assert.strictEqual(countdown(24 * HOUR), "1 d");
  assert.strictEqual(countdown(25 * HOUR), "1 d 1 h");
  assert.strictEqual(countdown(49 * HOUR), "2 d 1 h");
  assert.strictEqual(countdown(144 * HOUR), "6 d");
  assert.strictEqual(countdown(167 * HOUR + 59 * 60), "6 d 23 h");
  assert.strictEqual(countdown(168 * HOUR), "7 d");
  assert.strictEqual(countdown(200 * HOUR), "8 d");
  assert.strictEqual(countdown(45), "45 s");
});

test("a reset's title names the weekday and the time", () => {
  const title = resetTitle("2026-10-02T20:00:00Z", "en-US", "UTC");
  assert.match(title, /Fri/);
  assert.match(title, /8:00/);
});

function dated(email, hours, fields, weekly) {
  const at = new Date(NOW + hours * HOUR * 1000).toISOString();
  const account = card(
    email,
    Object.assign({ nextResetAt: at }, fields),
    0,
    weekly === undefined ? 40 : weekly,
  );
  account.usage.limits[1].resetsAt = at;
  return account;
}

function fleet() {
  const usable = [26, 30, 49, 50, 58, 58.5, 61, 70, 90, 120, 163].map((hours, index) =>
    dated(`u${index}@x`, hours),
  );
  return usable.concat([
    dated("x0@x", 36, { standing: "exhausted", canSwitchHere: false }, 100),
    dated("x1@x", 54, { standing: "exhausted", canSwitchHere: false }, 100),
  ]);
}

const DEFAULT_VIEW = {
  order: "burn",
  group: true,
  show: "all",
  density: "compact",
  theme: "system",
};

function rowsOf(items) {
  return items.filter((item) => item.account).map((item) => item.account.email);
}

test("a duration wraps as one word, and other text is left alone", () => {
  const { unbroken } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.strictEqual(
    unbroken("Fable 55%, resets in 2 d 1 h"),
    "Fable 55%, resets in 2\u00a0d\u00a01\u00a0h",
  );
  assert.strictEqual(unbroken("resets in 22 h 14 min"), "resets in 22\u00a0h\u00a014\u00a0min");
  assert.strictEqual(unbroken("logged in 9 d ago"), "logged in 9\u00a0d ago");
  assert.strictEqual(unbroken("chrome / Iris (Profile 3)"), "chrome / Iris (Profile 3)");
});

test("a reset sentence counts down in days and hours", () => {
  const account = dated(
    "x@x",
    49,
    { standing: "exhausted", hasCredentials: true, refresh: { state: "read" } },
    100,
  );
  assert.strictEqual(sentence(account, NOW).text, "Exhausted, usable in 2 d 1 h");
});

test("the stored view falls back to the defaults on anything it does not recognize, and keeps only its own keys", () => {
  assert.deepStrictEqual(parseView(null), DEFAULT_VIEW);
  assert.deepStrictEqual(parseView("{not json"), DEFAULT_VIEW);
  assert.deepStrictEqual(parseView('"name"'), DEFAULT_VIEW);
  assert.deepStrictEqual(parseView("[1,2]"), DEFAULT_VIEW);
  assert.deepStrictEqual(
    parseView(JSON.stringify({ order: "evil", group: "yes", show: "<img>", density: 3 })),
    DEFAULT_VIEW,
  );
  assert.deepStrictEqual(
    parseView(
      JSON.stringify({
        order: "name",
        group: false,
        show: "spent",
        density: "detailed",
        theme: "dark",
        token: "secret",
        email: "a@x",
      }),
    ),
    { order: "name", group: false, show: "spent", density: "detailed", theme: "dark" },
  );
  assert.deepStrictEqual(
    parseView(JSON.stringify({ order: "reset5" })),
    Object.assign({}, DEFAULT_VIEW, { order: "reset5" }),
  );
});

test("the view is read from ccar.view.v1, and storage that is missing or throws gives the defaults", () => {
  const asked = [];
  const storage = {
    getItem: (key) => {
      asked.push(key);
      return JSON.stringify({ order: "left", show: "usable" });
    },
  };
  assert.deepStrictEqual(
    readView(storage),
    Object.assign({}, DEFAULT_VIEW, { order: "left", show: "usable" }),
  );
  assert.deepStrictEqual(asked, ["ccar.view.v1"]);
  assert.deepStrictEqual(readView(null), DEFAULT_VIEW);
  assert.deepStrictEqual(
    readView({
      getItem: () => {
        throw new Error("blocked");
      },
    }),
    DEFAULT_VIEW,
  );
  assert.deepStrictEqual(readView({ getItem: () => '{"order":"evil"}' }), DEFAULT_VIEW);
});

test("writing the view sets ccar.view.v1 once with the five view values only, and a storage that throws is survived", () => {
  const calls = [];
  const written = writeView(
    { setItem: (key, value) => calls.push([key, value]) },
    {
      order: "reset7",
      group: false,
      show: "paused",
      density: "detailed",
      theme: "light",
      token: "t",
    },
  );
  assert.strictEqual(written, true);
  assert.strictEqual(calls.length, 1);
  assert.strictEqual(calls[0][0], "ccar.view.v1");
  assert.deepStrictEqual(JSON.parse(calls[0][1]), {
    order: "reset7",
    group: false,
    show: "paused",
    density: "detailed",
    theme: "light",
  });
  assert.strictEqual(
    writeView(
      {
        setItem: () => {
          throw new Error("quota");
        },
      },
      DEFAULT_VIEW,
    ),
    false,
  );
  assert.strictEqual(writeView(null, DEFAULT_VIEW), false);
});

test("arranging never touches the server array, and Next up is still read from it", () => {
  const accounts = Object.freeze(fleet());
  const before = accounts.map((account) => account.email);
  const next = recommended(accounts, (account) => account.canSwitchHere, NOW);
  ["burn", "reset7", "reset5", "left", "name"].forEach((order) => {
    [true, false].forEach((group) => {
      const items = arrange(accounts, Object.assign({}, DEFAULT_VIEW, { order, group }), NOW);
      assert.strictEqual(rowsOf(items).length, accounts.length);
      items
        .filter((item) => item.account)
        .forEach((item) => {
          assert.ok(accounts.indexOf(item.account) !== -1);
        });
    });
  });
  assert.deepStrictEqual(
    accounts.map((account) => account.email),
    before,
  );
  assert.strictEqual(
    recommended(accounts, (account) => account.canSwitchHere, NOW),
    next,
  );
});

test("the fleet in burn order is two groups, each headed by its label, count and what its time means", () => {
  const items = arrange(fleet(), DEFAULT_VIEW, NOW);
  const headers = items.filter((item) => item.group);
  assert.deepStrictEqual(
    headers.map((item) => item.group.text),
    ["Usable · 11 · soonest 7-day reset first", "Exhausted · 2 · usable again at the 7-day reset"],
  );
  assert.deepStrictEqual(
    rowsOf(items),
    fleet().map((account) => account.email),
  );
  assert.strictEqual(items[0].group.key, "usable");
  assert.strictEqual(items[12].group.key, "exhausted");
});

test("no row crosses a group while grouping is on, whatever the order", () => {
  const accounts = fleet();
  accounts[11].usage.limits[1].resetsAt = new Date(NOW + HOUR * 1000).toISOString();
  accounts[11].email = "aaa@x";
  ["burn", "reset7", "reset5", "left", "name"].forEach((order) => {
    let current = null;
    arrange(accounts, Object.assign({}, DEFAULT_VIEW, { order }), NOW).forEach((item) => {
      if (item.group) {
        current = item.group.key;
        return;
      }
      assert.strictEqual(groupOf(item.account, NOW), current, `${order}: ${item.account.email}`);
    });
  });
  const flat = arrange(
    accounts,
    Object.assign({}, DEFAULT_VIEW, { order: "reset7", group: false }),
    NOW,
  );
  assert.strictEqual(flat.filter((item) => item.group).length, 0);
  assert.strictEqual(rowsOf(flat)[0], "aaa@x");
});

test("an order other than burn sorts inside each server group, ties in server order", () => {
  const accounts = [
    dated("b@x", 50, {}, 10),
    dated("a@x", 30, {}, 70),
    dated("c@x", 40, {}, 10),
    dated("z@x", 20, { standing: "exhausted" }, 100),
  ];
  const view = (order) => Object.assign({}, DEFAULT_VIEW, { order });
  assert.deepStrictEqual(rowsOf(arrange(accounts, view("burn"), NOW)), [
    "b@x",
    "a@x",
    "c@x",
    "z@x",
  ]);
  assert.deepStrictEqual(rowsOf(arrange(accounts, view("reset7"), NOW)), [
    "a@x",
    "c@x",
    "b@x",
    "z@x",
  ]);
  assert.deepStrictEqual(rowsOf(arrange(accounts, view("left"), NOW)), [
    "b@x",
    "c@x",
    "a@x",
    "z@x",
  ]);
  assert.deepStrictEqual(rowsOf(arrange(accounts, view("name"), NOW)), [
    "a@x",
    "b@x",
    "c@x",
    "z@x",
  ]);
});

test("the name order reads the display name, not the address", () => {
  const accounts = [
    dated("a@x", 10, { roster: { alias: "Zed" } }),
    dated("b@x", 20, { roster: { alias: "amy" } }),
  ];
  assert.deepStrictEqual(
    rowsOf(arrange(accounts, Object.assign({}, DEFAULT_VIEW, { order: "name" }), NOW)),
    ["b@x", "a@x"],
  );
});

test("undated resets sort last, and a window that reset since its read counts as undated", () => {
  const accounts = [
    dated("none@x", 10),
    dated("late@x", 90),
    dated("reset@x", 5),
    dated("soon@x", 30),
  ];
  accounts[0].usage.limits[1].resetsAt = null;
  accounts[2].usage.limits[1].windowReset = true;
  [true, false].forEach((group) => {
    assert.deepStrictEqual(
      rowsOf(arrange(accounts, Object.assign({}, DEFAULT_VIEW, { order: "reset7", group }), NOW)),
      ["soon@x", "late@x", "none@x", "reset@x"],
    );
  });
  const five = [dated("a@x", 10), dated("b@x", 20)];
  five[1].usage.limits[0].resetsAt = new Date(NOW + 2 * HOUR * 1000).toISOString();
  assert.deepStrictEqual(
    rowsOf(arrange(five, Object.assign({}, DEFAULT_VIEW, { order: "reset5" }), NOW)),
    ["b@x", "a@x"],
  );
});

test("with grouping off, burn order is the server order with no headers", () => {
  const items = arrange(fleet(), Object.assign({}, DEFAULT_VIEW, { group: false }), NOW);
  assert.strictEqual(items.filter((item) => item.group).length, 0);
  assert.deepStrictEqual(
    rowsOf(items),
    fleet().map((account) => account.email),
  );
});

test("groups are runs in server order, so an in-use unread account and an idle one head separate groups", () => {
  const accounts = [
    dated("u@x", 10),
    card("live@x", { standing: "unread", isLive: true }, null, null),
    dated("x@x", 30, { standing: "exhausted" }, 100),
    card("idle@x", { standing: "unread" }, null, null),
  ];
  const items = arrange(accounts, DEFAULT_VIEW, NOW);
  assert.deepStrictEqual(
    items.map((item) => (item.group ? `g:${item.group.key}` : item.account.email)),
    ["g:usable", "u@x", "g:unread-in-use", "live@x", "g:exhausted", "x@x", "g:unread", "idle@x"],
  );
});

test("every standing has a group label and says what its time means", () => {
  const texts = [
    "usable",
    "unread-in-use",
    "model-limited",
    "limited",
    "exhausted",
    "unread",
    "paused",
  ].map((key) => groupHeading(key, 2, "burn", "Fable").text);
  assert.deepStrictEqual(texts, [
    "Usable · 2 · soonest 7-day reset first",
    "In use, not read · 2 · no figures yet",
    "Fable limit reached · 2 · usable again at the Fable weekly reset",
    "5-hour limit reached · 2 · usable again at the 5-hour reset",
    "Exhausted · 2 · usable again at the 7-day reset",
    "Not read · 2 · no figures yet",
    "Paused · 2 · left out of rotation",
  ]);
  assert.strictEqual(groupHeading("usable", 3, "name").text, "Usable · 3 · by name");
  assert.strictEqual(groupHeading("usable", 3, "left").text, "Usable · 3 · most left first");
  assert.strictEqual(
    groupHeading("usable", 3, "reset5").text,
    "Usable · 3 · soonest 5-hour reset first",
  );
  assert.strictEqual(
    groupHeading("model-limited", 1, "burn", null).text,
    "Model limit reached · 1 · usable again at the model's weekly reset",
  );
});

test("a filter hides rows without dropping them, and hides a header left with nothing under it", () => {
  const accounts = fleet();
  const items = arrange(accounts, Object.assign({}, DEFAULT_VIEW, { show: "usable" }), NOW);
  assert.strictEqual(rowsOf(items).length, 13);
  assert.deepStrictEqual(
    items.filter((item) => item.account && !item.hidden).map((item) => item.account.email),
    accounts.slice(0, 11).map((account) => account.email),
  );
  const headers = items.filter((item) => item.group);
  assert.deepStrictEqual(
    headers.map((item) => [item.group.text, item.hidden]),
    [
      ["Usable · 11 · soonest 7-day reset first", false],
      ["Exhausted · 0 · usable again at the 7-day reset", true],
    ],
  );
  const spent = arrange(accounts, Object.assign({}, DEFAULT_VIEW, { show: "spent" }), NOW);
  assert.deepStrictEqual(
    spent.filter((item) => item.account && !item.hidden).map((item) => item.account.email),
    ["x0@x", "x1@x"],
  );
});

test("needs attention is any warning or error on the row, never a spent window alone", () => {
  const fine = dated("fine@x", 30, { hasCredentials: true, refresh: { state: "read" } });
  assert.strictEqual(needsAttention(fine, NOW, [fine]), false);
  assert.strictEqual(
    needsAttention(
      dated(
        "spent@x",
        30,
        { standing: "exhausted", hasCredentials: true, refresh: { state: "read" } },
        100,
      ),
      NOW,
      [],
    ),
    false,
  );
  const stale = card("stale@x", { hasCredentials: true, refresh: { state: "read" } }, 10, 10, 45);
  const failed = dated("failed@x", 30, {
    hasCredentials: true,
    refresh: { state: "read-failed", message: "Usage read failed" },
  });
  const loggedOut = dated("out@x", 30, {
    hasCredentials: true,
    refresh: { state: "read" },
    cliLoggedOut: "Logged out of the CLI",
  });
  const expiring = dated("soon@x", 30, {
    hasCredentials: true,
    refresh: { state: "read" },
    loginExpiresAt: new Date(NOW + 3 * 86400000).toISOString(),
  });
  const later = dated("later@x", 30, {
    hasCredentials: true,
    refresh: { state: "read" },
    loginExpiresAt: new Date(NOW + 20 * 86400000).toISOString(),
  });
  const token = dated("token@x", 30, {
    hasCredentials: true,
    refresh: { state: "read" },
    roster: { ciRoles: [{ name: "Lane", tokenSetOn: "2025-10-20", tokenSecret: "T" }] },
  });
  const noLogin = dated("new@x", 30, { hasCredentials: false, refresh: { state: "needs-login" } });
  [stale, failed, loggedOut, expiring, token, noLogin].forEach((account) => {
    assert.strictEqual(needsAttention(account, NOW, [account]), true, account.email);
  });
  assert.strictEqual(needsAttention(later, NOW, [later]), false);
  assert.strictEqual(shows(failed, "attention", NOW, [failed]), true);
  assert.strictEqual(shows(fine, "attention", NOW, [fine]), false);
});

test("each filter keeps its own rows, and the counts say how many each would show", () => {
  const accounts = [
    dated("u@x", 10, { hasCredentials: true, refresh: { state: "read" } }),
    dated("l@x", 10, { standing: "limited", hasCredentials: true, refresh: { state: "read" } }),
    dated("m@x", 10, {
      standing: "model-limited",
      hasCredentials: true,
      refresh: { state: "read" },
    }),
    dated("p@x", 10, {
      standing: "paused",
      hasCredentials: true,
      refresh: { state: "read" },
      roster: { paused: true },
    }),
    dated(
      "e@x",
      10,
      { standing: "exhausted", hasCredentials: true, refresh: { state: "stranded" } },
      100,
    ),
  ];
  const kept = (show) =>
    accounts
      .filter((account) => shows(account, show, NOW, accounts))
      .map((account) => account.email);
  assert.deepStrictEqual(kept("all"), ["u@x", "l@x", "m@x", "p@x", "e@x"]);
  assert.deepStrictEqual(kept("usable"), ["u@x"]);
  assert.deepStrictEqual(kept("spent"), ["l@x", "m@x", "e@x"]);
  assert.deepStrictEqual(kept("paused"), ["p@x"]);
  assert.deepStrictEqual(kept("attention"), ["e@x"]);
  assert.deepStrictEqual(filterCounts(accounts, NOW), {
    all: 5,
    usable: 1,
    attention: 1,
    spent: 3,
    paused: 1,
  });
});

test("the layout key changes with what is displayed and nothing else", () => {
  const accounts = fleet();
  const view = DEFAULT_VIEW;
  const key = layoutKey(arrange(accounts, view, NOW), view.density);
  assert.strictEqual(reordered(key, layoutKey(arrange(fleet(), view, NOW), view.density)), false);
  assert.strictEqual(reordered(key, layoutKey(arrange(accounts, view, NOW), "detailed")), true);
  assert.strictEqual(
    reordered(
      key,
      layoutKey(arrange(accounts, Object.assign({}, view, { show: "usable" }), NOW), view.density),
    ),
    true,
  );
  assert.strictEqual(
    reordered(
      key,
      layoutKey(arrange(accounts, Object.assign({}, view, { group: false }), NOW), view.density),
    ),
    true,
  );
  assert.strictEqual(
    reordered(key, layoutKey(arrange(accounts.slice().reverse(), view, NOW), view.density)),
    true,
  );
  assert.strictEqual(reordered(key, key.slice(0, -1)), true);
  const changedFigures = fleet();
  changedFigures[0].usage.limits[1].percent = 77;
  assert.strictEqual(
    reordered(key, layoutKey(arrange(changedFigures, view, NOW), view.density)),
    false,
  );
  const none = layoutKey(
    arrange(accounts, Object.assign({}, view, { show: "paused" }), NOW),
    view.density,
  );
  assert.ok(none.indexOf("empty") !== -1);
});

test("the fleet summary counts usable accounts, the 7-day quota they have left, the next reset and the next account back", () => {
  const accounts = fleet();
  const summary = fleetSummary(accounts, NOW);
  assert.strictEqual(summary.usable, 11);
  assert.strictEqual(summary.total, 13);
  assert.strictEqual(summary.weeklyLeft, 6.6);
  assert.strictEqual(summary.nextReset.account.email, "u0@x");
  assert.strictEqual(summary.nextBack.account.email, "x0@x");
  const spentOnly = fleetSummary(accounts.slice(11), NOW);
  assert.strictEqual(spentOnly.usable, 0);
  assert.strictEqual(spentOnly.weeklyLeft, null);
  assert.strictEqual(spentOnly.nextReset, null);
  assert.strictEqual(fleetSummary(accounts.slice(0, 11), NOW).nextBack, null);
});

const {
  fiveHourShown,
  modelLabel,
  ciSummary,
  cellReading,
  rowNotices,
  figuresAsOf,
  alertRole,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

test("the 5-hour column is shown only when some account's plan has the window", () => {
  const ultraOnly = card("u@x", {}, null, 10);
  ultraOnly.usage.limits[0] = limit("session", null, { known: false, notApplicable: true });
  assert.strictEqual(fiveHourShown([ultraOnly]), false);
  assert.strictEqual(fiveHourShown([ultraOnly, card("p@x", {}, 30, 10)]), true);
  assert.strictEqual(fiveHourShown([]), false);
});

test("the model-weekly heading is the one label the known windows share, else a generic name", () => {
  const fable = (email, label, known) => {
    const account = card(email, {}, 0, 0);
    account.usage.limits[2] = limit("weekly_scoped", 10, { label, known });
    return account;
  };
  assert.strictEqual(
    modelLabel([
      fable("a@x", "Fable", true),
      fable("b@x", "Fable", true),
      fable("c@x", "scoped", false),
    ]),
    "Fable",
  );
  assert.strictEqual(
    modelLabel([fable("a@x", "Fable", true), fable("b@x", "Opus", true)]),
    "Model weekly",
  );
  assert.strictEqual(modelLabel([fable("c@x", "scoped", false)]), "Model weekly");
});

test("the compact CI chip counts the roles in their worst tone and lists every badge in its title", () => {
  const roster = { ciRoles: [{ name: "a" }, { name: "b" }] };
  assert.deepStrictEqual(
    ciSummary(roster, [
      { kind: "ok", text: "a · token" },
      { kind: "warn", text: "b · token · split" },
      { text: "CI token" },
    ]),
    {
      kind: "warn",
      text: "CI · 2 roles",
      title: "CI · 2 roles\na · token\nb · token · split\nCI token",
    },
  );
  assert.strictEqual(
    ciSummary({ ciRoles: [{ name: "a" }] }, [{ kind: "crit", text: "a · token · expired" }]).text,
    "CI · 1 role",
  );
  assert.strictEqual(
    ciSummary({ ciRoles: [{ name: "a" }] }, [{ kind: "crit", text: "x" }]).kind,
    "crit",
  );
  assert.strictEqual(
    ciSummary({ ciRoles: [] }, [{ kind: "ok", text: "CI token · 2026-01-01" }]),
    null,
  );
  assert.strictEqual(ciSummary(null, []), null);
});

test("a ledger cell's figure is a percentage, or a short muted mark with the reading in its title", () => {
  assert.deepStrictEqual(cellReading(limit("weekly_all", 97.6)), {
    text: "98%",
    title: null,
    muted: false,
  });
  assert.deepStrictEqual(cellReading(limit("session", null, { notApplicable: true })), {
    text: "\u2013",
    title: "not on this plan",
    muted: true,
  });
  assert.deepStrictEqual(cellReading(limit("session", null, { known: false })), {
    text: "\u2013",
    title: "unknown",
    muted: true,
  });
  assert.deepStrictEqual(cellReading(limit("session", 40, { windowReset: true })), {
    text: "reset",
    title: "window reset since last read",
    muted: true,
  });
  assert.deepStrictEqual(cellReading(undefined), {
    text: "\u2013",
    title: "not on this plan",
    muted: true,
  });
});

test("a row keeps its warnings on its face and leaves neutral facts to Detailed", () => {
  const dashboard = { refresh: { inProgress: false } };
  const read = { hasCredentials: true, refresh: { state: "read" } };
  const fine = dated(
    "fine@x",
    30,
    Object.assign(
      { loginExpiresAt: new Date(NOW + 20 * 86400000).toISOString(), loggedInAt: minutesAgo(600) },
      read,
    ),
  );
  assert.deepStrictEqual(rowNotices(fine, dashboard, NOW, [fine]), []);
  const refreshing = dated("busy@x", 30, { hasCredentials: true, refresh: { state: "idle" } });
  assert.deepStrictEqual(
    rowNotices(refreshing, { refresh: { inProgress: true } }, NOW, [refreshing]),
    [],
  );
  const stale = card("stale@x", read, 10, 10, 45);
  assert.deepStrictEqual(rowNotices(stale, dashboard, NOW, [stale]), [
    "read 45 min ago, may be out of date",
  ]);
  stale.usage.source = "refresh";
  assert.match(
    rowNotices(stale, dashboard, NOW, [stale])[0],
    /^as of .*45 min ago via refresh; may be out of date$/,
  );
  const failed = dated("failed@x", 30, {
    hasCredentials: true,
    refresh: { state: "read-failed", message: "Usage read failed" },
  });
  assert.deepStrictEqual(rowNotices(failed, dashboard, NOW, [failed]), ["Usage read failed"]);
  const out = dated(
    "out@x",
    30,
    Object.assign({ cliLoggedOut: "The CLI logged out of this account; log in again." }, read),
  );
  assert.deepStrictEqual(rowNotices(out, dashboard, NOW, [out]), [
    "The CLI logged out of this account; log in again.",
  ]);
  const soon = dated(
    "soon@x",
    30,
    Object.assign({ loginExpiresAt: new Date(NOW + 3 * 86400000).toISOString() }, read),
  );
  assert.deepStrictEqual(rowNotices(soon, dashboard, NOW, [soon]), ["login expires in 3 d"]);
  const shared = dated(
    "shared@x",
    30,
    Object.assign(
      { browserProfileWarning: "Shares browser profile with other@x; change one in Edit." },
      read,
    ),
  );
  assert.deepStrictEqual(rowNotices(shared, dashboard, NOW, [shared]), [
    "Shares browser profile with other@x; change one in Edit.",
  ]);
  assert.strictEqual(needsAttention(shared, NOW, [shared]), true);
  assert.strictEqual(needsAttention(dated("plain@x", 30, read), NOW, []), false);
  const token = dated(
    "token@x",
    30,
    Object.assign(
      { roster: { ciRoles: [{ name: "Lane", tokenSetOn: "2025-10-20", tokenSecret: "T" }] } },
      read,
    ),
  );
  assert.match(
    rowNotices(token, dashboard, NOW, [token])[0],
    /^When the CI token expires on 2026-10-20, these roles stop: Lane$/,
  );
});

test("the ledger's figures are dated by the capture most accounts share, the later on a tie", () => {
  const at = (minutes) => {
    const account = card("x@x", {}, 0, 0, minutes);
    return account;
  };
  assert.strictEqual(figuresAsOf([at(10), at(10), at(2)]), minutesAgo(10));
  assert.strictEqual(figuresAsOf([at(10), at(2)]), minutesAgo(2));
  const unread = card("u@x", {}, 0, 0);
  unread.usage.capturedAt = null;
  assert.strictEqual(figuresAsOf([unread]), null);
});

test("a best-spare button shows the role alone and keeps the full label for its name", () => {
  assert.strictEqual(
    alertRole("Assign reviews_security to best spare elif.yilmaz.lab"),
    "reviews_security",
  );
  assert.strictEqual(
    alertRole("Assign legacy (review lanes) (lane-two) to best spare Spare"),
    "legacy (review lanes) (lane-two)",
  );
  assert.strictEqual(alertRole("Something else"), "Something else");
});

const {
  motionKeys,
  motionPlan,
  pickControl,
  viewAnnouncement,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

test("the reorder motion keys a row by its address and each header by its run, so two runs of one group stay apart", () => {
  const items = [
    { group: { key: "usable" } },
    { account: { email: "a@x" } },
    { group: { key: "unread" } },
    { account: { email: "b@x" } },
    { group: { key: "exhausted" } },
    { account: { email: "c@x" } },
    { group: { key: "unread" } },
    { account: { email: "d@x" } },
  ];
  assert.deepStrictEqual(motionKeys(items), [
    "g:usable:1",
    "r:a@x",
    "g:unread:1",
    "r:b@x",
    "g:exhausted:1",
    "r:c@x",
    "g:unread:2",
    "r:d@x",
  ]);
});

test("the reorder motion moves what moved a pixel or more, fades in what was not shown, and leaves the rest", () => {
  const before = { "r:a": 100, "r:b": 150, "r:c": 200.4 };
  const after = { "r:a": 150, "r:b": 100, "r:c": 200, "r:d": 250 };
  assert.deepStrictEqual(motionPlan(before, after), [
    { key: "r:a", dy: -50 },
    { key: "r:b", dy: 50 },
    { key: "r:d", enter: true },
  ]);
  assert.deepStrictEqual(motionPlan(before, {}), []);
});

test("a rebuilt row gives the focus back to the same control by its label, and to none when the control went away", () => {
  const labels = ["Rename this account", "This machine", "WSL", "More actions for a"];
  assert.strictEqual(pickControl(labels, { index: 2, label: "WSL" }), 2);
  assert.strictEqual(
    pickControl(["Rename this account", "Log in again", "This machine", "WSL"], {
      index: 2,
      label: "WSL",
    }),
    3,
  );
  assert.strictEqual(pickControl(labels, { index: 1, label: "Log in again" }), -1);
});

test("a view change is said in one sentence: the order, the rows shown, and what differs from the default", () => {
  const view = { order: "reset7", group: true, show: "all", density: "compact" };
  assert.strictEqual(viewAnnouncement(view, 11, 13), "Sorted by 7-day reset, 11 accounts shown");
  assert.strictEqual(
    viewAnnouncement(Object.assign({}, view, { order: "burn", show: "attention" }), 3, 13),
    "Sorted by burn order, 3 of 13 accounts shown: Needs attention",
  );
  assert.strictEqual(
    viewAnnouncement(Object.assign({}, view, { group: false, density: "detailed" }), 1, 1),
    "Sorted by 7-day reset, not grouped, 1 account shown, detailed rows",
  );
});

const {
  credentialBlocked,
  usableNow,
  rowStatus,
  localStamps,
  fiveHourSparse,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

function blocked(email, hours, fields) {
  return dated(
    email,
    hours,
    Object.assign({ hasCredentials: true, refresh: { state: "read" } }, fields),
  );
}

test("a usable account whose login blocks a switch is not usable now, and a paused login or a held slot is", () => {
  const fine = blocked("fine@x", 10);
  const loggedOut = blocked("out@x", 10, {
    cliLoggedOut: "The CLI on wsl logged out",
    isLive: true,
  });
  const expired = blocked("exp@x", 10, { loginExpiresAt: new Date(NOW - 1000).toISOString() });
  const missing = blocked("new@x", 10, { hasCredentials: false });
  const stranded = blocked("str@x", 10, {
    refresh: { state: "stranded", message: "credentials stranded in recovery" },
  });
  const paused = blocked("pau@x", 10, { loginPaused: true });
  const held = blocked("held@x", 10, { hasCredentials: false, heldAway: true });
  [loggedOut, expired, missing, stranded].forEach((account) => {
    assert.strictEqual(credentialBlocked(account, NOW), true, account.email);
    assert.strictEqual(usableNow(account, NOW), false, account.email);
    assert.strictEqual(groupOf(account, NOW), "usable", account.email);
  });
  [fine, paused, held].forEach((account) => {
    assert.strictEqual(credentialBlocked(account, NOW), false, account.email);
    assert.strictEqual(usableNow(account, NOW), true, account.email);
    assert.strictEqual(groupOf(account, NOW), "usable", account.email);
  });
  assert.strictEqual(
    groupOf(blocked("x@x", 10, { standing: "exhausted", hasCredentials: false }), NOW),
    "exhausted",
  );
});

test("blocked logins stay in the Usable group in the server's order, the Usable chip counts them, and the summary counts only the ready ones", () => {
  const accounts = [
    blocked("u1@x", 10),
    blocked("b1@x", 20, { hasCredentials: false }),
    blocked("u2@x", 30),
    blocked("b2@x", 40, { loginExpiresAt: new Date(NOW - 1000).toISOString() }),
    blocked("u3@x", 50),
    dated("x@x", 5, { standing: "exhausted" }, 100),
  ];
  const before = accounts.map((account) => account.email);
  const items = arrange(accounts, DEFAULT_VIEW, NOW);
  assert.deepStrictEqual(
    items.map((item) => (item.group ? item.group.text : item.account.email)),
    [
      "Usable · 5 · soonest 7-day reset first",
      "u1@x",
      "b1@x",
      "u2@x",
      "b2@x",
      "u3@x",
      "Exhausted · 1 · usable again at the 7-day reset",
      "x@x",
    ],
  );
  assert.deepStrictEqual(
    rowsOf(arrange(accounts, Object.assign({}, DEFAULT_VIEW, { group: false }), NOW)),
    before,
  );
  assert.deepStrictEqual(
    accounts.map((account) => account.email),
    before,
  );
  assert.strictEqual(fleetSummary(accounts, NOW).usable, 3);
  assert.strictEqual(filterCounts(accounts, NOW).usable, 5);
  assert.deepStrictEqual(
    rowsOf(arrange(accounts, Object.assign({}, DEFAULT_VIEW, { order: "reset7" }), NOW)),
    ["u1@x", "b1@x", "u2@x", "b2@x", "u3@x", "x@x"],
  );
});

test("a usable account in the red near a limit needs attention, one in the orange does not", () => {
  assert.strictEqual(needsAttention(blocked("red@x", 10, {}), NOW, []), false);
  const red = blocked("red@x", 10);
  red.usage.limits[1].percent = 92;
  const orange = blocked("orange@x", 10);
  orange.usage.limits[1].percent = 80;
  assert.strictEqual(needsAttention(red, NOW, [red]), true);
  assert.strictEqual(needsAttention(orange, NOW, [orange]), false);
});

test("the ledger's status says the state in a few words, no reset and no age, and nothing for a plain usable account", () => {
  const near = blocked("n@x", 10);
  near.usage.limits[1].percent = 92;
  near.usage.limits[1].label = "7-day";
  assert.deepStrictEqual(rowStatus(near, NOW), { kind: "crit", text: "Near 7-day limit" });
  assert.deepStrictEqual(rowStatus(blocked("e@x", 49, { standing: "exhausted" }), NOW), {
    kind: "crit",
    text: "Exhausted",
  });
  assert.deepStrictEqual(rowStatus(blocked("l@x", 2, { standing: "limited" }), NOW), {
    kind: "crit",
    text: "5-hour limit reached",
  });
  assert.deepStrictEqual(
    rowStatus(blocked("m@x", 50, { standing: "model-limited", limitedModel: "Fable" }), NOW),
    { kind: "crit", text: "Fable limit reached" },
  );
  assert.deepStrictEqual(rowStatus(blocked("p@x", 10, { loginPaused: true }), NOW), {
    kind: "warn",
    text: "Login paused",
  });
  assert.deepStrictEqual(
    rowStatus(blocked("x@x", 10, { loginExpiresAt: new Date(NOW - 1000).toISOString() }), NOW),
    { kind: "crit", text: "Login expired" },
  );
  assert.deepStrictEqual(
    rowStatus(card("s@x", { hasCredentials: true, refresh: { state: "read" } }, 10, 10, 45), NOW),
    { kind: "warn", text: "May be out of date" },
  );
  assert.deepStrictEqual(rowStatus(blocked("ok@x", 10), NOW), { kind: "ok", text: "" });
});

test("a server sentence's UTC stamps are said in local time, and other text is left alone", () => {
  assert.strictEqual(
    localStamps("superseded here on 2026-11-14 21:43:10Z. Switching", "en-US", "America/New_York"),
    "superseded here on Nov 14, 4:43 PM. Switching",
  );
  assert.strictEqual(localStamps("at 2026-11-14T21:43Z", "en-US", "UTC"), "at Nov 14, 9:43 PM");
  assert.strictEqual(localStamps("no stamp, 2026-11-14 only"), "no stamp, 2026-11-14 only");
});

test("the 5-hour column narrows when under one account in five has a 5-hour figure", () => {
  const without = (email) => card(email, {}, null, 10);
  const some = [card("a@x", {}, 30, 10)].concat(
    ["b", "c", "d", "e", "f"].map((name) => without(`${name}@x`)),
  );
  some.forEach((account) => {
    if (account.email !== "a@x") {
      account.usage.limits[0].known = false;
    }
  });
  assert.strictEqual(fiveHourSparse(some), true);
  assert.strictEqual(fiveHourSparse(some.slice(0, 5)), false);
});

test("a row's reset names the window nextResetAt belongs to under every order but the two reset orders", () => {
  const { resetWindowOf } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const limited = { standing: "limited" };
  const model = { standing: "model-limited", limitedModel: "Fable" };
  ["burn", "left", "name"].forEach((order) => {
    assert.strictEqual(resetWindowOf(order, limited), "5-hour");
    assert.strictEqual(resetWindowOf(order, model), "Fable weekly");
    assert.strictEqual(resetWindowOf(order, { standing: "usable" }), "7-day");
  });
  assert.strictEqual(resetWindowOf("reset7", limited), "7-day");
  assert.strictEqual(resetWindowOf("reset5", model), "5-hour");
});

const ASSIGN_CATALOG = {
  configured: true,
  organization: "octo",
  roles: [
    {
      prefix: "AUTOMATIONS",
      organization: "octo",
      tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN",
      keySecret: "AUTOMATIONS_CLAUDE_API_KEY",
      keyed: true,
      category: "lane",
    },
    {
      prefix: "FALLBACK",
      organization: "octo",
      tokenSecret: "FALLBACK_CLAUDE_CODE_OAUTH_TOKEN",
      keySecret: null,
      keyed: false,
      category: "extra",
    },
  ],
};
const BOTH_HALVES = {
  email: "both@x",
  roster: {
    ciTokenStoredOn: "2026-11-01",
    consoleApiKeySetOn: "2026-11-01",
    ciRoles: [AUTOMATIONS_TOKEN],
  },
};
const TOKEN_HALF = { email: "token@x", roster: { ciTokenStoredOn: "2026-11-01", ciRoles: [] } };
const NO_HALVES = { email: "none@x", roster: { ciRoles: [] } };
const ASSIGN_ACCOUNTS = [BOTH_HALVES, TOKEN_HALF, NO_HALVES];

test("every role row keeps its current backer until the owner picks an account", () => {
  const { assignRows } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const roles = assignableRoles(ASSIGN_ACCOUNTS, null, ASSIGN_CATALOG);
  const rows = assignRows(ASSIGN_ACCOUNTS, roles, []);
  assert.deepStrictEqual(
    rows.map((row) => [row.current, row.chosen, row.changed, row.missing]),
    [
      ["both@x", null, false, []],
      [null, null, false, []],
    ],
  );
  assert.strictEqual(rows[0].role, roles[0]);
});

test("Set all points every role row at the seed account", () => {
  const {
    assignRows,
    seededChoices,
  } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const roles = assignableRoles(ASSIGN_ACCOUNTS, null, ASSIGN_CATALOG);
  const choices = seededChoices(roles, "token@x");
  assert.deepStrictEqual(choices, ["token@x", "token@x"]);
  assert.deepStrictEqual(
    assignRows(ASSIGN_ACCOUNTS, roles, choices).map((row) => [row.chosen, row.changed]),
    [
      ["token@x", true],
      ["token@x", true],
    ],
  );
});

test("one account sends every half a role reads, and a token-only role never gets a key half", () => {
  const { assignRows } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const roles = assignableRoles(ASSIGN_ACCOUNTS, null, ASSIGN_CATALOG);
  const rows = assignRows(ASSIGN_ACCOUNTS, roles, ["both@x", "both@x"]);
  assert.deepStrictEqual(
    rows.map((row) => row.halves),
    ["both", "token"],
  );
});

test("a changed row names each half its chosen account has not stored", () => {
  const { assignRows } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const roles = assignableRoles(ASSIGN_ACCOUNTS, null, ASSIGN_CATALOG);
  assert.deepStrictEqual(
    assignRows(ASSIGN_ACCOUNTS, roles, ["token@x", "token@x"]).map((row) => row.missing),
    [["no API key stored"], []],
  );
  assert.deepStrictEqual(
    assignRows(ASSIGN_ACCOUNTS, roles, ["none@x", "none@x"]).map((row) => row.missing),
    [["no CI token stored", "no API key stored"], ["no CI token stored"]],
  );
  assert.deepStrictEqual(
    assignRows(ASSIGN_ACCOUNTS, roles, ["both@x", "both@x"]).map((row) => row.missing),
    [[], []],
  );
});

test("Apply counts the changed rows and stays off with none, or while a changed row lacks a half", () => {
  const {
    assignRows,
    applyState,
  } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const roles = assignableRoles(ASSIGN_ACCOUNTS, null, ASSIGN_CATALOG);
  const state = (choices) => applyState(assignRows(ASSIGN_ACCOUNTS, roles, choices));
  assert.deepStrictEqual(state([]), { count: 0, text: "Apply 0 changes", disabled: true });
  assert.deepStrictEqual(state([null, "token@x"]), {
    count: 1,
    text: "Apply 1 change",
    disabled: false,
  });
  assert.deepStrictEqual(state(["both@x", "token@x"]), {
    count: 2,
    text: "Apply 2 changes",
    disabled: false,
  });
  assert.deepStrictEqual(state(["token@x", "token@x"]), {
    count: 2,
    text: "Apply 2 changes",
    disabled: true,
  });
});

test("the batch body sends only changed rows, with cost answers for each account that sends a key", () => {
  const {
    assignRows,
    batchBody,
    keyAccounts,
  } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const roles = assignableRoles(ASSIGN_ACCOUNTS, null, ASSIGN_CATALOG);
  const off = { autoReload: "off", extraUsage: "off" };
  const rows = assignRows(ASSIGN_ACCOUNTS, roles, ["both@x", "token@x"]);
  assert.deepStrictEqual(keyAccounts(rows), ["both@x"]);
  assert.deepStrictEqual(batchBody(rows, { "both@x": off, "token@x": off }), {
    rows: [
      {
        account: "both@x",
        role: { tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" },
        halves: "both",
      },
      {
        account: "token@x",
        role: { tokenSecret: "FALLBACK_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" },
        halves: "token",
      },
    ],
    costSettings: { "both@x": { autoReload: "off", extraUsage: "off" } },
  });
  const tokenOnly = assignRows(ASSIGN_ACCOUNTS, roles, [null, "both@x"]);
  assert.deepStrictEqual(keyAccounts(tokenOnly), []);
  assert.deepStrictEqual(batchBody(tokenOnly, {}), {
    rows: [
      {
        account: "both@x",
        role: { tokenSecret: "FALLBACK_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" },
        halves: "token",
      },
    ],
    costSettings: {},
  });
  assert.ok(
    batchBody(rows, { "both@x": { autoReload: "off", extraUsage: "" } }).error.startsWith(
      "Answer both",
    ),
  );
  assert.ok(batchBody(rows, {}).error.startsWith("Answer both"));
});

const FALLBACK_TOKEN = {
  prefix: "FALLBACK",
  organization: "octo",
  tokenSecret: "FALLBACK_CLAUDE_CODE_OAUTH_TOKEN",
  keySecret: null,
  tokenSetOn: "2026-10-01",
  keySetOn: null,
};
const AUTOMATIONS_BOTH = Object.assign({}, AUTOMATIONS_TOKEN, { keySetOn: "2026-10-01" });

test("a chosen account that already holds every half its role reads leaves the row unchanged and unsent", () => {
  const {
    assignRows,
    applyState,
    batchBody,
  } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const holder = {
    email: "holder@x",
    roster: {
      ciTokenStoredOn: "2026-11-01",
      consoleApiKeySetOn: "2026-11-01",
      ciRoles: [AUTOMATIONS_BOTH, FALLBACK_TOKEN],
    },
  };
  const accounts = [holder, TOKEN_HALF];
  const roles = assignableRoles(accounts, null, ASSIGN_CATALOG);
  const same = assignRows(accounts, roles, ["holder@x", "holder@x"]);
  assert.deepStrictEqual(
    same.map((row) => [row.chosen, row.changed]),
    [
      ["holder@x", false],
      ["holder@x", false],
    ],
  );
  assert.strictEqual(applyState(same).count, 0);
  assert.deepStrictEqual(batchBody(same, {}).rows, []);
  assert.deepStrictEqual(
    assignRows(accounts, roles, ["token@x", "holder@x"]).map((row) => row.changed),
    [true, false],
  );
});

test("a keyed role whose key another account holds is changed when its token holder is chosen", () => {
  const { assignRows } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const tokenSide = {
    email: "tokenside@x",
    roster: {
      ciTokenStoredOn: "2026-11-01",
      consoleApiKeySetOn: "2026-11-01",
      ciRoles: [AUTOMATIONS_TOKEN],
    },
  };
  const keySide = {
    email: "keyside@x",
    roster: {
      ciTokenStoredOn: "2026-11-01",
      consoleApiKeySetOn: "2026-11-01",
      ciRoles: [AUTOMATIONS_KEY],
    },
  };
  const accounts = [tokenSide, keySide];
  const roles = assignableRoles(accounts, null, ASSIGN_CATALOG);
  assert.deepStrictEqual(
    assignRows(accounts, roles, ["tokenside@x"]).map((row) => row.changed),
    [true, false],
  );
  assert.deepStrictEqual(
    assignRows(accounts, roles, ["keyside@x"]).map((row) => row.changed),
    [true, false],
  );
});

test("a keyed row sends the halves its Send select names, and a token-only row always sends the token", () => {
  const {
    assignRows,
    SEND_CHOICES,
  } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const roles = assignableRoles(ASSIGN_ACCOUNTS, null, ASSIGN_CATALOG);
  assert.deepStrictEqual(
    SEND_CHOICES.map((choice) => [choice.value, choice.label]),
    [
      ["both", "Token + key"],
      ["token", "Token only"],
      ["key", "Key only"],
    ],
  );
  assert.deepStrictEqual(
    assignRows(ASSIGN_ACCOUNTS, roles, ["both@x", "both@x"], ["token", "key"]).map(
      (row) => row.halves,
    ),
    ["token", "token"],
  );
  assert.deepStrictEqual(
    assignRows(ASSIGN_ACCOUNTS, roles, ["both@x", "both@x"], ["key"]).map((row) => row.halves),
    ["key", "token"],
  );
  assert.deepStrictEqual(
    assignRows(ASSIGN_ACCOUNTS, roles, ["both@x", "both@x"], []).map((row) => row.halves),
    ["both", "token"],
  );
});

test("a row blocks Apply only when its account lacks a half the chosen Send includes", () => {
  const {
    assignRows,
    applyState,
  } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const keyHalf = { email: "key@x", roster: { consoleApiKeySetOn: "2026-11-01", ciRoles: [] } };
  const accounts = ASSIGN_ACCOUNTS.concat([keyHalf]);
  const roles = assignableRoles(accounts, null, ASSIGN_CATALOG);
  const missing = (email, send) => assignRows(accounts, roles, [email], [send])[0].missing;
  assert.deepStrictEqual(missing("token@x", "token"), []);
  assert.deepStrictEqual(missing("token@x", "key"), ["no API key stored"]);
  assert.deepStrictEqual(missing("key@x", "key"), []);
  assert.deepStrictEqual(missing("key@x", "both"), ["no CI token stored"]);
  assert.strictEqual(
    applyState(assignRows(accounts, roles, ["token@x"], ["token"])).disabled,
    false,
  );
  assert.strictEqual(applyState(assignRows(accounts, roles, ["token@x"], ["both"])).disabled, true);
});

test("a row is changed when its account lacks a half the chosen Send includes", () => {
  const { assignRows } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const roles = assignableRoles(ASSIGN_ACCOUNTS, null, ASSIGN_CATALOG);
  const changed = (send) => assignRows(ASSIGN_ACCOUNTS, roles, ["both@x"], [send])[0].changed;
  assert.strictEqual(changed("token"), false);
  assert.strictEqual(changed("both"), true);
  assert.strictEqual(changed("key"), true);
});

test("a Key only row sends the key half with its cost answers, and a Token only row asks none", () => {
  const {
    assignRows,
    batchBody,
    keyAccounts,
  } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const roles = assignableRoles(ASSIGN_ACCOUNTS, null, ASSIGN_CATALOG);
  const off = { autoReload: "off", extraUsage: "off" };
  const keyOnly = assignRows(ASSIGN_ACCOUNTS, roles, ["both@x"], ["key"]);
  assert.deepStrictEqual(keyAccounts(keyOnly), ["both@x"]);
  assert.deepStrictEqual(batchBody(keyOnly, { "both@x": off }), {
    rows: [
      {
        account: "both@x",
        role: { tokenSecret: "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", organization: "octo" },
        halves: "key",
      },
    ],
    costSettings: { "both@x": off },
  });
  const tokenOnly = assignRows(ASSIGN_ACCOUNTS, roles, ["token@x"], ["token"]);
  assert.deepStrictEqual(keyAccounts(tokenOnly), []);
  assert.deepStrictEqual(
    batchBody(tokenOnly, {}).rows.map((row) => row.halves),
    ["token"],
  );
});

test("Set all with Key only leaves the token-only roles as they are", () => {
  const { seededChoices } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const roles = assignableRoles(ASSIGN_ACCOUNTS, null, ASSIGN_CATALOG);
  assert.deepStrictEqual(seededChoices(roles, "both@x", "key"), ["both@x", null]);
  assert.deepStrictEqual(seededChoices(roles, "both@x", "key", [null, "token@x"]), [
    "both@x",
    "token@x",
  ]);
  assert.deepStrictEqual(seededChoices(roles, "both@x", "token", [null, "token@x"]), [
    "both@x",
    "both@x",
  ]);
  assert.deepStrictEqual(seededChoices(roles, "both@x", "token"), ["both@x", "both@x"]);
  assert.deepStrictEqual(seededChoices(roles, "", "both"), [null, null]);
});

test("each assignable role carries its name and place for the table's Role column", () => {
  const roles = assignableRoles(ASSIGN_ACCOUNTS, null, ASSIGN_CATALOG);
  assert.deepStrictEqual(
    roles.map((role) => [role.name, role.where, role.keyed]),
    [
      ["automations", "org octo", true],
      ["FALLBACK_CLAUDE_CODE_OAUTH_TOKEN", "org octo", false],
    ],
  );
});

test("each assign job row shows its state and the server's message in a tone", () => {
  const { jobRowView } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.deepStrictEqual(jobRowView({ state: "pending", message: "" }), {
    text: "Pending",
    tone: "paused",
    title: "",
  });
  assert.deepStrictEqual(jobRowView({ state: "sending", message: "" }), {
    text: "Sending",
    tone: "",
    title: "",
  });
  assert.deepStrictEqual(jobRowView({ state: "sent", message: "Token set." }), {
    text: "Sent",
    tone: "ok",
    title: "Sent: Token set.",
  });
  assert.deepStrictEqual(jobRowView({ state: "failed", message: "gh exited 1." }), {
    text: "Failed: gh exited 1.",
    tone: "crit",
    title: "",
  });
  assert.deepStrictEqual(jobRowView({ state: "notSent", message: "Rate limited." }), {
    text: "Not sent: Rate limited.",
    tone: "warn",
    title: "",
  });
});

test("a finished assign job toasts the applied count, or how many of the rows failed", () => {
  const { jobSummary } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const row = (state) => ({ account: "a@x", role: {}, state, message: "" });
  assert.deepStrictEqual(
    jobSummary({ done: true, rows: [row("sent"), row("sent")], failedRows: 0 }),
    { text: "Applied 2 role changes.", tone: "ok" },
  );
  assert.deepStrictEqual(jobSummary({ done: true, rows: [row("sent")], failedRows: 0 }), {
    text: "Applied 1 role change.",
    tone: "ok",
  });
  assert.deepStrictEqual(
    jobSummary({ done: true, rows: [row("sent"), row("failed"), row("notSent")], failedRows: 2 }),
    { text: "2 of 3 role changes failed.", tone: "warn" },
  );
});

test("a one-row assign job that fails toasts the server's reason, so it outlives the panel", () => {
  const { jobSummary } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const failed = { account: "a@x", role: {}, state: "failed", message: "gh exited 1." };
  const notSent = { account: "a@x", role: {}, state: "notSent", message: "Rate limited." };
  assert.deepStrictEqual(jobSummary({ done: true, rows: [failed], failedRows: 1 }), {
    text: "Role change failed: gh exited 1.",
    tone: "warn",
  });
  assert.deepStrictEqual(jobSummary({ done: true, rows: [notSent], failedRows: 1 }), {
    text: "Role change failed: Rate limited.",
    tone: "warn",
  });
  assert.deepStrictEqual(
    jobSummary({ done: true, rows: [Object.assign({}, failed, { message: "" })], failedRows: 1 }),
    { text: "1 of 1 role changes failed.", tone: "warn" },
  );
});

test("the Assign roles seed keeps the account last picked, while it still exists", () => {
  const { seedValue } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.strictEqual(seedValue(ASSIGN_ACCOUNTS, "token@x"), "token@x");
  assert.strictEqual(seedValue(ASSIGN_ACCOUNTS, "gone@x"), "both@x");
  assert.strictEqual(seedValue(ASSIGN_ACCOUNTS, null), "both@x");
  assert.strictEqual(seedValue([], "token@x"), "");
});

test("a role's title reads as words, keeping PR and dropping the token suffix of an extra secret", () => {
  const { roleTitle } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.strictEqual(roleTitle("pr_verify"), "PR verify");
  assert.strictEqual(roleTitle("issue_lane"), "Issue lane");
  assert.strictEqual(roleTitle("reviews"), "Reviews");
  assert.strictEqual(roleTitle("FALLBACK_CLAUDE_CODE_OAUTH_TOKEN"), "Fallback");
  assert.strictEqual(roleTitle("CLAUDE_CODE_OAUTH_TOKEN"), "Default token");
  assert.strictEqual(roleTitle("legacy (review lanes)"), "Legacy (review lanes)");
});

test("Assign roles groups keyed roles before token-only ones, naming the place only when there are several", () => {
  const { assignGroups } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  const role = (where, keyed) => ({ where, keyed });
  assert.deepStrictEqual(
    assignGroups([role("org octo", false), role("org octo", true), role("org octo", true)]),
    [
      { title: "Token and key", indexes: [1, 2] },
      { title: "Token only", indexes: [0] },
    ],
  );
  assert.deepStrictEqual(assignGroups([role("org octo", true), role("octo/lane", false)]), [
    { title: "org octo · Token and key", indexes: [0] },
    { title: "octo/lane · Token only", indexes: [1] },
  ]);
  assert.deepStrictEqual(assignGroups([]), []);
});

test("the Assign roles footer counts the changed rows by what each sends", () => {
  const { changeSummary } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.strictEqual(changeSummary([{ changed: false, halves: "both" }]), "No changes yet.");
  assert.strictEqual(
    changeSummary([
      { changed: true, halves: "token" },
      { changed: true, halves: "both" },
      { changed: true, halves: "token" },
      { changed: false, halves: "key" },
    ]),
    "Sends 1 token + key, 2 token only.",
  );
});

test("changedApiCreditResetDay validates 1-31, detects changes, and allows clearing", () => {
  const {
    changedApiCreditResetDay,
  } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.deepStrictEqual(changedApiCreditResetDay({ apiCreditResetDay: 14 }, "14"), {
    changed: false,
  });
  assert.deepStrictEqual(changedApiCreditResetDay({ apiCreditResetDay: 14 }, "20"), {
    changed: true,
    value: 20,
  });
  assert.deepStrictEqual(changedApiCreditResetDay({ apiCreditResetDay: 14 }, ""), {
    changed: true,
    value: null,
  });
  assert.deepStrictEqual(changedApiCreditResetDay({ apiCreditResetDay: null }, ""), {
    changed: false,
  });
  assert.ok(changedApiCreditResetDay({}, "0").error);
  assert.ok(changedApiCreditResetDay({}, "32").error);
  assert.ok(changedApiCreditResetDay({}, "abc").error);
});

test("apiCreditNotice formats exhausted accounts with their UTC reset date", () => {
  const { apiCreditNotice } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.strictEqual(apiCreditNotice({ apiCreditExhausted: false }), null);
  assert.strictEqual(
    apiCreditNotice({ apiCreditExhausted: true, apiCreditResetsAt: "2026-12-15T00:00:00Z" }),
    "API credit spent · resets 2026-12-15 UTC",
  );
  assert.strictEqual(
    apiCreditNotice({ apiCreditExhausted: true, apiCreditResetsAt: null }),
    "API credit spent",
  );
});

test("oldCredentialLine names the file, its area, its age and its size, never its contents", () => {
  const { oldCredentialLine } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.strictEqual(
    oldCredentialLine({
      path: "recovery/stale/acct.20260801T000000000Z.credentials.json",
      area: "recovery-stale",
      ageSeconds: 37 * 86400,
      sizeBytes: 2048,
    }),
    "recovery/stale/acct.20260801T000000000Z.credentials.json \u00b7 stale recovery file \u00b7 37 d old \u00b7 2 KB" +
      " \u2014 may be the only remaining copy of this login; delete only if you have signed in to it since",
  );
  assert.strictEqual(
    oldCredentialLine({
      path: "quarantine/superseded/acct-abc/.credentials.json",
      area: "superseded",
      ageSeconds: 3 * 3600,
      sizeBytes: 512,
    }),
    "quarantine/superseded/acct-abc/.credentials.json \u00b7 superseded family \u00b7 3 h 0 min old \u00b7 512 B",
  );
});

test("oldCredentialQuestion lists every file and warns on each stale recovery file", () => {
  const {
    oldCredentialQuestion,
  } = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
  assert.strictEqual(
    oldCredentialQuestion([{ path: "a", area: "quarantine" }]),
    "Delete 1 old credential file? This cannot be undone.\n\na",
  );
  assert.strictEqual(
    oldCredentialQuestion([
      { path: "a", area: "superseded" },
      { path: "b", area: "recovery-stale" },
      { path: "c", area: "recovery-stale" },
    ]),
    "Delete 3 old credential files? This cannot be undone.\n\na" +
      "\nb \u2014 may be the only remaining copy of this login; delete only if you have signed in to it since" +
      "\nc \u2014 may be the only remaining copy of this login; delete only if you have signed in to it since",
  );
});
