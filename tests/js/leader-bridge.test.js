const { test } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const { execFile } = require("node:child_process");
const { EventEmitter, once } = require("node:events");
const { setImmediate: nextTurn } = require("node:timers/promises");

const APP = "claude-code-account-rotation";
const BRIDGE = path.resolve(__dirname, "../../src/ClaudeCodeAccountRotation.App/leader-bridge.mjs");
const POSIX_ONLY = process.platform === "win32" ? "needs POSIX executable stubs" : false;

function loadBridge() {
  return import("../../src/ClaudeCodeAccountRotation.App/leader-bridge.mjs");
}

function makeHome(t) {
  const home = fs.mkdtempSync(path.join(os.tmpdir(), "leader-bridge-"));
  t.after(() => fs.rmSync(home, { recursive: true, force: true }));
  const windows = path.join(home, "Windows user");
  const project = path.join(home, "project");
  const config = path.join(home, ".local/share", APP, "config.json");
  const appData = path.join(windows, "AppData/Local", APP);
  for (const folder of [project, path.dirname(config), appData]) {
    fs.mkdirSync(folder, { recursive: true });
  }
  for (const [root, name, label] of [
    [home, APP, "local"],
    [windows, `${APP}.exe`, "windows"],
  ]) {
    const binary = path.join(root, ".local/bin", name);
    fs.mkdirSync(path.dirname(binary), { recursive: true });
    fs.writeFileSync(binary, `#!/bin/sh\necho "${label} $1"\n`, { mode: 0o700 });
  }
  return { home, windows, project, config, marker: path.join(appData, "upgrade-in-progress") };
}

async function launch({ home, project }) {
  const child = execFile(process.execPath, [BRIDGE, "mcp"], {
    cwd: project,
    env: { HOME: home, WSL_DISTRO_NAME: "test", PATH: process.env.PATH },
    timeout: 10_000,
  });
  let stdout = "";
  let stderr = "";
  child.stdout?.on("data", (chunk) => {
    stdout += chunk;
  });
  child.stderr?.on("data", (chunk) => {
    stderr += chunk;
  });
  const [code] = await once(child, "close");
  assert.equal(code, 0, stderr);
  return { stdout, stderr };
}

for (const [key, value] of [
  ["leaderInstanceFile", `AppData/Local/${APP}/instance.url`],
  ["mailbox", "store/.transit/follower"],
]) {
  test(`a follower starts the Windows binary that ${key} points to`, {
    skip: POSIX_ONLY,
  }, async (t) => {
    const home = makeHome(t);
    fs.writeFileSync(
      home.config,
      JSON.stringify({ role: "follower", [key]: path.join(home.windows, value) }),
    );
    assert.deepEqual(await launch(home), { stdout: "windows mcp\n", stderr: "" });
  });
}

test("the local binary starts quietly when there is no Windows leader to start", {
  skip: POSIX_ONLY,
}, async (t) => {
  const home = makeHome(t);
  assert.deepEqual(await launch(home), { stdout: "local mcp\n", stderr: "" });
  for (const config of [
    { role: "leader", mailbox: path.join(home.windows, "a/b/c") },
    { role: "follower", mailbox: path.join(home.home, "missing/a/b/c") },
  ]) {
    fs.writeFileSync(home.config, JSON.stringify(config));
    assert.deepEqual(await launch(home), { stdout: "local mcp\n", stderr: "" });
  }
});

test("a malformed config starts the local binary and warns without its contents", {
  skip: POSIX_ONLY,
}, async (t) => {
  const home = makeHome(t);
  for (const raw of ["invalid-json", "[]", '{"role":"follower","mailbox":42}']) {
    fs.writeFileSync(home.config, raw);
    assert.deepEqual(await launch(home), {
      stdout: "local mcp\n",
      stderr: "leader-bridge: invalid config.json, using local binary\n",
    });
  }
});

test("a fresh upgrade marker holds the start back until it is deleted", {
  skip: POSIX_ONLY,
}, async (t) => {
  const home = makeHome(t);
  fs.writeFileSync(
    home.config,
    JSON.stringify({
      role: "follower",
      leaderInstanceFile: path.join(home.marker, "../instance.url"),
    }),
  );
  fs.writeFileSync(home.marker, "");
  let deleted = false;
  setTimeout(() => {
    deleted = true;
    fs.rmSync(home.marker);
  }, 1000);
  assert.equal((await launch(home)).stdout, "windows mcp\n");
  assert.ok(deleted, "the binary started while the marker was there");
});

test("a start waits for the Windows binary that an installer has taken away", {
  skip: POSIX_ONLY,
}, async (t) => {
  const home = makeHome(t);
  fs.writeFileSync(
    home.config,
    JSON.stringify({
      role: "follower",
      leaderInstanceFile: path.join(home.marker, "../instance.url"),
    }),
  );
  const binary = path.join(home.windows, ".local/bin", `${APP}.exe`);
  const replacement = `${binary}.new`;
  fs.renameSync(binary, replacement);
  fs.writeFileSync(home.marker, "");
  setTimeout(() => {
    fs.renameSync(replacement, binary);
    fs.rmSync(home.marker);
  }, 1000);
  assert.deepEqual(await launch(home), { stdout: "windows mcp\n", stderr: "" });

  fs.rmSync(binary);
  const tenMinutesAgo = Date.now() / 1000 - 600;
  fs.writeFileSync(home.marker, "");
  fs.utimesSync(home.marker, tenMinutesAgo, tenMinutesAgo);
  assert.deepEqual(await launch(home), { stdout: "local mcp\n", stderr: "" });
});

test("comments, trailing commas and the case of the role do not change the target", {
  skip: POSIX_ONLY,
}, async (t) => {
  const { resolveLaunchTarget } = await loadBridge();
  const home = makeHome(t);
  const windows = path.join(home.home, '* a, ] "b" \\, } *');
  const exe = path.join(windows, ".local/bin", `${APP}.exe`);
  fs.mkdirSync(path.dirname(exe), { recursive: true });
  fs.writeFileSync(exe, "");
  const read = (raw) => {
    fs.writeFileSync(home.config, raw);
    const warnings = [];
    const target = resolveLaunchTarget({
      platform: "linux",
      env: {},
      homeDir: home.home,
      isWsl: true,
      warn: (message) => warnings.push(message),
    });
    return { exe: target.exe, warnings };
  };

  const text = JSON.stringify;
  const tokens = [
    ...["{", text("url"), ":", text("https://a.example/*, ] // } \\"), ","],
    ...[text("laneRepositories"), ":", "[", text("a/b"), "]", ","],
    ...[text("role"), ":", text(" Follower "), ","],
    ...[text("mailbox"), ":", text(path.join(windows, "a/b/c")), "}"],
  ];
  const comments = ["/**/", '/* " , } */', "/* // \n */", '// " /* , ]\n', "//\r\n"];
  const insertAt = (isPlace, inserted) =>
    [...tokens, ""].map((token, i) => (isPlace(i) ? inserted + token : token)).join("");
  const isEnd = (i) => tokens[i] === "}" || tokens[i] === "]";
  const variants = comments.flatMap((comment) => [
    ...[...tokens, ""].map((_, place) => insertAt((i) => i === place, comment)),
    insertAt(() => true, comment),
    insertAt(isEnd, `,${comment}`),
    insertAt(isEnd, `${comment} , `),
  ]);
  for (const raw of [tokens.join(""), insertAt(isEnd, ","), ...variants]) {
    assert.deepEqual(read(raw), { exe, warnings: [] }, raw);
  }
  for (const raw of [
    insertAt(isEnd, ",,"),
    insertAt((i) => i === 1, "/*"),
    `${tokens.join("")}/`,
  ]) {
    assert.equal(read(raw).warnings.length, 1, raw);
  }
});

test("an upgrade marker older than the longest wait is ignored", {
  skip: POSIX_ONLY,
}, async (t) => {
  const home = makeHome(t);
  fs.writeFileSync(
    home.config,
    JSON.stringify({
      role: "follower",
      leaderInstanceFile: path.join(home.marker, "../instance.url"),
    }),
  );
  fs.writeFileSync(home.marker, "");
  const tenMinutesAgo = Date.now() / 1000 - 600;
  fs.utimesSync(home.marker, tenMinutesAgo, tenMinutesAgo);
  assert.equal((await launch(home)).stdout, "windows mcp\n");
});

test("on Windows the leader binary and its marker come from the user profile", async () => {
  const { resolveLaunchTarget } = await loadBridge();
  assert.deepEqual(
    resolveLaunchTarget({
      platform: "win32",
      env: { USERPROFILE: "C:\\Users\\Alice", LOCALAPPDATA: "C:\\Users\\Alice\\AppData\\Local" },
      isWsl: false,
    }),
    {
      exe: "C:\\Users\\Alice\\.local\\bin\\claude-code-account-rotation.exe",
      marker: "C:\\Users\\Alice\\AppData\\Local\\claude-code-account-rotation\\upgrade-in-progress",
      usePollFallback: false,
    },
  );
});

test("the wait ends on the file event, without polling", async (t) => {
  const { waitForUpgradeClear } = await loadBridge();
  const { marker } = makeHome(t);
  fs.writeFileSync(marker, "");
  t.mock.method(globalThis, "setInterval", () => assert.fail("polled"));
  const wait = waitForUpgradeClear(marker, { maxWaitMs: 60_000 });
  setTimeout(() => fs.rmSync(marker), 100);
  await wait;
  assert.equal(fs.existsSync(marker), false);
});

test("the wait ends when the marker goes away just before the watcher starts", async (t) => {
  const { waitForUpgradeClear } = await loadBridge();
  const { marker } = makeHome(t);
  fs.writeFileSync(marker, "");
  t.mock.method(fs, "watch", () => {
    fs.rmSync(marker);
    return Object.assign(new EventEmitter(), { close() {} });
  });
  const cleared = waitForUpgradeClear(marker, { maxWaitMs: 1000 }).then(() => "cleared");
  assert.equal(await Promise.race([cleared, nextTurn("still waiting")]), "cleared");
});
