<script setup lang="ts">
import { computed, ref } from "vue";
import { withBase } from "vitepress";
import site from "../../generated/site-data.json";

// The repository's own marketplace is "unity-mcp" (.claude-plugin/marketplace.json). A site built from a
// subfolder of a larger repository installs through that repository's marketplace, named after it.
const marketplace = site.repoDir ? site.repoSlug.split("/").pop() : "unity-mcp";

const startHref = withBase(site.has.install ? "/docs/install" : "/reference/tools");
const toolsHref = withBase("/reference/tools");
const guidesHref = withBase("/guides/");
const architectureHref = site.has.architecture ? withBase("/docs/architecture") : "";

interface Step {
	caption: string;
	code: string;
}
interface InstallTab {
	id: string;
	label: string;
	steps: Step[];
	note?: string;
}

const packageStep: Step = {
	caption: "Ask your agent to add the Unity package. Replace the example path with your project folder.",
	code: 'Call unity_install_package through unity_call with projectPath "C:/Projects/SpaceGame".',
};

const installTabs: InstallTab[] = [
	{
		id: "registry",
		label: "MCP Registry + OpenUPM",
		steps: [
			{
				caption: "Run this command from the Unity project root with npm and Node.js 22.9+ to install the matching Editor package.",
				code: `npx openupm-cli add ${site.unityPackageName}@${site.registry.version}`,
			},
		],
	},
	{
		id: "claude",
		label: "Claude Code",
		steps: [
			{
				caption: "Install the plugin, then start a new Claude Code session in your Unity project folder.",
				code: `/plugin marketplace add ${site.repoSlug}\n/plugin install unity-mcp@${marketplace}`,
			},
			packageStep,
		],
		note: `As a plugin, unity_install_package adds the Unity package by its git URL, pinned to the release tag v${site.serverVersion} by default. Unity fetches it with Git, so Git must be on PATH.`,
	},
	{
		id: "other",
		label: "Clone for stdio",
		steps: [
			{
				caption: "Clone the repository. The npm package named unity-mcp belongs to a different project. The launcher installs dependencies on first run.",
				code: `git clone ${site.repoUrl}`,
			},
			{
				caption: "Register the launcher as a stdio server and restart your client. For VS Code, Zed or Codex, use the config format in the full install guide.",
				code: '{\n  "mcpServers": {\n    "unity-mcp": {\n      "command": "node",\n      "args": ["/absolute/path/to/unity-mcp/bin/launch.cjs"]\n    }\n  }\n}',
			},
			packageStep,
		],
	},
	{
		id: "unity",
		label: "Unity via Git",
		steps: [
			{
				caption: `unity_install_package adds ${site.unityPackageName} for you. To add it yourself, use "Install package from git URL" in Unity's Package Manager ("Add package from git URL" in Unity 2022.3). Without a tag, Unity installs the latest commit.`,
				code: site.unityPackageGitUrl,
			},
			{
				caption: "To pin this release, use its tag.",
				code: site.unityPackageGitUrlPinned,
			},
		],
		note: "Git must be on PATH. This adds the Unity package only. Use one of the other tabs to set up the server in your MCP client.",
	},
];

const activeTab = ref(installTabs[0].id);
const activeInstall = computed(() => installTabs.find((tab) => tab.id === activeTab.value) ?? installTabs[0]);

const copied = ref("");
async function copy(code: string) {
	try {
		await navigator.clipboard.writeText(code);
		copied.value = code;
		window.setTimeout(() => {
			if (copied.value === code) copied.value = "";
		}, 1600);
	} catch {
		copied.value = "";
	}
}

// Tool and action names are the real ones. Results are shortened to a word.
const session = [
	{ tool: "unity_get_status", args: "", result: "bridgeConnected: true" },
	{ tool: "unity_manage_script", args: "create Assets/Scripts/Dash.cs", result: "compiled, 0 errors" },
	{ tool: "unity_manage_editor", args: "play", result: "play mode" },
	{ tool: "unity_simulate_input", args: "key_press space", result: "sent" },
	{ tool: "unity_visual_baseline", args: "check dash-start", result: "matches" },
	{ tool: "unity_run_tests", args: "run EditMode", result: "passed" },
];
</script>

<template>
	<div class="um-home">
		<section class="hero">
			<div class="hero-copy">
				<p class="kicker">MCP server for the Unity Editor</p>
				<h1>Your coding agent, inside the Unity Editor.</h1>
				<p class="lede">
					unity-mcp gives an agent {{ site.toolCount }} tools to author scenes, scripts and assets, play the game with simulated input, and check
					the result with screenshots, the profiler and tests. It keeps answering through compiles, domain reloads and modal dialogs.
				</p>
				<div class="actions">
					<a class="button primary" :href="startHref">Install</a>
					<a class="button" :href="toolsHref">Browse the {{ site.toolCount }} tools</a>
					<a class="button quiet" :href="site.repoUrl" rel="noopener">GitHub</a>
				</div>
			</div>

			<figure class="session" aria-label="Example session">
				<div class="session-bar">
					<span class="transport" aria-hidden="true">
						<svg viewBox="0 0 12 12" class="on"><path d="M3 1.5v9l7.5-4.5z" /></svg>
						<svg viewBox="0 0 12 12"><path d="M2.5 1.5h2.5v9H2.5zM7 1.5h2.5v9H7z" /></svg>
						<svg viewBox="0 0 12 12"><path d="M1.5 1.5v9L7 6zM8 1.5h2v9H8z" /></svg>
					</span>
					<span class="session-title">SpaceGame</span>
					<span class="session-tag">example session</span>
				</div>
				<ol class="calls">
					<li v-for="call in session" :key="call.tool">
						<span class="call"><span class="tool">{{ call.tool }}</span><span v-if="call.args" class="args">{{ call.args }}</span></span>
						<span class="result">{{ call.result }}</span>
					</li>
				</ol>
				<figcaption>Tool and action names are real. Results are shortened.</figcaption>
			</figure>
		</section>

		<dl class="facts">
			<div>
				<dt>{{ site.toolCount }} tools</dt>
				<dd>{{ site.localToolCount }} run in the server, {{ site.unityToolCount }} in the editor</dd>
			</div>
			<div>
				<dt>{{ site.guideCount }} domain guides</dt>
				<dd>shipped as an agent skill, from physics to UI Toolkit</dd>
			</div>
			<div>
				<dt>Unity {{ site.unityMinimum }}+</dt>
				<dd>Unity 6 recommended</dd>
			</div>
			<div>
				<dt>Local only</dt>
				<dd>Node.js, loopback, no account</dd>
			</div>
		</dl>

		<section class="block install" aria-labelledby="install-title">
			<header>
				<h2 id="install-title">Install</h2>
				<p>Set up one server in your MCP client and add the matching Unity package to each project. The server runs on Node.js 20 or newer.</p>
			</header>
			<div class="install-body">
				<div class="tabs" role="tablist" aria-label="Install method">
					<button
						v-for="tab in installTabs"
						:id="`install-tab-${tab.id}`"
						:key="tab.id"
						type="button"
						role="tab"
						:aria-selected="tab.id === activeTab"
						:aria-controls="`install-panel-${tab.id}`"
						:class="{ active: tab.id === activeTab }"
						@click="activeTab = tab.id"
					>
						{{ tab.label }}
					</button>
				</div>
				<div :id="`install-panel-${activeInstall.id}`" class="panel" role="tabpanel" :aria-labelledby="`install-tab-${activeInstall.id}`">
					<div v-if="activeInstall.id === 'registry'" class="step">
						<h3>1. Install the server</h3>
						<p>
							Open the bundle in an MCPB-compatible client such as Claude Desktop. If you have several Editors open,
							set <strong>Unity project directory</strong> to the folder containing <code>Assets</code> and <code>Packages</code>.
						</p>
						<div class="bundle-links">
							<a class="button primary" :href="site.registry.bundleUrl">Download .mcpb · {{ site.registry.version }}</a>
							<a :href="site.registry.url">Official MCP Registry</a>
						</div>
					</div>
					<div v-for="step in activeInstall.steps" :key="step.code" class="step">
						<h3 v-if="activeInstall.id === 'registry'">2. Add the Unity package</h3>
						<p>{{ step.caption }}</p>
						<div class="snippet">
							<pre><code>{{ step.code }}</code></pre>
							<button type="button" class="copy" @click="copy(step.code)">{{ copied === step.code ? "Copied" : "Copy" }}</button>
						</div>
						<p v-if="activeInstall.id === 'registry'" class="note">
							<a :href="site.registry.openUpmUrl">View on OpenUPM</a>
							<span v-if="site.has.install"> or <a :href="`${startHref}#openupm`">install in Unity's Package Manager</a> without the CLI.</span>
						</p>
					</div>
					<p v-if="activeInstall.note" class="note">{{ activeInstall.note }}</p>
					<p class="note">
						Open the project in Unity and wait for compilation to finish. Ask your agent to run <code>unity_get_status</code>
						and confirm <code>bridgeConnected: true</code>. If the Editor does not connect, run <code>unity_doctor</code>.
						<a v-if="site.has.install" :href="startHref">Full install guide</a>
					</p>
				</div>
			</div>
		</section>

		<section v-if="site.reasons.length" class="block" aria-labelledby="why-title">
			<header>
				<h2 id="why-title">What it does differently</h2>
			</header>
			<ul class="reasons">
				<li v-for="reason in site.reasons" :key="reason.title">
					<h3>{{ reason.title }}</h3>
					<p v-html="reason.html" />
				</li>
			</ul>
		</section>

		<section class="block" aria-labelledby="how-title">
			<header>
				<h2 id="how-title">How it connects</h2>
				<p>Everything runs on your machine. The agent talks to a Node.js server, and the server talks to a C# package inside the editor.</p>
			</header>
			<div class="wire" role="img" aria-label="The MCP client connects to the unity-mcp server over stdio or HTTP. The server connects to the Unity Editor and to development players over loopback TCP with a token.">
				<div class="node agent">
					<span class="role">Agent</span>
					<strong>Your MCP client</strong>
					<span>Claude Code, Codex, Cursor, VS Code and others</span>
				</div>
				<div class="link"><span>stdio or HTTP</span></div>
				<div class="node server">
					<span class="role">Server</span>
					<strong>unity-mcp</strong>
					<span>Node.js, {{ site.localToolCount }} local tools, jobs and routing</span>
				</div>
				<div class="link"><span>TCP on 127.0.0.1, session token</span></div>
				<div class="targets">
					<div class="node editor">
						<span class="role">Editor</span>
						<strong>Unity Editor</strong>
						<span>{{ site.unityPackageName }}, {{ site.unityToolCount }} tools on the main thread</span>
					</div>
					<div class="node editor">
						<span class="role">Player</span>
						<strong>Development build</strong>
						<span>optional bridge, loopback, token per run</span>
					</div>
				</div>
			</div>
			<p v-if="architectureHref" class="more"><a :href="architectureHref">Read how the bridge works</a></p>
		</section>

		<section v-if="site.areas.length" class="block" aria-labelledby="areas-title">
			<header>
				<h2 id="areas-title">What the tools cover</h2>
				<p>
					Tools carry tags, and <code>unity_list_tools</code> filters the live list by tag or by text. A client that hides tools can still reach
					every one of them through <code>unity_call</code>.
				</p>
			</header>
			<div class="areas-wrap">
				<table class="areas">
					<thead>
						<tr>
							<th scope="col">Area</th>
							<th scope="col">Tags</th>
							<th scope="col">For example</th>
						</tr>
					</thead>
					<tbody>
						<tr v-for="area in site.areas" :key="area.area">
							<th scope="row">{{ area.area }}</th>
							<td>
								<span v-for="tag in area.tags" :key="tag" class="tag">{{ tag }}</span>
							</td>
							<td>
								<code v-for="tool in area.examples.slice(0, 4)" :key="tool">{{ tool }}</code>
							</td>
						</tr>
					</tbody>
				</table>
			</div>
			<p class="more"><a :href="toolsHref">All {{ site.toolCount }} tools with their actions</a></p>
		</section>

		<section v-if="site.sidebar.guides.length" class="block" aria-labelledby="guides-title">
			<header>
				<h2 id="guides-title">Domain guides</h2>
				<p>
					The agent skill carries {{ site.guideCount }} guides that map Unity tasks to tool calls. Agents load the one they need. You can read them
					here.
				</p>
			</header>
			<ul class="guides">
				<li v-for="guide in site.sidebar.guides" :key="guide.link">
					<a :href="withBase(guide.link)">{{ guide.text }}</a>
				</li>
			</ul>
			<p class="more"><a :href="guidesHref">Guide overview</a></p>
		</section>
	</div>
</template>

<style scoped>
.um-home {
	max-width: 1152px;
	margin: 0 auto;
	padding: 0 24px 72px;
	color: var(--um-ink);
}

h1,
h2,
h3 {
	font-family: var(--um-font-display);
	text-wrap: balance;
}

a {
	color: var(--um-accent);
	text-decoration: underline;
	text-decoration-color: color-mix(in srgb, var(--um-accent) 40%, transparent);
	text-underline-offset: 3px;
}

a:hover {
	color: var(--um-accent-strong);
	text-decoration-color: currentColor;
}

code {
	font-family: var(--vp-font-family-mono);
	font-size: 0.86em;
}

/* ─── Hero ─────────────────────────────────────────────────── */

.hero {
	display: grid;
	grid-template-columns: minmax(0, 1.05fr) minmax(0, 0.95fr);
	gap: 56px;
	align-items: center;
	padding: 64px 0 48px;
}

.kicker {
	margin: 0 0 16px;
	font-family: var(--vp-font-family-mono);
	font-size: 13px;
	letter-spacing: 0.04em;
	text-transform: uppercase;
	color: var(--um-accent);
}

h1 {
	margin: 0;
	font-size: clamp(38px, 5.4vw, 60px);
	line-height: 1.04;
	font-weight: 680;
	letter-spacing: -0.03em;
}

.lede {
	max-width: 56ch;
	margin: 24px 0 0;
	font-size: 18px;
	line-height: 1.6;
	color: var(--um-muted);
}

.actions {
	display: flex;
	flex-wrap: wrap;
	gap: 12px;
	margin-top: 32px;
}

.button {
	display: inline-flex;
	align-items: center;
	min-height: 44px;
	padding: 0 20px;
	border: 1px solid var(--vp-c-border);
	border-radius: 6px;
	background: var(--um-surface);
	color: var(--um-ink);
	font-weight: 600;
	font-size: 15px;
	text-decoration: none;
	transition: border-color 0.15s, background-color 0.15s, color 0.15s;
}

.button:hover {
	border-color: var(--um-ink);
	color: var(--um-ink);
}

.button.primary {
	border-color: var(--um-accent);
	background: var(--um-accent);
	color: var(--um-on-accent);
}

.button.primary:hover {
	border-color: var(--um-accent-strong);
	background: var(--um-accent-strong);
	color: var(--um-on-accent);
}

.button.quiet {
	border-color: transparent;
	background: transparent;
	color: var(--um-muted);
}

.button.quiet:hover {
	border-color: transparent;
	color: var(--um-ink);
}

/* ─── Session panel ────────────────────────────────────────── */

.session {
	margin: 0;
	border: 1px solid var(--um-panel-line);
	border-radius: 10px;
	background: var(--um-panel);
	color: var(--um-panel-ink);
	font-family: var(--vp-font-family-mono);
	font-size: 13px;
	box-shadow: 0 24px 48px -28px rgba(10, 12, 16, 0.55);
	overflow: hidden;
}

.session-bar {
	display: flex;
	align-items: center;
	gap: 12px;
	padding: 10px 14px;
	border-bottom: 1px solid var(--um-panel-line);
	color: var(--um-panel-muted);
}

.transport {
	display: inline-flex;
	gap: 2px;
	padding: 2px;
	border: 1px solid var(--um-panel-line);
	border-radius: 5px;
}

.transport svg {
	width: 22px;
	height: 18px;
	padding: 3px 5px;
	border-radius: 3px;
	fill: var(--um-panel-muted);
}

.transport svg.on {
	background: color-mix(in srgb, var(--um-panel-accent) 22%, transparent);
	fill: var(--um-panel-accent);
}

.session-title {
	color: var(--um-panel-ink);
	font-weight: 500;
}

.session-tag {
	margin-left: auto;
	font-size: 11px;
	letter-spacing: 0.06em;
	text-transform: uppercase;
}

.calls {
	margin: 0;
	padding: 6px 0;
	list-style: none;
}

.calls li {
	display: flex;
	flex-wrap: wrap;
	align-items: baseline;
	justify-content: space-between;
	gap: 4px 16px;
	padding: 9px 14px;
}

.calls li + li {
	border-top: 1px solid color-mix(in srgb, var(--um-panel-line) 60%, transparent);
}

.call {
	display: inline-flex;
	flex-wrap: wrap;
	gap: 2px 10px;
	min-width: 0;
}

.tool {
	color: var(--um-panel-accent);
	font-weight: 500;
}

.args {
	color: var(--um-panel-muted);
	overflow-wrap: anywhere;
}

.result {
	display: inline-flex;
	align-items: center;
	gap: 7px;
	color: var(--um-panel-ink);
	white-space: nowrap;
}

.result::before {
	content: "";
	width: 7px;
	height: 7px;
	border-radius: 50%;
	background: var(--um-panel-ok);
}

.session figcaption {
	padding: 9px 14px 11px;
	border-top: 1px solid var(--um-panel-line);
	color: var(--um-panel-muted);
	font-family: var(--vp-font-family-base);
	font-size: 12px;
}

/* ─── Facts ────────────────────────────────────────────────── */

.facts {
	display: grid;
	grid-template-columns: repeat(4, minmax(0, 1fr));
	margin: 0;
	border-top: 1px solid var(--um-line);
	border-bottom: 1px solid var(--um-line);
}

.facts > div {
	padding: 20px 24px 20px 0;
}

.facts > div + div {
	padding-left: 24px;
	border-left: 1px solid var(--um-line);
}

.facts dt {
	font-family: var(--um-font-display);
	font-size: 22px;
	font-weight: 640;
	letter-spacing: -0.015em;
	font-variant-numeric: tabular-nums;
}

.facts dd {
	margin: 4px 0 0;
	font-size: 14px;
	line-height: 1.45;
	color: var(--um-muted);
}

/* ─── Sections ─────────────────────────────────────────────── */

.block {
	display: grid;
	grid-template-columns: minmax(0, 1fr);
	gap: 28px;
	padding-top: 72px;
}

.block > header {
	max-width: 68ch;
}

h2 {
	margin: 0;
	font-size: clamp(26px, 3vw, 34px);
	line-height: 1.15;
	font-weight: 650;
	letter-spacing: -0.022em;
}

.block > header p {
	margin: 12px 0 0;
	font-size: 16px;
	line-height: 1.6;
	color: var(--um-muted);
}

.more {
	margin: 0;
	font-weight: 600;
	font-size: 15px;
}

/* ─── Install ──────────────────────────────────────────────── */

.install-body {
	border: 1px solid var(--um-line);
	border-radius: 10px;
	background: var(--um-surface);
	overflow: hidden;
}

.tabs {
	display: flex;
	flex-wrap: wrap;
	border-bottom: 1px solid var(--um-line);
	background: var(--um-sunken);
}

.tabs button {
	min-height: 46px;
	padding: 0 20px;
	border-bottom: 2px solid transparent;
	margin-bottom: -1px;
	color: var(--um-muted);
	font-family: var(--vp-font-family-base);
	font-size: 15px;
	font-weight: 600;
}

.tabs button:hover {
	color: var(--um-ink);
}

.tabs button.active {
	border-bottom-color: var(--um-accent);
	background: var(--um-surface);
	color: var(--um-ink);
}

/* minmax(0, 1fr): a long code line scrolls inside its box instead of widening the column */
.panel {
	display: grid;
	grid-template-columns: minmax(0, 1fr);
	gap: 20px;
	padding: 24px;
}

.step {
	display: grid;
	grid-template-columns: minmax(0, 1fr);
	gap: 10px;
}

.step h3 {
	margin: 0;
	font-size: 19px;
	font-weight: 600;
}

.bundle-links {
	display: flex;
	flex-wrap: wrap;
	align-items: center;
	gap: 12px 20px;
	font-size: 15px;
}

.step p,
.note {
	max-width: 72ch;
	margin: 0;
	font-size: 15px;
	line-height: 1.55;
}

.note {
	color: var(--um-muted);
}

.snippet {
	display: grid;
	grid-template-columns: minmax(0, 1fr) auto;
	align-items: start;
	border: 1px solid var(--um-line);
	border-radius: 6px;
	background: var(--vp-code-block-bg);
}

.snippet pre {
	margin: 0;
	padding: 14px 16px;
	overflow-x: auto;
}

.snippet code {
	font-size: 13.5px;
	line-height: 1.6;
	color: var(--um-ink);
	white-space: pre;
}

.copy {
	margin: 10px 8px 0 0;
	min-height: 30px;
	padding: 0 12px;
	border: 1px solid var(--vp-c-border);
	border-radius: 5px;
	background: var(--um-surface);
	color: var(--um-muted);
	font-family: var(--vp-font-family-base);
	font-size: 13px;
	font-weight: 600;
}

.copy:hover {
	border-color: var(--um-ink);
	color: var(--um-ink);
}

/* ─── Reasons ──────────────────────────────────────────────── */

.reasons {
	display: grid;
	grid-template-columns: repeat(2, minmax(0, 1fr));
	gap: 0 56px;
	margin: 0;
	padding: 0;
	list-style: none;
}

.reasons li {
	padding: 22px 0 24px;
	border-top: 1px solid var(--um-line);
}

.reasons h3 {
	margin: 0;
	font-size: 19px;
	line-height: 1.3;
	font-weight: 630;
	letter-spacing: -0.01em;
}

.reasons p {
	margin: 8px 0 0;
	font-size: 15px;
	line-height: 1.6;
	color: var(--um-muted);
}

.reasons :deep(code) {
	color: var(--vp-code-color);
	overflow-wrap: anywhere;
}

/* ─── Wire diagram ─────────────────────────────────────────── */

.wire {
	display: grid;
	grid-template-columns: minmax(0, 1fr) auto minmax(0, 1fr) auto minmax(0, 1fr);
	align-items: center;
}

.node {
	display: grid;
	gap: 4px;
	padding: 16px 18px;
	border: 1px solid var(--um-line);
	border-left: 3px solid var(--um-muted);
	border-radius: 6px;
	background: var(--um-surface);
	font-size: 14px;
	line-height: 1.45;
	color: var(--um-muted);
}

.node strong {
	font-family: var(--um-font-display);
	font-size: 18px;
	font-weight: 630;
	color: var(--um-ink);
}

.node .role {
	font-family: var(--vp-font-family-mono);
	font-size: 11px;
	letter-spacing: 0.06em;
	text-transform: uppercase;
}

.node.server {
	border-left-color: var(--um-accent);
}

.node.server .role {
	color: var(--um-accent);
}

.node.editor {
	border-left-color: var(--um-editor);
}

.node.editor .role {
	color: var(--um-editor);
}

.targets {
	display: grid;
	gap: 12px;
}

.link {
	position: relative;
	width: 148px;
	padding: 0 10px 14px;
	font-family: var(--vp-font-family-mono);
	font-size: 11.5px;
	line-height: 1.35;
	text-align: center;
	color: var(--um-muted);
}

.link::after {
	content: "";
	position: absolute;
	right: 6px;
	bottom: 4px;
	left: 6px;
	height: 1px;
	background: var(--vp-c-border);
}

.link::before {
	content: "";
	position: absolute;
	right: 6px;
	bottom: 1px;
	width: 7px;
	height: 7px;
	border-top: 1px solid var(--vp-c-border);
	border-right: 1px solid var(--vp-c-border);
	transform: rotate(45deg);
}

/* ─── Areas ────────────────────────────────────────────────── */

.areas-wrap {
	overflow-x: auto;
}

.areas {
	width: 100%;
	min-width: 640px;
	border-collapse: collapse;
	font-size: 14.5px;
	line-height: 1.5;
}

.areas th,
.areas td {
	padding: 12px 16px 12px 0;
	border-top: 1px solid var(--um-line);
	text-align: left;
	vertical-align: top;
}

.areas thead th {
	border-top: 0;
	font-family: var(--vp-font-family-mono);
	font-size: 11.5px;
	font-weight: 500;
	letter-spacing: 0.06em;
	text-transform: uppercase;
	color: var(--um-muted);
}

.areas tbody th {
	font-weight: 600;
	white-space: nowrap;
}

.tag {
	display: inline-block;
	margin: 0 6px 4px 0;
	padding: 1px 8px;
	border: 1px solid var(--um-line);
	border-radius: 999px;
	font-family: var(--vp-font-family-mono);
	font-size: 12px;
	color: var(--um-muted);
}

.areas td code {
	display: inline-block;
	margin: 0 12px 2px 0;
	color: var(--vp-code-color);
	white-space: nowrap;
}

/* ─── Guides ───────────────────────────────────────────────── */

.guides {
	columns: 3 220px;
	column-gap: 40px;
	margin: 0;
	padding: 0;
	list-style: none;
}

.guides li {
	break-inside: avoid;
	padding: 7px 0;
	border-top: 1px solid var(--um-line);
	font-size: 15px;
}

.guides a {
	color: var(--um-ink);
	text-decoration: none;
}

.guides a:hover {
	color: var(--um-accent);
}

/* ─── Narrow screens ───────────────────────────────────────── */

@media (max-width: 960px) {
	.hero {
		grid-template-columns: minmax(0, 1fr);
		gap: 40px;
		padding: 40px 0 40px;
	}

	.facts {
		grid-template-columns: repeat(2, minmax(0, 1fr));
	}

	.facts > div:nth-child(odd) {
		padding-left: 0;
		border-left: 0;
	}

	.facts > div:nth-child(n + 3) {
		border-top: 1px solid var(--um-line);
	}

	.wire {
		grid-template-columns: minmax(0, 1fr);
	}

	.link {
		width: auto;
		padding: 12px 0 12px 22px;
		text-align: left;
	}

	.link::after {
		top: 4px;
		right: auto;
		bottom: 4px;
		left: 8px;
		width: 1px;
		height: auto;
	}

	.link::before {
		right: auto;
		bottom: 5px;
		left: 5px;
		transform: rotate(135deg);
	}
}

@media (max-width: 640px) {
	.um-home {
		padding: 0 16px 56px;
	}

	.reasons {
		grid-template-columns: minmax(0, 1fr);
	}

	.block {
		padding-top: 56px;
	}

	.panel {
		padding: 16px;
	}

	.tabs button {
		padding: 0 14px;
		font-size: 14px;
	}

	.snippet code {
		white-space: pre-wrap;
		overflow-wrap: anywhere;
	}
}

@media (prefers-reduced-motion: reduce) {
	.button {
		transition: none;
	}
}
</style>
