# AGENTS.md

## Invariants

- Only a loopback `Host` is accepted; anything else gets `400`. `/api/peer/*` also accepts the configured `machine.meshListenAddress`.
- Every path answers `401` without the token, except the leader's `/` and the `GET` paths in `LoopbackTokenMiddleware.IsOpen`. `/api/peer/*` takes a signed request from a paired machine instead.
- Every response carries `X-Content-Type-Options: nosniff` and a `Content-Security-Policy` that allows only the app's own origin. The empty answers that Kestrel itself sends have neither: `400` to a request it can't parse, such as one without a `Host`, and `500` after an unhandled exception.
- Dashboard payloads carry account metadata and refresh telemetry, never a token.
- Scheduled, active-only refresh is off by default. The statusline watcher makes no usage request ([ADR 0001](docs/adr/0001-opt-in-proactive-fleet-rotation-and-active-sensing.md)).

## Verification

- `node eng/verify-live.mjs --instance-file <path to instance.url>` checks a running instance: hosts, sign-in, headers, response times and, on a leader, that the page holds no token before sign-in. It doesn't search payloads for tokens.
- `bash eng/smoke-linux-publish.sh` publishes for linux-x64, starts a follower and runs the follower's part of those checks.
- `node --test tests/js/*.test.js` runs the JavaScript tests.
