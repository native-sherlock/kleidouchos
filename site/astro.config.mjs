import starlight from "@astrojs/starlight";
import { defineConfig } from "astro/config";
import starlightLinksValidator from "starlight-links-validator";
import starlightLlmsTxt from "starlight-llms-txt";
import starlightThemeFlexoki from "starlight-theme-flexoki";

const siteUrl = "https://native-sherlock.github.io/kleidouchos";
const documentationLinks = [
  ["Overview", "index", "The kleidouchos usage guide."],
  [
    "Install",
    "start/install",
    "Runtime requirements and installation commands.",
  ],
  [
    "Quick start",
    "start/quick-start",
    "Read a Vault secret with Kubernetes authentication.",
  ],
  ["Reading", "guides/reading", "Read current and previous secret values."],
  [
    "Writing, deleting and listing",
    "guides/writing",
    "Write, delete and list secret names.",
  ],
  [
    "Rotation",
    "guides/rotation",
    "Hand over a secret with current and previous values.",
  ],
  ["Watching", "guides/watching", "Poll a secret for changed values."],
  [
    "Caching",
    "guides/caching",
    "Use an optional cache without hiding updates.",
  ],
  ["Errors", "guides/errors", "Identify errors by their seven kinds."],
  [
    "Configuration",
    "guides/configuration",
    "Configure providers as plain data.",
  ],
  [
    "Testing with memory",
    "guides/testing",
    "Use the memory provider in application tests.",
  ],
  ["Vault and OpenBao", "providers/vault", "Configure the Vault provider."],
  [
    "AWS Secrets Manager",
    "providers/aws",
    "Configure the AWS Secrets Manager provider.",
  ],
  ["File", "providers/file", "Store one secret per file."],
  ["Memory", "providers/memory", "Use the process-local memory provider."],
  ["Custom providers", "providers/custom", "Register a provider of your own."],
  [
    "Specification",
    "reference/specification",
    "The normative shared specification.",
  ],
  ["API references", "reference/api", "Generated API documentation links."],
  ["Changelog", "reference/changelog", "Changes in each released version."],
].map(([label, path, description]) => ({
  label,
  url: `${siteUrl}/${path === "index" ? "index" : path}.md`,
  description,
}));

export default defineConfig({
  site: "https://native-sherlock.github.io",
  base: "/kleidouchos",
  integrations: [
    starlight({
      title: "kleidouchos",
      sidebar: [
        {
          label: "Start",
          items: [
            { label: "Overview", link: "/" },
            { label: "Install", link: "/start/install/" },
            { label: "Quick start", link: "/start/quick-start/" },
          ],
        },
        {
          label: "Guides",
          items: [
            { label: "Reading", link: "/guides/reading/" },
            {
              label: "Writing, deleting and listing",
              link: "/guides/writing/",
            },
            { label: "Rotation", link: "/guides/rotation/" },
            { label: "Watching", link: "/guides/watching/" },
            { label: "Caching", link: "/guides/caching/" },
            { label: "Errors", link: "/guides/errors/" },
            { label: "Configuration", link: "/guides/configuration/" },
            { label: "Testing with memory", link: "/guides/testing/" },
          ],
        },
        {
          label: "Providers",
          items: [
            { label: "Vault and OpenBao", link: "/providers/vault/" },
            { label: "AWS Secrets Manager", link: "/providers/aws/" },
            { label: "File", link: "/providers/file/" },
            { label: "Memory", link: "/providers/memory/" },
            { label: "Custom providers", link: "/providers/custom/" },
          ],
        },
        {
          label: "Reference",
          items: [
            { label: "Specification", link: "/reference/specification/" },
            { label: "API references", link: "/reference/api/" },
            { label: "Changelog", link: "/reference/changelog/" },
          ],
        },
      ],
      logo: {
        light: "./src/assets/kleidouchos-on-light.svg",
        dark: "./src/assets/kleidouchos-on-dark.svg",
      },
      favicon: "./src/assets/mark-on-light.svg",
      customCss: ["./src/styles/site.css"],
      plugins: [
        starlightThemeFlexoki({ accentColor: "orange" }),
        starlightLlmsTxt({
          description:
            "Task-focused documentation for the kleidouchos secret store interface.",
          details:
            "Markdown copies of every page are available at the page URL with a .md suffix.",
          optionalLinks: documentationLinks,
        }),
        starlightLinksValidator(),
      ],
      components: {
        Head: "./src/components/Head.astro",
        PageTitle: "./src/components/PageTitle.astro",
      },
      social: [
        {
          icon: "github",
          label: "GitHub",
          href: "https://github.com/native-sherlock/kleidouchos",
        },
      ],
    }),
  ],
});
