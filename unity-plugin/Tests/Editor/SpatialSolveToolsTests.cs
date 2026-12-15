#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class SpatialSolveToolsTests
    {
        private readonly List<GameObject> fixtures = new List<GameObject>();
        private static readonly Vector3 Offset = new Vector3(520, 20, -520);
        private const int Layer = 30;

        [TearDown]
        public void RemoveFixtures()
        {
            foreach (var go in fixtures) Object.DestroyImmediate(go);
            fixtures.Clear();
        }

        [Test]
        public void GridRanksByPreferenceAndRejectsSolidAndMissingSupport()
        {
            Box("Floor", new Vector3(2, -.5f, 0), new Vector3(5, 1, 2));
            var wall = Box("Occupied", new Vector3(4, .5f, 0), Vector3.one);
            var trigger = Box("Trigger", new Vector3(2, .5f, 0), Vector3.one);
            trigger.GetComponent<BoxCollider>().isTrigger = true;
            var before = wall.transform.position;
            var result = Call(D(("grid", D(("origin", P(0)), ("step", L(2, 0, 0)), ("counts", L(4, 1, 1)))),
                ("preferred", P(1.9f)), ("groundTolerance", 0)));
            CollectionAssert.AreEqual(new[] { 1, 0 }, Rows(result, "suggestions").Select(r => (int)r["index"]));
            Assert.AreEqual("Occupied", Reason(result, 2, "occupied")["colliderPath"]);
            Reason(result, 3, "no_support");
            Assert.AreEqual(before, wall.transform.position);
            Assert.IsTrue(trigger.GetComponent<BoxCollider>().isTrigger);
        }

        [Test]
        public void OrthographicSightlineRejectsOcclusionAndClipping()
        {
            var go = Fixture("SolverCamera", new Vector3(0, .9f, -10));
            var camera = go.AddComponent<Camera>();
            camera.enabled = false;
            camera.orthographic = true;
            camera.orthographicSize = 5;
            camera.aspect = 1;
            camera.cullingMask = 1 << Layer;
            camera.farClipPlane = 12;
            Box("SightBlock", new Vector3(2, .9f, -5), new Vector3(.5f, 1, .5f));
            var result = Call(D(("candidates", L(P(0), P(2), P(7), P(0, 0, 8))),
                ("camera", ToolRegistry.GetObjectId(go))));
            Assert.AreEqual(1, result["feasible"]);
            Assert.AreEqual("SightBlock", Reason(result, 1, "occluded")["colliderPath"]);
            Reason(result, 2, "outside_viewport");
            Reason(result, 3, "outside_viewport");
        }

        [Test]
        public void DirectPathCastsWholeCapsuleAndChecksIntermediateLeg()
        {
            // Offset from the route centerline. A ray would miss the box.
            Box("Gate", new Vector3(2, 1, .25f), new Vector3(.1f, 1, .15f));
            var blocked = Call(D(("path", L(P(0))), ("candidates", L(P(4)))));
            Assert.AreEqual("Gate", Reason(blocked, 0, "path_blocked")["colliderPath"]);
            var badApproach = Call(D(("path", L(P(0), P(4))), ("candidates", L(P(5)))));
            Assert.AreEqual(1, Reason(badApproach, 0, "path_blocked")["waypointIndex"]);
            var around = Call(D(("path", L(P(0), P(0, 0, -2), P(4, 0, -2))), ("candidates", L(P(4)))));
            Assert.AreEqual(1, around["feasible"]);
        }

        [Test]
        public void BallisticJumpTestsRangeHeadroomAndAlternateTakeoff()
        {
            Box("Ground", new Vector3(2, -.5f, 0), new Vector3(30, 1, 20));
            var jump = D(("verticalSpeed", 5), ("maxHorizontalSpeed", 4.1), ("gravity", 10));
            var args = D(("jump", jump), ("path", L(P(0))), ("candidates", L(P(4), P(6), P(0, 2, 0))),
                ("groundTolerance", .01));
            var baseline = Call(args);
            Assert.AreEqual(1, baseline["feasible"]);
            var evidence = (Map)Rows(baseline, "suggestions")[0]["evidence"];
            Assert.That((float)evidence["flightSeconds"], Is.EqualTo(1).Within(.0001));
            Assert.That((float)evidence["horizontalSpeed"], Is.EqualTo(4).Within(.0001));
            Reason(baseline, 1, "jump_too_far");
            Reason(baseline, 2, "jump_too_high");
            args["forbiddenFrom"] = L(P(12), P(7));
            Assert.AreEqual(1, Reason(Call(args), 0, "shortcut_reachable")["forbiddenIndex"]);
            args.Remove("forbiddenFrom");
            Box("LowCeiling", new Vector3(2, 2.85f, 0), new Vector3(.2f, .1f, .5f));
            Assert.AreEqual("LowCeiling", Reason(Call(args), 0, "jump_blocked")["colliderPath"]);
        }

        [Test]
        public void InvalidRequestsFailBeforeQueries()
        {
            foreach (var args in new[] {
                D(("candidates", L(L(0, 0)))),
                D(("candidates", L(P(0))), ("radius", 2)),
                D(("candidates", L(P(0))), ("sightOffset", L(0, 1, 0))),
                D(("candidates", L(P(0))), ("forbiddenFrom", L(P(1)))),
                D(("grid", D(("origin", P(0)), ("step", L(1, 1, 1)), ("counts", L(10, 10, 1)))))
            })
                AssertError((Map)ToolRegistry.Execute("spatial_solve", args), "INVALID_ARGS");
        }

        private GameObject Fixture(string name, Vector3 local)
        {
            var go = new GameObject(name) { layer = Layer };
            go.transform.position = Offset + local;
            fixtures.Add(go);
            return go;
        }

        private GameObject Box(string name, Vector3 local, Vector3 size)
        {
            var go = Fixture(name, local);
            go.AddComponent<BoxCollider>().size = size;
            return go;
        }

        private static List<object> P(float x, float y = 0, float z = 0) => L(Offset.x + x, Offset.y + y, Offset.z + z);

        private static Map Call(Map args)
        {
            args["layerMask"] = 1 << Layer;
            var result = (Map)ToolRegistry.Execute("spatial_solve", args);
            AssertOk(result);
            return result;
        }

        private static List<Map> Rows(Map result, string key) => (List<Map>)result[key];

        private static Map Reason(Map result, int candidate, string code)
        {
            var row = Rows(result, "rejected").Single(r => (int)r["index"] == candidate);
            return ((List<Map>)row["reasons"]).Single(reason => (string)reason["code"] == code);
        }
    }
}
#endif
