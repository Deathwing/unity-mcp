import * as fs from "node:fs/promises";
import * as path from "node:path";
import { setImmediate } from "node:timers/promises";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { artifactsDirectory } from "./player-journey-visual.js";
import { canonicalMemoryProject, readMemoryFile, sha256 } from "./project-memory-index.js";
import { toolSchema, type Obj } from "./player-scenario.js";
import { identifier } from "./playtest-lab-player.js";
import { labError } from "./playtest-lab.js";
import type { WorkflowContext } from "./workflow-context.js";

const probability = z.number().min(0).max(1);
const magnitude = z.number().positive().max(1_000_000);
const coins = z.int().min(0).max(1_000_000);
const unit = z.strictObject({
	health: magnitude, damage: magnitude, accuracy: probability.default(.85), critChance: probability.default(.1),
	critMultiplier: z.number().min(1).max(10).default(1.5),
});
const level = z.strictObject({ name: identifier, player: unit, enemy: unit, entryCost: coins.default(0),
	winReward: coins.default(10), lossReward: coins.default(0), stipend: coins.default(0) });
const modelSchema = z.strictObject({ name: identifier, startingWallet: coins.default(20),
	turnLimit: z.int().min(1).max(200).default(40), damageSpread: probability.default(.15),
	levels: z.array(level).min(1).max(64) });
const scale = z.number().min(.01).max(100).default(1);
const variant = z.strictObject({ name: identifier, playerDamage: scale, enemyHealth: scale, reward: scale, entryCost: scale });
const schema = z.strictObject({
	modelPath: z.string().min(1).max(512).optional(), seed: z.int().min(0).max(0xffffffff).default(1),
	trials: z.int().min(1).max(100000).default(2000), variants: z.array(variant).max(8).optional(),
	minWinRate: probability.optional(), maxLockoutRate: probability.optional(), timeoutMs: z.int().min(100).max(120000).optional(),
});
export const BALANCE_TOOL: Tool = { name: "unity_balance",
	description: "Simulate seeded encounters and economy progression from a project model. Compare tuning variants, difficulty curves, confidence intervals and wallet distributions.",
	inputSchema: toolSchema(schema) };
const defaultModel = {
	name: "Arena", startingWallet: 15,
	levels: ["Entrance", "Courtyard", "Tower", "Vault", "Summit"].map((name, i) => ({
		name, player: { health: 100, damage: 16 + i }, enemy: { health: 75 + i * 12, damage: 10 + i * 2 },
		entryCost: 3 + i * 2, winReward: 8 + i * 3, lossReward: 1,
	})),
};
type Model = z.infer<typeof modelSchema>;
type Unit = z.infer<typeof unit>;
type Variant = z.infer<typeof variant>;
const baseline = variant.parse({ name: "baseline" });

// Each trial and level has its own stream, shared across tuning variants. A longer fight
// in one variant cannot shift the next level's or the next trial's random draws.
function stream(seed: number, trial: number, level: number) {
	let w = seed ^ Math.imul(trial + 1, 0x85ebca6b) ^ Math.imul(level + 1, 0xc2b2ae35);
	return () => {
		w = (w + 0x6d2b79f5) | 0;
		let t = Math.imul(w ^ w >>> 15, 1 | w);
		t = (t + Math.imul(t ^ t >>> 7, 61 | t)) ^ t;
		return ((t ^ t >>> 14) >>> 0) / 0x100000000;
	};
}
function hit(attacker: Unit, scale: number, spread: number, next: () => number) {
	const landed = next() < attacker.accuracy, crit = next() < attacker.critChance;
	const roll = 1 + (next() * 2 - 1) * spread;
	return landed ? attacker.damage * scale * roll * (crit ? attacker.critMultiplier : 1) : 0;
}
function fight(l: Model["levels"][number], m: Model, v: Variant, random: () => number) {
	let player = l.player.health, enemy = l.enemy.health * v.enemyHealth;
	for (let turn = 1; turn <= m.turnLimit; turn++) {
		const playerHit = hit(l.player, v.playerDamage, m.damageSpread, random);
		const enemyHit = hit(l.enemy, 1, m.damageSpread, random);
		if (random() < .5) {
			enemy -= playerHit;
			if (enemy > 0) player -= enemyHit;
		} else {
			player -= enemyHit;
			if (player > 0) enemy -= playerHit;
		}
		if (player <= 0 || enemy <= 0) return { win: enemy <= 0, capped: false, turn };
	}
	return { win: false, capped: true, turn: m.turnLimit };
}
function rate(positive: number, n: number) {
	const p = positive / n, z2 = 1.96 ** 2, d = 1 + z2 / n;
	const center = (p + z2 / (2 * n)) / d;
	const width = 1.96 * Math.sqrt(p * (1 - p) / n + z2 / (4 * n * n)) / d;
	return { value: p, low95: Math.max(0, center - width), high95: Math.min(1, center + width) };
}
const mean = (sum: number, n: number) => sum / n;
async function simulate(m: Model, v: Variant, input: z.infer<typeof schema>, signal: AbortSignal) {
	const n = input.trials;
	const wallets = new Float64Array(n).fill(m.startingWallet);
	const curve = [];
	for (const [j, l] of m.levels.entries()) {
		let wins = 0, turns = 0, capped = 0, locked = 0, income = 0, costs = 0;
		const entry = Math.round(l.entryCost * v.entryCost);
		for (let i = 0; i < n; i++) {
			if ((i & 255) === 0) { await setImmediate(); signal.throwIfAborted(); }
			const battle = fight(l, m, v, stream(input.seed, i, j));
			if (battle.win) wins++;
			if (battle.capped) capped++;
			turns += battle.turn;
			wallets[i] += l.stipend;
			income += l.stipend;
			if (wallets[i] < entry) { locked++; continue; }
			const reward = Math.round((battle.win ? l.winReward : l.lossReward) * v.reward);
			wallets[i] += reward - entry;
			income += reward;
			costs += entry;
		}
		const sorted = wallets.slice().sort(), winRate = rate(wins, n), lockoutRate = rate(locked, n);
		const quantile = (p: number) => sorted[Math.floor((n - 1) * p)];
		const gates = [];
		if (input.minWinRate !== undefined)
			gates.push({ metric: "winRate", limit: input.minWinRate, status: winRate.high95 < input.minWinRate ? "fail" : winRate.low95 >= input.minWinRate ? "pass" : "uncertain" });
		if (input.maxLockoutRate !== undefined)
			gates.push({ metric: "lockoutRate", limit: input.maxLockoutRate, status: lockoutRate.low95 > input.maxLockoutRate ? "fail" : lockoutRate.high95 <= input.maxLockoutRate ? "pass" : "uncertain" });
		curve.push({ level: l.name, wins, winRate, capped, averageTurns: mean(turns, n), funded: n - locked, lockoutRate,
			coinsPerTrial: { income: mean(income, n), spent: mean(costs, n), net: mean(income - costs, n) },
			wallet: { p10: quantile(.1), median: quantile(.5), p90: quantile(.9) }, gates });
	}
	return { variant: v.name, curve };
}
export async function runBalance(args: Obj, project: string, signal?: AbortSignal, _context?: WorkflowContext): Promise<Obj> {
	let active = signal;
	try {
		const input = schema.parse(args);
		const timer = AbortSignal.timeout(input.timeoutMs ?? 30000);
		const cancel = signal ? AbortSignal.any([signal, timer]) : timer;
		active = cancel;
		cancel.throwIfAborted();
		const root = await canonicalMemoryProject(project);
		const raw = input.modelPath ? JSON.parse((await readMemoryFile(root, input.modelPath, 65536, cancel)).toString("utf8").replace(/^\uFEFF/, "")) : defaultModel;
		const model = modelSchema.parse(raw);
		const variants = [baseline, ...(input.variants ?? [])];
		if (new Set(variants.map(v => v.name)).size !== variants.length || new Set(model.levels.map(l => l.name)).size !== model.levels.length)
			throw new Error("Provide unique level and variant names. baseline is reserved.");
		const encounters = model.levels.length * input.trials * variants.length;
		if (encounters > 2_000_000 || encounters * model.turnLimit > 80_000_000)
			throw new Error("Reduce trials, levels, variants or turnLimit to fit 2 million encounters and 80 million potential rounds.");
		const runs: Awaited<ReturnType<typeof simulate>>[] = [];
		for (const v of variants) runs.push(await simulate(model, v, input, cancel));
		cancel.throwIfAborted();
		const summary = runs.map(run => ({ variant: run.variant, levels: run.curve.map((l, i) => ({
			level: l.level, winRate: l.winRate.value, deltaWinRate: l.winRate.value - runs[0].curve[i].winRate.value,
			lockoutRate: l.lockoutRate.value, medianWallet: l.wallet.median, gates: l.gates,
		})) }));
		const dir = await artifactsDirectory(root);
		const file = path.join(dir, "balance.json");
		const fingerprint = sha256(JSON.stringify(model));
		await fs.writeFile(file, JSON.stringify({ format: "unity-mcp.balance.v1", algorithm: "arena-v1", model, fingerprint, input, variants, runs }),
			{ flag: "wx", mode: 0o600 });
		return { success: true, model: model.name, source: input.modelPath ?? "built-in arena example", fingerprint, seed: input.seed,
			trials: input.trials, encounters, comparison: summary.map(v => ({ ...v, levels: v.levels.slice(0, 12) })),
			levelsOmittedPerVariant: Math.max(0, model.levels.length - 12), evidencePath: path.relative(root, file).split(path.sep).join("/") };
	} catch (error) { return labError(error, active); }
}
