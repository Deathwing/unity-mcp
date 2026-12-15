import { createHash, randomUUID } from "node:crypto";
import { constants, createReadStream } from "node:fs";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { PNG } from "pngjs";
import { z } from "zod";

const name = z.string().trim().min(1).max(200);
const note = z.string().trim().min(1).max(1500);
const file = z.string().min(1).max(700);
const sha = z.string().regex(/^[0-9a-f]{64}$/i).transform(s => s.toLowerCase());
const ms = z.number().finite().min(0).max(31_536_000_000);
const reference = z.object({ file, sha256: sha.optional() });
const attachment = z.object({
	kind: z.enum(["screenshot", "replay", "receipt", "trace"]),
	path: file, label: name.optional(), sha256: sha.optional(),
});
const step = z.object({
	name, status: z.enum(["passed", "failed", "blocked", "skipped"]),
	reason: note.optional(), durationMs: ms.optional(), metric: name.optional(),
	samplesMs: z.array(ms).max(100_000).optional(), evidence: z.array(attachment).max(20).default([]),
});
const runSchema = z.object({
	schemaVersion: z.literal(1), id: name, platform: name, startedAt: z.iso.datetime({ offset: true }).optional(),
	device: z.object({ model: name.optional(), os: name.optional(), cpu: name.optional(), gpu: name.optional(), memoryMB: z.number().int().positive().optional() }).default({}),
	build: z.object({ name: name.optional(), unity: name.optional(), server: name.optional(), plugin: name.optional(),
		commit: z.string().regex(/^[0-9a-f]{7,64}$/i).optional(), sha256: sha.optional(), fingerprint: name.optional() }).default({}),
	steps: z.array(step).min(1).max(1000),
});
const manifestSchema = z.object({
	schemaVersion: z.literal(1), title: name, runs: z.array(reference).max(128),
	unavailable: z.array(z.object({ platform: name, stage: name, reason: note })).max(128).default([]),
	redact: z.array(z.string().min(2).max(200)).max(128).default([]),
}).refine(m => m.runs.length + m.unavailable.length > 0, "Declare a run or an unavailable stage.");

type Run = z.infer<typeof runSchema>;
type Step = z.infer<typeof step>;
type Attachment = z.infer<typeof attachment>;
type Status = Step["status"];
type Evidence = { kind: Attachment["kind"]; label: string; hash?: string; bytes?: number; link?: string; thumbnail?: string; issue?: string };
type Result = { run: Run; sourceHash: string; evidence: Evidence[][] };
const maxJson = 8 * 1024 * 1024;
const maxSingleAttachment = 512 * 1024 * 1024;
const marker = "<!-- unity-mcp-mission-report:v1 -->";
const digest = (data: Buffer) => createHash("sha256").update(data).digest("hex");

function inside(root: string, candidate: string): boolean {
	const relative = path.relative(root, candidate);
	return !path.isAbsolute(relative) && relative !== ".." && !relative.startsWith(".." + path.sep);
}

async function resolveInput(root: string, owner: string, input: string): Promise<string> {
	if (path.isAbsolute(input) || /[\\:\x00-\x1f]/.test(input) || input.startsWith("//")) throw new Error("Unportable evidence path");
	const absolute = path.resolve(owner, input);
	if (!inside(root, absolute)) throw new Error("Evidence path leaves the bundle");
	const real = await fs.realpath(absolute);
	if (!inside(root, real)) throw new Error("Evidence link leaves the bundle");
	return real;
}

async function readJson(input: string): Promise<{ data: unknown; hash: string }> {
	const handle = await fs.open(input, "r");
	try {
		const stat = await handle.stat();
		if (!stat.isFile() || stat.size > maxJson) throw new Error("JSON input exceeds 8 MiB or is not a regular file");
		const bytes = await handle.readFile();
		if (bytes.length > maxJson) throw new Error("JSON input grew past 8 MiB");
		return { data: JSON.parse(bytes.toString("utf8").replace(/^\uFEFF/, "")), hash: digest(bytes) };
	} finally { await handle.close(); }
}

function validated<T>(schema: z.ZodType<T>, value: unknown, label: string): T {
	const result = schema.safeParse(value);
	if (result.success) return result.data;
	throw new Error(label + ": invalid " + result.error.issues.map(i => i.path.join(".") || "document").slice(0, 5).join(", "));
}

function scrub(text: string, secrets: Set<string>): string {
	let value = text;
	for (const secret of secrets) value = value.split(secret).join("[redacted]");
	return value.replace(/\b(?:https?|file):\/\/[^\s<>"']+/gi, "[address]")
		.replace(/\b[A-Z]:[\\/][^\r\n<>"|]*/gi, "[local path]")
		.replace(/(?:\/Users\/|\/home\/|\\\\)[^\s<>"']+/gi, "[local path]")
		.replace(/[\w.+%-]+@[\w.-]+\.[a-z]{2,}/gi, "[email]")
		.replace(/\b(?:\d{1,3}\.){3}\d{1,3}(?::\d+)?\b/g, "[network address]")
		.replace(/\bBearer\s+[\w.\-/+=]+/gi, "[credential]")
		.replace(/\b(token|password|api[_-]?key|secret|serial(?:number)?)\s*[:=]\s*[^\s,;]+/gi, "$1=[redacted]");
}

function escape(text: string): string {
	return text.replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]!);
}

function collectDeviceSecrets(input: unknown, secrets: Set<string>) {
	if (!input || typeof input !== "object") return;
	const device = (input as Record<string, unknown>).device;
	if (!device || typeof device !== "object") return;
	for (const [k,v] of Object.entries(device))
		if (/^(host(name)?|computerName|user(name)?|deviceId|serial(number)?|ip(Address)?)$/i.test(k) && typeof v === "string" && v.length >= 2 && v.length <= 200) secrets.add(v);
}

export function timingStats(input: readonly number[]) {
	if (!input.length) return undefined;
	const sorted = [...input].sort((a,b) => a-b);
	const min = sorted[0], max = sorted[sorted.length-1];
	const mid = Math.floor(sorted.length / 2);
	const median = sorted.length % 2 ? sorted[mid] : (sorted[mid-1] + sorted[mid]) / 2;
	const p95 = sorted[Math.ceil(sorted.length * .95)-1];
	const bins = Array.from({ length: 10 }, () => 0);
	for (const value of sorted) bins[max === min ? 0 : Math.min(9, Math.floor(10 * (value-min)/(max-min)))]++;
	return { count: sorted.length, min, max, median, p95, bins };
}

function status(steps: Step[]): Status {
	if (steps.some(s => s.status === "failed")) return "failed";
	if (steps.some(s => s.status === "blocked")) return "blocked";
	if (steps.some(s => s.status === "skipped")) return "skipped";
	return "passed";
}

function extAllowed(kind: Attachment["kind"], ext: string): boolean {
	if (kind === "screenshot") return ext === ".png";
	if (kind === "replay") return [".json", ".jsonl", ".ndjson", ".zip", ".mp4", ".webm"].includes(ext);
	return [".json", ".jsonl", ".ndjson", ".xml", ".csv", ".txt", ".log"].includes(ext);
}

function previewPng(bytes: Buffer): string {
	if (bytes.length < 24 || !bytes.subarray(0,8).equals(Buffer.from([137,80,78,71,13,10,26,10]))) throw new Error("Invalid PNG");
	const w = bytes.readUInt32BE(16), h = bytes.readUInt32BE(20);
	if (!w || !h || w*h > 9_000_000 || w > 16384 || h > 16384) throw new Error("PNG exceeds the preview pixel limit");
	const original = PNG.sync.read(bytes);
	const scale = Math.min(1, 480/w, 300/h);
	const thumb = new PNG({ width: Math.max(1, Math.round(w*scale)), height: Math.max(1, Math.round(h*scale)) });
	for (let y=0; y<thumb.height; y++)
		for (let x=0; x<thumb.width; x++) {
			const offset = 4*(Math.min(h-1, Math.floor(y/scale))*w + Math.min(w-1, Math.floor(x/scale)));
			original.data.copy(thumb.data, 4*(y*thumb.width+x), offset, offset+4);
		}
	return PNG.sync.write(thumb).toString("base64");
}

async function attachmentInfo(input: Attachment, root: string, owner: string, outputDir: string, secrets: Set<string>, budget: { previews: number }): Promise<Evidence> {
	const result: Evidence = { kind: input.kind, label: input.label ?? input.kind };
	try {
		const real = await resolveInput(root, owner, input.path);
		const ext = path.extname(real).toLowerCase();
		if (!extAllowed(input.kind, ext)) { result.issue = "Unsupported evidence format"; return result; }
		const stat = await fs.stat(real);
		if (!stat.isFile() || stat.size > maxSingleAttachment) { result.issue = "Evidence unavailable or exceeds 512 MiB"; return result; }
		result.bytes = stat.size;
		const hash = createHash("sha256");
		for await (const chunk of createReadStream(real)) hash.update(chunk);
		result.hash = hash.digest("hex");
		if (input.sha256 && input.sha256 !== result.hash) { result.issue = "SHA-256 mismatch"; return result; }
		const rel = path.relative(outputDir, real).split(path.sep).join("/");
		if (inside(root, outputDir) && scrub(rel, secrets) === rel)
			result.link = rel.split("/").map(encodeURIComponent).join("/");
		else result.issue = "Path withheld; locate the original by digest";
		if (input.kind === "screenshot" && stat.size <= maxJson && budget.previews < 48) {
			const data = await fs.readFile(real);
			if (digest(data) !== result.hash) { result.link = undefined; result.issue = "Image changed during collection"; return result; }
			try { result.thumbnail = previewPng(data); budget.previews++; }
			catch { result.issue = "PNG preview unavailable"; }
		}
	} catch { result.issue = "Missing, unreadable or outside the evidence bundle"; }
	return result;
}

const style = `
:root{color-scheme:light;--ink:#172e36;--muted:#52666b;--line:#cbd5d2;--paper:#f5f4ed;--white:#fffefa;--teal:#08685a;--red:#a12e31;--amber:#85521c}
*{box-sizing:border-box}body{margin:0;background:var(--paper);color:var(--ink);font:16px/1.5 "Source Sans 3",Roboto,"Segoe UI",system-ui,sans-serif}
main,header>div,footer>div{max-width:1180px;margin:auto;padding:0 32px}header{background:#122c36;color:#fff4db;border-bottom:5px solid #bd8f68;padding:34px 0 30px}
h1,h2{font-family:Baskervville,Georgia,serif;letter-spacing:-.035em;font-weight:500;line-height:1.13}h1{font-size:clamp(34px,5vw,62px);margin:6px 0 12px}h2{font-size:34px;margin:0 0 16px}
h3{margin:0;font-size:19px}p{margin:4px 0 10px}.kicker,th,dt,.meta{font-size:12px;letter-spacing:.07em;text-transform:uppercase;font-weight:700}
.kicker{color:#d5b993;margin:0}header p{color:#c3d6d3}.band{display:flex;flex-wrap:wrap;gap:8px 26px;margin-top:22px}.band span{color:#bbd1cc}.band strong{color:#fff4db;font-size:22px;margin-right:5px}
main{padding-top:30px;padding-bottom:38px}section{margin:0 0 34px}.sub{color:var(--muted);max-width:85ch}.runs{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,230px),1fr));gap:10px}
a{color:var(--teal);text-underline-offset:3px}a:focus-visible,summary:focus-visible{outline:3px solid #db9355;outline-offset:3px}
.card,article,.coverage{background:var(--white);border:1px solid var(--line);border-radius:8px}.card{padding:14px 16px;color:var(--ink);text-decoration:none}.card:hover{border-color:var(--teal)}
.card strong{display:block;font-size:20px;margin:5px 0}.card small{color:var(--muted)}article{padding:23px;margin:0 0 16px;scroll-margin-top:12px}
.titlerow{display:flex;justify-content:space-between;align-items:flex-start;gap:14px}.titlerow h3{font-size:23px}.badge{display:inline-block;font-size:12px;font-weight:720;border:1px solid;border-radius:20px;padding:2px 9px;white-space:nowrap}
.passed{color:#075b48;background:#e4f1e8}.failed{color:#962b30;background:#fae8e4}.blocked,.skipped,.unavailable{color:#794b18;background:#f8ecd5}
dl{display:grid;grid-template-columns:repeat(auto-fit,minmax(165px,1fr));gap:12px;margin:18px 0}dl div{min-width:0}dt{color:var(--muted)}dd{margin:2px 0 0;overflow-wrap:anywhere}
.steps{padding:0;list-style:none;border-top:1px solid var(--line)}.step{padding:15px 0;border-bottom:1px solid var(--line)}.step header{padding:0;background:none;color:var(--ink);border:0;display:flex;align-items:center;gap:10px;flex-wrap:wrap}
.card,.step header b,.titlerow h3,.reason,.art{min-width:0;overflow-wrap:anywhere}.reason{margin:7px 0}.timing{display:flex;align-items:end;gap:14px;flex-wrap:wrap;color:var(--muted);font-size:14px}.hist{display:inline-flex;align-items:end;height:28px;gap:1px}.hist i{display:block;background:#597f78;width:6px}
.arts{display:flex;flex-wrap:wrap;gap:8px;margin:8px 0}.art{max-width:100%;margin:0;padding:7px 10px;border:1px solid var(--line);border-radius:5px}.art img{max-width:270px;max-height:160px;width:auto;display:block;margin:4px 0}
details{margin-top:12px}summary{cursor:pointer;color:var(--teal);font-weight:650}code{font:12px/1.4 ui-monospace,monospace;overflow-wrap:anywhere}.coverage{overflow-x:auto}table{width:100%;border-collapse:collapse;text-align:left}th,td{padding:10px 14px;vertical-align:top;border-bottom:1px solid var(--line)}th{color:var(--muted)}
footer{background:#e8ebe3;padding:18px 0;color:var(--muted);font-size:13px}.issues{padding-left:22px}.issues li{margin:6px 0}
@media(max-width:600px){main,header>div,footer>div{padding-left:15px;padding-right:15px}article{padding:14px}.titlerow{flex-wrap:wrap}.art img{max-width:100%}}
@media print{body{background:white;font-size:10pt}header{background:white;color:black;border-bottom:1px solid}header p,.kicker,.band span,.band strong{color:black}.runs{display:none}article,.card,.step{break-inside:avoid}a{color:black}details>summary{color:black}}
`;

const fmt = new Intl.NumberFormat("en-US", { maximumFractionDigits: 2 });
const badge = (s: Status | "unavailable") => '<span class="badge '+s+'">'+s+'</span>';
function timings(s: Step, e: (text: string) => string) {
	const stats = timingStats(s.samplesMs ?? []);
	if (!stats && s.durationMs === undefined) return "";
	let output = '<div class="timing">';
	if (s.durationMs !== undefined) output += '<span>Elapsed <b>'+fmt.format(s.durationMs)+' ms</b></span>';
	if (stats) {
		const peak = Math.max(...stats.bins);
		output += '<span>'+e(s.metric ?? "Timing")+' · '+fmt.format(stats.count)+' samples · median '+fmt.format(stats.median)+' ms · p95 '+fmt.format(stats.p95)+' ms · range '+fmt.format(stats.min)+'–'+fmt.format(stats.max)+' ms</span>';
		output += '<span class="hist" aria-hidden="true">'+stats.bins.map(n => '<i style="height:'+Math.round(28*n/peak)+'px"></i>').join("")+'</span>';
	}
	return output+'</div>';
}

function evidenceHtml(a: Evidence, e: (text: string) => string) {
	const title = e(a.label);
	const link = a.link ? '<a download href="'+escape(a.link)+'">'+title+'</a>' : title;
	const image = a.thumbnail ? '<img alt="'+title+'" src="data:image/png;base64,'+a.thumbnail+'">' : "";
	const provenance = a.hash ? '<details><summary>File identity</summary><code>'+a.hash+'</code><br>'+fmt.format(a.bytes ?? 0)+' bytes</details>' : "";
	return '<figure class="art"><figcaption>'+link+'</figcaption>'+image+(a.issue ? '<small>'+escape(a.issue)+'</small>' : '')+provenance+'</figure>';
}

function html(title: string, results: Result[], missing: z.infer<typeof manifestSchema>["unavailable"], manifestHash: string, secrets: Set<string>) {
	const e = (s: string) => escape(scrub(s,secrets));
	const allSteps = results.flatMap(r => r.run.steps);
	const count = (s: Status) => allSteps.filter(x => x.status === s).length;
	const failed = results.flatMap((r,i) => r.run.steps.flatMap((s,j) => s.status === "failed" || s.status === "blocked" ?
		'<li><a href="#step-'+i+'-'+j+'">'+e(r.run.platform)+' · '+e(s.name)+'</a> '+badge(s.status)+(s.reason ? ' '+e(s.reason) : '')+'</li>' : []));
	const notices = results.flatMap(({run,evidence},i) => evidence.flatMap((files,j) => files.filter(a => a.issue).map(a =>
		'<li><a href="#step-'+i+'-'+j+'">'+e(run.id)+' · '+e(run.steps[j].name)+'</a> · '+e(a.label)+' · '+escape(a.issue!)+'</li>')));
	const cards = results.map(({run},i) => '<a class="card" href="#run-'+i+'">'+badge(status(run.steps))+'<strong>'+e(run.platform)+'</strong><small>'+e(run.id)+' · '+run.steps.length+' steps</small></a>').join("");
	const runs = results.map(({run,sourceHash,evidence},i) => {
		const d = run.device, b = run.build;
		const fields: [string, string | undefined][] = [
			["Device", d.model],["Operating system",d.os],["CPU",d.cpu],["GPU",d.gpu],["Memory",d.memoryMB ? fmt.format(d.memoryMB)+" MB" : undefined],
			["Build",b.name],["Unity",b.unity],["Server",b.server],["Editor package",b.plugin],["Source commit",b.commit],["Build fingerprint",b.fingerprint],["Started",run.startedAt],
		];
		const facts = fields.filter((pair): pair is [string,string] => !!pair[1]).map(([k,v]) => '<div><dt>'+k+'</dt><dd>'+e(v)+'</dd></div>').join("");
		const steps = run.steps.map((s,j) => '<li class="step" id="step-'+i+'-'+j+'"><header>'+badge(s.status)+'<b>'+e(s.name)+'</b></header>'+
			(s.reason ? '<p class="reason">'+e(s.reason)+'</p>' : '')+timings(s,e)+
			(evidence[j].length ? '<div class="arts">'+evidence[j].map(a=>evidenceHtml(a,e)).join("")+'</div>' : '')+'</li>').join("");
		const identity = '<details><summary>Run provenance</summary><p>Run JSON SHA-256<br><code>'+sourceHash+'</code></p><p>Reported build SHA-256<br>'+
			(b.sha256 ? '<code>'+b.sha256+'</code>' : 'Not supplied')+'</p></details>';
		return '<article id="run-'+i+'"><div class="titlerow"><div><div class="meta">'+e(run.platform)+'</div><h3>'+e(run.id)+'</h3></div>'+badge(status(run.steps))+'</div><dl>'+facts+'</dl>'+
			(!d.model && !d.os && !d.cpu && !d.gpu ? '<p class="sub">Device details not supplied.</p>' : '')+'<ol class="steps">'+steps+'</ol>'+identity+'</article>';
	}).join("");
	const gaps = missing.length ? '<section><h2>Unavailable stages</h2><div class="coverage"><table><thead><tr><th>Platform</th><th>Stage</th><th>Reason</th></tr></thead><tbody>'+
		missing.map(m=>'<tr><td>'+e(m.platform)+'</td><td>'+e(m.stage)+'</td><td>'+e(m.reason)+'</td></tr>').join("")+'</tbody></table></div></section>' : "";
	return '<!doctype html>\n'+marker+'\n<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="referrer" content="no-referrer"><meta http-equiv="Content-Security-Policy" content="default-src \'none\'; img-src data:; style-src \'unsafe-inline\'; base-uri \'none\'; form-action \'none\'"><title>'+e(title)+'</title><style>'+style+'</style></head>'+
		'<body><header><div><p class="kicker">Mission verification</p><h1>'+e(title)+'</h1><p>'+results.length+' recorded runs · '+allSteps.length+' submitted steps</p><div class="band">'+
		(["passed","failed","blocked","skipped"] as Status[]).map(s=>'<span><strong>'+count(s)+'</strong> '+s+'</span>').join("")+'<span><strong>'+missing.length+'</strong> unavailable stages</span></div></div></header><main>'+
		(failed.length ? '<section><h2>Failed and blocked steps</h2><ul class="issues">'+failed.join("")+'</ul></section>' : '')+
		(notices.length ? '<section><h2>Evidence notices</h2><ul class="issues">'+notices.join("")+'</ul></section>' : '')+
		(cards ? '<section><h2>Recorded runs</h2><nav class="runs" aria-label="Recorded runs">'+cards+'</nav></section>' : '')+gaps+runs+
		'</main><footer><div>Manifest SHA-256 <code>'+manifestHash+'</code><br>Counts use submitted step outcomes. Median uses the middle sample or midpoint. P95 uses nearest rank. Fingerprints identify collected files and reported builds.</div></footer></body></html>';
}

export async function generateMissionReport(manifestFile: string, outputFile: string) {
	const manifestPath = await fs.realpath(manifestFile);
	const root = path.dirname(manifestPath);
	const output = path.resolve(outputFile);
	if (path.extname(output).toLowerCase() !== ".html") throw new Error("Choose an .html output file");
	const manifestBytes = await readJson(manifestPath);
	const manifest = validated(manifestSchema, manifestBytes.data, "Manifest");
	const secrets = new Set(manifest.redact);
	const sources: { run: Run; owner: string; hash: string }[] = [];
	const ids = new Set<string>();
	for (const ref of manifest.runs) {
		const real = await resolveInput(root, root, ref.file);
		const input = await readJson(real);
		if (ref.sha256 && ref.sha256 !== input.hash) throw new Error("Run JSON SHA-256 does not match the manifest");
		const run = validated(runSchema, input.data, "Run "+(sources.length+1));
		if (ids.has(run.id)) throw new Error("Duplicate run ID");
		ids.add(run.id);
		collectDeviceSecrets(input.data, secrets);
		sources.push({ run, owner: path.dirname(real), hash: input.hash });
	}
	// Match the canonical manifest and evidence paths, including /var -> /private/var
	// on macOS and report subdirectories that are links outside the bundle.
	await fs.mkdir(path.dirname(output), { recursive: true });
	const outputDir = await fs.realpath(path.dirname(output));
	const results: Result[] = [];
	const previews = { previews: 0 };
	for (const {run,owner,hash} of sources) {
		const evidence: Evidence[][] = [];
		for (const s of run.steps) {
			const attachments: Evidence[] = [];
			for (const a of s.evidence) attachments.push(await attachmentInfo(a,root,owner,outputDir,secrets,previews));
			evidence.push(attachments);
		}
		results.push({ run, sourceHash: hash, evidence });
	}
	const page = html(manifest.title,results,manifest.unavailable,manifestBytes.hash,secrets);
	let existing = false;
	try {
		const handle = await fs.open(output,"r");
		try {
			const head = Buffer.alloc(96);
			await handle.read(head,0,head.length,0);
			if (!head.toString().startsWith("<!doctype html>\n"+marker)) throw new Error("Output already contains a different document");
			existing = true;
		} finally { await handle.close(); }
	} catch (error) { if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error; }
	const temp = output+"."+randomUUID()+".tmp";
	try {
		await fs.writeFile(temp,page,{ flag:"wx" });
		if (existing) await fs.rename(temp,output);
		else {
			try { await fs.link(temp,output); }
			catch (error) {
				if (!["ENOTSUP","EPERM","EXDEV"].includes((error as NodeJS.ErrnoException).code ?? "")) throw error;
				await fs.copyFile(temp,output,constants.COPYFILE_EXCL);
			}
		}
	} finally { await fs.rm(temp,{ force:true }); }
	return { runs: results.length, steps: results.reduce((n,r)=>n+r.run.steps.length,0), unavailable: manifest.unavailable.length, manifestSha256: manifestBytes.hash };
}
