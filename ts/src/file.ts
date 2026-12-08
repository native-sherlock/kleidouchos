import { readFile, realpath, stat } from "node:fs/promises";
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
      // shortcut: the symlink check below and the read are two steps, so a link swapped between them is followed; upgrade if dir may be written by an attacker.
      const rel = relative(root, path);
      if (
        rel === "" ||
        rel === ".." ||
        rel.startsWith("../") ||
        isAbsolute(rel) ||
        path.includes("\0")
      )
        throw new KleidouchosError("not_found", "no secret has that name");
      try {
        const unreachable = (cause?: unknown) =>
          new KleidouchosError("unavailable", "dir cannot be reached", {
            cause,
          });
        const top = await realpath(root).catch((err) => {
          throw unreachable(err);
        });
        if (!(await stat(top)).isDirectory()) throw unreachable();
        // A symlink inside dir that leads outside it is refused, as a name that does; one that stays inside (a mounted Kubernetes Secret) is read.
        const real = relative(top, await realpath(path));
        if (real === ".." || real.startsWith("../") || isAbsolute(real))
          throw new KleidouchosError("not_found", "no secret has that name");
        return new Secret(await readFile(path, { signal }));
      } catch (err) {
        if (err instanceof KleidouchosError) throw err;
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
