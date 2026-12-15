using System;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityMCP.Missions;

namespace Asterion.Tests
{
    public sealed class FerryTests
    {
        static MissionSession NewSession()
        {
            var asset = AssetDatabase.LoadAssetAtPath<TextAsset>("Assets/Ferry/LastFerry.json");
            Assert.IsNotNull(asset);
            return new MissionSession(JsonUtility.FromJson<MissionRules>(asset.text));
        }

        static void Do(MissionSession s, string id)
        {
            bool accepted = s.TryApply(id, "", s.Sequence, out var reason);
            Assert.IsTrue(accepted, id + " rejected: " + reason);
            Assert.AreEqual(1, s.Snapshot().values.Count(v => v.key == "battery"));
        }

        [Test]
        public void StandardLabProfilesAreSeparateAndCannotSupplyAPath()
        {
            var game = Type.GetType("FerryGame, Assembly-CSharp", true);
            var method = game.GetMethod("ProfileName", System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Static);
            string Name(string lab, string survey = null) =>
                (string)method.Invoke(null, new object[] { lab, survey });
            Assert.IsNull(Name(null));
            Assert.AreEqual("trial-seed-1", Name(null, "seed-1"));
            string captain = Name("test-run/captain");
            StringAssert.IsMatch("^lab-[0-9A-F]{32}$", captain);
            Assert.AreNotEqual(captain, Name("test-run/crew"));
            Assert.AreEqual(captain, Name("test-run/captain", "unrelated"));
            StringAssert.IsMatch("^lab-[0-9A-F]{32}$", Name("../../save"));
            StringAssert.IsMatch("^trial-[a-f0-9]{32}$", Name(null, "../../save"));
        }

        [TestCase("cliff")]
        [TestCase("dock")]
        public void ResumeWithOneBatteryAndFinish(string path)
        {
            var s = NewSession();
            Do(s, "pick_up");
            if (path == "dock") Do(s, "install_crane");
            var save = s.Save();
            s = NewSession();
            s.Restore(save);
            if (path == "dock")
            {
                Assert.AreEqual("crane", s["battery"]);
                Assert.AreEqual("lowered", s["gangway"]);
                Do(s, "remove_crane");
            }
            Do(s, "walk_" + path);
            Do(s, "install_beacon");
            Do(s, "signal_ferry");
            Assert.AreEqual(path, s["path"]);
            Assert.IsTrue(s.Won);
        }

        [Test]
        public void MissingOwnerIsDetectedBeforeLiveProgressChanges()
        {
            var s = NewSession();
            Do(s, "pick_up");
            Do(s, "install_crane");
            var save = s.Save();
            var broken = s.Snapshot();
            broken.values = broken.values.Where(v => v.key != "battery").ToArray();
            var ex = Assert.Throws<ArgumentException>(() => s.Restore(JsonUtility.ToJson(broken)));
            StringAssert.Contains("battery", ex.Message);
            Assert.AreEqual(save, s.Save());
            var route = s.FindRoute();
            Assert.AreEqual("found", route.outcome);
            Assert.AreEqual("remove_crane", route.actions.First());
            foreach (var id in route.actions) Do(s, id);
            Assert.IsTrue(s.Won);
        }
    }
}
