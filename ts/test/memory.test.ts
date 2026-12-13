import assert from "node:assert/strict";
import { test } from "node:test";
import {
  cached,
  KleidouchosError,
  open,
  register,
  Secret,
  watch,
} from "../src/index.ts";
import "../src/memory.ts";
import { bytesOf, conformance, merge } from "./runner.ts";

// A provider written for reading only: memory's get, over the same map.
register("memory-read-only", (config) => ({
  get: open({ ...config, provider: "memory" }).get,
}));

for (const provider of ["memory", "memory-read-only"])
  conformance(provider, async (c) => {
    const values: Record<string, Uint8Array> = {};
    for (const [k, v] of Object.entries(c.seed ?? {})) values[k] = bytesOf(v);
    return {
      config: merge({ provider, values }, c.config),
      async operatorSet(more) {
        for (const [k, v] of Object.entries(more)) values[k] = bytesOf(v);
      },
      async close() {},
    };
  });

test("memory still accepts secrets, the older name of values", async () => {
  const store = open({ provider: "memory", secrets: { "myapp/db": "x" } });
  assert.equal(
    new TextDecoder().decode((await store.get("myapp/db")).bytes()),
    "x",
  );
});

test("cached takes a store with only get, and answers unsupported to the rest", async () => {
  const store = cached({ get: open({ provider: "memory" }).get }, 60_000);
  await assert.rejects(store.set("a", "b"), { kind: "unsupported" });
  await assert.rejects(store.delete("a"), { kind: "unsupported" });
  await assert.rejects(store.list(), { kind: "unsupported" });
});

test("a version other than current or previous is unsupported, through cached too", async () => {
  const store = open({ provider: "memory", values: { a: "x" } });
  const older = { version: "older" as "previous" };
  await assert.rejects(store.get("a", older), { kind: "unsupported" });
  const cache = cached(store, 60_000);
  await cache.get("a");
  await assert.rejects(cache.get("a", older), { kind: "unsupported" });
});

test("memory's previous: a change to the map records none, and a set that replaced nothing leaves none", async () => {
  const values: Record<string, string> = { a: "one" };
  const store = open({ provider: "memory", values });
  const previous = async () =>
    new TextDecoder().decode(
      (await store.get("a", { version: "previous" })).bytes(),
    );
  await store.set("a", "two");
  values.a = "three";
  assert.equal(await previous(), "one");
  delete values.a;
  await store.set("a", "four");
  await assert.rejects(previous(), { kind: "not_found" });
});

const utf8 = (s: string) => new TextEncoder().encode(s);

test("cached keeps no value from a read that a set overtook", async () => {
  let value = "one";
  let reads = 0;
  let release: (secret: Secret) => void = () => {};
  const store = cached(
    {
      get: async () =>
        ++reads === 1
          ? new Promise<Secret>((r) => {
              release = r;
            })
          : new Secret(utf8(value)),
      set: async (_, v) => {
        value = v as string;
      },
    },
    60_000,
  );
  const held = store.get("a");
  await store.set("a", "two");
  release(new Secret(utf8("one")));
  assert.deepEqual((await held).bytes(), utf8("one"));
  assert.deepEqual((await store.get("a")).bytes(), utf8("two"));
  assert.equal(reads, 2);
});

// A read that hangs as a request does: it keeps the process alive until its signal aborts.
const hang = (signal: AbortSignal) =>
  new Promise<Secret>((_, reject) => {
    const open = setInterval(() => {}, 1_000);
    signal.addEventListener(
      "abort",
      () => {
        clearInterval(open);
        reject(signal.reason);
      },
      { once: true },
    );
  });

test("watch reads again after an unavailable read, and gives the value then", async () => {
  let reads = 0;
  const store = {
    async get() {
      if (++reads === 1)
        throw new KleidouchosError("unavailable", "the store is down");
      return new Secret(utf8("x"));
    },
  };
  for await (const secret of watch(store, "a", { intervalMs: 10 })) {
    assert.deepEqual(secret?.bytes(), utf8("x"));
    break;
  }
  assert.equal(reads, 2);
});

test("watch reads again after a read that stopped at its limit", async () => {
  let reads = 0;
  register("hangs-once", () => ({
    get: (_: string, { signal }: { signal: AbortSignal }) =>
      ++reads === 1 ? hang(signal) : Promise.resolve(new Secret(utf8("x"))),
  }));
  const store = open({ provider: "hangs-once" });
  // The 10-second limit, shortened: the read stops the way it does at the limit.
  const short = {
    get: (name: string, o = {}) => store.get(name, { ...o, timeoutMs: 50 }),
  };
  for await (const secret of watch(short, "a", { intervalMs: 10 })) {
    assert.deepEqual(secret?.bytes(), utf8("x"));
    break;
  }
  assert.equal(reads, 2);
});

test("watch's interval of zero or less is the default, 60 seconds, and a stop cuts its wait short", {
  timeout: 5_000,
}, async () => {
  const real = globalThis.setTimeout;
  for (const intervalMs of [0, -1]) {
    const stop = new AbortController();
    const events = watch(
      open({ provider: "memory", values: { a: "x" } }),
      "a",
      { intervalMs, signal: stop.signal },
    );
    await events.next();
    const delays: number[] = [];
    globalThis.setTimeout = ((fn: () => void, ms: number) => {
      delays.push(ms);
      return real(fn, ms);
    }) as typeof setTimeout;
    let waiting: Promise<unknown>;
    try {
      waiting = events.next();
      await new Promise((done) => real(done, 10));
    } finally {
      globalThis.setTimeout = real;
    }
    assert.ok(
      delays.some((ms) => ms > 59_000 && ms <= 60_000),
      `waits ${delays}`,
    );
    stop.abort();
    assert.deepEqual(await waiting, { value: undefined, done: true });
  }
});

test("stopping a watch while it reads ends it without an error", async () => {
  register("hangs", () => ({
    get: (_: string, { signal }: { signal: AbortSignal }) => hang(signal),
  }));
  const stop = new AbortController();
  const events = watch(open({ provider: "hangs" }), "a", {
    signal: stop.signal,
  });
  const first = events.next();
  await new Promise((done) => setTimeout(done, 10));
  stop.abort();
  assert.deepEqual(await first, { value: undefined, done: true });
});
