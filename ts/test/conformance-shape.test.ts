import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import { test } from "node:test";

const dir = new URL("../../conformance/", import.meta.url);
const files = readdirSync(dir).filter((f) => f.endsWith(".json"));
const cases = files.flatMap(
  (f) => JSON.parse(readFileSync(new URL(f, dir), "utf8")).cases,
);

const providers = [
  "vault",
  "openbao",
  "aws-secrets-manager",
  "file",
  "memory",
  "memory-read-only",
];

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
  "file:symlink-outside",
  "file:symlink-inside",
  "vault:name-segments",
  "aws:deleted",
  "caller-limit",
  "cancel-only-signal",
  "vault:address",
  "vault:mount-segments",
  "file:missing-dir",
  "memory:values-optional",
  "open:empty-name",
  "name:nul",
  "fields:invalid-utf8",
  "vault:auth-path",
  "vault:name-encoding",
  "file:dir-not-a-directory",
  "set",
  "set:fields",
  "delete",
  "delete:missing",
  "list",
  "list:prefix",
  "list:sorted",
  "error:unsupported",
  "cached:write",
  "file:set",
  "file:modes",
  "file:delete",
  "file:read-only",
  "file:list",
  "file:dot-dot-entries",
  "version:previous",
  "vault:previous",
  "aws:previous",
  "memory:previous",
];

test("each case has a name, providers and tags", () => {
  assert.ok(cases.length > 0);
  const names = new Set<string>();
  for (const c of cases) {
    assert.equal(typeof c.name, "string");
    assert.ok(!names.has(c.name));
    names.add(c.name);
    assert.ok(c.providers.length > 0);
    for (const p of c.providers) assert.ok(providers.includes(p));
    assert.ok(c.covers.length > 0);
    assert.ok(Array.isArray(c.steps) || c.expectOpen !== undefined);
  }
});

test("every checkable rule of the specification has a case", () => {
  const covered = new Set(cases.flatMap((c) => c.covers));
  assert.deepEqual(
    required.filter((t) => !covered.has(t)),
    [],
  );
});
