import { readFile } from "node:fs/promises";
import {
  type Config,
  type Factory,
  KleidouchosError,
  register,
  Secret,
} from "./index.ts";

const text = (v: unknown) => typeof v === "string" && v !== "";

/**
 * Vault and OpenBao, which keeps Vault's API. Config: `address`, `mount` (default `secret`),
 * `auth` (`kubernetes` with `role`, `tokenFile`, `path`; or `token` with `tokenFile`), and in
 * code an optional `fetch`. A token the store refuses leads to one fresh sign-in; concurrent
 * reads share it.
 */
const vault: Factory = (config: Config) => {
  const { address, mount: given, auth, fetch: send = fetch } = config;
  const mount = given === "" ? "secret" : (given ?? "secret");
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
  if (!text(mount)) throw bad("mount must be text");
  if (typeof auth !== "object" || auth === null) throw bad("auth is missing");
  const {
    method,
    role,
    tokenFile,
    path = "kubernetes",
  } = auth as Record<string, unknown>;
  if (method !== "kubernetes" && method !== "token")
    throw bad("auth.method must be kubernetes or token");
  if (!text(tokenFile)) throw bad("auth.tokenFile is missing");
  if (method === "kubernetes" && !text(role)) throw bad("auth.role is missing");
  if (!text(path)) throw bad("auth.path must be text");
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
  let signingIn: Promise<string> | undefined;
  // `stale` is the token the caller was refused: one that has since been replaced is not signed in for again.
  function session(
    stale: string | undefined,
    signal: AbortSignal,
  ): Promise<string> {
    if (token !== undefined && token !== stale) return Promise.resolve(token);
    // shortcut: the shared sign-in runs under its first caller's signal, so if that caller cancels, the others fail and retry on their next read.
    signingIn ??= signIn(signal)
      .then((t) => {
        token = t;
        return t;
      })
      .finally(() => {
        signingIn = undefined;
      });
    return signingIn;
  }

  const read = (t: string, name: string, signal: AbortSignal) =>
    reach(
      url(`${mount}/data/${name.split("/").map(encodeURIComponent).join("/")}`),
      {
        headers: { "X-Vault-Token": t },
        signal,
      },
    );

  return {
    async get(name, { signal }) {
      // A dot or empty segment would let the name climb out of the mount once fetch normalises the URL.
      if (name.split("/").some((s) => s === "" || s === "." || s === ".."))
        throw new KleidouchosError("not_found", "no secret has that name");
      const first = await session(undefined, signal);
      let res = await read(first, name, signal);
      if (res.status === 401 || res.status === 403)
        res = await read(await session(first, signal), name, signal);
      if (res.status === 401 || res.status === 403)
        throw new KleidouchosError("denied", "the store refused the caller");
      if (res.status === 404)
        throw new KleidouchosError("not_found", "no secret has that name");
      if (!res.ok)
        throw new KleidouchosError(
          "unavailable",
          `the store answered ${res.status}`,
        );
      const data = (await res.json().catch(() => undefined))?.data?.data;
      if (typeof data !== "object" || data === null)
        throw new KleidouchosError("not_found", "no secret has that name");
      return new Secret(new TextEncoder().encode(JSON.stringify(data)));
    },
  };
};

register("vault", vault);
register("openbao", vault);
