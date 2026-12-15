import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import {
	buildCandidateUrls,
	docsBaseUrl,
	extractReadableText,
	removeDivsByClass,
	normalizeDocsVersion,
	readProjectVersion,
	resolveDocsVersion,
} from "./unity-docs.js";

test("normalizeDocsVersion reduces full editor versions to major.minor", () => {
	assert.equal(normalizeDocsVersion("6000.4.1f1"), "6000.4");
	assert.equal(normalizeDocsVersion("2021.3.45f1"), "2021.3");
	assert.equal(normalizeDocsVersion("2021.3"), "2021.3");
});

test("normalizeDocsVersion returns null for current/empty/garbage", () => {
	assert.equal(normalizeDocsVersion("current"), null);
	assert.equal(normalizeDocsVersion("Current"), null);
	assert.equal(normalizeDocsVersion(""), null);
	assert.equal(normalizeDocsVersion(undefined), null);
	assert.equal(normalizeDocsVersion(null), null);
	assert.equal(normalizeDocsVersion("not-a-version"), null);
});

test("docsBaseUrl builds versioned and current URLs", () => {
	assert.equal(
		docsBaseUrl("6000.4"),
		"https://docs.unity3d.com/6000.4/Documentation/ScriptReference/",
	);
	assert.equal(docsBaseUrl(null), "https://docs.unity3d.com/ScriptReference/");
});

test("buildCandidateUrls: plain class name yields a single URL", () => {
	assert.deepEqual(
		buildCandidateUrls("Rigidbody", "https://docs.unity3d.com/ScriptReference/"),
		["https://docs.unity3d.com/ScriptReference/Rigidbody.html"],
	);
});

test("buildCandidateUrls: Class.member yields dot form then dash form", () => {
	assert.deepEqual(
		buildCandidateUrls("Rigidbody.AddForce", "https://docs.unity3d.com/ScriptReference/"),
		[
			"https://docs.unity3d.com/ScriptReference/Rigidbody.AddForce.html",
			"https://docs.unity3d.com/ScriptReference/Rigidbody-AddForce.html",
		],
	);
});

test("buildCandidateUrls: only the last dot becomes the dash", () => {
	assert.deepEqual(
		buildCandidateUrls("AI.NavMeshAgent.SetDestination", "base/"),
		[
			"base/AI.NavMeshAgent.SetDestination.html",
			"base/AI.NavMeshAgent-SetDestination.html",
		],
	);
});

test("extractReadableText strips nav/script/style and keeps section content", () => {
	const html = [
		"<html><head><style>.x{color:red}</style><script>var x=1;</script></head>",
		"<body><nav><a href='#'>Manual</a></nav>",
		'<div class="section">',
		"<h1>Rigidbody</h1>",
		"<p>class in UnityEngine</p>",
		"<p>Control of an object&#39;s position through physics &amp; simulation.</p>",
		"<pre>rb.AddForce(Vector3.up * 10f);</pre>",
		"</div>",
		'<div class="footer">Copyright &copy; Unity</div>',
		"</body></html>",
	].join("\n");

	const text = extractReadableText(html);
	assert.match(text, /Rigidbody/);
	assert.match(text, /class in UnityEngine/);
	assert.match(text, /Control of an object's position through physics & simulation\./);
	assert.match(text, /rb\.AddForce\(Vector3\.up \* 10f\);/);
	assert.doesNotMatch(text, /var x=1/);
	assert.doesNotMatch(text, /color:red/);
	assert.doesNotMatch(text, /Manual/);
	assert.doesNotMatch(text, /Copyright/);
});

// Regression: the page's feedback widget and "Suggest a change" form
// leaked into every result. Structure captured from
// docs.unity3d.com/ScriptReference/Rigidbody.AddForce.html.
test("extractReadableText drops the feedback / suggest-a-change chrome", () => {
	const html = `<div class="section">
  <div class="mb20 clear" id="">
    <h1 class="heading inherit"><a href="Rigidbody.html">Rigidbody</a>.AddForce</h1>
    <div class="clear"></div>
    <div class="scrollToFeedback"><a id="scrollToFeedback" role="button" tabindex="0">Leave feedback</a></div>
    <div class="clear"></div>
    <div class="suggest">
      <a class="blue-btn sbtn">Suggest a change</a>
      <div class="suggest-wrap rel hide">
        <div class="loading hide"><div></div><div></div><div></div></div>
        <div class="suggest-success hide"><h2>Success!</h2><p>Thank you for helping us improve the quality of Unity Documentation.</p><a class="gray-btn sbtn close">Close</a></div>
        <div class="suggest-failed hide"><h2>Submission failed</h2><p>For some reason your suggested change could not be submitted.</p><a class="gray-btn sbtn close">Close</a></div>
        <div class="suggest-form clear">
          <label for="suggest_name">Your name</label><input id="suggest_name" type="text"></input>
          <label for="suggest_email">Your email</label><input id="suggest_email" type="email"></input>
          <label for="suggest_body" class="clear">Suggestion<span class="r">*</span></label><textarea id="suggest_body" class="req"></textarea>
          <button id="suggest_submit" class="blue-btn mr10">Submit suggestion</button>
          <p class="mb0"><a class="cancel left lh42 cn">Cancel</a></p>
        </div>
      </div>
    </div>
    <a aria-label="go to usermanual page" href='../Manual/class-Rigidbody.html' class='switch-link gray-btn sbtn left show'>Switch to Manual</a>
    <div class="clear"></div>
  </div>
  <div class="subsection"><div class="signature"><h2>Declaration</h2>public void AddForce(Vector3 force);</div></div>
  <div class="subsection"><h2>Description</h2><p>Adds a force to the Rigidbody.</p></div>
</div>
<div class="footer-wrapper"><div class="footer clear">Copyright</div></div>`;
	const text = extractReadableText(html);
	assert.equal(text, "Rigidbody.AddForce\n\nDeclaration\npublic void AddForce(Vector3 force);\n\nDescription\nAdds a force to the Rigidbody.");
	for (const chrome of ["Leave feedback", "Suggest a change", "Thank you for helping", "Submission failed", "Your email", "Submit suggestion", "Switch to Manual", "Cancel"]) {
		assert.ok(!text.includes(chrome), chrome);
	}
});

test("removeDivsByClass removes nested divs whole and leaves similar class names alone", () => {
	const html = '<div class="keep">a</div><div class="x suggest y"><div><div>b</div></div>c</div><div class="suggestion">d</div>';
	assert.equal(removeDivsByClass(html, "suggest"), '<div class="keep">a</div><div class="suggestion">d</div>');
});

test("extractReadableText falls back to body and collapses whitespace", () => {
	const html = "<html><body><p>Hello   \t world</p>\n\n\n\n<p>Second&nbsp;line</p></body></html>";
	assert.equal(extractReadableText(html), "Hello world\n\nSecond line");
});

test("extractReadableText decodes numeric entities", () => {
	assert.equal(extractReadableText("<body>&#65;&#x42;&lt;T&gt;</body>"), "AB<T>");
});

test("readProjectVersion reads m_EditorVersion from ProjectVersion.txt", () => {
	const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-docs-test-"));
	try {
		const settingsDir = path.join(tempDir, "ProjectSettings");
		fs.mkdirSync(settingsDir, { recursive: true });
		fs.writeFileSync(
			path.join(settingsDir, "ProjectVersion.txt"),
			"m_EditorVersion: 2021.3.45f1\nm_EditorVersionWithRevision: 2021.3.45f1 (0da89fac8e79)\n",
		);
		assert.equal(readProjectVersion(tempDir), "2021.3.45f1");
		assert.equal(readProjectVersion(path.join(tempDir, "missing")), null);
	} finally {
		fs.rmSync(tempDir, { recursive: true, force: true });
	}
});

test("resolveDocsVersion prefers explicit, then bridge, then project, then null", () => {
	const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-docs-test-"));
	try {
		const settingsDir = path.join(tempDir, "ProjectSettings");
		fs.mkdirSync(settingsDir, { recursive: true });
		fs.writeFileSync(path.join(settingsDir, "ProjectVersion.txt"), "m_EditorVersion: 2022.3.10f1\n");

		assert.equal(resolveDocsVersion("2021.3", "6000.4.1f1", tempDir), "2021.3");
		assert.equal(resolveDocsVersion(undefined, "6000.4.1f1", tempDir), "6000.4");
		assert.equal(resolveDocsVersion(undefined, null, tempDir), "2022.3");
		assert.equal(resolveDocsVersion(undefined, null, undefined), null);
		assert.equal(resolveDocsVersion("current", "6000.4.1f1", tempDir), null);
	} finally {
		fs.rmSync(tempDir, { recursive: true, force: true });
	}
});
