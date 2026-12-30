import { spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { pathToFileURL } from "node:url";

const APP = "claude-code-account-rotation";
const MAX_WAIT_MS = 180_000;
// Why: fs.watch reports nothing on a Windows drive in WSL: https://github.com/microsoft/WSL/issues/4739
const WSL_FALLBACK_POLL_MS = 250;

export function isWslHost(platform = process.platform, env = process.env) {
  if (platform !== "linux") {
    return false;
  }
  if (env.WSL_DISTRO_NAME) {
    return true;
  }
  try {
    return fs
      .readdirSync("/proc/sys/fs/binfmt_misc")
      .some((entry) => entry.startsWith("WSLInterop"));
  } catch {
    return false;
  }
}

function isFile(filePath) {
  try {
    return fs.statSync(filePath).isFile();
  } catch {
    return false;
  }
}

function resolveParentsUp(filePath, depth, pathApi) {
  if (typeof filePath !== "string" || !pathApi.isAbsolute(filePath)) {
    return null;
  }
  let current = filePath;
  for (let i = 0; i < depth; i += 1) {
    const parent = pathApi.dirname(current);
    if (parent === current) {
      return null;
    }
    current = parent;
  }
  return current;
}

const LEADER_PATHS = [
  ["leaderInstanceFile", 4],
  ["mailbox", 3],
];

function windowsTarget({ winHome, localAppData, usePollFallback, pathApi }) {
  return {
    exe: pathApi.join(winHome, ".local", "bin", `${APP}.exe`),
    marker: pathApi.join(localAppData, APP, "upgrade-in-progress"),
    usePollFallback,
  };
}

function blankOutsideStrings(text, pattern) {
  return text.replace(
    new RegExp(`("(?:\\\\.|[^"\\\\])*")|${pattern.source}`, "gu"),
    (_, string) => string ?? " ",
  );
}

// Why: the application accepts comments and trailing commas in this file, and JSON.parse accepts neither.
function parseConfig(raw) {
  const uncommented = blankOutsideStrings(raw, /\/\/[^\r\n]*|\/\*[\s\S]*?\*\//u);
  const cfg = JSON.parse(blankOutsideStrings(uncommented, /,(?=\s*[\]}])/u));
  if (cfg === null || typeof cfg !== "object" || Array.isArray(cfg)) {
    throw new TypeError("config root must be an object");
  }
  return cfg;
}

function resolveLeaderHome(cfg, key, depth, pathApi) {
  const value = cfg[key];
  if (value === undefined || value === null || value === "") {
    return null;
  }
  if (typeof value !== "string" || !pathApi.isAbsolute(value)) {
    throw new TypeError(`${key} must be an absolute path`);
  }
  return resolveParentsUp(value, depth, pathApi);
}

function resolveLeaderTarget(cfg, pathApi) {
  if (typeof cfg.role !== "string" || cfg.role.trim().toLowerCase() !== "follower") {
    return null;
  }
  for (const [key, depth] of LEADER_PATHS) {
    const winHome = resolveLeaderHome(cfg, key, depth, pathApi);
    if (!winHome) {
      continue;
    }
    const target = windowsTarget({
      winHome,
      localAppData: pathApi.join(winHome, "AppData", "Local"),
      usePollFallback: true,
      pathApi,
    });
    // Why: an installer takes the old program away before it puts the new one in place.
    if (isFile(target.exe) || isFreshMarker(target.marker, MAX_WAIT_MS)) {
      return target;
    }
  }
  return null;
}

function readFileOrNull(filePath) {
  try {
    return fs.readFileSync(filePath, "utf8");
  } catch {
    return null;
  }
}

export function resolveLaunchTarget({
  platform = process.platform,
  env = process.env,
  homeDir = env.HOME || os.homedir(),
  isWsl = isWslHost(platform, env),
  warn = (message) => {
    process.stderr.write(`${message}\n`);
  },
} = {}) {
  const pathApi = platform === "win32" ? path.win32 : path.posix;

  if (platform === "win32") {
    const winHome = env.USERPROFILE || homeDir;
    const localAppData = env.LOCALAPPDATA || pathApi.join(winHome, "AppData", "Local");
    return windowsTarget({
      winHome,
      localAppData,
      usePollFallback: false,
      pathApi,
    });
  }

  const localTarget = {
    exe: pathApi.join(homeDir, ".local", "bin", APP),
    marker: null,
    usePollFallback: false,
  };
  if (!isWsl) {
    return localTarget;
  }

  const xdgData = env.XDG_DATA_HOME || pathApi.join(homeDir, ".local", "share");
  const raw = readFileOrNull(pathApi.join(xdgData, APP, "config.json"));
  if (raw === null) {
    return localTarget;
  }
  try {
    return resolveLeaderTarget(parseConfig(raw), pathApi) ?? localTarget;
  } catch {
    warn("leader-bridge: invalid config.json, using local binary");
    return localTarget;
  }
}

function readMarkerAgeMs(markerPath) {
  try {
    const stat = fs.statSync(markerPath);
    return Math.max(0, Date.now() - stat.mtimeMs);
  } catch {
    return null;
  }
}

function isFreshMarker(markerPath, maxWaitMs) {
  const age = readMarkerAgeMs(markerPath);
  return age !== null && age < maxWaitMs;
}

function watchFolder(folder, onChange) {
  try {
    const watcher = fs.watch(folder, { persistent: true }, () => {
      onChange();
    });
    watcher.on("error", () => {
      onChange();
    });
    return watcher;
  } catch {
    return null;
  }
}

/** @returns {Promise<void>} */
export function waitForUpgradeClear(
  markerPath,
  { maxWaitMs = MAX_WAIT_MS, usePollFallback = false } = {},
) {
  if (!markerPath || maxWaitMs <= 0) {
    return Promise.resolve();
  }
  const initialAge = readMarkerAgeMs(markerPath);
  if (initialAge === null || initialAge >= maxWaitMs) {
    return Promise.resolve();
  }

  const remainingMs = Math.max(0, maxWaitMs - initialAge);

  return new Promise((resolve) => {
    let settled = false;
    /** @type {fs.FSWatcher | null} */
    let watcher = null;
    /** @type {NodeJS.Timeout | undefined} */
    let pollTimer;
    /** @type {NodeJS.Timeout | undefined} */
    let deadlineTimer;

    const finish = () => {
      if (settled) {
        return;
      }
      settled = true;
      watcher?.close();
      clearInterval(pollTimer);
      clearTimeout(deadlineTimer);
      resolve();
    };

    const check = () => {
      if (!isFreshMarker(markerPath, maxWaitMs)) {
        finish();
      }
    };

    deadlineTimer = setTimeout(finish, remainingMs);
    watcher = watchFolder(path.dirname(markerPath), check);
    if (usePollFallback || !watcher) {
      pollTimer = setInterval(check, WSL_FALLBACK_POLL_MS);
    }

    // Why: the marker can go away between the first read and the start of the watcher.
    check();
  });
}

async function main() {
  const target = resolveLaunchTarget();
  await waitForUpgradeClear(target.marker, {
    usePollFallback: target.usePollFallback,
  });

  const child = spawn(target.exe, process.argv.slice(2), {
    stdio: "inherit",
    windowsHide: true,
  });

  const forwardSignal = (signal) => {
    if (!child.killed) {
      child.kill(signal);
    }
  };
  process.on("SIGINT", forwardSignal);
  process.on("SIGTERM", forwardSignal);

  child.on("error", (err) => {
    process.stderr.write(`leader-bridge: failed to launch ${target.exe}: ${err.message}\n`);
    process.exit(1);
  });

  child.on("exit", (code, signal) => {
    process.off("SIGINT", forwardSignal);
    process.off("SIGTERM", forwardSignal);
    if (signal) {
      process.kill(process.pid, signal);
      return;
    }
    process.exit(code ?? 1);
  });
}

const isEntrypoint =
  Boolean(process.argv[1]) && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href;

if (isEntrypoint) {
  await main();
}
