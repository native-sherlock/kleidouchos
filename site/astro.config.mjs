import starlight from "@astrojs/starlight";
import { defineConfig } from "astro/config";
import starlightThemeFlexoki from "starlight-theme-flexoki";

export default defineConfig({
  site: "https://native-sherlock.github.io",
  base: "/kleidouchos",
  integrations: [
    starlight({
      title: "kleidouchos",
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
