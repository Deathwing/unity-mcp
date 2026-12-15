// Copies the repository's Markdown into the site and rewrites it so it renders
// there. The site has no content of its own: docs/, the skill's guides and
// references, the changelog and the policy files are the single source and
// stay readable on GitHub as they are. The landing page takes its "Why" list
// and its area table from the repository README for the same reason.
//
//   node scripts/sync-content.mjs     (run by `npm run dev` and `npm run build`)
//
// SITE_REPOSITORY overrides the repository URL from package.json, for a build
// that runs in a fork or before package.json names the final repository.

import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const siteRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const repoRoot = path.resolve(siteRoot, "..");
const generatedDir = path.join(siteRoot, ".vitepress", "generated");

const readText = (file) => fs.readFileSync(file, "utf8").replace(/^﻿/, "").replace(/\r\n/g, "\n");
const readJson = (file) => JSON.parse(readText(file));
const manifest = readJson(path.join(repoRoot, "package.json"));
const unityPackage = readJson(path.join(repoRoot, "unity-plugin", "package.json"));
const registry = readJson(path.join(repoRoot, "server.json"));
const desktopBundle = registry.packages.find((pkg) => pkg.registryType === "mcpb");
if (!desktopBundle?.identifier) throw new Error("Missing MCPB download in server.json");

// Same derivation as src/repo-identity.ts: package.json's `repository` decides.
const override = (process.env.SITE_REPOSITORY ?? "").trim();
const repository = override ? { url: override } : manifest.repository;
const repoUrl = String(typeof repository === "string" ? repository : repository.url)
	.replace(/^git\+/, "")
	.replace(/\/+$/, "")
	.replace(/\.git$/, "");
const repoDir = typeof repository === "object" && typeof repository.directory === "string"
	? `${repository.directory.replace(/^\/+|\/+$/g, "")}/`
	: "";
const repoSlug = repoUrl.replace(/^https?:\/\/[^/]+\//, "");
// The published site's absolute URL, for the sitemap and link previews. The Pages
// workflow passes the deployment's URL; a local build uses package.json's homepage.
const siteUrlSetting = (process.env.SITE_URL || manifest.homepage || "").trim();
const siteUrl = siteUrlSetting ? siteUrlSetting.replace(/\/*$/, "/") : "";

const DOMAINS = "skills/unity-mcp/references/domains";
const GUIDE_NOTE = [
	"::: info Written for agents",
	"This guide ships inside the unity-mcp agent skill. It maps tasks to exact tool calls, which makes it a usable recipe for people as well.",
	":::",
].join("\n");
const SKILL_NOTE = [
	"::: info Written for agents",
	"This page ships inside the unity-mcp agent skill, which reads it when a task needs the detail. It is terse, and exact about tool calls.",
	":::",
].join("\n");
// The generated tool list. The other reference pages are the skill's own detail files.
const TOOLS_PAGE = "reference/tools.md";

// ─── Which files become pages ─────────────────────────────────

/** source path (repo-relative, posix) → page path (site-relative, posix) */
const pages = new Map();
/** sources that are linked to but not copied */
const linkOnly = new Map([["README.md", "index.md"]]);

function listMarkdown(dir) {
	const abs = path.join(repoRoot, dir);
	if (!fs.existsSync(abs)) return [];
	return fs.readdirSync(abs).filter((name) => name.toLowerCase().endsWith(".md")).sort();
}

function addPage(source, page) {
	if (fs.existsSync(path.join(repoRoot, source))) pages.set(source, page);
}

for (const name of listMarkdown("docs")) addPage(`docs/${name}`, name === "README.md" ? "docs/index.md" : `docs/${name}`);
for (const name of listMarkdown(DOMAINS)) addPage(`${DOMAINS}/${name}`, name === "README.md" ? "guides/index.md" : `guides/${name}`);
for (const name of listMarkdown("skills/unity-mcp/references")) addPage(`skills/unity-mcp/references/${name}`, `reference/${name}`);
addPage("CHANGELOG.md", "changelog.md");
addPage("CONTRIBUTING.md", "contributing.md");
addPage("CODE_OF_CONDUCT.md", "code-of-conduct.md");
addPage("SECURITY.md", "security.md");

// ─── Markdown rewriting ───────────────────────────────────────

function relativeLink(fromPage, toPage) {
	const rel = path.posix.relative(path.posix.dirname(fromPage), toPage);
	return rel.startsWith(".") ? rel : `./${rel}`;
}

function rewriteTarget(target, source, page) {
	if (/^(?:[a-z][a-z0-9+.-]*:|\/\/|#)/i.test(target)) return target;
	const hashAt = target.indexOf("#");
	const rawPath = hashAt === -1 ? target : target.slice(0, hashAt);
	const hash = hashAt === -1 ? "" : target.slice(hashAt);
	let decoded = rawPath;
	try {
		decoded = decodeURI(rawPath);
	} catch {
		// keep the raw text
	}
	const resolved = path.posix.normalize(path.posix.join(path.posix.dirname(source), decoded)).replace(/\/$/, "");
	if (resolved.startsWith("..")) return target;

	const mapped = pages.get(resolved) ?? pages.get(`${resolved}/README.md`);
	if (mapped) return `${relativeLink(page, mapped)}${hash}`;
	const elsewhere = linkOnly.get(resolved);
	if (elsewhere) return relativeLink(page, elsewhere);

	const abs = path.join(repoRoot, resolved);
	if (fs.existsSync(abs)) {
		const kind = fs.statSync(abs).isDirectory() ? "tree" : "blob";
		return `${repoUrl}/${kind}/main/${repoDir}${resolved}${hash}`;
	}
	return target;
}

const INLINE_LINK = /(!?\[[^\]\n]*\])\(([^)\s]+)((?:\s+"[^"\n]*")?)\)/g;
// A code span: a backtick run, then the shortest text up to a run of the same
// length. It may wrap onto the next line of its paragraph.
const INLINE_CODE = /(?<!`)(`+)(?!`)[\s\S]*?(?<!`)\1(?!`)/g;
// HTML the Markdown sources really use. Anything else that looks like a tag
// (List<T>, <project>, <server>) is text, and the page compiler would read it
// as an element that is never closed.
const HTML_TAGS = new Set([
	"a", "b", "br", "code", "dd", "details", "div", "dl", "dt", "em", "h1", "h2", "h3", "h4", "hr", "i", "img",
	"kbd", "li", "ol", "p", "pre", "span", "strong", "sub", "summary", "sup", "table", "tbody", "td", "th", "thead", "tr", "ul",
]);

function escapeProse(text) {
	return text
		.replace(/\{\{/g, "&#123;&#123;")
		.replace(/\}\}/g, "&#125;&#125;")
		.replace(/<(\/?)([A-Za-z][A-Za-z0-9-]*)?/g, (all, slash, name, offset, whole) => {
			const next = whole[offset + all.length] ?? "";
			if (name === undefined) {
				// comments and comparisons such as "a < b" or "<= 3" stay as they are
				return slash === "" && (next === "" || /[!\s=\d]/.test(next)) ? all : `&lt;${slash}`;
			}
			if (/^(?:https?|mailto)$/i.test(name) && next === ":") return all;
			return HTML_TAGS.has(name.toLowerCase()) ? all : `&lt;${slash}${name}`;
		});
}

function escapeOutsideCode(text) {
	let out = "";
	let last = 0;
	for (const match of text.matchAll(INLINE_CODE)) {
		// A wrapped code span is joined onto one line. Markdown reads the line
		// break as a space anyway, and the site's renderer would take a
		// continuation line that starts with "<name>" for the start of an HTML block.
		out += escapeProse(text.slice(last, match.index)) + match[0].replace(/[ \t]*\n[ \t]*/g, " ");
		last = match.index + match[0].length;
	}
	return out + escapeProse(text.slice(last));
}

/** Table rows that are wider than their header: a "|" inside a cell that is not written as "\|". */
const brokenRows = [];
const cellCount = (line) => line.replace(/\\\|/g, "").split("|").length - 2;
/** A line that cannot continue the paragraph before it: a table row, a heading or a new list item. */
const STARTS_BLOCK = /^\s*(?:\||#{1,6}\s|[-*+]\s|\d+[.)]\s)/;

function rewriteMarkdown(markdown, source, page) {
	const out = [];
	let fence = null;
	let tableWidth = 0;
	// Lines of one paragraph are rewritten together, because a code span can wrap.
	let paragraph = [];
	const flush = () => {
		if (paragraph.length === 0) return;
		const linked = paragraph.join("\n").replace(INLINE_LINK, (_all, label, target, title) => `${label}(${rewriteTarget(target, source, page)}${title})`);
		out.push(escapeOutsideCode(linked));
		paragraph = [];
	};

	markdown.split("\n").forEach((line, index) => {
		const marker = /^\s*(```+|~~~+)/.exec(line);
		if (marker) {
			flush();
			if (fence === null) fence = marker[1][0];
			else if (marker[1][0] === fence) fence = null;
			out.push(line);
			return;
		}
		if (fence !== null) {
			out.push(line);
			return;
		}

		if (!line.trimStart().startsWith("|")) tableWidth = 0;
		else if (/^\s*\|[\s:|-]+\|\s*$/.test(line) && line.includes("-")) tableWidth = cellCount(line);
		else if (tableWidth && cellCount(line) > tableWidth) brokenRows.push(`${source}:${index + 1}`);

		if (line.trim() === "") {
			flush();
			out.push(line);
			return;
		}
		if (STARTS_BLOCK.test(line)) flush();
		paragraph.push(line);
		// a table row or a heading is complete on its own line
		if (/^\s*(?:\||#{1,6}\s)/.test(line)) flush();
	});
	flush();
	return out.join("\n");
}

// ─── Copy ─────────────────────────────────────────────────────

for (const stale of ["docs", "guides", "reference"]) fs.rmSync(path.join(siteRoot, stale), { recursive: true, force: true });
for (const stale of ["changelog.md", "contributing.md", "code-of-conduct.md", "security.md"]) fs.rmSync(path.join(siteRoot, stale), { force: true });

function firstHeading(markdown, fallback) {
	const match = /^#\s+(.+?)\s*$/m.exec(markdown);
	return match ? match[1].replace(/`/g, "") : fallback;
}

const titles = new Map();
const editSources = {};
// The tool list is one wide table and the changelog is long: no outline column
// for the first, version headings only for the second. The tool list is
// generated by `npm run gen:readme`, so it has no "Edit this page" link.
const PAGE_FRONTMATTER = {
	"reference/tools.md": "aside: false\npageClass: wide-page\neditLink: false",
	"changelog.md": "outline: [2, 2]",
	"docs/pre-1.0-history.md": "outline: [2, 2]",
};

// Relative destinations also work when Pages serves the site under a repository prefix.
function redirectScript(destination, hashPrefix = "") {
	return `<script setup>
import { onMounted } from "vue";
onMounted(() => {
  const { search, hash } = window.location;
  if (hash.startsWith(${JSON.stringify(hashPrefix)})) {
    window.location.replace(${JSON.stringify(destination)} + search + hash);
  }
});
</script>`;
}

for (const [source, page] of pages) {
	let markdown = readText(path.join(repoRoot, source));
	// A "generated, do not edit" banner above the title belongs to the file, not the page.
	markdown = markdown.replace(/^Generated by [^\n]*\n+(?=# )/, "");
	titles.set(page, firstHeading(markdown, path.posix.basename(page, ".md")));
	markdown = rewriteMarkdown(markdown, source, page);
	if (page === "changelog.md") {
		markdown += `\n${redirectScript("./docs/pre-1.0-history", "#private-")}\n`;
	}

	if (page.startsWith("guides/") && page !== "guides/index.md") {
		markdown = markdown.replace(/^(#\s+.+\n)/m, `$1\n${GUIDE_NOTE}\n`);
	} else if (page.startsWith("reference/") && page !== TOOLS_PAGE) {
		markdown = markdown.replace(/^(#\s+.+\n)/m, `$1\n${SKILL_NOTE}\n`);
	}
	const frontmatter = PAGE_FRONTMATTER[page] ? `---\n${PAGE_FRONTMATTER[page]}\n---\n\n` : "";

	const target = path.join(siteRoot, page);
	fs.mkdirSync(path.dirname(target), { recursive: true });
	fs.writeFileSync(target, frontmatter + markdown, "utf8");
	editSources[page] = source;
}

// Bookmarks to the five former roadmap URLs can include a verification section.
for (const version of ["1.2", "1.3", "1.4", "1.5", "1.6"]) {
	const destination = `./release-${version}`;
	const notice = `---\nsearch: false\neditLink: false\n---\n\n# Unity MCP ${version} release guide\n\n[Open the release guide](${destination}.md).\n`;
	fs.writeFileSync(path.join(siteRoot, "docs", `roadmap-${version}.md`), `${notice}\n${redirectScript(destination)}\n`);
}

if (brokenRows.length > 0) {
	console.error(
		`These table rows have more cells than their header, so GitHub and the site drop the rest of the row.\n` +
		`Write a "|" inside a cell as "\\|", also inside code:\n  ${brokenRows.join("\n  ")}`,
	);
	process.exit(1);
}

// ─── What the landing page takes from the README ──────────────

function readmeSection(readme, heading) {
	const marker = `\n## ${heading}\n`;
	const start = readme.indexOf(marker);
	if (start === -1) return "";
	const body = readme.slice(start + marker.length);
	const end = body.search(/\n## /);
	return end === -1 ? body : body.slice(0, end);
}

/** Inline Markdown of a README sentence → HTML (code spans kept, links reduced to their text). */
function inlineHtml(text) {
	const escapeHtml = (value) => value.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
	return text
		.split(/(`[^`]+`)/)
		.map((part) => {
			if (part.length > 2 && part.startsWith("`") && part.endsWith("`")) return `<code>${escapeHtml(part.slice(1, -1))}</code>`;
			return escapeHtml(part.replace(/\[([^\]]+)\]\([^)]+\)/g, "$1"));
		})
		.join("");
}

const readmePath = path.join(repoRoot, "README.md");
const readme = fs.existsSync(readmePath) ? `\n${readText(readmePath)}` : "";

const reasons = [...readmeSection(readme, "Why unity-mcp").matchAll(/^- \*\*(.+?)\*\*\s*(.+)$/gm)].map((match) => ({
	title: match[1].replace(/\.$/, ""),
	html: inlineHtml(match[2]),
}));

// The area table is the first table of the section; the generated tool list follows inside <details>.
const areas = readmeSection(readme, "What it can do")
	.split("<details")[0]
	.split("\n")
	.filter((line) => line.startsWith("| ") && !/^\|\s*-/.test(line) && !/^\|\s*Area\s*\|/.test(line))
	.map((line) => line.split("|").slice(1, -1).map((cell) => cell.trim()))
	.filter((cells) => cells.length === 3)
	.map(([area, tags, examples]) => ({
		area,
		tags: [...tags.matchAll(/`([^`]+)`/g)].map((match) => match[1]),
		examples: [...examples.matchAll(/`([^`]+)`/g)].map((match) => match[1]),
	}));

// ─── Data the theme and the config read ───────────────────────

const link = (page) => `/${page.replace(/(^|\/)index\.md$/, "$1").replace(/\.md$/, "")}`;
// Navigation labels: a guide title such as "Audio: sources, mixers — Unity 6" is listed as "Audio",
// a reference title such as "Modal dialogs — full reference" as "Modal dialogs".
const REFERENCE_LABELS = { "reference/tools.md": "Tool list", "reference/run-command.md": "run_command and reflection" };
const label = (page) => {
	const title = titles.get(page);
	if (REFERENCE_LABELS[page]) return REFERENCE_LABELS[page];
	if (page.startsWith("guides/")) return title.split(" — ")[0].split(": ")[0].trim();
	return page.startsWith("reference/") ? title.split(" — ")[0].trim() : title;
};
const entry = (page) => ({ text: label(page), link: link(page) });
const DOCS_ORDER = ["install", "configuration", "playtesting", "custom-tools", "architecture", "unity-official-tooling", "validation", "troubleshooting"];

const docPages = [...pages.values()].filter((page) => page.startsWith("docs/") && page !== "docs/index.md");
docPages.sort((a, b) => {
	const rank = (page) => {
		const at = DOCS_ORDER.indexOf(path.posix.basename(page, ".md"));
		return at === -1 ? DOCS_ORDER.length : at;
	};
	return rank(a) - rank(b) || a.localeCompare(b);
});
const guidePages = [...pages.values()].filter((page) => page.startsWith("guides/") && page !== "guides/index.md");
guidePages.sort((a, b) => label(a).localeCompare(label(b)));
const referencePages = [...pages.values()].filter((page) => page === TOOLS_PAGE);
const skillPages = [...pages.values()].filter((page) => page.startsWith("reference/") && page !== TOOLS_PAGE);
skillPages.sort((a, b) => label(a).localeCompare(label(b)));

const toolsPage = fs.existsSync(path.join(siteRoot, "reference", "tools.md")) ? readText(path.join(siteRoot, "reference", "tools.md")) : "";
const count = (pattern) => Number(pattern.exec(toolsPage)?.[1] ?? 0);

const siteData = {
	repoUrl,
	repoDir,
	repoSlug,
	siteUrl,
	// Match the Editor package to the published bundle even when main is ahead.
	registry: {
		url: `https://registry.modelcontextprotocol.io/?q=${encodeURIComponent(registry.name)}`,
		version: registry.version,
		bundleUrl: desktopBundle.identifier,
		openUpmUrl: `https://openupm.com/packages/${unityPackage.name}/`,
	},
	unityPackageGitUrl: `${repoUrl}.git?path=${repoDir}unity-plugin`,
	// Releases are tagged v<version>; the server, the Unity package and unity-mcp-ui share the version.
	unityPackageGitUrlPinned: `${repoUrl}.git?path=${repoDir}unity-plugin#v${manifest.version}`,
	serverVersion: manifest.version,
	unityPackageVersion: unityPackage.version,
	unityPackageName: unityPackage.name,
	unityMinimum: unityPackage.unity,
	toolCount: count(/^(\d+) tools\./m),
	localToolCount: count(/\*\*Local tools\*\* \((\d+)/),
	unityToolCount: count(/\*\*Unity Editor tools\*\* \((\d+)/),
	guideCount: guidePages.length,
	reasons,
	areas,
	has: {
		docs: pages.has("docs/README.md"),
		install: pages.has("docs/install.md"),
		architecture: pages.has("docs/architecture.md"),
		changelog: pages.has("CHANGELOG.md"),
		contributing: pages.has("CONTRIBUTING.md"),
		conduct: pages.has("CODE_OF_CONDUCT.md"),
		security: pages.has("SECURITY.md"),
	},
	sidebar: {
		docs: docPages.map(entry),
		guides: guidePages.map(entry),
		reference: referencePages.map(entry),
		skill: skillPages.map(entry),
	},
	editSources,
};

// Ship the copyright and license of each bundled font with the site.
const fontPackages = Object.keys(readJson(path.join(siteRoot, "package.json")).devDependencies)
	.filter((name) => /^@fontsource(?:-variable)?\//.test(name))
	.sort();
const notices = fontPackages.map((name) => {
	const license = readText(path.join(siteRoot, "node_modules", name, "LICENSE"));
	return `${name}\n\n${license.trimEnd()}\n`;
});
fs.writeFileSync(path.join(siteRoot, "public", "font-licenses.txt"), notices.join("\n"), "utf8");

fs.mkdirSync(generatedDir, { recursive: true });
fs.writeFileSync(path.join(generatedDir, "site-data.json"), `${JSON.stringify(siteData, null, "\t")}\n`, "utf8");

console.log(
	`synced ${pages.size} pages (${docPages.length} docs, ${guidePages.length} guides, ${referencePages.length + skillPages.length} reference), ` +
	`${reasons.length} reasons and ${areas.length} areas from the README, for ${repoUrl}`,
);
