const { test } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const { execFileSync, spawnSync } = require("node:child_process");

const SCRIPT_NAME = "check-no-machine-paths.sh";
const SCRIPT_PATH = path.resolve(__dirname, "../../eng", SCRIPT_NAME);
const MACHINE_PATH = ["", "home", "someone"].join("/");
const CLEAN_LINE = "check-no-machine-paths: clean.\n";
const FAILURE_LINE =
  "check-no-machine-paths: machine-specific path or name found in the files above.\n";

function runCheck(t, { files, deleted = [], names = "" }) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "check-no-machine-paths-"));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const env = Object.fromEntries(
    Object.entries(process.env).filter(([key]) => !key.startsWith("GIT_")),
  );
  Object.assign(env, { LC_ALL: "C", CHECK_NO_MACHINE_PATHS_NAMES: names });

  fs.mkdirSync(path.join(root, "eng"));
  fs.copyFileSync(SCRIPT_PATH, path.join(root, "eng", SCRIPT_NAME));
  for (const [name, contents] of Object.entries(files)) {
    fs.writeFileSync(path.join(root, name), contents);
  }
  execFileSync("git", ["init", "--quiet"], { cwd: root, env });
  execFileSync("git", ["add", "--all"], { cwd: root, env });
  for (const name of deleted) {
    fs.rmSync(path.join(root, name));
  }

  const { status, stdout, stderr } = spawnSync("bash", [path.join("eng", SCRIPT_NAME)], {
    cwd: root,
    env,
    encoding: "utf8",
  });
  return { status, stdout, stderr };
}

test("check-no-machine-paths passes a clean tree with and without extra names", (t) => {
  const files = { "a.txt": "nothing here\n", "with space.txt": "nor here\n" };
  const clean = { status: 0, stdout: CLEAN_LINE, stderr: "" };
  assert.deepEqual(runCheck(t, { files }), clean);
  assert.deepEqual(runCheck(t, { files, names: "hostname-1,,hostname-2" }), clean);
});

test("check-no-machine-paths prints path and name hits file by file", (t) => {
  const files = {
    "a.txt": `ok\nhostname-1 first\n${MACHINE_PATH}/x\n`,
    "b with space.txt": `${MACHINE_PATH}/y\n`,
    "c.txt": "hostname-1 only\n",
  };
  assert.deepEqual(runCheck(t, { files, names: "hostname-1" }), {
    status: 1,
    stdout: `3:${MACHINE_PATH}/x\n2:hostname-1 first\n1:${MACHINE_PATH}/y\n1:hostname-1 only\n`,
    stderr: FAILURE_LINE,
  });
});

test("check-no-machine-paths fails on a name-only hit", (t) => {
  assert.deepEqual(runCheck(t, { files: { "a.txt": "hostname-1\n" }, names: "hostname-1" }), {
    status: 1,
    stdout: "1:hostname-1\n",
    stderr: FAILURE_LINE,
  });
});

test("check-no-machine-paths reports a tracked file missing from disk once and stays clean", (t) => {
  const files = { "a.txt": "nothing here\n", "gone.txt": "gone\n" };
  assert.deepEqual(runCheck(t, { files, deleted: ["gone.txt"] }), {
    status: 0,
    stdout: CLEAN_LINE,
    stderr: "grep: gone.txt: No such file or directory\n",
  });
});
