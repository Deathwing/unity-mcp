#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;
#if UNITY_MCP_HAS_INPUTSYSTEM && ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using PlayerInput = UnityMCP.Runtime.PlayerInput;
#endif

namespace UnityMCP.Tests
{
    public class PlayerInputIdleTests
    {
        [Test]
        public void OnlyKeyPressAcceptsAnExplicitBooleanGuard()
        {
            foreach (var value in new object[] { null, "true", 1, new Map() })
                Assert.Throws<PlayerCommandException>(() => PlayerInputParams.Validate("key_press", new Map { ["requireIdle"] = value }));
            var args = new Map { ["requireIdle"] = true };
            Assert.DoesNotThrow(() => PlayerInputParams.Validate("key_press", args));
            Assert.Throws<PlayerCommandException>(() => PlayerInputParams.Validate("key_down", args));
            Assert.Throws<PlayerCommandException>(() => PlayerInputParams.Validate("status", args));
        }

#if UNITY_MCP_HAS_INPUTSYSTEM && ENABLE_INPUT_SYSTEM
        static Map Guarded() => new Map {
            ["action"] = "key_press", ["key"] = "w", ["requireIdle"] = true,
            ["holdFrames"] = 2, ["releaseAfterMs"] = 4000
        };

        [TearDown]
        public void Clean()
        {
            PlayerBridge.CancelFrameWaiters();
            PlayerInput.TestFrame = null;
            PlayerInput.EndSession();
            PlayerInput.TakeoverLog.ReleasedAll();
            PlayerInput.TakeoverLog.ResetBaseline();
        }

        static Map Finish(object result)
        {
            var task = result as Task<object>;
            Assert.IsNotNull(task, MiniJSON.Serialize(result as Map));
            for (int i = 0; i < 30 && !task.IsCompleted; i++)
            {
                PlayerInput.TestFrame = (PlayerInput.TestFrame ?? 0) + 1;
                InputSystem.Update();
                PlayerBridge.CompleteFrameWaiters();
            }
            Assert.IsTrue(task.IsCompleted);
            return (Map)task.Result;
        }

        static void Refused(string code)
        {
            int before = PlayerInput.ReleaseAfterMs;
            var result = (Map)PlayerInput.Run(Guarded());
            Assert.AreEqual(false, result["ok"]);
            Assert.AreEqual(false, result["idleAtStart"]);
            Assert.AreEqual(code, result["code"]);
            Assert.AreEqual(0, result["eventsQueued"]);
            Assert.AreEqual(before, PlayerInput.ReleaseAfterMs);
        }

        [Test]
        public void IdlePressAcknowledgesBothEdgesAndLeavesNoKeyHeld()
        {
            PlayerInput.TestFrame = 0;
            var result = Finish(PlayerInput.Run(Guarded()));
            Assert.AreEqual(true, result["idleAtStart"]);
            Assert.AreEqual(true, result["ok"]);
            Assert.AreEqual("observed", result["outcome"]);
            Assert.AreEqual(2, result["eventsQueued"]);
            var checks = ((List<object>)result["checks"]).Cast<Map>().ToArray();
            CollectionAssert.AreEqual(new[] { "pressed", "released" }, checks.Select(c => c["check"]));
            Assert.IsTrue(checks.All(c => (bool)c["observed"]));
            CollectionAssert.IsEmpty(PlayerInput.VirtualKeysPressed());
        }

        [Test]
        public void ExistingKeySurvivesRefusalEvenWhenItIsTheRequestedKey()
        {
            PlayerInput.TestFrame = 0;
            Finish(PlayerInput.Run(new Map { ["action"] = "key_down", ["key"] = "w" }));
            Refused("INPUT_HELD");
            InputSystem.Update();
            CollectionAssert.AreEqual(new[] { (int)Key.W }, PlayerInput.VirtualKeysPressed());
            var plain = Finish(PlayerInput.Run(new Map { ["action"] = "key_press", ["key"] = "a" }));
            Assert.IsFalse(plain.ContainsKey("idleAtStart"));
            CollectionAssert.AreEqual(new[] { (int)Key.W }, PlayerInput.VirtualKeysPressed());
        }

        [Test]
        public void PendingMouseCallAndSettledHoldAreBothProtected()
        {
            PlayerInput.TestFrame = 0;
            var down = PlayerInput.Run(new Map { ["action"] = "mouse_down", ["button"] = "left", ["allowOutside"] = true });
            Refused("INPUT_BUSY");
            Finish(down);
            Refused("INPUT_HELD");
            InputSystem.Update();
            Assert.IsTrue(InputSystem.devices.OfType<Mouse>().Single(m => m.name == "UnityMCPMouse").leftButton.isPressed);
        }

        [Test]
        public void AnalogControlBelowButtonThresholdIsHeld()
        {
            PlayerInput.TestFrame = 0;
            var down = PlayerInput.Run(new Map { ["action"] = "gamepad", ["trigger"] = "rt", ["value"] = .1, ["mode"] = "down" });
            Refused("INPUT_BUSY");
            var receipt = Finish(down);
            Assert.AreEqual("observed", receipt["outcome"]);
            CollectionAssert.IsEmpty((List<object>)receipt["runningCalls"]);
            Refused("INPUT_HELD");
            var pad = InputSystem.devices.OfType<Gamepad>().Single(p => p.name == "UnityMCPGamepad");
            Assert.AreEqual(.1f, pad.rightTrigger.ReadValue());
            var up = PlayerInput.Run(new Map { ["action"] = "gamepad", ["trigger"] = "rt", ["mode"] = "up" });
            Refused("INPUT_BUSY");
            Assert.AreEqual("observed", Finish(up)["outcome"]);
            Assert.AreEqual(true, Finish(PlayerInput.Run(Guarded()))["idleAtStart"]);
        }

        [Test]
        public void ExternalDeviceStateAndLostDeviceFailClosed()
        {
            PlayerInput.TestFrame = 0;
            Finish(PlayerInput.Run(Guarded()));
            var keyboard = InputSystem.devices.OfType<Keyboard>().Single(k => k.name == "UnityMCPKeyboard");
            InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.D));
            InputSystem.Update();
            Refused("INPUT_HELD");
            InputSystem.RemoveDevice(keyboard);
            Refused("INPUT_IDLE_UNKNOWN");
            Assert.IsFalse(InputSystem.devices.Any(d => d.name == "UnityMCPKeyboard"));
        }
#endif
    }
}
#endif
