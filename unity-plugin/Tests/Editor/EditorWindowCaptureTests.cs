// EditorWindowCaptureTests — capture_editor_window: window matching tiers,
// grab-rect math, blank detection, and a real list + capture of a test window
// that paints two solid colours (needs a GPU device; batch mode editors have
// no window back buffers, so the capture assertions are skipped there when
// the editor reports the capture as unavailable or blank).

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;
using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    public class EditorWindowCaptureTests
    {
        private static EditorWindowCapture.Candidate C(string type, string full, string title) =>
            new EditorWindowCapture.Candidate { Type = type, FullType = full, Title = title };

        private static readonly List<EditorWindowCapture.Candidate> Windows = new List<EditorWindowCapture.Candidate>
        {
            C("InspectorWindow", "UnityEditor.InspectorWindow", "Inspector"),
            C("ConsoleWindow", "UnityEditor.ConsoleWindow", "Console"),
            C("HierarchyWindow", "Unity.Hierarchy.Editor.HierarchyWindow", "Hierarchy"),
            C("SceneHierarchyWindow", "UnityEditor.SceneHierarchyWindow", "Hierarchy"),
            C("ProjectBrowser", "UnityEditor.ProjectBrowser", "Project"),
            C("InspectorWindow", "UnityEditor.InspectorWindow", "Inspector"),
            C("MyToolWindow", "Acme.MyToolWindow", "Level Tool"),
        };

        [TestCase("UnityEditor.ConsoleWindow", "fullType", new[] { 1 })]
        [TestCase("consolewindow", "type", new[] { 1 })]
        [TestCase("Inspector", "title", new[] { 0, 5 })]
        [TestCase("Hierarchy", "title", new[] { 2, 3 })]
        [TestCase("MyTool", "bareName", new[] { 6 })]
        [TestCase("Inspector Window", "bareName", new[] { 0, 5 })]
        [TestCase("level", "contains", new[] { 6 })]
        [TestCase("browser", "contains", new[] { 4 })]
        public void Match_PicksTheBestTier(string query, string tier, int[] expected)
        {
            var hits = EditorWindowCapture.Match(Windows, query, out var gotTier);
            Assert.AreEqual(tier, gotTier);
            CollectionAssert.AreEqual(expected, hits);
        }

        [TestCase("")]
        [TestCase("Animator")]
        [TestCase("ab")]
        public void Match_NothingForUnknownOrTooShort(string query)
        {
            Assert.IsEmpty(EditorWindowCapture.Match(Windows, query, out var tier));
            Assert.IsNull(tier);
        }

        [Test]
        public void GrabRect_ContentIsBottomLeftOfTheView()
        {
            Assert.AreEqual(new Rect(0, 0, 704, 1264), EditorWindowCapture.GrabRect(705, 1290, 704, 1264, false));
            Assert.AreEqual(new Rect(0, 0, 705, 1290), EditorWindowCapture.GrabRect(705, 1290, 704, 1264, true), "includeTab = whole view");
            Assert.AreEqual(new Rect(0, 0, 705, 1290), EditorWindowCapture.GrabRect(705, 1290, 0, 0, false), "unknown content size = whole view");
            Assert.AreEqual(new Rect(0, 0, 100, 50), EditorWindowCapture.GrabRect(100, 50, 300, 300, false), "clamped to the view");
        }

        [Test]
        public void IsUniform_DetectsBlankImages()
        {
            var blank = Enumerable.Repeat(new Color32(20, 20, 20, 255), 64 * 32).ToArray();
            Assert.IsTrue(EditorWindowCapture.IsUniform(blank, 64, 32));
            var busy = (Color32[])blank.Clone();
            busy[64 * 31 + 63] = new Color32(200, 0, 0, 255); // the last sampled pixel
            Assert.IsFalse(EditorWindowCapture.IsUniform(busy, 64, 32));
            Assert.IsTrue(EditorWindowCapture.IsUniform(null, 0, 0));
        }

        [Test]
        public void StripWindowSuffix()
        {
            Assert.AreEqual("Console", EditorWindowCapture.StripWindowSuffix("ConsoleWindow"));
            Assert.AreEqual("Inspector", EditorWindowCapture.StripWindowSuffix("Inspector Window"));
            Assert.AreEqual("Window", EditorWindowCapture.StripWindowSuffix("Window"));
        }

        // ─── PrintWindow fallback: which native window ───────────

        private const uint Pid = 4242;

        private static EditorWindowCapture.NativeWindowRecord Win(long handle, uint pid, string title, int x, int y, int w, int h,
            bool visible = true, bool minimized = false, string cls = "UnityContainerWndClass", int frame = 8, int caption = 30) =>
            new EditorWindowCapture.NativeWindowRecord
            {
                Handle = handle, ProcessId = pid, Title = title, ClassName = cls, Visible = visible, Minimized = minimized,
                ClientX = x, ClientY = y, ClientW = w, ClientH = h,
                OuterX = x - frame, OuterY = y - caption, OuterW = w + 2 * frame, OuterH = h + caption + frame,
            };

        private static EditorWindowCapture.NativeWindowTarget Target(int px, int py, int rx, int ry, int rw, int rh, bool isMain, params string[] titles) =>
            new EditorWindowCapture.NativeWindowTarget
            {
                ProcessId = Pid, PointX = px, PointY = py, IsMain = isMain, Titles = titles,
                HasContainerRect = rw > 0, RectX = rx, RectY = ry, RectW = rw, RectH = rh,
            };

        [Test]
        public void PickNativeWindow_DockedView_IgnoresAnOverlappingFloatingWindow()
        {
            var windows = new List<EditorWindowCapture.NativeWindowRecord>
            {
                Win(1, Pid, "MyProject - SampleScene - Windows - Unity 6000.0.30f1 <DX11>", 0, 0, 1920, 1080),
                Win(2, Pid, "Console", 500, 300, 400, 300),          // floating window over the docked Inspector
                Win(3, 999, "Other App", 450, 250, 200, 200, cls: "Chrome_WidgetWin_1"), // another process on top
            };
            // Docked Inspector centred at (600, 400), main container = full screen.
            var pick = EditorWindowCapture.PickNativeWindow(windows, Target(600, 400, 0, 0, 1920, 1080, true, "Inspector", null), out var why);
            Assert.AreEqual(0, pick, why);

            // Container rect skewed by window chrome: identity (main-window caption) decides, not the smaller overlapping window.
            pick = EditorWindowCapture.PickNativeWindow(windows, Target(600, 400, 100, 100, 800, 600, true, "Inspector"), out why);
            Assert.AreEqual(0, pick, why);
        }

        [Test]
        public void PickNativeWindow_FloatingView_PicksItsOwnContainer_ByRectThenTitle()
        {
            var windows = new List<EditorWindowCapture.NativeWindowRecord>
            {
                Win(1, Pid, "MyProject - Unity", 0, 0, 1920, 1080),
                Win(2, Pid, "Console", 500, 300, 400, 300),
                Win(3, Pid, "Inspector", 520, 320, 400, 300),       // another floating window overlapping the Console
            };
            // Floating Console: container rect matches window 2 (ContainerWindow.position = outer rect here).
            var t = Target(700, 450, 492, 270, 416, 338, false, "Console");
            Assert.AreEqual(1, EditorWindowCapture.PickNativeWindow(windows, t, out var why), why);

            // Without a container rect the title decides among the windows covering the point.
            var noRect = Target(700, 450, 0, 0, 0, 0, false, "Console");
            Assert.AreEqual(1, EditorWindowCapture.PickNativeWindow(windows, noRect, out why), why);
        }

        [Test]
        public void PickNativeWindow_RefusesRatherThanGuessing()
        {
            var windows = new List<EditorWindowCapture.NativeWindowRecord>
            {
                Win(1, Pid, "MyProject - Unity", 0, 0, 1920, 1080, minimized: true),
                Win(2, Pid, "Console", 500, 300, 400, 300),
            };
            // The target container (main window) is minimized; only an unrelated floating window covers the point.
            var pick = EditorWindowCapture.PickNativeWindow(windows, Target(600, 400, 0, 0, 1920, 1080, true, "Inspector"), out var why);
            Assert.AreEqual(-1, pick);
            StringAssert.Contains("container", why);

            Assert.AreEqual(-1, EditorWindowCapture.PickNativeWindow(new List<EditorWindowCapture.NativeWindowRecord> { windows[0] },
                Target(600, 400, 0, 0, 1920, 1080, true), out why));
            StringAssert.Contains("minimized", why);

            Assert.AreEqual(-1, EditorWindowCapture.PickNativeWindow(new List<EditorWindowCapture.NativeWindowRecord>
            {
                Win(9, 999, "Inspector", 0, 0, 1920, 1080),       // right rect and title, wrong process
            }, Target(600, 400, 0, 0, 1920, 1080, true, "Inspector"), out why));
        }

        // ─── Live window ─────────────────────────────────────────

        private McpCaptureTestWindow _window;

        [TearDown]
        public void TearDown()
        {
            if (_window != null) _window.Close();
            _window = null;
        }

        private static Dictionary<string, object> Call(params object[] kv)
        {
            var args = new Dictionary<string, object>();
            for (var i = 0; i + 1 < kv.Length; i += 2) args[(string)kv[i]] = kv[i + 1];
            var result = ToolRegistry.Execute("capture_editor_window", args) as Dictionary<string, object>;
            Assert.IsNotNull(result);
            return result;
        }

        [Test]
        public void ListAndMissingWindow_WorkWithoutAView()
        {
            var list = Call("list", true);
            Assert.AreEqual(((List<object>)list["windows"]).Count, list["count"]);
            var missing = Call("window", "UnityMCP_Missing_Window_" + Guid.NewGuid().ToString("N"));
            Assert.AreEqual("OBJECT_NOT_FOUND", missing["code"]);
        }

        [UnityTest]
        public IEnumerator ListAndCapture_TestWindow()
        {
            // Unity 2022.3 logs an error in ShowUtility itself with -nographics,
            // before a back-buffer availability check can run.
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore("The live utility window needs a graphics device.");

            _window = ScriptableObject.CreateInstance<McpCaptureTestWindow>();
            _window.titleContent = new GUIContent("MCP Capture Test");
            _window.ShowUtility();
            _window.position = new Rect(120, 120, 320, 200);
            for (var i = 0; i < 5; i++)
            {
                _window.Repaint();
                yield return null;
            }

            var list = Call("list", true);
            var rows = ((List<object>)list["windows"]).Cast<Dictionary<string, object>>().ToList();
            var row = rows.FirstOrDefault(r => (string)r["type"] == nameof(McpCaptureTestWindow));
            Assert.IsNotNull(row, "the test window is listed: " + string.Join(", ", rows.Select(r => r["title"])));
            Assert.AreEqual("MCP Capture Test", row["title"]);
            Assert.AreEqual(true, row["visible"]);

            var missing = Call("window", "MCP Captur Tset");
            Assert.AreEqual("OBJECT_NOT_FOUND", missing["code"]);

            var shot = Call("window", "MCP Capture Test", "method", "grab");
            if (Application.isBatchMode && (shot.ContainsKey("error") || shot.ContainsKey("warning")))
                Assert.Ignore("Batch-mode editor has no window back buffer: " + (shot.TryGetValue("error", out var e) ? e : shot["warning"]));
            Assert.IsFalse(shot.ContainsKey("error"), MiniJSON.Serialize(shot));
            Assert.AreEqual("grab", shot["method"]);
            Assert.AreEqual(nameof(McpCaptureTestWindow), ((Dictionary<string, object>)shot["window"])["type"]);
            Assert.Greater(Convert.ToInt32(shot["width"]), 16);
            Assert.Greater(Convert.ToInt32(shot["height"]), 16);

            var tex = new Texture2D(2, 2);
            try
            {
                Assert.IsTrue(tex.LoadImage(Convert.FromBase64String((string)shot["image"])));
                var px = tex.GetPixels32();
                Assert.IsFalse(EditorWindowCapture.IsUniform(px, tex.width, tex.height), "capture is not a single colour");
                // Upright orientation and real content: green band on top (texture
                // rows are bottom-up), red left half and blue right half below it.
                var top = px[(tex.height * 7 / 8) * tex.width + tex.width / 2];
                Assert.Greater(top.g, 150, "top band is green (image upright): " + top);
                Assert.Less(top.r, 100, "top band is green (image upright): " + top);
                var lowY = tex.height * 3 / 8;
                var left = px[lowY * tex.width + tex.width / 4];
                var right = px[lowY * tex.width + tex.width * 3 / 4];
                Assert.Greater(left.r, 150, "left half is red: " + left);
                Assert.Less(left.b, 100, "left half is red: " + left);
                Assert.Greater(right.b, 150, "right half is blue: " + right);
                Assert.Less(right.r, 100, "right half is blue: " + right);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(tex);
            }

            var small = Call("window", "McpCaptureTestWindow", "maxResolution", 64L);
            if (!small.ContainsKey("error"))
                Assert.LessOrEqual(Math.Max(Convert.ToInt32(small.TryGetValue("inlineWidth", out var iw) ? iw : small["width"]),
                    Convert.ToInt32(small.TryGetValue("inlineHeight", out var ih) ? ih : small["height"])), 64);
        }

        [Test]
        public void MissingWindowArgument_IsInvalidArgs()
        {
            var r = Call();
            Assert.AreEqual("INVALID_ARGS", r["code"]);
        }

        [Test]
        public void CaptureEditorWindow_IsBatchable()
        {
            Assert.AreEqual(BatchClass.Ok, BatchPolicy.Classify("capture_editor_window", null).Class);
            Assert.AreEqual(BatchClass.Ok, BatchPolicy.Classify("run_command", "history").Class);
            Assert.AreEqual(BatchClass.Ok, BatchPolicy.Classify("run_command", "get").Class);
            Assert.AreEqual(BatchClass.NotBatchable, BatchPolicy.Classify("run_command", "replay").Class);
            Assert.AreEqual(BatchClass.NotBatchable, BatchPolicy.Classify("run_command", "clear_history").Class);
            Assert.AreEqual(BatchClass.NotBatchable, BatchPolicy.Classify("run_command", "run").Class);
            Assert.AreEqual(BatchClass.NotBatchable, BatchPolicy.Classify("run_command", null).Class);
        }
    }
}

#endif
