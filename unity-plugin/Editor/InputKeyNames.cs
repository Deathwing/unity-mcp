// InputKeyNames — pure name resolution for simulate_input: keyboard keys,
// mouse buttons and gamepad controls.
//
// Accepts the Input System enum names case-insensitively ("leftCtrl",
// "LEFTCTRL", "left_ctrl", "Left Ctrl"), plus the aliases agents naturally
// type ("ctrl", "esc", "enter", "up", "1", "/", "cmd", "a"/"cross" for the
// south face button …). Unknown names fail with a did-you-mean.
//
// Pure: works on candidate name lists, never on the Input System types, so it
// compiles (and is unit-tested) whether or not com.unity.inputsystem is
// installed. The live enum is consulted by InputSimulator.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace UnityMCP
{
    internal static class InputKeyNames
    {
        /// <summary>
        /// UnityEngine.InputSystem.Key names (Input System 1.x) — used when the
        /// package is absent (validation/listing) and by tests. Aliased enum
        /// members (AltGr, LeftWindows, LeftCommand, …) are covered by Aliases.
        /// </summary>
        public static readonly string[] KnownKeyNames =
        {
            "Space", "Enter", "Tab", "Backquote", "Quote", "Semicolon", "Comma", "Period", "Slash", "Backslash",
            "LeftBracket", "RightBracket", "Minus", "Equals",
            "A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M", "N", "O", "P", "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z",
            "Digit1", "Digit2", "Digit3", "Digit4", "Digit5", "Digit6", "Digit7", "Digit8", "Digit9", "Digit0",
            "LeftShift", "RightShift", "LeftAlt", "RightAlt", "LeftCtrl", "RightCtrl", "LeftMeta", "RightMeta",
            "ContextMenu", "Escape", "LeftArrow", "RightArrow", "UpArrow", "DownArrow", "Backspace",
            "PageDown", "PageUp", "Home", "End", "Insert", "Delete", "CapsLock", "NumLock", "PrintScreen", "ScrollLock", "Pause",
            "NumpadEnter", "NumpadDivide", "NumpadMultiply", "NumpadPlus", "NumpadMinus", "NumpadPeriod", "NumpadEquals",
            "Numpad0", "Numpad1", "Numpad2", "Numpad3", "Numpad4", "Numpad5", "Numpad6", "Numpad7", "Numpad8", "Numpad9",
            "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
            "OEM1", "OEM2", "OEM3", "OEM4", "OEM5"
        };

        /// <summary>Normalized alias (see <see cref="Normalize"/>) → canonical Key name.</summary>
        private static readonly Dictionary<string, string> KeyAliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "ctrl", "LeftCtrl" }, { "control", "LeftCtrl" }, { "lctrl", "LeftCtrl" }, { "leftcontrol", "LeftCtrl" },
            { "rctrl", "RightCtrl" }, { "rightcontrol", "RightCtrl" },
            { "shift", "LeftShift" }, { "lshift", "LeftShift" }, { "rshift", "RightShift" },
            { "alt", "LeftAlt" }, { "lalt", "LeftAlt" }, { "option", "LeftAlt" }, { "opt", "LeftAlt" },
            { "ralt", "RightAlt" }, { "altgr", "RightAlt" },
            { "meta", "LeftMeta" }, { "cmd", "LeftMeta" }, { "command", "LeftMeta" }, { "win", "LeftMeta" }, { "windows", "LeftMeta" },
            { "super", "LeftMeta" }, { "leftwindows", "LeftMeta" }, { "leftcommand", "LeftMeta" }, { "leftapple", "LeftMeta" },
            { "rightwindows", "RightMeta" }, { "rightcommand", "RightMeta" }, { "rightapple", "RightMeta" }, { "rcmd", "RightMeta" },
            { "return", "Enter" }, { "esc", "Escape" }, { "spacebar", "Space" }, { "bksp", "Backspace" }, { "backspc", "Backspace" },
            { "del", "Delete" }, { "ins", "Insert" }, { "pgup", "PageUp" }, { "pgdn", "PageDown" }, { "pgdown", "PageDown" },
            { "up", "UpArrow" }, { "down", "DownArrow" }, { "left", "LeftArrow" }, { "right", "RightArrow" },
            { "arrowup", "UpArrow" }, { "arrowdown", "DownArrow" }, { "arrowleft", "LeftArrow" }, { "arrowright", "RightArrow" },
            { "menu", "ContextMenu" }, { "apps", "ContextMenu" }, { "caps", "CapsLock" }, { "prtsc", "PrintScreen" }, { "printscr", "PrintScreen" },
            { "break", "Pause" },
            { "-", "Minus" }, { "=", "Equals" }, { "[", "LeftBracket" }, { "]", "RightBracket" }, { ";", "Semicolon" },
            { "'", "Quote" }, { ",", "Comma" }, { ".", "Period" }, { "/", "Slash" }, { "\\", "Backslash" }, { "`", "Backquote" },
            { " ", "Space" }, { "dash", "Minus" }, { "hyphen", "Minus" }, { "plus", "Equals" }, { "tilde", "Backquote" }, { "grave", "Backquote" },
            { "numpadadd", "NumpadPlus" }, { "numpadsubtract", "NumpadMinus" }, { "numpaddecimal", "NumpadPeriod" },
            { "kpenter", "NumpadEnter" }
        };

        // ─── Keys ──────────────────────────────────────────────────────

        /// <summary>
        /// Lower-case, separators removed ("Left_Ctrl" → "leftctrl"); a lone
        /// punctuation/space character is kept as-is so "-" and " " stay keys.
        /// </summary>
        public static string Normalize(string s)
        {
            if (s == null) return "";
            if (s.Length == 1) return s.ToLowerInvariant();
            var t = s.Trim();
            if (t.Length == 1) return t.ToLowerInvariant();
            var sb = new StringBuilder(t.Length);
            foreach (var c in t)
            {
                if (c == '_' || c == '-' || c == ' ' || c == '.' || c == '/') continue;
                sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        /// <summary>
        /// Resolve a user-supplied key name against <paramref name="candidates"/>
        /// (the live Key enum names). Returns the canonical candidate, or null
        /// with <paramref name="suggestion"/> set to the closest valid name.
        /// </summary>
        public static string ResolveKey(string given, IEnumerable<string> candidates, out string suggestion)
        {
            suggestion = null;
            var names = (candidates ?? KnownKeyNames).Where(n => !string.IsNullOrEmpty(n) && n != "None" && n != "IMESelected").ToList();
            if (string.IsNullOrEmpty(given)) return null;

            var norm = Normalize(given);
            if (norm.Length == 0) return null;

            // 1. Enum name, case/separator-insensitive.
            foreach (var n in names)
                if (Normalize(n) == norm) return n;

            // 2. Alias table.
            if (KeyAliases.TryGetValue(norm, out var aliased))
                return Pick(names, aliased);

            // 3. Digits "0".."9" → Digit0..; "num5"/"kp5"/"numpad5" → Numpad5; "f5" is an enum name already.
            if (norm.Length == 1 && char.IsDigit(norm[0])) return Pick(names, "Digit" + norm);
            if ((norm.StartsWith("num", StringComparison.Ordinal) || norm.StartsWith("kp", StringComparison.Ordinal)) && char.IsDigit(norm[norm.Length - 1]))
            {
                var digits = new string(norm.Where(char.IsDigit).ToArray());
                if (digits.Length == 1) return Pick(names, "Numpad" + digits);
            }

            // 4. Did you mean — over enum names and alias spellings. One- and
            // two-letter names ("A", "F1", "up") are left out: StringSuggest's
            // substring rule would match them inside almost any typo.
            var pool = names.Where(n => n.Length >= 3).Concat(KeyAliases.Keys.Where(k => k.Length >= 3)).ToList();
            var closest = StringSuggest.Closest(given, pool);
            if (closest != null && KeyAliases.TryGetValue(closest, out var viaAlias)) closest = viaAlias;
            suggestion = closest;
            return null;
        }

        private static string Pick(List<string> names, string canonical)
        {
            foreach (var n in names)
                if (string.Equals(n, canonical, StringComparison.OrdinalIgnoreCase)) return n;
            return null;
        }

        /// <summary>
        /// US-layout key for a character typed by type_text: the key name and
        /// whether Shift is held. False for characters with no key (they are
        /// still delivered as text events).
        /// </summary>
        public static bool TryCharToKey(char c, out string key, out bool shift)
        {
            shift = false;
            key = null;
            if (c >= 'a' && c <= 'z') { key = char.ToUpperInvariant(c).ToString(); return true; }
            if (c >= 'A' && c <= 'Z') { key = c.ToString(); shift = true; return true; }
            if (c >= '0' && c <= '9') { key = "Digit" + c; return true; }
            switch (c)
            {
                case ' ': key = "Space"; return true;
                case '\n': case '\r': key = "Enter"; return true;
                case '\t': key = "Tab"; return true;
                case '\b': key = "Backspace"; return true;
                case '-': key = "Minus"; return true;
                case '_': key = "Minus"; shift = true; return true;
                case '=': key = "Equals"; return true;
                case '+': key = "Equals"; shift = true; return true;
                case '[': key = "LeftBracket"; return true;
                case '{': key = "LeftBracket"; shift = true; return true;
                case ']': key = "RightBracket"; return true;
                case '}': key = "RightBracket"; shift = true; return true;
                case ';': key = "Semicolon"; return true;
                case ':': key = "Semicolon"; shift = true; return true;
                case '\'': key = "Quote"; return true;
                case '"': key = "Quote"; shift = true; return true;
                case ',': key = "Comma"; return true;
                case '<': key = "Comma"; shift = true; return true;
                case '.': key = "Period"; return true;
                case '>': key = "Period"; shift = true; return true;
                case '/': key = "Slash"; return true;
                case '?': key = "Slash"; shift = true; return true;
                case '\\': key = "Backslash"; return true;
                case '|': key = "Backslash"; shift = true; return true;
                case '`': key = "Backquote"; return true;
                case '~': key = "Backquote"; shift = true; return true;
                case '!': key = "Digit1"; shift = true; return true;
                case '@': key = "Digit2"; shift = true; return true;
                case '#': key = "Digit3"; shift = true; return true;
                case '$': key = "Digit4"; shift = true; return true;
                case '%': key = "Digit5"; shift = true; return true;
                case '^': key = "Digit6"; shift = true; return true;
                case '&': key = "Digit7"; shift = true; return true;
                case '*': key = "Digit8"; shift = true; return true;
                case '(': key = "Digit9"; shift = true; return true;
                case ')': key = "Digit0"; shift = true; return true;
            }
            return false;
        }

        // ─── Mouse buttons ─────────────────────────────────────────────

        public static readonly string[] MouseButtonNames = { "Left", "Right", "Middle", "Forward", "Back" };

        public static string ResolveMouseButton(string given, out string suggestion)
        {
            suggestion = null;
            var norm = Normalize(string.IsNullOrEmpty(given) ? "left" : given);
            switch (norm)
            {
                case "left": case "primary": case "lmb": case "0": return "Left";
                case "right": case "secondary": case "rmb": case "1": return "Right";
                case "middle": case "wheel": case "mmb": case "2": return "Middle";
                case "forward": case "x2": case "mouse5": return "Forward";
                case "back": case "x1": case "mouse4": return "Back";
            }
            suggestion = StringSuggest.Closest(given, MouseButtonNames.Select(n => n.ToLowerInvariant()));
            return null;
        }

        // ─── Gamepad ───────────────────────────────────────────────────

        /// <summary>Canonical gamepad button names accepted (GamepadButton enum names).</summary>
        public static readonly string[] GamepadButtonNames =
        {
            "South", "East", "West", "North", "DpadUp", "DpadDown", "DpadLeft", "DpadRight",
            "LeftShoulder", "RightShoulder", "LeftTrigger", "RightTrigger", "LeftStick", "RightStick", "Start", "Select"
        };

        private static readonly Dictionary<string, string> GamepadAliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "a", "South" }, { "cross", "South" }, { "buttonsouth", "South" }, { "jump", "South" },
            { "b", "East" }, { "circle", "East" }, { "buttoneast", "East" },
            { "x", "West" }, { "square", "West" }, { "buttonwest", "West" },
            { "y", "North" }, { "triangle", "North" }, { "buttonnorth", "North" },
            { "up", "DpadUp" }, { "down", "DpadDown" }, { "left", "DpadLeft" }, { "right", "DpadRight" },
            { "dup", "DpadUp" }, { "ddown", "DpadDown" }, { "dleft", "DpadLeft" }, { "dright", "DpadRight" },
            { "lb", "LeftShoulder" }, { "l1", "LeftShoulder" }, { "leftbumper", "LeftShoulder" },
            { "rb", "RightShoulder" }, { "r1", "RightShoulder" }, { "rightbumper", "RightShoulder" },
            { "lt", "LeftTrigger" }, { "l2", "LeftTrigger" }, { "rt", "RightTrigger" }, { "r2", "RightTrigger" },
            { "ltrigger", "LeftTrigger" }, { "rtrigger", "RightTrigger" }, { "zl", "LeftTrigger" }, { "zr", "RightTrigger" },
            { "l3", "LeftStick" }, { "leftstickpress", "LeftStick" }, { "leftstickbutton", "LeftStick" }, { "ls", "LeftStick" },
            { "r3", "RightStick" }, { "rightstickpress", "RightStick" }, { "rightstickbutton", "RightStick" }, { "rs", "RightStick" },
            { "menu", "Start" }, { "options", "Start" }, { "pause", "Start" },
            { "back", "Select" }, { "view", "Select" }, { "share", "Select" }
        };

        public static string ResolveGamepadButton(string given, out string suggestion)
        {
            suggestion = null;
            if (string.IsNullOrEmpty(given)) return null;
            var norm = Normalize(given);
            foreach (var n in GamepadButtonNames)
                if (Normalize(n) == norm) return n;
            if (GamepadAliases.TryGetValue(norm, out var a)) return a;
            var closest = StringSuggest.Closest(given, GamepadButtonNames.Concat(GamepadAliases.Keys.Where(k => k.Length > 2)));
            if (closest != null && GamepadAliases.TryGetValue(closest, out var viaAlias)) closest = viaAlias;
            suggestion = closest;
            return null;
        }

        /// <summary>
        /// Bit index in GamepadState.buttons for each canonical button that IS
        /// a bit (UnityEngine.InputSystem.LowLevel.GamepadButton values).
        /// LeftTrigger/RightTrigger are deliberately absent: their enum values
        /// (32/33) are not bits — GamepadState.WithButton would compute
        /// 1U &lt;&lt; 32 == 1U (C# masks the shift count), i.e. press DpadUp/DpadDown.
        /// The triggers are the leftTrigger/rightTrigger axes.
        /// </summary>
        public static readonly Dictionary<string, int> GamepadButtonBits = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            { "DpadUp", 0 }, { "DpadDown", 1 }, { "DpadLeft", 2 }, { "DpadRight", 3 },
            { "North", 4 }, { "East", 5 }, { "South", 6 }, { "West", 7 },
            { "LeftStick", 8 }, { "RightStick", 9 }, { "LeftShoulder", 10 }, { "RightShoulder", 11 },
            { "Start", 12 }, { "Select", 13 }
        };

        internal enum GamepadControlKind { ButtonBit, TriggerAxis }

        /// <summary>How a canonical gamepad button name is driven on GamepadState.</summary>
        internal struct GamepadControl
        {
            public string Canonical;
            public GamepadControlKind Kind;
            /// <summary>Bit in GamepadState.buttons (ButtonBit only; always 0..31).</summary>
            public int Bit;
            /// <summary>Left trigger (TriggerAxis only).</summary>
            public bool Left;
        }

        /// <summary>
        /// Map a canonical gamepad button (from <see cref="ResolveGamepadButton"/>)
        /// to a button bit or a trigger axis. False for names that are neither.
        /// </summary>
        public static bool TryMapGamepadControl(string canonical, out GamepadControl control)
        {
            control = default;
            if (string.IsNullOrEmpty(canonical)) return false;
            if (canonical == "LeftTrigger" || canonical == "RightTrigger")
            {
                control = new GamepadControl { Canonical = canonical, Kind = GamepadControlKind.TriggerAxis, Left = canonical == "LeftTrigger" };
                return true;
            }
            if (GamepadButtonBits.TryGetValue(canonical, out var bit) && bit >= 0 && bit < 32)
            {
                control = new GamepadControl { Canonical = canonical, Kind = GamepadControlKind.ButtonBit, Bit = bit };
                return true;
            }
            return false;
        }

        /// <summary>User-supplied name → button bit or trigger axis (resolve + map); null canonical with a suggestion when unknown.</summary>
        public static bool TryResolveGamepadControl(string given, out GamepadControl control, out string suggestion)
        {
            control = default;
            var canonical = ResolveGamepadButton(given, out suggestion);
            return canonical != null && TryMapGamepadControl(canonical, out control);
        }

        /// <summary>"left"/"leftStick"/"ls" → "left"; "right"/"rightStick"/"rs" → "right"; else null.</summary>
        public static string ResolveSide(string given)
        {
            var norm = Normalize(given);
            switch (norm)
            {
                case "left": case "leftstick": case "ls": case "l": case "lefttrigger": case "lt": case "l2": return "left";
                case "right": case "rightstick": case "rs": case "r": case "righttrigger": case "rt": case "r2": return "right";
            }
            return null;
        }
    }
}

#endif
