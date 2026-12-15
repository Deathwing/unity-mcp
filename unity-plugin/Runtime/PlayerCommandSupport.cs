// PlayerCommandSupport — pure helpers behind the built-in player commands
// (player_ui_*, player_input, player_capture): argument parsing, coordinate
// spaces, key names, UI selectors and change detection, frame statistics.
//
// Nothing here touches the Input System or UI Toolkit types (the UI input route
// is read by reflection), so it compiles in every development build and is
// unit-tested from the Editor test assembly.
// Key aliases and the selector grammar follow the Editor's simulate_input /
// ui_interact (Editor/InputKeyNames.cs, Editor/UitkSupport.cs) so the same
// arguments work against Editor play mode and a development player.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using UnityEngine;

namespace UnityMCP.Runtime
{
    internal static class PlayerArgs
    {
        public static bool Has(Dictionary<string, object> a, string key) => a != null && a.TryGetValue(key, out var v) && v != null;

        public static string Str(Dictionary<string, object> a, string key, string def = null)
        {
            if (a == null || !a.TryGetValue(key, out var v) || v == null) return def;
            var s = Convert.ToString(v, CultureInfo.InvariantCulture);
            return string.IsNullOrWhiteSpace(s) ? def : s.Trim();
        }

        public static double Dbl(Dictionary<string, object> a, string key, double def)
        {
            if (a == null || !a.TryGetValue(key, out var v) || v == null) return def;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch { throw new PlayerCommandException("INVALID_ARGS", $"'{key}' must be a number (got '{v}')."); }
        }

        /// <summary>The bridge's call timeout, added to the args of built-in commands (never sent by callers).</summary>
        public const string TimeoutKey = "__timeoutMs";

        /// <summary>What a call has left of its timeout once its handler runs: the time it waited for main-thread pickup is gone.</summary>
        public static long CallTimeLeftMs(int timeoutMs, double waitedMs) => Math.Max(0, timeoutMs - (long)Math.Max(0, waitedMs));

        public static int Int(Dictionary<string, object> a, string key, int def, int min, int max)
        {
            var d = Dbl(a, key, def);
            if (double.IsNaN(d)) return def;
            return (int)Math.Max(min, Math.Min(max, Math.Round(d)));
        }

        /// <summary>Like Int, but a value outside [min, max] is an INVALID_ARGS error instead of being clamped silently.</summary>
        public static int IntStrict(Dictionary<string, object> a, string key, int def, int min, int max, string hint = null)
        {
            if (!Has(a, key)) return def;
            var d = Dbl(a, key, def);
            if (double.IsNaN(d) || double.IsInfinity(d) || Math.Round(d) < min || Math.Round(d) > max)
                throw new PlayerCommandException("INVALID_ARGS", $"'{key}' must be between {min} and {max} (got {Convert.ToString(a[key], CultureInfo.InvariantCulture)}).{(hint != null ? " " + hint : "")}");
            return (int)Math.Round(d);
        }

        public static bool Bool(Dictionary<string, object> a, string key, bool def)
        {
            if (a == null || !a.TryGetValue(key, out var v) || v == null) return def;
            if (v is bool b) return b;
            var s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant();
            if (s == "true" || s == "1") return true;
            if (s == "false" || s == "0") return false;
            return def;
        }

        /// <summary>A string or an array of strings, as a list (empty when absent).</summary>
        public static List<string> StrList(Dictionary<string, object> a, string key)
        {
            var list = new List<string>();
            if (a == null || !a.TryGetValue(key, out var v) || v == null) return list;
            if (v is string s) { if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim()); return list; }
            if (v is System.Collections.IEnumerable e)
                foreach (var item in e)
                {
                    var str = item == null ? null : Convert.ToString(item, CultureInfo.InvariantCulture);
                    if (!string.IsNullOrWhiteSpace(str)) list.Add(str.Trim());
                }
            return list;
        }

        /// <summary>Structured failure returned as a command result: {error, code, hint?, …extra}.</summary>
        public static Dictionary<string, object> Error(string code, string message, string hint = null, Dictionary<string, object> extra = null)
        {
            var d = new Dictionary<string, object> { { "error", message }, { "code", code } };
            if (hint != null) d["hint"] = hint;
            if (extra != null) foreach (var kv in extra) d[kv.Key] = kv.Value;
            return d;
        }

        public static Dictionary<string, object> Xy(Vector2 v) => new Dictionary<string, object> { { "x", Math.Round(v.x, 2) }, { "y", Math.Round(v.y, 2) } };

        public static Dictionary<string, object> RectJson(Rect r) => new Dictionary<string, object>
        {
            { "x", Math.Round(r.x, 2) }, { "y", Math.Round(r.y, 2) }, { "width", Math.Round(r.width, 2) }, { "height", Math.Round(r.height, 2) }
        };
    }

    /// <summary>A timed hold, read like simulate_input's: holdMs alone means holdFrames 1 and holdMs; both are minimums that must elapse (about max(1 frame, holdMs)).</summary>
    internal struct PlayerHold
    {
        public const int MaxFrames = 3600;
        public const int MaxMs = 60000;

        public int Frames;
        public int Ms;

        public static PlayerHold Parse(Dictionary<string, object> a, int defaultFrames)
        {
            var ms = PlayerArgs.IntStrict(a, "holdMs", 0, 0, MaxMs);
            var frames = PlayerArgs.Has(a, "holdFrames") ? PlayerArgs.IntStrict(a, "holdFrames", defaultFrames, 1, MaxFrames) : (ms > 0 ? 1 : defaultFrames);
            return new PlayerHold { Frames = frames, Ms = ms };
        }

        /// <summary>Wall time <paramref name="presses"/> holds take at least, with frames counted at <paramref name="frameMs"/>.</summary>
        public long BudgetMs(int presses, double frameMs) => (long)(presses * Math.Max(Ms, Frames * frameMs));
    }

    /// <summary>
    /// Which parameters each player_input action uses. Anything else is rejected instead of silently ignored
    /// (holdMs on an action that does not hold, deltaY outside scroll …). Keys starting with "__" are the bridge's own.
    /// </summary>
    internal static class PlayerInputParams
    {
        public static readonly string[] Global = { "action", "settleFrames", "releaseAfterMs", "exclusive" };

        private static readonly Dictionary<string, string[]> s_Actions = new Dictionary<string, string[]>
        {
            { "status", new string[0] },
            { "release_all", new[] { "removeDevices" } },
            { "key_down", new[] { "key", "keys" } },
            { "key_up", new[] { "key", "keys" } },
            { "key_press", new[] { "key", "keys", "holdFrames", "holdMs", "observeSubmit", "requireIdle" } },
            { "gamepad", new[] { "button", "stick", "trigger", "mode", "x", "y", "value", "holdMs", "holdFrames", "observeSubmit" } },
            { "keys_set", new[] { "key", "keys", "steps" } },
            { "mouse_move", new[] { "x", "y", "space", "diagnose" } },
            { "mouse_click", new[] { "x", "y", "space", "allowOutside", "button", "clickCount", "holdFrames", "holdMs", "diagnose" } },
            { "mouse_down", new[] { "x", "y", "space", "allowOutside", "button", "diagnose" } },
            { "mouse_up", new[] { "x", "y", "space", "button", "diagnose" } },
            { "mouse_drag", new[] { "x", "y", "space", "allowOutside", "toX", "toY", "button", "durationMs", "steps" } },
            { "scroll", new[] { "x", "y", "space", "allowOutside", "deltaX", "deltaY", "diagnose" } }
        };

        public static IEnumerable<string> Actions => s_Actions.Keys;

        public static bool IsAction(string action) => action != null && s_Actions.ContainsKey(action);

        /// <summary>Actions that place the pointer themselves (exclusive:true never parks it for them).</summary>
        public static bool MovesPointer(string action) => action != null && (action.StartsWith("mouse_", StringComparison.Ordinal) || action == "scroll");

        /// <summary>
        /// Whether exclusive:true parks the virtual pointer before <paramref name="action"/>: only for a call that does not
        /// place it itself (key / status), at its x/y, or at the mouse actions' default point while the pointer has no
        /// position yet. A park is a jump without delta, so doing it before a mouse action would eat that move's delta.
        /// </summary>
        public static bool ParksPointer(string action, bool hasPoint, bool pointerKnown) => !MovesPointer(action) && (hasPoint || !pointerKnown);

        public static IEnumerable<string> Supported(string action) => s_Actions.TryGetValue(action, out var own) ? own.Concat(Global) : Global;

        public static void Validate(string action, Dictionary<string, object> args)
        {
            if (args == null || !s_Actions.TryGetValue(action, out var own)) return;
            if (args.TryGetValue("requireIdle", out var idle) && (action != "key_press" || !(idle is bool)))
                throw new PlayerCommandException("INVALID_ARGS", "requireIdle must be a boolean on key_press only.");
            if (args.TryGetValue("observeSubmit", out var observeSubmit) && observeSubmit != null && !(observeSubmit is bool))
                throw new PlayerCommandException("INVALID_ARGS", "observeSubmit must be a boolean.");
            // exclusive:true parks the virtual pointer at x/y, so a key action may carry them.
            var exclusive = PlayerArgs.Bool(args, "exclusive", false);
            var unused = new List<string>();
            foreach (var kv in args)
            {
                if (kv.Value == null || kv.Key.StartsWith("__", StringComparison.Ordinal)) continue;
                if (Array.IndexOf(Global, kv.Key) >= 0 || Array.IndexOf(own, kv.Key) >= 0) continue;
                if (exclusive && (kv.Key == "x" || kv.Key == "y" || kv.Key == "space")) continue;
                unused.Add(kv.Key);
            }
            if (unused.Count == 0) return;
            var hint = unused.Contains("holdMs") || unused.Contains("holdFrames") ? " Timed holds: key_press / mouse_click holdMs or holdFrames (key_down / mouse_down leave input held until key_up / mouse_up)." : "";
            throw new PlayerCommandException("INVALID_ARGS", $"{action} does not use {string.Join(", ", unused)}; its parameters are {string.Join(", ", Supported(action))}.{hint}");
        }
    }

    /// <summary>
    /// player_input keys_set: the held key set each step replaces. A step's keys are the COMPLETE set held after it, so
    /// keys no longer wanted are released and new ones pressed in one keyboard state event — one input update, one
    /// frame — instead of a key_up and a key_down in two calls. Keys are Input System Key values (ints), so this
    /// compiles and is tested without the package.
    /// </summary>
    internal static class HeldKeySet
    {
        public const int MaxSteps = 32;
        private static readonly string[] StepParams = { "key", "keys", "holdFrames", "holdMs" };

        /// <summary>One step: the complete held set, and how long it is held (from its event) before the next step or the end of the call.</summary>
        public sealed class Step
        {
            public List<int> Keys;
            public PlayerHold Hold;
        }

        /// <summary>What one step's state event changes, each list ascending.</summary>
        public sealed class Change
        {
            public List<int> Before;
            public List<int> After;
            public List<int> Released;
            public List<int> Pressed;
            public List<int> Kept;
        }

        public static Change Plan(IEnumerable<int> held, IEnumerable<int> wanted)
        {
            var before = held.Distinct().OrderBy(k => k).ToList();
            var after = wanted.Distinct().OrderBy(k => k).ToList();
            return new Change
            {
                Before = before,
                After = after,
                Released = before.Except(after).ToList(),
                Pressed = after.Except(before).ToList(),
                Kept = before.Intersect(after).ToList()
            };
        }

        /// <summary>
        /// A call whose every step holds nothing (keys:[]) only releases: after a hold broken by a takeover it still runs,
        /// like key_up, and reports the interruption. Any step holding a key would make the virtual keyboard current again
        /// with that key down — a replayed press — so such a call is refused then, like key_down.
        /// </summary>
        public static bool ReleasesOnly(IEnumerable<Step> steps) => steps.All(s => s.Keys.Count == 0);

        /// <summary>Wall time the steps take at least: each is held for its acknowledgement frame and its holdFrames / holdMs.</summary>
        public static long BudgetMs(IEnumerable<Step> steps, double frameMs) => steps.Sum(s => s.Hold.BudgetMs(1, frameMs));

        /// <summary>
        /// keys / key alone is one step, held for its acknowledgement frame; steps is 1–MaxSteps objects {keys | key,
        /// holdFrames, holdMs}. Every step and key is checked before anything is queued (a call that fails changes nothing).
        /// <paramref name="resolveKey"/> turns a key name into its Key value or throws INVALID_ARGS.
        /// </summary>
        public static List<Step> ParseSteps(Dictionary<string, object> args, Func<string, int> resolveKey)
        {
            var hasKeys = PlayerArgs.Has(args, "keys") || PlayerArgs.Has(args, "key");
            if (!PlayerArgs.Has(args, "steps"))
            {
                if (!hasKeys)
                    throw new PlayerCommandException("INVALID_ARGS", "keys_set needs keys — the complete set of keys to hold afterwards ([] releases every key) — or steps.");
                return new List<Step> { new Step { Keys = ResolveKeys(args, resolveKey), Hold = new PlayerHold { Frames = 1 } } };
            }
            if (hasKeys) throw new PlayerCommandException("INVALID_ARGS", "Pass keys (one held set) or steps (a sequence of held sets), not both.");
            if (!(args["steps"] is System.Collections.IList list) || args["steps"] is string)
                throw new PlayerCommandException("INVALID_ARGS", "steps must be an array of {keys, holdFrames | holdMs} objects.");
            if (list.Count < 1 || list.Count > MaxSteps)
                throw new PlayerCommandException("INVALID_ARGS", $"steps must hold 1 to {MaxSteps} steps (got {list.Count}).");
            var steps = new List<Step>();
            for (var i = 0; i < list.Count; i++)
            {
                if (!(list[i] is Dictionary<string, object> s))
                    throw new PlayerCommandException("INVALID_ARGS", $"steps[{i}] must be an object {{keys, holdFrames | holdMs}}.");
                var unused = s.Where(kv => kv.Value != null && Array.IndexOf(StepParams, kv.Key) < 0).Select(kv => kv.Key).ToList();
                if (unused.Count > 0)
                    throw new PlayerCommandException("INVALID_ARGS", $"steps[{i}] does not use {string.Join(", ", unused)}; a step has keys (or key), holdFrames and holdMs.");
                if (!PlayerArgs.Has(s, "keys") && !PlayerArgs.Has(s, "key"))
                    throw new PlayerCommandException("INVALID_ARGS", $"steps[{i}] needs keys: the complete set held during that step ([] = none).");
                try { steps.Add(new Step { Keys = ResolveKeys(s, resolveKey), Hold = PlayerHold.Parse(s, 1) }); }
                catch (PlayerCommandException ex) { throw new PlayerCommandException(ex.Code, $"steps[{i}]: {ex.Message}"); }
            }
            return steps;
        }

        private static List<int> ResolveKeys(Dictionary<string, object> a, Func<string, int> resolveKey)
        {
            // Only an explicit empty array releases: a blank name (an empty template value) is a mistake, never "hold nothing".
            foreach (var param in new[] { "keys", "key" })
            {
                if (!a.TryGetValue(param, out var v) || v == null) continue;
                var blank = v is string s ? string.IsNullOrWhiteSpace(s)
                    : v is System.Collections.IEnumerable items && items.Cast<object>().Any(item => string.IsNullOrWhiteSpace(item == null ? null : Convert.ToString(item, CultureInfo.InvariantCulture)));
                if (blank) throw new PlayerCommandException("INVALID_ARGS", $"'{param}' holds an empty key name: name every key to hold, or pass keys:[] to release every key.");
            }
            var names = PlayerArgs.StrList(a, "keys");
            var single = PlayerArgs.Str(a, "key");
            if (single != null) names.Insert(0, single);
            return names.Select(resolveKey).Distinct().ToList();
        }
    }

    /// <summary>
    /// The `timing` member of a reply frame: where one call's time went on the player (receipt → main-thread pickup →
    /// result → serialized frame), numbers only. It is spliced into the frame after serializing, so measuring the
    /// serialization never serializes twice.
    /// </summary>
    internal static class PlayerReplyTiming
    {
        public static Dictionary<string, object> Json(double queuedMs, double runMs, double serializeMs, int startFrame, int endFrame, int settleFrames, double startRealtime)
        {
            var d = new Dictionary<string, object>();
            if (queuedMs >= 0) d["queuedMs"] = Math.Round(queuedMs, 2);
            if (runMs >= 0) d["runMs"] = Math.Round(runMs, 2);
            d["serializeMs"] = Math.Round(Math.Max(0, serializeMs), 2);
            if (startFrame >= 0) d["startFrame"] = startFrame;
            if (endFrame >= 0) d["endFrame"] = endFrame;
            if (startFrame >= 0 && endFrame >= startFrame) d["frames"] = endFrame - startFrame;
            if (settleFrames >= 0) d["settleFrames"] = settleFrames;
            if (startRealtime >= 0) d["startRealtime"] = Math.Round(startRealtime, 4);
            return d;
        }

        /// <summary>Adds "name":valueJson as the last member of the serialized object <paramref name="objectJson"/>; anything else is returned as is.</summary>
        public static string AppendMember(string objectJson, string name, string valueJson)
        {
            if (string.IsNullOrEmpty(objectJson) || string.IsNullOrEmpty(valueJson) || objectJson[0] != '{' || objectJson[objectJson.Length - 1] != '}') return objectJson;
            var empty = objectJson.Length == 2;
            return objectJson.Substring(0, objectJson.Length - 1) + (empty ? "" : ",") + "\"" + name + "\":" + valueJson + "}";
        }

        /// <summary>The settleFrames a call passed as a number, else -1 (commands with their own default report it through CallContext).</summary>
        public static int RequestedSettleFrames(Dictionary<string, object> args)
        {
            if (args == null || !args.TryGetValue("settleFrames", out var v) || !(v is long || v is int || v is double)) return -1;
            try { return (int)Math.Max(-1, Math.Min(int.MaxValue, Math.Round(Convert.ToDouble(v, CultureInfo.InvariantCulture)))); }
            catch { return -1; }
        }
    }

    /// <summary>
    /// Which device was current (Keyboard.current / Mouse.current) after each input update while player_input's
    /// virtual devices exist. Another device becoming current — physical, or one the game created (on-screen
    /// control) — is a takeover: game code reading .current then sees that device, with nothing held, so a held
    /// virtual gesture ends for it.
    /// </summary>
    internal sealed class InputTakeoverLog
    {
        public sealed class Takeover
        {
            public int Seq;
            public string Kind;
            public string Device;
            public int Frame;
            public long Ms;
            public bool WhileHeld;
            /// <summary>False for a device created by script (on-screen control, VirtualMouseInput) rather than reported by the platform.</summary>
            public bool Native = true;

            public Dictionary<string, object> Json() => new Dictionary<string, object>
            {
                { "kind", Kind }, { "device", Device }, { "native", Native }, { "frame", Frame }, { "ms", Ms }, { "whileHeld", WhileHeld }
            };
        }

        public const int MaxEntries = 32;
        private readonly Dictionary<string, string> m_Last = new Dictionary<string, string>();
        public readonly List<Takeover> Entries = new List<Takeover>();
        /// <summary>Per kind: takeovers during a hold that is still held (not released since).</summary>
        private readonly Dictionary<string, List<Takeover>> m_Broken = new Dictionary<string, List<Takeover>>();

        /// <summary>Sequence number of the latest takeover (0 = none yet).</summary>
        public int Seq { get; private set; }

        /// <summary>
        /// Called after each input update with the device current for <paramref name="kind"/>. Records a takeover when
        /// another device replaces the virtual one, or is current while virtual input is held (first sighting).
        /// </summary>
        public Takeover Observe(string kind, string currentName, bool currentIsVirtual, bool held, int frame, long ms, bool native = true)
        {
            var had = m_Last.TryGetValue(kind, out var last);
            var now = currentIsVirtual ? null : (currentName ?? "(none)");
            m_Last[kind] = now;
            if (now == null) return null;
            if (had && last == now) return null;
            var fromVirtual = had && last == null;
            if (!fromVirtual && !held) return null;
            var t = new Takeover { Seq = ++Seq, Kind = kind, Device = now, Frame = frame, Ms = ms, WhileHeld = held, Native = native };
            Entries.Add(t);
            if (Entries.Count > MaxEntries) Entries.RemoveAt(0);
            if (held)
            {
                if (!m_Broken.TryGetValue(kind, out var broken)) m_Broken[kind] = broken = new List<Takeover>();
                if (broken.Count < 8) broken.Add(t);
            }
            return t;
        }

        public IEnumerable<Takeover> Since(int seq) => Entries.Where(t => t.Seq > seq);

        /// <summary>Forget which device was current (a new session starts from scratch); the sequence keeps counting.</summary>
        public void ResetBaseline() => m_Last.Clear();

        // ─── Holds broken by a takeover ──────────────────────────────
        // The virtual device still holds the key / button. Anything that presses or moves would make it current again
        // with that input down — the game would see a fresh press, a partial gesture replayed — so such calls are
        // refused until the held input is released (key_up / mouse_up / release_all, or the session ends).

        /// <summary>Takeovers that broke a hold of <paramref name="kind"/> (null = any kind) that is still held, oldest first.</summary>
        public List<Takeover> Interrupted(string kind = null) =>
            kind == null ? m_Broken.Values.SelectMany(x => x).OrderBy(t => t.Seq).ToList()
                : m_Broken.TryGetValue(kind, out var list) ? list.ToList() : new List<Takeover>();

        public bool IsInterrupted(string kind) => m_Broken.ContainsKey(kind);

        /// <summary>The held input of <paramref name="kind"/> was released: its interruption is over.</summary>
        public void Released(string kind) => m_Broken.Remove(kind);

        public void ReleasedAll() => m_Broken.Clear();

        /// <summary>The kinds a player_input action releases (key_up, mouse_up, release_all); null for one that presses or moves.</summary>
        public static string[] ReleaseKinds(string action)
        {
            switch (action)
            {
                case "key_up": return new[] { "keyboard" };
                case "mouse_up": return new[] { "mouse" };
                case "release_all": return new[] { "keyboard", "mouse" };
                default: return null;
            }
        }

        /// <summary>True when <paramref name="action"/> must not run because a broken hold is still held; status and release actions always run.</summary>
        public bool Blocks(string action) => m_Broken.Count > 0 && action != "status" && ReleaseKinds(action) == null;
    }

    /// <summary>
    /// player_input calls that change a device's input run one at a time per device (fail closed). A call
    /// that would press, release or move on a device while another call still holds or sequences input there is refused
    /// with INPUT_BUSY and changes nothing: queued on top, it would replace the held keys under the running call, whose
    /// report would then be wrong. status runs any time; release_all interrupts (the running call ends with
    /// INPUT_RELEASED) and holds both devices itself until it answers; the keyboard and the mouse are separate devices,
    /// so a key hold and a click can overlap.
    /// </summary>
    internal sealed class InputCallGate
    {
        /// <summary>What a running call is doing (Call.Phase); null: queuing input or waiting for its acknowledgement.</summary>
        public const string HoldingPhase = "holding", SettlingPhase = "settling", ReleasingPhase = "releasing";

        public sealed class Call
        {
            public string Action;
            public string[] Devices;
            public int StartFrame;
            public long StartMs;
            /// <summary>About how long the call takes from its start: holds, steps, acknowledgement and settle frames.</summary>
            public long ExpectedMs;
            /// <summary>Where a sequence is, e.g. "step 2 of 3"; null when there is nothing to add.</summary>
            public string Progress;
            /// <summary>Holding (a timed hold), Settling (its settle frames: it queues nothing more), Releasing, or null.</summary>
            public string Phase;

            public Dictionary<string, object> Json(int frame, long nowMs)
            {
                var d = new Dictionary<string, object>
                {
                    { "action", Action },
                    { "devices", Devices.Cast<object>().ToList() },
                    { "phase", Phase ?? "running" },
                    { "startFrame", StartFrame },
                    { "runningFrames", frame - StartFrame },
                    { "runningMs", nowMs - StartMs },
                    { "expectedRemainingMs", Math.Max(0, StartMs + ExpectedMs - nowMs) }
                };
                if (Progress != null) d["progress"] = Progress;
                return d;
            }

            /// <summary>What the call is doing on <paramref name="devices"/>, as INPUT_BUSY words it.</summary>
            public string Doing(string devices)
            {
                switch (Phase)
                {
                    case HoldingPhase: return $"is still holding the {devices}";
                    case SettlingPhase: return $"is waiting out its settle frames on the {devices} (it queues nothing more)";
                    case ReleasingPhase: return $"is releasing the {devices}";
                    default: return $"is still running on the {devices}";
                }
            }
        }

        public static readonly string[] None = new string[0], Keyboard = { "keyboard" }, Mouse = { "mouse" }, Gamepad = { "gamepad" }, All = { "keyboard", "mouse", "gamepad" }, Both = { "keyboard", "mouse" };

        private readonly List<Call> m_Running = new List<Call>();

        /// <summary>The devices a player_input action changes; none for status and release_all.</summary>
        public static string[] DevicesOf(string action)
        {
            switch (action)
            {
                case "gamepad": return Gamepad;
                case "key_down": case "key_up": case "key_press": case "keys_set": return Keyboard;
                case "mouse_move": case "mouse_click": case "mouse_down": case "mouse_up": case "mouse_drag": case "scroll": return Mouse;
                default: return None;
            }
        }

        public IReadOnlyList<Call> Running => m_Running;

        /// <summary>The running call that holds any of <paramref name="devices"/>, or null.</summary>
        public Call Holding(IEnumerable<string> devices) => m_Running.FirstOrDefault(c => c.Devices.Intersect(devices).Any());

        public Call Enter(string action, string[] devices, int frame, long nowMs, long expectedMs)
        {
            var call = new Call { Action = action, Devices = devices, StartFrame = frame, StartMs = nowMs, ExpectedMs = Math.Max(0, expectedMs) };
            if (devices.Length > 0) m_Running.Add(call);
            return call;
        }

        public void Exit(Call call) => m_Running.Remove(call);

        /// <summary>release_all, the idle release or a bridge stop: the running calls end at their next frame (INPUT_RELEASED) and hold no device from now on.</summary>
        public void ReleaseAll() => m_Running.Clear();

        /// <summary>
        /// The INPUT_BUSY refusal of <paramref name="action"/>: the running call, what it is doing, since when, and about how
        /// long it still takes. retryable: the same call succeeds once the running one has answered.
        /// </summary>
        public static Dictionary<string, object> Busy(string action, Call running, int frame, long nowMs)
        {
            var json = running.Json(frame, nowMs);
            var devices = string.Join(" and ", running.Devices);
            // release_all holds both devices for its one release frame: nothing to interrupt, no other device to use.
            var releaseAll = running.Action == "release_all";
            var under = releaseAll
                ? $"{action} would change devices release_all is releasing (and by default removing)"
                : $"{action} would change the {devices} under it, and its report would no longer be true";
            return PlayerArgs.Error("INPUT_BUSY",
                $"{running.Action}{(running.Progress != null ? $" ({running.Progress})" : "")} {running.Doing(devices)}: it started at frame {running.StartFrame}, {json["runningMs"]} ms ago, and runs about {json["expectedRemainingMs"]} ms more. Nothing was queued: {under}.",
                releaseAll
                    ? "release_all answers one frame after it queued the release: send this call after its reply (a player call, not a job: there is nothing to poll). status runs alongside."
                    : "Send this call after that one's reply (a player call, not a job: there is nothing to poll), or interrupt it with release_all (which releases both devices, ends exclusive and by default removes the virtual devices), after which it reports INPUT_RELEASED. status, and calls on the other device (keys while a mouse call runs, or the reverse), run alongside — not one that starts or ends exclusive or parks the pointer, which changes both.",
                new Dictionary<string, object> { { "retryable", true }, { "running", json } });
        }
    }

    /// <summary>
    /// One timed hold of player_input — a key_press, a keys_set step, a mouse_click press, a drag — checked once per frame:
    /// the held input must stay exactly what the call queued. Only once it was seen held does a different reading mean
    /// something else changed it (game code writing or resetting the device); before that the event may simply not be
    /// processed yet (queued). The hold is then measured until the last frame it was seen intact.
    /// </summary>
    internal sealed class HeldInputWatch
    {
        public readonly int PressedFrame;
        public readonly long PressedMs;
        public bool Seen { get; private set; }
        public int LastIntactFrame { get; private set; }
        public long LastIntactMs { get; private set; }
        /// <summary>The frame the change was seen, or -1.</summary>
        public int ChangedAt { get; private set; } = -1;

        public HeldInputWatch(int pressedFrame, long pressedMs)
        {
            PressedFrame = LastIntactFrame = pressedFrame;
            PressedMs = LastIntactMs = pressedMs;
        }

        /// <summary>One frame's reading; false once the hold was overridden (seen intact before, and not now).</summary>
        public bool Observe(bool intact, int frame, long ms)
        {
            if (intact)
            {
                if (ChangedAt >= 0) return false;
                Seen = true;
                LastIntactFrame = frame;
                LastIntactMs = ms;
                return true;
            }
            if (!Seen) return true;
            if (ChangedAt < 0) ChangedAt = frame;
            return false;
        }

        /// <summary>
        /// The device still held the input in <paramref name="frame"/>, where the hold stops without a reading that counts it:
        /// a release queued in that frame (processed by the next input update), a re-resolve of the game's bindings or a
        /// takeover while the device still reads the input. The hold is measured until then; never shortened.
        /// </summary>
        public void HeldThrough(int frame, long ms)
        {
            if (frame <= LastIntactFrame) return;
            LastIntactFrame = frame;
            LastIntactMs = ms;
        }

        /// <summary>Frames and milliseconds from the press to the last frame the hold was seen intact.</summary>
        public int HeldFrames => LastIntactFrame - PressedFrame;
        public long HeldMs => LastIntactMs - PressedMs;
    }

    /// <summary>
    /// exclusive:true bookkeeping: which physical keyboard / pointer devices player_input disabled, so the restore
    /// re-enables exactly those — never one the Input System had disabled itself (focus loss, …). Devices the game
    /// created by script (on-screen controls, a VirtualMouseInput cursor) are left alone: disabling them would break
    /// game features, and the virtual devices are kept current anyway.
    /// </summary>
    internal sealed class InputIsolation
    {
        public sealed class Device
        {
            public int Id;
            public string Name;
            public string Kind;
            public bool Enabled;
            public bool Virtual;
            /// <summary>Created by script, not reported by the platform (InputDevice.native false).</summary>
            public bool Software;

            public Dictionary<string, object> Json() => new Dictionary<string, object> { { "id", Id }, { "name", Name }, { "kind", Kind } };
        }

        /// <summary>Kinds that compete with the virtual keyboard / mouse for .current (null kind = not isolated).</summary>
        public static readonly string[] Kinds = { "keyboard", "mouse", "pen", "touchscreen", "pointer" };

        public readonly List<Device> Disabled = new List<Device>();
        public readonly List<Device> SkippedAlreadyDisabled = new List<Device>();
        public readonly List<Device> SkippedSoftware = new List<Device>();
        public bool Active { get; private set; }

        /// <summary>Starts isolation: returns the devices to disable (enabled, physical, of an isolated kind) and records them.</summary>
        public List<Device> Begin(IEnumerable<Device> devices)
        {
            var disable = new List<Device>();
            Active = true;
            foreach (var d in devices) if (Admit(d) is Device x) disable.Add(x);
            return disable;
        }

        /// <summary>
        /// A device added (or reconnected) while isolation is active: the device to disable, or null. A recorded device
        /// that comes back enabled — Reconnected keeps its id — is returned again so it is disabled again.
        /// </summary>
        public Device Admit(Device d)
        {
            if (!Active || d == null || d.Virtual || Array.IndexOf(Kinds, d.Kind) < 0) return null;
            if (Disabled.FirstOrDefault(x => x.Id == d.Id) is Device recorded) return d.Enabled ? recorded : null;
            if (d.Software)
            {
                if (!SkippedSoftware.Any(x => x.Id == d.Id)) SkippedSoftware.Add(d);
                return null;
            }
            if (!d.Enabled)
            {
                if (!SkippedAlreadyDisabled.Any(x => x.Id == d.Id)) SkippedAlreadyDisabled.Add(d);
                return null;
            }
            Disabled.Add(d);
            return d;
        }

        /// <summary>A recorded device could not be disabled after all.</summary>
        public void Forget(int id) => Disabled.RemoveAll(x => x.Id == id);

        /// <summary>Ends isolation: the recorded devices still present, to re-enable; the rest were removed meanwhile.</summary>
        public List<Device> End(Func<int, bool> stillAdded, out List<Device> gone)
        {
            var back = Disabled.Where(d => stillAdded(d.Id)).ToList();
            gone = Disabled.Where(d => !stillAdded(d.Id)).ToList();
            Disabled.Clear();
            SkippedAlreadyDisabled.Clear();
            SkippedSoftware.Clear();
            Active = false;
            return back;
        }
    }

#if UNITY_MCP_HAS_UITK
    // EventModifiers lives in the IMGUI module, which UI Toolkit (and only it, here) needs.
    /// <summary>A key for player_ui_key: UnityEngine.KeyCode, the KeyDown character and modifiers the name implies (uppercase → shift).</summary>
    internal sealed class UiKey
    {
        public KeyCode Code;
        public char Character;
        public EventModifiers ImpliedModifiers;
    }

    /// <summary>Key names for player_ui_key (UI Toolkit KeyDownEvent / KeyUpEvent take UnityEngine.KeyCode, not Input System keys).</summary>
    internal static class UiKeyNames
    {
        private static readonly Dictionary<string, KeyCode> Aliases = new Dictionary<string, KeyCode>(StringComparer.Ordinal)
        {
            { "enter", KeyCode.Return }, { "return", KeyCode.Return }, { "kpenter", KeyCode.KeypadEnter }, { "numpadenter", KeyCode.KeypadEnter },
            { "esc", KeyCode.Escape }, { "spacebar", KeyCode.Space }, { "bksp", KeyCode.Backspace }, { "del", KeyCode.Delete }, { "ins", KeyCode.Insert },
            { "up", KeyCode.UpArrow }, { "down", KeyCode.DownArrow }, { "left", KeyCode.LeftArrow }, { "right", KeyCode.RightArrow },
            { "arrowup", KeyCode.UpArrow }, { "arrowdown", KeyCode.DownArrow }, { "arrowleft", KeyCode.LeftArrow }, { "arrowright", KeyCode.RightArrow },
            { "pgup", KeyCode.PageUp }, { "pgdn", KeyCode.PageDown }, { "pgdown", KeyCode.PageDown },
            { "-", KeyCode.Minus }, { "=", KeyCode.Equals }, { "[", KeyCode.LeftBracket }, { "]", KeyCode.RightBracket }, { ";", KeyCode.Semicolon },
            { "'", KeyCode.Quote }, { ",", KeyCode.Comma }, { ".", KeyCode.Period }, { "/", KeyCode.Slash }, { "\\", KeyCode.Backslash }, { "`", KeyCode.BackQuote },
            { " ", KeyCode.Space }
        };

        private static readonly Dictionary<KeyCode, char> Chars = new Dictionary<KeyCode, char>
        {
            { KeyCode.Tab, '\t' }, { KeyCode.Return, '\n' }, { KeyCode.KeypadEnter, '\n' }, { KeyCode.Space, ' ' },
            { KeyCode.Minus, '-' }, { KeyCode.Equals, '=' }, { KeyCode.LeftBracket, '[' }, { KeyCode.RightBracket, ']' }, { KeyCode.Semicolon, ';' },
            { KeyCode.Quote, '\'' }, { KeyCode.Comma, ',' }, { KeyCode.Period, '.' }, { KeyCode.Slash, '/' }, { KeyCode.Backslash, '\\' }, { KeyCode.BackQuote, '`' }
        };

        public static bool TryResolve(string name, string character, out UiKey key, out string error)
        {
            key = null;
            error = null;
            if (string.IsNullOrEmpty(name)) { error = "Empty key."; return false; }
            var k = new UiKey();
            var raw = name.Length == 1 ? name : name.Trim();
            if (raw.Length == 1 && char.IsLetter(raw[0]) && raw[0] < 128)
            {
                k.Code = (KeyCode)Enum.Parse(typeof(KeyCode), char.ToUpperInvariant(raw[0]).ToString());
                k.Character = raw[0];
                if (char.IsUpper(raw[0])) k.ImpliedModifiers = EventModifiers.Shift;
            }
            else if (raw.Length == 1 && char.IsDigit(raw[0]))
            {
                k.Code = (KeyCode)Enum.Parse(typeof(KeyCode), "Alpha" + raw[0]);
                k.Character = raw[0];
            }
            else
            {
                var norm = PlayerKeyNames.Normalize(raw);
                KeyCode code;
                if (Aliases.TryGetValue(norm, out code)) { }
                else
                {
                    var match = Enum.GetNames(typeof(KeyCode)).FirstOrDefault(n => PlayerKeyNames.Normalize(n) == norm);
                    if (match == null)
                    {
                        error = $"Unknown key '{name}'. Use a UnityEngine.KeyCode name (Tab, Return, Escape, Space, Backspace, UpArrow, Home, F5, A, Alpha1 …) or an alias (enter, esc, up, down, left, right, del, pgup, a single letter / digit / symbol).";
                        return false;
                    }
                    code = (KeyCode)Enum.Parse(typeof(KeyCode), match);
                }
                k.Code = code;
                Chars.TryGetValue(code, out k.Character);
            }
            if (!string.IsNullOrEmpty(character)) k.Character = character[0];
            key = k;
            return true;
        }

        /// <summary>The NavigationMoveEvent direction a player's UI input sends with this key (Tab → Next / Previous, arrows → a direction), or null.</summary>
        public static string ImpliedNavigation(KeyCode code, bool shift)
        {
            switch (code)
            {
                case KeyCode.Tab: return shift ? "Previous" : "Next";
                case KeyCode.UpArrow: return "Up";
                case KeyCode.DownArrow: return "Down";
                case KeyCode.LeftArrow: return "Left";
                case KeyCode.RightArrow: return "Right";
                default: return null;
            }
        }

        public static bool TryDirection(string name, out string direction)
        {
            switch ((name ?? "").Trim().ToLowerInvariant())
            {
                case "next": direction = "Next"; return true;
                case "previous": case "prev": direction = "Previous"; return true;
                case "up": direction = "Up"; return true;
                case "down": direction = "Down"; return true;
                case "left": direction = "Left"; return true;
                case "right": direction = "Right"; return true;
                default: direction = null; return false;
            }
        }

        internal static void DescribeShortcut(UiKey key, EventModifiers requested, Dictionary<string, object> result)
        {
            var effective = requested | key.ImpliedModifiers;
            var parts = new List<string>();
            if ((effective & EventModifiers.Control) != 0) parts.Add("Ctrl");
            if ((effective & EventModifiers.Command) != 0) parts.Add("Cmd");
            if ((effective & EventModifiers.Alt) != 0) parts.Add("Alt");
            if ((effective & EventModifiers.Shift) != 0) parts.Add("Shift");
            parts.Add(key.Code.ToString());
            result["effectiveShortcut"] = string.Join("+", parts);
            if ((requested & (EventModifiers.Control | EventModifiers.Command)) != 0 &&
                (requested & EventModifiers.Shift) == 0 && (key.ImpliedModifiers & EventModifiers.Shift) != 0)
                result["shortcutWarning"] = $"The uppercase key added Shift. Use key:\"{key.Code.ToString().ToLowerInvariant()}\" with the same modifiers for the shortcut without Shift.";
        }

        public static EventModifiers Modifiers(IEnumerable<string> names, out string error)
        {
            error = null;
            var m = EventModifiers.None;
            foreach (var n in names ?? Enumerable.Empty<string>())
            {
                switch (n.Trim().ToLowerInvariant())
                {
                    case "shift": m |= EventModifiers.Shift; break;
                    case "ctrl": case "control": m |= EventModifiers.Control; break;
                    case "alt": case "option": m |= EventModifiers.Alt; break;
                    case "cmd": case "command": case "meta": case "win": m |= EventModifiers.Command; break;
                    default: error = $"Unknown modifier '{n}': use shift, ctrl, alt or cmd."; return m;
                }
            }
            return m;
        }
    }

#endif

    /// <summary>
    /// Coordinate spaces shared with the Editor tools: screen = pixels, origin
    /// bottom-left (Input System Mouse.position); image = pixels, origin
    /// top-left (the player_capture PNG); viewport = 0–1, origin bottom-left.
    /// </summary>
    internal static class PlayerCoords
    {
        public static bool TryToScreen(double x, double y, string space, float width, float height, out Vector2 screen, out string error)
        {
            error = null;
            screen = default;
            switch ((space ?? "screen").Trim().ToLowerInvariant())
            {
                case "screen": screen = new Vector2((float)x, (float)y); return true;
                case "image": screen = new Vector2((float)x, height - (float)y); return true;
                case "viewport":
                case "normalized": screen = new Vector2((float)x * width, (float)y * height); return true;
                default:
                    error = $"Unknown space '{space}': use screen (pixels, origin bottom-left), image (pixels, origin top-left, as in the player_capture PNG) or viewport (0–1).";
                    return false;
            }
        }

        /// <summary>Panel-space rect → image rect (top-left origin) for a panel mapped as panel = origin + scale × image.</summary>
        public static Rect PanelToImage(Rect panelRect, Vector2 origin, Vector2 scale)
        {
            var sx = Math.Abs(scale.x) < 1e-6f ? 1f : scale.x;
            var sy = Math.Abs(scale.y) < 1e-6f ? 1f : scale.y;
            return new Rect((panelRect.x - origin.x) / sx, (panelRect.y - origin.y) / sy, panelRect.width / sx, panelRect.height / sy);
        }

        public static Rect ImageToScreen(Rect imageRect, float screenHeight) =>
            new Rect(imageRect.x, screenHeight - imageRect.yMax, imageRect.width, imageRect.height);

        public static Vector2 ScreenToPanel(Vector2 screen, float screenHeight, Vector2 origin, Vector2 scale) =>
            new Vector2(origin.x + scale.x * screen.x, origin.y + scale.y * (screenHeight - screen.y));

        /// <summary>The inverse of <see cref="ScreenToPanel"/>.</summary>
        public static Vector2 PanelToScreen(Vector2 panel, float screenHeight, Vector2 origin, Vector2 scale)
        {
            var sx = Math.Abs(scale.x) < 1e-6f ? 1f : scale.x;
            var sy = Math.Abs(scale.y) < 1e-6f ? 1f : scale.y;
            return new Vector2((panel.x - origin.x) / sx, screenHeight - (panel.y - origin.y) / sy);
        }

        /// <summary>
        /// Inside the game image, edges included (the Editor's ScreenCoords.IsOnScreen rule). Closed bounds in
        /// screen space are the same set as in image space, so the bottom-left/top-left flip cannot shift an edge.
        /// </summary>
        public static bool OnScreen(Vector2 screen, float width, float height) =>
            screen.x >= 0 && screen.y >= 0 && screen.x <= width && screen.y <= height;

        /// <summary>A screen point in every space, shaped like the Editor's simulate_input `pointer`: {screen, image, viewport, onScreen}.</summary>
        public static Dictionary<string, object> DescribePoint(Vector2 screen, float width, float height) => new Dictionary<string, object>
        {
            { "screen", PlayerArgs.Xy(screen) },
            { "image", PlayerArgs.Xy(new Vector2(screen.x, height - screen.y)) },
            { "viewport", new Dictionary<string, object> { { "x", Math.Round(width > 0 ? screen.x / width : 0, 4) }, { "y", Math.Round(height > 0 ? screen.y / height : 0, 4) } } },
            { "onScreen", OnScreen(screen, width, height) }
        };
    }

    /// <summary>Keyboard key names as simulate_input accepts them: Input System Key names (case/separator-insensitive) plus common aliases.</summary>
    internal static class PlayerKeyNames
    {
        private static readonly Dictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "ctrl", "LeftCtrl" }, { "control", "LeftCtrl" }, { "lctrl", "LeftCtrl" }, { "rctrl", "RightCtrl" },
            { "shift", "LeftShift" }, { "lshift", "LeftShift" }, { "rshift", "RightShift" },
            { "alt", "LeftAlt" }, { "lalt", "LeftAlt" }, { "ralt", "RightAlt" }, { "altgr", "RightAlt" }, { "option", "LeftAlt" },
            { "meta", "LeftMeta" }, { "cmd", "LeftMeta" }, { "command", "LeftMeta" }, { "win", "LeftMeta" }, { "windows", "LeftMeta" }, { "super", "LeftMeta" },
            { "return", "Enter" }, { "esc", "Escape" }, { "spacebar", "Space" }, { "bksp", "Backspace" },
            { "del", "Delete" }, { "ins", "Insert" }, { "pgup", "PageUp" }, { "pgdn", "PageDown" }, { "pgdown", "PageDown" },
            { "up", "UpArrow" }, { "down", "DownArrow" }, { "left", "LeftArrow" }, { "right", "RightArrow" },
            { "arrowup", "UpArrow" }, { "arrowdown", "DownArrow" }, { "arrowleft", "LeftArrow" }, { "arrowright", "RightArrow" },
            { "menu", "ContextMenu" }, { "caps", "CapsLock" }, { "break", "Pause" },
            { "-", "Minus" }, { "=", "Equals" }, { "[", "LeftBracket" }, { "]", "RightBracket" }, { ";", "Semicolon" },
            { "'", "Quote" }, { ",", "Comma" }, { ".", "Period" }, { "/", "Slash" }, { "\\", "Backslash" }, { "`", "Backquote" },
            { " ", "Space" }, { "kpenter", "NumpadEnter" }
        };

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

        /// <summary>The canonical name among <paramref name="candidates"/> (live Key enum names), or null.</summary>
        public static string Resolve(string given, IEnumerable<string> candidates)
        {
            if (string.IsNullOrEmpty(given)) return null;
            var names = candidates.Where(n => !string.IsNullOrEmpty(n) && n != "None" && n != "IMESelected").ToList();
            var norm = Normalize(given);
            if (norm.Length == 0) return null;
            foreach (var n in names) if (Normalize(n) == norm) return n;
            string canonical = null;
            if (Aliases.TryGetValue(norm, out var aliased)) canonical = aliased;
            else if (norm.Length == 1 && char.IsDigit(norm[0])) canonical = "Digit" + norm;
            else if ((norm.StartsWith("num", StringComparison.Ordinal) || norm.StartsWith("kp", StringComparison.Ordinal)) && char.IsDigit(norm[norm.Length - 1]))
            {
                var digits = new string(norm.Where(char.IsDigit).ToArray());
                if (digits.Length == 1) canonical = "Numpad" + digits;
            }
            return canonical == null ? null : names.FirstOrDefault(n => string.Equals(n, canonical, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>One segment of a UI Toolkit selector: Type, #name, .class (combinable), optional [childIndex].</summary>
    internal sealed class UiSelectorSegment
    {
        public string Type;
        public string Name;
        public List<string> Classes = new List<string>();
        public int? Index;
    }

    /// <summary>
    /// The ui_interact selector grammar: "Button#play.primary", or a '/' path of segments (descendant
    /// semantics), "Type[i]" for the i-th child (a ScrollView item counts among the items, a control's
    /// internal part among the control's parts). Names, classes and types may contain any
    /// character escaped with a backslash ("Button#tile\.mossy_rock", "#my\ button", "#a\/b"); returned
    /// paths escape every character outside letters, digits, '_' and '-' so they parse back unchanged.
    /// The Editor's ui_interact and manage_uitk use this same grammar (UitkSupport.TryParseSelector).
    /// </summary>
    internal static class UiSelector
    {
        public const string SyntaxHelp = "Use Type, #name, .class (combinable, e.g. Button#play.primary) or a '/' path of them; escape other characters with a backslash (#tile\\.mossy_rock).";

        private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '-';

        /// <summary>A name / class / type with every character outside letters, digits, '_' and '-' backslash-escaped.</summary>
        public static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            var plain = true;
            foreach (var c in s) if (!IsIdentChar(c)) { plain = false; break; }
            if (plain) return s;
            var sb = new StringBuilder(s.Length + 4);
            foreach (var c in s)
            {
                if (!IsIdentChar(c)) sb.Append('\\');
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>One path segment: "Type#name" for a named element, else "Type[index]" (its index among its physical parent's children).</summary>
        public static string Segment(string type, string name, int index) =>
            !string.IsNullOrEmpty(name) ? $"{Escape(type)}#{Escape(name)}" : $"{Escape(type)}[{index}]";

        /// <summary>A segment by type and classes ("VisualElement.unity-base-dropdown"), for an unnamed element whose index is not stable.</summary>
        public static string ClassSegment(string type, IEnumerable<string> classes)
        {
            var sb = new StringBuilder(Escape(type));
            foreach (var c in classes) sb.Append('.').Append(Escape(c));
            return sb.ToString();
        }

        private static bool EscapedAt(string s, int pos)
        {
            var n = 0;
            for (var i = pos - 1; i >= 0 && s[i] == '\\'; i--) n++;
            return n % 2 == 1;
        }

        private static List<string> SplitPath(string selector)
        {
            var parts = new List<string>();
            var start = 0;
            for (var i = 0; i < selector.Length; i++)
            {
                if (selector[i] == '\\') { i++; continue; }
                if (selector[i] != '/') continue;
                parts.Add(selector.Substring(start, i - start));
                start = i + 1;
            }
            parts.Add(selector.Substring(start));
            return parts;
        }

        /// <summary>Trim whitespace that is not escaped (a trailing "\ " is part of the name).</summary>
        private static string TrimUnescaped(string s)
        {
            var a = 0;
            while (a < s.Length && char.IsWhiteSpace(s[a])) a++;
            var b = s.Length;
            while (b > a && char.IsWhiteSpace(s[b - 1]) && !EscapedAt(s, b - 1)) b--;
            return s.Substring(a, b - a);
        }

        /// <summary>Reads identifier characters (escapes allowed) from <paramref name="i"/>; null on a dangling backslash.</summary>
        private static string ReadIdent(string s, ref int i, bool allowDash)
        {
            var sb = new StringBuilder();
            while (i < s.Length)
            {
                var c = s[i];
                if (c == '\\')
                {
                    if (i + 1 >= s.Length) return null;
                    sb.Append(s[i + 1]);
                    i += 2;
                    continue;
                }
                if (!(char.IsLetterOrDigit(c) || c == '_' || (allowDash && c == '-'))) break;
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        private static bool TryParseSegment(string s, out UiSelectorSegment seg)
        {
            seg = new UiSelectorSegment();
            if (s.Length > 0 && s[s.Length - 1] == ']' && !EscapedAt(s, s.Length - 1))
            {
                var open = s.LastIndexOf('[');
                if (open >= 0 && !EscapedAt(s, open))
                {
                    var digits = s.Substring(open + 1, s.Length - open - 2);
                    if (digits.Length == 0 || !digits.All(char.IsDigit) || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var index)) return false;
                    seg.Index = index;
                    s = s.Substring(0, open);
                }
            }
            if (s.Length == 0) return seg.Index != null;
            var i = 0;
            if (char.IsLetter(s[0]) || s[0] == '_' || s[0] == '\\')
            {
                seg.Type = ReadIdent(s, ref i, allowDash: false);
                if (string.IsNullOrEmpty(seg.Type)) return false;
            }
            while (i < s.Length)
            {
                var kind = s[i];
                if (kind != '#' && kind != '.') return false;
                i++;
                var ident = ReadIdent(s, ref i, allowDash: true);
                if (string.IsNullOrEmpty(ident)) return false;
                if (kind == '#') seg.Name = ident;
                else seg.Classes.Add(ident);
            }
            return true;
        }

        public static bool TryParse(string selector, out List<UiSelectorSegment> segments, out string error)
        {
            segments = new List<UiSelectorSegment>();
            error = null;
            if (string.IsNullOrWhiteSpace(selector)) { error = "Empty element selector."; return false; }
            foreach (var raw in SplitPath(selector))
            {
                if (raw.Length == 0) continue; // "a//b", a leading or trailing '/'
                var s = TrimUnescaped(raw);
                if (!TryParseSegment(s, out var seg) || (s.Length == 0 && seg.Index == null))
                {
                    error = $"Cannot parse selector segment '{raw}'. {SyntaxHelp}";
                    return false;
                }
                segments.Add(seg);
            }
            if (segments.Count == 0) { error = "Empty element selector."; return false; }
            return true;
        }
    }

    /// <summary>
    /// The `value` of a UI Toolkit field, typed the same way by player_ui_query and the Editor's ui_interact /
    /// manage_uitk so a consumer can read every editable control alike: the edited value of each BaseField&lt;T&gt;
    /// (a TextField's string too). Strings and bools as they are, integers as integers, floats in their
    /// shortest round-trip form (0.3f → 0.3, not 0.30000001192…), enums by name, vectors / rects / colors as
    /// objects; anything else as its text.
    /// </summary>
    internal static class UiFieldValue
    {
        public static object ToJson(object v)
        {
            switch (v)
            {
                case null: return null;
                case string s: return s;
                case bool b: return b;
                case char c: return c.ToString();
                case float f: return JsonValue.FloatToJson(f);
                case double d: return MiniJSON.NonFiniteToken(d) ?? (object)d;
                case int i: return (long)i;
                case long l: return l;
                case uint u: return (long)u;
                case short sh: return (long)sh;
                case ushort us: return (long)us;
                case byte by: return (long)by;
                case sbyte sb: return (long)sb;
                case ulong ul: return ul <= long.MaxValue ? (object)(long)ul : ul.ToString(CultureInfo.InvariantCulture);
                case Enum e: return e.ToString();
                case Vector2 v2: return Floats("x", v2.x, "y", v2.y);
                case Vector3 v3: return Floats("x", v3.x, "y", v3.y, "z", v3.z);
                case Vector4 v4: return Floats("x", v4.x, "y", v4.y, "z", v4.z, "w", v4.w);
                case Vector2Int i2: return new Dictionary<string, object> { { "x", (long)i2.x }, { "y", (long)i2.y } };
                case Vector3Int i3: return new Dictionary<string, object> { { "x", (long)i3.x }, { "y", (long)i3.y }, { "z", (long)i3.z } };
                case Rect r: return Floats("x", r.x, "y", r.y, "width", r.width, "height", r.height);
                case Color col: return Floats("r", col.r, "g", col.g, "b", col.b, "a", col.a);
                default: return v.ToString();
            }
        }

        private static Dictionary<string, object> Floats(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (var i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = JsonValue.FloatToJson((float)kv[i + 1]);
            return d;
        }

        /// <summary>Culture-independent text of a <see cref="ToJson"/> value, for change-detection snapshots.</summary>
        public static string Text(object json) => json == null ? "" : json is string s ? s : MiniJSON.Serialize(json);

        /// <summary>
        /// Whether two ToJson snapshots hold the same value. Vectors, rects and colors are fresh
        /// dictionaries per snapshot, so object.Equals would call every one of them a change.
        /// </summary>
        public static bool Same(object before, object after) =>
            (before == null) == (after == null) && string.Equals(Text(before), Text(after), StringComparison.Ordinal);
    }

    /// <summary>
    /// Change detection between two UI snapshots (element key → state string). Keys are
    /// "&lt;UIDocument&gt;:&lt;path&gt;" for document elements and "(panel &lt;PanelSettings&gt;):&lt;path&gt;" for
    /// panel overlays (elements under no UIDocument: dropdown popups, tooltips on the panel root).
    /// </summary>
    internal static class UiFingerprint
    {
        public const string OverlayPrefix = "(panel ";

        public static string OverlayKeyPrefix(string panelName) => $"{OverlayPrefix}{panelName}):";

        public static bool IsOverlayKey(string key) => key != null && key.StartsWith(OverlayPrefix, StringComparison.Ordinal);

        public static Dictionary<string, object> Diff(Dictionary<string, string> before, Dictionary<string, string> after, int maxSamples)
        {
            var added = after.Keys.Where(k => !before.ContainsKey(k)).ToList();
            var removed = before.Keys.Where(k => !after.ContainsKey(k)).ToList();
            var changed = after.Where(kv => before.TryGetValue(kv.Key, out var b) && b != kv.Value).Select(kv => kv.Key).ToList();
            // Document changes first: an overlay change can be a hover tooltip opened by the pointer move.
            var order = Comparer<string>.Create((a, b) => IsOverlayKey(a).CompareTo(IsOverlayKey(b)));
            var samples = new List<object>();
            Dictionary<string, object> Sample(string k, string field, string v)
            {
                var d = new Dictionary<string, object> { { "element", k }, { field, v } };
                if (IsOverlayKey(k)) d["overlay"] = true;
                return d;
            }
            foreach (var k in changed.OrderBy(k => k, order).Take(maxSamples))
            {
                var d = Sample(k, "before", before[k]);
                d["after"] = after[k];
                samples.Add(d);
            }
            foreach (var k in added.OrderBy(k => k, order).Take(Math.Max(0, maxSamples - samples.Count))) samples.Add(Sample(k, "added", after[k]));
            foreach (var k in removed.OrderBy(k => k, order).Take(Math.Max(0, maxSamples - samples.Count))) samples.Add(Sample(k, "removed", before[k]));
            var overlay = added.Count(IsOverlayKey) + removed.Count(IsOverlayKey) + changed.Count(IsOverlayKey);
            var total = added.Count + removed.Count + changed.Count;
            return new Dictionary<string, object>
            {
                { "uiChanged", total > 0 },
                { "added", added.Count },
                { "removed", removed.Count },
                { "changed", changed.Count },
                { "documentChanges", total - overlay },
                { "overlayChanges", overlay },
                { "samples", samples }
            };
        }
    }

    /// <summary>The outcome of a player_ui_click / player_ui_scroll and the evidence it rests on (pure).</summary>
    internal static class UiOutcome
    {
        public static string Classify(bool clickableInvoked, int documentChanges, int overlayChanges, bool sceneChanged, int received, string detachedAfter, out List<string> observedBy) =>
            Classify(clickableInvoked, documentChanges, overlayChanges, sceneChanged, received, detachedAfter, null, out observedBy);

        /// <param name="clickableInvoked">Button.clicked fired.</param>
        /// <param name="detachedAfter">The event after which the target left its panel (a popup dismissing itself), or null.</param>
        /// <param name="textEditing">A text field's editing that started or ended ("editing started in the text field"), or null.</param>
        /// <param name="observedBy">Why the outcome is "observed" (empty otherwise).</param>
        public static string Classify(bool clickableInvoked, int documentChanges, int overlayChanges, bool sceneChanged, int received, string detachedAfter, string textEditing, out List<string> observedBy)
        {
            observedBy = new List<string>();
            if (clickableInvoked) observedBy.Add("Button.clicked fired");
            if (sceneChanged) observedBy.Add("the active scene changed");
            if (documentChanges > 0) observedBy.Add($"{documentChanges} UIDocument element change(s)");
            // A panel overlay can also be a hover tooltip the pointer move opened: listed so a caller can tell.
            if (overlayChanges > 0) observedBy.Add($"{overlayChanges} panel overlay change(s) (popups/tooltips under no UIDocument)");
            if (detachedAfter != null && received > 0) observedBy.Add($"the target left the panel after {detachedAfter}");
            // Its leaf focus moved while the focused control stayed the field: no focus or UI change shows it.
            if (textEditing != null) observedBy.Add(textEditing);
            if (observedBy.Count > 0) return "observed";
            return received == 0 ? "not_delivered" : "dispatched";
        }
    }

    /// <summary>The parameters of a player_ui_scroll call, read once for the UI Toolkit and the uGUI route.</summary>
    internal sealed class UiScrollRequest
    {
        public string Direction;
        /// <summary>One notch as a UI Toolkit WheelEvent delta: +y = down, 3 lines = one wheel tick (WheelEvent.scrollDeltaPerTick).</summary>
        public Vector2 WheelDelta;
        /// <summary>One notch as uGUI wheel ticks (PointerEventData.scrollDelta / Input.mouseScrollDelta / Mouse.scroll): +y = up, +x = right.</summary>
        public Vector2 Ticks;
        public int Notches, SettleFrames;
        public bool Force;

        public static UiScrollRequest Parse(Dictionary<string, object> args)
        {
            var r = new UiScrollRequest { Direction = (PlayerArgs.Str(args, "direction", "down") ?? "down").ToLowerInvariant() };
            // PanelEventHandler.OnScroll turns uGUI ticks into a WheelEvent the same way (× 3, y flipped), so a notch is
            // the same wheel tick on both routes.
            switch (r.Direction)
            {
                case "down": r.WheelDelta = new Vector2(0, 3); r.Ticks = new Vector2(0, -1); break;
                case "up": r.WheelDelta = new Vector2(0, -3); r.Ticks = new Vector2(0, 1); break;
                case "right": r.WheelDelta = new Vector2(3, 0); r.Ticks = new Vector2(1, 0); break;
                case "left": r.WheelDelta = new Vector2(-3, 0); r.Ticks = new Vector2(-1, 0); break;
                default: throw new PlayerCommandException("INVALID_ARGS", $"Unknown direction '{r.Direction}': use down, up, left or right.");
            }
            r.Notches = PlayerArgs.Int(args, "notches", 1, 1, 100);
            r.SettleFrames = PlayerArgs.Int(args, "settleFrames", 2, 0, 600);
            r.Force = PlayerArgs.Bool(args, "force", false);
            return r;
        }
    }

    /// <summary>
    /// Where a wheel at a screen point goes and what a uGUI ScrollRect does with it (pure). The input
    /// module sends the wheel to the EventSystem's topmost raycast hit only; UI Toolkit panels take part in
    /// that raycast through their PanelRaycaster, whose hit is the panel's PanelEventHandler (it forwards the
    /// wheel into the panel). So one route per wheel, never both.
    /// </summary>
    internal static class UiScrollRoute
    {
        public const string UiToolkit = "uiToolkit";
        public const string Ugui = "ugui";
        public const string None = "none";

        /// <param name="topHit">The EventSystem's raycast hit something (false without an EventSystem).</param>
        /// <param name="topHitIsPanel">The topmost hit is a UI Toolkit panel (PanelEventHandler / PanelRaycaster).</param>
        /// <param name="anyPanelHit">Some hit is a UI Toolkit panel: panels take part in the raycast.</param>
        /// <param name="uitkPicked">A screen-space UI Toolkit element is picked at the point.</param>
        /// <param name="topHitSortOrder">The topmost hit's raycaster sortOrderPriority (an overlay canvas: its sortingOrder).</param>
        /// <param name="panelSortOrder">The picked panel's PanelSettings.sortingOrder.</param>
        public static string Decide(bool topHit, bool topHitIsPanel, bool anyPanelHit, bool uitkPicked, int topHitSortOrder, float panelSortOrder, out string reason)
        {
            if (topHit && topHitIsPanel)
            {
                reason = "the EventSystem's topmost raycast hit is a UI Toolkit panel";
                return UiToolkit;
            }
            if (topHit)
            {
                // A picked panel missing from the raycast has no working PanelRaycaster (no input module, interop off):
                // order it as that raycaster would — a panel sorts above canvases of the same or a lower sort order.
                if (uitkPicked && !anyPanelHit && topHitSortOrder <= (int)Math.Floor(panelSortOrder))
                {
                    reason = "a UI Toolkit element is picked there above the uGUI hit (its panel takes no part in the EventSystem raycast)";
                    return UiToolkit;
                }
                reason = "the EventSystem's topmost raycast hit is a uGUI object";
                return Ugui;
            }
            if (uitkPicked)
            {
                reason = "a UI Toolkit element is picked there and no uGUI object is hit";
                return UiToolkit;
            }
            reason = "nothing is hit there";
            return None;
        }

        /// <summary>The content offset ScrollRect.OnScroll applies for one scrollDelta (uGUI 2.x): y flipped, a single-axis rect takes the larger component, × scrollSensitivity.</summary>
        public static Vector2 UguiContentDelta(Vector2 scrollDelta, bool vertical, bool horizontal, float sensitivity)
        {
            var d = new Vector2(scrollDelta.x, -scrollDelta.y);
            if (vertical && !horizontal)
            {
                if (Math.Abs(d.x) > Math.Abs(d.y)) d.y = d.x;
                d.x = 0;
            }
            if (horizontal && !vertical)
            {
                if (Math.Abs(d.y) > Math.Abs(d.x)) d.x = d.y;
                d.y = 0;
            }
            return d * sensitivity;
        }

        /// <summary>
        /// At the end the content offset pushes towards: content moving up / right shows what lies below / left, so
        /// normalizedPosition falls to 0 (1 = top / right). An axis without overflow counts as at its limit; null when
        /// the offset moves no axis (a ScrollRect with vertical and horizontal off).
        /// </summary>
        public static bool? UguiAtLimit(Vector2 contentDelta, Vector2 normalizedAfter, bool overflowX, bool overflowY, float tolerance = 0.001f)
        {
            bool? atLimit = null;
            for (var a = 0; a < 2; a++)
            {
                if (Math.Abs(contentDelta[a]) < 1e-6f) continue;
                var at = !(a == 0 ? overflowX : overflowY) || (contentDelta[a] > 0 ? normalizedAfter[a] <= tolerance : normalizedAfter[a] >= 1 - tolerance);
                atLimit = (atLimit ?? true) && at;
            }
            return atLimit;
        }

        private static Vector2 Clamp01(Vector2 v) => new Vector2(Mathf.Clamp01(v.x), Mathf.Clamp01(v.y));

        /// <summary>
        /// Whether the view scrolled: the normalized position within [0, 1] changed — an Elastic rect pushed past its end
        /// springs back, so overscroll alone is no movement. An Unrestricted rect has no range: its content offset counts.
        /// </summary>
        public static bool UguiMoved(Vector2 normalizedBefore, Vector2 normalizedAfter, Vector2 contentBefore, Vector2 contentAfter, bool unrestricted) =>
            unrestricted ? (contentAfter - contentBefore).sqrMagnitude > 1e-6f : (Clamp01(normalizedAfter) - Clamp01(normalizedBefore)).sqrMagnitude > 1e-12f;

        /// <summary>The way the view moved (down | up | left | right; the larger axis), null when it did not.</summary>
        public static string UguiScrolled(Vector2 normalizedBefore, Vector2 normalizedAfter)
        {
            var d = Clamp01(normalizedAfter) - Clamp01(normalizedBefore);
            if (d.sqrMagnitude <= 1e-12f) return null;
            return Math.Abs(d.y) >= Math.Abs(d.x) ? (d.y < 0 ? "down" : "up") : (d.x < 0 ? "left" : "right");
        }
    }

    /// <summary>uGUI targets by hierarchy path ("/Canvas/List", as the Editor's hierarchyPath) or name (pure).</summary>
    internal static class UguiPath
    {
        /// <summary>2 = the whole path, 1 = a trailing part of it ("List/Viewport", a bare name), 0 = no match.</summary>
        public static int Match(string fullPath, string spec)
        {
            if (string.IsNullOrEmpty(fullPath) || string.IsNullOrWhiteSpace(spec)) return 0;
            spec = spec.Trim();
            if (spec.StartsWith("/", StringComparison.Ordinal)) return fullPath == spec ? 2 : 0;
            if (fullPath == "/" + spec) return 2;
            return fullPath.EndsWith("/" + spec, StringComparison.Ordinal) ? 1 : 0;
        }

        /// <summary>The last segment of a path spec: the name the target must have.</summary>
        public static string LeafName(string spec)
        {
            spec = (spec ?? "").Trim().TrimEnd('/');
            var i = spec.LastIndexOf('/');
            return i >= 0 ? spec.Substring(i + 1) : spec;
        }
    }

    /// <summary>
    /// Which input reaches the player's UI. With an active uGUI EventSystem, uGUI AND UI Toolkit
    /// (UIElementsRuntimeUtility.useDefaultEventSystem false) both follow its input module;
    /// StandaloneInputModule / TouchInputModule read the legacy UnityEngine.Input (the real OS cursor
    /// and keys), so devices injected into the Input System never reach the UI there. Read by
    /// reflection, so it also compiles in builds without com.unity.ugui.
    /// </summary>
    internal static class UiInputRoute
    {
        /// <summary>
        /// Pure: the warning for a route, or null when injected Input System pointer/keys reach the UI. Derived
        /// from UiRoute.Classify, so uiInputRoute and player_input's uiRoute never disagree.
        /// </summary>
        /// <param name="moduleType">The EventSystem's input module type name, null without an EventSystem or module.</param>
        /// <param name="inputOverrideType">The module's BaseInput override type name (null = the default BaseInput).</param>
        public static string Warning(bool hasEventSystem, string moduleType, string inputOverrideType, bool legacyInputEnabled)
        {
            switch (UiRoute.Classify(hasEventSystem, moduleType, inputOverrideType))
            {
                case UiRoute.NoModule:
                    return "The EventSystem has no enabled input module, so neither uGUI nor UI Toolkit receives pointer or key input; player_ui_click dispatches UI Toolkit events directly and player_ui_scroll UI Toolkit and uGUI scroll events.";
                case UiRoute.Legacy:
                    if (!legacyInputEnabled)
                        return $"The EventSystem uses {moduleType} but this build disables the legacy Input Manager, so uGUI and UI Toolkit get no pointer or key input at all. Use player_ui_click for UI Toolkit and player_ui_scroll for UI Toolkit and uGUI lists.";
                    return $"The EventSystem uses {moduleType}, which reads the legacy UnityEngine.Input (the real OS cursor and keys): injected Input System pointer, wheel and keys reach neither uGUI nor UI Toolkit here, and EventSystem.IsPointerOverGameObject follows the OS cursor. Use player_ui_click for UI Toolkit and player_ui_scroll for UI Toolkit and uGUI lists.";
                default:
                    // No EventSystem: UI Toolkit's own event system reads the Input System when it is active.
                    // A custom module or BaseInput may read it too.
                    return null;
            }
        }

        /// <summary>Pure: "injected" when a UI pointer event happened at the injected point (panel space), else another source.</summary>
        public static string AttributePointer(Vector2 eventPanelPosition, Vector2 injectedPanelPosition, float tolerance = 2f) =>
            (eventPanelPosition - injectedPanelPosition).magnitude <= tolerance ? "injected point" : "other pointer source (likely the OS cursor)";

        private const System.Reflection.BindingFlags Statics = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        private const System.Reflection.BindingFlags Instance = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public;

        private static Type s_EventSystemType;
        private static bool s_Looked;

        private static Type EventSystemType
        {
            get
            {
                if (!s_Looked)
                {
                    s_Looked = true;
                    try { s_EventSystemType = Type.GetType("UnityEngine.EventSystems.EventSystem, UnityEngine.UI"); } catch { }
                }
                return s_EventSystemType;
            }
        }

        /// <summary>EventSystem.current (null without uGUI or an active EventSystem).</summary>
        public static object CurrentEventSystem()
        {
            try { return EventSystemType?.GetProperty("current", Statics)?.GetValue(null); } catch { return null; }
        }

        /// <summary>EventSystem.current.IsPointerOverGameObject() — it follows the module's pointer (the OS cursor under StandaloneInputModule).</summary>
        public static bool? PointerOverGameObject()
        {
            var es = CurrentEventSystem();
            if (es == null) return null;
            try { return es.GetType().GetMethod("IsPointerOverGameObject", Instance, null, Type.EmptyTypes, null)?.Invoke(es, null) as bool?; }
            catch { return null; }
        }

        public static Dictionary<string, object> Describe()
        {
            var d = new Dictionary<string, object>();
            // The same EventSystem, module and inputOverride lookup as player_input's uiRoute.
            var (es, module, overrideType) = UiRoute.Lookup();
            var moduleType = module != null ? module.GetType().Name : null;
            d["eventSystem"] = es != null ? es.name : null;
            d["inputModule"] = moduleType;
            if (overrideType != null) d["inputOverride"] = overrideType;
            d["route"] = UiRoute.Classify(es != null, moduleType, overrideType);
            object useDefault = null, overrideDefault = null;
            try
            {
                var ut = Type.GetType("UnityEngine.UIElements.UIElementsRuntimeUtility, UnityEngine.UIElementsModule");
                useDefault = ut?.GetProperty("useDefaultEventSystem", Statics)?.GetValue(null);
                overrideDefault = ut?.GetProperty("overrideUseDefaultEventSystem", Statics)?.GetValue(null);
            }
            catch { }
            if (useDefault is bool ud) d["uiToolkitUsesOwnEventSystem"] = ud;
            if (overrideDefault != null) d["overrideUseDefaultEventSystem"] = overrideDefault;
            const bool legacy = UiRoute.LegacyInputEnabled;
#if ENABLE_INPUT_SYSTEM
            const bool inputSystem = true;
#else
            const bool inputSystem = false;
#endif
            d["legacyInputManager"] = legacy;
            d["inputSystem"] = inputSystem;
            d["note"] = es != null
                ? "An EventSystem is active: uGUI and UI Toolkit both follow its input module."
                : "No EventSystem: UI Toolkit uses its own event system (Input System when active).";
            var warning = Warning(es != null, moduleType, overrideType, legacy);
            if (warning != null) d["warning"] = warning;
            return d;
        }
    }

    /// <summary>Frame statistics for blank detection and the inline downscale (pure, RGBA32 pixels bottom-up as GetPixels32 returns them).</summary>
    internal static class PixelStats
    {
        /// <summary>Per-channel spread ≤ this counts as one flat color (compression noise, dithering).</summary>
        public const int UniformTolerance = 2;

        public sealed class Result
        {
            public bool Uniform;
            public Color32 Min, Max;
            public double MeanLuma;
            public int Sampled;
            public string UniformHex => $"#{Min.r:x2}{Min.g:x2}{Min.b:x2}";
        }

        public static Result Analyze(Color32[] px, int maxSamples = 262144)
        {
            var r = new Result { Min = new Color32(255, 255, 255, 255), Max = new Color32(0, 0, 0, 255) };
            if (px == null || px.Length == 0) { r.Uniform = true; r.Min = r.Max = new Color32(0, 0, 0, 255); return r; }
            var step = Math.Max(1, px.Length / Math.Max(1, maxSamples));
            double luma = 0;
            byte minR = 255, minG = 255, minB = 255, maxR = 0, maxG = 0, maxB = 0;
            int n = 0;
            for (int i = 0; i < px.Length; i += step)
            {
                var c = px[i];
                if (c.r < minR) minR = c.r; if (c.r > maxR) maxR = c.r;
                if (c.g < minG) minG = c.g; if (c.g > maxG) maxG = c.g;
                if (c.b < minB) minB = c.b; if (c.b > maxB) maxB = c.b;
                luma += 0.2126 * c.r + 0.7152 * c.g + 0.0722 * c.b;
                n++;
            }
            r.Min = new Color32(minR, minG, minB, 255);
            r.Max = new Color32(maxR, maxG, maxB, 255);
            r.MeanLuma = n > 0 ? luma / n : 0;
            r.Sampled = n;
            r.Uniform = maxR - minR <= UniformTolerance && maxG - minG <= UniformTolerance && maxB - minB <= UniformTolerance;
            return r;
        }

        /// <summary>Size with the longest edge capped at <paramref name="maxEdge"/> (aspect preserved; 0 = unchanged).</summary>
        public static Vector2Int Fit(int width, int height, int maxEdge)
        {
            if (maxEdge <= 0 || (width <= maxEdge && height <= maxEdge)) return new Vector2Int(width, height);
            var scale = (double)maxEdge / Math.Max(width, height);
            return new Vector2Int(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
        }

        /// <summary>Box-filter downscale (each target pixel averages its source footprint).</summary>
        public static Color32[] Downscale(Color32[] src, int width, int height, int newWidth, int newHeight)
        {
            var dst = new Color32[newWidth * newHeight];
            for (int y = 0; y < newHeight; y++)
            {
                int y0 = y * height / newHeight, y1 = Math.Max(y0 + 1, (y + 1) * height / newHeight);
                for (int x = 0; x < newWidth; x++)
                {
                    int x0 = x * width / newWidth, x1 = Math.Max(x0 + 1, (x + 1) * width / newWidth);
                    long r = 0, g = 0, b = 0, a = 0, n = 0;
                    for (int sy = y0; sy < y1 && sy < height; sy++)
                        for (int sx = x0; sx < x1 && sx < width; sx++)
                        {
                            var c = src[sy * width + sx];
                            r += c.r; g += c.g; b += c.b; a += c.a; n++;
                        }
                    if (n == 0) n = 1;
                    dst[y * newWidth + x] = new Color32((byte)(r / n), (byte)(g / n), (byte)(b / n), (byte)(a / n));
                }
            }
            return dst;
        }
    }
}
