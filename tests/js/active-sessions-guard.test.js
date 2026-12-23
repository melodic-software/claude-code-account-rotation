const test = require("node:test");
const assert = require("node:assert");
const {
  activeSessionsForceQuestion,
} = require("../../src/ClaudeCodeAccountRotation.App/wwwroot/app.js");

test("activeSessionsForceQuestion asks to wait or force only for ActiveSessionsRunning", () => {
  assert.strictEqual(activeSessionsForceQuestion(null, "Work"), null);
  assert.strictEqual(activeSessionsForceQuestion({ refusal: "MutationInProgress" }, "Work"), null);
  const singular = activeSessionsForceQuestion(
    {
      refusal: "ActiveSessionsRunning",
      activeSessions: [{ processId: 1001, processName: "claude" }],
    },
    "Work",
  );
  assert.match(singular, /1 active Claude Code session is running on this machine\./);
  assert.match(singular, /Switching to Work mid-workflow/);
  const plural = activeSessionsForceQuestion(
    {
      refusal: "ActiveSessionsRunning",
      activeSessions: [
        { processId: 1001, processName: "claude" },
        { processId: 1002, processName: "claude" },
      ],
    },
    "Work",
  );
  assert.match(plural, /2 active Claude Code sessions are running on this machine\./);
});
