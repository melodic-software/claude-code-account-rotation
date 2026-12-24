import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const REPO_ROOT = path.resolve(HERE, "../..");
const HOOK_TEST_SCRIPT = path.join(REPO_ROOT, "hooks/claude-code/test-hooks.sh");
const PS_LOOP_WRAPPER = path.join(REPO_ROOT, "hooks/claude-code/claude-loop-wrapper.ps1");

function hasCommand(cmd, args = ["--version"]) {
  const probe = spawnSync(cmd, args, { encoding: "utf8" });
  return !probe.error && probe.status === 0;
}

const BASH_SKIP_REASON =
  process.platform === "win32"
    ? "bash hook test suite runs on POSIX hosts"
    : hasCommand("bash")
      ? false
      : "bash is unavailable in PATH";

const PWSH = "pwsh";
const PWSH_SKIP_REASON = hasCommand(PWSH) ? false : `${PWSH} is unavailable in PATH`;

test("Claude Code hook suite passes via hooks/claude-code/test-hooks.sh", {
  skip: BASH_SKIP_REASON,
}, () => {
  assert.equal(fs.existsSync(HOOK_TEST_SCRIPT), true, `missing ${HOOK_TEST_SCRIPT}`);
  const result = spawnSync("bash", [HOOK_TEST_SCRIPT], {
    cwd: REPO_ROOT,
    encoding: "utf8",
    timeout: 120000,
  });
  assert.equal(
    result.status,
    0,
    `test-hooks.sh failed (status=${result.status}, error=${result.error?.message || "none"}):\n${result.stdout || ""}\n${result.stderr || ""}`,
  );
  assert.match(result.stdout || "", /^PASS:/m);
});

test("PowerShell claude-loop-wrapper.ps1 binds -ClaudeFlags, single positional prompt, and rejects ambiguous flags", {
  skip: PWSH_SKIP_REASON,
}, () => {
  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "ccar-ps-wrapper-"));
  try {
    const argsLog = path.join(tmpDir, "args.log");
    const mockBin =
      process.platform === "win32"
        ? path.join(tmpDir, "mock-claude.cmd")
        : path.join(tmpDir, "mock-claude.sh");
    if (process.platform === "win32") {
      fs.writeFileSync(
        mockBin,
        `@echo off\r\nif "%~1"=="auth" (echo {} & exit /b 0)\r\necho %*>>"${argsLog}"\r\nexit /b 0\r\n`,
        "utf8",
      );
    } else {
      fs.writeFileSync(
        mockBin,
        `#!/usr/bin/env bash\nif [[ "\${1:-}" == "auth" ]]; then printf '{}\\n'; exit 0; fi\nprintf '%s\\n' "$*" >> "${argsLog}"\nexit 0\n`,
        "utf8",
      );
      fs.chmodSync(mockBin, 0o755);
    }

    const wrapperLiteral = PS_LOOP_WRAPPER.replaceAll("'", "''");
    const binLiteral = mockBin.replaceAll("'", "''");
    const noInstLiteral = path.join(tmpDir, "missing.url").replaceAll("'", "''");

    const flagged = spawnSync(
      PWSH,
      [
        "-NoProfile",
        "-NonInteractive",
        "-Command",
        `& '${wrapperLiteral}' -ClaudeBin '${binLiteral}' -InstanceFile '${noInstLiteral}' -Prompt 'Build feature' -ClaudeFlags @('--disallowedTools', 'Bash', '--max-budget-usd', '2.50')`,
      ],
      { cwd: REPO_ROOT, encoding: "utf8", timeout: 30000 },
    );
    assert.equal(flagged.status, 0, `${flagged.stdout}\n${flagged.stderr}`);

    const positional = spawnSync(
      PWSH,
      [
        "-NoProfile",
        "-NonInteractive",
        "-Command",
        `& '${wrapperLiteral}' -ClaudeBin '${binLiteral}' -InstanceFile '${noInstLiteral}' 'Single prompt only'`,
      ],
      { cwd: REPO_ROOT, encoding: "utf8", timeout: 30000 },
    );
    assert.equal(positional.status, 0, `${positional.stdout}\n${positional.stderr}`);

    const ambiguous = spawnSync(
      PWSH,
      [
        "-NoProfile",
        "-NonInteractive",
        "-Command",
        `& '${wrapperLiteral}' -ClaudeBin '${binLiteral}' -InstanceFile '${noInstLiteral}' '--disallowedTools' 'Bash' 'Ambiguous'; exit $LASTEXITCODE`,
      ],
      { cwd: REPO_ROOT, encoding: "utf8", timeout: 30000 },
    );
    assert.equal(
      ambiguous.status,
      2,
      `expected exit 2, got ${ambiguous.status}: ${ambiguous.stdout}\n${ambiguous.stderr}`,
    );

    const lines = fs.readFileSync(argsLog, "utf8").trim().split(/\r?\n/);
    assert.equal(lines.length, 2);
    assert.match(lines[0], /--disallowedTools Bash --max-budget-usd 2\.50 -- Build feature/);
    assert.match(lines[1], /-- Single prompt only/);
  } finally {
    fs.rmSync(tmpDir, { recursive: true, force: true });
  }
});
