const fs = require("node:fs");
const path = require("node:path");
const { pathToFileURL } = require("node:url");

const WWWROOT = path.resolve(__dirname, "../../src/ClaudeCodeAccountRotation.App/wwwroot");
const NOW = Date.parse("2026-12-20T12:00:00Z");
const MS_PER_MINUTE = 60000;
const MS_PER_HOUR = 3600000;
const USAGE_CAPTURE_AGE_MINUTES = 5;
const SESSION_RESET_HOURS = 3;
const WEEKLY_RESET_HOURS = 36;
const WARNING_ALERT_THRESHOLD_PERCENT = 80;
const CRITICAL_ALERT_THRESHOLD_PERCENT = 90;

function makeAccount(email, overrides = {}) {
  return {
    email,
    isLive: false,
    standing: "usable",
    canSwitchHere: true,
    offeredTo: ["wsl"],
    hasCredentials: true,
    refresh: { state: "read" },
    roster: {
      alias: null,
      notes: null,
      paused: false,
      ciRoles: [],
      ciTokenStoredOn: "2026-11-01",
      consoleApiKeySetOn: "2026-11-01",
    },
    usage: {
      source: "refresh",
      capturedAt: new Date(NOW - USAGE_CAPTURE_AGE_MINUTES * MS_PER_MINUTE).toISOString(),
      limits: [
        {
          kind: "session",
          label: "5-hour",
          percent: 10,
          known: true,
          windowReset: false,
          resetsAt: new Date(NOW + SESSION_RESET_HOURS * MS_PER_HOUR).toISOString(),
        },
        {
          kind: "weekly_all",
          label: "7-day",
          percent: 25,
          known: true,
          windowReset: false,
          resetsAt: new Date(NOW + WEEKLY_RESET_HOURS * MS_PER_HOUR).toISOString(),
        },
      ],
    },
    ...overrides,
  };
}

function walkFiles(dir) {
  const results = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      results.push(...walkFiles(full));
    } else {
      results.push(full);
    }
  }
  return results;
}

function matchesSimpleSelector(node, selector) {
  const focusMatch = /^\[data-focus-key="([^"]+)"\]$/.exec(selector);
  if (focusMatch) {
    return (
      node.dataset?.focusKey === focusMatch[1] ||
      node.attributes?.["data-focus-key"] === focusMatch[1]
    );
  }
  const detailsMatch = /^details\.(settings-flyout|drawer-accordion)\[open\]$/.exec(selector);
  if (detailsMatch) {
    return (
      node.tagName === "DETAILS" &&
      String(node.className || "").includes(detailsMatch[1]) &&
      Boolean(node.open)
    );
  }
  if (/^\.[\w-]+$/.test(selector)) {
    return String(node.className || "")
      .split(" ")
      .includes(selector.slice(1));
  }
  if (selector === "#view-root .loading") {
    return String(node.className || "").includes("loading");
  }
  const metaMatch = /^meta\[name="([^"]+)"\]$/.exec(selector);
  if (metaMatch) {
    return node.tagName === "META" && node.attributes?.name === metaMatch[1];
  }
  return false;
}

function createFakeDom({ withDialog = false, matches = matchesSimpleSelector } = {}) {
  let activeElement = null;
  const elementsById = {};
  const docListeners = {};

  class FakeNode {
    constructor(tagName) {
      this.tagName = tagName;
      this.parentNode = null;
      this.children = [];
      this.attributes = {};
      this.dataset = {};
      this.style = {};
      this.className = "";
      this.textContent = "";
      this.hidden = false;
      this.disabled = false;
      this.open = false;
      this.value = "";
      this.checked = false;
      this.selectionStart = null;
      this.selectionEnd = null;
      this.selectionDirection = "none";
      this.listeners = {};
      this._id = "";
      this.classList = {
        toggle: () => {},
        contains: () => false,
      };
      if (withDialog && tagName === "DIALOG") {
        this.returnValue = "";
        this.showModal = () => {
          this.open = true;
        };
        this.close = (val) => {
          this.open = false;
          this.returnValue = val ?? "";
          this.dispatch("close", {});
        };
      }
    }
    get id() {
      return this._id;
    }
    set id(val) {
      this._id = String(val || "");
      if (this._id) {
        elementsById[this._id] = this;
      }
    }
    get firstChild() {
      return this.children[0] || null;
    }
    appendChild(child) {
      if (child && typeof child === "object") {
        child.parentNode = this;
        if (this.tagName === "SELECT" && child.tagName === "OPTION" && !this.children.length) {
          this.value = child.value;
        }
      }
      this.children.push(child);
      return child;
    }
    insertBefore(child, reference) {
      if (child && typeof child === "object") {
        child.parentNode = this;
      }
      const at = this.children.indexOf(reference);
      this.children.splice(at < 0 ? this.children.length : at, 0, child);
      return child;
    }
    replaceChildren(...nodes) {
      for (const old of this.children) {
        if (old && typeof old === "object") {
          old.parentNode = null;
        }
      }
      this.children = nodes;
      for (const node of nodes) {
        if (node && typeof node === "object") {
          node.parentNode = this;
        }
      }
      if (activeElement && !fakeDocument.body.contains(activeElement)) {
        activeElement = null;
      }
    }
    remove() {
      if (this.parentNode) {
        this.parentNode.children = this.parentNode.children.filter((c) => c !== this);
        this.parentNode = null;
      }
    }
    replaceWith(next) {
      if (!this.parentNode) {
        return;
      }
      const idx = this.parentNode.children.indexOf(this);
      if (idx >= 0) {
        this.parentNode.children[idx] = next;
        if (next && typeof next === "object") {
          next.parentNode = this.parentNode;
        }
        this.parentNode = null;
      }
    }
    contains(target) {
      if (!target) {
        return false;
      }
      if (target === this) {
        return true;
      }
      for (const child of this.children) {
        if (typeof child.contains === "function" && child.contains(target)) {
          return true;
        }
      }
      return false;
    }
    setAttribute(k, v) {
      this.attributes[k] = String(v);
      if (k === "id") {
        this.id = v;
      }
    }
    getAttribute(k) {
      return this.attributes[k] ?? null;
    }
    removeAttribute(k) {
      delete this.attributes[k];
    }
    toggleAttribute(k, force) {
      if (force) {
        this.attributes[k] = "";
      } else {
        delete this.attributes[k];
      }
    }
    addEventListener(type, fn) {
      this.listeners[type] = this.listeners[type] || [];
      this.listeners[type].push(fn);
    }
    dispatch(type, event = {}) {
      for (const fn of this.listeners[type] || []) {
        fn(event);
      }
    }
    querySelector(selector) {
      return this.findAll((node) => matches(node, selector))[0] || null;
    }
    querySelectorAll(selector) {
      return this.findAll((node) => matches(node, selector));
    }
    focus() {
      activeElement = this;
    }
    blur() {
      if (activeElement === this) {
        activeElement = null;
      }
    }
    select() {
      this.selectionStart = 0;
      this.selectionEnd = this.value.length;
    }
    setSelectionRange(start, end, direction = "none") {
      this.selectionStart = start;
      this.selectionEnd = end;
      this.selectionDirection = direction;
    }
    collectText() {
      const parts = [];
      if (this.textContent) {
        parts.push(this.textContent);
      }
      for (const child of this.children) {
        if (typeof child.collectText === "function") {
          parts.push(child.collectText());
        } else if (child.textContent) {
          parts.push(child.textContent);
        }
      }
      return parts.join(" ");
    }
    findAll(pred) {
      const out = [];
      if (pred(this)) {
        out.push(this);
      }
      for (const child of this.children) {
        if (typeof child.findAll === "function") {
          out.push(...child.findAll(pred));
        }
      }
      return out;
    }
  }

  const documentElement = new FakeNode("HTML");
  const head = new FakeNode("HEAD");
  const body = new FakeNode("BODY");
  documentElement.appendChild(head);
  documentElement.appendChild(body);

  const fakeDocument = {
    documentElement,
    head,
    body,
    get activeElement() {
      return activeElement;
    },
    set activeElement(node) {
      activeElement = node;
    },
    createElement: (tag) => new FakeNode(tag.toUpperCase()),
    createElementNS: (_ns, tag) => new FakeNode(tag.toLowerCase()),
    createTextNode: (text) => ({ textContent: String(text) }),
    getElementById: (id) => elementsById[id] || null,
    querySelector: (selector) => documentElement.querySelector(selector),
    querySelectorAll: (selector) => documentElement.querySelectorAll(selector),
    addEventListener: (type, fn) => {
      docListeners[type] = docListeners[type] || [];
      docListeners[type].push(fn);
    },
    dispatch: (type, event) => {
      for (const fn of docListeners[type] || []) {
        fn(event);
      }
    },
  };
  return { FakeNode, fakeDocument };
}

function makeStubApi(overrides = {}) {
  let hooks = null;
  const toasts = [];
  const api = {
    isBusy: () => false,
    getLastRoleCheck: () => null,
    getProfiles: () => [],
    showToast: (text, kind) => toasts.push({ text, kind }),
    switchTo: () => {},
    switchSide: () => {},
    releaseSide: () => {},
    startSide: () => {},
    startLogin: () => {},
    loginFromSide: () => {},
    adopt: () => {},
    refreshAll: () => {},
    refreshAccount: () => {},
    openAccountPage: () => {},
    setPaused: () => {},
    removeAccount: () => {},
    clearApiKey: () => {},
    clearCiTokenValue: () => {},
    stopService: () => {},
    checkApiKey: () => {},
    mutate: () => Promise.resolve(),
    send: () => Promise.resolve({ ok: true, body: {} }),
    refresh: () => Promise.resolve(),
    setHooks: (nextHooks) => {
      hooks = nextHooks;
    },
    getHooks: () => hooks,
    toasts,
    ...overrides,
  };
  return api;
}

function mountShellDom(fakeDocument) {
  const shell = fakeDocument.createElement("div");
  shell.id = "app-shell";
  shell.hidden = true;
  const primaryNav = fakeDocument.createElement("aside");
  primaryNav.id = "primary-nav";
  const banner = fakeDocument.createElement("div");
  banner.id = "banner";
  const viewStatus = fakeDocument.createElement("p");
  viewStatus.id = "view-status";
  const viewRoot = fakeDocument.createElement("main");
  viewRoot.id = "view-root";
  const loading = fakeDocument.createElement("p");
  loading.className = "loading";
  loading.textContent = "Loading accounts...";
  viewRoot.appendChild(loading);
  const bottomTabs = fakeDocument.createElement("nav");
  bottomTabs.id = "bottom-tabs";
  shell.appendChild(primaryNav);
  shell.appendChild(banner);
  shell.appendChild(viewStatus);
  shell.appendChild(viewRoot);
  shell.appendChild(bottomTabs);
  const inspectorHost = fakeDocument.createElement("div");
  inspectorHost.id = "inspector-host";
  inspectorHost.hidden = true;
  const toast = fakeDocument.createElement("div");
  toast.id = "toast";
  toast.hidden = true;
  fakeDocument.body.appendChild(shell);
  fakeDocument.body.appendChild(inspectorHost);
  fakeDocument.body.appendChild(toast);
  return { shell, primaryNav, banner, viewStatus, viewRoot, bottomTabs, inspectorHost, toast };
}

function makeSampleDashboard(accounts) {
  return {
    capturedAt: new Date(NOW).toISOString(),
    version: "2.0.0",
    accounts,
    alerts: [],
    warnings: [],
    setup: null,
    banner: null,
    refresh: { inProgress: false, summary: "All up to date" },
    alertThresholds: [WARNING_ALERT_THRESHOLD_PERCENT, CRITICAL_ALERT_THRESHOLD_PERCENT],
    laneCatalog: {
      configured: true,
      organization: "octo",
      roles: [
        {
          prefix: "REVIEWS",
          organization: "octo",
          tokenSecret: "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN",
          keySecret: null,
          keyed: false,
        },
      ],
    },
  };
}

function loadMod(rel) {
  return import(pathToFileURL(path.join(WWWROOT, "modules", rel)).href);
}

async function withFakeDom({ window, ...domOptions }, run) {
  const { fakeDocument } = createFakeDom(domOptions);
  const prevDoc = globalThis.document;
  const prevWin = globalThis.window;
  globalThis.document = fakeDocument;
  if (window) {
    globalThis.window = window;
  }
  try {
    return await run(fakeDocument);
  } finally {
    globalThis.document = prevDoc;
    globalThis.window = prevWin;
  }
}

async function loadStartShell() {
  const { startApp } = await loadMod("boot.js");
  return (fakeDocument, { api, dashboard }) => {
    const dom = mountShellDom(fakeDocument);
    startApp({
      api,
      initialDashboard: dashboard,
      initialSides: [],
      initialRemoteControl: null,
    });
    return dom;
  };
}

function openFirstAccount(viewRoot) {
  viewRoot.findAll((n) => n.className === "account-open-btn")[0].dispatch("click");
}

function mountInstanceToken(fakeDocument, token) {
  const meta = fakeDocument.createElement("meta");
  meta.setAttribute("name", "ccar-instance-token");
  meta.setAttribute("content", token);
  fakeDocument.head.appendChild(meta);
}

function runAppSource({
  document,
  fetch,
  setInterval = () => 1,
  setTimeout = () => 1,
  loadBoot = () => loadMod("boot.js"),
}) {
  const appSource = fs
    .readFileSync(path.join(WWWROOT, "app.js"), "utf8")
    .replace('import("/modules/boot.js")', "loadBoot()");
  const injected = {
    document,
    window: {
      location: { hash: "", pathname: "/", search: "" },
      history: { replaceState: () => {} },
      confirm: () => true,
      addEventListener: () => {},
      removeEventListener: () => {},
    },
    fetch,
    setInterval,
    clearInterval: () => {},
    setTimeout,
    clearTimeout: () => {},
    loadBoot,
  };
  new Function(...Object.keys(injected), appSource)(...Object.values(injected));
}

module.exports = {
  WWWROOT,
  NOW,
  makeAccount,
  walkFiles,
  createFakeDom,
  makeStubApi,
  mountShellDom,
  makeSampleDashboard,
  loadMod,
  withFakeDom,
  loadStartShell,
  openFirstAccount,
  mountInstanceToken,
  runAppSource,
};
