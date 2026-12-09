import assert from "node:assert/strict";
import { test } from "node:test";
import { cached, open, register } from "../src/index.ts";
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
