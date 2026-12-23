import assert from "node:assert/strict";
import test from "node:test";

import {
  credentialBlocked,
  fleetSummary,
  loginOffered,
  stateChip,
  usableNow,
} from "../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/domain.js";
import { renderLedgerGrid } from "../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/ledger-grid.js";
import { needsAttention } from "../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/roles.js";
import { DEFAULT_VIEW_V2 } from "../../src/ClaudeCodeAccountRotation.App/wwwroot/modules/store.js";

const NOW = Date.parse("2026-12-21T10:00:00Z");

class FakeNode {
  constructor(tag, text = "") {
    this.tagName = tag.toUpperCase();
    this.className = "";
    this.textContent = text;
    this.children = [];
    this.attributes = new Map();
    this.dataset = {};
    this.style = {};
    this.disabled = false;
    this.title = "";
    this.listeners = new Map();
  }
  appendChild(child) {
    this.children.push(child);
    return child;
  }
  setAttribute(name, value) {
    this.attributes.set(name, String(value));
  }
  addEventListener(name, fn) {
    this.listeners.set(name, fn);
  }
  findAll(predicate, out = []) {
    if (predicate(this)) {
      out.push(this);
    }
    for (const child of this.children) {
      if (child instanceof FakeNode) {
        child.findAll(predicate, out);
      }
    }
    return out;
  }
}

function withFakeDocument(fn) {
  const previous = globalThis.document;
  globalThis.document = {
    createElement: (tag) => new FakeNode(tag),
    createElementNS: (_ns, tag) => new FakeNode(tag),
    createTextNode: (text) => new FakeNode("#text", text),
  };
  try {
    return fn();
  } finally {
    globalThis.document = previous;
  }
}

function makePullableAccount(peerLabel) {
  return {
    email: "alpha@example.com",
    isLive: false,
    hasCredentials: false,
    standing: "usable",
    canSwitchHere: Boolean(peerLabel),
    offeredTo: peerLabel ? ["wsl"] : [],
    heldAway: false,
    cliLoggedOut: null,
    loginDead: false,
    loginPaused: false,
    peerPullAvailableFrom: peerLabel,
    roster: { email: "alpha@example.com", alias: "Alpha", paused: false },
    refresh: { state: "idle", message: null, retryAt: null },
    usage: {
      source: "refresh",
      capturedAt: new Date(NOW - 60000).toISOString(),
      limits: [
        {
          kind: "weekly_all",
          label: "7-day",
          percent: 25,
          resetsAt: new Date(NOW + 3 * 86400000).toISOString(),
          known: true,
          windowReset: false,
        },
        {
          kind: "session",
          label: "5-hour",
          percent: 0,
          resetsAt: null,
          known: false,
          windowReset: false,
          notApplicable: true,
        },
      ],
    },
  };
}

test("peer-pullable accounts count as ready and avoid false needs-login warnings", () => {
  const pullable = makePullableAccount("Desktop");
  assert.equal(stateChip(pullable, NOW), "ready");
  assert.equal(credentialBlocked(pullable, NOW), false);
  assert.equal(usableNow(pullable, NOW), true);
  assert.equal(loginOffered(pullable, NOW), false);
  assert.equal(needsAttention(pullable, NOW, [pullable]), false);
  assert.equal(fleetSummary([pullable], NOW).usable, 1);

  const offline = makePullableAccount(null);
  assert.equal(stateChip(offline, NOW), "needs login");
  assert.equal(credentialBlocked(offline, NOW), true);
  assert.equal(usableNow(offline, NOW), false);
  assert.equal(loginOffered(offline, NOW), true);
  assert.equal(needsAttention(offline, NOW, [offline]), true);
  assert.equal(fleetSummary([offline], NOW).usable, 0);
});

test("ledger-grid enables Win and WSL buttons with peer-pull tooltips on pullable accounts", () => {
  const pullable = makePullableAccount("Desktop");
  const dashboard = {
    capturedAt: new Date(NOW).toISOString(),
    machineLabel: "Laptop",
    localSide: "windows",
    accounts: [pullable],
    alerts: [],
    alertThresholds: [],
    remotePeers: [
      {
        machineId: "desktop-01",
        label: "Desktop",
        online: true,
        sides: [{ side: "windows", online: true, liveAccount: null }],
      },
    ],
  };
  const sides = [{ side: "wsl", online: true, liveAccount: null }];
  const api = {
    isBusy: () => false,
    switchTo: () => {},
    switchSide: () => {},
    startLogin: () => {},
  };

  withFakeDocument(() => {
    const grid = renderLedgerGrid({
      items: [{ account: pullable, hidden: false, resetAt: null, groupHeading: null }],
      dashboard,
      sides,
      state: { ...DEFAULT_VIEW_V2 },
      api,
      onStateChange: () => {},
      onInspect: () => {},
    });

    const segButtons = grid.findAll((node) => node.className.includes("seg-opt"));
    assert.equal(segButtons.length, 3);
    assert.equal(segButtons[0].disabled, false);
    assert.equal(segButtons[1].disabled, false);
    assert.match(
      segButtons[0].title,
      /Pull a parked token family from Desktop and switch Laptop · Win/,
    );
    assert.match(
      segButtons[1].title,
      /Pull a parked token family from Desktop and switch Laptop · WSL/,
    );

    const fixButtons = grid.findAll((node) => node.className.includes("fix"));
    assert.equal(fixButtons.length, 0);
  });
});
