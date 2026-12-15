#if UNITY_EDITOR
using System;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    internal class MultiplayerTests
    {
        static Map Call(string action, string path = "", int clients = 1, string approve = "", bool dryRun = false)
            => (Map)MultiplayerTools.Run(new Map { ["action"] = action, ["path"] = path, ["clients"] = clients,
                ["expectedPlanHash"] = approve, ["confirm"] = approve != "", ["dryRun"] = dryRun });

        [Test] public void ReportsOwnEditorWithoutCommandLine()
        {
            var status = Call("status");
            Assert.AreEqual(System.Diagnostics.Process.GetCurrentProcess().Id, status["pid"]);
            Assert.IsFalse(status.ContainsKey("arguments"));
#if !UNITY_6000_6_OR_NEWER
            Assert.AreEqual(false, status["native"]);
            StringAssert.Contains("6000.6", MiniJSON.Serialize(Call("list")));
#endif
        }

#if UNITY_6000_6_OR_NEWER
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(3)]
        public void NativeScenarioRoundTripsWithoutStartingOrChangingSelection(int clients)
        {
            string path = "Assets/MultiplayerTest" + Guid.NewGuid().ToString("N") + ".asset";
            var before = Call("status");
            try
            {
                var plan = Call("create", path, clients);
                Assert.IsTrue(plan.ContainsKey("planHash"), MiniJSON.Serialize(plan));
                string hash = (string)plan["planHash"];
                Assert.IsFalse((bool)Call("create", path, clients, hash, true)["applied"]);
                Assert.IsFalse(Call("create", path, (clients + 1) % 4, hash).ContainsKey("applied"));
                Assert.IsFalse(System.IO.File.Exists(path));
                var made = Call("create", path, clients, hash);
                Assert.IsTrue(made.ContainsKey("guid"), MiniJSON.Serialize(made));
                Assert.IsFalse(Call("create", path, clients, hash).ContainsKey("guid"));
                UnityEngine.Resources.UnloadAsset(AssetDatabase.LoadMainAssetAtPath(path));
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                var inspected = Call("inspect", path);
                Assert.IsTrue(inspected.ContainsKey("players"), MiniJSON.Serialize(inspected));
                Assert.AreEqual(MiniJSON.Serialize(plan["players"]), MiniJSON.Serialize(inspected["players"]));
                Assert.IsTrue(((string[])Call("list")["paths"]).Contains(path));
                Assert.AreEqual(before["active"], Call("status")["active"]);
                Assert.AreEqual(before["state"], Call("status")["state"]);
            }
            finally { AssetDatabase.DeleteAsset(path); }
        }

        [Test] public void RejectsUnrelatedSessionsAndInvalidTargets()
        {
            if (!string.IsNullOrEmpty(SessionState.GetString("UnityMCP.MPPM.selected", "")))
                Assert.Ignore("A multiplayer test session is already running.");
            Assert.IsFalse(Call("stop", approve: "yes").ContainsKey("applied"));
            Assert.IsFalse(Call("restore", approve: "yes").ContainsKey("applied"));
            Assert.IsFalse(Call("create", "Assets/../Foo.asset").ContainsKey("planHash"));
            Assert.IsFalse(Call("create", "Assets/Foo.asset", 4).ContainsKey("planHash"));
            Assert.IsFalse(Call("start", "Packages/Test.asset").ContainsKey("planHash"));
        }
#endif
    }
}
#endif
