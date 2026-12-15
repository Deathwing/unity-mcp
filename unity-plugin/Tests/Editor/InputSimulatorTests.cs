// InputSimulatorTests — the pure held-input bookkeeping behind simulate_input:
// what is held, what release_all / a replay's end releases, and that gamepad
// triggers move the trigger axes instead of D-pad bits.

#if UNITY_EDITOR

using System;
using System.Linq;

using NUnit.Framework;

using UnityEngine;

namespace UnityMCP.Tests
{
    public class InputSimulatorTests
    {
        [Test]
        public void StallMessage_ExplainsTheFocusPauseOnlyForABackgroundEditor()
        {
            var off = InputSimActivity.StallMessage(false, false, false, 5);
            Assert.That(off, Does.Contain("Run In Background off").And.Contain("Application.runInBackground = false; Application.runInBackground = true"));
            Assert.That(InputSimActivity.StallMessage(false, false, true, 5), Does.Contain("Run In Background is on now"));
            Assert.That(InputSimActivity.StallMessage(false, true, false, 5), Does.Not.Contain("Run In Background"));
            Assert.That(InputSimActivity.StallMessage(true, false, false, 5), Does.StartWith("play mode is paused"));
        }

        private static InputKeyNames.GamepadControl Pad(string name)
        {
            Assert.IsTrue(InputKeyNames.TryResolveGamepadControl(name, out var c, out _), name);
            return c;
        }

        [Test]
        public void PressTwoKeys_ReleaseAll_ReleasesBoth()
        {
            var s = new InputHeldState();
            s.SetKey(15, true);
            s.SetKey(20, true);
            Assert.AreEqual(SimDevices.Keyboard, s.Holding);

            var plan = s.TakeReleasePlan();
            CollectionAssert.AreEqual(new[] { 15, 20 }, plan.Keys);
            Assert.AreEqual(SimDevices.Keyboard, plan.Devices);
            Assert.AreEqual(2, plan.Count);
            Assert.AreEqual(0, s.Keys.Count);
            Assert.AreEqual(SimDevices.None, s.Holding);

            var again = s.TakeReleasePlan();
            Assert.AreEqual(SimDevices.None, again.Devices, "nothing left to release");
            Assert.AreEqual(0, again.Count);
        }

        [Test]
        public void ReleasingOneKey_KeepsTheOther()
        {
            var s = new InputHeldState();
            s.SetKey(1, true);
            s.SetKey(2, true);
            s.SetKey(1, false);
            CollectionAssert.AreEquivalent(new[] { 2 }, s.Keys);
        }

        [Test]
        public void ReleaseAll_CoversMouseTouchAndGamepad()
        {
            var s = new InputHeldState();
            s.SetMouseButton(0, true);
            s.SetMouseButton(1, true);
            s.TouchDown(3, new Vector2(10, 20));
            s.ApplyGamepadControl(Pad("south"), true);
            s.SetStick(true, new Vector2(0, 1));
            s.SetTrigger(false, 0.5f);
            Assert.AreEqual(SimDevices.Mouse | SimDevices.Touchscreen | SimDevices.Gamepad, s.Holding);

            var plan = s.TakeReleasePlan();
            Assert.AreEqual(SimDevices.Mouse | SimDevices.Touchscreen | SimDevices.Gamepad, plan.Devices);
            Assert.AreEqual(3, plan.MouseButtons);
            Assert.AreEqual(3, plan.Touches.Single().Key);
            Assert.IsTrue(plan.Gamepad);
            Assert.AreEqual(2 + 1 + 3, plan.Count, "2 mouse buttons + 1 touch + (south, left stick, right trigger)");
            Assert.AreEqual(0, s.MouseButtons);
            Assert.AreEqual(0, s.Touches.Count);
            Assert.IsTrue(s.PadNeutral);
        }

        [Test]
        public void ReleasingSomeDevices_LeavesTheOthersHeld()
        {
            var s = new InputHeldState();
            s.SetKey(5, true);
            s.SetMouseButton(0, true);
            var plan = s.TakeReleasePlan(SimDevices.Keyboard);
            Assert.AreEqual(SimDevices.Keyboard, plan.Devices);
            Assert.AreEqual(0, s.Keys.Count);
            Assert.IsTrue(s.IsMouseButtonDown(0), "the mouse was not part of the release");
        }

        [Test]
        public void ReplayEnd_ReleasesTheDevicesItDrove_EvenWithNothingTracked()
        {
            var s = new InputHeldState();
            s.SetMouseButton(0, true); // held by an earlier action, not by the replay
            s.MarkExternallyDriven(SimDevices.Keyboard | SimDevices.Gamepad);
            Assert.AreEqual(SimDevices.Keyboard | SimDevices.Gamepad | SimDevices.Mouse, s.Holding);

            // Replay end: release exactly the devices the replay mapped onto.
            var plan = s.TakeReleasePlan(SimDevices.Keyboard | SimDevices.Gamepad);
            Assert.AreEqual(SimDevices.Keyboard | SimDevices.Gamepad, plan.Devices,
                "replay-driven devices get a neutral state although the tracker never saw what the trace pressed");
            Assert.AreEqual(SimDevices.None, s.ExternallyDriven & (SimDevices.Keyboard | SimDevices.Gamepad));
            Assert.IsTrue(s.IsMouseButtonDown(0));

            // release_all afterwards still releases the rest.
            var all = s.TakeReleasePlan();
            Assert.AreEqual(SimDevices.Mouse, all.Devices);
            Assert.AreEqual(SimDevices.None, s.Holding);
        }

        [Test]
        public void ReplayCancel_ThenReleaseAll_ReleasesEverything()
        {
            var s = new InputHeldState();
            s.SetKey(7, true);
            s.MarkExternallyDriven(SimDevices.Touchscreen);
            var plan = s.TakeReleasePlan();
            Assert.AreEqual(SimDevices.Keyboard | SimDevices.Touchscreen, plan.Devices);
            Assert.AreEqual(SimDevices.None, s.Holding);
            Assert.AreEqual(SimDevices.None, s.ExternallyDriven);
        }

        [TestCase("lt", true)]
        [TestCase("l2", true)]
        [TestCase("rt", false)]
        [TestCase("rightTrigger", false)]
        public void TriggerPress_MovesTheAxis_NotTheDpad(string name, bool left)
        {
            var s = new InputHeldState();
            s.ApplyGamepadControl(Pad(name), true);
            Assert.AreEqual(0u, s.PadButtons, "a trigger press must not set any buttons bit (bit 0/1 = DpadUp/DpadDown)");
            Assert.AreEqual(left ? 1f : 0f, s.LeftTrigger);
            Assert.AreEqual(left ? 0f : 1f, s.RightTrigger);
            Assert.IsFalse(s.IsPadButtonDown(0));
            Assert.IsFalse(s.IsPadButtonDown(1));

            s.ApplyGamepadControl(Pad(name), false);
            Assert.IsTrue(s.PadNeutral);
        }

        [Test]
        public void ButtonPress_SetsOnlyItsBit()
        {
            var s = new InputHeldState();
            s.ApplyGamepadControl(Pad("start"), true);
            Assert.AreEqual(1u << 12, s.PadButtons);
            s.ApplyGamepadControl(Pad("start"), false);
            Assert.AreEqual(0u, s.PadButtons);
        }

        [TestCase(32)]
        [TestCase(33)]
        [TestCase(-1)]
        public void PadButtonBitsOutOfRange_Throw(int bit)
        {
            var s = new InputHeldState();
            Assert.Throws<ArgumentOutOfRangeException>(() => s.SetPadButton(bit, true));
            Assert.AreEqual(0u, s.PadButtons);
        }

        [Test]
        public void StickAndTrigger_AreClamped()
        {
            var s = new InputHeldState();
            s.SetStick(false, new Vector2(3, 4));
            Assert.AreEqual(1f, s.RightStick.magnitude, 1e-4);
            s.SetTrigger(true, 2f);
            Assert.AreEqual(1f, s.LeftTrigger);
        }
    }
}

#endif
