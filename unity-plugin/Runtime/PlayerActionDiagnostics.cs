// PlayerActionDiagnostics — player_input_actions: what game code reading the
// named InputActions gets right now (phase, typed value, the control and device
// driving each action, this frame's press / release / perform edges), next to
// the raw device state, a fresh UI hit test at the pointer and, when the game
// opts in, its own read-only projections (PlayerDiagnostics.Register).
//
// A device acknowledgement (player_input's checks, diagnose) proves what a
// device holds, not what an action consumed: a Value action bound to several
// controls follows the most actuated one and ignores a smaller change from
// another control (Input System conflict resolution: a pointer position's
// magnitude is its distance from the bottom-left corner), a map or PlayerInput
// can be restricted to other devices, and the game may refuse input it read.
// This command reads the actions themselves.
//
// Strictly read-only: actions are found, never enabled, disabled, rebound or
// re-routed. Sources: enabled actions (InputSystem.ListEnabledActions, maps
// built in code included), the project-wide actions, active PlayerInput
// components and loaded InputActionAssets; a disabled action outside any loaded
// asset cannot be found. Action ids are read as stored (InputAction.id creates
// one for an action that has none) and bound controls only for enabled actions
// (a disabled action's bindings would be resolved by reading them).
//
// Reads run on the main thread at the bridge's late point of a frame
// (PlayerBridge.LateInFrame: its LateUpdate, after every game script's Update),
// so the actions, the devices and the game's projections are read together,
// after the game computed that frame's state; observeFrames repeats the read
// once per frame, each sample named by the frame it was read in. As
// player_capture telemetry the read runs at the end of the frame. Without the
// Input System package the command answers NOT_SUPPORTED.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using UnityEngine;

#if UNITY_MCP_HAS_INPUTSYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

using InputSystemPlayerInput = UnityEngine.InputSystem.PlayerInput;
using Pointer = UnityEngine.InputSystem.Pointer; // not System.Reflection.Pointer
#endif

using UnityMCP; // JsonValue / ExceptionReport live in the shared UnityMCP namespace

namespace UnityMCP.Runtime
{
    /// <summary>
    /// Read-only game state a development build exposes to player_input_actions by name: what only the game knows,
    /// such as whether its input capture is eligible, a hold timer or what reached its input sampler. A caller names
    /// the projections it wants (projections:["capture"]) and reads them in the same frame as the InputActions.
    /// <code>
    /// private IDisposable _diagnostics;   // no #if needed for the field
    ///
    /// void OnEnable()
    /// {
    /// #if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
    ///     _diagnostics = PlayerDiagnostics.Register("capture", () => new { captured = InputCapture.IsCaptured, heldSeconds = Time.unscaledTime - _heldSince });
    /// #endif
    /// }
    ///
    /// void OnDisable() => _diagnostics?.Dispose();
    /// </code>
    /// A projection runs on the main thread whenever it is read and must only read: never change state, never await.
    /// Its value is sent as JSON data like an [MCPPlayerCommand] result (anonymous objects and DTOs as their fields,
    /// no getter runs), capped in size; a throw is reported for that projection only. Like the whole UnityMCP.Runtime
    /// assembly, this exists in the Editor and in development builds only.
    /// </summary>
    public static class PlayerDiagnostics
    {
        public const int MaxNameLength = 64;
        /// <summary>Serialized size kept per projection in a snapshot, and per projection on each observed frame.</summary>
        internal const int SnapshotBytes = 4096, ObservedBytes = 1024;

        private static readonly Dictionary<string, Func<object>> s_Projections = new Dictionary<string, Func<object>>(StringComparer.OrdinalIgnoreCase);
        private static readonly object s_Lock = new object();

        /// <summary>
        /// Registers (or replaces) the projection <paramref name="name"/>: letters, digits, '.', '_' and '-', at most 64,
        /// matched case-insensitively. Dispose the handle to remove it; a handle never removes a newer registration
        /// of the same name.
        /// </summary>
        public static IDisposable Register(string name, Func<object> projection)
        {
            var key = ValidName(name);
            if (projection == null) throw new ArgumentNullException(nameof(projection));
            lock (s_Lock) s_Projections[key] = projection;
            return new Registration(key, projection);
        }

        /// <summary>Removes the projection <paramref name="name"/>, whoever registered it; false when there was none.</summary>
        public static bool Unregister(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            lock (s_Lock) return s_Projections.Remove(name.Trim());
        }

        /// <summary>The registered names, sorted.</summary>
        public static string[] Names
        {
            get { lock (s_Lock) return s_Projections.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray(); }
        }

        private static string ValidName(string name)
        {
            var key = name?.Trim();
            if (string.IsNullOrEmpty(key) || key.Length > MaxNameLength || key.Any(c => !(char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-')))
                throw new ArgumentException($"A projection name is 1–{MaxNameLength} letters, digits, '.', '_' or '-' (got '{name}').", nameof(name));
            return key;
        }

        private sealed class Registration : IDisposable
        {
            private string _name;
            private Func<object> _projection;

            public Registration(string name, Func<object> projection)
            {
                _name = name;
                _projection = projection;
            }

            public void Dispose()
            {
                if (_name == null) return;
                lock (s_Lock)
                    if (s_Projections.TryGetValue(_name, out var current) && ReferenceEquals(current, _projection)) s_Projections.Remove(_name);
                _name = null;
                _projection = null;
            }
        }

        // Without a domain reload, entering Play Mode again would keep projections over the last session's objects.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetOnLoad()
        {
            lock (s_Lock) s_Projections.Clear();
        }

        /// <summary>
        /// Main thread: runs the named projections now, each as {value, truncated?} or its own {error, code}
        /// (PROJECTION_NOT_REGISTERED with the registered names, PROJECTION_FAILED with exceptionType, PROJECTION_ASYNC).
        /// </summary>
        internal static Dictionary<string, object> Read(IEnumerable<string> names, int maxBytes, bool withStack)
        {
            var result = new Dictionary<string, object>();
            foreach (var name in names)
            {
                Func<object> projection;
                lock (s_Lock) s_Projections.TryGetValue(name, out projection);
                result[name] = projection == null
                    ? PlayerArgs.Error("PROJECTION_NOT_REGISTERED", $"No projection '{name}' is registered in this player (yet).",
                        "The game registers projections with PlayerDiagnostics.Register(name, () => value), often only while a scene or component is active.",
                        new Dictionary<string, object> { { "registered", Names.Take(32).Cast<object>().ToList() } })
                    : Evaluate(projection, maxBytes, withStack);
            }
            return result;
        }

        private static Dictionary<string, object> Evaluate(Func<object> projection, int maxBytes, bool withStack)
        {
            try
            {
                var raw = projection();
                if (raw is Task)
                    return PlayerArgs.Error("PROJECTION_ASYNC", "The projection returned a Task: it must answer synchronously, in the frame it is read, so it was not awaited.");
                var json = new JsonValue { MaxDepth = 8, MaxElements = 64, MaxNodes = 2000, MaxStringLength = 512, MaxBytes = maxBytes };
                var d = new Dictionary<string, object> { { "value", json.ToJson(raw) } };
                if (json.Truncated) d["truncated"] = json.TruncationCount;
                return d;
            }
            catch (Exception ex)
            {
                var actionable = ExceptionReport.Actionable(ex) ?? ex;
                var d = PlayerArgs.Error("PROJECTION_FAILED", ExceptionReport.Headline(actionable));
                d["exceptionType"] = actionable.GetType().FullName;
                var stack = withStack ? ExceptionReport.TrimStack(ExceptionReport.StackOf(actionable), 6) : null;
                if (stack != null) d["stackTrace"] = stack;
                return d;
            }
        }
    }

    /// <summary>player_input_actions' parameters, parsed and checked before anything is read (pure).</summary>
    internal sealed class PlayerActionArgs
    {
        public const int MaxActions = 16;
        public const int MaxProjections = 8;
        public const int MaxObserveFrames = 120;
        public static readonly string[] Supported = { "actions", "asset", "observeFrames", "projections", "devices", "ui" };

        public List<PlayerActionSelector> Actions = new List<PlayerActionSelector>();
        public List<string> Projections = new List<string>();
        public string Asset;
        public int ObserveFrames;
        public bool Devices = true;
        public bool Ui = true;

        /// <summary>Anything unknown, out of range or empty is INVALID_ARGS (keys starting with "__" are the bridge's own).</summary>
        public static PlayerActionArgs Parse(Dictionary<string, object> args)
        {
            args = args ?? new Dictionary<string, object>();
            var unused = args.Where(kv => kv.Value != null && !kv.Key.StartsWith("__", StringComparison.Ordinal) && Array.IndexOf(Supported, kv.Key) < 0)
                .Select(kv => kv.Key).ToList();
            if (unused.Count > 0)
                throw new PlayerCommandException("INVALID_ARGS", $"player_input_actions does not use {string.Join(", ", unused)}; its parameters are {string.Join(", ", Supported)}.");
            var parsed = new PlayerActionArgs
            {
                Actions = Names(args, "actions", MaxActions).Select(PlayerActionSelector.Parse).ToList(),
                Projections = Names(args, "projections", MaxProjections),
                Asset = PlayerArgs.Str(args, "asset"),
                ObserveFrames = PlayerArgs.IntStrict(args, "observeFrames", 0, 0, MaxObserveFrames),
                Devices = PlayerArgs.Bool(args, "devices", true),
                Ui = PlayerArgs.Bool(args, "ui", true)
            };
            if (parsed.Actions.Count == 0 && parsed.Projections.Count == 0)
                throw new PlayerCommandException("INVALID_ARGS", "Name what to read: actions (e.g. [\"Gameplay/Point\", \"Gameplay/Click\"]) and/or projections the game registered with PlayerDiagnostics.Register.");
            if (parsed.Asset != null && parsed.Actions.Count == 0)
                throw new PlayerCommandException("INVALID_ARGS", "asset narrows the actions a name matches: pass actions too.");
            return parsed;
        }

        /// <summary>A string or an array of non-empty strings, at most <paramref name="max"/>.</summary>
        private static List<string> Names(Dictionary<string, object> args, string key, int max)
        {
            var list = new List<string>();
            if (!args.TryGetValue(key, out var v) || v == null) return list;
            if (v is string single) v = new List<object> { single };
            if (!(v is IList items)) throw new PlayerCommandException("INVALID_ARGS", $"'{key}' must be a string or an array of strings.");
            foreach (var item in items)
            {
                var name = (item as string)?.Trim();
                if (string.IsNullOrEmpty(name))
                    throw new PlayerCommandException("INVALID_ARGS", $"'{key}' entries must be non-empty strings (got {(item == null ? "null" : "'" + Convert.ToString(item, CultureInfo.InvariantCulture) + "'")}).");
                list.Add(name);
            }
            if (list.Count > max)
                throw new PlayerCommandException("INVALID_ARGS", $"'{key}' names at most {max} entries (got {list.Count}): split them over several calls.");
            return list;
        }
    }

    /// <summary>One entry of player_input_actions' actions: "Map/Action", "Action" (any map) or an action id.</summary>
    internal sealed class PlayerActionSelector
    {
        public string Text;
        /// <summary>Null: any map (or none).</summary>
        public string Map;
        /// <summary>Null for an id selector.</summary>
        public string Name;
        /// <summary>The id in "D" format, for an id selector.</summary>
        public string Id;

        public static PlayerActionSelector Parse(string text)
        {
            var s = (text ?? "").Trim();
            if (s.Length == 0) throw new PlayerCommandException("INVALID_ARGS", "An action name is empty: use \"Map/Action\", \"Action\" or an action id.");
            if (Guid.TryParse(s, out var id)) return new PlayerActionSelector { Text = s, Id = id.ToString("D") };
            var slash = s.IndexOf('/');
            if (slash < 0) return new PlayerActionSelector { Text = s, Name = s };
            var map = s.Substring(0, slash).Trim();
            var name = s.Substring(slash + 1).Trim();
            if (map.Length == 0 || name.Length == 0)
                throw new PlayerCommandException("INVALID_ARGS", $"'{s}' is not \"Map/Action\": both parts must be named.");
            return new PlayerActionSelector { Text = s, Map = map, Name = name };
        }

        /// <summary>Names compare case-insensitively, as InputActionAsset.FindAction does.</summary>
        public bool Matches(PlayerActionCandidate c) =>
            Id != null
                ? string.Equals(c.Id, Id, StringComparison.OrdinalIgnoreCase)
                : string.Equals(c.Name, Name, StringComparison.OrdinalIgnoreCase) && (Map == null || string.Equals(c.Map, Map, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>An action a selector can name, as plain data (the InputAction itself stays opaque), so matching is tested without the Input System.</summary>
    internal sealed class PlayerActionCandidate
    {
        public string Name;
        /// <summary>The action map's name; null for a standalone action.</summary>
        public string Map;
        /// <summary>The InputActionAsset's name and instance id; null for a map built in code.</summary>
        public string Asset, AssetInstanceId;
        /// <summary>The stored id ("D" format); null when the action never had one.</summary>
        public string Id;
        public bool Enabled;
        /// <summary>Where it was found: enabled, projectWide, playerInput, loadedAsset.</summary>
        public readonly List<string> Sources = new List<string>();
        /// <summary>The PlayerInput whose actions these are ({gameObject, playerIndex, …}), or null.</summary>
        public Dictionary<string, object> Owner;
        /// <summary>The InputAction.</summary>
        public object Action;

        public string Key => Map != null ? Map + "/" + Name : Name;

        public string Label => Key + " in " + (Asset != null ? $"asset '{Asset}' ({AssetInstanceId})" : "a map built in code");

        public bool InAsset(string asset) =>
            asset != null && (string.Equals(Asset, asset, StringComparison.OrdinalIgnoreCase) || (AssetInstanceId != null && AssetInstanceId == asset));

        public Dictionary<string, object> Json()
        {
            var d = new Dictionary<string, object>
            {
                { "action", Key },
                { "asset", Asset },
                { "id", Id },
                { "enabled", Enabled },
                { "sources", Sources.Cast<object>().ToList() }
            };
            if (AssetInstanceId != null) d["assetInstanceId"] = AssetInstanceId;
            if (Owner != null) d["playerInput"] = Owner;
            return d;
        }
    }

    internal sealed class PlayerActionMatch
    {
        public PlayerActionSelector Selector;
        public PlayerActionCandidate Candidate;
        /// <summary>Disabled actions of the same name the selector also matched (it took the only enabled one).</summary>
        public List<PlayerActionCandidate> AlsoMatched = new List<PlayerActionCandidate>();
        /// <summary>Why the match may not be the action game code reads, or null.</summary>
        public string Note;
    }

    /// <summary>Which action each selector names (pure).</summary>
    internal static class PlayerActionSelection
    {
        private const int MaxListed = 16;

        /// <summary>
        /// The action each selector names, or an ACTION_NOT_FOUND / AMBIGUOUS_ACTION error for the first one that does not
        /// name exactly one. <paramref name="asset"/> keeps only actions of that asset (name or assetInstanceId). A selector
        /// matching several actions takes its only ENABLED match — the one game code reads; the others are reported as
        /// alsoMatched. Several enabled matches, or only disabled ones, are ambiguous: never a silent pick.
        /// </summary>
        public static bool TryResolve(IList<PlayerActionSelector> selectors, IList<PlayerActionCandidate> all, string asset,
            Dictionary<string, object> searched, out List<PlayerActionMatch> chosen, out Dictionary<string, object> error)
        {
            chosen = new List<PlayerActionMatch>();
            error = null;
            foreach (var sel in selectors)
            {
                var matches = all.Where(sel.Matches).ToList();
                var inScope = asset == null ? matches : matches.Where(c => c.InAsset(asset)).ToList();
                if (inScope.Count == 0)
                {
                    error = NotFound(sel, all, asset, matches, searched);
                    return false;
                }
                if (inScope.Count == 1)
                {
                    var only = inScope[0];
                    // A map built in code is found only while it is enabled: disabled for a moment (a menu, a rebind), it
                    // leaves a loaded asset's copy as the only match.
                    var note = !only.Enabled && only.Sources.Count == 1 && only.Sources[0] == "loadedAsset"
                        ? "The only match is a disabled action of a loaded InputActionAsset. A map built in code is found only while it is enabled, so game code may read another action of this name: read again while the game's map is enabled."
                        : null;
                    chosen.Add(new PlayerActionMatch { Selector = sel, Candidate = only, Note = note });
                    continue;
                }
                var enabled = inScope.Where(c => c.Enabled).ToList();
                if (enabled.Count == 1)
                {
                    chosen.Add(new PlayerActionMatch { Selector = sel, Candidate = enabled[0], AlsoMatched = inScope.Where(c => c != enabled[0]).ToList() });
                    continue;
                }
                error = PlayerArgs.Error("AMBIGUOUS_ACTION",
                    $"'{sel.Text}' names {inScope.Count} actions, {(enabled.Count == 0 ? "none" : enabled.Count.ToString(CultureInfo.InvariantCulture))} of them enabled: {string.Join("; ", inScope.Take(MaxListed).Select(c => c.Label))}.",
                    "Name it as \"Map/Action\" or by its id, or pass asset (a candidate's asset name or assetInstanceId).",
                    new Dictionary<string, object>
                    {
                        { "selector", sel.Text },
                        { "candidates", inScope.Take(MaxListed).Select(c => (object)c.Json()).ToList() },
                        { "searched", searched }
                    });
                return false;
            }
            return true;
        }

        private static Dictionary<string, object> NotFound(PlayerActionSelector sel, IList<PlayerActionCandidate> all, string asset,
            List<PlayerActionCandidate> outsideAsset, Dictionary<string, object> searched)
        {
            var extra = new Dictionary<string, object> { { "selector", sel.Text }, { "searched", searched } };
            if (outsideAsset.Count > 0)
            {
                extra["outsideAsset"] = outsideAsset.Take(MaxListed).Select(c => (object)c.Json()).ToList();
                return PlayerArgs.Error("ACTION_NOT_FOUND",
                    $"'{sel.Text}' names no action of asset '{asset}', but {outsideAsset.Count} outside it: {string.Join("; ", outsideAsset.Take(MaxListed).Select(c => c.Label))}.",
                    "Drop asset, or pass one of their asset names or assetInstanceIds.", extra);
            }
            var similar = Similar(sel, all);
            if (similar.Count > 0) extra["similar"] = similar;
            else extra["enabledActions"] = all.Where(c => c.Enabled).Select(c => c.Key).Distinct(StringComparer.OrdinalIgnoreCase).Take(40).Cast<object>().ToList();
            return PlayerArgs.Error("ACTION_NOT_FOUND", $"No input action matches '{sel.Text}'.",
                "Name actions as \"Map/Action\" or \"Action\" (case-insensitive) or by id. Searched: enabled actions (maps built in code included), the project-wide actions, PlayerInput components and loaded InputActionAssets — a disabled action outside any loaded asset cannot be found.",
                extra);
        }

        /// <summary>Names close to the selector's: containing it or contained in it first, then the other actions of its map.</summary>
        internal static List<object> Similar(PlayerActionSelector sel, IEnumerable<PlayerActionCandidate> all)
        {
            if (sel.Name == null) return new List<object>();
            var list = all.ToList();
            var byName = list.Where(c => c.Name != null && (c.Name.IndexOf(sel.Name, StringComparison.OrdinalIgnoreCase) >= 0 || sel.Name.IndexOf(c.Name, StringComparison.OrdinalIgnoreCase) >= 0));
            var sameMap = sel.Map == null ? Enumerable.Empty<PlayerActionCandidate>() : list.Where(c => string.Equals(c.Map, sel.Map, StringComparison.OrdinalIgnoreCase));
            return byName.Concat(sameMap).Select(c => c.Key).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxListed).Cast<object>().ToList();
        }
    }

    /// <summary>An action value (ReadValueAsObject) as JSON: Vector2 {x,y}, float, bool …; other structs through JsonValue, capped (pure).</summary>
    internal static class PlayerActionValue
    {
        public static object ToJson(object v)
        {
            switch (v)
            {
                case null: return null;
                case float f: return Number(f);
                case double d: return Number(d);
                case Vector2 v2: return new Dictionary<string, object> { { "x", Number(v2.x) }, { "y", Number(v2.y) } };
                case Vector3 v3: return new Dictionary<string, object> { { "x", Number(v3.x) }, { "y", Number(v3.y) }, { "z", Number(v3.z) } };
                case Quaternion q: return new Dictionary<string, object> { { "x", Number(q.x) }, { "y", Number(q.y) }, { "z", Number(q.z) }, { "w", Number(q.w) } };
                case bool _:
                case string _:
                case int _:
                case long _:
                case uint _:
                case short _:
                case ushort _:
                case byte _:
                case sbyte _:
                    return v;
                // TouchState, Pose, a composite's own struct: their fields, capped.
                default: return new JsonValue { MaxDepth = 4, MaxElements = 16, MaxNodes = 64, MaxBytes = 2048 }.ToJson(v);
            }
        }

        /// <summary>4 decimals (a stick inside its dead zone, a sub-pixel pointer); NaN / Infinity as text.</summary>
        public static object Number(double d) => Round(d, 4);

        /// <summary>An input timestamp in seconds, to the microsecond: two events of one frame stay apart.</summary>
        public static object Seconds(double d) => Round(d, 6);

        private static object Round(double d, int decimals) =>
            double.IsNaN(d) || double.IsInfinity(d) ? (object)d.ToString(CultureInfo.InvariantCulture) : Math.Round(d, decimals);
    }

    internal static class PlayerActionDiagnostics
    {
        public const string Description =
            "Read-only Input System diagnostics: what game code reading the named InputActions gets now, kept apart from raw device state — what player_input's device acknowledgements cannot show. Never enables, disables, rebinds or re-routes anything. Params: actions (1–16 names, required unless projections: \"Map/Action\" or \"Action\", case-insensitive, or an action id; searched among enabled actions (InputSystem.ListEnabledActions, maps built in code included), the project-wide actions, active PlayerInput components and loaded InputActionAssets; a name matching several actions takes its only enabled match and lists the others in alsoMatched, otherwise AMBIGUOUS_ACTION lists the candidates; ACTION_NOT_FOUND lists similar names), asset (only actions of the InputActionAsset with this name or assetInstanceId), observeFrames (0–120, default 0: then also read the actions once per frame for that many frames, each sample with its frame, input clock, the current pointer's raw state and the named projections; cut short with truncated when the call's timeoutMs runs out), projections (1–8 names the game registered with PlayerDiagnostics.Register(name, () => value): its own read-only state such as input-capture eligibility or a hold timer; each capped at 4 KB, 1 KB per observed frame; one that throws or is not registered reports its own error), devices (default true: raw pointer and keyboard device state), ui (default true: a fresh hit test at the current pointer — UI Toolkit panel.Pick per panel and uGUI EventSystem.RaycastAll — next to the EventSystem's cached IsPointerOverGameObject). Every read — the snapshot and each observed sample — takes the actions, devices and projections together at the bridge's late point of one frame (its LateUpdate, after every game script's Update), so they are same-frame facts and frame names the frame they were read in; as player_capture telemetry the read runs at the end of the frame. Result: readAt {frame, realtime, unscaledTime, gameTime, timeScale, unscaledDeltaMs, inputTime (InputState.currentTime), inputUpdateCount (the input update WasPressedThisFrame & co. call this frame), inputUpdateType}, input {updateMode, backgroundBehavior, activeInputHandling}, actions [{selector, action (Map/Action), asset, assetInstanceId, id, enabled, sources, playerInput {gameObject, playerIndex, currentActionMap, controlScheme, pairedDevices}, alsoMatched, type, expectedControlType, interactions, processors, phase (with the default interaction a driven Value action reads Started between its Performed changes, a held Button Performed), value (ReadValueAsObject: Vector2 {x,y}, float, …; null while no control drives the action — ReadValue<T>() then returns default(T) passed through the binding's processors, which a normalize or clamp can make non-zero), valueType, isPressed, wasPressedThisFrame, wasReleasedThisFrame, wasPerformedThisFrame, wasCompletedThisFrame (Input System 1.8+), activeControl {path, device {id, name, layout, native, virtual (unity-mcp's own player_input device), enabled}} (for a composite such as WASD one of its part keys, not necessarily a held one: the device is what tells), boundControls {count, paths} (enabled actions), conflictResolution (a Value action bound to several pointer devices: it follows the most actuated one, not the last that moved), restrictedToDevices (the map's or asset's device list, e.g. a PlayerInput's paired devices), note (the only match is a disabled loaded asset's copy while a map built in code may be disabled for a moment)}], devices {current {mouse, pointer, keyboard}, pointers [{id, name, layout, native, virtual, enabled, kind, position, delta, pressed, lastEventTime (when its last input event arrived, on inputTime's clock)}], keyboards [...]}, ui {pointer, uiToolkit, ugui {eventSystem, hitCount, hits, topHitIsUiToolkitPanel}, cachedPointerOverGameObject, inputRoute}, projections {name: {value, truncated?} | {error, code}}, observed {requested, frames [{frame, unscaledTime, inputTime, inputUpdateCount, currentPointer, actions [{selector, enabled, phase, value, isPressed, was…ThisFrame, activeControl (path)}], projections}], truncated}. A Value action bound to several controls follows the most actuated one and ignores a smaller change from another control (for a pointer position, the distance from the bottom-left corner), so read activeControl instead of inferring from Mouse.current; an event that changes nothing moves its device's lastEventTime without any action edge, yet still makes a mouse or pen Mouse.current / Pointer.current (a keyboard only when a key changed), so .current names the device that spoke last, not the one driving an action. Read-only, so it can be player_capture / player_capture_burst telemetry (each captured frame is one read, so observeFrames is refused there with INVALID_ARGS; pass devices:false, ui:false to stay under the 4 KB telemetry cap). Without the Input System package: NOT_SUPPORTED.";

        /// <summary>Listings stop here.</summary>
        private const int MaxDevices = 16, MaxBoundControls = 8, MaxUiHits = 5, MaxPressedKeys = 16;

#if UNITY_MCP_HAS_INPUTSYSTEM
        public static bool Available => true;

        /// <summary>The names player_input (and the Editor's simulate_input) give their virtual devices.</summary>
        private static readonly HashSet<string> s_UnityMcpDevices = new HashSet<string> { "UnityMCPKeyboard", "UnityMCPMouse", "UnityMCPTouchscreen", "UnityMCPGamepad" };

        // Input System 1.8+ members (the package floor is 1.7), looked up once.
        private static readonly PropertyInfo s_ProjectWideActions = typeof(InputSystem).GetProperty("actions", BindingFlags.Public | BindingFlags.Static);
        private static readonly MethodInfo s_WasCompletedThisFrame = typeof(InputAction).GetMethod("WasCompletedThisFrame", Type.EmptyTypes);
        /// <summary>The id as stored: InputAction.id creates (and keeps) one for an action that has none.</summary>
        private static readonly FieldInfo s_StoredId = typeof(InputAction).GetField("m_Id", BindingFlags.Instance | BindingFlags.NonPublic);

#if ENABLE_INPUT_SYSTEM && ENABLE_LEGACY_INPUT_MANAGER
        private const string ActiveInputHandling = "Both";
#elif ENABLE_INPUT_SYSTEM
        private const string ActiveInputHandling = "InputSystem";
#else
        private const string ActiveInputHandling = "InputManager (old) — the Input System does not run";
#endif

        public static object Run(Dictionary<string, object> args)
        {
            var parsed = PlayerActionArgs.Parse(args);
            var call = PlayerBridge.CurrentCall;
            // Capture telemetry runs outside any call, at the end of a frame, and never awaits: an observer started there
            // would keep sampling (game projections included) for up to observeFrames frames with nobody reading it.
            if (parsed.ObserveFrames > 0 && call == null)
                throw new PlayerCommandException("INVALID_ARGS", "observeFrames needs its own unity_player_command call; as player_capture / player_capture_burst telemetry each captured frame is one read: drop observeFrames.");
            var all = Collect(out var searched);
            if (!PlayerActionSelection.TryResolve(parsed.Actions, all, parsed.Asset, searched, out var chosen, out var error)) return error;
            // Telemetry reads at the end of a frame already, and must answer synchronously.
            if (call == null) return Snapshot(chosen, parsed.Projections, parsed.Devices, parsed.Ui);
            var timeoutMs = PlayerArgs.Int(args, PlayerArgs.TimeoutKey, 30000, 1000, int.MaxValue);
            return ReadAsync(parsed, chosen, PlayerArgs.CallTimeLeftMs(timeoutMs, call.ElapsedMs), call.ClientGone);
        }

        /// <summary>
        /// A call's read, at the late point of the frame it runs in (PlayerBridge.LateInFrame): the command runs in the
        /// bridge's Update, which Unity does not order against the game's, so a projection the game sets in its own Update
        /// could otherwise be the previous frame's while the actions beside it are this frame's.
        /// </summary>
        private static async Task<object> ReadAsync(PlayerActionArgs parsed, List<PlayerActionMatch> chosen, long timeLeftMs, CancellationToken clientGone)
        {
            await PlayerBridge.LateInFrame(0);
            var result = Snapshot(chosen, parsed.Projections, parsed.Devices, parsed.Ui);
            if (parsed.ObserveFrames == 0) return result;
            return await ObserveAsync(result, chosen, parsed.Projections, parsed.ObserveFrames, timeLeftMs, clientGone);
        }

        // ─── Finding actions ───────────────────────────────────────────

        private sealed class SameAction : IEqualityComparer<InputAction>
        {
            public static readonly SameAction Instance = new SameAction();
            public bool Equals(InputAction a, InputAction b) => ReferenceEquals(a, b);
            public int GetHashCode(InputAction a) => RuntimeHelpers.GetHashCode(a);
        }

        /// <summary>Every action a selector may name, with where it was found. Reads only: nothing is enabled, resolved or created.</summary>
        internal static List<PlayerActionCandidate> Collect(out Dictionary<string, object> searched)
        {
            var list = new List<PlayerActionCandidate>();
            var byAction = new Dictionary<InputAction, PlayerActionCandidate>(SameAction.Instance);
            void Add(InputAction action, string source, Dictionary<string, object> owner = null)
            {
                if (action == null) return;
                if (!byAction.TryGetValue(action, out var c))
                {
                    var map = action.actionMap;
                    var asset = map != null ? map.asset : null;
                    c = new PlayerActionCandidate
                    {
                        Name = action.name,
                        Map = map?.name,
                        Asset = asset != null ? asset.name : null,
                        AssetInstanceId = asset != null ? JsonValue.ObjectId(asset) : null,
                        Id = StoredId(action),
                        Enabled = action.enabled,
                        Action = action
                    };
                    byAction[action] = c;
                    list.Add(c);
                }
                if (!c.Sources.Contains(source)) c.Sources.Add(source);
                if (owner != null && c.Owner == null) c.Owner = owner;
            }

            var enabled = InputSystem.ListEnabledActions();
            foreach (var action in enabled) Add(action, "enabled");
            InputActionAsset projectWide = null;
            try { projectWide = s_ProjectWideActions?.GetValue(null) as InputActionAsset; }
            catch { }
            if (projectWide != null) foreach (var action in projectWide) Add(action, "projectWide");
            // Active PlayerInputs only: their actions are initialized (an inactive one's getter would initialize them).
            var players = InputSystemPlayerInput.all;
            foreach (var player in players)
            {
                var actions = player != null ? player.actions : null;
                if (actions == null) continue;
                var owner = Owner(player);
                foreach (var action in actions) Add(action, "playerInput", owner);
            }
            var assets = Resources.FindObjectsOfTypeAll<InputActionAsset>();
            foreach (var asset in assets)
                foreach (var action in asset) Add(action, "loadedAsset");
            searched = new Dictionary<string, object>
            {
                { "enabledActions", enabled.Count },
                { "projectWideAsset", projectWide != null ? projectWide.name : null },
                { "playerInputs", players.Count },
                { "loadedAssets", assets.Length },
                { "actions", list.Count }
            };
            return list;
        }

        private static string StoredId(InputAction action)
        {
            string raw = null;
            try { raw = s_StoredId?.GetValue(action) as string; }
            catch { }
            return Guid.TryParse(raw, out var id) ? id.ToString("D") : null;
        }

        private static Dictionary<string, object> Owner(InputSystemPlayerInput player)
        {
            var d = new Dictionary<string, object> { { "gameObject", PathOf(player.transform) }, { "playerIndex", player.playerIndex } };
            try
            {
                d["currentActionMap"] = player.currentActionMap?.name;
                d["controlScheme"] = player.currentControlScheme;
                d["pairedDevices"] = player.devices.Select(x => (object)x.name).ToList();
            }
            catch { }
            return d;
        }

        private static string PathOf(Transform t)
        {
            var parts = new List<string>();
            for (; t != null; t = t.parent) parts.Add(t.name);
            parts.Reverse();
            return "/" + string.Join("/", parts);
        }

        // ─── Reading ───────────────────────────────────────────────────

        internal static Dictionary<string, object> Snapshot(List<PlayerActionMatch> chosen, IList<string> projections, bool devices, bool ui)
        {
            var d = new Dictionary<string, object> { { "ok", true }, { "readAt", ReadAt() }, { "input", InputFacts() } };
            d["actions"] = chosen.Select(m => (object)Describe(m)).ToList();
            if (devices) d["devices"] = Devices();
            if (ui) d["ui"] = FreshUi();
            if (projections.Count > 0) d["projections"] = PlayerDiagnostics.Read(projections, PlayerDiagnostics.SnapshotBytes, withStack: true);
            d["note"] = "actions = what game code reading those InputActions gets in this frame (value, phase, the control driving it); devices = what the devices hold. A device can hold input no action consumes (another control drives the action, a device restriction, the phase), and neither shows what the game did with it: projections are the game's own view.";
            return d;
        }

        /// <summary>observeFrames: the actions once per frame (compact), with the frame's input clock and the current pointer's raw state.</summary>
        internal static Dictionary<string, object> Sample(List<PlayerActionMatch> chosen, IList<string> projections)
        {
            var d = new Dictionary<string, object>
            {
                { "frame", Time.frameCount },
                { "unscaledTime", Math.Round(Time.unscaledTimeAsDouble, 4) }
            };
            AddInputClock(d);
            d["currentPointer"] = CurrentPointer();
            d["actions"] = chosen.Select(m =>
            {
                var r = new Dictionary<string, object> { { "selector", m.Selector.Text } };
                foreach (var kv in Reading((InputAction)m.Candidate.Action, full: false)) r[kv.Key] = kv.Value;
                return (object)r;
            }).ToList();
            if (projections.Count > 0) d["projections"] = PlayerDiagnostics.Read(projections, PlayerDiagnostics.ObservedBytes, withStack: false);
            return d;
        }

        /// <summary>
        /// One Sample per frame after the snapshot, each at that frame's late point, so a press, its hold and its release
        /// show frame by frame. Cut short (observed.truncated) when the call's time is nearly gone, its client left or the
        /// bridge stopped.
        /// </summary>
        private static async Task<object> ObserveAsync(Dictionary<string, object> result, List<PlayerActionMatch> chosen, IList<string> projections,
            int frames, long timeLeftMs, CancellationToken clientGone)
        {
            var clock = Stopwatch.StartNew();
            var samples = new List<object>();
            string truncated = null;
            try
            {
                while (samples.Count < frames)
                {
                    // 2 s of the call's timeout stay for the reply, as for player_input's holds.
                    if (clock.ElapsedMilliseconds + 2000 >= timeLeftMs) { truncated = "timeout"; break; }
                    await PlayerBridge.LateInFrame(1);
                    if (clientGone.IsCancellationRequested) { truncated = "clientGone"; break; }
                    samples.Add(Sample(chosen, projections));
                }
            }
            catch (OperationCanceledException) { truncated = "bridgeStopped"; }
            var observed = new Dictionary<string, object> { { "requested", frames }, { "frames", samples } };
            if (truncated != null) observed["truncated"] = truncated;
            if (truncated == "timeout")
                observed["hint"] = $"The call's timeoutMs ran out after {samples.Count} frames: raise unity_player_command timeoutMs or observe fewer frames.";
            result["observed"] = observed;
            return result;
        }

        private static Dictionary<string, object> Describe(PlayerActionMatch m)
        {
            var action = (InputAction)m.Candidate.Action;
            var d = new Dictionary<string, object> { { "selector", m.Selector.Text } };
            foreach (var kv in m.Candidate.Json()) d[kv.Key] = kv.Value;
            if (m.AlsoMatched.Count > 0) d["alsoMatched"] = m.AlsoMatched.Select(c => (object)c.Json()).ToList();
            if (m.Note != null) d["note"] = m.Note;
            try
            {
                d["type"] = action.type.ToString();
                d["expectedControlType"] = action.expectedControlType;
                if (!string.IsNullOrEmpty(action.interactions)) d["interactions"] = action.interactions;
                if (!string.IsNullOrEmpty(action.processors)) d["processors"] = action.processors;
            }
            catch (Exception ex) { d["error"] = Headline(ex); }
            foreach (var kv in Reading(action, full: true)) d[kv.Key] = kv.Value;
            Bindings(action, d);
            return d;
        }

        /// <summary>
        /// What game code reading <paramref name="action"/> gets now. <paramref name="full"/> adds the value's type and the
        /// active control's device; without it activeControl is the control path only.
        /// </summary>
        internal static Dictionary<string, object> Reading(InputAction action, bool full)
        {
            var d = new Dictionary<string, object>();
            try
            {
                d["enabled"] = action.enabled;
                d["phase"] = action.phase.ToString();
                object raw = null;
                try { raw = action.ReadValueAsObject(); }
                catch (Exception ex) { d["valueError"] = Headline(ex); }
                d["value"] = PlayerActionValue.ToJson(raw);
                if (full) d["valueType"] = raw?.GetType().Name;
                d["isPressed"] = action.IsPressed();
                d["wasPressedThisFrame"] = action.WasPressedThisFrame();
                d["wasReleasedThisFrame"] = action.WasReleasedThisFrame();
                d["wasPerformedThisFrame"] = action.WasPerformedThisFrame();
                if (s_WasCompletedThisFrame != null) d["wasCompletedThisFrame"] = s_WasCompletedThisFrame.Invoke(action, null);
                var control = action.activeControl;
                if (!full) d["activeControl"] = control?.path;
                else d["activeControl"] = control == null ? null : new Dictionary<string, object> { { "path", control.path }, { "device", DeviceJson(control.device) } };
            }
            catch (Exception ex) { d["error"] = Headline(ex); }
            return d;
        }

        /// <summary>
        /// The controls an enabled action is bound to (its bindings are resolved already; a disabled action's would be
        /// resolved by reading them, so they are left alone) and the map's or asset's device restriction.
        /// </summary>
        private static void Bindings(InputAction action, Dictionary<string, object> d)
        {
            try
            {
                if (action.enabled)
                {
                    var controls = action.controls;
                    d["boundControls"] = new Dictionary<string, object>
                    {
                        { "count", controls.Count },
                        { "paths", controls.Take(MaxBoundControls).Select(c => (object)c.path).ToList() }
                    };
                    // The trap behind a Point that stays on another pointer than the one that moved.
                    var pointers = controls.Select(c => c.device).OfType<Pointer>().Distinct().Count();
                    if (action.type == InputActionType.Value && pointers > 1)
                        d["conflictResolution"] = $"A Value action bound to {pointers} pointer devices follows the most actuated control (for a position, the one farthest from the bottom-left corner), not the pointer that moved last: activeControl names the one it reads. A PassThrough action (as the Input System's own UI/Point) follows every change.";
                }
                var restriction = action.actionMap?.devices;
                if (restriction.HasValue) d["restrictedToDevices"] = restriction.Value.Select(x => (object)x.name).ToList();
            }
            catch (Exception ex) { d["bindingsError"] = Headline(ex); }
        }

        private static Dictionary<string, object> ReadAt()
        {
            var d = new Dictionary<string, object>();
            FrameClock.AddTo(d);
            AddInputClock(d);
            return d;
        }

        /// <summary>The input clock: WasPressedThisFrame &amp; co. compare against the input update counted in inputUpdateCount.</summary>
        private static void AddInputClock(Dictionary<string, object> d)
        {
            d["inputTime"] = PlayerActionValue.Seconds(InputState.currentTime);
            d["inputUpdateCount"] = (long)InputState.updateCount;
            d["inputUpdateType"] = InputState.currentUpdateType.ToString();
        }

        private static Dictionary<string, object> InputFacts()
        {
            var settings = InputSystem.settings;
            var d = new Dictionary<string, object>
            {
                { "updateMode", settings != null ? settings.updateMode.ToString() : null },
                { "backgroundBehavior", settings != null ? settings.backgroundBehavior.ToString() : null },
                { "activeInputHandling", ActiveInputHandling }
            };
#if !ENABLE_INPUT_SYSTEM
            d["warning"] = "This build's Active Input Handling excludes the Input System package: its devices and actions never update.";
#endif
            return d;
        }

        // ─── Raw devices ───────────────────────────────────────────────

        private static bool IsUnityMcp(InputDevice d) => d != null && s_UnityMcpDevices.Contains(d.name);

        private static Dictionary<string, object> DeviceJson(InputDevice d) => new Dictionary<string, object>
        {
            { "id", d.deviceId },
            { "name", d.name },
            { "layout", d.layout },
            { "native", d.native },
            { "virtual", IsUnityMcp(d) },
            { "enabled", d.enabled }
        };

        private static string KindOf(Pointer p) => p is Mouse ? "mouse" : p is Pen ? "pen" : p is Touchscreen ? "touchscreen" : "pointer";

        private static List<object> Pressed(Pointer p)
        {
            var list = new List<object>();
            if (p is Mouse m)
            {
                if (m.leftButton.isPressed) list.Add("left");
                if (m.rightButton.isPressed) list.Add("right");
                if (m.middleButton.isPressed) list.Add("middle");
                if (m.forwardButton.isPressed) list.Add("forward");
                if (m.backButton.isPressed) list.Add("back");
            }
            else if (p.press.isPressed) list.Add("press");
            return list;
        }

        /// <summary>
        /// Raw pointer and keyboard state, read from the devices' own controls (reading never makes a device current).
        /// lastEventTime is when the device last received an input event (inputTime's clock): an event that changes
        /// nothing still moves it, InputState.Change does not. (wasUpdatedThisFrame cannot tell: a pointer's per-update
        /// delta reset sets it on every update.)
        /// </summary>
        private static Dictionary<string, object> Devices()
        {
            var pointers = new List<object>();
            var keyboards = new List<object>();
            int otherPointers = 0, otherKeyboards = 0;
            foreach (var device in InputSystem.devices)
            {
                if (!(device is Pointer) && !(device is Keyboard)) continue;
                var full = device is Pointer ? pointers.Count >= MaxDevices : keyboards.Count >= MaxDevices;
                if (full)
                {
                    if (device is Pointer) otherPointers++;
                    else otherKeyboards++;
                    continue;
                }
                var d = DeviceJson(device);
                try
                {
                    if (device is Pointer p)
                    {
                        d["kind"] = KindOf(p);
                        d["position"] = PlayerArgs.Xy(p.position.ReadValue());
                        d["delta"] = PlayerArgs.Xy(p.delta.ReadValue());
                        d["pressed"] = Pressed(p);
                    }
                    else if (device is Keyboard kb)
                    {
                        var keys = new List<object>();
                        foreach (var k in kb.allKeys)
                            if (k != null && k.isPressed && keys.Count < MaxPressedKeys) keys.Add(k.keyCode.ToString());
                        d["pressed"] = keys;
                    }
                    d["lastEventTime"] = PlayerActionValue.Seconds(device.lastUpdateTime);
                }
                catch (Exception ex) { d["error"] = Headline(ex); }
                (device is Pointer ? pointers : keyboards).Add(d);
            }
            var result = new Dictionary<string, object>
            {
                { "current", new Dictionary<string, object> { { "mouse", Mouse.current?.name }, { "pointer", Pointer.current?.name }, { "keyboard", Keyboard.current?.name } } },
                { "pointers", pointers },
                { "keyboards", keyboards }
            };
            if (otherPointers > 0) result["morePointers"] = otherPointers;
            if (otherKeyboards > 0) result["moreKeyboards"] = otherKeyboards;
            return result;
        }

        private static Dictionary<string, object> CurrentPointer()
        {
            var p = Pointer.current;
            if (p == null) return null;
            try
            {
                return new Dictionary<string, object>
                {
                    { "device", p.name },
                    { "virtual", IsUnityMcp(p) },
                    { "position", PlayerArgs.Xy(p.position.ReadValue()) },
                    { "pressed", Pressed(p) },
                    { "lastEventTime", PlayerActionValue.Seconds(p.lastUpdateTime) }
                };
            }
            catch (Exception ex) { return new Dictionary<string, object> { { "device", p.name }, { "error", Headline(ex) } }; }
        }

        // ─── UI at the pointer ─────────────────────────────────────────

        /// <summary>
        /// A fresh hit test at the current pointer (UI Toolkit panel.Pick per panel, uGUI EventSystem.RaycastAll), next to
        /// the EventSystem's cached answer, which follows the input module's last processed pointer event.
        /// </summary>
        private static Dictionary<string, object> FreshUi()
        {
            var d = new Dictionary<string, object>();
            var pointer = Pointer.current;
            if (pointer != null)
            {
                var screen = pointer.position.ReadValue();
                var at = PlayerCoords.DescribePoint(screen, Screen.width, Screen.height);
                at["device"] = pointer.name;
                d["pointer"] = at;
                d["uiToolkit"] = PlayerUi.PickAtScreen(screen);
                d["ugui"] = UguiHits(screen);
            }
            else d["pointer"] = null;
            d["cachedPointerOverGameObject"] = UiInputRoute.PointerOverGameObject();
            d["inputRoute"] = UiInputRoute.Describe();
            d["note"] = "uiToolkit and ugui are hit tests made now at the current pointer (Pointer.current); cachedPointerOverGameObject is EventSystem.IsPointerOverGameObject(), answered from the input module's last processed pointer event (the OS cursor under StandaloneInputModule).";
            return d;
        }

        private static Dictionary<string, object> UguiHits(Vector2 screen)
        {
            var probe = PlayerUgui.Probe(screen);
            var d = new Dictionary<string, object> { { "eventSystem", probe.HasEventSystem } };
#if UNITY_MCP_HAS_UGUI
            var hits = probe.Hits as List<UnityEngine.EventSystems.RaycastResult> ?? new List<UnityEngine.EventSystems.RaycastResult>();
            d["hitCount"] = hits.Count;
            d["hits"] = hits.Take(MaxUiHits).Select(h => (object)new Dictionary<string, object>
            {
                { "gameObject", PlayerUgui.PathOf(h.gameObject) },
                { "raycaster", h.module != null ? h.module.GetType().Name : null },
                { "sortingOrder", h.sortingOrder },
                { "distance", PlayerActionValue.Number(h.distance) }
            }).ToList();
            if (probe.TopHit) d["topHitIsUiToolkitPanel"] = probe.TopHitIsPanel;
#else
            d["available"] = false;
#endif
            return d;
        }

        private static string Headline(Exception ex) => ExceptionReport.Headline(ExceptionReport.Actionable(ex) ?? ex);
#else
        public static bool Available => false;

        public static object Run(Dictionary<string, object> args) => PlayerArgs.Error("NOT_SUPPORTED",
            "player_input_actions reads Input System actions and needs the Input System package (com.unity.inputsystem 1.7+), which this build does not include.",
            "Install com.unity.inputsystem (Active Input Handling 'Input System Package (New)' or 'Both') and rebuild, or expose the game's input state through a read-only [MCPPlayerCommand].");
#endif
    }
}
