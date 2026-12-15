// Requires an OPEN disposable Unity project with Timeline, URP, Shader Graph and
// VFX Graph. Every asset mutation goes through the actual stdio MCP server.
import assert from "node:assert/strict";
import { mkdir, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { validateVfxRender } from "./live-vfx-render.js";
import { decodeToolText } from "../src/host-tool-response.js";

assert(process.env.UNITY_PROJECT_PATH, "Set UNITY_PROJECT_PATH to an open disposable project.");
const client = new Client({ name: "advanced-authoring-validation", version: "1.0.0" });
const transport = new StdioClientTransport({ command: process.execPath, args: [fileURLToPath(new URL("../bin/launch.cjs", import.meta.url))],
  env: Object.fromEntries(Object.entries(process.env).filter((e): e is [string, string] => e[1] !== undefined)), stderr: "inherit" });
const evidence: Array<{ tool: string; params: Record<string, unknown>; result: any }> = [];
async function call(tool: string, params: Record<string, unknown>, rejected = false): Promise<any> {
  const response = await client.callTool({ name: "unity_call", arguments: { tool, params } }, undefined, { timeout: 600_000 });
  const content = (response.content as Array<{ type: string; text?: string }>).find(c => c.type === "text")?.text;
  const result: any = content ? decodeToolText(content, response.isError === true) : response;
  evidence.push({ tool, params, result });
  assert.notEqual(result?.code, "HOST_APPROVAL_REVIEW_FAILED", result?.error);
  assert(rejected ? response.isError || result.error : !response.isError && !result.error, `${tool}: ${JSON.stringify(result)}`);
  console.log(`${evidence.length}. ${tool} ${params.action ?? ""} ${rejected ? "rejected as expected" : "passed"}`); return result;
}
const root = `Assets/AdvancedAuthoringValidation/${Date.now()}`;
try {
  await client.connect(transport);
  const response = await client.callTool({ name: "unity_get_status", arguments: {} });
  const state: any = decodeToolText((response.content as any[]).find(c => c.type === "text").text, response.isError === true);
  assert(!response.isError, state.error);
  assert.equal(state.editorState, "ready"); assert.equal(state.compilationFailed, false);
  await call("manage_scene", { action: "create", scenePath: `${root}/Validation.unity`, confirm: true });
  const consoleBefore = await call("read_console", { count: 1 });
  const anim = (action: string, params = {}, rejected = false) => call("manage_animation", { action, assetPath: `${root}/Move.anim`, ...params }, rejected);
  await anim("create_clip");
  await anim("set_curve", { propertyName: "m_LocalPosition.x", keys: [{ time: 0, value: 0 }, { time: 1, value: 2 }] });
  await anim("add_event", { event: { time: 0.75, functionName: "Footstep", intParameter: 7, floatParameter: 0.5, stringParameter: "stone" } });
  let clip = await anim("get_clip_info"); assert.equal(clip.events[0].intParameter, 7); assert.equal(clip.events[0].floatParameter, 0.5);
  await anim("add_event", { event: { time: 2, functionName: "OutOfRange" } }, true);
  await anim("add_event", { event: { time: 0.25, functionName: "Preview" }, dryRun: true });
  assert.deepEqual(await anim("get_clip_info"), clip);
  await anim("remove_event", { eventIndex: 0 }, true);
  await anim("remove_event", { eventIndex: 0, confirm: true });
  await anim("set_events", { events: [{ time: 0.5, functionName: "OnTick" }], confirm: true });
  assert.equal((await anim("get_clip_info")).events[0].functionName, "OnTick");
  await anim("set_events", { events: [], confirm: true }); // No receiver needed for Timeline evaluation.
  const controller = `${root}/Actor.controller`;
  await anim("create_controller", { assetPath: controller });
  await anim("add_layer", { assetPath: controller, layerName: "UpperBody" });
  await anim("update_layer", { assetPath: controller, layerIndex: 1, weight: 0.75, blendingMode: "Additive", iKPass: true });
  const layers = await anim("get_controller", { assetPath: controller });
  assert.equal(layers.layers[1].weight, 0.75); assert.equal(layers.layers[1].blendingMode, "Additive"); assert.equal(layers.layers[1].iKPass, true);
  await anim("update_layer", { assetPath: controller, layerIndex: 1, weight: 2 }, true);
  await anim("remove_layer", { assetPath: controller, layerIndex: 0, confirm: true }, true);
  await anim("remove_layer", { assetPath: controller, layerIndex: 1, dryRun: true });
  assert.deepEqual(await anim("get_controller", { assetPath: controller }), layers);
  await anim("remove_layer", { assetPath: controller, layerIndex: 1, confirm: true });

  const timeline = (action: string, params = {}, rejected = false) => call("manage_timeline", { action, assetPath: `${root}/Cutscene.playable`, ...params }, rejected);
  assert.equal((await timeline("status")).available, true);
  await timeline("create", { frameRate: 30 });
  await timeline("add_track", { trackName: "Cinematic", trackType: "Group" });
  await timeline("add_track", { trackName: "Actor", trackType: "Animation", parentTrack: "Cinematic" });
  await timeline("add_clip", { track: "Cinematic/Actor", clipAsset: `${root}/Move.anim`, start: 0, duration: 1 });
  await timeline("update_clip", { track: "Cinematic/Actor", clipIndex: 0, displayName: "Movement", timeScale: 1.5 });
  await timeline("update_track", { track: "Cinematic/Actor", locked: true });
  const before = await timeline("get"); assert.equal(before.frameRate, 30); assert.equal(before.tracks[1].clips[0].timeScale, 1.5); assert.equal(before.tracks[1].locked, true);
  await timeline("update_clip", { track: "Cinematic/Actor", clipIndex: 0, duration: -1 }, true);
  await timeline("add_track", { trackName: "Preview", trackType: "Activation", dryRun: true });
  assert.deepEqual(await timeline("get"), before);
  await timeline("add_track", { trackName: "Temporary", trackType: "Activation" });
  await timeline("add_clip", { track: "Temporary", start: 0, duration: 1 });
  await timeline("remove_clip", { track: "Temporary", clipIndex: 0 }, true);
  await timeline("remove_clip", { track: "Temporary", clipIndex: 0, confirm: true });
  await timeline("remove_track", { track: "Temporary", confirm: true });
  await call("manage_gameobject", { action: "create", name: "TimelineActor" });
  await anim("assign_controller", { assetPath: controller, target: "TimelineActor" });
  await timeline("assign", { target: "TimelineActor" });
  await timeline("bind", { target: "TimelineActor", track: "Cinematic/Actor", binding: "TimelineActor" });
  await timeline("evaluate", { target: "TimelineActor", time: 0.25 });
  await call("reflect", { action: "get_type", typeName: "UnityEngine.Transform", memberFilter: "localPosition" });
  const transform = await call("reflect", { action: "get_value", target: "TimelineActor", component: "Transform", path: "localPosition" });
  assert.equal(transform.errorCount, 0); assert(Math.abs(transform.values[0].value.x - 0.6328125) < 1e-5, "Timeline must actually sample the assigned animation on its bound Transform.");

  const shader = (action: string, params = {}, rejected = false) => call("manage_shader_graph", { action, asset: `${root}/Main.shadergraph`, ...params }, rejected);
  const sub = `${root}/Double.shadersubgraph`;
  await shader("create_subgraph", { path: sub, outputs: [{ type: "Vector1", name: "Result" }] });
  const initialSub = await shader("get_graph", { asset: sub }); const output = initialSub.nodes.find((n: any) => n.type.endsWith(".SubGraphOutputNode")); assert(output);
  await shader("edit_graph", { asset: sub, operations: [
    { op: "add_property", id: "gain", property: { name: "Gain", type: "float", reference: "_Gain", default: 0.25 } },
    { op: "add_node", id: "input", type: "PropertyNode", configuration: { property: "gain" } },
    { op: "add_node", id: "double", type: "CustomFunctionNode", configuration: { sourceType: "String", functionName: "DoubleValue", functionBody: "Out = In * 2;", slots: [
      { id: 0, name: "In", type: "Vector1", direction: "Input" }, { id: 1, name: "Out", type: "Vector1", direction: "Output" }] } },
    { op: "connect", from: { node: "input", slot: 0 }, to: { node: "double", slot: 0 } },
    { op: "connect", from: { node: "double", slot: 1 }, to: { node: output.id, slot: output.slots[0].id } },
  ] });
  const savedSub = await shader("get_graph", { asset: sub }); assert.equal(savedSub.edges.length, 2); assert.equal(savedSub.properties[0].reference, "_Gain");
  assert.equal(savedSub.nodes.find((n: any) => n.type.endsWith(".CustomFunctionNode")).configuration.functionBody, "Out = In * 2;");
  await shader("create", { path: `${root}/Main.shadergraph`, template: "unlit", pipeline: "urp" });
  const created = await shader("edit_graph", { operations: [
    { op: "add_property", id: "strength", property: { name: "Strength", reference: "_Strength", type: "float", default: 0.4 } },
    { op: "add_node", id: "strengthNode", type: "PropertyNode", configuration: { property: "strength" } },
    { op: "add_node", id: "subgraph", type: "SubGraphNode", configuration: { asset: sub } },
  ] });
  let graph = await shader("get_graph"); const subNode = graph.nodes.find((n: any) => n.id === created.created.subgraph);
  const baseColor = graph.nodes.find((n: any) => n.name.includes("Base Color") || n.name.includes("BaseColor")); assert(baseColor);
  await shader("edit_graph", { operations: [
    { op: "connect", from: { node: created.created.strengthNode, slot: 0 }, to: { node: subNode.id, slot: subNode.slots.find((s: any) => s.direction === "Input").id } },
    { op: "connect", from: { node: subNode.id, slot: subNode.slots.find((s: any) => s.direction === "Output").id }, to: { node: baseColor.id, slot: baseColor.slots[0].id } },
  ] });
  graph = await shader("get_graph"); assert.equal(graph.edges.length, 2); assert.equal(graph.nodes.find((n: any) => n.id === subNode.id).configuration.asset, sub);
  const shaderInfo = await shader("shader_info", { shader: `${root}/Main.shadergraph` }); assert(shaderInfo != null);
  await shader("edit_graph", { dryRun: true, operations: [{ op: "configure_node", node: created.created.strengthNode, configuration: { property: "_Strength" } }] });
  await shader("edit_graph", { operations: [{ op: "configure_node", node: created.created.strengthNode, configuration: { property: "Missing" } }] }, true);
  assert.deepEqual(await shader("get_graph"), graph);
  await call("reflect", { action: "get_member", typeName: "System.IO.File", memberName: "WriteAllText" });
  await call("run_command", { code: `
    System.IO.File.WriteAllText("${root}/DoubleValue.hlsl", "void DoubleValue_float(float In, out float Out) { Out = In * 2; }\\nvoid DoubleValue_half(half In, out half Out) { Out = In * 2; }");
    AssetDatabase.ImportAsset("${root}/DoubleValue.hlsl", ImportAssetOptions.ForceSynchronousImport);
    return new Dictionary<string,object> { { "created", "${root}/DoubleValue.hlsl" } };
  ` });
  const functionNode = savedSub.nodes.find((n: any) => n.type.endsWith(".CustomFunctionNode"));
  await shader("edit_graph", { asset: sub, operations: [{ op: "configure_node", node: functionNode.id, configuration: { sourceType: "File", functionSource: `${root}/DoubleValue.hlsl` } }] });
  const fileSub = await shader("get_graph", { asset: sub }); assert.equal(fileSub.nodes.find((n: any) => n.id === functionNode.id).configuration.sourceType, "File");
  // Reimport and validate the parent that compiles the subgraph's generated HLSL.
  await shader("edit_graph", { operations: [{ op: "configure_node", node: subNode.id, configuration: { asset: sub } }] });
  await shader("edit_graph", { asset: sub, operations: [{ op: "add_node", id: "recursive", type: "SubGraphNode", configuration: { asset: sub } }] }, true);
  assert.deepEqual(await shader("get_graph", { asset: sub }), fileSub);

  const vfx = (action: string, params = {}, rejected = false) => call("manage_vfx_graph", { action, asset: `${root}/Curves.vfx`, ...params }, rejected);
  await vfx("create_asset", { path: `${root}/Curves.vfx`, template: "Simple_Loop" });
  const vedit = await vfx("edit_graph", { operations: [
    { op: "add_node", id: "curve", type: "SampleCurve" }, { op: "add_node", id: "gradient", type: "SampleGradient" },
    { op: "set_slot", node: "curve", slot: "0", value: { keys: [[0, 0], [1, 10]], tangents: "linear" } },
    { op: "set_slot", node: "gradient", slot: "0", value: { stops: [[0, "#FF0000"], [1, "#0000FF"]], mode: "Blend" } },
    { op: "add_parameter", id: "rate", name: "SpawnRate", type: "float", value: 42 },
    { op: "add_parameter", id: "tint", name: "TintRamp", type: "Gradient", value: { stops: [[0, "#FF0000"], [1, "#0000FF"]] } },
  ] });
  let vgraph = await vfx("get_graph"); const curveNode = vgraph.nodes.find((n: any) => n.id === vedit.created.curve);
  assert.equal(curveNode.inputs[0].value.keys[1][1], 10);
  const gradientNode = vgraph.nodes.find((n: any) => n.id === vedit.created.gradient); assert.equal(gradientNode.inputs[0].value.colorKeys.length, 2);
  const rate = vgraph.nodes.find((n: any) => n.parameter?.name === "SpawnRate"); assert.equal(rate.parameter.value, 42);
  await vfx("edit_graph", { operations: [{ op: "set_parameter", node: rate.id, value: 20 }] });
  vgraph = await vfx("get_graph"); assert.equal(vgraph.nodes.find((n: any) => n.parameter?.name === "SpawnRate").parameter.value, 20);
  await vfx("edit_graph", { dryRun: true, expectedSha256: vgraph.sha256, operations: [{ op: "set_slot", node: curveNode.id, slot: "0", value: "bell" }] });
  await vfx("edit_graph", { operations: [{ op: "set_slot", node: gradientNode.id, slot: "0", value: { stops: [] } }] }, true);
  assert.deepEqual(await vfx("get_graph"), vgraph);
  const spawner = vgraph.nodes.find((n: any) => n.type.endsWith(".VFXBasicSpawner")); assert(spawner);
  await vfx("edit_graph", { operations: [{ op: "add_node", id: "constantRate", type: "VFXSpawnerConstantRate", parent: spawner.id },
    { op: "connect", from: { node: rate.id, slot: "0" }, to: { node: "constantRate", slot: "0" } }] });
  const exposed = await vfx("list_exposed"); assert.equal(exposed.exposed.find((p: any) => p.name === "SpawnRate").value, 20); assert(exposed.exposed.find((p: any) => p.name === "TintRamp"));
  vgraph = await vfx("get_graph");
  const colorBlock = vgraph.nodes.find((n: any) => n.inputs.some((s: any) => s.type === "Gradient") && n.settings.some((s: any) => s.name === "attribute" && s.value === "color")); assert(colorBlock);
  const tint = vgraph.nodes.find((n: any) => n.parameter?.name === "TintRamp");
  const originalRate = vgraph.nodes.find((n: any) => n.id.startsWith(spawner.id + "/") && n.type.endsWith(".VFXSpawnerConstantRate"));
  await vfx("edit_graph", { operations: [
    { op: "set_slot", node: curveNode.id, slot: "1", value: 0.5 },
    { op: "connect", from: { node: curveNode.id, slot: "0" }, to: { node: originalRate.id, slot: "0" } },
    { op: "connect", from: { node: tint.id, slot: "0" }, to: { node: colorBlock.id, slot: "0" } },
  ] });
  assert.equal((await vfx("get_graph")).links.length, 3);
  await call("manage_rendering", { action: "create_urp_asset", assetPath: `${root}/Pipeline.asset`, activate: true });
  const cube = await call("manage_gameobject", { action: "create", name: "AdvancedShaderCube", primitiveType: "Cube" });
  await call("manage_gameobject", { action: "set_properties", target: cube.object ?? cube.instanceId, componentType: "Transform", properties: { m_LocalPosition: [-2, 1, 0] } });
  await shader("create_material", { path: `${root}/Main.mat`, assignTo: cube.object ?? cube.instanceId });
  const effect = await vfx("instantiate", { name: "AdvancedVFX", position: [2, 0, 0] });
  await vfx("set_exposed", { target: effect.object ?? effect.instanceId, properties: { SpawnRate: 24, TintRamp: { stops: [[0, "#FF00FF"], [1, "#00FFFF"]] } } });
  await call("reflect", { action: "get_type", typeName: "UnityEngine.Camera", memberFilter: "backgroundColor" });
  await call("reflect", { action: "get_type", typeName: "UnityEngine.Transform", memberFilter: "LookAt" });
  await call("run_command", { code: `
    var camera = Camera.main;
    if (camera == null) { var cameraGo = new GameObject("Advanced Validation Camera"); cameraGo.tag = "MainCamera"; camera = cameraGo.AddComponent<Camera>(); }
    camera.transform.position = new Vector3(0, 2, -9); camera.transform.LookAt(new Vector3(0, 1, 0));
    camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = new Color(0.025f, 0.035f, 0.055f); camera.fieldOfView = 45;
    return new Dictionary<string,object> { { "camera", camera.name } };
  ` });
  // Clear on Play can reset the console cursor. Verify authoring errors before
  // entering play mode as well as the runtime errors after returning to edit.
  const authoringConsole = await call("read_console", { filter: "error", afterIndex: consoleBefore.lastIndex, session: consoleBefore.session, count: 50 });
  assert.equal(authoringConsole.count, 0); assert.equal(authoringConsole.groundTruth.compilationFailed, false);
  await validateVfxRender(call, { name: "AdvancedVFX" }, fileURLToPath(new URL("../artifacts/advanced-authoring-live.png", import.meta.url)));
  await call("batch", { transactional: true, operations: [{ tool: "manage_timeline", params: { action: "add_track", assetPath: `${root}/Cutscene.playable`, trackName: "UnsafeBatch", trackType: "Activation" } }] }, true);
  const batch = await call("batch", { transactional: false, operations: [{ tool: "manage_timeline", params: { action: "add_track", assetPath: `${root}/Cutscene.playable`, trackName: "NonTransactional", trackType: "Activation" } }] });
  assert.equal(batch.applied, 1); assert((await timeline("get")).tracks.some((t: any) => t.path === "NonTransactional"));
  await call("manage_scene", { action: "save" });
  const consoleAfter = await call("read_console", { filter: "error", afterIndex: consoleBefore.lastIndex, session: consoleBefore.session, count: 50 });
  assert.equal(consoleAfter.count, 0); assert.equal(consoleAfter.groundTruth.compilationFailed, false);
  console.log(`Advanced authoring validated: ${evidence.length} actual MCP calls. Root: ${root}`);
} finally {
  const dir = fileURLToPath(new URL("../artifacts/", import.meta.url)); await mkdir(dir, { recursive: true });
  await writeFile(`${dir}/advanced-authoring-live-results.json`, JSON.stringify({ root, calls: evidence.length, evidence }, null, 2)); await client.close();
}
