export type ErrorKind =
  | "not_found"
  | "denied"
  | "unavailable"
  | "invalid_value"
  | "unsupported"
  | "unknown_provider"
  | "invalid_config";

/** Every failure kleidouchos reports. Messages never hold a secret's value or a token. */
export class KleidouchosError extends Error {
  readonly kind: ErrorKind;
  constructor(kind: ErrorKind, message: string, options?: ErrorOptions) {
    super(message, options);
    this.name = "KleidouchosError";
    this.kind = kind;
  }
}

export class Secret {
  readonly #bytes: Uint8Array;
  constructor(bytes: Uint8Array) {
    this.#bytes = bytes.slice();
  }

  /** The value as stored. */
  bytes(): Uint8Array {
    return this.#bytes.slice();
  }

  /** The value as a map of strings; anything but a JSON object of strings is `invalid_value`. */
  fields(): Record<string, string> {
    let v: unknown;
    try {
      v = JSON.parse(
        new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(
          this.#bytes,
        ),
      );
    } catch {
      throw new KleidouchosError(
        "invalid_value",
        "the value is not a JSON object of strings",
      );
    }
    if (
      v === null ||
      typeof v !== "object" ||
      Array.isArray(v) ||
      Object.values(v).some((x) => typeof x !== "string")
    )
      throw new KleidouchosError(
        "invalid_value",
        "the value is not a JSON object of strings",
      );
    return { ...(v as Record<string, string>) };
  }
}

export type CallOptions = {
  /** Stops the call when aborted. It only cancels: the limit below still applies. */
  signal?: AbortSignal;
  /** The caller's own limit in milliseconds, in place of the 10 seconds a call gives up after. */
  timeoutMs?: number;
};

export type GetOptions = CallOptions & {
  /** Skip any cache. */
  fresh?: boolean;
  /** `previous` reads the value the secret had before its last change; never cached. */
  version?: "current" | "previous";
};

export interface Store {
  get(name: string, options?: GetOptions): Promise<Secret>;
  /** Stores `value`: bytes, a string as its UTF-8, or fields as their JSON object. */
  set(
    name: string,
    value: Uint8Array | string | Record<string, string>,
    options?: CallOptions,
  ): Promise<void>;
  /** Removes the secret; a name the store does not hold is not an error. */
  delete(name: string, options?: CallOptions): Promise<void>;
  /** Every name that begins with `prefix` (by default, every name), sorted by their UTF-8 bytes. */
  list(prefix?: string, options?: CallOptions): Promise<string[]>;
}

/** The plain-data configuration: `provider` picks the provider, the rest is the provider's own. */
export type Config = { provider?: unknown; [setting: string]: unknown };

/**
 * What a provider implements: `open` guarantees a `signal` and a non-empty name. A call it leaves
 * out is `unsupported`; `list` may return names beyond the prefix, as `open` filters and sorts them.
 * `previous` reads the value before the last change; `get` always reads the current one.
 */
export interface Provider {
  get(
    name: string,
    options: { fresh?: boolean; signal: AbortSignal },
  ): Promise<Secret>;
  set?(
    name: string,
    value: Uint8Array,
    options: { signal: AbortSignal },
  ): Promise<void>;
  delete?(name: string, options: { signal: AbortSignal }): Promise<void>;
  list?(prefix: string, options: { signal: AbortSignal }): Promise<string[]>;
  previous?(name: string, options: { signal: AbortSignal }): Promise<Secret>;
}

export type Factory = (config: Config) => Provider;

const providers = new Map<string, Factory>();

/** Adds a provider, so another store can be supported without changing kleidouchos. */
export function register(id: string, factory: Factory): void {
  providers.set(id, factory);
}

const defaultLimitMs = 10_000;

function stopWhen<T>(read: Promise<T>, signal: AbortSignal): Promise<T> {
  return new Promise((resolve, reject) => {
    const stop = () => reject(signal.reason);
    signal.addEventListener("abort", stop, { once: true });
    read
      .then(resolve, reject)
      .finally(() => signal.removeEventListener("abort", stop));
  });
}

const unsupported = (call: string) =>
  new KleidouchosError("unsupported", `the provider does not do ${call}`);

const emptyName = () =>
  new KleidouchosError("not_found", "a secret's name is empty");

/** Runs a call under the caller's signal and limit, or the 10 seconds, as `get` does. */
function limited<T>(
  options: CallOptions,
  call: (signal: AbortSignal) => Promise<T>,
): Promise<T> {
  const limit = AbortSignal.timeout(options.timeoutMs ?? defaultLimitMs);
  const signal = options.signal
    ? AbortSignal.any([options.signal, limit])
    : limit;
  signal.throwIfAborted();
  return stopWhen(call(signal), signal);
}

export function open(config: Config): Store {
  const id = config.provider;
  if (typeof id !== "string" || id === "")
    throw new KleidouchosError("invalid_config", "provider is missing");
  const factory = providers.get(id);
  if (!factory)
    throw new KleidouchosError(
      "unknown_provider",
      `no provider is registered as ${id}`,
    );
  const inner = factory(config);
  return {
    async get(name, options = {}) {
      return limited(options, (signal) => {
        if (name === "") throw emptyName();
        const { version = "current", ...rest } = options;
        if (version === "current") return inner.get(name, { ...rest, signal });
        if (version !== "previous")
          throw new KleidouchosError(
            "unsupported",
            `no version is named ${version}`,
          );
        if (!inner.previous) throw unsupported("previous");
        return inner.previous(name, { signal });
      });
    },
    async set(name, value, options = {}) {
      return limited(options, (signal) => {
        if (name === "") throw emptyName();
        if (!inner.set) throw unsupported("set");
        const bytes =
          value instanceof Uint8Array
            ? value
            : new TextEncoder().encode(
                typeof value === "string" ? value : JSON.stringify(value),
              );
        return inner.set(name, bytes, { signal });
      });
    },
    async delete(name, options = {}) {
      return limited(options, (signal) => {
        if (name === "") throw emptyName();
        if (!inner.delete) throw unsupported("delete");
        return inner.delete(name, { signal });
      });
    },
    async list(prefix = "", options = {}) {
      return limited(options, async (signal) => {
        if (!inner.list) throw unsupported("list");
        return (await inner.list(prefix, { signal }))
          .filter((name) => name.startsWith(prefix))
          .sort(byUtf8);
      });
    },
  };
}

/** UTF-8 byte order, which is code point order; JavaScript's own sort compares UTF-16 code units. */
function byUtf8(a: string, b: string): number {
  return Buffer.compare(Buffer.from(a), Buffer.from(b));
}

/**
 * Wraps a store so a read within `ttlMs` of an earlier one is served from memory. `fresh` always
 * passes through. `set` and `delete` pass through and drop the name; `list` and a read of `previous`
 * pass through. A call the wrapped store lacks is `unsupported`.
 */
export function cached(
  store: Pick<Store, "get"> & Partial<Omit<Store, "get">>,
  ttlMs: number,
): Store {
  const entries = new Map<string, { secret: Secret; until: number }>();
  // Bumped by each set and delete: a read that one overtook keeps its value out of the cache.
  let changes = 0;
  return {
    async get(name, options = {}) {
      // Any version but the current one, so an unknown one reaches the store and is unsupported.
      if ((options.version ?? "current") !== "current")
        return store.get(name, options);
      const hit = entries.get(name);
      if (!options.fresh && hit && hit.until > Date.now()) return hit.secret;
      const seen = changes;
      const secret = await store.get(name, options);
      if (changes === seen)
        entries.set(name, { secret, until: Date.now() + ttlMs });
      return secret;
    },
    async set(name, value, options) {
      if (!store.set) throw unsupported("set");
      try {
        await store.set(name, value, options);
      } finally {
        changes++;
        entries.delete(name);
      }
    },
    async delete(name, options) {
      if (!store.delete) throw unsupported("delete");
      try {
        await store.delete(name, options);
      } finally {
        changes++;
        entries.delete(name);
      }
    },
    async list(prefix, options) {
      if (!store.list) throw unsupported("list");
      return store.list(prefix, options);
    },
  };
}

const defaultIntervalMs = 60_000;

/**
 * Follows a secret: reads it with `fresh` at once, then `intervalMs` (default 60 seconds; zero or
 * less means the default) after each read ended, and gives the first outcome and each change: a
 * `Secret`, or `null` when the store does not hold it. A read that is `unavailable` or stopped at
 * its limit gives nothing; any other error is thrown and ends it. Aborting `signal`, or leaving the
 * loop, stops it without an error.
 */
export async function* watch(
  store: Pick<Store, "get">,
  name: string,
  {
    intervalMs = 0,
    signal,
  }: { intervalMs?: number; signal?: AbortSignal } = {},
): AsyncGenerator<Secret | null, void, undefined> {
  const interval = intervalMs > 0 ? intervalMs : defaultIntervalMs;
  // The bytes last given, null for not_found, undefined before the first.
  let last: Uint8Array | null | undefined;
  for (;;) {
    let secret: Secret | null | undefined;
    try {
      secret = await store.get(name, { fresh: true, signal });
    } catch (err) {
      if (signal?.aborted) return;
      if (err instanceof KleidouchosError && err.kind === "not_found")
        secret = null;
      else if (
        !(err instanceof KleidouchosError && err.kind === "unavailable") &&
        (err as Error)?.name !== "TimeoutError"
      )
        throw err;
    }
    const ended = performance.now();
    if (secret !== undefined) {
      const bytes = secret === null ? null : secret.bytes();
      const same =
        bytes === null || last == null
          ? bytes === last
          : Buffer.compare(bytes, last) === 0;
      if (!same) {
        last = bytes;
        yield secret;
      }
    }
    // Measured from the read's end, however long the caller took to ask for the next event.
    if (!(await pause(ended + interval - performance.now(), signal))) return;
  }
}

/** Waits `ms`, cut short when `signal` aborts; false if it has. */
function pause(ms: number, signal?: AbortSignal): Promise<boolean> {
  return new Promise((resolve) => {
    if (signal?.aborted) return resolve(false);
    const done = () => {
      clearTimeout(timer);
      signal?.removeEventListener("abort", done);
      resolve(!signal?.aborted);
    };
    const timer = setTimeout(done, ms);
    signal?.addEventListener("abort", done, { once: true });
  });
}
