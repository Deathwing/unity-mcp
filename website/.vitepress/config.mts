import { defineConfig } from "vitepress";
// Written by scripts/sync-content.mjs, which `npm run dev` and `npm run build` run first.
import site from "./generated/site-data.json";

// GitHub Pages serves a project site under /<repository>/. The Pages workflow
// passes that path in SITE_BASE; a local build serves from the root.
const base = `${(process.env.SITE_BASE ?? "").replace(/\/+$/, "")}/`;

const editSources: Record<string, string> = site.editSources;

// Absolute URL of the published site, for the sitemap and link previews; empty when unknown.
const siteUrl: string = site.siteUrl;
const description = "An MCP server that lets coding agents author, play-test and verify Unity projects inside the Unity Editor.";
const socialCard = siteUrl && `${siteUrl}social-card.png`;
const projectItems = [
	site.has.changelog && { text: "Changelog", link: "/changelog" },
	site.has.contributing && { text: "Contributing", link: "/contributing" },
	site.has.conduct && { text: "Code of conduct", link: "/code-of-conduct" },
	site.has.security && { text: "Security", link: "/security" },
].filter((item): item is { text: string; link: string } => Boolean(item));

const docsSidebar = [
	{
		text: "Documentation",
		items: [...(site.has.docs ? [{ text: "Overview", link: "/docs/" }] : []), ...site.sidebar.docs],
	},
	{ text: "Reference", items: site.sidebar.reference },
	{ text: "Agent skill reference", items: site.sidebar.skill },
	{ text: "Domain guides", items: [{ text: `All ${site.guideCount} guides`, link: "/guides/" }] },
	{ text: "Project", items: projectItems },
].filter((group) => group.items.length > 0);

const guidesSidebar = [
	{ text: "Domain guides", items: [{ text: "Overview", link: "/guides/" }, ...site.sidebar.guides] },
	{ text: "Reference", items: site.sidebar.reference },
	{ text: "Agent skill reference", items: site.sidebar.skill },
];

export default defineConfig({
	lang: "en",
	title: "unity-mcp",
	description,
	base,
	cleanUrls: true,
	srcExclude: ["README.md"],
	// website/brand/ holds the icon masters; mark.svg, the PNG icons and the social card in public/ come from them.
	head: [
		["link", { rel: "icon", type: "image/svg+xml", href: `${base}mark.svg` }],
		["link", { rel: "icon", type: "image/png", sizes: "32x32", href: `${base}favicon-32.png` }],
		["link", { rel: "apple-touch-icon", sizes: "180x180", href: `${base}apple-touch-icon.png` }],
		["meta", { name: "theme-color", content: "#14171c" }],
		["meta", { property: "og:type", content: "website" }],
		["meta", { property: "og:site_name", content: "unity-mcp" }],
		...(socialCard
			? ([
					["meta", { property: "og:image", content: socialCard }],
					["meta", { property: "og:image:width", content: "1280" }],
					["meta", { property: "og:image:height", content: "640" }],
					["meta", { property: "og:image:alt", content: "unity-mcp: coding agents that author, play-test and verify Unity projects inside the Editor" }],
				] as const)
			: []),
		["meta", { name: "twitter:card", content: "summary_large_image" }],
	],
	sitemap: siteUrl ? { hostname: siteUrl } : undefined,
	// Per-page link previews: the page's own title, description and address.
	transformHead({ page, title, description: pageDescription }) {
		const tags: [string, Record<string, string>][] = [
			["meta", { property: "og:title", content: title }],
			["meta", { property: "og:description", content: pageDescription || description }],
		];
		if (siteUrl && !page.endsWith("404.md")) {
			const url = siteUrl + page.replace(/(^|\/)index\.md$/, "$1").replace(/\.md$/, "");
			tags.push(["meta", { property: "og:url", content: url }], ["link", { rel: "canonical", href: url }]);
		}
		return tags;
	},
	markdown: {
		theme: { light: "github-light", dark: "github-dark-dimmed" },
	},
	// Pages are copies; "Edit this page" has to open the file they were copied from.
	transformPageData(pageData) {
		const source = editSources[pageData.relativePath] ?? `website/${pageData.relativePath}`;
		pageData.frontmatter.editUrl = `${site.repoUrl}/edit/main/${site.repoDir}${source}`;
	},
	themeConfig: {
		logo: "/mark.svg",
		siteTitle: "unity-mcp",
		nav: [
			...(site.has.docs ? [{ text: "Docs", link: "/docs/", activeMatch: "^/docs/" }] : []),
			{ text: "Guides", link: "/guides/", activeMatch: "^/guides/" },
			{ text: "Tools", link: "/reference/tools", activeMatch: "^/reference/" },
			...(site.has.changelog ? [{ text: `v${site.serverVersion}`, link: "/changelog" }] : []),
		],
		sidebar: {
			"/guides/": guidesSidebar,
			"/": docsSidebar,
		},
		outline: { level: [2, 3] },
		search: { provider: "local" },
		socialLinks: [{ icon: "github", link: site.repoUrl }],
		editLink: {
			text: "Edit this page on GitHub",
			// This function is serialized into the client bundle, so it can only
			// read its arguments. transformPageData below supplies the URL.
			pattern: ({ frontmatter }) => frontmatter.editUrl,
		},
		footer: {
			message: `Released under the MIT License. <a href="${base}font-licenses.txt" target="_blank" rel="noopener">Font licenses</a>. Not affiliated with, sponsored by or endorsed by Unity Technologies.`,
		},
	},
});
