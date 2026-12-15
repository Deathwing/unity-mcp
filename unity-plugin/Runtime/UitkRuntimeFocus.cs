// UitkRuntimeFocus — UI Toolkit's own runtime event system (DefaultEventSystem —
// what drives runtime panels when the scene has no uGUI EventSystem) skips its
// whole update while the application is unfocused on Windows/macOS/Linux
// (UpdateMode.IgnoreIfAppNotFocused). Simulated input is then dropped before it
// reaches a panel — and QUEUED: InputForUI events pile up in its event list and
// all replay when the window regains focus (stale clicks / keys). Lift() makes
// it process input regardless of focus; Restore() puts the original behaviour
// back once every owner released it. Used by the Editor's simulate_input and by
// player_input sessions in a development player. Internal API, reached by
// reflection on the loaded module (no compile-time UI Toolkit dependency):
// UIElementsRuntimeUtility.eventSystemUpdateMode where it exists, else the
// DefaultEventSystem.IsEditorRemoteConnected hook its focus check consults.
//
// UiRoute describes which path a player's UI input takes (uGUI EventSystem and
// its input module, or DefaultEventSystem) — device state from player_input
// only reaches UI Toolkit on some of them.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

using UnityEngine;

namespace UnityMCP.Runtime
{
    internal static class UitkRuntimeFocus
    {
        public const string EditorOwner = "editor";

        private const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly HashSet<string> s_Owners = new HashSet<string>();
        private static string s_Lifted;
        private static bool s_Unavailable;
        private static object s_OriginalMode;
        private static FieldInfo s_RemoteField;
        private static object s_OriginalRemote;

        /// <summary>"eventSystemUpdateMode" / "remoteConnectedHook" while lifted, "unavailable" when neither hook exists, else "none".</summary>
        public static string State => s_Lifted ?? (s_Unavailable ? "unavailable" : "none");

        public static bool IsLifted => s_Lifted != null;

        internal static Assembly UiAssembly
        {
            get
            {
                try { return Type.GetType("UnityEngine.UIElements.VisualElement, UnityEngine.UIElementsModule")?.Assembly; }
                catch { return null; }
            }
        }

        private static Type RuntimeUtility => UiAssembly?.GetType("UnityEngine.UIElements.UIElementsRuntimeUtility");

        /// <summary>Process runtime UI Toolkit input even while the application is unfocused (idempotent per owner). False when no hook exists in this Unity version.</summary>
        public static bool Lift(string owner = EditorOwner)
        {
            if (s_Lifted != null) { s_Owners.Add(owner); return true; }
            var asm = UiAssembly;
            if (asm == null) { s_Unavailable = true; return false; }
            try
            {
                var prop = RuntimeUtility?.GetProperty("eventSystemUpdateMode", Statics);
                if (prop != null && prop.CanWrite && prop.PropertyType.IsEnum && Enum.IsDefined(prop.PropertyType, "Always"))
                {
                    s_OriginalMode = prop.GetValue(null);
                    prop.SetValue(null, Enum.Parse(prop.PropertyType, "Always"));
                    s_Lifted = "eventSystemUpdateMode";
                    s_Owners.Add(owner);
                    return true;
                }
            }
            catch { /* fall through to the older hook */ }
            try
            {
                var field = asm.GetType("UnityEngine.UIElements.DefaultEventSystem")?.GetField("IsEditorRemoteConnected", Statics);
                if (field != null && field.FieldType == typeof(Func<bool>))
                {
                    s_RemoteField = field;
                    s_OriginalRemote = field.GetValue(null);
                    field.SetValue(null, (Func<bool>)(() => true));
                    s_Lifted = "remoteConnectedHook";
                    s_Owners.Add(owner);
                    return true;
                }
            }
            catch { }
            s_Unavailable = true;
            return false;
        }

        /// <summary>Drop <paramref name="owner"/>'s hold; the original behaviour comes back when no owner is left.</summary>
        public static void Restore(string owner = EditorOwner)
        {
            s_Owners.Remove(owner);
            if (s_Lifted == null || s_Owners.Count > 0) return;
            try
            {
                if (s_Lifted == "eventSystemUpdateMode") RuntimeUtility?.GetProperty("eventSystemUpdateMode", Statics)?.SetValue(null, s_OriginalMode);
                else s_RemoteField?.SetValue(null, s_OriginalRemote);
            }
            catch { }
            s_Lifted = null;
            s_OriginalMode = null;
            s_RemoteField = null;
            s_OriginalRemote = null;
        }

        public static bool HeldBy(string owner) => s_Owners.Contains(owner);

        /// <summary>The DefaultEventSystem update mode ("IgnoreIfAppNotFocused" / "Always"), or null where it does not exist.</summary>
        public static string UpdateMode
        {
            get
            {
                try { return RuntimeUtility?.GetProperty("eventSystemUpdateMode", Statics)?.GetValue(null)?.ToString(); }
                catch { return null; }
            }
        }

        /// <summary>
        /// InputForUI events DefaultEventSystem received but has not processed yet (it drains them only after its focus
        /// check, so in an unfocused window they wait and replay on focus); 0 without a DefaultEventSystem, -1 when unreadable.
        /// </summary>
        public static int PendingEvents()
        {
            try
            {
                var rt = RuntimeUtility;
                if (rt == null) return -1;
                var des = rt.GetField("s_DefaultEventSystem", Statics)?.GetValue(null);
                if (des == null) return 0;
                var processor = des.GetType().GetField("m_InputForUIProcessor", Fields)?.GetValue(des);
                if (processor == null) return 0;
                var list = processor.GetType().GetField("m_EventList", Fields)?.GetValue(processor);
                return list is ICollection c ? c.Count : -1;
            }
            catch { return -1; }
        }

        /// <summary>lifted | blocking (unfocused: DefaultEventSystem input waits) | open (focused, or the mode ignores focus).</summary>
        public static string Gate(bool appFocused)
        {
            if (s_Lifted != null) return "lifted";
            if (appFocused) return "open";
            var mode = UpdateMode;
            return mode == null || mode == "IgnoreIfAppNotFocused" ? "blocking" : "open";
        }
    }

    /// <summary>Which path UI input takes in this player, and what player_input device state can reach there.</summary>
    internal static class UiRoute
    {
        public const string Legacy = "legacyInputModule";
        public const string InputSystemModule = "inputSystemUIInputModule";
        public const string NoModule = "eventSystemWithoutModule";
        public const string Custom = "customInputModule";
        public const string Default = "defaultEventSystem";

        /// <summary>This build reads the legacy Input Manager (UnityEngine.Input).</summary>
#if ENABLE_LEGACY_INPUT_MANAGER
        public const bool LegacyInputEnabled = true;
#else
        public const bool LegacyInputEnabled = false;
#endif

        /// <summary>Pure: route for an EventSystem (present / its active module's type name) or none.</summary>
        public static string Classify(bool hasEventSystem, string moduleType) => Classify(hasEventSystem, moduleType, null);

        /// <summary>
        /// Pure, and the ONE classification behind both uiRoute and uiInputRoute. StandaloneInputModule and
        /// TouchInputModule read UnityEngine.Input through their BaseInput — unless a custom BaseInput
        /// (inputOverride) replaces it, which may read the Input System: then it is a custom route.
        /// </summary>
        /// <param name="inputOverrideType">The module's inputOverride type name (null or "BaseInput" = the default one).</param>
        public static string Classify(bool hasEventSystem, string moduleType, string inputOverrideType)
        {
            if (!hasEventSystem) return Default;
            if (string.IsNullOrEmpty(moduleType)) return NoModule;
            if (moduleType == "StandaloneInputModule" || moduleType == "TouchInputModule")
                return string.IsNullOrEmpty(inputOverrideType) || inputOverrideType == "BaseInput" ? Legacy : Custom;
            if (moduleType == "InputSystemUIInputModule") return InputSystemModule;
            return Custom;
        }

        public static string Explain(string route)
        {
            switch (route)
            {
                case Legacy: return "uGUI EventSystem with StandaloneInputModule / TouchInputModule: UI (uGUI and UI Toolkit panels) reads the legacy UnityEngine.Input (the OS cursor and keys), which player_input's virtual Input System devices never reach. Use player_ui_click / player_ui_pointer / player_ui_key for UI.";
                case InputSystemModule: return "uGUI EventSystem with InputSystemUIInputModule: UI follows its Input System actions, so the virtual mouse and Navigate/Submit/Cancel reach it when those actions bind to <Mouse> / <Keyboard>. Text input and Tab come from OS keyboard events, not device state: use player_ui_key.";
                case NoModule: return "An EventSystem without an enabled input module: no player input reaches the UI. Use player_ui_click / player_ui_pointer / player_ui_key.";
                case Custom: return "uGUI EventSystem with a custom input module (or a legacy module with a custom BaseInput): whether Input System device state reaches the UI depends on it.";
                default: return "UI Toolkit's DefaultEventSystem (no uGUI EventSystem): the virtual mouse and the Navigate/Submit/Cancel actions follow Input System state; key, text and Tab focus navigation come from OS keyboard events, which player_input does not produce (use player_ui_key). In an unfocused window it only runs while player_input lifts its focus gate.";
            }
        }

        /// <summary>The uGUI EventSystem UI Toolkit knows of (or EventSystem.current), by reflection: no uGUI dependency.</summary>
        internal static UnityEngine.Object ActiveEventSystem()
        {
            try
            {
                var rt = UitkRuntimeFocus.UiAssembly?.GetType("UnityEngine.UIElements.UIElementsRuntimeUtility");
                if (rt?.GetProperty("activeEventSystem", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null) is UnityEngine.Object o && o != null) return o;
            }
            catch { }
            try
            {
                var es = Type.GetType("UnityEngine.EventSystems.EventSystem, UnityEngine.UI");
                if (es?.GetProperty("current", BindingFlags.Static | BindingFlags.Public)?.GetValue(null) is UnityEngine.Object cur && cur != null) return cur;
            }
            catch { }
            return null;
        }

        /// <summary>
        /// The EventSystem, its input module (currentInputModule, else the first active and enabled one: a
        /// disabled module receives nothing) and the module's inputOverride type — the one lookup behind
        /// uiRoute and uiInputRoute.
        /// </summary>
        internal static (UnityEngine.Object eventSystem, Behaviour module, string inputOverride) Lookup()
        {
            var es = ActiveEventSystem();
            Behaviour m = null;
            string inputOverride = null;
            if (es != null)
            {
                try
                {
                    m = es.GetType().GetProperty("currentInputModule", BindingFlags.Instance | BindingFlags.Public)?.GetValue(es) as Behaviour;
                    if (m == null && es is Component c)
                        foreach (var b in c.GetComponents<Behaviour>())
                            if (b != null && b.isActiveAndEnabled && IsInputModule(b.GetType())) { m = b; break; }
                }
                catch { }
            }
            if (m != null)
            {
                try { inputOverride = (m.GetType().GetProperty("inputOverride", BindingFlags.Instance | BindingFlags.Public)?.GetValue(m))?.GetType().Name; } catch { }
            }
            return (es, m, inputOverride);
        }

        public static Dictionary<string, object> Describe()
        {
            var (es, m, inputOverride) = Lookup();
            var module = m != null ? m.GetType().Name : null;
            var route = Classify(es != null, module, inputOverride);
            var focused = Application.isFocused;
            var pending = UitkRuntimeFocus.PendingEvents();
            var d = new Dictionary<string, object>
            {
                { "route", route },
                { "eventSystem", es != null ? es.name : null },
                { "inputModule", module },
                { "inputOverride", inputOverride },
                { "focusGate", route == Default ? UitkRuntimeFocus.Gate(focused) : "notApplicable" },
                { "appFocused", focused },
                { "pendingUiEvents", pending },
                { "note", Explain(route) }
            };
            if (route == Default && pending > 0 && UitkRuntimeFocus.Gate(focused) == "blocking")
                d["warning"] = $"{pending} UI event(s) are queued in UI Toolkit's DefaultEventSystem while the window is unfocused: they replay when it regains focus.";
            return d;
        }

        private static bool IsInputModule(Type t)
        {
            for (; t != null && t != typeof(object); t = t.BaseType)
                if (t.Name == "BaseInputModule") return true;
            return false;
        }
    }
}
