import starlight from "@astrojs/starlight";
import { defineConfig } from "astro/config";
import starlightThemeFlexoki from "starlight-theme-flexoki";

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
      plugins: [starlightThemeFlexoki({ accentColor: "orange" })],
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
