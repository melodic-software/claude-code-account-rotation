const { test } = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");
const { execFileSync } = require("node:child_process");

const VALID_HEADERS = new Headers({
  "content-security-policy":
    "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'",
  "x-content-type-options": "nosniff",
  "cache-control": "no-store",
});

function loadVerifyLive() {
  return import("../../eng/verify-live.mjs");
}

function makeLeaderDashboard() {
  return {
    liveAccount: {
      email: "alpha@example.com",
      hasCredentials: true,
      fingerprint: "abc",
    },
    accounts: [{ email: "alpha@example.com" }],
    banner: null,
    setup: null,
    warnings: [],
    capturedAt: "2026-12-11T15:00:00Z",
    refresh: { inFlight: false },
    alerts: [],
    alertsComputedAt: null,
    alertThresholds: [80, 90],
    tokenOnlyRolePrefixes: [],
    laneCatalog: {
      configured: true,
      source: null,
      readAt: null,
      error: null,
      organization: "melodic-software",
      roles: [],
    },
  };
}

function makeFollowerDashboard() {
  return {
    role: "follower",
    side: "wsl",
    liveAccount: "alpha@example.com",
    liveFingerprint: "fp-1",
    importJournalStep: null,
    version: "1.0.0",
    liveAccountBlock: null,
    tee: null,
    loginExpiresAt: null,
    liveLoginDead: false,
  };
}

function makeResponse(status, body, extraHeaders = {}) {
  const headers = new Headers({
    "content-security-policy":
      "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'",
    "x-content-type-options": "nosniff",
    ...extraHeaders,
  });
  const serialized = typeof body === "string" ? body : JSON.stringify(body);
  return {
    status,
    headers,
    async text() {
      return serialized;
    },
  };
}

test("parseVerifyArgs accepts defaults and overrides and rejects invalid inputs", async () => {
  const mod = await loadVerifyLive();

  const parsed = mod.parseVerifyArgs(
    [
      "--url",
      "http://127.0.0.1:48211/ignored-path",
      "--instance-file",
      "/tmp/instance.url",
      "--token-env",
      "MY_TOKEN",
      "--role",
      "leader",
      "--max-latency-ms",
      "1500",
      "--timeout-ms",
      "5000",
      "--json",
    ],
    { MY_TOKEN: "secret-token\n" },
  );

  assert.equal(parsed.explicitUrl, "http://127.0.0.1:48211");
  assert.equal(parsed.instanceFile, "/tmp/instance.url");
  assert.equal(parsed.tokenFromEnv, "secret-token");
  assert.equal(parsed.role, "leader");
  assert.equal(parsed.maxLatencyMs, 1500);
  assert.equal(parsed.timeoutMs, 5000);
  assert.equal(parsed.json, true);

  assert.throws(() => mod.parseVerifyArgs(["--role", "admin"]), /--role must be one of/);
  assert.throws(() => mod.parseVerifyArgs(["--max-latency-ms", "0"]), /positive number/);
  assert.throws(() => mod.parseVerifyArgs(["--token-env", "MISSING"], {}), /empty or unset/);
  assert.throws(() => mod.parseVerifyArgs(["--bogus"]), /Unknown option/);
});

test("parseInstanceFile parses URL and token across LF and CRLF files", async () => {
  const mod = await loadVerifyLive();

  const crlf = mod.parseInstanceFile("http://127.0.0.1:48299\r\nmy-token-value\r\n");
  assert.deepEqual(crlf, {
    url: "http://127.0.0.1:48299",
    token: "my-token-value",
  });

  assert.throws(
    () => mod.parseInstanceFile("http://127.0.0.1:48299\n"),
    /line 1 and the Bearer token on line 2/,
  );
  assert.throws(() => mod.parseInstanceFile("ftp://127.0.0.1:21\ntoken"), /must use http or https/);
});

test("validators catch security header, token leak, host guard, and schema defects", async () => {
  const mod = await loadVerifyLive();

  assert.equal(mod.validateSecurityHeaders(VALID_HEADERS), null);
  assert.match(
    mod.validateSecurityHeaders(
      new Headers({
        "content-security-policy":
          "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self'; connect-src 'self'",
        "x-content-type-options": "nosniff",
      }),
    ),
    /unsafe-inline/,
  );
  assert.match(
    mod.validateSecurityHeaders(
      new Headers({
        "content-security-policy":
          "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'",
      }),
    ),
    /nosniff/,
  );

  assert.match(
    mod.validateHealthPayload({
      status: 200,
      headers: VALID_HEADERS,
      text: "Degraded",
      latencyMs: 5,
      maxLatencyMs: 2000,
    }),
    /Healthy/,
  );
  assert.match(
    mod.validateHealthPayload({
      status: 200,
      headers: VALID_HEADERS,
      text: "Healthy",
      latencyMs: 2500,
      maxLatencyMs: 2000,
    }),
    /exceeded/,
  );

  const leakedHtml =
    '<html><head><meta name="ccar-instance-token" content="leaked"></head><body><script src="/app.js"></script></body></html>';
  assert.match(
    mod.validateDashboardShell({
      status: 200,
      headers: new Headers({
        ...Object.fromEntries(VALID_HEADERS),
        "content-type": "text/html; charset=utf-8",
      }),
      html: leakedHtml,
    }),
    /empty ccar-instance-token/,
  );

  assert.match(mod.validateUnauthRejection({ status: 200, json: {} }), /status 401/);
  assert.equal(mod.validateHostGuard({ status: 400, json: null }), null);
  assert.equal(mod.validateHostGuard({ status: 400, json: { error: "loopback only" } }), null);
  assert.match(mod.validateHostGuard({ status: 400, json: {} }), /non-empty JSON error/);
  assert.match(mod.validateHostGuard({ status: 200, json: {} }), /status 400/);
  assert.equal(mod.validateDashboardPayload(makeLeaderDashboard(), "auto").detectedRole, "leader");
  assert.equal(
    mod.validateDashboardPayload(makeFollowerDashboard(), "auto").detectedRole,
    "follower",
  );
  assert.match(
    mod.validateDashboardPayload(makeFollowerDashboard(), "leader").error,
    /Expected role leader/,
  );
});

test("verifyLiveInstance passes full leader contract and checks auth headers cleanly", async () => {
  const mod = await loadVerifyLive();
  const seenAuth = [];

  const fetchImpl = async (url, options = {}) => {
    const pathname = new URL(url).pathname;
    const auth = options.headers?.Authorization ?? null;
    seenAuth.push({ pathname, auth });

    if (pathname === "/healthz") {
      return makeResponse(200, "Healthy", {
        "cache-control": "no-store",
        "content-type": "text/plain",
      });
    }
    if (pathname === "/") {
      return makeResponse(
        200,
        '<!doctype html><html><meta name="ccar-instance-token" content=""><script src="/app.js"></script></html>',
        { "content-type": "text/html; charset=utf-8" },
      );
    }
    if (pathname === "/app.js") {
      return makeResponse(200, "console.log('ok');", {
        "content-type": "application/javascript",
      });
    }
    if (pathname === "/app.css") {
      return makeResponse(200, "body{}", { "content-type": "text/css" });
    }
    if (!auth) {
      return makeResponse(401, { error: "unauthorized" });
    }
    if (auth !== "Bearer leader-tok") {
      return makeResponse(401, { error: "unauthorized" });
    }
    if (pathname === "/api/dashboard") {
      return makeResponse(200, makeLeaderDashboard(), {
        "content-type": "application/json",
      });
    }
    if (pathname === "/api/sides") {
      return makeResponse(200, [
        {
          side: "wsl",
          online: false,
          liveAccount: null,
          detail: "stopped",
          canStart: true,
        },
      ]);
    }
    if (pathname === "/api/lane-catalog") {
      return makeResponse(200, { configured: true, roles: [] });
    }
    if (pathname === "/api/browser-profiles") {
      return makeResponse(200, []);
    }
    if (pathname === "/api/remote-control") {
      return makeResponse(200, {
        task: "ClaudeRemote",
        running: false,
        error: null,
      });
    }
    throw new Error(`Unexpected path: ${pathname}`);
  };

  const result = await mod.verifyLiveInstance({
    explicitUrl: "http://127.0.0.1:48211",
    token: "leader-tok",
    role: "leader",
    fetchImpl,
    hostProbeImpl: async () => ({
      status: 400,
      json: { error: "this page answers loopback requests only" },
    }),
  });

  assert.equal(result.ok, true, mod.formatVerifySummary(result));
  assert.equal(result.role, "leader");
  assert.equal(result.passedCount, 11);
  assert.equal(result.failedCount, 0);
  assert.ok(seenAuth.some((call) => call.pathname === "/api/dashboard" && call.auth === null));
  assert.ok(
    seenAuth.some(
      (call) => call.pathname === "/api/dashboard" && call.auth === "Bearer leader-tok",
    ),
  );
});

test("verifyLiveInstance reads instance.url file for follower mode and surfaces security regressions", async () => {
  const mod = await loadVerifyLive();

  const healthyFollowerFetch = async (url, options = {}) => {
    const pathname = new URL(url).pathname;
    const auth = options.headers?.Authorization ?? null;
    if (pathname === "/healthz") {
      return makeResponse(200, "Healthy", { "cache-control": "no-store" });
    }
    if (pathname === "/") {
      return makeResponse(401, { error: "unauthorized" });
    }
    if (!auth) {
      return makeResponse(401, { error: "unauthorized" });
    }
    if (pathname === "/api/dashboard") {
      return makeResponse(200, makeFollowerDashboard());
    }
    if (pathname === "/api/import-status") {
      return makeResponse(200, {
        imported: false,
        journalStep: null,
        detail: "idle",
      });
    }
    throw new Error(`Unexpected path: ${pathname}`);
  };

  const passResult = await mod.verifyLiveInstance({
    instanceFile: "/mock/instance.url",
    role: "follower",
    readFileImpl: () => "http://127.0.0.1:48299\nfollower-secret\n",
    fetchImpl: healthyFollowerFetch,
    hostProbeImpl: async () => ({ status: 400, json: null }),
  });
  assert.equal(passResult.ok, true, mod.formatVerifySummary(passResult));
  assert.equal(passResult.role, "follower");
  assert.equal(passResult.passedCount, 6);

  const leakyResult = await mod.verifyLiveInstance({
    explicitUrl: "http://127.0.0.1:48299",
    token: "follower-secret",
    fetchImpl: async (url) => {
      const pathname = new URL(url).pathname;
      if (pathname === "/api/dashboard") {
        return makeResponse(200, makeFollowerDashboard());
      }
      return healthyFollowerFetch(url, {
        headers: { Authorization: "Bearer follower-secret" },
      });
    },
    hostProbeImpl: async () => ({ status: 200, json: null }),
  });
  assert.equal(leakyResult.ok, false);
  assert.equal(leakyResult.failedCount, 2);
});

test("buildInvalidHostRequestOptions strips IPv6 brackets cleanly", async () => {
  const mod = await loadVerifyLive();
  const ipv6 = mod.buildInvalidHostRequestOptions("http://[::1]:48299", 5000);
  assert.equal(ipv6.hostname, "::1");
  assert.equal(ipv6.port, 48299);
  assert.equal(ipv6.headers.Host, "untrusted.invalid");

  const ipv4 = mod.buildInvalidHostRequestOptions("http://127.0.0.1:48211");
  assert.equal(ipv4.hostname, "127.0.0.1");
  assert.equal(ipv4.port, 48211);
});

test("verifyLiveInstance enforces maxLatencyMs on follower and leader read APIs", async () => {
  const mod = await loadVerifyLive();
  const delayedFetch = async (url, options = {}) => {
    const pathname = new URL(url).pathname;
    if (pathname === "/api/import-status") {
      await new Promise((resolve) => setTimeout(resolve, 40));
      return makeResponse(200, { imported: false, journalStep: null, detail: "idle" });
    }
    if (pathname === "/healthz") {
      return makeResponse(200, "Healthy", { "cache-control": "no-store" });
    }
    if (pathname === "/") {
      return makeResponse(401, { error: "unauthorized" });
    }
    if (!options.headers?.Authorization) {
      return makeResponse(401, { error: "unauthorized" });
    }
    return makeResponse(200, makeFollowerDashboard());
  };

  const result = await mod.verifyLiveInstance({
    explicitUrl: "http://127.0.0.1:48299",
    token: "follower-secret",
    maxLatencyMs: 15,
    fetchImpl: delayedFetch,
    hostProbeImpl: async () => ({ status: 400, json: null }),
  });
  assert.equal(result.ok, false);
  const slowCheck = result.checks.find((c) => c.name === "api-import-status");
  assert.equal(slowCheck?.ok, false);
  assert.match(slowCheck?.detail ?? "", /exceeded 15ms/);
});

test("verify-live CLI prints usage on --help", () => {
  const scriptPath = path.resolve(__dirname, "../../eng/verify-live.mjs");
  const out = execFileSync(process.execPath, [scriptPath, "--help"], {
    encoding: "utf8",
  });
  assert.match(out, /Usage: node eng\/verify-live\.mjs/);
});
