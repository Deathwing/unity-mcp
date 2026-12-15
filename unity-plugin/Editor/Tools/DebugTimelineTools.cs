#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
#if UNITY_MCP_HAS_INPUTSYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    // One observer per Editor. No changes to the PlayerLoop or application time scale.
    internal static class DebugTimelineTools
    {
        private static Trace current;

        [MCPTool("debug_timeline", Description = "Trace Play frames with watches, logs, buttons and a trigger PNG.",
            Details = "One active trace per Editor. watches: [{name, member, target? | findType?, includeNonPublic?}] uses wait_for member paths. Put op and value on ONE watch to trigger (changed needs no value). Retains the last before samples plus the trigger and after samples. Sampling happens once per distinct frame observed on Editor update, not every physics step. Errors and skipped frames are reported. Stops after 120 seconds, on Play exit or on stop. Read before domain reload, which clears memory. Only observe trusted getters.",
            Tags = new[] { "observability", "testing" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "start", "read", "status", "mark", "stop", "clear" }, Description = "start in Play. status gives the traceId.")]
        [MCPParam("traceId", Description = "Required except start/status.")]
        [MCPParam("watches", Type = "array", ItemType = "object", Description = "1–12 named watches, e.g. [{name:'y',target:'/Hero',member:'transform.position.y',op:'greaterThan',value:1}].")]
        [MCPParam("before", Type = "number", Description = "Rolling history length, 1–300 (default 90).")]
        [MCPParam("after", Type = "number", Description = "Samples after the first trigger, 0–120 (default 15).")]
        [MCPParam("capture", EnumValues = new[] { "camera", "screen" }, Description = "Trigger PNG from MainCamera or last Game view.")]
        [MCPParam("controls", Type = "array", ItemType = "string", Description = "Input System buttons, e.g. <Keyboard>/space.")]
        [MCPParam("logs", Type = "boolean", Description = "Main-thread logs (default true).")]
        [MCPParam("label", Description = "mark: text for the next observed frame.")]
        [MCPParam("offset", Type = "number", Description = "read: skip N rows.")]
        [MCPParam("limit", Type = "number", Description = "read: 1–60 rows (default 20).")]
        internal static object Timeline(Map args)
        {
            string action = ToolRegistry.GetString(args, "action");
            if (action == "start")
            {
                if (current?.Running == true) return ToolError.InvalidArgs("A trace is active. Check status and stop it first.");
                if (!TryConfigure(args, out var next, out var error)) return ToolError.InvalidArgs(error);
                if (!EditorApplication.isPlaying) return ToolError.InvalidArgs("Start a trace in Play mode.");
                current = next;
                current.Attach();
                return current.Result();
            }
            if (action == "status" && current == null) return new Map { ["state"] = "idle" };
            string id = ToolRegistry.GetString(args, "traceId");
            if (current == null || (id != current.Id && (action != "status" || id.Length != 0)))
                return ToolError.InvalidArgs("No matching traceId. Check status. Domain reload discards traces.");
            switch (action)
            {
                case "read":
                    var offset = ToolRegistry.GetInt(args, "offset");
                    var limit = ToolRegistry.GetInt(args, "limit", 20);
                    if (offset < 0 || limit < 1 || limit > 60) return ToolError.InvalidArgs("Use offset >= 0 and limit 1–60.");
                    return current.Result(offset, limit);
                case "stop": current.Finish("stopped"); break;
                case "clear":
                    current.Finish("cleared");
                    current = null;
                    return new Map { ["state"] = "idle", ["cleared"] = id };
                case "mark":
                    var label = ToolRegistry.GetString(args, "label");
                    if (!current.Running || string.IsNullOrWhiteSpace(label) || label.Length > 128)
                        return ToolError.InvalidArgs("mark needs an active trace and a 1–128 character label.");
                    current.Event("mark", label);
                    break;
                case "status": break;
                default: return ToolError.InvalidArgs("Unknown timeline action.");
            }
            return current.Result();
        }

        internal static bool TryConfigure(Map args, out Trace trace, out string error)
        {
            trace = new Trace();
            error = null;
            trace.Before = ToolRegistry.GetInt(args, "before", 90);
            trace.After = ToolRegistry.GetInt(args, "after", 15);
            trace.Logs = ToolRegistry.GetBool(args, "logs", true);
            trace.Capture = ToolRegistry.GetString(args, "capture");
            if (trace.Before < 1 || trace.Before > 300 || trace.After < 0 || trace.After > 120)
                return Fail("before must be 1–300 and after 0–120.", out error);
            if (!(args.TryGetValue("watches", out var raw) && raw is List<object> watches) || watches.Count < 1 || watches.Count > 12)
                return Fail("Supply 1–12 watches.", out error);
            foreach (var item in watches)
            {
                if (!(item is Map spec)) return Fail("Each watch must be an object.", out error);
                string name = ToolRegistry.GetString(spec, "name");
                if (string.IsNullOrWhiteSpace(name) || name.Length > 64 || trace.Watches.ContainsKey(name))
                    return Fail("Watch names must be distinct and 1–64 characters.", out error);
                if (spec.Keys.Except(new[] { "name", "target", "findType", "includeNonPublic", "member", "op", "value" }).Any())
                    return Fail("Unknown watch parameter on " + name, out error);
                var condition = new Map(spec);
                if (spec.ContainsKey("op"))
                {
                    if (trace.Trigger != null) return Fail("Only one watch can have a trigger op.", out error);
                    trace.Trigger = name;
                }
                else
                {
                    if (spec.ContainsKey("value")) return Fail("A trigger value needs an op.", out error);
                    condition["op"] = "changed";
                }
                if (!WaitConditionEvaluator.TryParse(condition, out var parsed, out error)) return false;
                trace.Watches.Add(name, new WaitConditionEvaluator(parsed));
            }
            if (trace.Capture.Length > 0 && (trace.Trigger == null || (trace.Capture != "camera" && trace.Capture != "screen")))
                return Fail("Capture needs a trigger and source camera or screen.", out error);
            if (args.TryGetValue("controls", out var requested))
            {
#if UNITY_MCP_HAS_INPUTSYSTEM
                if (!(requested is List<object> controls) || controls.Count > 8)
                    return Fail("Supply up to 8 Input System button paths.", out error);
                foreach (var path in controls)
                {
                    if (!(path is string p) || p.Length > 128 || p.Contains("*") || string.IsNullOrWhiteSpace(p) ||
                        !(InputSystem.FindControl(p) is ButtonControl button) || trace.Buttons.Contains(button))
                        return Fail("Expected a distinct connected button path, e.g. <Keyboard>/space.", out error);
                    trace.Buttons.Add(button);
                }
#else
                return Fail("controls requires the Input System package.", out error);
#endif
            }
            return true;
        }

        private static bool Fail(string message, out string error) { error = message; return false; }

        internal sealed class Trace
        {
            internal readonly string Id = Guid.NewGuid().ToString("N");
            internal readonly Dictionary<string, WaitConditionEvaluator> Watches = new Dictionary<string, WaitConditionEvaluator>();
#if UNITY_MCP_HAS_INPUTSYSTEM
            internal readonly List<ButtonControl> Buttons = new List<ButtonControl>();
#endif
            internal int Before, After;
            internal bool Logs;
            internal string Trigger, Capture;
            internal bool Running => state == "recording";
            private string state = "recording";
            private readonly Queue<Map> rows = new Queue<Map>();
            private readonly List<object> pending = new List<object>();
            private int sampled, skipped, droppedEvents, postCount;
            private int lastFrame = -1;
            private int? triggerFrame;
            private object initial, screenshot;
            private bool initialized;
            private double start;
            private string failure;

            internal void Attach()
            {
                start = EditorApplication.timeSinceStartup;
                if (Logs) Application.logMessageReceived += OnLog;
                EditorApplication.update += Tick;
                EditorApplication.playModeStateChanged += PlayChanged;
                AssemblyReloadEvents.beforeAssemblyReload += Unload;
            }

            private void Unload() => Finish("reloaded");
            private void PlayChanged(PlayModeStateChange change)
            {
                if (change == PlayModeStateChange.ExitingPlayMode) Finish("playEnded");
            }

            internal void Finish(string reason)
            {
                if (!Running) return;
                state = reason;
                Application.logMessageReceived -= OnLog;
                EditorApplication.update -= Tick;
                EditorApplication.playModeStateChanged -= PlayChanged;
                AssemblyReloadEvents.beforeAssemblyReload -= Unload;
            }

            private void OnLog(string message, string stack, LogType type) => Event(type.ToString(), message);

            internal void Event(string kind, string message)
            {
                if (pending.Count >= 12) { droppedEvents++; return; }
                pending.Add(new Map { ["kind"] = kind, ["message"] = Clip(message), ["frame"] = Time.frameCount });
            }

            private static string Clip(string text) => text?.Length > 256 ? text.Substring(0, 255) + "…" : text;

            private void Tick()
            {
                try
                {
                    if (!Application.isPlaying) { Finish("playEnded"); return; }
                    var elapsed = EditorApplication.timeSinceStartup - start;
                    if (elapsed >= 120) { Finish("timedOut"); return; }
                    if (EditorApplication.isPaused || lastFrame == Time.frameCount) return;
                    Sample(Time.frameCount, elapsed);
                }
                catch (Exception ex) { failure = Clip(ex.Message); Finish("failed"); }
            }

            internal void Sample(int frame, double elapsed)
            {
                if (!Running || lastFrame == frame) return;
                if (lastFrame >= 0) skipped += Math.Max(0, frame - lastFrame - 1);
                lastFrame = frame;
                var values = new Map();
                var row = new Map { ["frame"] = frame, ["elapsedMs"] = Math.Round(1000 * elapsed, 2), ["values"] = values };
                var notes = new Map();
                bool hit = false;
                foreach (var pair in Watches)
                {
                    var name = pair.Key;
                    var observation = pair.Value.Observe();
                    if (!observation.Ok)
                    {
                        values[name] = new Map { ["error"] = Clip(observation.Error) };
                        if (observation.Permanent || observation.Threw) failure = name + ": " + Clip(observation.Error);
                        continue;
                    }
                    if (observation.Note != null) notes[name] = Clip(observation.Note);
                    object v = observation.Value;
                    if (v != null && !(v is string || v is UnityEngine.Object || v.GetType().IsValueType))
                    {
                        failure = name + ": select a scalar or vector member instead of an object or collection.";
                        values[name] = new Map { ["error"] = failure };
                        continue;
                    }
                    var snapshot = WaitConditionEvaluator.ToJsonSafe(v);
                    values[name] = snapshot is string text ? Clip(text) : snapshot;
                    if (triggerFrame.HasValue || name != Trigger) continue;
                    if (!initialized) { initial = v; initialized = true; }
                    var c = pair.Value.Condition;
                    var comparison = WaitConditionEvaluator.Compare(c.Op, v, c.Value, initial);
                    if (comparison.Error != null && !comparison.Transient) failure = name + ": " + Clip(comparison.Error);
                    hit = comparison.Met;
                }
#if UNITY_MCP_HAS_INPUTSYSTEM
                foreach (var button in Buttons)
                {
                    if (!button.device.added) { failure = "Input device disconnected: " + button.path; break; }
                    if (button.wasPressedThisFrame) Event("down", button.path);
                    if (button.wasReleasedThisFrame) Event("up", button.path);
                }
#endif
                if (notes.Count > 0) row["notes"] = notes;
                if (pending.Count > 0) { row["events"] = pending.ToList(); pending.Clear(); }
                rows.Enqueue(row);
                sampled++;
                if (failure != null) { Finish("failed"); return; }
                if (hit)
                {
                    row["triggered"] = true;
                    triggerFrame = frame;
                    if (!string.IsNullOrEmpty(Capture)) screenshot = CaptureFrame();
                }
                else if (triggerFrame.HasValue) postCount++;
                else if (rows.Count > Before) rows.Dequeue();
                if (triggerFrame.HasValue && postCount >= After) Finish("triggered");
            }

            private object CaptureFrame()
            {
                if (ToolDenylist.IsDisabled("camera_capture")) return ToolDenylist.Error("camera_capture");
                string path = "Library/UnityMCP/Timelines/" + Id + ".png";
                try
                {
                    if (Capture == "camera")
                        return ViewTools.CameraCapture(new Map { ["view"] = "game", ["width"] = 960, ["height"] = 540, ["outputPath"] = path });
                    if (!CaptureCore.TryCaptureScreen(out var tex, out var reason)) return new Map { ["error"] = reason };
                    try { return CaptureCore.EncodeResult(tex, path, false, 0); }
                    finally { if (tex != null) UnityEngine.Object.DestroyImmediate(tex); }
                }
                catch (Exception ex) { return new Map { ["error"] = Clip(ex.Message) }; }
            }

            internal Map Result(int offset = 0, int limit = 0)
            {
                var result = new Map {
                    ["traceId"] = Id, ["state"] = state, ["observed"] = sampled, ["retained"] = rows.Count,
                    ["skippedFrames"] = skipped, ["droppedEvents"] = droppedEvents, ["triggerFrame"] = triggerFrame,
                    ["firstFrame"] = rows.Count == 0 ? null : rows.Peek()["frame"]
                };
                if (failure != null) result["failure"] = failure;
                if (screenshot != null) result["capture"] = screenshot;
                if (pending.Count != 0) result["pendingEvents"] = pending.ToList();
                if (limit > 0)
                {
                    var page = rows.Skip(offset).Take(limit).Cast<object>().ToList();
                    result["samples"] = page;
                    result["hasMore"] = offset + page.Count < rows.Count;
                }
                return result;
            }
        }
    }
}
#endif
