#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class LightingDiagnosticsToolsTests
    {
        private static VisualImage Image(int w, int h, byte value) => new VisualImage
        { Width = w, Height = h, Pixels = Enumerable.Repeat(new Color32(value, value, value, 255), w * h).ToArray() };

        [Test]
        public void ExposureLinearizesSrgbAndReportsBlackAndHighlightCoverage()
        {
            var image = Image(3, 1, 128);
            image.Pixels[0] = new Color32(0, 0, 0, 255);
            image.Pixels[2] = new Color32(255, 255, 255, 255);
            var stats = LightingDiagnosticsTools.Exposure(image);
            Assert.AreEqual((1 + .21586) / 3, (double)stats["meanLuminance"], .00001);
            Assert.AreEqual(1.0 / 3, stats["nearBlackFraction"]);
            Assert.AreEqual(1.0 / 3, stats["nearWhiteFraction"]);
        }

        [Test]
        public void CompareLocalizesOneChangedTileAndHandlesZeroLuminance()
        {
            var before = Image(8, 8, 0);
            var after = Image(8, 8, 0);
            Assert.AreEqual(true, LightingDiagnosticsTools.Compare(before, after, .05, 0, 0)["pass"]);
            for (int y = 2; y < 4; y++)
            for (int x = 4; x < 6; x++) after.Pixels[y * 8 + x] = new Color32(255, 255, 255, 255);
            var diff = LightingDiagnosticsTools.Compare(before, after, .05, .01, 1);
            Assert.AreEqual(false, diff["pass"]);
            Assert.AreEqual(4.0 / 64, diff["changedFraction"]);
            Assert.IsNull(diff["meanLuminanceDeltaStops"]);
            var tile = (Map)((List<object>)diff["worstTiles"])[0];
            Assert.AreEqual(4, tile["x"]);
            Assert.AreEqual(2, tile["y"]);
            Assert.AreEqual("INVALID_ARGS", LightingDiagnosticsTools.Compare(before, Image(7,8,0), .1, .1, 1)["code"]);
        }

        [Test]
        public void ShiftInMeanLuminanceHasSignedStopDifference()
        {
            var result = LightingDiagnosticsTools.Compare(Image(2, 1, 128), Image(2, 1, 255), .01, 1, 3);
            Assert.AreEqual(true, result["pass"]);
            Assert.AreEqual(Math.Log(1 / .21586, 2), (double)result["meanLuminanceDeltaStops"], .0001);
        }

        [Test]
        public void ShadowCandidatesRequireAnActiveRealtimeShadow()
        {
            var go = new GameObject("shadow-risk");
            try
            {
                var lamp = go.AddComponent<Light>();
                lamp.lightmapBakeType = LightmapBakeType.Realtime;
                lamp.shadows = LightShadows.Hard;
                lamp.shadowBias = lamp.shadowNormalBias = 0;
                CollectionAssert.Contains(LightingDiagnosticsTools.ShadowRisks(lamp), "nearZeroBiasSelfShadowRisk");
                lamp.shadows = LightShadows.None;
                Assert.IsEmpty(LightingDiagnosticsTools.ShadowRisks(lamp));
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }
}
#endif
