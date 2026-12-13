import { readFile } from "node:fs/promises";
import {
  type Config,
  type Factory,
  KleidouchosError,
  register,
  Secret,
} from "./index.ts";

const text = (v: unknown) => typeof v === "string" && v !== "";
// An empty, `.` or `..` part would climb out of its place once fetch normalises the URL.
const climbs = (path: string) =>
  path.split("/").some((s) => s === "" || s === "." || s === "..");
// A mount or a login path names one place as written: not even a percent-encoded dot part, and
// no `?` or `#`, which would end the path.
const plain = (path: string) => !climbs(path) && !/[%?#]/.test(path);
// A `/` at either end is dropped, and nothing left means the default.
const trimmed = (v: unknown, otherwise: string) =>
  typeof v === "string"
    ? v.replace(/^\/+|\/+$/g, "") || otherwise
    : (v ?? otherwise);

/**
 * Vault and OpenBao, which keeps Vault's API. Config: `address`, `mount` (default `secret`; a `/`
 * at either end is dropped), `auth` (`kubernetes` with `role`, `tokenFile`, `path`, default
 * `kubernetes`, as `mount`; or `token` with `tokenFile`), and in code an optional `fetch`. A token the store refuses leads to one
 * fresh sign-in; concurrent calls share it, and each keeps its own signal and limit. `set` takes a
 * JSON object of strings only, as the key-value store holds fields.
 */
const vault: Factory = (config: Config) => {
  const { address, mount: given, auth, fetch: send = fetch } = config;
  const mount = trimmed(given, "secret");
  const bad = (what: string) =>
    new KleidouchosError("invalid_config", `vault: ${what}`);
  if (!text(address)) throw bad("address is missing");
  let base: URL;
  try {
    base = new URL(address as string);
  } catch {
    throw bad("address is not a URL");
  }
  if (base.protocol !== "http:" && base.protocol !== "https:")
    throw bad("address must be an http or https URL");
  // `search` and `hash` are empty for a bare `?` or `#`, which `href` keeps.
  if (/[?#]/.test(base.href))
    throw bad("address must have no query or fragment");
  if (!text(mount)) throw bad("mount must be text");
  if (!plain(mount as string))
    throw bad("mount must have no empty, . or .. part, and no %, ? or #");
  if (typeof auth !== "object" || auth === null) throw bad("auth is missing");
  const {
    method,
    role,
    tokenFile,
    path: givenPath,
  } = auth as Record<string, unknown>;
  const path = trimmed(givenPath, "kubernetes");
  if (method !== "kubernetes" && method !== "token")
    throw bad("auth.method must be kubernetes or token");
  if (!text(tokenFile)) throw bad("auth.tokenFile is missing");
  if (method === "kubernetes" && !text(role)) throw bad("auth.role is missing");
  if (!text(path)) throw bad("auth.path must be text");
  if (!plain(path as string))
    throw bad("auth.path must have no empty, . or .. part, and no %, ? or #");
  if (typeof send !== "function") throw bad("fetch must be a function");
  const call = send as typeof fetch;

  const url = (p: string) =>
    new URL(`v1/${p}`, base.href.replace(/\/?$/, "/")).href;
  const reach = async (u: string, init: RequestInit) => {
    try {
      return await call(u, init);
    } catch (err) {
      if (init.signal?.aborted) throw init.signal.reason;
      throw new KleidouchosError(
        "unavailable",
        "the store could not be reached",
        { cause: err },
      );
    }
  };

  async function signIn(signal: AbortSignal): Promise<string> {
    const file = (
      await readFile(tokenFile as string, "utf8").catch(() => {
        throw new KleidouchosError(
          "invalid_config",
          "vault: auth.tokenFile cannot be read",
        );
      })
    ).trim();
    if (method === "token") return file;
    const res = await reach(url(`auth/${path}/login`), {
      method: "POST",
      body: JSON.stringify({ role, jwt: file }),
      signal,
    });
    if (res.status === 400 || res.status === 401 || res.status === 403)
      throw new KleidouchosError("denied", "the store refused the sign-in");
    if (!res.ok)
      throw new KleidouchosError(
        "unavailable",
        `the store answered ${res.status}`,
      );
    const token = (await res.json().catch(() => undefined))?.auth?.client_token;
    if (typeof token !== "string")
      throw new KleidouchosError("unavailable", "the sign-in gave no token");
    return token;
  }

  let token: string | undefined;
  let signingIn: { signal: AbortSignal; done: Promise<string> } | undefined;
  // `stale` is the token the caller was refused: one that has since been replaced is not signed in for again.
  async function session(
    stale: string | undefined,
    signal: AbortSignal,
  ): Promise<string> {
    for (;;) {
      if (token !== undefined && token !== stale) return token;
      signingIn ??= {
        signal,
        done: signIn(signal)
          .then((t) => {
            token = t;
            return t;
          })
          .finally(() => {
            signingIn = undefined;
          }),
      };
      const shared = signingIn;
      try {
        return await shared.done;
      } catch (err) {
        // The read signing in stopped, not the store: a waiter still running signs in in its place.
        if (
          shared.signal === signal ||
          signal.aborted ||
          !shared.signal.aborted
        )
          throw err;
      }
    }
  }

  // A name's or folder's path under `<mount>/<kind>/`, each part encoded so none can end or leave it.
  const at = (kind: "data" | "metadata", name: string) =>
    url(
      `${mount}/${kind}/${name.split("/").map(encodeURIComponent).join("/")}`,
    );
  const notFound = () =>
    new KleidouchosError("not_found", "no secret has that name");
  const unavailable = (res: Response) =>
    new KleidouchosError("unavailable", `the store answered ${res.status}`);
  // One call with the current token, and once more after one fresh sign-in if the store refuses it.
  async function ask(
    u: string,
    init: RequestInit & { signal: AbortSignal },
  ): Promise<Response> {
    const as = (t: string) =>
      reach(u, { ...init, headers: { "X-Vault-Token": t } });
    const first = await session(undefined, init.signal);
    let res = await as(first);
    if (res.status === 401 || res.status === 403)
      res = await as(await session(first, init.signal));
    if (res.status === 401 || res.status === 403)
      throw new KleidouchosError("denied", "the store refused the caller");
    return res;
  }

  // A read of one version of a name, as `<mount>/data/<name>` gives it: `data`, with its `metadata`.
  async function read(name: string, query: string, signal: AbortSignal) {
    if (climbs(name)) throw notFound();
    const res = await ask(at("data", name) + query, { signal });
    if (res.status === 404) throw notFound();
    if (!res.ok) throw unavailable(res);
    return (await res.json().catch(() => undefined))?.data;
  }
  const secretOf = (version: { data?: unknown } | undefined) => {
    const data = version?.data;
    if (typeof data !== "object" || data === null) throw notFound();
    return new Secret(new TextEncoder().encode(JSON.stringify(data)));
  };

  return {
    async get(name, { signal }) {
      return secretOf(await read(name, "", signal));
    },
    async previous(name, { signal }) {
      // The current version's number, then the one before it; version 1 has none.
      const n = (await read(name, "", signal))?.metadata?.version;
      if (!Number.isInteger(n) || n < 1)
        throw new KleidouchosError(
          "unavailable",
          "the store's answer names no version of the secret",
        );
      if (n === 1) throw notFound();
      return secretOf(await read(name, `?version=${n - 1}`, signal));
    },
    async set(name, value, { signal }) {
      if (climbs(name)) throw notFound();
      // The key-value store holds fields only: anything else is invalid_value, before any request.
      const data = new Secret(value).fields();
      const res = await ask(at("data", name), {
        method: "POST",
        body: JSON.stringify({ data }),
        signal,
      });
      if (!res.ok) throw unavailable(res);
    },
    async delete(name, { signal }) {
      if (climbs(name)) throw notFound();
      // The metadata, so every version goes for good.
      const res = await ask(at("metadata", name), { method: "DELETE", signal });
      if (!res.ok && res.status !== 404) throw unavailable(res);
    },
    async list(prefix, { signal }) {
      // From the folder the prefix is in; `open` filters the names and sorts them.
      const start = prefix.slice(0, prefix.lastIndexOf("/") + 1);
      // A folder with an empty or dot part is refused, as a name with one is.
      if (start !== "" && climbs(start.slice(0, -1))) return [];
      const names: string[] = [];
      const walk = async (folder: string): Promise<void> => {
        // Vault's GET with list=true is its LIST, which some fetch implementations, Bun's among them, cannot send.
        const res = await ask(`${at("metadata", folder)}?list=true`, {
          signal,
        });
        if (res.status === 404) return;
        if (!res.ok) throw unavailable(res);
        const keys = (await res.json().catch(() => undefined))?.data?.keys;
        if (!Array.isArray(keys))
          throw new KleidouchosError(
            "unavailable",
            "the store's list had no keys",
          );
        for (const key of keys as string[]) {
          const path = folder + key;
          if (!key.endsWith("/")) names.push(path);
          // Only a folder that could hold a name beginning with the prefix.
          else if (path.startsWith(prefix) || prefix.startsWith(path))
            await walk(path);
        }
      };
      await walk(start);
      return names;
    },
  };
};

register("vault", vault);
register("openbao", vault);
