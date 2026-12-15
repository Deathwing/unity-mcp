// InputSimulator — injects input into the Input System for simulate_input.
//
// Devices: virtual Keyboard / Mouse / Touchscreen / Gamepad added on first
// use and named "UnityMCP<Kind>" (found again by name after a domain reload),
// made current before every event so Keyboard.current & co. point at them,
// and removed when play mode exits.
//
// Events: full device states queued with InputSystem.QueueStateEvent; the
// Input System processes them in its next PLAYER update (Dynamic, or Fixed /
// Manual per InputSettings.updateMode), exactly like hardware input. Timed
// actions are InputSequences — ordered steps, each "N player input updates
// and M ms after the previous step" — advanced from InputSystem.onBeforeUpdate,
// so a step queued there lands in the update about to run: holdFrames:N means
// the key reads pressed for exactly N frames. The tool call awaits the
// sequence with a main-thread Task.Delay poll (never blocks), which also
// watches for stalls (paused / not rendering), cancellation and play-mode
// exit; cancel or failure runs the sequence's cleanup (releases what it held).
//
// Focus: in the editor, keyboard/pointer events are routed to the GAME only
// while the Game view has focus. Simulation keeps them flowing to the game:
// Input System 1.19+ InputManager.StartEditorEventPassthrough (ref-counted,
// the same switch InputEventTrace replay uses; reached by reflection), else a
// temporary InputSettings override (backgroundBehavior IgnoreFocus +
// editorInputBehaviorInPlayMode AllDeviceInputAlwaysGoesToGameView) that is
// restored on release_all / play-mode exit / domain reload. UI Toolkit's own
// runtime event system (no EventSystem in the scene) has a focus gate of its
// own that drops pointer input while the editor is in the background; it is
// lifted for the same span (UitkRuntimeFocus).

#if UNITY_MCP_HAS_INPUTSYSTEM && UNITY_6000_0_OR_NEWER
#define UNITY_MCP_INPUT_SIM
#endif

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using UnityEditor;

using UnityEngine;

using UitkRuntimeFocus = UnityMCP.Runtime.UitkRuntimeFocus;

#if UNITY_MCP_INPUT_SIM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

using ISTouchPhase = UnityEngine.InputSystem.TouchPhase;
#endif

namespace UnityMCP
{
    /// <summary>Always compiled: lets MCPServer's pump keep the editor ticking while input is being simulated (any thread).</summary>
    internal static class InputSimActivity
    {
        private static int s_Active;
        public static bool IsActive => Volatile.Read(ref s_Active) > 0;
        internal static void Set(int count) => Volatile.Write(ref s_Active, count);

        /// <summary>Why a simulated input saw no player update.</summary>
        internal static string StallMessage(bool paused, bool editorActive, bool runInBackground, int stallSeconds)
        {
            if (paused) return "play mode is paused: no frames ran, so the simulated input could not advance";
            var stalled = $"no player input update for {stallSeconds} s — the game is not producing frames";
            return editorActive ? stalled + " (the player loop is stalled)" : stalled + ". " + PlayFreezeModel.Reason(false, runInBackground) + " Then retry.";
        }
    }

    /// <summary>The simulator's virtual devices, as flags.</summary>
    [Flags]
    internal enum SimDevices
    {
        None = 0,
        Keyboard = 1,
        Mouse = 2,
        Touchscreen = 4,
        Gamepad = 8,
        All = Keyboard | Mouse | Touchscreen | Gamepad
    }

    /// <summary>
    /// Pure bookkeeping of what simulate_input holds on its virtual devices
    /// (keys as Key enum ints, mouse button bits, touches, gamepad bits/axes),
    /// plus the devices something else drove (a trace replay writes whole
    /// device states the tracker never sees). Release takes a plan of exactly
    /// what to release and clears it — always compiled so it is unit-tested
    /// without the Input System package.
    /// </summary>
    internal sealed class InputHeldState
    {
        public readonly HashSet<int> Keys = new HashSet<int>();
        public ushort MouseButtons;
        public readonly Dictionary<int, Vector2> Touches = new Dictionary<int, Vector2>();
        public uint PadButtons;
        public Vector2 LeftStick, RightStick;
        public float LeftTrigger, RightTrigger;
        /// <summary>Devices written by something other than this tracker (replay): their state is unknown and must be reset on release.</summary>
        public SimDevices ExternallyDriven;

        public void SetKey(int key, bool down)
        {
            if (down) Keys.Add(key);
            else Keys.Remove(key);
        }

        public void SetMouseButton(int button, bool down)
        {
            if (button < 0 || button >= 16) throw new ArgumentOutOfRangeException(nameof(button), button, "MouseState.buttons has 16 bits.");
            var bit = (ushort)(1 << button);
            MouseButtons = down ? (ushort)(MouseButtons | bit) : (ushort)(MouseButtons & ~bit);
        }

        public bool IsMouseButtonDown(int button) => button >= 0 && button < 16 && (MouseButtons & (1 << button)) != 0;

        /// <summary>Set a GamepadState.buttons bit. Throws for bits ≥ 32 (a shift that would wrap onto the D-pad).</summary>
        public void SetPadButton(int bit, bool down)
        {
            if (bit < 0 || bit >= 32) throw new ArgumentOutOfRangeException(nameof(bit), bit, "GamepadState.buttons has 32 bits; triggers are axes, not bits.");
            var mask = 1u << bit;
            PadButtons = down ? PadButtons | mask : PadButtons & ~mask;
        }

        public bool IsPadButtonDown(int bit) => bit >= 0 && bit < 32 && (PadButtons & (1u << bit)) != 0;

        /// <summary>Press/release a mapped gamepad control: a buttons bit, or a trigger axis at 1 / 0.</summary>
        public void ApplyGamepadControl(InputKeyNames.GamepadControl control, bool down)
        {
            if (control.Kind == InputKeyNames.GamepadControlKind.TriggerAxis) SetTrigger(control.Left, down ? 1f : 0f);
            else SetPadButton(control.Bit, down);
        }

        public void SetTrigger(bool left, float value)
        {
            value = Mathf.Clamp01(value);
            if (left) LeftTrigger = value;
            else RightTrigger = value;
        }

        public void SetStick(bool left, Vector2 value)
        {
            value = Vector2.ClampMagnitude(value, 1f);
            if (left) LeftStick = value;
            else RightStick = value;
        }

        public void TouchDown(int id, Vector2 position) => Touches[id] = position;
        public void TouchUp(int id) => Touches.Remove(id);

        public bool PadNeutral => PadButtons == 0 && LeftStick == Vector2.zero && RightStick == Vector2.zero && LeftTrigger == 0 && RightTrigger == 0;

        public void MarkExternallyDriven(SimDevices devices) => ExternallyDriven |= devices;

        /// <summary>Devices that currently hold something (or were driven externally).</summary>
        public SimDevices Holding
        {
            get
            {
                var d = ExternallyDriven;
                if (Keys.Count > 0) d |= SimDevices.Keyboard;
                if (MouseButtons != 0) d |= SimDevices.Mouse;
                if (Touches.Count > 0) d |= SimDevices.Touchscreen;
                if (!PadNeutral) d |= SimDevices.Gamepad;
                return d;
            }
        }

        internal sealed class ReleasePlan
        {
            /// <summary>Devices that need a neutral state queued.</summary>
            public SimDevices Devices;
            public readonly List<int> Keys = new List<int>();
            public ushort MouseButtons;
            public readonly List<KeyValuePair<int, Vector2>> Touches = new List<KeyValuePair<int, Vector2>>();
            public bool Gamepad;
            /// <summary>Tracked controls released (keys + mouse buttons + touches + gamepad buttons/axes off neutral).</summary>
            public int Count;
        }

        private static int PopCount(uint v)
        {
            var n = 0;
            for (; v != 0; v &= v - 1) n++;
            return n;
        }

        /// <summary>What must be released on <paramref name="which"/> devices; clears that state (and their externally-driven mark).</summary>
        public ReleasePlan TakeReleasePlan(SimDevices which = SimDevices.All)
        {
            var plan = new ReleasePlan();
            var holding = Holding & which;
            plan.Devices = holding;
            if ((which & SimDevices.Keyboard) != 0)
            {
                plan.Keys.AddRange(Keys.OrderBy(k => k));
                plan.Count += Keys.Count;
                Keys.Clear();
            }
            if ((which & SimDevices.Mouse) != 0)
            {
                plan.MouseButtons = MouseButtons;
                plan.Count += PopCount(MouseButtons);
                MouseButtons = 0;
            }
            if ((which & SimDevices.Touchscreen) != 0)
            {
                plan.Touches.AddRange(Touches.OrderBy(kv => kv.Key));
                plan.Count += Touches.Count;
                Touches.Clear();
            }
            if ((which & SimDevices.Gamepad) != 0)
            {
                plan.Gamepad = (holding & SimDevices.Gamepad) != 0;
                plan.Count += PopCount(PadButtons) + (LeftStick != Vector2.zero ? 1 : 0) + (RightStick != Vector2.zero ? 1 : 0)
                              + (LeftTrigger != 0 ? 1 : 0) + (RightTrigger != 0 ? 1 : 0);
                PadButtons = 0;
                LeftStick = RightStick = Vector2.zero;
                LeftTrigger = RightTrigger = 0;
            }
            ExternallyDriven &= ~which;
            return plan;
        }

        public void Clear() => TakeReleasePlan(SimDevices.All);
    }

#if UNITY_MCP_INPUT_SIM
    internal sealed class InputStep
    {
        /// <summary>Player input updates that must complete after the previous step before this one runs.</summary>
        public int AfterUpdates;
        /// <summary>Real milliseconds that must pass after the previous step (both conditions must hold).</summary>
        public double AfterMs;
        /// <summary>Optional extra gate checked every player update (e.g. "replay finished").</summary>
        public Func<bool> Until;
        public string Label;
        public Action Do;
    }

    internal sealed class InputSequence
    {
        public string Id;
        public string Action;
        public readonly List<InputStep> Steps = new List<InputStep>();
        public int Index;
        public long LastStepUpdate;
        public double LastStepMs;
        public readonly Stopwatch Clock = new Stopwatch();
        public long StartUpdate;
        public long EndUpdate = -1;
        public int StartFrame;
        public int EndFrame = -1;
        public int EventsQueued;
        /// <summary>pending | completed | canceled | failed.</summary>
        public string State = "pending";
        public string Error;
        /// <summary>Releases whatever this sequence pressed; runs on cancel/failure.</summary>
        public Action Cleanup;
        public volatile bool CancelRequested;
        public readonly Dictionary<string, object> Extra = new Dictionary<string, object>();
        /// <summary>Device-takeover sequence number when the action started (InputSimulator.TakeoversSince).</summary>
        public int TakeoverSeq;
        public bool Done => State != "pending";

        public InputSequence Then(int afterUpdates, double afterMs, string label, Action action)
        {
            Steps.Add(new InputStep { AfterUpdates = Math.Max(0, afterUpdates), AfterMs = Math.Max(0, afterMs), Label = label, Do = action });
            return this;
        }
    }

    [InitializeOnLoad]
    internal static class InputSimulator
    {
        public const string DevicePrefix = "UnityMCP";
        public const string KeyboardName = DevicePrefix + "Keyboard";
        public const string MouseName = DevicePrefix + "Mouse";
        public const string TouchscreenName = DevicePrefix + "Touchscreen";
        public const string GamepadName = DevicePrefix + "Gamepad";

        public const int MaxConcurrentSequences = 8;
        /// <summary>No player input update for this long while a step is pending = frames are not advancing.</summary>
        public const int StallMs = 5000;

        private static Keyboard s_Keyboard;
        private static Mouse s_Mouse;
        private static Touchscreen s_Touchscreen;
        private static Gamepad s_Gamepad;

        private static readonly InputHeldState s_Held = new InputHeldState();
        /// <summary>Physical devices becoming Keyboard.current / Mouse.current while the virtual ones exist (reported, never acted on: disabling editor devices could outlive a domain reload).</summary>
        private static readonly UnityMCP.Runtime.InputTakeoverLog s_Takeovers = new UnityMCP.Runtime.InputTakeoverLog();
        private static Vector2 s_MousePos;
        private static bool s_MousePosKnown;

        private static readonly List<InputSequence> s_Sequences = new List<InputSequence>();
        private static long s_PlayerUpdates;
        private static long s_LastPlayerUpdateMs;
        private static int s_SeqCounter;
        private static bool s_Hooked;
        private static readonly Stopwatch s_Clock = Stopwatch.StartNew();

        private static string s_Routing = "none";
        private static bool s_PassthroughHeld;
        private static bool s_SettingsOverridden;
        private static InputSettings.BackgroundBehavior s_OrigBackground;
        private static InputSettings.EditorInputBehaviorInPlayMode s_OrigEditorBehavior;

        private static InputEventTrace s_Recording;
        private static DateTime s_RecordingStartedUtc;
        private static InputEventTrace.ReplayController s_Replay;
        private static InputEventTrace s_ReplayTrace;
        /// <summary>Virtual devices the running replay writes to (released when it ends, is canceled or fails).</summary>
        private static SimDevices s_ReplayDevices;

        static InputSimulator()
        {
            EditorApplication.playModeStateChanged += change =>
            {
                if (change == PlayModeStateChange.ExitingPlayMode) Shutdown("play mode exited");
            };
            AssemblyReloadEvents.beforeAssemblyReload += () => Shutdown("domain reload");
        }

        public static long PlayerUpdates => s_PlayerUpdates;
        public static string Routing => s_Routing;
        public static bool IsRecording => s_Recording != null;

        // ─── Devices ───────────────────────────────────────────────────

        private static T GetOrCreate<T>(ref T field, string name) where T : InputDevice
        {
            if (field != null && field.added) return field;
            field = InputSystem.devices.OfType<T>().FirstOrDefault(d => d.name == name);
            if (field == null) field = InputSystem.AddDevice<T>(name);
            if (!field.enabled) InputSystem.EnableDevice(field);
            return field;
        }

        public static Keyboard KeyboardDevice => GetOrCreate(ref s_Keyboard, KeyboardName);
        public static Mouse MouseDevice => GetOrCreate(ref s_Mouse, MouseName);
        public static Touchscreen TouchscreenDevice => GetOrCreate(ref s_Touchscreen, TouchscreenName);
        public static Gamepad GamepadDevice => GetOrCreate(ref s_Gamepad, GamepadName);

        public static bool IsVirtual(InputDevice d) => d != null && d.name != null && d.name.StartsWith(DevicePrefix, StringComparison.Ordinal);

        // ─── Primitive event queueing (main thread) ────────────────────

        private static void Queue<TState>(InputDevice device, TState state, InputSequence seq) where TState : struct, IInputStateTypeInfo
        {
            device.MakeCurrent();
            InputSystem.QueueStateEvent(device, state);
            if (seq != null) seq.EventsQueued++;
        }

        public static void SetKeys(IEnumerable<Key> keys, bool down, InputSequence seq)
        {
            foreach (var k in keys) s_Held.SetKey((int)k, down);
            Queue(KeyboardDevice, new KeyboardState(s_Held.Keys.Select(k => (Key)k).ToArray()), seq);
        }

        public static void QueueText(char c, InputSequence seq)
        {
            var kb = KeyboardDevice;
            kb.MakeCurrent();
            InputSystem.QueueTextEvent(kb, c);
            if (seq != null) seq.EventsQueued++;
        }

        public static void MoveMouse(Vector2 position, InputSequence seq, Vector2 scroll = default)
        {
            var delta = s_MousePosKnown ? position - s_MousePos : Vector2.zero;
            s_MousePos = position;
            s_MousePosKnown = true;
            var st = new MouseState { position = position, delta = delta, scroll = scroll, buttons = s_Held.MouseButtons };
            Queue(MouseDevice, st, seq);
        }

        public static void SetMouseButton(MouseButton button, bool down, InputSequence seq, ushort clickCount = 0)
        {
            var st = new MouseState { position = s_MousePos, buttons = s_Held.MouseButtons, clickCount = clickCount }.WithButton(button, down);
            s_Held.MouseButtons = st.buttons;
            Queue(MouseDevice, st, seq);
        }

        public static Vector2 MousePosition => s_MousePos;
        public static bool MousePositionKnown => s_MousePosKnown;

        public static void Touch(int touchId, ISTouchPhase phase, Vector2 position, InputSequence seq)
        {
            var hadPrev = s_Held.Touches.TryGetValue(touchId, out var prev);
            var st = new TouchState
            {
                touchId = touchId,
                phase = phase,
                position = position,
                delta = hadPrev ? position - prev : Vector2.zero,
                pressure = phase == ISTouchPhase.Ended || phase == ISTouchPhase.Canceled ? 0f : 1f,
                startPosition = phase == ISTouchPhase.Began ? position : default
            };
            if (phase == ISTouchPhase.Ended || phase == ISTouchPhase.Canceled) s_Held.TouchUp(touchId);
            else s_Held.TouchDown(touchId, position);
            Queue(TouchscreenDevice, st, seq);
        }

        private static GamepadState PadState() => new GamepadState
        {
            buttons = s_Held.PadButtons,
            leftStick = s_Held.LeftStick,
            rightStick = s_Held.RightStick,
            leftTrigger = s_Held.LeftTrigger,
            rightTrigger = s_Held.RightTrigger
        };

        /// <summary>
        /// Press/release a gamepad control: a GamepadState.buttons bit, or —
        /// for LeftTrigger/RightTrigger, whose GamepadButton values (32/33) are
        /// not bits — the trigger axis at 1 / 0.
        /// </summary>
        public static void SetGamepadControl(InputKeyNames.GamepadControl control, bool down, InputSequence seq)
        {
            s_Held.ApplyGamepadControl(control, down);
            Queue(GamepadDevice, PadState(), seq);
        }

        public static void SetGamepadStick(bool left, Vector2 value, InputSequence seq)
        {
            s_Held.SetStick(left, value);
            Queue(GamepadDevice, PadState(), seq);
        }

        public static void SetGamepadTrigger(bool left, float value, InputSequence seq)
        {
            s_Held.SetTrigger(left, value);
            Queue(GamepadDevice, PadState(), seq);
        }

        /// <summary>Neutral state on every virtual device that holds something (tracked or as the device reports it); returns the controls released.</summary>
        public static int ReleaseAllState(InputSequence seq) => ReleaseDevices(SimDevices.All, seq);

        /// <summary>
        /// Release everything held on <paramref name="which"/> virtual devices:
        /// what the simulator tracked AND what the device itself reports
        /// pressed (a replay writes device states the tracker never sees).
        /// Queues one neutral state per device that holds anything, cancels
        /// every in-progress touch, and returns the number of controls released.
        /// </summary>
        public static int ReleaseDevices(SimDevices which, InputSequence seq)
        {
            var plan = s_Held.TakeReleasePlan(which);
            var released = plan.Count;

            if ((which & SimDevices.Keyboard) != 0 && s_Keyboard != null && s_Keyboard.added)
            {
                var extra = 0;
                foreach (var k in s_Keyboard.allKeys)
                    if (k != null && k.isPressed && !plan.Keys.Contains((int)k.keyCode)) extra++;
                released += extra;
                if (plan.Keys.Count > 0 || extra > 0 || (plan.Devices & SimDevices.Keyboard) != 0)
                    Queue(s_Keyboard, new KeyboardState(), seq);
            }

            if ((which & SimDevices.Mouse) != 0 && s_Mouse != null && s_Mouse.added)
            {
                var extra = 0;
                foreach (MouseButton b in Enum.GetValues(typeof(MouseButton)))
                {
                    var control = MouseButtonControl(s_Mouse, b);
                    if (control != null && control.isPressed && (plan.MouseButtons & (1 << (int)b)) == 0) extra++;
                }
                released += extra;
                if (plan.MouseButtons != 0 || extra > 0 || (plan.Devices & SimDevices.Mouse) != 0)
                {
                    // Keep the pointer where it is (a replay may have moved it).
                    var pos = s_Mouse.position.ReadValue();
                    if ((plan.Devices & SimDevices.Mouse) == 0 && s_MousePosKnown) pos = s_MousePos;
                    s_MousePos = pos;
                    s_MousePosKnown = true;
                    Queue(s_Mouse, new MouseState { position = pos }, seq);
                }
            }

            if ((which & SimDevices.Touchscreen) != 0 && s_Touchscreen != null && s_Touchscreen.added)
            {
                var toCancel = new Dictionary<int, Vector2>();
                foreach (var kv in plan.Touches) toCancel[kv.Key] = kv.Value;
                foreach (var t in s_Touchscreen.touches)
                {
                    if (t == null || !t.isInProgress) continue;
                    var id = t.touchId.ReadValue();
                    if (toCancel.ContainsKey(id)) continue;
                    toCancel[id] = t.position.ReadValue();
                    released++;
                }
                foreach (var kv in toCancel)
                    Queue(s_Touchscreen, new TouchState { touchId = kv.Key, phase = ISTouchPhase.Canceled, position = kv.Value }, seq);
            }

            if ((which & SimDevices.Gamepad) != 0 && s_Gamepad != null && s_Gamepad.added)
            {
                var deviceHolds = GamepadHolds(s_Gamepad);
                if (deviceHolds && !plan.Gamepad) released++;
                if (plan.Gamepad || deviceHolds)
                    Queue(s_Gamepad, new GamepadState(), seq);
            }
            return released;
        }

        private static UnityEngine.InputSystem.Controls.ButtonControl MouseButtonControl(Mouse m, MouseButton b)
        {
            switch (b)
            {
                case MouseButton.Left: return m.leftButton;
                case MouseButton.Right: return m.rightButton;
                case MouseButton.Middle: return m.middleButton;
                case MouseButton.Forward: return m.forwardButton;
                case MouseButton.Back: return m.backButton;
                default: return null;
            }
        }

        private static bool GamepadHolds(Gamepad g)
        {
            foreach (var c in g.allControls)
                if (c is UnityEngine.InputSystem.Controls.ButtonControl b && !b.synthetic && b.ReadValue() > 0f) return true;
            return g.leftStick.ReadValue() != Vector2.zero || g.rightStick.ReadValue() != Vector2.zero;
        }

        // ─── Focus routing ─────────────────────────────────────────────

        /// <summary>Make keyboard/pointer events reach the game regardless of Game view focus (idempotent).</summary>
        public static void EnsureRouting()
        {
            UitkRuntimeFocus.Lift();
            if (s_PassthroughHeld || s_SettingsOverridden) return;
            var mgr = typeof(InputSystem).Assembly.GetType("UnityEngine.InputSystem.InputManager");
            var start = mgr?.GetMethod("StartEditorEventPassthrough", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            var stop = mgr?.GetMethod("StopEditorEventPassthrough", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (start != null && stop != null)
            {
                try
                {
                    start.Invoke(null, null);
                    s_PassthroughHeld = true;
                    s_Routing = "editorEventPassthrough";
                    return;
                }
                catch { /* fall through to the settings override */ }
            }

            var settings = InputSystem.settings;
            s_OrigBackground = settings.backgroundBehavior;
            s_OrigEditorBehavior = settings.editorInputBehaviorInPlayMode;
            s_SettingsOverridden = true;
            settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
            s_Routing = "settingsOverride";
        }

        public static void ReleaseRouting()
        {
            if (s_PassthroughHeld)
            {
                s_PassthroughHeld = false;
                try
                {
                    var mgr = typeof(InputSystem).Assembly.GetType("UnityEngine.InputSystem.InputManager");
                    mgr?.GetMethod("StopEditorEventPassthrough", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null)?.Invoke(null, null);
                }
                catch { }
            }
            if (s_SettingsOverridden)
            {
                s_SettingsOverridden = false;
                try
                {
                    var settings = InputSystem.settings;
                    if (settings != null)
                    {
                        settings.backgroundBehavior = s_OrigBackground;
                        settings.editorInputBehaviorInPlayMode = s_OrigEditorBehavior;
                    }
                }
                catch { }
            }
            UitkRuntimeFocus.Restore();
            s_Routing = "none";
        }

        // ─── Update hook & sequence engine ─────────────────────────────

        private static void EnsureHooked()
        {
            if (s_Hooked) return;
            InputSystem.onBeforeUpdate += OnBeforeUpdate;
            InputSystem.onAfterUpdate += OnAfterUpdate;
            s_Takeovers.ResetBaseline();
            s_Hooked = true;
        }

        private static void Unhook()
        {
            if (!s_Hooked) return;
            InputSystem.onBeforeUpdate -= OnBeforeUpdate;
            InputSystem.onAfterUpdate -= OnAfterUpdate;
            s_Hooked = false;
        }

        private static void OnAfterUpdate()
        {
            try
            {
                var ms = s_Clock.ElapsedMilliseconds;
                if (s_Keyboard != null && s_Keyboard.added && Keyboard.current != null)
                    s_Takeovers.Observe("keyboard", Keyboard.current.name, IsVirtual(Keyboard.current), s_Held.Keys.Count > 0, Time.frameCount, ms);
                if (s_Mouse != null && s_Mouse.added && Mouse.current != null)
                    s_Takeovers.Observe("mouse", Mouse.current.name, IsVirtual(Mouse.current), s_Held.MouseButtons != 0, Time.frameCount, ms);
            }
            catch { }
        }

        public static int TakeoverSeq => s_Takeovers.Seq;

        /// <summary>Takeovers after <paramref name="seq"/> (only those during held input when <paramref name="heldOnly"/>).</summary>
        public static List<object> TakeoversSince(int seq, bool heldOnly) =>
            s_Takeovers.Since(seq).Where(t => !heldOnly || t.WhileHeld).Select(t => (object)t.Json()).ToList();

        public static Dictionary<string, object> DescribeOwnership() => new Dictionary<string, object>
        {
            { "keyboard", Keyboard.current?.name },
            { "mouse", Mouse.current?.name },
            { "virtualKeyboardCurrent", Keyboard.current != null && IsVirtual(Keyboard.current) },
            { "virtualMouseCurrent", Mouse.current != null && IsVirtual(Mouse.current) }
        };

        /// <summary>True for the update type in which the game's input is processed.</summary>
        private static bool IsPlayerUpdate(InputUpdateType t)
        {
            switch (InputSystem.settings.updateMode)
            {
                case InputSettings.UpdateMode.ProcessEventsInFixedUpdate: return t == InputUpdateType.Fixed;
                case InputSettings.UpdateMode.ProcessEventsManually: return t == InputUpdateType.Manual;
                default: return t == InputUpdateType.Dynamic;
            }
        }

        // Runs right BEFORE each input update. Events queued here are fed into
        // that very update (the Input System's documented contract); events
        // queued from onAfterUpdate are NOT reliably delivered to the next
        // player update in the editor, so the engine never queues there.
        // s_PlayerUpdates numbers the player update about to run.
        private static void OnBeforeUpdate()
        {
            if (!IsPlayerUpdate(InputState.currentUpdateType)) return;
            s_PlayerUpdates++;
            s_LastPlayerUpdateMs = s_Clock.ElapsedMilliseconds;
            AdvanceAll();
        }

        private static void AdvanceAll()
        {
            if (s_Sequences.Count == 0) return;
            foreach (var seq in s_Sequences.ToList()) Advance(seq, inBeforeUpdate: true);
            s_Sequences.RemoveAll(s => s.Done);
            InputSimActivity.Set(s_Sequences.Count);
        }

        /// <summary>
        /// Run every step of <paramref name="seq"/> that is due. Steps run from
        /// onBeforeUpdate land in update #s_PlayerUpdates; steps run anywhere
        /// else (the tool handler) land in the NEXT player update.
        /// </summary>
        private static void Advance(InputSequence seq, bool inBeforeUpdate)
        {
            var landsIn = inBeforeUpdate ? s_PlayerUpdates : s_PlayerUpdates + 1;
            while (!seq.Done)
            {
                if (seq.CancelRequested)
                {
                    Finish(seq, "canceled", "canceled by request");
                    return;
                }
                if (seq.Index >= seq.Steps.Count)
                {
                    Finish(seq, "completed", null);
                    return;
                }
                var step = seq.Steps[seq.Index];
                var updatesSince = landsIn - seq.LastStepUpdate;
                var msSince = seq.Clock.Elapsed.TotalMilliseconds - seq.LastStepMs;
                if (updatesSince < step.AfterUpdates || msSince < step.AfterMs) return;
                if (step.Until != null)
                {
                    bool ready;
                    try { ready = step.Until(); }
                    catch { ready = true; }
                    if (!ready) return;
                }
                try
                {
                    step.Do?.Invoke();
                }
                catch (Exception ex)
                {
                    Finish(seq, "failed", $"step '{step.Label}' threw {ex.GetType().Name}: {ex.Message}");
                    return;
                }
                seq.Index++;
                seq.LastStepUpdate = landsIn;
                seq.LastStepMs = seq.Clock.Elapsed.TotalMilliseconds;
            }
        }

        private static void Finish(InputSequence seq, string state, string error)
        {
            if (seq.Done) return;
            if (state != "completed" && seq.Cleanup != null)
            {
                try { seq.Cleanup(); } catch { }
            }
            seq.State = state;
            seq.Error = error;
            seq.EndUpdate = s_PlayerUpdates;
            seq.EndFrame = Time.frameCount;
            seq.Clock.Stop();
        }

        /// <summary>Start a sequence: steps due now run immediately (main thread); the rest advance with player updates.</summary>
        public static bool TryStart(InputSequence seq, out Dictionary<string, object> error)
        {
            error = null;
            s_Sequences.RemoveAll(s => s.Done);
            if (s_Sequences.Count >= MaxConcurrentSequences)
            {
                error = ToolError.Make("TOO_MANY_INPUT_SEQUENCES",
                    $"{s_Sequences.Count} simulated input actions are already running (max {MaxConcurrentSequences}).",
                    "Wait for them to finish, cancel them (unity_cancel), or simulate_input release_all.", true,
                    new Dictionary<string, object> { { "running", s_Sequences.Select(s => (object)s.Action).ToList() } });
                return false;
            }
            EnsureRouting();
            EnsureHooked();
            seq.Id = $"input-{Interlocked.Increment(ref s_SeqCounter)}";
            seq.StartUpdate = s_PlayerUpdates;
            seq.LastStepUpdate = s_PlayerUpdates + 1;
            seq.StartFrame = Time.frameCount;
            seq.TakeoverSeq = s_Takeovers.Seq;
            seq.Clock.Start();
            s_LastPlayerUpdateMs = s_Clock.ElapsedMilliseconds;
            s_Sequences.Add(seq);
            Advance(seq, inBeforeUpdate: false);
            s_Sequences.RemoveAll(s => s.Done);
            InputSimActivity.Set(s_Sequences.Count);
            return true;
        }

        /// <summary>
        /// Await a started sequence without blocking the main thread; watches
        /// cancellation, play-mode exit and stalls. Never throws.
        /// </summary>
        public static async Task<InputSequence> AwaitAsync(InputSequence seq, CancellationToken ct)
        {
            using (ct.Register(() => seq.CancelRequested = true))
            {
                var lastSeen = s_PlayerUpdates;
                var lastProgress = s_Clock.ElapsedMilliseconds;
                var polls = 0;
                while (!seq.Done)
                {
                    await Task.Delay(10);
                    if (seq.Done) break;
                    var now = s_Clock.ElapsedMilliseconds;
                    if (!EditorApplication.isPlaying)
                    {
                        Finish(seq, "failed", "play mode ended while the input was being simulated");
                        break;
                    }
                    if (s_PlayerUpdates != lastSeen)
                    {
                        lastSeen = s_PlayerUpdates;
                        lastProgress = now;
                    }
                    else if (seq.CancelRequested && now - lastProgress > 200)
                    {
                        Finish(seq, "canceled", "canceled by request");
                        break;
                    }
                    else if (now - lastProgress > StallMs)
                    {
                        Finish(seq, "failed", InputSimActivity.StallMessage(EditorApplication.isPaused, UnityEditorInternal.InternalEditorUtility.isApplicationActive, Application.runInBackground, StallMs / 1000));
                        break;
                    }
                    if (++polls % 20 == 0)
                        McpProgress.Report("simulate_input", $"{seq.Action}: step {seq.Index}/{seq.Steps.Count}", seq.Index, seq.Steps.Count);
                }
            }
            s_Sequences.RemoveAll(s => s.Done);
            InputSimActivity.Set(s_Sequences.Count);
            return seq;
        }

        public static List<InputSequence> Running => s_Sequences.Where(s => !s.Done).ToList();

        public static void CancelAll()
        {
            foreach (var s in s_Sequences.ToList())
            {
                s.CancelRequested = true;
                Finish(s, "canceled", "canceled by release_all");
            }
            s_Sequences.Clear();
            InputSimActivity.Set(0);
        }

        // ─── Recording / replay ────────────────────────────────────────

        public static void StartRecording(InputDevice onlyDevice)
        {
            StopRecordingInternal();
            s_Recording = onlyDevice != null ? new InputEventTrace(onlyDevice, growBuffer: true) : new InputEventTrace(growBuffer: true);
            s_RecordingStartedUtc = DateTime.UtcNow;
            s_Recording.Enable();
        }

        /// <summary>Stops the recording and writes it to <paramref name="path"/> (Input System .inputtrace format).</summary>
        public static Dictionary<string, object> StopRecording(string path)
        {
            if (s_Recording == null) return null;
            var trace = s_Recording;
            s_Recording = null;
            trace.Disable();
            try
            {
                var dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                trace.WriteTo(path);
                return DescribeTrace(trace, path, (DateTime.UtcNow - s_RecordingStartedUtc).TotalSeconds);
            }
            finally
            {
                trace.Dispose();
            }
        }

        private static void StopRecordingInternal()
        {
            if (s_Recording == null) return;
            try { s_Recording.Disable(); s_Recording.Dispose(); } catch { }
            s_Recording = null;
        }

        public static Dictionary<string, object> DescribeTrace(InputEventTrace trace, string path, double? wallSeconds)
        {
            double first = double.NaN, last = double.NaN;
            var byType = new Dictionary<string, long>();
            var byDevice = new Dictionary<int, long>();
            foreach (var e in trace)
            {
                if (double.IsNaN(first)) first = e.time;
                last = e.time;
                var t = e.type.ToString();
                byType[t] = byType.TryGetValue(t, out var c) ? c + 1 : 1;
                byDevice[e.deviceId] = byDevice.TryGetValue(e.deviceId, out var dc) ? dc + 1 : 1;
            }
            var devices = new List<object>();
            foreach (var info in trace.deviceInfos)
            {
                devices.Add(new Dictionary<string, object>
                {
                    { "deviceId", (long)info.deviceId },
                    { "layout", info.layout },
                    { "events", byDevice.TryGetValue(info.deviceId, out var n) ? n : 0L }
                });
            }
            var d = new Dictionary<string, object>
            {
                { "path", path },
                { "eventCount", trace.eventCount },
                { "sizeBytes", trace.totalEventSizeInBytes },
                { "eventTypes", byType.ToDictionary(kv => kv.Key, kv => (object)kv.Value) },
                { "devices", devices },
                { "durationSeconds", double.IsNaN(first) ? 0.0 : Math.Round(last - first, 3) },
                { "format", "Input System InputEventTrace (.inputtrace, binary) — replay with simulate_input replay {path}" }
            };
            if (wallSeconds.HasValue) d["recordedForSeconds"] = Math.Round(wallSeconds.Value, 2);
            return d;
        }

        /// <summary>
        /// Replay a trace file onto the virtual devices (recorded keyboards →
        /// UnityMCPKeyboard, mice → UnityMCPMouse, …; other layouts replay to
        /// new device instances) with the recorded timing. The returned
        /// sequence completes when the replay finishes.
        /// </summary>
        public static InputSequence StartReplay(string path, bool frameByFrame, out Dictionary<string, object> error)
        {
            error = null;
            // A replay still running is superseded: stop it and release what it held.
            if (s_Replay != null) StopReplay(release: true, seq: null);
            InputEventTrace trace;
            try { trace = InputEventTrace.LoadFrom(path); }
            catch (Exception ex)
            {
                error = ToolError.Make(ToolErrorCodes.InvalidArgs, $"Could not load input trace '{path}': {ex.Message}",
                    "Pass a .inputtrace file written by simulate_input record_stop (or InputEventTrace.WriteTo).", false);
                return null;
            }

            EnsureRouting();
            EnsureHooked();
            var controller = trace.Replay();
            var mapped = new List<object>();
            var unmapped = false;
            var devices = SimDevices.None;
            foreach (var info in trace.deviceInfos)
            {
                InputDevice target = null;
                var flag = SimDevices.None;
                if (Based(info.layout, "Keyboard")) { target = KeyboardDevice; flag = SimDevices.Keyboard; }
                else if (Based(info.layout, "Touchscreen")) { target = TouchscreenDevice; flag = SimDevices.Touchscreen; }
                else if (Based(info.layout, "Mouse")) { target = MouseDevice; flag = SimDevices.Mouse; }
                else if (Based(info.layout, "Gamepad")) { target = GamepadDevice; flag = SimDevices.Gamepad; }
                if (target != null)
                {
                    controller.WithDeviceMappedFromTo(info.deviceId, target.deviceId);
                    devices |= flag;
                    mapped.Add(new Dictionary<string, object> { { "recorded", $"{info.layout}#{info.deviceId}" }, { "replayedOn", target.name } });
                }
                else unmapped = true;
            }
            if (unmapped) controller.WithAllDevicesMappedToNewInstances();

            var seq = new InputSequence { Action = "replay" };
            seq.Extra["trace"] = DescribeTrace(trace, path, null);
            seq.Extra["deviceMapping"] = mapped;
            var finished = false;
            controller.OnFinished(() => finished = true);
            s_Replay = controller;
            s_ReplayTrace = trace;
            s_ReplayDevices = devices;
            // The replay writes whole device states the tracker never sees: whatever
            // it leaves pressed is released when it ends, is canceled or fails.
            s_Held.MarkExternallyDriven(devices);
            seq.Cleanup = () =>
            {
                if (s_Replay == controller) StopReplay(release: true, seq: null);
                else if (s_Replay == null) ReleaseDevices(devices, null);
            };
            seq.EventsQueued = (int)Math.Min(int.MaxValue, trace.eventCount);
            // Starting the controller is the first step (so it begins inside
            // TryStart); the second completes once it reports finished, one
            // player update later at the earliest; the third - one update after
            // the replay's last events were processed - releases anything the
            // trace left held (a recording may end mid-press).
            seq.Then(0, 0, "start replay", () =>
            {
                if (frameByFrame) controller.PlayAllFramesOneByOne();
                else controller.PlayAllEventsAccordingToTimestamps();
            });
            seq.Steps.Add(new InputStep
            {
                AfterUpdates = 1,
                Label = "replay finished",
                Until = () => finished || s_Replay != controller,
                Do = () => { if (s_Replay == controller) StopReplay(release: false, seq: null); }
            });
            seq.Then(1, 0, "release replay input", () =>
            {
                // Superseded by a newer replay: that one owns the devices now.
                if (s_Replay != null) return;
                seq.Extra["releasedAfterReplay"] = (long)ReleaseDevices(devices, seq);
            });
            return seq;
        }

        /// <summary>Stop the running replay (if any); the devices it drove stay marked and are released by release_all.</summary>
        public static void StopReplay() => StopReplay(release: false, seq: null);

        /// <summary>Stop the running replay; with <paramref name="release"/>, also release everything held on the devices it drove.</summary>
        public static int StopReplay(bool release, InputSequence seq)
        {
            var devices = s_ReplayDevices;
            if (s_Replay != null)
            {
                try { s_Replay.Dispose(); } catch { }
                s_Replay = null;
            }
            if (s_ReplayTrace != null)
            {
                try { s_ReplayTrace.Dispose(); } catch { }
                s_ReplayTrace = null;
            }
            s_ReplayDevices = SimDevices.None;
            if (!release || devices == SimDevices.None) return 0;
            try { return ReleaseDevices(devices, seq); }
            catch { return 0; }
        }

        private static bool Based(string layout, string baseLayout)
        {
            if (string.IsNullOrEmpty(layout)) return false;
            if (string.Equals(layout, baseLayout, StringComparison.OrdinalIgnoreCase)) return true;
            try { return InputSystem.IsFirstLayoutBasedOnSecond(layout, baseLayout); } catch { return false; }
        }

        // ─── Lifecycle & reporting ─────────────────────────────────────

        /// <summary>Release everything, drop the virtual devices and the focus override.</summary>
        public static void Shutdown(string reason)
        {
            try
            {
                foreach (var s in s_Sequences.ToList()) Finish(s, "failed", "interrupted: " + reason);
                s_Sequences.Clear();
                InputSimActivity.Set(0);
                StopReplay();
                StopRecordingInternal();
                s_Held.Clear();
                s_ReplayDevices = SimDevices.None;
                s_MousePosKnown = false;
                RemoveVirtualDevices();
                ReleaseRouting();
                Unhook();
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning($"[UnityMCP] simulate_input cleanup ({reason}) failed: {ex.Message}");
            }
        }

        public static int RemoveVirtualDevices()
        {
            var removed = 0;
            foreach (var d in InputSystem.devices.ToList())
            {
                if (!IsVirtual(d)) continue;
                try { InputSystem.RemoveDevice(d); removed++; } catch { }
            }
            s_Keyboard = null;
            s_Mouse = null;
            s_Touchscreen = null;
            s_Gamepad = null;
            return removed;
        }

        public static Dictionary<string, object> DescribeHeld()
        {
            var d = new Dictionary<string, object>
            {
                { "keys", s_Held.Keys.OrderBy(k => k).Select(k => (object)((Key)k).ToString()).ToList() }
            };
            var buttons = new List<object>();
            foreach (MouseButton b in Enum.GetValues(typeof(MouseButton)))
                if (s_Held.IsMouseButtonDown((int)b)) buttons.Add(b.ToString());
            d["mouseButtons"] = buttons;
            if (s_MousePosKnown) d["mousePosition"] = ScreenCoords.Xy(s_MousePos);
            d["touches"] = s_Held.Touches.Keys.OrderBy(k => k).Select(k => (object)(long)k).ToList();
            var pad = new Dictionary<string, object>();
            var padButtons = InputKeyNames.GamepadButtonBits.Where(kv => s_Held.IsPadButtonDown(kv.Value)).OrderBy(kv => kv.Value).Select(kv => (object)kv.Key).ToList();
            if (padButtons.Count > 0) pad["buttons"] = padButtons;
            if (s_Held.LeftStick != Vector2.zero) pad["leftStick"] = ScreenCoords.Xy(s_Held.LeftStick);
            if (s_Held.RightStick != Vector2.zero) pad["rightStick"] = ScreenCoords.Xy(s_Held.RightStick);
            if (s_Held.LeftTrigger != 0) pad["leftTrigger"] = (double)s_Held.LeftTrigger;
            if (s_Held.RightTrigger != 0) pad["rightTrigger"] = (double)s_Held.RightTrigger;
            if (pad.Count > 0) d["gamepad"] = pad;
            if (s_Held.ExternallyDriven != SimDevices.None)
                d["replayDriven"] = s_Held.ExternallyDriven.ToString();
            return d;
        }

        public static Dictionary<string, object> DescribeDevice(InputDevice d)
        {
            var current = (d is Keyboard && Keyboard.current == d) || (d is Mouse && Mouse.current == d) ||
                          (d is Touchscreen && Touchscreen.current == d) || (d is Gamepad && Gamepad.current == d);
            return new Dictionary<string, object>
            {
                { "name", d.name },
                { "layout", d.layout },
                { "deviceId", (long)d.deviceId },
                { "path", d.path },
                { "virtual", IsVirtual(d) },
                { "native", d.native },
                { "enabled", d.enabled },
                { "current", current },
                { "canRunInBackground", d.canRunInBackground }
            };
        }

        public static Dictionary<string, object> DescribeSettings()
        {
            var s = InputSystem.settings;
            if (s == null) return null;
            return new Dictionary<string, object>
            {
                { "updateMode", s.updateMode.ToString() },
                { "backgroundBehavior", (s_SettingsOverridden ? s_OrigBackground : s.backgroundBehavior).ToString() },
                { "editorInputBehaviorInPlayMode", (s_SettingsOverridden ? s_OrigEditorBehavior : s.editorInputBehaviorInPlayMode).ToString() }
            };
        }
    }
#endif
}

#endif
