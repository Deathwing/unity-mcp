// UitkAuthoringTests — manage_uitk end to end through ToolRegistry.Execute:
// UXML/USS creation with importer + schema validation, read/write guards,
// edit_uxml round trips, style links, get_visual_tree of a UXML and of a live
// UIDocument, modify_element, setup_document (+ Undo) and offscreen renders.
// Every asset lands under Assets/__UnityMcpTestsUi, deleted in TearDown.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace UnityMCP.Tests
{
    public class UitkAuthoringTests
    {
        private const string Root = "Assets/__UnityMcpTestsUi";
        private const string DocName = "__McpUiDoc";

        private const string KnownUxml =
            "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
            "    <ui:VisualElement name=\"root\" style=\"flex-grow: 1; padding: 10px; background-color: rgb(20, 30, 60);\">\n" +
            "        <ui:Label name=\"title\" text=\"Hello\" class=\"big\" style=\"font-size: 40px; color: rgb(255, 255, 255);\" />\n" +
            "        <ui:VisualElement name=\"row\" style=\"flex-direction: row;\">\n" +
            "            <ui:Button name=\"ok\" text=\"OK\" style=\"width: 100px; height: 30px;\" />\n" +
            "            <ui:Toggle name=\"sound\" label=\"Sound\" value=\"true\" />\n" +
            "        </ui:VisualElement>\n" +
            "    </ui:VisualElement>\n" +
            "</ui:UXML>\n";

        private static Dictionary<string, object> Exec(params (string key, object value)[] args) => PrefabAuthoringTests.Exec("manage_uitk", args);
        private static Dictionary<string, object> D(params (string key, object value)[] e) => PrefabAuthoringTests.D(e);
        private static List<object> L(params object[] items) => PrefabAuthoringTests.L(items);
        private static void AssertOk(Dictionary<string, object> r) => PrefabAuthoringTests.AssertOk(r);
        private static void AssertError(Dictionary<string, object> r, string code) => PrefabAuthoringTests.AssertError(r, code);

        private static Dictionary<string, object> Validation(Dictionary<string, object> r) => (Dictionary<string, object>)r["validation"];
        private static List<Dictionary<string, object>> Diags(Dictionary<string, object> r, string key) =>
            ((List<object>)Validation(r)[key]).Cast<Dictionary<string, object>>().ToList();

        [SetUp]
        public void SetUp()
        {
            if (!AssetDatabase.IsValidFolder(Root)) AssetDatabase.CreateFolder("Assets", "__UnityMcpTestsUi");
        }

        [TearDown]
        public void TearDown()
        {
            LogAssert.ignoreFailingMessages = false;
            foreach (var go in ScreenGeometry.FindAll<GameObject>(true))
                if (go != null && go.name.StartsWith(DocName, StringComparison.Ordinal)) UnityEngine.Object.DestroyImmediate(go);
            AssetDatabase.DeleteAsset(Root);
        }

        private static string CreateKnown(string name = "Known")
        {
            var r = Exec(("action", "create_uxml"), ("path", $"{Root}/{name}.uxml"), ("content", KnownUxml));
            AssertOk(r);
            Assert.AreEqual(true, r["valid"], MiniJSON.Serialize(r));
            return $"{Root}/{name}.uxml";
        }

        private static string CreateTheme()
        {
            var path = $"{Root}/TestTheme.tss";
            File.WriteAllText(path, UitkPanels.ThemeTemplate());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(path));
            return path;
        }

        private UIDocument SetupDoc(string uxml)
        {
            var r = Exec(("action", "setup_document"), ("name", DocName), ("uxml", uxml), ("createPanelSettings", $"{Root}/PS.asset"), ("theme", CreateTheme()), ("sortingOrder", 3.0));
            AssertOk(r);
            var go = GameObject.Find(DocName);
            Assert.IsNotNull(go);
            return go.GetComponent<UIDocument>();
        }

        private static void SkipWithoutGpu()
        {
            var reason = UitkPanels.RenderUnsupportedReason();
            if (reason != null) Assert.Ignore("render unavailable: " + reason);
        }

        private static Texture2D Decode(Dictionary<string, object> r)
        {
            var tex = new Texture2D(2, 2);
            Assert.IsTrue(tex.LoadImage(Convert.FromBase64String((string)r["image"])));
            return tex;
        }

        private static int DistinctColors(Texture2D tex) =>
            tex.GetPixels32().Select(c => (c.r << 24) | (c.g << 16) | (c.b << 8) | c.a).Distinct().Count();

        // ── create / validation ──

        [Test]
        public void CreateUxml_Template_WithUss_IsValidAndLinked()
        {
            var r = Exec(("action", "create_uxml"), ("path", $"{Root}/Menu.uxml"), ("template", "menu"), ("createUss", true));
            AssertOk(r);
            Assert.AreEqual(true, r["valid"], MiniJSON.Serialize(r));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<VisualTreeAsset>($"{Root}/Menu.uxml"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<StyleSheet>($"{Root}/Menu.uss"));
            CollectionAssert.Contains((List<object>)r["linkedStyleSheets"], $"{Root}/Menu.uss");
            StringAssert.Contains("<Style src=\"Menu.uss\" />", File.ReadAllText($"{Root}/Menu.uxml"));
            Assert.AreEqual(true, ((Dictionary<string, object>)r["uss"])["valid"]);
            foreach (var t in UitkTemplates.Names)
            {
                var rt = Exec(("action", "create_uxml"), ("path", $"{Root}/T_{t}.uxml"), ("template", t), ("createUss", true));
                Assert.AreEqual(true, rt["valid"], t + ": " + MiniJSON.Serialize(rt));
            }
        }

        [Test]
        public void CreateUxml_BadElementsAndAttributes_ReportErrorsWithDidYouMean()
        {
            LogAssert.ignoreFailingMessages = true;
            var content = "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n  <ui:Buton name=\"a\" text=\"x\" />\n  <ui:Label name=\"b\" textt=\"y\" />\n  <Style src=\"missing.uss\" />\n</ui:UXML>\n";
            var r = Exec(("action", "create_uxml"), ("path", $"{Root}/Bad.uxml"), ("content", content));
            AssertOk(r);
            Assert.AreEqual(false, r["valid"]);
            var errors = Diags(r, "errors");
            var unknownType = errors.FirstOrDefault(e => (string)e["source"] == "schema");
            Assert.IsNotNull(unknownType, MiniJSON.Serialize(r));
            Assert.AreEqual("Button", unknownType["didYouMean"]);
            Assert.AreEqual(2L, unknownType["line"]);
#if UNITY_6000_0_OR_NEWER
            // 2022.3's UXML importer accepts a missing <Style src> silently.
            Assert.IsTrue(errors.Any(e => (string)e["source"] == "importer" && ((string)e["message"]).Contains("missing.uss")), "missing Style src is an importer error");
#endif
            Assert.IsFalse(errors.Any(e => (string)e["source"] == "instantiate" && ((string)e["message"]).Contains("Buton")), "instantiate duplicate of the schema error is folded");
#if UNITY_6000_0_OR_NEWER
            // The attribute schema check finds nothing to compare against on 2022.3.
            var warnings = Diags(r, "warnings");
            var attr = warnings.FirstOrDefault(w => (string)w["source"] == "schema");
            Assert.IsNotNull(attr, MiniJSON.Serialize(r));
            Assert.AreEqual("textt", attr["attribute"]);
            Assert.AreEqual("text", attr["didYouMean"]);
#endif
        }

        [Test]
        public void CreateUxml_Malformed_IsRefusedAndNothingWritten()
        {
            var r = Exec(("action", "create_uxml"), ("path", $"{Root}/Broken.uxml"), ("content", "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n<ui:Button>\n</ui:UXML>"));
            AssertError(r, ToolErrorCodes.InvalidArgs);
            Assert.IsFalse(File.Exists($"{Root}/Broken.uxml"));
        }

        [Test]
        public void CreateUss_ReportsImporterErrorsAndWarnings()
        {
            LogAssert.ignoreFailingMessages = true;
            var r = Exec(("action", "create_uss"), ("path", $"{Root}/Bad.uss"), ("content", ".a { colr: red; }\n.b { color: #zzzzzz; }\n"));
            AssertOk(r);
            // Older importers (2022.3, 6000.0) fail the whole sheet with one generic parse
            // error instead of per-property warnings; the tool relays whichever Unity gives.
            var genericParseFailure = Diags(r, "errors").Any(e => ((string)e["message"]).Contains("An unexpected error occurred"));
            if (!genericParseFailure)
                Assert.IsTrue(Diags(r, "warnings").Any(w => ((string)w["message"]).Contains("colr") && ((string)w["message"]).Contains("color")), MiniJSON.Serialize(r));
            Assert.IsTrue(Diags(r, "errors").Any(e => e.ContainsKey("line")), MiniJSON.Serialize(r));
            Assert.AreEqual(false, r["valid"]);

            var ok = Exec(("action", "create_uss"), ("path", $"{Root}/Good"), ("content", ".a { color: red; }\n"));
            Assert.AreEqual($"{Root}/Good.uss", ok["created"], "extension appended");
            Assert.AreEqual(true, ok["valid"]);
        }

        [Test]
        public void Create_ExistingNeedsOverwriteAndConfirm_DryRunWritesNothing()
        {
            var dry = Exec(("action", "create_uss"), ("path", $"{Root}/Dry.uss"), ("template", "menu"), ("dryRun", true));
            Assert.AreEqual(true, dry["dryRun"]);
            Assert.IsFalse(File.Exists($"{Root}/Dry.uss"));

            var path = CreateKnown();
            AssertError(Exec(("action", "create_uxml"), ("path", path), ("template", "empty")), ToolErrorCodes.InvalidArgs);
            AssertError(Exec(("action", "create_uxml"), ("path", path), ("template", "empty"), ("overwrite", true)), ToolErrorCodes.ConfirmRequired);
            var r = Exec(("action", "create_uxml"), ("path", path), ("template", "empty"), ("overwrite", true), ("confirm", true));
            AssertOk(r);
            Assert.AreEqual(true, r["overwritten"]);
            StringAssert.Contains("name=\"root\"", File.ReadAllText(path));
        }

        [Test]
        public void ReadWrite_ShaGuard()
        {
            var path = CreateKnown();
            var read = Exec(("action", "read"), ("path", path));
            AssertOk(read);
            Assert.AreEqual(KnownUxml, read["content"]);
            CollectionAssert.Contains((List<object>)read["outline"], "VisualElement#root/VisualElement#row/Button#ok");
            var sha = (string)read["sha256"];

            AssertError(Exec(("action", "write"), ("path", path), ("content", KnownUxml.Replace("Hello", "Hi")), ("expectedSha256", new string('0', 64))), "SHA_MISMATCH");
            Assert.AreEqual(KnownUxml, File.ReadAllText(path));
            AssertError(Exec(("action", "write"), ("path", path), ("content", "<ui:UXML>")), ToolErrorCodes.InvalidArgs);

            var w = Exec(("action", "write"), ("path", path), ("content", KnownUxml.Replace("Hello", "Hi")), ("expectedSha256", sha));
            AssertOk(w);
            Assert.AreEqual(true, w["valid"]);
            StringAssert.Contains("text=\"Hi\"", File.ReadAllText(path));
            AssertError(Exec(("action", "write"), ("path", $"{Root}/Nope.uxml"), ("content", KnownUxml)), ToolErrorCodes.ObjectNotFound);
        }

        // ── edit_uxml / link_stylesheet ──

        [Test]
        public void EditUxml_RoundTrip_PreservesFormatting_AndIsAllOrNothing()
        {
            var path = CreateKnown();
            var r = Exec(("action", "edit_uxml"), ("path", path), ("operations", L(
                D(("op", "insert"), ("after", "#title"), ("element", D(("type", "Label"), ("name", "sub"), ("text", "Subtitle")))),
                D(("op", "set"), ("element", "#ok"), ("text", "Go"), ("addClasses", L("primary"))),
                D(("op", "move"), ("element", "#sound"), ("before", "#ok")),
                D(("op", "remove"), ("element", "#title")))));
            AssertOk(r);
            Assert.AreEqual(true, r["valid"], MiniJSON.Serialize(r));
            var expected =
                "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
                "    <ui:VisualElement name=\"root\" style=\"flex-grow: 1; padding: 10px; background-color: rgb(20, 30, 60);\">\n" +
                "        <ui:Label name=\"sub\" text=\"Subtitle\" />\n" +
                "        <ui:VisualElement name=\"row\" style=\"flex-direction: row;\">\n" +
                "            <ui:Toggle name=\"sound\" label=\"Sound\" value=\"true\" />\n" +
                "            <ui:Button name=\"ok\" text=\"Go\" style=\"width: 100px; height: 30px;\" class=\"primary\" />\n" +
                "        </ui:VisualElement>\n" +
                "    </ui:VisualElement>\n" +
                "</ui:UXML>\n";
            Assert.AreEqual(expected, File.ReadAllText(path));

            var before = File.ReadAllText(path);
            var bad = Exec(("action", "edit_uxml"), ("path", path), ("operations", L(
                D(("op", "remove"), ("element", "#sub")),
                D(("op", "set"), ("element", "#does-not-exist"), ("text", "x")))));
            AssertError(bad, ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(1L, bad["opIndex"]);
            Assert.AreEqual(before, File.ReadAllText(path), "a failing op leaves the file untouched");

            var tree = Exec(("action", "get_visual_tree"), ("path", path), ("includeStyles", false));
            AssertOk(tree);
            var rows = ((List<object>)tree["elements"]).Cast<Dictionary<string, object>>().ToList();
            var ok = rows.First(e => (string)e["path"] == "VisualElement#root/VisualElement#row/Button#ok");
            Assert.AreEqual("Go", ok["text"]);
            CollectionAssert.Contains((List<object>)ok["classes"], "primary");
        }

        [Test]
        public void LinkStylesheet_OnUxml_AddsAndRemovesStyle()
        {
            var path = CreateKnown();
            AssertOk(Exec(("action", "create_uss"), ("path", $"{Root}/Extra.uss"), ("content", ".big { color: red; }\n")));
            var r = Exec(("action", "link_stylesheet"), ("path", path), ("uss", $"{Root}/Extra.uss"));
            AssertOk(r);
            Assert.AreEqual(true, r["linked"]);
            StringAssert.Contains("<Style src=\"Extra.uss\" />", File.ReadAllText(path));
            Assert.AreEqual(false, Exec(("action", "link_stylesheet"), ("path", path), ("uss", $"{Root}/Extra.uss"))["linked"], "idempotent");
            var u = Exec(("action", "link_stylesheet"), ("path", path), ("uss", $"{Root}/Extra.uss"), ("remove", true));
            Assert.AreEqual(true, u["unlinked"]);
            Assert.AreEqual(KnownUxml, File.ReadAllText(path), "unlink restores the original text");
        }

        // ── get_visual_tree of a UXML ──

        [Test]
        public void GetVisualTree_OfUxml_TypesTextStylesDepthPaging()
        {
            var path = CreateKnown();
            var r = Exec(("action", "get_visual_tree"), ("path", path), ("width", 800.0), ("height", 600.0));
            AssertOk(r);
            Assert.AreEqual("uxml", r["source"]);
            var rows = ((List<object>)r["elements"]).Cast<Dictionary<string, object>>().ToList();
            var root = rows[0];
            Assert.AreEqual("VisualElement#root", root["path"]);
            Assert.AreEqual(0L, root["depth"]);
            var rootStyle = (Dictionary<string, object>)root["style"];
            Assert.AreEqual(800.0, (double)rootStyle["width"], 0.6);
            Assert.AreEqual("#141E3C", rootStyle["backgroundColor"]);

            var title = rows.First(e => (string)e["path"] == "VisualElement#root/Label#title");
            Assert.AreEqual("Label", title["type"]);
            Assert.AreEqual("Hello", title["text"]);
            CollectionAssert.Contains((List<object>)title["classes"], "big");
            Assert.AreEqual(40.0, (double)((Dictionary<string, object>)title["style"])["fontSize"], 0.01);

            var ok = rows.First(e => (string)e["path"] == "VisualElement#root/VisualElement#row/Button#ok");
            Assert.AreEqual("OK", ok["text"]);
            Assert.AreEqual(100.0, (double)((Dictionary<string, object>)ok["rect"])["width"], 0.6);
            var sound = rows.First(e => (string)e["path"] == "VisualElement#root/VisualElement#row/Toggle#sound");
            Assert.AreEqual(true, sound["value"]);
            Assert.AreEqual("Sound", sound["label"]);
            Assert.AreEqual("row", ((Dictionary<string, object>)rows.First(e => (string)e["path"] == "VisualElement#root/VisualElement#row")["style"])["flexDirection"]);

            var shallow = Exec(("action", "get_visual_tree"), ("path", path), ("depth", 1.0));
            var srows = ((List<object>)shallow["elements"]).Cast<Dictionary<string, object>>().ToList();
            Assert.IsTrue(srows.All(e => (long)e["depth"] <= 1));
            Assert.AreEqual(2L, srows.First(e => (string)e["path"] == "VisualElement#root/VisualElement#row")["childrenOmitted"]);

            var page = Exec(("action", "get_visual_tree"), ("path", path), ("limit", 2.0), ("offset", 1.0));
            Assert.AreEqual(2L, page["count"]);
            Assert.AreEqual(true, page["hasMore"]);
            Assert.AreEqual("VisualElement#root/Label#title", ((Dictionary<string, object>)((List<object>)page["elements"])[0])["path"]);

            var sub = Exec(("action", "get_visual_tree"), ("path", path), ("element", "#row"), ("depth", 0.0));
            var subRows = ((List<object>)sub["elements"]).Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual(1, subRows.Count);
            Assert.AreEqual("VisualElement#root/VisualElement#row", subRows[0]["path"]);
        }

        // ── render ──

        [Test]
        public void Render_Uxml_ProducesNonUniformPngOfRequestedSize()
        {
            SkipWithoutGpu();
            var path = CreateKnown();
            var r = Exec(("action", "render"), ("path", path), ("width", 320.0), ("height", 200.0));
            AssertOk(r);
            Assert.AreEqual(320, r["width"]);
            Assert.AreEqual(200, r["height"]);
            Assert.AreEqual(false, r["uniform"]);
            var tex = Decode(r);
            try
            {
                Assert.AreEqual(320, tex.width);
                Assert.AreEqual(200, tex.height);
                Assert.Greater(DistinctColors(tex), 8, "text and controls produce many colors");
                // Top-left is the root background rgb(20,30,60); orientation is top-down.
                var px = tex.GetPixel(2, tex.height - 3);
                Assert.AreEqual(20f / 255f, px.r, 0.03f);
                Assert.AreEqual(60f / 255f, px.b, 0.03f);
            }
            finally { UnityEngine.Object.DestroyImmediate(tex); }

            var empty = Exec(("action", "create_uxml"), ("path", $"{Root}/Empty.uxml"), ("content", "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n</ui:UXML>\n"));
            AssertOk(empty);
            var blank = Exec(("action", "render"), ("path", $"{Root}/Empty.uxml"), ("width", 64.0), ("height", 64.0));
            Assert.AreEqual(true, blank["uniform"]);
            Assert.IsTrue(blank.ContainsKey("warning"));
        }

        [Test]
        public void Render_DoesNotCreateAThemeAsset()
        {
            SkipWithoutGpu();
            var path = CreateKnown();
            var before = AssetDatabase.FindAssets("t:ThemeStyleSheet").Length;
            AssertOk(Exec(("action", "render"), ("path", path), ("width", 64.0), ("height", 64.0)));
            Assert.AreEqual(before, AssetDatabase.FindAssets("t:ThemeStyleSheet").Length);
        }

        // ── live document ──

        [Test]
        public void SetupDocument_ThenLiveTree_Modify_LinkAndRender()
        {
            var path = CreateKnown();
            var doc = SetupDoc(path);
            Assert.AreEqual($"{Root}/PS.asset", AssetDatabase.GetAssetPath(doc.panelSettings));
            Assert.AreEqual($"{Root}/TestTheme.tss", AssetDatabase.GetAssetPath(doc.panelSettings.themeStyleSheet));
            Assert.AreEqual(3f, doc.sortingOrder);
            Assert.AreEqual(path, AssetDatabase.GetAssetPath(doc.visualTreeAsset));
            Assert.IsNotNull(doc.rootVisualElement.Q<Button>("ok"));

            var tree = Exec(("action", "get_visual_tree"), ("target", "/" + DocName));
            AssertOk(tree);
            Assert.AreEqual("document", tree["source"]);
            Assert.IsTrue(((List<object>)tree["elements"]).Cast<Dictionary<string, object>>().Any(e => (string)e["path"] == "VisualElement#root/VisualElement#row/Button#ok"));

            var m = Exec(("action", "modify_element"), ("target", "/" + DocName), ("element", "#ok"),
                ("set", D(("text", "Go"), ("addClasses", L("primary")), ("style", D(("width", 150), ("background-color", "#FF0000"))), ("enabled", false))));
            AssertOk(m);
            var btn = doc.rootVisualElement.Q<Button>("ok");
            Assert.AreEqual("Go", btn.text);
            Assert.IsTrue(btn.ClassListContains("primary"));
            Assert.AreEqual(150f, btn.style.width.value.value);
            Assert.IsFalse(btn.enabledSelf);

            AssertError(Exec(("action", "modify_element"), ("target", "/" + DocName), ("element", "#ok"), ("set", D(("style", D(("colr", "red")))))), ToolErrorCodes.InvalidArgs);
            AssertError(Exec(("action", "modify_element"), ("target", "/" + DocName), ("element", "VisualElement"), ("set", D(("visible", false)))), ToolErrorCodes.InvalidArgs);
            AssertError(Exec(("action", "modify_element"), ("target", "/" + DocName), ("element", "#nope"), ("set", D(("visible", false)))), ToolErrorCodes.ObjectNotFound);
            var all = Exec(("action", "modify_element"), ("target", "/" + DocName), ("element", "Label#title"), ("all", true), ("set", D(("addClass", "x"))));
            AssertOk(all);

            AssertOk(Exec(("action", "create_uss"), ("path", $"{Root}/Live.uss"), ("content", ".big { color: red; }\n")));
            var link = Exec(("action", "link_stylesheet"), ("target", "/" + DocName), ("uss", $"{Root}/Live.uss"));
            AssertOk(link);
            Assert.IsTrue(doc.rootVisualElement.styleSheets.Contains(AssetDatabase.LoadAssetAtPath<StyleSheet>($"{Root}/Live.uss")));

            if (UitkPanels.RenderUnsupportedReason() == null)
            {
                var r = Exec(("action", "render"), ("target", "/" + DocName), ("width", 256.0), ("height", 144.0));
                AssertOk(r);
                Assert.AreEqual("document", r["source"]);
                var tex = Decode(r);
                try
                {
                    Assert.AreEqual(256, tex.width);
                    Assert.AreEqual(144, tex.height);
                    Assert.Greater(DistinctColors(tex), 4);
                }
                finally { UnityEngine.Object.DestroyImmediate(tex); }
                Assert.IsNull(doc.panelSettings.targetTexture, "the panel's target is restored after the render");
            }
        }

        [Test]
        public void SetupDocument_IsOneUndoStep()
        {
            var path = CreateKnown();
            SetupDoc(path);
            Assert.IsNotNull(GameObject.Find(DocName));
            Undo.PerformUndo();
            Assert.IsNull(GameObject.Find(DocName), "Ctrl+Z removes the created GameObject");
        }

        [Test]
        public void LiveActions_WithoutDocument_AreStructuredErrors()
        {
            foreach (var d in ScreenGeometry.FindAll<UIDocument>())
                if (d.isActiveAndEnabled) Assert.Ignore("the open scene already has an active UIDocument");
            AssertError(Exec(("action", "get_visual_tree")), ToolErrorCodes.ObjectNotFound);
            var go = new GameObject(DocName + "_plain");
            AssertError(Exec(("action", "modify_element"), ("target", "/" + go.name), ("element", "#x"), ("set", D(("text", "y")))), ToolErrorCodes.ObjectNotFound);
        }

        // ── review / QA regressions ──

        [Test]
        public void SetupDocument_InvalidSettings_ApplyNothing_TheThemeIncluded()
        {
            var uxml = CreateKnown();
            var doc = SetupDoc(uxml);
            var ps = doc.panelSettings;
            var themeBefore = ps.themeStyleSheet;
            var resolutionBefore = ps.referenceResolution;
            var otherTheme = $"{Root}/Other.tss";
            File.WriteAllText(otherTheme, UitkPanels.ThemeTemplate());
            AssetDatabase.ImportAsset(otherTheme, ImportAssetOptions.ForceSynchronousImport);

            var bad = Exec(("action", "setup_document"), ("target", "/" + DocName), ("panelSettings", AssetDatabase.GetAssetPath(ps)), ("theme", otherTheme), ("referenceResolution", "big"));
            AssertError(bad, ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(themeBefore, ps.themeStyleSheet, "the theme is not applied before the settings are validated");
            Assert.AreEqual(resolutionBefore, ps.referenceResolution);
            AssertError(Exec(("action", "setup_document"), ("name", DocName + "_new"), ("panelSettings", AssetDatabase.GetAssetPath(ps)), ("match", "half")), ToolErrorCodes.InvalidArgs);
            Assert.IsNull(GameObject.Find(DocName + "_new"), "no GameObject left behind");

            // A valid change: the PanelSettings edit and the scene changes are one undo step.
            Undo.IncrementCurrentGroup();
            AssertOk(Exec(("action", "setup_document"), ("name", DocName + "_second"), ("panelSettings", AssetDatabase.GetAssetPath(ps)), ("theme", otherTheme)));
            Assert.AreEqual(AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(otherTheme), ps.themeStyleSheet);
            Assert.IsNotNull(GameObject.Find(DocName + "_second"));
            Undo.PerformUndo();
            Assert.IsNull(GameObject.Find(DocName + "_second"));
            Assert.AreEqual(themeBefore, ps.themeStyleSheet, "the theme change is in the same Ctrl+Z step");
        }

        [Test]
        public void SetupDocument_ForeignAssetAtTheDefaultPanelSettingsPath_IsNotReplaced()
        {
            var previousRoot = ProjectPathResolver.AuthoringRoot;
            var root = $"{Root}/Sandbox";
            AssetDatabase.CreateFolder(Root, "Sandbox");
            AssetDatabase.CreateFolder(root, "UI");
            var foreign = $"{root}/UI/PanelSettings.asset";
            var material = new Material(Shader.Find("Hidden/InternalErrorShader") ?? Shader.Find("Unlit/Color"));
            AssetDatabase.CreateAsset(material, foreign);
            ProjectPathResolver.TrySetAuthoringRoot(root, out _);
            try
            {
                var r = Exec(("action", "setup_document"), ("name", DocName + "_foreign"));
                if (UitkPanels.FindProjectPanelSettings() != null)
                {
                    // The project already has a PanelSettings to reuse: the default path is never touched.
                    AssertOk(r);
                }
                else
                {
                    AssertError(r, ToolErrorCodes.InvalidArgs);
                    Assert.AreEqual(true, r["exists"]);
                    AssertError(Exec(("action", "setup_document"), ("name", DocName + "_foreign"), ("overwrite", true)), ToolErrorCodes.ConfirmRequired);
                    Assert.IsNull(GameObject.Find(DocName + "_foreign"));
                }
                Assert.IsInstanceOf<Material>(AssetDatabase.LoadMainAssetAtPath(foreign), "the foreign asset is not silently replaced");
            }
            finally
            {
                ProjectPathResolver.TrySetAuthoringRoot(previousRoot, out _);
            }
        }
    }
}

#endif
