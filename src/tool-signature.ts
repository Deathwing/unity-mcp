import { createHash } from "node:crypto";

function canonicalize(value: unknown): unknown {
	if (Array.isArray(value)) return value.map(canonicalize);
	if (value && typeof value === "object") {
		return Object.fromEntries(
			Object.entries(value as Record<string, unknown>)
				.sort(([left], [right]) => (left < right ? -1 : left > right ? 1 : 0))
				.map(([key, child]) => [key, canonicalize(child)]),
		);
	}
	return value;
}

/** Stable signature covering the complete, recursively canonicalized tool metadata. */
export function toolMetadataSignature(tools: readonly unknown[]): string {
	const canonicalTools = [...tools]
		.map(canonicalize)
		.sort((left, right) => {
			const leftJson = JSON.stringify(left);
			const rightJson = JSON.stringify(right);
			return leftJson < rightJson ? -1 : leftJson > rightJson ? 1 : 0;
		});
	return createHash("sha256").update(JSON.stringify(canonicalTools)).digest("hex");
}