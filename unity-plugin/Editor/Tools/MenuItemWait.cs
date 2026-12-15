// MenuItemWait — the pieces of execute_menu_item's wait that are not the
// loop itself: when the wait ends (MenuWaitPolicy, pure), what a waited-for
// artifact looks like (ArtifactStamp), and which console exceptions came out
// of the invoked item (MenuExceptionCapture).
//
// Unity's native menu dispatch catches an exception that escapes a [MenuItem]
// method, logs it and still reports the item as executed, so the only way to
// see it is the log callback. An exception counts as the item's own only when
// its stack trace contains the item's method (or its async state machine)
// AND that method is no longer on the live stack when the exception is
// logged: a handled Debug.LogException from inside the item, an importer or
// OnValidate exception triggered by it, or anything logged by other code
// stays informational and never fails the call.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    /// <summary>When a waitForArtifact file counts as written.</summary>
    internal enum MenuArtifactPlayMode { Auto, Any, EditMode }

    internal enum MenuWaitVerdict { Continue, Canceled, InvocationThrew, ArtifactWritten, Synchronous, PlayModeExited, Timeout }

    /// <summary>One look at the editor and the artifact, as the wait loop takes it.</summary>
    internal struct MenuWaitObservation
    {
        public bool CancelRequested;
        public bool TimedOut;
        /// <summary>isPlayingOrWillChangePlaymode.</summary>
        public bool Playing;
        /// <summary>A play-mode entry/exit is in progress (isPlaying != isPlayingOrWillChangePlaymode).</summary>
        public bool Transitioning;
        /// <summary>Compiling or importing (<see cref="MenuWaitPolicy.IsBusy"/>).</summary>
        public bool Busy;
        /// <summary>A script compile waits for play mode to exit (not counted in Busy).</summary>
        public bool CompileDeferred;
        /// <summary>Play mode was entered (or the call started in it) since the invocation.</summary>
        public bool SawPlayMode;
        /// <summary>The play-mode state differs (or differed) from the one at invocation, or a domain reload came in between.</summary>
        public bool PlayStateChanged;
        /// <summary>Seconds in edit mode (no play-mode switch in progress), not compiling or importing.</summary>
        public double IdleSeconds;
        /// <summary>Seconds nothing took over since the invocation: same play state, not busy, no fresh artifact.</summary>
        public double QuietSeconds;
        public double SettleSeconds;
        public bool WaitsForArtifact;
        public bool ArtifactFresh;
        /// <summary>Seconds the fresh artifact has kept the same size and mtime.</summary>
        public double ArtifactStableSeconds;
        /// <summary>The artifact only counts in edit mode.</summary>
        public bool RequireEditMode;
        /// <summary>An exception escaped the invoked item's own method.</summary>
        public bool MenuThrew;
    }

    internal static class MenuWaitPolicy
    {
        public const double ArtifactStableSeconds = 1;

        /// <summary>
        /// artifactPlayMode as given, else edit_mode when waitForPlayModeExit:true
        /// was passed, else auto. An explicit waitForPlayModeExit:false stays
        /// auto: it was documented as the default, so callers send it.
        /// </summary>
        public static MenuArtifactPlayMode ParseArtifactPlayMode(string raw, bool waitForPlayModeExit)
        {
            switch ((raw ?? "").Trim().ToLowerInvariant())
            {
                case "any": return MenuArtifactPlayMode.Any;
                case "edit_mode": return MenuArtifactPlayMode.EditMode;
                case "auto": return MenuArtifactPlayMode.Auto;
                default: return waitForPlayModeExit ? MenuArtifactPlayMode.EditMode : MenuArtifactPlayMode.Auto;
            }
        }

        /// <summary>
        /// auto: an item invoked from edit mode may drive play mode (scene smoke
        /// runners cycle it), so its artifact counts once the editor is back in
        /// edit mode; one invoked during play mode is a play-mode test that
        /// stays there, so its artifact counts in any state.
        /// </summary>
        public static bool RequiresEditMode(MenuArtifactPlayMode mode, bool startedInPlayMode) =>
            mode == MenuArtifactPlayMode.EditMode || (mode == MenuArtifactPlayMode.Auto && !startedInPlayMode);

        /// <summary>
        /// 'Script Changes While Playing' (EditorPrefs ScriptCompilationDuringPlay;
        /// 0 = Recompile And Continue Playing, Unity's default): any other choice
        /// holds a compile requested during play mode until play mode exits,
        /// and isCompiling reads true all that time.
        /// </summary>
        public static bool CompileDeferredWhilePlaying()
        {
            try { return EditorPrefs.GetInt("ScriptCompilationDuringPlay", 0) != 0; }
            catch { return false; }
        }

        /// <summary>
        /// Compiling or importing, except a compile held until play mode exits:
        /// no domain reload comes from it while playing, so it must not block a
        /// play-mode answer (or the fail-fast timer) for the whole session.
        /// </summary>
        public static bool IsBusy(bool compiling, bool importing, bool inPlayMode, bool compileDeferredWhilePlaying) =>
            importing || (compiling && !(inPlayMode && compileDeferredWhilePlaying));

        /// <summary>
        /// The artifact may count in the editor's current state. Under an
        /// edit-mode rule only once the editor has stayed in edit mode:
        /// settleSeconds after play mode (a runner may pause between cycles, or
        /// restore its scene after the last one), the stability second otherwise.
        /// </summary>
        public static bool ArtifactStateAllowed(in MenuWaitObservation o) =>
            !o.RequireEditMode || (!o.Playing && o.IdleSeconds >= (o.SawPlayMode ? o.SettleSeconds : ArtifactStableSeconds));

        public static MenuWaitVerdict Evaluate(in MenuWaitObservation o)
        {
            if (o.CancelRequested) return MenuWaitVerdict.Canceled;
            // Never answer while compiling, importing or switching play mode:
            // the next thing that happens may be a domain reload.
            if (o.WaitsForArtifact && o.ArtifactFresh && o.ArtifactStableSeconds >= ArtifactStableSeconds &&
                !o.Busy && !o.Transitioning && ArtifactStateAllowed(o))
                return MenuWaitVerdict.ArtifactWritten;
            // The item's own code threw and nothing took over (no play-mode
            // change, no fresh artifact) for settleSeconds: no runner is left to wait for.
            if (o.MenuThrew && !o.PlayStateChanged && !o.ArtifactFresh && o.QuietSeconds >= o.SettleSeconds)
                return MenuWaitVerdict.InvocationThrew;
            if (!o.WaitsForArtifact && !o.Playing && !o.Busy && o.IdleSeconds >= o.SettleSeconds)
                return o.SawPlayMode ? MenuWaitVerdict.PlayModeExited : MenuWaitVerdict.Synchronous;
            return o.TimedOut ? MenuWaitVerdict.Timeout : MenuWaitVerdict.Continue;
        }

        public static string Completion(MenuWaitVerdict v)
        {
            switch (v)
            {
                case MenuWaitVerdict.Canceled: return "canceled";
                case MenuWaitVerdict.InvocationThrew: return "invocation_threw";
                case MenuWaitVerdict.ArtifactWritten: return "artifact_written";
                case MenuWaitVerdict.Synchronous: return "synchronous";
                case MenuWaitVerdict.PlayModeExited: return "play_mode_exited";
                default: return "timeout";
            }
        }

        public static bool CompletionMet(MenuWaitVerdict v) =>
            v == MenuWaitVerdict.ArtifactWritten || v == MenuWaitVerdict.Synchronous || v == MenuWaitVerdict.PlayModeExited;
    }

    /// <summary>Existence, size and mtime of a waited-for artifact.</summary>
    internal struct ArtifactStamp
    {
        public bool Exists;
        public long Size;
        public long MtimeTicks;

        public DateTime ModifiedUtc => new DateTime(MtimeTicks, DateTimeKind.Utc);

        public static ArtifactStamp Of(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? new ArtifactStamp { Exists = true, Size = info.Length, MtimeTicks = info.LastWriteTimeUtc.Ticks } : default;
            }
            catch { return default; }
        }

        public bool SameAs(ArtifactStamp other) => Exists == other.Exists && Size == other.Size && MtimeTicks == other.MtimeTicks;

        /// <summary>
        /// Written by this invocation: modified after it (1 s tolerance for
        /// coarse file times) and different from the file as it was right before
        /// the item ran, so an earlier run's report written just before the call
        /// does not count. Without a baseline (a wait resumed from an older
        /// plugin's record) only the time is checked.
        /// </summary>
        public static bool IsFresh(ArtifactStamp now, ArtifactStamp? baseline, DateTime invokedUtc) =>
            now.Exists && now.MtimeTicks >= invokedUtc.AddSeconds(-1).Ticks && !(baseline.HasValue && baseline.Value.Exists && baseline.Value.SameAs(now));

        /// <summary>
        /// Files with the artifact's name written since the invocation in the
        /// places runners usually write reports (project root, Logs, Temp,
        /// Library and one level under it), other than the waited-for path:
        /// a wrong waitForArtifact path shows up here instead of as a bare timeout.
        /// </summary>
        public static List<object> SameNameWrittenElsewhere(string projectRoot, string resolvedPath, DateTime sinceUtc, int max = 5)
        {
            var found = new List<object>();
            try
            {
                var name = Path.GetFileName(resolvedPath);
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(projectRoot)) return found;
                var library = Path.Combine(projectRoot, "Library");
                var dirs = new List<string> { projectRoot, Path.Combine(projectRoot, "Logs"), Path.Combine(projectRoot, "Temp"), library };
                if (Directory.Exists(library))
                    foreach (var sub in Directory.EnumerateDirectories(library).Take(200))
                        if (!SkippedLibraryDirs.Contains(Path.GetFileName(sub))) dirs.Add(sub);
                var target = Path.GetFullPath(resolvedPath);
                foreach (var dir in dirs)
                {
                    var candidate = Path.Combine(dir, name);
                    if (string.Equals(Path.GetFullPath(candidate), target, StringComparison.OrdinalIgnoreCase)) continue;
                    var stamp = Of(candidate);
                    if (!stamp.Exists || stamp.MtimeTicks < sinceUtc.AddSeconds(-1).Ticks) continue;
                    found.Add(new Dictionary<string, object>
                    {
                        { "path", Relative(projectRoot, candidate) },
                        { "modifiedUtc", stamp.ModifiedUtc.ToString("o", CultureInfo.InvariantCulture) },
                        { "sizeBytes", stamp.Size }
                    });
                    if (found.Count >= max) break;
                }
            }
            catch { /* best effort */ }
            return found;
        }

        private static readonly HashSet<string> SkippedLibraryDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Artifacts", "PackageCache", "Bee", "ScriptAssemblies", "ShaderCache", "StateCache", "PlayerDataCache", "BuildPlayerData", "Search" };

        public static string Relative(string projectRoot, string path)
        {
            try
            {
                var full = Path.GetFullPath(path).Replace('\\', '/');
                var root = Path.GetFullPath(projectRoot).Replace('\\', '/').TrimEnd('/') + "/";
                return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full.Substring(root.Length) : full;
            }
            catch { return path; }
        }
    }

    /// <summary>The [MenuItem] method(s) behind a menu path, for telling the item's own exceptions from anything else logged.</summary>
    internal sealed class MenuMethodMatcher
    {
        private struct Frame
        {
            /// <summary>".Type.Method"</summary>
            public string Prefix;
            public bool TakesCommand;
        }

        private readonly List<MethodInfo> _methods = new List<MethodInfo>();
        private readonly List<Type> _stateMachines = new List<Type>();
        private readonly List<Frame> _frames = new List<Frame>();
        /// <summary>".Type.&lt;Method&gt;d__N." of the item's own async state machine.</summary>
        private readonly List<string> _stateMachineFrames = new List<string>();

        internal MenuMethodMatcher(IEnumerable<MethodInfo> methods)
        {
            foreach (var m in methods)
            {
                if (m == null || m.DeclaringType == null) continue;
                _methods.Add(m);
                var type = m.DeclaringType.Name;
                // Exception traces read "Ns.Type.Method (…)", Debug.Log traces
                // "Ns.Type:Method (…)", nested types use '+' or '/'; Normalize
                // maps all of them to '.'. A [MenuItem] method takes nothing or
                // one MenuCommand: its parameter list tells it from a same-named
                // overload, and its state machine's exact name (the N in d__N)
                // from a same-named iterator or async helper.
                _frames.Add(new Frame { Prefix = "." + type + "." + m.Name, TakesCommand = m.GetParameters().Length > 0 });
                var sm = m.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
                if (sm == null) continue;
                _stateMachines.Add(sm);
                _stateMachineFrames.Add("." + type + "." + sm.Name + ".");
            }
        }

        /// <summary>The non-validate [MenuItem] methods registered for <paramref name="menuPath"/> (null when none: a native or dynamic item).</summary>
        public static MenuMethodMatcher Resolve(string menuPath)
        {
            try
            {
                var methods = new List<MethodInfo>();
                foreach (var method in TypeCache.GetMethodsWithAttribute<MenuItem>())
                    foreach (MenuItem attr in method.GetCustomAttributes(typeof(MenuItem), false))
                        if (!attr.validate && string.Equals(MenuCatalog.StripShortcut(attr.menuItem), menuPath, StringComparison.OrdinalIgnoreCase))
                            methods.Add(method);
                return methods.Count > 0 ? new MenuMethodMatcher(methods) : null;
            }
            catch { return null; }
        }

        /// <summary>The logged stack trace contains a frame of the item's method or of its async state machine.</summary>
        public bool TraceMentions(string stackTrace)
        {
            if (string.IsNullOrEmpty(stackTrace) || _methods.Count == 0) return false;
            foreach (var raw in stackTrace.Split('\n'))
            {
                var line = Normalize(raw);
                foreach (var sm in _stateMachineFrames)
                    if (line.IndexOf(sm, StringComparison.Ordinal) >= 0) return true;
                foreach (var frame in _frames)
                    if (FrameMatches(line, frame)) return true;
            }
            return false;
        }

        /// <summary>"…Type.Method (" followed by the item's parameter list: empty, or a single MenuCommand ("UnityEditor.MenuCommand command", "MenuCommand").</summary>
        private static bool FrameMatches(string line, Frame frame)
        {
            for (var at = line.IndexOf(frame.Prefix, StringComparison.Ordinal); at >= 0; at = line.IndexOf(frame.Prefix, at + 1, StringComparison.Ordinal))
            {
                var i = at + frame.Prefix.Length;
                while (i < line.Length && line[i] == ' ') i++;
                if (i >= line.Length || line[i] != '(') continue;
                var close = line.IndexOf(')', i);
                if (close < 0) continue;
                var parameters = line.Substring(i + 1, close - i - 1).Trim();
                if (frame.TakesCommand ? parameters.IndexOf("MenuCommand", StringComparison.Ordinal) >= 0 && parameters.IndexOf(',') < 0 : parameters.Length == 0)
                    return true;
            }
            return false;
        }

        private static string Normalize(string line)
        {
            var t = line.Trim();
            if (t.StartsWith("at ", StringComparison.Ordinal)) t = t.Substring(3);
            return "." + t.Replace(':', '.').Replace('/', '.').Replace('+', '.');
        }

        /// <summary>The item's method (or its state machine) is executing right now, below the caller.</summary>
        public bool OnLiveStack()
        {
            try
            {
                var frames = new System.Diagnostics.StackTrace(1, false).GetFrames();
                if (frames == null) return false;
                foreach (var frame in frames)
                {
                    var m = frame?.GetMethod();
                    if (m == null) continue;
                    foreach (var target in _methods)
                        if (m.MetadataToken == target.MetadataToken && m.Module == target.Module) return true;
                    if (m.DeclaringType != null && _stateMachines.Contains(m.DeclaringType)) return true;
                }
            }
            catch { }
            return false;
        }
    }

    /// <summary>
    /// Exceptions and errors logged while an invoked menu item runs and while
    /// its call waits. Owned = thrown out of the item's own method (see the
    /// file header); everything else is kept, capped, as informational.
    /// </summary>
    internal sealed class MenuExceptionCapture : IDisposable
    {
        public const int MaxOwned = 3;
        public const int MaxOther = 5;
        private const int MaxStackChars = 2000;
        private const int MaxMessageChars = 500;

        private readonly MenuMethodMatcher _matcher;
        private bool _disposed;

        public readonly List<object> Owned = new List<object>();
        public readonly List<object> Other = new List<object>();
        public int OwnedCount;
        public int OtherCount;
        public int OtherDuringInvocation;
        /// <summary>True while EditorApplication.ExecuteMenuItem runs.</summary>
        public bool InInvocation;

        public MenuExceptionCapture(MenuMethodMatcher matcher)
        {
            _matcher = matcher;
            Application.logMessageReceived += OnLog;
        }

        /// <summary>Owned exceptions recorded before a domain reload (MenuInvocationLedger), so a resumed wait still reports them.</summary>
        public void Restore(List<object> owned)
        {
            if (owned == null) return;
            foreach (var e in owned.Take(MaxOwned - Owned.Count)) Owned.Add(e);
            OwnedCount = Math.Max(OwnedCount, Owned.Count);
        }

        internal void OnLog(string condition, string stackTrace, LogType type)
        {
            if (_disposed || (type != LogType.Exception && type != LogType.Error && type != LogType.Assert)) return;
            try
            {
                if (type == LogType.Exception && _matcher != null && _matcher.TraceMentions(stackTrace) && !_matcher.OnLiveStack())
                {
                    OwnedCount++;
                    if (Owned.Count < MaxOwned) Owned.Add(Summarize(condition, stackTrace));
                    return;
                }
                OtherCount++;
                if (InInvocation) OtherDuringInvocation++;
                if (Other.Count < MaxOther)
                    Other.Add(new Dictionary<string, object>
                    {
                        { "logType", type.ToString() },
                        { "message", Cap(condition, MaxMessageChars) },
                        { "phase", InInvocation ? "invocation" : "wait" }
                    });
            }
            catch { /* never break logging */ }
        }

        /// <summary>"InvalidOperationException: boom" → {type, message, stackTrace}.</summary>
        internal static Dictionary<string, object> Summarize(string condition, string stackTrace)
        {
            condition = condition ?? "";
            var firstLine = condition.Split('\n')[0];
            var colon = firstLine.IndexOf(": ", StringComparison.Ordinal);
            string type = "Exception", message = condition;
            if (colon > 0)
            {
                var head = firstLine.Substring(0, colon);
                if (head.IndexOf(' ') < 0 && (head.EndsWith("Exception", StringComparison.Ordinal) || head.EndsWith("Error", StringComparison.Ordinal)))
                {
                    type = head;
                    message = condition.Substring(colon + 2);
                }
            }
            return new Dictionary<string, object>
            {
                { "type", type },
                { "message", Cap(message, MaxMessageChars) },
                { "stackTrace", Cap(stackTrace ?? "", MaxStackChars) }
            };
        }

        private static string Cap(string s, int max) => s == null ? "" : s.Length > max ? s.Substring(0, max) + "…" : s;

        /// <summary>{count, duringInvocation, entries} of the informational logs, or null when there were none.</summary>
        public Dictionary<string, object> DescribeOther()
        {
            if (OtherCount == 0) return null;
            return new Dictionary<string, object>
            {
                { "count", OtherCount },
                { "duringInvocation", OtherDuringInvocation },
                { "entries", new List<object>(Other) },
                { "note", "Logged while the item ran or the call waited, but not thrown out of the item itself (handled exceptions, importers, other code): informational only, they do not change success." }
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Application.logMessageReceived -= OnLog;
        }
    }

    /// <summary>A read_console cursor taken before the invocation: read_console {afterIndex, session} then shows what the item logged.</summary>
    internal static class MenuConsoleCursor
    {
        public static Dictionary<string, object> Take()
        {
            try
            {
                var logEntries = Type.GetType("UnityEditor.LogEntries, UnityEditor");
                var getCount = logEntries?.GetMethod("GetCount", BindingFlags.Static | BindingFlags.Public);
                if (getCount == null) return null;
                var count = (int)getCount.Invoke(null, null);
                return new Dictionary<string, object> { { "afterIndex", count - 1 }, { "session", ConsoleCursor.Load().Session } };
            }
            catch { return null; }
        }
    }
}

#endif
