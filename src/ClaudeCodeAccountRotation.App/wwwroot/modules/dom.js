import { extraUsageStatus } from "./domain.js";
import { limitStopGate } from "./roles.js";

const BROWSERS = ["", "chrome", "edge", "brave"];
const OTHER = "other";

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
  const row = el("label", "field");
  row.appendChild(el("span", null, text));
  row.appendChild(field);
  container.appendChild(row);
  return row;
}

export function actionButton(label, className, onClick) {
  const button = el("button", className, label);
  button.type = "button";
  button.addEventListener("click", onClick);
  return button;
}

export function indexOfProfile(profileCatalog, browser, directory) {
  for (let i = 0; i < profileCatalog.length; i += 1) {
    if (profileCatalog[i].browser === browser && profileCatalog[i].directory === directory) {
      return i;
    }
  }
  return -1;
}

export function profileCardLabel(profileCatalog, browser, directory) {
  const index = indexOfProfile(profileCatalog, browser, directory);
  return index >= 0 ? `${profileCatalog[index].name} (${directory})` : directory;
}

export function profileSelect(profileCatalog) {
  const select = el("select");
  const none = el("option", null, "No browser profile mapped");
  none.value = "";
  select.appendChild(none);
  const groups = {};
  profileCatalog.forEach((found, index) => {
    if (!groups[found.browser]) {
      groups[found.browser] = el("optgroup");
      groups[found.browser].label = found.browser;
      select.appendChild(groups[found.browser]);
    }
    const label = `${found.name}${found.email ? ` <${found.email}>` : ""} (${found.directory})`;
    const option = el("option", null, label);
    option.value = String(index);
    groups[found.browser].appendChild(option);
  });
  const other = el("option", null, "Another profile (type the directory)");
  other.value = OTHER;
  select.appendChild(other);
  return select;
}

export function accountFields(container, entry, profileCatalog) {
  const values = entry || {};
  const catalog = profileCatalog || [];
  const alias = el("input");
  alias.type = "text";
  alias.className = "alias";
  alias.placeholder = "Short display name, e.g. weekly";
  alias.value = values.alias || "";
  labeled(container, "Display name", alias);

  const browser = el("select");
  for (const name of BROWSERS) {
    const option = el("option", null, name === "" ? "No browser mapped" : name);
    option.value = name;
    browser.appendChild(option);
  }
  browser.value = values.browser || "";
  labeled(container, "Browser", browser);

  const profile = profileSelect(catalog);
  labeled(container, "Browser profile", profile);

  const typed = el("input");
  typed.type = "text";
  typed.placeholder = "e.g. Profile 3";
  const typedRow = labeled(container, "Profile directory", typed);

  const mapped = values.browserProfileDirectory
    ? indexOfProfile(catalog, values.browser || "", values.browserProfileDirectory)
    : -1;
  if (mapped >= 0) {
    profile.value = String(mapped);
  } else if (values.browserProfileDirectory) {
    profile.value = OTHER;
    typed.value = values.browserProfileDirectory;
  }

  let handPicked = false;
  function sync() {
    typedRow.hidden = profile.value !== OTHER;
  }
  profile.addEventListener("change", () => {
    handPicked = true;
    const found =
      profile.value !== "" && profile.value !== OTHER ? catalog[Number(profile.value)] : null;
    if (found) {
      browser.value = found.browser;
    }
    sync();
  });
  sync();

  return {
    read() {
      const found =
        profile.value !== "" && profile.value !== OTHER ? catalog[Number(profile.value)] : null;
      return {
        alias: alias.value.trim() || null,
        browser: browser.value || null,
        browserProfileDirectory: found
          ? found.directory
          : profile.value === OTHER
            ? typed.value.trim() || null
            : null,
      };
    },
    autoMatch(address) {
      if (handPicked) {
        return;
      }
      const wanted = (address || "").trim().toLowerCase();
      const index = wanted ? catalog.findIndex((item) => item.email === wanted) : -1;
      profile.value = index < 0 ? "" : String(index);
      if (index >= 0) {
        browser.value = catalog[index].browser;
      }
      sync();
    },
    reset() {
      handPicked = false;
      sync();
    },
  };
}

export function costQuestions(form, account) {
  const box = el("div", "cost-gate");
  box.appendChild(el("span", "cost-gate-title", "Billing safety check (API key)"));
  const autoBox = el("input");
  autoBox.type = "checkbox";
  autoBox.checked = true;
  labeled(box, "Auto-reload is off in Console Billing", autoBox);
  const confirmedOn = account?.roster?.costSettingsConfirmedOn;
  if (confirmedOn) {
    box.appendChild(el("p", "cost-gate-meta", `Last confirmed off on ${confirmedOn}`));
  }
  const extra = extraUsageStatus(account);
  let extraBox = null;
  if (extra.state === "off") {
    box.appendChild(el("p", "cost-gate-status ok", extra.text));
  } else if (extra.state === "on") {
    box.appendChild(el("p", "cost-gate-status crit", extra.text));
  } else {
    extraBox = el("input");
    extraBox.type = "checkbox";
    extraBox.checked = false;
    labeled(box, extra.text, extraBox);
  }
  form.appendChild(box);
  return {
    container: box,
    blocked: extra.state === "on",
    read() {
      return {
        autoReload: autoBox.checked ? "off" : "on",
        extraUsage:
          extra.state === "on"
            ? "on"
            : extra.state === "off"
              ? "off"
              : extraBox.checked
                ? "off"
                : "",
      };
    },
  };
}

export function checkLimitStops(options) {
  const { sources, accounts, host, anchor, onProceed } = options;
  const existing = host.querySelector(".limit-stops");
  if (existing) {
    existing.remove();
  }
  const ask = (notice) =>
    new Promise((resolve) => {
      const box = el("div", "limit-stops");
      for (const line of notice) {
        box.appendChild(el("p", `say ${line.kind}`, line.text));
      }
      const close = (answer) => {
        box.remove();
        resolve(answer);
      };
      const actions = el("div", "form-actions");
      actions.appendChild(actionButton("Move anyway", "btn primary sm", () => close(true)));
      actions.appendChild(actionButton("Cancel", "btn quiet sm", () => close(false)));
      box.appendChild(actions);
      host.insertBefore(box, anchor || null);
      if (box.scrollIntoView) {
        box.scrollIntoView({ block: "nearest" });
      }
    });
  return limitStopGate(sources, accounts, ask).then((proceed) => {
    if (proceed) {
      onProceed();
    }
  });
}
