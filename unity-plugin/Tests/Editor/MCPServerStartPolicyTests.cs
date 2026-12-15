// MCPServerStartPolicyTests — when the editor-side server opens a listener:
// UNITY_MCP_DISABLE opts out; headless test runs (-batchmode -runTests) stay
// port-free unless UNITY_MCP_PORT is set explicitly.

#if UNITY_EDITOR

using NUnit.Framework;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace UnityMCP.Tests
{
    public class MCPServerStartPolicyTests
    {
        private static readonly string[] Interactive = { "Unity.exe", "-projectPath", "P" };

        [Test]
        public void ClientCapacityUsesFirstValidOverrideAndLeavesMissingFileAbsent()
        {
            var file = Path.Combine(Path.GetTempPath(), System.Guid.NewGuid().ToString("N") + ".json");
            var warnings = new List<string>();
            try
            {
                Assert.AreEqual((8, "default"), MCPServer.ResolveClientCapacity(Interactive, null, file, warnings.Add));
                Assert.IsFalse(File.Exists(file));
                File.WriteAllText(file, "{\"maxClients\":12}", new System.Text.UTF8Encoding(true));
                var validArgs = new[] { "Unity", "-unityMcpMaxClients", "64" };
                var invalidArgs = new[] { "Unity", "-unityMcpMaxClients" };
                Assert.AreEqual((64, "argument"), MCPServer.ResolveClientCapacity(validArgs, "1", file, warnings.Add));
                Assert.AreEqual((1, "environment"), MCPServer.ResolveClientCapacity(invalidArgs, "1", file, warnings.Add));
                Assert.AreEqual((12, "project"), MCPServer.ResolveClientCapacity(invalidArgs, "65", file, warnings.Add));
                Assert.AreEqual(3, warnings.Count);
            }
            finally { File.Delete(file); }
        }

        [TestCase("{")]
        [TestCase("{\"maxClients\":12} trailing")]
        [TestCase("{\"maxClients\":\"12\"}")]
        [TestCase("{\"maxClients\":1.5}")]
        [TestCase("{\"maxClients\":01}")]
        [TestCase("{\"maxClients\":0}")]
        [TestCase("{\"maxClients\":65}")]
        public void InvalidProjectCapacityWarnsAndUsesDefault(string json)
        {
            var file = Path.GetTempFileName();
            try
            {
                File.WriteAllText(file, json);
                var warnings = new List<string>();
                Assert.AreEqual((8, "default"), MCPServer.ResolveClientCapacity(Interactive, null, file, warnings.Add));
                Assert.AreEqual(1, warnings.Count);
            }
            finally { File.Delete(file); }
        }

        [Test]
        public void RestoredReservationsHonorSmallerLimitAndAdmissionUsesLargerLimit()
        {
            var previous = Enumerable.Range(0, 8).Select(i => new string((char)('0' + i), 64)).ToArray();
            var pending = new HashSet<string>(MCPServer.ReloadReservations(System.Array.Empty<string>(), previous, 2));
            Assert.AreEqual(2, pending.Count);
            Assert.IsFalse(MCPServer.TryTakeSlot(0, pending, "newcomer", false, 2));
            Assert.IsTrue(MCPServer.TryTakeSlot(0, pending, previous[0], false, 2));
            Assert.IsTrue(MCPServer.TryTakeSlot(1, pending, previous[1], false, 2));
            Assert.IsFalse(MCPServer.TryTakeSlot(2, pending, previous[2], false, 2));
            Assert.IsTrue(MCPServer.TryTakeSlot(11, pending, null, false, 12));
            Assert.IsFalse(MCPServer.TryTakeSlot(12, pending, null, false, 12));
        }

        [Test]
        public void TransitionOwnerDisconnectingBeforeReloadRetainsOnePlaceOnBothSides()
        {
            var owner = new string('a', 64);
            var newcomer = new string('b', 64);
            var peers = Enumerable.Range(0, 7).Select(i => new string((char)('0' + i), 64)).ToList();
            var transitionClients = peers.Append(owner).ToArray();
            var pending = new HashSet<string>();

            Assert.IsFalse(MCPServer.TryTakeTransitionSlot(peers, pending, transitionClients, newcomer, true));
            Assert.IsTrue(MCPServer.TryTakeTransitionSlot(peers, pending, transitionClients, owner, true));
            pending.UnionWith(MCPServer.ReloadReservations(peers, transitionClients));
            Assert.AreEqual(8, pending.Count);
            Assert.IsFalse(MCPServer.TryTakeSlot(0, pending, newcomer, false));
            for (int i = 0; i < peers.Count; i++)
                Assert.IsTrue(MCPServer.TryTakeSlot(i, pending, peers[i], false));
            Assert.IsFalse(MCPServer.TryTakeSlot(7, pending, newcomer, false));
            Assert.IsTrue(MCPServer.TryTakeSlot(7, pending, owner, false));
        }

        [Test]
        public void CompletedTransitionReleasesDisconnectedSeatAndKeepsAdmittedLegacyPeers()
        {
            var legacyPeers = Enumerable.Repeat<string>(null, 7).ToList();
            var owner = new string('a', 64);
            Assert.IsTrue(MCPServer.TryTakeTransitionSlot(legacyPeers, new HashSet<string>(),
                System.Array.Empty<string>(), null, true));
            CollectionAssert.AreEqual(new[] { owner },
                MCPServer.ReloadReservations(legacyPeers, new[] { owner, new string('b', 64) }));
        }

        [Test]
        public void PlayReloadHoldsOnlyTheReservedPlacesUntilClaimOrExpiry()
        {
            var reserved = new System.Collections.Generic.HashSet<string> { "owner", "collaborator" };
            Assert.IsTrue(MCPServer.TryTakeSlot(5, reserved, null, false));
            Assert.IsFalse(MCPServer.TryTakeSlot(6, reserved, "newcomer", false));
            Assert.IsTrue(MCPServer.TryTakeSlot(6, reserved, "owner", false));
            Assert.IsFalse(MCPServer.TryTakeSlot(7, reserved, "owner", false));
            Assert.IsTrue(MCPServer.TryTakeSlot(7, reserved, null, true));
            Assert.IsFalse(MCPServer.TryTakeSlot(8, reserved, "collaborator", true));
        }

        private static readonly string[] CiTests = { "Unity.exe", "-batchmode", "-projectPath", "P", "-runTests", "-testPlatform", "EditMode" };

        [Test]
        public void Disable_EnvVar_PreventsStart()
        {
            foreach (var v in new[] { "1", "true", "TRUE", " yes " })
            {
                Assert.IsFalse(MCPServer.ShouldStartServer(v, "55180", false, Interactive, out var reason), v);
                StringAssert.Contains("UNITY_MCP_DISABLE", reason);
            }
            Assert.IsTrue(MCPServer.ShouldStartServer("0", null, false, Interactive, out _));
            Assert.IsTrue(MCPServer.ShouldStartServer("", null, false, Interactive, out _));
            Assert.IsTrue(MCPServer.ShouldStartServer(null, null, false, Interactive, out _));
        }

        [Test]
        public void BatchModeTestRun_WithoutExplicitPort_DoesNotStart()
        {
            Assert.IsFalse(MCPServer.ShouldStartServer(null, null, true, CiTests, out var reason));
            StringAssert.Contains("-runTests", reason);
            Assert.IsFalse(MCPServer.ShouldStartServer(null, "  ", true, CiTests, out _), "blank port is not explicit");
            Assert.IsTrue(MCPServer.ShouldStartServer(null, "55180", true, CiTests, out _), "explicit UNITY_MCP_PORT keeps the server");
            Assert.IsTrue(MCPServer.ShouldStartServer(null, null, true, new[] { "Unity.exe", "-batchmode", "-projectPath", "P" }, out _), "plain batchmode (live automation) still starts");
            Assert.IsTrue(MCPServer.ShouldStartServer(null, null, false, CiTests, out _), "-runTests in an interactive editor still starts");
        }
    }
}

#endif
