// ProjectSettingsToolsTests — manage_project_settings: categories load,
// get/set round-trips with before/after, dryRun leaves state untouched,
// unknown paths answer with did-you-mean, and tag / layer / sorting-layer
// add→remove cycles behind the confirm gate. Every test restores what it
// touches.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

using NUnit.Framework;

using UnityEditor;
using UnityEditorInternal;

using UnityEngine;

namespace UnityMCP.Tests
{
    public class ProjectSettingsToolsTests
    {
        private static Dictionary<string, object> Call(params object[] kv)
        {
            var args = new Dictionary<string, object>();
            for (var i = 0; i + 1 < kv.Length; i += 2) args[(string)kv[i]] = kv[i + 1];
            var result = ToolRegistry.Execute("manage_project_settings", args) as Dictionary<string, object>;
            Assert.IsNotNull(result, "tool returned a dictionary");
            return result;
        }

        private static void AssertOk(Dictionary<string, object> r)
        {
            Assert.IsFalse(ToolError.IsError(r, out var code), "unexpected error: " + (r.TryGetValue("error", out var e) ? e : "") + " " + code);
        }

        private static float NativeTimeScale()
        {
            var obj = ProjectSettingsTools.LoadSettings(ProjectSettingsTools.FindCategory("time"));
            return new SerializedObject(obj).FindProperty("m_TimeScale").floatValue;
        }

        private static string Unique(string prefix) => prefix + Guid.NewGuid().ToString("N").Substring(0, 8);

        // ── categories / get ────────────────────────────────────

        [Test]
        public void ToolIsRegistered_WithProjectTag()
        {
            Assert.IsTrue(ToolRegistry.GetToolNames().Contains("manage_project_settings"));
            Assert.IsTrue(ToolRegistry.GetParams("manage_project_settings").Any(p => p.Name == "properties"));
        }

        [Test]
        public void ListCategories_CoreCategoriesLoad()
        {
            var r = Call("action", "list_categories");
            AssertOk(r);
            var cats = ((List<object>)r["categories"]).Cast<Dictionary<string, object>>().ToDictionary(c => (string)c["category"]);
            foreach (var name in new[] { "player", "quality", "physics", "physics2d", "time", "audio", "graphics", "editor", "tags", "input" })
            {
                Assert.IsTrue(cats.ContainsKey(name), name);
                Assert.AreEqual(true, cats[name]["available"], name + " should load");
                StringAssert.StartsWith("ProjectSettings/", (string)cats[name]["asset"]);
            }
        }

        [Test]
        public void Get_TopLevelAndDrillDown()
        {
            var all = Call("action", "get", "category", "time");
            AssertOk(all);
            var props = (Dictionary<string, object>)all["properties"];
            Assert.IsTrue(props.ContainsKey("m_TimeScale"), "time category exposes m_TimeScale");

            var one = Call("action", "get", "category", "time", "propertyPath", "m_TimeScale");
            AssertOk(one);
            Assert.AreEqual("Float", one["propertyType"]);
            Assert.AreEqual(NativeTimeScale(), Convert.ToSingle(one["value"]), 1e-6);

            var filtered = Call("action", "get", "category", "player", "filter", "productName");
            AssertOk(filtered);
            Assert.IsTrue(((Dictionary<string, object>)filtered["properties"]).ContainsKey("productName"));
        }

        [Test]
        public void Get_UnknownCategory_IsInvalidArgsWithSuggestion()
        {
            var r = Call("action", "get", "category", "tme");
            Assert.IsTrue(ToolError.IsError(r, out var code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);
        }

        // ── set ─────────────────────────────────────────────────

        [Test]
        public void Set_TimeScale_RoundTripsWithBeforeAfter_AndRestores()
        {
            var original = NativeTimeScale();
            var target = Math.Abs(original - 0.5f) < 1e-3 ? 0.75f : 0.5f;
            try
            {
                var r = Call("action", "set", "category", "time", "properties", new Dictionary<string, object> { { "m_TimeScale", (double)target } });
                AssertOk(r);
                Assert.AreEqual(true, r["saved"]);
                var change = (Dictionary<string, object>)((List<object>)r["changes"])[0];
                Assert.AreEqual("m_TimeScale", change["propertyPath"]);
                Assert.AreEqual(original, Convert.ToSingle(change["before"]), 1e-6);
                Assert.AreEqual(target, Convert.ToSingle(change["after"]), 1e-6);
                Assert.AreEqual(target, NativeTimeScale(), 1e-6);
            }
            finally
            {
                Call("action", "set", "category", "time", "properties", new Dictionary<string, object> { { "m_TimeScale", (double)original } });
            }
            Assert.AreEqual(original, NativeTimeScale(), 1e-6, "restored");
        }

        [Test]
        public void Set_PlayerSettingsAndTagManager_PersistsOnlySelectedOwner()
        {
            var path = AssetDatabase.GenerateUniqueAssetPath("Assets/McpSettingsUnrelated.anim");
            var clip = new AnimationClip();
            string product = PlayerSettings.productName;
            string name = Unique("McpSettings_");
            try
            {
                AssetDatabase.CreateAsset(clip, path);
                AssetDatabase.SaveAssetIfDirty(clip);
                var untouched = File.ReadAllBytes(path);
                clip.frameRate += 1;
                EditorUtility.SetDirty(clip);

                var player = Call("action", "set", "category", "player",
                    "properties", new Dictionary<string, object> { { "productName", name } });
                AssertOk(player);
                Assert.AreEqual(name, PlayerSettings.productName);
                StringAssert.Contains("  productName: " + name, File.ReadAllText("ProjectSettings/ProjectSettings.asset"));
                var receipt = (Dictionary<string, object>)player["persistence"];
                Assert.AreEqual(true, receipt["nativeVerified"]);
                Assert.AreEqual(true, receipt["persistedFileVerified"]);
                Assert.AreEqual(EditorUtility.IsDirty(ProjectSettingsTools.LoadSettings(ProjectSettingsTools.FindCategory("player"))),
                    receipt["ownerDirtyAfter"]);
                Assert.IsTrue(EditorUtility.IsDirty(clip));
                CollectionAssert.AreEqual(untouched, File.ReadAllBytes(path));

                AssertOk(Call("action", "add_tag", "name", name));
                StringAssert.Contains("  - " + name, File.ReadAllText("ProjectSettings/TagManager.asset"));
                Assert.IsTrue(EditorUtility.IsDirty(clip));
                CollectionAssert.AreEqual(untouched, File.ReadAllBytes(path));
            }
            finally
            {
                AssetDatabase.DeleteAsset(path);
                if (InternalEditorUtility.tags.Contains(name)) AssertOk(Call("action", "remove_tag", "name", name, "confirm", true));
                if (PlayerSettings.productName != product)
                    AssertOk(Call("action", "set", "category", "player", "properties", new Dictionary<string, object> { { "productName", product } }));
            }
        }

        [Test]
        public void Set_LiteralStringContainingInstanceId_RoundTrips()
        {
            string original = PlayerSettings.productName;
            const string literal = "{instanceID: 123}";
            try
            {
                AssertOk(Call("action", "set", "category", "player",
                    "properties", new Dictionary<string, object> { { "productName", literal } }));
                Assert.AreEqual(literal, PlayerSettings.productName);
                StringAssert.Contains(literal, File.ReadAllText("ProjectSettings/ProjectSettings.asset"));
            }
            finally
            {
                AssertOk(Call("action", "set", "category", "player",
                    "properties", new Dictionary<string, object> { { "productName", original } }));
            }
        }

        [TestCase(false, true, "restoredDisplacedFile")]
        [TestCase(true, false, "restoredDisplacedFile")]
        [TestCase(true, true, "preservedLaterWriter")]
        public void Set_FailedReplacement_PreservesExternalBytesAndRevertsNative(
            bool afterReplace, bool externalWrite, string expectedState)
        {
            const string path = "ProjectSettings/TimeManager.asset";
            var originalFile = File.ReadAllBytes(path);
            var externalFile = originalFile.Concat(System.Text.Encoding.UTF8.GetBytes("# external edit\n")).ToArray();
            var originalScale = NativeTimeScale();
            var target = Math.Abs(originalScale - 0.5f) < 1e-3 ? 0.75f : 0.5f;
            Dictionary<string, object> result = null;
            try
            {
                ProjectSettingsTools.PersistenceBoundaryForTests = (settingsPath, after) =>
                {
                    if (after != afterReplace) return;
                    if (externalWrite) File.WriteAllBytes(settingsPath, externalFile);
                    if (after && !externalWrite) throw new IOException("injected readback failure");
                };
                result = Call("action", "set", "category", "time",
                    "properties", new Dictionary<string, object> { { "m_TimeScale", (double)target } });
                Assert.IsTrue(ToolError.IsError(result, out _));
                Assert.AreEqual(expectedState, result["fileState"]);
                Assert.AreEqual(originalScale, NativeTimeScale(), 1e-6);
                CollectionAssert.AreEqual(externalWrite ? externalFile : originalFile, File.ReadAllBytes(path));
            }
            finally
            {
                ProjectSettingsTools.PersistenceBoundaryForTests = null;
                File.WriteAllBytes(path, originalFile);
                if (result != null && result.TryGetValue("recoveryFiles", out var recovery))
                    foreach (string file in (string[])recovery) File.Delete(file);
            }
        }

        [Test]
        public void Set_DryRun_ReportsChangeButLeavesStateUnchanged()
        {
            var original = NativeTimeScale();
            var r = Call("action", "set", "category", "time", "dryRun", true,
                "properties", new Dictionary<string, object> { { "m_TimeScale", (double)(original + 1f) } });
            AssertOk(r);
            Assert.AreEqual(true, r["dryRun"]);
            var change = (Dictionary<string, object>)((List<object>)r["changes"])[0];
            Assert.AreEqual(original + 1f, Convert.ToSingle(change["after"]), 1e-6);
            Assert.AreEqual(original, NativeTimeScale(), 1e-6, "dryRun must not apply");
        }

        [Test]
        public void Set_UnknownPath_GivesDidYouMean_AndChangesNothing()
        {
            var original = NativeTimeScale();
            var r = Call("action", "set", "category", "time",
                "properties", new Dictionary<string, object> { { "m_TimeScale", (double)(original + 1f) }, { "m_TimeScal", 1.0 } });
            Assert.IsTrue(ToolError.IsError(r, out var code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);
            Assert.AreEqual("m_TimeScale", r["didYouMean"]);
            StringAssert.Contains("m_TimeScale", (string)r["suggestion"]);
            var entry = (Dictionary<string, object>)((List<object>)r["unknownPaths"])[0];
            Assert.AreEqual("m_TimeScal", entry["propertyPath"]);
            Assert.AreEqual(original, NativeTimeScale(), 1e-6, "a typo must not half-apply the valid path");
        }

        [Test]
        public void Set_WrongValueType_IsInvalidArgs()
        {
            var original = NativeTimeScale();
            var r = Call("action", "set", "category", "time", "properties", new Dictionary<string, object> { { "m_TimeScale", "fast" } });
            Assert.IsTrue(ToolError.IsError(r, out var code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);
            Assert.IsTrue(r.ContainsKey("argProblems"));
            Assert.AreEqual(original, NativeTimeScale(), 1e-6);
        }

        [Test]
        public void Set_IsOneUndoStep()
        {
            var original = NativeTimeScale();
            var target = Math.Abs(original - 0.5f) < 1e-3 ? 0.75f : 0.5f;
            try
            {
                AssertOk(Call("action", "set", "category", "time", "properties", new Dictionary<string, object> { { "m_TimeScale", (double)target } }));
                Assert.AreEqual(target, NativeTimeScale(), 1e-6);
                Undo.PerformUndo();
                Assert.AreEqual(original, NativeTimeScale(), 1e-6, "Ctrl+Z reverts the settings write");
            }
            finally
            {
                Call("action", "set", "category", "time", "properties", new Dictionary<string, object> { { "m_TimeScale", (double)original } });
            }
        }

        [Test]
        public void TryAssign_CoercionRules()
        {
            Assert.IsTrue(ProjectSettingsTools.TryGetLong(3.0, out var l) && l == 3);
            Assert.IsFalse(ProjectSettingsTools.TryGetLong(3.5, out _), "fractional is not an integer");
            Assert.IsTrue(ProjectSettingsTools.TryGetLong("42", out l) && l == 42);
            Assert.IsTrue(ProjectSettingsTools.TryGetDouble("0.25", out var d) && Math.Abs(d - 0.25) < 1e-9, "invariant culture");
            Assert.IsFalse(ProjectSettingsTools.TryGetDouble(new Dictionary<string, object>(), out _));
        }

        // ── tags ────────────────────────────────────────────────

        [Test]
        public void Tag_AddIsIdempotent_RemoveRequiresConfirm()
        {
            var tag = Unique("McpTestTag_");
            try
            {
                var dry = Call("action", "add_tag", "name", tag, "dryRun", true);
                Assert.AreEqual(true, dry["dryRun"]);
                Assert.IsFalse(InternalEditorUtility.tags.Contains(tag), "dryRun adds nothing");

                var added = Call("action", "add_tag", "name", tag);
                AssertOk(added);
                Assert.AreEqual(true, added["added"]);
                Assert.IsTrue(InternalEditorUtility.tags.Contains(tag));

                var again = Call("action", "add_tag", "name", tag);
                AssertOk(again);
                Assert.AreEqual(false, again["added"]);
                Assert.AreEqual(true, again["alreadyExisted"]);

                var listed = Call("action", "list_tags");
                Assert.IsTrue(((List<object>)listed["tags"]).Cast<Dictionary<string, object>>().Any(t => (string)t["name"] == tag && (bool)t["builtin"] == false));

                var refused = Call("action", "remove_tag", "name", tag);
                Assert.IsTrue(ToolError.IsError(refused, out var code));
                Assert.AreEqual(ToolErrorCodes.ConfirmRequired, code);
                Assert.IsTrue(InternalEditorUtility.tags.Contains(tag), "refused removal keeps the tag");

                var removed = Call("action", "remove_tag", "name", tag, "confirm", true);
                AssertOk(removed);
                Assert.AreEqual(true, removed["removed"]);
                Assert.IsTrue(removed.ContainsKey("objectsUsingTag"));
                Assert.IsFalse(InternalEditorUtility.tags.Contains(tag));
            }
            finally
            {
                if (InternalEditorUtility.tags.Contains(tag)) InternalEditorUtility.RemoveTag(tag);
            }
        }

        [Test]
        public void Tag_RemoveBuiltinOrUnknown_IsRefused()
        {
            var builtin = Call("action", "remove_tag", "name", "Player", "confirm", true);
            Assert.IsTrue(ToolError.IsError(builtin, out var c1));
            Assert.AreEqual(ToolErrorCodes.NotSupported, c1);

            var unknown = Call("action", "remove_tag", "name", Unique("NoSuchTag_"), "confirm", true);
            Assert.IsTrue(ToolError.IsError(unknown, out var c2));
            Assert.AreEqual(ToolErrorCodes.ObjectNotFound, c2);
        }

        // ── layers ──────────────────────────────────────────────

        [Test]
        public void Layers_ListHas32SlotsWithBuiltinFlags()
        {
            var r = Call("action", "list_layers");
            AssertOk(r);
            var layers = ((List<object>)r["layers"]).Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual(32, layers.Count);
            Assert.AreEqual("Default", layers[0]["name"]);
            Assert.AreEqual(true, layers[0]["builtin"]);
            Assert.AreEqual(true, layers[5]["builtin"], "UI");
            Assert.AreEqual(false, layers[3]["builtin"], "3 is a user slot");
            Assert.AreEqual(false, layers[8]["builtin"]);
        }

        [Test]
        public void Layers_PureHelpers()
        {
            Assert.IsTrue(ProjectSettingsTools.IsBuiltinLayer(0));
            Assert.IsTrue(ProjectSettingsTools.IsBuiltinLayer(4));
            Assert.IsFalse(ProjectSettingsTools.IsBuiltinLayer(3));
            Assert.IsFalse(ProjectSettingsTools.IsBuiltinLayer(6));
            var names = new string[32];
            for (var i = 0; i < 32; i++) names[i] = i < 10 ? "L" + i : "";
            Assert.AreEqual(10, ProjectSettingsTools.FirstFreeLayer(names));
            for (var i = 0; i < 32; i++) names[i] = "L" + i;
            Assert.AreEqual(-1, ProjectSettingsTools.FirstFreeLayer(names));
        }

        [Test]
        public void Layers_BuiltinIsReadOnly()
        {
            var r = Call("action", "set_layer", "index", 0, "name", "Renamed");
            Assert.IsTrue(ToolError.IsError(r, out var code));
            Assert.AreEqual(ToolErrorCodes.NotSupported, code);
            Assert.AreEqual("Default", LayerMask.LayerToName(0));

            var rm = Call("action", "remove_layer", "index", 2, "confirm", true);
            Assert.IsTrue(ToolError.IsError(rm, out var code2));
            Assert.AreEqual(ToolErrorCodes.NotSupported, code2);
        }

        [Test]
        public void Layers_AddThenRemove_RoundTrip()
        {
            var name = Unique("McpLayer_");
            int index = -1;
            try
            {
                var added = Call("action", "add_layer", "name", name);
                AssertOk(added);
                Assert.AreEqual(true, added["added"]);
                index = Convert.ToInt32(added["index"]);
                Assert.GreaterOrEqual(index, 8);
                Assert.AreEqual(index, LayerMask.NameToLayer(name));

                var again = Call("action", "add_layer", "name", name);
                Assert.AreEqual(true, again["alreadyExisted"]);
                Assert.AreEqual(index, Convert.ToInt32(again["index"]));

                var refused = Call("action", "remove_layer", "name", name);
                Assert.IsTrue(ToolError.IsError(refused, out var code));
                Assert.AreEqual(ToolErrorCodes.ConfirmRequired, code);

                var dry = Call("action", "remove_layer", "name", name, "dryRun", true);
                Assert.AreEqual(true, dry["dryRun"]);
                Assert.AreEqual(index, LayerMask.NameToLayer(name), "dryRun keeps the layer");

                var removed = Call("action", "remove_layer", "name", name, "confirm", true);
                AssertOk(removed);
                Assert.AreEqual(true, removed["removed"]);
                Assert.AreEqual(-1, LayerMask.NameToLayer(name));
                Assert.AreEqual("", LayerMask.LayerToName(index));
            }
            finally
            {
                if (index >= 8 && LayerMask.LayerToName(index) == name)
                    Call("action", "remove_layer", "index", index, "confirm", true);
            }
        }

        [Test]
        public void Layers_SetOverDifferentName_RequiresConfirm()
        {
            var first = Unique("McpLayerA_");
            var second = Unique("McpLayerB_");
            int index = -1;
            try
            {
                index = Convert.ToInt32(Call("action", "add_layer", "name", first)["index"]);
                var refused = Call("action", "set_layer", "index", index, "name", second);
                Assert.IsTrue(ToolError.IsError(refused, out var code));
                Assert.AreEqual(ToolErrorCodes.ConfirmRequired, code);

                var renamed = Call("action", "set_layer", "index", index, "name", second, "confirm", true);
                AssertOk(renamed);
                Assert.AreEqual(first, renamed["previousName"]);
                Assert.AreEqual(second, LayerMask.LayerToName(index));
            }
            finally
            {
                if (index >= 8) Call("action", "remove_layer", "index", index, "confirm", true);
            }
        }

        // ── sorting layers ──────────────────────────────────────

        [Test]
        public void SortingLayers_AddThenRemove_RoundTrip()
        {
            var name = Unique("McpSort_");
            try
            {
                var before = SortingLayer.layers.Length;
                var added = Call("action", "add_sorting_layer", "name", name);
                AssertOk(added);
                Assert.AreEqual(true, added["added"]);
                var id = Convert.ToInt64(added["uniqueID"]);
                Assert.AreNotEqual(0L, id);
                Assert.AreEqual(before + 1, SortingLayer.layers.Length);
                Assert.IsTrue(SortingLayer.layers.Any(l => l.name == name));

                var listed = Call("action", "list_sorting_layers");
                Assert.IsTrue(((List<object>)listed["sortingLayers"]).Cast<Dictionary<string, object>>().Any(l => (string)l["name"] == name && Convert.ToInt64(l["uniqueID"]) == id));

                Assert.AreEqual(true, Call("action", "add_sorting_layer", "name", name)["alreadyExisted"]);

                var refused = Call("action", "remove_sorting_layer", "name", name);
                Assert.IsTrue(ToolError.IsError(refused, out var code));
                Assert.AreEqual(ToolErrorCodes.ConfirmRequired, code);

                AssertOk(Call("action", "remove_sorting_layer", "name", name, "confirm", true));
                Assert.IsFalse(SortingLayer.layers.Any(l => l.name == name));
                Assert.AreEqual(before, SortingLayer.layers.Length);
            }
            finally
            {
                if (SortingLayer.layers.Any(l => l.name == name))
                    Call("action", "remove_sorting_layer", "name", name, "confirm", true);
            }
        }

        [Test]
        public void SortingLayers_DefaultCannotBeRemoved()
        {
            var r = Call("action", "remove_sorting_layer", "name", "Default", "confirm", true);
            Assert.IsTrue(ToolError.IsError(r, out var code));
            Assert.AreEqual(ToolErrorCodes.NotSupported, code);
        }

        [Test]
        public void SortingLayerIds_AreUniqueNonZeroPositive()
        {
            var existing = new List<long> { 0 };
            var rng = new System.Random(1234);
            for (var i = 0; i < 200; i++)
            {
                var id = ProjectSettingsTools.NewSortingLayerId(existing, rng);
                Assert.Greater(id, 0);
                CollectionAssert.DoesNotContain(existing, (long)id);
                existing.Add(id);
            }
        }

        // ── batch policy ────────────────────────────────────────

        [Test]
        public void BatchPolicy_ReadsOk_WritesNotTransactional()
        {
            foreach (var a in new[] { "list_categories", "get", "list_tags", "list_layers", "list_sorting_layers" })
                Assert.AreEqual(BatchClass.Ok, BatchPolicy.Classify("manage_project_settings", a).Class, a);
            foreach (var a in new[] { "set", "add_tag", "remove_tag", "set_layer", "add_layer", "remove_layer", "add_sorting_layer", "remove_sorting_layer" })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, BatchPolicy.Classify("manage_project_settings", a).Class, a);
        }
    }
}

#endif
