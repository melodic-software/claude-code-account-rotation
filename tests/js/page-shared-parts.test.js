const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");
const { pathToFileURL } = require("node:url");
const {
  WWWROOT,
  NOW,
  makeAccount,
  createFakeDom,
  makeStubApi,
  makeSampleDashboard,
} = require("./wave4-test-harness.js");
const {
  creditsValue,
  historyEntryParts,
  keyAccounts,
  oldCredentialQuestion,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");
const {
  creditsLine,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/domain.js");
const {
  historyLines,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/format.js");

const loadMod = (name) => import(pathToFileURL(path.join(WWWROOT, "modules", name)).href);

async function withFakeDom(run, confirm = () => true) {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  globalThis.window = { localStorage: null, confirm };
  try {
    await run(fakeDocument);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
}

const settle = () => new Promise((resolve) => setImmediate(resolve));
const buttons = (root) => root.findAll((n) => n.tagName === "BUTTON");
const buttonNamed = (root, text) => buttons(root).find((n) => n.collectText().trim() === text);
const facts = (root) =>
  root
    .findAll((n) => n.tagName === "DT")
    .map((dt) => {
      const row = dt.parentNode.children;
      const dd = row[row.indexOf(dt) + 1];
      return [dt.textContent, dd.className, dd.collectText()];
    });

test("history lines and parts name the secret, the place and both accounts", () => {
  const entry = {
    at: "2026-12-01T10:30:00Z",
    role: { prefix: "PR", repository: "octo/lanes" },
    previous: "a@example.com",
    account: null,
    half: "token",
    via: "page",
  };
  assert.deepEqual(historyEntryParts(entry, "en-US", "UTC"), {
    stamp: new Date(entry.at).toLocaleString("en-US", {
      month: "short",
      day: "numeric",
      hour: "numeric",
      minute: "2-digit",
      timeZone: "UTC",
    }),
    secretName: "PR",
    where: "octo/lanes",
    half: "token",
    moved: "a@example.com \u2192 no account",
    via: "page",
  });
  assert.deepEqual(historyEntryParts({ at: "soon", role: { organization: "octo" } }), {
    stamp: "soon",
    secretName: "legacy (review lanes)",
    where: "org octo",
    half: "",
    moved: "no account \u2192 no account",
    via: "",
  });
  assert.deepEqual(historyLines([entry]), [
    "2026-12-01 10:30 UTC \u00b7 PR in octo/lanes token: a@example.com \u2192 no account (page)",
  ]);
});

test("extra usage wording differs only in prefix and case", () => {
  const off = { enabled: false, disabledReason: "out_of_credits", spendLimitReached: true };
  assert.equal(creditsLine(off), "Extra usage: off (out of credits); spend limit reached");
  assert.equal(creditsValue(off), "Off (out of credits); spend limit reached");
  assert.equal(creditsValue({ enabled: true, disabledReason: "out_of_credits" }), "On");
});

test("old credential question and key accounts count and de-duplicate", () => {
  const file = { path: "p", area: "quarantine" };
  assert.match(oldCredentialQuestion([file]), /^Delete 1 old credential file\? /);
  assert.match(oldCredentialQuestion([file, file]), /^Delete 2 old credential files\? /);
  assert.deepEqual(
    keyAccounts([
      { changed: true, halves: "both", chosen: "b" },
      { changed: true, halves: "key", chosen: "a" },
      { changed: true, halves: "key", chosen: "b" },
      { changed: true, halves: "token", chosen: "c" },
      { changed: false, halves: "key", chosen: "d" },
    ]),
    ["b", "a"],
  );
});

test("inspector facts, sign-in button and sign-in discard prompt", async () => {
  const answers = [false, true];
  const prompts = [];
  const confirm = (text) => {
    prompts.push(text.split("\n")[0]);
    return answers.shift();
  };
  await withFakeDom(async (doc) => {
    const { createInspectorDrawer } = await loadMod("inspector-drawer.js");
    const host = doc.createElement("div");
    doc.body.appendChild(host);
    const drawer = createInspectorDrawer(host);
    const base = makeAccount("a@example.com");
    const account = {
      ...base,
      loginExpiresAt: new Date(NOW + 24 * 3600000).toISOString(),
      refresh: { state: "rate-limited", message: "Rate limited" },
      roster: { ...base.roster, notes: "Careful", browser: "edge" },
      usage: { ...base.usage, limits: [], credits: { enabled: false } },
      holders: [],
      peerLoggedInMachines: ["Laptop", "Laptop"],
      peerStoredSecrets: ["Laptop"],
    };
    let closed = 0;
    const started = [];
    drawer.render({
      mode: "account",
      email: account.email,
      dashboard: makeSampleDashboard([account]),
      sides: [],
      api: makeStubApi({ startLogin: (email) => started.push(email) }),
      onClose: () => {
        closed += 1;
      },
    });
    const rows = facts(host);
    assert.deepEqual(
      rows.filter(([term]) => term !== "Usage read"),
      [
        ["Signed in on", "", "This machine, Laptop"],
        ["Stored CI secrets", "", "Stored on This machine, Laptop"],
        ["Extra usage", "", "Off"],
        ["Login", "warn", "login expires in 24\u00a0h\u00a00\u00a0min"],
        ["Browser", "", "Edge"],
        ["Refresh", "", "Rate limited"],
        ["Notes", "", "Careful"],
      ],
    );
    const signIn = buttonNamed(host, "Sign in again");
    assert.equal(signIn.className, "btn secondary sm fix");
    signIn.dispatch("click");
    assert.deepEqual(started, ["a@example.com"]);

    drawer.openLoginSession(account.email, { id: "s1", url: "https://example.com" });
    assert.equal(drawer.hasUnsavedState(), true);
    drawer.close();
    await settle();
    assert.equal(closed, 0);
    assert.equal(drawer.hasActiveSubpanel(), true);
    drawer.close();
    await settle();
    assert.equal(closed, 1);
    assert.equal(drawer.hasActiveSubpanel(), false);
    assert.deepEqual(prompts, ["Leave sign-in in progress?", "Leave sign-in in progress?"]);
  }, confirm);
});

test("discarding unsaved edits keeps a sign-in that started while the prompt was open", async () => {
  const prompts = [];
  const confirm = (text) => {
    prompts.push(text.split("\n")[0]);
    return true;
  };
  await withFakeDom(async (doc) => {
    const { createInspectorDrawer } = await loadMod("inspector-drawer.js");
    const host = doc.createElement("div");
    doc.body.appendChild(host);
    const drawer = createInspectorDrawer(host);
    const accounts = [makeAccount("a@example.com"), makeAccount("b@example.com")];
    const show = (email) =>
      drawer.render({
        mode: "account",
        email,
        dashboard: makeSampleDashboard(accounts),
        sides: [],
        api: makeStubApi(),
        onClose: () => {},
      });
    show("a@example.com");
    host.findAll((n) => n.tagName === "FORM" && n.className.includes("edit"))[0].dispatch("input");
    assert.equal(drawer.hasUnsavedState(), true);

    const discarded = drawer.confirmDiscardIfNeeded(() => show("b@example.com"));
    show("b@example.com");
    drawer.openLoginSession("b@example.com", { id: "s1", url: "https://example.com" });
    assert.equal(await discarded, true);

    assert.deepEqual(prompts, ["Discard unsaved edits?"]);
    assert.equal(drawer.hasActiveSubpanel(), true);
    assert.equal(drawer.hasUnsavedState(), true);
  }, confirm);
});
