# Schema evolution: journal diffs carry no contract stamp — offline replicas can't survive a doc-contract change

**Severity:** correctness-blocking for any post-launch contract change
  (a ship offline across a schema bump silently mis-applies diffs today)
**Component:** `Ramphastos.Sync.EfCore` (`SyncJournalEntry`),
  `Ramphastos.Sync.Protocol` (`PageOp`/`PushOp`), `Ramphastos.Sync.Client`
  (`SyncClient.Apply` + `SyncClientDb`)
**Reported:** 2026-12-28
**Context:** tship ship–shore scenario. Surfaced while verifying the
durable-sync fix (`009b8fc`): the ship sidecar's `SyncClientDb` predated
the `client_conflicts.Attempts`/`OpSeq` columns → every `/sync-host/*`
call 500'd on `no such column: c.Attempts`. That was the *client-store*
schema gap — trivial. The bigger latent problem exposed by the same
incident: **payload (doc-contract) schema has no version concept
anywhere in the sync path.** `SyncJournalEntry.Diff` is a serialized
`PatchOp[]` against a projected DTO; `SyncMessage.V` versions the wire
protocol only. Once tship-contracts evolves on shore while a ship is
weeks offline, neither side can even *detect* the mismatch, let alone
handle it.

## Two distinct migrations — keep them separate

| | Client-store schema | Doc-contract schema |
|---|---|---|
| What changes | `client_*` table columns | JSON payload shape diffs are written against |
| Where it lives | inside ramphastos, host-agnostic | host-owned (tship-contracts per doc kind) |
| Fix shape | `PRAGMA user_version` + ordered additive steps | contract epochs on journal rows + snapshot restamp |
| Cost | trivial | architectural |

The store fix is a footnote (see follow-up 1). Everything below is the
contract problem.

## Design: migrate documents, never diffs

**Diffs are not migratable — and shouldn't be.** `PatchOp`s are
path-scoped (`replace /positions/3/qty`). Upcasting a diff means
rewriting paths against a shape that no longer exists — ambiguous the
moment a rename or restructure is involved. The event-sourcing answer
holds here: *events are immutable; migration happens on materialized
state.* The journal stays at write-time version; migration is a
document-level concern at delivery/apply boundaries.

### Mechanism (reuses `009b8fc` machinery)

1. **Contract manifest is a synced doc.** The doc-kind → contract-schema
   bundle is itself a journaled aggregate (host-owned, e.g. a
   `contracts-manifest` doc in tship). Its `aggregate_seq` *is* the
   contract epoch — no parallel version namespace, and any replica can
   fetch the manifest at a given seq to learn the exact shape a diff
   was written against. Journal becomes self-describing.

2. **Journal stamp.** `SyncJournalEntry` gains `ContractSeq` (nullable
   int — additive on the EF side and on the wire via `PageOp`/`PushOp`).
   Writers stamp the manifest's current `aggregate_seq` at write time:
   pushed ops stamped at intake, captured ops stamped by
   `SyncJournalInterceptor`.

3. **Apply gate.** `SyncClient.Apply` refuses a diff whose `ContractSeq`
   exceeds its manifest seq and requests resync instead — one check
   replacing silent mis-application.

4. **Epoch delivery = existing drain path.** When a client's contract
   epoch lags the journal's, the server stops feeding it diffs and
   emits a restamped `add ""` snapshot — exactly the
   tombstone+snapshot mechanism `009b8fc` added for scope migration;
   a contract transition is the same shape of event. Client wipes the
   aggregate, applies the snapshot, resumes. Ships need **no
   upcasters** — the snapshot *is* the migration.

5. **Offline writes survive via additive evolution.** A v5 client
   pushing after shore moved to v7 is safe *iff* contract evolution is
   additive (new fields, widened enums, deprecate-not-delete): its
   patch paths still exist, and v6/v7 fields are preserved because its
   diff can't name them. The journal row is stamped at the *server's*
   epoch. Breaking changes (rename, restructure, semantic change) =
   epoch bump; pushes stamped below are rejected at intake with a
   `contract-upgrade-required` code — never silently merged.

6. **Compat window, honestly stated.** N/N−1 epochs. Ships outside the
   window get flagged at intake → `add ""` refresh + app upgrade. No
   server-side downcasting (lossy, buys little given managed vessel
   update cycles). The hard guarantee the window buys: **the sync layer
   can never silently corrupt** — mismatches are detected and refuse
   with a code.

## Follow-ups

### 1. Client-store migrations (the immediate gap) — **DONE**

`SyncClientSchema.EnsureAsync(DbContext)` — `PRAGMA user_version` +
introspection-gated steps (v2 conflict rebuild to Seq-PK via
model-driven `GenerateCreateScript`, row-preserving; v3 `OpSeq`/
`Attempts`; v4 `ContractSeq` on `client_sync_state`). NOT NULL columns
carry DB defaults (`Attempts=0`, `Scopes/UncoveredScopes='[]'`) so
rebuilds copy old rows. Hosts call `EnsureAsync` — tship sidecar,
sync-cli and the facts harness migrated off `EnsureCreated`.

### 2. Journal + envelope stamps — **DONE**

`SyncJournalEntry.ContractSeq` stamped once per save by an
`ISyncContractClock` resolved from the request scope (null = epochs
off). `SyncPullMessage`, `PageOp`, `PushOp` carry `ContractSeq`; `V`
stays 1. tship registers `TshipContractClock` reading the
`contracts-manifest/default` aggregate's journal seq + both provider
migrations for the column.

### 3. Apply gate + epoch in pull — **DONE**

`client_sync_state.ContractSeq` (store v4) + `ISyncStore`
Get/SetContractSeq (Ef + IndexedDB + Fuzz impls). Pull sends it, push
stamps every op. Gate: `op.ContractSeq > mine && agg != manifest` →
`ContractEpochException` — loud refusal. The manifest aggregate is
exempt (it IS the epoch definition) and advances the epoch mid-page —
a bump's stamped rows arrive in the same page; also crash-safe since
redelivery dedups on BaseSeq.

### 4. Epoch-transition delivery — **DONE**

Pull engine: data rows stamped above `pull.ContractSeq` fold into a
restamped `add ""` snapshot at the last folded row's seq — replay +
optional `IContractMigrator` normalize. Intake refuses
`op.ContractSeq < server` with `contract-upgrade-required` on the
conflict's `Cause` — the client's data path is fine, its *writer* is
stale.

### 5. Host-side contract discipline (tship, not ramphastos)

- tship-contracts: `$id` + version per doc-kind schema; compat linter
  in CI (new required field / deleted field / renamed path = breaking;
  additive = minor).
- `contracts-manifest` aggregate + upcast registrations
  `Migrate(doc, fromSeq, toSeq)` for serve-time materialization.
- This is the load-bearing part: stamps without additive-evolution
  discipline are decorative.

### 6. Coverage — **mostly DONE**

- Facts: stamp roundtrip through pull pages; restamp-as-snapshot
  delivery (incl. `IContractMigrator` invocation); unmanaged pulls
  deliver diffs as journaled; stale-epoch push →
  `contract-upgrade-required`; current/unmanaged pushes pass;
  client gate throws `ContractEpochException`; manifest exemption +
  mid-page epoch advance; push stamping both ways.
- Store migration: literal v1 `CREATE TABLE` DB → migrated, rows
  preserved (replica/conflict/state); mid-version DB → only missing
  columns; fresh → current shape; idempotent.
- Open: fuzz seed for an epoch transition mid-session on an
  interrupted link.
