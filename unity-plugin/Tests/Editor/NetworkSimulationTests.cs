using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityMCP.Runtime;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class NetworkSimulationTests
    {
        private const string Channel = "mcp-fixture";
        private static Row Start() => new Row
        {
            ["channel"] = Channel, ["action"] = "apply", ["lease"] = Guid.NewGuid().ToString("N"),
            ["durationMs"] = 1000, ["latencyMs"] = 100, ["seed"] = 42
        };

        [Test]
        public void DelayedPacketsAreCopiedAndOrderedAndASecondOwnerIsRefused()
        {
            double now = 0;
            var delivered = new List<byte>();
            using var link = new MCPNetworkLink(Channel, b => delivered.Add(b[0]), null, () => now);
            var args = Start();
            MCPNetworkLink.Control(args);
            Assert.Throws<PlayerCommandException>(() => MCPNetworkLink.Control(Start()));
            var packet = new byte[] { 1 };
            link.Send(packet);
            packet[0] = 2;
            link.Send(packet);
            now = .05; link.Pump();
            Assert.IsEmpty(delivered);
            now = .11; link.Pump();
            CollectionAssert.AreEqual(new byte[] { 1, 2 }, delivered);
            var stranger = Start(); stranger["action"] = "restore";
            Assert.Throws<PlayerCommandException>(() => MCPNetworkLink.Control(stranger));
            args["action"] = "restore";
            var status = (Row)MCPNetworkLink.Control(args);
            Assert.AreEqual(false, status["active"]);
            Assert.AreEqual(2, status["delivered"]);
            link.Send(new byte[] { 3 });
            Assert.AreEqual(3, delivered.Count);
        }

        [Test]
        public void LinkRecoversAfterDisconnectAndExpiresEvenWithoutAnExplicitRestore()
        {
            double now = 0;
            var events = new List<bool>();
            var receipt = new List<byte>();
            using var link = new MCPNetworkLink(Channel, b => receipt.Add(b[0]), events.Add, () => now);
            var args = Start();
            args["disconnectMs"] = 200;
            args["lossPercent"] = 100;
            MCPNetworkLink.Control(args);
            link.Send(new byte[] { 1 });
            now = .25; link.Send(new byte[] { 2 });
            now = 1.2; link.Pump(); link.Send(new byte[] { 3 });
            CollectionAssert.AreEqual(new[] { false, true }, events);
            CollectionAssert.AreEqual(new byte[] { 3 }, receipt);
            var result = (Row)MCPNetworkLink.Status(args);
            Assert.AreEqual(1, result["disconnectedDrops"]);
            Assert.AreEqual(1, result["lost"]);
            Assert.AreEqual(false, result["active"]);
        }

        [Test]
        public void InvalidProfileDoesNotArmAndDisposalDropsDelayedPayloads()
        {
            var args = Start();
            using (var link = new MCPNetworkLink(Channel, _ => { }, null, () => 0))
            {
                args["jitterMs"] = 200;
                Assert.Throws<PlayerCommandException>(() => MCPNetworkLink.Control(args));
                Assert.AreEqual(false, ((Row)MCPNetworkLink.Status(args))["active"]);
                args["jitterMs"] = 20;
                MCPNetworkLink.Control(args);
                link.Send(new byte[] { 5 });
                Assert.AreEqual(1, ((Row)MCPNetworkLink.Status(args))["queued"]);
            }
            Assert.Throws<PlayerCommandException>(() => MCPNetworkLink.Status(args));
        }
    }
}
