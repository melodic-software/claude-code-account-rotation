const SVG_NS = "http://www.w3.org/2000/svg";

const PATHS = {
  flame: [
    "M8.5 1.8c.4 1.9-.6 3.1-1.6 4.1-1.1 1.1-2.1 2.2-2.1 4.1a3.9 3.9 0 0 0 7.8 0c0-2.4-1.7-4.5-2.8-5.7-.1 1-.6 1.7-1.3 2.1",
  ],
  layers: ["M8 2.2 2 5.4 8 8.6l6-3.2L8 2.2Z", "M2 8.2 8 11.4l6-3.2", "M2 11l6 3.2 6-3.2"],
  server: [
    "M2.5 3h11a1 1 0 0 1 1 1v2.5a1 1 0 0 1-1 1h-11a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1Z",
    "M2.5 8.5h11a1 1 0 0 1 1 1V12a1 1 0 0 1-1 1h-11a1 1 0 0 1-1-1V9.5a1 1 0 0 1 1-1Z",
    "M4.5 5.25h.01",
    "M4.5 10.75h.01",
  ],
  users: [
    "M10.5 13.5v-1a2.5 2.5 0 0 0-2.5-2.5H4.5A2.5 2.5 0 0 0 2 12.5v1",
    "M6.25 7.5a2.25 2.25 0 1 0 0-4.5 2.25 2.25 0 0 0 0 4.5Z",
    "M14 13.5v-1a2.5 2.5 0 0 0-1.9-2.42",
    "M10.3 3.1a2.25 2.25 0 0 1 0 4.3",
  ],
  refresh: ["M13.5 8a5.5 5.5 0 1 1-1.35-3.6", "M13.5 2.8v2.7h-2.7"],
  plus: ["M8 3.2v9.6", "M3.2 8h9.6"],
  power: ["M8 2.5v5", "M4.5 4.4a5.5 5.5 0 1 0 7 0"],
  filter: ["M2.2 3.2h11.6L9.4 8.4v3.9l-2.8 1.2V8.4L2.2 3.2Z"],
  search: ["M7.2 12a4.8 4.8 0 1 0 0-9.6 4.8 4.8 0 0 0 0 9.6Z", "M13.8 13.8l-3.1-3.1"],
  sun: [
    "M8 10.7a2.7 2.7 0 1 0 0-5.4 2.7 2.7 0 0 0 0 5.4Z",
    "M8 1.8v1.4",
    "M8 12.8v1.4",
    "M1.8 8h1.4",
    "M12.8 8h1.4",
    "M3.6 3.6l1 1",
    "M11.4 11.4l1 1",
    "M12.4 3.6l-1 1",
    "M4.6 11.4l-1 1",
  ],
  moon: ["M13.2 9.8A5.5 5.5 0 0 1 6.2 2.8a5.5 5.5 0 1 0 7 7Z"],
  monitor: [
    "M2.5 3h11a1 1 0 0 1 1 1v6.5a1 1 0 0 1-1 1h-11a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1Z",
    "M5.5 13.5h5",
    "M8 11.5v2",
  ],
  sidebar: [
    "M2.5 2.5h11a1 1 0 0 1 1 1v9a1 1 0 0 1-1 1h-11a1 1 0 0 1-1-1v-9a1 1 0 0 1 1-1Z",
    "M6 2.5v11",
  ],
  topbar: [
    "M2.5 2.5h11a1 1 0 0 1 1 1v9a1 1 0 0 1-1 1h-11a1 1 0 0 1-1-1v-9a1 1 0 0 1 1-1Z",
    "M1.5 6h13",
  ],
  chevronRight: ["M6 3.5 10.5 8 6 12.5"],
  chevronLeft: ["M10 3.5 5.5 8 10 12.5"],
  chevronDown: ["M3.5 6 8 10.5 12.5 6"],
  check: ["M3.2 8.4 6.5 11.6 12.8 4.6"],
  alertTriangle: ["M8 2.4 1.9 13h12.2L8 2.4Z", "M8 6.4v3", "M8 11.3h.01"],
  alertCircle: ["M8 14A6 6 0 1 0 8 2a6 6 0 0 0 0 12Z", "M8 5.2v3.3", "M8 10.8h.01"],
  clock: ["M8 14A6 6 0 1 0 8 2a6 6 0 0 0 0 12Z", "M8 4.8V8l2.2 1.4"],
  key: [
    "M10.2 2.5a3.3 3.3 0 0 0-2.9 4.9L2.5 12.2v1.3h2v-1.5H6v-1.5h1.5l1.1-1.1a3.3 3.3 0 1 0 1.6-6.9Z",
    "M10.8 5.2h.01",
  ],
  shield: ["M8 2 3 4v4c0 3.2 2.1 5.3 5 6 2.9-.7 5-2.8 5-6V4L8 2Z"],
  externalLink: [
    "M9.5 2.5h4v4",
    "M7 9l6.5-6.5",
    "M12 8.5v4a1 1 0 0 1-1 1H3.5a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1h4",
  ],
  trash: [
    "M2.8 4.2h10.4",
    "M5.8 4.2V2.8a.8.8 0 0 1 .8-.8h2.8a.8.8 0 0 1 .8.8v1.4",
    "M4.2 4.2l.7 9a1 1 0 0 0 1 .8h4.2a1 1 0 0 0 1-.8l.7-9",
  ],
  edit: ["M11.2 2.6a1.4 1.4 0 0 1 2 2L5.6 12.2l-3 .8.8-3 7.8-7.4Z"],
  x: ["M4 4l8 8", "M12 4l-8 8"],
  info: ["M8 14A6 6 0 1 0 8 2a6 6 0 0 0 0 12Z", "M8 7.2v3.6", "M8 5.1h.01"],
  pause: ["M5.2 3.2v9.6", "M10.8 3.2v9.6"],
  play: ["M4.5 3.2 12.5 8l-8 4.8V3.2Z"],
  terminal: [
    "M2.5 3h11a1 1 0 0 1 1 1v8a1 1 0 0 1-1 1h-11a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1Z",
    "M4.5 6.2 6.8 8 4.5 9.8",
    "M8.2 9.8h3",
  ],
  sparkles: [
    "M8 2l1.2 3.6L12.8 6.8 9.2 8 8 11.6 6.8 8 3.2 6.8l3.6-1.2L8 2Z",
    "M12.5 10.5l.6 1.6 1.6.6-1.6.6-.6 1.6-.6-1.6-1.6-.6 1.6-.6.6-1.6Z",
  ],
  sliders: ["M2.5 4.5h11", "M2.5 8h11", "M2.5 11.5h11", "M5.5 3v3", "M10.5 6.5v3", "M6.5 10v3"],
  history: ["M2.5 8a5.5 5.5 0 1 0 1.4-3.7", "M2.5 2.8v2.6h2.6", "M8 5.2V8l2 1.2"],
};

export const ICON_NAMES = Object.freeze(Object.keys(PATHS));

export function icon(name, options = {}) {
  const paths = PATHS[name] || PATHS.info;
  const svg = document.createElementNS(SVG_NS, "svg");
  const size = options.size || 16;
  svg.setAttribute("width", String(size));
  svg.setAttribute("height", String(size));
  svg.setAttribute("viewBox", "0 0 16 16");
  svg.setAttribute("fill", "none");
  svg.setAttribute("stroke", "currentColor");
  svg.setAttribute("stroke-width", "1.5");
  svg.setAttribute("stroke-linecap", "round");
  svg.setAttribute("stroke-linejoin", "round");
  svg.setAttribute("class", options.className ? `icon ${options.className}` : "icon");
  if (options.label) {
    svg.setAttribute("role", "img");
    svg.setAttribute("aria-label", options.label);
  } else {
    svg.setAttribute("aria-hidden", "true");
  }
  if (options.title) {
    const titleNode = document.createElementNS(SVG_NS, "title");
    titleNode.textContent = options.title;
    svg.appendChild(titleNode);
  }
  for (const d of paths) {
    const path = document.createElementNS(SVG_NS, "path");
    path.setAttribute("d", d);
    svg.appendChild(path);
  }
  return svg;
}
