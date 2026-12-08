// Runs the cases in ../../conformance against one store, through a fixture the caller supplies.
import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import { test } from "node:test";
import {
  type Config,
  cached,
  KleidouchosError,
  open,
  type Store,
} from "../src/index.ts";

type Value = string | { base64: string };
type Expect = {
  bytes?: string;
  base64?: string;
  fields?: Record<string, string>;
  error?: string;
  fieldsError?: string;
  stopped?: boolean;
  elapsedMs?: { min: number; max: number };
  signins?: number;
};
type Step = {
  get?: string;
  fresh?: boolean;
  signal?: "cancelled" | "idle";
  limitMs?: number;
  concurrent?: number;
  expect?: Expect;
  set?: Record<string, Value>;
  delete?: string;
  revoke_token?: boolean;
};
export type Case = {
  name: string;
  providers: string[];
  covers: string[];
  config?: Record<string, unknown>;
  seed?: Record<string, Value>;
  outside?: Record<string, Value>;
  symlinks?: Record<string, string>;
  fileFor?: Record<string, string>;
  token?: string;
  store?: "refuses" | "errors" | "down" | "hangs";
  cached?: { ttlMs: number };
  expectOpen?: { error: string };
  steps?: Step[];
};

/** A store prepared for one case: the configuration to open, and the levers a step may pull. */
export type Fixture = {
  config: Config;
  set(values: Record<string, Value>): Promise<void>;
  revokeToken?(): Promise<void>;
  remove?(name: string): Promise<void>;
  signins?(): number;
  /** Whether `bytes` of `name` can be compared as seeded. Defaults to true. */
  bytesAsSeeded?(name: string): boolean;
  close(): Promise<void>;
};

const dir = new URL("../../conformance/", import.meta.url);
export const cases: Case[] = readdirSync(dir)
  .filter((f) => f.endsWith(".json"))
  .flatMap((f) => JSON.parse(readFileSync(new URL(f, dir), "utf8")).cases);

export function bytesOf(v: Value): Uint8Array {
  return typeof v === "string"
    ? new TextEncoder().encode(v)
    : Buffer.from(v.base64, "base64");
}

/** Merges a case's `config` over the harness's own; null removes a setting. */
export function merge(
  base: Config,
  over: Record<string, unknown> | undefined,
): Config {
  const out: Config = { ...base };
  for (const [k, v] of Object.entries(over ?? {})) {
    if (v === null) delete out[k];
    else if (
      typeof v === "object" &&
      typeof out[k] === "object" &&
      !Array.isArray(v)
    )
      out[k] = merge(out[k] as Config, v as Record<string, unknown>);
    else out[k] = v;
  }
  return out;
}

const marker = /SENTINEL-(value|token)/;

function assertNoSecret(err: unknown, logs: string[]) {
  const e = err as Error;
  assert.doesNotMatch(`${e?.message} ${e?.stack} ${String(e?.cause)}`, marker);
  assert.doesNotMatch(logs.join("\n"), marker);
}

export function conformance(
  store: string,
  prepare: (c: Case) => Promise<Fixture | undefined>,
) {
  for (const c of cases.filter((c) => c.providers.includes(store))) {
    test(`${store}: ${c.name}`, { timeout: 30_000 }, async () => {
      const fx = await prepare(c);
      if (!fx) return;
      const logs: string[] = [];
      const saved = { ...console };
      for (const k of ["log", "info", "warn", "error", "debug"] as const)
        console[k] = (...a: unknown[]) =>
          void logs.push(a.map(String).join(" "));
      try {
        await run(c, fx, logs);
      } finally {
        Object.assign(console, saved);
        await fx.close();
      }
    });
  }
}

async function run(c: Case, fx: Fixture, logs: string[]) {
  let s: Store;
  try {
    s = open(fx.config);
    if (c.cached) s = cached(s, c.cached.ttlMs);
  } catch (err) {
    assert.ok(c.expectOpen, `open failed: ${err}`);
    assert.ok(err instanceof KleidouchosError);
    assert.equal(err.kind, c.expectOpen.error);
    assertNoSecret(err, logs);
    return;
  }
  assert.equal(c.expectOpen, undefined, "open should have failed");
  for (const step of c.steps ?? []) {
    if (step.set) await fx.set(step.set);
    else if (step.delete !== undefined) await fx.remove?.(step.delete);
    else if (step.revoke_token) await fx.revokeToken?.();
    else if (step.get !== undefined) {
      const { get: name, expect = {} } = step;
      const once = async () => {
        const t0 = Date.now();
        const signal =
          step.signal === "cancelled"
            ? AbortSignal.abort()
            : step.signal === "idle"
              ? new AbortController().signal
              : undefined;
        try {
          const secret = await s.get(name, {
            fresh: step.fresh,
            signal,
            timeoutMs: step.limitMs,
          });
          assert.equal(expect.stopped, undefined, "read should have stopped");
          assert.equal(
            expect.error,
            undefined,
            `expected error ${expect.error}`,
          );
          if (expect.bytes !== undefined || expect.base64 !== undefined) {
            const want = bytesOf(
              expect.bytes ?? { base64: expect.base64 as string },
            );
            if (fx.bytesAsSeeded?.(name) === false)
              assert.equal(secret.fields().value, expect.bytes);
            else
              assert.deepEqual(Buffer.from(secret.bytes()), Buffer.from(want));
          }
          if (expect.fields) assert.deepEqual(secret.fields(), expect.fields);
          if (expect.fieldsError) {
            assert.throws(
              () => secret.fields(),
              (err: unknown) => {
                assert.ok(err instanceof KleidouchosError);
                assert.equal(err.kind, expect.fieldsError);
                assertNoSecret(err, logs);
                return true;
              },
            );
          }
        } catch (err) {
          if (err instanceof assert.AssertionError) throw err;
          assertNoSecret(err, logs);
          if (expect.stopped) {
            assert.match((err as Error).name, /^(AbortError|TimeoutError)$/);
            const ms = Date.now() - t0;
            if (expect.elapsedMs) {
              assert.ok(ms >= expect.elapsedMs.min, `stopped after ${ms}ms`);
              assert.ok(ms <= expect.elapsedMs.max, `stopped after ${ms}ms`);
            }
          } else {
            assert.ok(expect.error, `unexpected error: ${err}`);
            assert.ok(
              err instanceof KleidouchosError,
              `not a kleidouchos error: ${err}`,
            );
            assert.equal(err.kind, expect.error);
          }
        }
      };
      await Promise.all(Array.from({ length: step.concurrent ?? 1 }, once));
      if (expect.signins !== undefined)
        assert.equal(fx.signins?.(), expect.signins);
    }
  }
}
