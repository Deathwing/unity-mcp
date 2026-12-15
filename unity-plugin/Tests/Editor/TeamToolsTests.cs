#if UNITY_EDITOR
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class TeamToolsTests
    {
        GameObject root, child, other;
        string token;
        Map Run(string action, GameObject go = null, string actor = "builder", string since = "")
        {
            var args = D(("action", action), ("actor", actor), ("since", since));
            if (go) args["resources"] = L(ToolRegistry.GetObjectId(go));
            if (token != null && (action == "release" || action == "renew")) args["token"] = token;
            return (Map)TeamTools.Run(args);
        }

        [SetUp]
        public void SetUp()
        {
            token = null;
            root = new GameObject("Room");
            child = new GameObject("Door", typeof(BoxCollider));
            child.transform.SetParent(root.transform, false);
            other = new GameObject("Other", typeof(BoxCollider));
        }

        [TearDown]
        public void TearDown()
        {
            if (token != null) Run("release");
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(other);
        }

        [Test]
        public void ExclusiveClaimBlocksCompetingClaimsAndScopedEditsUntilReleased()
        {
            token = (string)Run("claim", root)["token"];
            var exclusive = D(("action", "claim"), ("actor", "builder"), ("exclusive", true));
            Assert.AreEqual("RESOURCE_HELD", ((Map)TeamTools.Run(exclusive))["code"]);
            Run("release");
            var result = (Map)TeamTools.Run(exclusive);
            token = (string)result["token"];
            Assert.AreEqual(true, result["exclusive"]);
            Assert.AreEqual("RESOURCE_HELD", Run("claim", other, "second")["code"]);
            Assert.AreEqual("RESOURCE_HELD", ((Map)ToolRegistry.Execute("manage_transform",
                D(("action", "set"), ("instanceId", ToolRegistry.GetObjectId(other)))))["code"]);
            Assert.AreEqual(true, Run("renew")["success"]);
            Assert.AreEqual(true, Run("release")["success"]);
            token = (string)Run("claim", other)["token"];
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator ExpiredClaimStopsAuthorizingDispatch()
        {
            var claim = D(("action", "claim"), ("actor", "builder"), ("ttlSeconds", 1),
                ("resources", L(ToolRegistry.GetObjectId(root))));
            token = (string)((Map)TeamTools.Run(claim))["token"];
            var until = UnityEditor.EditorApplication.timeSinceStartup + 1.05;
            while (UnityEditor.EditorApplication.timeSinceStartup < until) yield return null;
            var edit = D(("teamToken", token), ("action", "set"), ("instanceId", ToolRegistry.GetObjectId(child)));
            Assert.AreEqual("RESERVATION_EXPIRED", ((Map)ToolRegistry.Execute("manage_transform", edit))["code"]);
            Assert.IsFalse(MiniJSON.Serialize(Run("status")).Contains(ToolRegistry.GetObjectId(root)));
        }

        [Test]
        public void StatusReportsCapabilityAndPollingContinuesDuringClaims()
        {
            token = (string)Run("claim", root)["token"];
            Assert.AreEqual(true, Run("status")["universalReservations"]);
            var poll = D(("action", "build_status"));
            var build = (Map)ToolRegistry.Execute("manage_build", poll);
            Assert.IsFalse(build.TryGetValue("code", out var buildCode) && Equals(buildCode, "RESOURCE_HELD"));
            poll = D(("action", "status"), ("runId", "unrelated"));
            if (ToolRegistry.IsMainThreadFree("run_tests", poll))
            {
                var tests = (Map)ToolRegistry.Execute("run_tests", poll);
                Assert.AreEqual("no_run", tests["status"]);
            }
            Assert.AreEqual("RESOURCE_HELD", ((Map)ToolRegistry.Execute("run_tests", D(("action", "run"))))["code"]);
        }

        [Test]
        public void ClaimAndScopedBatchStayOutOfPublicJobsAndReplayResults()
        {
            Assert.IsTrue(MCPServer.PrivateReservationCall("team", D(("action", "claim"))));
            Assert.IsFalse(MCPServer.PrivateReservationCall("team", D(("action", "status"))));
            Assert.IsTrue(MCPServer.PrivateReservationCall("team", D(("action", "release"), ("token", "private"))));
            Assert.IsTrue(MCPServer.PrivateReservationCall("batch", D(("operations",
                L(D(("command", "unity_team"), ("parameters", D(("action", "$0.action")))))))));
            Assert.IsTrue(MCPServer.PrivateReservationCall("batch", D(("operations",
                L(D(("tool", "manage_transform"), ("params", D(("teamToken", "private")))))))));
            StringAssert.Contains("RESERVATION_RESPONSE_PRIVATE", MCPServer.PrivateReservationReceipt("request"));
        }

        [Test]
        public void DispatchChecksScopedGlobalAndNestedOperations()
        {
            token = (string)Run("claim", root)["token"];
            var edit = D(("action", "set"), ("instanceId", ToolRegistry.GetObjectId(child)), ("position", D(("x", 4))));
            Assert.AreEqual("RESOURCE_HELD", ((Map)ToolRegistry.Execute("manage_transform", edit))["code"]);
            Assert.AreEqual("RESOURCE_HELD", ((Map)ToolRegistry.Execute("manage_editor", D(("action", "refresh_assets"))))["code"]);
            var batch = D(("operations", L(D(("tool", "manage_transform"), ("params", edit)))));
            ToolRegistry.Execute("batch", batch);
            Assert.AreEqual(0, child.transform.position.x);
            batch["teamToken"] = token;
            var result = ToolRegistry.Execute("batch", batch);
            Assert.AreEqual(4, child.transform.position.x, MiniJSON.Serialize(result));
            Assert.IsFalse(MiniJSON.Serialize(result).Contains(token));
            edit["instanceId"] = ToolRegistry.GetObjectId(other);
            ToolRegistry.Execute("manage_transform", edit);
            Assert.AreEqual(4, other.transform.position.x);
            edit["teamToken"] = token;
            Assert.AreEqual("OUTSIDE_RESERVATION", ((Map)ToolRegistry.Execute("manage_transform", edit))["code"]);
            Assert.AreEqual(true, Run("release")["success"]);
            Assert.AreEqual("RESERVATION_EXPIRED", ((Map)ToolRegistry.Execute("manage_transform", edit))["code"]);
        }

        [Test]
        public void FutureAssetConflictsWithoutCreatingFiles()
        {
            var path = "Assets/Reservation-" + System.Guid.NewGuid().ToString("N") + ".inputactions";
            var claim = D(("action", "claim"), ("actor", "builder"), ("resources", L("new:" + path)));
            token = (string)((Map)TeamTools.Run(claim))["token"];
            var args = D(("action", "apply"), ("path", path));
            Assert.AreEqual("RESOURCE_HELD", ((Map)ToolRegistry.Execute("manage_input_actions", args))["code"]);
            args["teamToken"] = token;
            var result = (Map)ToolRegistry.Execute("manage_input_actions", args);
            Assert.AreNotEqual("RESOURCE_HELD", result["code"]);
            Assert.IsFalse(MiniJSON.Serialize(result).Contains(token));
            Assert.IsFalse(System.IO.File.Exists(path));
        }

        [Test]
        public void ClaimGuardsDescendantsAndReviewedEdits()
        {
            token = (string)Run("claim", root)["token"];
            Assert.AreEqual("RESOURCE_HELD", Run("claim", child, "reviewer")["code"]);
            Assert.AreEqual("RESERVATION_EXPIRED", Run("release", null, "reviewer")["code"]);
            Assert.IsFalse(MiniJSON.Serialize(Run("status")).Contains(token));
            var query = D(("rootId", ToolRegistry.GetObjectId(root)), ("components", L(D(("type", "BoxCollider")))));
            var edit = D(("query", query), ("enabled", false), ("component", 0));
            Assert.AreEqual("RESOURCE_HELD", ((Map)SceneQueryTools.Edit(edit))["code"]);
            edit["teamToken"] = token;
            string before = (string)Run("inspect", root)["revision"];
            var preview = (Map)SceneQueryTools.Edit(edit);
            edit["action"] = "apply";
            edit["expectedPlanHash"] = preview["planHash"];
            Assert.AreEqual(true, ((Map)SceneQueryTools.Edit(edit))["applied"]);
            Assert.IsFalse(child.GetComponent<BoxCollider>().enabled);
            Assert.AreNotEqual(before, Run("inspect", root, "other", before)["revision"]);
            Assert.AreEqual("OUTSIDE_RESERVATION", TeamTools.Guard(edit, new Object[]{child.transform, other.transform})["code"]);
            Assert.IsFalse(MiniJSON.Serialize(Run("history")).Contains(token));
            Assert.AreEqual(true, Run("renew")["success"]);
            Assert.AreEqual(true, Run("release")["success"]);
            Assert.AreEqual("RESERVATION_EXPIRED", ((Map)SceneQueryTools.Edit(edit))["code"]);
        }

        [Test]
        public void DescendantPreventsParentAndInspectionRevalidates()
        {
            token = (string)Run("claim", child)["token"];
            Assert.AreEqual("RESOURCE_HELD", Run("claim", root, "other")["code"]);
            var revision = (string)Run("inspect", child)["revision"];
            Assert.AreEqual(true, Run("inspect", child, "other", revision)["unchanged"]);
            child.transform.position += Vector3.up;
            Assert.AreNotEqual(revision, Run("inspect", child, "other", revision)["revision"]);
            Assert.IsTrue(Run("check").ContainsKey("snapshot"));
        }

        [Test]
        public void StatusPagesAreBoundedAndFiltered()
        {
            var tokens = new List<string>();
            try
            {
                for (int i=0; i<5; ++i)
                {
                    var go = new GameObject("Marker");
                    go.transform.SetParent(root.transform, false);
                    tokens.Add((string)Run("claim", go)["token"]);
                }
                var page = (Map)TeamTools.Run(D(("actor","reader"),("action","status"),("filterActor","builder")));
                Assert.AreEqual(true, page["more"]);
                Assert.AreEqual(4, ((Map[])page["claims"]).Length);
                var last = (Map)TeamTools.Run(D(("actor","reader"),("action","status"),("filterActor","builder"),("offset",4)));
                Assert.AreEqual(1, ((Map[])last["claims"]).Length);
                Assert.AreEqual(false, last["more"]);
            }
            finally { foreach (string t in tokens) TeamTools.Run(D(("actor","builder"),("action","release"),("token",t))); }
        }

        [Test]
        public void ClaimsAreAtomicAndRejectStaleIds()
        {
            Assert.IsTrue(((Map)TeamTools.Run(D(("action","claim"),("actor","a"),("resources",L(ToolRegistry.GetObjectId(root),"Assets/../Bad"))))).ContainsKey("error"));
            token = (string)Run("claim", root)["token"];
            Object.DestroyImmediate(root);
            Assert.AreEqual("RESERVATION_EXPIRED", Run("renew")["code"]);
        }
    }
}
#endif
