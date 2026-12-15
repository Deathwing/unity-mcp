// PlayerBridgeRuntimeTests — the pure parts of the development-player bridge:
// per-process discovery file names and player ids, the discovery record,
// heartbeat and same-port cleanup, accept retry policy, where command results are
// serialized (main thread) and what an unserializable one returns, the UI selector grammar and
// change detection behind player_ui_click, coordinate spaces, key names (kept
// in step with simulate_input), and the blank-frame / downscale math of
// player_capture.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEngine;
using UnityEngine.TestTools;

using UnityMCP;
using UnityMCP.Runtime;

namespace UnityMCP.Tests
{
    public class PlayerBridgeRuntimeTests
    {
        [Test]
        public void RepeatedHandshakes_WriteTheSameUtf8WelcomeFrame()
        {
            const string token = "test-token";
            const string welcome = "{\"type\":\"welcome\",\"product\":\"Sternklänge\"}";
            var frame = PlayerBridge.EncodeLine(welcome);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    using var client = new TcpClient();
                    client.Connect((IPEndPoint)listener.LocalEndpoint);
                    var handler = PlayerBridge.HandleClientAsync(listener.AcceptTcpClient(), token, frame, timeout.Token);
                    try
                    {
                        using var stream = client.GetStream();
                        stream.ReadTimeout = 5000;
                        var hello = Encoding.UTF8.GetBytes("{\"type\":\"hello\",\"token\":\"" + token + "\"}\n");
                        stream.Write(hello, 0, hello.Length);
                        var received = new byte[frame.Length];
                        for (int offset = 0; offset < received.Length;)
                        {
                            int count = stream.Read(received, offset, received.Length - offset);
                            Assert.Greater(count, 0);
                            offset += count;
                        }
                        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(welcome + "\n"), received);
                    }
                    finally
                    {
                        client.Close();
                        Assert.IsTrue(handler.Wait(TimeSpan.FromSeconds(5)), "the connection handler ended");
                    }
                }
            }
            finally { listener.Stop(); }
        }

        [TestCase(false, false, false)]
        [TestCase(false, true, true)]
        [TestCase(true, false, true)]
        [TestCase(true, true, true)]
        public void RuntimeAdmission_RequiresEditorOrNativeDevelopment(bool editor, bool nativeDevelopment, bool expected)
        {
            Assert.AreEqual(expected, PlayerBridge.IsRuntimeAllowed(editor, nativeDevelopment));
        }

        // ─── Discovery ─────────────────────────────────────────────────

        [Test]
        public void PortFileName_IsPerProcess_AndGroupsByProduct()
        {
            var a = PlayerBridge.PortFileName("Co", "SpaceGame", 100);
            var b = PlayerBridge.PortFileName("Co", "SpaceGame", 200);
            var other = PlayerBridge.PortFileName("Co", "Other", 100);
            Assert.AreNotEqual(a, b, "two copies of one build must not share a discovery file");
            StringAssert.IsMatch(@"^unity-mcp-player\.[0-9a-f]{8}\.100\.port$", a);
            Assert.AreEqual(a.Split('.')[1], b.Split('.')[1], "same product hash");
            Assert.AreNotEqual(a.Split('.')[1], other.Split('.')[1]);
        }

        [Test]
        public void ResolvePlayerId_PrefersTheLaunchArgument_ThenTheEnvironment_ThenThePid()
        {
            Assert.AreEqual("host", PlayerBridge.ResolvePlayerId(new[] { "game.exe", "-mcpPlayerId", "host" }, "env", 42));
            Assert.AreEqual("client-2", PlayerBridge.ResolvePlayerId(new[] { "game.exe", "-MCPPLAYERID=client-2" }, null, 42));
            Assert.AreEqual("fromEnv", PlayerBridge.ResolvePlayerId(new[] { "game.exe" }, "fromEnv", 42));
            Assert.AreEqual("player-42", PlayerBridge.ResolvePlayerId(new[] { "game.exe", "-mcpPlayerId" }, "  ", 42));
            Assert.AreEqual("ab_b.c-d", PlayerBridge.ResolvePlayerId(new[] { "-mcpPlayerId", "a b/_b.c-d?" }, null, 1));
        }

        [Test]
        public void SanitizePlayerId_KeepsSafeCharactersOnly()
        {
            Assert.AreEqual("host1", PlayerBridge.SanitizePlayerId(" host 1 "));
            Assert.IsNull(PlayerBridge.SanitizePlayerId("///"));
            Assert.AreEqual(64, PlayerBridge.SanitizePlayerId(new string('x', 100)).Length);
        }

        private static string NewTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "unity-mcp-player-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static string WriteRecord(string dir, string name, int port, string token, int pid) =>
            WriteText(dir, name, MiniJSON.Serialize(new Dictionary<string, object> { { "port", port }, { "token", token }, { "pid", pid } }));

        private static string WriteText(string dir, string name, string text)
        {
            var path = Path.Combine(dir, name);
            File.WriteAllText(path, text);
            return path;
        }

        [Test]
        public void RemoveStalePortClaims_DeletesOnlyOtherRecordsClaimingTheBoundPort()
        {
            var dir = NewTempDir();
            try
            {
                var own = WriteRecord(dir, "unity-mcp-player.0badf00d.100.port", 52730, "mine", 100);
                var deadSamePort = WriteRecord(dir, "unity-mcp-player.0badf00d.200.port", 52730, "dead", 200);
                var deadLegacy = WriteRecord(dir, "unity-mcp-player.deadbeef.port", 52730, "dead2", 300);
                var otherPort = WriteRecord(dir, "unity-mcp-player.0badf00d.400.port", 52731, "live", 400);
                var unreadable = WriteText(dir, "unity-mcp-player.0badf00d.500.port", "{ half-written");
                var temp = WriteRecord(dir, "unity-mcp-player.0badf00d.600.port.600.tmp", 52730, "partial", 600);
                var unrelated = WriteRecord(dir, "unity-mcp-player.notes.txt", 52730, "x", 700);

                var removed = PlayerBridge.RemoveStalePortClaims(dir, 52730, "mine");

                CollectionAssert.AreEquivalent(new[] { "unity-mcp-player.0badf00d.200.port", "unity-mcp-player.deadbeef.port" }, removed);
                Assert.IsFalse(File.Exists(deadSamePort));
                Assert.IsFalse(File.Exists(deadLegacy));
                Assert.IsTrue(File.Exists(own), "this process's own record stays");
                Assert.IsTrue(File.Exists(otherPort), "a record on another port is another live player's business");
                Assert.IsTrue(File.Exists(unreadable), "never delete what cannot be read");
                Assert.IsTrue(File.Exists(temp));
                Assert.IsTrue(File.Exists(unrelated));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Test]
        public void DiscoveryRecord_IsProtocol3_WithProcessIdentity()
        {
            var started = new DateTime(2026, 10, 17, 12, 0, 0, DateTimeKind.Utc);
            var record = PlayerBridge.DiscoveryRecord(52730, "tok", 42, "host", "SpaceGame", "Co", "1.0", "WindowsPlayer", "6000.4.0f1",
                started, started.AddSeconds(-3), @"C:\Games\SpaceGame-Multiplayer.exe");
            Assert.AreEqual(3, record["protocol"]);
            Assert.AreEqual(PlayerBridge.ProtocolVersion, record["protocol"]);
            Assert.AreEqual(started.ToString("o"), record["startedAt"]);
            Assert.AreEqual(started.AddSeconds(-3).ToString("o"), record["processStartedAt"]);
            Assert.AreEqual(@"C:\Games\SpaceGame-Multiplayer.exe", record["executable"]);
            Assert.AreEqual(42, record["pid"]);

            var bare = PlayerBridge.DiscoveryRecord(1, "t", 2, "p", "P", "C", "v", "x", "u", started, null, null);
            Assert.IsFalse(bare.ContainsKey("processStartedAt"), "unknown process start time is omitted, not guessed");
            Assert.IsFalse(bare.ContainsKey("executable"));
        }

        [Test]
        public void PlausibleProcessStart_KeepsAValueThatAgreesWithTheEngineUptime_OnlyThat()
        {
            var bridge = new DateTime(2026, 10, 17, 12, 0, 0, DateTimeKind.Utc);
            var real = bridge.AddSeconds(-42); // 40 s of engine uptime plus 2 s before the engine clock started
            Assert.AreEqual(real, PlayerBridge.PlausibleProcessStart(real, bridge, 40));
            Assert.AreEqual(real, PlayerBridge.PlausibleProcessStart(real, bridge, -1), "unknown uptime: only the basic bounds apply");
            Assert.IsNull(PlayerBridge.PlausibleProcessStart(null, bridge, 40));
            Assert.IsNull(PlayerBridge.PlausibleProcessStart(new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc), bridge, 40), "epoch");
            Assert.IsNull(PlayerBridge.PlausibleProcessStart(DateTime.MinValue, bridge, -1), "default value");
            Assert.IsNull(PlayerBridge.PlausibleProcessStart(bridge.AddMinutes(10), bridge, -1), "after the bridge started");
            Assert.IsNull(PlayerBridge.PlausibleProcessStart(real.AddHours(-2), bridge, 40), "time-zone shifted earlier");
            Assert.IsNull(PlayerBridge.PlausibleProcessStart(real.AddMinutes(-30), bridge, 40), "half-hour zone offset");
            Assert.IsNull(PlayerBridge.PlausibleProcessStart(real, bridge, double.PositiveInfinity), "absurd uptime never throws");
        }

        [Test]
        public void Heartbeat_TouchesOwnFile_RewritesAMissingOne_LeavesAForeignOne()
        {
            var dir = NewTempDir();
            try
            {
                var path = Path.Combine(dir, "unity-mcp-player.0badf00d.100.port");
                var json = MiniJSON.Serialize(new Dictionary<string, object> { { "port", 52730 }, { "token", "mine" } });

                Assert.AreEqual("rewritten", PlayerBridge.Heartbeat(path, "mine", json, DateTime.UtcNow));
                Assert.AreEqual(json, File.ReadAllText(path));

                var old = DateTime.UtcNow.AddMinutes(-5);
                File.SetLastWriteTimeUtc(path, old);
                var now = DateTime.UtcNow;
                Assert.AreEqual("touched", PlayerBridge.Heartbeat(path, "mine", json, now));
                Assert.Greater(File.GetLastWriteTimeUtc(path), old.AddMinutes(4));

                File.WriteAllText(path, "{\"port\":52730,\"token\":\"someone-else\"}");
                File.SetLastWriteTimeUtc(path, old);
                Assert.AreEqual("foreign", PlayerBridge.Heartbeat(path, "mine", json, now));
                Assert.Less((File.GetLastWriteTimeUtc(path) - old).Duration().TotalSeconds, 1, "a foreign record is not kept alive");
            }
            finally { Directory.Delete(dir, true); }
        }

        [Test]
        public void AcceptRetryDelay_BacksOffThenGivesUp()
        {
            Assert.AreEqual(50, PlayerBridge.AcceptRetryDelayMs(1));
            Assert.AreEqual(100, PlayerBridge.AcceptRetryDelayMs(2));
            Assert.AreEqual(2000, PlayerBridge.AcceptRetryDelayMs(10));
            Assert.AreEqual(2000, PlayerBridge.AcceptRetryDelayMs(PlayerBridge.MaxAcceptFailures));
            Assert.AreEqual(-1, PlayerBridge.AcceptRetryDelayMs(PlayerBridge.MaxAcceptFailures + 1));
        }

        // ─── Command replies ───────────────────────────────────────────

        [Test]
        public void SerializeReply_TurnsAResultThatCannotBeWrittenIntoACodedError()
        {
            object Throws(int i) => i < 1 ? (object)i : throw new InvalidOperationException("boom");
            var reply = MiniJSON.Deserialize(PlayerBridge.SerializeReply("7", Enumerable.Range(0, 3).Select(Throws))) as Dictionary<string, object>;
            Assert.IsNotNull(reply);
            Assert.AreEqual("7", reply["id"]);
            Assert.AreEqual("PLAYER_RESULT_NOT_SERIALIZABLE", reply["code"]);
            StringAssert.Contains("InvalidOperationException: boom", reply["error"].ToString());
            Assert.IsFalse(reply.ContainsKey("result"));

            var ok = MiniJSON.Deserialize(PlayerBridge.SerializeReply("8", new Dictionary<string, object> { { "n", 1 } })) as Dictionary<string, object>;
            Assert.AreEqual("8", ok["id"]);
            Assert.AreEqual(1L, Convert.ToInt64(((Dictionary<string, object>)ok["result"])["n"]));
        }

        [Test]
        public void RunCommandAsync_SerializesAMainThreadResultOnTheMainThread()
        {
            var main = Thread.CurrentThread.ManagedThreadId;
            // Lazy: each element reads the thread that enumerates it, which is the serializer's thread.
            Func<Dictionary<string, object>, object> lazy = _ => Enumerable.Range(0, 2).Select(i => (object)Thread.CurrentThread.ManagedThreadId);
            Func<Dictionary<string, object>, object> lazyTask = _ => Task.FromResult<object>(Enumerable.Range(0, 1).Select(i => (object)Thread.CurrentThread.ManagedThreadId));
            foreach (var handler in new[] { lazy, lazyTask })
            {
                // Started from the thread pool, like a connection.
                var reply = Task.Run(() => PlayerBridge.RunCommandAsync("1", handler, false, new Dictionary<string, object>(), 30000, CancellationToken.None));
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!reply.IsCompleted && DateTime.UtcNow < deadline)
                {
                    PlayerBridge.DrainMainThreadQueue();
                    Thread.Sleep(5);
                }
                Assert.IsTrue(reply.IsCompleted, "the reply was produced");
                var msg = MiniJSON.Deserialize(reply.Result) as Dictionary<string, object>;
                var threads = ((List<object>)msg["result"]).Select(Convert.ToInt32).ToList();
                CollectionAssert.IsNotEmpty(threads);
                Assert.That(threads, Is.All.EqualTo(main), "serialized on the main thread, not on the pool");
            }
        }

        [UnityTest]
        public IEnumerator RunCommandAsync_SerializesAResultFinishedOverLaterFramesOnTheMainThread()
        {
            var main = Thread.CurrentThread.ManagedThreadId;
            var later = new TaskCompletionSource<object>();
            var picked = 0;
            var reply = Task.Run(() => PlayerBridge.RunCommandAsync("2", _ => { Interlocked.Exchange(ref picked, 1); return later.Task; }, false,
                new Dictionary<string, object>(), 30000, CancellationToken.None));
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Volatile.Read(ref picked) == 0 && DateTime.UtcNow < deadline)
            {
                PlayerBridge.DrainMainThreadQueue();
                yield return null;
            }
            Assert.AreEqual(1, picked, "the main thread picked the command up");
            // Completed from a pool thread, as a socket or timer callback would.
            Task.Run(() => later.SetResult(Enumerable.Range(0, 2).Select(i => (object)Thread.CurrentThread.ManagedThreadId))).Wait();
            while (!reply.IsCompleted && DateTime.UtcNow < deadline)
            {
                PlayerBridge.DrainMainThreadQueue();
                yield return null;
            }
            Assert.IsTrue(reply.IsCompleted, "the reply was produced");
            var msg = MiniJSON.Deserialize(reply.Result) as Dictionary<string, object>;
            Assert.That(((List<object>)msg["result"]).Select(Convert.ToInt32), Is.All.EqualTo(main));
        }

        [Test]
        public void RunCommandAsync_ReportsAStalledMainThreadAndNeverRunsTheCommandLater()
        {
            var ran = false;
            // timeoutMs 0 gives the shortest pickup wait (1 s); nothing drains the queue meanwhile.
            var reply = Task.Run(() => PlayerBridge.RunCommandAsync("3", _ => { ran = true; return 1; }, false, new Dictionary<string, object>(), 0, CancellationToken.None));
            Assert.IsTrue(reply.Wait(5000), "the pickup wait ends");
            var msg = MiniJSON.Deserialize(reply.Result) as Dictionary<string, object>;
            Assert.AreEqual("PLAYER_MAIN_THREAD_STALLED", msg["code"]);
            // The slow layer is named: the wait for the main thread, and no run.
            var timing = (Dictionary<string, object>)msg["timing"];
            Assert.GreaterOrEqual(Convert.ToDouble(timing["queuedMs"]), 900);
            Assert.IsFalse(timing.ContainsKey("runMs"));
            PlayerBridge.DrainMainThreadQueue();
            Assert.IsFalse(ran, "an abandoned command never runs when frames resume");
        }

        // ─── UI selector & change detection ────────────────────────────

        [Test]
        public void UiSelector_ParsesTypeNameClassesAndPaths()
        {
            Assert.IsTrue(UiSelector.TryParse("Button#play.primary.big", out var segs, out var error), error);
            Assert.AreEqual(1, segs.Count);
            Assert.AreEqual("Button", segs[0].Type);
            Assert.AreEqual("play", segs[0].Name);
            CollectionAssert.AreEqual(new[] { "primary", "big" }, segs[0].Classes);

            Assert.IsTrue(UiSelector.TryParse("VisualElement#menu/Button[2]", out segs, out error), error);
            Assert.AreEqual(2, segs.Count);
            Assert.AreEqual("menu", segs[0].Name);
            Assert.AreEqual("Button", segs[1].Type);
            Assert.AreEqual(2, segs[1].Index);

            Assert.IsTrue(UiSelector.TryParse(".card", out segs, out _));
            Assert.IsNull(segs[0].Type);
            CollectionAssert.AreEqual(new[] { "card" }, segs[0].Classes);
        }

        [TestCase("")]
        [TestCase("Button#")]
        [TestCase("#a b")]
        public void UiSelector_RejectsMalformedSelectors(string selector)
        {
            Assert.IsFalse(UiSelector.TryParse(selector, out _, out var error));
            Assert.IsNotEmpty(error);
        }

        [Test]
        public void UiFingerprint_ReportsChangedAddedAndRemovedElements()
        {
            var before = new Dictionary<string, string> { { "a", "idle" }, { "b", "x" }, { "gone", "1" } };
            var after = new Dictionary<string, string> { { "a", "clicked 1" }, { "b", "x" }, { "new", "2" } };
            var diff = UiFingerprint.Diff(before, after, 10);
            Assert.AreEqual(true, diff["uiChanged"]);
            Assert.AreEqual(1, diff["changed"]);
            Assert.AreEqual(1, diff["added"]);
            Assert.AreEqual(1, diff["removed"]);
            Assert.AreEqual(3, ((List<object>)diff["samples"]).Count);
            Assert.AreEqual(false, UiFingerprint.Diff(before, new Dictionary<string, string>(before), 10)["uiChanged"]);
        }

        // ─── Coordinates ───────────────────────────────────────────────

        [Test]
        public void PlayerCoords_ConvertImageAndViewportToScreen()
        {
            Assert.IsTrue(PlayerCoords.TryToScreen(10, 30, "image", 640, 400, out var s, out _));
            Assert.AreEqual(new Vector2(10, 370), s);
            Assert.IsTrue(PlayerCoords.TryToScreen(0.5, 0.25, "viewport", 640, 400, out s, out _));
            Assert.AreEqual(new Vector2(320, 100), s);
            Assert.IsTrue(PlayerCoords.TryToScreen(5, 6, null, 640, 400, out s, out _));
            Assert.AreEqual(new Vector2(5, 6), s);
            Assert.IsFalse(PlayerCoords.TryToScreen(0, 0, "world", 640, 400, out _, out var error));
            StringAssert.Contains("image", error);
        }

        [Test]
        public void PlayerCoords_MapPanelRectsToImageAndScreen()
        {
            // Panel at half scale: panel = (0,0) + 0.5 × image.
            var image = PlayerCoords.PanelToImage(new Rect(10, 20, 50, 25), Vector2.zero, new Vector2(0.5f, 0.5f));
            Assert.AreEqual(new Rect(20, 40, 100, 50), image);
            Assert.AreEqual(new Rect(20, 400 - 90, 100, 50), PlayerCoords.ImageToScreen(image, 400));
            var panelPoint = PlayerCoords.ScreenToPanel(new Vector2(70, 310), 400, Vector2.zero, new Vector2(0.5f, 0.5f));
            Assert.AreEqual(new Vector2(35, 45), panelPoint);
            Assert.AreEqual(new Vector2(70, 310), PlayerCoords.PanelToScreen(panelPoint, 400, Vector2.zero, new Vector2(0.5f, 0.5f)), "PanelToScreen inverts ScreenToPanel");
            var shifted = PlayerCoords.ScreenToPanel(new Vector2(12, 34), 300, new Vector2(5, -7), new Vector2(2f, 1.5f));
            Assert.AreEqual(new Vector2(12, 34), PlayerCoords.PanelToScreen(shifted, 300, new Vector2(5, -7), new Vector2(2f, 1.5f)));
        }

        // ─── player_ui_scroll routes and the uGUI wheel ─

        [Test]
        public void ScrollRoute_TheTopmostEventSystemHitDecides_OneRouteOnly()
        {
            string Route(bool top, bool topIsPanel, bool anyPanel, bool uitk, int topSort = 0, float panelSort = 0) =>
                UiScrollRoute.Decide(top, topIsPanel, anyPanel, uitk, topSort, panelSort, out _);
            Assert.AreEqual(UiScrollRoute.UiToolkit, Route(true, true, true, true), "the panel's PanelRaycaster hit is on top: WheelEvent route");
            Assert.AreEqual(UiScrollRoute.Ugui, Route(true, false, false, false), "a uGUI object on top: its IScrollHandler");
            Assert.AreEqual(UiScrollRoute.Ugui, Route(true, false, true, true), "the panel took part in the raycast but sorted below the canvas");
            Assert.AreEqual(UiScrollRoute.UiToolkit, Route(false, false, false, true), "no EventSystem / no hit: a picked UI Toolkit element");
            Assert.AreEqual(UiScrollRoute.None, Route(false, false, false, false));
            // A picked panel missing from the raycast (no PanelRaycaster) sorts like one: above canvases of the same or a lower order.
            Assert.AreEqual(UiScrollRoute.UiToolkit, Route(true, false, false, true, topSort: 0, panelSort: 0));
            Assert.AreEqual(UiScrollRoute.UiToolkit, Route(true, false, false, true, topSort: int.MinValue, panelSort: -5), "camera / world canvases and physics hits sort below every panel");
            Assert.AreEqual(UiScrollRoute.Ugui, Route(true, false, false, true, topSort: 5, panelSort: 2), "an overlay canvas with a higher sortingOrder is above the panel");
            UiScrollRoute.Decide(true, false, false, false, 0, 0, out var reason);
            StringAssert.Contains("uGUI", reason);
        }

        [Test]
        public void ScrollRequest_OneNotchIsOneWheelTickOnBothRoutes()
        {
            var down = UiScrollRequest.Parse(new Dictionary<string, object>());
            Assert.AreEqual("down", down.Direction);
            Assert.AreEqual(new Vector2(0, 3), down.WheelDelta, "UI Toolkit: +y = down, 3 lines per tick");
            Assert.AreEqual(new Vector2(0, -1), down.Ticks, "uGUI / Input.mouseScrollDelta / Mouse.scroll: +y = up");
            Assert.AreEqual(1, down.Notches);
            Assert.AreEqual(2, down.SettleFrames);
            foreach (var dir in new[] { "down", "up", "left", "right" })
            {
                var r = UiScrollRequest.Parse(new Dictionary<string, object> { { "direction", dir } });
                // PanelEventHandler.OnScroll turns uGUI ticks into a WheelEvent: × WheelEvent.scrollDeltaPerTick (3), y flipped.
                Assert.AreEqual(r.WheelDelta, new Vector2(r.Ticks.x * 3, -r.Ticks.y * 3), dir);
                Assert.AreEqual(1f, r.Ticks.magnitude, 1e-6, dir);
            }
            Assert.AreEqual(100, UiScrollRequest.Parse(new Dictionary<string, object> { { "notches", 500 } }).Notches);
            Assert.IsTrue(UiScrollRequest.Parse(new Dictionary<string, object> { { "force", true } }).Force);
            var ex = Assert.Throws<PlayerCommandException>(() => UiScrollRequest.Parse(new Dictionary<string, object> { { "direction", "sideways" } }));
            Assert.AreEqual("INVALID_ARGS", ex.Code);
        }

        [Test]
        public void UguiContentDelta_FollowsScrollRectOnScroll()
        {
            // Wheel down (ticks y −1) moves a vertical list's content up: the view shows what lies below.
            Assert.AreEqual(new Vector2(0, 10), UiScrollRoute.UguiContentDelta(new Vector2(0, -1), true, false, 10));
            Assert.AreEqual(new Vector2(0, -1), UiScrollRoute.UguiContentDelta(new Vector2(0, 1), true, true, 1));
            // A single-axis rect takes the larger component: a vertical wheel drives a horizontal-only rect, and back.
            Assert.AreEqual(new Vector2(1, 0), UiScrollRoute.UguiContentDelta(new Vector2(0, -1), false, true, 1));
            Assert.AreEqual(new Vector2(0, 1), UiScrollRoute.UguiContentDelta(new Vector2(1, 0), true, false, 1));
            Assert.AreEqual(new Vector2(0, -2), UiScrollRoute.UguiContentDelta(new Vector2(0, -1), true, false, -2), "a negative sensitivity inverts");
        }

        [Test]
        public void UguiEvidence_MovedAtLimitAndScrolled()
        {
            // Content moving up (+y) pushes normalizedPosition.y towards 0 (the bottom).
            Assert.AreEqual(true, UiScrollRoute.UguiAtLimit(new Vector2(0, 10), new Vector2(0, 0.0005f), false, true));
            Assert.AreEqual(false, UiScrollRoute.UguiAtLimit(new Vector2(0, 10), new Vector2(0, 0.4f), false, true));
            Assert.AreEqual(true, UiScrollRoute.UguiAtLimit(new Vector2(0, -10), new Vector2(0, 1f), false, true));
            Assert.AreEqual(true, UiScrollRoute.UguiAtLimit(new Vector2(0, -10), new Vector2(0, 0f), false, false), "no overflow: nothing to scroll either way");
            Assert.AreEqual(true, UiScrollRoute.UguiAtLimit(new Vector2(-10, 0), new Vector2(1f, 0), true, false), "content moving left ends at the right edge");
            Assert.IsNull(UiScrollRoute.UguiAtLimit(Vector2.zero, new Vector2(0.5f, 0.5f), true, true), "no axis moves");

            Assert.IsTrue(UiScrollRoute.UguiMoved(new Vector2(0, 1), new Vector2(0, 0.96f), new Vector2(0, 0), new Vector2(0, 30), false));
            Assert.IsFalse(UiScrollRoute.UguiMoved(new Vector2(0, 1), new Vector2(0, 1.02f), new Vector2(0, 0), new Vector2(0, -20), false), "Elastic overscroll at the end springs back: no movement");
            Assert.IsTrue(UiScrollRoute.UguiMoved(new Vector2(0, 1), new Vector2(0, 1.02f), new Vector2(0, 0), new Vector2(0, -20), true), "Unrestricted: the content offset counts");
            Assert.IsTrue(UiScrollRoute.UguiMoved(new Vector2(0, 0.5f), new Vector2(0, 0.49999f), Vector2.zero, new Vector2(0, 1), false), "one unit of a very long list still counts");

            Assert.AreEqual("down", UiScrollRoute.UguiScrolled(new Vector2(0, 1), new Vector2(0, 0.9f)));
            Assert.AreEqual("up", UiScrollRoute.UguiScrolled(new Vector2(0, 0.2f), new Vector2(0, 0.3f)));
            Assert.AreEqual("left", UiScrollRoute.UguiScrolled(new Vector2(0.5f, 0), new Vector2(0.4f, 0)));
            Assert.AreEqual("right", UiScrollRoute.UguiScrolled(new Vector2(0.5f, 0), new Vector2(0.6f, 0)));
            Assert.IsNull(UiScrollRoute.UguiScrolled(new Vector2(0, 1), new Vector2(0, 1.05f)));
        }

        [Test]
        public void UguiPath_MatchesWholePathsTrailingPartsAndNames()
        {
            const string path = "/Canvas/Settings/Scroll View";
            Assert.AreEqual(2, UguiPath.Match(path, "/Canvas/Settings/Scroll View"));
            Assert.AreEqual(2, UguiPath.Match(path, "Canvas/Settings/Scroll View"), "the leading slash is optional");
            Assert.AreEqual(1, UguiPath.Match(path, "Settings/Scroll View"));
            Assert.AreEqual(1, UguiPath.Match(path, "Scroll View"));
            Assert.AreEqual(0, UguiPath.Match(path, "View"), "whole segments only");
            Assert.AreEqual(0, UguiPath.Match(path, "/Settings/Scroll View"), "a leading slash means the whole path");
            Assert.AreEqual(0, UguiPath.Match(path, " "));
            Assert.AreEqual("Scroll View", UguiPath.LeafName("Canvas/Settings/Scroll View/"));
            Assert.AreEqual("List", UguiPath.LeafName("List"));
        }

        // ─── Keys (same names as simulate_input) ───────────────────────

        [TestCase("space")]
        [TestCase("Left_Ctrl")]
        [TestCase("ctrl")]
        [TestCase("shift")]
        [TestCase("alt")]
        [TestCase("cmd")]
        [TestCase("enter")]
        [TestCase("return")]
        [TestCase("esc")]
        [TestCase("up")]
        [TestCase("left")]
        [TestCase("del")]
        [TestCase("pgup")]
        [TestCase("1")]
        [TestCase("num5")]
        [TestCase("/")]
        [TestCase("f5")]
        [TestCase("a")]
        public void PlayerKeyNames_MatchSimulateInput(string given)
        {
            var expected = InputKeyNames.ResolveKey(given, InputKeyNames.KnownKeyNames, out _);
            Assert.IsNotNull(expected);
            Assert.AreEqual(expected, PlayerKeyNames.Resolve(given, InputKeyNames.KnownKeyNames));
        }

        [Test]
        public void PlayerKeyNames_UnknownIsNull()
        {
            Assert.IsNull(PlayerKeyNames.Resolve("bogus", InputKeyNames.KnownKeyNames));
            Assert.IsNull(PlayerKeyNames.Resolve("", InputKeyNames.KnownKeyNames));
        }

        // ─── player_input arguments ───────────

        [Test]
        public void HoldBudget_IsWhatTheCallHasLeft_AfterWaitingForThePlayer()
        {
            Assert.AreEqual(30000, PlayerArgs.CallTimeLeftMs(30000, 0));
            Assert.AreEqual(20000, PlayerArgs.CallTimeLeftMs(30000, 10000.4), "time spent waiting for main-thread pickup is gone");
            Assert.AreEqual(0, PlayerArgs.CallTimeLeftMs(30000, 45000));
        }

        [Test]
        public void IntStrict_RejectsOutOfRangeInsteadOfClamping()
        {
            var args = new Dictionary<string, object> { { "releaseAfterMs", 130.0 } };
            var ex = Assert.Throws<PlayerCommandException>(() => PlayerArgs.IntStrict(args, "releaseAfterMs", 30000, 1000, 600000, "use holdMs"));
            Assert.AreEqual("INVALID_ARGS", ex.Code);
            StringAssert.Contains("1000", ex.Message);
            StringAssert.Contains("600000", ex.Message);
            StringAssert.Contains("holdMs", ex.Message);
            Assert.AreEqual(1000, PlayerArgs.IntStrict(new Dictionary<string, object> { { "v", 1000.0 } }, "v", 5, 1000, 600000));
            Assert.AreEqual(600000, PlayerArgs.IntStrict(new Dictionary<string, object> { { "v", 600000L } }, "v", 5, 1000, 600000));
            Assert.AreEqual(5, PlayerArgs.IntStrict(new Dictionary<string, object>(), "v", 5, 1000, 600000), "absent = default");
            Assert.AreEqual(1000, PlayerArgs.Int(args, "releaseAfterMs", 30000, 1000, 600000), "Int still clamps for its other callers");
        }

        [Test]
        public void PlayerHold_Parse_MirrorsSimulateInput()
        {
            Assert.AreEqual((2, 0), Hold(new Dictionary<string, object>(), 2));
            Assert.AreEqual((1, 600), Hold(new Dictionary<string, object> { { "holdMs", 600.0 } }, 2), "holdMs alone = holdFrames 1 and holdMs, both minimums");
            Assert.AreEqual((5, 600), Hold(new Dictionary<string, object> { { "holdMs", 600.0 }, { "holdFrames", 5.0 } }, 1), "both limits kept");
            Assert.AreEqual((3, 0), Hold(new Dictionary<string, object> { { "holdFrames", 3.0 } }, 1));
            Assert.Throws<PlayerCommandException>(() => PlayerHold.Parse(new Dictionary<string, object> { { "holdMs", 70000.0 } }, 1));
            Assert.Throws<PlayerCommandException>(() => PlayerHold.Parse(new Dictionary<string, object> { { "holdFrames", 0.0 } }, 1));
            var hold = new PlayerHold { Frames = 1, Ms = 600 };
            Assert.AreEqual(1200, hold.BudgetMs(2, 16.7), "two presses of 600 ms");
            Assert.AreEqual(1000, new PlayerHold { Frames = 60, Ms = 0 }.BudgetMs(1, 1000.0 / 60), "frames at the frame time");
        }

        private static (int, int) Hold(Dictionary<string, object> args, int defaultFrames)
        {
            var h = PlayerHold.Parse(args, defaultFrames);
            return (h.Frames, h.Ms);
        }

        [Test]
        public void PlayerInputParams_RejectsParametersTheActionDoesNotUse()
        {
            var ex = Assert.Throws<PlayerCommandException>(() => PlayerInputParams.Validate("mouse_move", new Dictionary<string, object> { { "x", 1.0 }, { "y", 2.0 }, { "holdMs", 600.0 } }));
            Assert.AreEqual("INVALID_ARGS", ex.Code);
            StringAssert.Contains("holdMs", ex.Message);
            StringAssert.Contains("x, y, space", ex.Message, "lists what the action does use");
            Assert.Throws<PlayerCommandException>(() => PlayerInputParams.Validate("key_press", new Dictionary<string, object> { { "key", "w" }, { "deltaY", 120.0 } }));
            Assert.Throws<PlayerCommandException>(() => PlayerInputParams.Validate("key_down", new Dictionary<string, object> { { "key", "w" }, { "holdMs", 100.0 } }));
            Assert.Throws<PlayerCommandException>(() => PlayerInputParams.Validate("key_press", new Dictionary<string, object> { { "key", "w" }, { "x", 1.0 }, { "y", 1.0 } }));

            Assert.DoesNotThrow(() => PlayerInputParams.Validate("mouse_click", new Dictionary<string, object>
            {
                { "action", "mouse_click" }, { "x", 1.0 }, { "y", 2.0 }, { "space", "image" }, { "button", "left" }, { "clickCount", 2.0 },
                { "holdMs", 600.0 }, { "holdFrames", 1.0 }, { "settleFrames", 0.0 }, { "releaseAfterMs", 5000.0 }, { PlayerArgs.TimeoutKey, 30000 }
            }));
            Assert.DoesNotThrow(() => PlayerInputParams.Validate("key_press", new Dictionary<string, object> { { "key", "w" }, { "exclusive", true }, { "x", 20.0 }, { "y", 20.0 }, { "space", "image" } }),
                "exclusive parks the virtual pointer at x/y");
            Assert.DoesNotThrow(() => PlayerInputParams.Validate("scroll", new Dictionary<string, object> { { "deltaY", 120.0 }, { "holdMs", null } }), "null = absent");
            Assert.IsFalse(PlayerInputParams.IsAction("mouse_hold"));
            Assert.IsTrue(PlayerInputParams.IsAction("mouse_drag"));
        }

        [Test]
        public void PlayerInputParams_ObserveSubmitOnlyBelongsToSupportedPressActions()
        {
            var valid = new Dictionary<string, object> { { "observeSubmit", true } };
            Assert.DoesNotThrow(() => PlayerInputParams.Validate("key_press", valid));
            Assert.DoesNotThrow(() => PlayerInputParams.Validate("gamepad", valid));
            Assert.Throws<PlayerCommandException>(() => PlayerInputParams.Validate("key_down", valid));
            Assert.Throws<PlayerCommandException>(() => PlayerInputParams.Validate("mouse_click", valid));
            var invalid = new Dictionary<string, object> { { "observeSubmit", "true" } };
            Assert.Throws<PlayerCommandException>(() => PlayerInputParams.Validate("key_press", invalid));
        }

        [Test]
        public void PlayerInputParams_ImageBoundsAndDiagnose_BelongToThePointerActions()
        {
            // allowOutside: the actions that press at a point (a drag at its start); diagnose: single-point pointer actions.
            foreach (var action in new[] { "mouse_click", "mouse_down", "scroll" })
                Assert.DoesNotThrow(() => PlayerInputParams.Validate(action, new Dictionary<string, object> { { "allowOutside", true }, { "diagnose", true } }), action);
            Assert.DoesNotThrow(() => PlayerInputParams.Validate("mouse_drag", new Dictionary<string, object> { { "toX", 5.0 }, { "toY", 5.0 }, { "allowOutside", true } }));
            Assert.DoesNotThrow(() => PlayerInputParams.Validate("mouse_move", new Dictionary<string, object> { { "x", 1.0 }, { "y", 2.0 }, { "diagnose", true } }));
            Assert.DoesNotThrow(() => PlayerInputParams.Validate("mouse_up", new Dictionary<string, object> { { "diagnose", true } }));
            // A move or a release outside the image only warns: allowOutside means nothing there.
            StringAssert.Contains("allowOutside", Assert.Throws<PlayerCommandException>(() => PlayerInputParams.Validate("mouse_move", new Dictionary<string, object> { { "x", 1.0 }, { "y", 2.0 }, { "allowOutside", true } })).Message);
            Assert.Throws<PlayerCommandException>(() => PlayerInputParams.Validate("mouse_up", new Dictionary<string, object> { { "allowOutside", true } }));
            Assert.Throws<PlayerCommandException>(() => PlayerInputParams.Validate("key_press", new Dictionary<string, object> { { "key", "w" }, { "diagnose", true } }));
        }

        [Test]
        public void PlayerInput_Run_RejectsAShortReleaseAfterMs_WithoutChangingTheSession()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            var before = PlayerInput.ReleaseAfterMs;
            var ex = Assert.Throws<PlayerCommandException>(() => PlayerInput.Run(new Dictionary<string, object> { { "action", "status" }, { "releaseAfterMs", 130.0 } }));
            Assert.AreEqual("INVALID_ARGS", ex.Code);
            StringAssert.Contains("1000", ex.Message);
            StringAssert.Contains("holdMs", ex.Message);
            Assert.AreEqual(before, PlayerInput.ReleaseAfterMs, "a rejected call changes nothing");

            Assert.Throws<PlayerCommandException>(() => PlayerInput.Run(new Dictionary<string, object> { { "action", "mouse_move" }, { "x", 1.0 }, { "y", 1.0 }, { "holdMs", 5.0 } }));
            Assert.Throws<PlayerCommandException>(() => PlayerInput.Run(new Dictionary<string, object> { { "action", "mouse_click" }, { "clickCount", 3.0 } }));
            Assert.Throws<PlayerCommandException>(() => PlayerInput.Run(new Dictionary<string, object> { { "action", "mouse_hold" } }));
        }

        [Test]
        public void PlayerInput_ReleaseAfterMs_IsPerSession()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            try
            {
                var status = (Dictionary<string, object>)PlayerInput.Run(new Dictionary<string, object> { { "action", "status" }, { "releaseAfterMs", 5000.0 } });
                Assert.AreEqual(5000, status["releaseAfterMs"]);
                Assert.IsTrue(status.ContainsKey("ownership"));
                Assert.IsTrue(status.ContainsKey("uiRoute"));
                Assert.IsTrue(status.ContainsKey("isolation"));
                PlayerInput.ResetSessionSettings(); // what every session end runs
                status = (Dictionary<string, object>)PlayerInput.Run(new Dictionary<string, object> { { "action", "status" } });
                Assert.AreEqual(PlayerInput.DefaultReleaseAfterMs, status["releaseAfterMs"]);
            }
            finally { PlayerInput.ResetSessionSettings(); }
        }

        // ─── Device ownership & isolation ──────

        [Test]
        public void TakeoverLog_FlagsPhysicalDevicesTakingOverHeldInput()
        {
            var log = new InputTakeoverLog();
            Assert.IsNull(log.Observe("mouse", "UnityMCPMouse", true, true, 1, 10), "virtual current");
            var t = log.Observe("mouse", "Mouse", false, true, 2, 20);
            Assert.IsNotNull(t, "physical mouse took over while the virtual button was held");
            Assert.IsTrue(t.WhileHeld);
            Assert.AreEqual("Mouse", t.Device);
            Assert.IsNull(log.Observe("mouse", "Mouse", false, true, 3, 30), "still the same device: recorded once");
            Assert.IsNull(log.Observe("mouse", "UnityMCPMouse", true, false, 4, 40));
            var info = log.Observe("mouse", "Mouse", false, false, 5, 50);
            Assert.IsNotNull(info, "a takeover with nothing held is informational");
            Assert.IsFalse(info.WhileHeld);
            Assert.AreEqual(2, log.Since(0).Count());
            Assert.AreEqual(1, log.Since(t.Seq).Count());

            var fresh = new InputTakeoverLog();
            Assert.IsNull(fresh.Observe("keyboard", "Keyboard", false, false, 1, 0), "physical current from the start, nothing held: no takeover");
            Assert.IsNotNull(fresh.Observe("mouse", "Mouse", false, true, 1, 0), "physical current while held, first sighting");
        }

        [Test]
        public void Isolation_DisablesOnlyEnabledPhysicalDevices_AndRestoresExactlyThose()
        {
            var iso = new InputIsolation();
            var devices = new[]
            {
                new InputIsolation.Device { Id = 1, Name = "UnityMCPKeyboard", Kind = "keyboard", Enabled = true, Virtual = true },
                new InputIsolation.Device { Id = 2, Name = "Keyboard", Kind = "keyboard", Enabled = true },
                new InputIsolation.Device { Id = 3, Name = "Mouse", Kind = "mouse", Enabled = false },
                new InputIsolation.Device { Id = 4, Name = "XInputController", Kind = null, Enabled = true },
                new InputIsolation.Device { Id = 5, Name = "Pen", Kind = "pen", Enabled = true }
            };
            var disable = iso.Begin(devices);
            CollectionAssert.AreEqual(new[] { 2, 5 }, disable.Select(d => d.Id).ToArray());
            CollectionAssert.AreEqual(new[] { 3 }, iso.SkippedAlreadyDisabled.Select(d => d.Id).ToArray(), "disabled by the Input System (focus): never re-enabled by us");
            Assert.IsTrue(iso.Active);

            Assert.AreEqual(6, iso.Admit(new InputIsolation.Device { Id = 6, Name = "Mouse2", Kind = "mouse", Enabled = true })?.Id, "plugged in during the session");
            Assert.IsNull(iso.Admit(new InputIsolation.Device { Id = 2, Name = "Keyboard", Kind = "keyboard", Enabled = false }), "recorded and still disabled: nothing to do");
            Assert.AreEqual(2, iso.Admit(new InputIsolation.Device { Id = 2, Name = "Keyboard", Kind = "keyboard", Enabled = true })?.Id, "reconnected enabled (same id): disabled again");
            Assert.AreEqual(1, iso.Disabled.Count(d => d.Id == 2), "recorded once");
            Assert.IsNull(iso.Admit(new InputIsolation.Device { Id = 8, Name = "VirtualMouse", Kind = "mouse", Enabled = true, Software = true }), "created by the game (on-screen control, VirtualMouseInput): left alone");
            CollectionAssert.AreEqual(new[] { 8 }, iso.SkippedSoftware.Select(d => d.Id).ToArray());

            var back = iso.End(id => id != 5, out var gone);
            CollectionAssert.AreEqual(new[] { 2, 6 }, back.Select(d => d.Id).ToArray());
            CollectionAssert.AreEqual(new[] { 5 }, gone.Select(d => d.Id).ToArray(), "removed meanwhile: skipped");
            Assert.IsFalse(iso.Active);
            Assert.IsEmpty(iso.Disabled);
            Assert.IsEmpty(iso.SkippedSoftware);
            Assert.IsNull(iso.Admit(new InputIsolation.Device { Id = 7, Name = "Mouse3", Kind = "mouse", Enabled = true }), "inactive");
        }

        [Test]
        public void TakeoverLog_HoldBrokenBetweenCalls_RefusesPressingUntilReleased()
        {
            var log = new InputTakeoverLog();
            // mouse_down returned with the virtual button held; then the physical mouse became current.
            Assert.IsNull(log.Observe("mouse", "UnityMCPMouse", true, true, 1, 10));
            var t = log.Observe("mouse", "Mouse", false, true, 2, 20);
            Assert.IsTrue(log.IsInterrupted("mouse"));
            Assert.IsFalse(log.IsInterrupted("keyboard"));
            CollectionAssert.AreEqual(new[] { t }, log.Interrupted());
            foreach (var pressing in new[] { "mouse_move", "mouse_drag", "mouse_click", "mouse_down", "scroll", "key_press", "key_down" })
                Assert.IsTrue(log.Blocks(pressing), $"{pressing} would make the virtual mouse current again with the button down");
            foreach (var free in new[] { "mouse_up", "key_up", "release_all", "status" })
                Assert.IsFalse(log.Blocks(free), $"{free} still runs");
            CollectionAssert.AreEqual(new[] { "mouse" }, InputTakeoverLog.ReleaseKinds("mouse_up"));
            CollectionAssert.AreEqual(new[] { "keyboard", "mouse" }, InputTakeoverLog.ReleaseKinds("release_all"));
            Assert.IsNull(InputTakeoverLog.ReleaseKinds("mouse_move"));

            log.Released("mouse");
            Assert.IsFalse(log.Blocks("mouse_move"));
            Assert.IsEmpty(log.Interrupted());

            // A takeover with nothing held breaks nothing.
            log.Observe("keyboard", "UnityMCPKeyboard", true, false, 3, 30);
            Assert.IsNotNull(log.Observe("keyboard", "Keyboard", false, false, 4, 40));
            Assert.IsFalse(log.Blocks("key_press"));
            log.Observe("keyboard", "UnityMCPKeyboard", true, true, 5, 50);
            log.Observe("keyboard", "Keyboard", false, true, 6, 60);
            Assert.IsTrue(log.Blocks("key_press"));
            log.ReleasedAll();
            Assert.IsFalse(log.Blocks("key_press"));
        }

        [Test]
        public void PlayerInput_Run_RefusesPressingAfterAHoldBrokenBetweenCalls()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            var log = PlayerInput.TakeoverLog;
            try
            {
                log.Observe("mouse", "UnityMCPMouse", true, true, 1, 10);
                log.Observe("mouse", "TestPhysicalMouse", false, true, 2, 20);
                var before = PlayerInput.ReleaseAfterMs;
                var d = (Dictionary<string, object>)PlayerInput.Run(new Dictionary<string, object> { { "action", "mouse_move" }, { "x", 10.0 }, { "y", 10.0 }, { "releaseAfterMs", 5000.0 } });
                Assert.AreEqual(false, d["ok"]);
                Assert.AreEqual("interrupted", d["outcome"]);
                Assert.AreEqual("INPUT_INTERRUPTED", d["code"]);
                Assert.AreEqual(0, d["eventsQueued"], "nothing queued: it would replay the held button");
                StringAssert.Contains("TestPhysicalMouse", (string)d["error"]);
                Assert.IsNotEmpty((List<object>)d["interrupted"]);
                Assert.AreEqual(before, PlayerInput.ReleaseAfterMs, "a refused call changes nothing");
                Assert.Throws<PlayerCommandException>(() => PlayerInput.Run(new Dictionary<string, object> { { "action", "mouse_move" }, { "x", 1.0 } }), "arguments are still validated first");
            }
            finally
            {
                log.ReleasedAll();
                log.ResetBaseline();
            }
        }

        [Test]
        public void ExclusivePark_OnlyForCallsThatDoNotPlaceThePointer()
        {
            Assert.IsFalse(PlayerInputParams.ParksPointer("mouse_move", true, true), "the move's own delta must survive");
            Assert.IsFalse(PlayerInputParams.ParksPointer("mouse_click", false, false), "clicks at its own default point (screen center), not a park");
            Assert.IsFalse(PlayerInputParams.ParksPointer("scroll", false, false));
            Assert.IsFalse(PlayerInputParams.ParksPointer("mouse_drag", true, false));
            Assert.IsTrue(PlayerInputParams.ParksPointer("key_press", true, true), "explicit x/y on a key call");
            Assert.IsTrue(PlayerInputParams.ParksPointer("key_press", false, false), "no position yet: the mouse actions' default point");
            Assert.IsFalse(PlayerInputParams.ParksPointer("key_press", false, true), "later calls leave it where it is");
            Assert.IsTrue(PlayerInputParams.ParksPointer("status", false, false));
        }

        // ─── UI route & UI keys ─────────

        [Test]
        public void UiRoute_ClassifiesTheInputModule()
        {
            Assert.AreEqual(UiRoute.Default, UiRoute.Classify(false, null));
            Assert.AreEqual(UiRoute.Legacy, UiRoute.Classify(true, "StandaloneInputModule"));
            Assert.AreEqual(UiRoute.InputSystemModule, UiRoute.Classify(true, "InputSystemUIInputModule"));
            Assert.AreEqual(UiRoute.NoModule, UiRoute.Classify(true, null));
            Assert.AreEqual(UiRoute.Custom, UiRoute.Classify(true, "MyInputModule"));
            // TouchInputModule reads UnityEngine.Input like StandaloneInputModule; a custom BaseInput may read the Input System.
            Assert.AreEqual(UiRoute.Legacy, UiRoute.Classify(true, "TouchInputModule"));
            Assert.AreEqual(UiRoute.Legacy, UiRoute.Classify(true, "StandaloneInputModule", "BaseInput"));
            Assert.AreEqual(UiRoute.Custom, UiRoute.Classify(true, "StandaloneInputModule", "InputSystemBaseInput"));
            StringAssert.Contains("player_ui_key", UiRoute.Explain(UiRoute.Legacy));
            StringAssert.Contains("legacy", UiRoute.Explain(UiRoute.Legacy));
            StringAssert.Contains("OS keyboard events", UiRoute.Explain(UiRoute.Default));
            var live = UiRoute.Describe();
            Assert.IsTrue(live.ContainsKey("route") && live.ContainsKey("focusGate") && live.ContainsKey("pendingUiEvents"));
        }

#if UNITY_MCP_HAS_UITK
        [Test]
        public void SubmitObserver_CountsOneActualCallbackAndUnsubscribesFromOriginalClickable()
        {
            int applicationClicks = 0;
            var button = new UnityEngine.UIElements.Button(() => applicationClicks++);
            var original = button.clickable;
            var invoke = typeof(UnityEngine.UIElements.Clickable).GetMethod("Invoke",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.IsNotNull(invoke);
            using var observer = new PlayerUi.ButtonClickCounter(original);

            Assert.AreEqual(0, applicationClicks, "attaching the observer does not invoke the button");
            Assert.AreEqual(0, observer.Invocations);
            invoke.Invoke(original, new object[] { null });
            Assert.AreEqual(1, applicationClicks);
            Assert.AreEqual(1, observer.Invocations);

            button.clickable = new UnityEngine.UIElements.Clickable(() => { });
            observer.Dispose();
            invoke.Invoke(original, new object[] { null });
            Assert.AreEqual(2, applicationClicks, "cleanup leaves the application callback intact");
            Assert.AreEqual(1, observer.Invocations, "cleanup removes the observer from the original Clickable");
        }

        [Test]
        public void UiKey_RejectsUnknownModifierFieldBeforeLookingForAUserInterface()
        {
            var args = new Dictionary<string, object> { { "key", "a" }, { "ctrl", true } };
            var error = Assert.Throws<PlayerCommandException>(() => PlayerUi.Key(args));
            StringAssert.Contains("modifiers", error.Message);
        }

        [TestCase("A", "ctrl", "Ctrl+Shift+A", true)]
        [TestCase("a", "ctrl", "Ctrl+A", false)]
        [TestCase("a", "cmd", "Cmd+A", false)]
        [TestCase("A", "ctrl,shift", "Ctrl+Shift+A", false)]
        public void UiKey_ReportsTheEffectiveShortcut(string name, string modifiers, string expected, bool warns)
        {
            Assert.IsTrue(UiKeyNames.TryResolve(name, null, out var key, out _));
            var requested = UiKeyNames.Modifiers(modifiers.Split(','), out var error);
            Assert.IsNull(error);
            var result = new Dictionary<string, object>();
            UiKeyNames.DescribeShortcut(key, requested, result);
            Assert.AreEqual(expected, result["effectiveShortcut"]);
            Assert.AreEqual(warns, result.ContainsKey("shortcutWarning"));
        }

        [TestCase(true)]
        [TestCase(1)]
        public void UiKey_RejectsMalformedModifiersBeforeDispatch(object value)
        {
            var args = new Dictionary<string, object> { { "key", "a" }, { "modifiers", value } };
            var error = Assert.Throws<PlayerCommandException>(() => PlayerUi.Key(args));
            StringAssert.Contains("array of names", error.Message);
        }

        [Test]
        public void UiKeyNames_ResolveKeyCodesCharactersAndNavigation()
        {
            Assert.IsTrue(UiKeyNames.TryResolve("tab", null, out var k, out _));
            Assert.AreEqual(KeyCode.Tab, k.Code);
            Assert.AreEqual('\t', k.Character);
            Assert.AreEqual("Next", UiKeyNames.ImpliedNavigation(k.Code, shift: false));
            Assert.AreEqual("Previous", UiKeyNames.ImpliedNavigation(k.Code, shift: true));
            Assert.IsTrue(UiKeyNames.TryResolve("enter", null, out k, out _));
            Assert.AreEqual(KeyCode.Return, k.Code);
            Assert.IsNull(UiKeyNames.ImpliedNavigation(k.Code, false), "Enter never implies a submit");
            Assert.IsTrue(UiKeyNames.TryResolve("A", null, out k, out _));
            Assert.AreEqual(KeyCode.A, k.Code);
            Assert.AreEqual('A', k.Character);
            Assert.AreEqual(EventModifiers.Shift, k.ImpliedModifiers);
            Assert.IsTrue(UiKeyNames.TryResolve("1", null, out k, out _));
            Assert.AreEqual(KeyCode.Alpha1, k.Code);
            Assert.IsTrue(UiKeyNames.TryResolve("up", null, out k, out _));
            Assert.AreEqual(KeyCode.UpArrow, k.Code);
            Assert.AreEqual("Up", UiKeyNames.ImpliedNavigation(k.Code, false));
            Assert.IsTrue(UiKeyNames.TryResolve("Page_Down", null, out k, out _));
            Assert.AreEqual(KeyCode.PageDown, k.Code);
            Assert.IsTrue(UiKeyNames.TryResolve("esc", null, out k, out _));
            Assert.AreEqual('\0', k.Character);
            Assert.IsTrue(UiKeyNames.TryResolve("space", "x", out k, out _));
            Assert.AreEqual('x', k.Character, "character overrides");
            Assert.IsFalse(UiKeyNames.TryResolve("bogus", null, out _, out var error));
            StringAssert.Contains("KeyCode", error);

            Assert.AreEqual(EventModifiers.Shift | EventModifiers.Control, UiKeyNames.Modifiers(new[] { "shift", "ctrl" }, out var modError));
            Assert.IsNull(modError);
            UiKeyNames.Modifiers(new[] { "hyper" }, out modError);
            Assert.IsNotNull(modError);
            Assert.IsTrue(UiKeyNames.TryDirection("prev", out var dir));
            Assert.AreEqual("Previous", dir);
            Assert.IsFalse(UiKeyNames.TryDirection("sideways", out _));
        }
#endif

        // ─── Capture math ──────────────────────────────────────────────

        [Test]
        public void PixelStats_FlagsFlatFramesOnly()
        {
            var black = Enumerable.Repeat(new Color32(0, 0, 0, 0), 64 * 64).ToArray();
            var flat = PixelStats.Analyze(black);
            Assert.IsTrue(flat.Uniform);
            Assert.AreEqual("#000000", flat.UniformHex);

            var noisy = Enumerable.Range(0, 64 * 64).Select(i => new Color32((byte)(10 + i % 2), 10, 10, 255)).ToArray();
            Assert.IsTrue(PixelStats.Analyze(noisy).Uniform, "±1 noise is still one flat color");

            var ui = (Color32[])black.Clone();
            for (var i = 0; i < 200; i++) ui[1000 + i] = new Color32(26, 178, 51, 255);
            Assert.IsFalse(PixelStats.Analyze(ui).Uniform, "a single button on black is content");
            Assert.IsTrue(PixelStats.Analyze(new Color32[0]).Uniform);
        }

        [Test]
        public void PixelStats_FitAndDownscale()
        {
            Assert.AreEqual(new Vector2Int(1920, 1080), PixelStats.Fit(1920, 1080, 0));
            Assert.AreEqual(new Vector2Int(640, 360), PixelStats.Fit(1920, 1080, 640));
            Assert.AreEqual(new Vector2Int(225, 400), PixelStats.Fit(450, 800, 400));
            Assert.AreEqual(new Vector2Int(100, 50), PixelStats.Fit(100, 50, 400));

            var src = new[] { new Color32(0, 0, 0, 255), new Color32(200, 0, 0, 255), new Color32(0, 100, 0, 255), new Color32(0, 0, 40, 255) };
            var dst = PixelStats.Downscale(src, 2, 2, 1, 1);
            Assert.AreEqual(new Color32(50, 25, 10, 255), dst[0]);
        }

        // ─── Escaped selector names ────────────────────────────────────

        [TestCase("palette-tile.mossy_rock")]
        [TestCase("my button")]
        [TestCase("ns:item")]
        [TestCase("a/b")]
        [TestCase("#hash")]
        [TestCase("slot[0]")]
        [TestCase("back\\slash")]
        [TestCase("ünïcode-name")]
        [TestCase("trailing ")]
        public void UiSelector_EscapedSegment_ParsesBackToTheLiteralName(string name)
        {
            var segment = UiSelector.Segment("Button", name, 0);
            Assert.IsTrue(UiSelector.TryParse("VisualElement#menu/" + segment, out var segs, out var error), error);
            Assert.AreEqual(2, segs.Count, segment);
            Assert.AreEqual("Button", segs[1].Type);
            Assert.AreEqual(name, segs[1].Name);
            Assert.AreEqual(0, segs[1].Classes.Count, "an escaped '.' is part of the name, not a class");
        }

        [Test]
        public void UiSelector_EscapesOnlyWhatTheGrammarNeeds()
        {
            Assert.AreEqual("play-button_2", UiSelector.Escape("play-button_2"));
            Assert.AreEqual("ünïcode", UiSelector.Escape("ünïcode"));
            Assert.AreEqual("palette-tile\\.mossy_rock", UiSelector.Escape("palette-tile.mossy_rock"));
            Assert.AreEqual("Button#palette-tile\\.mossy_rock", UiSelector.Segment("Button", "palette-tile.mossy_rock", 3));
            Assert.AreEqual("VisualElement[3]", UiSelector.Segment("VisualElement", null, 3));
            Assert.AreEqual("BaseField\\`1[0]", UiSelector.Segment("BaseField`1", "", 0));
            Assert.AreEqual("VisualElement.unity-base-dropdown", UiSelector.ClassSegment("VisualElement", new[] { "unity-base-dropdown" }));

            Assert.IsTrue(UiSelector.TryParse("Button#palette-tile\\.mossy_rock", out var segs, out _));
            Assert.AreEqual("palette-tile.mossy_rock", segs[0].Name);
            // Unescaped, the dot still means a class (CSS), as before.
            Assert.IsTrue(UiSelector.TryParse("Button#palette-tile.mossy_rock", out segs, out _));
            Assert.AreEqual("palette-tile", segs[0].Name);
            CollectionAssert.AreEqual(new[] { "mossy_rock" }, segs[0].Classes);
            Assert.IsTrue(UiSelector.TryParse("BaseField\\`1[0]", out segs, out _));
            Assert.AreEqual("BaseField`1", segs[0].Type);
            Assert.AreEqual(0, segs[0].Index);
            Assert.IsTrue(UiSelector.TryParse(" VisualElement#menu // Button[2] ", out segs, out _), "whitespace and empty segments as before");
            Assert.AreEqual(2, segs.Count);
            Assert.AreEqual(2, segs[1].Index);
        }

        [TestCase("Button#a\\")]
        [TestCase("Type[-1]")]
        [TestCase("Button#a.")]
        [TestCase("a/ /b")]
        public void UiSelector_RejectsMalformedEscapesAndIndices(string selector)
        {
            Assert.IsFalse(UiSelector.TryParse(selector, out _, out var error));
            StringAssert.Contains("backslash", error);
        }

        // ─── Outcome evidence ──────────────────────────────────────────

        [Test]
        public void UiOutcome_ClassifiesAndExplains()
        {
            Assert.AreEqual("observed", UiOutcome.Classify(true, 0, 0, false, 2, null, out var by));
            CollectionAssert.AreEqual(new[] { "Button.clicked fired" }, by);
            Assert.AreEqual("dispatched", UiOutcome.Classify(false, 0, 0, false, 2, null, out by));
            Assert.AreEqual(0, by.Count);
            Assert.AreEqual("not_delivered", UiOutcome.Classify(false, 0, 0, false, 0, null, out _));
            // A popup that dismissed itself on the press: delivered, and the target left the panel.
            Assert.AreEqual("observed", UiOutcome.Classify(false, 0, 0, false, 1, "PointerDownEvent", out by));
            StringAssert.Contains("after PointerDownEvent", by[0]);
            Assert.AreEqual("not_delivered", UiOutcome.Classify(false, 0, 0, false, 0, "PointerDownEvent", out _), "a detach with nothing received proves nothing");
            Assert.AreEqual("observed", UiOutcome.Classify(false, 0, 2, false, 1, null, out by));
            StringAssert.Contains("overlay", by[0], "an overlay-only change is named as such (it can be a hover tooltip)");
            Assert.AreEqual("observed", UiOutcome.Classify(false, 3, 0, true, 0, null, out by));
            Assert.AreEqual(2, by.Count);
            // A click into a text field: only its leaf focus moves (the focused control stays the field).
            Assert.AreEqual("observed", UiOutcome.Classify(false, 0, 0, false, 2, null, "editing started in the text field", out by));
            CollectionAssert.AreEqual(new[] { "editing started in the text field" }, by);
        }

        [Test]
        public void UiFingerprint_SeparatesOverlayChanges()
        {
            var overlay = UiFingerprint.OverlayKeyPrefix("Shared") + "VisualElement.unity-base-dropdown";
            var before = new Dictionary<string, string> { { "Main Menu:Button#play", "Play|||" }, { overlay, "|unity-base-dropdown|on|" } };
            var after = new Dictionary<string, string> { { "Main Menu:Button#play", "Play|||" } };
            var diff = UiFingerprint.Diff(before, after, 10);
            Assert.AreEqual(true, diff["uiChanged"]);
            Assert.AreEqual(0, diff["documentChanges"]);
            Assert.AreEqual(1, diff["overlayChanges"]);
            var sample = (Dictionary<string, object>)((List<object>)diff["samples"])[0];
            Assert.AreEqual(true, sample["overlay"]);
            Assert.IsTrue(UiFingerprint.IsOverlayKey(overlay));
            Assert.IsFalse(UiFingerprint.IsOverlayKey("Main Menu:Button#play"));
        }

        // ─── Image bounds ──────────────────────────────────────────────

        [Test]
        public void PlayerCoords_OnScreen_UsesClosedImageBounds()
        {
            const float w = 1280, h = 720;
            Assert.IsTrue(PlayerCoords.TryToScreen(398, 728.5, "image", w, h, out var below, out _));
            Assert.AreEqual(-8.5f, below.y, 1e-4f);
            Assert.IsFalse(PlayerCoords.OnScreen(below, w, h), "below the image: the Task159 click");
            Assert.IsTrue(PlayerCoords.TryToScreen(0, 0, "image", w, h, out var topLeft, out _));
            Assert.IsTrue(PlayerCoords.OnScreen(topLeft, w, h), "image y=0 (the top edge) is inside");
            Assert.IsTrue(PlayerCoords.TryToScreen(w, h, "image", w, h, out var bottomRight, out _));
            Assert.IsTrue(PlayerCoords.OnScreen(bottomRight, w, h), "edges included, like the Editor's ScreenCoords.IsOnScreen");
            Assert.IsTrue(PlayerCoords.OnScreen(new Vector2(w - 0.5f, h - 0.5f), w, h));
            Assert.IsFalse(PlayerCoords.OnScreen(new Vector2(w + 1, 10), w, h));
            Assert.IsFalse(PlayerCoords.OnScreen(new Vector2(-0.1f, 10), w, h));

            var d = PlayerCoords.DescribePoint(below, w, h);
            Assert.AreEqual(false, d["onScreen"]);
            Assert.AreEqual(728.5, (double)((Dictionary<string, object>)d["image"])["y"], 1e-6);
            Assert.AreEqual(-8.5, (double)((Dictionary<string, object>)d["screen"])["y"], 1e-6);
            CollectionAssert.AreEquivalent(new[] { "screen", "image", "viewport", "onScreen" }, d.Keys);
        }

        // ─── UI input route ────────────────────────────────────────────

        [Test]
        public void UiInputRoute_WarnsWhenInjectedInputCannotReachTheUi()
        {
            Assert.IsNull(UiInputRoute.Warning(false, null, null, true), "no EventSystem: UI Toolkit's own event system reads the Input System");
            Assert.IsNull(UiInputRoute.Warning(true, "InputSystemUIInputModule", null, true));
            StringAssert.Contains("legacy UnityEngine.Input", UiInputRoute.Warning(true, "StandaloneInputModule", "BaseInput", true));
            StringAssert.Contains("player_ui_scroll", UiInputRoute.Warning(true, "StandaloneInputModule", null, true));
            StringAssert.Contains("TouchInputModule", UiInputRoute.Warning(true, "TouchInputModule", null, true));
            StringAssert.Contains("no pointer or key input at all", UiInputRoute.Warning(true, "StandaloneInputModule", null, false));
            Assert.IsNull(UiInputRoute.Warning(true, "StandaloneInputModule", "InputSystemBaseInput", true), "a custom BaseInput can read the Input System");
            StringAssert.Contains("no enabled input module", UiInputRoute.Warning(true, null, null, true));
        }

        [Test]
        public void UiRouteAndUiInputRoute_NeverGiveOppositeAdvice()
        {
            // uiRoute (player_input's Describe) and uiInputRoute (the pointer result) share one classification:
            // a warning exactly where the route says injected input never reaches the UI.
            var cases = new (bool es, string module, string inputOverride)[]
            {
                (false, null, null), (true, null, null), (true, "StandaloneInputModule", null), (true, "StandaloneInputModule", "BaseInput"),
                (true, "StandaloneInputModule", "InputSystemBaseInput"), (true, "TouchInputModule", null), (true, "TouchInputModule", "MyInput"),
                (true, "InputSystemUIInputModule", null), (true, "MyInputModule", null)
            };
            foreach (var (es, module, inputOverride) in cases)
            {
                var route = UiRoute.Classify(es, module, inputOverride);
                var warning = UiInputRoute.Warning(es, module, inputOverride, true);
                var blocked = route == UiRoute.Legacy || route == UiRoute.NoModule;
                Assert.AreEqual(blocked, warning != null, $"{module ?? "(none)"} / {inputOverride ?? "(default BaseInput)"}: route {route}, warning '{warning}'");
                if (route == UiRoute.Legacy) StringAssert.Contains("never reach", UiRoute.Explain(route));
            }
            var live = UiInputRoute.Describe();
            Assert.AreEqual(UiRoute.Describe()["route"], live["route"], "the live lookups agree too");
        }

        [Test]
        public void UiInputRoute_AttributesUiPointerEventsByPosition()
        {
            Assert.AreEqual("injected point", UiInputRoute.AttributePointer(new Vector2(100.5f, 50), new Vector2(100, 50)));
            StringAssert.Contains("OS cursor", UiInputRoute.AttributePointer(new Vector2(400, 300), new Vector2(100, 50)));
        }

        [Test]
        public void UiInputRoute_Describe_ReportsTheInputDefines()
        {
            var d = UiInputRoute.Describe();
            Assert.IsTrue(d.ContainsKey("legacyInputManager"));
            Assert.IsTrue(d.ContainsKey("inputSystem"));
            Assert.IsTrue(d.ContainsKey("inputModule"));
        }

        // ─── Capture telemetry and bursts ──────────────────────────────

        private static string Code(System.Action a)
        {
            try { a(); }
            catch (PlayerCommandException ex) { return ex.Code; }
            return null;
        }

        private static Dictionary<string, object> D(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (var i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        private static readonly string Abs = Application.platform == RuntimePlatform.WindowsEditor ? "C:/captures" : "/captures";

        [Test]
        public void BurstOptions_EnforceTheBounds()
        {
            var o = BurstOptions.Parse(D("outputDir", Abs));
            Assert.AreEqual(10, o.Frames);
            Assert.AreEqual(1, o.IntervalFrames);
            Assert.Less(o.IntervalMs, 0);
            Assert.AreEqual(10.0, o.MaxSeconds);

            Assert.AreEqual("INVALID_ARGS", Code(() => BurstOptions.Parse(D())), "outputDir is required");
            Assert.AreEqual("INVALID_ARGS", Code(() => BurstOptions.Parse(D("outputDir", "captures/x"))), "outputDir must be absolute");
            Assert.AreEqual("INVALID_ARGS", Code(() => BurstOptions.Parse(D("outputDir", Abs, "frames", 0L))));
            Assert.AreEqual("INVALID_ARGS", Code(() => BurstOptions.Parse(D("outputDir", Abs, "frames", 121L))), "hard cap 120");
            Assert.AreEqual("INVALID_ARGS", Code(() => BurstOptions.Parse(D("outputDir", Abs, "maxSeconds", 31.0))), "hard cap 30 s");
            Assert.AreEqual("INVALID_ARGS", Code(() => BurstOptions.Parse(D("outputDir", Abs, "maxSeconds", 0.0))));
            Assert.AreEqual("INVALID_ARGS", Code(() => BurstOptions.Parse(D("outputDir", Abs, "intervalFrames", 2L, "intervalMs", 50.0))), "one interval kind only");
            var ms = BurstOptions.Parse(D("outputDir", Abs, "frames", 120L, "intervalMs", 100.0, "maxSeconds", 30.0, "telemetry", D("command", "phase")));
            Assert.AreEqual(120, ms.Frames);
            Assert.AreEqual(100.0, ms.IntervalMs);
            Assert.IsNotNull(ms.Telemetry);
        }

        [Test]
        public void BurstScheduler_FramesAndRealTimeGrid()
        {
            var byFrames = new BurstScheduler(3, -1);
            var taken = new List<int>();
            for (var f = 10; f < 20; f++)
                if (byFrames.Due(f, f * 16.0)) { byFrames.Took(f, f * 16.0); taken.Add(f); }
            CollectionAssert.AreEqual(new[] { 10, 13, 16, 19 }, taken);

            // 100 ms grid at ~16.7 ms frames: one capture per grid slot, anchored (no drift), never twice per frame.
            var byMs = new BurstScheduler(1, 100);
            var times = new List<double>();
            for (var f = 0; f < 60; f++)
            {
                var t = 1000 + f * 16.7;
                if (byMs.Due(f, t)) { byMs.Took(f, t); times.Add(t); }
            }
            Assert.AreEqual(10, times.Count, string.Join(",", times));
            for (var i = 1; i < times.Count; i++)
            {
                Assert.GreaterOrEqual(times[i] - 1000, i * 100 - 1e-6, "not before its grid slot");
                Assert.Less(times[i] - 1000, i * 100 + 16.7, "within one frame of its grid slot");
            }

            var everyFrame = new BurstScheduler(1, 0);
            Assert.IsTrue(everyFrame.Due(5, 0));
            everyFrame.Took(5, 0);
            Assert.IsFalse(everyFrame.Due(5, 1), "the same frame is never captured twice");
            Assert.IsTrue(everyFrame.Due(6, 1));
        }

        [Test]
        public void BurstStop_ReportsWhyItWasCutShort()
        {
            Assert.AreEqual("", BurstStop.Reason(10, 10, false, false, 0, 5, false), "complete");
            Assert.IsNull(BurstStop.Reason(3, 10, false, false, 1, 5, false));
            Assert.AreEqual("clientGone", BurstStop.Reason(3, 10, true, false, 1, 5, false));
            Assert.AreEqual("bridgeStopped", BurstStop.Reason(3, 10, true, true, 1, 5, false));
            Assert.AreEqual("maxSeconds", BurstStop.Reason(3, 10, false, false, 5, 5, false));
            Assert.AreEqual("timeout", BurstStop.Reason(3, 10, false, false, 5, 5, true));
        }

        [Test]
        public void BurstPaths_NeverReuseAnExistingFolder()
        {
            var utc = new System.DateTime(2026, 10, 18, 12, 0, 0, 123, System.DateTimeKind.Utc);
            var taken = new HashSet<string> { System.IO.Path.Combine(Abs, "burst-20261018-120000-123-1") };
            var dir = BurstPaths.NewBurstDir(Abs, utc, taken.Contains);
            Assert.AreEqual(System.IO.Path.Combine(Abs, "burst-20261018-120000-123-2"), dir);
            Assert.AreEqual("frame_0007.png", BurstPaths.FrameFile(7));
        }

        [Test]
        public void BurstPixels_ForceOpaqueAlpha_AndFlipRows()
        {
            // 1x3 image, rows bottom-up: red, green, blue; alpha 0 as in a backbuffer.
            var rgba = new byte[] { 255, 0, 0, 0, 0, 255, 0, 0, 0, 0, 255, 0 };
            BurstPixels.Prepare(rgba, 1, 3, flip: true);
            CollectionAssert.AreEqual(new byte[] { 0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255 }, rgba);
            Assert.IsFalse(BurstPixels.IsUniform(rgba));
            var flat = Enumerable.Repeat((byte)7, 4 * 64).ToArray();
            BurstPixels.Prepare(flat, 8, 8, flip: false);
            Assert.IsTrue(BurstPixels.IsUniform(flat));
            Assert.AreEqual(255, flat[3]);
        }

        private static PlayerCommandView View(string name, bool readOnly, System.Func<Dictionary<string, object>, object> handler) =>
            new PlayerCommandView { Name = name, ReadOnly = readOnly, Handler = handler };

        private sealed class PhaseDto
        {
            public string phase = "warning";
            public int lap = 2;
        }

        [Test]
        public void Telemetry_HasTheShapeOfTheCommandsOwnAnswer_StructsAndDtosKeepTheirFields()
        {
            // A per-frame pose probe: unity_player_command answers pos {x,y,z} and the DTO's fields, so telemetry must too.
            var table = new Dictionary<string, PlayerCommandView>
            {
                { "pose", View("pose", true, a => new Dictionary<string, object> { { "pos", new Vector3(1.234567f, 4.5f, 7.89f) }, { "phase", new PhaseDto() } }) },
                { "builtin_like", new PlayerCommandView { Name = "builtin_like", ReadOnly = true, Builtin = true, Handler = a => new Dictionary<string, object> { { "ok", true } } } }
            };
            PlayerCommandView Lookup(string n) => table.TryGetValue(n, out var v) ? v : null;

            var sample = TelemetrySpec.Parse("pose", Lookup).Sample();
            Assert.IsFalse(sample.ContainsKey("telemetryError"), sample.ContainsKey("telemetryError") ? MiniJSON.Serialize(sample["telemetryError"]) : null);
            var t = (Dictionary<string, object>)sample["telemetry"];
            var pos = (Dictionary<string, object>)t["pos"];
            Assert.AreEqual(1.234567, Convert.ToDouble(pos["x"]), 1e-6, "full precision, not Vector3.ToString's (1.23, 4.50, 7.89)");
            Assert.AreEqual(7.89, Convert.ToDouble(pos["z"]), 1e-5);
            var phase = (Dictionary<string, object>)t["phase"];
            Assert.AreEqual("warning", phase["phase"], "a DTO keeps its fields, not its type name");
            Assert.AreEqual(2L, Convert.ToInt64(phase["lap"]));

            var expected = MiniJSON.Serialize(PlayerBridge.NormalizeResult(table["pose"].Handler(new Dictionary<string, object>())));
            Assert.AreEqual(expected, MiniJSON.Serialize(t), "the same JSON as the command's unity_player_command answer");
            Assert.AreEqual(true, ((Dictionary<string, object>)TelemetrySpec.Parse("builtin_like", Lookup).Sample()["telemetry"])["ok"]);
        }

        [Test]
        public void Telemetry_OnlyReadOnlyCommands_SampledSynchronously_AndCapped()
        {
            var table = new Dictionary<string, PlayerCommandView>
            {
                { "phase", View("phase", true, a => D("phase", "warning", "echo", a.TryGetValue("x", out var x) ? x : null)) },
                { "reset_level", View("reset_level", false, a => "done") },
                { "slow", View("slow", true, a => System.Threading.Tasks.Task.FromResult<object>(1)) },
                { "huge", View("huge", true, a => new string('x', 10000)) },
                { "boom", View("boom", true, a => throw new System.InvalidOperationException("no level")) },
                { "refuses", View("refuses", true, a => PlayerArgs.Error("NOT_READY", "level not loaded")) }
            };
            PlayerCommandView Lookup(string n) => table.TryGetValue(n, out var v) ? v : null;

            Assert.IsNull(TelemetrySpec.Parse(null, Lookup));
            Assert.AreEqual("UNKNOWN_COMMAND", Code(() => TelemetrySpec.Parse(D("command", "nope"), Lookup)));
            Assert.AreEqual("INVALID_ARGS", Code(() => TelemetrySpec.Parse(D("params", D()), Lookup)));
            Assert.AreEqual("INVALID_ARGS", Code(() => TelemetrySpec.Parse(D("command", "phase", "params", "x"), Lookup)));
            try { TelemetrySpec.Parse(D("command", "reset_level"), Lookup); Assert.Fail("a command with side effects must be refused"); }
            catch (PlayerCommandException ex)
            {
                Assert.AreEqual("TELEMETRY_NOT_READONLY", ex.Code);
                StringAssert.Contains("ReadOnly = true", ex.Message);
                var details = (Dictionary<string, object>)PlayerBridge.ErrorPayload("test", ex)["details"];
                Assert.AreEqual("reset_level", details["command"]);
                Assert.AreEqual(false, details["readOnly"]);
            }

            var ok = TelemetrySpec.Parse(D("command", "phase", "params", D("x", 3L)), Lookup).Sample();
            Assert.AreEqual("warning", ((Dictionary<string, object>)ok["telemetry"])["phase"]);
            Assert.AreEqual(3L, ((Dictionary<string, object>)ok["telemetry"])["echo"]);
            Assert.IsTrue(ok.ContainsKey("telemetryMs"));
            Assert.AreEqual("phase", TelemetrySpec.Parse("phase", Lookup).Command, "the bare name works too");

            var slow = TelemetrySpec.Parse("slow", Lookup).Sample();
            Assert.AreEqual("TELEMETRY_ASYNC", ((Dictionary<string, object>)slow["telemetryError"])["code"]);
            Assert.IsFalse(slow.ContainsKey("telemetry"));

            var huge = TelemetrySpec.Parse("huge", Lookup).Sample();
            Assert.AreEqual(true, huge["telemetryTruncated"]);
            Assert.AreEqual(TelemetrySpec.MaxBytes, ((string)huge["telemetryPreview"]).Length);
            Assert.IsFalse(huge.ContainsKey("telemetry"));

            var boom = TelemetrySpec.Parse("boom", Lookup).Sample();
            StringAssert.Contains("no level", (string)((Dictionary<string, object>)boom["telemetryError"])["error"]);
            Assert.AreEqual("NOT_READY", ((Dictionary<string, object>)TelemetrySpec.Parse("refuses", Lookup).Sample()["telemetryError"])["code"]);
        }

        [Test]
        public void Telemetry_IsCopiedOnTheSampledFrame_NotWhenTheBurstEnds()
        {
            // Probes that hand back live state: one reused, mutated dictionary and a deferred query.
            var shared = new Dictionary<string, object> { { "phase", "warning" }, { "hp", 3 } };
            var live = new List<int> { 1 };
            var table = new Dictionary<string, PlayerCommandView>
            {
                { "reused", View("reused", true, a => shared) },
                { "deferred", View("deferred", true, a => live.Select(v => v * 10)) }
            };
            PlayerCommandView Lookup(string n) => table.TryGetValue(n, out var v) ? v : null;
            var reused = TelemetrySpec.Parse("reused", Lookup);
            var deferred = TelemetrySpec.Parse("deferred", Lookup);

            var first = reused.Sample();
            var firstList = deferred.Sample();
            shared["phase"] = "reform";
            shared["hp"] = 1;
            live.Add(2);
            var second = reused.Sample();
            var secondList = deferred.Sample();
            shared["phase"] = "done";
            live.Clear();

            var t1 = (Dictionary<string, object>)first["telemetry"];
            var t2 = (Dictionary<string, object>)second["telemetry"];
            Assert.AreNotSame(shared, t1);
            Assert.AreEqual("warning", t1["phase"]);
            Assert.AreEqual(3, t1["hp"]);
            Assert.AreEqual("reform", t2["phase"]);
            Assert.AreEqual(1, t2["hp"]);
            CollectionAssert.AreEqual(new object[] { 10 }, (List<object>)firstList["telemetry"]);
            CollectionAssert.AreEqual(new object[] { 10, 20 }, (List<object>)secondList["telemetry"]);
        }

        private static PlayerCaptureBurst.Run TestRun(string dir, int frames, System.Threading.CancellationToken clientGone, double deadline = 1000)
        {
            var o = BurstOptions.Parse(D("outputDir", dir, "frames", (long)frames));
            return new PlayerCaptureBurst.Run
            {
                Id = "burst-test", Dir = dir, Options = o, Scheduler = new BurstScheduler(o.IntervalFrames, o.IntervalMs),
                Tcs = new System.Threading.Tasks.TaskCompletionSource<object>(), ClientGone = clientGone, DeadlineRealtime = deadline, Width = 4, Height = 4
            };
        }

        /// <summary>Stands in for the GPU grab: records a finished frame without touching the screen.</summary>
        private static bool FakeCapture(PlayerCaptureBurst.Run run, int index)
        {
            var file = BurstPaths.FrameFile(index);
            run.Frames.Add(new PlayerCaptureBurst.FrameRecord
            {
                Entry = D("index", index, "file", file, "frame", 100 + index, "realtime", 1.0 + index * 0.1),
                File = file, Width = 4, Height = 4, Bytes = 10, Done = true
            });
            return true;
        }

        private static string TempBurstDir()
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "umcp-burst-" + System.Guid.NewGuid().ToString("N").Substring(0, 8));
            System.IO.Directory.CreateDirectory(dir);
            return dir;
        }

        [Test]
        public void BurstRunner_CallerGone_StopsCapturing_AndStillWritesThePartialManifest()
        {
            var dir = TempBurstDir();
            try
            {
                var cts = new System.Threading.CancellationTokenSource();
                var run = TestRun(dir, 10, cts.Token);
                var captures = 0;
                bool Counting(PlayerCaptureBurst.Run r, int i) { captures++; return FakeCapture(r, i); }
                Assert.IsTrue(PlayerCaptureBurst.Step(run, 1, 1.0, 4, 4, Counting));
                Assert.IsTrue(PlayerCaptureBurst.Step(run, 2, 1.1, 4, 4, Counting));
                Assert.IsTrue(PlayerCaptureBurst.Step(run, 2, 1.1, 4, 4, Counting), "the same frame again is not due");
                Assert.AreEqual(2, captures);

                cts.Cancel();
                Assert.IsFalse(PlayerCaptureBurst.Step(run, 3, 1.2, 4, 4, Counting), "the caller left: stop");
                Assert.AreEqual(2, captures, "no capture after the caller left");
                Assert.AreEqual("clientGone", run.Truncated);

                PlayerCaptureBurst.Finish(run);
                Assert.IsTrue(run.Tcs.Task.IsCompleted, "the call is answered");
                var m = (Dictionary<string, object>)run.Tcs.Task.Result;
                Assert.AreEqual(2, m["captured"]);
                Assert.AreEqual(10, m["requested"]);
                Assert.AreEqual("clientGone", m["truncated"]);
                var onDisk = (Dictionary<string, object>)MiniJSON.Deserialize(System.IO.File.ReadAllText(System.IO.Path.Combine(dir, BurstPaths.ManifestName)));
                Assert.AreEqual("clientGone", onDisk["truncated"]);
                Assert.AreEqual(2, ((List<object>)onDisk["frames"]).Count);

                PlayerCaptureBurst.Finish(run);
                Assert.AreSame(m, run.Tcs.Task.Result, "finishing twice changes nothing");
            }
            finally { System.IO.Directory.Delete(dir, true); }
        }

        [Test]
        public void BurstRunner_AFrameThatThrows_EndsTheBurstAsError_AndStillAnswers()
        {
            var dir = TempBurstDir();
            try
            {
                var run = TestRun(dir, 5, System.Threading.CancellationToken.None);
                Assert.IsTrue(PlayerCaptureBurst.Step(run, 1, 1.0, 4, 4, FakeCapture));
                Assert.IsFalse(PlayerCaptureBurst.Step(run, 2, 1.1, 4, 4, (r, i) => throw new System.InvalidOperationException("texture lost")));
                Assert.AreEqual("error", run.Truncated);
                StringAssert.Contains("texture lost", run.LastError);

                PlayerCaptureBurst.Finish(run);
                var m = (Dictionary<string, object>)run.Tcs.Task.Result;
                Assert.AreEqual("error", m["truncated"]);
                Assert.AreEqual(1, m["captured"]);
                StringAssert.Contains("texture lost", (string)m["lastCaptureError"]);
                Assert.IsTrue(System.IO.File.Exists(System.IO.Path.Combine(dir, BurstPaths.ManifestName)));
            }
            finally { System.IO.Directory.Delete(dir, true); }
        }

        [Test]
        public void BurstRunner_DrainEndsBeforeTheCallerGivesUp_AndADeadRunIsRecognised()
        {
            var run = TestRun(Abs, 5, System.Threading.CancellationToken.None, deadline: 20);
            run.AnswerByRealtime = 23;
            Assert.AreEqual(23, PlayerCaptureBurst.DrainUntil(run, 20), 1e-9, "the caller's remaining budget, not the full drain");
            Assert.AreEqual(25, PlayerCaptureBurst.DrainUntil(run, 25), 1e-9, "already past it: answer now");
            run.AnswerByRealtime = double.MaxValue;
            Assert.AreEqual(20 + PlayerCaptureBurst.DrainSeconds, PlayerCaptureBurst.DrainUntil(run, 20), 1e-9, "no call context: the plain drain bound");

            Assert.IsFalse(PlayerCaptureBurst.IsAbandoned(run, 30));
            Assert.IsTrue(PlayerCaptureBurst.IsAbandoned(run, 20 + PlayerCaptureBurst.DrainSeconds + PlayerCaptureBurst.AbandonSlackSeconds + 0.1),
                "a run whose coroutine stopped must not refuse later bursts forever");
            run.Finished = true;
            Assert.IsFalse(PlayerCaptureBurst.IsAbandoned(run, 1000));
        }

        [Test]
        public void BurstManifest_KeepsFrameOrder_DroppedCounts_AndWhyItStopped()
        {
            var o = BurstOptions.Parse(D("outputDir", Abs, "frames", 3L, "intervalMs", 50.0));
            var frames = new List<Dictionary<string, object>>
            {
                D("index", 0, "frame", 100, "realtime", 10.0, "telemetry", D("phase", "a")),
                D("index", 1, "frame", 103, "realtime", 10.05),
                D("index", 2, "frame", 106, "realtime", 10.1)
            };
            var m = PlayerCaptureBurst.BuildManifest("burst-x", "p1", Abs + "/burst-1", o, 99, frames, new Dictionary<string, int> { { "backlog", 2 } }, "clientGone", false);
            Assert.AreEqual(3, m["captured"]);
            Assert.AreEqual(3, m["requested"]);
            Assert.AreEqual("clientGone", m["truncated"]);
            Assert.AreEqual(2, ((Dictionary<string, object>)m["dropped"])["backlog"]);
            Assert.AreEqual(50.0, (double)m["effectiveIntervalMs"], 0.01);
            var list = ((List<object>)m["frames"]).Cast<Dictionary<string, object>>().ToList();
            CollectionAssert.AreEqual(new[] { 100, 103, 106 }, list.Select(f => (int)f["frame"]).ToArray(), "strictly increasing frames");
            Assert.AreEqual(50.0, ((Dictionary<string, object>)m["interval"])["ms"]);
            Assert.IsFalse(m.ContainsKey("note"));
        }

        [Test]
        public void LoadedAssemblySnapshot_IncludesBridgeAndAttributedProjectCommands()
        {
            var loaded = PlayerBridge.LoadedAssemblies().ToArray();
            Assert.Contains(typeof(PlayerBridge).Assembly, loaded);
            Assert.Contains(typeof(PlayerBridgeRuntimeTests).Assembly, loaded);
            Assert.IsFalse(loaded.Any(assembly => assembly == null));
            typeof(PlayerBridge).GetMethod("DiscoverCommands", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).Invoke(null, null);
            var command = PlayerBridge.FindCommand("umcp_test_phase");
            Assert.IsNotNull(command, "Attributed project methods must remain discoverable through the supported assembly snapshot.");
            Assert.IsTrue(command.ReadOnly);
        }

        [Test]
        public void ReadOnlyFlag_IsPartOfTheCommandMetadata()
        {
            Assert.IsTrue(new MCPPlayerCommandAttribute("x") { ReadOnly = true }.ReadOnly);
            Assert.IsFalse(new MCPPlayerCommandAttribute("x").ReadOnly);
            typeof(PlayerBridge).GetMethod("DiscoverCommands", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).Invoke(null, null);
            var meta = PlayerBridge.GetCommandMetadata().Cast<Dictionary<string, object>>().ToDictionary(c => (string)c["name"]);
            Assert.AreEqual(true, meta["umcp_test_phase"]["readOnly"]);
            Assert.AreEqual(false, meta["umcp_test_mutate"]["readOnly"]);
            Assert.AreEqual(true, meta["player_info"]["readOnly"]);
            Assert.AreEqual(false, meta["player_input"]["readOnly"]);
            Assert.AreEqual(true, meta["player_input_actions"]["readOnly"], "read-only, so it can be capture telemetry");
            Assert.IsTrue(meta.ContainsKey("player_capture_burst"));
            Assert.IsTrue(PlayerBridge.FindCommand("umcp_test_phase").ReadOnly);
            Assert.IsNull(PlayerBridge.FindCommand("nope"));
        }

        [MCPPlayerCommand("umcp_test_phase", Description = "test", ReadOnly = true)]
        private static object TestPhase(Dictionary<string, object> args) => D("phase", "idle");

        [MCPPlayerCommand("umcp_test_mutate", Description = "test")]
        private static object TestMutate(Dictionary<string, object> args) => null;
    }
}

#endif
