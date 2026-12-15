#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEditor;
using UnityEngine;
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal sealed class TraceWriteSession
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        private readonly string member, projectRoot;
        private readonly Type ownerType;
        private readonly Object target;
        private readonly string targetId;
        private readonly int capacity, stackDepth, seconds;
        private readonly bool includeUndo;
        private readonly TraceWrite.Observer observer;
        private readonly int mainThread = Thread.CurrentThread.ManagedThreadId;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly List<object> events = new List<object>();
        private readonly object gate = new object();
        private string state = "recording";
        private int captureErrors;
        private bool attached;

        internal TraceWriteSession(string member, Type ownerType, Object target, int capacity, int stackDepth, int seconds, bool includeUndo)
        {
            this.member = member;
            this.ownerType = ownerType;
            this.target = target;
            this.targetId = target != null ? ToolRegistry.GetObjectId(target) : null;
            this.capacity = capacity;
            this.stackDepth = stackDepth;
            this.seconds = seconds;
            this.includeUndo = includeUndo;
            projectRoot = Application.dataPath.Substring(0, Application.dataPath.Length - "Assets".Length).Replace('\\', '/');
            observer = new TraceWrite.Observer(Matches, OnWrite);
        }

        internal void Attach()
        {
            if (attached) return;
            attached = true;
            AssemblyReloadEvents.beforeAssemblyReload += Unload;
            EditorApplication.playModeStateChanged += PlayChanged;
            EditorApplication.update += Tick;
            if (includeUndo) Undo.postprocessModifications += OnModifications;
            Volatile.Write(ref TraceWrite.Sink, observer);
        }

        private void Unload() => Finish("reloaded");

        private void PlayChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingPlayMode || change == PlayModeStateChange.ExitingEditMode) Finish("modeChanged");
        }

        private void Tick()
        {
            lock (gate) if (CanRecord()) return;
            Finish("stopped");
        }

        internal void Finish(string reason)
        {
            lock (gate) if (state == "recording") state = reason;
            if (!attached) return;
            attached = false;
            Interlocked.CompareExchange(ref TraceWrite.Sink, null, observer);
            AssemblyReloadEvents.beforeAssemblyReload -= Unload;
            EditorApplication.playModeStateChanged -= PlayChanged;
            EditorApplication.update -= Tick;
            if (includeUndo) Undo.postprocessModifications -= OnModifications;
        }

        // All event writes and state transitions share this lock. The assigned field keeps
        // its normal synchronization semantics. Ordering is notification order across threads.
        private bool CanRecord()
        {
            if (state == "recording" && clock.Elapsed.TotalSeconds >= seconds) state = "timedOut";
            return state == "recording";
        }

        private bool Matches(object owner, string label)
        {
            if (member != label || owner == null) return false;
            if (!ReferenceEquals(target, null) && !ReferenceEquals(target, owner)) return false;
            return ownerType == null || ownerType.IsAssignableFrom(owner as Type ?? owner.GetType());
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void OnWrite(string evidence, object owner, string label, object before, object after, string caller, string file, int line)
        {
            lock (gate)
            {
                if (!CanRecord()) return;
                try
                {
                    bool main = Thread.CurrentThread.ManagedThreadId == mainThread;
                    var row = NewEvent(evidence, owner, main);
                    row["frame"] = main ? (int?)Time.frameCount : null;
                    row["before"] = Snapshot(before, main);
                    row["after"] = Snapshot(after, main);
                    row["site"] = new Map { ["member"] = caller, ["file"] = SourceName(file), ["line"] = line };
                    row["stack"] = WriterStack();
                    Add(row);
                }
                catch (Exception) { captureErrors++; }
            }
        }

        private List<object> WriterStack()
        {
            // Sequence points are useful for callers, while the actual write site's file
            // and line come from the compiler even when debug symbols are unavailable.
            var rows = new List<object>();
            if (stackDepth == 0) return rows;
            var stack = new StackTrace(true);
            for (int i = 0; i < stack.FrameCount && rows.Count < stackDepth; i++)
            {
                var f = stack.GetFrame(i);
                var method = f?.GetMethod();
                if (method == null || method.DeclaringType == typeof(TraceWriteSession) || method.DeclaringType == typeof(TraceWrite)) continue;
                rows.Add(new Map
                {
                    ["type"] = method.DeclaringType?.FullName, ["method"] = method.Name,
                    ["file"] = SourceName(f.GetFileName()), ["line"] = f.GetFileLineNumber()
                });
            }
            return rows;
        }

        private string SourceName(string file)
        {
            if (string.IsNullOrEmpty(file)) return null;
            file = file.Replace('\\', '/');
            if (file.StartsWith(projectRoot, StringComparison.OrdinalIgnoreCase)) return file.Substring(projectRoot.Length);
            if (file.StartsWith("Assets/", StringComparison.Ordinal) || file.StartsWith("Packages/", StringComparison.Ordinal)) return file;
            return file.Substring(file.LastIndexOf('/') + 1);
        }

        internal UndoPropertyModification[] OnModifications(UndoPropertyModification[] changes)
        {
            if (changes == null) return null;
            lock (gate)
            {
                foreach (var change in changes)
                {
                    if (!CanRecord()) break;
                    try
                    {
                        var property = change.currentValue ?? change.previousValue;
                        if (property == null || !Matches(property.target, property.propertyPath)) continue;
                        var row = NewEvent("undoModification", property.target, true);
                        row["notificationFrame"] = Time.frameCount;
                        row["before"] = UndoValue(change.previousValue);
                        row["after"] = UndoValue(change.currentValue);
                        row["undoGroup"] = Undo.GetCurrentGroupName();
                        Add(row);
                    }
                    catch (Exception) { captureErrors++; }
                }
            }
            return changes;
        }

        private object UndoValue(PropertyModification value)
        {
            if (value == null) return null;
            return ReferenceEquals(value.objectReference, null) ? Snapshot(value.value, true) : Snapshot(value.objectReference, true);
        }

        private Map NewEvent(string evidence, object owner, bool main)
        {
            return new Map
            {
                ["sequence"] = events.Count + 1, ["evidence"] = evidence, ["member"] = member,
                ["elapsedMs"] = clock.ElapsedMilliseconds, ["threadId"] = Thread.CurrentThread.ManagedThreadId,
                ["owner"] = owner is Type t ? new Map { ["staticType"] = t.FullName } : Identity(owner, main)
            };
        }

        private static Map Identity(object value, bool main)
        {
            var result = new Map { ["type"] = value.GetType().FullName };
            if (main && value is Object obj) result["instanceId"] = ToolRegistry.GetObjectId(obj);
            else result["managedIdentityHash"] = RuntimeHelpers.GetHashCode(value);
            return result;
        }

        // Copy only known value types. Running arbitrary getters, enumerators or ToString()
        // inside a game's write site could change the game or recursively call the probe.
        private static object Snapshot(object value, bool main)
        {
            if (value == null) return null;
            if (value is TraceWrite.Unavailable unavailable) return new Map { ["getterError"] = unavailable.Reason };
            if (value is string s) return s.Length <= 512 ? (object)s : new Map { ["prefix"] = s.Substring(0, 512), ["length"] = s.Length };
            var type = value.GetType();
            if (type.IsPrimitive || type.IsEnum || value is decimal || value is Vector2 || value is Vector3 ||
                value is Vector4 || value is Quaternion || value is Color || value is Rect || value is Vector2Int || value is Vector3Int)
                return WaitConditionEvaluator.ToJsonSafe(value);
            return type.IsValueType ? new Map { ["type"] = type.FullName, ["valueUnavailable"] = true } : Identity(value, main);
        }

        private void Add(Map row)
        {
            events.Add(row);
            if (events.Count == capacity)
            {
                state = "full";
                Interlocked.CompareExchange(ref TraceWrite.Sink, null, observer);
            }
        }

        internal Map Result(int offset = 0, int limit = 0)
        {
            lock (gate)
            {
                CanRecord();
                var result = new Map
                {
                    ["traceId"] = Id, ["state"] = state, ["member"] = member, ["ownerType"] = ownerType?.FullName,
                    ["targetId"] = targetId, ["includeUndo"] = includeUndo,
                    ["coverage"] = includeUndo ? "instrumented assignments and matching Editor Undo notifications" : "instrumented assignments only",
                    ["count"] = events.Count, ["capacity"] = capacity, ["captureErrors"] = captureErrors
                };
                if (limit > 0)
                {
                    offset = Math.Min(offset, events.Count);
                    int count = Math.Min(limit, events.Count - offset);
                    result["events"] = events.GetRange(offset, count);
                    result["nextOffset"] = offset + count;
                    result["hasMore"] = offset + count < events.Count;
                }
                return result;
            }
        }
    }
}
#endif
