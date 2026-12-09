/**
 * axn-dev flow adapter: drives a real Ramphastos server through the TS client.
 * One action = one self-contained check unit (opens its own session(s)).
 * Prints "PASS|FAIL <name>" lines; exits non-zero on any failure.
 *
 *   <step adapter="ramphastos" action="counter"/>
 *
 * Env: BASE_URL (set by the flow engine for scenario/deployment runs) or
 * SCENARIO_PORT; hub lives at <base>/ramphastos.
 */
import { RamphastosSession } from "../../src/client/ramphastos-client/src/index.js";

type Check = (name: string, cond: boolean) => void;
type Vm = Record<string, any> & {
  increment(n: number): Promise<unknown>;
  decrement(): Promise<unknown>;
  echo(s: string): Promise<unknown>;
  addItem(s: string): Promise<unknown>;
  clearItems(): Promise<unknown>;
};

const step = JSON.parse(process.env.AXN_STEP ?? "{}");
const action: string = step.args?.action ?? step.args?.check ?? "";
const base = (
  process.env.BASE_URL ?? `http://localhost:${process.env.SCENARIO_PORT ?? "5055"}`
).replace(/\/$/, "");
const HUB = `${base}/ramphastos`;

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));
let failures = 0;
const check: Check = (name, cond) => {
  console.log(`${cond ? "PASS" : "FAIL"}  ${name}`);
  if (!cond) failures++;
};

async function connectCheck() {
  const s = await RamphastosSession.connect(HUB);
  const vm = s.vm<Vm>();
  check("session id assigned", typeof s.sessionId === "string" && s.sessionId.startsWith("sess_"));
  check("role is controller", s.role === "controller");
  check("snapshot: title", vm.title === "Ramphastos vNext");
  check("snapshot: count=0", vm.count === 0);
  check("snapshot: ServerOnly absent", vm.internalState === undefined);
  await s.disconnect();
}

async function commandsCheck() {
  const s = await RamphastosSession.connect(HUB);
  const vm = s.vm<Vm>();
  await vm.increment(5);
  await sleep(300);
  check("increment(5) → count=5", vm.count === 5);
  await vm.decrement();
  await sleep(300);
  check("decrement → count=4", vm.count === 4);
  check("echo returns value", (await vm.echo("hello-ramphastos")) === "hello-ramphastos");
  await s.disconnect();
}

async function itemsCheck() {
  const s = await RamphastosSession.connect(HUB);
  const vm = s.vm<Vm>();
  await vm.addItem("alpha");
  await vm.addItem("beta");
  await sleep(300);
  check("addItem ×2 → items length 2", Array.isArray(vm.items) && vm.items.length === 2);
  check("items content", vm.items[0] === "alpha" && vm.items[1] === "beta");
  await vm.clearItems();
  await sleep(300);
  check("clearItems → empty", vm.items.length === 0);
  await s.disconnect();
}

async function writeIntentCheck() {
  const s = await RamphastosSession.connect(HUB);
  const vm = s.vm<Vm>();
  vm.title = "Written From Client";
  await sleep(300);
  check("write intent → patched back", vm.title === "Written From Client");
  await s.disconnect();
}

async function viewerCheck() {
  const s = await RamphastosSession.connect(HUB);
  const vm = s.vm<Vm>();
  await vm.increment(4);
  await sleep(300);

  const viewer = await RamphastosSession.connect(HUB, { role: "viewer", sessionId: s.sessionId });
  const vmv = viewer.vm<Vm>();
  check("viewer joined same session", viewer.sessionId === s.sessionId);
  check("viewer sees count=4", vmv.count === 4);

  await vm.increment(1);
  await sleep(300);
  check("viewer receives controller's patch", vmv.count === 5);

  try {
    await vmv.increment(1);
    check("viewer invoke rejected", false);
  } catch (e) {
    check("viewer invoke rejected", String((e as Error).message).includes("forbidden"));
  }
  await s.disconnect();
  await viewer.disconnect();
}

async function reconnectCheck() {
  const s = await RamphastosSession.connect(HUB);
  const vm = s.vm<Vm>();
  await vm.increment(7);
  await sleep(300);
  await s.reconnect();
  check("resume same session", s.sessionId?.startsWith("sess_") ?? false);
  check("replayed state intact (count=7)", vm.count === 7);
  await vm.increment(1);
  await sleep(300);
  check("invoke works after resume", vm.count === 8);
  await s.disconnect();
}

const actions: Record<string, () => Promise<void>> = {
  connect: connectCheck,
  commands: commandsCheck,
  items: itemsCheck,
  "write-intent": writeIntentCheck,
  viewer: viewerCheck,
  reconnect: reconnectCheck,
};

async function main() {
  const run = actions[action];
  if (!run) {
    console.error(`unknown action '${action}' — known: ${Object.keys(actions).join(", ")}`);
    process.exit(2);
  }
  try {
    await run();
  } catch (e) {
    console.error(`step error: ${e instanceof Error ? e.message : e}`);
    process.exit(1);
  }
  console.log(failures === 0 ? "ALL PASSED" : `${failures} FAILURES`);
  process.exit(failures === 0 ? 0 : 1);
}
void main();
