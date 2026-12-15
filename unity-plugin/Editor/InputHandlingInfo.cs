// InputHandlingInfo — what input stack the project runs, and therefore what
// simulate_input can and cannot reach.
//
// Simulated input is injected into the Input System (com.unity.inputsystem)
// as device state events. The legacy Input Manager (UnityEngine.Input) reads
// the OS directly and has no injection API, so game code polling
// Input.GetKey / Input.mousePosition / GetAxis — and StandaloneInputModule,
// OnMouseDown — never sees simulated input. This class reports the
// configured Player Settings value (activeInputHandler: 0 legacy, 1 Input
// System, 2 both — needs an editor restart to take effect) and the EFFECTIVE
// state (ENABLE_INPUT_SYSTEM / ENABLE_LEGACY_INPUT_MANAGER compile defines),
// plus plain-language works / does-not-work lists. Compiles everywhere.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;

namespace UnityMCP
{
    internal static class InputHandlingInfo
    {
        /// <summary>Player Settings "Active Input Handling": legacy | inputSystem | both | unknown.</summary>
        public static string ConfiguredHandler()
        {
            try
            {
                var ps = Unsupported.GetSerializedAssetInterfaceSingleton("PlayerSettings");
                if (ps == null) return "unknown";
                using (var so = new SerializedObject(ps))
                {
                    var prop = so.FindProperty("activeInputHandler");
                    if (prop == null) return "unknown";
                    return HandlerName(prop.intValue);
                }
            }
            catch { return "unknown"; }
        }

        public static string HandlerName(int value)
        {
            switch (value)
            {
                case 0: return "legacy";
                case 1: return "inputSystem";
                case 2: return "both";
                default: return "unknown";
            }
        }

        public static bool InputSystemBackendEnabled
        {
            get
            {
#if ENABLE_INPUT_SYSTEM
                return true;
#else
                return false;
#endif
            }
        }

        public static bool LegacyInputEnabled
        {
            get
            {
#if ENABLE_LEGACY_INPUT_MANAGER
                return true;
#else
                return false;
#endif
            }
        }

        /// <summary>Installed com.unity.inputsystem version, or null when the package is absent.</summary>
        public static string InputSystemPackageVersion()
        {
            try
            {
                var asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Unity.InputSystem");
                if (asm == null) return null;
                var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(asm);
                return info != null ? info.version : "unknown";
            }
            catch { return null; }
        }

        /// <summary>
        /// Can simulate_input inject at all? Requires Unity 6, the package and
        /// the Input System backend enabled; <paramref name="reason"/> says why not.
        /// </summary>
        public static bool CanSimulate(out string reason, out string suggestion)
        {
            reason = null;
            suggestion = null;
#if !UNITY_6000_0_OR_NEWER
            reason = "simulate_input needs Unity 6 (6000.0+); this editor is older.";
            suggestion = "Use ui_interact click (direct EventSystem dispatch, no Input System needed) or run_command to drive game code.";
            return false;
#elif !UNITY_MCP_HAS_INPUTSYSTEM
            reason = "The Input System package (com.unity.inputsystem) is not installed, and the legacy Input Manager (UnityEngine.Input) cannot be injected into — game code reading Input.GetKey / Input.mousePosition can never see simulated input.";
            suggestion = "Install com.unity.inputsystem (manage_packages add) and set Player Settings > Active Input Handling to 'Both' or 'Input System Package' (editor restart), or use ui_interact click for uGUI buttons, or run_command to call game code directly.";
            return false;
#else
            if (!InputSystemBackendEnabled)
            {
                reason = $"Active Input Handling is '{ConfiguredHandler()}' and the Input System backend is not enabled in this editor session (ENABLE_INPUT_SYSTEM is undefined), so injected Input System events would not reach the game.";
                suggestion = "Set Player Settings > Active Input Handling to 'Both' or 'Input System Package (New)' and restart the editor; meanwhile ui_interact click works through the EventSystem.";
                return false;
            }
            return true;
#endif
        }

        /// <summary>Full report for simulate_input status / errors.</summary>
        public static Dictionary<string, object> Describe()
        {
            var configured = ConfiguredHandler();
            var version = InputSystemPackageVersion();
            var can = CanSimulate(out var reason, out var suggestion);

            var works = new List<object>();
            var doesNot = new List<object>();
            if (can)
            {
                works.Add("Input System reads: Keyboard.current / Mouse.current / Gamepad.current / Touchscreen.current, InputAction / PlayerInput / generated input-action classes, EnhancedTouch.");
                works.Add("uGUI through InputSystemUIInputModule, and UI Toolkit runtime panels driven by the Input System.");
            }
            doesNot.Add("Legacy Input Manager reads: Input.GetKey/GetKeyDown/GetButton/GetAxis/mousePosition/touches and StandaloneInputModule — UnityEngine.Input has no injection API. (OnMouseDown/OnMouseEnter follow simulated pointers only where the Input System forwards Pointer.current to them — recent Unity 6 + Input System versions.)");
            doesNot.Add("Text typed into uGUI InputField / TMP_InputField (they read IMGUI key events) — use ui_interact set_text instead.");
            if (configured == "legacy" || (!InputSystemBackendEnabled && LegacyInputEnabled))
                doesNot.Add("This project's Active Input Handling is the legacy Input Manager only: nothing in the game reads the Input System.");

            var d = new Dictionary<string, object>
            {
                { "activeInputHandler", configured },
                { "inputSystemBackendEnabled", InputSystemBackendEnabled },
                { "legacyInputManagerEnabled", LegacyInputEnabled },
                { "inputSystemPackage", version },
                { "simulationSupported", can },
                { "works", works },
                { "doesNotWork", doesNot }
            };
            if (!can)
            {
                d["reason"] = reason;
                d["suggestion"] = suggestion;
            }
            if (configured != "unknown" && configured != EffectiveName())
                d["note"] = $"Player Settings say '{configured}' but this editor session runs '{EffectiveName()}' — the setting applies after an editor restart.";
            return d;
        }

        private static string EffectiveName() =>
            InputSystemBackendEnabled && LegacyInputEnabled ? "both" : InputSystemBackendEnabled ? "inputSystem" : "legacy";
    }
}

#endif
