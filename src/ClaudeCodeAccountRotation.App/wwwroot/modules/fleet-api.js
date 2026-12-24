import { MACHINE_ID_PATTERN } from "./store.js";

const MIN_PINNED_PUBLIC_KEY_LENGTH = 16;

const FORBIDDEN_SECRET_KEYS = new Set([
  "signingpkcs8",
  "encryptionpkcs8",
  "privatekey",
  "refreshtoken",
  "accesstoken",
  "idtoken",
  "oauth",
  "credentials",
  "secret",
  "apikey",
  "adminkey",
  "citoken",
]);

function hasForbiddenSecretKey(value) {
  if (!value || typeof value !== "object") {
    return false;
  }
  if (Array.isArray(value)) {
    return value.some(hasForbiddenSecretKey);
  }
  for (const [key, nested] of Object.entries(value)) {
    const clean = key.replace(/[^a-z0-9]/gi, "").toLowerCase();
    if (FORBIDDEN_SECRET_KEYS.has(clean) || hasForbiddenSecretKey(nested)) {
      return true;
    }
  }
  return false;
}

function validateHttpsOrigin(rawUrl) {
  let parsed;
  try {
    parsed = new URL(rawUrl);
  } catch {
    return "Base URL must be a valid absolute HTTPS URL.";
  }
  if (parsed.protocol !== "https:") {
    return "Base URL must use https://.";
  }
  if (parsed.username || parsed.password) {
    return "Base URL must not include credentials.";
  }
  if ((parsed.pathname && parsed.pathname !== "/") || parsed.search || parsed.hash) {
    return "Base URL must not include a path prefix, query, or fragment.";
  }
  return null;
}

function parseRawBundleInput(input) {
  if (typeof input === "string") {
    const trimmed = input.trim();
    if (!trimmed) {
      return { ok: false, error: "Paste a pairing bundle JSON object first." };
    }
    try {
      const parsed = JSON.parse(trimmed);
      if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) {
        return { ok: false, error: "Pairing bundle must be a JSON object." };
      }
      return { ok: true, value: parsed };
    } catch {
      return { ok: false, error: "Pairing bundle is not valid JSON." };
    }
  }
  if (!input || typeof input !== "object" || Array.isArray(input)) {
    return { ok: false, error: "Pairing bundle must be a JSON object." };
  }
  return { ok: true, value: input };
}

export function parsePairingBundleText(input) {
  const parsed = parseRawBundleInput(input);
  if (!parsed.ok) {
    return parsed;
  }
  const obj = parsed.value;
  if (hasForbiddenSecretKey(obj)) {
    return {
      ok: false,
      error: "Pairing bundle must contain only public keys, never private keys or tokens.",
    };
  }
  const machine = typeof obj.machine === "string" ? obj.machine.trim() : "";
  if (!MACHINE_ID_PATTERN.test(machine)) {
    return { ok: false, error: "Pairing bundle is missing a valid machine ID." };
  }
  const baseUrl = typeof obj.baseUrl === "string" ? obj.baseUrl.trim() : "";
  const urlError = baseUrl ? validateHttpsOrigin(baseUrl) : "Pairing bundle is missing a base URL.";
  if (urlError) {
    return { ok: false, error: urlError };
  }
  const pinnedPublicKey = typeof obj.pinnedPublicKey === "string" ? obj.pinnedPublicKey.trim() : "";
  if (!pinnedPublicKey.startsWith("v1:") || pinnedPublicKey.length < MIN_PINNED_PUBLIC_KEY_LENGTH) {
    return {
      ok: false,
      error: "Missing pinned public key (expected v1:...).",
    };
  }
  const label = typeof obj.label === "string" && obj.label.trim() ? obj.label.trim() : machine;
  return {
    ok: true,
    bundle: {
      ...obj,
      machine,
      label,
      baseUrl,
      pinnedPublicKey,
    },
  };
}

export function fetchFleetConfig(api) {
  return api.send("/api/fleet/config", "GET");
}

export function patchFleetMachine(api, patch, onDone) {
  return api.mutate("/api/fleet/machine", "PATCH", patch, onDone, "fleet:machine");
}

export function pairRemotePeer(api, bundleInput, options, onDone) {
  const parsed = parsePairingBundleText(bundleInput);
  if (!parsed.ok) {
    const failed = { ok: false, status: 0, body: { error: parsed.error } };
    if (onDone) {
      onDone(failed);
    }
    return Promise.resolve(failed);
  }
  const scope = options?.scope || "fullOperator";
  const labelOverride = typeof options?.label === "string" ? options.label.trim() : "";
  const payload = {
    ...parsed.bundle,
    scope,
    ...(labelOverride ? { label: labelOverride } : {}),
  };
  return api.mutate(
    "/api/fleet/peers",
    "POST",
    payload,
    onDone,
    `fleet:pair:${parsed.bundle.machine}`,
  );
}

export function peerSwitchActionKey(machine, side, email) {
  return `switch:${machine}:${side}:${email}`;
}

export function peerPatchActionKey(machine) {
  return `fleet:peer-patch:${machine}`;
}

export function peerDeleteActionKey(machine) {
  return `fleet:peer-delete:${machine}`;
}

export function peerTestActionKey(machine) {
  return `fleet:peer-test:${machine}`;
}

export function patchRemotePeer(api, machine, patch, onDone) {
  return api.mutate(
    `/api/fleet/peers/${encodeURIComponent(machine)}`,
    "PATCH",
    patch,
    onDone,
    peerPatchActionKey(machine),
  );
}

export function deleteRemotePeer(api, machine, onDone) {
  return api.mutate(
    `/api/fleet/peers/${encodeURIComponent(machine)}`,
    "DELETE",
    null,
    onDone,
    peerDeleteActionKey(machine),
  );
}

export function syncAllPeers(api, onDone) {
  return api.mutate("/api/fleet/peers/sync", "POST", null, onDone, "fleet:sync-all");
}

export function testRemotePeer(api, machine) {
  const actionKey = peerTestActionKey(machine);
  const run = () =>
    api.send(`/api/fleet/peers/${encodeURIComponent(machine)}/test`, "POST", null, { actionKey });
  return typeof api?.runAction === "function" ? api.runAction(actionKey, run) : run();
}

export function switchRemotePeerSide(api, machine, side, email, onDone) {
  const path = `/api/machines/${encodeURIComponent(machine)}/sides/${encodeURIComponent(side)}/switch`;
  return api.mutate(path, "POST", { email }, onDone, peerSwitchActionKey(machine, side, email));
}

export function releaseRemotePeerSide(api, machine, side, onDone) {
  const path = `/api/machines/${encodeURIComponent(machine)}/sides/${encodeURIComponent(side)}/release`;
  return api.mutate(path, "POST", null, onDone, `release:${machine}:${side}`);
}
