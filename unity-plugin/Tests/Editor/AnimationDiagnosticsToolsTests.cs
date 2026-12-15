#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class AnimationDiagnosticsToolsTests
    {
        [Test]
        public void FootMetricsExcludeSwingAndTrackDistanceAlongGround()
        {
            var p = new[] { Vector3.zero, Vector3.right, Vector3.up + Vector3.right * 2, Vector3.right * 3, Vector3.right * 5 };
            var foot = (Map)AnimationDiagnosticsTools.FootMetrics(new[] { p }, new List<int> { 0 }, new[] { "Leg/Foot" }, .5f, .05f).Single();
            Assert.AreEqual(3f, foot["nearGroundTravel"]);
            Assert.AreEqual(1f, foot["nearGroundSeconds"]);
            Assert.AreEqual(4f, foot["peakSlideSpeed"]);
            var root = AnimationDiagnosticsTools.RootMetrics(p, 2);
            Assert.AreEqual(5f, root["startToEndDistance"]);
            Assert.Greater((float)root["travelDistance"], 5f);
        }

        [Test]
        public void GenericRigIsSampledOnACopyAndReportsRealSlideAndReversal()
        {
            var rig = new GameObject("reference");
            var clip = new AnimationClip { name = "slide" };
            try
            {
                var foot = new GameObject("Foot").transform;
                foot.SetParent(rig.transform, false);
                foot.localPosition = Vector3.left * 10;
                var binding = EditorCurveBinding.FloatCurve("Foot", typeof(Transform), "m_LocalPosition.x");
                AnimationUtility.SetEditorCurve(clip, binding, new AnimationCurve(new Keyframe(0, 0), new Keyframe(.5f, 1), new Keyframe(1, 0)));
                var args = new Map { ["sampleHz"] = 4, ["footPaths"] = new List<object> { "Foot" }, ["jumpDistance"] = .1 };
                var result = AnimationDiagnosticsTools.Analyze(clip, rig, args);
                Assert.IsFalse(result.ContainsKey("error"));
                Assert.AreEqual(5, result["samples"]);
                var measured = (Map)((List<object>)result["feet"]).Single();
                Assert.AreEqual(2f, (float)measured["nearGroundTravel"], .03f);
                var candidate = ((List<object>)result["boneCandidates"]).Cast<Map>().Single(b => (string)b["path"] == "Foot");
                Assert.GreaterOrEqual((int)candidate["positionReversals"], 1);
                Assert.AreEqual(true, candidate["jumpCandidate"]);
                Assert.AreEqual(Vector3.left * 10, foot.localPosition);
                Assert.IsNull(rig.GetComponent<Animator>());
                args["footPaths"] = new List<object> { "Gone" };
                Assert.AreEqual("INVALID_ARGS", AnimationDiagnosticsTools.Analyze(clip, rig, args)["code"]);
            }
            finally { Object.DestroyImmediate(rig); Object.DestroyImmediate(clip); }
        }
    }
}
#endif
