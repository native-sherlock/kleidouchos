export type ErrorKind =
  | "not_found"
  | "denied"
  | "unavailable"
  | "invalid_value"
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

export type GetOptions = {
  /** Skip any cache. */
  fresh?: boolean;
  /** Stops the read when aborted. It only cancels: the limit below still applies. */
  signal?: AbortSignal;
  /** The caller's own limit in milliseconds, in place of the 10 seconds a read gives up after. */
  timeoutMs?: number;
};

export interface Store {
  get(name: string, options?: GetOptions): Promise<Secret>;
}

/** The plain-data configuration: `provider` picks the provider, the rest is the provider's own. */
export type Config = { provider?: unknown; [setting: string]: unknown };

/** What a provider implements: `open` guarantees a `signal` and a non-empty name. */
export interface Provider {
  get(
    name: string,
    options: { fresh?: boolean; signal: AbortSignal },
  ): Promise<Secret>;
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
      const limit = AbortSignal.timeout(options.timeoutMs ?? defaultLimitMs);
      const signal = options.signal
        ? AbortSignal.any([options.signal, limit])
        : limit;
      signal.throwIfAborted();
      if (name === "")
        throw new KleidouchosError("not_found", "a secret's name is empty");
      return stopWhen(inner.get(name, { ...options, signal }), signal);
    },
  };
}

/** Wraps a store so a read within `ttlMs` of an earlier one is served from memory. `fresh` always passes through. */
export function cached(store: Store, ttlMs: number): Store {
  const entries = new Map<string, { secret: Secret; until: number }>();
  return {
    async get(name, options = {}) {
      const hit = entries.get(name);
      if (!options.fresh && hit && hit.until > Date.now()) return hit.secret;
      const secret = await store.get(name, options);
      entries.set(name, { secret, until: Date.now() + ttlMs });
      return secret;
    },
  };
}
