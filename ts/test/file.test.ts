import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdir, mkdtemp, rm, symlink, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { test } from "node:test";
import "../src/file.ts";
import { KleidouchosError, open } from "../src/index.ts";
import { bytesOf, conformance, merge } from "./runner.ts";

conformance("file", async (c) => {
  const root = await mkdtemp(join(tmpdir(), "kleidouchos-file-"));
  const dir = join(root, "dir");
  const put = async (
    base: string,
    values: Record<string, never> | NonNullable<typeof c.seed>,
  ) => {
    for (const [k, v] of Object.entries(values)) {
      await mkdir(dirname(join(base, k)), { recursive: true });
      await writeFile(join(base, k), bytesOf(v));
    }
  };
  await mkdir(dir);
  await put(dir, c.seed ?? {});
  await put(root, c.outside ?? {});
  for (const [link, target] of Object.entries(c.symlinks ?? {}))
    await symlink(target, join(dir, link));
  const fileFor = c.fileFor && ((name: string) => c.fileFor?.[name] ?? name);
  return {
    config: merge(
      { provider: "file", dir, ...(fileFor && { fileFor }) },
      c.config,
    ),
    set: (values) => put(dir, values),
    close: () => rm(root, { recursive: true, force: true }),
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
