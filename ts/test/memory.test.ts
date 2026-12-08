import assert from "node:assert/strict";
import { test } from "node:test";
import { open } from "../src/index.ts";
import "../src/memory.ts";
import { bytesOf, conformance, merge } from "./runner.ts";

conformance("memory", async (c) => {
  const values: Record<string, Uint8Array> = {};
  for (const [k, v] of Object.entries(c.seed ?? {})) values[k] = bytesOf(v);
  return {
    config: merge({ provider: "memory", values }, c.config),
    async set(more) {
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
