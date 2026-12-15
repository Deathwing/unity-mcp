export class FrameLimitError extends Error {
	constructor(
		readonly direction: "inbound" | "outbound",
		readonly actualBytes: number,
		readonly maxBytes: number,
	) {
		super(`${direction} frame is ${actualBytes} UTF-8 bytes; maximum is ${maxBytes}`);
		this.name = "FrameLimitError";
	}
}

export function utf8ByteLength(value: string): number {
	return Buffer.byteLength(value, "utf8");
}

/**
 * Incremental NDJSON inbound framer.
 *
 * Tracks the buffered remainder's UTF-8 byte length incrementally and only
 * scans each new chunk for newlines, so per-`append` cost is O(chunk) instead
 * of O(total buffered). The frame limit triggers on both complete oversized
 * lines and an oversized incomplete remainder, counted in UTF-8 bytes.
 *
 * Chunks are expected to be strings (socket.setEncoding("utf-8")), so
 * multibyte characters never split mid-character.
 */
export class InboundFrameBuffer {
	private remainder = "";
	private remainderBytes = 0;

	constructor(private readonly maxBytes: number) {}

	/** Drop any buffered partial line (e.g. on reconnect). */
	reset(): void {
		this.remainder = "";
		this.remainderBytes = 0;
	}

	/**
	 * Append a chunk and return the complete lines it terminated.
	 * Throws FrameLimitError when any complete line or the buffered
	 * remainder exceeds the limit.
	 */
	append(chunk: string): string[] {
		const lines: string[] = [];
		let start = 0;
		for (;;) {
			const newlineIndex = chunk.indexOf("\n", start);
			if (newlineIndex === -1) break;
			const segment = chunk.slice(start, newlineIndex);
			const lineBytes = this.remainderBytes + utf8ByteLength(segment);
			if (lineBytes > this.maxBytes) {
				throw new FrameLimitError("inbound", lineBytes, this.maxBytes);
			}
			lines.push(this.remainder + segment);
			this.remainder = "";
			this.remainderBytes = 0;
			start = newlineIndex + 1;
		}
		const tail = start === 0 ? chunk : chunk.slice(start);
		const pendingBytes = this.remainderBytes + utf8ByteLength(tail);
		if (pendingBytes > this.maxBytes) {
			throw new FrameLimitError("inbound", pendingBytes, this.maxBytes);
		}
		this.remainder += tail;
		this.remainderBytes = pendingBytes;
		return lines;
	}
}

export function assertOutboundFrame(payload: string, maxBytes: number): void {
	const bytes = utf8ByteLength(payload.endsWith("\n") ? payload.slice(0, -1) : payload);
	if (bytes > maxBytes) throw new FrameLimitError("outbound", bytes, maxBytes);
}