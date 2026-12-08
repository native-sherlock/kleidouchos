import { type Config, KleidouchosError, register, Secret } from "./index.ts";

/**
 * Config: `values` (also accepted as `secrets`, its older name), an object of names to strings or
 * bytes; without it, an empty store. Read live, so a test may change it.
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
  };
});
