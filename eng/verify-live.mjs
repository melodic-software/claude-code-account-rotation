#!/usr/bin/env node

import fs from "node:fs";
import http from "node:http";
import { pathToFileURL } from "node:url";

const DEFAULT_URL = "http://127.0.0.1:48299";
const DEFAULT_MAX_LATENCY_MS = 2000;
const DEFAULT_TIMEOUT_MS = 10000;
const DEFAULT_HTTP_PORT = 80;
const HTTP_OK = 200;
const HTTP_BAD_REQUEST = 400;
const HTTP_UNAUTHORIZED = 401;
const VALID_ROLES = new Set(["auto", "leader", "follower"]);

export const USAGE = [
  "Usage: node eng/verify-live.mjs [options]",
  "",
  "Options:",
  "  --url <baseUrl>             Base loopback URL (default: instance.url line 1 or http://127.0.0.1:48299)",
  "  --instance-file <path>      Path to instance.url (line 1: URL, line 2: Bearer token)",
  "  --token-env <envVar>        Environment variable holding the Bearer token",
  "  --role <auto|leader|follower> Expected instance role (default: auto)",
  "  --max-latency-ms <ms>       Max allowed per-request latency (default: 2000)",
  "  --timeout-ms <ms>           Per-request timeout in ms (default: 10000)",
  "  --json                      Print structured JSON report",
  "  -h, --help                  Show this help text",
].join("\n");

function errorMessage(error) {
  return error instanceof Error ? error.message : String(error);
}

function isJsonObject(value) {
  return Boolean(value) && typeof value === "object" && !Array.isArray(value);
}

function parsePositiveNumber(raw, flagName) {
  const num = Number(raw);
  if (!Number.isFinite(num) || num <= 0) {
    throw new Error(`${flagName} must be a positive number, got ${JSON.stringify(raw)}`);
  }
  return num;
}

export function normalizeBaseUrl(rawUrl) {
  let parsed;
  try {
    parsed = new URL(String(rawUrl));
  } catch {
    throw new Error(`Invalid URL: ${JSON.stringify(rawUrl)}`);
  }
  if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
    throw new Error(`URL must use http or https, got ${parsed.protocol}`);
  }
  return parsed.origin;
}

export function parseInstanceFile(contents) {
  const lines = String(contents ?? "")
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter((line) => line.length > 0);
  if (lines.length < 2) {
    throw new Error(
      "instance.url must contain the listen URL on line 1 and the Bearer token on line 2",
    );
  }
  return {
    url: normalizeBaseUrl(lines[0]),
    token: lines[1],
  };
}

const VALUE_FLAG_HANDLERS = {
  "--url": (value) => {
    if (!value) {
      throw new Error("--url requires a value");
    }
    return ["explicitUrl", normalizeBaseUrl(value)];
  },
  "--instance-file": (value) => {
    if (!value) {
      throw new Error("--instance-file requires a path");
    }
    return ["instanceFile", value];
  },
  "--token-env": (value) => {
    if (!value) {
      throw new Error("--token-env requires a variable name");
    }
    return ["tokenEnv", value];
  },
  "--role": (value) => {
    if (!VALID_ROLES.has(value)) {
      throw new Error(`--role must be one of auto, leader, follower, got ${JSON.stringify(value)}`);
    }
    return ["role", value];
  },
  "--max-latency-ms": (value) => {
    if (value === undefined) {
      throw new Error("--max-latency-ms requires a number");
    }
    return ["maxLatencyMs", parsePositiveNumber(value, "--max-latency-ms")];
  },
  "--timeout-ms": (value) => {
    if (value === undefined) {
      throw new Error("--timeout-ms requires a number");
    }
    return ["timeoutMs", parsePositiveNumber(value, "--timeout-ms")];
  },
};

function collectVerifyFlags(args) {
  const given = new Map();
  for (let i = 0; i < args.length; i += 1) {
    const token = args[i];
    if (token === "-h" || token === "--help") {
      given.set("help", true);
      continue;
    }
    if (token === "--json") {
      given.set("json", true);
      continue;
    }
    const handler = Object.hasOwn(VALUE_FLAG_HANDLERS, token) ? VALUE_FLAG_HANDLERS[token] : null;
    if (!handler) {
      throw new Error(`Unknown option: ${token}`);
    }
    i += 1;
    const [key, val] = handler(args[i]);
    given.set(key, val);
  }
  return given;
}

export function parseVerifyArgs(argv, env = process.env) {
  const given = collectVerifyFlags(Array.isArray(argv) ? argv : []);
  const tokenEnv = given.get("tokenEnv") ?? null;
  const tokenFromEnv = tokenEnv ? String(env?.[tokenEnv] ?? "").trim() : null;
  if (tokenEnv && !tokenFromEnv) {
    throw new Error(`Environment variable ${tokenEnv} is empty or unset`);
  }

  return {
    explicitUrl: null,
    instanceFile: null,
    role: "auto",
    maxLatencyMs: DEFAULT_MAX_LATENCY_MS,
    timeoutMs: DEFAULT_TIMEOUT_MS,
    json: false,
    help: false,
    ...Object.fromEntries(given),
    tokenEnv,
    tokenFromEnv,
  };
}

function readHeader(headers, name) {
  if (!headers) {
    return null;
  }
  if (typeof headers.get === "function") {
    return headers.get(name);
  }
  const target = name.toLowerCase();
  for (const [k, v] of Object.entries(headers)) {
    if (k.toLowerCase() === target) {
      return Array.isArray(v) ? v.join(", ") : String(v);
    }
  }
  return null;
}

export function validateSecurityHeaders(headers) {
  const csp = readHeader(headers, "content-security-policy");
  if (!csp) {
    return "Missing Content-Security-Policy header";
  }
  const requiredDirectives = [
    "default-src 'self'",
    "script-src 'self'",
    "style-src 'self'",
    "connect-src 'self'",
  ];
  for (const directive of requiredDirectives) {
    if (!csp.includes(directive)) {
      return `Content-Security-Policy missing ${directive}`;
    }
  }
  if (csp.includes("unsafe-inline") || csp.includes("unsafe-eval")) {
    return "Content-Security-Policy must not permit unsafe-inline or unsafe-eval";
  }
  const nosniff = readHeader(headers, "x-content-type-options");
  if (nosniff !== "nosniff") {
    return `Expected X-Content-Type-Options: nosniff, got ${JSON.stringify(nosniff)}`;
  }
  return null;
}

export function validateHealthPayload({ status, headers, text, latencyMs, maxLatencyMs }) {
  if (status !== HTTP_OK) {
    return `Expected /healthz status 200, got ${status}`;
  }
  const headerErr = validateSecurityHeaders(headers);
  if (headerErr) {
    return headerErr;
  }
  const cacheControl = readHeader(headers, "cache-control") ?? "";
  if (!cacheControl.toLowerCase().includes("no-store")) {
    return `Expected Cache-Control containing no-store, got ${JSON.stringify(cacheControl)}`;
  }
  if (String(text ?? "").trim() !== "Healthy") {
    return `Expected /healthz body 'Healthy', got ${JSON.stringify(text)}`;
  }
  if (typeof latencyMs === "number" && latencyMs > maxLatencyMs) {
    return `Health check latency ${latencyMs}ms exceeded ${maxLatencyMs}ms`;
  }
  return null;
}

export function validateDashboardShell({ status, headers, html, requireEmptyToken = true }) {
  if (status !== HTTP_OK) {
    return `Expected / status 200, got ${status}`;
  }
  const headerErr = validateSecurityHeaders(headers);
  if (headerErr) {
    return headerErr;
  }
  const contentType = readHeader(headers, "content-type") ?? "";
  if (!contentType.toLowerCase().includes("text/html")) {
    return `Expected text/html content-type, got ${JSON.stringify(contentType)}`;
  }
  const body = String(html ?? "");
  if (!body.includes('<script src="/app.js"></script>')) {
    return "Dashboard HTML missing /app.js script tag";
  }
  const metaMatch = /<meta\s+name="ccar-instance-token"\s+content="([^"]*)"/i.exec(body);
  if (!metaMatch) {
    return "Dashboard HTML missing ccar-instance-token meta tag";
  }
  if (requireEmptyToken && metaMatch[1] !== "") {
    return "Unauthenticated GET / must render an empty ccar-instance-token meta tag";
  }
  return null;
}

export function validateStaticAsset({ status, headers, body, expectedMimeSubstring, label }) {
  if (status !== HTTP_OK) {
    return `Expected ${label} status 200, got ${status}`;
  }
  const headerErr = validateSecurityHeaders(headers);
  if (headerErr) {
    return headerErr;
  }
  const contentType = readHeader(headers, "content-type") ?? "";
  if (!contentType.toLowerCase().includes(expectedMimeSubstring)) {
    return `Expected ${label} content-type containing ${expectedMimeSubstring}, got ${JSON.stringify(contentType)}`;
  }
  if (!String(body ?? "").trim()) {
    return `${label} response body is empty`;
  }
  return null;
}

export function validateUnauthRejection({ status, json }) {
  if (status !== HTTP_UNAUTHORIZED) {
    return `Expected unauthenticated /api/dashboard status 401, got ${status}`;
  }
  if (json?.error !== "unauthorized") {
    return `Expected unauthorized error body, got ${JSON.stringify(json)}`;
  }
  return null;
}

export function validateHostGuard({ status, json }) {
  if (status !== HTTP_BAD_REQUEST) {
    return `Expected non-loopback Host guard status 400, got ${status}`;
  }
  if (json !== null && (typeof json?.error !== "string" || json.error.length === 0)) {
    return `Expected non-empty JSON error from Host guard when returning JSON, got ${JSON.stringify(json)}`;
  }
  return null;
}

function validateFollowerDashboard(payload) {
  if (typeof payload.side !== "string" || payload.side.length === 0) {
    return "Follower dashboard missing non-empty side";
  }
  if (typeof payload.liveLoginDead !== "boolean") {
    return "Follower dashboard liveLoginDead must be boolean";
  }
  return null;
}

function validateLeaderDashboard(payload) {
  for (const field of ["accounts", "warnings", "alerts", "alertThresholds"]) {
    if (!Array.isArray(payload[field])) {
      return `Leader dashboard missing array field ${field}`;
    }
  }
  if (typeof payload.capturedAt !== "string" || payload.capturedAt.length === 0) {
    return "Leader dashboard missing capturedAt timestamp";
  }
  if (!payload.refresh || typeof payload.refresh !== "object") {
    return "Leader dashboard missing refresh object";
  }
  if (
    !payload.laneCatalog ||
    typeof payload.laneCatalog !== "object" ||
    !Array.isArray(payload.laneCatalog.roles)
  ) {
    return "Leader dashboard missing laneCatalog.roles array";
  }
  return null;
}

export function validateDashboardPayload(payload, expectedRole = "auto") {
  if (!isJsonObject(payload)) {
    return { error: "Dashboard payload must be a JSON object", detectedRole: null };
  }
  const detectedRole =
    payload.role === "follower" ? "follower" : Array.isArray(payload.accounts) ? "leader" : null;
  if (!detectedRole) {
    return {
      error: "Dashboard payload matches neither leader nor follower schema",
      detectedRole: null,
    };
  }
  if (expectedRole !== "auto" && detectedRole !== expectedRole) {
    return {
      error: `Expected role ${expectedRole}, but dashboard responded with ${detectedRole}`,
      detectedRole,
    };
  }
  const error =
    detectedRole === "follower"
      ? validateFollowerDashboard(payload)
      : validateLeaderDashboard(payload);
  return { error, detectedRole };
}

export function validateSidesPayload(payload) {
  if (!Array.isArray(payload)) {
    return "/api/sides must return an array";
  }
  for (const entry of payload) {
    if (!entry || typeof entry !== "object") {
      return "/api/sides entries must be objects";
    }
    if (
      typeof entry.side !== "string" ||
      typeof entry.online !== "boolean" ||
      typeof entry.canStart !== "boolean"
    ) {
      return `Invalid side entry: ${JSON.stringify(entry)}`;
    }
  }
  return null;
}

export function validateLaneCatalogPayload(payload) {
  if (!isJsonObject(payload)) {
    return "/api/lane-catalog must return an object";
  }
  if (typeof payload.configured !== "boolean" || !Array.isArray(payload.roles)) {
    return "Invalid /api/lane-catalog payload";
  }
  return null;
}

export function validateBrowserProfilesPayload(payload) {
  if (!Array.isArray(payload)) {
    return "/api/browser-profiles must return an array";
  }
  return null;
}

export function validateRemoteControlPayload(payload) {
  if (!isJsonObject(payload)) {
    return "/api/remote-control must return an object";
  }
  if (!("task" in payload) || !("running" in payload)) {
    return "/api/remote-control missing task or running field";
  }
  return null;
}

export function validateImportStatusPayload(payload) {
  if (!isJsonObject(payload)) {
    return "/api/import-status must return an object";
  }
  if (typeof payload.imported !== "boolean" || typeof payload.detail !== "string") {
    return "Invalid /api/import-status payload";
  }
  return null;
}

export function buildInvalidHostRequestOptions(baseUrl, timeoutMs = DEFAULT_TIMEOUT_MS) {
  const parsed = new URL(baseUrl);
  const rawHost = parsed.hostname;
  const hostname =
    rawHost.startsWith("[") && rawHost.endsWith("]") ? rawHost.slice(1, -1) : rawHost;
  return {
    hostname,
    port: Number(parsed.port || DEFAULT_HTTP_PORT),
    path: "/healthz",
    method: "GET",
    timeout: timeoutMs,
    headers: {
      Host: "untrusted.invalid",
      Connection: "close",
    },
  };
}

export function probeInvalidHost(baseUrl, timeoutMs = DEFAULT_TIMEOUT_MS) {
  const parsed = new URL(baseUrl);
  if (parsed.protocol !== "http:") {
    return Promise.resolve({ skipped: true, status: 0, json: null });
  }
  return new Promise((resolve, reject) => {
    const req = http.request(buildInvalidHostRequestOptions(baseUrl, timeoutMs), (res) => {
      const chunks = [];
      res.on("data", (chunk) => chunks.push(chunk));
      res.on("end", () => {
        const text = Buffer.concat(chunks).toString("utf8");
        resolve({ status: res.statusCode ?? 0, json: parseJsonSafe(text).value, text });
      });
    });
    req.on("timeout", () => {
      req.destroy(new Error(`Host guard probe timed out after ${timeoutMs}ms`));
    });
    req.on("error", reject);
    req.end();
  });
}

async function runCheck(name, fn) {
  try {
    const outcome = await fn();
    if (outcome?.skipped) {
      return {
        name,
        ok: true,
        skipped: true,
        detail: outcome.detail ?? "skipped",
      };
    }
    return {
      name,
      ok: !outcome.error,
      latencyMs: outcome.latencyMs ?? null,
      detail: outcome.error ?? outcome.detail ?? "ok",
    };
  } catch (error) {
    return {
      name,
      ok: false,
      latencyMs: null,
      detail: errorMessage(error),
    };
  }
}

async function timedFetch(fetchImpl, url, options, timeoutMs) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  const started = performance.now();
  try {
    const response = await fetchImpl(url, {
      ...options,
      signal: controller.signal,
    });
    const text = await response.text();
    const latencyMs = Math.round(performance.now() - started);
    return {
      status: response.status,
      headers: response.headers,
      text,
      latencyMs,
    };
  } finally {
    clearTimeout(timer ?? undefined);
  }
}

function parseJsonSafe(text) {
  try {
    return { value: JSON.parse(text), error: null };
  } catch (error) {
    return {
      value: null,
      error: errorMessage(error),
    };
  }
}

function runFetchCheck(connection, { name, route, options = {}, validate }) {
  const { baseUrl, fetchImpl, timeoutMs } = connection;
  return runCheck(name, async () => {
    const res = await timedFetch(fetchImpl, `${baseUrl}${route}`, options, timeoutMs);
    return { latencyMs: res.latencyMs, error: validate(res) };
  });
}

function runUnauthRejectionCheck(connection, name, route) {
  return runFetchCheck(connection, {
    name,
    route,
    validate: ({ status, text }) =>
      validateUnauthRejection({ status, json: parseJsonSafe(text).value }),
  });
}

function runAuthenticatedJsonCheck(connection, name, route, validator) {
  const { authHeaders, maxLatencyMs } = connection;
  return runFetchCheck(connection, {
    name,
    route,
    options: { headers: authHeaders },
    validate: ({ status, latencyMs, text }) => {
      if (status !== HTTP_OK) {
        return `Expected ${route} status 200, got ${status}`;
      }
      if (latencyMs > maxLatencyMs) {
        return `${route} latency ${latencyMs}ms exceeded ${maxLatencyMs}ms`;
      }
      const parsed = parseJsonSafe(text);
      if (parsed.error) {
        return `${route} returned invalid JSON: ${parsed.error}`;
      }
      return validator(parsed.value);
    },
  });
}

export async function verifyLiveInstance({
  explicitUrl = null,
  instanceFile = null,
  token = null,
  role = "auto",
  maxLatencyMs = DEFAULT_MAX_LATENCY_MS,
  timeoutMs = DEFAULT_TIMEOUT_MS,
  fetchImpl = globalThis.fetch,
  readFileImpl = (filePath) => fs.readFileSync(filePath, "utf8"),
  hostProbeImpl = probeInvalidHost,
} = {}) {
  let baseUrl = explicitUrl;
  /** @type {string | null} */
  let resolvedToken = token;

  if (instanceFile) {
    const parsedFile = parseInstanceFile(readFileImpl(instanceFile));
    if (!baseUrl) {
      baseUrl = parsedFile.url;
    }
    if (!resolvedToken) {
      resolvedToken = parsedFile.token;
    }
  }

  baseUrl = normalizeBaseUrl(baseUrl ?? DEFAULT_URL);
  if (!resolvedToken) {
    throw new Error("A Bearer token is required (--instance-file or --token-env)");
  }

  const connection = {
    baseUrl,
    fetchImpl,
    timeoutMs,
    maxLatencyMs,
    authHeaders: { Authorization: `Bearer ${resolvedToken}` },
  };
  const checks = [];

  checks.push(
    await runFetchCheck(connection, {
      name: "healthz",
      route: "/healthz",
      validate: (res) => validateHealthPayload({ ...res, maxLatencyMs }),
    }),
  );

  checks.push(await runUnauthRejectionCheck(connection, "unauth-api-rejected", "/api/dashboard"));

  checks.push(
    await runCheck("non-loopback-host-rejected", async () => {
      const started = performance.now();
      const res = await hostProbeImpl(baseUrl, timeoutMs);
      const latencyMs = Math.round(performance.now() - started);
      if (res?.skipped) {
        return { skipped: true, detail: "non-http target" };
      }
      return {
        latencyMs,
        error: validateHostGuard({ status: res.status, json: res.json }),
      };
    }),
  );

  let detectedRole = role === "auto" ? null : role;
  checks.push(
    await runAuthenticatedJsonCheck(connection, "api-dashboard", "/api/dashboard", (payload) => {
      const validation = validateDashboardPayload(payload, role);
      detectedRole = validation.detectedRole ?? detectedRole;
      return validation.error;
    }),
  );

  if (detectedRole === "leader") {
    checks.push(
      await runFetchCheck(connection, {
        name: "html-shell",
        route: "/",
        validate: ({ status, headers, text }) =>
          validateDashboardShell({ status, headers, html: text }),
      }),
    );

    const staticAssets = [
      ["static-app-js", "/app.js", "javascript"],
      ["static-app-css", "/app.css", "css"],
    ];
    const staticAssetChecks = await Promise.all(
      staticAssets.map(([name, route, expectedMimeSubstring]) =>
        runFetchCheck(connection, {
          name,
          route,
          validate: ({ status, headers, text }) =>
            validateStaticAsset({
              status,
              headers,
              body: text,
              expectedMimeSubstring,
              label: route,
            }),
        }),
      ),
    );
    checks.push(...staticAssetChecks);

    const leaderChecks = [
      ["api-sides", "/api/sides", validateSidesPayload],
      ["api-lane-catalog", "/api/lane-catalog", validateLaneCatalogPayload],
      ["api-browser-profiles", "/api/browser-profiles", validateBrowserProfilesPayload],
      ["api-remote-control", "/api/remote-control", validateRemoteControlPayload],
    ];
    const leaderCheckResults = await Promise.all(
      leaderChecks.map(([name, route, validator]) =>
        runAuthenticatedJsonCheck(connection, name, route, validator),
      ),
    );
    checks.push(...leaderCheckResults);
  } else if (detectedRole === "follower") {
    checks.push(await runUnauthRejectionCheck(connection, "unauth-root-rejected", "/"));

    checks.push(
      await runAuthenticatedJsonCheck(
        connection,
        "api-import-status",
        "/api/import-status",
        validateImportStatusPayload,
      ),
    );
  }

  const passedCount = checks.filter((c) => c.ok).length;
  const failedCount = checks.length - passedCount;
  return {
    ok: failedCount === 0,
    baseUrl,
    role: detectedRole,
    maxLatencyMs,
    checks,
    passedCount,
    failedCount,
  };
}

export function formatVerifySummary(result, { json = false } = {}) {
  if (json) {
    return JSON.stringify(result, null, 2);
  }
  const lines = [
    `Live verify ${result.ok ? "PASSED" : "FAILED"} (${result.passedCount}/${result.checks.length} checks, role=${result.role ?? "unknown"}, target=${result.baseUrl})`,
  ];
  for (const check of result.checks) {
    const mark = check.ok ? "PASS" : "FAIL";
    const timing =
      check.latencyMs === null || check.latencyMs === undefined ? "" : ` (${check.latencyMs}ms)`;
    lines.push(`  [${mark}] ${check.name}${timing}: ${check.detail}`);
  }
  return lines.join("\n");
}

async function main() {
  let options;
  try {
    options = parseVerifyArgs(process.argv.slice(2), process.env);
  } catch (error) {
    process.stderr.write(`verify-live: ${errorMessage(error)}\n`);
    process.stderr.write(`${USAGE}\n`);
    process.exitCode = 2;
    return;
  }

  if (options.help) {
    process.stdout.write(`${USAGE}\n`);
    return;
  }

  let result;
  try {
    result = await verifyLiveInstance({
      explicitUrl: options.explicitUrl,
      instanceFile: options.instanceFile,
      token: options.tokenFromEnv,
      role: options.role,
      maxLatencyMs: options.maxLatencyMs,
      timeoutMs: options.timeoutMs,
    });
  } catch (error) {
    process.stderr.write(`verify-live: ${errorMessage(error)}\n`);
    process.exitCode = 2;
    return;
  }

  process.stdout.write(`${formatVerifySummary(result, { json: options.json })}\n`);
  if (!result.ok) {
    process.exitCode = 1;
  }
}

const isEntrypoint = process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href;
if (isEntrypoint) {
  await main();
}
