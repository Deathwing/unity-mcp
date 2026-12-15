#if UNITY_EDITOR && UNITY_MCP_HAS_UITK
using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using UnityMCP.ScreenFlows;

namespace UnityMCP.Tests
{
    public sealed class ScreenFlowTests
    {
        const string Layout = @"{""start"":""hud"",""pages"":[
            {""id"":""hud"",""title"":""Clock"",""controls"":[{""id"":""time"",""label"":""Time"",""binding"":""clock""},{""id"":""pause"",""label"":""Pause"",""to"":""pause""}]},
            {""id"":""pause"",""title"":""Pause"",""controls"":[{""id"":""settings"",""label"":""Settings"",""to"":""settings""}]},
            {""id"":""settings"",""title"":""Settings"",""controls"":[{""id"":""back"",""label"":""Return"",""command"":""back""}]}]}";

        [Test]
        public void NavigatorReturnsToTheSameControlAfterNestedMenus()
        {
            var nav = new ScreenNavigator(JsonUtility.FromJson<FlowLayout>(Layout));
            nav.RememberFocus("pause");
            nav.Navigate("pause");
            nav.RememberFocus("settings");
            nav.Navigate("settings");
            Assert.That(nav.Back(), Is.True);
            Assert.That(nav.FocusId, Is.EqualTo("settings"));
            nav.Back();
            Assert.That(nav.Current.id, Is.EqualTo("hud"));
            Assert.That(nav.FocusId, Is.EqualTo("pause"));
            Assert.That(nav.Back(), Is.False);
        }

        [Test]
        public void InspectorReportsOnlyFocusableControlsAndRejectsBrokenLinks()
        {
            var args = new Dictionary<string, object> { ["action"] = "inspect", ["layout"] = MiniJSON.Deserialize(Layout) };
            var result = (Dictionary<string, object>)ScreenFlowTools.Run(args);
            var focus = (Dictionary<string, object>)result["focusOrder"];
            CollectionAssert.AreEqual(new[] { "pause" }, (string[])focus["hud"]);
            var broken = JsonUtility.FromJson<FlowLayout>(Layout);
            broken.pages[0].controls[1].to = "missing";
            Assert.Throws<ArgumentException>(() => new ScreenNavigator(broken));
        }

        [Test, Category("WritesProjectAssets")]
        public void GenerateUsesReviewedInputsAndPreservesDesignerEdits()
        {
            string previous = ProjectPathResolver.AuthoringRoot;
            string name = "FlowTests_" + Guid.NewGuid().ToString("N");
            string folder = "Assets/" + name;
            AssetDatabase.CreateFolder("Assets", name);
            string path = folder + "/Clock.asset";
            try
            {
                ProjectPathResolver.TrySetAuthoringRoot(folder, out _);
                var args = new Dictionary<string, object> { ["action"] = "preview", ["output"] = path, ["layout"] = MiniJSON.Deserialize(Layout) };
                var preview = (Dictionary<string, object>)ScreenFlowTools.Run(args);
                Assert.That(preview["status"], Is.EqualTo("create"));
                Assert.That(AssetDatabase.LoadAssetAtPath<ScreenFlowDefinition>(path), Is.Null);
                args["action"] = "generate";
                args["expectedPlanHash"] = "stale";
                Assert.That(((Dictionary<string, object>)ScreenFlowTools.Run(args)).ContainsKey("error"), Is.True);
                args["expectedPlanHash"] = preview["planHash"];
                Assert.That(((Dictionary<string, object>)ScreenFlowTools.Run(args))["status"], Is.EqualTo("created"));
                var saved = AssetDatabase.LoadAssetAtPath<ScreenFlowDefinition>(path);
                Assert.That(saved.Open().Current.id, Is.EqualTo("hud"));
                saved.layout.pages[0].title = "Designer title";
                Assert.That(((Dictionary<string, object>)ScreenFlowTools.Run(args)).ContainsKey("error"), Is.True);
                Assert.That(saved.layout.pages[0].title, Is.EqualTo("Designer title"));
            }
            finally
            {
                ProjectPathResolver.TrySetAuthoringRoot(previous, out _);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [TestCase(360, 800, 0, 30, 360, 750)]
        [TestCase(1920, 1080, 90, 0, 1740, 1080)]
        public void SafeAreaConvertsBottomLeftPixelsToTopLeftPanelInsets(int width, int height, int x, int y, int w, int h)
        {
            var root = new VisualElement();
            ScreenFocus.SafeArea(root, new Rect(x, y, w, h), width, height);
            Assert.That(root.style.left.value.value, Is.EqualTo(x * 100f / width).Within(.001));
            Assert.That(root.style.right.value.value, Is.EqualTo((width - x - w) * 100f / width).Within(.001));
            Assert.That(root.style.top.value.value, Is.EqualTo((height - y - h) * 100f / height).Within(.001));
            Assert.That(root.style.bottom.value.value, Is.EqualTo(y * 100f / height).Within(.001));
        }
    }
}
#endif
