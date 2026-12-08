import { mkdir, mkdtemp, rm, symlink, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import "../src/file.ts";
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
