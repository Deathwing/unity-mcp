import { createCipheriv, createDecipheriv, createHash, createHmac, randomBytes, randomUUID } from "node:crypto";
import * as fs from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";

export type ReceiptId = { epoch: string; actor: string; requestId: string };
export const pageBytes = 32 * 1024;
const maxBytes = 64 * 1024 * 1024;
const overhead = 28;
const week = 7 * 24 * 60 * 60_000;

export type ResultArtifact = { bytes: number; pages: number; pageBytes: number; sha256: string };
export type Entry = { signature: string; state: string; result?: unknown; operationId?: string; resultArtifact?: ResultArtifact; storageError?: string };

/** Credential and canonical project scope survive a connection change. Neither the
 * file names nor the encrypted contents reveal project data to another client. */
export class ExecutionReceipts {
	private readonly key: Buffer;
	private readonly dir: string;
	constructor(secret: Buffer, project: string) {
		const path = resolve(project);
		this.key = createHmac("sha256", secret).update("unity-mcp-receipts-v1\0").update(process.platform === "win32" ? path.toLowerCase() : path).digest();
		const name = createHmac("sha256", this.key).update("directory").digest("hex");
		this.dir = join(tmpdir(), "unity-mcp-receipts-" + name);
	}
	private directory() {
		fs.mkdirSync(this.dir, { recursive: true, mode: 0o700 });
		const st = fs.lstatSync(this.dir);
		if (!st.isDirectory() || (process.platform !== "win32" && (st.uid !== process.getuid?.() || (st.mode & 0o077) !== 0)))
			throw new Error("Receipt directory unavailable.");
	}
	private name(id: ReceiptId) {
		return createHmac("sha256", this.key).update(JSON.stringify([id.epoch, id.actor, id.requestId])).digest("hex");
	}
	private seal(bytes: Buffer, associated: string) {
		const nonce = randomBytes(12);
		const cipher = createCipheriv("aes-256-gcm", this.key, nonce);
		cipher.setAAD(Buffer.from(associated));
		const encrypted = Buffer.concat([cipher.update(bytes), cipher.final()]);
		return Buffer.concat([nonce, cipher.getAuthTag(), encrypted]);
	}
	private open(bytes: Buffer, associated: string) {
		const cipher = createDecipheriv("aes-256-gcm", this.key, bytes.subarray(0, 12));
		cipher.setAAD(Buffer.from(associated));
		cipher.setAuthTag(bytes.subarray(12, overhead));
		return Buffer.concat([cipher.update(bytes.subarray(overhead)), cipher.final()]);
	}
	private write(name: string, write: (fd: number) => void) {
		const temporary = join(this.dir, randomUUID() + ".partial");
		const fd = fs.openSync(temporary, "wx", 0o600);
		try {
			try { write(fd); fs.fsyncSync(fd); } finally { fs.closeSync(fd); }
			fs.renameSync(temporary, join(this.dir, name));
		} finally { fs.rmSync(temporary, { force: true }); }
	}
	reserve() {
		this.directory();
		let count = 0;
		let bytes = 0;
		for (const name of fs.readdirSync(this.dir)) {
			if (!/^(?:[0-9a-f]{64}\.(?:record|blob)|[0-9a-f-]{36}\.partial)$/.test(name)) continue;
			const path = join(this.dir, name);
			const stat = fs.lstatSync(path, { throwIfNoEntry: false });
			if (!stat?.isFile()) continue;
			if (Date.now() - stat.mtimeMs > week) { fs.rmSync(path, { force: true }); continue; }
			if (name.endsWith(".record")) count++;
			bytes += stat.size;
		}
		if (count >= 2048 || bytes >= 512 * 1024 * 1024) throw new Error("Receipt retention limit reached.");
	}
	save(id: ReceiptId, entry: Entry) {
		const name = this.name(id) + ".record";
		const bytes = this.seal(Buffer.from(JSON.stringify(entry)), name);
		this.write(name, fd => fs.writeFileSync(fd, bytes));
	}
	load(id: ReceiptId): Entry | undefined {
		this.directory();
		const name = this.name(id) + ".record";
		const path = join(this.dir, name);
		const stat = fs.lstatSync(path, { throwIfNoEntry: false });
		if (!stat || Date.now() - stat.mtimeMs > week) return;
		if (!stat.isFile() || stat.size > 80 * 1024) throw new Error("Invalid receipt.");
		return JSON.parse(this.open(fs.readFileSync(path), name).toString("utf8"));
	}
	storeResult(id: ReceiptId, bytes: Buffer): ResultArtifact {
		if (bytes.length > maxBytes) throw new Error("Result exceeds maximum frame size.");
		const name = this.name(id) + ".blob";
		const sha256 = createHash("sha256").update(bytes).digest("hex");
		const pages = Math.ceil(bytes.length / pageBytes);
		this.write(name, fd => {
			for (let page = 0; page < pages; page++) {
				const chunk = bytes.subarray(page * pageBytes, (page + 1) * pageBytes);
				fs.writeFileSync(fd, this.seal(chunk, name + sha256 + ":" + page));
			}
		});
		return { bytes: bytes.length, pages, pageBytes, sha256 };
	}
	readPage(id: ReceiptId, artifact: ResultArtifact, page: number) {
		if (!Number.isSafeInteger(page) || page < 0 || page >= artifact.pages) throw new Error("Unknown result page.");
		const name = this.name(id) + ".blob";
		const path = join(this.dir, name);
		const stat = fs.lstatSync(path);
		if (!stat.isFile() || stat.size !== artifact.bytes + artifact.pages * overhead) throw new Error("Invalid result.");
		const fd = fs.openSync(path, "r");
		const bytes = Buffer.alloc(Math.min(pageBytes, artifact.bytes - page * pageBytes) + overhead);
		try {
			if (fs.readSync(fd, bytes, 0, bytes.length, page * (pageBytes + overhead)) !== bytes.length) throw new Error("Incomplete result.");
		} finally { fs.closeSync(fd); }
		return this.open(bytes, name + artifact.sha256 + ":" + page).toString("base64");
	}
}
