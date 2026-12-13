import assert from "node:assert/strict";
import { mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { open } from "../src/index.ts";
import "../src/vault.ts";

// A key-value store version 2 always names the current version, a whole number from 1.
test("vault's previous is unavailable when the current read names no usable version, and not_found at version 1", async () => {
  const tokenFile = join(mkdtempSync(join(tmpdir(), "kleidouchos-")), "token");
  writeFileSync(tokenFile, "SENTINEL-token-1");
  const previous = (metadata: unknown) =>
    open({
      provider: "vault",
      address: "http://vault.invalid",
      auth: { method: "token", tokenFile },
      fetch: async () =>
        new Response(JSON.stringify({ data: { data: { a: "b" }, metadata } })),
    }).get("myapp/db", { version: "previous" });
  for (const metadata of [
    undefined,
    {},
    { version: null },
    { version: "2" },
    { version: 2.5 },
    { version: true },
    { version: 0 },
    { version: -1 },
  ])
    await assert.rejects(
      previous(metadata),
      { kind: "unavailable" },
      JSON.stringify(metadata),
    );
  await assert.rejects(previous({ version: 1 }), { kind: "not_found" });
});
