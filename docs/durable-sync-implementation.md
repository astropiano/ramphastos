# Durable Sync — implementation spec

Status: spec for first implementation pass
Branch: `feat/durable-sync` (worktree `ramphastos-feat-durable-sync`)
Companion design: `docs/durable-sync.md`

## 1. What it needs

### 1.1 Build order (each step shippable, tested)

| # | Package | Scope | Depends on |
| --- | --- | --- | --- |
| 1 | `Ramphastos.Patch` | extract `PatchOp`, `JsonPointer`, `JsonPatchApplier`, `TextDiffer` from Core/Protocol; add `KeyedPath` helpers + diffing (`JsonDiffer.Diff(a,b) → PatchOp[]`) | — |
| 2 | `Ramphastos.Sync.Core` | `DiffComposer`, `DiffIntersection`, `ThreeWayMerge`, `ConflictRecord`, `FieldWhitelist`, atomic-group model, `DiffStack` | Patch |
| 3 | `Ramphastos.Sync.Protocol` | envelope + message types (`sync-pull/page/push/result`, `capability`, `conflict`), versioned serializer | — |
| 4 | `Ramphastos.Sync.EfCore` | `SaveChanges` interceptor → `ISyncProjection` → journal rows, same tx; tombstones; `ISyncOpCapture` for atomic ops | EfCore + Patch |
| 5 | `Ramphastos.Sync.Server` | journal store (PG), profile engine (scope rules → delivery-time filter), cursor registry, intake pipeline (`ISyncIntakeHandler`), compaction | Core, Protocol, EfCore |
| 6 | `Ramphastos.Sync.Client` | outbox, `ISyncStore` (EF+SQLCipher first; IndexedDB-WASM deferred), page apply, pending markers, conflict queue | Core, Protocol |
| 7 | `ramphastos-sync-client` (npm) | thin TS bridge: host selection only | — |

First milestone target: **1–3 + the merge engine of 2**, because correctness
lives there and the rest is plumbing around it.

### 1.2 Interfaces to lock early (frozen for the branch)

```csharp
// Ramphastos.Patch
public static class JsonDiffer { public static PatchOp[] Diff(JsonNode before, JsonNode after); }
public readonly record struct PathKey(string Value);            // normalized, key-addressed path
public static class KeyedPath { /* build/parse id-keyed collection segments */ }

// Ramphastos.Sync.Core
public sealed record DiffStack(Guid OpId, AggregateKey Aggregate, long BaseSeq,
                               IReadOnlyList<PatchOp> Ops, string? GroupId);
public sealed record ConflictRecord(Guid Id, AggregateKey Aggregate, long BaseSeq, long CurrentSeq,
                                    DiffStack ClientDiff, PatchOp[] ServerDiff, ConflictState State);

public static class DiffComposer       { public static PatchOp[] Compose(DiffStack s); }
public static class DiffIntersection   { public static ISet<PathKey> Touched(IReadOnlyList<PatchOp> ops);
                                         public static bool Overlaps(IReadOnlyList<PatchOp> a, IReadOnlyList<PatchOp> b); }
public static class ThreeWayMerge      { public static MergeResult Merge(JsonNode @base,
                                         IReadOnlyList<PatchOp> ours, IReadOnlyList<PatchOp> theirs,
                                         FieldWhitelist whitelist); }

public sealed record FieldWhitelist(IReadOnlySet<PathKey> MergeablePaths);   // rights-aware, app-supplied
public sealed record MergeResult(bool Auto, PatchOp[]? Merged, ConflictRecord? Conflict);
```

### 1.3 Decisions already locked (from durable-sync.md)

- Key-addressed collections: DTOs serialize children as id-keyed objects;
  positional array ops are legal but always-conflict on divergence.
- Capability ops (`grant`/`revoke`/`profile-bump`) precede all data ops in a page.
- Only the terminal capability op per (scope, device-binding) delivers;
  superseded ops are suppressed at page-build time.
- Scope (re)gain carries a resync point (`meta.from_seq` on grants,
  `meta.resync` on bumps) — the client rewinds its cursor and replays the
  scope's full history; scope drops purge like a revoke.
- Intake boundary: library owns transport/order/ledger; host app implements
  `ISyncIntakeHandler` (rights → rules → references → version).
- Write-scope is gated by the profile: `SyncProfile.MayWrite` defaults to
  `Sees` (write what you can see); hosts narrow via `WriteGuard`. New
  (unscoped) aggregates are writable by every profile — scope assignment
  on creation is host domain logic: the intake handler returns it on
  `IntakeVerdict.Accept.Scope` and the declared scope re-checks `MayWrite`.
  An untagged create broadcasts `scope=null` tenant-wide — hosts with
  scoped data must tag every created aggregate.
- Journal `(tenant, aggregate, aggregate_seq)` is a UNIQUE index — the
  seq allocator races under concurrent writers by design; the loser fails
  at commit and must retry the unit of work
  (`SaveChangesWithSyncRetryAsync` wraps this). Hosts creating the schema
  themselves must adopt the unique index.
- No LWW anywhere; conflict = record holding both versions (§3).

## 2. What tests it needs

Conventions: `*.Facts` projects, xUnit + FluentAssertions, net10. Property
tests use **FsCheck** (xunit integration) — add to central package management.

### 2.1 Property tests — `Ramphastos.Sync.Core.Facts` (the load-bearing suite)

Random generators produce arbitrary `JsonNode` graphs + random `PatchOp`
stacks (respecting the keyed-collection convention). Laws:

| Law | Statement |
| --- | --- |
| Compose-soundness | `Apply(Compose(stack)) ≡ Apply(each op in order)` for all stacks |
| Disjoint-commute | `Touched(a) ∩ Touched(b) = ∅` → `a∘b ≡ b∘a` |
| Intersection-soundness | `Overlaps` true ⇔ real path collision (no false negatives) |
| Diff-roundtrip | `Apply(a, JsonDiffer.Diff(a,b)) == b` for all (a,b) |
| Merge-disjoint | ours∩theirs=∅ ∧ whitelisted → `Merged` applies both, `Auto=true` |
| Merge-overlap | intersection non-empty → `Conflict` preserves **both** diffs verbatim |
| Tombstone | delete-of-subtree → touched set covers whole subtree; merge never resurrects |
| Atomicity | ops sharing `GroupId` produce all-ACK or all-conflict, never mixed |

### 2.2 Interruption fuzz — `Ramphastos.Sync.Fuzz`

Deterministic fuzz over the pull/push state machine: random disconnects
between every step (mid-page, mid-apply, mid-push, mid-ack). Invariants:
no partial page application, no duplicate journal entries on retry,
cursor never advances past unapplied ops, outbox drains exactly-once
per `op_id`.

### 2.3 Integration — `Ramphastos.Sync.Server.Facts` (Testcontainers PostgreSQL)

- EF interceptor writes journal rows **in the same transaction** —
  rollback leaves no journal.
- Pull: profile filter at delivery time; a mid-disconnect revoke shrinks
  what the next page delivers (never leak).
- Cursor per (tenant,user,device,profile); tenant alpha never receives
  beta ops.
- Push: idempotent by `op_id` (double-push → one apply); atomic groups
  all-or-nothing; rights ops first in page ordering.
- Tombstones propagate; deletes of unseen aggregates are no-ops.
- Compaction: snapshot+truncate preserves pull results for all cursors ≥
  compacted floor; cursors below floor → full re-sync (no silent gap).

### 2.4 Conflict lifecycle tests (HITL, §3)

- Create → claim → resolve for each mode (theirs / ours / merge).
- `resolve` without `reason` rejected; both versions preserved in the
  record (audit).
- Resolution produces a journal op → losing client sees its pending op
  transition to `resolved` with outcome + reason.
- Re-push of a resolved `op_id` returns the resolution pointer, never a
  second conflict.
- Resolver rights enforced: conflict-resolve action-right required.

### 2.5 Contract + soak

- Protocol serialization round-trips; unknown-major rejection.
- Soak (later): synthetic 30-day journal, page timing,
  memory bounds, compaction throughput.

## 3. HITL conflict resolution

Conflicts are a **data feature, not an error path**: first-class records
with a lifecycle, an API, and a UI contract — resolution itself flows
through the journal so every affected client converges.

### 3.1 ConflictRecord lifecycle

```
open → claimed → resolved
  └→ (abandoned → back to open)
```

Fields: `id, tenant, aggregate, op_id, base_seq, current_seq,
client_diff, server_diff` (both versions verbatim — auditable),
`created_by (device+user), state, claimed_by, resolution{mode, merged_diff?},
reason (mandatory), resolved_by, resolved_at, history[]`.

### 3.2 Resolution modes

| Mode | Effect |
| --- | --- |
| `theirs` | Server state stands; client's diff is recorded as declined |
| `ours` | Client diff applied as a new journal op (re-validated through intake) |
| `merge` | Resolver composes `merged_diff` in UI; applied as new journal op |

The resolver picks fields in the UI; the **result is a new diff** — it
rides the normal intake path (rights, rules, atomicity), never bypasses.

### 3.3 Resolution is a journal op

`resolve` appends a `resolution` entry to `sync_journal` in the same tx as
the applied effect. Consequences:

- The losing client receives the outcome on its next pull: its pending
  op transitions `pending → resolved{outcome, reason}` — work is never
  silently dropped, and *why* is visible.
- Every other replica converges identically; the conflict history is
  part of the synced record (auditable on any node).

### 3.4 API surface (draft)

```
GET  /sync/conflicts?state=open&aggregate=&assignee=
POST /sync/conflicts/{id}/claim
POST /sync/conflicts/{id}/release
POST /sync/conflicts/{id}/resolve {mode, mergedDiff?, reason}
GET  /sync/conflicts/{id}          → record + base/ours/theirs for the diff view
```

### 3.5 UI contract (handoff to the host application)

- **Conflict inbox**: filterable list (state, aggregate type, assignee,
  age). Bulk view over per-aggregate conflicts.
- **Three-pane diff**: base | ours | theirs, field-level; merge mode lets
  the resolver pick per-path → produces `merged_diff`.
- **Mandatory reason** + immutable history view.
- Resolver rights: a `conflict-resolve` action-right on the aggregate's
  scope, granted through the host app's permission system; claiming is
  optional (self-assign for traceability).
- Notifications: conflict creation notifies the losing op's owner +
  resolver queue; resolution notifies the original author.

## 4. Non-goals for this branch

- Push-notifications / live channel (`Ramphastos.Sync.Live`).
- Board-server replica (variant D) — mirror-session groundwork exists.
- Browser WASM host (`ISyncStore` over IndexedDB) — deferred option.
- Scale hardening: `ReplayAsync` is O(journal length) per op view and
  `TerminalCapabilityAsync` scans all capability rows for the page's
  scopes — snapshot/checkpoint materialization and bounded scans are
  roadmap work before production scale.

## 5. Schema evolution (contract epochs)

Journal diffs are path-scoped `PatchOp`s written against a doc-contract
shape — when tship-contracts evolves while a ship sits offline for
weeks, the journal must say *which* contract each row was written
against, and the delivery path must never silently mis-apply one.

**Rule: migrate documents, never diffs.** The journal stays immutable
at write-time version; migration happens on materialized documents.

- **Epoch = the contracts-manifest aggregate's journal seq.** The host
  keeps a synced manifest doc (`contracts-manifest/default` in tship);
  `ISyncContractClock` reads its current seq. Hosts without a manifest
  return null — every stamp stays null and nothing changes.
- **`SyncJournalEntry.ContractSeq`** — stamped once per save by the
  interceptor (capture and intake rows alike).
- **Wire**: `SyncPullMessage`, `PageOp`, `PushOp` carry `contractSeq`;
  `v` stays 1 — null means "unmanaged", stamps pass unchecked.
- **Delivery**: pull rows stamped above `pull.contractSeq` fold into a
  restamped `add ""` snapshot at the last folded row's seq — the same
  tombstone+snapshot shape scope transitions use. `IContractMigrator`
  (optional) normalizes the replayed doc to the declared shape.
- **Client apply gate**: a stamped-newer diff throws
  `ContractEpochException` — loud refusal, not mis-application. The
  manifest aggregate is exempt (it IS the epoch definition) and
  advances the store epoch mid-page, so a bump's stamped rows in the
  same page apply. `SyncClient.ContractManifest` opts in.
- **Writes**: intake refuses `push.contractSeq < server` as a conflict
  with `cause=contract-upgrade-required` — the data path is fine, the
  writer is stale. Under additive contract evolution a current-epoch
  push merges cleanly; epoch bumps require client upgrade.
- **Client store**: `SyncClientSchema.EnsureAsync` replaces
  `EnsureCreated` — `PRAGMA user_version` + introspection-gated
  additive steps (v1→v4), `client_conflicts` PK rebuild preserves
  rows, NOT NULL columns carry DB defaults. A store-schema change no
  longer wipes a ship's replica cache.

**Deliberately out**: server-side downcasting to old epochs (lossy —
ships get the restamped snapshot at the current epoch and must have
the app to match), diff upcasting (impossible for path ops — that's
the whole point), compat windows beyond "detect and refuse loudly"
(the host may add an N/N−1 policy on top of the stamps).
