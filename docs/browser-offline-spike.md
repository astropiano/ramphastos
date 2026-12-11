# DS7 — Browser Offline Spike: Decision Record

**Status**: concluded — *feasible, keep deferred*. The browser host exists and
compiles; the store logic is unit-verified. Runtime numbers at volume still
need one real-browser run (procedure below).

## Question

Can a plain browser profile (no sidecar, no native shell) run durable sync
offline — and is it worth supporting?

## What was built

- **`Ramphastos.Sync.Client.Browser`** (`net10.0-browser`): `IndexedDbSyncStore`,
  a full `ISyncStore` implementation over IndexedDB via `[JSImport]`. All sync
  semantics stay in the shared `Ramphastos.Sync.Client` engine — the store is
  a pure persistence boundary, exactly per spec ("no sqlite-wasm, no
  EF-on-WASM: the browser's own DB is the store").
- **`ramphastos-sync-client/src/idb.ts`**: the JS module the `[JSImport]`s
  call. Four object stores mirror the client tables (replicas by `aggregate`,
  outbox/conflicts auto-increment `seq` with `opId` indexes, single-row
  state). Entities cross the boundary as JSON strings — no JSObject pinning.
- **Verified here**: the browser lib compiles for `net10.0-browser` (interop
  surface + `ISyncStore` contract); `idb.ts` has 6 node:test cases over
  `fake-indexeddb` covering key assignment, index lookups, in-place updates,
  upserts, and deletes.

## Feasibility findings

| Concern | Finding |
| --- | --- |
| **Storage model** | IndexedDB fits `ISyncStore` cleanly — object stores + indexes map 1:1 to the four client tables. No impedance mismatch surfaced. |
| **Quota** | Chromium grants ~60% of disk across origins; Firefox ~10% of free disk (2GB group cap); Safari ~1GB with prompt-based growth. A durable-sync workload (replicas + outbox + conflicts) is well inside these bounds for realistic aggregate counts. |
| **Eviction** | Default persistence is *best-effort* — data can be evicted under storage pressure. Durable offline requires `navigator.storage.persist()`; host apps must request it and surface denial to the user. |
| **Throughput** | IDB is transactional and per-op latency is low; the JSON-string boundary keeps marshalling cheap (no structured-clone of object graphs). Page apply is N puts per page — batchable per store transaction if profiling demands. |
| **Interop cost** | One async call per store op; JSON marshal both ways. Acceptable for a sync store (I/O-bound anyway), not for hot read loops — `GetAllAsync` fetches per store, not per row. |

## Remaining spike work (one browser run)

1. `npm run build` the bridge; serve `idb.js` + the WASM client in a sample
   host; run `SyncAsync` against a seeded server.
2. Measure: page-apply time for 1k/10k ops; storage growth per replica;
   `navigator.storage.estimate()` before/after.
3. Eviction check: fill storage pressure (or DevTools quota cap), reload,
   assert the store survives with `persist()` granted — and document behavior
   when denied.
4. If throughput is poor, batch `PutReplicaAsync` per page transaction.

## Decision

**Browser offline is feasible — the host exists without a second sync
implementation.** Recommendation: keep the browser profile online-only by
default (per docs/durable-sync.md §hosts), enable `IndexedDbSyncStore` behind
`navigator.storage.persist()` + a quota estimate at host startup, and only
productize it when a consumer demands durable browser offline. The spike is
concluded; runtime numbers at volume are tracked as follow-up, not blockers.
