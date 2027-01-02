const { test } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const { spawnSync } = require("node:child_process");

const SCRIPT = path.resolve(__dirname, "../acceptance/check-single-holder.sh");
const CREDENTIAL = ".credentials.json";
const POSIX_ONLY = process.platform === "win32" ? "needs POSIX executable stubs" : false;

const FIND_STUB = `#!/bin/sh
PATH="$REAL_PATH"
if [ -n "$FAIL_FIND_ON" ]; then
  case "$*" in
    *"$FAIL_FIND_ON"*) exit 1 ;;
  esac
fi
exec find "$@"
`;

function writeMadeUpCredential(file, family) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, JSON.stringify({ claudeAiOauth: { refreshToken: `made-up-${family}` } }));
}

function makeStore(t) {
  const base = fs.mkdtempSync(path.join(os.tmpdir(), "single holder-"));
  t.after(() => fs.rmSync(base, { recursive: true, force: true }));
  const store = {
    bin: path.join(base, "bin"),
    home: path.join(base, "home"),
    temp: path.join(base, "temp"),
    profiles: path.join(base, "profiles"),
    live: path.join(base, "live"),
    appData: path.join(base, "app data"),
  };
  for (const folder of Object.values(store)) {
    fs.mkdirSync(folder);
  }
  fs.writeFileSync(path.join(store.bin, "find"), FIND_STUB, { mode: 0o700 });
  writeMadeUpCredential(path.join(store.live, CREDENTIAL), "live");
  writeMadeUpCredential(path.join(store.profiles, "parked account", CREDENTIAL), "parked");
  return store;
}

function sweep(store, args, failFindOn = "") {
  const result = spawnSync("bash", [SCRIPT, ...args], {
    encoding: "utf8",
    env: {
      PATH: `${store.bin}${path.delimiter}${process.env.PATH}`,
      REAL_PATH: process.env.PATH,
      HOME: store.home,
      TMPDIR: store.temp,
      FAIL_FIND_ON: failFindOn,
    },
  });
  assert.deepEqual(fs.readdirSync(store.temp), [], "the sweep leaves no temporary file");
  return result;
}

const singleSide = ({ profiles, live, appData }) => [profiles, live, appData];
const wholeTrees = ({ profiles, live }) => ["--root", profiles, "--root", live];

test("a sweep without a duplicate passes", { skip: POSIX_ONLY }, (t) => {
  const store = makeStore(t);

  for (const args of [singleSide(store), wholeTrees(store)]) {
    const result = sweep(store, args);

    assert.equal(result.status, 0, result.stderr);
    assert.match(result.stdout, /^files=2 distinct=2 duplicates=0 unreadable=0$/m);
  }
});

const HIDDEN_DUPLICATES = [
  {
    listing: "temporary files of the live directory",
    place: ({ live }) => path.join(live, ".swap.tmp"),
    failOn: ({ live }) => `${live} -maxdepth 1`,
    args: singleSide,
  },
  {
    listing: "credential files of the profiles",
    place: ({ profiles }) => path.join(profiles, "second account", CREDENTIAL),
    failOn: () => "-mindepth 2",
    args: singleSide,
  },
  {
    listing: "profile directories",
    place: ({ profiles }) => path.join(profiles, "second account", ".swap.tmp"),
    failOn: () => "-mindepth 1",
    args: singleSide,
  },
  {
    listing: "quarantine",
    place: ({ appData }) => path.join(appData, "quarantine", "held", CREDENTIAL),
    failOn: () => "/quarantine ",
    args: singleSide,
  },
  {
    listing: "whole tree of a root",
    place: ({ profiles }) => path.join(profiles, "second account", CREDENTIAL),
    failOn: ({ profiles }) => `${profiles} -type f`,
    args: wholeTrees,
  },
];

for (const { listing, place, failOn, args } of HIDDEN_DUPLICATES) {
  test(`a duplicate is never hidden by a failed listing: ${listing}`, { skip: POSIX_ONLY }, (t) => {
    const store = makeStore(t);
    writeMadeUpCredential(place(store), "live");

    const complete = sweep(store, args(store));
    assert.equal(complete.status, 1);
    assert.match(complete.stdout, /duplicates=1 /);

    const failed = sweep(store, args(store), failOn(store));
    assert.equal(failed.status, 1);
    assert.match(failed.stderr, /^error: cannot list .+ completely/m);
    assert.doesNotMatch(failed.stdout, /duplicates=/);
  });
}

test("a failed listing of the recovery directory fails the sweep", { skip: POSIX_ONLY }, (t) => {
  const store = makeStore(t);
  writeMadeUpCredential(path.join(store.appData, "recovery", `a${CREDENTIAL}`), "recovered");

  const complete = sweep(store, singleSide(store));
  assert.equal(complete.status, 0, complete.stderr);
  assert.match(complete.stdout, /^recovery=1$/m);

  const failed = sweep(store, singleSide(store), `/recovery -maxdepth 1 -name *${CREDENTIAL}`);
  assert.equal(failed.status, 1);
  assert.match(failed.stderr, /^error: cannot list .+ completely/m);
  assert.doesNotMatch(failed.stdout, /^recovery=/m);
});
