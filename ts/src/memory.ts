import { type Config, KleidouchosError, register, Secret } from "./index.ts";

/**
 * Config: `values` (also accepted as `secrets`, its older name), an object of names to strings or
 * bytes; without it, an empty store. Read live, so a test may change it, and `set` and `delete`
 * change it, so the caller sees them. `previous` is the value the last `set` replaced; `delete`
 * drops it, and a change made to the map directly records none.
 */
register("memory", (config: Config) => {
  const values = config.values ?? config.secrets ?? {};
  if (typeof values !== "object" || values === null)
    throw new KleidouchosError(
      "invalid_config",
      "memory: values must be an object",
    );
  const map = values as Record<string, string | Uint8Array>;
  const earlier = new Map<string, string | Uint8Array>();
  const secret = (v: string | Uint8Array | undefined) => {
    if (v === undefined)
      throw new KleidouchosError("not_found", "no secret has that name");
    return new Secret(typeof v === "string" ? new TextEncoder().encode(v) : v);
  };
  return {
    async get(name) {
      return secret(Object.hasOwn(map, name) ? map[name] : undefined);
    },
    async previous(name) {
      return secret(earlier.get(name));
    },
    async set(name, value) {
      // A set that replaced nothing leaves no previous, even if an earlier one did.
      if (Object.hasOwn(map, name)) earlier.set(name, map[name]);
      else earlier.delete(name);
      map[name] = value.slice();
    },
    async delete(name) {
      delete map[name];
      earlier.delete(name);
    },
    async list() {
      return Object.keys(map);
    },
  };
});
