import * as path from "node:path";
import { SaxesParser } from "saxes";
import { z } from "zod";
import { invalid } from "./check-evidence.js";
import {
	checkMemoryCancellation, memoryErrorCode, ProjectMemoryError, readMemoryFile, relativeProjectPath,
} from "./project-memory-index.js";
import { memoryPath, memorySourcesLimit, sourcePath, type sourceReader } from "./project-memory-store.js";

type Range = [number, number];
const lineNumber = z.int().positive().max(10_000_000);
const bounds = z.tuple([lineNumber, lineNumber]).refine(([start, end]) => start <= end, "Use inclusive, ascending line bounds.");
const options = z.strictObject({
	report: z.union([memoryPath, z.array(memoryPath).min(1).max(32)]),
	mode: z.enum(["edit", "play"]).optional(),
	files: z.array(z.strictObject({
		path: memoryPath, lines: z.array(bounds).min(1).max(64).optional(),
		sha256: z.string().regex(/^[0-9a-f]{64}$/i).optional(),
	})).min(1).max(memorySourcesLimit).optional(),
});

function badReport(message: string): never { throw new ProjectMemoryError("INVALID_COVERAGE", message); }
function tooLarge(): never { throw new ProjectMemoryError("COVERAGE_LIMIT", "OpenCover data exceeds the planning limit."); }
function number(raw: string | undefined, field: string) {
	if (!raw || !/^\d{1,15}$/.test(raw)) badReport("Invalid OpenCover numeric attribute " + field + ".");
	return Number(raw);
}
function mergeRanges(entries: Range[]): Range[] {
	const result: Range[] = [];
	for (const [start, end] of entries.sort((a, b) => a[0] - b[0])) {
		const last = result.at(-1);
		if (last && last[1] + 1 >= start) last[1] = Math.max(last[1], end);
		else result.push([start, end]);
	}
	return result;
}

interface MeasuredFile {
	path: string;
	lines?: Range[];
	sha256?: string;
	matched: boolean;
	visits: Map<number, boolean>;
	tests: Set<string>;
	unresolvedReferences: number;
}
interface Point { file: number; start: number; end: number; visited: boolean; tests?: number[] }
interface Module {
	files: Map<number, MeasuredFile | undefined>;
	tests: Map<number, string | null>;
	points: Point[];
}
interface Budget { bytes: number; elements: number; lines: number }
const modulePath = "CoverageSession/Modules/Module";
const methodPath = modulePath + "/Classes/Class/Methods/Method";
const pointPath = methodPath + "/SequencePoints/SequencePoint";

// XML paths are identifiers only. Never open a path taken from a report or
// match an unrelated checkout by trimming everything before an Assets folder.
function reportFile(roots: readonly string[], raw: string) {
	const value = raw.replaceAll("\\", "/");
	if (value.split("/").includes("..")) return;
	const projectFile = /^(Assets|Packages|ProjectSettings)\//;
	if (!path.isAbsolute(value)) return projectFile.test(value) ? value : undefined;
	for (const root of roots) {
		const relative = path.relative(root, value).replaceAll("\\", "/");
		if (projectFile.test(relative)) return relative;
	}
}

function parseReport(xml: string, roots: readonly string[], files: Map<string, MeasuredFile>, budget: Budget, signal?: AbortSignal) {
	const parser = new SaxesParser();
	const stack: string[] = [];
	const modules: Module[] = [];
	const globalTests = new Map<number, string | null>();
	let module: Module | undefined;
	let point: Point | undefined;
	let methodFile: number | undefined;
	let skippedDepth = 0;
	let sawModules = false;
	let attributeCount = 0;
	parser.on("opentagstart", () => { attributeCount = 0; });
	parser.on("attribute", attribute => {
		if (++attributeCount > 64 || attribute.name.length > 128 || attribute.value.length > 8192) tooLarge();
	});
	parser.on("doctype", () => badReport("OpenCover reports must omit DTDs."));
	parser.on("error", () => badReport("Malformed OpenCover XML."));
	parser.on("opentag", ({ name, attributes }) => {
		if (++budget.elements > 500_000 || stack.length === 32 || name.length > 128) tooLarge();
		stack.push(name);
		if (stack.length === 1 && name !== "CoverageSession") badReport("Expected an OpenCover CoverageSession.");
		const location = stack.join("/");
		if (skippedDepth) return;
		if (attributes.skippedDueTo) { skippedDepth = stack.length; return; }
		if (location === "CoverageSession/Modules") { sawModules = true; return; }
		if (location === modulePath) {
			module = { files: new Map(), tests: new Map(), points: [] };
			modules.push(module);
		}
		if (!module) return;
		switch (location) {
			case modulePath + "/Files/File": {
				const id = number(attributes.uid, "File.uid");
				if (module.files.has(id) || !attributes.fullPath) badReport("Missing or duplicate OpenCover file identity.");
				const key = reportFile(roots, attributes.fullPath);
				const file = key ? files.get(key) : undefined;
				if (file) file.matched = true;
				module.files.set(id, file);
				break;
			}
			case modulePath + "/TrackedMethods/TrackedMethod": {
				const id = number(attributes.uid, "TrackedMethod.uid");
				const name = attributes.name;
				if (!name || name.length > 512 || module.tests.has(id)) badReport("Invalid OpenCover tracked method.");
				const test = /^(Test|NUnitTest|MSTest|MSTestTest|xUnitTest)$/i.test(attributes.strategy ?? "") ? name : null;
				module.tests.set(id, test);
				globalTests.set(id, globalTests.has(id) && globalTests.get(id) !== test ? null : test);
				break;
			}
			case methodPath + "/FileRef":
				methodFile = number(attributes.uid, "FileRef.uid");
				break;
			case pointPath: {
				const start = number(attributes.sl, "sl");
				const end = attributes.el === undefined ? start : number(attributes.el, "el");
				if (start === 0xfeefee) break; // Hidden debugger sequence point.
				if (start < 1 || end < start || end > 10_000_000) badReport("Invalid OpenCover line range.");
				const file = attributes.fileid && attributes.fileid !== "0" ? number(attributes.fileid, "fileid") : methodFile;
				if (file === undefined) badReport("OpenCover sequence point has no source file.");
				point = { file, start, end, visited: number(attributes.vc, "vc") > 0 };
				module.points.push(point);
				break;
			}
			case pointPath + "/TrackedMethodRefs/TrackedMethodRef":
				if (point?.visited && number(attributes.vc, "TrackedMethodRef.vc") > 0)
					(point.tests ??= []).push(number(attributes.uid, "TrackedMethodRef.uid"));
				break;
		}
	});
	parser.on("closetag", () => {
		const location = stack.join("/");
		if (location === pointPath) point = undefined;
		if (location === methodPath) methodFile = undefined;
		if (location === modulePath) module = undefined;
		if (stack.length === skippedDepth) skippedDepth = 0;
		stack.pop();
	});
	parser.write(xml).close();
	if (!sawModules) badReport("OpenCover CoverageSession needs Modules.");
	for (const module of modules) {
		checkMemoryCancellation(signal);
		for (const point of module.points) {
			if (!module.files.has(point.file)) badReport("OpenCover sequence point references a missing file ID.");
			const file = module.files.get(point.file);
			if (!file) continue;
			let overlap = false;
			for (const [first, last] of file.lines ?? [[point.start, point.end]]) {
				const start = Math.max(first, point.start);
				const end = Math.min(last, point.end);
				if (start > end) continue;
				overlap = true;
				budget.lines += end - start + 1;
				if (budget.lines > 1_000_000) tooLarge();
				for (let line = start; line <= end; line++)
					if (point.visited || !file.visits.has(line)) file.visits.set(line, point.visited);
			}
			if (!overlap) continue;
			for (const id of point.tests ?? []) {
				const name = module.tests.has(id) ? module.tests.get(id) : globalTests.get(id);
				if (name) file.tests.add(name);
				else file.unresolvedReferences++;
			}
		}
	}
}

function summarize(file: MeasuredFile) {
	const visited: Range[] = [], uncovered: Range[] = [];
	let visitedLines = 0;
	for (const [line, hit] of [...file.visits].sort((a, b) => a[0] - b[0])) {
		if (hit) visitedLines++;
		const ranges = hit ? visited : uncovered;
		const last = ranges.at(-1);
		if (last && last[1] + 1 === line) last[1] = line;
		else ranges.push([line, line]);
	}
	return {
		status: file.visits.size ? "measured" : file.matched ? "noReportedSequencePointsInScope" : "fileAbsentFromReports",
		executableLines: file.visits.size, visitedLines, uncoveredLines: file.visits.size - visitedLines,
		percent: file.visits.size ? 100 * visitedLines / file.visits.size : null,
		visitedRanges: visited.slice(0, 24), uncoveredRanges: uncovered.slice(0, 24),
		visitedRangesOmitted: Math.max(0, visited.length - 24), uncoveredRangesOmitted: Math.max(0, uncovered.length - 24),
		trackedTests: [...file.tests].sort().slice(0, 24), trackedTestsOmitted: Math.max(0, file.tests.size - 24),
		unresolvedReferences: file.unresolvedReferences,
	};
}

export async function readCoverage(raw: Record<string, unknown>, root: string, sources: string[],
	readSource: ReturnType<typeof sourceReader>, signal?: AbortSignal, selectedProject = root) {
	const parsed = options.safeParse(raw);
	if (!parsed.success) invalid(z.prettifyError(parsed.error));
	const input = parsed.data;
	const reports = (Array.isArray(input.report) ? input.report : [input.report]).map(relativeProjectPath);
	if (reports.some(p => !p.toLowerCase().endsWith(".xml"))) invalid("Use project-relative OpenCover XML files.");
	if (new Set(reports).size !== reports.length) invalid("Provide each coverage report once.");
	const files = new Map<string, MeasuredFile>();
	for (const source of sources) {
		const path = sourcePath(source);
		files.set(path, { path, matched: false, visits: new Map(), tests: new Set(), unresolvedReferences: 0 });
	}
	const configured = new Set<string>();
	for (const settings of input.files ?? []) {
		const path = sourcePath(settings.path);
		const file = files.get(path);
		if (!file || configured.has(path)) invalid("Each coverage.files entry must identify a distinct changed source.");
		configured.add(path);
		file.lines = settings.lines && mergeRanges(settings.lines);
		file.sha256 = settings.sha256?.toLowerCase();
	}

	const evidence = new Map<string, string[]>();
	// Unity writes each raw XML directly under its suite directory. Use those
	// labels to catch contradictions, never to infer a missing run mode.
	const folderModes = new Set(reports.flatMap(report => {
		const match = /(?:^|\/)(edit|play)mode\/[^/]+$/i.exec(report);
		return match ? [match[1].toLowerCase()] : [];
	}));
	if (folderModes.size > 1 || (input.mode && folderModes.size && !folderModes.has(input.mode))) {
		return { evidence, summary: { available: false, reports, code: "COVERAGE_MODE_CONFLICT",
			error: "Use reports from one test mode and make coverage.mode agree with the Unity report directory." } };
	}
	const budget: Budget = { bytes: 0, elements: 0, lines: 0 };
	// Unity can record the selected path (e.g. /var on macOS) instead of its
	// canonical spelling (/private/var). File reads still use only the real root.
	const reportRoots = [...new Set([root, path.resolve(selectedProject)])];
	for (const report of reports) {
		try {
			const bytes = await readMemoryFile(root, report, 16 * 1024 * 1024, signal, n => {
				budget.bytes += n;
				if (budget.bytes > 32 * 1024 * 1024) tooLarge();
			});
			let xml: string;
			try { xml = new TextDecoder("utf-8", { fatal: true }).decode(bytes); }
			catch { badReport("Use a UTF-8 OpenCover report."); }
			parseReport(xml, reportRoots, files, budget, signal);
		} catch (error) {
			checkMemoryCancellation(signal);
			return { evidence, summary: { available: false, report, code: memoryErrorCode(error),
				error: error instanceof ProjectMemoryError ? error.message : "Could not read the supplied coverage report." } };
		}
	}
	const summaries = [];
	for (const file of files.values()) {
		let freshness: "unverified" | "matchesCaptureHash" | "stale" | "sourceUnavailable" = "unverified";
		if (file.sha256 && file.visits.size) {
			try {
				const source = await readSource(file.path);
				freshness = source.hash === file.sha256 ? "matchesCaptureHash" : "stale";
			} catch { checkMemoryCancellation(signal); freshness = "sourceUnavailable"; }
		}
		if (freshness === "matchesCaptureHash" && input.mode) {
			for (const signature of file.tests) {
				// Map only parameterless signatures or exact names to an independent test list.
				const leaf = /^(?:static )?\S+ ([\w.]+)::(\w+)\(\)$/.exec(signature);
				const id = leaf ? leaf[1] + "." + leaf[2] : signature;
				const paths = evidence.get(id);
				if (!paths) evidence.set(id, [file.path]);
				else if (!paths.includes(file.path)) paths.push(file.path);
			}
		}
		summaries.push({ path: file.path, freshness, ...(file.lines && { lines: file.lines }), ...summarize(file) });
	}
	return { evidence, mode: input.mode, summary: { available: true, reports, files: summaries,
		scope: "Observed sequence-point lines in the supplied XML files. Filters, omitted result files and uninstrumented code can leave gaps." } };
}
