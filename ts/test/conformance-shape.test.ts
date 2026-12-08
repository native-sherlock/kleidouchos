import { expect, test } from "bun:test";
import { readdirSync } from "node:fs";

const dir = new URL("../../conformance/", import.meta.url);
const files = readdirSync(dir).filter((f) => f.endsWith(".json"));
const cases = (
  await Promise.all(files.map((f) => Bun.file(new URL(f, dir)).json()))
).flatMap((f) => f.cases);

const providers = ["vault", "openbao", "aws-secrets-manager", "file", "memory"];

// Every rule of the specification a test can check, as a tag a case must carry.
const required = [
  "error:not_found",
  "error:denied",
  "error:unavailable",
  "error:invalid_value",
  "error:unknown_provider",
  "error:invalid_config",
  "fresh",
  "cancellation",
  "default-timeout",
  "fields:object",
  "fields:non-object",
  "fields:non-string-field",
  "file:outside-dir",
  "openbao-alias",
  "vault:one-fresh-sign-in",
  "vault:shared-sign-in",
  "no-secret-in-errors",
];

test("each case has a name, providers and tags", () => {
  expect(cases.length).toBeGreaterThan(0);
  const names = new Set<string>();
  for (const c of cases) {
    expect(typeof c.name).toBe("string");
    expect(names.has(c.name)).toBe(false);
    names.add(c.name);
    expect(c.providers.length).toBeGreaterThan(0);
    for (const p of c.providers) expect(providers).toContain(p);
    expect(c.covers.length).toBeGreaterThan(0);
    expect(Array.isArray(c.steps) || c.expectOpen !== undefined).toBe(true);
  }
});

test("every checkable rule of the specification has a case", () => {
  const covered = new Set(cases.flatMap((c) => c.covers));
  expect(required.filter((t) => !covered.has(t))).toEqual([]);
});
