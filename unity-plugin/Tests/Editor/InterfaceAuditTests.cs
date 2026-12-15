#if UNITY_EDITOR
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;
using LabelInfo = UnityMCP.InterfaceAudit.LabelInfo;

namespace UnityMCP.Tests
{
    public class InterfaceAuditTests
    {
        [Test]
        public void CoverageAndLayoutUseUniqueBindingsWithoutReplacingLiveText()
        {
            var label = new LabelInfo
            {
                Name = "Resume", Path = "/Menu/Resume", Text = "Unchanged",
                Width = 100, Height = 20, Measure = s => new Vector2(s.Length * 10, 20),
                Glyph = code => code != 'ü'
            };
            var tables = new Dictionary<string, Row>
            {
                ["en"] = new Row { ["play"] = "Play {0}", ["menu"] = "Menu" },
                ["de"] = new Row { ["play"] = "Zurück zum Spiel", ["other"] = "Andere" }
            };
            var result = LocalizationAudit.Evaluate(tables, "en", new Row { ["play"] = "Resume" }, new List<LabelInfo> { label }, 20);
            var counts = (Dictionary<string, int>)result["counts"];
            foreach (var key in new[] { "placeholderMismatch", "overflowRisk", "missingTranslation", "missingPrimaryGlyph" })
                Assert.AreEqual(1, counts[key], key);
            Assert.AreEqual(2, result["measured"]);
            Assert.AreEqual("Unchanged", label.Text);
        }

        [Test]
        public void MissingLayoutAndUnsupportedGlyphChecksAreCounted()
        {
            var label = new LabelInfo { Path = "/Title", Text = "𐐷𐐷" };
            var result = LocalizationAudit.Evaluate(new Dictionary<string, Row>(), null, new Row(), new List<LabelInfo> { label }, 10);
            Assert.AreEqual(1, result["glyphsUnverified"]);
            Assert.AreEqual(0, result["measured"]);
            Assert.AreEqual(1, ((Dictionary<string, int>)result["counts"])["layoutUnavailable"]);
        }

        [Test]
        public void MissingBackgroundIsNotReportedAsHavingAdequateContrast()
        {
            var labels = new List<LabelInfo>
            {
                new LabelInfo { Path = "/A", Text = "A", Foreground = Color.white, Background = Color.white, Size = 24 },
                new LabelInfo { Path = "/B", Text = "B", Foreground = Color.white, Size = 10 }
            };
            var report = AccessibilityAudit.Describe(labels, "normal", null, 14, 4.5f, 10);
            Assert.AreEqual(1, report["lowContrast"]);
            Assert.AreEqual(1, report["unknownBackground"]);
            Assert.AreEqual(1, report["small"]);
            Assert.AreEqual(21f, AccessibilityAudit.Ratio(Color.white, Color.black), .001f);
        }

        [TestCase("deutan")]
        [TestCase("protan")]
        [TestCase("tritan")]
        [TestCase("grayscale")]
        public void ColorTransformPreservesNeutralWhiteAndOpacity(string mode)
        {
            var white = AccessibilityAudit.Simulate(new Color(1,1,1,.3f), mode);
            Assert.AreEqual(1, white.r, .002f);
            Assert.AreEqual(1, white.g, .002f);
            Assert.AreEqual(1, white.b, .002f);
            Assert.AreEqual(.3f, white.a, .001f);
            Assert.AreNotEqual(Color.red, AccessibilityAudit.Simulate(Color.red, mode));
        }

        [Test, Category("WritesProjectAssets")]
        public void PreviewIsAnInlineImageAndLeavesTheTextureUnchanged()
        {
            string path = "Assets/__McpColorPreview" + System.Guid.NewGuid().ToString("N") + ".asset";
            var source = new Texture2D(2, 1, TextureFormat.RGBA32, false);
            try
            {
                source.SetPixels(new[] { Color.red, Color.white });
                source.Apply();
                UnityEditor.AssetDatabase.CreateAsset(source, path);
                var result = (Row)ToolRegistry.Execute("accessibility", new Row { ["textureAsset"] = path, ["mode"] = "grayscale" });
                Assert.IsFalse(result.ContainsKey("error"), MiniJSON.Serialize(result));
                Assert.AreEqual("png", result["format"]);
                Assert.AreEqual("base64", result["encoding"]);
                var image = new Texture2D(1, 1);
                try
                {
                    Assert.IsTrue(image.LoadImage(System.Convert.FromBase64String((string)result["image"])));
                    Assert.AreEqual(2, image.width);
                    var c = image.GetPixel(0, 0);
                    Assert.AreEqual(c.r, c.g, .01f);
                    Assert.AreEqual(c.g, c.b, .01f);
                }
                finally { Object.DestroyImmediate(image); }
                Assert.AreEqual(Color.red, source.GetPixel(0, 0));
            }
            finally
            {
                if (UnityEditor.AssetDatabase.Contains(source)) UnityEditor.AssetDatabase.DeleteAsset(path);
                else if (source) Object.DestroyImmediate(source);
            }
        }

#if UNITY_MCP_HAS_UGUI
        [Test]
        public void LocalePreviewMeasuresLiveUGUITextAndPreservesCurrentValue()
        {
            var canvas = new GameObject("McpLocaleFixture", typeof(Canvas));
            try
            {
                var label = new GameObject("McpLocaleTitle", typeof(UnityEngine.UI.Text)).GetComponent<UnityEngine.UI.Text>();
                label.transform.SetParent(canvas.transform, false);
                label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
                label.fontSize = 24;
                label.horizontalOverflow = HorizontalWrapMode.Overflow;
                label.rectTransform.sizeDelta = new Vector2(80, 40);
                label.text = "Start";
                var result = (Row)ToolRegistry.Execute("localization", new Row
                {
                    ["translations"] = new Row { ["en"] = new Row { ["title"] = "Start" }, ["de"] = new Row { ["title"] = "Spiel fortsetzen" } },
                    ["bindings"] = new Row { ["title"] = "McpLocaleTitle" }
                });
                Assert.IsFalse(result.ContainsKey("error"), MiniJSON.Serialize(result));
                Assert.AreEqual(2, result["measured"]);
                Assert.IsTrue(((Dictionary<string, int>)result["counts"]).ContainsKey("overflowRisk"));
                Assert.AreEqual("Start", label.text);
            }
            finally { Object.DestroyImmediate(canvas); }
        }

        [Test]
        public void NavigationFindsAnIsolatedControlFromTheChosenStart()
        {
            var canvas = new GameObject("McpFixtureCanvas", typeof(Canvas));
            try
            {
                var a = new GameObject("StartAuditTest", typeof(UnityEngine.UI.Button));
                var b = new GameObject("IsolatedAuditTest", typeof(UnityEngine.UI.Button));
                a.transform.SetParent(canvas.transform);
                b.transform.SetParent(canvas.transform);
                a.GetComponent<UnityEngine.UI.Button>().navigation = new UnityEngine.UI.Navigation { mode = UnityEngine.UI.Navigation.Mode.None };
                var result = (Row)AccessibilityAudit.Run(new Row { ["start"] = "StartAuditTest" });
                var nav = (Row)((Row)result["navigation"])["ugui"];
                Assert.AreEqual(1, nav["reachable"]);
                CollectionAssert.Contains((string[])nav["unreachable"], "/McpFixtureCanvas/IsolatedAuditTest");
            }
            finally { Object.DestroyImmediate(canvas); }
        }
#endif
    }
}
#endif
