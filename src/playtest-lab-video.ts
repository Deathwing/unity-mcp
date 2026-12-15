import * as fs from "node:fs/promises";
import * as path from "node:path";
import { PNG } from "pngjs";
import { isObject, pause, type Obj } from "./player-scenario.js";

type Frame = { width: number; height: number; pixels: Buffer; timeMs: number };
function frame(reply: unknown): Frame {
	if (!isObject(reply) || typeof reply.image !== "string" || reply.image.length > 1024 * 1024)
		throw new Error("Missing bounded inline PNG.");
	const bytes = Buffer.from(reply.image, "base64");
	if (bytes.length < 33 || bytes.toString("ascii", 12, 16) !== "IHDR" ||
		bytes.readUInt32BE(16) > 320 || bytes.readUInt32BE(20) > 320 || bytes[24] !== 8 ||
		![2, 6].includes(bytes[25]) || bytes[28] !== 0) throw new Error("Expected an 8-bit RGB capture up to 320 pixels.");
	const { width, height, data } = PNG.sync.read(bytes);
	const size = width * height;
	const pixels = Buffer.alloc(size * 3);
	for (let i = 0; i < size; i++) {
		const r = data[4 * i], g = data[4 * i + 1], b = data[4 * i + 2];
		pixels[i] = Math.round(16 + .257 * r + .504 * g + .098 * b);
		pixels[size + i] = Math.round(128 - .148 * r - .291 * g + .439 * b);
		pixels[2 * size + i] = Math.round(128 + .439 * r - .368 * g - .071 * b);
	}
	return { width, height, pixels, timeMs: Date.now() };
}

// Keep only the most recent frames. YUV4MPEG2 plays in VLC/ffplay without a separate encoder.
export function startFailureClip(call: (name: string, args: Obj, until: number) => Promise<unknown>,
	dir: string, deadline: number, signal: AbortSignal) {
	const frames: Frame[] = [];
	const stop = new AbortController();
	let problem: string | undefined;
	const capture = async () => {
		const captured = frame(await call("player_capture", { includeInlineImage: true, maxResolution: 320, allowBlank: true },
			Math.min(Date.now() + 1500, deadline)));
		if (frames.length && (captured.width !== frames[0].width || captured.height !== frames[0].height)) frames.length = 0;
		frames.push(captured);
		if (frames.length > 20) frames.shift();
	};
	const sampling = (async () => {
		let failures = 0;
		while (!stop.signal.aborted && !signal.aborted && Date.now() < deadline) {
			try {
				await capture();
				failures = 0;
			} catch (error) {
				problem = String((error as Error).message);
				if (++failures >= 3) break;
			}
			await pause(250, stop.signal).catch(() => undefined);
		}
	})();
	return async (keep: boolean) => {
		stop.abort();
		await sampling;
		if (!keep) return;
		// A fast assertion can finish before the first sampling interval. Capture its
		// immediate aftermath as well and label those frames separately in the evidence.
		let postFailureFrames = 0;
		for (let i = 0; i < 2 && frames.length < 2 && !signal.aborted && Date.now() + 250 < deadline; i++) {
			try {
				await pause(250, signal);
				await capture();
				postFailureFrames++;
			} catch (error) { problem = String((error as Error).message); }
		}
		if (!frames.length) return { frames: 0, error: problem ?? "No frame captured." };
		const videoPath = path.join(dir, "failure.y4m");
		const { width, height } = frames[0];
		const elapsed = Math.max(1, frames.at(-1)!.timeMs - frames[0].timeMs);
		const rate = frames.length === 1 ? "1:1" : String((frames.length - 1) * 1000) + ":" + elapsed;
		const chunks: Buffer[] = [Buffer.from("YUV4MPEG2 W" + width + " H" + height + " F" + rate + " Ip A1:1 C444\n")];
		for (const f of frames) chunks.push(Buffer.from("FRAME\n"), f.pixels);
		await fs.writeFile(videoPath, Buffer.concat(chunks), { flag: "wx", mode: 0o600 });
		return { videoPath, frames: frames.length, postFailureFrames, timestampsMs: frames.map(f => f.timeMs), error: problem };
	};
}
