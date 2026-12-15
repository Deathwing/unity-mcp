import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { decodeToolText } from "./host-tool-response.js";

test("pre-execution approval failures retain the host's text and its stated outcome", () => {
	const message = 'Automatic approval review failed: {"detail":"Bad Request"}\nThe action was not executed because automatic approval review could not be completed.';
	assert.deepEqual(decodeToolText(message, true), {
		code: "HOST_APPROVAL_REVIEW_FAILED", error: message, reportedExecution: "not_executed",
	});
	const incomplete = message.split("\n")[0];
	assert.deepEqual(decodeToolText(incomplete, true), {
		code: "HOST_APPROVAL_REVIEW_FAILED", error: incomplete, reportedExecution: "unknown",
	});
	assert.deepEqual(decodeToolText(message, false), { error: message });
	assert.deepEqual(decodeToolText('{"code":"INTERRUPTED","resultKnown":false}', true), {
		code: "INTERRUPTED", resultKnown: false,
	});
});
