const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");
const { pathToFileURL } = require("node:url");
const {
  WWWROOT,
  NOW,
  createFakeDom,
  makeAccount,
  makeSampleDashboard,
  makeStubApi,
} = require("./wave4-test-harness.js");

const loadMod = (rel) => import(pathToFileURL(path.join(WWWROOT, "modules", rel)).href);
const settle = () => new Promise((resolve) => setImmediate(resolve));

async function withFakeDocument(run) {
  const { fakeDocument } = createFakeDom();
  const prevDoc = globalThis.document;
  globalThis.document = fakeDocument;
  try {
    await run(fakeDocument);
  } finally {
    globalThis.document = prevDoc;
  }
}

function buttonNamed(dom, name) {
  return dom.findAll((node) => node.tagName === "BUTTON" && node.collectText().trim() === name)[0];
}

async function clickButtonsSequentially(container, names, index = 0) {
  if (index >= names.length) {
    return;
  }
  buttonNamed(container, names[index]).dispatch("click");
  await settle();
  await clickButtonsSequentially(container, names, index + 1);
}

async function firePeerActions(ok) {
  const { buildPairedMachinesCard, buildThisMachineCard } = await loadMod("views/fleet-peers.js");
  const peer = {
    machine: "desktop-01",
    label: "Desktop",
    scope: "fullOperator",
    paused: false,
    online: true,
    liveSides: [{ side: "wsl", online: true, liveAccount: "alpha@example.com", canRelease: true }],
  };
  const accounts = [
    makeAccount("alpha@example.com"),
    makeAccount("spare@example.com", { parkedSessionCount: 0 }),
    makeAccount("parked@example.com", { parkedSessionCount: 1 }),
    makeAccount("ready@example.com", { peerLoggedInMachines: ["desktop-01"] }),
  ];
  const api = makeStubApi({
    confirm: async () => true,
    mutate: async (_url, _method, _body, onDone) =>
      onDone({ ok, body: ok ? {} : { message: "busy" } }),
  });
  let reloads = 0;
  const options = {
    config: { machineLabel: "Laptop", syncPaused: false, remotePeers: [peer] },
    dashboard: { ...makeSampleDashboard(accounts), remotePeers: [] },
    sides: [],
    api,
    at: NOW,
    onConfigChanged: () => {
      reloads += 1;
    },
  };
  const here = buildThisMachineCard(options);
  here.findAll((node) => node.tagName === "FORM")[0].dispatch("submit", { preventDefault() {} });
  const [isolate, rotate] = here.findAll((node) => node.type === "checkbox");
  isolate.checked = true;
  isolate.dispatch("change");
  rotate.checked = true;
  rotate.dispatch("change");

  const paired = buildPairedMachinesCard(options);
  const [scope, target] = paired.findAll((node) => node.tagName === "SELECT");
  scope.dispatch("change");
  await clickButtonsSequentially(paired, ["Pause", "Remove", "Switch", "Release"]);
  return {
    toasts: api.toasts,
    reloads,
    candidates: target.children.map((option) => option.value),
  };
}

test("fleet actions report their own success text, reload the config, and rank candidates", async () => {
  await withFakeDocument(async () => {
    const done = await firePeerActions(true);
    assert.deepEqual(
      done.toasts.map((toast) => toast.text),
      [
        "Machine label updated to Laptop.",
        "Isolated mode enabled; peer sync paused.",
        "API key auto-rotation enabled on this machine.",
        "Updated trust scope for Desktop.",
        "Paused sync with Desktop.",
        "Removed Desktop.",
        `Switched Desktop \u00b7 WSL to ${done.candidates[0]}.`,
        "Released Desktop \u00b7 WSL",
      ],
    );
    assert.ok(done.toasts.every((toast) => toast.kind === "ok"));
    assert.equal(done.reloads, 8);
    assert.deepEqual(done.candidates, [
      "ready@example.com",
      "parked@example.com",
      "spare@example.com",
    ]);
  });
});

test("refused fleet actions report the refusal and leave the config alone", async () => {
  await withFakeDocument(async () => {
    const failed = await firePeerActions(false);
    assert.equal(failed.toasts.length, 8);
    assert.ok(
      failed.toasts.every((toast) => toast.text === "Refused: busy" && toast.kind === "error"),
    );
    assert.equal(failed.reloads, 0);
  });
});
