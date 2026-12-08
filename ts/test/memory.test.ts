import "../src/memory.ts";
import { bytesOf, conformance, merge } from "./runner.ts";

conformance("memory", async (c) => {
  const secrets: Record<string, Uint8Array> = {};
  for (const [k, v] of Object.entries(c.seed ?? {})) secrets[k] = bytesOf(v);
  return {
    config: merge({ provider: "memory", secrets }, c.config),
    async set(values) {
      for (const [k, v] of Object.entries(values)) secrets[k] = bytesOf(v);
    },
    async close() {},
  };
});
