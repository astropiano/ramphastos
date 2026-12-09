/**
 * IndexedDB backing for IndexedDbSyncStore (Ramphastos.Sync.Client.Browser).
 *
 * The .NET side marshals entities as JSON strings through these functions —
 * same wire convention as the sync messages (camelCase). Four object stores
 * mirror the client tables:
 *
 *   replicas   keyPath "aggregate"
 *   outbox     auto-increment seq, indexes: opId, aggregate
 *   state      keyPath "id" (single row: "default")
 *   conflicts  auto-increment seq, indexes: opId, state
 *
 * Registration on the .NET side: JSHost.ImportAsync("idb", "/idb.js").
 */

const DB_NAME = "ramphastos-sync";
const DB_VERSION = 1;

type StoreName = "replicas" | "outbox" | "state" | "conflicts";
const STORES: StoreName[] = ["replicas", "outbox", "state", "conflicts"];
const AUTO_STORES: ReadonlySet<string> = new Set(["outbox", "conflicts"]);

let _db: Promise<IDBDatabase> | undefined;

function openDb(): Promise<IDBDatabase> {
  return (_db ??= new Promise((resolve, reject) => {
    const req = indexedDB.open(DB_NAME, DB_VERSION);
    req.onupgradeneeded = () => {
      const db = req.result;
      db.createObjectStore("replicas", { keyPath: "aggregate" });
      const outbox = db.createObjectStore("outbox", {
        keyPath: "seq",
        autoIncrement: true,
      });
      outbox.createIndex("opId", "opId");
      outbox.createIndex("aggregate", "aggregate");
      db.createObjectStore("state", { keyPath: "id" });
      const conflicts = db.createObjectStore("conflicts", {
        keyPath: "seq",
        autoIncrement: true,
      });
      conflicts.createIndex("opId", "opId");
      conflicts.createIndex("state", "state");
    };
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  }));
}

function tx<T>(store: StoreName, mode: IDBTransactionMode,
               fn: (s: IDBObjectStore) => IDBRequest<T>): Promise<T> {
  return openDb().then(
    (db) =>
      new Promise<T>((resolve, reject) => {
        const t = db.transaction(store, mode);
        const req = fn(t.objectStore(store));
        req.onsuccess = () => resolve(req.result);
        req.onerror = () => reject(req.error);
        t.onerror = () => reject(t.error);
      }),
  );
}

const asJson = (v: unknown) => JSON.stringify(v);
const parse = (json: string) => JSON.parse(json) as Record<string, unknown>;

// ——— marshalled surface (names mirror the [JSImport] attributes) ———

export async function get(store: StoreName, key: string): Promise<string | null> {
  const v = await tx(store, "readonly", (s) => s.get(key));
  return v === undefined ? null : asJson(v);
}

export async function getAll(store: StoreName): Promise<string> {
  const v = await tx(store, "readonly", (s) => s.getAll());
  return asJson(v);
}

/** Insert or update a JSON entity; returns the record's key (assigned seq
 * for auto-increment stores — IDB injects it into the stored row). */
export async function put(store: StoreName, json: string): Promise<number> {
  const obj = parse(json);
  // Let the key generator assign seq for fresh auto-store rows; the stored
  // row gets the generated key injected at its keyPath.
  if (AUTO_STORES.has(store) && (obj["seq"] === 0 || obj["seq"] === null))
    delete obj["seq"];
  const key = await tx(store, "readwrite", (s) => s.put(obj));
  return key as number;
}

export async function del(store: StoreName, key: string): Promise<void> {
  await tx(store, "readwrite", (s) => s.delete(key));
}

export async function delByIndex(
  store: StoreName, index: string, key: string,
): Promise<void> {
  const db = await openDb();
  await new Promise<void>((resolve, reject) => {
    const t = db.transaction(store, "readwrite");
    const idx = t.objectStore(store).index(index);
    const keysReq = idx.getAllKeys(key);
    keysReq.onsuccess = () => {
      for (const k of keysReq.result) t.objectStore(store).delete(k);
    };
    t.oncomplete = () => resolve();
    t.onerror = () => reject(t.error);
  });
}

export async function byIndex(
  store: StoreName, index: string, key: string,
): Promise<string> {
  const v = await tx(store, "readonly", (s) => s.index(index).getAll(key));
  return asJson(v);
}

// Global registration for [JSImport("idb.*")] lookup.
export const idb = { get, getAll, put, del, delByIndex, byIndex };
