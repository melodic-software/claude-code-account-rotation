import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const HERE = path.dirname(fileURLToPath(import.meta.url));
export const REPO = path.resolve(HERE, "../..");
export const WWWROOT = path.join(REPO, "src/ClaudeCodeAccountRotation.App/wwwroot");

function matchesSelector(node, selector) {
  if (selector === '[data-drawer-sides="true"]') {
    return node.getAttribute("data-drawer-sides") === "true";
  }
  if (selector === "button:not([disabled])") {
    return node.tagName === "BUTTON" && !node.disabled;
  }
  if (selector === "button[aria-label]") {
    return node.tagName === "BUTTON" && Boolean(node.getAttribute("aria-label"));
  }
  return selector.startsWith(".") && node.className.split(/\s+/).includes(selector.slice(1));
}

export class FakeNode {
  constructor(tag, text = "") {
    this.tagName = tag.toUpperCase();
    this.parentNode = null;
    this.className = "";
    this.textContent = text;
    this.children = [];
    this.attributes = new Map();
    this.dataset = {};
    this.style = {
      setProperty(k, v) {
        this[k] = v;
      },
    };
    this.disabled = false;
    this.hidden = false;
    this.inert = false;
    this.focused = false;
    this.title = "";
    this.value = "";
    this.label = "";
    this.checked = false;
    this.type = "";
    this.scrollLeft = 0;
    this.scrollTop = 0;
    this.clientWidth = 0;
    this.scrollWidth = 0;
    this.scrolledBy = [];
    this.listeners = new Map();
  }
  get firstChild() {
    return this.children[0] || null;
  }
  appendChild(child) {
    if (child && typeof child === "object") {
      child.parentNode = this;
      this.children.push(child);
    }
    return child;
  }
  insertBefore(child, ref) {
    if (child && typeof child === "object") {
      child.parentNode = this;
      const idx = this.children.indexOf(ref);
      this.children.splice(Math.max(0, idx), 0, child);
    }
    return child;
  }
  remove() {
    if (this.parentNode) {
      this.parentNode.children = this.parentNode.children.filter((c) => c !== this);
      this.parentNode = null;
    }
  }
  replaceChildren(...nodes) {
    this.children = [];
    for (const node of nodes) {
      this.appendChild(node);
    }
  }
  setAttribute(name, value) {
    this.attributes.set(name, String(value));
    if (name === "id") {
      this.id = String(value);
    }
  }
  getAttribute(name) {
    return this.attributes.has(name) ? this.attributes.get(name) : null;
  }
  removeAttribute(name) {
    this.attributes.delete(name);
  }
  addEventListener(name, fn) {
    if (!this.listeners.has(name)) {
      this.listeners.set(name, []);
    }
    this.listeners.get(name).push(fn);
  }
  dispatch(name, event = {}) {
    for (const fn of this.listeners.get(name) || []) {
      fn({ target: this, stopPropagation() {}, preventDefault() {}, ...event });
    }
  }
  click() {
    if (!this.disabled) {
      this.dispatch("click");
    }
  }
  focus() {
    this.focused = true;
    globalThis.document.activeElement = this;
  }
  scrollBy(opts) {
    this.scrolledBy.push(opts);
    this.scrollLeft = Math.max(0, this.scrollLeft + Number(opts?.left || 0));
  }
  contains(node) {
    return (
      node === this ||
      this.children.some((child) => child instanceof FakeNode && child.contains(node))
    );
  }
  querySelector(selector) {
    if (selector === '[data-drawer-sides="true"] button:not([disabled])') {
      const sideSection = this.querySelector('[data-drawer-sides="true"]');
      return sideSection?.querySelector("button:not([disabled])") || null;
    }
    return this.findAll((node) => matchesSelector(node, selector))[0] || null;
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
  collectText() {
    if (this.tagName === "#TEXT") {
      return this.textContent;
    }
    const parts = this.textContent ? [this.textContent] : [];
    for (const child of this.children) {
      if (child instanceof FakeNode) {
        const text = child.collectText();
        if (text) {
          parts.push(text);
        }
      }
    }
    return parts.join(" ");
  }
}

export async function withFakeDom(fn) {
  const prevDoc = globalThis.document;
  const listeners = new Map();
  const doc = {
    activeElement: null,
    head: new FakeNode("head"),
    body: new FakeNode("body"),
    documentElement: new FakeNode("html"),
    createElement: (tag) => new FakeNode(tag),
    createElementNS: (_ns, tag) => new FakeNode(tag),
    createTextNode: (text) => new FakeNode("#text", text),
    addEventListener(name, fn) {
      listeners.set(name, [...(listeners.get(name) || []), fn]);
    },
    dispatch(name, event = {}) {
      for (const fn of listeners.get(name) || []) {
        fn({ preventDefault() {}, stopPropagation() {}, ...event });
      }
    },
    querySelector: () => null,
    querySelectorAll: () => [],
    getElementById(id) {
      return doc.body.findAll((n) => n.id === id)[0] || null;
    },
  };
  globalThis.document = doc;
  try {
    return await fn(doc);
  } finally {
    globalThis.document = prevDoc;
  }
}

export function loadMod(rel) {
  return import(pathToFileURL(path.join(WWWROOT, "modules", rel)).href);
}
