import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import {
	canonicalUnityToolName,
	isUnityToolDisabled,
	parseDisabledUnityTools,
	withBatchDenylist,
} from "./disabled-tools.js";

test("canonicalizes bare and prefixed Unity tool names", () => {
	assert.equal(canonicalUnityToolName("run_command"), "unity_run_command");
	assert.equal(canonicalUnityToolName(" unity_run_command "), "unity_run_command");
});

test("the model revision wrapper inherits the migration restriction in calls and batches", () => {
	for (const name of ["asset_migrate", "unity_asset_migrate"]) {
		const disabled = parseDisabledUnityTools(name);
		assert.ok(isUnityToolDisabled("model_revision", disabled));
		assert.deepEqual(withBatchDenylist("batch", {}, disabled).disabledTools, ["unity_asset_migrate", "unity_model_revision"]);
	}
	assert.equal(isUnityToolDisabled("asset_migrate", parseDisabledUnityTools("model_revision")), false);
});

test("parses a comma-separated denylist and ignores empty duplicate entries", () => {
	const disabled = parseDisabledUnityTools(
		" run_command,unity_capture_multi_angle, ,run_command, unity_call ",
	);

	assert.deepEqual(
		[...disabled],
		["unity_run_command", "unity_capture_multi_angle", "unity_call"],
	);
});

test("treats missing and blank denylists as empty", () => {
	assert.equal(parseDisabledUnityTools(undefined).size, 0);
	assert.equal(parseDisabledUnityTools(" , ").size, 0);
});

test("checks bare and prefixed names against canonical disabled names", () => {
	const disabled = parseDisabledUnityTools("unity_run_command");

	assert.equal(isUnityToolDisabled("run_command", disabled), true);
	assert.equal(isUnityToolDisabled("unity_run_command", disabled), true);
	assert.equal(isUnityToolDisabled("camera_capture", disabled), false);
});

test("withBatchDenylist forwards the server denylist to batch calls only", () => {
	const disabled = parseDisabledUnityTools("run_command, unity_manage_asset");
	assert.deepEqual(withBatchDenylist("batch", { ops: [] }, disabled).disabledTools, ["unity_run_command", "unity_manage_asset"]);
	assert.deepEqual(withBatchDenylist("batch", { disabledTools: ["x"] }, disabled).disabledTools, ["x", "unity_run_command", "unity_manage_asset"]);
	const args = { action: "find" };
	assert.equal(withBatchDenylist("manage_asset", args, disabled), args, "non-batch calls are untouched");
	assert.equal(withBatchDenylist("batch", args, new Set()), args, "no denylist, no param");
});
