# Invoke storms: coalescing exists client-side only; several gaps remain

**Severity:** UX-degrading under bursty callers (terminal rotation, drag resize)
**Component:** `ramphastos-client` (`RamphastosSession.invoke`), invoke pipeline, server dispatch
**Reported:** 2026-12-16
**Context:** axn-term phone mirroring — device rotation produced a burst of
`resizePty` viewport-claim invokes; each landed a real `TIOCSWINSZ` +
`SIGWINCH` + full repaint on the host, which flooded output back and made
the session unusable for ~15 s (claims observed oscillating 37x26 ↔ 37x43).

## What landed

`invokeCoalesced(key, path, args, windowMs)` on `feat/invoke-coalescing`:
latest-wins coalescing — at most one wire invoke per key per window,
newest args only, all callers share the result, waiters reject on
transport close.

Companion app-side fix (already shipped in axn-term): viewer-side 150 ms
claim debounce + authority-side no-op dedupe in `applyEffectiveSize`.

## Open follow-ups

### 1. Publish + consume

- `invokeCoalesced` is unreleased — axn-term pins
  `ramphastos-client@^0.2.0-alpha.1` and can't call it until a new
  version is published (`alpha.2` or later). Decide the release cadence:
  batch it with other pending client changes or cut a point release.
- Once published: migrate `RemoteBackend`'s hand-rolled claim coalescing
  (`claimPending`/`claimTimer`) to `invokeCoalesced` — it reimplements
  the same pattern locally. Keep its `claimSent` same-geometry dedupe
  (that's app semantics, not transport).
- Other storm-prone call sites in axn-term worth auditing for the same
  treatment: `nudgePty` (`/vm/pokePty`), `reportViewer` heartbeats under
  many attached ptys, stream `write()` bursts from paste flood.

### 2. Server-side per-key supersede (port of ramphastosUi)

Old ramphastosUi had `OperationEncapsulation.HandleOperationIntended`: a
same-type command arriving while a prior one is still executing cancels
it (`CancelOperationIfPermitted`). `invokeCoalesced` only guards the
pre-send window — once an invoke is dispatched, a newer same-key invoke
doesn't supersede it. For cheap idempotent commands that's fine; if
coalesced commands ever get expensive (multi-step model edits), the
server should let an invoke tagged with a coalescing key replace a
still-queued/in-flight invoke with the same key. Needs a protocol
decision: does the supersede key ride on the invoke envelope, and what
does the superseded invoke's caller get back (a `superseded` error
code vs. silently resolving with the newer result)?

### 3. Invoke ordering is undocumented/unenforced

Old ramphastosUi had `ConnectionMessageCache` — a server-side
message-number queue guaranteeing ordered execution despite transport
reordering. New ramphastos sends invokes fire-and-forget over one SignalR
WS (ordered in practice), but nothing pins that guarantee: a future
transport (multiplexed conns, HTTP fallback, reconnect replay) could
deliver out of order and there is no detection. Either document "invokes
execute in send order per connection" as a protocol invariant, or add
per-connection sequencing like the old `counter`/`cachedMessages`
scheme.

### 4. Patch-side storms are unguarded

Invoke coalescing doesn't help `publishPatch` bursts — e.g. an authority
flapping a `/viewportClaims` value publishes a full-value replace per
change (whole-map serialization each patch). `patchReplace`-style dedupe
at the publish layer handles identical values but not a rapid A→B→A→B
oscillation: every flip ships. Candidates:
- trailing-edge patch batching (accumulate ops for N ms, send once,
  collapses intermediate values to the settled one) — needs care around
  snapshot baselines and seq ordering;
- or a `publishCoalesced(path, value, windowMs)` variant mirroring the
  invoke API.
The consumer side already coalesces rendering via `version` bumps, so
this is about wire bytes + server apply cost, not correctness.

### 5. Flow/e2e coverage for storm behavior

No automated check reproduces the rotation-storm symptom end-to-end.
Worth a test that fires N `invokeCoalesced` calls in one window and
asserts exactly one `Send` on the mock transport carrying the last args
(ramphastos-client has no test harness today — `axn-term`'s
`tests/ramphastos-e2e.mjs` is the closest existing pattern).
