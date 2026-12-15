import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as path from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../unity-plugin");

test("runtime availability follows managed diagnostics while public Start checks the native build kind first", () => {
    const assembly = JSON.parse(fs.readFileSync(path.join(root, "Runtime/UnityMCP.Runtime.asmdef"), "utf8"));
    assert.deepEqual(assembly.defineConstraints, ["UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS"]);
    const source = fs.readFileSync(path.join(root, "Runtime/PlayerBridge.cs"), "utf8");
    const start = source.slice(source.indexOf("public static void Start()"), source.indexOf("public static void Stop()"));
    const admission = start.indexOf("if (!IsRuntimeAllowed(Application.isEditor, Debug.isDebugBuild)) return;");
    assert.ok(admission >= 0);
    assert.ok(admission < start.indexOf("_sessionToken ="), "native release must not allocate a token");
    assert.ok(admission < start.indexOf("DiscoverCommands();"), "native release must not discover privileged commands");
    assert.ok(admission < start.indexOf("new TcpListener("), "native release must not bind a listener");
    assert.doesNotMatch(source, /^#if.*DEVELOPMENT_BUILD/m);
});
