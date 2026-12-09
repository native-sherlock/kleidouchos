import { type Config, KleidouchosError, register, Secret } from "./index.ts";

/**
 * Config: `values` (also accepted as `secrets`, its older name), an object of names to strings or
 * bytes; without it, an empty store. Read live, so a test may change it, and `set` and `delete`
 * change it, so the caller sees them.
 */
register("memory", (config: Config) => {
  const values = config.values ?? config.secrets ?? {};
  if (typeof values !== "object" || values === null)
    throw new KleidouchosError(
      "invalid_config",
      "memory: values must be an object",
    );
  const map = values as Record<string, string | Uint8Array>;
  return {
    async get(name) {
      if (!Object.hasOwn(map, name))
        throw new KleidouchosError("not_found", "no secret has that name");
      const v = map[name];
      return new Secret(
        typeof v === "string" ? new TextEncoder().encode(v) : v,
      );
    },
    async set(name, value) {
      map[name] = value.slice();
    },
    async delete(name) {
      delete map[name];
    },
    async list() {
      return Object.keys(map);
    },
  };
});
