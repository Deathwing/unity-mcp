#if UNITY_EDITOR
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class NpcLabTests
    {
        [Test]
        public void RehearsalRemembersVisibleAimAndRoutesToItAfterOcclusion()
        {
            var observer = new GameObject("Encounter observer");
            var subject = new GameObject("Visible encounter subject");
            var wall = new GameObject("Encounter occluder");
            try
            {
                var origin = new Vector3(1234, 100, 890);
                var seen = origin + Vector3.forward * 8;
                var hidden = seen + Vector3.right * 4;
                observer.transform.position = origin;
                subject.transform.position = seen;
                wall.transform.position = (origin + hidden) / 2;
                subject.layer = wall.layer = 30;
                subject.AddComponent<BoxCollider>();
                wall.AddComponent<BoxCollider>();
                var occludedStep = D(("destination", L(hidden.x, hidden.y, hidden.z)));
                var visibleStep = D(("subjectId", ToolRegistry.GetObjectId(subject)));
                var args = D(("action", "rehearse"), ("instanceId", ToolRegistry.GetObjectId(observer)),
                    ("obstacleMask", 1 << 30), ("areaMask", 0), ("steps", L(occludedStep, visibleStep, occludedStep)));

                var encounter = (Map)ToolRegistry.Execute("npc_lab", args);
                AssertOk(encounter);
                var trace = (List<Map>)encounter["trace"];
                Assert.AreEqual(3, encounter["stepCount"]);
                Assert.AreEqual(1, encounter["visibleCount"]);
                Assert.AreEqual("observe", encounter["finalDecision"]);
                CollectionAssert.AreEqual(new[] { seen.x, seen.y, seen.z }, (float[])encounter["lastSeen"]);
                Assert.IsNull(trace[0]["previousDecision"]);
                Assert.AreEqual("patrol", trace[0]["decision"]);
                Assert.IsNull(trace[0]["lastSeen"]);
                Assert.AreEqual("patrol", trace[1]["previousDecision"]);
                Assert.AreEqual(true, trace[1]["visible"]);
                Assert.AreEqual("follow", trace[1]["intent"]);
                Assert.AreEqual("observe", trace[2]["previousDecision"]);
                Assert.AreEqual(ToolRegistry.GetObjectId(wall), trace[2]["blockerId"]);
                Assert.AreEqual("investigate", trace[2]["intent"]);
                CollectionAssert.Contains((List<string>)trace[2]["trace"], "solid_occluder");
                CollectionAssert.AreEqual(new[] { seen.x, seen.y, seen.z }, (float[])((Map)trace[2]["route"])["requestedGoal"]);
                Assert.AreEqual(origin, observer.transform.position);
                Assert.AreEqual(seen, subject.transform.position);
                Assert.AreEqual((origin + hidden) / 2, wall.transform.position);

                args["steps"] = L(occludedStep);
                var nextEncounter = (Map)ToolRegistry.Execute("npc_lab", args);
                AssertOk(nextEncounter);
                Assert.AreEqual("patrol", nextEncounter["finalDecision"]);
                Assert.IsNull(nextEncounter["lastSeen"]);
            }
            finally { Object.DestroyImmediate(wall); Object.DestroyImmediate(subject); Object.DestroyImmediate(observer); }
        }

        [Test]
        public void RehearsalRejectsOutOfBoundsAndAmbiguousSteps()
        {
            var observer = new GameObject("Encounter observer");
            try
            {
                var args = D(("action", "rehearse"), ("instanceId", ToolRegistry.GetObjectId(observer)), ("steps", L()));
                AssertError((Map)ToolRegistry.Execute("npc_lab", args), ToolErrorCodes.InvalidArgs);
                var destination = D(("destination", L(0, 0, 0)));
                args["steps"] = new List<object>(System.Linq.Enumerable.Repeat(destination, 33));
                AssertError((Map)ToolRegistry.Execute("npc_lab", args), ToolErrorCodes.InvalidArgs);
                args["steps"] = L(D(("destination", L(0, 0, 0)), ("subjectId", ToolRegistry.GetObjectId(observer))));
                AssertError((Map)ToolRegistry.Execute("npc_lab", args), ToolErrorCodes.InvalidArgs);
            }
            finally { Object.DestroyImmediate(observer); }
        }

        [Test] public void OccluderAltersSenseAndDecisionTrace()
        {
            var observer = new GameObject("Observer");
            var target = new GameObject("Subject");
            var wall = new GameObject("Wall");
            try
            {
                var origin = new Vector3(1234,100,890);
                observer.transform.position=origin;
                target.transform.position=origin+Vector3.forward*8;
                wall.transform.position=origin+Vector3.forward*4;
                wall.layer=30; wall.AddComponent<BoxCollider>();
                var args=D(("action","decide"),("instanceId",ToolRegistry.GetObjectId(observer)),("subjectId",ToolRegistry.GetObjectId(target)),("obstacleMask",1<<30));
                var blocked=(Map)ToolRegistry.Execute("npc_lab",args);
                AssertOk(blocked);
                Assert.AreEqual(false,blocked["visible"]);
                Assert.AreEqual("patrol",blocked["decision"]);
                Assert.AreEqual(ToolRegistry.GetObjectId(wall),blocked["blockerId"]);
                wall.SetActive(false);
                args["action"]="sense";
                var clear=(Map)ToolRegistry.Execute("npc_lab",args);
                Assert.AreEqual(true,clear["visible"]);
                observer.transform.rotation=Quaternion.Euler(0,180,0);
                Assert.AreEqual(false,((Map)ToolRegistry.Execute("npc_lab",args))["withinCone"]);
            }
            finally { Object.DestroyImmediate(wall); Object.DestroyImmediate(target); Object.DestroyImmediate(observer); }
        }
    }
}
#endif
