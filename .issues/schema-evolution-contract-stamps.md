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

### 1. Client-store migrations (the immediate gap)

`SyncClientDb` uses `EnsureCreated` — zero migration story. Every
client-schema change today = wipe + full resync over sat-link.

- `SyncClientSchema.EnsureAsync(SyncClientDb)`: read
  `PRAGMA user_version`; fresh DB → `CREATE TABLE` at current schema,
  set version. Existing DB → apply ordered additive steps
  (`PRAGMA table_info` column checks + `ALTER TABLE ADD COLUMN`).
- Baseline v1 = `39b1962` shape; v2 = `Outcome`/`ServerId` (`6f2971e`),
  `Seq` key (`f307712`), `UncoveredScopes` (`64761a5`); v3 =
  `OpSeq`/`Attempts` (`009b8fc`) — history already recoverable from git.
- Hosts call `EnsureAsync` instead of `EnsureCreatedAsync` (sidecar,
  WASM host's sqlite provider, test harnesses). Document:
  additive-only; a destructive store change is a deliberate
  wipe-and-resync release note.

### 2. Journal + envelope stamps

- `SyncJournalEntry.ContractSeq` (long?, default null = pre-stamp
  history); server EF migration.
- `PageOp`/`PushOp` gain optional `contractSeq`; `V` stays 1 — absence
  means "host doesn't do contract epochs."
- Intake stamps at accept; interceptor stamps captures; pull pages
  carry the row's stamp through.

### 3. Apply gate + epoch in pull

- Client stores `manifest_seq` in `client_sync_state` (another
  store-migration case for follow-up 1, or rides `Scopes`-style JSON
  field to avoid a column).
- `Apply`: `entry.ContractSeq > manifestSeq → request resync`, don't
  apply. Pull request carries the client's epoch so the server can
  short-circuit into the snapshot path without shipping unusable pages.

### 4. Epoch-transition delivery

- Server-side: when `pull.contractSeq < journal head's ContractSeq` for
  visible aggregates → emit `add ""` restamp per affected aggregate
  (reuse the scope-migration drain in `009b8fc`), then continue paged
  diffs at the new epoch.
- Intake rejects pushes stamped below server epoch:
  `contract-upgrade-required`, distinct from resync — the client's data
  path is fine, its *writer* is stale.

### 5. Host-side contract discipline (tship, not ramphastos)

- tship-contracts: `$id` + version per doc-kind schema; compat linter
  in CI (new required field / deleted field / renamed path = breaking;
  additive = minor).
- `contracts-manifest` aggregate + upcast registrations
  `Migrate(doc, fromSeq, toSeq)` for serve-time materialization.
- This is the load-bearing part: stamps without additive-evolution
  discipline are decorative.

### 6. Coverage

- Fact: stamped journal rows round-trip the stamp through a pull page.
- Fact: client at lower epoch triggers `add ""` restamp, not diff
  pages.
- Fact: push stamped below server epoch → `contract-upgrade-required`.
- Fact: store migration v1→current preserves replicas/outbox/conflicts
  on a DB built by `EnsureCreated` at the old shape (build the old
  schema literally in the test — `CREATE TABLE` v1 — don't trust
  version-number shortcuts).
- Fuzz seed: epoch transition mid-session on an interrupted link.
