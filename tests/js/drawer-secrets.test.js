const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");
const { pathToFileURL } = require("node:url");
const {
  WWWROOT,
  makeAccount,
  createFakeDom,
  makeStubApi,
  makeSampleDashboard,
} = require("./shell-test-harness.js");

const EMAIL = "alpha@example.com";

async function withPanels(run) {
  const { fakeDocument } = createFakeDom();
  const previous = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    const panels = await import(
      pathToFileURL(path.join(WWWROOT, "modules/drawer-secrets.js")).href
    );
    await run(panels, fakeDocument);
  } finally {
    globalThis.document = previous;
  }
}

function settle() {
  return Array.from({ length: 6 }).reduce(
    (chain) => chain.then(() => new Promise((resolve) => setImmediate(resolve))),
    Promise.resolve(),
  );
}

function byTag(node, tagName) {
  return node.findAll((child) => child.tagName === tagName);
}

function outline(node) {
  return node.children.map((child) => [child.tagName, child.className, child.textContent]);
}

function submit(panel) {
  byTag(panel, "FORM")[0].dispatch("submit", { preventDefault: () => {} });
  return settle();
}

function assertCodeForm(panel, fakeDocument) {
  const link = byTag(panel, "A")[0];
  assert.deepEqual(
    [link.href, link.target, link.rel],
    ["https://example.com/sign-in", "_blank", "noopener noreferrer"],
  );
  const form = byTag(panel, "FORM")[0];
  assert.equal(form.className, "roster-form");
  assert.deepEqual(
    form.children.map((child) => [child.tagName, child.className]),
    [
      ["LABEL", "field"],
      ["DIV", "form-actions"],
    ],
  );
  const code = byTag(form, "INPUT")[0];
  assert.deepEqual(
    [code.type, code.autocomplete, code.placeholder],
    ["text", "off", "Paste code#state from the browser"],
  );
  assert.equal(form.children[0].children[0].textContent, "Sign-in code");
  assert.deepEqual(
    byTag(form, "BUTTON").map((button) => [button.type, button.className, button.textContent]),
    [
      ["submit", "btn primary sm", "Submit code"],
      ["button", "btn quiet sm", "Cancel"],
    ],
  );
  assert.equal(fakeDocument.activeElement, code);
  return code;
}

const SESSION = {
  id: "sess/1",
  signInUrl: "https://example.com/sign-in",
  browserError: "no such profile.",
};
const BROWSER_NOTE = "The mapped browser did not open: no such profile. Use the link above.";

test("the login panel lays out the sign-in link and sends the pasted code", async () => {
  await withPanels(async ({ buildLoginCodePanel }, fakeDocument) => {
    const sent = [];
    let closed = 0;
    const api = makeStubApi({
      send: async (...args) => {
        sent.push(args);
        return { ok: true, body: { state: "Completed", message: "signed in" } };
      },
    });
    const panel = buildLoginCodePanel(EMAIL, SESSION, api, () => {
      closed += 1;
    });
    await settle();

    assert.deepEqual(outline(panel), [
      ["H3", "subpanel-title", `Signing ${EMAIL} in`],
      ["A", "drawer-link", "Open the sign-in page"],
      ["P", "muted", BROWSER_NOTE],
      [
        "P",
        "muted panel-status",
        "Sign in, then paste the code#state that page shows. This login expires in ten minutes.",
      ],
      ["FORM", "roster-form", ""],
    ]);
    const code = assertCodeForm(panel, fakeDocument);
    code.value = "  abc#state  ";
    await submit(panel);

    assert.deepEqual(sent, [["/api/login-sessions/sess%2F1/code", "POST", { code: "abc#state" }]]);
    assert.equal(code.value, "");
    assert.deepEqual(api.toasts, [{ text: "signed in", kind: "ok" }]);
    assert.equal(closed, 1);
    byTag(panel, "BUTTON")[1].dispatch("click");
    await settle();
    assert.equal(closed, 2);
  });
});

test("the login panel blocks 6-digit verification codes before sending, cancels pending sessions on Cancel, and offers Start again on failure", async () => {
  await withPanels(async ({ buildLoginCodePanel }) => {
    const sent = [];
    const restarted = [];
    let closed = 0;
    const api = makeStubApi({
      startTokenFamilyLogin: (email) => restarted.push(email),
      send: async (...args) => {
        sent.push(args);
        if (args[0].endsWith("/cancel")) {
          return { ok: true, body: { state: "Cancelled" } };
        }
        return { ok: true, body: { state: "Failed", message: "The login ended." } };
      },
    });
    const session = { ...SESSION, sessionFamily: "s2" };
    const panel = buildLoginCodePanel(EMAIL, session, api, () => {
      closed += 1;
    });
    await settle();

    const code = byTag(panel, "INPUT")[0];
    const status = panel.children.find((child) => child.className.includes("panel-status"));

    code.value = "482910";
    await submit(panel);
    assert.deepEqual(sent, []);
    assert.match(status.textContent, /6-digit email verification code/);
    assert.equal(code.getAttribute("aria-invalid"), "true");

    byTag(panel, "BUTTON")[1].dispatch("click");
    await settle();
    assert.deepEqual(sent, [["/api/login-sessions/sess%2F1/cancel", "POST", null]]);
    assert.equal(closed, 1);

    const retryPanel = buildLoginCodePanel(EMAIL, session, api, () => {
      closed += 1;
    });
    await settle();
    const retryCode = byTag(retryPanel, "INPUT")[0];
    retryCode.value =
      "SyntheticOAuthCodePart0123456789abcdefghABCDEFGH#SyntheticPkceState0123456789abcdefghABCDEFG";
    await submit(retryPanel);
    assert.equal(byTag(retryPanel, "FORM").length, 0);
    const startAgain = byTag(retryPanel, "BUTTON").find((b) => b.textContent === "Start again");
    assert.ok(startAgain);
    startAgain.dispatch("click");
    assert.deepEqual(restarted, [EMAIL]);
  });
});

test("a resumed CI token session lays out the same code form, cancels on Cancel, and sends its own code", async () => {
  await withPanels(async ({ buildGenerateCiTokenPanel }, fakeDocument) => {
    const sent = [];
    let closed = 0;
    const api = makeStubApi({
      send: async (...args) => {
        sent.push(args);
        if (args[0].endsWith("/cancel")) {
          return { ok: true, body: { state: "Cancelled" } };
        }
        return { ok: true, body: { state: "Completed", message: "token set" } };
      },
    });
    const account = makeAccount(EMAIL);
    const panel = buildGenerateCiTokenPanel({
      account,
      dashboard: makeSampleDashboard([account]),
      api,
      activeSession: SESSION,
      onClose: () => {
        closed += 1;
      },
      onRerender: () => {},
    });

    assert.deepEqual(outline(panel).slice(-4), [
      ["A", "drawer-link", "Open the sign-in page"],
      ["P", "muted", BROWSER_NOTE],
      [
        "P",
        "muted panel-status",
        `Sign in as ${EMAIL}, then paste the code#state that page shows. This expires in ten minutes.`,
      ],
      ["FORM", "roster-form", ""],
    ]);
    const code = assertCodeForm(panel, fakeDocument);
    code.value = " abc#state ";
    await submit(panel);

    assert.deepEqual(sent, [
      ["/api/ci-token-sessions/sess%2F1/code", "POST", { code: "abc#state" }],
    ]);
    assert.equal(byTag(panel, "FORM").length, 0);
    assert.deepEqual(api.toasts, [{ text: "token set", kind: "ok" }]);
    assert.equal(closed, 1);

    const cancelPanel = buildGenerateCiTokenPanel({
      account,
      dashboard: makeSampleDashboard([account]),
      api,
      activeSession: SESSION,
      onClose: () => {
        closed += 1;
      },
      onRerender: () => {},
    });
    byTag(cancelPanel, "BUTTON")[1].dispatch("click");
    await settle();
    assert.deepEqual(sent.at(-1), ["/api/ci-token-sessions/sess%2F1/cancel", "POST", null]);
    assert.equal(closed, 2);
  });
});

test("CI token start offers to cancel and replace when a session is already running", async () => {
  await withPanels(async ({ buildGenerateCiTokenPanel }) => {
    const sent = [];
    const asked = [];
    const api = makeStubApi({
      confirm: async (question) => {
        asked.push(question.title);
        return true;
      },
      send: async (...args) => {
        sent.push(args[0]);
        if (!args[0].includes("replace=true")) {
          return {
            ok: false,
            body: { refusal: "LoginInProgress", message: "a CI token is already being generated" },
          };
        }
        return { ok: true, body: SESSION };
      },
    });
    const account = makeAccount(EMAIL);
    const panel = buildGenerateCiTokenPanel({
      account,
      dashboard: makeSampleDashboard([account]),
      api,
      onClose: () => {},
      onRerender: () => {},
    });
    const form = byTag(panel, "FORM")[0];
    byTag(form, "INPUT")[0].checked = true;
    form.dispatch("submit", { preventDefault: () => {} });
    await settle();

    assert.deepEqual(asked, ["Cancel running CI token session?"]);
    assert.deepEqual(sent, [
      `/api/accounts/${encodeURIComponent(EMAIL)}/ci-token`,
      `/api/accounts/${encodeURIComponent(EMAIL)}/ci-token?replace=true`,
    ]);
  });
});

test("validateSignInCode rejects 6-digit verification codes and malformed inputs while accepting code#state", async () => {
  const { validateSignInCode } = await import(
    pathToFileURL(path.join(WWWROOT, "modules/roles.js")).href
  );
  const realistic =
    "SyntheticOAuthCodePart0123456789abcdefghABCDEFGH#SyntheticPkceState0123456789abcdefghABCDEFG";
  assert.deepEqual(validateSignInCode(`  ${realistic}  `), { code: realistic });
  assert.match(validateSignInCode("123456").error, /6-digit email verification code/);
  assert.match(validateSignInCode("123 456").error, /6-digit email verification code/);
  assert.match(validateSignInCode("123-456").error, /6-digit email verification code/);
  assert.match(
    validateSignInCode("https://claude.ai/oauth/authorize?code=true").error,
    /web address/,
  );
  assert.match(validateSignInCode("abc def#state").error, /no spaces/);
  assert.match(validateSignInCode("missingseparator").error, /separated by #/);
  assert.match(validateSignInCode("#onlystate").error, /separated by #/);
  assert.match(validateSignInCode("onlycode#").error, /separated by #/);
  assert.match(validateSignInCode("a#b#c").error, /separated by #/);
  assert.match(validateSignInCode("bad!#state?").error, /valid sign-in code/);
  assert.match(validateSignInCode("a\nb").error, /line breaks/);
  assert.match(validateSignInCode("c".repeat(257)).error, /longer than any/);
});

test("declining a new role sends nothing, and a refused pick says why", async () => {
  await withPanels(async ({ buildGenerateCiTokenPanel }) => {
    const sent = [];
    const asked = [];
    const api = makeStubApi({
      confirm: async (question) => {
        asked.push(question.title);
        return false;
      },
      send: async (...args) => {
        sent.push(args);
        return { ok: true, body: {} };
      },
    });
    const account = makeAccount(EMAIL);
    const panel = buildGenerateCiTokenPanel({
      account,
      dashboard: { ...makeSampleDashboard([account]), laneCatalog: null },
      api,
      onClose: () => {},
      onRerender: () => {},
    });
    const form = panel.children.find(
      (child) => child.tagName === "FORM" && child.className === "roster-form",
    );
    const status = panel.children.at(-1);
    const prefix = byTag(form, "INPUT").find((input) => input.placeholder === "INTAKE");
    const where = byTag(form, "INPUT").find((input) => input.placeholder === "octo-org");

    form.dispatch("submit", { preventDefault: () => {} });
    await settle();
    assert.equal(status.textContent, "Pick at least one role.");

    status.textContent = "";
    prefix.value = "NEWLANE";
    where.value = "octo";
    form.dispatch("submit", { preventDefault: () => {} });
    await settle();
    assert.deepEqual(asked, ["Create organization role?"]);
    assert.equal(status.textContent, "");
    assert.deepEqual(sent, []);
  });
});

test("quick assign waits for the limit-stop answer when another account holds the role", async () => {
  await withPanels(async ({ buildQuickAssignPanel }, fakeDocument) => {
    const sent = [];
    const api = makeStubApi({
      send: async (...args) => {
        sent.push(args[0]);
        return { ok: false, body: { message: "no" } };
      },
    });
    const account = makeAccount(EMAIL);
    const holder = makeAccount("beta@example.com", {
      usage: { limits: [] },
      roster: {
        ciRoles: [
          {
            prefix: "REVIEWS",
            organization: "octo",
            tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
            tokenSetOn: "2026-11-01",
          },
        ],
      },
    });
    const panel = buildQuickAssignPanel({
      account,
      dashboard: makeSampleDashboard([account, holder]),
      api,
      onClose: () => {},
      onRerender: () => {},
    });
    fakeDocument.body.appendChild(panel);
    await submit(panel);

    assert.deepEqual(sent, []);
    assert.deepEqual(
      panel.children.slice(-2).map((child) => child.className),
      ["limit-stops", "muted panel-status"],
    );
    const proceed = byTag(panel, "BUTTON").find((b) => b.textContent === "Move anyway");
    proceed.dispatch("click");
    await settle();
    assert.deepEqual(sent, ["/api/assign"]);
  });
});

test("quick assign drops an unanswered limit-stop question when the next role needs none", async () => {
  await withPanels(async ({ buildQuickAssignPanel }, fakeDocument) => {
    const sent = [];
    const api = makeStubApi({
      send: async (_path, _method, body) => {
        sent.push(body.rows[0].role.tokenSecret);
        return { ok: false, body: { message: "no" } };
      },
    });
    const account = makeAccount(EMAIL);
    const dashboard = makeSampleDashboard([account, makeAccount("beta@example.com")]);
    const [reviews] = dashboard.laneCatalog.roles;
    const tokenSecret = "SPARE_CLAUDE_CODE_OAUTH_TOKEN";
    dashboard.laneCatalog.roles.push({ ...reviews, prefix: "SPARE", tokenSecret });
    dashboard.accounts[1].usage = { limits: [] };
    dashboard.accounts[1].roster.ciRoles = [{ ...reviews, tokenSetOn: "2026-11-01" }];
    const panel = buildQuickAssignPanel({
      account,
      dashboard,
      api,
      onClose: () => {},
      onRerender: () => {},
    });
    fakeDocument.body.appendChild(panel);
    const questions = () => panel.findAll((node) => node.className === "limit-stops").length;

    await submit(panel);
    assert.equal(questions(), 1);
    const picker = byTag(panel, "SELECT")[0];
    picker.value = "1";
    picker.dispatch("change");
    await submit(panel);
    assert.deepEqual(sent, [tokenSecret]);
    assert.equal(questions(), 0);
  });
});

test("quick assign prompts on LiveHolderConflict and retries with allowLiveOverlap when confirmed", async () => {
  await withPanels(async ({ buildQuickAssignPanel }, fakeDocument) => {
    const calls = [];
    const confirms = [];
    let confirmAnswer = true;
    const api = makeStubApi({
      confirm: async (question) => {
        confirms.push(question);
        return confirmAnswer;
      },
      send: async (url, method, body) => {
        calls.push({ url, method, body });
        if (!body?.allowLiveOverlap) {
          return {
            ok: false,
            status: 409,
            body: {
              refusal: "LiveHolderConflict",
              message: `${EMAIL} is currently held live on local.`,
            },
          };
        }
        return { ok: true, status: 202, body: { id: "job-live-1", done: true, rows: [] } };
      },
      followAssignJob: async () => ({
        done: true,
        failedRows: 0,
        rows: [{ state: "sent", message: "ok" }],
      }),
    });
    const account = makeAccount(EMAIL, { isLive: true });
    const panel = buildQuickAssignPanel({
      account,
      dashboard: makeSampleDashboard([account]),
      api,
      onClose: () => {},
      onRerender: () => {},
    });
    fakeDocument.body.appendChild(panel);
    await submit(panel);

    assert.equal(confirms.length, 1);
    assert.equal(confirms[0].title, "Assign live account anyway?");
    assert.equal(calls.length, 2);
    assert.equal(calls[0].body.allowLiveOverlap, undefined);
    assert.equal(calls[1].body.allowLiveOverlap, true);
    assert.equal(api.toasts.length, 1);
    assert.equal(api.toasts[0].kind, "ok");

    calls.length = 0;
    confirms.length = 0;
    confirmAnswer = false;
    await submit(panel);

    assert.equal(confirms.length, 1);
    assert.equal(calls.length, 1, "declining LiveHolderConflict must not retry");
    const status = panel.children.at(-1);
    assert.match(status.textContent, /held live on local/);
  });
});
