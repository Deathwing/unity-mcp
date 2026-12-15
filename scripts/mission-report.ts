import { generateMissionReport } from "../src/mission-report.js";

const [manifest, flag, output, ...extra] = process.argv.slice(2);
if (!manifest || flag !== "--out" || !output || extra.length) {
	console.error("Usage: node --import tsx scripts/mission-report.ts <manifest.json> --out <report.html>");
	process.exitCode = 2;
} else {
	try {
		const result = await generateMissionReport(manifest, output);
		console.log(JSON.stringify(result));
	} catch (error) {
		console.error(error instanceof Error ? error.message : "Report generation failed");
		process.exitCode = 1;
	}
}
