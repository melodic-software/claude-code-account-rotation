export const MS_PER_SECOND = 1000;
export const SECONDS_PER_MINUTE = 60;
export const SECONDS_PER_HOUR = 3600;
export const HOURS_PER_DAY = 24;
const DAYS_PER_WEEK = 7;
export const PERCENT_MAX = 100;
export const BYTES_PER_KB = 1024;

const STALE_MINUTES = 30;
const STALE_AGING_RATIO = 0.5;
const STALE_CRITICAL_MULTIPLIER = 2;
const TWO_DAYS_HOURS = 48;
const SHORT_SIDE_UPPER_MAX = 3;
const STEM_PREVIEW_END = 3;
const SHORT_LABEL_UPPER_MAX = 4;
const SHORT_LABEL_PREVIEW_END = 4;
const TIER_CRIT_PERCENT = 90;
const TIER_HIGH_PERCENT = 75;
const TIER_WARN_PERCENT = 50;
const ISO_MINUTE_PREFIX_LEN = 16;
const WEEK_ELAPSED_MAX = 98;

const STALE_SECONDS = STALE_MINUTES * SECONDS_PER_MINUTE;
export const LOGIN_WARN_SECONDS = DAYS_PER_WEEK * HOURS_PER_DAY * SECONDS_PER_HOUR;
const WEEK_MS = DAYS_PER_WEEK * HOURS_PER_DAY * SECONDS_PER_HOUR * MS_PER_SECOND;
const HERE = "This machine";

const OLD_CREDENTIAL_AREAS = {
  quarantine: "quarantined",
  superseded: "superseded family",
  "recovery-stale": "stale recovery file",
};
const STALE_RECOVERY_WARNING =
  "may be the only remaining copy of this login; delete only if you have signed in to it since";

export function normalizeKey(value) {
  return String(value || "")
    .trim()
    .toLowerCase();
}

const listFormatter =
  typeof Intl !== "undefined" && typeof Intl.ListFormat === "function"
    ? new Intl.ListFormat("en", { style: "long", type: "conjunction" })
    : null;

const pluralRules =
  typeof Intl !== "undefined" && typeof Intl.PluralRules === "function"
    ? new Intl.PluralRules("en")
    : null;

const localTimeFormatter =
  typeof Intl !== "undefined" && typeof Intl.DateTimeFormat === "function"
    ? new Intl.DateTimeFormat(undefined, {
        hour: "2-digit",
        minute: "2-digit",
        second: "2-digit",
        hour12: false,
      })
    : null;

const utcMonthDayFormatter =
  typeof Intl !== "undefined" && typeof Intl.DateTimeFormat === "function"
    ? new Intl.DateTimeFormat("en", { month: "short", day: "numeric", timeZone: "UTC" })
    : null;

export function joinNames(names) {
  const list = Array.isArray(names) ? names.filter(Boolean).map(String) : [];
  if (list.length <= 1) {
    return list[0] || "";
  }
  if (listFormatter) {
    return listFormatter.format(list);
  }
  return list.length === 2
    ? `${list[0]} and ${list[1]}`
    : `${list.slice(0, -1).join(", ")}, and ${list[list.length - 1]}`;
}

export function formatLocalTime(instant) {
  if (!instant) {
    return "";
  }
  const date = instant instanceof Date ? instant : new Date(instant);
  if (Number.isNaN(date.getTime())) {
    return "";
  }
  return localTimeFormatter
    ? localTimeFormatter.format(date)
    : date.toLocaleTimeString([], {
        hour: "2-digit",
        minute: "2-digit",
        second: "2-digit",
        hour12: false,
      });
}

export function isAccountWindow(limit) {
  return limit.kind === "session" || limit.kind === "weekly_all";
}

export function localPart(email) {
  const at = email.indexOf("@");
  return at > 0 ? email.slice(0, at) : email;
}

export function displayName(account) {
  const alias = account.roster?.alias;
  return alias || localPart(account.email);
}

export function uniqueName(account, accounts) {
  const name = displayName(account);
  const shared = accounts.some(
    (other) =>
      other.email !== account.email && displayName(other).toLowerCase() === name.toLowerCase(),
  );
  return shared ? account.email : name;
}

export function renameLabel(account, accounts) {
  return `Rename ${uniqueName(account, accounts)}`;
}

export function sideLabel(name) {
  if (!name) {
    return HERE;
  }
  return name.length <= SHORT_SIDE_UPPER_MAX
    ? name.toUpperCase()
    : name.charAt(0).toUpperCase() + name.slice(1);
}

const SHORT_SIDE_LABELS = {
  windows: "Win",
  win: "Win",
  wsl: "WSL",
  macos: "Mac",
  mac: "Mac",
  darwin: "Mac",
  linux: "Linux",
  local: "Local",
};

const SIDE_PREFIX_PATTERN = /^(?:wsl|linux)-(.+)$/i;

export function shortSideLabel(name) {
  const clean = String(name || "").trim();
  if (!clean) {
    return "Local";
  }
  const known = SHORT_SIDE_LABELS[clean.toLowerCase()];
  if (known) {
    return known;
  }
  const prefixed = SIDE_PREFIX_PATTERN.exec(clean);
  if (prefixed) {
    const stem = prefixed[1].trim();
    if (stem) {
      const stemKnown = SHORT_SIDE_LABELS[stem.toLowerCase()];
      if (stemKnown) {
        return stemKnown;
      }
      return stem.charAt(0).toUpperCase() + stem.slice(1, STEM_PREVIEW_END).toLowerCase();
    }
  }
  if (clean.length <= SHORT_LABEL_UPPER_MAX) {
    return clean.toUpperCase();
  }
  return clean.charAt(0).toUpperCase() + clean.slice(1, SHORT_LABEL_PREVIEW_END);
}

export function percentText(percent) {
  return `${Math.round(percent)}%`;
}

export function tier(percent) {
  if (percent >= TIER_CRIT_PERCENT) {
    return "crit";
  }
  if (percent >= TIER_HIGH_PERCENT) {
    return "high";
  }
  if (percent >= TIER_WARN_PERCENT) {
    return "warn";
  }
  return "ok";
}

export function meterTone(limit) {
  if (limit.notApplicable) {
    return "muted";
  }
  if (!limit.known || limit.windowReset || limit.percent === null) {
    return "";
  }
  return tier(limit.percent);
}

export function barWidth(limit) {
  if (!limit.known || limit.windowReset || limit.percent === null) {
    return 0;
  }
  return Math.max(0, Math.min(PERCENT_MAX, limit.percent));
}

export function elapsedWeekPercent(resetsAt, at) {
  if (!resetsAt) {
    return null;
  }
  const resetMs = Date.parse(resetsAt);
  if (Number.isNaN(resetMs)) {
    return null;
  }
  const remainingMs = resetMs - at;
  if (remainingMs <= 0 || remainingMs > WEEK_MS) {
    return null;
  }
  const elapsed = ((WEEK_MS - remainingMs) / WEEK_MS) * PERCENT_MAX;
  return Math.max(2, Math.min(WEEK_ELAPSED_MAX, Math.round(elapsed)));
}

export function reading(limit) {
  if (limit.notApplicable) {
    return "n/a";
  }
  if (!limit.known) {
    return "unknown";
  }
  if (limit.windowReset) {
    return "window reset since last read";
  }
  return limit.percent === null ? "unknown" : percentText(limit.percent);
}

export function secondsUntil(instant, from) {
  return Math.max(0, Math.round((new Date(instant).getTime() - from) / MS_PER_SECOND));
}

export function span(seconds) {
  if (seconds < SECONDS_PER_MINUTE) {
    return `${seconds} s`;
  }
  const minutes = Math.round(seconds / SECONDS_PER_MINUTE);
  if (minutes < SECONDS_PER_MINUTE) {
    return `${minutes} min`;
  }
  const hours = Math.floor(minutes / SECONDS_PER_MINUTE);
  return hours < TWO_DAYS_HOURS
    ? `${hours} h ${minutes % SECONDS_PER_MINUTE} min`
    : `${Math.round(hours / HOURS_PER_DAY)} d`;
}

export function unbroken(text) {
  return text
    .replace(/(\d) (s|min|h|d)\b/g, "$1\u00a0$2")
    .replace(/(\u00a0[hd]) (?=\d)/g, "$1\u00a0");
}

export function relative(instant, from) {
  return `in ${span(secondsUntil(instant, from))}`;
}

export function countdown(seconds) {
  const minutes = Math.round(seconds / 60);
  if (minutes < 24 * 60) {
    return span(seconds);
  }
  const hours = Math.floor(minutes / SECONDS_PER_MINUTE);
  const days = Math.floor(hours / HOURS_PER_DAY);
  if (days >= DAYS_PER_WEEK || hours % HOURS_PER_DAY === 0) {
    return `${days} d`;
  }
  return `${days} d ${hours % HOURS_PER_DAY} h`;
}

export function resetIn(instant, from) {
  return `in ${countdown(secondsUntil(instant, from))}`;
}

export function resetLine(limit, at) {
  return limit.resetsAt && !limit.windowReset ? `resets ${resetIn(limit.resetsAt, at)}` : null;
}

export function resetTitle(instant, locale, zone) {
  return new Date(instant).toLocaleString(locale, {
    weekday: "short",
    month: "short",
    day: "numeric",
    hour: "numeric",
    minute: "2-digit",
    timeZone: zone,
  });
}

function shortStamp(instant, locale, zone) {
  return instant.toLocaleString(locale, {
    month: "short",
    day: "numeric",
    hour: "numeric",
    minute: "2-digit",
    timeZone: zone,
  });
}

export function localStamps(text, locale, zone) {
  return String(text).replace(
    /\b(\d{4}-\d{2}-\d{2})[ T](\d{2}:\d{2}(?::\d{2})?(?:\.\d+)?)Z\b/g,
    (stamp, day, time) => {
      const instant = new Date(`${day}T${time}Z`);
      if (Number.isNaN(instant.getTime())) {
        return stamp;
      }
      return shortStamp(instant, locale, zone);
    },
  );
}

export function ago(instant, from) {
  return `${span(Math.max(0, Math.round((from - new Date(instant).getTime()) / MS_PER_SECOND)))} ago`;
}

export function staleThresholdSeconds(staleThresholdMinutes) {
  const mins = Number(staleThresholdMinutes);
  if (Number.isFinite(mins) && mins > 0) {
    return Math.round(mins * SECONDS_PER_MINUTE);
  }
  return STALE_SECONDS;
}

export function staleTier(ageSeconds, staleThresholdMinutes) {
  if (ageSeconds === null || ageSeconds === undefined) {
    return "fresh";
  }
  const age = Math.max(0, Number(ageSeconds) || 0);
  const limit = staleThresholdSeconds(staleThresholdMinutes);
  if (age > limit * STALE_CRITICAL_MULTIPLIER) {
    return "critical";
  }
  if (age > limit) {
    return "stale";
  }
  if (age > limit * STALE_AGING_RATIO) {
    return "aging";
  }
  return "fresh";
}

export function stale(capturedAt, from, staleThresholdMinutes) {
  return (
    (from - new Date(capturedAt).getTime()) / MS_PER_SECOND >
    staleThresholdSeconds(staleThresholdMinutes)
  );
}

export function asOfParts(capturedAt, source, from, staleThresholdMinutes) {
  const taken = new Date(capturedAt);
  const sameDay = taken.toDateString() === new Date(from).toDateString();
  /** @type {Intl.DateTimeFormatOptions} */
  const time = { hour: "numeric", minute: "2-digit" };
  const stamp = sameDay
    ? taken.toLocaleTimeString([], time)
    : taken.toLocaleString([], { month: "short", day: "numeric", ...time });
  const staleSuffix = stale(capturedAt, from, staleThresholdMinutes) ? "; may be out of date" : "";
  return {
    prefix: `as of ${stamp}, `,
    ageText: ago(capturedAt, from),
    suffix: ` via ${source}${staleSuffix}`,
  };
}

export function asOf(capturedAt, source, from, staleThresholdMinutes) {
  const parts = asOfParts(capturedAt, source, from, staleThresholdMinutes);
  return `${parts.prefix}${parts.ageText}${parts.suffix}`;
}

export function compactResetSpan(seconds) {
  const safe = Math.max(0, Math.round(Number(seconds) || 0));
  const minutes = Math.round(safe / SECONDS_PER_MINUTE);
  if (minutes < SECONDS_PER_MINUTE) {
    return `${Math.max(1, minutes)}m`;
  }
  const hours = Math.floor(minutes / SECONDS_PER_MINUTE);
  if (hours < TWO_DAYS_HOURS) {
    return `${hours}h`;
  }
  const days = Math.floor(hours / HOURS_PER_DAY);
  const remHours = hours % HOURS_PER_DAY;
  if (days >= DAYS_PER_WEEK || remHours === 0) {
    return `${days}d`;
  }
  return `${days}d ${remHours}h`;
}

export function roleWhere(role) {
  return role.repository || `org ${role.organization}`;
}

export function capitalizeBrowser(name) {
  const clean = String(name || "").trim();
  if (!clean) {
    return "";
  }
  return clean.charAt(0).toUpperCase() + clean.slice(1).toLowerCase();
}

export function pluralize(count, singular, plural) {
  const isOne = pluralRules ? pluralRules.select(count) === "one" : count === 1;
  return `${count} ${isOne ? singular : plural || `${singular}s`}`;
}

export function browserLine(browser, profile) {
  return browser + (profile ? ` / ${profile}` : "");
}

function historyNames(entry) {
  const role = entry.role || {};
  return {
    secretName: role.tokenSecret || role.prefix || "legacy (review lanes)",
    where: roleWhere(role),
    moved: `${entry.previous || "no account"} \u2192 ${entry.account || "no account"}`,
  };
}

export function historyEntryParts(entry, locale, zone) {
  const instant = new Date(entry.at);
  const stamp = Number.isNaN(instant.getTime())
    ? String(entry.at || "")
    : shortStamp(instant, locale, zone);
  return {
    stamp,
    ...historyNames(entry),
    half: entry.half || "",
    via: entry.via || "",
  };
}

export function historyLines(entries) {
  return (entries || [])
    .slice()
    .reverse()
    .map((entry) => {
      const { secretName, where, moved } = historyNames(entry);
      return `${String(entry.at).slice(0, ISO_MINUTE_PREFIX_LEN).replace("T", " ")} UTC \u00b7 ${secretName} in ${where} ${entry.half}: ${moved} (${entry.via})`;
    });
}

export function historyReadLines(read) {
  if (!read.ok) {
    return [`Could not read the history${read.status ? ` (HTTP ${read.status})` : ""}`];
  }
  const lines = historyLines(read.entries);
  return lines.length ? lines : ["No role changes in the last 30 days."];
}

function oldCredentialSize(bytes) {
  return bytes < BYTES_PER_KB ? `${bytes} B` : `${Math.round(bytes / BYTES_PER_KB)} KB`;
}

function oldCredentialWarning(entry) {
  return entry.area === "recovery-stale" ? `: ${STALE_RECOVERY_WARNING}` : "";
}

export function oldCredentialLine(entry) {
  const area = OLD_CREDENTIAL_AREAS[entry.area] || entry.area;
  const facts = `${span(entry.ageSeconds)} old \u00b7 ${oldCredentialSize(entry.sizeBytes)}`;
  return `${entry.path} \u00b7 ${area} \u00b7 ${facts}${oldCredentialWarning(entry)}`;
}

export function oldCredentialQuestion(entries) {
  const lines = entries.map((entry) => `${entry.path}${oldCredentialWarning(entry)}`);
  return `Delete ${pluralize(entries.length, "old credential file")}? This cannot be undone.\n\n${lines.join("\n")}`;
}

export function cellReading(limit) {
  if (!limit || limit.notApplicable) {
    return { text: "\u2013", title: "not on this plan", muted: true };
  }
  if (!limit.known || limit.percent === null) {
    return { text: "\u2013", title: "unknown", muted: true };
  }
  if (limit.windowReset) {
    return { text: "reset", title: "window reset since last read", muted: true };
  }
  return { text: percentText(limit.percent), title: null, muted: false };
}

function shortIsoDay(isoDay) {
  const parsed = new Date(`${String(isoDay)}T00:00:00Z`);
  if (!Number.isNaN(parsed.getTime()) && utcMonthDayFormatter) {
    return utcMonthDayFormatter.format(parsed);
  }
  return isoDay;
}

export function compactNotice(text) {
  if (!text) {
    return "";
  }
  const login = /^(?:logged in [^·]+· )?(login (?:expired|expires [^·]+))$/i.exec(text);
  if (login) {
    return login[1];
  }
  const ciFuture = /^When the CI token expires on (\d{4}-\d{2}-\d{2})/.exec(text);
  if (ciFuture) {
    return `CI expires ${shortIsoDay(ciFuture[1])}`;
  }
  const ciPast = /^The CI token expired on (\d{4}-\d{2}-\d{2})/.exec(text);
  if (ciPast) {
    return `CI expired ${shortIsoDay(ciPast[1])}`;
  }
  const staleMatch = /^as of [^,]+, (.+?) ago via .+; may be out of date$/i.exec(text);
  if (staleMatch) {
    return `Read ${staleMatch[1]} ago \u00b7 stale`;
  }
  return text;
}

export function toSnakeCode(raw) {
  const clean = String(raw || "").trim();
  if (!clean) {
    return "unknown";
  }
  return clean
    .replace(/([a-z0-9])([A-Z])/g, "$1_$2")
    .replace(/([A-Z]+)([A-Z][a-z])/g, "$1_$2")
    .replace(/[^a-z0-9]+/gi, "_")
    .replace(/^_+|_+$/g, "")
    .toLowerCase();
}

const DIAGNOSTIC_DICTIONARY = Object.freeze({
  session_will_refresh: {
    label: "Idle session refresh needed",
    tone: "warn",
    hint: "Access token expired on an idle live side. Refresh usage via the holding machine's CLI or run a prompt in that session.",
  },
  held_elsewhere: {
    label: "Held on another machine",
    tone: "warn",
    hint: "This account's token family is active on another machine. Refresh via that peer or wait for the next mesh sync.",
  },
  login_dead: {
    label: "Sign-in expired",
    tone: "crit",
    hint: "The refresh token was rejected by Anthropic. Sign in again to restore switching and usage reads.",
  },
  login_presumed_dead: {
    label: "Sign-in likely expired",
    tone: "crit",
    hint: "Repeated refresh failures paused automatic reads for this login. Sign in again to restore it.",
  },
  rate_limited: {
    label: "Rate limited",
    tone: "warn",
    hint: "Anthropic returned 429 Too Many Requests. Automatic reads resume once the Retry-After window clears.",
  },
  token_refresh_failed: {
    label: "Token refresh failed",
    tone: "crit",
    hint: "Could not refresh the OAuth access token. Try refreshing again or sign in to this account.",
  },
  read_failed: {
    label: "Usage read failed",
    tone: "warn",
    hint: "The last usage read did not complete. Retry refreshing in a moment.",
  },
  stranded: {
    label: "Recovery needed",
    tone: "crit",
    hint: "Credentials need attention before this account can switch cleanly. Open the inspector or sign in again.",
  },
  lost: {
    label: "Credentials missing",
    tone: "crit",
    hint: "Stored credentials could not be found on disk. Sign in again to re-park this account.",
  },
  budget_refused: {
    label: "Refresh budget reached",
    tone: "warn",
    hint: "This account reached its 5-minute read limit. Wait briefly before refreshing again.",
  },
  needs_login: {
    label: "Needs sign-in",
    tone: "warn",
    hint: "No local OAuth sign-in is stored for this account yet. Sign in to enable usage reads and switching.",
  },
  paused: {
    label: "Paused",
    tone: "muted",
    hint: "Excluded from rotation and automatic usage reads while paused.",
  },
  cli_logged_out: {
    label: "CLI signed out",
    tone: "crit",
    hint: "The Claude CLI logged out of this account on an active side. Sign in again to restore it.",
  },
  foreign_family: {
    label: "Superseded token family",
    tone: "warn",
    hint: "A side holds an older token family that was superseded elsewhere. Quarantine it on release or switch.",
  },
});

const PASCAL_CODE_PATTERN = /^[A-Z][a-z]+(?:[A-Z][a-z0-9]*)+$/;

export function isRawEnumCode(text) {
  const clean = String(text || "").trim();
  return Boolean(clean) && PASCAL_CODE_PATTERN.test(clean);
}

function sentenceCaseFromSnake(snake) {
  const words = snake.replace(/_/g, " ").trim();
  if (!words) {
    return "Needs attention";
  }
  return words.charAt(0).toUpperCase() + words.slice(1);
}

export function formatDiagnostic(code, fallbackMessage) {
  const snake = toSnakeCode(code);
  const entry = Object.hasOwn(DIAGNOSTIC_DICTIONARY, snake) ? DIAGNOSTIC_DICTIONARY[snake] : null;
  if (entry) {
    const cleanFallback =
      fallbackMessage && !isRawEnumCode(fallbackMessage) ? String(fallbackMessage).trim() : "";
    return {
      code: snake,
      label: entry.label,
      tone: entry.tone,
      hint: cleanFallback || entry.hint,
    };
  }
  const cleanMsg = String(fallbackMessage || "").trim();
  if (cleanMsg && !isRawEnumCode(cleanMsg)) {
    const label = cleanMsg.charAt(0).toUpperCase() + cleanMsg.slice(1);
    return {
      code: snake || "unknown",
      label,
      tone: "warn",
      hint: label,
    };
  }
  const derived = sentenceCaseFromSnake(snake);
  return {
    code: snake || "unknown",
    label: derived,
    tone: "warn",
    hint: derived,
  };
}

export function formatStaleAge(ageSeconds) {
  const secs = Math.max(0, Math.round(Number(ageSeconds) || 0));
  const mins = Math.round(secs / 60);
  if (mins < 60) {
    return `${mins}m stale`;
  }
  const hours = Math.floor(mins / SECONDS_PER_MINUTE);
  if (hours < TWO_DAYS_HOURS) {
    return `${hours}h stale`;
  }
  return `${Math.round(hours / HOURS_PER_DAY)}d stale`;
}

export function peerMachineId(peer) {
  return String(peer?.machineId || peer?.machine || "").trim();
}

export function sameEmail(left, right) {
  if (!left || !right) {
    return false;
  }
  return normalizeKey(left) === normalizeKey(right);
}

export function paginateItems(items, page, pageSize) {
  const list = items || [];
  const totalItems = list.length;
  if (pageSize === "all" || !Number.isFinite(Number(pageSize))) {
    return {
      page: 1,
      totalPages: 1,
      pageSize: "all",
      totalItems,
      start: totalItems ? 1 : 0,
      end: totalItems,
      slice: list.slice(),
    };
  }
  const size = Math.max(1, Number(pageSize));
  const totalPages = Math.max(1, Math.ceil(totalItems / size));
  const safePage = Math.max(1, Math.min(totalPages, Number(page) || 1));
  const offset = (safePage - 1) * size;
  const slice = list.slice(offset, offset + size);
  return {
    page: safePage,
    totalPages,
    pageSize: size,
    totalItems,
    start: slice.length ? offset + 1 : 0,
    end: offset + slice.length,
    slice,
  };
}
