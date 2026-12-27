export function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) {
    node.className = className;
  }
  if (text !== undefined) {
    node.textContent = text;
  }
  return node;
}

export function wrappableEmail(address) {
  const node = el("span");
  String(address)
    .split(/(?<=[@.])/)
    .forEach((part, index) => {
      if (index) {
        node.appendChild(el("wbr"));
      }
      node.appendChild(document.createTextNode(part));
    });
  return node;
}

export function labeled(container, text, field) {
  if (field?.type === "checkbox") {
    const row = el("label", "check-row");
    row.appendChild(field);
    row.appendChild(el("span", null, text));
    container.appendChild(row);
    return row;
  }
  const row = el("label", "field");
  row.appendChild(el("span", null, text));
  row.appendChild(field);
  container.appendChild(row);
  return row;
}

export function appendTextWithCode(parent, text, phrases) {
  const list = (phrases || []).filter(Boolean);
  if (!list.length) {
    parent.appendChild(document.createTextNode(text));
    return;
  }
  const escaped = list.map((item) => item.replace(/[.*+?^${}()|[\]\\]/g, "\\$&"));
  const pattern = new RegExp(`(${escaped.join("|")})`, "g");
  const parts = String(text).split(pattern);
  for (const part of parts) {
    if (!part) {
      continue;
    }
    if (list.includes(part)) {
      parent.appendChild(el("code", null, part));
    } else {
      parent.appendChild(document.createTextNode(part));
    }
  }
}

export function restoreFocus(opener) {
  if (!opener || typeof opener.focus !== "function") {
    return;
  }
  try {
    opener.focus({ preventScroll: true });
  } catch {
    opener.focus();
  }
}

export function actionButton(label, className, onClick) {
  const button = el("button", className, label);
  button.type = "button";
  button.addEventListener("click", onClick);
  return button;
}
