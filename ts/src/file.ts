import { readFile } from "node:fs/promises";
import { isAbsolute, relative, resolve } from "node:path";
import { type Config, KleidouchosError, register, Secret } from "./index.ts";

/** Config: `dir`, and in code an optional `fileFor(name)`. Reads afresh on every call. */
register("file", (config: Config) => {
  const { dir, fileFor } = config;
  if (typeof dir !== "string" || dir === "")
    throw new KleidouchosError("invalid_config", "file needs dir");
  if (fileFor !== undefined && typeof fileFor !== "function")
    throw new KleidouchosError("invalid_config", "fileFor must be a function");
  const root = resolve(dir);
  return {
    async get(name, { signal }) {
      const path = resolve(
        root,
        fileFor ? (fileFor as (n: string) => string)(name) : name,
      );
      // shortcut: a lexical check, so a symlink inside dir that leads out is followed (a mounted Kubernetes Secret is made of them); upgrade if dir may hold untrusted links.
      const rel = relative(root, path);
      if (
        rel === "" ||
        rel === ".." ||
        rel.startsWith("../") ||
        isAbsolute(rel)
      )
        throw new KleidouchosError("not_found", "no secret has that name");
      try {
        return new Secret(await readFile(path, { signal }));
      } catch (err) {
        const code = (err as NodeJS.ErrnoException).code;
        if (code === "ENOENT" || code === "ENOTDIR" || code === "EISDIR")
          throw new KleidouchosError("not_found", "no secret has that name");
        if (code === "EACCES" || code === "EPERM")
          throw new KleidouchosError("denied", "the file may not be read");
        if (signal.aborted) throw signal.reason;
        throw new KleidouchosError(
          "unavailable",
          "the file could not be read",
          { cause: err },
        );
      }
    },
  };
});
