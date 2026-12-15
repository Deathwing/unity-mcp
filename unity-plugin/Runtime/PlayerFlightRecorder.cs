using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;
#if UNITY_MCP_HAS_INPUTSYSTEM
using UnityEngine.InputSystem;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Runtime
{
    /// <summary>Development-player observations. Call Mark and SimulationTick on Unity's main thread.</summary>
    public static class PlayerFlightRecorder
    {
        internal const string Description = "Arm a bounded timeline with start, then status/read/marker/trigger/stop/clear with session. start: preSeconds (30), postSeconds (2), target hierarchy path, telemetry, sampleMs, screenshotMs, spikeMs, triggerOnError, triggerOnSpike. The unity_flight_recorder tool exports frozen evidence and an input replay.";
        static readonly object gate = new object();
        static Session current;
        sealed class Session
        {
            internal FlightWindow Window;
            internal FlightSpool Spool;
            internal readonly Stopwatch Clock = Stopwatch.StartNew();
            internal int SampleMs, ScreenshotMs, SpikeMs;
            internal long NextSample, NextShot;
            internal bool ErrorTrigger, SpikeTrigger, Capturing;
            internal string TargetPath;
            internal Transform Target;
#if UNITY_MCP_FLIGHT_ANIMATION
            internal Animator Animator;
#endif
            internal TelemetrySpec Telemetry;
            internal bool IsActive { get { lock (gate) return current == this && Window.Active; } }

            internal long Add(int frame, string kind, object data, int max = 8192, string trigger = null)
            {
                if (!IsActive) return 0;
                var text = MiniJSON.Serialize(data) ?? "null";
                if (text.Length > max)
                {
                    data = new Map { ["source"] = kind, ["reason"] = "entry size limit", ["chars"] = text.Length };
                    kind = "gap";
                    text = "";
                }
                else data = MiniJSON.Deserialize(text);
                lock (gate)
                {
                    if (current != this) return 0;
                    long ms = Clock.ElapsedMilliseconds;
                    var id = Window.Append(ms, frame, kind, data, text.Length);
                    if (trigger != null) Window.Trigger(ms, frame, trigger);
                    Spool?.Capture(Window, ms);
                    return id;
                }
            }
        }

        static PlayerCommandException Invalid(string why) => new PlayerCommandException("INVALID_ARGS", why);

        internal static object Command(Map args)
        {
            string action = PlayerArgs.Str(args, "action");
            if (action == "start")
            {
                if (!Application.isPlaying) throw new PlayerCommandException("PLAY_MODE_REQUIRED", "Start in a running development player.");
                lock (gate)
                    if (current != null) throw new PlayerCommandException("RECORDER_EXISTS", "Export and clear the previous session before starting.");
                string path = PlayerArgs.Str(args, "target");
                var target = path != null ? PhysicsEventTrace.Resolve(path).transform : null;
                var s = new Session {
                    Window = new FlightWindow(Number(args,"preSeconds",30,1,120)*1000, Number(args,"postSeconds",2,0,30)*1000),
                    SampleMs = Number(args,"sampleMs",100,16,5000), ScreenshotMs = Number(args,"screenshotMs",0,0,60000),
                    SpikeMs = Number(args,"spikeMs",150,1,10000), ErrorTrigger = Flag(args,"triggerOnError",true),
                    SpikeTrigger = Flag(args,"triggerOnSpike",false), Target = target, TargetPath = path,
                    Telemetry = TelemetrySpec.Parse(args.TryGetValue("telemetry", out var t) ? t : null, PlayerBridge.FindCommand)
                };
                if (s.ScreenshotMs > 0 && s.ScreenshotMs < 500) throw Invalid("screenshotMs must be 0 or at least 500.");
                if (Flag(args, "persist", false))
                {
#if UNITY_STANDALONE || UNITY_EDITOR
                    s.Spool = new FlightSpool(System.IO.Path.GetTempPath(), s.Window.Id, PlayerArgs.Str(args, "origin"),
                        Process.GetCurrentProcess().Id, PlayerBridge.FlightProcessStart, PlayerBridge.PlayerId);
#else
                    throw Invalid("Disk recovery requires a local desktop player.");
#endif
                }
#if UNITY_MCP_FLIGHT_ANIMATION
                if (target) s.Animator = target.GetComponent<Animator>();
#endif
                lock (gate) current = s;
                PlayerBridge.Stopping += Reset;
#if UNITY_MCP_HAS_INPUTSYSTEM
                InputSystem.onActionChange += OnAction;
#endif
                return Status(s);
            }
            Session session;
            lock (gate) session = current;
            if (session == null || PlayerArgs.Str(args, "session") != session.Window.Id)
                throw new PlayerCommandException("RECORDER_SESSION_MISMATCH", "Pass the session ID returned by start.");
            lock (gate)
            {
                var window = session.Window;
                var ms = session.Clock.ElapsedMilliseconds;
                window.Advance(ms);
                if (window.Frozen) session.Spool?.Capture(window, ms);
                switch (action)
                {
                    case "status": return Status(session);
                    case "read": return window.Read(Number(args,"afterSeq",0,0,int.MaxValue), Number(args,"limit",64,1,256));
                    case "stop": window.Stop(ms, Time.frameCount); session.Spool?.Capture(window, ms); break;
                    case "trigger":
                    case "marker":
                        var label = PlayerArgs.Str(args,"label");
                        if (label == null || label.Length > 256) throw Invalid("Pass a label of 1–256 characters.");
                        if (window.Frozen) throw new PlayerCommandException("RECORDER_FROZEN", "The incident window is frozen.");
                        if (action == "trigger") window.Trigger(ms, Time.frameCount, label);
                        else window.Append(ms, Time.frameCount, "marker", label, label.Length);
                        session.Spool?.Capture(window, ms);
                        break;
                    case "clear":
                        if (!window.Frozen) throw new PlayerCommandException("RECORDER_ACTIVE", "Stop the recording before clearing.");
                        session.Spool?.Clear();
                        Reset(); return new Map { ["cleared"] = true };
                    default: throw Invalid("Unknown flight recorder action.");
                }
                return Status(session);
            }
        }

        static int Number(Map args, string key, int fallback, int min, int max)
        {
            if (!args.TryGetValue(key, out var raw)) return fallback;
            if (raw is int || raw is long || raw is double || raw is float)
            {
                double d = Convert.ToDouble(raw);
                if (d >= min && d <= max && d == Math.Truncate(d)) return (int)d;
            }
            throw Invalid(key + " must be an integer between " + min + " and " + max + ".");
        }
        static bool Flag(Map args, string key, bool fallback)
        {
            if (!args.TryGetValue(key, out var raw)) return fallback;
            if (raw is bool value) return value;
            throw Invalid(key + " must be boolean.");
        }

        static Map Status(Session s)
        {
            lock (gate)
            {
                var d = s.Window.Status();
                d["elapsedMs"] = s.Clock.ElapsedMilliseconds;
                d["target"] = s.TargetPath;
                d["sampleMs"] = s.SampleMs;
                d["screenshotMs"] = s.ScreenshotMs;
                d["telemetryCommand"] = s.Telemetry?.Command;
                d["playerId"] = PlayerBridge.PlayerId;
                if (s.Spool != null) d["checkpoint"] = s.Spool.Status();
                return d;
            }
        }

        static void Reset()
        {
            lock (gate) current = null;
            PlayerBridge.Stopping -= Reset;
#if UNITY_MCP_HAS_INPUTSYSTEM
            InputSystem.onActionChange -= OnAction;
#endif
        }

        static Session Active()
        {
            lock (gate) return current != null && current.Window.Active ? current : null;
        }

        /// <summary>Record project-defined variable changes, method calls or named gameplay events as JSON data.</summary>
        public static void Mark(string label, object value = null)
        {
            var s = Active();
            if (s == null) return;
            if (string.IsNullOrEmpty(label) || label.Length > 256) throw Invalid("Marker label must be 1–256 characters.");
            s.Add(Time.frameCount, "project", new Map { ["name"] = label, ["value"] = PlayerBridge.NormalizeResult(value) });
        }

        /// <summary>Record an authoritative simulation tick and selected replicated state, once per tick.</summary>
        public static void SimulationTick(int tick, object state)
        {
            var s = Active();
            if (s != null) s.Add(Time.frameCount, "simulation", new Map { ["tick"] = tick, ["state"] = PlayerBridge.NormalizeResult(state) });
        }

        internal static void Physics(Map row) => Active()?.Add(Time.frameCount, "physics", row);
        internal static void Log(Map entry, LogType type, int frame)
        {
            var s = Active();
            if (s != null) s.Add(frame, "log", entry, 10000, s.ErrorTrigger &&
                (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) ? type.ToString() : null);
        }

        internal static bool IsInput(string name) => name == "player_input" || name == "player_ui_click" ||
            name == "player_ugui_click" || name == "player_ui_key" || name == "player_ui_scroll" || name == "player_ui_pointer";

        internal static object Input(string name, Map args, Func<Map, object> handler)
        {
            var s = Active();
            if (s == null || name == "player_input" && PlayerArgs.Str(args,"action") == "status") return handler(args);
            var parameters = new Map(args);
            parameters.Remove(PlayerArgs.TimeoutKey);
            long id = s.Add(Time.frameCount, "input", new Map { ["command"] = name, ["params"] = parameters });
            try
            {
                var result = handler(args);
                if (result is Task pending) return FinishInput(s, pending, id);
                CompleteInput(s, id, result);
                return result;
            }
            catch (Exception ex) { InputError(s, id, ex); throw; }
        }

        static async Task<object> FinishInput(Session s, Task pending, long id)
        {
            try
            {
                await pending;
                var result = JsonValue.TaskResult(pending);
                CompleteInput(s, id, result);
                return result;
            }
            catch (Exception ex) { InputError(s, id, ex); throw; }
        }
        static void CompleteInput(Session s, long id, object result)
        {
            var d = result as Map;
            string code = PlayerArgs.Str(d, "code");
            s.Add(Time.frameCount, "inputResult", new Map { ["inputSeq"] = id, ["code"] = code,
                ["outcome"] = PlayerArgs.Str(d, "outcome"), ["error"] = PlayerArgs.Str(d,"error") }, 4096,
                code != null && s.ErrorTrigger ? code : null);
        }
        static void InputError(Session s, long id, Exception ex) =>
            s.Add(Time.frameCount, "inputResult", new Map { ["inputSeq"] = id, ["error"] = ex.Message }, 4096,
                s.ErrorTrigger ? "input exception" : null);

#if UNITY_MCP_HAS_INPUTSYSTEM
        static void OnAction(object subject, InputActionChange change)
        {
            var s = Active();
            if (s == null || !(subject is InputAction action) ||
                change != InputActionChange.ActionStarted && change != InputActionChange.ActionPerformed && change != InputActionChange.ActionCanceled) return;
            s.Add(Time.frameCount, "inputAction", new Map { ["action"] = action.name, ["phase"] = change.ToString(),
                ["control"] = action.activeControl?.path });
        }
#endif
        internal static void LateFrame(int frame)
        {
            var s = Active();
            if (s == null) return;
            long ms = s.Clock.ElapsedMilliseconds;
            lock (gate)
            {
                s.Window.Advance(ms);
                if (!s.Window.Active) { s.Spool?.Capture(s.Window, ms); return; }
            }
            double delta = Time.unscaledDeltaTime * 1000.0;
            if (delta >= s.SpikeMs) s.Add(frame, "spike", new Map { ["frameMs"] = delta }, 1024, s.SpikeTrigger ? "frame spike" : null);
            if (ms >= s.NextSample)
            {
                s.NextSample = ms + s.SampleMs;
                try
                {
                    var sample = new Map();
                    FrameClock.AddTo(sample);
                    if (s.Target)
                    {
                        sample["position"] = PlayerBridge.NormalizeResult(s.Target.position);
                        sample["rotation"] = PlayerBridge.NormalizeResult(s.Target.rotation);
                    }
                    else if (s.TargetPath != null) sample["targetMissing"] = true;
#if UNITY_MCP_FLIGHT_ANIMATION
                    var animator = s.Animator;
                    if (animator && animator.isActiveAndEnabled && animator.runtimeAnimatorController)
                    {
                        var layers = new List<Map>();
                        for (int i = 0; i < Math.Min(8, animator.layerCount); i++)
                            layers.Add(new Map { ["layer"] = i, ["state"] = animator.GetCurrentAnimatorStateInfo(i).fullPathHash,
                                ["next"] = animator.IsInTransition(i) ? (object)animator.GetNextAnimatorStateInfo(i).fullPathHash : null,
                                ["normalizedTime"] = animator.GetCurrentAnimatorStateInfo(i).normalizedTime });
                        sample["animation"] = layers;
                    }
#endif
                    if (s.Telemetry != null) sample["probe"] = s.Telemetry.Sample();
                    s.Add(frame, "sample", sample, 14000);
                }
                catch (Exception ex) { s.Add(frame, "gap", ex.Message); }
            }
            if (s.ScreenshotMs > 0 && ms >= s.NextShot && !s.Capturing && s.IsActive)
            {
                s.NextShot = ms + s.ScreenshotMs;
                s.Capturing = true;
                _ = Capture(s);
            }
        }

        static async Task Capture(Session s)
        {
            try
            {
                object result = PlayerCapture.Capture(new Map { ["maxResolution"] = 160 });
                if (result is Task<object> pending) result = await pending;
                var d = result as Map;
                int frame = d != null && d.TryGetValue("frame", out var f) ? Convert.ToInt32(f) : Time.frameCount;
                if (d != null && d.TryGetValue("image", out var png))
                    s.Add(frame, "screenshot", new Map { ["png"] = png, ["width"] = d["inlineWidth"], ["height"] = d["inlineHeight"] }, 160000);
                else s.Add(frame, "gap", new Map { ["source"] = "screenshot", ["code"] = PlayerArgs.Str(d,"code"), ["error"] = PlayerArgs.Str(d,"error") });
            }
            catch (Exception ex) { s.Add(Time.frameCount, "gap", new Map { ["source"] = "screenshot", ["error"] = ex.Message }); }
            finally { s.Capturing = false; }
        }
    }
}
