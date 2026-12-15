// InputKeyNamesTests — key / mouse button / gamepad control name resolution
// for simulate_input (aliases, separators, did-you-mean).

#if UNITY_EDITOR

using System;
using System.Linq;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class InputKeyNamesTests
    {
        private static string Key(string given) => InputKeyNames.ResolveKey(given, InputKeyNames.KnownKeyNames, out _);

        [TestCase("space", "Space")]
        [TestCase("SPACE", "Space")]
        [TestCase("leftCtrl", "LeftCtrl")]
        [TestCase("left_ctrl", "LeftCtrl")]
        [TestCase("Left Ctrl", "LeftCtrl")]
        [TestCase("left-shift", "LeftShift")]
        [TestCase("f5", "F5")]
        [TestCase("upArrow", "UpArrow")]
        [TestCase("a", "A")]
        [TestCase("Z", "Z")]
        [TestCase("digit1", "Digit1")]
        [TestCase("numpadEnter", "NumpadEnter")]
        public void EnumNames_AreCaseAndSeparatorInsensitive(string given, string expected)
        {
            Assert.AreEqual(expected, Key(given));
        }

        [TestCase("ctrl", "LeftCtrl")]
        [TestCase("control", "LeftCtrl")]
        [TestCase("rctrl", "RightCtrl")]
        [TestCase("shift", "LeftShift")]
        [TestCase("alt", "LeftAlt")]
        [TestCase("altgr", "RightAlt")]
        [TestCase("cmd", "LeftMeta")]
        [TestCase("win", "LeftMeta")]
        [TestCase("enter", "Enter")]
        [TestCase("return", "Enter")]
        [TestCase("esc", "Escape")]
        [TestCase("up", "UpArrow")]
        [TestCase("down", "DownArrow")]
        [TestCase("left", "LeftArrow")]
        [TestCase("right", "RightArrow")]
        [TestCase("del", "Delete")]
        [TestCase("pgup", "PageUp")]
        [TestCase("pgdn", "PageDown")]
        [TestCase("1", "Digit1")]
        [TestCase("0", "Digit0")]
        [TestCase("num5", "Numpad5")]
        [TestCase("kp0", "Numpad0")]
        [TestCase("/", "Slash")]
        [TestCase("-", "Minus")]
        [TestCase(".", "Period")]
        [TestCase(" ", "Space")]
        [TestCase("`", "Backquote")]
        public void Aliases_Resolve(string given, string expected)
        {
            Assert.AreEqual(expected, Key(given));
        }

        [TestCase("spcae", "Space")]
        [TestCase("escpae", "Escape")]
        [TestCase("lefctrl", "LeftCtrl")]
        [TestCase("backspac", "Backspace")]
        public void Typos_SuggestTheIntendedKey(string given, string expected)
        {
            var resolved = InputKeyNames.ResolveKey(given, InputKeyNames.KnownKeyNames, out var suggestion);
            Assert.IsNull(resolved, "a typo must not silently resolve");
            Assert.AreEqual(expected, suggestion);
        }

        [Test]
        public void Garbage_ResolvesToNull()
        {
            Assert.IsNull(InputKeyNames.ResolveKey("qqqqqqqqqqqq", InputKeyNames.KnownKeyNames, out _));
            Assert.IsNull(InputKeyNames.ResolveKey("", InputKeyNames.KnownKeyNames, out _));
            Assert.IsNull(InputKeyNames.ResolveKey(null, InputKeyNames.KnownKeyNames, out _));
        }

        [Test]
        public void AliasPointingAtMissingEnumName_DoesNotResolve()
        {
            // An older Key enum without LeftMeta: the alias must not invent it.
            Assert.IsNull(InputKeyNames.ResolveKey("cmd", new[] { "Space", "A" }, out _));
        }

        [Test]
        public void KnownNamesAndAliasTargets_ExistInTheLiveKeyEnum()
        {
            var keyType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("UnityEngine.InputSystem.Key", false))
                .FirstOrDefault(t => t != null);
            if (keyType == null)
            {
                Assert.Pass("com.unity.inputsystem not installed — nothing to cross-check.");
                return;
            }
            var live = Enum.GetNames(keyType);
            foreach (var n in InputKeyNames.KnownKeyNames)
                CollectionAssert.Contains(live, n, $"KnownKeyNames lists '{n}' which the installed Key enum lacks");
            foreach (var alias in new[] { "ctrl", "cmd", "esc", "enter", "up", "1", "/", "num7", "pgup", "altgr" })
                Assert.IsNotNull(InputKeyNames.ResolveKey(alias, live, out _), $"alias '{alias}' must resolve against the live enum");
        }

        [TestCase('a', "A", false)]
        [TestCase('Q', "Q", true)]
        [TestCase('7', "Digit7", false)]
        [TestCase('!', "Digit1", true)]
        [TestCase(' ', "Space", false)]
        [TestCase('?', "Slash", true)]
        [TestCase('_', "Minus", true)]
        [TestCase('\n', "Enter", false)]
        public void CharToKey_UsLayout(char c, string key, bool shift)
        {
            Assert.IsTrue(InputKeyNames.TryCharToKey(c, out var k, out var s));
            Assert.AreEqual(key, k);
            Assert.AreEqual(shift, s);
        }

        [Test]
        public void CharToKey_NonAscii_IsTextOnly()
        {
            Assert.IsFalse(InputKeyNames.TryCharToKey('é', out _, out _));
            Assert.IsFalse(InputKeyNames.TryCharToKey('日', out _, out _));
        }

        [TestCase(null, "Left")]
        [TestCase("left", "Left")]
        [TestCase("RIGHT", "Right")]
        [TestCase("middle", "Middle")]
        [TestCase("primary", "Left")]
        [TestCase("mouse4", "Back")]
        [TestCase("forward", "Forward")]
        public void MouseButtons_Resolve(string given, string expected)
        {
            Assert.AreEqual(expected, InputKeyNames.ResolveMouseButton(given, out _));
        }

        [Test]
        public void MouseButton_TypoSuggests()
        {
            Assert.IsNull(InputKeyNames.ResolveMouseButton("rigth", out var s));
            Assert.AreEqual("right", s);
        }

        [TestCase("a", "South")]
        [TestCase("cross", "South")]
        [TestCase("buttonSouth", "South")]
        [TestCase("b", "East")]
        [TestCase("triangle", "North")]
        [TestCase("lb", "LeftShoulder")]
        [TestCase("r2", "RightTrigger")]
        [TestCase("l3", "LeftStick")]
        [TestCase("up", "DpadUp")]
        [TestCase("dpad_left", "DpadLeft")]
        [TestCase("start", "Start")]
        [TestCase("options", "Start")]
        [TestCase("view", "Select")]
        public void GamepadButtons_Resolve(string given, string expected)
        {
            Assert.AreEqual(expected, InputKeyNames.ResolveGamepadButton(given, out _));
        }

        [Test]
        public void GamepadButton_TypoSuggests()
        {
            Assert.IsNull(InputKeyNames.ResolveGamepadButton("leftshoulderr", out var s));
            Assert.AreEqual("LeftShoulder", s);
            Assert.IsNull(InputKeyNames.ResolveGamepadButton("trianglee", out var s2));
            Assert.AreEqual("North", s2);
        }

        [TestCase("left", "left")]
        [TestCase("leftStick", "left")]
        [TestCase("RS", "right")]
        [TestCase("rightTrigger", "right")]
        [TestCase("middle", null)]
        public void Sides_Resolve(string given, string expected)
        {
            Assert.AreEqual(expected, InputKeyNames.ResolveSide(given));
        }

        [Test]
        public void Normalize_KeepsLonePunctuation()
        {
            Assert.AreEqual("-", InputKeyNames.Normalize("-"));
            Assert.AreEqual(" ", InputKeyNames.Normalize(" "));
            Assert.AreEqual("leftctrl", InputKeyNames.Normalize("Left_Ctrl"));
        }

        // ─── Gamepad control mapping (trigger regression) ──────────────

        [TestCase("lt", true)]
        [TestCase("l2", true)]
        [TestCase("leftTrigger", true)]
        [TestCase("LeftTrigger", true)]
        [TestCase("left_trigger", true)]
        [TestCase("ltrigger", true)]
        [TestCase("zl", true)]
        [TestCase("rt", false)]
        [TestCase("r2", false)]
        [TestCase("rightTrigger", false)]
        [TestCase("right_trigger", false)]
        [TestCase("zr", false)]
        public void Triggers_MapToTriggerAxis_NeverADpadBit(string given, bool left)
        {
            Assert.IsTrue(InputKeyNames.TryResolveGamepadControl(given, out var c, out _), given);
            Assert.AreEqual(InputKeyNames.GamepadControlKind.TriggerAxis, c.Kind, $"'{given}' must drive the trigger axis, not a GamepadState.buttons bit (32/33 would wrap onto DpadUp/DpadDown)");
            Assert.AreEqual(left, c.Left);
        }

        [TestCase("a", 6)]
        [TestCase("south", 6)]
        [TestCase("up", 0)]
        [TestCase("dpadDown", 1)]
        [TestCase("lb", 10)]
        [TestCase("r3", 9)]
        [TestCase("select", 13)]
        public void Buttons_MapToTheirBit(string given, int bit)
        {
            Assert.IsTrue(InputKeyNames.TryResolveGamepadControl(given, out var c, out _), given);
            Assert.AreEqual(InputKeyNames.GamepadControlKind.ButtonBit, c.Kind);
            Assert.AreEqual(bit, c.Bit);
        }

        [Test]
        public void NoGamepadButton_MapsToAShiftOf32OrMore()
        {
            var seenBits = new System.Collections.Generic.HashSet<int>();
            foreach (var name in InputKeyNames.GamepadButtonNames)
            {
                Assert.IsTrue(InputKeyNames.TryMapGamepadControl(name, out var c), name);
                if (c.Kind == InputKeyNames.GamepadControlKind.TriggerAxis)
                {
                    Assert.That(name, Is.EqualTo("LeftTrigger").Or.EqualTo("RightTrigger"));
                    continue;
                }
                Assert.That(c.Bit, Is.InRange(0, 31), name);
                Assert.IsTrue(seenBits.Add(c.Bit), $"{name}: bit {c.Bit} is used twice");
            }
            foreach (var kv in InputKeyNames.GamepadButtonBits) Assert.That(kv.Value, Is.InRange(0, 31), kv.Key);
            Assert.IsFalse(InputKeyNames.TryMapGamepadControl("Nope", out _));
        }

        [Test]
        public void GamepadButtonBits_MatchTheInputSystemEnum()
        {
            var t = Type.GetType("UnityEngine.InputSystem.LowLevel.GamepadButton, Unity.InputSystem");
            if (t == null) Assert.Ignore("com.unity.inputsystem is not installed.");
            foreach (var kv in InputKeyNames.GamepadButtonBits)
                Assert.AreEqual(Convert.ToInt32(Enum.Parse(t, kv.Key)), kv.Value, kv.Key);
            // Every enum value that is not a bit (≥ 32) must be driven as a trigger axis.
            foreach (var name in Enum.GetNames(t))
            {
                var value = Convert.ToInt32(Enum.Parse(t, name));
                if (value < 32) continue;
                var canonical = InputKeyNames.ResolveGamepadButton(name, out _);
                Assert.IsNotNull(canonical, name);
                Assert.IsTrue(InputKeyNames.TryMapGamepadControl(canonical, out var c), name);
                Assert.AreEqual(InputKeyNames.GamepadControlKind.TriggerAxis, c.Kind, $"GamepadButton.{name} = {value} is not a buttons bit");
            }
        }
    }
}

#endif
