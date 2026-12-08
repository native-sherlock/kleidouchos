import { open, readlink, realpath, stat } from "node:fs/promises";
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
        const notFound = () =>
          new KleidouchosError("not_found", "no secret has that name");
        const outside = (at: string) => {
          const rel = relative(top, at);
          return rel === ".." || rel.startsWith("../") || isAbsolute(rel);
        };
        // A symlink inside dir that leads outside it is refused, as a name that does; one that stays inside (a mounted Kubernetes Secret) is read.
        if (outside(await realpath(path))) throw notFound();
        const file = await open(path, "r");
        try {
          // The check and the open are two steps, so on Linux the opened file is checked too: a link swapped between them cannot lead the read outside dir.
          // shortcut: elsewhere a link swapped between them is followed; upgrade if dir may be written by an attacker there.
          if (
            process.platform === "linux" &&
            outside(await readlink(`/proc/self/fd/${file.fd}`))
          )
            throw notFound();
          return new Secret(await file.readFile({ signal }));
        } finally {
          await file.close();
        }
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
