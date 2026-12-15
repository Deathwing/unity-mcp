// PlayerInputHoldTests — player_input keys_set: the held key
// set a step replaces (released and pressed keys in ONE state event), step
// parsing and its fail-closed validation, the broken-hold gate, one call at a
// time per device (INPUT_BUSY) and the per-frame readback of a timed hold
// (INPUT_OVERRIDDEN), a virtual device game code removed, the session cleanup,
// heldFrames as a game journal counts them in every stop path, and the per-call
// timing every player reply carries.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEngine;
using UnityEngine.TestTools;

using UnityMCP;
using UnityMCP.Runtime;

namespace UnityMCP.Tests
{
    public class PlayerInputHoldTests
    {
        private const int A = 1, D = 4, W = 23, Shift = 51;

        private static readonly Dictionary<string, int> Names = new Dictionary<string, int> { { "a", A }, { "d", D }, { "w", W }, { "shift", Shift } };

        private static int Resolve(string name) =>
            Names.TryGetValue(name.ToLowerInvariant(), out var k) ? k : throw new PlayerCommandException("INVALID_ARGS", $"Unknown key '{name}'.");

        private static List<object> List(params object[] items) => items.ToList();

        /// <summary>
        /// Skips a test whose call must run over frames. With Active Input Handling set to the Input Manager only,
        /// player_input refuses such a call as NOT_SUPPORTED: the Input System's devices never update.
        /// </summary>
        private static void RequireInputBackend()
        {
#if !ENABLE_INPUT_SYSTEM
            Assert.Ignore("Active Input Handling excludes the Input System package (Player Settings > Active Input Handling: Both or Input System Package), so its devices never update.");
#endif
        }

        private static Dictionary<string, object> Step(object keys, string holdKey = null, double hold = 0)
        {
            var d = new Dictionary<string, object> { { "keys", keys } };
            if (holdKey != null) d[holdKey] = hold;
            return d;
        }

        // ─── The held set a step replaces ─────────────────────────────

        [Test]
        public void Plan_ReleasesAndPressesInTheSameStep()
        {
            // Turning: A held (with Shift), now D instead — one state event, not key_up then key_down.
            var c = HeldKeySet.Plan(new[] { A, Shift }, new[] { D, Shift });
            CollectionAssert.AreEqual(new[] { A, Shift }, c.Before);
            CollectionAssert.AreEqual(new[] { D, Shift }, c.After, "the state event carries exactly the new set");
            CollectionAssert.AreEqual(new[] { A }, c.Released);
            CollectionAssert.AreEqual(new[] { D }, c.Pressed);
            CollectionAssert.AreEqual(new[] { Shift }, c.Kept);

            var none = HeldKeySet.Plan(new[] { W, D }, new int[0]);
            CollectionAssert.IsEmpty(none.After, "keys:[] releases every key");
            CollectionAssert.AreEqual(new[] { D, W }, none.Released);
            CollectionAssert.IsEmpty(none.Pressed);

            var same = HeldKeySet.Plan(new[] { W }, new[] { W, W });
            CollectionAssert.AreEqual(new[] { W }, same.After, "duplicates collapse");
            CollectionAssert.IsEmpty(same.Released);
            CollectionAssert.IsEmpty(same.Pressed);
        }

        [Test]
        public void ParseSteps_OneHeldSet_OrABoundedSequence()
        {
            var one = HeldKeySet.ParseSteps(new Dictionary<string, object> { { "keys", List("a", "d", "A") } }, Resolve);
            Assert.AreEqual(1, one.Count);
            CollectionAssert.AreEqual(new[] { A, D }, one[0].Keys);
            Assert.AreEqual(1, one[0].Hold.Frames, "a single set is held for its acknowledgement frame");
            Assert.AreEqual(0, one[0].Hold.Ms);

            CollectionAssert.IsEmpty(HeldKeySet.ParseSteps(new Dictionary<string, object> { { "keys", List() } }, Resolve)[0].Keys);
            CollectionAssert.AreEqual(new[] { W }, HeldKeySet.ParseSteps(new Dictionary<string, object> { { "key", "w" } }, Resolve)[0].Keys);

            var seq = HeldKeySet.ParseSteps(new Dictionary<string, object>
            {
                { "steps", List(Step(List("w"), "holdFrames", 10), Step(List("w", "d"), "holdMs", 200), Step(List())) }
            }, Resolve);
            Assert.AreEqual(3, seq.Count);
            Assert.AreEqual((10, 0), (seq[0].Hold.Frames, seq[0].Hold.Ms));
            Assert.AreEqual((1, 200), (seq[1].Hold.Frames, seq[1].Hold.Ms), "holdMs alone: one frame and the milliseconds");
            Assert.AreEqual((1, 0), (seq[2].Hold.Frames, seq[2].Hold.Ms));
            CollectionAssert.AreEqual(new[] { W, D }, seq[1].Keys);
            Assert.AreEqual(seq.Sum(s => s.Hold.BudgetMs(1, 10)), HeldKeySet.BudgetMs(seq, 10));
            Assert.GreaterOrEqual(HeldKeySet.BudgetMs(seq, 10), 100 + 200 + 10, "every step is held at least its frames / ms");
        }

        [Test]
        public void ParseSteps_RejectsEverythingBeforeAnythingIsQueued()
        {
            void Rejects(Dictionary<string, object> args, string expected)
            {
                var ex = Assert.Throws<PlayerCommandException>(() => HeldKeySet.ParseSteps(args, Resolve));
                Assert.AreEqual("INVALID_ARGS", ex.Code);
                StringAssert.Contains(expected, ex.Message);
            }

            Rejects(new Dictionary<string, object>(), "keys_set needs keys");
            Rejects(new Dictionary<string, object> { { "keys", List("w") }, { "steps", List(Step(List("d"))) } }, "not both");
            Rejects(new Dictionary<string, object> { { "steps", "w" } }, "array");
            Rejects(new Dictionary<string, object> { { "steps", List() } }, "1 to 32");
            Rejects(new Dictionary<string, object> { { "steps", Enumerable.Range(0, HeldKeySet.MaxSteps + 1).Select(_ => (object)Step(List("w"))).ToList() } }, "got 33");
            Rejects(new Dictionary<string, object> { { "steps", List("w") } }, "steps[0] must be an object");
            Rejects(new Dictionary<string, object> { { "steps", List(new Dictionary<string, object> { { "holdFrames", 2.0 } }) } }, "steps[0] needs keys");
            Rejects(new Dictionary<string, object> { { "steps", List(Step(List("w")), Step(List("d"), "holdFrame", 2)) } }, "steps[1] does not use holdFrame");
            Rejects(new Dictionary<string, object> { { "steps", List(Step(List("w")), Step(List("nope"))) } }, "steps[1]: Unknown key 'nope'");
            Rejects(new Dictionary<string, object> { { "steps", List(Step(List("w"), "holdFrames", 0)) } }, "steps[0]: 'holdFrames' must be between 1 and 3600");
            Rejects(new Dictionary<string, object> { { "steps", List(Step(List("w"), "holdMs", 70000)) } }, "steps[0]: 'holdMs'");
            // A blank name is no release: only keys:[] releases every key.
            Rejects(new Dictionary<string, object> { { "keys", "" } }, "'keys' holds an empty key name");
            Rejects(new Dictionary<string, object> { { "key", " " } }, "'key' holds an empty key name");
            Rejects(new Dictionary<string, object> { { "keys", List("w", "") } }, "empty key name");
            Rejects(new Dictionary<string, object> { { "steps", List(Step(List("w")), Step("")) } }, "steps[1]: 'keys' holds an empty key name");
        }

        [Test]
        public void KeysSetParameters_AreItsOwn()
        {
            Assert.IsTrue(PlayerInputParams.IsAction("keys_set"));
            Assert.DoesNotThrow(() => PlayerInputParams.Validate("keys_set", new Dictionary<string, object> { { "keys", List("w") }, { "settleFrames", 0.0 }, { "exclusive", true }, { "x", 1.0 }, { "y", 1.0 } }));
            Assert.DoesNotThrow(() => PlayerInputParams.Validate("keys_set", new Dictionary<string, object> { { "steps", List() } }));
            StringAssert.Contains("holdMs", Assert.Throws<PlayerCommandException>(() =>
                PlayerInputParams.Validate("keys_set", new Dictionary<string, object> { { "keys", List("w") }, { "holdMs", 100.0 } })).Message, "holds belong to steps");
            Assert.IsFalse(PlayerInputParams.MovesPointer("keys_set"), "exclusive:true parks the pointer for it, as for key calls");
        }

        // ─── Broken holds: fail closed ─────────────────────────────────

        [Test]
        public void ReleasesOnly_OnlyWhenNoStepHoldsAKey()
        {
            HeldKeySet.Step S(params int[] keys) => new HeldKeySet.Step { Keys = keys.ToList(), Hold = new PlayerHold { Frames = 1 } };
            Assert.IsTrue(HeldKeySet.ReleasesOnly(new[] { S() }), "keys:[] releases, like key_up");
            Assert.IsTrue(HeldKeySet.ReleasesOnly(new[] { S(), S() }));
            Assert.IsFalse(HeldKeySet.ReleasesOnly(new[] { S(W) }), "holding a key after a takeover would replay it");
            Assert.IsFalse(HeldKeySet.ReleasesOnly(new[] { S(), S(D) }));

            var log = new InputTakeoverLog();
            log.Observe("keyboard", "UnityMCPKeyboard", true, true, 1, 10);
            log.Observe("keyboard", "Keyboard", false, true, 2, 20);
            Assert.IsTrue(log.Blocks("keys_set"), "a keys_set that holds a key is refused, like key_down");
            Assert.IsFalse(log.Blocks("key_up"), "the gate a release-only keys_set takes");
        }

        [Test]
        public void KeysSet_InvalidArgumentsChangeNothing()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            try
            {
                var before = PlayerInput.ReleaseAfterMs;
                var ex = Assert.Throws<PlayerCommandException>(() => PlayerInput.Run(new Dictionary<string, object>
                {
                    { "action", "keys_set" }, { "steps", List(Step(List("w")), Step(List("nope"))) }, { "releaseAfterMs", 5000.0 }
                }));
                Assert.AreEqual("INVALID_ARGS", ex.Code);
                StringAssert.Contains("steps[1]", ex.Message);
                Assert.AreEqual(before, PlayerInput.ReleaseAfterMs, "a rejected call changes nothing");
                CollectionAssert.IsEmpty(PlayerInput.VirtualKeysPressed());
                Assert.Throws<PlayerCommandException>(() => PlayerInput.Run(new Dictionary<string, object> { { "action", "keys_set" } }), "keys or steps is required");
            }
            finally { PlayerInput.ResetSessionSettings(); }
        }

        [Test]
        public void KeysSet_AfterAHoldBrokenBetweenCalls_IsRefusedWithNothingQueued_AndEndSessionCleansUp()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            var log = PlayerInput.TakeoverLog;
            var w = PlayerInput.KeyValue("w");
            try
            {
                // keys_set {keys:["w"]} left W held; then another keyboard became current.
                var change = PlayerInput.ReplaceHeldKeys(new[] { w }, out var events);
                Assert.AreEqual(1, events, "one state event per step");
                CollectionAssert.AreEqual(new[] { w }, change.Pressed);
                log.Observe("keyboard", "UnityMCPKeyboard", true, true, 1, 10);
                log.Observe("keyboard", "TestPhysicalKeyboard", false, true, 2, 20);

                foreach (var args in new[]
                {
                    new Dictionary<string, object> { { "action", "keys_set" }, { "keys", List("d") } },
                    new Dictionary<string, object> { { "action", "keys_set" }, { "keys", List("w") } },
                    new Dictionary<string, object> { { "action", "keys_set" }, { "steps", List(Step(List()), Step(List("d"))) } }
                })
                {
                    var r = (Dictionary<string, object>)PlayerInput.Run(args);
                    Assert.AreEqual(false, r["ok"]);
                    Assert.AreEqual("keys_set", r["action"]);
                    Assert.AreEqual("INPUT_INTERRUPTED", r["code"]);
                    Assert.AreEqual("interrupted", r["outcome"]);
                    Assert.AreEqual(0, r["eventsQueued"], "nothing queued: it would make the virtual keyboard current with a key down");
                    StringAssert.Contains("TestPhysicalKeyboard", (string)r["error"]);
                    var held = (List<object>)((Dictionary<string, object>)r["held"])["keys"];
                    CollectionAssert.AreEqual(new object[] { "W" }, held, "the held set is untouched");
                }
                Assert.IsTrue(log.IsInterrupted("keyboard"), "a refused call leaves the broken hold to be released");
                Assert.IsFalse(log.Blocks("key_up"), "keys:[] (a release) is still let through");

                // The session's end (release_all / idle release / bridge stop) releases and removes everything.
                PlayerInput.EndSession();
                CollectionAssert.IsEmpty(log.Interrupted());
                CollectionAssert.IsEmpty(PlayerInput.VirtualKeysPressed(), "no virtual keyboard left");
                var status = (Dictionary<string, object>)PlayerInput.Run(new Dictionary<string, object> { { "action", "status" } });
                CollectionAssert.IsEmpty((List<object>)((Dictionary<string, object>)status["held"])["keys"]);
                Assert.IsFalse(((List<object>)status["devices"]).Cast<Dictionary<string, object>>().Any(dev => (string)dev["name"] == "UnityMCPKeyboard"));
                Assert.AreEqual(false, ((Dictionary<string, object>)status["backgroundBehavior"])["overridden"], "backgroundBehavior restored");
            }
            finally
            {
                PlayerInput.EndSession();
                log.ReleasedAll();
                log.ResetBaseline();
            }
        }

        /// <summary>
        /// The device itself: one state event moves the virtual keyboard from {A, Shift} to {D, Shift} — the first state
        /// the Input System reports after it is the final one (never A and D together, never neither). Needs the Input
        /// System to process events while the editor ticks in edit mode; where it does not, the player-level check covers it.
        /// </summary>
        [UnityTest]
        public IEnumerator KeysSet_OneStateEvent_ReadsBackAsExactlyTheNewSet()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            int a = PlayerInput.KeyValue("a"), d = PlayerInput.KeyValue("d"), shift = PlayerInput.KeyValue("leftShift");
            var update = Type.GetType("UnityEngine.InputSystem.InputSystem, Unity.InputSystem")?.GetMethod("Update", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            var processed = false;
            try
            {
                PlayerInput.ReplaceHeldKeys(new[] { a, shift }, out _);
                for (var i = 0; i < 120 && !processed; i++)
                {
                    try { update?.Invoke(null, null); } catch { /* the editor processes events on its own ticks instead */ }
                    processed = PlayerInput.VirtualKeysPressed().Count > 0;
                    if (!processed) yield return null;
                }
                if (!processed) Assert.Ignore("The Input System processed no event during edit-mode ticks here; the keys_set readback is verified on a development player.");
                CollectionAssert.AreEqual(new[] { a, shift }.OrderBy(k => k), PlayerInput.VirtualKeysPressed());

                var change = PlayerInput.ReplaceHeldKeys(new[] { d, shift }, out var events);
                Assert.AreEqual(1, events, "release and press travel in one state event");
                CollectionAssert.AreEqual(new[] { a }, change.Released);
                CollectionAssert.AreEqual(new[] { d }, change.Pressed);
                List<int> seen = null;
                for (var i = 0; i < 120; i++)
                {
                    try { update?.Invoke(null, null); } catch { }
                    var now = PlayerInput.VirtualKeysPressed();
                    if (!now.SequenceEqual(new[] { a, shift }.OrderBy(k => k))) { seen = now; break; }
                    yield return null;
                }
                Assert.IsNotNull(seen, "the replacement was processed");
                CollectionAssert.AreEqual(new[] { d, shift }.OrderBy(k => k), seen, "the first state after the event is the whole new set");

                PlayerInput.ReplaceHeldKeys(new int[0], out _);
                for (var i = 0; i < 120 && PlayerInput.VirtualKeysPressed().Count > 0; i++)
                {
                    try { update?.Invoke(null, null); } catch { }
                    if (PlayerInput.VirtualKeysPressed().Count > 0) yield return null;
                }
                CollectionAssert.IsEmpty(PlayerInput.VirtualKeysPressed(), "keys:[] releases every key");
            }
            finally
            {
                PlayerInput.EndSession();
                PlayerInput.TakeoverLog.ReleasedAll();
                PlayerInput.TakeoverLog.ResetBaseline();
            }
        }

        // ─── One call at a time per device (fail closed) ───────────────

        [Test]
        public void CallGate_OneCallPerDevice_TheOtherDeviceAndStatusRunAlongside()
        {
            CollectionAssert.AreEqual(new[] { "keyboard" }, InputCallGate.DevicesOf("keys_set"));
            CollectionAssert.AreEqual(new[] { "keyboard" }, InputCallGate.DevicesOf("key_up"));
            CollectionAssert.AreEqual(new[] { "mouse" }, InputCallGate.DevicesOf("mouse_move"));
            CollectionAssert.AreEqual(new[] { "mouse" }, InputCallGate.DevicesOf("scroll"));
            CollectionAssert.IsEmpty(InputCallGate.DevicesOf("status"));
            CollectionAssert.IsEmpty(InputCallGate.DevicesOf("release_all"));

            var gate = new InputCallGate();
            var steps = gate.Enter("keys_set", InputCallGate.Keyboard, 100, 1000, 900);
            Assert.AreEqual("running", steps.Json(100, 1000)["phase"], "queuing, or waiting for its acknowledgement");
            StringAssert.Contains("keys_set is still running on the keyboard", (string)InputCallGate.Busy("key_down", steps, 100, 1000)["error"]);
            steps.Phase = InputCallGate.SettlingPhase;
            StringAssert.Contains("keys_set is waiting out its settle frames on the keyboard", (string)InputCallGate.Busy("key_down", steps, 100, 1000)["error"]);
            steps.Phase = InputCallGate.HoldingPhase;
            steps.Progress = "step 2 of 3";
            Assert.AreSame(steps, gate.Holding(InputCallGate.DevicesOf("key_down")));
            Assert.IsNull(gate.Holding(InputCallGate.DevicesOf("mouse_click")), "a click runs beside a key hold");
            Assert.IsNull(gate.Holding(InputCallGate.None), "status runs any time");
            Assert.AreSame(steps, gate.Holding(InputCallGate.Both), "starting or ending exclusive changes both devices");

            var busy = InputCallGate.Busy("key_down", steps, 112, 1300);
            Assert.AreEqual("INPUT_BUSY", busy["code"]);
            var running = (Dictionary<string, object>)busy["running"];
            Assert.AreEqual("keys_set", running["action"]);
            Assert.AreEqual(100, running["startFrame"]);
            Assert.AreEqual(12, running["runningFrames"]);
            Assert.AreEqual(300L, running["runningMs"]);
            Assert.AreEqual(600L, running["expectedRemainingMs"]);
            Assert.AreEqual("step 2 of 3", running["progress"]);
            StringAssert.Contains("keys_set (step 2 of 3) is still holding the keyboard", (string)busy["error"]);
            StringAssert.Contains("Nothing was queued", (string)busy["error"]);
            StringAssert.Contains("release_all", (string)busy["hint"]);
            Assert.AreEqual(true, busy["retryable"], "the same call succeeds once the running one has replied, as its hint says");
            Assert.AreEqual(0L, ((Dictionary<string, object>)InputCallGate.Busy("key_down", steps, 200, 5000)["running"])["expectedRemainingMs"], "never negative");

            gate.Exit(steps);
            Assert.IsNull(gate.Holding(InputCallGate.Keyboard));
            gate.Enter("mouse_click", InputCallGate.Mouse, 1, 0, 100);
            Assert.IsNotNull(gate.Holding(InputCallGate.Mouse));
            gate.ReleaseAll();
            CollectionAssert.IsEmpty(gate.Running, "release_all: no call holds a device any more");
        }

        /// <summary>
        /// INPUT_BUSY while release_all runs its frame: there is nothing to interrupt and no other device to use, so the
        /// hint says to send the call after release_all's reply. Only release_all removes devices.
        /// </summary>
        [Test]
        public void Busy_WhileReleaseAllRuns_SaysToSendTheCallAfterItsReply()
        {
            var gate = new InputCallGate();
            var release = gate.Enter("release_all", InputCallGate.Both, 10, 100, 33);
            release.Phase = InputCallGate.ReleasingPhase;
            var busy = InputCallGate.Busy("key_up", release, 10, 110);
            StringAssert.Contains("release_all is releasing the keyboard and mouse", (string)busy["error"]);
            StringAssert.DoesNotContain("press or move", (string)busy["error"], "key_up would only release");
            StringAssert.Contains("after its reply", (string)busy["hint"]);
            StringAssert.DoesNotContain("interrupt", (string)busy["hint"], "release_all is the running call");
            StringAssert.DoesNotContain("other device", (string)busy["hint"], "it holds both devices");
            Assert.AreEqual(true, busy["retryable"]);

            // A call releasing what it pressed (after a takeover or an override) removes no device.
            var click = gate.Enter("mouse_click", InputCallGate.Mouse, 10, 100, 100);
            click.Phase = InputCallGate.ReleasingPhase;
            var clickBusy = InputCallGate.Busy("mouse_move", click, 10, 110);
            StringAssert.Contains("mouse_click is releasing the mouse", (string)clickBusy["error"]);
            StringAssert.DoesNotContain("removing", (string)clickBusy["error"]);
            StringAssert.Contains("interrupt it with release_all", (string)clickBusy["hint"]);
        }

        [Test]
        public void HeldInputWatch_AChangeCountsOnlyOnceTheHoldWasSeen()
        {
            var watch = new HeldInputWatch(100, 1000);
            Assert.IsTrue(watch.Observe(false, 101, 1016), "not processed yet: queued, not overridden");
            Assert.IsFalse(watch.Seen);
            Assert.IsTrue(watch.Observe(true, 102, 1033));
            Assert.IsTrue(watch.Observe(true, 103, 1050));
            Assert.IsFalse(watch.Observe(false, 104, 1066), "seen held, then not: something else changed it");
            Assert.AreEqual(104, watch.ChangedAt);
            Assert.AreEqual(3, watch.HeldFrames, "until the last frame it was seen held");
            Assert.AreEqual(50L, watch.HeldMs);
            Assert.IsFalse(watch.Observe(true, 105, 1083), "an override stays one");
            Assert.AreEqual(104, watch.ChangedAt);
            Assert.AreEqual(3, watch.HeldFrames);
        }

        [Test]
        public void HeldInputWatch_HeldThrough_CountsAFrameTheDeviceStillHeldTheInput()
        {
            // A release queued in frame 104 (processed by the next input update): the game still read the hold there.
            var watch = new HeldInputWatch(100, 1000);
            watch.Observe(true, 101, 1016);
            watch.Observe(true, 103, 1050);
            watch.HeldThrough(104, 1066);
            Assert.AreEqual(4, watch.HeldFrames);
            Assert.AreEqual(66L, watch.HeldMs);
            watch.HeldThrough(102, 1033);
            Assert.AreEqual(4, watch.HeldFrames, "never shortened");

            // A re-resolve in frame 104 with the device still holding the input: counted, then the stop.
            watch = new HeldInputWatch(100, 1000);
            watch.Observe(true, 103, 1050);
            watch.HeldThrough(104, 1066);
            Assert.IsFalse(watch.Observe(false, 104, 1066));
            Assert.AreEqual(104, watch.ChangedAt);
            Assert.AreEqual(4, watch.HeldFrames);
        }

        [Test]
        public void Run_WhileAHoldRuns_ACallOnItsDeviceIsRefusedAndChangesNothing_ReleaseAllInterrupts()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            RequireInputBackend();
            try
            {
                // Edit mode pumps no player frames during this synchronous test.
                // A short hold stays pending even after a slow import frame, without
                // tripping the duration budget before device contention is exercised.
                var hold = PlayerInput.Run(new Dictionary<string, object> { { "action", "key_press" }, { "key", "w" }, { "holdFrames", 10.0 } }) as Task<object>;
                Assert.IsNotNull(hold);
                Assert.IsFalse(hold.IsCompleted);

                foreach (var args in new[]
                {
                    new Dictionary<string, object> { { "action", "keys_set" }, { "keys", List("d") } },
                    new Dictionary<string, object> { { "action", "keys_set" }, { "keys", List() } },
                    new Dictionary<string, object> { { "action", "key_down" }, { "key", "a" } },
                    new Dictionary<string, object> { { "action", "key_up" }, { "key", "w" } },
                    new Dictionary<string, object> { { "action", "status" }, { "exclusive", true } }
                })
                {
                    var r = PlayerInput.Run(args) as Dictionary<string, object>;
                    Assert.IsNotNull(r, $"{args["action"]} is refused at once, not run beside the hold");
                    Assert.AreEqual(false, r["ok"]);
                    Assert.AreEqual(args["action"], r["action"]);
                    Assert.AreEqual("INPUT_BUSY", r["code"]);
                    Assert.AreEqual(0, r["eventsQueued"]);
                    Assert.AreEqual("key_press", ((Dictionary<string, object>)r["running"])["action"]);
                    CollectionAssert.AreEqual(new object[] { "W" }, (List<object>)((Dictionary<string, object>)r["held"])["keys"], "the held set is untouched");
                    Assert.AreEqual(false, ((Dictionary<string, object>)r["isolation"])["active"], "exclusive did not start");
                    if (args.ContainsKey("exclusive")) StringAssert.Contains("status with exclusive:true would change the keyboard", (string)r["error"]);
                }

                // status reads alongside, and names the running call; the mouse is another device.
                var status = (Dictionary<string, object>)PlayerInput.Run(new Dictionary<string, object> { { "action", "status" } });
                Assert.AreEqual(true, status["ok"]);
                Assert.AreEqual("key_press", ((Dictionary<string, object>)((List<object>)status["runningCalls"]).Single())["action"]);
                Assert.IsInstanceOf<Task<object>>(PlayerInput.Run(new Dictionary<string, object> { { "action", "mouse_move" }, { "x", 10.0 }, { "y", 10.0 } }), "a mouse call runs beside the key hold");

                // release_all interrupts: the running calls hold no device any more, and once it has answered (a frame
                // later, the devices removed) a new key call runs.
                var release = PlayerInput.Run(new Dictionary<string, object> { { "action", "release_all" } }) as Task<object>;
                Assert.IsNotNull(release);
                PlayerBridge.CompleteFrameWaiters();
                Assert.IsTrue(release.IsCompleted);
                Assert.AreEqual("INPUT_RELEASED", ((Dictionary<string, object>)hold.Result)["code"], "the hold it interrupted says so");
                Assert.IsInstanceOf<Task<object>>(PlayerInput.Run(new Dictionary<string, object> { { "action", "key_down" }, { "key", "a" } }));
            }
            finally
            {
                // End the calls left waiting for player frames, then the session.
                PlayerBridge.CancelFrameWaiters();
                PlayerInput.EndSession();
                PlayerInput.TakeoverLog.ReleasedAll();
                PlayerInput.TakeoverLog.ResetBaseline();
            }
        }

#if UNITY_MCP_HAS_INPUTSYSTEM
        // ─── A timed hold read back every frame (INPUT_OVERRIDDEN) ─────

        /// <summary>
        /// Runs a player_input call's frames in edit mode, which advances none: per frame one input update (the events
        /// queued so far), then <paramref name="game"/> (game code acting in that frame), then the frame waits the call
        /// registered, as the bridge's Update completes them. Returns the result and how many frames it took.
        /// </summary>
        private static Dictionary<string, object> RunFrames(object call, out int frames, Action<int> game = null)
        {
            RequireInputBackend();
            var task = call as Task<object>;
            Assert.IsNotNull(task, $"the call runs over frames, it was not refused: {MiniJSON.Serialize(call)}");
            for (frames = 0; frames < 600 && !task.IsCompleted; )
            {
                frames++;
                UnityEngine.InputSystem.InputSystem.Update();
                game?.Invoke(frames);
                PlayerBridge.CompleteFrameWaiters();
            }
            Assert.IsTrue(task.IsCompleted, "the call ended");
            return (Dictionary<string, object>)task.Result;
        }

        private static Dictionary<string, object> RunFrames(Dictionary<string, object> args, Action<int> game = null) => RunFrames(PlayerInput.Run(args), out _, game);

        private static T Virtual<T>(string name) where T : UnityEngine.InputSystem.InputDevice =>
            UnityEngine.InputSystem.InputSystem.devices.OfType<T>().Single(d => d.name == name);

        [Test]
        public void Gamepad_UsesOwnedDevice_PreservesOtherControls_AndRestoresPriorCurrent()
        {
            var previous = UnityEngine.InputSystem.Gamepad.current;
            var prior = UnityEngine.InputSystem.InputSystem.AddDevice<UnityEngine.InputSystem.Gamepad>("McpPriorPad");
            var other = UnityEngine.InputSystem.InputSystem.AddDevice<UnityEngine.InputSystem.Gamepad>("McpOtherPad");
            prior.MakeCurrent();
            try
            {
                Dictionary<string, object> Drive(string control, string name, params object[] fields)
                {
                    var args = new Dictionary<string, object> { { "action", "gamepad" }, { control, name } };
                    for (var i = 0; i < fields.Length; i += 2) args[(string)fields[i]] = fields[i + 1];
                    var result = RunFrames(args);
                    Assert.AreEqual("observed", result["outcome"]);
                    Assert.AreEqual("UnityMCPGamepad", ((Dictionary<string, object>)result["inputDevice"])["name"]);
                    Assert.IsTrue(result.ContainsKey("focusedBefore") && result.ContainsKey("focusedAfterFrame") && result.ContainsKey("focusedAfter"));
                    return result;
                }
                Drive("button", "D-pad Down", "mode", "down");
                var virtualPad = UnityEngine.InputSystem.Gamepad.current;
                Assert.AreNotSame(prior, virtualPad);
                Assert.IsTrue(virtualPad.dpad.down.isPressed);
                Drive("button", "south");
                Assert.IsFalse(virtualPad.buttonSouth.isPressed);
                Drive("stick", "ls", "x", -0.5, "y", 0.75);
                Drive("stick", "right", "x", 0.25, "y", -0.5);
                Drive("trigger", "right", "value", 0.25);
                Drive("button", "lt", "mode", "down");
                Assert.IsTrue(virtualPad.dpad.down.isPressed);
                Assert.IsFalse(virtualPad.dpad.up.isPressed, "a trigger uses its axis, never a wrapped D-pad bit");
                Assert.AreEqual(1f, virtualPad.leftTrigger.ReadValue());
                Assert.AreEqual(0.25f, virtualPad.rightTrigger.ReadValue());
                Assert.AreEqual(new Vector2(-0.5f, 0.75f), virtualPad.leftStick.ReadUnprocessedValue());
                Assert.AreEqual(new Vector2(0.25f, -0.5f), virtualPad.rightStick.ReadUnprocessedValue());
                Drive("button", "dpad/down", "mode", "up");
                Assert.IsFalse(virtualPad.dpad.down.isPressed);
                var neutral = RunFrames(new Dictionary<string, object> { { "action", "release_all" }, { "removeDevices", false } });
                Assert.AreEqual(4, neutral["released"], "both sticks and both triggers were released");
                Assert.AreSame(prior, UnityEngine.InputSystem.Gamepad.current);
                Assert.IsTrue(virtualPad.added);
                Assert.AreEqual(Vector2.zero, virtualPad.leftStick.ReadUnprocessedValue());
                var external = new UnityEngine.InputSystem.LowLevel.GamepadState { rightTrigger = 0.4f }
                    .WithButton(UnityEngine.InputSystem.LowLevel.GamepadButton.North);
                UnityEngine.InputSystem.InputSystem.QueueStateEvent(virtualPad, external);
                UnityEngine.InputSystem.InputSystem.Update();
                var released = RunFrames(new Dictionary<string, object> { { "action", "release_all" }, { "removeDevices", false } });
                Assert.AreEqual(2, released["released"], "game-written controls count even when the session held nothing");
                Assert.AreEqual(0f, virtualPad.rightTrigger.ReadValue());
                Assert.IsFalse(virtualPad.buttonNorth.isPressed);
                RunFrames(new Dictionary<string, object> { { "action", "release_all" } });
                Assert.IsFalse(virtualPad.added);
                Assert.AreSame(prior, UnityEngine.InputSystem.Gamepad.current);
                Assert.IsTrue(prior.enabled && other.enabled);
                Assert.AreEqual(0f, prior.leftTrigger.ReadValue());
            }
            finally
            {
                EndInput();
                UnityEngine.InputSystem.InputSystem.RemoveDevice(other);
                UnityEngine.InputSystem.InputSystem.RemoveDevice(prior);
                if (previous != null && previous.added) previous.MakeCurrent();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Gamepad_TimedHoldStopsOnReplacementOrRemoval(bool remove)
        {
            try
            {
                var args = new Dictionary<string, object>
                {
                    { "action", "gamepad" }, { "trigger", "rt" }, { "value", 1.0 }, { "holdFrames", 20 }
                };
                var result = RunFrames(args, frame =>
                {
                    if (frame != 3) return;
                    var pad = Virtual<UnityEngine.InputSystem.Gamepad>("UnityMCPGamepad");
                    if (remove) UnityEngine.InputSystem.InputSystem.RemoveDevice(pad);
                    else
                    {
                        UnityEngine.InputSystem.InputSystem.ResetDevice(pad);
                        var changed = new UnityEngine.InputSystem.LowLevel.GamepadState { rightTrigger = 0.4f }
                            .WithButton(UnityEngine.InputSystem.LowLevel.GamepadButton.West);
                        UnityEngine.InputSystem.InputSystem.QueueStateEvent(pad, changed);
                        UnityEngine.InputSystem.InputSystem.Update();
                    }
                });
                Assert.AreEqual("INPUT_OVERRIDDEN", result["code"]);
                if (remove)
                    Assert.AreEqual("deviceRemoved", ((Dictionary<string, object>)result["overridden"])["cause"]);
                else
                {
                    var pad = Virtual<UnityEngine.InputSystem.Gamepad>("UnityMCPGamepad");
                    Assert.AreEqual(0.4f, pad.rightTrigger.ReadValue(), "cleanup must preserve the game's newer trigger value");
                    Assert.IsTrue(pad.buttonWest.isPressed);
                    RunFrames(new Dictionary<string, object> { { "action", "gamepad" }, { "button", "South" } });
                    Assert.AreEqual(0.4f, pad.rightTrigger.ReadValue());
                    Assert.IsTrue(pad.buttonWest.isPressed, "later commands preserve unrelated external inputs");
                }
            }
            finally { EndInput(); }
        }

        private static List<object> HeldKeys(Dictionary<string, object> r) => (List<object>)((Dictionary<string, object>)r["held"])["keys"];

        private static void EndInput()
        {
            PlayerBridge.CancelFrameWaiters();
            PlayerInput.TestFrame = null;
            PlayerInput.EndSession();
            PlayerInput.TakeoverLog.ReleasedAll();
            PlayerInput.TakeoverLog.ResetBaseline();
        }

        /// <summary>
        /// Game code resetting the keyboard while key_press holds W (a pause handler, say) stops the call in that frame,
        /// measured until the last frame W was seen held, and the call releases what it pressed.
        /// </summary>
        [Test]
        public void KeyPress_TheHeldKeyChangedUnderIt_StopsAsOverridden_AndReleasesIt()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            try
            {
                var r = RunFrames(PlayerInput.Run(new Dictionary<string, object> { { "action", "key_press" }, { "key", "w" }, { "holdFrames", 60.0 }, { "settleFrames", 0.0 } }), out var frames,
                    frame => { if (frame == 4) UnityEngine.InputSystem.InputSystem.ResetDevice(Virtual<UnityEngine.InputSystem.Keyboard>("UnityMCPKeyboard")); });
                Assert.AreEqual(false, r["ok"]);
                Assert.AreEqual("INPUT_OVERRIDDEN", r["code"]);
                Assert.AreEqual("overridden", r["outcome"]);
                Assert.LessOrEqual(frames, 5, "stopped in the frame of the reset (plus the release frame), not after the requested 60");
                var overridden = (Dictionary<string, object>)r["overridden"];
                Assert.AreEqual("UnityMCPKeyboard", overridden["device"]);
                CollectionAssert.AreEqual(new object[] { "W" }, (List<object>)overridden["expected"]);
                CollectionAssert.IsEmpty((List<object>)overridden["readback"]);
                var press = (Dictionary<string, object>)((List<object>)r["presses"]).Single();
                Assert.AreEqual(true, press["overridden"]);
                Assert.AreEqual(overridden["frame"], press["interruptedAt"]);
                Assert.IsTrue(press.ContainsKey("heldFrames") && press.ContainsKey("heldMs"), "measured until W was last seen held");
                CollectionAssert.IsEmpty(HeldKeys(r), "released, nothing replayed");
                StringAssert.Contains("released what it pressed", (string)r["error"]);
                StringAssert.Contains("devices[].pressed", (string)r["hint"], "held is the session's own set; the raw device is elsewhere");
                CollectionAssert.IsEmpty(PlayerInput.VirtualKeysPressed());
            }
            finally { EndInput(); }
        }

        /// <summary>
        /// keys_set steps: something else changing a step's held set stops the call at that step (no later step queued).
        /// The session then holds what it queued and the device still reads — as after key_down — and after, held and the
        /// device agree: a whole reset leaves nothing, game code releasing one of two keys leaves the other held.
        /// </summary>
        [Test]
        public void KeysSet_AStepChangedUnderIt_StopsThere_AndAfterIsWhatTheSessionStillHolds()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            int d = PlayerInput.KeyValue("d"), w = PlayerInput.KeyValue("w");
            try
            {
                Dictionary<string, object> Steps(params object[] steps) => new Dictionary<string, object> { { "action", "keys_set" }, { "steps", steps.ToList() }, { "settleFrames", 0.0 } };

                // The keyboard reset during a 60-frame step: nothing is held any more.
                var r = RunFrames(Steps(Step(List("w"), "holdFrames", 60), Step(List("d"))),
                    frame => { if (frame == 4) UnityEngine.InputSystem.InputSystem.ResetDevice(Virtual<UnityEngine.InputSystem.Keyboard>("UnityMCPKeyboard")); });
                Assert.AreEqual("INPUT_OVERRIDDEN", r["code"]);
                var step = (Dictionary<string, object>)((List<object>)r["steps"]).Single();
                Assert.AreEqual(true, step["overridden"], "the step it stopped at; the second was never queued");
                Assert.AreEqual(((Dictionary<string, object>)r["overridden"])["frame"], step["interruptedAt"]);
                CollectionAssert.IsEmpty(HeldKeys(r));
                CollectionAssert.AreEqual(HeldKeys(r), (List<object>)r["after"], "after is the held set the call left, as held reports it");
                StringAssert.Contains("nothing later was queued", (string)r["error"]);
                CollectionAssert.IsEmpty(PlayerInput.VirtualKeysPressed());

                // Game code writes the virtual keyboard with only W during a W+D step: D is gone, W stays held.
                r = RunFrames(Steps(Step(List("w", "d"), "holdFrames", 60), Step(List("a"))), frame =>
                {
                    if (frame != 4) return;
                    UnityEngine.InputSystem.InputSystem.QueueStateEvent(Virtual<UnityEngine.InputSystem.Keyboard>("UnityMCPKeyboard"), new UnityEngine.InputSystem.LowLevel.KeyboardState(UnityEngine.InputSystem.Key.W));
                    UnityEngine.InputSystem.InputSystem.Update();
                });
                Assert.AreEqual("INPUT_OVERRIDDEN", r["code"]);
                var overridden = (Dictionary<string, object>)r["overridden"];
                CollectionAssert.AreEqual(new object[] { "D", "W" }, (List<object>)overridden["expected"]);
                CollectionAssert.AreEqual(new object[] { "W" }, (List<object>)overridden["readback"]);
                Assert.AreEqual(1, ((List<object>)r["steps"]).Count);
                CollectionAssert.AreEqual(new object[] { "W" }, HeldKeys(r), "the key the step pressed and the device still reads stays held, as after key_down");
                CollectionAssert.AreEqual(HeldKeys(r), (List<object>)r["after"]);
                CollectionAssert.AreEqual(new[] { w }, PlayerInput.VirtualKeysPressed());
                CollectionAssert.DoesNotContain(PlayerInput.VirtualKeysPressed(), d);

                // keys:[] releases it, like key_up.
                r = RunFrames(new Dictionary<string, object> { { "action", "keys_set" }, { "keys", List() }, { "settleFrames", 0.0 } });
                Assert.AreEqual(true, r["ok"]);
                CollectionAssert.IsEmpty(HeldKeys(r));
                CollectionAssert.IsEmpty(PlayerInput.VirtualKeysPressed());
            }
            finally { EndInput(); }
        }

        /// <summary>mouse_click: game code resetting the mouse while the button is held stops the click there, and the call releases it.</summary>
        [Test]
        public void MouseClick_TheButtonChangedUnderIt_StopsAsOverridden_AndReleasesIt()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            try
            {
                var r = RunFrames(new Dictionary<string, object>
                {
                    { "action", "mouse_click" }, { "x", 40.0 }, { "y", 30.0 }, { "allowOutside", true }, { "holdFrames", 60.0 }, { "settleFrames", 0.0 }
                }, frame => { if (frame == 5) UnityEngine.InputSystem.InputSystem.ResetDevice(Virtual<UnityEngine.InputSystem.Mouse>("UnityMCPMouse")); });
                Assert.AreEqual(false, r["ok"]);
                Assert.AreEqual("INPUT_OVERRIDDEN", r["code"]);
                var overridden = (Dictionary<string, object>)r["overridden"];
                Assert.AreEqual("UnityMCPMouse", overridden["device"]);
                CollectionAssert.AreEqual(new object[] { "Left" }, (List<object>)overridden["expected"]);
                CollectionAssert.IsEmpty((List<object>)overridden["readback"]);
                var press = (Dictionary<string, object>)((List<object>)r["presses"]).Single();
                Assert.AreEqual(true, press["overridden"]);
                CollectionAssert.IsEmpty((List<object>)((Dictionary<string, object>)r["held"])["mouseButtons"], "released, nothing replayed");
                Assert.IsFalse(Virtual<UnityEngine.InputSystem.Mouse>("UnityMCPMouse").leftButton.isPressed);
            }
            finally { EndInput(); }
        }

        /// <summary>One frame of a call: the input update, then the frame waits it registered.</summary>
        private static void Frame()
        {
            UnityEngine.InputSystem.InputSystem.Update();
            PlayerBridge.CompleteFrameWaiters();
        }

        /// <summary>INPUT_BUSY names what the running call is doing: holding its key, or only waiting out its settle frames.</summary>
        [Test]
        public void Busy_SaysWhatTheRunningCallIsDoing()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            RequireInputBackend();
            var keyDown = new Dictionary<string, object> { { "action", "key_down" }, { "key", "a" } };
            try
            {
                var call = PlayerInput.Run(new Dictionary<string, object> { { "action", "key_press" }, { "key", "w" }, { "holdFrames", 3.0 }, { "settleFrames", 50.0 } }) as Task<object>;
                Assert.IsNotNull(call);
                var holding = (Dictionary<string, object>)PlayerInput.Run(keyDown);
                Assert.AreEqual("INPUT_BUSY", holding["code"]);
                StringAssert.Contains("key_press is still holding the keyboard", (string)holding["error"]);
                Assert.AreEqual("holding", ((Dictionary<string, object>)holding["running"])["phase"]);

                // The hold, then its release: from then on the call only waits out its settle frames.
                var seen = false;
                for (var i = 0; i < 20; i++)
                {
                    UnityEngine.InputSystem.InputSystem.Update();
                    var released = seen && PlayerInput.VirtualKeysPressed().Count == 0;
                    seen |= PlayerInput.VirtualKeysPressed().Count > 0;
                    PlayerBridge.CompleteFrameWaiters();
                    if (released) break;
                }
                Assert.IsFalse(call.IsCompleted, "still in its 50 settle frames");
                var settling = (Dictionary<string, object>)PlayerInput.Run(keyDown);
                Assert.AreEqual("INPUT_BUSY", settling["code"]);
                StringAssert.DoesNotContain("holding", (string)settling["error"], "it holds nothing now");
                StringAssert.Contains("key_press is waiting out its settle frames", (string)settling["error"]);
                Assert.AreEqual("settling", ((Dictionary<string, object>)settling["running"])["phase"]);
                Assert.AreEqual(true, settling["retryable"]);
            }
            finally { EndInput(); }
        }

        /// <summary>
        /// release_all in the middle of a keys_set sequence: the call reports INPUT_RELEASED with the step it reached (released,
        /// where, held how long) and a hint for a player call, like an override or a takeover would.
        /// </summary>
        [Test]
        public void KeysSet_ReleasedMidSequence_ReportsTheStepItReached()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            RequireInputBackend();
            try
            {
                var call = PlayerInput.Run(new Dictionary<string, object>
                {
                    { "action", "keys_set" }, { "steps", List(Step(List("w"), "holdFrames", 30), Step(List("d"))) }, { "settleFrames", 0.0 }
                }) as Task<object>;
                Assert.IsNotNull(call);
                for (var i = 0; i < 3; i++) Frame();
                var release = PlayerInput.Run(new Dictionary<string, object> { { "action", "release_all" } }) as Task<object>;
                Assert.IsNotNull(release);
                for (var i = 0; i < 10 && !(call.IsCompleted && release.IsCompleted); i++) Frame();
                Assert.IsTrue(call.IsCompleted && release.IsCompleted);
                Assert.IsFalse(call.IsFaulted, call.Exception?.GetBaseException().Message);

                var r = (Dictionary<string, object>)call.Result;
                Assert.AreEqual(false, r["ok"]);
                Assert.AreEqual("INPUT_RELEASED", r["code"]);
                Assert.AreEqual("released", r["outcome"]);
                var step = (Dictionary<string, object>)((List<object>)r["steps"]).Single();
                Assert.AreEqual(1, step["step"], "the second step was never queued");
                Assert.AreEqual(true, step["sessionReleased"]);
                CollectionAssert.IsEmpty((List<object>)step["released"], "the step's own list of keys it released stays");
                Assert.IsTrue(step.ContainsKey("interruptedAt") && step.ContainsKey("heldFrames") && step.ContainsKey("heldMs"), MiniJSON.Serialize(step));
                CollectionAssert.IsEmpty((List<object>)r["after"]);
                CollectionAssert.IsEmpty(HeldKeys(r));
                StringAssert.Contains("release_all", (string)r["hint"]);
                StringAssert.DoesNotContain("editor state", (string)r["hint"]);
                Assert.AreEqual(true, ((Dictionary<string, object>)release.Result)["ok"]);
            }
            finally { EndInput(); }
        }

        /// <summary>
        /// release_all removes the virtual devices one frame after it queued the release. A key call in that frame is refused
        /// (INPUT_BUSY: release_all is releasing), never run on a device about to be removed under its held key.
        /// </summary>
        [Test]
        public void ReleaseAll_ACallInItsReleaseFrame_IsRefused()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            try
            {
                Assert.AreEqual(true, RunFrames(new Dictionary<string, object> { { "action", "key_down" }, { "key", "w" }, { "settleFrames", 0.0 } })["ok"]);
                var release = PlayerInput.Run(new Dictionary<string, object> { { "action", "release_all" } }) as Task<object>;
                Assert.IsNotNull(release);
                Assert.IsFalse(release.IsCompleted, "it waits a frame before removing the devices");

                var r = PlayerInput.Run(new Dictionary<string, object> { { "action", "key_down" }, { "key", "d" } }) as Dictionary<string, object>;
                Assert.IsNotNull(r, "refused at once, not run beside release_all");
                Assert.AreEqual("INPUT_BUSY", r["code"]);
                StringAssert.Contains("release_all is releasing the keyboard and mouse", (string)r["error"]);
                Assert.AreEqual(0, r["eventsQueued"]);

                Frame();
                Assert.IsTrue(release.IsCompleted);
                Assert.AreEqual(true, ((Dictionary<string, object>)release.Result)["ok"]);
                Assert.AreEqual(true, RunFrames(new Dictionary<string, object> { { "action", "key_down" }, { "key", "d" }, { "settleFrames", 0.0 } })["ok"], "the next call runs");
            }
            finally { EndInput(); }
        }

        /// <summary>
        /// status with exclusive:true parks the virtual pointer: its reply is written once the input update processed the
        /// park, so devices[] reads the virtual mouse where held.mousePosition says it is.
        /// </summary>
        [Test]
        public void StatusExclusive_ReportsTheVirtualMouseWhereItIsParked()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            try
            {
                var call = PlayerInput.Run(new Dictionary<string, object> { { "action", "status" }, { "exclusive", true }, { "x", 300.0 }, { "y", 200.0 } });
                var r = call as Dictionary<string, object> ?? RunFrames(call, out _);
                Assert.AreEqual(true, r["ok"]);
                Assert.AreEqual(true, ((Dictionary<string, object>)r["isolation"])["active"]);
                var held = (Dictionary<string, object>)((Dictionary<string, object>)r["held"])["mousePosition"];
                Assert.AreEqual(300.0, Convert.ToDouble(held["x"]));
                var mouse = ((List<object>)r["devices"]).Cast<Dictionary<string, object>>().Single(d => (string)d["name"] == "UnityMCPMouse");
                var position = (Dictionary<string, object>)mouse["position"];
                Assert.AreEqual(Convert.ToDouble(held["x"]), Convert.ToDouble(position["x"]), "the device reads the park: " + MiniJSON.Serialize(mouse));
                Assert.AreEqual(Convert.ToDouble(held["y"]), Convert.ToDouble(position["y"]));
            }
            finally { EndInput(); }
        }

        /// <summary>
        /// release_all landing in a call's settle frames: everything the call queued was read back already, so no press is
        /// marked sessionReleased and the reply says only the settle frames were cut. A bridge stop is named as such, with
        /// no release_all reply to wait for.
        /// </summary>
        [Test]
        public void Released_DuringTheSettleFrames_SaysOnlyTheSettleFramesWereCut()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            RequireInputBackend();
            try
            {
                var call = PlayerInput.Run(new Dictionary<string, object> { { "action", "key_press" }, { "key", "w" }, { "holdFrames", 1.0 }, { "settleFrames", 30.0 } }) as Task<object>;
                Assert.IsNotNull(call);
                var seen = false;
                for (var i = 0; i < 20; i++)
                {
                    UnityEngine.InputSystem.InputSystem.Update();
                    var released = seen && PlayerInput.VirtualKeysPressed().Count == 0;
                    seen |= PlayerInput.VirtualKeysPressed().Count > 0;
                    PlayerBridge.CompleteFrameWaiters();
                    if (released) break;
                }
                Assert.IsFalse(call.IsCompleted, "still in its 30 settle frames");
                var release = PlayerInput.Run(new Dictionary<string, object> { { "action", "release_all" } }) as Task<object>;
                Assert.IsNotNull(release);
                for (var i = 0; i < 10 && !(call.IsCompleted && release.IsCompleted); i++) Frame();
                Assert.IsTrue(call.IsCompleted && release.IsCompleted);
                var r = (Dictionary<string, object>)call.Result;
                Assert.AreEqual("INPUT_RELEASED", r["code"]);
                StringAssert.Contains("settle frames", (string)r["error"]);
                var press = (Dictionary<string, object>)((List<object>)r["presses"]).Single();
                Assert.IsFalse(press.ContainsKey("sessionReleased"), "the press was complete: " + MiniJSON.Serialize(press));
                StringAssert.Contains("release_all", (string)r["hint"]);

                // A bridge stop in the middle of a hold: named, and there is no release_all reply to wait for.
                var hold = PlayerInput.Run(new Dictionary<string, object> { { "action", "key_press" }, { "key", "w" }, { "holdFrames", 60.0 }, { "settleFrames", 0.0 } }) as Task<object>;
                Assert.IsNotNull(hold);
                for (var i = 0; i < 3; i++) Frame();
                PlayerInput.EndSession();
                for (var i = 0; i < 5 && !hold.IsCompleted; i++) Frame();
                Assert.IsTrue(hold.IsCompleted);
                r = (Dictionary<string, object>)hold.Result;
                Assert.AreEqual("INPUT_RELEASED", r["code"]);
                StringAssert.Contains("a bridge stop", (string)r["error"]);
                StringAssert.DoesNotContain("release_all's reply", (string)r["hint"]);
                Assert.AreEqual(true, ((Dictionary<string, object>)((List<object>)r["presses"]).Single())["sessionReleased"]);
            }
            finally { EndInput(); }
        }

        // ─── A virtual device game code removed ───────────────────────

        private static void RemoveVirtual(string name) =>
            UnityEngine.InputSystem.InputSystem.RemoveDevice(UnityEngine.InputSystem.InputSystem.devices.Single(d => d.name == name));

        private static bool Present(string name) => UnityEngine.InputSystem.InputSystem.devices.Any(d => d.name == name);

        /// <summary>
        /// Game code removed one virtual device while the other holds input: a call that only releases (keys_set {keys:[]},
        /// key_up, mouse_up) needs no device added and runs; the next call, with nothing held, adds the device again.
        /// </summary>
        [Test]
        public void DeviceRemoved_ACallThatOnlyReleases_StillRuns()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            var keyDown = new Dictionary<string, object> { { "action", "key_down" }, { "key", "w" }, { "settleFrames", 0.0 } };
            try
            {
                Assert.AreEqual(true, RunFrames(keyDown)["ok"]);
                RemoveVirtual("UnityMCPMouse");
                var r = RunFrames(new Dictionary<string, object> { { "action", "keys_set" }, { "keys", List() }, { "settleFrames", 0.0 } });
                Assert.AreEqual(true, r["ok"], MiniJSON.Serialize(r));
                CollectionAssert.IsEmpty(HeldKeys(r));

                // Nothing held: the next call adds the virtual mouse again.
                Assert.AreEqual(true, RunFrames(keyDown)["ok"]);
                Assert.IsTrue(Present("UnityMCPMouse"));
                RemoveVirtual("UnityMCPMouse");
                r = RunFrames(new Dictionary<string, object> { { "action", "key_up" }, { "key", "w" }, { "settleFrames", 0.0 } });
                Assert.AreEqual(true, r["ok"], MiniJSON.Serialize(r));
                CollectionAssert.IsEmpty(PlayerInput.VirtualKeysPressed());

                // The other way round: the keyboard removed while a mouse button is held.
                Assert.AreEqual(true, RunFrames(new Dictionary<string, object> { { "action", "mouse_down" }, { "x", 40.0 }, { "y", 30.0 }, { "allowOutside", true }, { "settleFrames", 0.0 } })["ok"]);
                RemoveVirtual("UnityMCPKeyboard");
                r = RunFrames(new Dictionary<string, object> { { "action", "mouse_up" }, { "settleFrames", 0.0 } });
                Assert.AreEqual(true, r["ok"], MiniJSON.Serialize(r));
                Assert.IsFalse(Virtual<UnityEngine.InputSystem.Mouse>("UnityMCPMouse").leftButton.isPressed);
            }
            finally { EndInput(); }
        }

        /// <summary>
        /// Game code removed the virtual keyboard while it held W: W went with it. The session no longer counts it as held
        /// (removedWhileHeld, reported once), so release_all without removing the devices, and every later call, go on.
        /// </summary>
        [Test]
        public void DeviceRemoved_WhileItHeldInput_TheInputGoesWithIt()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            try
            {
                Assert.AreEqual(true, RunFrames(new Dictionary<string, object> { { "action", "key_down" }, { "key", "w" }, { "settleFrames", 0.0 } })["ok"]);
                RemoveVirtual("UnityMCPKeyboard");
                var r = RunFrames(new Dictionary<string, object> { { "action", "release_all" }, { "removeDevices", false } });
                CollectionAssert.IsEmpty(HeldKeys(r), MiniJSON.Serialize(r));
                var removed = (Dictionary<string, object>)((List<object>)r["removedWhileHeld"]).Single();
                Assert.AreEqual("UnityMCPKeyboard", removed["device"]);
                CollectionAssert.AreEqual(new object[] { "W" }, (List<object>)removed["held"]);
                Assert.AreEqual(true, RunFrames(new Dictionary<string, object> { { "action", "key_down" }, { "key", "d" }, { "settleFrames", 0.0 } })["ok"], "the next call adds the keyboard again");
                CollectionAssert.AreEqual(new[] { PlayerInput.KeyValue("d") }, PlayerInput.VirtualKeysPressed());

                // Without release_all: the next call runs, and says once what went with the device.
                RemoveVirtual("UnityMCPKeyboard");
                r = RunFrames(new Dictionary<string, object> { { "action", "mouse_move" }, { "x", 10.0 }, { "y", 10.0 }, { "settleFrames", 0.0 } });
                Assert.AreEqual(true, r["ok"], MiniJSON.Serialize(r));
                CollectionAssert.IsEmpty(HeldKeys(r));
                CollectionAssert.AreEqual(new object[] { "D" }, (List<object>)((Dictionary<string, object>)((List<object>)r["removedWhileHeld"]).Single())["held"]);
                var status = (Dictionary<string, object>)PlayerInput.Run(new Dictionary<string, object> { { "action", "status" } });
                Assert.IsFalse(status.ContainsKey("removedWhileHeld"), "reported once");
            }
            finally { EndInput(); }
        }

        /// <summary>
        /// A call that needs a virtual device game code removed: refused while input is held on the other one (INPUT_HELD,
        /// naming what releases that input — adding a device re-resolves the game's bindings under it), and while only
        /// another call runs it is INPUT_BUSY (retryable): the same call runs once that one has answered.
        /// </summary>
        [Test]
        public void DeviceRemoved_ACallThatNeedsIt_WaitsUntilNothingIsHeld()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            var keyDown = new Dictionary<string, object> { { "action", "key_down" }, { "key", "w" }, { "settleFrames", 0.0 } };
            try
            {
                Assert.AreEqual(true, RunFrames(new Dictionary<string, object> { { "action", "mouse_down" }, { "x", 40.0 }, { "y", 30.0 }, { "allowOutside", true }, { "settleFrames", 0.0 } })["ok"]);
                RemoveVirtual("UnityMCPKeyboard");
                var r = PlayerInput.Run(keyDown) as Dictionary<string, object>;
                Assert.IsNotNull(r, "refused at once");
                Assert.AreEqual("INPUT_HELD", r["code"]);
                Assert.AreEqual(0, r["eventsQueued"]);
                StringAssert.Contains("UnityMCPKeyboard", (string)r["error"]);
                StringAssert.Contains("mouse_up", (string)r["hint"]);
                StringAssert.DoesNotContain("key_up", (string)r["hint"], "nothing is held on the keyboard");
                Assert.IsFalse(Present("UnityMCPKeyboard"), "not added under the held button");
                Assert.AreEqual(true, RunFrames(new Dictionary<string, object> { { "action", "mouse_up" }, { "settleFrames", 0.0 } })["ok"]);

                // Nothing held, a mouse call running: busy, not held.
                var move = PlayerInput.Run(new Dictionary<string, object> { { "action", "mouse_move" }, { "x", 10.0 }, { "y", 10.0 }, { "settleFrames", 20.0 } }) as Task<object>;
                Assert.IsNotNull(move);
                Frame();
                if (Present("UnityMCPKeyboard")) RemoveVirtual("UnityMCPKeyboard");
                r = PlayerInput.Run(keyDown) as Dictionary<string, object>;
                Assert.IsNotNull(r, "refused at once");
                Assert.AreEqual("INPUT_BUSY", r["code"], MiniJSON.Serialize(r));
                Assert.AreEqual(true, r["retryable"]);
                Assert.AreEqual("mouse_move", ((Dictionary<string, object>)r["running"])["action"]);
                RunFrames(move, out _);
                Assert.AreEqual(true, RunFrames(keyDown)["ok"], "the same call runs once mouse_move has answered");
                Assert.IsTrue(Present("UnityMCPKeyboard"));
            }
            finally { EndInput(); }
        }

        /// <summary>
        /// A call that only releases, aimed at the virtual device game code removed while the other one holds input (or runs a
        /// call): the input it held went with the device, so the call answers ok with nothing queued and says so — it never
        /// adds the device again under the other device's input.
        /// </summary>
        [Test]
        public void DeviceRemoved_AReleaseOnTheRemovedDevice_AnswersOkWithNothingQueued()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            var mouseDown = new Dictionary<string, object> { { "action", "mouse_down" }, { "x", 40.0 }, { "y", 30.0 }, { "allowOutside", true }, { "settleFrames", 0.0 } };
            var keyDown = new Dictionary<string, object> { { "action", "key_down" }, { "key", "w" }, { "settleFrames", 0.0 } };
            Dictionary<string, object> NoOp(Dictionary<string, object> args)
            {
                var r = PlayerInput.Run(args) as Dictionary<string, object>;
                Assert.IsNotNull(r, $"{args["action"]} answers at once: there is nothing to queue");
                Assert.AreEqual(true, r["ok"], MiniJSON.Serialize(r));
                Assert.AreEqual(args["action"], r["action"]);
                Assert.IsFalse(r.ContainsKey("code"), MiniJSON.Serialize(r));
                Assert.AreEqual(0, r["eventsQueued"]);
                StringAssert.Contains("went with", (string)r["note"]);
                return r;
            }
            try
            {
                // The keyboard removed under W while the mouse holds Left.
                Assert.AreEqual(true, RunFrames(mouseDown)["ok"]);
                Assert.AreEqual(true, RunFrames(keyDown)["ok"]);
                RemoveVirtual("UnityMCPKeyboard");
                var r = NoOp(new Dictionary<string, object> { { "action", "key_up" }, { "key", "w" }, { "settleFrames", 0.0 } });
                CollectionAssert.AreEqual(new object[] { "W" }, (List<object>)((Dictionary<string, object>)((List<object>)r["removedWhileHeld"]).Single())["held"]);
                CollectionAssert.IsEmpty(HeldKeys(r));
                CollectionAssert.AreEqual(new object[] { "Left" }, (List<object>)((Dictionary<string, object>)r["held"])["mouseButtons"], "the other device's input is untouched");
                Assert.IsFalse(Present("UnityMCPKeyboard"), "not added again under the held button");
                r = NoOp(new Dictionary<string, object> { { "action", "keys_set" }, { "keys", List() }, { "settleFrames", 0.0 } });
                Assert.IsFalse(r.ContainsKey("removedWhileHeld"), "reported once");
                Assert.IsFalse(Present("UnityMCPKeyboard"));
                Assert.IsTrue(Virtual<UnityEngine.InputSystem.Mouse>("UnityMCPMouse").leftButton.isPressed);
                Assert.AreEqual(true, RunFrames(new Dictionary<string, object> { { "action", "mouse_up" }, { "settleFrames", 0.0 } })["ok"]);

                // The mouse removed under Left while the keyboard holds W.
                Assert.AreEqual(true, RunFrames(keyDown)["ok"], "nothing held: the keyboard is added again");
                Assert.AreEqual(true, RunFrames(mouseDown)["ok"]);
                RemoveVirtual("UnityMCPMouse");
                r = NoOp(new Dictionary<string, object> { { "action", "mouse_up" }, { "settleFrames", 0.0 } });
                CollectionAssert.AreEqual(new object[] { "Left" }, (List<object>)((Dictionary<string, object>)((List<object>)r["removedWhileHeld"]).Single())["held"]);
                CollectionAssert.AreEqual(new object[] { "W" }, HeldKeys(r));
                Assert.IsFalse(Present("UnityMCPMouse"), "not added again under the held key");
                Assert.AreEqual(true, RunFrames(new Dictionary<string, object> { { "action", "key_up" }, { "key", "w" }, { "settleFrames", 0.0 } })["ok"]);

                // Nothing held, a mouse call running: the release has nothing to wait for either.
                Assert.AreEqual(true, RunFrames(keyDown)["ok"]);
                Assert.AreEqual(true, RunFrames(new Dictionary<string, object> { { "action", "key_up" }, { "key", "w" }, { "settleFrames", 0.0 } })["ok"]);
                var move = PlayerInput.Run(new Dictionary<string, object> { { "action", "mouse_move" }, { "x", 10.0 }, { "y", 10.0 }, { "settleFrames", 20.0 } }) as Task<object>;
                Assert.IsNotNull(move);
                Frame();
                RemoveVirtual("UnityMCPKeyboard");
                NoOp(new Dictionary<string, object> { { "action", "key_up" }, { "key", "w" }, { "settleFrames", 0.0 } });
                Assert.IsFalse(Present("UnityMCPKeyboard"), "not added while mouse_move runs");
                Assert.AreEqual(true, ((Dictionary<string, object>)RunFrames(move, out _))["ok"]);
            }
            finally { EndInput(); }
        }

        // ─── heldFrames: what the game read, in every stop path ───────

        /// <summary>
        /// Runs a call frame by frame as a player does (PlayerInput.TestFrame from frame 1000: edit mode advances none): the
        /// input update, then <paramref name="drain"/> (commands and game code the bridge runs before the call's frame waits),
        /// then the game's read of the frame — <paramref name="held"/>, counted as a per-frame game journal counts it — then the
        /// call's frame waits. A press's heldFrames must equal that count, however it ended.
        /// </summary>
        private static Dictionary<string, object> Journal(Dictionary<string, object> args, Func<bool> held, out int read, Action<int> drain = null)
        {
            RequireInputBackend();
            PlayerInput.TestFrame = 1000;
            var call = PlayerInput.Run(args) as Task<object>;
            Assert.IsNotNull(call, $"{args["action"]} runs over frames");
            read = 0;
            for (var frame = 1; frame <= 600 && !call.IsCompleted; frame++)
            {
                PlayerInput.TestFrame = 1000 + frame;
                UnityEngine.InputSystem.InputSystem.Update();
                drain?.Invoke(frame);
                if (held()) read++;
                PlayerBridge.CompleteFrameWaiters();
            }
            Assert.IsTrue(call.IsCompleted, "the call ended");
            Assert.IsFalse(call.IsFaulted, call.Exception?.GetBaseException().Message);
            return (Dictionary<string, object>)call.Result;
        }

        private static bool WHeld() => UnityEngine.InputSystem.InputSystem.devices.OfType<UnityEngine.InputSystem.Keyboard>().Any(k => k.name == "UnityMCPKeyboard" && k.wKey.isPressed);

        private static bool LeftHeld() => UnityEngine.InputSystem.InputSystem.devices.OfType<UnityEngine.InputSystem.Mouse>().Any(m => m.name == "UnityMCPMouse" && m.leftButton.isPressed);

        private static Dictionary<string, object> OnlyPress(Dictionary<string, object> r) => (Dictionary<string, object>)((List<object>)r["presses"]).Single();

        private static Dictionary<string, object> KeyPressW(int frames = 60) => new Dictionary<string, object> { { "action", "key_press" }, { "key", "w" }, { "holdFrames", (double)frames }, { "settleFrames", 0.0 } };

        private static Dictionary<string, object> ClickHold(int frames = 60) => new Dictionary<string, object>
        {
            { "action", "mouse_click" }, { "x", 40.0 }, { "y", 30.0 }, { "allowOutside", true }, { "holdFrames", (double)frames }, { "settleFrames", 0.0 }
        };

        /// <summary>A completed press, and one game code reset or removed: the frames the game read it, exactly.</summary>
        [Test]
        public void HeldFrames_CompletedOrResetOrRemoved_AreTheFramesTheGameReadIt()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            var up = new UnityEngine.InputSystem.InputAction("McpHoldUp", UnityEngine.InputSystem.InputActionType.Button, "<Keyboard>/w");
            try
            {
                var r = Journal(KeyPressW(5), WHeld, out var read);
                Assert.AreEqual(true, r["ok"]);
                Assert.AreEqual(5, read);
                Assert.AreEqual(read, OnlyPress(r)["heldFrames"], "key_press, completed");
                r = Journal(ClickHold(4), LeftHeld, out read);
                Assert.AreEqual(true, r["ok"]);
                Assert.AreEqual(4, read);
                Assert.AreEqual(read, OnlyPress(r)["heldFrames"], "mouse_click, completed");

                // Game code resets the keyboard: the game reads W released in that very frame.
                r = Journal(KeyPressW(), WHeld, out read, frame => { if (frame == 6) UnityEngine.InputSystem.InputSystem.ResetDevice(Virtual<UnityEngine.InputSystem.Keyboard>("UnityMCPKeyboard")); });
                Assert.AreEqual("INPUT_OVERRIDDEN", r["code"]);
                Assert.AreEqual(5, read);
                Assert.AreEqual(read, OnlyPress(r)["heldFrames"], "overridden by a reset");
                Assert.AreEqual(1006, OnlyPress(r)["interruptedAt"]);

                // Game code removes the keyboard (an action bound to it re-resolves too): the input went with it in that frame.
                up.Enable();
                r = Journal(KeyPressW(), WHeld, out read, frame => { if (frame == 6) RemoveVirtual("UnityMCPKeyboard"); });
                Assert.AreEqual("INPUT_OVERRIDDEN", r["code"]);
                Assert.AreEqual(5, read);
                Assert.AreEqual(read, OnlyPress(r)["heldFrames"], "the device removed");
            }
            finally
            {
                up.Dispose();
                EndInput();
            }
        }

        /// <summary>
        /// Game code removing the held virtual device is reported as such (cause deviceRemoved): the input went with it, the
        /// device reads nothing (readback []), and nothing is left for the call to release — not as a re-resolve of bindings
        /// "although the device still reads" it.
        /// </summary>
        [Test]
        public void Overridden_TheHeldDeviceRemoved_HasItsOwnCauseAndWording()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            // An action bound to the keyboard: removing it re-resolves the action's bindings too.
            var up = new UnityEngine.InputSystem.InputAction("McpHoldUp", UnityEngine.InputSystem.InputActionType.Button, "<Keyboard>/w");
            try
            {
                up.Enable();
                var r = Journal(KeyPressW(), WHeld, out _, frame => { if (frame == 6) RemoveVirtual("UnityMCPKeyboard"); });
                Assert.AreEqual("INPUT_OVERRIDDEN", r["code"]);
                var overridden = (Dictionary<string, object>)r["overridden"];
                Assert.AreEqual("deviceRemoved", overridden["cause"], MiniJSON.Serialize(overridden));
                Assert.AreEqual(1006, overridden["frame"]);
                CollectionAssert.AreEqual(new object[] { "W" }, (List<object>)overridden["expected"]);
                Assert.IsInstanceOf<List<object>>(overridden["readback"], "a list like every readback");
                CollectionAssert.IsEmpty((List<object>)overridden["readback"], "the device is gone");
                var error = (string)r["error"];
                StringAssert.Contains("UnityMCPKeyboard was removed at frame 1006", error);
                StringAssert.Contains("went with", error);
                StringAssert.DoesNotContain("re-resolved", error);
                StringAssert.DoesNotContain("still reads", error);
                StringAssert.DoesNotContain("released what it pressed", error, "nothing was left to release");
                CollectionAssert.IsEmpty(HeldKeys(r));
                Assert.AreEqual(true, OnlyPress(r)["overridden"]);
            }
            finally
            {
                up.Dispose();
                EndInput();
            }
        }

        /// <summary>
        /// release_all in the middle of a key_press queues the release in its frame: the game still reads W there, and
        /// heldFrames counts that frame.
        /// </summary>
        [Test]
        public void HeldFrames_ReleaseAllMidKeyPress_CountsTheFrameItQueuedTheReleaseIn()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            try
            {
                var r = Journal(KeyPressW(), WHeld, out var read, ReleaseAllAt6);
                Assert.AreEqual("INPUT_RELEASED", r["code"]);
                Assert.AreEqual(6, read, "the game read W up to the frame release_all queued its release in");
                Assert.AreEqual(read, OnlyPress(r)["heldFrames"], "key_press: " + MiniJSON.Serialize(OnlyPress(r)));
                Assert.AreEqual(1006, OnlyPress(r)["interruptedAt"]);
            }
            finally { EndInput(); }
        }

        [Test]
        public void HeldFrames_ReleaseAllMidKeysSetStep_CountsTheFrameItQueuedTheReleaseIn()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            try
            {
                var r = Journal(new Dictionary<string, object>
                {
                    { "action", "keys_set" }, { "steps", List(Step(List("w"), "holdFrames", 60), Step(List("d"))) }, { "settleFrames", 0.0 }
                }, WHeld, out var read, ReleaseAllAt6);
                Assert.AreEqual("INPUT_RELEASED", r["code"]);
                Assert.AreEqual(6, read);
                var step = (Dictionary<string, object>)((List<object>)r["steps"]).Single();
                Assert.AreEqual(read, step["heldFrames"], "keys_set step: " + MiniJSON.Serialize(step));
            }
            finally { EndInput(); }
        }

        [Test]
        public void HeldFrames_ReleaseAllMidClick_CountsTheFrameItQueuedTheReleaseIn()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            try
            {
                // The click moves first (frame 1000) and presses in frame 1001.
                var r = Journal(ClickHold(), LeftHeld, out var read, ReleaseAllAt6);
                Assert.AreEqual("INPUT_RELEASED", r["code"]);
                Assert.AreEqual(5, read);
                Assert.AreEqual(read, OnlyPress(r)["heldFrames"], "mouse_click: " + MiniJSON.Serialize(OnlyPress(r)));
            }
            finally { EndInput(); }
        }

        /// <summary>
        /// The INPUT_RELEASED reply is written in the frame release_all queued its release: the session holds nothing any more,
        /// while devices[] still reads the key and button until the next input update — the hint says so.
        /// </summary>
        [Test]
        public void Released_InReleaseAllsFrame_TheHintExplainsWhatDevicesStillShow()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            try
            {
                var r = Journal(KeyPressW(), WHeld, out _, ReleaseAllAt6);
                Assert.AreEqual("INPUT_RELEASED", r["code"]);
                CollectionAssert.IsEmpty(HeldKeys(r));
                var keyboard = ((List<object>)r["devices"]).Cast<Dictionary<string, object>>().Single(d => (string)d["name"] == "UnityMCPKeyboard");
                CollectionAssert.AreEqual(new object[] { "W" }, (List<object>)keyboard["pressed"], "read before the next input update");
                StringAssert.Contains("devices[]", (string)r["hint"], "the hint says why devices[] still shows W: " + r["hint"]);
                Assert.IsTrue(s_Release.IsCompleted);
                Assert.AreEqual(true, ((Dictionary<string, object>)s_Release.Result)["ok"]);

                r = Journal(ClickHold(), LeftHeld, out _, ReleaseAllAt6);
                Assert.AreEqual("INPUT_RELEASED", r["code"]);
                CollectionAssert.IsEmpty((List<object>)((Dictionary<string, object>)r["held"])["mouseButtons"]);
                StringAssert.Contains("devices[]", (string)r["hint"]);

                // A bridge stop removes the devices at once: nothing left to explain.
                r = Journal(KeyPressW(), WHeld, out _, frame => { if (frame == 6) PlayerInput.EndSession(); });
                Assert.AreEqual("INPUT_RELEASED", r["code"]);
                StringAssert.DoesNotContain("devices[]", (string)r["hint"]);
            }
            finally { EndInput(); }
        }

        private static Task<object> s_Release;

        /// <summary>release_all sent in frame 6, before the call's frame waits (the bridge drains commands first).</summary>
        private static void ReleaseAllAt6(int frame)
        {
            if (frame == 6) s_Release = PlayerInput.Run(new Dictionary<string, object> { { "action", "release_all" } }) as Task<object>;
        }

        /// <summary>
        /// The game's bindings re-resolving (a gamepad plugged in) while the virtual keyboard still holds W: the game read W in
        /// that frame, and heldFrames counts it.
        /// </summary>
        [Test]
        public void HeldFrames_ReResolve_CountsTheFrameTheDeviceStillHeldIt()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            // An action a gamepad can use: one plugged in re-resolves its bindings.
            var jump = new UnityEngine.InputSystem.InputAction("McpHoldJump", UnityEngine.InputSystem.InputActionType.Button, "<Gamepad>/buttonSouth");
            UnityEngine.InputSystem.InputDevice gamepad = null;
            try
            {
                jump.Enable();
                var r = Journal(KeyPressW(), WHeld, out var read, frame => { if (frame == 6) gamepad = UnityEngine.InputSystem.InputSystem.AddDevice<UnityEngine.InputSystem.Gamepad>("McpHoldGamepad"); });
                Assert.AreEqual("INPUT_OVERRIDDEN", r["code"], MiniJSON.Serialize(r));
                Assert.AreEqual("bindingsReResolved", ((Dictionary<string, object>)r["overridden"])["cause"]);
                Assert.AreEqual(6, read, "the device still read W in the frame of the re-resolve");
                Assert.AreEqual(read, OnlyPress(r)["heldFrames"], "re-resolve: " + MiniJSON.Serialize(OnlyPress(r)));
                Assert.AreEqual(1006, OnlyPress(r)["interruptedAt"]);
            }
            finally
            {
                jump.Dispose();
                if (gamepad != null && gamepad.added) UnityEngine.InputSystem.InputSystem.RemoveDevice(gamepad);
                EndInput();
            }
        }

        /// <summary>
        /// Another keyboard became current in frame 6's input update; the virtual keyboard still held W there (actions bound to
        /// every keyboard read it until the call's release), and heldFrames counts that frame.
        /// </summary>
        [Test]
        public void HeldFrames_Takeover_CountsTheFrameTheDeviceStillHeldIt()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            try
            {
                var r = Journal(KeyPressW(), WHeld, out var read, frame => { if (frame == 6) PlayerInput.TakeoverLog.Observe("keyboard", "McpHoldPhysicalKeyboard", false, true, 1006, 0); });
                Assert.AreEqual("INPUT_INTERRUPTED", r["code"], MiniJSON.Serialize(r));
                Assert.AreEqual(6, read);
                Assert.AreEqual(read, OnlyPress(r)["heldFrames"], "takeover: " + MiniJSON.Serialize(OnlyPress(r)));
                Assert.AreEqual(1006, OnlyPress(r)["interruptedAt"]);
            }
            finally { EndInput(); }
        }

        /// <summary>A bridge stop removes the virtual devices at once: the game reads nothing in that frame, which is not counted.</summary>
        [Test]
        public void HeldFrames_BridgeStop_EndsInTheFrameBefore()
        {
            if (!PlayerInput.Available) Assert.Ignore("No Input System package in this project.");
            try
            {
                var r = Journal(KeyPressW(), WHeld, out var read, frame => { if (frame == 6) PlayerInput.EndSession(); });
                Assert.AreEqual("INPUT_RELEASED", r["code"]);
                Assert.AreEqual(5, read);
                Assert.AreEqual(read, OnlyPress(r)["heldFrames"], "bridge stop: " + MiniJSON.Serialize(OnlyPress(r)));
            }
            finally { EndInput(); }
        }
#endif

        // ─── Reply timing ──────────────────────────────────────────────

        [Test]
        public void ReplyTiming_IsSplicedIntoTheSerializedFrame()
        {
            Assert.AreEqual("{\"id\":\"1\",\"timing\":{\"runMs\":1}}", PlayerReplyTiming.AppendMember("{\"id\":\"1\"}", "timing", "{\"runMs\":1}"));
            Assert.AreEqual("{\"timing\":{}}", PlayerReplyTiming.AppendMember("{}", "timing", "{}"));
            Assert.AreEqual("[1]", PlayerReplyTiming.AppendMember("[1]", "timing", "{}"), "not an object: unchanged");

            var t = PlayerReplyTiming.Json(3.456, 33.333, 0.123, 100, 102, 1, 12.345678);
            Assert.AreEqual(3.46, t["queuedMs"]);
            Assert.AreEqual(2, t["frames"]);
            Assert.AreEqual(1, t["settleFrames"]);
            Assert.AreEqual(12.3457, t["startRealtime"]);
            var never = PlayerReplyTiming.Json(-1, -1, 0.5, -1, -1, -1, -1);
            CollectionAssert.AreEquivalent(new[] { "serializeMs" }, never.Keys, "a command never picked up reports only what happened");
            Assert.IsTrue(t.Values.All(v => v is double || v is int), "numbers only");

            Assert.AreEqual(3, PlayerReplyTiming.RequestedSettleFrames(new Dictionary<string, object> { { "settleFrames", 3L } }));
            Assert.AreEqual(-1, PlayerReplyTiming.RequestedSettleFrames(new Dictionary<string, object> { { "settleFrames", "3" } }));
            Assert.AreEqual(-1, PlayerReplyTiming.RequestedSettleFrames(null));
        }

        [Test]
        public void RunCommandAsync_ReplyCarriesTimingForResultsAndErrors()
        {
            Func<Dictionary<string, object>, object> reportsSettle = _ =>
            {
                PlayerBridge.CurrentCall.SettleFrames = 5;
                return new Dictionary<string, object> { { "ok", true } };
            };
            Func<Dictionary<string, object>, object> throws = _ => throw new PlayerCommandException("INVALID_ARGS", "bad");
            var cases = new[]
            {
                (handler: reportsSettle, args: new Dictionary<string, object> { { "settleFrames", 2L } }, settle: 5),
                (handler: (Func<Dictionary<string, object>, object>)(_ => 1), args: new Dictionary<string, object> { { "settleFrames", 2L } }, settle: 2),
                (handler: throws, args: new Dictionary<string, object>(), settle: -1)
            };
            foreach (var c in cases)
            {
                var reply = Task.Run(() => PlayerBridge.RunCommandAsync("9", c.handler, false, c.args, 30000, CancellationToken.None));
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!reply.IsCompleted && DateTime.UtcNow < deadline)
                {
                    PlayerBridge.DrainMainThreadQueue();
                    Thread.Sleep(5);
                }
                Assert.IsTrue(reply.IsCompleted, "the reply was produced");
                var msg = MiniJSON.Deserialize(reply.Result) as Dictionary<string, object>;
                Assert.IsNotNull(msg, reply.Result);
                Assert.AreEqual("9", msg["id"]);
                var timing = (Dictionary<string, object>)msg["timing"];
                foreach (var key in new[] { "queuedMs", "runMs", "serializeMs", "startFrame", "endFrame", "frames", "startRealtime" })
                    Assert.IsTrue(timing.ContainsKey(key), $"{key} in {reply.Result}");
                Assert.GreaterOrEqual(Convert.ToDouble(timing["queuedMs"]), 0);
                Assert.AreEqual(0L, Convert.ToInt64(timing["frames"]), "answered in the frame it was picked up");
                if (c.settle >= 0) Assert.AreEqual((long)c.settle, Convert.ToInt64(timing["settleFrames"]));
                else Assert.IsFalse(timing.ContainsKey("settleFrames"));
                // MiniJSON reads an integer as int, a larger one as long.
                Assert.IsTrue(timing.Values.All(v => v is double || v is long || v is int), "numbers only");
            }
        }
    }
}

#endif
