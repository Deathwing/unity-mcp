using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class PlayerWorldTests
    {
        [Test]
        public void WorldResolvesEscapedPathsAndDoesNotGuessAmongDuplicateObjects()
        {
            var root = new GameObject("McpWorldProbe");
            try
            {
                var actor = new GameObject("Courier/One");
                actor.transform.SetParent(root.transform, false);
                actor.tag = "Player";
                var gate = new GameObject("ExitGate");
                gate.transform.SetParent(root.transform, false);
                gate.transform.position = new Vector3(3, 4, 0);
                var args = new Map { ["actor"] = "/McpWorldProbe/Courier~1One", ["destination"] = "/McpWorldProbe/ExitGate" };
                args[PlayerArgs.TimeoutKey] = 30000;
                Map Survey() => (Map)PlayerWorld.Read(args);
                var sample = Survey();
                Assert.AreEqual(5d, sample["distance"]);
                Assert.AreEqual("Player tag", ((Map)sample["actor"])["evidence"]);
                var other = new GameObject("Courier/One");
                other.transform.SetParent(root.transform, false);
                var ambiguous = Survey();
                Assert.IsNull(ambiguous["actor"]);
                Assert.AreEqual(2, ambiguous["actorCount"]);
                Assert.IsFalse(ambiguous.ContainsKey("distance"));
                other.SetActive(false);
                Assert.AreEqual(1, Survey()["actorCount"]);
            }
            finally { Object.DestroyImmediate(root); }
        }

        [Test]
        public void AutomaticObjectivesUseRoleEvidenceAndNeverChooseTheFirstOfTwo()
        {
            var root = new GameObject("McpWorldSurvey");
            try
            {
                var args = new Map { ["actor"] = "/McpWorldSurvey/Courier", ["seek"] = "goal" };
                GameObject Child(string name)
                {
                    var go = new GameObject(name);
                    go.transform.SetParent(root.transform, false);
                    return go;
                }
                Map Survey() => (Map)PlayerWorld.Read(args);
                var courier = Child("Courier");
                courier.tag = "Player";
                int baseline = (int)Survey()["destinationCount"];
                Child("Aggregate");
                Child("SpikeGate");
                Child("WorldGoal").SetActive(false);
                Assert.AreEqual(baseline, Survey()["destinationCount"]);
                Child("NorthGate");
                var sample = Survey();
                Assert.AreEqual(baseline + 1, sample["destinationCount"]);
                if (baseline == 0 && (bool)sample["complete"])
                {
                    Assert.AreEqual("goal name: Gate", ((Map)sample["destination"])["evidence"]);
                    Assert.AreEqual("potentialGoal", ((Map)sample["destination"])["role"]);
                }
                Child("Marker").tag = "Finish";
                var ambiguous = Survey();
                Assert.AreEqual(baseline + 2, ambiguous["destinationCount"]);
                Assert.IsNull(ambiguous["destination"]);
                args["seek"] = "pickup";
                int pickups = (int)Survey()["destinationCount"];
                Child("Keyboard");
                Child("SilverKey");
                Assert.AreEqual(pickups + 1, Survey()["destinationCount"]);
                Child("Courier");
                Assert.AreEqual(true, Survey()["ambiguousPaths"]);
                Assert.AreEqual(false, Survey()["complete"]);
            }
            finally { Object.DestroyImmediate(root); }
        }

        [Test]
        public void OutcomeSurveyTracksAnInactiveMarkerAndConsumedCandidateWithoutChoosingItAsTheGoal()
        {
            var root = new GameObject("McpWorldProof");
            try
            {
                var args = new Map {
                    ["actor"] = "/McpWorldProof/Hero",
                    ["destination"] = "/McpWorldProof/Gate",
                    ["verify"] = "/McpWorldProof/HUD/Finish"
                };
                GameObject Child(string name)
                {
                    var go = new GameObject(name);
                    go.transform.SetParent(root.transform, false);
                    return go;
                }
                Map Survey() => (Map)PlayerWorld.Read(args);
                Map Proof() => (Map)Survey()["verification"];
                Child("Hero");
                Child("Gate");
                var parent = Child("HUD");
                var indicator = new GameObject("Finish", typeof(RectTransform));
                indicator.transform.SetParent(parent.transform, false);
                parent.SetActive(false);
                var start = Proof();
                Assert.AreEqual(1, start["markerCount"]);
                var marker = (Map)start["marker"];
                Assert.AreEqual(false, marker["active"]);
                int baseline = (int)start["candidateCount"];
                var key = Child("GateKey");
                var current = Proof();
                Assert.AreEqual(baseline + 1, current["candidateCount"]);
                if (baseline == 0) Assert.AreEqual("potentialPickup", ((Map)current["candidate"])["role"]);
                Object.DestroyImmediate(key);
                Assert.AreEqual(baseline, Proof()["candidateCount"]);
                var lever = Child("DoorSwitch");
                var light = Child("Lamp");
                light.transform.SetParent(lever.transform, false);
                light.SetActive(false);
                current = Proof();
                Assert.AreEqual(baseline + 1, current["candidateCount"]);
                if (baseline == 0)
                {
                    Assert.AreEqual("potentialSwitch", ((Map)current["candidate"])["role"]);
                    Assert.AreEqual(0, ((Map)current["candidate"])["activeChildren"]);
                    light.SetActive(true);
                    Assert.AreEqual(1, ((Map)Proof()["candidate"])["activeChildren"]);
                }
                parent.SetActive(true);
                current = Proof();
                Assert.AreEqual(marker["id"], ((Map)current["marker"])["id"]);
                Assert.AreEqual(true, ((Map)current["marker"])["active"]);
                var duplicate = Child("Finish");
                duplicate.transform.SetParent(parent.transform, false);
                duplicate.SetActive(false);
                Assert.AreEqual(2, Proof()["markerCount"]);
                Assert.IsNull(Proof()["marker"]);
                args["verify"] = "/McpWorldProof/Absent";
                Assert.AreEqual(0, Proof()["markerCount"]);
            }
            finally { Object.DestroyImmediate(root); }
        }

        [Test]
        public void MultipleCandidatesTrackIdentityAndLampSwapsAndRejectTruncation()
        {
            var root = new GameObject("McpWorldChain");
            try
            {
                var args = new Map {
                    ["actor"] = "/McpWorldChain/Hero", ["destination"] = "/McpWorldChain/Gate",
                    ["verify"] = "/McpWorldChain/Resolved", ["multi"] = true
                };
                GameObject Child(string name, GameObject parent = null)
                {
                    var go = new GameObject(name);
                    go.transform.SetParent((parent ?? root).transform, false);
                    return go;
                }
                Map Proof() => (Map)((Map)PlayerWorld.Read(args))["verification"];
                Child("Hero");
                Child("Gate");
                var marker = Child("Resolved");
                marker.SetActive(false);
                var key = Child("Key");
                var lever = Child("Switch");
                var blue = Child("Blue", lever);
                var green = Child("Green", lever);
                green.SetActive(false);
                Assert.IsFalse(Proof().ContainsKey("buildGuid"));
                args["memory"] = true;
                var first = Proof();
                Assert.AreEqual(Application.buildGUID, first["buildGuid"]);
                var initialMarker = (Map)first["marker"];
                var markerShape = (string)initialMarker["shape"];
                Object.DestroyImmediate(marker);
                marker = Child("Resolved");
                marker.SetActive(false);
                var restored = (Map)Proof()["marker"];
                Assert.AreEqual(markerShape, restored["shape"]);
                Child("Replacement", marker);
                Assert.AreNotEqual(markerShape, ((Map)Proof()["marker"])["shape"]);
                var rows = (List<Map>)first["candidates"];
                Assert.AreEqual(2, first["candidateCount"]);
                Assert.IsNull(first["candidate"]);
                Assert.AreEqual("/McpWorldChain/Key", rows[0]["path"]);
                Assert.AreEqual("/McpWorldChain/Switch", rows[1]["path"]);
                Assert.AreEqual(64, ((string)first["candidatesHash"]).Length);
                Assert.AreEqual(first["candidatesHash"], Proof()["candidatesHash"]);
                blue.SetActive(false);
                green.SetActive(true);
                var swapped = Proof();
                var lamp = ((List<Map>)swapped["candidates"])[1];
                Assert.AreEqual(rows[1]["activeChildren"], lamp["activeChildren"]);
                Assert.AreEqual(rows[1]["childrenHash"], lamp["childrenHash"]);
                Assert.AreEqual(rows[1]["shape"], lamp["shape"]);
                Assert.AreNotEqual(rows[1]["indicators"], lamp["indicators"]);
                Assert.AreNotEqual(rows[1]["activeHash"], lamp["activeHash"]);
                Assert.AreNotEqual(first["candidatesHash"], swapped["candidatesHash"]);
                key.SetActive(false);
                var consumed = Proof();
                Assert.AreEqual(lamp["id"], ((Map)consumed["candidate"])["id"]);
                Assert.AreNotEqual(swapped["candidatesHash"], consumed["candidatesHash"]);
                for (int i = 0; i < 4; i++) Child("Key" + i);
                var truncated = Proof();
                Assert.AreEqual(5, truncated["candidateCount"]);
                Assert.AreEqual(4, ((List<Map>)truncated["candidates"]).Count);
                Assert.IsFalse(truncated.ContainsKey("candidatesHash"));
            }
            finally { Object.DestroyImmediate(root); }
        }

        [Test]
        public void WorldRejectsLooseTargetsAndNonSurveyOptions()
        {
            Assert.Throws<PlayerCommandException>(() => PlayerWorld.Read(new Map { ["actor"] = "player" }));
            Assert.Throws<PlayerCommandException>(() => PlayerWorld.Read(new Map { ["keys"] = "w" }));
            Assert.Throws<PlayerCommandException>(() => PlayerWorld.Read(new Map { ["seek"] = "enemy" }));
            Assert.Throws<PlayerCommandException>(() => PlayerWorld.Read(new Map { ["seek"] = "goal", ["destination"] = "/Gate" }));
            Assert.Throws<PlayerCommandException>(() => PlayerWorld.Read(new Map { ["verify"] = "LooseName" }));
            Assert.Throws<PlayerCommandException>(() => PlayerWorld.Read(new Map { ["multi"] = true }));
            Assert.Throws<PlayerCommandException>(() => PlayerWorld.Read(new Map { ["memory"] = true, ["verify"] = "/HUD" }));
            Assert.Throws<PlayerCommandException>(() => PlayerWorld.Read(new Map { ["verify"] = "/HUD", ["multi"] = "true" }));
        }
    }
}
