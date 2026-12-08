import { type Config, KleidouchosError, register, Secret } from "./index.ts";

/** Config: `secrets`, an object of names to strings or bytes. Read live, so a test may change it. */
register("memory", (config: Config) => {
  const secrets = config.secrets;
  if (typeof secrets !== "object" || secrets === null)
    throw new KleidouchosError("invalid_config", "memory needs secrets");
  const map = secrets as Record<string, string | Uint8Array>;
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
