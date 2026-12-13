import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import {
  chmod,
  lstat,
  mkdir,
  mkdtemp,
  readdir,
  readFile,
  rename,
  rm,
  stat,
  symlink,
  writeFile,
} from "node:fs/promises";
import { tmpdir } from "node:os";
import { basename, dirname, join, sep } from "node:path";
import { test } from "node:test";
import "../src/file.ts";
import { KleidouchosError, open } from "../src/index.ts";
import { bytesOf, conformance, merge } from "./runner.ts";

conformance("file", async (c) => {
  // Permissions do not stop root.
  if (c.readOnly && process.getuid?.() === 0) return undefined;
  const root = await mkdtemp(join(tmpdir(), "kleidouchos-file-"));
  const dir = join(root, "dir");
  const folders = new Set([dir]);
  const put = async (
    base: string,
    values: Record<string, never> | NonNullable<typeof c.seed>,
  ) => {
    for (const [k, v] of Object.entries(values)) {
      await mkdir(dirname(join(base, k)), { recursive: true });
      // A new file renamed into place, as an operator or Kubernetes does, so a watch never reads it half-written.
      const temp = join(dirname(join(base, k)), `..operator-${basename(k)}`);
      await writeFile(temp, bytesOf(v));
      await rename(temp, join(base, k));
      for (
        let d = dirname(join(base, k));
        d.startsWith(dir + sep);
        d = dirname(d)
      )
        folders.add(d);
    }
  };
  await mkdir(dir);
  await put(dir, c.seed ?? {});
  await put(root, c.outside ?? {});
  for (const [link, target] of Object.entries(c.symlinks ?? {}))
    await symlink(target, join(dir, link));
  if (c.readOnly) for (const d of folders) await chmod(d, 0o555);
  const fileFor = c.fileFor && ((name: string) => c.fileFor?.[name] ?? name);
  return {
    config: merge(
      { provider: "file", dir, ...(fileFor && { fileFor }) },
      c.config,
    ),
    operatorSet: (values) => put(dir, values),
    fileMode: async (path) =>
      ((await stat(join(dir, path))).mode & 0o777).toString(8).padStart(4, "0"),
    // Nothing outside dir was written, created or removed.
    async afterSteps() {
      const found: Record<string, Buffer> = {};
      for (const p of await readdir(root, { recursive: true }))
        if (
          p !== "dir" &&
          !p.startsWith(`dir${sep}`) &&
          (await lstat(join(root, p))).isFile()
        )
          found[p.split(sep).join("/")] = await readFile(join(root, p));
      const want: Record<string, Buffer> = {};
      for (const [k, v] of Object.entries(c.outside ?? {}))
        want[k] = Buffer.from(bytesOf(v));
      assert.deepEqual(found, want);
    },
    async close() {
      if (c.readOnly) for (const d of folders) await chmod(d, 0o755);
      await rm(root, { recursive: true, force: true });
    },
  };
});

// A directory swapped for a link between the check and the read must not lead the read outside dir.
if (process.platform === "linux")
  test("file: a directory swapped for a link while reading never reads outside dir", async () => {
    const root = await mkdtemp(join(tmpdir(), "kleidouchos-file-"));
    const dir = join(root, "dir");
    await mkdir(join(dir, "sub"), { recursive: true });
    await mkdir(join(root, "outside"));
    await writeFile(join(dir, "sub/x"), "in");
    await writeFile(join(root, "outside/x"), "out");
    await symlink("../outside", join(dir, "link"));
    // sub is a directory inside dir, then a link to a directory outside it, and so on.
    const flip = `const { renameSync } = require("node:fs");
      const swap = [["sub", "held"], ["link", "sub"], ["sub", "link"], ["held", "sub"]];
      for (;;) for (const [from, to] of swap) renameSync(from, to);`;
    const flipper = spawn(process.execPath, ["-e", flip], {
      cwd: dir,
      stdio: "ignore",
    });
    try {
      const store = open({ provider: "file", dir });
      let outside = 0;
      for (let i = 0; i < 2000; i++) {
        try {
          const value = new TextDecoder().decode(
            (await store.get("sub/x")).bytes(),
          );
          if (value === "out") outside++;
        } catch (err) {
          if (!(err instanceof KleidouchosError && err.kind === "not_found"))
            throw err;
        }
      }
      assert.equal(outside, 0, "reads that returned the file outside dir");
    } finally {
      flipper.kill();
      await rm(root, { recursive: true, force: true });
    }
  });

// The same swap while writing and deleting must not lead either outside dir.
if (process.platform === "linux")
  test("file: a directory swapped for a link while writing never writes or deletes outside dir", async () => {
    const root = await mkdtemp(join(tmpdir(), "kleidouchos-file-"));
    const dir = join(root, "dir");
    await mkdir(join(dir, "sub"), { recursive: true });
    await mkdir(join(root, "outside"));
    await writeFile(join(root, "outside/x"), "out");
    await symlink("../outside", join(dir, "link"));
    // As above; a set may make sub while it is away, so a swap that fails is skipped.
    const flip = `const { renameSync } = require("node:fs");
      const swap = [["sub", "held"], ["link", "sub"], ["sub", "link"], ["held", "sub"]];
      for (;;) for (const [from, to] of swap) try { renameSync(from, to); } catch {}`;
    const flipper = spawn(process.execPath, ["-e", flip], {
      cwd: dir,
      stdio: "ignore",
    });
    const notFound = (err: unknown) => {
      if (!(err instanceof KleidouchosError && err.kind === "not_found"))
        throw err;
    };
    try {
      const store = open({ provider: "file", dir });
      for (let i = 0; i < 1000; i++) {
        await store.set("sub/x", "in").catch(notFound);
        await store.delete("sub/x").catch(notFound);
      }
    } finally {
      flipper.kill();
    }
    try {
      assert.deepEqual(await readdir(join(root, "outside")), ["x"]);
      assert.equal(await readFile(join(root, "outside/x"), "utf8"), "out");
    } finally {
      await rm(root, { recursive: true, force: true });
    }
  });

// A link is unlinked like a file, wherever it leads inside dir; only a real folder stays.
test("file: delete removes a link to a folder and a dangling link, and leaves the folder", async () => {
  const dir = await mkdtemp(join(tmpdir(), "kleidouchos-file-"));
  try {
    await mkdir(join(dir, "folder"));
    await symlink("folder", join(dir, "to-folder"));
    await symlink("missing", join(dir, "dangling"));
    const store = open({ provider: "file", dir });
    await store.delete("to-folder");
    await store.delete("dangling");
    assert.deepEqual(await readdir(dir), ["folder"]);
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
});
