/**
 * ramphastos-sync-client — thin host-selection bridge for durable sync.
 *
 * All sync semantics (outbox, page apply, merge, conflict queue) live in the
 * .NET client engine; this bridge only decides WHICH host to talk to and
 * forwards calls:
 *
 *   remote   — the /sync/* endpoints on the WAN server
 *   sidecar  — the same endpoints on the local Tauri sidecar's API
 *   embedded — a Capacitor/native bridge object the host app provides
 *
 * Message shapes mirror docs/durable-sync.md §6; they are declared structurally
 * here so the bridge never reimplements the wire contract.
 */

export interface JsonPatchOp {
  op: "add" | "remove" | "replace" | "move" | "copy" | "test" | "textpatch";
  path: string;
  value?: unknown;
  from?: string;
}

export interface SyncPullMessage {
  v?: number;
  type?: "sync-pull";
  device: string;
  profile?: number;
  cursor?: number;
  limits?: { ops?: number; bytes?: number };
}

export interface CapabilityOp {
  op: "grant" | "revoke" | "profile-bump" | string;
  scope: string;
  meta?: unknown;
}

export interface PageOp {
  agg: string;
  seq: number;
  diff: JsonPatchOp[];
  scope?: string;
}

export interface SyncPageMessage {
  v: number;
  type: "sync-page";
  profile: number;
  from: number;
  to: number;
  last: boolean;
  capability: CapabilityOp[];
  ops: PageOp[];
}

export interface PushOp {
  id: string;
  agg: string;
  base: number;
  group?: string;
  diff: JsonPatchOp[];
}

export interface SyncPushMessage {
  v?: number;
  type?: "sync-push";
  device: string;
  ops: PushOp[];
}

export interface SyncConflict {
  op: string;
  agg: string;
  base: number;
  current: number;
  theirDiff?: JsonPatchOp[];
  ourDiff?: JsonPatchOp[];
}

export interface SyncResultMessage {
  v: number;
  type: "sync-result";
  acks: string[];
  conflicts: SyncConflict[];
}

export interface SyncProfileInfo {
  version: number;
  scopes: string[];
}

/** A native bridge object supplied by an embedded host (Capacitor & co). */
export interface EmbeddedBridge {
  request(path: string, init?: { method?: string; body?: unknown }): Promise<unknown>;
}

export type SyncHost =
  | { kind: "remote"; url: string }
  | { kind: "sidecar"; url?: string }
  | { kind: "embedded"; bridge: EmbeddedBridge };

const SIDECAR_DEFAULT_URL = "http://127.0.0.1:7979";

export interface SyncBridge {
  pull(msg: SyncPullMessage): Promise<SyncPageMessage>;
  push(msg: SyncPushMessage): Promise<SyncResultMessage>;
  profile(): Promise<SyncProfileInfo>;
  blobLength(id: string): Promise<number>;
  blobChunk(id: string, offset: number, chunk: Uint8Array): Promise<number>;
  blob(id: string): Promise<Uint8Array>;
  compact(aggregate: string): Promise<{ aggregate: string; seq: number }>;
}

/** Resolve the host and return a bridge that forwards every call to it. */
export function createSyncBridge(host: SyncHost): SyncBridge {
  if (host.kind === "embedded") {
    const b = host.bridge;
    return {
      pull: (m) => b.request("/sync/pull", { method: "POST", body: m }) as Promise<SyncPageMessage>,
      push: (m) => b.request("/sync/push", { method: "POST", body: m }) as Promise<SyncResultMessage>,
      profile: () => b.request("/sync/profile") as Promise<SyncProfileInfo>,
      blobLength: async (id) =>
        (await b.request(`/sync/blobs/${id}/length`) as { length: number }).length,
      blobChunk: async (id, offset, chunk) =>
        (await b.request(`/sync/blobs/${id}?offset=${offset}`, {
          method: "PUT",
          body: chunk,
        }) as { length: number }).length,
      blob: (id) => b.request(`/sync/blobs/${id}`) as Promise<Uint8Array>,
      compact: (agg) =>
        b.request(`/sync/compact/${encodeURIComponent(agg)}`, { method: "POST" }) as Promise<{
          aggregate: string;
          seq: number;
        }>,
    };
  }

  const base = (host.kind === "sidecar" ? host.url ?? SIDECAR_DEFAULT_URL : host.url)
    .replace(/\/$/, "");

  const post = async <T>(path: string, body: unknown): Promise<T> => {
    const res = await fetch(`${base}${path}`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(body),
    });
    if (!res.ok) throw new Error(`sync ${path} → ${res.status}`);
    return (await res.json()) as T;
  };

  return {
    pull: (m) => post("/sync/pull", m),
    push: (m) => post("/sync/push", m),
    profile: async () => {
      const res = await fetch(`${base}/sync/profile`);
      if (!res.ok) throw new Error(`sync /profile → ${res.status}`);
      return (await res.json()) as SyncProfileInfo;
    },
    blobLength: async (id) => {
      const res = await fetch(`${base}/sync/blobs/${id}/length`);
      if (!res.ok) throw new Error(`sync blob length → ${res.status}`);
      return ((await res.json()) as { length: number }).length;
    },
    blobChunk: async (id, offset, chunk) => {
      const res = await fetch(`${base}/sync/blobs/${id}?offset=${offset}`, {
        method: "PUT",
        body: chunk as BodyInit,
      });
      if (!res.ok) throw new Error(`sync blob chunk → ${res.status}`);
      return ((await res.json()) as { length: number }).length;
    },
    blob: async (id) => {
      const res = await fetch(`${base}/sync/blobs/${id}`);
      if (!res.ok) throw new Error(`sync blob → ${res.status}`);
      return new Uint8Array(await res.arrayBuffer());
    },
    compact: (agg) =>
      post(`/sync/compact/${encodeURIComponent(agg)}`, undefined),
  };
}
