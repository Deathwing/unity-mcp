import { randomUUID } from "node:crypto";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { isDeepStrictEqual } from "node:util";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { canonicalMemoryProject, checkMemoryDirectory, fileInfo, readMemoryFile, relativeProjectPath, sha256 } from "./project-memory-index.js";
import { readReplayFile } from "./player-journey.js";
import { isObject, scenarioSchema, toolSchema, type Obj, type Scenario } from "./player-scenario.js";

const options = z.strictObject({
	failure: z.record(z.string(), z.unknown()).describe("The failed unity_gameplay_scenario result, or an observed or reproduced unity_investigate result with its replay path."),
	scenePath: z.string().min(1).max(512).describe("Project-relative Assets/...unity scene used to start the reproduction."),
	approve: z.string().regex(/^[a-f\d]{64}$/).optional().describe("Repeat with the preview's reviewToken to export the standalone test assembly."),
});
export const REGRESSION_TEST_TOOL: Tool = {
	name: "unity_regression_test",
	description: "Generate a standalone Unity Test Framework PlayMode regression test from a failed single-player scenario or investigation. Supports scene and exact-object assertions and Input System key presses. Review C# and assembly contents before export.",
	inputSchema: toolSchema(options),
};
type Step = Scenario["steps"][number];
// C# and JSON have different escape grammars. Encode every non-printable/non-ASCII UTF-16 code unit explicitly.
const cs = (s: string) => '"' + s.replace(/[^\x20-\x21\x23-\x5b\x5d-\x7e]/g,
	char => "\\u" + char.charCodeAt(0).toString(16).padStart(4, "0")) + '"';
const scalarFields: Record<string, [string, "string" | "boolean" | "number"]> = {
	name: ["go.name", "string"], scene: ["go.scene.name", "string"], activeSelf: ["go.activeSelf", "boolean"],
	activeInHierarchy: ["go.activeInHierarchy", "boolean"], children: ["go.transform.childCount", "number"], layer: ["go.layer", "number"],
};
const inputParams = z.strictObject({ action: z.literal("key_press"), key: z.string().regex(/^(?:[A-Z]|Digit[0-9]|Space|Enter|Escape|Tab|Backspace|LeftArrow|RightArrow|UpArrow|DownArrow)$/i),
	holdFrames: z.int().min(1).max(600).optional(), holdMs: z.int().min(0).max(10000).optional(), settleFrames: z.int().min(1).max(60).optional() });
const inspectParams = z.strictObject({ scene: z.string().min(1).optional(), path: z.string().regex(/^\/(?:[^/]+\/)*[^/]+$/).max(2048),
	includeInactive: z.boolean().default(true), limit: z.int().min(1).max(64).optional() });
function expression(field: string, value: string, type: string, predicate: NonNullable<Step["expect"]>[number]) {
	if (predicate.absent) throw new Error("Missing-field assertions are unsupported.");
	if (Object.hasOwn(predicate, "equals")) {
		const expected = predicate.equals;
		if (typeof expected !== type) throw new Error("Assertion has the wrong type for " + field);
		const literal = typeof expected === "string" ? cs(expected) : typeof expected === "number" ? String(expected) + "d" : String(expected).toLowerCase();
		return value + " == " + literal;
	}
	if (type !== "number") throw new Error("Ranges require a numeric assertion.");
	return [predicate.min !== undefined ? value + " >= " + predicate.min + "d" : "",
		predicate.max !== undefined ? value + " <= " + predicate.max + "d" : ""].filter(Boolean).join(" && ");
}
function checks(s: Step) {
	const read = s.command === "player_inspect";
	const params = read ? inspectParams.parse(s.params) : undefined;
	if (!read && Object.keys(s.params ?? {}).length) throw new Error("player_info parameters are unsupported.");
	if (!s.expect?.length) throw new Error("An observation needs an explicit assertion.");
	const lines = s.expect.map(a => {
		if (!read) {
			const field = a.path === "activeScene" ? "name" : a.path === "activeScenePath" ? "path" : undefined;
			if (!field) throw new Error("Unsupported player_info property " + a.path);
			return expression(a.path, "SceneManager.GetActiveScene()." + field, "string", a);
		}
		const prop = a.path.replace(/^objects\.0\./, "");
		if (prop === a.path) throw new Error("Inspect one object selected by exact path.");
		if (Object.hasOwn(scalarFields, prop)) {
			const [value, type] = scalarFields[prop];
			return expression(prop, value, type, a);
		}
		const vector = /^(position|rotation|scale)\.([012])$/.exec(prop);
		if (!vector) throw new Error("Unsupported player_inspect property " + a.path);
		const member = vector[1] === "rotation" ? "eulerAngles" : vector[1] === "scale" ? "lossyScale" : "position";
		return expression(prop, "ObservedFloat(go.transform." + member + "[" + vector[2] + "])", "number", a);
	});
	const scene = params?.scene === undefined ? "null" : cs(params.scene);
	const setup = params ? "                var go = FindUnique(" + cs(params.path) + ", " + scene + ", " + params.includeInactive + ");\n" : "";
	const conditions = [...(params ? ["go != null"] : []), ...lines.map(l => "(" + l + ")")].join(" &&\n                    ");
	return "            yield return Observe(() =>\n            {\n" + setup + "                return " + conditions + ";\n            }, " +
		(s.waitMs ?? 0) + ", " + (s.stableSamples ?? 1) + ", " + cs(s.name + " — " + s.expect.map(a => JSON.stringify(a)).join(", ")) + ");";
}

const lookup = `
        private static GameObject FindUnique(string path, string sceneName, bool includeInactive)
        {
            var names = path.Substring(1).Split('/');
            GameObject match = null;
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded || (sceneName != null && scene.name != sceneName)) continue;
                var level = new List<GameObject>(scene.GetRootGameObjects());
                for (int depth = 0; depth < names.Length; depth++)
                {
                    var key = names[depth].Replace("~1", "/").Replace("~0", "~");
                    var next = new List<GameObject>();
                    foreach (var node in level)
                    {
                        if (!node || node.name != key || (!includeInactive && !node.activeInHierarchy)) continue;
                        if (depth == names.Length - 1)
                        {
                            Assert.IsNull(match, "Ambiguous object path " + path);
                            match = node;
                        }
                        else foreach (Transform child in node.transform) next.Add(child.gameObject);
                    }
                    level = next;
                }
            }
            return match;
        }
`;
const press = `
        private Keyboard keyboard;
        private Keyboard previousKeyboard;

        private IEnumerator Press(string name, int frames, int milliseconds, int settleFrames)
        {
            if (keyboard == null)
            {
                previousKeyboard = Keyboard.current;
                keyboard = InputSystem.AddDevice<Keyboard>();
            }
            var key = (Key)Enum.Parse(typeof(Key), name, true);
            keyboard.MakeCurrent();
            InputSystem.QueueStateEvent(keyboard, new KeyboardState(key));
            var start = Time.realtimeSinceStartup;
            for (int i = 0; i < frames || Time.realtimeSinceStartup - start < milliseconds / 1000f; i++)
                yield return null;
            InputSystem.QueueStateEvent(keyboard, new KeyboardState());
            for (int i = 0; i < settleFrames; i++) yield return null;
        }

        [TearDown]
        public void RemoveKeyboard()
        {
            if (keyboard != null && keyboard.added) InputSystem.RemoveDevice(keyboard);
            if (previousKeyboard != null && previousKeyboard.added) previousKeyboard.MakeCurrent();
        }
`;
// The player wire format prints the shortest 6–9 digit invariant representation that round-trips the float.
// Reproduce that decimal here so an expected 0.1 compares like the original JSON observation.
const observedFloat = `
        private static double ObservedFloat(float value)
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            for (int digits = 6; digits <= 9; digits++)
            {
                var text = value.ToString("G" + digits.ToString(culture), culture);
                if (float.TryParse(text, System.Globalization.NumberStyles.Float, culture, out var back) && back.Equals(value))
                    return double.Parse(text, culture);
            }
            return value;
        }
`;
function generate(steps: Step[], scene: string, className: string) {
	const keyboard = steps.some(s => s.command === "player_input");
	const body: string[] = [];
	for (const s of steps) {
		if (Object.keys(s).some(k => !["name", "command", "params", "expect", "waitMs", "stableSamples", "settleMs"].includes(k)))
			throw new Error("Unsupported step options in " + s.name + ". Export requires a faithful standalone translation.");
		if (s.command === "player_input") {
			if (s.expect || s.waitMs || s.stableSamples) throw new Error("Input result assertions require a player bridge.");
			const p = inputParams.parse(s.params);
			body.push(`            yield return Press(${cs(p.key)}, ${p.holdFrames ?? (p.holdMs === undefined ? 2 : 1)}, ${p.holdMs ?? 0}, ${p.settleFrames ?? 1});`);
		} else if (s.command === "player_info" || s.command === "player_inspect") body.push(checks(s));
		else throw new Error("Unsupported reproduction command " + s.command + ".");
		if (s.settleMs) body.push("            yield return new WaitForSecondsRealtime(" + s.settleMs + " / 1000f);");
	}
	const source = `using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
${keyboard ? "using UnityEngine.InputSystem;\nusing UnityEngine.InputSystem.LowLevel;\n" : ""}
namespace GeneratedRegressionTests
{
    public sealed class ${className}
    {
        [UnityTest]
        public IEnumerator Reproduce()
        {
            const string scenePath = ${cs(scene)};
#if UNITY_EDITOR
            yield return UnityEditor.SceneManagement.EditorSceneManager.LoadSceneAsyncInPlayMode(
                scenePath, new LoadSceneParameters(LoadSceneMode.Single));
#else
            yield return SceneManager.LoadSceneAsync(scenePath, LoadSceneMode.Single);
#endif
${body.join("\n")}
        }

        private static IEnumerator Observe(Func<bool> condition, int milliseconds, int stableSamples, string description)
        {
            var deadline = Time.realtimeSinceStartup + milliseconds / 1000f;
            int stable = 0;
            do
            {
                stable = condition() ? stable + 1 : 0;
                if (stable >= stableSamples) yield break;
                if (Time.realtimeSinceStartup >= deadline) break;
                yield return new WaitForSecondsRealtime(0.1f);
            } while (true);
            Assert.Fail(description);
        }
${steps.some(s => s.command === "player_inspect") ? lookup : ""}${steps.some(s => s.expect?.some(a => /^objects\.0\.(position|rotation|scale)\./.test(a.path))) ? observedFloat : ""}${keyboard ? press : ""}    }
}
`;
	const assembly = JSON.stringify({ name: "GeneratedRegressionTests." + className,
		references: keyboard ? ["Unity.InputSystem"] : [], optionalUnityReferences: ["TestAssemblies"] }, null, 2) + "\n";
	return { source, assembly };
}

export async function runRegressionTest(args: Obj, project: string, signal?: AbortSignal) {
	const { failure, scenePath, approve } = options.parse(args);
	const root = await canonicalMemoryProject(project);
	const scene = relativeProjectPath(scenePath);
	if (!scene.startsWith("Assets/") || !scene.endsWith(".unity")) throw new Error("Select the reproduction's starting .unity scene under Assets.");
	await checkMemoryDirectory(path.dirname(path.join(root, scene)));
	await fileInfo(path.join(root, scene), 256 * 1024 * 1024);
	const investigation = failure.success === true && ["observed", "reproduced"].includes(String(failure.outcome));
	const failed = failure.firstFailure;
	if ((!investigation && (failure.success !== false || failure.code !== "SCENARIO_DIVERGED")) || !isObject(failed) ||
		!isDeepStrictEqual(failed.roles, ["player"]) || !Array.isArray(failed.difference) ||
		!failed.difference.length || !Number.isSafeInteger(failed.index)) throw new Error("Supply a single-player scenario assertion failure with its first difference.");
	const replay = scenarioSchema.parse(await readReplayFile(root, investigation ? failure.regressionPath : failure.replayPath));
	const index = investigation ? replay.steps.length - 1 : Number(failed.index);
	const step = replay.steps[index];
	if (failure.scenario !== replay.name || !step || step.name !== failed.name || step.command !== failed.command ||
		!failed.difference.some(d => isObject(d) && d.role === "player" && step.expect?.some(a =>
			isDeepStrictEqual(d.expected, a) || (d.missing === true && d.path === a.path))))
		throw new Error("The failure and replay do not identify the same assertion.");
	signal?.throwIfAborted();
	const steps = replay.steps.slice(0, index + 1);
	const className = "Regression_" + sha256(JSON.stringify([scene, steps])).slice(0, 20);
	const { source, assembly } = generate(steps, scene, className);
	const files = [{ name: className + ".cs", content: source }, { name: className + ".asmdef", content: assembly }];
	const directory = "Assets/GeneratedRegressionTests/" + className;
	const reviewToken = sha256(JSON.stringify([root, directory, files]));
	const output = { directory, files, reviewToken, testPlatform: "PlayMode", testFilter: "GeneratedRegressionTests." + className + ".Reproduce" };
	if (!approve) return { ...output, exported: false };
	if (approve !== reviewToken) throw new Error("Generated contents changed. Review the current preview.");
	const parent = path.join(root, "Assets", "GeneratedRegressionTests");
	await checkMemoryDirectory(path.dirname(parent));
	await fs.mkdir(parent).catch(e => { if (e.code !== "EEXIST") throw e; });
	await checkMemoryDirectory(parent);
	const target = path.join(root, directory);
	try {
		await checkMemoryDirectory(target);
		for (const f of files) {
			if (!(await readMemoryFile(root, directory + "/" + f.name, 256 * 1024, signal)).equals(Buffer.from(f.content)))
				throw new Error("Export destination contains a changed generated file.");
		}
		return { ...output, exported: true, alreadyPresent: true };
	} catch (e) {
		if ((e as NodeJS.ErrnoException).code !== "ENOENT") throw e;
	}
	const temp = path.join(parent, ".export-" + randomUUID());
	await fs.mkdir(temp);
	try {
		for (const f of files) await fs.writeFile(path.join(temp, f.name), f.content, { flag: "wx" });
		signal?.throwIfAborted();
		await fs.rename(temp, target);
	} finally {
		for (const f of files) await fs.rm(path.join(temp, f.name), { force: true });
		await fs.rmdir(temp).catch(e => { if (e.code !== "ENOENT") throw e; });
	}
	return { ...output, exported: true };
}
