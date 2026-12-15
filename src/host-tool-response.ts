/** Decode an MCP caller's text response. Preserve the host's original non-JSON error. */
export function decodeToolText(text: string, isError: boolean): unknown {
	if (isError && text.startsWith("Automatic approval review failed:")) {
		const notice = text.slice(0, 4096);
		return {
			code: "HOST_APPROVAL_REVIEW_FAILED",
			error: text,
			reportedExecution: notice.includes("\nThe action was not executed because automatic approval review could not be completed.")
				? "not_executed" : "unknown",
		};
	}
	try { return JSON.parse(text); }
	catch { return { error: text }; }
}
