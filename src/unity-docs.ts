/**
 * unity_docs — fetch official Unity scripting documentation pages.
 *
 * Pure helpers (version normalization, URL candidates, HTML stripping) are
 * exported for unit testing. No third-party dependencies: uses global fetch
 * (Node 18+) and hand-rolled HTML-to-text conversion.
 */

import * as fs from "node:fs";
import * as path from "node:path";

const FETCH_TIMEOUT_MS = 10_000;
const MAX_OUTPUT_CHARS = 8_000;

/**
 * Normalize a Unity version string to the docs URL scheme (major.minor).
 * "6000.4.1f1" → "6000.4", "2021.3" → "2021.3".
 * Returns null for "current", empty, or unparsable input (meaning: use the
 * versionless current docs).
 */
export function normalizeDocsVersion(version?: string | null): string | null {
	if (!version) return null;
	const trimmed = version.trim();
	if (trimmed.length === 0 || trimmed.toLowerCase() === "current") return null;
	const match = trimmed.match(/^(\d+\.\d+)/);
	return match ? match[1] : null;
}

/** Base ScriptReference URL for a normalized version (null → current docs). */
export function docsBaseUrl(version: string | null): string {
	return version
		? `https://docs.unity3d.com/${version}/Documentation/ScriptReference/`
		: "https://docs.unity3d.com/ScriptReference/";
}

/**
 * Candidate page URLs for a query, in the order they should be tried.
 * "Rigidbody" → [Rigidbody.html]
 * "Rigidbody.AddForce" → [Rigidbody.AddForce.html, Rigidbody-AddForce.html]
 * (methods use the dot form, properties the dash form; namespaced classes
 * like "AI.NavMeshAgent" are covered by the dot form.)
 */
export function buildCandidateUrls(query: string, baseUrl: string): string[] {
	const urls = [`${baseUrl}${query}.html`];
	const lastDot = query.lastIndexOf(".");
	if (lastDot > 0 && lastDot < query.length - 1) {
		const dashForm = `${query.slice(0, lastDot)}-${query.slice(lastDot + 1)}`;
		urls.push(`${baseUrl}${dashForm}.html`);
	}
	return urls;
}

function decodeEntities(text: string): string {
	return text
		.replace(/&#x([0-9a-fA-F]+);/g, (_, hex: string) => String.fromCodePoint(parseInt(hex, 16)))
		.replace(/&#(\d+);/g, (_, dec: string) => String.fromCodePoint(parseInt(dec, 10)))
		.replace(/&nbsp;/g, " ")
		.replace(/&quot;/g, '"')
		.replace(/&#39;|&apos;/g, "'")
		.replace(/&lt;/g, "<")
		.replace(/&gt;/g, ">")
		.replace(/&amp;/g, "&");
}

/**
 * Removes every `<div>` whose class list contains `className`, with
 * everything nested inside it (div depth is counted, so nested divs are fine).
 */
export function removeDivsByClass(html: string, className: string): string {
	const opener = new RegExp(`<div\\b[^>]*\\bclass\\s*=\\s*["'][^"']*\\b${className.replace(/[-]/g, "\\-")}\\b[^"']*["'][^>]*>`, "i");
	let out = html;
	for (let guard = 0; guard < 50; guard++) {
		const m = opener.exec(out);
		if (!m) break;
		const tags = /<div\b[^>]*>|<\/div\s*>/gi;
		tags.lastIndex = m.index + m[0].length;
		let depth = 1;
		let end = out.length;
		for (let t = tags.exec(out); t; t = tags.exec(out)) {
			depth += t[0][1] === "/" ? -1 : 1;
			if (depth === 0) {
				end = t.index + t[0].length;
				break;
			}
		}
		out = out.slice(0, m.index) + out.slice(end);
	}
	return out;
}

/**
 * Page chrome that is not documentation: the "Leave feedback" link, the
 * "Suggest a change" form (with its success/failure messages and name/email
 * fields) and the "Switch to Manual" button.
 */
function stripDocsChrome(html: string): string {
	let out = removeDivsByClass(html, "scrollToFeedback");
	out = removeDivsByClass(out, "suggest");
	return out.replace(/<a\b[^>]*\bclass\s*=\s*["'][^"']*\bswitch-link\b[^>]*>[\s\S]*?<\/a>/gi, "");
}

/**
 * Convert a Unity docs HTML page to readable plain text.
 * Extracts the main content section, drops scripts/styles/nav, converts
 * block-level tags to line breaks, strips remaining tags, decodes entities,
 * and collapses whitespace.
 */
export function extractReadableText(html: string): string {
	let content = html;

	// Prefer the main content area: Unity docs wrap it in <div class="section">.
	const sectionStart = content.indexOf('<div class="section">');
	if (sectionStart >= 0) {
		content = content.slice(sectionStart);
		const footerStart = content.search(/<div[^>]*class="footer/);
		if (footerStart > 0) content = content.slice(0, footerStart);
	} else {
		const bodyMatch = content.match(/<body[^>]*>([\s\S]*?)<\/body>/i);
		if (bodyMatch) content = bodyMatch[1];
	}

	content = stripDocsChrome(content)
		.replace(/<!--[\s\S]*?-->/g, "")
		.replace(/<script[^>]*>[\s\S]*?<\/script>/gi, "")
		.replace(/<style[^>]*>[\s\S]*?<\/style>/gi, "")
		.replace(/<nav[^>]*>[\s\S]*?<\/nav>/gi, "")
		// Block-level closers / breaks become newlines so structure survives.
		.replace(/<\/(p|div|h[1-6]|li|tr|table|ul|ol|pre|section)>/gi, "\n")
		.replace(/<(br|hr)\s*\/?>/gi, "\n")
		// Everything else is stripped.
		.replace(/<[^>]+>/g, "");

	content = decodeEntities(content);

	// Collapse horizontal whitespace, then squeeze blank lines.
	return content
		.split("\n")
		.map((line) => line.replace(/[ \t\u00a0]+/g, " ").trim())
		.join("\n")
		.replace(/\n{3,}/g, "\n\n")
		.trim();
}

/** Read m_EditorVersion from a project's ProjectSettings/ProjectVersion.txt. */
export function readProjectVersion(projectPath: string): string | null {
	try {
		const raw = fs.readFileSync(
			path.join(projectPath, "ProjectSettings", "ProjectVersion.txt"),
			"utf8",
		);
		const match = raw.match(/^m_EditorVersion:\s*(\S+)/m);
		return match ? match[1] : null;
	} catch {
		return null;
	}
}

/**
 * Resolve which docs version to use: explicit arg → bridge-reported version →
 * project's ProjectVersion.txt → null (current docs).
 */
export function resolveDocsVersion(
	explicit: string | undefined,
	bridgeVersion: string | null,
	projectPath: string | undefined,
): string | null {
	if (explicit) return normalizeDocsVersion(explicit);
	const fromBridge = normalizeDocsVersion(bridgeVersion);
	if (fromBridge) return fromBridge;
	if (projectPath) {
		const fromProject = normalizeDocsVersion(readProjectVersion(projectPath));
		if (fromProject) return fromProject;
	}
	return null;
}

async function fetchPage(url: string): Promise<{ status: number; html: string | null; finalUrl: string }> {
	const controller = new AbortController();
	const timer = setTimeout(() => controller.abort(), FETCH_TIMEOUT_MS);
	try {
		const res = await fetch(url, {
			redirect: "follow",
			signal: controller.signal,
			headers: { "User-Agent": "unity-mcp-docs/1.0", Accept: "text/html" },
		});
		if (!res.ok) {
			// Drain the body so the socket is released cleanly.
			await res.arrayBuffer().catch(() => undefined);
			return { status: res.status, html: null, finalUrl: res.url || url };
		}
		return { status: res.status, html: await res.text(), finalUrl: res.url || url };
	} finally {
		clearTimeout(timer);
	}
}

export interface UnityDocsResult {
	query: string;
	version: string;
	url: string;
	text: string;
	truncated?: boolean;
	note?: string;
}

/**
 * Fetch the Unity ScriptReference page for a query ("Rigidbody" or
 * "Rigidbody.AddForce"), trying dot- and dash-form URLs in order.
 */
export async function fetchUnityDocs(
	query: string,
	version: string | null,
): Promise<UnityDocsResult> {
	if (!/^[A-Za-z_][A-Za-z0-9_.]*$/.test(query)) {
		throw new Error(
			`Invalid query "${query}". Use a Unity class name like "Rigidbody" or "Class.member" like "Rigidbody.AddForce".`,
		);
	}

	const baseUrl = docsBaseUrl(version);
	const candidates = buildCandidateUrls(query, baseUrl);
	const attempts: string[] = [];

	for (const url of candidates) {
		attempts.push(url);
		let page: Awaited<ReturnType<typeof fetchPage>>;
		try {
			page = await fetchPage(url);
		} catch (err) {
			const msg = err instanceof Error ? err.message : String(err);
			throw new Error(`Failed to fetch ${url}: ${msg}`);
		}
		if (page.html === null) continue; // 404 etc. — try next candidate

		let text = extractReadableText(page.html);
		let truncated = false;
		if (text.length > MAX_OUTPUT_CHARS) {
			text = text.slice(0, MAX_OUTPUT_CHARS);
			truncated = true;
		}

		return {
			query,
			version: version ?? "current",
			url: page.finalUrl,
			text,
			...(truncated && {
				truncated: true,
				note: `Output truncated at ${MAX_OUTPUT_CHARS} characters. Full page: ${page.finalUrl}`,
			}),
		};
	}

	throw new Error(
		`No Unity documentation page found for "${query}" (${version ?? "current"} docs). ` +
		`Tried: ${attempts.join(", ")}. ` +
		"Check the spelling/casing, try a different version, or use the unity_reflect tool to verify the API via live reflection (works offline).",
	);
}
