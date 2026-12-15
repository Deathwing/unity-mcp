#if UNITY_EDITOR && UNITY_MCP_HAS_UITK
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class ToolkitTraceTests
    {
        int invoked;
        void Activate() => invoked++;
        void Capture(ClickEvent evt) => invoked++;
        void Bubble(ClickEvent evt, string data) => invoked++;

        [Test]
        public void ReadsBothPhasesAndActivationWithoutCallingCodeOrExposingValues()
        {
            var root = new VisualElement();
            var button = new Button(Activate) { name = "continue", text = "private caption" };
            root.Add(button);
            root.RegisterCallback<ClickEvent>(Capture, TrickleDown.TrickleDown);
            root.RegisterCallback<ClickEvent, string>(Bubble, "private data");
            var args = new Map { ["name"] = "continue" };
            Assert.AreEqual("notRequested", ToolkitTraceTools.Inspect(root, root, args)["registrations"]);
            args["includeRuntime"] = true;
            var trace = ToolkitTraceTools.Inspect(root, root, args);
            var snapshot = (Map)trace["registrations"];
            var entries = ((List<object>)snapshot["entries"]).Cast<Map>().ToArray();
            Assert.AreEqual("snapshot", snapshot["status"]);
            Assert.IsTrue(entries.Any(x => (string)x["method"] == "Activate" && (int)x["routeIndex"] == 0 &&
                (string)x["event"] == "clicked"));
            Assert.IsTrue(entries.Any(x => (string)x["method"] == "Capture" && (int)x["routeIndex"] == 1 &&
                (string)x["event"] == "ClickEvent" && (string)x["phase"] == "trickleDown"));
            Assert.IsTrue(entries.Any(x => (string)x["method"] == "Bubble" && (string)x["phase"] == "bubbleUp"));
            Assert.AreEqual("unknown", trace["execution"]);
            Assert.Zero(invoked);
            Assert.IsFalse(((Map)((List<object>)trace["route"])[0]).ContainsKey("text"));
            Assert.IsFalse(entries.Any(x => x.Values.Contains("private data")));
        }

        [Test]
        public void RejectsAmbiguityMissingCoordinatesAndIncompleteSearch()
        {
            var root = new VisualElement();
            root.Add(new VisualElement { name = "same" });
            root.Add(new VisualElement { name = "same" });
            var args = new Map { ["name"] = "same" };
            Assert.AreEqual("AMBIGUOUS_CONTROL", ToolkitTraceTools.Inspect(root, root, args)["code"]);
            Assert.IsTrue(ToolkitTraceTools.Inspect(root, root, new Map { ["panelY"] = 1 }).ContainsKey("error"));
            var node = root;
            for (int i = 0; i < 65; i++)
            {
                var next = new VisualElement();
                node.Add(next);
                node = next;
            }
            Assert.AreEqual("CONTROL_SEARCH_INCOMPLETE", ToolkitTraceTools.Inspect(root, root, args)["code"]);
        }

        [Test]
        public void CapsMulticastHandlers()
        {
            var button = new Button { name = "submit" };
            for (int i = 0; i < 40; i++) button.clicked += Activate;
            var result = ToolkitTraceTools.Inspect(button, button, new Map { ["name"] = "submit", ["includeRuntime"] = true });
            var snapshot = (Map)result["registrations"];
            Assert.AreEqual(32, ((List<object>)snapshot["entries"]).Count);
            Assert.AreEqual(true, snapshot["truncated"]);
            Assert.Zero(invoked);
        }

        [Test]
        public void DuplicateDocumentNamesAndPathsRequireAnId()
        {
            const string name = "DuplicateToolkitTraceDocument";
            var a = new GameObject(name, typeof(UIDocument));
            var b = new GameObject(name, typeof(UIDocument));
            try
            {
                foreach (string target in new[] { name, "/" + name })
                {
                    var error = (Map)ToolkitTraceTools.Trace(new Map { ["target"] = target, ["name"] = "play" });
                    Assert.AreEqual("AMBIGUOUS_DOCUMENT", error["code"]);
                    var candidates = ((List<object>)error["candidates"]).Cast<Map>();
                    CollectionAssert.AreEquivalent(new[] { ToolRegistry.GetObjectId(a), ToolRegistry.GetObjectId(b) },
                        candidates.Select(c => (string)c["instanceId"]));
                }
            }
            finally
            {
                Object.DestroyImmediate(a);
                Object.DestroyImmediate(b);
            }
        }

        [TestCase("ignored")]
        [TestCase("hidden")]
        [TestCase("clipped")]
        public void BackgroundBehindUnpickableLeafIsNotABlocker(string mode)
        {
            var settings = ScriptableObject.CreateInstance<PanelSettings>();
            var go = new GameObject("TracePanelBackground", typeof(UIDocument));
            try
            {
                var doc = go.GetComponent<UIDocument>();
                doc.panelSettings = settings;
                var root = doc.rootVisualElement;
                var panel = root?.panel;
                if (panel == null) Assert.Ignore("No live panel in this Editor.");
                panel.visualTree.style.width = 800;
                panel.visualTree.style.height = 600;
                var background = new VisualElement { name = "background" };
                var viewport = new VisualElement { pickingMode = PickingMode.Ignore };
                var leaf = new VisualElement { name = "leaf" };
                foreach (var e in new[] { background, viewport, leaf })
                {
                    e.style.position = Position.Absolute;
                    e.style.left = e.style.top = 0;
                    e.style.width = e.style.height = 200;
                }
                root.Add(background);
                root.Add(viewport);
                viewport.Add(leaf);
                if (mode == "ignored") leaf.pickingMode = PickingMode.Ignore;
                if (mode == "hidden") leaf.style.visibility = Visibility.Hidden;
                if (mode == "clipped")
                {
                    viewport.style.overflow = Overflow.Hidden;
                    viewport.style.width = 20;
                }
                panel.GetType().GetMethod("ValidateLayout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(panel, null);
                var p = leaf.worldBound.center;
                Assert.IsTrue(background.worldBound.Contains(p));
                var trace = ToolkitTraceTools.Inspect(panel.visualTree, root,
                    new Map { ["name"] = "leaf", ["panelX"] = p.x, ["panelY"] = p.y });
                var hit = (Map)trace["hitTest"];
                Assert.AreEqual("background", ((Map)((List<object>)hit["hits"])[0])["name"]);
                Assert.AreEqual(true, hit["intendedBoundsContainPoint"]);
                Assert.AreEqual(false, hit["intendedPickableAtPoint"]);
                Assert.AreEqual(false, hit["intendedSubtreeHit"]);
                Assert.AreEqual(false, hit["possibleBlocker"]);
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(settings);
            }
        }

        [Test]
        public void SharedPanelOverlayCoversNamedElementUntilIgnored()
        {
            var settings = ScriptableObject.CreateInstance<PanelSettings>();
            var go = new GameObject("ToolkitTracePanel", typeof(UIDocument));
            try
            {
                var doc = go.GetComponent<UIDocument>();
                doc.panelSettings = settings;
                var panel = doc.rootVisualElement?.panel;
                if (panel == null) Assert.Ignore("No live panel in this Editor.");
                panel.visualTree.style.width = 800;
                panel.visualTree.style.height = 600;
                var control = new VisualElement { name = "play" };
                control.SetEnabled(false);
                var overlay = new VisualElement { name = "shield" };
                foreach (var e in new[] { control, overlay })
                {
                    e.style.position = Position.Absolute;
                    e.style.left = e.style.top = 0;
                    e.style.width = e.style.height = 200;
                }
                doc.rootVisualElement.Add(control);
                panel.visualTree.Add(overlay);
                panel.GetType().GetMethod("ValidateLayout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(panel, null);
                Assert.Greater(control.worldBound.width, 1);
                var args = new Map { ["target"] = ObjectRefResolver.Describe(go), ["name"] = "play",
                    ["panelX"] = control.worldBound.center.x, ["panelY"] = control.worldBound.center.y };
                var trace = (Map)ToolkitTraceTools.Trace(args);
                Assert.AreEqual(ToolRegistry.GetObjectId(go), ((Map)trace["document"])["instanceId"]);
                var hit = (Map)trace["hitTest"];
                Assert.AreEqual(true, hit["possibleBlocker"]);
                Assert.AreEqual(false, hit["topInDocument"]);
                Assert.AreEqual(false, ((Map)((List<object>)trace["route"])[0])["enabledSelf"]);
                overlay.pickingMode = PickingMode.Ignore;
                hit = (Map)((Map)ToolkitTraceTools.Trace(args))["hitTest"];
                Assert.AreEqual(true, hit["topWithinIntended"]);
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(settings);
            }
        }
    }
}
#endif
