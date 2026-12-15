import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { toolMetadataSignature } from "./tool-signature.js";

test("tool metadata signature ignores tool and recursive object key order", () => {
	const first = [
		{ name: "beta", inputSchema: { properties: { value: { type: "string", title: "Value" } }, type: "object" } },
		{ name: "alpha", description: "A", inputSchema: { type: "object" } },
	];
	const reordered = [
		{ inputSchema: { type: "object" }, description: "A", name: "alpha" },
		{ inputSchema: { type: "object", properties: { value: { title: "Value", type: "string" } } }, name: "beta" },
	];

	assert.equal(toolMetadataSignature(first), toolMetadataSignature(reordered));
});

test("tool metadata signature changes for non-name metadata", () => {
	const before = [{ name: "alpha", description: "Before", inputSchema: { type: "object" } }];
	const after = [{ name: "alpha", description: "After", inputSchema: { type: "object" } }];
	assert.notEqual(toolMetadataSignature(before), toolMetadataSignature(after));
});