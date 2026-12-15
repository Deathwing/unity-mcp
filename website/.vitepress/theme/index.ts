import type { Theme } from "vitepress";
import DefaultTheme from "vitepress/theme-without-fonts";

// Fonts are bundled with the site, so a visit makes no request to a font host.
import "@fontsource-variable/bricolage-grotesque/index.css";
import "@fontsource/ibm-plex-sans/400.css";
import "@fontsource/ibm-plex-sans/400-italic.css";
import "@fontsource/ibm-plex-sans/500.css";
import "@fontsource/ibm-plex-sans/600.css";
import "@fontsource/ibm-plex-mono/400.css";
import "@fontsource/ibm-plex-mono/500.css";

import "./style.css";
import HomePage from "./components/HomePage.vue";

export default {
	extends: DefaultTheme,
	enhanceApp({ app }) {
		app.component("HomePage", HomePage);
	},
} satisfies Theme;
