const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

const REPO_ROOT = path.resolve(__dirname, "../..");
const WWWROOT = path.join(REPO_ROOT, "src", "ClaudeCodeAccountRotation.App", "wwwroot");
const MAX_ASSET_LINES = 1000;
const PURE_DOMAIN_MODULES = [
  "modules/domain.js",
  "modules/format.js",
  "modules/roles.js",
  "modules/assign-logic.js",
  "modules/fleet-domain.js",
];

function collectFiles(dir, extensions) {
  const results = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const fullPath = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      results.push(...collectFiles(fullPath, extensions));
    } else if (extensions.has(path.extname(entry.name))) {
      results.push(fullPath);
    }
  }
  return results.sort((a, b) => a.localeCompare(b));
}

function readCss(relPath) {
  return fs.readFileSync(path.join(WWWROOT, relPath), "utf8");
}

function escapeRegExp(value) {
  return value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

function extractBlocks(css, selector) {
  const pattern = new RegExp(`(?:^|[},\\s])${escapeRegExp(selector)}[^{]*\\{([^}]*)\\}`, "gm");
  const blocks = [];
  for (const match of css.matchAll(pattern)) {
    blocks.push(match[1]);
  }
  return blocks;
}

function assertSelectorHasProperties(css, selector, properties) {
  const blocks = extractBlocks(css, selector);
  assert.ok(blocks.length > 0, `Expected CSS block for selector "${selector}"`);
  const combined = blocks.join("\n");
  for (const prop of properties) {
    assert.ok(combined.includes(prop), `Expected selector "${selector}" to include "${prop}"`);
  }
}

test("all JS and CSS files under wwwroot stay within 1000 lines", () => {
  const files = collectFiles(WWWROOT, new Set([".js", ".css"]));
  assert.ok(files.length > 0, "Expected wwwroot to contain JS and CSS files");
  const violations = [];
  for (const filePath of files) {
    const lines = fs.readFileSync(filePath, "utf8").split("\n").length;
    if (lines > MAX_ASSET_LINES) {
      violations.push(`${path.relative(WWWROOT, filePath)}: ${lines} lines`);
    }
  }
  assert.deepEqual(
    violations,
    [],
    `Files exceeding ${MAX_ASSET_LINES} lines: ${violations.join(", ")}`,
  );
});

test("wwwroot JS files contain zero console logging calls", () => {
  const jsFiles = collectFiles(WWWROOT, new Set([".js"]));
  const consolePattern = /\bconsole\.(?:log|warn|error|debug)\s*\(/;
  const violations = [];
  for (const filePath of jsFiles) {
    const content = fs.readFileSync(filePath, "utf8");
    if (consolePattern.test(content)) {
      violations.push(path.relative(WWWROOT, filePath));
    }
  }
  assert.deepEqual(violations, [], `Unexpected console.* calls in: ${violations.join(", ")}`);
});

test("wwwroot JS files never call Array methods directly on HTMLCollection .children", () => {
  const jsFiles = collectFiles(WWWROOT, new Set([".js"]));
  const badCollectionCall =
    /(?<!Array\.from\([^)\n]*)\.children(?:\s*\|\|\s*\[\])?\)\s*\.\s*(?:find|filter|map|some|every|reduce)\s*\(|\b\.children\.(?:find|filter|map|some|every|reduce)\s*\(/;
  const violations = [];
  for (const filePath of jsFiles) {
    const content = fs.readFileSync(filePath, "utf8");
    if (badCollectionCall.test(content)) {
      violations.push(path.relative(WWWROOT, filePath));
    }
  }
  assert.deepEqual(
    violations,
    [],
    `Wrap .children in Array.from(...) before calling Array methods: ${violations.join(", ")}`,
  );
});

test("pure domain modules never reference document or window globals", () => {
  const browserGlobalPattern = /\b(?:document|window)\./;
  const violations = [];
  for (const relPath of PURE_DOMAIN_MODULES) {
    const content = fs.readFileSync(path.join(WWWROOT, relPath), "utf8");
    if (browserGlobalPattern.test(content)) {
      violations.push(relPath);
    }
  }
  assert.deepEqual(
    violations,
    [],
    `Pure domain modules must not touch document or window: ${violations.join(", ")}`,
  );
});

test("multi-card grids prevent sibling stretch and bounded scroll containers enforce overflow limits", () => {
  const viewsCss = readCss("modules/views.css");
  const fleetCss = readCss("modules/fleet-peers.css");
  const drawerCss = readCss("modules/drawer.css");
  const overlaysCss = readCss("modules/overlays.css");
  const studioCss = readCss("modules/studio.css");

  assertSelectorHasProperties(viewsCss, ".housekeeping-grid", ["align-items: start;"]);
  assertSelectorHasProperties(viewsCss, ".fleet-health-grid", ["align-items: start;"]);
  assertSelectorHasProperties(fleetCss, ".fleet-manage-grid", ["align-items: start;"]);

  assertSelectorHasProperties(viewsCss, ".history-list", [
    "max-block-size:",
    "overflow-y: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(viewsCss, ".cleanup-list", [
    "max-block-size:",
    "overflow-y: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(viewsCss, ".cleanup-foot", ["border-block-start:"]);
  assertSelectorHasProperties(viewsCss, ".ribbon-list", [
    "max-block-size:",
    "overflow-y: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(viewsCss, ".notice-list", [
    "max-block-size:",
    "overflow-y: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(viewsCss, ".check-results", [
    "max-block-size:",
    "overflow-y: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(fleetCss, ".paired-peer-list", [
    "max-block-size:",
    "overflow-y: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(fleetCss, ".remote-side-switch.no-release", [
    "grid-template-columns: minmax(0, 1fr) 68px;",
  ]);
  assertSelectorHasProperties(studioCss, ".notices-stack", [
    "max-block-size:",
    "overflow-y: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(studioCss, ".ks-list", [
    "max-block-size:",
    "overflow-y: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(studioCss, ".ci-attribution-list", [
    "max-block-size: 320px;",
    "overflow-y: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(studioCss, ".diag-ring-list", [
    "max-block-size: 280px;",
    "overflow-y: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(studioCss, ".diag-status-pre", [
    "max-block-size: 280px;",
    "overflow: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(studioCss, ".action-timeline-list", [
    "max-block-size: 280px;",
    "overflow-y: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(studioCss, ".studio-json-pre", [
    "max-block-size: 240px;",
    "overflow: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(studioCss, ".diag-grid", [
    "position: sticky;",
    "inset-inline-start: 0;",
    "max-inline-size: min(100cqi, 100%);",
  ]);
  assertSelectorHasProperties(studioCss, ".studio-body", ["min-block-size: 0;"]);
  assertSelectorHasProperties(drawerCss, ".drawer-body", ["min-block-size: 0;"]);
  assertSelectorHasProperties(drawerCss, ".session-family-list", [
    "max-block-size: 240px;",
    "overflow-y: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(drawerCss, ".drawer-lane-groups", [
    "max-block-size: 260px;",
    "overflow-y: auto;",
    "overscroll-behavior: contain;",
  ]);
  assertSelectorHasProperties(overlaysCss, ".confirm-dialog-form", [
    "flex-direction: column;",
    "overflow: hidden;",
  ]);
  assertSelectorHasProperties(overlaysCss, ".confirm-dialog-body", [
    "flex: 1 1 auto;",
    "min-block-size: 0;",
    "overflow-y: auto;",
  ]);
});

test("themed scrollbars, motion-safe flash, staleness tiers, explainer popovers, and WCAG 2.2 rules hold", () => {
  const appCss = readCss("app.css");
  const overlaysCss = readCss("modules/overlays.css");
  const drawerCss = readCss("modules/drawer.css");
  const studioCss = readCss("modules/studio.css");

  assert.ok(appCss.includes("scrollbar-width: thin;"));
  assert.ok(appCss.includes("::-webkit-scrollbar-thumb"));
  assert.ok(appCss.includes("scrollbar-gutter: stable;"));
  assert.ok(appCss.includes("@keyframes surface-flash"));
  assert.ok(appCss.includes('[data-flash="ok"]'));
  assert.ok(appCss.includes('[data-flash="warn"]'));
  assert.ok(appCss.includes('[data-flash="info"]'));
  assert.ok(appCss.includes('[data-pending="true"]'));
  assert.ok(appCss.includes('[data-stale-tier="stale"] .bar'));
  assert.ok(appCss.includes('[data-stale-tier="critical"] .bar'));
  assert.ok(appCss.includes(".skip-link:focus-visible"));
  assertSelectorHasProperties(appCss, ".btn.row-inline-fix", ["min-block-size: 24px;"]);

  assert.ok(overlaysCss.includes(".alert-item[data-entering]"));
  assert.ok(overlaysCss.includes(".notice-card[data-entering]"));
  assert.ok(overlaysCss.includes("transition-behavior: allow-discrete;"));
  assert.ok(overlaysCss.includes(".explainer-trigger"));
  assert.ok(overlaysCss.includes(".explainer-popover"));
  assert.ok(overlaysCss.includes(".explainer-title"));
  assert.ok(overlaysCss.includes(".explainer-list"));
  assert.ok(overlaysCss.includes(".explainer-link"));

  assert.ok(studioCss.includes(".action-timeline-row"));
  assert.ok(studioCss.includes(".action-trace-chip"));
  assert.ok(studioCss.includes(".history-toolbar"));
  assert.ok(studioCss.includes(".history-foot"));

  assert.ok(drawerCss.includes(".lane-release-btn"));
  assert.ok(drawerCss.includes(".row-expand-btn"));
  assert.ok(drawerCss.includes(".explainer-trigger"));
});
