const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { WWWROOT, walkFiles } = require("./wave4-test-harness.js");

const MAX_ASSET_LINES = 1000;
const PURE_DOMAIN_MODULES = [
  "modules/domain.js",
  "modules/format.js",
  "modules/roles.js",
  "modules/roles-ci.js",
  "modules/assign-logic.js",
  "modules/fleet-domain.js",
];

function collectFiles(dir, extensions) {
  return walkFiles(dir)
    .filter((filePath) => extensions.has(path.extname(filePath)))
    .sort((a, b) => a.localeCompare(b));
}

function filesMatching(filePaths, pattern) {
  return filePaths
    .filter((filePath) => pattern.test(fs.readFileSync(filePath, "utf8")))
    .map((filePath) => path.relative(WWWROOT, filePath));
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

function assertBoundedScroll(
  css,
  selector,
  { maxBlock = "max-block-size:", overflow = "overflow-y: auto;" } = {},
) {
  assertSelectorHasProperties(css, selector, [maxBlock, overflow, "overscroll-behavior: contain;"]);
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
  const violations = filesMatching(jsFiles, consolePattern);
  assert.deepEqual(violations, [], `Unexpected console.* calls in: ${violations.join(", ")}`);
});

test("wwwroot JS files never call Array methods directly on HTMLCollection .children", () => {
  const jsFiles = collectFiles(WWWROOT, new Set([".js"]));
  const badCollectionCall =
    /(?<!Array\.from\([^)\n]*)\.children(?:\s*\|\|\s*\[\])?\)\s*\.\s*(?:find|filter|map|some|every|reduce)\s*\(|\b\.children\.(?:find|filter|map|some|every|reduce)\s*\(/;
  const violations = filesMatching(jsFiles, badCollectionCall);
  assert.deepEqual(
    violations,
    [],
    `Wrap .children in Array.from(...) before calling Array methods: ${violations.join(", ")}`,
  );
});

test("pure domain modules never reference document or window globals", () => {
  const browserGlobalPattern = /\b(?:document|window)\./;
  const violations = filesMatching(
    PURE_DOMAIN_MODULES.map((relPath) => path.join(WWWROOT, relPath)),
    browserGlobalPattern,
  );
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

  assertBoundedScroll(viewsCss, ".history-list");
  assertBoundedScroll(viewsCss, ".cleanup-list");
  assertSelectorHasProperties(viewsCss, ".cleanup-foot", ["border-block-start:"]);
  assertBoundedScroll(viewsCss, ".ribbon-list");
  assertBoundedScroll(viewsCss, ".notice-list");
  assertBoundedScroll(viewsCss, ".check-results");
  assertBoundedScroll(fleetCss, ".paired-peer-list");
  assertSelectorHasProperties(fleetCss, ".remote-side-switch.no-release", [
    "grid-template-columns: minmax(0, 1fr) 68px;",
  ]);
  assertBoundedScroll(studioCss, ".notices-stack");
  assertBoundedScroll(studioCss, ".ks-list");
  assertBoundedScroll(studioCss, ".ci-attribution-list", { maxBlock: "max-block-size: 320px;" });
  assertBoundedScroll(studioCss, ".diag-ring-list", { maxBlock: "max-block-size: 280px;" });
  assertBoundedScroll(studioCss, ".diag-status-pre", {
    maxBlock: "max-block-size: 280px;",
    overflow: "overflow: auto;",
  });
  assertBoundedScroll(studioCss, ".action-timeline-list", { maxBlock: "max-block-size: 280px;" });
  assertBoundedScroll(studioCss, ".studio-json-pre", {
    maxBlock: "max-block-size: 240px;",
    overflow: "overflow: auto;",
  });
  assertSelectorHasProperties(studioCss, ".diag-grid", [
    "position: sticky;",
    "inset-inline-start: 0;",
    "max-inline-size: min(100cqi, 100%);",
  ]);
  assertSelectorHasProperties(studioCss, ".studio-body", ["min-block-size: 0;"]);
  assertSelectorHasProperties(drawerCss, ".drawer-body", ["min-block-size: 0;"]);
  assertBoundedScroll(drawerCss, ".session-family-list", { maxBlock: "max-block-size: 240px;" });
  assertBoundedScroll(drawerCss, ".drawer-side-groups", { maxBlock: "max-block-size: 260px;" });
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

  assert.ok(drawerCss.includes(".side-release-btn"));
  assert.ok(drawerCss.includes(".row-expand-btn"));
  assert.ok(drawerCss.includes(".explainer-trigger"));
});

test("wwwroot JS and CSS files block reintroducing removed rejected glossary identifiers", () => {
  const assetFiles = collectFiles(WWWROOT, new Set([".js", ".css"]));
  const forbidden = [
    /\blineage\b/i,
    /sessionLogin/i,
    /\bsession-login\b/i,
    /\bsession\s+family\b/i,
    /funding[-_ ]?role/i,
    /\blaneTitleOf\b/,
    /\breleaseLane\b/,
    /\bswitchLane\b/,
    /\bisActiveOnAnyLane\b/,
    /\b(?:buildDrawerFleetLanes|canReleaseRemoteLane|candidateForLane|isLaneActionBusy)\b/,
    /\bbuildLane(?:Chip|RefreshButton|Segment|SwitchButton)\b/,
    /\bresolveLane(?:BeaconClass|Prompt)\b/,
    /\b(?:drawerFocusLanes|focusLanes|totalLanes|MATRIX_SCROLL_MIN_LANES)\b/,
    /\blane(?:Btn|Count|SwitchActionKey|Title)\b/,
    /\bgroup\.lanes\b|\blane\.(?:side|sideObj|machineId|machineLabel|isLocal|isNative)\b/,
    /\b(?:drawer|fleet-peer)-lanes?\b/,
    /\bdata-(?:drawer-)?lanes\b|--group-lanes\b/,
    /\blane-(?:2x|account|action|bar|chip|count|drift|foot|machine|refresh|release|reset)\b/,
    /\b(?:active|fleet|local|machine|remote) lanes?\b/i,
  ];

  const fleetModules = new Set([
    "fleet-domain.js",
    "fleet-strip.js",
    "ledger-grid.js",
    "matrix-cells.js",
  ]);
  const fleetForbidden = [...forbidden, /(?<![\w-])lanes?(?![\w-])/i];
  const violations = [];
  for (const filePath of assetFiles) {
    const text = fs.readFileSync(filePath, "utf8");
    const patterns = fleetModules.has(path.basename(filePath)) ? fleetForbidden : forbidden;
    for (const pattern of patterns) {
      const match = text.match(pattern);
      if (match) {
        violations.push(`${path.relative(WWWROOT, filePath)}: matched "${match[0]}"`);
      }
    }
  }
  assert.deepEqual(
    violations,
    [],
    `Rejected glossary terms found in wwwroot (see GLOSSARY.md): ${violations.join(", ")}`,
  );
});
