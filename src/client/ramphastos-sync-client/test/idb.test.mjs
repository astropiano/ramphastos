import "fake-indexeddb/auto";
import { test } from "node:test";
import assert from "node:assert/strict";
import { idb } from "../dist/idb.js";

test("replica round-trip by key", async () => {
  await idb.put("replicas", JSON.stringify({ aggregate: "wo/1", doc: "{}" }));
  const got = JSON.parse(await idb.get("replicas", "wo/1"));
  assert.equal(got.aggregate, "wo/1");
  assert.equal(await idb.get("replicas", "wo/none"), null);
});

test("outbox assigns monotonically increasing seq", async () => {
  const k1 = await idb.put("outbox",
    JSON.stringify({ seq: 0, opId: "c-1", aggregate: "wo/1" }));
  const k2 = await idb.put("outbox",
    JSON.stringify({ seq: 0, opId: "c-2", aggregate: "wo/2" }));
  assert.ok(Number(k2) > Number(k1), `assigned keys must increase (${k1} → ${k2})`);

  const all = JSON.parse(await idb.getAll("outbox"));
  assert.equal(all.length, 2);
  assert.equal(all.find((o) => o.opId === "c-1").seq, Number(k1),
    "the generated key lands on the stored row's keyPath");
});

test("delByIndex removes every matching row", async () => {
  await idb.delByIndex("outbox", "opId", "c-1");
  const all = JSON.parse(await idb.getAll("outbox"));
  assert.deepEqual(all.map((o) => o.opId), ["c-2"]);
});

test("byIndex returns matching rows for resolve lookups", async () => {
  const id = await idb.put("conflicts",
    JSON.stringify({ seq: 0, opId: "c-9", state: "conflicted" }));
  const rows = JSON.parse(await idb.byIndex("conflicts", "opId", "c-9"));
  assert.equal(rows.length, 1);
  assert.equal(rows[0].seq, Number(id));

  // Re-put with the assigned seq updates in place — no duplicate.
  rows[0].state = "resolved";
  rows[0].outcome = "theirs";
  await idb.put("conflicts", JSON.stringify(rows[0]));
  const after = JSON.parse(await idb.getAll("conflicts"));
  assert.equal(after.length, 1);
  assert.equal(after[0].state, "resolved");
});

test("state store upserts the single row", async () => {
  await idb.put("state", JSON.stringify({ id: "default", cursorSeq: 5 }));
  await idb.put("state", JSON.stringify({ id: "default", cursorSeq: 9 }));
  const all = JSON.parse(await idb.getAll("state"));
  assert.equal(all.length, 1);
  assert.equal(all[0].cursorSeq, 9);
});

test("delete removes by key", async () => {
  await idb.del("replicas", "wo/1");
  assert.equal(await idb.get("replicas", "wo/1"), null);
});
