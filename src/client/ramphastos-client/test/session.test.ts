import { afterEach, beforeEach, expect, test, vi } from "vitest";
import type { HubConnection } from "@microsoft/signalr";
import { RamphastosSession } from "../src/session.js";

// TS `private` is compile-time only — the tests drive the session's
// transport lifecycle directly instead of standing up a real HubConnection.
type SentMessage = Record<string, unknown>;
type SessionInternals = {
  _state: string;
  transportClosed(err?: Error): void;
  dispatch(m: SentMessage): void;
};
const internals = (s: RamphastosSession): SessionInternals =>
  s as unknown as SessionInternals;
const SessionCtor = RamphastosSession as unknown as new (
  conn: HubConnection,
) => RamphastosSession;

function stubSession(sendFail?: string) {
  const sent: SentMessage[] = [];
  const conn = {
    send: (_method: string, msg: SentMessage) => {
      sent.push(msg);
      return sendFail
        ? Promise.reject(new Error(sendFail))
        : Promise.resolve();
    },
    start: () => Promise.resolve(),
    stop: () => Promise.resolve(),
  } as unknown as HubConnection;
  const session = new SessionCtor(conn);
  internals(session)._state = "ready";
  return { session, sent };
}

const invokes = (sent: SentMessage[]) =>
  sent.filter((m) => m.type === "invoke");
const respond = (session: RamphastosSession, env: SentMessage, value: unknown) =>
  internals(session).dispatch({ v: 1, type: "result", ref: env.id, value });

beforeEach(() => vi.useFakeTimers());
afterEach(() => vi.useRealTimers());

test("a storm coalesces to one send carrying the latest args", async () => {
  const { session, sent } = stubSession();
  const p1 = session.invokeCoalesced("resize", "/vm/claim", [{ w: 100 }], 10);
  const p2 = session.invokeCoalesced("resize", "/vm/claim", [{ w: 200 }], 10);
  const p3 = session.invokeCoalesced("resize", "/vm/claim", [{ w: 300 }], 10);
  await vi.advanceTimersByTimeAsync(30);
  const sent_ = invokes(sent);
  expect(sent_).toHaveLength(1);
  expect(sent_[0].args).toEqual([{ w: 300 }]);
  respond(session, sent_[0], "ok");
  // All callers in the window share the single send's result.
  await expect(Promise.all([p1, p2, p3])).resolves.toEqual(["ok", "ok", "ok"]);
});

test("distinct keys are independent windows", async () => {
  const { session, sent } = stubSession();
  void session.invokeCoalesced("a", "/vm/x", [1], 10);
  void session.invokeCoalesced("b", "/vm/y", [2], 10);
  await vi.advanceTimersByTimeAsync(30);
  const sent_ = invokes(sent);
  expect(sent_).toHaveLength(2);
  expect(sent_.map((m) => m.path).sort()).toEqual(["/vm/x", "/vm/y"]);
});

test("a call during an in-flight send opens a new window", async () => {
  const { session, sent } = stubSession();
  void session.invokeCoalesced("k", "/vm/p", ["v1"], 10);
  await vi.advanceTimersByTimeAsync(30); // first send in flight, unresponded
  void session.invokeCoalesced("k", "/vm/p", ["v2"], 10);
  await vi.advanceTimersByTimeAsync(30);
  const sent_ = invokes(sent);
  expect(sent_).toHaveLength(2);
  expect(sent_[0].args).toEqual(["v1"]);
  expect(sent_[1].args).toEqual(["v2"]);
});

test("transport close rejects waiters and suppresses the send", async () => {
  const { session, sent } = stubSession();
  const p = session.invokeCoalesced("resize", "/vm/claim", [{ w: 1 }], 10);
  const rejected = expect(p).rejects.toMatchObject({
    body: { code: "connection_closed" },
  });
  internals(session).transportClosed(new Error("socket died"));
  await rejected;
  await vi.advanceTimersByTimeAsync(30); // the window's timer has now fired
  expect(invokes(sent)).toEqual([]);
});

test("a closed window's orphaned timer sends nothing after reconnect", async () => {
  const { session, sent } = stubSession();
  const p = session.invokeCoalesced("resize", "/vm/claim", [{ w: 1 }], 10);
  const rejected = expect(p).rejects.toBeDefined();
  internals(session).transportClosed(new Error("socket died"));
  await rejected;
  // The socket comes back before the orphaned timer fires — the send must
  // still be suppressed: its only caller was already rejected.
  internals(session)._state = "ready";
  await vi.advanceTimersByTimeAsync(30);
  expect(invokes(sent)).toEqual([]);
});

test("a failed send rejects all callers in the window", async () => {
  const { session } = stubSession("boom");
  const p1 = session.invokeCoalesced("k", "/vm/p", [1], 10);
  const p2 = session.invokeCoalesced("k", "/vm/p", [2], 10);
  const e1 = expect(p1).rejects.toMatchObject({
    body: { code: "send_failed" },
  });
  const e2 = expect(p2).rejects.toMatchObject({
    body: { code: "send_failed" },
  });
  await vi.advanceTimersByTimeAsync(30);
  await Promise.all([e1, e2]);
});

test("rejects immediately when the session is not ready", async () => {
  const { session, sent } = stubSession();
  internals(session)._state = "closed";
  await expect(session.invokeCoalesced("k", "/vm/p", [], 10)).rejects.toBeDefined();
  await vi.advanceTimersByTimeAsync(30);
  expect(invokes(sent)).toEqual([]);
});
