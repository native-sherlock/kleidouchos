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
