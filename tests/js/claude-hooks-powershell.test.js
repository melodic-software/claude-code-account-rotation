import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import fs from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

const HOOKS_DIR = path.resolve(
  path.dirname(fileURLToPath(import.meta.url)),
  "../../hooks/claude-code",
);
const PWSH = "pwsh";
const pwshProbe = spawnSync(PWSH, ["--version"], { encoding: "utf8" });
const SKIP = !pwshProbe.error && pwshProbe.status === 0 ? false : `${PWSH} is unavailable in PATH`;

const HEADER = /^\[ccar-recovery\] Previous turn stopped \(rate_limit at .+\); (.+):$/;
const MANY_FOOTER = "Verify partial results or re-run interrupted subagents before continuing.";

function makeTempDir(t) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "ccar-ps-hooks-"));
  t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
  return dir;
}

function makeHookRunner(t) {
  const stateDir = path.join(makeTempDir(t), "state");
  const env = {
    ...process.env,
    CCAR_HOOK_STATE_DIR: stateDir,
    CCAR_INSTANCE_URL_FILE: path.join(stateDir, "missing.url"),
  };
  const run = (script, payload) => {
    const result = spawnSync(
      PWSH,
      ["-NoProfile", "-NonInteractive", "-File", path.join(HOOKS_DIR, script)],
      { encoding: "utf8", env, input: JSON.stringify(payload), timeout: 30000 },
    );
    assert.equal(result.status, 0, result.stderr);
    return result.stdout;
  };
  return { run, checkpoint: path.join(stateDir, "sess-ps.json") };
}

function subagentEvent(event, id) {
  return {
    hook_event_name: event,
    session_id: "sess-ps",
    agent_id: `a-${id}`,
    agent_type: "worker",
    agent_transcript_path: id === 2 ? "" : `/tmp/a-${id}.jsonl`,
  };
}

function recoverInterrupted(t, count) {
  const { run, checkpoint } = makeHookRunner(t);
  for (let id = 1; id <= count; id += 1) {
    assert.equal(run("subagent-checkpoint.ps1", subagentEvent("SubagentStart", id)), "");
  }
  assert.equal(
    run("stop-failure-notify.ps1", { session_id: "sess-ps", error_type: "rate_limit" }),
    "",
  );
  const output = run("session-resume-recover.ps1", { source: "resume", session_id: "sess-ps" });
  assert.equal(fs.existsSync(checkpoint), false);
  const [header, ...rest] = output.split("\n");
  return { subject: header.match(HEADER)?.[1], rest };
}

test("PowerShell checkpoint hook tracks starts and removes the file after the last stop", {
  skip: SKIP,
}, (t) => {
  const { run, checkpoint } = makeHookRunner(t);
  run("subagent-checkpoint.ps1", subagentEvent("SubagentStart", 1));
  run("subagent-checkpoint.ps1", subagentEvent("SubagentStart", 2));
  run("subagent-checkpoint.ps1", subagentEvent("SubagentStop", 1));
  const doc = JSON.parse(fs.readFileSync(checkpoint, "utf8"));
  assert.deepEqual(
    doc.active_subagents.map((item) => item.agent_id),
    ["a-2"],
  );
  run("subagent-checkpoint.ps1", subagentEvent("SubagentStop", 2));
  assert.equal(fs.existsSync(checkpoint), false);
});

test("PowerShell recovery text for one subagent", { skip: SKIP }, (t) => {
  assert.deepEqual(recoverInterrupted(t, 1), {
    subject: "1 interrupted subagent",
    rest: [
      "- a-1 (worker) transcript=/tmp/a-1.jsonl",
      "Verify partial results or re-run the interrupted subagent before continuing.",
      "",
    ],
  });
});

test("PowerShell recovery text for two subagents", { skip: SKIP }, (t) => {
  assert.deepEqual(recoverInterrupted(t, 2), {
    subject: "2 interrupted subagents",
    rest: ["- a-1 (worker) transcript=/tmp/a-1.jsonl", "- a-2 (worker)", MANY_FOOTER, ""],
  });
});

test("PowerShell recovery text for four subagents", { skip: SKIP }, (t) => {
  assert.deepEqual(recoverInterrupted(t, 4), {
    subject: "4 interrupted subagents",
    rest: [
      "- a-1 (worker) transcript=/tmp/a-1.jsonl",
      "- a-2 (worker) (+2 more: a-3(worker):/tmp/a-3.jsonl, a-4(worker):/tmp/a-4.jsonl)",
      MANY_FOOTER,
      "",
    ],
  });
});

function writeRateLimitedClaude(dir) {
  const windows = process.platform === "win32";
  const file = path.join(dir, windows ? "mock-claude.cmd" : "mock-claude.sh");
  fs.writeFileSync(
    file,
    windows
      ? '@echo off\r\nif "%~1"=="auth" (echo {} & exit /b 0)\r\necho rate_limit 1>&2\r\nexit /b 7\r\n'
      : "#!/usr/bin/env bash\nif [[ \"$1\" == auth ]]; then printf '{}\\n'; exit 0; fi\nprintf 'rate_limit\\n' >&2\nexit 7\n",
  );
  fs.chmodSync(file, 0o755);
  return file;
}

async function accountSeenByWrapper(t, status) {
  const dir = makeTempDir(t);
  const server = http.createServer((_request, response) => {
    response.setHeader("Content-Type", "application/json");
    response.end(JSON.stringify(status));
  });
  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  t.after(() => server.close());
  const instanceFile = path.join(dir, "instance.url");
  fs.writeFileSync(instanceFile, `http://127.0.0.1:${server.address().port}\ntest-token\n`);

  const child = spawn(
    PWSH,
    [
      "-NoProfile",
      "-NonInteractive",
      "-File",
      path.join(HOOKS_DIR, "claude-loop-wrapper.ps1"),
      "-ClaudeBin",
      writeRateLimitedClaude(dir),
      "-InstanceFile",
      instanceFile,
      "-Side",
      "wsl",
      "-PollIntervalSeconds",
      "0",
      "-WaitTimeoutSeconds",
      "0",
      "-Prompt",
      "Read the account",
    ],
    { env: { ...process.env, CCAR_HOOK_STATE_DIR: dir }, timeout: 30000 },
  );
  let stderr = "";
  child.stderr.setEncoding("utf8").on("data", (chunk) => {
    stderr += chunk;
  });
  const code = await new Promise((resolve) => child.on("close", resolve));
  assert.equal(code, 7, stderr);
  return stderr.match(/\(account=([^)]*)\)/)?.[1];
}

test("PowerShell loop wrapper reads the local entry from activeSides", {
  skip: SKIP,
}, async (t) => {
  const account = await accountSeenByWrapper(t, {
    machineId: "desktop-01",
    localSide: "windows",
    activeSides: [
      { machineId: "laptop-01", side: "wsl", account: "remote@example.test" },
      { machineId: "desktop-01", side: "windows", account: "win@example.test" },
      { machineId: "desktop-01", side: "wsl", account: "", email: "wsl@example.test" },
    ],
  });
  assert.equal(account, "wsl@example.test");
});

test("PowerShell loop wrapper reads the current entry from sides", { skip: SKIP }, async (t) => {
  const account = await accountSeenByWrapper(t, {
    localSide: "windows",
    sides: [
      { side: "wsl", account: "other@example.test" },
      { side: "windows", isLocal: true, account: "win@example.test" },
      { side: "wsl", current: true, account: "wsl@example.test" },
    ],
  });
  assert.equal(account, "wsl@example.test");
});
