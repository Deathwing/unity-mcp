import { createHash } from "node:crypto";
import { z } from "zod";

const channel = z.number().min(0).max(255);
const rgb = z.tuple([channel,channel,channel]);
const fraction = z.number().min(0).max(1);
const blend = { enabled:z.boolean(), opacity:fraction, mode:z.enum(["normal","multiply","screen"]) };
const paint = { ...blend, rgb };
const radius = z.int().min(0).max(32);
const distance = z.int().min(-128).max(128);
const shadow = { ...paint, dx:distance, dy:distance, radius };
const extent = z.int().min(0).max(16);
const stop = z.strictObject({ at:fraction, rgb });
const effect = z.discriminatedUnion("type",[
	z.strictObject({ type:z.literal("overlay"), ...paint }),
	z.strictObject({ type:z.literal("shadow"), ...shadow }).refine(e =>
		e.mode === "normal" || e.mode === "multiply" && e.rgb.every(c => c === 0), "Use Normal or black Multiply for drop shadow."),
	z.strictObject({ type:z.literal("innerShadow"), ...shadow }),
	z.strictObject({ type:z.literal("satin"), ...shadow, invert:z.boolean() }),
	z.strictObject({ type:z.literal("bevel"), ...blend, mode:z.literal("normal"), angle:z.number().min(-360).max(360),
		altitude:z.number().min(0).max(90), depth:z.number().min(1).max(1000), radius:z.int().min(1).max(32),
		down:z.boolean(), highlight:rgb, shade:rgb, highlightOpacity:fraction, shadeOpacity:fraction }),
	z.strictObject({ type:z.literal("stroke"), ...paint, mode:z.literal("normal"), inside:extent, outside:extent })
		.refine(e => e.inside + e.outside >= 1 && e.inside + e.outside <= 16, "Use a stroke width of 1–16."),
	z.strictObject({ type:z.literal("innerGlow"), ...paint, radius }),
	z.strictObject({ type:z.literal("outerGlow"), ...paint, radius }).refine(e => e.mode === "normal" ||
		e.mode === "screen" && e.rgb.every(c => c === 255), "Use Normal or white Screen for outer glow."),
	z.strictObject({ type:z.literal("gradient"), ...blend, angle:z.number().min(-360).max(360),
		kind:z.enum(["linear","radial","reflected","diamond"]).optional(), scale:z.number().min(1).max(1000).optional(),
		stops:z.array(stop).min(2).max(8).refine(a => a[0]?.at === 0 && a.at(-1)?.at === 1 &&
			a.every((s,i) => !i || s.at > a[i-1].at), "Use strictly increasing stops from 0 to 1.") }),
]);
export type Effect = z.infer<typeof effect>;
export type RGB = z.infer<typeof rgb>;
const layer = z.strictObject({ key:z.string().min(1).max(96), effects:z.array(effect).max(8) });
const recipe = z.strictObject({
	version:z.literal(1), sourceSha256:z.string().regex(/^[a-f0-9]{64}$/), layers:z.array(layer).min(1).max(32),
});
type Recipe = z.infer<typeof recipe>;

function checkSize(raw: unknown) {
	if (Buffer.byteLength(JSON.stringify(raw)) > 65536) throw new Error("Limit each effect recipe to 64 KiB.");
}

// Only effects are editable. Never take artwork, position, dimensions, order
// or layer identity from the caller. Revalidate every source on every render.
export function openRecipe(source: Buffer, raw?: unknown, previous?: unknown) {
	const sourceSha256 = createHash("sha256").update(source).digest("hex");
	function parse(input: unknown) {
		if (input === undefined) return;
		checkSize(input);
		const result = recipe.safeParse(input);
		if (!result.success) {
			const issue = result.error.issues[0];
			throw new Error("Invalid effect recipe at " + issue.path.join(".") + ": " + issue.message.slice(0,200));
		}
		if (result.data.sourceSha256 !== sourceSha256) throw new Error("Recipe does not match the original PSD SHA-256.");
		return result.data;
	}
	const edited = parse(raw), prior = parse(previous);
	const output: Recipe = { version:1, sourceSha256, layers:[] };
	return {
		resolve(key: string, original: Effect[], mapped: boolean) {
			const index = output.layers.length;
			if (index >= 32) throw new Error("Use at most 32 editable artwork layers.");
			if (edited && edited.layers[index]?.key !== key || prior && prior.layers[index]?.key !== key)
				throw new Error("Keep every artwork key in source order. Expected " + key + ".");
			const effects = edited?.layers[index].effects ?? original.map(e => effect.parse(e));
			if (mapped && (!prior || JSON.stringify(effects) !== JSON.stringify(prior.layers[index].effects)))
				throw new Error("Reuse a mapped Sprite only with an unchanged layer in previousEffectRecipe: " + key);
			output.layers.push({key,effects});
			return effects;
		},
		finish() {
			if ([edited,prior].some(r => r && r.layers.length !== output.layers.length))
				throw new Error("Recipe contains extra layers.");
			checkSize(output);
			return recipe.parse(output);
		},
	};
}
