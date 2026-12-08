import assert from "node:assert/strict";
import { mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { open } from "../src/index.ts";
import "../src/vault.ts";

// A real Vault answers a refused token with 403; a proxy in front of it may answer 401.
test("vault treats a 401 on a read like a 403: one fresh sign-in, then denied", async () => {
  const tokenFile = join(mkdtempSync(join(tmpdir(), "kleidouchos-")), "token");
  writeFileSync(tokenFile, "SENTINEL-token-1");
  let reads = 0;
  const fetch = async (u: string | URL | Request) => {
    if (String(u).includes("/login"))
      return new Response('{"auth":{"client_token":"SENTINEL-token-2"}}');
    reads++;
    return new Response("{}", { status: 401 });
  };
  const store = open({
    provider: "vault",
    address: "http://vault.invalid",
    auth: { method: "kubernetes", role: "r", tokenFile },
    fetch,
  });
  await assert.rejects(store.get("myapp/db"), { kind: "denied" });
  assert.equal(reads, 2);
});
