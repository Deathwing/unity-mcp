// Pack only homogeneous arrays. The envelope lists paths explicitly so a
// user-supplied {columns, rows} object is never ambiguous during expansion.
type JsonObject = Record<string, unknown>;
type Segment = string | number;

const record = (v: unknown): v is JsonObject => !!v && typeof v === "object" && !Array.isArray(v);

export function compactRows(text: string): string {
	if (text.length < 512 || text.length > 4 * 1024 * 1024) return text;
	try {
		const data: unknown = JSON.parse(text);
		// Avoid normalizing numbers, duplicate keys, pretty output or non-JSON text.
		if (JSON.stringify(data) !== text) return text;
		const tables: { path: Segment[]; columns: string[] }[] = [];
		let visited = 0;
		function pack(node: unknown, path: Segment[]): unknown {
			if (++visited > 50000 || path.length > 16 || tables.length >= 64) return node;
			if (Array.isArray(node)) {
				const first: unknown = node[0];
				if (node.length >= 4 && node.length <= 10000 && record(first)) {
					const columns = Object.keys(first);
					if (columns.length && columns.length <= 64 && columns.length * node.length <= 120000 &&
						node.every(row => record(row) && Object.keys(row).length === columns.length &&
							columns.every(key => Object.hasOwn(row, key)))) {
						const table = { path, columns };
						const rows = node.map(row => columns.map(key => row[key]));
						if (JSON.stringify(rows).length + JSON.stringify(table).length < JSON.stringify(node).length) {
							tables.push(table);
							return rows;
						}
					}
				}
				for (let i = 0; i < node.length && visited < 50000; i++) node[i] = pack(node[i], [...path, i]);
			} else if (record(node)) {
				for (const key of Object.keys(node)) {
					if (visited >= 50000) break;
					node[key] = pack(node[key], [...path, key]);
				}
			}
			return node;
		}
		const value = pack(data, []);
		if (!tables.length) return text;
		const encoded = JSON.stringify({ format: "unity-mcp/rows-v1", tables, data: value });
		return Buffer.byteLength(encoded) <= Buffer.byteLength(text) * 0.9 ? encoded : text;
	} catch {
		// Formatting failure cannot turn a completed edit into a retryable failure.
		return text;
	}
}
