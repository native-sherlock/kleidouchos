import { readdirSync, readFileSync } from "node:fs";
import { join, relative, resolve } from "node:path";
import type { APIRoute, GetStaticPaths } from "astro";

interface PageProps {
  path: string;
}

const docsRoot = resolve(process.cwd(), "src/content/docs");

function findPages(directory: string): string[] {
  return readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const path = join(directory, entry.name);
    if (entry.isDirectory()) return findPages(path);
    return entry.name.endsWith(".mdx") ? [path] : [];
  });
}

function splitFrontmatter(source: string): {
  title: string;
  description: string;
  body: string;
} {
  const match = source.match(/^---\n([\s\S]*?)\n---\n?/);
  const frontmatter = match?.[1] ?? "";
  const title =
    frontmatter.match(/^title:\s*(.+)$/m)?.[1]?.trim() ?? "kleidouchos";
  const description =
    frontmatter.match(/^description:\s*(.+)$/m)?.[1]?.trim() ?? "";
  return { title, description, body: source.slice(match?.[0].length ?? 0) };
}

function sourceReference(path: string): string | undefined {
  const id = relative(docsRoot, path).replace(/\\/g, "/");
  if (id === "reference/specification.mdx") {
    return readFileSync(
      resolve(process.cwd(), "../docs/specification.md"),
      "utf8",
    );
  }
  if (id === "reference/changelog.mdx") {
    return readFileSync(resolve(process.cwd(), "../CHANGELOG.md"), "utf8");
  }
}

function flattenTabs(source: string): string {
  const lines = source.split("\n");
  const result: string[] = [];
  let inCode = false;

  for (const line of lines) {
    if (
      line.trimStart().startsWith("```") ||
      line.trimStart().startsWith("~~~")
    ) {
      inCode = !inCode;
      result.push(line);
      continue;
    }

    if (!inCode) {
      if (/^\s*import\s.+from\s+["']/.test(line)) continue;
      if (
        /^\s*<Tabs(?:\s[^>]*)?>\s*$/.test(line) ||
        /^\s*<\/Tabs>\s*$/.test(line)
      )
        continue;
      const tab = line.match(/^\s*<TabItem\s+label=["']([^"']+)["']\s*>\s*$/);
      if (tab) {
        result.push(`### ${tab[1]}`, "");
        continue;
      }
      if (/^\s*<\/TabItem>\s*$/.test(line)) continue;
      if (/^\s*<SourceMarkdown\b[^>]*\/?>\s*$/.test(line)) continue;
      if (/^\s*<[^>]+>\s*$/.test(line)) continue;
    }

    result.push(line);
  }

  return result
    .join("\n")
    .replace(/\n{3,}/g, "\n\n")
    .trim();
}

function renderMarkdown(path: string): string {
  const original = readFileSync(path, "utf8");
  const { title, description, body } = splitFrontmatter(original);
  const reference = sourceReference(path);
  const renderedBody = flattenTabs(reference ?? body).replace(/^# .+\n+/, "");
  return `${[`# ${title}`, description ? `> ${description}` : "", renderedBody].filter(Boolean).join("\n\n")}\n`;
}

export const getStaticPaths: GetStaticPaths = () =>
  findPages(docsRoot).map((path) => {
    const slug = relative(docsRoot, path)
      .replace(/\\/g, "/")
      .replace(/\.mdx$/, "");
    return {
      params: { slug },
      props: { path } satisfies PageProps,
    };
  });

export const GET: APIRoute = ({ props }) =>
  new Response(renderMarkdown((props as PageProps).path), {
    headers: { "Content-Type": "text/markdown; charset=utf-8" },
  });
