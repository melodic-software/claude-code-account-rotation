const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");
const { pathToFileURL } = require("node:url");

const ROLES_MODULE = pathToFileURL(
  path.join(
    __dirname,
    "..",
    "..",
    "src",
    "ClaudeCodeAccountRotation.App",
    "wwwroot",
    "modules",
    "roles.js",
  ),
).href;

test("newRoleItem and typedRoleNeedsKey fail closed on null/undefined and opt into keyed on []", async () => {
  const { newRoleItem, typedRoleNeedsKey } = await import(ROLES_MODULE);

  assert.strictEqual(typedRoleNeedsKey("INTAKE", null), false);
  assert.strictEqual(typedRoleNeedsKey("INTAKE", undefined), false);
  assert.strictEqual(typedRoleNeedsKey("INTAKE", []), true);
  assert.strictEqual(typedRoleNeedsKey("REVIEWS", ["REVIEWS"]), false);
  assert.strictEqual(typedRoleNeedsKey("INTAKE", ["REVIEWS"]), true);

  assert.strictEqual(
    newRoleItem("intake", "octo", null, null).confirm,
    "In org octo this creates INTAKE_CLAUDE_CODE_OAUTH_TOKEN, visible to all repositories. Go ahead?",
  );
  assert.strictEqual(
    newRoleItem("intake", "octo", null, undefined).confirm,
    "In org octo this creates INTAKE_CLAUDE_CODE_OAUTH_TOKEN, visible to all repositories. Go ahead?",
  );
  assert.strictEqual(
    newRoleItem("intake", "octo", null, []).confirm,
    "In org octo this creates INTAKE_CLAUDE_CODE_OAUTH_TOKEN and INTAKE_CLAUDE_API_KEY, visible to all repositories. Go ahead?",
  );
});
