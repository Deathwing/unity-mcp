#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using NUnit.Framework;
using UnityEngine;
#if UNITY_MCP_HAS_AI
using UnityEngine.AI;
#endif
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class LevelValidationToolsTests
    {
        readonly List<GameObject> fixtures = new List<GameObject>();
        static readonly Vector3 Offset = new Vector3(545, 25, -365);
        const int Layer = 30;
        static List<object> P(float x, float y = 0, float z = 0) => L(Offset.x + x, Offset.y + y, Offset.z + z);
        static Map Node(string id, float x, float z = 0) => D(("id", id), ("position", P(x, 0, z)));
        static Map Link(string from, string to, string kind = "walk") => D(("from", from), ("to", to), ("kind", kind));
        static Map Request() => D(("nodes", L(Node("start", 0), Node("key", 2), Node("exit", 4))),
            ("start", "start"), ("objectives", L("exit")), ("profile", D(("layerMask", 1 << Layer))));
        static List<Map> Rows(Map result, string key) => (List<Map>)result[key];
        static Map Call(Map args)
        {
            var result = (Map)ToolRegistry.Execute("validate_level", args);
            AssertOk(result);
            return result;
        }
        GameObject Box(string name, Vector3 pos, Vector3 size)
        {
            var go = new GameObject(name) { layer = Layer };
            fixtures.Add(go);
            go.transform.position = Offset + pos;
            go.AddComponent<BoxCollider>().size = size;
            return go;
        }
        [TearDown]
        public void Clean()
        {
            foreach (var go in fixtures) Object.DestroyImmediate(go);
            fixtures.Clear();
        }
        [Test]
        public void FindsCheckpointBypassAndSweepsClearance()
        {
            Box("Floor", new Vector3(2, -.5f, 0), new Vector3(6, 1, 3));
            var args = Request();
            args["checkpoints"] = L("key");
            args["links"] = L(Link("start", "key"), Link("key", "exit"), Link("start", "exit"));
            var report = Call(args);
            var objective = Rows(report, "objectives").Single();
            Assert.AreEqual("reachable", objective["status"]);
            Assert.AreEqual("key", Rows(objective, "bypasses").Single()["skips"]);
            Box("Wall", new Vector3(3, 1, .2f), new Vector3(.15f, 2, .15f));
            report = Call(args);
            Assert.AreEqual("unreachable", Rows(report, "objectives").Single()["status"]);
            StringAssert.Contains("Wall", MiniJSON.Serialize(Rows(report, "links")[1]["failure"]));
            CollectionAssert.Contains((string[])report["potentialStuckNodes"], "key");
        }
        [Test]
        public void RenderableSvgEscapesNodeNamesAndShowsFailureAndElevation()
        {
            Box("Floor", new Vector3(1, -.5f, 0), new Vector3(4, 1, 2));
            var args = Request();
            const string special = "Goal <&> 🐾";
            args["nodes"] = L(Node("start", 0), D(("id", special), ("position", P(2, 1f))));
            args["objectives"] = L(special);
            args["links"] = L(Link("start", special));
            args["visualize"] = true;
            var map = (Map)Call(args)["routeMap"];
            Assert.AreEqual("image/svg+xml", map["mimeType"]);
            var doc = new XmlDocument { XmlResolver = null };
            doc.LoadXml((string)map["svg"]);
            Assert.AreEqual("svg", doc.DocumentElement.LocalName);
            Assert.AreEqual("http://www.w3.org/2000/svg", doc.DocumentElement.NamespaceURI);
            StringAssert.Contains(special, doc.InnerText);
            StringAssert.Contains("Elevation", doc.InnerText);
            StringAssert.Contains("invalid_endpoint", doc.InnerText);
            Assert.AreEqual(0, doc.GetElementsByTagName("script").Count);
        }

        [Test]
        public void FloorGapBlocksWalkingButProfileCanJump()
        {
            Box("Takeoff", new Vector3(0, -.5f, 0), new Vector3(1, 1, 2));
            Box("Landing", new Vector3(2, -.5f, 0), new Vector3(1, 1, 2));
            var args = Request();
            args["nodes"] = L(Node("start", 0), Node("exit", 2));
            args["links"] = L(Link("start", "exit"), Link("start", "exit", "jump"));
            args["visualize"] = true;
            var result = Call(args);
            Assert.AreEqual("no_footing", ((Map)Rows(result, "links")[0]["failure"])["code"]);
            Assert.AreEqual(true, Rows(result, "links")[1]["passable"]);
            Assert.Greater(((float[][])Rows(result, "links")[1]["polyline"]).Length, 3);
            ((Map)args["profile"])["speed"] = .1;
            result = Call(args);
            Assert.AreEqual("jump_too_far", ((Map)Rows(result, "links")[1]["failure"])["code"]);
        }
        [Test]
        public void SamplingLimitReportsUnverified()
        {
            Box("Floor", new Vector3(6, -.5f, 0), new Vector3(14, 1, 2));
            var args = Request();
            args["nodes"] = L(Node("start", 0), Node("exit", 12));
            args["links"] = L(Link("start", "exit"));
            ((Map)args["profile"])["sampleSpacing"] = .02;
            var report = Call(args);
            Assert.AreEqual("unverified", Rows(report, "objectives").Single()["status"]);
            Assert.AreEqual(false, report["allLinksEvaluated"]);
            Assert.AreEqual("sample_budget_exceeded", ((Map)Rows(report, "links").Single()["failure"])["code"]);
        }

#if UNITY_MCP_HAS_AI
        [Test]
        public void BakedPathUsesSelectedAgentAndChecksPhysicalCorridor()
        {
            var center = Offset + new Vector3(2, -.5f, 0);
            var size = new Vector3(10, 1, 6);
            Box("Navigable ground", center - Offset, size);
            var settings = NavMesh.GetSettingsByIndex(0);
            var sources = new List<NavMeshBuildSource> { new NavMeshBuildSource
            {
                shape = NavMeshBuildSourceShape.Box, transform = Matrix4x4.TRS(center, Quaternion.identity, Vector3.one), size = size
            } };
            var data = UnityEngine.AI.NavMeshBuilder.BuildNavMeshData(settings, sources, new Bounds(center, new Vector3(12, 8, 8)),
                Vector3.zero, Quaternion.identity);
            Assert.IsNotNull(data);
            var instance = NavMesh.AddNavMeshData(data);
            try
            {
                var args = Request();
                args["links"] = L(Link("start", "exit", "navmesh"));
                ((Map)args["profile"])["agentTypeId"] = settings.agentTypeID;
                ((Map)args["profile"])["navSnap"] = .5;
                var report = Call(args);
                var link = Rows(report, "links").Single();
                Assert.AreEqual("PathComplete", ((Map)link["details"])["pathStatus"]);
                Assert.AreEqual(true, link["passable"], MiniJSON.Serialize(link));
                Box("Unbaked wall", new Vector3(2, 1, 0), new Vector3(.3f, 2, 2));
                report = Call(args);
                link = Rows(report, "links").Single();
                Assert.AreEqual("PathComplete", ((Map)link["details"])["pathStatus"]);
                Assert.AreEqual(false, link["passable"]);
                StringAssert.Contains("Unbaked wall", MiniJSON.Serialize(link["failure"]));
            }
            finally { instance.Remove(); Object.DestroyImmediate(data); }
        }
#endif

        [Test]
        public void PlatformRequiresLiveEvidenceAndWaitsForNextBoarding()
        {
            Box("DockA", new Vector3(0, -.5f, 0), new Vector3(1, 1, 2));
            Box("DockB", new Vector3(3, -.5f, 0), new Vector3(1, 1, 2));
            var platform = Box("Ferry", new Vector3(1.5f, -.3f, 0), new Vector3(.7f, .4f, 2));
            var args = Request();
            args["nodes"] = L(Node("start", 0), Node("exit", 3));
            args["startTime"] = 4;
            var edge = Link("start", "exit", "platform");
            edge["platform"] = ToolRegistry.GetObjectId(platform);
            edge["window"] = D(("period", 10), ("opens", 1), ("duration", 2));
            edge["rideSeconds"] = 3;
            args["links"] = L(edge);
            var report = Call(args);
            var goal = Rows(report, "objectives").Single();
            Assert.AreEqual("conditional", goal["status"]);
            var leg = Rows(Rows(goal, "earliestItinerary").Single(), "legs").Single();
            Assert.AreEqual(7d, leg["waitSeconds"]);
            Assert.AreEqual(14d, leg["arriveAt"]);
            StringAssert.Contains("Ferry", MiniJSON.Serialize(Rows(report, "links").Single()["details"]));
            edge.Remove("window");
            AssertError((Map)ToolRegistry.Execute("validate_level", args), "INVALID_ARGS");
        }
    }
}
#endif
