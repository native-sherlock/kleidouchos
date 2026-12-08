import assert from "node:assert/strict";
import { mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { open } from "../src/index.ts";
import "../src/vault.ts";

// A stand-in Vault whose first sign-in hangs until the read making it stops; later ones answer.
function standIn() {
  const tokenFile = join(mkdtempSync(join(tmpdir(), "kleidouchos-")), "token");
  writeFileSync(tokenFile, "SENTINEL-token-1");
  let logins = 0;
  let started: () => void = () => {};
  const loginStarted = new Promise<void>((r) => {
    started = r;
  });
  const fetch = async (u: string | URL | Request, init?: RequestInit) => {
    if (!String(u).includes("/login"))
      return new Response('{"data":{"data":{"password":"SENTINEL-value"}}}');
    if (++logins > 1)
      return new Response('{"auth":{"client_token":"SENTINEL-token-2"}}');
    started();
    const signal = init?.signal as AbortSignal;
    return new Promise<Response>((_, reject) =>
      signal.addEventListener("abort", () => reject(signal.reason), {
        once: true,
      }),
    );
  };
  const store = open({
    provider: "vault",
    address: "http://vault.invalid",
    auth: { method: "kubernetes", role: "r", tokenFile },
    fetch,
  });
  return { store, loginStarted, logins: () => logins };
}

test("vault: a read waiting for a shared sign-in stops at its own signal", async () => {
  const { store, loginStarted } = standIn();
  const signer = new AbortController();
  const waiter = new AbortController();
  const first = store.get("myapp/db", { signal: signer.signal });
  const second = store.get("myapp/db", { signal: waiter.signal });
  await loginStarted;
  waiter.abort();
  await assert.rejects(second, { name: "AbortError" });
  signer.abort();
  await assert.rejects(first, { name: "AbortError" });
});

test("vault: when the read signing in is cancelled, a read waiting for it signs in itself", async () => {
  const { store, loginStarted, logins } = standIn();
  const signer = new AbortController();
  const first = store.get("myapp/db", { signal: signer.signal });
  const second = store.get("myapp/db");
  await loginStarted;
  signer.abort();
  await assert.rejects(first, { name: "AbortError" });
  assert.deepEqual((await second).fields(), { password: "SENTINEL-value" });
  assert.equal(logins(), 2);
});
