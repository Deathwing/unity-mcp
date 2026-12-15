// AuthoringRegressionTests — authoring behaviour that does not depend on an
// optional package: every tool call gets its own undo group and a failed call
// reverts only its own changes (ToolRegistry.Execute); non-finite numbers stay
// valid JSON (stepped curves); manage_script honours dryRun and the overwrite
// gate; apply_text_edits validates every edit before it writes; manage_scene
// create/save stays inside the project and reports a failed write; write paths
// cannot escape (scene save, UI files, shader graphs); material and texture
// creation resolve paths and colors; vectors are accepted as arrays;
// SerializedEdit checks integer widths and [Flags] enums; ScriptableObject
// creation checks the script file; project settings coerce values through
// SerializedEdit; reflection-probe files never collide; a bake reports its outcome.
// Assets land under Assets/__UnityMcpTestsFix (deleted in TearDown).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;
using UnityEngine.SceneManagement;

using static UnityMCP.Tests.PrefabAuthoringTests;

using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    /// <summary>A ScriptableObject whose file name does not match its class name (no MonoScript).</summary>
    public class UnityMcpMismatchedNameData : ScriptableObject
    {
        public int value;
    }

    public class AuthoringRegressionTests
    {
        private const string FixRoot = "Assets/__UnityMcpTestsFix";
        private const string P = "__McpFix";
        private readonly List<Object> _cleanup = new List<Object>();
        private readonly List<string> _files = new List<string>();
        private string _previousRoot;

        [SetUp]
        public void SetUp()
        {
            if (!AssetDatabase.IsValidFolder(FixRoot)) AssetDatabase.CreateFolder("Assets", "__UnityMcpTestsFix");
            _previousRoot = ProjectPathResolver.AuthoringRoot;
        }

        [TearDown]
        public void TearDown()
        {
            ProjectPathResolver.TrySetAuthoringRoot(_previousRoot, out _);
            foreach (var o in _cleanup) if (o != null) Object.DestroyImmediate(o);
            _cleanup.Clear();
            foreach (var f in _files) try { if (File.Exists(f)) File.Delete(f); } catch { }
            _files.Clear();
            AssetDatabase.DeleteAsset(FixRoot);
        }

        private T Track<T>(T o) where T : Object
        {
            _cleanup.Add(o);
            return o;
        }

        private static void FreshScene() => EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        private static string Full(string projectPath) => Path.GetFullPath(projectPath);

        // ── one undo group per call / central revert ──────────────────

        [Test]
        public void Execute_OpensItsOwnUndoGroup_SoCallsNeverMergeIntoOneCtrlZ()
        {
            FreshScene();
            ProjectPathResolver.TrySetAuthoringRoot(FixRoot, out _);
            AssertOk(Exec("manage_material", ("action", "create"), ("assetPath", "M1")));
            var mat = AssetDatabase.LoadAssetAtPath<Material>(FixRoot + "/M1.mat");
            Assert.IsNotNull(mat);

            // "Previous call": a cube created and registered in the current group.
            var cube = Track(GameObject.CreatePrimitive(PrimitiveType.Cube));
            cube.name = P + "Cube";
            Undo.RegisterCreatedObjectUndo(cube, "test create cube");
            var original = cube.GetComponent<Renderer>().sharedMaterial;

            // manage_material assign has no AuthoringUndoScope of its own.
            AssertOk(Exec("manage_material", ("action", "assign"), ("target", "/" + cube.name), ("materialAssetPath", FixRoot + "/M1.mat")));
            Assert.AreEqual(mat, cube.GetComponent<Renderer>().sharedMaterial);
            Assert.AreEqual("MCP manage_material assign", Undo.GetCurrentGroupName());

            Undo.PerformUndo();
            Assert.IsTrue(cube != null, "Ctrl+Z reverts only the assign — the cube from the previous step survives");
            Assert.AreEqual(original, cube.GetComponent<Renderer>().sharedMaterial);
        }

        [Test]
        public void Execute_FailedCall_RevertsItsOwnChanges_AndOnlyThose()
        {
            FreshScene();
            var keep = Track(new GameObject(P + "Keep"));
            Undo.RegisterCreatedObjectUndo(keep, "test create keep");
            var cube = Track(GameObject.CreatePrimitive(PrimitiveType.Cube));
            cube.name = P + "Moved";
            Undo.RegisterCreatedObjectUndo(cube, "test create cube");

            // A transform set whose second vector is malformed: nothing may be left half-applied.
            var r = Exec("manage_transform", ("action", "set"), ("target", "/" + cube.name), ("position", L(1.0, 2.0, 3.0)), ("scale", "huge"));
            AssertError(r, ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(Vector3.zero, cube.transform.position, "validated before mutating");
            Assert.IsTrue(keep != null && cube != null, "earlier undo groups are not touched by the revert");

            // Directly: a group opened for a call reverts what was registered in it.
            var group = ToolRegistry.BeginCallUndoGroup("manage_gameobject", new MCPToolAttribute("manage_gameobject"), new Dictionary<string, object> { { "action", "create" } }, out var fingerprint);
            Assert.GreaterOrEqual(group, 0);
            var temp = new GameObject(P + "Temp");
            Undo.RegisterCreatedObjectUndo(temp, "temp");
            ToolRegistry.RevertCall(group, fingerprint);
            Assert.IsTrue(temp == null, "reverted");
            Assert.IsTrue(keep != null, "the previous group survives");
            Assert.AreEqual(-1, ToolRegistry.BeginCallUndoGroup("manage_undo", new MCPToolAttribute("manage_undo"), null, out _), "manage_undo manages the stack itself");
            Assert.AreEqual(-1, ToolRegistry.BeginCallUndoGroup("reflect", new MCPToolAttribute("reflect") { ReadOnly = true }, null, out _), "read-only tools open no group");
        }

        [Test]
        public void Execute_CallsThatRecordNothing_LeaveUndoAndRedoAlone()
        {
            FreshScene();
            var go = new GameObject(P + "Redo");
            Undo.RegisterCreatedObjectUndo(go, "test create redo");
            Undo.IncrementCurrentGroup();
            Undo.PerformUndo();
            Assert.IsNull(GameObject.Find(P + "Redo"));

            // A mutating tool doing a read, and a failed call that changed nothing.
            AssertOk(Exec("manage_scene", ("action", "get_hierarchy")));
            AssertError(Exec("manage_material", ("action", "get_info"), ("assetPath", FixRoot + "/Nope.mat")), ToolErrorCodes.ToolError);

            Undo.PerformRedo();
            var back = GameObject.Find(P + "Redo");
            Assert.IsNotNull(back, "the redo stack survived calls that recorded nothing");
            Track(back);
        }

        // ── non-finite numbers ────────────────────────────────────────

        [Test]
        public void MiniJson_NonFiniteNumbers_AreStrings_AndSteppedCurvesRoundTrip()
        {
            Assert.AreEqual("[\"Infinity\",\"-Infinity\",\"NaN\",1.5]", MiniJSON.Serialize(new List<object> { double.PositiveInfinity, float.NegativeInfinity, double.NaN, 1.5 }));
            Assert.IsNotNull(MiniJSON.Deserialize(MiniJSON.Serialize(new Dictionary<string, object> { { "t", float.PositiveInfinity } })), "the line stays valid JSON");

            var stepped = new AnimationCurve(new Keyframe(0f, 0f), new Keyframe(1f, 1f), new Keyframe(2f, 0.5f));
            for (var i = 0; i < stepped.length; i++)
            {
                AnimationUtility.SetKeyLeftTangentMode(stepped, i, AnimationUtility.TangentMode.Constant);
                AnimationUtility.SetKeyRightTangentMode(stepped, i, AnimationUtility.TangentMode.Constant);
            }
            Assert.IsTrue(float.IsInfinity(stepped.keys[1].inTangent), "constant keys have infinite tangents");
            var json = MiniJSON.Serialize(CurveValues.CurveToJson(stepped));
            StringAssert.Contains("\"Infinity\"", json);
            StringAssert.DoesNotContain(",Infinity", json);

            Assert.IsTrue(CurveValues.TryParseCurve(MiniJSON.Deserialize(json), out var back, out var error), error);
            Assert.AreEqual(3, back.length);
            for (var i = 0; i < 3; i++)
            {
                Assert.AreEqual(stepped.keys[i].value, back.keys[i].value, 1e-4f);
                Assert.AreEqual(stepped.keys[i].outTangent, back.keys[i].outTangent, "infinite tangents survive the round trip");
            }
            Assert.AreEqual(1f, back.Evaluate(1.5f), 1e-4f, "still stepped");
            Assert.IsTrue(CurveValues.TryParseCurve(L(L(0.0, 0.0, 0.0, "-inf")), out _, out _));
            Assert.IsFalse(CurveValues.TryParseCurve(L(L("Infinity", 0.0)), out _, out _), "times/values must stay finite");
        }

        // ── manage_script dryRun / overwrite ──────────────────────────

        [Test]
        public void ManageScript_CreateUpdate_HonourDryRun_AndOverwriteGate()
        {
            var path = FixRoot + "/Scripts/Notes.txt";
            var dry = Exec("manage_script", ("action", "create"), ("path", path), ("content", "one"), ("dryRun", true));
            AssertOk(dry);
            Assert.AreEqual(true, dry["dryRun"]);
            Assert.IsFalse(File.Exists(path), "dryRun writes nothing");

            var csPath = FixRoot + "/Scripts/McpDryRunOnly.cs";
            var dryCs = ToolRegistry.Execute("manage_script", new Dictionary<string, object> { { "action", "create" }, { "path", csPath }, { "content", "public class McpDryRunOnly {}" }, { "dryRun", true } });
            Assert.IsInstanceOf<Dictionary<string, object>>(dryCs, "a dry run of a .cs create neither writes nor waits for a compile");
            Assert.IsFalse(File.Exists(csPath));

            AssertOk(Exec("manage_script", ("action", "create"), ("path", path), ("content", "one")));
            Assert.AreEqual("one", File.ReadAllText(path));

            var exists = Exec("manage_script", ("action", "create"), ("path", path), ("content", "two"));
            AssertError(exists, ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(true, exists["exists"]);
            AssertError(Exec("manage_script", ("action", "create"), ("path", path), ("content", "two"), ("overwrite", true)), ToolErrorCodes.ConfirmRequired);
            Assert.AreEqual("one", File.ReadAllText(path), "refusals change nothing");
            AssertOk(Exec("manage_script", ("action", "create"), ("path", path), ("content", "two"), ("overwrite", true), ("confirm", true)));
            Assert.AreEqual("two", File.ReadAllText(path));
            AssertOk(Exec("manage_script", ("action", "create"), ("path", path), ("content", "two")));

            var dryUpdate = Exec("manage_script", ("action", "update"), ("path", path), ("content", "three"), ("dryRun", true));
            AssertOk(dryUpdate);
            Assert.AreEqual(true, dryUpdate["dryRun"]);
            Assert.AreEqual("two", File.ReadAllText(path), "update dryRun writes nothing");
            AssertOk(Exec("manage_script", ("action", "update"), ("path", path), ("content", "three")));
            Assert.AreEqual("three", File.ReadAllText(path));
        }

        // ── apply_text_edits all-or-nothing ───────────────────────────

        [Test]
        public void ApplyTextEdits_InvalidEdits_RefuseAll_AndWriteNothing()
        {
            var path = FixRoot + "/Edit.txt";
            File.WriteAllText(path, "a\nb\nc");
            var before = File.ReadAllBytes(path);

            var outOfRange = Exec("apply_text_edits", ("path", path), ("edits", L(D(("startLine", 5L), ("endLine", 5L), ("newText", "x")))));
            AssertError(outOfRange, ToolErrorCodes.InvalidArgs);
            StringAssert.Contains("out of range", (string)outOfRange["error"]);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path), "no rewrite (no added newline)");

            var typo = Exec("apply_text_edits", ("path", path), ("edits", L(D(("start", 1L), ("end", 1L), ("text", "x")))));
            AssertError(typo, ToolErrorCodes.InvalidArgs);
            StringAssert.Contains("did you mean 'startLine'", (string)typo["error"]);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));

            var mixed = Exec("apply_text_edits", ("path", path), ("edits", L(D(("startLine", 1L), ("endLine", 1L), ("newText", "A")), D(("startLine", 9L), ("endLine", 9L), ("newText", "Z")))));
            AssertError(mixed, ToolErrorCodes.InvalidArgs);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path), "one bad edit refuses the whole call");

            var overlap = Exec("apply_text_edits", ("path", path), ("edits", L(D(("startLine", 1L), ("endLine", 2L), ("newText", "A")), D(("startLine", 2L), ("endLine", 3L), ("newText", "Z")))));
            AssertError(overlap, ToolErrorCodes.InvalidArgs);

            var ok = Exec("apply_text_edits", ("path", path), ("edits", L(D(("startLine", 2L), ("endLine", 2L), ("newText", "B"), ("note", "x")))));
            AssertOk(ok);
            Assert.AreEqual(1, ok["applied"]);
            Assert.IsTrue(((List<object>)ok["argWarnings"]).Cast<Dictionary<string, object>>().Any(w => (string)w["key"] == "note"), "unknown edit keys are reported");
            Assert.AreEqual("a\nB\nc\n", File.ReadAllText(path));

            AssertError(Exec("apply_text_edits", ("path", "Assets/../ProjectSettings/ProjectVersion.txt"), ("edits", L(D(("startLine", 1L), ("endLine", 1L), ("newText", "x"))))), ToolErrorCodes.PathOutsideRoot);
        }

        // ── manage_scene create & save ────────────────────────────────

        [Test]
        public void SceneCreate_MakesFolders_ChecksTheWrite_AndIsConfined()
        {
            FreshScene();
            ProjectPathResolver.TrySetAuthoringRoot(FixRoot, out _);
            try
            {
                var r = Exec("manage_scene", ("action", "create"), ("scenePath", "Sub/Deep/Level"));
                AssertOk(r);
                var path = FixRoot + "/Sub/Deep/Level.unity";
                Assert.AreEqual(path, r["created"]);
                Assert.IsTrue(File.Exists(path), "the file exists (missing folders were created)");
                Assert.AreEqual(path, SceneManager.GetActiveScene().path);

                AssertError(Exec("manage_scene", ("action", "create"), ("scenePath", path)), ToolErrorCodes.InvalidArgs);
                AssertError(Exec("manage_scene", ("action", "create"), ("scenePath", path), ("overwrite", true)), ToolErrorCodes.ConfirmRequired);
                AssertOk(Exec("manage_scene", ("action", "create"), ("scenePath", path), ("overwrite", true), ("confirm", true)));

                AssertError(Exec("manage_scene", ("action", "create"), ("scenePath", "Assets/Elsewhere/X.unity")), ToolErrorCodes.PathOutsideRoot);
                AssertError(Exec("manage_scene", ("action", "create"), ("scenePath", "../Escape")), ToolErrorCodes.PathOutsideRoot);
                Assert.IsFalse(Directory.Exists("Assets/Elsewhere"));

                var dry = Exec("manage_scene", ("action", "create"), ("scenePath", "Dry"), ("dryRun", true));
                AssertOk(dry);
                Assert.IsFalse(File.Exists(FixRoot + "/Dry.unity"));
            }
            finally
            {
                FreshScene();
            }
        }

        [Test]
        public void SceneSave_RefusesPathsOutsideTheProject()
        {
            FreshScene();
            var outside = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "X", "evil.unity"));
            var r = Exec("manage_scene", ("action", "save"), ("scenePath", "Assets/../../X/evil.unity"));
            AssertError(r, ToolErrorCodes.PathOutsideRoot);
            Assert.IsFalse(File.Exists(outside));
            AssertError(Exec("manage_scene", ("action", "save"), ("scenePath", outside)), ToolErrorCodes.PathOutsideRoot);
            Assert.IsFalse(File.Exists(outside));
        }

        // ── write-path resolution ─────────────────────────────────────

        [Test]
        public void WriteTargets_RejectDotSegments_AndNonAssetLocations()
        {
            Assert.IsTrue(ProjectPathResolver.HasDotSegments("Assets/../ProjectSettings/x.uss"));
            Assert.IsTrue(ProjectPathResolver.HasDotSegments("Assets\\.\\x.uss"));
            Assert.IsFalse(ProjectPathResolver.HasDotSegments("Assets/a..b/x.uss"));

            var file = FixRoot + "/Existing.txt";
            File.WriteAllText(file, "x");
            Assert.IsTrue(ProjectPathResolver.TryResolveExistingFileForWrite(file, out var full, out var projectPath, out _, out var e0), e0);
            Assert.AreEqual(file, projectPath);
            Assert.IsTrue(ProjectPathResolver.TryResolveExistingFileForWrite(Path.GetFullPath(file), out _, out var fromAbsolute, out _, out _), "an absolute path inside the project is fine");
            Assert.AreEqual(file, fromAbsolute);
            Assert.AreEqual(Path.GetFullPath(file), full);

            Assert.IsFalse(ProjectPathResolver.TryResolveExistingFileForWrite("Assets/../ProjectSettings/ProjectVersion.txt", out _, out _, out _, out _));
            Assert.IsFalse(ProjectPathResolver.TryResolveExistingFileForWrite("ProjectSettings/ProjectVersion.txt", out _, out _, out var nf0, out _));
            Assert.IsTrue(nf0, "a bare path means <authoring root>/ProjectSettings/…, never the real ProjectSettings folder");
            Assert.IsFalse(ProjectPathResolver.TryResolveExistingFileForWrite("Packages/manifest.json", out _, out _, out var nf1, out _), "manifest.json is not an embedded package file");
            Assert.IsFalse(nf1, "refused, not 'not found'");
            var outside = Path.Combine(Path.GetTempPath(), "mcp_outside_" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(outside, "x");
            _files.Add(outside);
            Assert.IsFalse(ProjectPathResolver.TryResolveExistingFileForWrite(outside, out _, out _, out _, out _));
            Assert.IsFalse(ProjectPathResolver.TryResolveExistingFileForWrite(FixRoot + "/Missing.txt", out _, out _, out var nf2, out _));
            Assert.IsTrue(nf2);

            ProjectPathResolver.TrySetAuthoringRoot(FixRoot, out _);
            Assert.IsTrue(ProjectPathResolver.TryResolveWriteTarget("New/Thing.txt", out _, out var newPath, out var exists, out var e1), e1);
            Assert.IsFalse(exists);
            Assert.AreEqual(FixRoot + "/New/Thing.txt", newPath);
            Assert.IsFalse(ProjectPathResolver.TryResolveWriteTarget("Assets/Elsewhere/Thing.txt", out _, out _, out _, out _), "new files stay under the authoring root");
            Assert.IsFalse(ProjectPathResolver.TryResolveAuthoringPath(FixRoot + "/a/../b.txt", false, out _, out _), "'..' is refused even when it stays inside");
        }

        [Test]
        public void WritePaths_DotSlash_Case_AndAbsoluteOutsideAssets()
        {
            ProjectPathResolver.TrySetAuthoringRoot(FixRoot, out _);
            Assert.AreEqual("Materials/X.mat", ProjectPathResolver.StripLeadingDotSlash("./Materials/X.mat"));
            Assert.AreEqual("X.mat", ProjectPathResolver.StripLeadingDotSlash(".\\./X.mat"));
            Assert.IsTrue(ProjectPathResolver.TryResolveAuthoringPath("./Sub/A.mat", false, out var dotFull, out var e0), e0);
            StringAssert.EndsWith("Sub/A.mat", dotFull.Replace('\\', '/'));
            Assert.IsTrue(ProjectPathResolver.TryResolveWriteTarget("./New/B.txt", out _, out var dotProj, out _, out var e1), e1);
            Assert.AreEqual(FixRoot + "/New/B.txt", dotProj);

            Assert.AreEqual("Assets/X.cs", ProjectPathResolver.CanonicalizeRootSegment("assets/X.cs"));
            Assert.AreEqual("Packages/com.x/a.cs", ProjectPathResolver.CanonicalizeRootSegment("PACKAGES/com.x/a.cs"));
            Assert.AreEqual("AssetsX/a.cs", ProjectPathResolver.CanonicalizeRootSegment("AssetsX/a.cs"));

            // An absolute path inside the project but outside Assets/ and Packages/ is refused, never re-rooted.
            var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var absScene = Path.Combine(projectRoot, "Scenes", "A.unity");
            Assert.IsFalse(ProjectPathResolver.TryResolveWriteTarget(absScene, out _, out _, out _, out var e2));
            StringAssert.Contains("outside Assets/", e2);

            // An absolute path to an existing Assets file resolves (any case on case-insensitive file systems).
            Directory.CreateDirectory(FixRoot);
            var existing = FixRoot + "/Case.txt";
            File.WriteAllText(existing, "x");
            _files.Add(existing);
            var abs = Path.GetFullPath(existing);
            Assert.IsTrue(ProjectPathResolver.TryResolveWriteTarget(abs, out _, out var absProj, out var absExists, out var e3), e3);
            Assert.IsTrue(absExists);
            Assert.AreEqual(existing, absProj);
            if (Application.platform == RuntimePlatform.WindowsEditor || Application.platform == RuntimePlatform.OSXEditor)
            {
                var lowerAssets = Path.Combine(projectRoot, "assets", existing.Substring("Assets/".Length));
                Assert.IsTrue(ProjectPathResolver.TryResolveWriteTarget(lowerAssets, out _, out var lowerProj, out _, out var e4), e4);
                Assert.AreEqual(existing, lowerProj);
            }
        }

        [Test]
        public void UndoFingerprint_ShrinkingStackIsNotARecording()
        {
            string F(int u, int r, string ut, string rt) => ToolRegistry.UndoFingerprint(u, r, ut, rt);
            Assert.IsFalse(ToolRegistry.RecordedBetween(F(5, 0, "A", ""), F(5, 0, "A", "")), "unchanged");
            Assert.IsTrue(ToolRegistry.RecordedBetween(F(5, 0, "A", ""), F(6, 0, "B", "")), "grew");
            Assert.IsTrue(ToolRegistry.RecordedBetween(F(5, 1, "A", "R"), F(6, 0, "B", "")), "a new recording clears redo");
            Assert.IsTrue(ToolRegistry.RecordedBetween(F(5, 0, "A", ""), F(5, 0, "B", "")), "same depth, new newest step (undo + record)");
            Assert.IsFalse(ToolRegistry.RecordedBetween(F(5, 0, "A", ""), F(4, 1, "Z", "A")), "the call performed an undo");
            Assert.IsFalse(ToolRegistry.RecordedBetween(F(4, 1, "Z", "A"), F(5, 0, "A", "")), "the call performed a redo");
            Assert.IsTrue(ToolRegistry.RecordedBetween("garbage", F(4, 0, "Z", "")), "unparseable → assume recorded");
        }

        [Test]
        public void MenuCatalog_CoversOnlyTheEnumeratedRoots()
        {
            Assert.IsTrue(MenuCatalog.CoversRoot("GameObject/Create Empty"));
            Assert.IsTrue(MenuCatalog.CoversRoot("edit/Undo"));
            Assert.IsFalse(MenuCatalog.CoversRoot("Some Native Package/Do It"), "unknown roots are tried, not refused up front");
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true; // Unity logs its own "no menu named" error
            var r = Exec("execute_menu_item", ("menuPath", "Some Native Package That Does Not Exist/Do It"));
            AssertError(r, ToolErrorCodes.ObjectNotFound);
        }

        [Test]
        public void UitkWrite_EscapingPath_IsRefused_AndTheTargetUntouched()
        {
            var probe = "ProjectSettings/__mcp_probe.uss";
            File.WriteAllText(probe, ".a {}");
            _files.Add(probe);
            var r = Exec("manage_uitk", ("action", "write"), ("path", "Assets/../" + probe), ("content", ".b { color: red; }"));
            AssertError(r, ToolErrorCodes.PathOutsideRoot);
            var e = Exec("manage_uitk", ("action", "edit_uxml"), ("path", "Assets/../ProjectSettings/x.uxml"), ("operations", L(D(("op", "remove"), ("element", "#a")))));
            AssertError(e, ToolErrorCodes.PathOutsideRoot);
            Assert.AreEqual(".a {}", File.ReadAllText(probe), "the file outside Assets/ is unchanged");
        }

        [Test]
        public void ShaderGraphSetPropertyDefault_FileOutsideTheProject_IsRefused()
        {
            var outside = Path.Combine(Path.GetTempPath(), "mcp_outside_" + Guid.NewGuid().ToString("N") + ".shadergraph");
            File.WriteAllText(outside, "{}");
            _files.Add(outside);
            var r = Exec("manage_shader_graph", ("action", "set_property_default"), ("asset", outside), ("property", "_Color"), ("value", "#ff0000"));
            Assert.IsTrue(r.ContainsKey("error"), MiniJSON.Serialize(r));
            if ((string)r["code"] != ToolErrorCodes.NotSupported)
                Assert.AreEqual(ToolErrorCodes.PathOutsideRoot, r["code"], MiniJSON.Serialize(r));
            Assert.AreEqual("{}", File.ReadAllText(outside), "never rewritten");
            Assert.IsTrue(AuthoringAssets.TryWriteTextAtomic(FixRoot + "/atomic.txt", "one", out _));
            Assert.IsTrue(AuthoringAssets.TryWriteTextAtomic(FixRoot + "/atomic.txt", "two", out _));
            Assert.AreEqual("two", File.ReadAllText(FixRoot + "/atomic.txt"));
            Assert.IsFalse(Directory.GetFiles(FixRoot, "*.tmp~").Any(), "no temp file left behind");
        }

        // ── material / texture creation ───────────────────────────────

        [Test]
        public void MaterialCreate_BarePathsResolveUnderTheAuthoringRoot_OverwriteNeedsConfirm()
        {
            ProjectPathResolver.TrySetAuthoringRoot(FixRoot, out _);
            var r = Exec("manage_material", ("action", "create"), ("assetPath", "Mats/Stone"));
            AssertOk(r);
            Assert.AreEqual(FixRoot + "/Mats/Stone.mat", r["created"]);
            var mat = AssetDatabase.LoadAssetAtPath<Material>(FixRoot + "/Mats/Stone.mat");
            Assert.IsNotNull(mat);
            var guid = AssetDatabase.AssetPathToGUID(FixRoot + "/Mats/Stone.mat");

            AssertError(Exec("manage_material", ("action", "create"), ("assetPath", "Mats/Stone")), ToolErrorCodes.InvalidArgs);
            AssertError(Exec("manage_material", ("action", "create"), ("assetPath", "Mats/Stone"), ("overwrite", true)), ToolErrorCodes.ConfirmRequired);
            AssertOk(Exec("manage_material", ("action", "create"), ("assetPath", "Mats/Stone"), ("overwrite", true), ("confirm", true)));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(FixRoot + "/Mats/Stone.mat"), "GUID kept");
            AssertError(Exec("manage_material", ("action", "create"), ("assetPath", "Assets/Elsewhere/M.mat")), ToolErrorCodes.PathOutsideRoot);
            AssertError(Exec("manage_material", ("action", "create"), ("assetPath", "Mats/Bad.png")), ToolErrorCodes.InvalidArgs);
        }

        [Test]
        public void TextureCreate_HexColors_AuthoringRootPaths_OverwriteGate_MaxSizeReport()
        {
            ProjectPathResolver.TrySetAuthoringRoot(FixRoot, out _);
            var r = Exec("manage_texture", ("action", "create"), ("assetPath", "Tex/Red"), ("width", 4L), ("height", 4L), ("colorA", "#ff0000"));
            AssertOk(r);
            var path = FixRoot + "/Tex/Red.png";
            Assert.AreEqual(path, r["assetPath"], "bare paths resolve under the AUTHORING ROOT");
            var tex = new Texture2D(2, 2);
            Assert.IsTrue(tex.LoadImage(File.ReadAllBytes(path)));
            var px = tex.GetPixel(1, 1);
            Object.DestroyImmediate(tex);
            Assert.AreEqual(1f, px.r, 0.01f, "#ff0000 is red, not ignored");
            Assert.AreEqual(0f, px.g, 0.01f);

            AssertOk(Exec("manage_texture", ("action", "create"), ("assetPath", "Tex/Named"), ("width", 2L), ("height", 2L), ("colorA", "blue"), ("colorB", L(0.0, 1.0, 0.0))));
            AssertError(Exec("manage_texture", ("action", "create"), ("assetPath", "Tex/Bad"), ("colorA", "#nothex")), ToolErrorCodes.InvalidArgs);

            AssertError(Exec("manage_texture", ("action", "create"), ("assetPath", "Tex/Red"), ("width", 4L), ("height", 4L)), ToolErrorCodes.InvalidArgs);
            AssertError(Exec("manage_texture", ("action", "create"), ("assetPath", "Tex/Red"), ("overwrite", true)), ToolErrorCodes.ConfirmRequired);
            AssertOk(Exec("manage_texture", ("action", "create"), ("assetPath", "Tex/Red"), ("width", 4L), ("height", 4L), ("colorA", "#00ff00"), ("overwrite", true), ("confirm", true)));
            AssertError(Exec("manage_texture", ("action", "create"), ("assetPath", "Assets/Elsewhere/T.png")), ToolErrorCodes.PathOutsideRoot);

            var s = Exec("manage_texture", ("action", "set_import_settings"), ("assetPath", path), ("maxSize", 100L));
            AssertOk(s);
            var adj = (Dictionary<string, object>)((Dictionary<string, object>)s["adjusted"])["maxSize"];
            Assert.AreEqual(100, adj["requested"]);
            Assert.AreEqual(128, adj["applied"]);
            Assert.AreEqual(128, TextureTools.MaxTextureSizeFor(100));
            Assert.AreEqual(2048, TextureTools.MaxTextureSizeFor(2048));
            Assert.IsFalse(Exec("manage_texture", ("action", "set_import_settings"), ("assetPath", path), ("maxSize", 256L)).ContainsKey("adjusted"));
        }

        // ── vectors as arrays ─────────────────────────────────────────

        [Test]
        public void TransformAndPhysics_AcceptVectorArrays()
        {
            FreshScene();
            var go = Track(new GameObject(P + "Xf"));
            AssertOk(Exec("manage_transform", ("action", "set"), ("target", "/" + go.name), ("position", L(1.0, 2.0, 3.0)), ("rotation", L(0.0, 90.0, 0.0)), ("scale", L(2.0, 2.0, 2.0))));
            Assert.AreEqual(new Vector3(1, 2, 3), go.transform.position);
            Assert.AreEqual(90f, go.transform.eulerAngles.y, 1e-3f);
            Assert.AreEqual(new Vector3(2, 2, 2), go.transform.localScale);
            AssertOk(Exec("manage_transform", ("action", "set"), ("target", "/" + go.name), ("position", D(("y", 5.0)))));
            Assert.AreEqual(new Vector3(1, 5, 3), go.transform.position, "partial objects keep the other components");
            var w2l = Exec("manage_transform", ("action", "world_to_local"), ("target", "/" + go.name), ("point", L(1.0, 5.0, 3.0)));
            AssertOk(w2l);

            var box = Track(GameObject.CreatePrimitive(PrimitiveType.Cube));
            box.transform.position = new Vector3(0, 0, 10);
            Physics.SyncTransforms();
            var hit = Exec("manage_physics", ("action", "raycast"), ("origin", L(0.0, 0.0, 0.0)), ("direction", L(0.0, 0.0, 1.0)));
            AssertOk(hit);
            Assert.GreaterOrEqual((int)hit["count"], 1);
            var overlap = Exec("manage_physics", ("action", "overlap_box"), ("center", L(0.0, 0.0, 10.0)), ("halfExtents", L(1.0, 1.0, 1.0)));
            AssertOk(overlap);
            Assert.GreaterOrEqual((int)overlap["count"], 1);
            AssertError(Exec("manage_physics", ("action", "raycast"), ("origin", L(0.0, 0.0)), ("direction", L(0.0, 0.0, 0.0))), ToolErrorCodes.InvalidArgs);
            AssertError(Exec("manage_physics", ("action", "overlap_sphere"), ("center", L("a", 1.0, 2.0))), ToolErrorCodes.InvalidArgs);
        }

#if UNITY_MCP_HAS_URP
        // ── URP emission keyword persists ─────────────────────────────

        [Test]
        public void MaterialKeyword_Emission_SurvivesUrpValidation()
        {
            ProjectPathResolver.TrySetAuthoringRoot(FixRoot, out _);
            AssertOk(Exec("manage_material", ("action", "create"), ("assetPath", "Lit"), ("shader", "Universal Render Pipeline/Lit")));
            var path = FixRoot + "/Lit.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            Assert.IsNotNull(mat);
            mat.SetColor("_EmissionColor", Color.black);

            var r = Exec("manage_material", ("action", "set_property"), ("assetPath", path), ("keyword", "_EMISSION"), ("keywordEnabled", true));
            AssertOk(r);
            Assert.AreEqual(true, r["enabled"], MiniJSON.Serialize(r));
            Assert.IsNotNull(r["validatedBy"], "URP/Lit has a ShaderGUI that validates");
            Assert.IsTrue(mat.IsKeywordEnabled("_EMISSION"));
            Assert.Greater(mat.GetColor("_EmissionColor").maxColorComponent, 0f, "a black emission color would make URP drop the keyword");

            // Validating again (what the inspector / a reimport does) keeps it.
            MaterialTools.ValidateWithShaderGui(mat);
            Assert.IsTrue(mat.IsKeywordEnabled("_EMISSION"), "the state persists through URP's validation");

            var off = Exec("manage_material", ("action", "set_property"), ("assetPath", path), ("keyword", "_EMISSION"), ("keywordEnabled", false));
            AssertOk(off);
            Assert.AreEqual(off["requested"], false);
            Assert.AreEqual(off["enabled"], mat.IsKeywordEnabled("_EMISSION"), "reports the real post-state");
        }
#endif

        // ── SerializedEdit widths / flags, SO script check, settings ──

        [Test]
        public void SerializedEdit_IntegerWidths_AndFlagsEnums()
        {
            var so = ScriptableObject.CreateInstance<UnityMcpTestScriptableObject>();
            try
            {
                var s = new SerializedObject(so);
                var big = s.FindProperty("bigCount");
                Assert.IsTrue(SerializedEdit.TryAssign(big, 3000000000L, out var e1), e1);
                s.ApplyModifiedPropertiesWithoutUndo();
                Assert.AreEqual(3000000000u, so.bigCount);
                Assert.AreEqual(3000000000L, SerializedEdit.Snapshot(new SerializedObject(so).FindProperty("bigCount")), "uint above 2^31 reports positive");
                Assert.IsFalse(SerializedEdit.TryAssign(big, -1L, out _), "uint refuses negatives");

                var small = s.FindProperty("small");
                Assert.IsTrue(SerializedEdit.TryAssign(small, 200L, out _));
                Assert.IsFalse(SerializedEdit.TryAssign(small, 300L, out var e2), "byte overflow is an error, not a silent clamp");
                StringAssert.Contains("255", e2);

                var flags = s.FindProperty("flavors");
                Assert.IsTrue(SerializedEdit.TryAssign(flags, "Sweet, Sour", out var e3), e3);
                s.ApplyModifiedPropertiesWithoutUndo();
                Assert.AreEqual(UnityMcpTestScriptableObject.Flavors.Sweet | UnityMcpTestScriptableObject.Flavors.Sour, so.flavors);
                s.Update();
                Assert.IsTrue(SerializedEdit.TryAssign(s.FindProperty("flavors"), L("Salty", "Sweet"), out var e4), e4);
                s.ApplyModifiedPropertiesWithoutUndo();
                Assert.AreEqual(UnityMcpTestScriptableObject.Flavors.Salty | UnityMcpTestScriptableObject.Flavors.Sweet, so.flavors);
                s.Update();
                Assert.IsFalse(SerializedEdit.TryAssign(s.FindProperty("flavors"), "Sweet, Umami", out var e5));
                StringAssert.Contains("Umami", e5);
                Assert.IsFalse(SerializedEdit.TryAssign(s.FindProperty("mode"), "Easy, Hard", out _), "a non-[Flags] enum takes one name");
                Assert.IsTrue(SerializedEdit.TryAssign(s.FindProperty("mode"), "Hard", out _));
            }
            finally
            {
                Object.DestroyImmediate(so);
            }
        }

        [Test]
        public void ScriptableObjectCreate_ClassNotInAFileOfItsName_IsRefused()
        {
            var r = Exec("manage_scriptable_object", ("action", "create"), ("type", typeof(UnityMcpMismatchedNameData).FullName), ("assetPath", FixRoot + "/Mismatch.asset"));
            AssertError(r, ToolErrorCodes.InvalidArgs);
            StringAssert.Contains("UnityMcpMismatchedNameData.cs", (string)r["error"]);
            Assert.IsFalse(File.Exists(FixRoot + "/Mismatch.asset"));
            var instance = ScriptableObject.CreateInstance<UnityMcpTestScriptableObject>();
            Assert.IsFalse(ScriptableObjectTools.MissingScriptAsset(instance, typeof(UnityMcpTestScriptableObject)));
            Object.DestroyImmediate(instance);
        }

        [Test]
        public void ProjectSettingsTryAssign_DelegatesToSerializedEdit_KeepingItsAliases()
        {
            var obj = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/TimeManager.asset").FirstOrDefault();
            Assert.IsNotNull(obj);
            var so = new SerializedObject(obj);
            var ts = so.FindProperty("m_TimeScale");
            Assert.IsTrue(ProjectSettingsTools.TryAssign(ts, "0.5", out var e1), e1);
            Assert.AreEqual(0.5f, ts.floatValue, 1e-6f);
            Assert.IsFalse(ProjectSettingsTools.TryAssign(ts, L(1.0), out _));
            var player = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset").First());
            var company = player.FindProperty("companyName");
            Assert.IsTrue(ProjectSettingsTools.TryAssign(company, true, out _));
            Assert.AreEqual("true", company.stringValue, "booleans become lowercase strings (settings alias)");
            Assert.IsFalse(ProjectSettingsTools.TryAssign(company, null, out _));
            // Nothing applied: the SerializedObjects are discarded.
        }

        // ── reflection-probe files, bake outcome, object args ─────────

        [Test]
        public void ReflectionProbePaths_AreUnique_AndNeverAnotherProbesFile()
        {
            FreshScene();
            ProjectPathResolver.TrySetAuthoringRoot(FixRoot, out _);
            var a = Track(new GameObject("Probe")).AddComponent<ReflectionProbe>();
            var b = Track(new GameObject("Probe")).AddComponent<ReflectionProbe>();
            a.mode = b.mode = UnityEngine.Rendering.ReflectionProbeMode.Baked;
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Assert.IsTrue(RenderingTools.TryProbePath(a, taken, out var pa, out _));
            taken.Add(pa);
            Assert.IsTrue(RenderingTools.TryProbePath(b, taken, out var pb, out _));
            Assert.AreNotEqual(pa, pb, "two probes with the same name get different files in one call");

            // A file already on disk (another probe's bake from an earlier call) is never reused.
            AuthoringAssets.EnsureParentFolders(pa, out _);
            File.WriteAllText(pa, "x"); // on disk only (not imported): still never reused
            Assert.IsTrue(RenderingTools.TryProbePath(b, new HashSet<string>(), out var pb2, out _));
            Assert.AreNotEqual(pa, pb2);
            Assert.IsTrue(pb2.EndsWith(".exr"));
        }

        [Test]
        public void BakeWait_ReportsCanceledAndFailed_AndObjectArgsMustBeObjects()
        {
            Assert.AreEqual("canceled", RenderingTools.BakeOutcomeAfterStop("canceled"));
            Assert.AreEqual("failed", RenderingTools.BakeOutcomeAfterStop("failed"));
            Assert.AreEqual("completed", RenderingTools.BakeOutcomeAfterStop("completed"));
            Assert.AreEqual("completed", RenderingTools.BakeOutcomeAfterStop("running"));

            var bad = ToolRegistry.RequireObjectArgs(new Dictionary<string, object> { { "properties", L(1.0) } }, "properties");
            AssertError(bad, ToolErrorCodes.InvalidArgs);
            Assert.IsNull(ToolRegistry.RequireObjectArgs(new Dictionary<string, object> { { "properties", D(("a", 1.0)) } }, "properties"));
            Assert.IsNull(ToolRegistry.RequireObjectArgs(new Dictionary<string, object>(), "properties"));
            AssertError(ScriptableObjectToolsDirect(("action", "set"), ("assetPath", FixRoot + "/X.asset"), ("properties", "{\"a\":1}")), ToolErrorCodes.InvalidArgs);
        }

        private static Dictionary<string, object> ScriptableObjectToolsDirect(params (string key, object value)[] args) =>
            (Dictionary<string, object>)ScriptableObjectTools.ManageScriptableObject(D(args));
    }
}

#endif
