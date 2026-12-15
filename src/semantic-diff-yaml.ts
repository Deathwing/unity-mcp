// Unity's text serializer uses tagged documents with stable, signed 64-bit local IDs.
// Keep IDs as strings. Unknown layouts fail the file comparison instead of concealing changes.
interface UnityDocument {
	id: string;
	type: string;
	classId: string;
	stripped: boolean;
	fields: Map<string, string>;
}
type Documents = Map<string, UnityDocument>;
interface Frame { indent: number; path: string; next: number; item: boolean }

function location(line: number, message: string): never {
	throw new Error(`Line ${line + 1}: ${message}.`);
}

function unquote(token: string): string {
	if (token.startsWith("'") && token.endsWith("'")) return token.slice(1, -1).replace(/''/g, "'");
	if (token.startsWith('"') && token.endsWith('"')) {
		try { return JSON.parse(token) as string; } catch { /* Retain YAML-specific escape sequences verbatim. */ }
	}
	return token;
}

export function parseUnity(text: string): Documents {
	const lines = text.replace(/^\uFEFF/, "").split(/\r?\n/);
	if (lines.length > 100_000) throw new Error("Serialized input exceeds 100,000 lines.");
	const docs: Documents = new Map();
	let doc: UnityDocument | undefined;
	let frames: Frame[] = [];
	let fieldCount = 0;
	for (let i = 0; i < lines.length; i++) {
		const raw = lines[i];
		const trimmed = raw.trim();
		if (!trimmed || trimmed.startsWith("#")) continue;
		if (!doc && (trimmed.startsWith("%YAML ") || trimmed.startsWith("%TAG "))) continue;
		const header = /^--- !u!(\d{1,10}) &(-?\d{1,20})( stripped)?\s*$/.exec(raw);
		if (header) {
			const type = /^(\w+):\s*$/.exec(lines[++i] ?? "");
			if (!type || docs.has(header[2])) location(i, "invalid Unity document type or duplicate file ID");
			doc = { id: header[2], type: type[1], classId: header[1], stripped: !!header[3], fields: new Map() };
			docs.set(doc.id, doc);
			frames = [];
			continue;
		}
		if (!doc) location(i, "expected Unity text serialization (--- !u!...)");
		const indent = raw.length - raw.trimStart().length;
		if (indent < 2 || raw.slice(0, indent).includes("\t")) location(i, "unsupported YAML indentation");
		const sequence = /^-(?:\s|$)/.test(trimmed);
		while (frames.length) {
			const parent = frames[frames.length - 1];
			if (parent.indent < indent || (sequence && parent.indent === indent && !parent.item)) break;
			frames.pop();
		}
		const parent = frames.at(-1);
		const prefix = parent?.path ?? "";
		let key = prefix;
		let token = trimmed;
		if (sequence) {
			if (!parent) location(i, "sequence has no owning property");
			key = `${prefix}[${parent.next++}]`;
			frames.push({ indent, path: key, next: 0, item: true });
			token = token.slice(1).trimStart();
		}
		// Mapping separators must be followed by a space or end-of-line. A flow value,
		// quoted scalar or bare array element is an opaque leaf at its sequence index.
		const mapping = /^([\w .-]+|'(?:[^']|'')*'|"(?:[^"\\]|\\.)*"):(?:\s+(.*)|$)/u.exec(token);
		if (mapping) {
			const name = unquote(mapping[1]);
			// A literal key named 'm_MeshMetrics[0]' is different from the first array item.
			if (/[.\[\]"]/.test(name)) key += "[" + JSON.stringify(name) + "]";
			else key = key ? `${key}.${name}` : name;
		}
		else if (!sequence) location(i, "unsupported YAML mapping or scalar continuation");
		let value = mapping ? mapping[2] ?? "" : token;
		if (value === "|" || value === ">" || /^[|>][+-]$/.test(value)) {
			const start = i;
			while (i + 1 < lines.length && (!lines[i + 1].trim() ||
				lines[i + 1].length - lines[i + 1].trimStart().length > indent)) i++;
			value += "\n" + lines.slice(start + 1, i + 1).join("\n");
		}
		if (key.length > 1024 || ++fieldCount > 65_536) location(i, "serialized property budget exceeded");
		if (doc.fields.has(key)) location(i, "duplicate serialized property");
		doc.fields.set(key, value);
		if (mapping && value === "") frames.push({ indent: indent + (sequence ? 2 : 0), path: key, next: 0, item: false });
	}
	if (!docs.size) throw new Error("Expected at least one Unity text-serialized document.");
	return docs;
}

function reference(value?: string) {
	if (!value || !value.startsWith("{") || !value.endsWith("}")) return;
	const fileId = /(?:\{|,)\s*fileID:\s*(-?\d{1,20})\s*(?=,|})/.exec(value)?.[1];
	if (!fileId) return;
	const guid = /(?:\{|,)\s*guid:\s*([a-f\d]{32})\s*(?=,|})/i.exec(value)?.[1]?.toLowerCase();
	return { fileId, guid };
}

function short(value: string) { return value.length <= 240 ? value : value.slice(0, 239) + "…"; }
function describe(doc: UnityDocument, docs: Documents) {
	const gameObjectId = doc.type === "GameObject" ? doc.id : reference(doc.fields.get("m_GameObject"))?.fileId;
	const owner = gameObjectId && docs.get(gameObjectId);
	const name = owner ? owner.fields.get("m_Name") : doc.fields.get("m_Name");
	const script = doc.fields.get("m_EditorClassIdentifier") || reference(doc.fields.get("m_Script"))?.guid;
	return { fileId: doc.id, type: short(doc.type), ...(gameObjectId && gameObjectId !== "0" ? { gameObjectId } : {}),
		...(name ? { name: short(name) } : {}), ...(script ? { script: short(script) } : {}) };
}

export interface Change {
	kind: string;
	property?: string;
	before?: unknown;
	after?: unknown;
	referenceRisk?: string;
	[key: string]: unknown;
}

export function diffImportSettings(before: string, after: string, emit: (change: Change) => void) {
	const fields = (text: string) => {
		const document = "--- !u!0 &0\nImporter:\n" + text.replace(/^/gm, "  ");
		return parseUnity(document).get("0")!.fields;
	};
	const a = fields(before), b = fields(after);
	for (const property of new Set([...a.keys(), ...b.keys()])) {
		const old = a.get(property), current = b.get(property);
		if (property !== "guid" && old !== current) emit({ kind: "metadata", property,
			...(old !== undefined && { before: short(old) }), ...(current !== undefined && { after: short(current) }) });
	}
}

interface Override { target: string; property: string; value: string; objectReference: string }
function overrides(doc: UnityDocument) {
	const byIndex = new Map<string, Override>();
	const keyed = new Map<string, Override>();
	if (doc.type !== "PrefabInstance") return keyed;
	for (const [field, value] of doc.fields) {
		const m = /^m_Modification\.m_Modifications\[(\d+)\]\.(target|propertyPath|value|objectReference)$/.exec(field);
		if (!m) continue;
		const item = byIndex.get(m[1]) ?? { target: "", property: "", value: "", objectReference: "" };
		if (m[2] === "propertyPath") item.property = unquote(value);
		else item[m[2] as "target" | "value" | "objectReference"] = value;
		byIndex.set(m[1], item);
	}
	for (const item of byIndex.values()) {
		const key = JSON.stringify([item.target, item.property]);
		if (!item.target || !item.property || keyed.has(key)) throw new Error("Ambiguous prefab override target and property.");
		keyed.set(key, item);
	}
	return keyed;
}

const overrideField = /^m_Modification\.m_Modifications(?:\[\d+\]\.(?:target|propertyPath|value|objectReference))?$/;
const transformField = /^(?:m_LocalPosition|m_LocalRotation|m_LocalScale|m_LocalEulerAnglesHint|m_Father|m_Children|m_RootOrder|m_AnchorMin|m_AnchorMax|m_AnchoredPosition|m_SizeDelta|m_Pivot)(?:$|[.\[])/;
function dangling(value: string | undefined, docs: Documents) {
	const ref = reference(value);
	return ref && !ref.guid && ref.fileId !== "0" && !docs.has(ref.fileId) ? ref.fileId : undefined;
}
function targetRisk(value: string | undefined, docs: Documents, retiredGuids: ReadonlySet<string>) {
	if (dangling(value, docs)) return "missing-local-file-id";
	const guid = reference(value)?.guid;
	if (guid && retiredGuids.has(guid)) return "target-guid-removed-at-selected-path";
}
function risk(before: string | undefined, after: string | undefined) {
	const a = reference(before), b = reference(after);
	if (a && a.fileId !== "0" && (!b || b.fileId === "0")) return "reference-cleared";
	if (a && b && a.fileId !== "0" && (a.fileId !== b.fileId || a.guid !== b.guid)) return "reference-retargeted";
}

export function diffUnity(before: Documents, after: Documents, emit: (change: Change) => void,
	retiredGuids: ReadonlySet<string> = new Set()) {
	for (const id of new Set([...before.keys(), ...after.keys()])) {
		const old = before.get(id), current = after.get(id);
		if (!old || !current || old.type !== current.type || old.classId !== current.classId) {
			if (old) emit({ kind: "object-removed", ...describe(old, before), referenceRisk: "removed-file-id" });
			if (current) emit({ kind: "object-added", ...describe(current, after) });
			if (current) for (const [field, value] of current.fields) {
				const referenceRisk = targetRisk(value, after, retiredGuids);
				if (referenceRisk) emit({ kind: "reference", ...describe(current, after), property: field,
					after: short(value), referenceRisk });
			}
			continue;
		}
		const owner = describe(current, after);
		if (old.stripped !== current.stripped) emit({ kind: "serialization", ...owner, property: "stripped",
			before: old.stripped, after: current.stripped });
		const a = overrides(old), b = overrides(current);
		for (const key of new Set([...a.keys(), ...b.keys()])) {
			const x = a.get(key), y = b.get(key);
			const refRisk = targetRisk(y?.objectReference, after, retiredGuids) || targetRisk(y?.target, after, retiredGuids);
			const unchanged = x?.value === y?.value && x?.objectReference === y?.objectReference;
			if (unchanged && (!refRisk || refRisk === "missing-local-file-id" && dangling(x?.objectReference, before))) continue;
			const item = (y ?? x)!;
			const display = (v: Override) => ({ value: short(v.value), objectReference: short(v.objectReference) });
			emit({ kind: "prefab-override", ...owner, target: short(item.target), property: short(item.property),
				...(x && { before: display(x) }), ...(y && { after: display(y) }),
				referenceRisk: refRisk || risk(x?.objectReference, y?.objectReference) });
		}
		for (const field of new Set([...old.fields.keys(), ...current.fields.keys()])) {
			const x = old.fields.get(field), y = current.fields.get(field);
			if (current.type === "PrefabInstance" && overrideField.test(field) && (a.size || b.size)) continue;
			const refRisk = targetRisk(y, after, retiredGuids);
			if (x === y && (!refRisk || refRisk === "missing-local-file-id" && dangling(x, before))) continue;
			const referenceRisk = refRisk || risk(x, y);
			let kind = "property";
			if (current.type === "GameObject" && field === "m_Name") kind = "rename";
			else if (["Transform", "RectTransform"].includes(current.type) && transformField.test(field)) kind = "transform";
			else if (reference(x) || reference(y)) kind = "reference";
			emit({ kind, ...owner, property: field, ...(x !== undefined && { before: short(x) }),
				...(y !== undefined && { after: short(y) }), ...(referenceRisk && { referenceRisk }) });
		}
	}
}
