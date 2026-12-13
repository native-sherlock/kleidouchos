import { constants } from "node:fs";
import {
  lstat,
  mkdir,
  open,
  readdir,
  readlink,
  realpath,
  rename,
  rm,
  stat,
  unlink,
} from "node:fs/promises";
import { dirname, isAbsolute, join, relative, resolve, sep } from "node:path";
import { type Config, KleidouchosError, register, Secret } from "./index.ts";

const linux = process.platform === "linux";

const notFound = () =>
  new KleidouchosError("not_found", "no secret has that name");

const outside = (top: string, at: string) => {
  const rel = relative(top, at);
  return rel === ".." || rel.startsWith("../") || isAbsolute(rel);
};

/** The real path of `dir`, which must open as a directory, or `unavailable`. */
async function topOf(root: string): Promise<string> {
  const unreachable = (cause?: unknown) =>
    new KleidouchosError("unavailable", "dir cannot be reached", { cause });
  const top = await realpath(root).catch((err) => {
    throw unreachable(err);
  });
  if (!(await stat(top)).isDirectory()) throw unreachable();
  return top;
}

/**
 * Refuses `leaf` in `folder` when it leads outside dir through a symlink, a dangling one included,
 * whose targets are followed by hand as far as they go; a missing entry passes.
 */
async function refuseOutside(
  top: string,
  folder: string,
  leaf: string,
): Promise<void> {
  const missing = (err: NodeJS.ErrnoException) => {
    if (["ENOENT", "ENOTDIR", "EINVAL"].includes(err.code ?? "")) return;
    throw err;
  };
  let path = join(folder, leaf);
  for (let hops = 0; hops < 40; hops++) {
    const real = await realpath(path).catch(missing);
    if (real !== undefined) {
      if (outside(top, real)) throw notFound();
      return;
    }
    const target = await readlink(path).catch(missing);
    // Not there: a missing leaf passes, a dangling link's target is checked where it would be.
    if (target === undefined) {
      if (hops > 0 && outside(top, path)) throw notFound();
      return;
    }
    const base = hops === 0 ? folder : dirname(path);
    path = resolve(await realpath(base).catch(() => base), target);
  }
  throw notFound();
}

const openFolder = (at: string) =>
  open(at, constants.O_RDONLY | constants.O_DIRECTORY);

/**
 * Reaches the folder `parts` names under `top`, one part at a time, each checked to be inside `top`
 * (making a missing one when `make`), and gives `work` a path naming that folder.
 */
async function inFolder<T>(
  top: string,
  parts: string[],
  make: boolean,
  work: (folder: string) => Promise<T>,
): Promise<T> {
  const made = (err: NodeJS.ErrnoException) => {
    if (err.code !== "EEXIST") throw err;
  };
  if (!linux) {
    // shortcut: elsewhere each part is checked, then used by its path, so a link swapped in between is followed; upgrade if dir may be written by an attacker there.
    let at = top;
    for (const part of parts) {
      if (make) await mkdir(join(at, part), { mode: 0o700 }).catch(made);
      at = await realpath(join(at, part));
      if (outside(top, at)) throw notFound();
    }
    return work(at);
  }
  // Each part is opened through /proc/self/fd/<the folder before it>, which names that opened
  // folder itself rather than a path resolved again, so no link swapped in can lead outside dir.
  let folder = await openFolder(top);
  try {
    for (const part of parts) {
      const at = `/proc/self/fd/${folder.fd}/${part}`;
      const next = await openFolder(at).catch(async (err) => {
        if (!make || err.code !== "ENOENT") throw err;
        await mkdir(at, { mode: 0o700 }).catch(made);
        return openFolder(at);
      });
      await folder.close();
      folder = next;
      if (outside(top, await readlink(`/proc/self/fd/${folder.fd}`)))
        throw notFound();
    }
    return await work(`/proc/self/fd/${folder.fd}`);
  } finally {
    await folder.close();
  }
}

/** Maps a file system error to its kind; `verb` says what was refused. */
function failure(err: unknown, signal: AbortSignal, verb: string): unknown {
  if (err instanceof KleidouchosError) return err;
  const code = (err as NodeJS.ErrnoException).code;
  if (code === "ENOENT" || code === "ENOTDIR" || code === "EISDIR")
    return notFound();
  if (code === "EACCES" || code === "EPERM" || code === "EROFS")
    return new KleidouchosError("denied", `the file may not be ${verb}`);
  if (signal.aborted) return signal.reason;
  return new KleidouchosError("unavailable", `the file could not be ${verb}`, {
    cause: err,
  });
}

/** Config: `dir`, and in code an optional `fileFor(name)`. Reads afresh on every call. */
register("file", (config: Config) => {
  const { dir, fileFor } = config;
  if (typeof dir !== "string" || dir === "")
    throw new KleidouchosError("invalid_config", "file needs dir");
  if (fileFor !== undefined && typeof fileFor !== "function")
    throw new KleidouchosError("invalid_config", "fileFor must be a function");
  const root = resolve(dir);
  /** The path of `name`'s file relative to dir; one that leads outside it, lexically, is refused. */
  const pathOf = (name: string) => {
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
      throw notFound();
    return rel;
  };
  return {
    async get(name, { signal }) {
      const path = join(root, pathOf(name));
      try {
        const top = await topOf(root);
        // A symlink inside dir that leads outside it is refused, as a name that does; one that stays inside (a mounted Kubernetes Secret) is read.
        if (outside(top, await realpath(path))) throw notFound();
        const file = await open(path, "r");
        try {
          // The check and the open are two steps, so on Linux the opened file is checked too: a link swapped between them cannot lead the read outside dir.
          // shortcut: elsewhere a link swapped between them is followed; upgrade if dir may be written by an attacker there.
          if (linux && outside(top, await readlink(`/proc/self/fd/${file.fd}`)))
            throw notFound();
          return new Secret(await file.readFile({ signal }));
        } finally {
          await file.close();
        }
      } catch (err) {
        throw failure(err, signal, "read");
      }
    },

    async set(name, value, { signal }) {
      const parts = pathOf(name).split(sep);
      const leaf = parts.pop() as string;
      try {
        const top = await topOf(root);
        await inFolder(top, parts, true, async (folder) => {
          // A rename replaces a link rather than following it, but a link leading outside dir is refused, as for get.
          await refuseOutside(top, folder, leaf);
          const temp = join(folder, `..kleidouchos-${crypto.randomUUID()}`);
          const file = await open(temp, "wx", 0o600);
          try {
            try {
              if (
                linux &&
                outside(top, await readlink(`/proc/self/fd/${file.fd}`))
              )
                throw notFound();
              await file.writeFile(value, { signal });
              // On disk before the rename, so a crash cannot lose a write reported done.
              await file.sync();
            } finally {
              await file.close();
            }
            await rename(temp, join(folder, leaf));
          } catch (err) {
            await rm(temp, { force: true });
            throw err;
          }
        });
      } catch (err) {
        throw failure(err, signal, "written");
      }
    },

    async delete(name, { signal }) {
      const parts = pathOf(name).split(sep);
      const leaf = parts.pop() as string;
      try {
        const top = await topOf(root);
        await inFolder(top, parts, false, async (folder) => {
          await refuseOutside(top, folder, leaf);
          const at = join(folder, leaf);
          // A folder is not a secret: nothing to delete, and it stays. A link, not followed, is unlinked like a file.
          if ((await lstat(at).catch(() => undefined))?.isDirectory()) return;
          await unlink(at);
        });
      } catch (err) {
        const code = (err as NodeJS.ErrnoException).code;
        // Nothing is there to delete.
        if (code === "ENOENT" || code === "ENOTDIR") return;
        throw failure(err, signal, "removed");
      }
    },

    async list(_prefix, { signal }) {
      if (fileFor)
        throw new KleidouchosError(
          "unsupported",
          "list cannot turn fileFor's paths back into names",
        );
      const names: string[] = [];
      try {
        const top = await topOf(root);
        const walk = async (parts: string[]): Promise<void> => {
          const folders: string[][] = [];
          await inFolder(top, parts, false, async (folder) => {
            for (const entry of await readdir(folder, {
              withFileTypes: true,
            })) {
              // Kubernetes's own entries, and set's unfinished files.
              if (entry.name.startsWith("..")) continue;
              const at = [...parts, entry.name];
              if (entry.isDirectory()) folders.push(at);
              else if (entry.isFile()) names.push(at.join("/"));
              else if (entry.isSymbolicLink()) {
                // A link counts when it leads to a file inside dir; one to a folder is not followed.
                const path = join(folder, entry.name);
                const real = await realpath(path).catch(() => undefined);
                if (
                  real !== undefined &&
                  !outside(top, real) &&
                  (await stat(path)).isFile()
                )
                  names.push(at.join("/"));
              }
            }
          });
          for (const at of folders) await walk(at);
        };
        await walk([]);
      } catch (err) {
        throw failure(err, signal, "listed");
      }
      return names;
    },
  };
});
