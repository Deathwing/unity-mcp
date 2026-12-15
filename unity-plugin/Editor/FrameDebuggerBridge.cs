// FrameDebuggerBridge — reflection over Unity's internal FrameDebuggerUtility
// (UnityEditorInternal.FrameDebuggerInternal in 2022.2+/Unity 6, the older
// UnityEditorInternal namespace before). Every member is probed at bind time;
// anything missing degrades to NOT_SUPPORTED instead of throwing.
//
// Lifecycle guard: the frame debugger freezes rendering on one frame and (in
// play mode) pauses the game, so an agent must never leave it on. Whatever
// MCP enables is switched off again on play-mode change, before a domain
// reload, on editor quit, and after an idle timeout without frame_debugger
// calls (default 120 s). Play mode is un-paused when MCP paused it.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

using UnityEditor;

using UnityEditorInternal;

using UnityEngine;

namespace UnityMCP
{
    internal static class FrameDebuggerBridge
    {
        private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static bool s_BindAttempted;
        private static string s_BindError;
        private static Type s_Util, s_EventDataType;
        private static MethodInfo s_SetEnabled, s_GetFrameEvents, s_GetEventName, s_GetEventObject, s_GetEventData, s_GetBreakCauses;
        private static PropertyInfo s_Count, s_Limit, s_LocallySupported;

        public static bool Bind(out string error)
        {
            if (!s_BindAttempted)
            {
                s_BindAttempted = true;
                try { BindCore(); }
                catch (Exception ex) { s_BindError = ex.Message; }
            }
            error = s_BindError;
            return s_BindError == null;
        }

        private static void BindCore()
        {
            var asm = typeof(EditorWindow).Assembly;
            s_Util = asm.GetType("UnityEditorInternal.FrameDebuggerInternal.FrameDebuggerUtility")
                     ?? asm.GetType("UnityEditorInternal.FrameDebuggerUtility");
            if (s_Util == null) { s_BindError = "FrameDebuggerUtility not found in this Unity version."; return; }
            s_EventDataType = asm.GetType("UnityEditorInternal.FrameDebuggerInternal.FrameDebuggerEventData")
                              ?? asm.GetType("UnityEditorInternal.FrameDebuggerEventData");

            s_SetEnabled = s_Util.GetMethod("SetEnabled", AnyStatic, null, new[] { typeof(bool), typeof(int) }, null);
            s_GetFrameEvents = s_Util.GetMethod("GetFrameEvents", AnyStatic, null, Type.EmptyTypes, null);
            s_GetEventName = s_Util.GetMethod("GetFrameEventInfoName", AnyStatic, null, new[] { typeof(int) }, null);
            s_GetEventObject = s_Util.GetMethod("GetFrameEventObject", AnyStatic, null, new[] { typeof(int) }, null);
            s_GetBreakCauses = s_Util.GetMethod("GetBatchBreakCauseStrings", AnyStatic, null, Type.EmptyTypes, null);
            if (s_EventDataType != null)
                s_GetEventData = s_Util.GetMethod("GetFrameEventData", AnyStatic, null, new[] { typeof(int), s_EventDataType }, null);
            s_Count = s_Util.GetProperty("count", AnyStatic);
            s_Limit = s_Util.GetProperty("limit", AnyStatic);
            s_LocallySupported = s_Util.GetProperty("locallySupported", AnyStatic);

            var missing = new List<string>();
            if (s_SetEnabled == null) missing.Add("SetEnabled(bool,int)");
            if (s_GetFrameEvents == null) missing.Add("GetFrameEvents()");
            if (s_Count == null) missing.Add("count");
            if (s_Limit == null) missing.Add("limit");
            if (missing.Count > 0)
                s_BindError = "FrameDebuggerUtility has an unexpected shape (missing " + string.Join(", ", missing) + ").";
        }

        public static bool HasEventDetails => s_GetEventData != null && s_EventDataType != null;

        public static bool LocallySupported
        {
            get
            {
                if (!Bind(out _)) return false;
                try { return s_LocallySupported == null || (bool)s_LocallySupported.GetValue(null); }
                catch { return false; }
            }
        }

        public static bool IsEnabled
        {
            get
            {
#if UNITY_2022_3_OR_NEWER
                try { return FrameDebugger.enabled; } catch { return false; }
#else
                return false;
#endif
            }
        }

        public static void SetEnabled(bool on)
        {
            if (!Bind(out var err)) throw new NotSupportedException(err);
            s_SetEnabled.Invoke(null, new object[] { on, ProfilerDriver.connectedProfiler });
        }

        public static int Count
        {
            get { try { return Bind(out _) ? (int)s_Count.GetValue(null) : 0; } catch { return 0; } }
        }

        public static int Limit
        {
            get { try { return Bind(out _) ? (int)s_Limit.GetValue(null) : 0; } catch { return 0; } }
            set { if (Bind(out _)) s_Limit.SetValue(null, value); }
        }

        public sealed class EventInfo
        {
            public int Index;
            public string Type;
            public string Name;
            public string ObjectName;
            public string ObjectType;
        }

        public static List<EventInfo> GetEvents()
        {
            var list = new List<EventInfo>();
            if (!Bind(out _)) return list;
            if (!(s_GetFrameEvents.Invoke(null, null) is IList events)) return list;
            FieldInfo typeField = null, objField = null;
            for (var i = 0; i < events.Count; i++)
            {
                var e = events[i];
                if (e == null) continue;
                if (typeField == null)
                {
                    typeField = e.GetType().GetField("m_Type", AnyInstance) ?? e.GetType().GetField("type", AnyInstance);
                    objField = e.GetType().GetField("m_Obj", AnyInstance) ?? e.GetType().GetField("obj", AnyInstance);
                }
                var info = new EventInfo { Index = i, Type = typeField?.GetValue(e)?.ToString() ?? "Unknown" };
                try { info.Name = s_GetEventName?.Invoke(null, new object[] { i }) as string; } catch { }
                var obj = objField?.GetValue(e) as UnityEngine.Object;
                if (obj == null)
                {
                    try { obj = s_GetEventObject?.Invoke(null, new object[] { i }) as UnityEngine.Object; } catch { }
                }
                if (obj != null)
                {
                    info.ObjectName = obj.name;
                    info.ObjectType = obj.GetType().Name;
                }
                list.Add(info);
            }
            return list;
        }

        /// <summary>
        /// Reads the replay data of event <paramref name="index"/>; null until
        /// the frame debugger has replayed up to it (set Limit = index + 1 and
        /// let the editor repaint first).
        /// </summary>
        public static Dictionary<string, object> TryReadEventData(int index)
        {
            if (!HasEventDetails) return null;
            var data = Activator.CreateInstance(s_EventDataType, true);
            bool ok;
            try { ok = (bool)s_GetEventData.Invoke(null, new[] { (object)index, data }); }
            catch { return null; }
            if (!ok) return null;
            var got = Field<int>(data, "m_FrameEventIndex", -1);
            if (got != index && got != -1) return null;

            var d = new Dictionary<string, object> { { "index", index } };
            Put(d, "shader", Field<string>(data, "m_OriginalShaderName"));
            var real = Field<string>(data, "m_RealShaderName");
            if (!string.IsNullOrEmpty(real) && real != Field<string>(data, "m_OriginalShaderName")) d["realShader"] = real;
            Put(d, "pass", Field<string>(data, "m_PassName"));
            Put(d, "lightMode", Field<string>(data, "m_PassLightMode"));
            Put(d, "keywords", Field<string>(data, "shaderKeywords"));
            PutNum(d, "subShaderIndex", Field<int>(data, "m_SubShaderIndex", -1), -1);
            PutNum(d, "passIndex", Field<int>(data, "m_ShaderPassIndex", -1), -1);
            PutNum(d, "drawCallCount", Field<int>(data, "m_DrawCallCount"), int.MinValue);
            PutNum(d, "vertexCount", Field<int>(data, "m_VertexCount"), int.MinValue);
            PutNum(d, "indexCount", Field<int>(data, "m_IndexCount"), int.MinValue);
            PutNum(d, "instanceCount", Field<int>(data, "m_InstanceCount"), int.MinValue);
            var mesh = Field<UnityEngine.Object>(data, "m_Mesh");
            if (mesh != null) { d["mesh"] = mesh.name; d["meshSubset"] = Field<int>(data, "m_MeshSubset"); }

            var compute = Field<string>(data, "m_ComputeShaderName");
            if (!string.IsNullOrEmpty(compute))
                d["compute"] = new Dictionary<string, object>
                {
                    { "shader", compute },
                    { "kernel", Field<string>(data, "m_ComputeShaderKernelName") ?? "" },
                    { "threadGroups", $"{Field<int>(data, "m_ComputeShaderThreadGroupsX")}x{Field<int>(data, "m_ComputeShaderThreadGroupsY")}x{Field<int>(data, "m_ComputeShaderThreadGroupsZ")}" }
                };
            var rt = Field<string>(data, "m_RayTracingShaderName");
            if (!string.IsNullOrEmpty(rt)) d["rayTracingShader"] = rt;

            var target = new Dictionary<string, object>();
            Put(target, "name", Field<string>(data, "m_RenderTargetName"));
            var w = Field<int>(data, "m_RenderTargetWidth");
            var h = Field<int>(data, "m_RenderTargetHeight");
            if (w > 0 || h > 0) target["size"] = $"{w}x{h}";
            var fmt = Field<int>(data, "m_RenderTargetFormat", -1);
            if (fmt >= 0)
            {
                try { target["format"] = ((UnityEngine.Experimental.Rendering.GraphicsFormat)fmt).ToString(); }
                catch { target["format"] = fmt; }
            }
            var rtCount = Field<short>(data, "m_RenderTargetCount");
            if (rtCount > 0) target["count"] = (int)rtCount;
            if (Field<bool>(data, "m_RenderTargetIsBackBuffer")) target["backBuffer"] = true;
            if (target.Count > 0) d["renderTarget"] = target;

            var cause = Field<int>(data, "m_BatchBreakCause", -1);
            if (cause > 0)
            {
                try
                {
                    var causes = s_GetBreakCauses?.Invoke(null, null) as string[];
                    if (causes != null && cause < causes.Length && !string.IsNullOrEmpty(causes[cause])) d["batchBreakCause"] = causes[cause];
                }
                catch { }
            }
            return d;
        }

        private static T Field<T>(object o, string name, T fallback = default)
        {
            try
            {
                var f = o.GetType().GetField(name, AnyInstance);
                if (f == null) return fallback;
                var v = f.GetValue(o);
                return v is T t ? t : fallback;
            }
            catch { return fallback; }
        }

        private static void Put(Dictionary<string, object> d, string key, string value)
        {
            if (!string.IsNullOrEmpty(value)) d[key] = value;
        }

        private static void PutNum(Dictionary<string, object> d, string key, int value, int skip)
        {
            if (value != skip) d[key] = value;
        }

        /// <summary>Ask every view to repaint and the player loop to tick, so the frame debugger replays.</summary>
        public static void NudgeRepaint()
        {
            try { InternalEditorUtility.RepaintAllViews(); } catch { }
            try { EditorApplication.QueuePlayerLoopUpdate(); } catch { }
        }

        /// <summary>
        /// Make the frame debugger see a frame NOW. An unfocused editor does not
        /// repaint its views (Repaint() only queues), so enabling alone captures
        /// nothing until the user clicks into Unity. First paint every open Game
        /// view synchronously (RepaintImmediately — the real Game view frame,
        /// overlay UI included); if that captured nothing, render the cameras
        /// inside the debugger's capturing scope. Returns the method that worked
        /// ("gameView" | "cameraScope"), or null.
        /// </summary>
        public static string ForceCapture() => Count > 0 ? null : RenderOnce(stopWhenCaptured: true);

        /// <summary>
        /// Paint the Game views now, then (if <paramref name="stopWhenCaptured"/> is
        /// false or nothing was captured) render the cameras inside the capture
        /// scope. Used to capture the first frame and to replay up to a new limit.
        /// </summary>
        public static string RenderOnce(bool stopWhenCaptured)
        {
            try
            {
                var gameViewType = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
                var repaintNow = typeof(EditorWindow).GetMethod("RepaintImmediately", AnyInstance);
                if (gameViewType != null && repaintNow != null)
                    foreach (var w in Resources.FindObjectsOfTypeAll(gameViewType))
                        repaintNow.Invoke(w, null);
            }
            catch { }
            if (stopWhenCaptured && Count > 0) return "gameView";

            var enter = s_Util?.GetMethod("EnterCapturingScope", AnyStatic, null, Type.EmptyTypes, null);
            var leave = s_Util?.GetMethod("LeaveCapturingScope", AnyStatic, null, Type.EmptyTypes, null);
            if (enter == null || leave == null) return null;
            var cameras = Camera.main != null ? new[] { Camera.main } : Camera.allCameras;
            if (cameras.Length == 0) return null;
            try
            {
                enter.Invoke(null, null);
                foreach (var cam in cameras)
                    if (cam != null && cam.isActiveAndEnabled) cam.Render();
            }
            catch { }
            finally
            {
                try { leave.Invoke(null, null); } catch { }
            }
            return Count > 0 ? "cameraScope" : null;
        }
    }

    /// <summary>Owns what MCP switched on and guarantees it is switched off again.</summary>
    [InitializeOnLoad]
    internal static class FrameDebuggerGuard
    {
        public const int DefaultIdleTimeoutSeconds = 120;
        private const string EnabledKey = "UnityMCP.FrameDebugger.EnabledByMcp";
        private const string PausedKey = "UnityMCP.FrameDebugger.PausedByMcp";

        private static double s_LastTouch;
        private static bool s_SeenOn;
        public static int IdleTimeoutSeconds = DefaultIdleTimeoutSeconds;

        public static bool EnabledByMcp
        {
            get => SessionState.GetBool(EnabledKey, false);
            private set => SessionState.SetBool(EnabledKey, value);
        }

        public static bool PausedByMcp
        {
            get => SessionState.GetBool(PausedKey, false);
            private set => SessionState.SetBool(PausedKey, value);
        }

        static FrameDebuggerGuard()
        {
            EditorApplication.playModeStateChanged -= OnPlayMode;
            EditorApplication.playModeStateChanged += OnPlayMode;
            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeReload;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeReload;
            EditorApplication.quitting -= OnQuit;
            EditorApplication.quitting += OnQuit;
            EditorApplication.update -= Watch;
            EditorApplication.update += Watch;
            Touch();
        }

        public static void Touch() => s_LastTouch = EditorApplication.timeSinceStartup;

        public static void MarkEnabled(bool pausedPlayMode)
        {
            EnabledByMcp = true;
            s_SeenOn = false;
            if (pausedPlayMode) PausedByMcp = true;
            Touch();
        }

        /// <summary>Switch the frame debugger off (when on) and undo MCP's pause. Returns what was done.</summary>
        public static Dictionary<string, object> Disable(string reason)
        {
            var d = new Dictionary<string, object> { { "reason", reason } };
            var wasOn = FrameDebuggerBridge.IsEnabled;
            if (wasOn || EnabledByMcp)
            {
                try { FrameDebuggerBridge.SetEnabled(false); }
                catch (Exception ex) { d["warning"] = "SetEnabled(false) failed: " + ex.Message; }
            }
            if (PausedByMcp && EditorApplication.isPlaying && EditorApplication.isPaused)
            {
                EditorApplication.isPaused = false;
                d["unpausedPlayMode"] = true;
            }
            EnabledByMcp = false;
            PausedByMcp = false;
            s_SeenOn = false;
            d["wasEnabled"] = wasOn;
            d["enabled"] = FrameDebuggerBridge.IsEnabled;
            return d;
        }

        private static void OnPlayMode(PlayModeStateChange change)
        {
            if (!EnabledByMcp) return;
            if (change == PlayModeStateChange.ExitingPlayMode || change == PlayModeStateChange.ExitingEditMode)
                Disable("play mode changed");
        }

        private static void OnBeforeReload()
        {
            if (EnabledByMcp) Disable("domain reload");
        }

        private static void OnQuit()
        {
            if (EnabledByMcp) Disable("editor quitting");
        }

        private static void Watch()
        {
            if (!EnabledByMcp) return;
            if (!FrameDebuggerBridge.IsEnabled)
            {
                // Switched off elsewhere (Frame Debugger window) — forget our
                // claim, but only once it was seen on (enabling takes a frame).
                if (s_SeenOn)
                {
                    EnabledByMcp = false;
                    PausedByMcp = false;
                    s_SeenOn = false;
                }
                else if (IdleTimeoutSeconds > 0 && EditorApplication.timeSinceStartup - s_LastTouch > IdleTimeoutSeconds)
                {
                    Disable("idle timeout (never observed enabled)");
                }
                return;
            }
            s_SeenOn = true;
            if (IdleTimeoutSeconds > 0 && EditorApplication.timeSinceStartup - s_LastTouch > IdleTimeoutSeconds)
            {
                Disable("idle timeout");
                Debug.Log($"[UnityMCP] Frame Debugger disabled after {IdleTimeoutSeconds}s without frame_debugger calls.");
            }
        }
    }
}

#endif
