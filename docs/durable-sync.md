# Durable Sync — extending Ramphastos for offline-first domain sync

Status: draft for review
Date: 2026-12-08

## 1. Motivation

Ramphastos vNext syncs *sessions*: a server-authoritative object graph,
replicas patched per actor turn, seq/ack resume within a retained op-log
window. A second family of use cases shares the mechanics but not the
semantics: **durable domain state** synced to long-disconnected offline
clients (weeks, not seconds), with validated intake and human-resolved
conflicts. This document proposes a new package family that generalizes
the sync concept rather than bending sessions into something they are
not.

Core model: git-style key-addressed diff stacks, journal + cursor +
sync profile, capability ops, conflict records.

## 2. What changes vs. session sync

| Aspect | Sessions (today) | Durable sync (proposed) |
| --- | --- | --- |
| Lifetime | session TTL, suspended/expired | durable per-tenant journal, years of history |
| Authority | session actor serializes intents — divergence impossible | client is a second writer; divergence is the norm |
| Conflicts | impossible by construction | detected (base_seq), merged selectively, or held as conflict records — never LWW |
| Scoping | one graph per session | filtered subset per (tenant, user, device, profile) |
| Collection identity | positional paths (`/items/3`) | **key-addressed** (`/lines/{uuid}`) |
| State | VM replicas in memory/provider | domain DTOs ↔ EF entities; encrypted per-user SQLite client |
| Rights | session JWT | capability ops (grant/revoke) first-class, highest priority |
| Transport | SignalR session | stateless pull/push HTTP (resumable over bad WAN); optional live channel later |

## 3. Reuse map

| Existing piece | Reuse |
| --- | --- |
| `Ramphastos.Protocol/PatchOp` | extract into shared patch package; add keyed-path helpers |
| `Ramphastos.Core/JsonPatchApplier` | extract — same apply semantics server + client replica |
| `Ramphastos.Core/TextDiffer` | extract — `textpatch` for long text fields |
| `ramphastos-client/src/patch.ts` | client-side apply semantics for the TS sync client |
| envelope `v`/`seq`/`ack` versioning | same protocol-versioning style for the sync contract |
| `ClientSession` mirror model (§4.9) | conceptual template for the future board-server replica (variant D) |
| `GraphTracker`, `Session`, `ISessionProvider`, TotalSerializer | stay session-side; not reused by durable sync (different capture path: EF interceptors, not INPC) |

Key extraction: `Ramphastos.Patch` — zero-dependency package holding
`PatchOp`, `JsonPointer`, `JsonPatchApplier`, `TextDiffer`. Both the
session engine and the sync packages consume it. This is the shared
"atomic layer" of everything Ramphastos does.

## 4. The key-addressing gap (and cheap fix)

Current patch paths are positional — `JsonPatchApplier` resolves array
segments via `int.Parse`. Positional diffs compose badly across
disconnected writers (index shifts → false conflicts or corruption).

Cheap fix, no new patch ops needed: **sync DTOs serialize child
collections as objects keyed by stable id** (`"lines": {"<uuid>": {...}}`)
instead of arrays. Then plain `add`/`remove`/`replace` on `JsonObject`
are already key-addressed and the existing applier works unchanged.
Ordering, where needed, is an explicit `rank` field on the item (diffs on
rank are ordinary field diffs). Positional array ops stay legal but are
conservatively treated as always-conflicting on divergence.

## 5. Proposed packages

```
src/
├── Ramphastos.Patch/            # PatchOp, JsonPointer, JsonPatchApplier,
│                                #   TextDiffer, keyed-path helpers (zero deps)
├── Ramphastos.Sync.Protocol/    # sync envelope + message types, versioned:
│                                #   pull/page/push/ack, capability ops,
│                                #   conflict payloads (zero deps)
├── Ramphastos.Sync.Core/        # DiffComposer (stack → per-aggregate patch),
│                                #   DiffIntersection (path-set conflict detect),
│                                #   ThreeWayMerge (base/ours/theirs + field
│                                #   whitelist), ConflictRecord, atomic groups
├── Ramphastos.Sync.EfCore/      # SaveChanges interceptor → ISyncProjection
│                                #   (entity→DTO) → journal entries, same tx;
│                                #   UoW capture for atomic semantic ops
├── Ramphastos.Sync.Server/      # journal store (PG), profile engine
│                                #   (scope rules → filters), cursor registry,
│                                #   intake pipeline, compaction, HTTP endpoints
├── Ramphastos.Sync.Client/      # .NET: SQLite outbox + base snapshots +
│                                #   apply + diff stacking + conflict queue +
│                                #   resumable transport; three hosts (§5a)
└── client/
    └── ramphastos-sync-client/  # thin TS bridge: host selection (sidecar
                                 #   IPC or WASM interop), no sync knowledge
```

### Ramphastos.Sync.Core — the hard part, kept small

- `DiffComposer.Compose(stack) → PatchOp[]` — per-aggregate net effect;
  originals retained alongside for audit/conflict records.
- `DiffIntersection.TouchedPaths(diff) → set` — conflict = non-empty
  intersection of client stack paths vs. journal-diff paths since
  `base_seq`.
- `ThreeWayMerge` — disjoint paths apply iff field is on the merge
  whitelist (rights-aware); intersection or invariant violation →
  `ConflictRecord{aggregate, baseSeq, clientDiff, serverDiff, reason}`.
- Atomic groups: `group_id` marks indivisible diff sets — all applied or
  all clarified.
- Capability ops: `grant`, `revoke`, `profile-bump` — delivered before
  any data diff.

### Ramphastos.Sync.EfCore — capture as a layer above

- `ISyncProjection` registry: entity type → DTO mapper (domain-owned).
- `SaveChanges` interceptor drains `ChangeTracker` entries in-transaction,
  emits journal rows via the projections. Domain code stays sync-agnostic.
- `ISyncOpCapture` for semantic ops the mapper can't infer (a two-sided
  transfer, an approval): domain posts an annotated op; UoW boundary marks
  the group atomic.
- Deletes → tombstone entries.

### Ramphastos.Sync.Server — the authority

- `sync_journal` (append-only, per tenant): `{seq, tenant, aggregate_id,
  aggregate_seq, scope_tags, diff, op_meta}`.
- Cursors per (tenant, user, device, profile) — the server's record of
  "what this client has" (last delivered seq + profile version).
- Pull: `journal WHERE seq > cursor AND scope ∈ profile`, filtered at
  delivery time (rights may have changed mid-disconnect).
- Intake pipeline: rights → rule-engine hook → references → version →
  merge/apply → per-op ACK|conflict|clarification. The domain pipeline is
  invoked through an `ISyncIntakeHandler` the host app implements — the
  library owns transport/order/ledger, the app owns validation.
- Compaction: per-aggregate snapshot + truncate; journal retention policy.
- Endpoints: `POST /sync/pull`, `POST /sync/push`, `GET /sync/profile`,
  blob endpoints for resumable attachment transfer (chunked, offset-
  addressed). Stateless — survives bad WAN.

### 5a. The client is .NET — the sidecar is a single-user node

The correctness-critical sync logic (diff compose, intersection,
three-way merge) must **not** be reimplemented in TypeScript — that is
exactly the two-implementations-to-sync failure mode. Instead
`Ramphastos.Sync.Client` is one .NET library shipped in three host
forms (single implementation, universal hosts):

- **Tauri sidecar** (desktop): a native process next to the app — the
  pattern this repo already references for axn-term. It owns **the
  whole local data path**, not just sync: encrypted per-user SQLite
  (SQLCipher) via EF Core, the outbox, inbound apply, merge detection —
  and exposes the local API the UI reads and writes through (see
  below).
- **Embedded .NET** (mobile): no sidecar processes on iOS — the same
  library ships as a native lib inside a Capacitor plugin (embedded
  .NET runtime / NativeAOT). One implementation, in-process.
- **WASM — possible, without SQLite** (browser profile): the sync
  logic (compose/intersect/merge/apply) is storage-agnostic C# behind
  an `ISyncStore` interface — EF Core+SQLCipher on sidecar/mobile;
  **browser-native storage (IndexedDB/OPFS)** in a WASM build. No
  sqlite-wasm, no EF-on-WASM: the browser's own DB is the store. Kept
  as a deferred option — browser profile starts online-only; if the
  spec demands browser offline, the host exists without a second
  implementation.
- **Thin TS bridge** (`ramphastos-sync-client` npm): talks to the host
  (sidecar IPC, plugin bridge, or WASM interop); contains no sync
  semantics.

**The sidecar as local node.** The sidecar can host the same ASP.NET
Core module pipeline as the server — same EF Core model, same rule
engine natively — just against per-user SQLite instead of
multi-tenant Postgres, scoped to one user's prepared subset. Reads and
writes both flow through a local API that mirrors a subset of the
server's API operations. Consequences:

- The UI speaks one API whether online (server over WAN) or offline
  (sidecar over IPC) — no offline/online duality in client code; Tauri
  is genuinely just the UI shell.
- The "view = last synced base + local diff stack, with pending
  markers" is computed engine-side; the UI renders provenance flags,
  it doesn't compose them.
- Host-side engines (e.g. a rules engine) can run natively on the
  sidecar without a WASM build.
- Topology bonus: a sidecar exposing its journal to *other* devices is
  the embryonic board server (variant D) — the §4.9 mirror model with
  the journal as authority.

Consequence: `DiffComposer`/`DiffIntersection`/`ThreeWayMerge` — and
the read/write pipeline above them — exist once, in C#,
property-tested once — rather than being kept in parity across two
languages.

Client store per (user, device): replica tables, `outbox` (FIFO diff
stacks), `cursor`, `base_version` per aggregate, `pending_conflicts`.
Local writes record diffs + apply optimistically with pending markers;
upload drains the outbox in priority order (rights → critical → data →
attachments). Inbound patch pages apply through the shared
`Ramphastos.Patch` semantics; local-vs-inbound path collisions land in
the conflict queue.

## 6. Protocol sketch (v1 draft)

```jsonc
// pull
{ "v":1, "type":"sync-pull",
  "device":"dev_…", "profile":3, "cursor":18422,
  "limits":{"ops":500,"bytes":4194304} }

// page (server → client)
{ "v":1, "type":"sync-page",
  "profile":4, "from":18422, "to":18871, "last":false,
  "capability":[ {"op":"revoke","scope":"obj/4412"},
                 {"op":"grant","scope":"obj/77","meta":{"from_seq":18400}},
                 {"op":"profile-bump","scope":"profile",
                  "meta":{"version":4,"scopes":[…],
                          "resync":{"obj/4412":18100}} } ],
  "ops":[ {"agg":"wo/9f3e","seq":55,"diff":[{PatchOp…}]} ] }

// push
{ "v":1, "type":"sync-push", "device":"dev_…",
  "ops":[ {"id":"c-91","agg":"wo/9f3e","base":55,"group":"t-1",
           "diff":[{PatchOp…}]} ] }

// ack/conflicts
{ "v":1, "type":"sync-result",
  "acks":["c-91"],
  "conflicts":[ {"op":"c-92","agg":"po/7a1","base":12,"current":15,
                 "theirDiff":[…],"ourDiff":[…]} ] }
```

Atomic groups are all-or-nothing in `acks`/`conflicts`. `capability` is
always emitted before `ops` in a page — and only the journal's *terminal*
op per (scope, device-binding) delivers: a revoke superseded by a later
grant is stale history and never reaches the client (otherwise a resync
replay would re-purge the replicas it just rebuilt).

Re-gaining a scope needs a resync point, not just the scope flag: revoke
purges the local base, so `meta.from_seq` (on `grant`) and `meta.resync`
(on `profile-bump`) carry one seq before the scope's first data row. The
client rewinds whenever the floor sits below its durable cursor AND the
scope is owed coverage: a scope gained by the bump/grant, or one still
flagged in `client_sync_state.uncovered_scopes`. The flag is marked
before the profile write that holds the scope and cleared in the same
commit as the cursor rewind — a kill between the two leaves the flag
set, so redelivery re-fires the resync and replays the scope whole.
`floor < cursor` alone cannot tell held-and-covered from
held-but-purged — without the flag, every profile bump would rewind
every held scope with history. Purging a scope (revoke, or a scope
missing from a profile-bump's set) also marks it uncovered: a later
re-grant owes it a resync. `uncovered_scopes` doubles as the
which-scopes-are-behind observability surface.

Drops work the other way: `revoke`, or a scope missing from a
profile-bump's set, purges the scope's replicas and moves its pending ops
to the conflict queue.

Scope is stamped per row at capture; a scope *transition* (an entity
reassigned between scopes) can't journal a bare diff — devices holding
only the destination scope never received the aggregate's history, so a
mid-history diff would apply onto nothing. When `ScopeOf(entity)`
differs from the aggregate's last journaled scope, the interceptor
writes two rows: a tombstone under the OLD scope (its holders drop the
stale replica) then a self-contained `add ""` snapshot under the NEW
scope — every scope's op stream stays replayable for devices that hold
nothing else. Journals written before this rule stay broken at the
transition point — the poison-pill bound below is what lets affected
devices finish their pulls with a reviewable conflict instead.

The same machinery repairs a poison page: a data op that fails to apply
(corrupt replica base — the legacy client's
`property-update-failure` case) marks its scope uncovered, resets that
replica's `base_seq` (it vouched only for ops applied to a healthy doc),
queues a `repair-failed` conflict record, and skips the scope's
remaining ops in the page. The next pull then carries `resync` scopes:
the server answers each with a synthetic `resync` capability op bearing
`meta.from_seq` (the scope's floor, rights-filtered through `Sees`),
the client rewinds, and the whole scope replays — the replayed root
`add ""` rebuilds the replica outright, so no healthy base is required.
An unscoped failure requests a full rewind. A client can also request a
scope repair explicitly via `SyncClient.ResyncScopeAsync` — the legacy
client's `resync-request`.

The loop is bounded three ways, because the first version wasn't and a
scope-migrated journal turned one unapplyable op into an infinite
rewind: repair resyncs ride only the FIRST pull of a drain (the server
re-emits the floor for every request carrying `pull.resync` — resending
it ping-pongs the cursor); the drain itself fails with
`SyncPullStuckException` after a run of pages without cursor progress
(the high-water mark is the progress signal — a rewind legitimately
regresses); and the conflict queue dedupes on `OpId` — the
`repair-{agg}-{seq}` key counts `attempts` instead of appending a row
per failure. Past the repair bound the op is terminal: the queue row
stays as the review flag, the scope's uncovered flag clears (a
permanently-broken op must not hold the scope hostage), and replay
skips it — the pull completes with a divergent-for-review replica
instead of the whole device hanging on one bad row.

An expired grant delivers nothing — including as the terminal op: the
superseded revoke stays suppressed, so the client keeps whatever it last
knew (a profile-bump's scope set is authoritative and resolves it either
way). Lapsed rights are re-issued as a new capability op, not extended.

A pushed create has no journal scope to inherit: the intake handler
declares the row's scope on `Accept` (derived from the diff or domain
state) and the declared scope re-checks `MayWrite`. An untagged create
journals `scope=null` — which broadcasts to every replica in the tenant.
Hosts with scoped data must tag every created aggregate.

Wire identity beats doc identity: when the handler stages entities it
must pin the entity key to the id inside `Op.Agg` and the tenant to the
ambient `request.Tenant` — never to ids or tenant fields carried inside
the pushed document. A mapper that mints an id on empty desyncs the
entity row from its journal key; a doc-carried tenant lets a push write
into a foreign tenant.

Aggregate identity is append-once: a tombstone ends the incarnation.
Aggregate ids are expected never to be reused — replay still resumes
after the last tombstone so a reused id yields its latest incarnation
rather than silently truncating.

## 7. Relationship to sessions

Clean separation: sessions = live, ephemeral, server-authoritative;
durable sync = durable, offline, conflict-holding. They share the patch
layer (`Ramphastos.Patch`) and protocol-versioning style only. Optional
later composition: `Ramphastos.Sync.Live` — a thin session that pushes
"journal advanced" notifications so online clients pull promptly; and a
board-server (variant D) riding the §4.9 mirror model with the journal as
its authority.

## 8. Work order (prototypes)

1. `Ramphastos.Patch` extraction + keyed-collection DTO convention.
2. `Sync.Core` compose/intersect/merge + **property-based tests**
   (random diff stacks, interruption fuzz) — this is where correctness
   lives or dies.
3. `Sync.EfCore` capture + journal on Postgres; parity tests
   (interceptor ↔ journal ↔ DTO).
4. `Sync.Server` intake + conflict records; two-tenant isolation suite.
5. `Ramphastos.Sync.Client` (sidecar host; mobile embed later) + TS
   bridge; host-app integration.
6. Capability ops + expiry enforcement; long-offline hardening suite.
