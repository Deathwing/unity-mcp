// Live integration checks. Requires an OPEN disposable Unity project with URP,
// Shader Graph and VFX Graph installed; set UNITY_PROJECT_PATH to that project.
// All authoring goes through the real stdio MCP server, never direct file edits.
import assert from "node:assert/strict";
import { mkdir, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { validateVfxRender } from "./live-vfx-render.js";
import { decodeToolText } from "../src/host-tool-response.js";

assert(process.env.UNITY_PROJECT_PATH, "Scope to a disposable project with UNITY_PROJECT_PATH.");
const client = new Client({ name: "authoring-integration-tests", version: "1.0.0" });
const transport = new StdioClientTransport({ command: process.execPath,
  args: [fileURLToPath(new URL("../bin/launch.cjs", import.meta.url))],
  env: Object.fromEntries(Object.entries(process.env).filter((e): e is [string, string] => e[1] !== undefined)), stderr: "inherit" });
const evidence: Array<{ tool: string; params: Record<string, unknown>; result: any }> = [];
let passed = 0;
async function call(tool: string, params: Record<string, unknown>, expectError = false): Promise<any> {
  const response = await client.callTool({ name: "unity_call", arguments: { tool, params } }, undefined, { timeout: 600_000 });
  const text = (response.content as Array<{ type: string; text?: string }>).find(i => i.type === "text")?.text;
  const result: any = text ? decodeToolText(text, response.isError === true) : response;
  evidence.push({ tool, params, result });
  assert.notEqual(result?.code, "HOST_APPROVAL_REVIEW_FAILED", result?.error);
  if (expectError) assert(response.isError || result.error, "Expected a rejection: " + JSON.stringify(result));
  else assert(!response.isError && !result.error, tool + " failed: " + JSON.stringify(result));
  console.log(`${++passed}. ${tool} ${params.action ?? ""}${expectError ? " rejected as expected" : " passed"}`);
  return result;
}
const root = `Assets/AuthoringValidation/${Date.now()}`;
try {
  await client.connect(transport);
  const status = await client.callTool({ name: "unity_get_status", arguments: {} });
  const state: any = decodeToolText((status.content as Array<{ type: string; text?: string }>).find(i => i.type === "text")!.text!, status.isError === true);
  assert(!status.isError, state.error);
  assert.equal(state.editorState, "ready"); assert.equal(state.compilationFailed, false);
  evidence.push({ tool: "unity_get_status", params: {}, result: state });
  await call("manage_scene", { action: "create", scenePath: root + "/Validation.unity", confirm: true });
  const consoleBefore = await call("read_console", { count: 1 });
  const animation = (action: string, params = {}, rejected = false) => call("manage_animation", { action, assetPath: root + "/Movement.controller", ...params }, rejected);
  await animation("create_controller");
  await animation("create_clip", { assetPath: root + "/Move.anim", loop: true, frameRate: 30 });
  await animation("set_curve", { assetPath: root + "/Move.anim", componentType: "Transform", propertyName: "m_LocalPosition.x", keys: [{ time: 0, value: 0 }, { time: 1, value: 3 }] });
  await animation("add_parameter", { parameterName: "Speed", parameterType: "Float", defaultValue: 0 });
  await animation("add_state", { stateName: "Idle", motion: root + "/Move.anim" });
  await animation("add_state", { stateName: "Move" });
  await animation("set_default_state", { stateName: "Idle" });
  await animation("add_transition", { fromState: "Idle", toState: "Move", conditions: [{ parameter: "Speed", mode: "Greater", threshold: 0.5 }] });
  await animation("add_transition", { fromState: "Entry", toState: "Idle", conditions: [{ parameter: "Speed", mode: "Less", threshold: 0.5 }] });
  await animation("add_transition", { fromState: "Move", toState: "Exit", conditions: [{ parameter: "Speed", mode: "Less", threshold: -1 }] });
  await animation("create_blend_tree", { stateName: "Move", blendParameter: "Speed", children: [{ motion: root + "/Move.anim", threshold: 0 }, { motion: root + "/Move.anim", threshold: 1 }] });
  await animation("add_state_machine", { stateMachineName: "Combat" });
  await animation("add_state", { stateMachinePath: "Combat", stateName: "Attack" });
  await animation("add_layer", { layerName: "UpperBody" });
  const before = await animation("get_controller");
  assert.equal(before.layers.length, 2); assert.equal(before.layers[0].stateMachine.states[0].transitions[0].conditions[0].parameter, "Speed");
  await animation("add_parameter", { parameterName: "Dry", dryRun: true });
  await animation("add_transition", { fromState: "Idle", toState: "Move", conditions: [{ parameter: "Missing", mode: "Greater" }] }, true);
  assert.deepEqual(await animation("get_controller"), before);
  const clipInfo = await call("manage_animation", { action: "get_clip_info", assetPath: root + "/Move.anim", includeKeys: true });
  assert.equal(clipInfo.length, 1); assert.equal(clipInfo.frameRate, 30); assert.equal(clipInfo.isLooping, true);
  assert.equal(clipInfo.bindings[0].keys[1].value, 3);
  assert.equal(before.layers[0].stateMachine.entryTransitions.length, 1);
  assert.equal(before.layers[0].stateMachine.states.find((s: any) => s.name === "Move").transitions[0].isExit, true);
  assert.equal(before.layers[0].stateMachine.states.find((s: any) => s.name === "Move").blendTree.children.length, 2);
  await animation("set_curve", { assetPath: root + "/Move.anim", propertyName: "m_LocalPosition.y", keys: [{ time: 0, value: 0 }, { time: 1, value: 0 }] });
  await animation("remove_curve", { assetPath: root + "/Move.anim", propertyName: "m_LocalPosition.y", dryRun: true });
  await animation("remove_curve", { assetPath: root + "/Move.anim", propertyName: "m_LocalPosition.y" }, true);
  await animation("remove_curve", { assetPath: root + "/Move.anim", propertyName: "m_LocalPosition.y", confirm: true });
  assert.equal((await animation("get_clip_info", { assetPath: root + "/Move.anim" })).bindings.length, 1);
  await animation("add_parameter", { parameterName: "InvalidInt", parameterType: "Int", defaultValue: 0.5 }, true);
  await animation("set_curve", { assetPath: root + "/Move.anim", propertyName: "m_LocalPosition.x", keys: [{ time: 1, value: 0 }, { time: 0, value: 1 }] }, true);

  const shader = (action: string, params = {}, rejected = false) => call("manage_shader_graph", { action, asset: root + "/Procedural.shadergraph", ...params }, rejected);
  await shader("create", { path: root + "/Procedural.shadergraph", template: "unlit", pipeline: "urp" });
  const noiseTypes = await shader("list_node_types", { filter: "Noise" });
  const noiseType = noiseTypes.types.find((type: string) => type.endsWith(".NoiseNode")); assert(noiseType);
  const initial = await shader("get_graph");
  const baseColor = initial.nodes.find((n: any) => n.name.includes("Base Color") || n.name.includes("BaseColor"));
  assert(baseColor, "Template must contain Base Color output block");
  const edit = await shader("edit_graph", { expectedSha256: initial.sha256, operations: [
    { op: "add_node", id: "noise", type: noiseType },
    { op: "add_node", id: "scale", type: "Vector1Node" },
    { op: "set_slot", node: "scale", slot: 1, value: 8 },
    { op: "connect", from: { node: "scale", slot: 0 }, to: { node: "noise", slot: 1 } },
    { op: "connect", from: { node: "noise", slot: 2 }, to: { node: baseColor.id, slot: baseColor.slots.find((s: any) => s.direction === "Input").id } },
  ] });
  const saved = await shader("get_graph");
  assert.equal(saved.edges.length, 2); assert.equal(saved.nodes.find((n: any) => n.id === edit.created.scale).slots.find((s: any) => s.id === 1).value, 8);
  await shader("edit_graph", { expectedSha256: saved.sha256, dryRun: true, operations: [{ op: "set_slot", node: edit.created.scale, slot: 1, value: 99 }] });
  assert.deepEqual(await shader("get_graph"), saved);
  await shader("edit_graph", { operations: [{ op: "add_node", id: "discard", type: "Vector1Node" }, { op: "connect", from: { node: "discard", slot: 999 }, to: { node: edit.created.noise, slot: 1 } }] }, true);
  await shader("edit_graph", { expectedSha256: initial.sha256, operations: [{ op: "remove_node", node: edit.created.scale }] }, true);
  assert.deepEqual(await shader("get_graph"), saved);
  await shader("shader_info", { shader: root + "/Procedural.shadergraph" });
  await shader("edit_graph", { operations: [
    { op: "disconnect", from: { node: edit.created.scale, slot: 0 }, to: { node: edit.created.noise, slot: 1 } },
    { op: "connect", from: { node: edit.created.scale, slot: 0 }, to: { node: edit.created.noise, slot: 1 } },
    { op: "add_node", id: "temporary", type: "Vector1Node" },
    { op: "remove_node", node: "temporary" },
  ] });
  assert.equal((await shader("get_graph")).edges.length, 2);

  const vfx = (action: string, params = {}, rejected = false) => call("manage_vfx_graph", { action, asset: root + "/Particles.vfx", ...params }, rejected);
  await vfx("create_asset", { path: root + "/Particles.vfx", template: "Simple_Loop" });
  await vfx("list_node_types", { filter: "Spawn" });
  const vinitial = await vfx("get_graph");
  const spawner = vinitial.nodes.find((n: any) => n.type.endsWith("VFXBasicSpawner")); assert(spawner);
  const vedit = await vfx("edit_graph", { expectedSha256: vinitial.sha256, operations: [
    { op: "add_node", id: "rate", type: "VFXSpawnerConstantRate", parent: spawner.id },
    { op: "set_slot", node: "rate", slot: "0", value: 42 },
  ] });
  const vsaved = await vfx("get_graph");
  assert.equal(vsaved.nodes.find((n: any) => n.id === vedit.created.rate).inputs[0].value, 42);
  await vfx("edit_graph", { dryRun: true, expectedSha256: vsaved.sha256, operations: [{ op: "set_slot", node: vedit.created.rate, slot: "0", value: 100 }] });
  assert.deepEqual(await vfx("get_graph"), vsaved);
  await vfx("edit_graph", { operations: [{ op: "add_node", id: "discard", type: "VFXSpawnerConstantRate", parent: spawner.id }, { op: "set_slot", node: "discard", slot: "missing", value: 8 }] }, true);
  await vfx("edit_graph", { expectedSha256: vinitial.sha256, operations: [{ op: "remove_node", node: vedit.created.rate }] }, true);
  assert.deepEqual(await vfx("get_graph"), vsaved);
  // Exercise setting changes, data links and context-flow links beyond template tweaks.
  const addTypes = await vfx("list_node_types", { filter: "Operator.Add" });
  const addType = addTypes.types.find((t: any) => t.type.endsWith(".Add"))?.type; assert(addType);
  const init = vsaved.nodes.find((n: any) => n.type.endsWith("VFXBasicInitialize"));
  const update = vsaved.nodes.find((n: any) => n.type.endsWith("VFXBasicUpdate")); assert(init && update);
  const wired = await vfx("edit_graph", { expectedSha256: vsaved.sha256, operations: [
    { op: "add_node", id: "sum", type: addType },
    { op: "set_slot", node: "sum", slot: "0", value: 20 },
    { op: "set_slot", node: "sum", slot: "1", value: 22 },
    { op: "connect", from: { node: "sum", slot: "0" }, to: { node: vedit.created.rate, slot: "0" } },
    { op: "set_setting", node: init.id, setting: "capacity", value: 256 },
    { op: "unlink_flow", from: init.id, to: update.id },
    { op: "link_flow", from: init.id, to: update.id },
  ] });
  const linked = await vfx("get_graph"); assert.equal(linked.links.length, 1);
  assert.equal(linked.nodes.find((n: any) => n.id === init.id).settings.find((s: any) => s.name === "capacity").value, 256);
  await vfx("edit_graph", { expectedSha256: linked.sha256, operations: [
    { op: "disconnect", from: { node: wired.created.sum, slot: "0" }, to: { node: vedit.created.rate, slot: "0" } },
    { op: "remove_node", node: wired.created.sum },
  ] });
  assert.equal((await vfx("get_graph")).links.length, 0);
  await call("batch", { operations: [{ tool: "manage_animation", params: { action: "add_parameter", assetPath: root + "/Movement.controller", parameterName: "Unrollbackable" } }] }, true);
  await call("batch", { operations: [
    { tool: "manage_animation", params: { action: "add_parameter", assetPath: root + "/Movement.controller", parameterName: "PreviewOnly", dryRun: true } },
    { tool: "manage_shader_graph", params: { action: "edit_graph", asset: root + "/Procedural.shadergraph", dryRun: true, operations: [{ op: "set_slot", node: edit.created.scale, slot: 1, value: 99 }] } },
    { tool: "manage_vfx_graph", params: { action: "edit_graph", asset: root + "/Particles.vfx", dryRun: true, operations: [{ op: "set_slot", node: vedit.created.rate, slot: "0", value: 99 }] } },
  ] });
  assert(!(await animation("get_controller")).parameters.some((p: any) => p.name === "PreviewOnly" || p.name === "Unrollbackable"));

  await call("manage_rendering", { action: "create_urp_asset", assetPath: root + "/Pipeline.asset", activate: true });
  const cube = await call("manage_gameobject", { action: "create", name: "AuthoringValidationCube" + root.split("/").at(-1), primitiveType: "Cube" });
  await call("manage_gameobject", { action: "set_properties", target: cube.instanceId ?? cube.object.instanceId, componentType: "Transform", properties: { "m_LocalPosition": [-2, 1, 0] } });
  await animation("assign_controller", { target: cube.object ?? { instanceId: cube.instanceId } });
  await shader("create_material", { path: root + "/Procedural.mat", assignTo: cube.object ?? { instanceId: cube.instanceId } });
  const effect = await vfx("instantiate", { name: "AuthoringValidationVFX" + root.split("/").at(-1), position: [2, 0, 0] });
  await call("reflect", { action: "get_member", typeName: "AnimationUtility", memberName: "GetEditorCurve" });
  await call("reflect", { action: "get_member", typeName: "AnimationClip", memberName: "SampleAnimation" });
  const behavior = await call("run_command", { code: `
    var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>("${root}/Move.anim");
    var curve = AnimationUtility.GetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalPosition.x"));
    var probe = new GameObject("Animation curve probe");
    try { clip.SampleAnimation(probe, 0.5f); return new Dictionary<string,object> { { "curveMidpoint", curve.Evaluate(0.5f) }, { "sampledX", probe.transform.localPosition.x } }; }
    finally { UnityEngine.Object.DestroyImmediate(probe); }
  ` });
  assert(Math.abs(behavior.result.curveMidpoint - 1.5) < 0.001); assert(Math.abs(behavior.result.sampledX - 1.5) < 0.001);
  await call("run_command", { code: `
    var camera = Camera.main;
    if (camera == null) { var go = new GameObject("Validation Camera"); go.tag = "MainCamera"; camera = go.AddComponent<Camera>(); }
    camera.transform.position = new Vector3(0, 2, -9); camera.transform.LookAt(new Vector3(0, 1, 0));
    camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = new Color(0.025f, 0.035f, 0.055f); camera.fieldOfView = 45;
    return new { camera = camera.name };
  ` });
  const authoringConsole = await call("read_console", { filter: "error", afterIndex: consoleBefore.lastIndex, session: consoleBefore.session, count: 50 });
  assert.equal(authoringConsole.count, 0); assert.equal(authoringConsole.groundTruth.compilationFailed, false);
  const effectInfo = await validateVfxRender(call, { name: "AuthoringValidationVFX" + root.split("/").at(-1) },
    fileURLToPath(new URL("../artifacts/authoring-live.png", import.meta.url)));
  assert.equal(effectInfo.pipeline, "URP"); assert.equal(effectInfo.particleSystems[0].capacity, 256);
  await call("manage_scene", { action: "save", scenePath: root + "/Validation.unity" });
  const consoleAfter = await call("read_console", { filter: "error", afterIndex: consoleBefore.lastIndex, session: consoleBefore.session, count: 50 });
  assert.equal(consoleAfter.groundTruth.compilationFailed, false);
  assert.equal(consoleAfter.count, 0, "The live scenario must produce no new console errors.");
  console.log(`PASS: ${passed} live MCP calls. Assets: ${root}`);
} finally {
  await mkdir(new URL("../artifacts/", import.meta.url), { recursive: true });
  await writeFile(new URL("../artifacts/authoring-live-results.json", import.meta.url), JSON.stringify({ root, passed, evidence }, null, 2));
  await client.close();
}
