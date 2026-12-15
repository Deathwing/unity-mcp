// EditorDialogEventsMirror — feeds UnityEditor.EditorDialogEvents (6000.7+)
// into DialogTracker so a modal dialog is known on every platform the instant
// the editor decides to show it, before the main thread blocks.
//
// Bound by reflection rather than `#if UNITY_6000_7_OR_NEWER`: the plugin is
// source-compiled per editor and the exact shape of DialogEventInfo cannot be
// verified against every version — a compile error there would break the
// whole plugin, whereas a reflection miss just leaves the Win32 watchdog as
// the only detector (today's behaviour). Field names tried are those of
// Unity's own pipeline mirror: Id, Source, Title, Message, ButtonLabels,
// Level, OpenedAtUtc.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

using UnityEditor;

namespace UnityMCP
{
    [InitializeOnLoad]
    internal static class EditorDialogEventsMirror
    {
        private static readonly string[] IdNames = { "Id", "id" };
        private static readonly string[] SourceNames = { "Source", "source" };
        private static readonly string[] TitleNames = { "Title", "title" };
        private static readonly string[] MessageNames = { "Message", "message" };
        private static readonly string[] ButtonNames = { "ButtonLabels", "buttonLabels", "Buttons", "buttons" };
        private static readonly string[] LevelNames = { "Level", "level" };
        private static readonly string[] OpenedNames = { "OpenedAtUtc", "openedAtUtc", "OpenedAt", "openedAt" };

        public static bool Available { get; private set; }
        public static string BindError { get; private set; } = "";

        static EditorDialogEventsMirror()
        {
            try { Bind(); }
            catch (Exception ex)
            {
                Available = false;
                BindError = ex.Message;
            }
        }

        private static void Bind()
        {
            var type = typeof(EditorApplication).Assembly.GetType("UnityEditor.EditorDialogEvents");
            if (type == null)
            {
                BindError = "UnityEditor.EditorDialogEvents not present in this editor version (6000.7+ only).";
                return;
            }
            var show = type.GetEvent("dialogWillShow", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            var dismiss = type.GetEvent("dialogDismissed", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (show == null || dismiss == null)
            {
                BindError = "EditorDialogEvents has no dialogWillShow/dialogDismissed events.";
                return;
            }
            var showHandler = MakeHandler(show.EventHandlerType, nameof(OnShow));
            var dismissHandler = MakeHandler(dismiss.EventHandlerType, nameof(OnDismiss));
            if (showHandler == null || dismissHandler == null)
            {
                BindError = "EditorDialogEvents handler signature is not a single-argument delegate.";
                return;
            }
            show.RemoveEventHandler(null, showHandler);
            show.AddEventHandler(null, showHandler);
            dismiss.RemoveEventHandler(null, dismissHandler);
            dismiss.AddEventHandler(null, dismissHandler);
            Available = true;
        }

        /// <summary>Builds a delegate of the event's own type pointing at our generic handler closed over its argument type.</summary>
        private static Delegate MakeHandler(Type handlerType, string methodName)
        {
            var invoke = handlerType.GetMethod("Invoke");
            var parameters = invoke?.GetParameters();
            if (parameters == null || parameters.Length != 1) return null;
            var generic = typeof(EditorDialogEventsMirror).GetMethod(methodName, BindingFlags.Static | BindingFlags.NonPublic);
            var closed = generic.MakeGenericMethod(parameters[0].ParameterType);
            return Delegate.CreateDelegate(handlerType, closed);
        }

        // Main thread — dialogWillShow fires before the dialog blocks it, so
        // this is the last chance to refresh the editor-state snapshot.
        private static void OnShow<T>(T info)
        {
            try
            {
                EditorStateSampler.SampleNow();
                DialogTracker.OnShownEvents(
                    Read<object>(info, IdNames)?.ToString(),
                    Read<object>(info, SourceNames)?.ToString() ?? "editor",
                    Read<object>(info, TitleNames)?.ToString(),
                    Read<object>(info, MessageNames)?.ToString(),
                    ReadStrings(info, ButtonNames),
                    Read<object>(info, LevelNames)?.ToString(),
                    Read<object>(info, OpenedNames) is DateTime dt ? dt.ToUniversalTime() : (DateTime?)null);
            }
            catch { /* never throw into the editor's dialog path */ }
        }

        private static void OnDismiss<T>(T info)
        {
            try
            {
                var id = Read<object>(info, IdNames)?.ToString();
                if (!string.IsNullOrEmpty(id)) DialogTracker.OnDismissedEvents(id);
            }
            catch { }
        }

        private static TOut Read<TOut>(object info, string[] names) where TOut : class
        {
            if (info == null) return null;
            var t = info.GetType();
            foreach (var name in names)
            {
                var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (p != null) return p.GetValue(info) as TOut;
                var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f != null) return f.GetValue(info) as TOut;
            }
            return null;
        }

        private static List<string> ReadStrings(object info, string[] names)
        {
            var raw = Read<object>(info, names);
            var list = new List<string>();
            if (raw is IEnumerable e)
                foreach (var item in e)
                    if (item != null) list.Add(item.ToString());
            return list;
        }
    }
}

#endif
