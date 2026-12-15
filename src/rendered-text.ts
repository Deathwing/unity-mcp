import * as fs from "node:fs/promises";
import * as path from "node:path";
import { execFile } from "node:child_process";
import { promisify } from "node:util";
import { PNG } from "pngjs";
import { z } from "zod";

export const renderedText = z.strictObject({
	expected: z.string().trim().min(1).max(160),
	region: z.array(z.number().min(0).max(1)).length(4).refine(([x,y,w,h]) => w > 0 && h > 0 && x+w <= 1 && y+h <= 1),
	minConfidence: z.number().min(0).max(1).optional(),
});
export type TextCheck = z.infer<typeof renderedText>;
type Evidence = { text: string; confidence: number; method: string };

// WinRT has no per-word probability. Report agreement across two resolutions
// as separate evidence, never present it as an engine probability.
const windowsScript = `
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null=[Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime]
$null=[Windows.Storage.Streams.IRandomAccessStreamWithContentType,Windows.Storage.Streams,ContentType=WindowsRuntime]
$null=[Windows.Graphics.Imaging.BitmapDecoder,Windows.Graphics.Imaging,ContentType=WindowsRuntime]
$null=[Windows.Graphics.Imaging.SoftwareBitmap,Windows.Graphics.Imaging,ContentType=WindowsRuntime]
$null=[Windows.Media.Ocr.OcrEngine,Windows.Foundation,ContentType=WindowsRuntime]
$await=[System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetParameters().Length -eq 1 -and $_.GetParameters()[0].ParameterType.Name -like 'IAsyncOperation?1' } | Select-Object -First 1
function Read-OperationResult($task,[Type]$type) {
 $waiter=$await.MakeGenericMethod($type).Invoke($null,@($task))
 $waiter.GetAwaiter().GetResult()
}
$engine=[Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
if(!$engine){throw 'No local OCR language'}
$lines=foreach($fileName in @($env:UNITY_MCP_CROP,$env:UNITY_MCP_SCALED_CROP)) {
 $file=Read-OperationResult ([Windows.Storage.StorageFile]::GetFileFromPathAsync($fileName)) ([Windows.Storage.StorageFile])
 $stream=Read-OperationResult ($file.OpenReadAsync()) ([Windows.Storage.Streams.IRandomAccessStreamWithContentType])
 try {
   $decoder=Read-OperationResult ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
   $image=Read-OperationResult ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
   try {
     $result=Read-OperationResult ($engine.RecognizeAsync($image)) ([Windows.Media.Ocr.OcrResult])
     [string]$result.Text
   } finally { $image.Dispose() }
 } finally { $stream.Dispose() }
}
ConvertTo-Json -InputObject @($lines) -Compress`;

const normalize = (s: string) => s.normalize("NFC").trim().replace(/\s+/gu, " ");

export function parseTsv(tsv: string): Evidence {
	const words = tsv.split(/\r?\n/).map(line => line.split("\t")).filter(row => row[0] === "5" && row[11]?.trim());
	const scores = words.map(row => Number(row[10]));
	const confidence = scores.length && scores.every(v => Number.isFinite(v) && v >= 0 && v <= 100) ? Math.min(...scores)/100 : 0;
	return { text: normalize(words.map(row => row.slice(11).join(" ")).join(" ")), confidence, method:"tesseract-min-word" };
}

async function recognize(file: string, crop: PNG, signal?: AbortSignal, deadline = Infinity): Promise<Evidence> {
	const options = () => ({ timeout: Math.max(1, Math.min(12000, deadline - Date.now())), signal, maxBuffer: 128 * 1024, windowsHide: true,
		encoding: "utf8" as const });
	const exe = process.env.UNITY_MCP_TESSERACT;
	if (exe) {
		if (!path.isAbsolute(exe)) throw new Error("Expected absolute path.");
		const { stdout } = await promisify(execFile)(exe, [file, "stdout", "--psm", "6", "tsv"], { ...options(), cwd: path.dirname(exe) });
		return parseTsv(stdout);
	}
	if (process.platform !== "win32" || !process.env.SystemRoot) throw new Error("No local OCR engine.");
	const scaled = new PNG({ width: crop.width * 2, height: crop.height * 2 });
	for (let y=0; y<scaled.height; y++) for (let x=0; x<scaled.width; x++)
		scaled.data.writeUInt32BE(crop.data.readUInt32BE(4*((y>>1)*crop.width+(x>>1))), 4*(y*scaled.width+x));
	const expanded = file + ".2x.png";
	await fs.writeFile(expanded, PNG.sync.write(scaled), { flag:"wx" });
	const host = path.join(process.env.SystemRoot, "System32/WindowsPowerShell/v1.0/powershell.exe");
	const { stdout } = await promisify(execFile)(host, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", windowsScript],
		{ ...options(), cwd: path.dirname(host), env: { ...process.env, UNITY_MCP_CROP: file, UNITY_MCP_SCALED_CROP: expanded } });
	const [a,b] = (JSON.parse(stdout) as string[]).map(normalize);
	return { text: a || b || "", confidence: a && a === b ? 1 : 0, method:"windows-two-scale-agreement" };
}

export async function assertRenderedText(frame: PNG, check: TextCheck, cropPath: string, signal?: AbortSignal, deadline?: number, read = recognize) {
	const [x,y,w,h] = check.region;
	const left = Math.floor(frame.width*x), top = Math.floor(frame.height*y);
	const width = Math.ceil(frame.width*(x+w))-left, height = Math.ceil(frame.height*(y+h))-top;
	const base = { expected: check.expected, bounds: [left,top,width,height], minConfidence: check.minConfidence ?? 0.8 };
	if (width < 4 || height < 4 || width > 2048 || height > 2048 || width*height > 1500000)
		return { ...base, status:"inconclusive", reason:"Region outside the supported crop size." };
	const crop = new PNG({width,height});
	PNG.bitblt(frame,crop,left,top,width,height,0,0);
	await fs.writeFile(cropPath, PNG.sync.write(crop), { flag: "wx" });
	const first = crop.data.readUInt32BE(0);
	let solid = true;
	for (let i=4; i<crop.data.length; i+=4) if (crop.data.readUInt32BE(i) !== first) { solid = false; break; }
	if (solid) return { ...base, cropPath, observed:"", confidence:1, method:"uniform-pixels", status:"mismatch" };
	try {
		const evidence = await read(cropPath, crop, signal, deadline);
		const observed = normalize(evidence.text);
		const status = !observed || evidence.confidence <= 0 || evidence.confidence < base.minConfidence ? "inconclusive" :
			observed === normalize(check.expected) ? "matched" : "mismatch";
		return { ...base, cropPath, observed: observed.slice(0,320), confidence:evidence.confidence, method:evidence.method, status };
	} catch {
		return { ...base, cropPath, status:"inconclusive", reason:"Local OCR unavailable, canceled or timed out. Check installed languages or UNITY_MCP_TESSERACT." };
	}
}
