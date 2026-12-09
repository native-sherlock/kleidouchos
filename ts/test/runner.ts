// Runs the cases in ../../conformance against one store, through a fixture the caller supplies.
import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import { test } from "node:test";
import {
  type CallOptions,
  type Config,
  cached,
  KleidouchosError,
  open,
  type Secret,
  type Store,
  watch,
} from "../src/index.ts";

type Value = string | { base64: string };
type Expect = {
  ok?: boolean;
  names?: string[];
  mode?: string;
  bytes?: string;
  base64?: string;
  fields?: Record<string, string>;
  error?: string;
  fieldsError?: string;
  stopped?: boolean;
  elapsedMs?: { min: number; max: number };
  signins?: number;
  none?: boolean;
  ended?: string;
};
type Step = {
  get?: string;
  version?: "previous";
  fresh?: boolean;
  signal?: "cancelled" | "idle";
  limitMs?: number;
  concurrent?: number;
  expect?: Expect;
  set?: string;
  value?: Value | { fields: Record<string, string> };
  delete?: string;
  list?: string;
  fileMode?: string;
  operator_set?: Record<string, Value>;
  operator_delete?: string;
  revoke_token?: boolean;
  watch?: string;
  intervalMs?: number;
  next?: Expect;
  withinMs?: number;
  stop_watch?: boolean;
};
export type Case = {
  name: string;
  providers: string[];
  covers: string[];
  config?: Record<string, unknown>;
  seed?: Record<string, Value>;
  outside?: Record<string, Value>;
  readOnly?: boolean;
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
  /** A prefix of the case's own on every name and `list` prefix the steps call with, taken off the names `list` returns. The fixture puts it on the names it writes itself. */
  namespace?: string;
  operatorSet(values: Record<string, Value>): Promise<void>;
  revokeToken?(): Promise<void>;
  operatorDelete?(name: string): Promise<void>;
  signins?(): number;
  /** `file` only: the permission bits of a path relative to `dir`, in octal, such as `0600`. */
  fileMode?(path: string): Promise<string>;
  /** Checks the store after the steps, such as the files outside `dir`. */
  afterSteps?(): Promise<void>;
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
      // Stops the case's watch, at its stop_watch step or when the case ends.
      const stopWatch = new AbortController();
      try {
        await run(c, fx, logs, stopWatch);
        await fx.afterSteps?.();
      } finally {
        stopWatch.abort();
        Object.assign(console, saved);
        await fx.close();
      }
    });
  }
}

async function run(
  c: Case,
  fx: Fixture,
  logs: string[],
  stopWatch: AbortController,
) {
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
  const ns = fx.namespace ?? "";
  // An empty name stays empty, so the empty-name rule is what a step tests.
  const named = (name: string) => (name === "" ? name : ns + name);
  // The case's one watch, and the pull a `none` step leaves pending for the next `next`.
  let events: AsyncIterator<Secret | null> | undefined;
  let pending: Promise<Event> | undefined;
  const pull = async (ms: number) => {
    assert.ok(events, "no watch started");
    pending ??= events.next().then(
      (r) => ({ r }),
      (e) => ({ e }),
    );
    const event = await within(pending, ms);
    if (event) pending = undefined;
    return event;
  };
  for (const step of c.steps ?? []) {
    const expect = step.expect ?? step.next ?? {};
    const call = <T>(
      work: (options: CallOptions) => Promise<T>,
      check: (result: T) => void = () => {},
    ) => expectCall(step, logs, work, check);
    if (step.operator_set) await fx.operatorSet(step.operator_set);
    else if (step.operator_delete !== undefined)
      await fx.operatorDelete?.(step.operator_delete);
    else if (step.revoke_token) await fx.revokeToken?.();
    else if (step.watch !== undefined)
      events = watch(s, named(step.watch), {
        intervalMs: step.intervalMs,
        signal: stopWatch.signal,
      });
    else if (step.next) {
      const event = await pull(step.withinMs ?? 5000);
      if (!event) assert.ok(expect.none, "the watch gave no event in time");
      else if ("e" in event) {
        assert.ok(expect.ended, `the watch ended: ${event.e}`);
        assertNoSecret(event.e, logs);
        assert.ok(event.e instanceof KleidouchosError, `${event.e}`);
        assert.equal(event.e.kind, expect.ended);
        const end = await pull(1000);
        assert.ok(end && "r" in end && end.r.done, "the watch did not end");
      } else {
        assert.ok(!expect.none, "the watch gave an event");
        assert.ok(!event.r.done, "the watch ended");
        assert.equal(expect.ended, undefined, "the watch should have ended");
        if (event.r.value === null) assert.equal(expect.error, "not_found");
        else {
          assert.equal(expect.error, undefined, `expected ${expect.error}`);
          checkSecret(event.r.value, expect, logs);
        }
      }
      assertNoSecret(undefined, logs);
    } else if (step.stop_watch) {
      stopWatch.abort();
      const event = await pull(1000);
      assert.ok(event, "the watch did not end within a second");
      assert.ok("r" in event && event.r.done, "the watch did not end cleanly");
    } else if (step.fileMode !== undefined)
      assert.equal(await fx.fileMode?.(step.fileMode), expect.mode);
    else if (step.set !== undefined) {
      const { set: name, value = "" } = step;
      await call((o) =>
        s.set(
          named(name),
          typeof value === "string"
            ? value
            : "fields" in value
              ? value.fields
              : bytesOf(value),
          o,
        ),
      );
    } else if (step.delete !== undefined) {
      const name = named(step.delete);
      await call((o) => s.delete(name, o));
    } else if (step.list !== undefined) {
      const prefix = ns + step.list;
      await call(
        (o) => s.list(prefix, o),
        (names) =>
          assert.deepEqual(
            names.map((n) => n.slice(ns.length)),
            expect.names,
          ),
      );
    } else if (step.get !== undefined) {
      const name = named(step.get);
      const once = () =>
        call(
          (o) =>
            s.get(name, { ...o, fresh: step.fresh, version: step.version }),
          (secret) => checkSecret(secret, expect, logs),
        );
      await Promise.all(Array.from({ length: step.concurrent ?? 1 }, once));
    }
    if (expect.signins !== undefined)
      assert.equal(fx.signins?.(), expect.signins);
  }
}

/** Checks a secret's value against `expect`: its bytes, its fields, or the error `fields()` gives. */
function checkSecret(secret: Secret, expect: Expect, logs: string[]) {
  if (expect.bytes !== undefined || expect.base64 !== undefined) {
    const want = bytesOf(expect.bytes ?? { base64: expect.base64 as string });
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
}

type Event = { r: IteratorResult<Secret | null> } | { e: unknown };

/** `p`'s outcome, or undefined if it takes longer than `ms`. */
function within<T>(p: Promise<T>, ms: number): Promise<T | undefined> {
  return new Promise((resolve, reject) => {
    const timer = setTimeout(resolve, ms);
    p.then(resolve, reject).finally(() => clearTimeout(timer));
  });
}

/** Makes one call as a step says (its signal and limit), and checks how it ended against `expect`. */
async function expectCall<T>(
  step: Step,
  logs: string[],
  work: (options: CallOptions) => Promise<T>,
  check: (result: T) => void,
) {
  const expect = step.expect ?? {};
  const t0 = performance.now();
  const signal =
    step.signal === "cancelled"
      ? AbortSignal.abort()
      : step.signal === "idle"
        ? new AbortController().signal
        : undefined;
  try {
    const result = await work({ signal, timeoutMs: step.limitMs });
    assert.equal(expect.stopped, undefined, "the call should have stopped");
    assert.equal(expect.error, undefined, `expected error ${expect.error}`);
    check(result);
  } catch (err) {
    if (err instanceof assert.AssertionError) throw err;
    assertNoSecret(err, logs);
    if (expect.stopped) {
      assert.match((err as Error).name, /^(AbortError|TimeoutError)$/);
      const ms = performance.now() - t0;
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
}
