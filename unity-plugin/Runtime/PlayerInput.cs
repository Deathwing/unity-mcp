// PlayerInput — player_input: keyboard and mouse input injected into the Input
// System of a running development player through temporary virtual devices
// (UnityMCPKeyboard / UnityMCPMouse, the names the Editor's simulate_input
// uses). Game code reading Keyboard.current / Mouse.current, InputActions or
// PlayerInput sees them like hardware.
//
// Background players: an unfocused or hidden window normally gets its devices
// reset/disabled by the Input System (InputSettings.backgroundBehavior). While
// a session is active the setting is switched to IgnoreFocus, the virtual
// devices are enabled explicitly and UI Toolkit's DefaultEventSystem focus gate
// is lifted (UitkRuntimeFocus); the originals are restored and the devices
// removed on release_all, after releaseAfterMs without a player_input call
// (held keys/buttons are released one frame earlier), and when the bridge
// stops (application quit). The gate is restored only once UI Toolkit drained
// the events it queued, so nothing replays when the window regains focus.
//
// Ownership: a virtual device is current only from the moment it queues an
// event; any later event from another device makes THAT one current again
// (IgnoreFocus keeps physical devices live in a background window too). Every
// input update is watched (InputSystem.onAfterUpdate): another device becoming
// current while virtual input is held fails the action with INPUT_INTERRUPTED.
// When that happens between calls (after key_down / mouse_down), the hold stays
// broken until it is released: a call that presses or moves would make the
// virtual device current again with the input still down — a replayed press —
// so those calls are refused until key_up / mouse_up / release_all. exclusive:
// true disables the physical keyboard / pointer devices for the session (and
// re-enables exactly those afterwards). A disabled device keeps its state, and
// a pointer's position survives the reset a disable does (dontReset): still
// actuated, it would keep winning a Value action's conflict resolution, so a
// physical pointer is hard-reset before it is disabled and the virtual pointer
// speaks again from its default (HandOver); those resets would end a virtual
// press, so exclusive does not start while a virtual button is held
// (INPUT_HELD). Re-enabled devices start from that default until their next
// real event.
//
// Device lifetime: the virtual keyboard and mouse join a session together when
// it starts, before anything is pressed — never while virtual input is held or a
// call runs. Adding a device makes every enabled action map that can use it
// re-resolve its bindings, and an action in progress keeps its phase but not its
// pressed state (InputActionState), so a device joining mid-hold broke the game's
// view of that hold. AddDevice also makes the new device current, and
// RemoveDevice another one of its type: .current goes back to the devices the
// game had both times, so a keyboard-only session leaves Mouse.current /
// Pointer.current alone. Input a device held when game code removed it went with
// it (removedWhileHeld); a call that needs that device again is refused while
// input is held on the other one (INPUT_HELD) or a call runs (INPUT_BUSY), calls
// on the other device run, and one that only releases on the removed device
// answers at once with nothing queued (GoneWithDevice). The devices leave only
// after everything is released, and release_all holds both devices until it
// answers. A PlayerInput that switches control schemes on its own pairs both
// virtual devices on the first virtual input (they are unpaired, ahead of the
// devices it had); physical input then switches it back — exclusive prevents that.
//
// One call at a time per device (InputCallGate): a call that would change the
// keyboard or the mouse while another call still holds or sequences input there
// is refused with INPUT_BUSY; release_all interrupts. A timed hold reads its
// device back every frame and reports INPUT_OVERRIDDEN when something else
// changed what it holds (HeldInputWatch) or game code removed the device itself
// (deviceRemoved), or when the game's actions re-resolved their bindings while it
// held (any action state's: possibly actions not bound to that input). A hold is
// measured over the frames its device held the input, as a game journal counts
// them: the frame a stop lands in counts while the device still held it there
// (a release queued then, a re-resolve, a takeover).
//
// Held-key replacement (keys_set): the virtual keyboard's whole held set is
// replaced in ONE state event — keys no longer wanted are released and new ones
// pressed in the same input update — so a direction swap is a single call, and
// no frame sees both keys or neither. steps make a bounded sequence of such
// sets, each acknowledged (frame, readback) before the next one is queued.
//
// Outcome: events are queued (processed by the next input update); the command
// waits a frame and reads the device back. "observed" = the Input System
// reports the expected state (key pressed / released, pointer at x/y, scroll);
// "queued" = it did not (FixedUpdate / Manual update mode, disabled device…);
// "interrupted" = a physical device took over during a hold. That is device
// readback, not a UI or game reaction: whether the GAME or its UI reacted is up
// to its code and UI route (uiRoute): player_logs, player_ui_query and
// player_capture show that.
//
// UI route: with an active uGUI EventSystem, uGUI and UI Toolkit follow its
// input module, and StandaloneInputModule reads the legacy UnityEngine.Input
// (the real OS cursor), so injected pointer / wheel input never reaches the UI
// there. Pointer results carry uiInputRoute (with that warning) and the UI
// Toolkit element under the virtual pointer; diagnose:true adds per-edge device
// and legacy-cursor samples and the UI pointer events panels dispatched. A press
// (mouse_click / mouse_down / a drag's start / scroll) outside the game image is
// refused with POINT_OUTSIDE_IMAGE unless allowOutside:true.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

using UnityEngine;

#if UNITY_MCP_HAS_INPUTSYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.LowLevel;
#endif

using Debug = UnityEngine.Debug;

namespace UnityMCP.Runtime
{
    internal static class PlayerInput
    {
        public const int DefaultReleaseAfterMs = 30000;

        public const string Description =
            "key_press requireIdle:true refuses running input sequences, held or active virtual controls, exclusive isolation or unknown input state before changing anything. Check idleAtStart:true, ok:true, outcome observed and both pressed and released checks. " +
            "Gamepad: action gamepad with button (DpadDown, South, etc.), mode press|down|up, holdFrames/holdMs, or stick left|right with x/y (-1..1), or trigger left|right with value (0..1). Analog inputs stay set unless timed or released with mode up. Keyboard and gamepad actions report inputDevice, focusedBefore, focusedAfterFrame and focusedAfter. For a gamepad button press or key_press bound to Submit, observeSubmit:true adds buttonAction (initially focused UI Toolkit Button target, invocations through settleFrames, targetDetached, clickableChanged and completion unverified). An observed zero is a count; null with a reason means the target was unavailable (for example uGUI or no focus). The observation does not send any extra input. Keyboard / mouse input through the Input System (com.unity.inputsystem) on temporary virtual devices, also for an unfocused or hidden window (InputSettings.backgroundBehavior is IgnoreFocus and UI Toolkit's focus gate is lifted while a session is active; Run In Background must be on for the player to tick at all). action: status (default) | key_down | key_up | key_press | keys_set | mouse_move | mouse_click | mouse_down | mouse_up | mouse_drag | scroll | release_all. Params: key / keys (Input System Key names, case-insensitive, or aliases: ctrl, shift, alt, cmd, enter, esc, up/down/left/right, del, pgup, '1', '/' …), holdFrames / holdMs (key_press and mouse_click, measured from the press: both are minimums that must elapse, so holdMs alone = holdFrames 1 and holdMs, about max(1 frame, holdMs); frames max 3600, ms max 60000; key_press default 2 frames, mouse_click 1; the total hold must fit the call's timeoutMs), keys_set: keys = the COMPLETE set of keys held afterwards ([] releases every key), replaced in ONE keyboard state event — keys not listed are released and new ones pressed in the same input update, so a direction swap is one call and no frame sees both or neither; the set stays held like key_down — or steps = 1–32 {keys | key, holdFrames, holdMs} applied in order, each one state event held at least its holdFrames (default 1) / holdMs from its event before the next, the last set staying held (a takeover stops at that step: nothing later is queued); after a hold broken by a takeover a keys_set that holds any key is refused like key_down, keys:[] still releases like key_up, x / y + space (screen = pixels bottom-left [default], image = pixels top-left as in player_capture, viewport = 0–1; mouse_* and scroll, default the last virtual pointer position, else screen center), allowOutside (mouse_click / mouse_down / mouse_drag's start / scroll at a point outside the game image fail with POINT_OUTSIDE_IMAGE unless true; mouse_move, mouse_up and a drag's end outside only warn), button (left|right|middle|forward|back), clickCount (1|2), toX / toY + durationMs (default 300) + steps (default 10, max 600) for mouse_drag (press, move, release — released also when interrupted), deltaX / deltaY (scroll, raw Mouse.scroll units: +y = wheel up, a Windows wheel notch is 120), diagnose (mouse_move / mouse_click / mouse_down / mouse_up / scroll: per button edge the current Mouse / Pointer devices, other mice, the legacy OS cursor and what it is over, plus the UI Toolkit pointer events panels dispatched during the action, each attributed to the injected point or another source; default false), settleFrames (frames after the last event, default 1), exclusive (true: disable the physical keyboard / mouse / pen / touch devices for the session, also ones plugged in or reconnected meanwhile — devices the game created by script, such as on-screen controls or a VirtualMouseInput cursor, stay enabled (isolation.skippedSoftware) — and keep both virtual devices current; a physical pointer is hard-reset before it is disabled (InputSystem.ResetDevice, position included: a disabled device keeps its state, and a stale position would keep winning pointer-position Value actions such as <Pointer>/position; actions it drove are cancelled; a touchscreen's active touches end Canceled first) and the virtual pointer's position is sent again from its default, so pointer actions read the virtual pointer from the next input update (check player_input_actions activeControl; until then, for the rest of the frame exclusive starts in, pointer positions read (0,0): pass-through pointer actions such as UI/Point carry (0,0), and Value ones such as a <Pointer>/position Point have no driving control); it does not start while a virtual mouse button is held — INPUT_HELD, nothing changed: the resets would end that press (mouse_up first); a key or status call parks the virtual pointer at its x/y, or at screen center when it has no position yet, while mouse actions and scroll start from their own point (a status call that parks or hands over the pointer answers after the next input update, so devices[] reads it where held.mousePosition says); re-enabled on release_all, idle release or quit, starting from their default state until their next real input; false ends it), releaseAfterMs (1000–600000: the session's idle safety release — releases held input, removes the devices, ends exclusive and restores backgroundBehavior after this long without a player_input call; default 30000, reset when the session ends; NOT a hold timer: use holdMs), removeDevices (release_all, default true). The virtual keyboard and mouse are added together when a session starts, before anything is pressed: adding a device makes the game's enabled action maps re-resolve their bindings, which would leave an action in progress reading released; they stay off .current until they send input, so a keyboard-only session leaves Mouse.current / Pointer.current where they were, also once it ends; a PlayerInput component that switches control schemes on its own pairs both on the first virtual input (its pointer actions then read the virtual pointer, and the next physical input switches it back, after which held virtual keys no longer reach its actions — exclusive:true prevents that; player_input_actions restrictedToDevices shows the pairing); input a virtual device held when game code removed it goes with it (removedWhileHeld, reported once), and a call that needs that device again fails while input is held on the other one (INPUT_HELD: release it first) or another call runs (INPUT_BUSY), changing nothing — calls on the other device run, and one that only releases on the removed device (key_up, keys_set {keys:[]}, mouse_up) answers ok with nothing queued and a note: its input went with the device. A parameter the action does not use, or a value outside its range, fails with INVALID_ARGS. One call at a time per device: a call that would press, release or move on the keyboard (or the mouse) while another player_input call still holds or sequences input there fails with INPUT_BUSY {running: action, phase (holding | settling | releasing | running), startFrame, runningMs, expectedRemainingMs, progress}, retryable, and changes nothing (as does one starting or ending exclusive, or parking the pointer, while any call runs, and any device call while release_all itself runs its frame — send it after release_all's reply) — status, and calls on the other device (a key hold while the mouse clicks), run alongside; release_all interrupts (it releases both devices and ends exclusive), and the running call reports INPUT_RELEASED, naming what released it (release_all, the idle release, a bridge stop), with the press / step it reached marked sessionReleased (interruptedAt, heldFrames, heldMs) — none when only its settle frames were left. Result: ok, outcome observed|queued|interrupted|overridden|released — device readback, not a UI or game reaction — (INPUT_OVERRIDDEN: a timed hold — key_press, keys_set steps, mouse_click, mouse_drag — reads its device back every frame; something else changed what it holds (game code writing or resetting the virtual device; overridden.cause deviceRemoved when game code removed the device itself: the input went with it, readback [], nothing left to release), or the game's input actions re-resolved their bindings while it held (overridden.cause bindingsReResolved — another device added or removed, bindings changed, a PlayerInput switching control schemes, possibly in actions not bound to this input, since player_input reads no game action: an action in progress may have lost the input, released with no release edge after a device change or cancelled after a bindings change, though the device still reads it; player_input_actions shows which; keys_set's kept keys press anew only after keys_set {keys:[]}): the call stops there, queues nothing later and reports overridden {device, frame, expected, readback}; the session then holds only what it queued and the device still reads — key_press, mouse_click and mouse_drag release what they pressed, keys_set keeps held the keys of its step that the device still reads, as after key_down (held and after show them); INPUT_INTERRUPTED: another keyboard / mouse device — physical, or one the game created — became Keyboard.current / Mouse.current while virtual input was held. During the call the action stops there and releases what it pressed. Between calls, after key_down / mouse_down, the hold stays broken: every call that presses or moves fails with INPUT_INTERRUPTED and queues nothing, since it would replay the held input, until key_up / mouse_up / release_all releases it — those still release, and report the interruption), interrupted (broken holds not released yet), checks (what the Input System read back; mouse moves include the delta), presses (heldMs / heldFrames per press: the frames its device held it, as a per-frame game journal counts them; a press stopped by a takeover, an override or a release: interrupted, overridden or sessionReleased true, interruptedAt = the frame it stopped, heldFrames / heldMs until the last frame its device held it — that frame included when the device still held it there: a takeover, a re-resolve, a release queued in it), keys_set: before / after (held sets) and steps [{step, keys, released, pressed, kept, frame + realtime (event queued), ackFrame + ackRealtime (read back the frame after), readback (every key the virtual keyboard reports pressed), observed (exactly the step's set), heldFrames, heldMs, interrupted | overridden + interruptedAt (as for presses)}], frames, durationMs, eventsQueued, held, runningCalls (player_input calls in progress, as INPUT_BUSY names them), devices (incl. physical: native, enabled, current, pressed, position), ownership {keyboard, mouse, pointer = current device names}, takeoversSinceLastCall, isolation, uiRoute (which path UI input takes — device state never reaches UI behind a StandaloneInputModule, and UI Toolkit takes keys / text / Tab from OS events: use player_ui_key / player_ui_click / player_ui_pointer), for mouse actions and scroll pointer {screen, image, viewport, onScreen}, uiUnderPointer (the UI Toolkit element under the injected point per panel when the action started — a drag's press point — with its UIDocument or panel overlay, which says nothing about whether the UI reacted), uiUnderPointerAfter (the same where the pointer ended, after the action and its settle frames) and uiInputRoute (EventSystem input module; a warning when injected input cannot reach the UI — then use player_ui_click / player_ui_scroll), backgroundBehavior {current, original, overridden}, focus {appFocused, runInBackground}.";

        private const string ReleaseAfterHint = "releaseAfterMs is the session's idle safety release (it also removes the virtual devices and restores backgroundBehavior), not a hold timer: for a timed hold use key_press / mouse_click holdMs.";

#if UNITY_MCP_HAS_INPUTSYSTEM
        public static bool Available => true;

        private const string KeyboardName = "UnityMCPKeyboard";
        private const string MouseName = "UnityMCPMouse";
        private const string FocusOwner = "player_input";
        /// <summary>Frames UI Toolkit gets to drain its queued input before the focus gate closes again.</summary>
        private const int GateMinFrames = 2, GateMaxFrames = 30;

        private static Keyboard s_Keyboard;
        private static Mouse s_Mouse;
        private static readonly HashSet<Key> s_Keys = new HashSet<Key>();
        private static ushort s_MouseButtons;
        private static Vector2 s_MousePos;
        private static bool s_MousePosKnown;
        private static bool s_Overridden;
        private static InputSettings.BackgroundBehavior s_OrigBackground;
        private static bool s_Hooked;
        private static bool s_AfterUpdateHooked;
        private static bool s_DeviceChangeHooked;
        /// <summary>Binding re-resolutions of any action state seen while the session is active (OnActionChange).</summary>
        private static int s_Rebinds;
        private static float s_LastActivity;
        private static int s_ReleaseAfterMs = DefaultReleaseAfterMs;
        private static int s_Running;
        private static int s_Generation;
        private static int s_PendingRemovalFrame = -1;
        private static int s_GateRestoreFrame = -1, s_GateDeadlineFrame = -1;
        private static string s_LastAutoRelease;
        private static readonly InputTakeoverLog s_Takeovers = new InputTakeoverLog();
        private static int s_ReportedTakeoverSeq;
        private static readonly Stopwatch s_SessionClock = new Stopwatch();
        private static readonly InputIsolation s_Isolation = new InputIsolation();
        private static Vector2? s_NeutralPointer;
        private static readonly InputCallGate s_Gate = new InputCallGate();
        /// <summary>Input a virtual device held when game code removed it (DropRemoved), reported once.</summary>
        private static readonly List<object> s_RemovedWhileHeld = new List<object>();
        /// <summary>What last released the session under running calls (INPUT_RELEASED): release_all, the idle release or a bridge stop.</summary>
        private static string s_ReleasedBy;
        /// <summary>The frame that release queued its release in (-1: the devices went at once), and its Stopwatch timestamp.</summary>
        private static int s_ReleasedFrame = -1;
        private static long s_ReleasedAt;

        private sealed class Ctx
        {
            public int Generation;
            public int Events;
            public int StartFrame;
            public int TakeoverSeq;
            public readonly Stopwatch Clock = Stopwatch.StartNew();
            public readonly List<object> Checks = new List<object>();
            public readonly List<object> Presses = new List<object>();
            public bool AllObserved = true;
            /// <summary>Releases what the action pressed if it fails midway (not after release_all / idle release, which did it).</summary>
            public Action Cleanup;
            public Action CheckGamepadHold;
            public List<Key> UiKeys;
            public bool Pointer;
            public readonly Dictionary<string, object> Extra = new Dictionary<string, object>();
            /// <summary>This call's entry in the per-device gate (InputCallGate).</summary>
            public InputCallGate.Call Gate;
            /// <summary>The timed hold read back every frame (null between holds), and its device kind: keyboard or mouse.</summary>
            public HeldInputWatch Watch;
            public string WatchKind;
            /// <summary>s_Rebinds as of the last frame the watched hold was not yet seen held.</summary>
            public int WatchRebinds;
            /// <summary>What the device read when the watched hold was overridden.</summary>
            public Dictionary<string, object> Override;

            public void Check(string what, bool ok, object detail = null)
            {
                var d = new Dictionary<string, object> { { "check", what }, { "observed", ok } };
                if (detail != null) d["value"] = detail;
                Checks.Add(d);
                AllObserved &= ok;
            }

            public void Press(int n, long pressedAtMs, int pressedFrame) => Presses.Add(new Dictionary<string, object>
            {
                { "press", n }, { "heldMs", Clock.ElapsedMilliseconds - pressedAtMs }, { "heldFrames", Frame - pressedFrame }
            });

            /// <summary>A press stopped by a takeover, an override or a release, measured until the last frame its device held it.</summary>
            public void PressStopped(int n, HeldInputWatch watch, Exception stop)
            {
                var d = new Dictionary<string, object> { { "press", n } };
                Stopped(d, watch, stop);
                Presses.Add(d);
            }

            /// <summary>Starts watching the hold just queued on the <paramref name="kind"/> device (keyboard or mouse).</summary>
            public HeldInputWatch WatchHold(string kind)
            {
                WatchKind = kind;
                WatchRebinds = s_Rebinds;
                if (Gate != null) Gate.Phase = InputCallGate.HoldingPhase;
                return Watch = new HeldInputWatch(Frame, Clock.ElapsedMilliseconds);
            }

            public void Unwatch()
            {
                Watch = null;
                if (Gate != null) Gate.Phase = null;
            }

            /// <summary>Stops the action once release_all, the idle release or a bridge stop ended the session (INPUT_RELEASED).</summary>
            public void EnsureAlive()
            {
                if (Generation == s_Generation) return;
                // A release queued in a frame is processed by the next input update: the game still read the hold there.
                if (s_ReleasedFrame >= 0)
                    Watch?.HeldThrough(s_ReleasedFrame, Clock.ElapsedMilliseconds - (Stopwatch.GetTimestamp() - s_ReleasedAt) * 1000 / Stopwatch.Frequency);
                throw new ReleasedSignal();
            }

            /// <summary>Stops the action at the first takeover during a hold: any further press or move would replay the gesture.</summary>
            public void EnsureNotInterrupted()
            {
                if (!s_Takeovers.Since(TakeoverSeq).Any(t => t.WhileHeld)) return;
                // The virtual device still holds the input in this frame: actions bound to it read it until the call releases it.
                if (Watch != null && HeldIntact(WatchKind)) Watch.HeldThrough(Frame, Clock.ElapsedMilliseconds);
                throw new InterruptedSignal();
            }

            /// <summary>
            /// Stops the action when its watched hold no longer reads back as what it queued (HeldInputWatch), or when the
            /// game's input actions re-resolved their bindings after the hold was seen held: an action in progress may then
            /// have lost the input — kept in its phase but not pressed after a device change, cancelled after a bindings
            /// change (InputActionState) — though the device still reads it (cause bindingsReResolved; the
            /// InputSystem.onActionChange notification of any action state, as no game action is read). Game code removing
            /// the watched device itself took the input with it (cause deviceRemoved: nothing is left to release). From then
            /// on the session holds only what it queued and the device still reads (KeepReadback), so whatever the action
            /// reports on its way out (keys_set's after, held) is that set. Runs after EnsureAlive: still this session.
            /// </summary>
            public void EnsureHeld()
            {
                if (Watch == null) return;
                // A re-resolve before the press was processed still sees the press arrive afterwards.
                var rebound = Watch.Seen && s_Rebinds != WatchRebinds;
                if (!Watch.Seen) WatchRebinds = s_Rebinds;
                var intact = HeldIntact(WatchKind);
                // After a re-resolve the device still holds the input in this frame: the hold is measured until here.
                if (rebound && intact) Watch.HeldThrough(Frame, Clock.ElapsedMilliseconds);
                if (Watch.Observe(!rebound && intact, Frame, Clock.ElapsedMilliseconds)) return;
                var removed = MissingKind(WatchKind);
                Override = new Dictionary<string, object>
                {
                    { "device", WatchKind == "mouse" ? MouseName : KeyboardName },
                    { "frame", Watch.ChangedAt },
                    { "expected", HeldNames(WatchKind) },
                    { "readback", ReadNames(WatchKind) }
                };
                // Removing a device re-resolves bindings too; the device itself being gone is what the call reports.
                if (removed) Override["cause"] = "deviceRemoved";
                else if (rebound) Override["cause"] = "bindingsReResolved";
                KeepReadback(WatchKind);
                // The input went with the device: nothing is left for the call to release.
                if (removed) Cleanup = null;
                throw new OverriddenSignal();
            }
        }

        private sealed class InterruptedSignal : Exception { }

        /// <summary>A watched hold read back as something else than the call queued, or lost by the actions (Ctx.EnsureHeld).</summary>
        private sealed class OverriddenSignal : Exception { }

        /// <summary>release_all, the idle release or a bridge stop ended the session while the action ran (Ctx.EnsureAlive).</summary>
        private sealed class ReleasedSignal : Exception { }

        private static bool Stops(Exception e) => e is InterruptedSignal || e is OverriddenSignal || e is ReleasedSignal;

        /// <summary>Marks a press or step stopped by <paramref name="stop"/>: where it stopped and how long it was held until then.</summary>
        private static void Stopped(Dictionary<string, object> entry, HeldInputWatch watch, Exception stop)
        {
            var overridden = stop is OverriddenSignal;
            // A keys_set step's own "released" lists the keys it released.
            entry[overridden ? "overridden" : stop is ReleasedSignal ? "sessionReleased" : "interrupted"] = true;
            entry["interruptedAt"] = overridden ? watch.ChangedAt : Frame;
            entry["heldFrames"] = watch.HeldFrames;
            entry["heldMs"] = watch.HeldMs;
        }

        private static long NowMs => (long)(Time.realtimeSinceStartupAsDouble * 1000);

        /// <summary>The frame player_input works in: Time.frameCount, or TestFrame while a test runs a call's frames itself.</summary>
        private static int Frame => TestFrame ?? Time.frameCount;

        public static object Run(Dictionary<string, object> args)
        {
            args = args ?? new Dictionary<string, object>();
            var action = (PlayerArgs.Str(args, "action", "status") ?? "status").ToLowerInvariant();
            if (!PlayerInputParams.IsAction(action))
                throw new PlayerCommandException("INVALID_ARGS", $"Unknown action '{action}'. Use {string.Join(", ", PlayerInputParams.Actions)}.");
            // Validate and parse everything before touching session state: a call that fails changes nothing.
            PlayerInputParams.Validate(action, args);
            var settle = PlayerArgs.IntStrict(args, "settleFrames", 1, 0, 600);
            int? releaseAfter = PlayerArgs.Has(args, "releaseAfterMs") ? PlayerArgs.IntStrict(args, "releaseAfterMs", DefaultReleaseAfterMs, 1000, 600000, ReleaseAfterHint) : (int?)null;
            bool? exclusive = PlayerArgs.Has(args, "exclusive") ? PlayerArgs.Bool(args, "exclusive", false) : (bool?)null;
            var point = new Vector2(Screen.width / 2f, Screen.height / 2f);
            var hasPoint = action != "gamepad" && TryPoint(args, out point);

            if (action == "release_all")
            {
                var removeDevices = PlayerArgs.Bool(args, "removeDevices", true);
                DropRemoved();
                return ReleaseAllAsync(removeDevices);
            }
            var keySteps = action == "keys_set" ? HeldKeySet.ParseSteps(args, name => (int)ResolveKey(name)) : null;
            // keys_set {keys:[]} releases, like key_up; one that holds any key presses, like key_down.
            var releasesOnly = keySteps != null && HeldKeySet.ReleasesOnly(keySteps);
            var run = action == "status" ? (Func<object>)Status
                : keySteps != null ? KeySet(args, settle, keySteps, releasesOnly)
                : Prepare(action, args, settle, hasPoint, point);
            // DropRemoved and Describe both consume session evidence. Guard before either,
            // before updating the activity timer or settings, and before creating devices.
            if (action == "key_press" && PlayerArgs.Bool(args, "requireIdle", false) &&
                IdleRefusal() is object refusal) return refusal;
            if (action != "status" && PlayerBridge.CurrentCall != null) PlayerBridge.CurrentCall.SettleFrames = settle;
            // Input a virtual device held when game code removed it went with the device.
            DropRemoved();
            // One call at a time changes a device's input: refuse before anything is queued. Starting or ending exclusive,
            // or parking the pointer, changes both devices.
            var claims = (exclusive == true && (!s_Isolation.Active || PlayerInputParams.ParksPointer(action, hasPoint, s_MousePosKnown)))
                || (exclusive == false && s_Isolation.Active) ? InputCallGate.All : InputCallGate.DevicesOf(action);
            if (s_Gate.Holding(claims) is InputCallGate.Call running)
                return Busy(action, ReferenceEquals(claims, InputCallGate.All) ? $"{action} with exclusive:{(exclusive == true ? "true" : "false")}" : action, running);
            // A hold broken between calls: pressing or moving now would replay it. Refuse before anything is queued.
            if (s_Takeovers.Blocks(releasesOnly ? "key_up" : action)) return Blocked(action);
            // Starting exclusive resets the pointers (Mute, HandOver), which would end a virtual press: refuse it first.
            if (exclusive == true && !s_Isolation.Active && s_MouseButtons != 0) return HeldButton(action);
#if !ENABLE_INPUT_SYSTEM
            if (action != "status")
                return PlayerArgs.Error("NOT_SUPPORTED",
                    "This build's Active Input Handling excludes the Input System package, so its devices never update.",
                    "Set Player Settings > Other Settings > Active Input Handling to 'Input System Package (New)' or 'Both' and rebuild.");
#endif
            // A press outside the game image: refused before anything changes (no device, backgroundBehavior untouched).
            if (OutsidePress(action, args, point) is object refused) return refused;
            // A virtual device gone since the session started is added again only while nothing is held (EnsureDevices): a
            // call that needs it waits, and one that only uses the other device runs. One that only releases there has nothing
            // left to release — the input went with the device (DropRemoved) — and answers without it. exclusive uses both.
            if (action == "gamepad" && Missing(s_Gamepad) && !CanAddDevices)
                return PlayerArgs.Error(s_Gate.Running.Count > 0 ? "INPUT_BUSY" : "INPUT_HELD", "Adding the virtual gamepad would re-resolve active bindings. Finish the running call and release held input first.");
            var needs = exclusive == true ? InputCallGate.Both : InputCallGate.DevicesOf(action);
            var missing = needs.Any(MissingKind) && !CanAddDevices;
            if (missing && (exclusive == true || InputTakeoverLog.ReleaseKinds(releasesOnly ? "key_up" : action) == null)) return DeviceMissing(action, needs);

            if (releaseAfter.HasValue) s_ReleaseAfterMs = releaseAfter.Value;
            if (exclusive == true)
            {
                Activate();
                // status answers once the input update processed the parked pointer, so devices[] reads it where held says.
                if (Isolate(PlayerInputParams.ParksPointer(action, hasPoint, s_MousePosKnown) ? point : (Vector2?)null) && action == "status")
                    return StatusAfterUpdate();
            }
            else if (exclusive == false) EndIsolation(null);
            return missing ? GoneWithDevice(action, needs) : run();
        }

        /// <summary>
        /// A call that only releases (key_up, keys_set {keys:[]}, mouse_up) on a virtual device game code removed, while the
        /// other one holds input or another call runs: whatever it held went with the device (DropRemoved, removedWhileHeld),
        /// so nothing is left to release, and the device is not added again under that input (EnsureDevices). It answers ok
        /// with nothing queued.
        /// </summary>
        private static object GoneWithDevice(string action, string[] needs)
        {
            s_LastActivity = Time.realtimeSinceStartup;
            var gone = Gone(needs);
            var during = During();
            var result = Describe();
            result["ok"] = true;
            result["action"] = action;
            result["outcome"] = "observed";
            result["checks"] = new List<object> { new Dictionary<string, object> { { "check", "released" }, { "observed", true }, { "value", $"{gone} is gone: nothing reads pressed there" } } };
            result["eventsQueued"] = 0;
            result["note"] = $"{gone} was removed since the session started (game code or a device reset), and whatever it held went with it (removedWhileHeld lists that, once): {action} had nothing left to release. Nothing was queued, and the device is not added again while {during}, which would make the game's input actions re-resolve their bindings under that input; the next call that needs it adds it once nothing is held and no call runs.";
            return result;
        }

        /// <summary>The removed virtual devices among <paramref name="needs"/>, by name.</summary>
        private static string Gone(string[] needs) => string.Join(" and ", needs.Where(MissingKind).Select(k => k == "keyboard" ? KeyboardName : k == "gamepad" ? "UnityMCPGamepad" : MouseName));

        /// <summary>What keeps a removed virtual device from being added again now: the input held, or else the call running.</summary>
        private static string During()
        {
            var running = s_Gate.Running.FirstOrDefault();
            return s_Keys.Count > 0 || s_MouseButtons != 0 || GamepadHeld || running == null ? $"input is held ({HeldText()})" : $"{running.Action} runs";
        }

        /// <summary>
        /// A call that needs a virtual device game code removed since the session started, while virtual input is held on the
        /// other one or another call runs: adding a device then re-resolves the game's bindings under that input
        /// (EnsureDevices). Held input: INPUT_HELD, release it first. Only a call running: INPUT_BUSY, the same call runs once
        /// that one has answered.
        /// </summary>
        private static object DeviceMissing(string action, string[] needs)
        {
            s_LastActivity = Time.realtimeSinceStartup;
            var gone = Gone(needs);
            var held = s_Keys.Count > 0 || s_MouseButtons != 0 || GamepadHeld;
            var running = s_Gate.Running.FirstOrDefault();
            var during = During();
            var result = Describe();
            result["ok"] = false;
            result["action"] = action;
            result["eventsQueued"] = 0;
            result["error"] = $"{gone} was removed since the session started (game code or a device reset), and {action} needs it. Adding it again while {during} would make the game's input actions re-resolve their bindings under that input: an action in progress would read released, with no release edge. Nothing changed.";
            if (!held && running != null)
            {
                result["code"] = "INPUT_BUSY";
                result["retryable"] = true;
                result["running"] = running.Json(Frame, NowMs);
                result["hint"] = $"Send this call after {running.Action}'s reply (a player call, not a job: there is nothing to poll): the session adds a removed device again once nothing is held and no call runs.";
            }
            else
            {
                result["code"] = "INPUT_HELD";
                result["hint"] = $"Release it first ({Releases()}{(running != null ? $", or wait for {running.Action}'s reply if that call holds it" : "")}), then send this call again: the session adds a removed device again only while nothing is held. Calls that only release, or use the other device, still run.";
            }
            return result;
        }

        /// <summary>The calls that release what the session holds now, as a hint names them.</summary>
        private static string Releases()
        {
            var calls = new List<string>();
            if (s_Keys.Count > 0) calls.Add("key_up / keys_set {keys:[]}");
            if (s_MouseButtons != 0) calls.Add("mouse_up");
            calls.Add("release_all");
            return string.Join(" / ", calls);
        }

        /// <summary>
        /// Input a virtual device held when game code (or a device reset) removed it went with the device: the session stops
        /// counting it as held and reports it once (removedWhileHeld). Not while a running call holds that device: its
        /// per-frame watch reports the removal.
        /// </summary>
        private static void DropRemoved()
        {
            if (Missing(s_Keyboard) && s_Keys.Count > 0 && s_Gate.Holding(InputCallGate.Keyboard) == null)
            {
                s_RemovedWhileHeld.Add(new Dictionary<string, object> { { "device", KeyboardName }, { "held", HeldNames("keyboard") } });
                s_Keys.Clear();
                s_Takeovers.Released("keyboard");
            }
            if (Missing(s_Mouse) && s_MouseButtons != 0 && s_Gate.Holding(InputCallGate.Mouse) == null)
            {
                s_RemovedWhileHeld.Add(new Dictionary<string, object> { { "device", MouseName }, { "held", HeldNames("mouse") } });
                s_MouseButtons = 0;
                s_Takeovers.Released("mouse");
            }
        }

        /// <summary>A call refused because a hold broken by a takeover is still held (see InputTakeoverLog).</summary>
        private static object Blocked(string action)
        {
            var broken = s_Takeovers.Interrupted();
            s_LastActivity = Time.realtimeSinceStartup;
            var result = Describe();
            result["ok"] = false;
            result["action"] = action;
            result["outcome"] = "interrupted";
            result["code"] = "INPUT_INTERRUPTED";
            result["eventsQueued"] = 0;
            result["error"] = $"{Takers(broken)} became current while virtual input was held from an earlier call ({HeldText()}): game code reading Keyboard.current / Mouse.current saw that input end. Nothing was queued: {action} would make the virtual device current again with the input still held, replaying the press.";
            result["hint"] = "Release it first (mouse_up / key_up / release_all), then start the gesture again. exclusive:true keeps the virtual devices current for the session (physical ones disabled).";
            return result;
        }

        /// <summary>
        /// exclusive:true refused while a virtual mouse button is held: starting it hard-resets the physical pointers, which
        /// cancels the pass-through pointer actions they share with the virtual mouse (UI/Point, UI/Click) and moves them to
        /// (0,0), and the virtual pointer could not be handed over without ending the press (HandOver).
        /// </summary>
        private static object HeldButton(string action)
        {
            s_LastActivity = Time.realtimeSinceStartup;
            var result = Describe();
            result["ok"] = false;
            result["action"] = action;
            result["code"] = "INPUT_HELD";
            result["eventsQueued"] = 0;
            result["error"] = $"exclusive:true cannot start while a virtual mouse button is held ({HeldText()}): starting it resets the pointers — pointer actions the physical ones share with the virtual mouse (UI/Point, UI/Click) are cancelled and read (0,0), which would end or move this press. Nothing changed: the session is not exclusive and the button is still held.";
            result["hint"] = "Release it first (mouse_up, or release_all), then pass exclusive:true; a gesture that needs exclusive starts it before mouse_down.";
            return result;
        }

        /// <summary>A call refused because another call still holds or sequences input on a device it would change (InputCallGate).</summary>
        /// <param name="what">The call as the message names it (with exclusive when that is what changes the device).</param>
        private static object Busy(string action, string what, InputCallGate.Call running)
        {
            var result = Describe();
            foreach (var kv in InputCallGate.Busy(what, running, Frame, NowMs)) result[kv.Key] = kv.Value;
            result["ok"] = false;
            result["action"] = action;
            result["eventsQueued"] = 0;
            return result;
        }

        private static string Takers(IEnumerable<InputTakeoverLog.Takeover> list) =>
            string.Join(", ", list.Select(t => $"{t.Device} ({t.Kind}{(t.Native ? "" : ", created by the game")})").Distinct());

        private static string HeldText()
        {
            var parts = new List<string>();
            if (s_Keys.Count > 0) parts.Add("keys " + string.Join("+", s_Keys.OrderBy(k => k)));
            var buttons = Enum.GetValues(typeof(MouseButton)).Cast<MouseButton>().Where(b => (s_MouseButtons & (1 << (int)b)) != 0).ToList();
            if (buttons.Count > 0) parts.Add("mouse " + string.Join("+", buttons));
            if (GamepadHeld) parts.Add("gamepad controls");
            return parts.Count > 0 ? string.Join(", ", parts) : "nothing held now";
        }

        private static Func<object> Prepare(string action, Dictionary<string, object> args, int settle, bool hasPoint, Vector2 point)
        {
            switch (action)
            {
                case "gamepad": return GamepadAction(args, settle);
                case "key_down":
                case "key_up":
                case "key_press": return KeyAction(args, action, settle);
                case "mouse_move":
                    if (!hasPoint) throw new PlayerCommandException("INVALID_ARGS", "mouse_move needs x and y.");
                    return MouseMove(args, point, settle);
                case "mouse_click": return MouseClick(args, settle, hasPoint, point);
                case "mouse_down":
                case "mouse_up": return MouseButtonAction(args, action, settle, hasPoint, point);
                case "mouse_drag": return MouseDrag(args, settle, hasPoint, point);
                case "scroll": return Scroll(args, settle, point);
                default: throw new PlayerCommandException("INVALID_ARGS", $"Unknown action '{action}'.");
            }
        }

        /// <summary>
        /// Rejects holds that would outlive the caller: a command runs to completion once picked up, so a held
        /// button would stay down after the client timed out. The time the call waited for the main thread
        /// (an unfocused player, a long load) is already gone from its timeoutMs.
        /// </summary>
        private static void CheckBudget(Dictionary<string, object> args, long ms, string what)
        {
            var timeoutMs = PlayerArgs.Int(args, PlayerArgs.TimeoutKey, 30000, 1000, int.MaxValue);
            var waitedMs = (long)(PlayerBridge.CurrentCall?.ElapsedMs ?? 0);
            var leftMs = PlayerArgs.CallTimeLeftMs(timeoutMs, waitedMs);
            if (ms + 2000 > leftMs)
                throw new PlayerCommandException("INVALID_ARGS", waitedMs > 0
                    ? $"{what} takes about {ms} ms, which does not fit what the call has left of its timeoutMs ({timeoutMs} ms, {waitedMs} ms of it spent waiting for the player's main thread, minus 2 s of margin): raise unity_player_command timeoutMs or shorten it."
                    : $"{what} takes about {ms} ms, which does not fit the call's timeoutMs ({timeoutMs} ms, minus 2 s of margin): raise unity_player_command timeoutMs or shorten it.");
        }

        private static double FrameMs => Time.smoothDeltaTime > 0 ? Time.smoothDeltaTime * 1000.0 : 33.3;

        /// <summary>Resets what a session may change (releaseAfterMs) — runs whenever a session ends.</summary>
        internal static void ResetSessionSettings() => s_ReleaseAfterMs = DefaultReleaseAfterMs;

        internal static int ReleaseAfterMs => s_ReleaseAfterMs;

        // ─── Devices & session ─────────────────────────────────────────

        /// <summary>
        /// Adds the session's virtual keyboard and mouse together, when a session first needs either, and only while nothing
        /// is held and no call runs (Run refuses a call that needs a missing one otherwise: INPUT_HELD / INPUT_BUSY). Adding a device makes
        /// every enabled action map that can use it re-resolve its bindings (InputActionState.OnDeviceChange), and
        /// RestoreActionStatesAfterReResolvingBindings brings an action in progress back in its phase but not pressed: a
        /// keyboard joining in the middle of a click left Click reading released with no release edge, a mouse joining
        /// while W was held left a composite Move reading (0,0) until the next update. InputManager.AddDevice also makes
        /// the new device current: .current goes back to the devices the game had, so a virtual device is current only
        /// from its first event, as before — a keyboard-only session leaves Mouse.current / Pointer.current alone.
        /// </summary>
        private static void EnsureDevices()
        {
            if (!DevicesMissing || !CanAddDevices) return;
            var current = Currents();
            s_Keyboard = Find(s_Keyboard, KeyboardName);
            s_Mouse = Find(s_Mouse, MouseName);
            KeepCurrent(current);
        }

        /// <summary>Keyboard / Mouse / Pointer.current, in the order KeepCurrent sets them back (a mouse made current takes Pointer.current too).</summary>
        private static InputDevice[] Currents() => new InputDevice[] { Keyboard.current, Mouse.current, Pointer.current };

        /// <summary>
        /// Adding a device makes it current, and removing one makes another of its type current (InputManager) — a mouse takes
        /// Pointer.current from a pen too: the devices of <paramref name="current"/> that are still there become current again.
        /// </summary>
        private static void KeepCurrent(InputDevice[] current)
        {
            foreach (var device in current)
                if (device != null && device.added) device.MakeCurrent();
        }

        private static T Find<T>(T device, string name) where T : InputDevice =>
            !Missing(device) ? device : InputSystem.devices.OfType<T>().FirstOrDefault(d => d.name == name) ?? InputSystem.AddDevice<T>(name);

        private static bool Missing(InputDevice device) => device == null || !device.added;

        /// <summary>Whether the session's virtual <paramref name="kind"/> device (keyboard or mouse) is gone or not added yet.</summary>
        private static bool MissingKind(string kind) => Missing(kind == "gamepad" ? (InputDevice)s_Gamepad : kind == "keyboard" ? (InputDevice)s_Keyboard : s_Mouse);

        private static bool DevicesMissing => Missing(s_Keyboard) || Missing(s_Mouse);

        /// <summary>Whether a virtual device may be added now (EnsureDevices): nothing virtual held and no player_input call running.</summary>
        private static bool CanAddDevices => s_Keys.Count == 0 && s_MouseButtons == 0 && !GamepadHeld && s_Gate.Running.Count == 0;

        /// <summary>A virtual device of the session; never added again mid-call, which would re-resolve the game's bindings under held input.</summary>
        private static T Present<T>(T device, string name) where T : InputDevice
        {
            if (Missing(device))
                throw new PlayerCommandException("INPUT_OVERRIDDEN", $"{name} was removed while this call ran (game code or a device reset). It is not added again mid-call: adding a device makes the game's input actions re-resolve their bindings under the input still held. The call stopped; nothing more was queued.");
            // A device added or reset while the window was unfocused can be disabled.
            if (!device.enabled) InputSystem.EnableDevice(device);
            return device;
        }

        private static Keyboard KeyboardDevice => Present(s_Keyboard, KeyboardName);
        private static Mouse MouseDevice => Present(s_Mouse, MouseName);

        private static bool SessionActive => !Missing(s_Gamepad) || s_Overridden || s_Isolation.Active || (s_Keyboard != null && s_Keyboard.added) || (s_Mouse != null && s_Mouse.added);

        private static bool IsVirtual(InputDevice d) => d != null && (d.name == KeyboardName || d.name == MouseName || d == s_Gamepad);

        private static string KindOf(InputDevice d) =>
            d is Gamepad ? "gamepad" : d is Keyboard ? "keyboard" : d is Mouse ? "mouse" : d is Pen ? "pen" : d is Touchscreen ? "touchscreen" : d is Pointer ? "pointer" : null;

        private static InputIsolation.Device Plain(InputDevice d) =>
            new InputIsolation.Device { Id = d.deviceId, Name = d.name, Kind = KindOf(d), Enabled = d.enabled, Virtual = IsVirtual(d), Software = !d.native };

        private static void Hook()
        {
            if (s_Hooked) return;
            PlayerBridge.Tick += OnTick;
            PlayerBridge.Stopping += OnStopping;
            s_Hooked = true;
        }

        private static void Unhook()
        {
            if (!s_Hooked) return;
            PlayerBridge.Tick -= OnTick;
            PlayerBridge.Stopping -= OnStopping;
            s_Hooked = false;
        }

        private static void Activate()
        {
            var settings = InputSystem.settings;
            if (!s_Overridden && settings != null)
            {
                s_OrigBackground = settings.backgroundBehavior;
                s_Overridden = true;
                if (s_OrigBackground != InputSettings.BackgroundBehavior.IgnoreFocus)
                    settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            }
            Hook();
            if (!s_AfterUpdateHooked)
            {
                InputSystem.onAfterUpdate += OnAfterUpdate;
                InputSystem.onActionChange += OnActionChange;
                s_AfterUpdateHooked = true;
                s_Takeovers.ResetBaseline();
                s_SessionClock.Restart();
            }
            // UI Toolkit's DefaultEventSystem would drop (and queue for later) the input of an unfocused window.
            UitkRuntimeFocus.Lift(FocusOwner);
            s_GateRestoreFrame = s_GateDeadlineFrame = -1;
            s_PendingRemovalFrame = -1;
            s_LastActivity = Time.realtimeSinceStartup;
            EnsureDevices();
        }

        /// <summary>Counts binding re-resolutions of any action state (a timed hold checks it every frame: Ctx.EnsureHeld).</summary>
        private static void OnActionChange(object _, InputActionChange change)
        {
            if (change == InputActionChange.BoundControlsAboutToChange) s_Rebinds++;
        }

        /// <summary>
        /// <paramref name="release"/>: the event only releases. It does not make the device current up front — after a
        /// takeover that would show the still-pressed state for the rest of the frame; the processed event makes it current.
        /// </summary>
        private static void Queue<TState>(InputDevice device, TState state, Ctx ctx, bool release = false) where TState : struct, IInputStateTypeInfo
        {
            if (ctx != null && (device is Keyboard || device is Gamepad))
                ctx.Extra["inputDevice"] = new Dictionary<string, object> { { "name", device.name }, { "id", device.deviceId }, { "layout", device.layout } };
            if (!release) device.MakeCurrent();
            InputSystem.QueueStateEvent(device, state);
            if (ctx != null) ctx.Events++;
        }

        private static void SetKeys(IEnumerable<Key> keys, bool down, Ctx ctx)
        {
            foreach (var k in keys)
            {
                if (down) s_Keys.Add(k);
                else s_Keys.Remove(k);
            }
            Queue(KeyboardDevice, new KeyboardState(s_Keys.ToArray()), ctx, release: !down);
        }

        private static void QueueMouse(Vector2 position, Vector2 scroll, Ctx ctx)
        {
            var delta = s_MousePosKnown ? position - s_MousePos : Vector2.zero;
            s_MousePos = position;
            s_MousePosKnown = true;
            Queue(MouseDevice, new MouseState { position = position, delta = delta, scroll = scroll, buttons = s_MouseButtons }, ctx);
        }

        private static void SetMouseButton(MouseButton button, bool down, ushort clickCount, Ctx ctx)
        {
            var st = new MouseState { position = s_MousePos, buttons = s_MouseButtons, clickCount = clickCount }.WithButton(button, down);
            s_MouseButtons = st.buttons;
            Queue(MouseDevice, st, ctx, release: !down);
        }

        /// <summary>
        /// Queue neutral states for whatever the virtual devices hold; returns the controls released. Only a device that
        /// holds something gets one: a mouse event makes its device current, changed or not, so the idle mouse of a
        /// keyboard-only session stays off Mouse.current / Pointer.current. Input of a device no longer there went with
        /// it: the session holds nothing afterwards either way.
        /// </summary>
        private static int QueueRelease(Ctx ctx)
        {
            var released = 0;
            if (s_Keyboard != null && s_Keyboard.added)
            {
                var queue = s_Keys.Count > 0;
                released += s_Keys.Count;
                foreach (var k in s_Keyboard.allKeys)
                    if (k != null && k.isPressed && !s_Keys.Contains(k.keyCode)) { released++; queue = true; }
                if (queue) Queue(s_Keyboard, new KeyboardState(), ctx, release: true);
            }
            s_Keys.Clear();
            if (s_Mouse != null && s_Mouse.added)
            {
                for (var b = s_MouseButtons; b != 0; b &= (ushort)(b - 1)) released++;
                if (s_MouseButtons != 0 || ButtonMask(s_Mouse) != 0) Queue(s_Mouse, new MouseState { position = s_MousePos }, ctx, release: true);
            }
            s_MouseButtons = 0;
            if (!Missing(s_Gamepad))
            {
                s_Gamepad.CopyState(out GamepadState actual);
                var controls = GamepadControls(actual);
                if (s_GamepadPending) controls = controls.Union(GamepadControls(s_GamepadState));
                var count = controls.Count();
                if (count > 0)
                {
                    RememberGamepad();
                    Queue(s_Gamepad, new GamepadState(), ctx, release: true);
                    released += count;
                }
            }
            s_GamepadState = default;
            s_GamepadPending = false;
            return released;
        }

        // ─── exclusive: physical-device isolation ─────────────────────

        /// <param name="park">Where to park the virtual pointer (key / status calls), or null to leave it where it is.</param>
        /// <returns>Whether the virtual pointer was parked or handed over: the device reads its position from the next input update.</returns>
        private static bool Isolate(Vector2? park)
        {
            var pointersReset = false;
            if (!s_Isolation.Active)
            {
                foreach (var d in s_Isolation.Begin(InputSystem.devices.Select(Plain).ToList())) pointersReset |= Disable(d);
                if (!s_DeviceChangeHooked)
                {
                    InputSystem.onDeviceChange += OnDeviceChange;
                    s_DeviceChangeHooked = true;
                }
            }
            // Both virtual devices current: a keyboard-only route must not leave Mouse.current on a physical mouse.
            // A hold broken by a takeover stays as it is — making that device current would replay the held input.
            var kb = KeyboardDevice;
            var mouse = MouseDevice;
            var moved = false;
            if (!s_Takeovers.IsInterrupted("mouse"))
            {
                mouse.MakeCurrent();
                // The park is a jump, not a move (zero delta), and never moves a held button.
                if (park.HasValue && s_MouseButtons == 0)
                {
                    s_MousePos = park.Value;
                    s_MousePosKnown = true;
                    s_NeutralPointer = park;
                }
                // The physical pointers were just reset: the virtual one takes over pointer actions from its own position.
                if (pointersReset && s_MousePosKnown && s_MouseButtons == 0) HandOver(mouse, s_MousePos);
                else if (park.HasValue && s_MouseButtons == 0) QueueMouse(park.Value, Vector2.zero, null);
                moved = s_MousePosKnown && s_MouseButtons == 0 && (pointersReset || park.HasValue);
            }
            if (!s_Takeovers.IsInterrupted("keyboard")) Queue(kb, new KeyboardState(s_Keys.ToArray()), null);
            return moved;
        }

        /// <summary>Mutes one recorded physical device (Mute); returns whether it was a pointer.</summary>
        private static bool Disable(InputIsolation.Device d)
        {
            var dev = InputSystem.GetDeviceById(d.Id);
            try
            {
                if (dev == null) throw new InvalidOperationException();
                return Mute(dev);
            }
            catch
            {
                s_Isolation.Forget(d.Id);
                return false;
            }
        }

        /// <summary>
        /// exclusive: disables a physical device. A disabled device keeps its state, and the soft reset a disable does leaves
        /// a pointer's position alone (dontReset): still actuated, it would keep winning the conflict resolution of a Value
        /// action bound to several pointers — &lt;Pointer&gt;/position follows the most actuated one — and the action would stay
        /// on the muted mouse. A pointer is hard-reset first (every control to its default; actions it drove are cancelled,
        /// the Input System's reset semantics). A hard reset skips a touchscreen's own reset, which ends active touches
        /// Canceled (what EnhancedTouch and touch actions wait for), so that one runs first. Returns whether it was a pointer.
        /// </summary>
        private static bool Mute(InputDevice device)
        {
            var pointer = device is Pointer;
            if (device is Touchscreen) InputSystem.ResetDevice(device);
            if (pointer) InputSystem.ResetDevice(device, alsoResetDontResetControls: true);
            InputSystem.DisableDevice(device);
            return pointer;
        }

        /// <summary>
        /// After Mute reset the physical pointers, the actions they drove wait, and a Value action takes a control up again
        /// only when its state changes. The virtual pointer is reset and its position queued again, so pointer actions follow
        /// it from the next input update even when the call does not move it (until then pointer positions read the resets'
        /// (0,0): pass-through pointer actions carry it, Value ones have no driving control). Never with a virtual button
        /// held: the reset would end that press, so exclusive does not start then (INPUT_HELD).
        /// </summary>
        private static void HandOver(Mouse mouse, Vector2 position)
        {
            InputSystem.ResetDevice(mouse, alsoResetDontResetControls: true);
            InputSystem.QueueStateEvent(mouse, new MouseState { position = position });
        }

        private static void OnDeviceChange(InputDevice device, InputDeviceChange change)
        {
            // A device plugged in (or reconnected) during an exclusive session is isolated too.
            if (!s_Isolation.Active || device == null) return;
            if (change != InputDeviceChange.Added && change != InputDeviceChange.Reconnected) return;
            // A recorded device that comes back enabled (Reconnected keeps its id) is disabled again.
            var d = s_Isolation.Admit(Plain(device));
            if (d != null) Disable(d);
            // The Input System makes an added device current before telling listeners.
            KeepVirtualCurrent();
        }

        /// <summary>
        /// exclusive: the virtual devices stay Keyboard.current / Mouse.current — an added device is made current on
        /// arrival, and a removed one hands .current to another device of its type (a disabled physical one). Not a
        /// broken hold: that would replay it.
        /// </summary>
        private static void KeepVirtualCurrent()
        {
            if (!s_Isolation.Active) return;
            if (s_Keyboard != null && s_Keyboard.added && Keyboard.current != s_Keyboard && !s_Takeovers.IsInterrupted("keyboard")) s_Keyboard.MakeCurrent();
            if (s_Mouse != null && s_Mouse.added && Mouse.current != s_Mouse && !s_Takeovers.IsInterrupted("mouse")) s_Mouse.MakeCurrent();
        }

        /// <summary>Re-enables exactly the devices exclusive disabled (still present ones). Runs BEFORE backgroundBehavior is restored.</summary>
        private static void EndIsolation(Dictionary<string, object> report)
        {
            if (s_DeviceChangeHooked)
            {
                InputSystem.onDeviceChange -= OnDeviceChange;
                s_DeviceChangeHooked = false;
            }
            if (!s_Isolation.Active) return;
            var back = s_Isolation.End(id => InputSystem.GetDeviceById(id) is InputDevice dev && dev.added, out var gone);
            var enabled = new List<object>();
            foreach (var d in back)
            {
                var dev = InputSystem.GetDeviceById(d.Id);
                try
                {
                    if (dev != null && !dev.enabled) InputSystem.EnableDevice(dev);
                    enabled.Add(d.Json());
                }
                catch (Exception ex) { Debug.LogWarning($"[UnityMCP.Player] player_input: could not re-enable {d.Name}: {ex.Message}"); }
            }
            s_NeutralPointer = null;
            if (report != null)
                report["isolationEnded"] = new Dictionary<string, object> { { "reEnabled", enabled }, { "removedMeanwhile", gone.Select(g => (object)g.Json()).ToList() } };
        }

        // ─── Ownership ─────────────────────────────────────────────────

        private static void OnAfterUpdate()
        {
            try
            {
                KeepVirtualCurrent();
                if (!Missing(s_Gamepad) && s_Gamepad.wasUpdatedThisFrame)
                {
                    s_Gamepad.CopyState(out s_GamepadState);
                    s_GamepadPending = false;
                }
#if UNITY_EDITOR
                // An Editor update swaps the Editor state buffer without advancing the
                // device's player update counter. Acknowledge only exact readback of
                // the entire queued state. A partial or missing update stays pending.
                else if (s_GamepadPending && !Missing(s_Gamepad) && InputState.currentUpdateType == InputUpdateType.Editor)
                {
                    s_Gamepad.CopyState(out GamepadState actual);
                    if (actual.Equals(s_GamepadState)) s_GamepadPending = false;
                }
#endif
                var frame = Frame;
                var ms = s_SessionClock.ElapsedMilliseconds;
                if (s_Keyboard != null && s_Keyboard.added && Keyboard.current != null)
                    s_Takeovers.Observe("keyboard", Keyboard.current.name, Keyboard.current == s_Keyboard, s_Keys.Count > 0, frame, ms, Keyboard.current.native);
                if (s_Mouse != null && s_Mouse.added && Mouse.current != null)
                    s_Takeovers.Observe("mouse", Mouse.current.name, Mouse.current == s_Mouse, s_MouseButtons != 0, frame, ms, Mouse.current.native);
            }
            catch { }
        }

        // ─── Session end ───────────────────────────────────────────────

        private static Dictionary<string, object> Restore(bool gateNow = false)
        {
            var d = new Dictionary<string, object>();
            var removed = 0;
            // The game's devices that are current stay so: removing the virtual mouse would make another mouse
            // Pointer.current, also after a keyboard-only session in which a pen was.
            if (s_Gamepad != null) RememberGamepad();
            var current = Currents();
            foreach (var dev in InputSystem.devices.ToList())
            {
                if (!IsVirtual(dev)) continue;
                try { InputSystem.RemoveDevice(dev); removed++; } catch { }
            }
            RestoreGamepadCurrent();
            s_Gamepad = null;
            s_GamepadPending = false;
            s_PreviousGamepad = null;
            s_GamepadState = default;
            KeepCurrent(current);
            s_Keyboard = null;
            s_Mouse = null;
            s_Keys.Clear();
            s_MouseButtons = 0;
            s_MousePosKnown = false;
            s_Takeovers.ReleasedAll();
            d["devicesRemoved"] = removed;
            EndIsolation(d);
            RestoreBackground(d);
            EndSessionWatch();
            ResetSessionSettings();
            s_PendingRemovalFrame = -1;
            if (gateNow) ReleaseGate();
            else ScheduleGateRestore(d);
            if (s_GateRestoreFrame < 0) Unhook();
            return d;
        }

        private static void RestoreBackground(Dictionary<string, object> d)
        {
            if (!s_Overridden) return;
            s_Overridden = false;
            try
            {
                var settings = InputSystem.settings;
                if (settings != null) settings.backgroundBehavior = s_OrigBackground;
            }
            catch { }
            d["backgroundBehaviorRestored"] = s_OrigBackground.ToString();
        }

        private static void EndSessionWatch()
        {
            if (!s_AfterUpdateHooked) return;
            InputSystem.onAfterUpdate -= OnAfterUpdate;
            InputSystem.onActionChange -= OnActionChange;
            s_AfterUpdateHooked = false;
        }

        /// <summary>Close UI Toolkit's focus gate again once its queued input is drained (bounded), so released input is not stranded to replay on focus.</summary>
        private static void ScheduleGateRestore(Dictionary<string, object> d)
        {
            if (!UitkRuntimeFocus.HeldBy(FocusOwner)) return;
            s_GateRestoreFrame = Frame + GateMinFrames;
            s_GateDeadlineFrame = Frame + GateMaxFrames;
            Hook();
            if (d != null) d["uiFocusGate"] = "restored once UI Toolkit has processed the queued input (a few frames)";
        }

        private static void ReleaseGate()
        {
            UitkRuntimeFocus.Restore(FocusOwner);
            s_GateRestoreFrame = s_GateDeadlineFrame = -1;
        }

        private static void OnTick()
        {
            if (s_GateRestoreFrame >= 0 && Frame >= s_GateRestoreFrame && (UitkRuntimeFocus.PendingEvents() <= 0 || Frame >= s_GateDeadlineFrame))
            {
                ReleaseGate();
                if (!SessionActive) { Unhook(); return; }
            }
            if (s_PendingRemovalFrame >= 0)
            {
                if (Frame < s_PendingRemovalFrame) return;
                Restore();
                Debug.Log($"[UnityMCP.Player] player_input: released held input, removed the virtual devices and restored backgroundBehavior ({s_LastAutoRelease}).");
                return;
            }
            if (s_Running > 0 || !SessionActive) return;
            if ((Time.realtimeSinceStartup - s_LastActivity) * 1000f < s_ReleaseAfterMs) return;
            s_LastAutoRelease = $"no player_input call for {s_ReleaseAfterMs} ms";
            ReleaseSession($"the idle release ({s_LastAutoRelease})", queued: true);
            QueueRelease(null);
            // Remove one frame later, after the game has processed the release.
            s_PendingRemovalFrame = Frame + 1;
        }

        private static void OnStopping()
        {
            ReleaseSession("a bridge stop", queued: false);
            Restore(gateNow: true);
            Unhook();
        }

        /// <summary>
        /// Ends the session under the running calls: they stop at their next frame (INPUT_RELEASED, naming <paramref name="by"/>)
        /// and hold no device from now on. <paramref name="queued"/>: the release is queued in this frame and processed by the
        /// next input update, so the game still reads held input here (Ctx.EnsureAlive); false when the devices go at once.
        /// </summary>
        private static void ReleaseSession(string by, bool queued)
        {
            s_ReleasedBy = by;
            s_ReleasedFrame = queued ? Frame : -1;
            s_ReleasedAt = Stopwatch.GetTimestamp();
            s_Generation++;
            s_Gate.ReleaseAll();
        }

        // ─── Actions ───────────────────────────────────────────────────

        /// <param name="releases">The kinds the action releases when its name does not say (a keys_set that only releases); null: by name.</param>
        /// <param name="expectedMs">About how long the body takes (holds, steps, acknowledgement frames), for INPUT_BUSY.</param>
        private static async Task<object> Sequence(string action, int settle, Func<Ctx, Task> body, string[] releases = null, long expectedMs = 0, bool observeSubmit = false)
        {
            Activate();
            s_Running++;
            // A release action after a hold broken between calls: it still releases, and reports the interruption.
            var carried = (releases ?? InputTakeoverLog.ReleaseKinds(action) ?? new string[0]).SelectMany(k => s_Takeovers.Interrupted(k)).ToList();
            var ctx = new Ctx { Generation = s_Generation, StartFrame = Frame, TakeoverSeq = s_Takeovers.Seq };
            // The devices this call changes are its own until it ends (settle and cleanup frames included).
            ctx.Gate = s_Gate.Enter(action, InputCallGate.DevicesOf(action), Frame, NowMs, expectedMs + (long)(settle * FrameMs));
            var navigation = action == "gamepad" || InputCallGate.DevicesOf(action) == InputCallGate.Keyboard;
            IDisposable submitObserver = null;
            Func<object> submitReceipt = null;
            // bodyDone: everything the call queues was queued and read back; only its settle frames were left.
            bool stopped = false, cleaned = false, overridden = false, released = false, bodyDone = false;
            try
            {
                if (observeSubmit)
                {
                    var observation = PlayerUi.ObserveFocusedSubmit();
                    ctx.Extra["focusedBefore"] = observation.path;
                    submitObserver = observation.subscription;
                    submitReceipt = observation.receipt;
                }
                else if (navigation) ctx.Extra["focusedBefore"] = PlayerUi.FocusedPath();
                try
                {
                    await body(ctx);
                    bodyDone = true;
                    ctx.Gate.Phase = InputCallGate.SettlingPhase;
                    await PlayerBridge.WaitFrames(settle);
                    ctx.EnsureAlive();
                }
                catch (InterruptedSignal) { stopped = true; }
                catch (OverriddenSignal) { stopped = overridden = true; }
                // release_all / the idle release / a bridge stop already released everything.
                catch (ReleasedSignal) { released = true; }
                catch
                {
                    if (ctx.Generation == s_Generation) try { ctx.Cleanup?.Invoke(); } catch { }
                    throw;
                }
                // An override already left the session holding only what it queued and the device still reads (EnsureHeld).
                if (stopped && ctx.Generation == s_Generation && ctx.Cleanup != null)
                {
                    // Release what this action pressed, and give the game a frame to process it.
                    ctx.Gate.Phase = InputCallGate.ReleasingPhase;
                    try { ctx.Cleanup(); } catch { }
                    ctx.Cleanup = null;
                    cleaned = true;
                    await PlayerBridge.WaitFrames(1);
                }
            }
            finally
            {
                submitObserver?.Dispose();
                s_Gate.Exit(ctx.Gate);
                s_Running--;
                s_LastActivity = Time.realtimeSinceStartup;
            }
            var takeovers = carried.Concat(s_Takeovers.Since(ctx.TakeoverSeq).Where(t => t.WhileHeld)).ToList();
            // A broken hold ends once nothing of its kind is held any more.
            if (s_Keys.Count == 0) s_Takeovers.Released("keyboard");
            if (s_MouseButtons == 0) s_Takeovers.Released("mouse");
            if (takeovers.Count > 0) ctx.Check("ownership", false, takeovers.Select(t => (object)t.Json()).ToList());
            if (overridden) ctx.Check("held input", false, ctx.Override);
            if (submitReceipt != null) ctx.Extra["buttonAction"] = submitReceipt();
            if (navigation) ctx.Extra["focusedAfter"] = PlayerUi.FocusedPath();
            var result = Describe();
            result["ok"] = takeovers.Count == 0 && !overridden && !released;
            result["action"] = action;
            result["outcome"] = released ? "released" : takeovers.Count > 0 ? "interrupted" : overridden ? "overridden" : ctx.AllObserved ? "observed" : "queued";
            result["checks"] = ctx.Checks;
            if (ctx.Presses.Count > 0) result["presses"] = ctx.Presses;
            result["eventsQueued"] = ctx.Events;
            result["startFrame"] = ctx.StartFrame;
            result["endFrame"] = Frame;
            result["frames"] = Frame - ctx.StartFrame;
            result["durationMs"] = ctx.Clock.ElapsedMilliseconds;
            foreach (var kv in ctx.Extra) result[kv.Key] = kv.Value;
            // Where the virtual pointer ended up, after the action and its settle frames (a drag's end, the
            // UI a click opened); uiUnderPointer itself is what was under the injected point before it.
            if (ctx.Pointer && s_MousePosKnown)
                result[ctx.Extra.ContainsKey("uiUnderPointer") ? "uiUnderPointerAfter" : "uiUnderPointer"] = PlayerUi.PickAtScreen(s_MousePos);
            if (ctx.UiKeys != null && ctx.UiKeys.Any(IsUiKey))
                result["uiNote"] = "UI Toolkit takes navigation (Tab, Enter, Escape, arrows) and text keys from OS keyboard events (a StandaloneInputModule from the legacy Input Manager), not from Input System device state: the checks prove the device state only. For UI focus, navigation, submit and typing into a TextField use player_ui_key.";
            if (released)
            {
                var by = s_ReleasedBy ?? "release_all";
                var again = by == "release_all" ? "after release_all's reply" : "(it starts a new session)";
                result["code"] = "INPUT_RELEASED";
                if (bodyDone)
                {
                    result["error"] = $"player_input was released by {by} during this call's settle frames: all of its input had been queued and read back (no press or step is marked sessionReleased), and whatever it left held is released now.";
                    result["hint"] = $"Only the settle frames were cut: the gesture is complete, apart from what it left held (key_down, mouse_down, keys_set's last set). Send the call again {again} if you need that held.";
                }
                else
                {
                    result["error"] = $"player_input was released by {by} while this call ran: what it held is released, and nothing later was queued.";
                    result["hint"] = $"presses / steps show how far it got (sessionReleased, interruptedAt, heldFrames / heldMs); nothing was replayed. Send the call again {again} if you still want the gesture.";
                }
                // This reply is written in the frame the release was queued; the next input update processes it.
                if (VirtualPressed())
                    result["hint"] += " devices[] is read in the frame the release was queued: a virtual key or button still reads pressed there until the next input update processes the release, while held (what the session holds) is already empty.";
            }
            else if (takeovers.Count > 0)
            {
                result["code"] = "INPUT_INTERRUPTED";
                var when = carried.Count > 0 ? "while virtual input was held from an earlier call" : "while virtual input was held";
                var stillHeld = s_Takeovers.Interrupted().Count > 0;
                var what = carried.Count > 0 ? "It is released now; nothing was replayed."
                    : cleaned ? "The action stopped there and released what it pressed; nothing was replayed."
                    : stillHeld ? "The input stays held, and calls that press or move are refused until it is released; nothing was replayed."
                    : "Nothing was replayed.";
                result["error"] = $"{Takers(takeovers)} became current {when}: game code reading Keyboard.current / Mouse.current saw the input end. {what}";
                result["hint"] = stillHeld
                    ? "Input is still held from the broken gesture: release it (key_up / mouse_up / release_all) before pressing or moving again. exclusive:true keeps the virtual devices current for the session (physical ones disabled)."
                    : "Start the gesture again with exclusive:true: the virtual devices then stay current for the session (physical ones are disabled).";
            }
            else if (overridden)
            {
                var stoppedThere = cleaned ? "The action stopped there and released what it pressed; nothing later was queued." : "The action stopped there; nothing later was queued.";
                result["code"] = "INPUT_OVERRIDDEN";
                result["overridden"] = ctx.Override;
                var cause = ctx.Override.TryGetValue("cause", out var c) ? c as string : null;
                if (cause == "deviceRemoved")
                {
                    result["error"] = $"{ctx.Override["device"]} was removed at frame {ctx.Override["frame"]} while this call held {Listed(ctx.Override["expected"])} on it (game code or a device reset): that input went with the device — neither game code nor its actions can read it from then on, and nothing is left to release. {stoppedThere}";
                    result["hint"] = $"The next call that needs {ctx.Override["device"]} adds it again once nothing is held and no call runs (devices[] shows it gone now). Look for game code that removes input devices at that frame (InputSystem.RemoveDevice), then run the hold again.";
                }
                else if (cause != null)
                {
                    const string look = "Look for what added or removed an input device or changed bindings at that frame (devices[], game code such as a VirtualMouseInput, a rebinding menu, a PlayerInput switching control schemes)";
                    // keys_set keeps its step's keys held: setting them again changes no key, so no action sees a new press.
                    var kept = !cleaned && ctx.WatchKind == "keyboard" && s_Keys.Count > 0;
                    result["error"] = $"The game's input actions re-resolved their bindings at frame {ctx.Override["frame"]} while this call held {Listed(ctx.Override["expected"])} on {ctx.Override["device"]} (a device added or removed, bindings changed — possibly in actions not bound to this input: player_input reads no game action). An action in progress may have lost the input then — released with no release edge after a device change, cancelled after a bindings change — although the device still reads {Listed(ctx.Override["readback"])}. {stoppedThere}";
                    result["hint"] = kept
                        ? $"player_input_actions shows whether the game's actions still read the held keys. They stay held (held), and the same keys again press nothing new: release them first (keys_set {{keys:[]}}) to press them again. {look}."
                        : $"player_input_actions shows whether the game's actions read the input. {look}, then run the hold again.";
                }
                else
                {
                    result["error"] = $"The input this call held changed under it at frame {ctx.Override["frame"]}: {ctx.Override["device"]} read {Listed(ctx.Override["readback"])} instead of {Listed(ctx.Override["expected"])}. Something other than this call wrote or reset the virtual device (game code, a device reset). {stoppedThere}";
                    result["hint"] = "held is what the session still holds (what it queued and the device still reads); devices[].pressed is the raw device. Look for game code that resets, disables or writes input devices at that moment (a pause or focus handler), then run the hold again.";
                }
            }
            else if (!ctx.AllObserved)
                result["hint"] = "The events were queued but the Input System did not report the expected state a frame later: check updateMode (FixedUpdate / Manual process events later), whether something else drives these devices, or player_info (Run In Background, window state).";
            return result;
        }

        /// <summary>Keys UI Toolkit takes from OS key events: navigation, editing and text (Key enum ranges Space…Digit0, Escape…Delete, NumpadEnter…Numpad9).</summary>
        private static bool IsUiKey(Key k) =>
            (k >= Key.Space && k <= Key.Digit0) || (k >= Key.Escape && k <= Key.Delete) || (k >= Key.NumpadEnter && k <= Key.Numpad9);

        private static string Listed(object names) =>
            names is List<object> list ? (list.Count == 0 ? "nothing" : string.Join("+", list)) : Convert.ToString(names);

        /// <summary>Waits <paramref name="frames"/> frames, checking after each one that the action was not released, taken over or overridden.</summary>
        private static async Task Frames(Ctx ctx, int frames)
        {
            for (var i = 0; i < frames; i++)
            {
                var observeFocus = ctx.Extra.ContainsKey("focusedBefore") && !ctx.Extra.ContainsKey("focusedAfterFrame");
                if (observeFocus) await PlayerBridge.LateInFrame(1);
                else await PlayerBridge.WaitFrames(1);
                ctx.EnsureAlive();
                if (observeFocus)
                    ctx.Extra["focusedAfterFrame"] = PlayerUi.FocusedPath();
                ctx.EnsureNotInterrupted();
                ctx.EnsureHeld();
                ctx.CheckGamepadHold?.Invoke();
            }
        }

        /// <summary>Waits until the hold, counted from the press, has lasted holdFrames frames and holdMs milliseconds.</summary>
        private static async Task Hold(Ctx ctx, PlayerHold hold, long pressedAtMs)
        {
            if (hold.Frames > 1) await Frames(ctx, hold.Frames - 1);
            while (ctx.Clock.ElapsedMilliseconds - pressedAtMs < hold.Ms) await Frames(ctx, 1);
        }

        private static List<Key> ParseKeys(Dictionary<string, object> args)
        {
            var names = PlayerArgs.StrList(args, "keys");
            var single = PlayerArgs.Str(args, "key");
            if (single != null) names.Insert(0, single);
            if (names.Count == 0) throw new PlayerCommandException("INVALID_ARGS", "Pass key (e.g. \"space\") or keys (e.g. [\"ctrl\",\"s\"]).");
            var keys = new List<Key>();
            foreach (var n in names)
            {
                var k = ResolveKey(n);
                if (!keys.Contains(k)) keys.Add(k);
            }
            return keys;
        }

        private static Key ResolveKey(string name)
        {
            var canonical = PlayerKeyNames.Resolve(name, Enum.GetNames(typeof(Key)));
            if (canonical == null)
                throw new PlayerCommandException("INVALID_ARGS", $"Unknown key '{name}'. Use an Input System Key name (space, leftCtrl, f5, digit1, upArrow, numpad0 …) or an alias (ctrl, shift, alt, cmd, enter, esc, up, down, left, right, del, pgup, '1', '/').");
            return (Key)Enum.Parse(typeof(Key), canonical);
        }

        private static List<object> KeyNames(IEnumerable<int> keys) => keys.OrderBy(k => k).Select(k => (object)((Key)k).ToString()).ToList();

        /// <summary>Every key <paramref name="kb"/> reads as pressed (Key values, ascending).</summary>
        private static List<int> PressedKeys(Keyboard kb) => kb.allKeys.Where(k => k != null && k.isPressed).Select(k => (int)k.keyCode).OrderBy(k => k).ToList();

        /// <summary>The buttons <paramref name="m"/> reads as pressed, as MouseState's bit mask.</summary>
        private static ushort ButtonMask(Mouse m)
        {
            ushort mask = 0;
            foreach (MouseButton b in Enum.GetValues(typeof(MouseButton)))
                if (ButtonOf(m, b).isPressed) mask |= (ushort)(1 << (int)b);
            return mask;
        }

        private static List<object> ButtonNames(ushort mask) =>
            Enum.GetValues(typeof(MouseButton)).Cast<MouseButton>().Where(b => (mask & (1 << (int)b)) != 0).Select(b => (object)b.ToString()).ToList();

        /// <summary>Whether a virtual device still reads a key or button pressed (a release queued in this frame is processed by the next input update).</summary>
        private static bool VirtualPressed() =>
            (s_Keyboard != null && s_Keyboard.added && PressedKeys(s_Keyboard).Count > 0) || (s_Mouse != null && s_Mouse.added && ButtonMask(s_Mouse) != 0);

        /// <summary>Whether the virtual <paramref name="kind"/> device (keyboard or mouse) holds exactly what the session queued on it.</summary>
        private static bool HeldIntact(string kind) => kind == "mouse"
            ? s_Mouse != null && s_Mouse.added && ButtonMask(s_Mouse) == s_MouseButtons
            : s_Keyboard != null && s_Keyboard.added && PressedKeys(s_Keyboard).SequenceEqual(s_Keys.Select(k => (int)k).OrderBy(k => k));

        private static List<object> HeldNames(string kind) => kind == "mouse" ? ButtonNames(s_MouseButtons) : KeyNames(s_Keys.Select(k => (int)k));

        /// <summary>What the virtual <paramref name="kind"/> device reads as held: nothing once it was removed.</summary>
        private static List<object> ReadNames(string kind) => kind == "mouse"
            ? s_Mouse != null && s_Mouse.added ? ButtonNames(ButtonMask(s_Mouse)) : new List<object>()
            : s_Keyboard != null && s_Keyboard.added ? KeyNames(PressedKeys(s_Keyboard)) : new List<object>();

        /// <summary>After an override: the session holds only what it queued and the device still reads (it never adopts input it did not press).</summary>
        private static void KeepReadback(string kind)
        {
            if (kind == "mouse")
            {
                s_MouseButtons &= s_Mouse != null && s_Mouse.added ? ButtonMask(s_Mouse) : (ushort)0;
                return;
            }
            var read = s_Keyboard != null && s_Keyboard.added ? new HashSet<int>(PressedKeys(s_Keyboard)) : new HashSet<int>();
            s_Keys.RemoveWhere(k => !read.Contains((int)k));
        }

        /// <summary>
        /// keys_set: the held set becomes exactly <paramref name="wanted"/> in ONE keyboard state event, so released and
        /// newly pressed keys change in the same input update: the game never sees a frame with both, or with neither.
        /// </summary>
        private static HeldKeySet.Change ReplaceKeys(IEnumerable<int> wanted, Ctx ctx)
        {
            var change = HeldKeySet.Plan(s_Keys.Select(k => (int)k), wanted);
            s_Keys.Clear();
            foreach (var k in change.After) s_Keys.Add((Key)k);
            Queue(KeyboardDevice, new KeyboardState(s_Keys.ToArray()), ctx, release: change.Pressed.Count == 0);
            return change;
        }

        /// <summary>
        /// keys_set: each step replaces the held key set in one state event (ReplaceKeys), is acknowledged by reading the
        /// virtual keyboard back the frame after, then held for its holdFrames / holdMs. The last step's set stays held
        /// after the call, like key_down: until another key call, release_all or the idle release. A takeover stops the
        /// call at that step (INPUT_INTERRUPTED, no later step queued) and leaves the hold broken, as after key_down. Each
        /// step's set is read back every frame of its hold: something else changing it stops the call there (INPUT_OVERRIDDEN).
        /// </summary>
        private static Func<object> KeySet(Dictionary<string, object> args, int settle, List<HeldKeySet.Step> steps, bool releasesOnly)
        {
            var budgetMs = HeldKeySet.BudgetMs(steps, FrameMs);
            if (PlayerArgs.Has(args, "steps")) CheckBudget(args, budgetMs, "This key sequence");
            return () => Sequence("keys_set", settle, async ctx =>
            {
                var acks = new List<object>();
                ctx.UiKeys = steps.SelectMany(s => s.Keys).Distinct().Select(k => (Key)k).ToList();
                ctx.Extra["before"] = KeyNames(s_Keys.Select(k => (int)k));
                // The live list: a call stopped by a takeover still reports the steps it reached.
                ctx.Extra["steps"] = acks;
                var kb = KeyboardDevice;
                try
                {
                    for (var i = 0; i < steps.Count; i++)
                    {
                        if (steps.Count > 1) ctx.Gate.Progress = $"step {i + 1} of {steps.Count}";
                        var change = ReplaceKeys(steps[i].Keys, ctx);
                        var watch = ctx.WatchHold("keyboard");
                        var appliedAt = watch.PressedMs;
                        var appliedFrame = watch.PressedFrame;
                        var ack = new Dictionary<string, object>
                        {
                            { "step", i + 1 },
                            { "keys", KeyNames(change.After) },
                            { "released", KeyNames(change.Released) },
                            { "pressed", KeyNames(change.Pressed) },
                            { "kept", KeyNames(change.Kept) },
                            { "frame", appliedFrame },
                            { "realtime", Math.Round(Time.realtimeSinceStartupAsDouble, 4) }
                        };
                        acks.Add(ack);
                        try
                        {
                            await Frames(ctx, 1);
                            // The device's own state, every key: exactly the step's set is the proof.
                            var reading = PressedKeys(kb);
                            var observed = reading.Count == change.After.Count && change.After.All(reading.Contains);
                            ack["ackFrame"] = Frame;
                            ack["ackRealtime"] = Math.Round(Time.realtimeSinceStartupAsDouble, 4);
                            ack["readback"] = KeyNames(reading);
                            ack["observed"] = observed;
                            ctx.Check($"step {i + 1} held set", observed, KeyNames(reading));
                            await Hold(ctx, steps[i].Hold, appliedAt);
                        }
                        catch (Exception e) when (Stops(e))
                        {
                            Stopped(ack, watch, e);
                            throw;
                        }
                        ack["heldFrames"] = Frame - appliedFrame;
                        ack["heldMs"] = ctx.Clock.ElapsedMilliseconds - appliedAt;
                    }
                }
                finally { ctx.Extra["after"] = KeyNames(s_Keys.Select(k => (int)k)); }
            }, releasesOnly ? InputTakeoverLog.ReleaseKinds("key_up") : null, budgetMs);
        }

        private static Gamepad s_Gamepad, s_PreviousGamepad;
        private static GamepadState s_GamepadState;
        private static bool s_GamepadPending;
        private static bool GamepadHeld => !Missing(s_Gamepad) && (s_GamepadState.buttons != 0 ||
            !s_GamepadState.leftStick.Equals(Vector2.zero) || !s_GamepadState.rightStick.Equals(Vector2.zero) ||
            s_GamepadState.leftTrigger != 0 || s_GamepadState.rightTrigger != 0);

        private static void RememberGamepad()
        {
            if (Gamepad.current != null && Gamepad.current != s_Gamepad) s_PreviousGamepad = Gamepad.current;
        }

        private static void RestoreGamepadCurrent()
        {
            if (!Missing(s_PreviousGamepad)) s_PreviousGamepad.MakeCurrent();
        }

        private static Dictionary<string, object> GamepadSnapshot() => Missing(s_Gamepad) ? null : new Dictionary<string, object>
        {
            { "buttons", Pressed(s_Gamepad) },
            { "leftStick", PlayerArgs.Xy(s_Gamepad.leftStick.ReadUnprocessedValue()) },
            { "rightStick", PlayerArgs.Xy(s_Gamepad.rightStick.ReadUnprocessedValue()) },
            { "leftTrigger", s_Gamepad.leftTrigger.ReadValue() }, { "rightTrigger", s_Gamepad.rightTrigger.ReadValue() }
        };

        private static readonly Dictionary<string, string> GamepadAliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "a", "South" }, { "cross", "South" }, { "buttonsouth", "South" }, { "jump", "South" },
            { "b", "East" }, { "circle", "East" }, { "buttoneast", "East" },
            { "x", "West" }, { "square", "West" }, { "buttonwest", "West" },
            { "y", "North" }, { "triangle", "North" }, { "buttonnorth", "North" },
            { "up", "DpadUp" }, { "down", "DpadDown" }, { "left", "DpadLeft" }, { "right", "DpadRight" },
            { "dup", "DpadUp" }, { "ddown", "DpadDown" }, { "dleft", "DpadLeft" }, { "dright", "DpadRight" },
            { "lb", "LeftShoulder" }, { "l1", "LeftShoulder" }, { "leftbumper", "LeftShoulder" },
            { "rb", "RightShoulder" }, { "r1", "RightShoulder" }, { "rightbumper", "RightShoulder" },
            { "lt", "LeftTrigger" }, { "l2", "LeftTrigger" }, { "rt", "RightTrigger" }, { "r2", "RightTrigger" },
            { "ltrigger", "LeftTrigger" }, { "rtrigger", "RightTrigger" }, { "zl", "LeftTrigger" }, { "zr", "RightTrigger" },
            { "l3", "LeftStick" }, { "leftstickpress", "LeftStick" }, { "leftstickbutton", "LeftStick" }, { "ls", "LeftStick" },
            { "r3", "RightStick" }, { "rightstickpress", "RightStick" }, { "rightstickbutton", "RightStick" }, { "rs", "RightStick" },
            { "menu", "Start" }, { "options", "Start" }, { "pause", "Start" },
            { "back", "Select" }, { "view", "Select" }, { "share", "Select" }
        };

        private static IEnumerable<string> GamepadControls(GamepadState state)
        {
            for (var bit = 0; bit < 32; bit++)
                if ((state.buttons & (1u << bit)) != 0) yield return ((GamepadButton)bit).ToString();
            if (!state.leftStick.Equals(Vector2.zero)) yield return "leftStick";
            if (!state.rightStick.Equals(Vector2.zero)) yield return "rightStick";
            if (state.leftTrigger != 0) yield return "leftTrigger";
            if (state.rightTrigger != 0) yield return "rightTrigger";
        }

        private static string GamepadSide(string value)
        {
            if (value == null) return null;
            switch (PlayerKeyNames.Normalize(value))
            {
                case "left": case "leftstick": case "ls": case "l": case "lefttrigger": case "lt": case "l2": return "left";
                case "right": case "rightstick": case "rs": case "r": case "righttrigger": case "rt": case "r2": return "right";
                default: throw new PlayerCommandException("INVALID_ARGS", $"Unknown gamepad side '{value}'. Use left or right.");
            }
        }

        private static float AxisValue(Dictionary<string, object> args, string key, float min)
        {
            var value = PlayerArgs.Dbl(args, key, double.NaN);
            if (double.IsNaN(value) || value < min || value > 1 || args[key] is bool)
                throw new PlayerCommandException("INVALID_ARGS", $"{key} must be a number between {min} and 1.");
            return (float)value;
        }

        private static Func<object> GamepadAction(Dictionary<string, object> args, int settle)
        {
            var button = PlayerArgs.Str(args, "button")?.ToLowerInvariant();
            var stick = GamepadSide(PlayerArgs.Str(args, "stick"));
            var trigger = GamepadSide(PlayerArgs.Str(args, "trigger"));
            if ((button != null ? 1 : 0) + (stick != null ? 1 : 0) + (trigger != null ? 1 : 0) != 1)
                throw new PlayerCommandException("INVALID_ARGS", "Specify exactly one gamepad button, stick, or trigger.");
            var mode = PlayerArgs.Str(args, "mode", button != null ? "press" : "down").ToLowerInvariant();
            if (mode != "press" && mode != "down" && mode != "up")
                throw new PlayerCommandException("INVALID_ARGS", "mode must be press, down, or up.");
            var observeSubmit = PlayerArgs.Bool(args, "observeSubmit", false);
            if (observeSubmit && (mode != "press" || button == null))
                throw new PlayerCommandException("INVALID_ARGS", "observeSubmit requires a gamepad button in press mode.");
            var timed = PlayerArgs.Has(args, "holdMs") || PlayerArgs.Has(args, "holdFrames");
            if (timed && (mode == "up" || (button != null && mode == "down")))
                throw new PlayerCommandException("INVALID_ARGS", "A timed button uses mode press. A release cannot have a hold.");
            if (((stick == null || mode == "up") && (PlayerArgs.Has(args, "x") || PlayerArgs.Has(args, "y"))) ||
                ((trigger == null || mode == "up") && PlayerArgs.Has(args, "value")) || PlayerArgs.Has(args, "space"))
                throw new PlayerCommandException("INVALID_ARGS", "Only sticks use x/y, and only triggers use value. Omit these values for mode up.");
            GamepadButton bit = default;
            if (button != null)
            {
                button = PlayerKeyNames.Normalize(button);
                if (GamepadAliases.TryGetValue(button, out var canonical)) button = canonical;
                if (!Enum.GetNames(typeof(GamepadButton)).Any(n => string.Equals(n, button, StringComparison.OrdinalIgnoreCase)) ||
                    !Enum.TryParse(button, true, out bit))
                    throw new PlayerCommandException("INVALID_ARGS", $"Unknown gamepad button '{button}'.");
                if (bit == GamepadButton.LeftTrigger || bit == GamepadButton.RightTrigger)
                    trigger = bit == GamepadButton.LeftTrigger ? "left" : "right";
            }
            var position = stick != null && mode != "up" ? new Vector2(AxisValue(args, "x", -1), AxisValue(args, "y", -1)) : Vector2.zero;
            var value = trigger != null && mode != "up" ? (button != null ? 1f : AxisValue(args, "value", 0)) : 0f;
            var pulse = mode == "press" || timed;
            var hold = pulse ? PlayerHold.Parse(args, 2) : default;
            var budget = pulse ? hold.BudgetMs(1, FrameMs) : 0;
            if (pulse) CheckBudget(args, budget, "This gamepad hold");

            return () => Sequence("gamepad", settle, async ctx =>
            {
                RememberGamepad();
                if (Missing(s_Gamepad))
                {
                    s_GamepadState = default;
                    s_GamepadPending = false;
                    s_Gamepad = InputSystem.AddDevice<Gamepad>("UnityMCPGamepad");
                }
                var pad = Present(s_Gamepad, "UnityMCPGamepad");
                void Send(bool up)
                {
                    if (!pad.added) throw new PlayerCommandException("INPUT_OVERRIDDEN", "The virtual gamepad was removed during this call.");
                    RememberGamepad();
                    if (!s_GamepadPending) pad.CopyState(out s_GamepadState);
                    if (stick == "left") s_GamepadState.leftStick = up ? Vector2.zero : position;
                    else if (stick == "right") s_GamepadState.rightStick = up ? Vector2.zero : position;
                    else if (trigger == "left") s_GamepadState.leftTrigger = up ? 0 : value;
                    else if (trigger == "right") s_GamepadState.rightTrigger = up ? 0 : value;
                    else s_GamepadState = s_GamepadState.WithButton(bit, !up);
                    Queue(pad, s_GamepadState, ctx, release: up);
                    s_GamepadPending = true;
                }
                var control = button ?? (stick != null ? stick + "Stick" : trigger + "Trigger");
                bool Matches(bool up)
                {
                    if (!pad.added) return false;
                    if (stick != null) return (stick == "left" ? pad.leftStick : pad.rightStick).ReadUnprocessedValue().Equals(up ? Vector2.zero : position);
                    if (trigger != null) return (trigger == "left" ? pad.leftTrigger : pad.rightTrigger).ReadValue() == (up ? 0 : value);
                    return pad[bit].isPressed == !up;
                }
                void Check(bool up) => ctx.Check(control, Matches(up), GamepadSnapshot());

                var start = ctx.Clock.ElapsedMilliseconds;
                var watch = new HeldInputWatch(Frame, start);
                ctx.CheckGamepadHold = () =>
                {
                    if (pad.added)
                    {
                        if (!pulse) return;
                        var matches = Matches(false);
                        if (watch.Observe(matches, Frame, ctx.Clock.ElapsedMilliseconds) && (matches || s_GamepadPending)) return;
                    }
                    ctx.Cleanup = null;
                    s_GamepadState = default;
                    s_GamepadPending = false;
                    if (pad.added) pad.CopyState(out s_GamepadState);
                    ctx.Override = new Dictionary<string, object>
                    {
                        { "device", pad.name }, { "frame", Frame }, { "expected", control },
                        { "readback", GamepadSnapshot() }
                    };
                    if (!pad.added) ctx.Override["cause"] = "deviceRemoved";
                    throw new OverriddenSignal();
                };
                Send(mode == "up");
                if (pulse) ctx.Cleanup = () => { if (pad.added && Matches(false)) Send(true); };
                await Frames(ctx, 1);
                Check(mode == "up");
                if (pulse)
                {
                    await Hold(ctx, hold, start);
                    ctx.CheckGamepadHold = null;
                    Send(true);
                    ctx.Cleanup = null;
                    await Frames(ctx, 1);
                    Check(true);
                }
            }, expectedMs: budget, observeSubmit: observeSubmit);
        }

        private static object IdleRefusal()
        {
            object Refuse(string code, string reason) => new Dictionary<string, object>
            {
                ["action"] = "key_press", ["ok"] = false, ["code"] = code,
                ["error"] = reason, ["idleAtStart"] = false, ["eventsQueued"] = 0
            };
            const string unknown = "Could not verify idle virtual input. No input queued.";
            const string held = "Virtual input is active or held. No input queued.";
            if (s_Gate.Running.Count != 0 || s_Running != 0 || s_PendingRemovalFrame >= 0 || s_GamepadPending)
                return Refuse("INPUT_BUSY", "A virtual input sequence or release is pending. No input queued.");
            if (s_Keys.Count != 0 || s_MouseButtons != 0 || s_Isolation.Active ||
                GamepadControls(s_GamepadState).Any() || s_Takeovers.Interrupted().Count != 0)
                return Refuse("INPUT_HELD", held);
            try
            {
                // Find() can adopt devices by name. Never assume a device left by an
                // earlier session is neutral, or trust a stale, disabled or removed one.
                foreach (var device in InputSystem.devices)
                    if ((device.name == KeyboardName && device != s_Keyboard) ||
                        (device.name == MouseName && device != s_Mouse) ||
                        (device.name == "UnityMCPGamepad" && device != s_Gamepad))
                        return Refuse("INPUT_IDLE_UNKNOWN", unknown);
                foreach (var device in new InputDevice[] { s_Keyboard, s_Mouse, s_Gamepad })
                    if (device != null && (!device.added || !device.enabled))
                        return Refuse("INPUT_IDLE_UNKNOWN", unknown);
                if (VirtualPressed() || (s_Mouse != null && (!s_Mouse.delta.ReadUnprocessedValue().Equals(Vector2.zero) ||
                    !s_Mouse.scroll.ReadUnprocessedValue().Equals(Vector2.zero))))
                    return Refuse("INPUT_HELD", held);
                if (s_Gamepad != null)
                {
                    s_Gamepad.CopyState(out GamepadState state);
                    if (GamepadControls(state).Any()) return Refuse("INPUT_HELD", held);
                }
                return null;
            }
            catch (Exception) { return Refuse("INPUT_IDLE_UNKNOWN", unknown); }
        }

        private static Func<object> KeyAction(Dictionary<string, object> args, string action, int settle)
        {
            var keys = ParseKeys(args);
            var observeSubmit = PlayerArgs.Bool(args, "observeSubmit", false);
            var hold = action == "key_press" ? PlayerHold.Parse(args, 2) : default;
            var budgetMs = action == "key_press" ? hold.BudgetMs(1, FrameMs) : 0;
            if (action == "key_press") CheckBudget(args, budgetMs, "This key hold");
            return () => Sequence(action, settle, async ctx =>
            {
                ctx.UiKeys = keys;
                if (PlayerArgs.Bool(args, "requireIdle", false)) ctx.Extra["idleAtStart"] = true;
                var kb = KeyboardDevice;
                if (action != "key_up")
                {
                    SetKeys(keys, true, ctx);
                    var pressedAt = ctx.Clock.ElapsedMilliseconds;
                    var pressedFrame = Frame;
                    // key_press is a timed hold: read back every frame until it is released.
                    var watch = action == "key_press" ? ctx.WatchHold("keyboard") : null;
                    if (action == "key_press") ctx.Cleanup = () => SetKeys(keys, false, null);
                    try
                    {
                        await Frames(ctx, 1);
                        ctx.Check("pressed", keys.All(k => kb[k].isPressed), keys.Where(k => kb[k].isPressed).Select(k => (object)k.ToString()).ToList());
                        if (action == "key_down") return;
                        await Hold(ctx, hold, pressedAt);
                    }
                    catch (Exception e) when (watch != null && Stops(e))
                    {
                        ctx.PressStopped(1, watch, e);
                        throw;
                    }
                    ctx.Unwatch();
                    SetKeys(keys, false, ctx);
                    ctx.Cleanup = null;
                    ctx.Press(1, pressedAt, pressedFrame);
                }
                else SetKeys(keys, false, ctx);
                await Frames(ctx, 1);
                ctx.Check("released", keys.All(k => !kb[k].isPressed));
            }, expectedMs: budgetMs + (long)(2 * FrameMs), observeSubmit: observeSubmit);
        }

        private static bool TryPoint(Dictionary<string, object> args, out Vector2 point)
        {
            point = s_MousePosKnown ? s_MousePos : new Vector2(Screen.width / 2f, Screen.height / 2f);
            if (!PlayerArgs.Has(args, "x") && !PlayerArgs.Has(args, "y")) return false;
            if (!PlayerArgs.Has(args, "x") || !PlayerArgs.Has(args, "y")) throw new PlayerCommandException("INVALID_ARGS", "Pass both x and y.");
            if (!PlayerCoords.TryToScreen(PlayerArgs.Dbl(args, "x", 0), PlayerArgs.Dbl(args, "y", 0), PlayerArgs.Str(args, "space", "screen"), Screen.width, Screen.height, out point, out var error))
                throw new PlayerCommandException("INVALID_ARGS", error);
            return true;
        }

        private static MouseButton ParseButton(string name)
        {
            switch ((name ?? "left").Trim().ToLowerInvariant())
            {
                case "left": case "primary": case "0": return MouseButton.Left;
                case "right": case "secondary": case "1": return MouseButton.Right;
                case "middle": case "wheel": case "2": return MouseButton.Middle;
                case "forward": case "x2": return MouseButton.Forward;
                case "back": case "x1": return MouseButton.Back;
                default: throw new PlayerCommandException("INVALID_ARGS", $"Unknown button '{name}': use left, right, middle, forward or back.");
            }
        }

        private static ButtonControl ButtonOf(Mouse m, MouseButton b)
        {
            switch (b)
            {
                case MouseButton.Right: return m.rightButton;
                case MouseButton.Middle: return m.middleButton;
                case MouseButton.Forward: return m.forwardButton;
                case MouseButton.Back: return m.backButton;
                default: return m.leftButton;
            }
        }

        private static async Task MoveTo(Ctx ctx, Vector2 point)
        {
            QueueMouse(point, Vector2.zero, ctx);
            await Frames(ctx, 1);
            var pos = MouseDevice.position.ReadValue();
            var value = PlayerArgs.Xy(pos);
            // Mouse.delta of the frame that processed the move (it resets every update): what camera-look code reads.
            value["delta"] = PlayerArgs.Xy(MouseDevice.delta.ReadValue());
            ctx.Check("position", (pos - point).magnitude < 0.6f, value);
        }

        private static Func<object> MouseMove(Dictionary<string, object> args, Vector2 point, int settle)
        {
            var diagnose = PlayerArgs.Bool(args, "diagnose", false);
            return () => Sequence("mouse_move", settle, async ctx =>
            {
                ctx.Pointer = true;
                Route(ctx, point);
                if (!PlayerCoords.OnScreen(point, Screen.width, Screen.height))
                    ctx.Extra["warning"] = $"The point is outside the {Screen.width}x{Screen.height} game image: the pointer leaves the window (fine for hover-out tests; a click there is refused).";
                using (Probe(ctx, diagnose, point))
                {
                    await MoveTo(ctx, point);
                    if (diagnose) Edge(ctx, "move");
                }
            }, expectedMs: (long)FrameMs);
        }

        /// <summary>
        /// POINT_OUTSIDE_IMAGE for a press outside the game image (checked before any device is created): such a point
        /// converts to a negative or past-the-edge screen position that no player could click. Moves and releases
        /// (mouse_move, mouse_up, a drag's end) only warn, and release_all is never blocked.
        /// </summary>
        private static object OutsidePress(string action, Dictionary<string, object> args, Vector2 point)
        {
            if (action != "mouse_click" && action != "mouse_down" && action != "mouse_drag" && action != "scroll") return null;
            if (PlayerCoords.OnScreen(point, Screen.width, Screen.height) || PlayerArgs.Bool(args, "allowOutside", false)) return null;
            var extra = new Dictionary<string, object>
            {
                { "pointer", PlayerCoords.DescribePoint(point, Screen.width, Screen.height) },
                { "image", new Dictionary<string, object> { { "width", Screen.width }, { "height", Screen.height } } }
            };
            if (PlayerArgs.Has(args, "x") && PlayerArgs.Has(args, "y"))
                extra["requested"] = new Dictionary<string, object> { { "x", PlayerArgs.Dbl(args, "x", 0) }, { "y", PlayerArgs.Dbl(args, "y", 0) }, { "space", PlayerArgs.Str(args, "space", "screen") } };
            else extra["requested"] = "the last pointer position";
            var what = action == "mouse_drag" ? "mouse_drag's start" : action;
            return PlayerArgs.Error("POINT_OUTSIDE_IMAGE",
                FormattableString.Invariant($"{what} at image ({point.x:0.#}, {Screen.height - point.y:0.#}) is outside the {Screen.width}x{Screen.height} game image, where no player could click."),
                "Aim inside the image (player_capture pixels with space:\"image\"), or pass allowOutside:true for an intentional outside-window test. A game's camera viewport can be smaller than the image: check that too.",
                extra);
        }

        /// <summary>
        /// Always-on routing facts, taken before any event is queued: the point in every space, which input
        /// the UI follows, and the UI Toolkit element under the injected point — what the press was aimed at,
        /// before the action could change the UI (uiUnderPointerAfter is added once it ran).
        /// </summary>
        private static void Route(Ctx ctx, Vector2 point)
        {
            ctx.Extra["pointer"] = PlayerCoords.DescribePoint(point, Screen.width, Screen.height);
            ctx.Extra["uiInputRoute"] = UiInputRoute.Describe();
            ctx.Extra["uiUnderPointer"] = PlayerUi.PickAtScreen(point);
        }

        /// <summary>diagnose: probes the UI Toolkit pointer events panels dispatch during the action (uitkReceived); null without diagnose.</summary>
        private static PlayerUi.PointerProbe Probe(Ctx ctx, bool diagnose, Vector2 point)
        {
            if (!diagnose) return null;
            var probe = new PlayerUi.PointerProbe(point);
            // The live list: an action that stops midway (interrupted, released) still reports what arrived until then.
            ctx.Extra["uitkReceived"] = probe.Entries;
            return probe;
        }

        /// <summary>
        /// diagnose: device state one frame after an edge was queued (when the Input System processed it — Queue only
        /// made the virtual device current), the legacy OS cursor and what the EventSystem thinks it is over.
        /// </summary>
        private static void Edge(Ctx ctx, string edge)
        {
            if (!ctx.Extra.TryGetValue("edges", out var list)) ctx.Extra["edges"] = list = new List<object>();
            var d = new Dictionary<string, object>
            {
                { "edge", edge },
                { "frame", Frame },
                { "mouseCurrent", Mouse.current?.name },
                { "pointerCurrent", Pointer.current?.name },
                { "otherMice", InputSystem.devices.OfType<Mouse>().Where(m => m.name != MouseName).Select(m => (object)new Dictionary<string, object>
                    {
                        { "name", m.name },
                        { "position", PlayerArgs.Xy(m.position.ReadValue()) },
                        { "leftPressed", m.leftButton.isPressed }
                    }).ToList() },
                { "pointerOverGameObject", UiInputRoute.PointerOverGameObject() }
            };
#if ENABLE_LEGACY_INPUT_MANAGER
            try
            {
                var cursor = (Vector2)UnityEngine.Input.mousePosition;
                d["legacyCursor"] = PlayerCoords.DescribePoint(cursor, Screen.width, Screen.height);
                d["uiUnderLegacyCursor"] = PlayerUi.PickAtScreen(cursor);
            }
            catch (Exception ex) { d["legacyCursor"] = "unavailable: " + ex.Message; }
#endif
            ((List<object>)list).Add(d);
        }

        private static Func<object> MouseClick(Dictionary<string, object> args, int settle, bool hasPoint, Vector2 point)
        {
            var button = ParseButton(PlayerArgs.Str(args, "button", "left"));
            var clickCount = PlayerArgs.IntStrict(args, "clickCount", 1, 1, 2);
            var hold = PlayerHold.Parse(args, 1);
            var budgetMs = hold.BudgetMs(clickCount, FrameMs);
            CheckBudget(args, budgetMs, clickCount > 1 ? "holdMs × clickCount" : "This mouse hold");
            var diagnose = PlayerArgs.Bool(args, "diagnose", false);
            return () => Sequence("mouse_click", settle, async ctx =>
            {
                ctx.Pointer = true;
                Route(ctx, point);
                using (Probe(ctx, diagnose, point))
                {
                    var mouse = MouseDevice;
                    if (hasPoint || !s_MousePosKnown) await MoveTo(ctx, point);
                    for (var c = 1; c <= clickCount; c++)
                    {
                        if (clickCount > 1) ctx.Gate.Progress = $"click {c} of {clickCount}";
                        SetMouseButton(button, true, (ushort)c, ctx);
                        var watch = ctx.WatchHold("mouse");
                        var n = c;
                        ctx.Cleanup = () => SetMouseButton(button, false, (ushort)n, null);
                        try
                        {
                            await Frames(ctx, 1);
                            ctx.Check($"{button} pressed #{c}", ButtonOf(mouse, button).isPressed);
                            if (diagnose) Edge(ctx, $"{button} down #{c}");
                            await Hold(ctx, hold, watch.PressedMs);
                        }
                        catch (Exception e) when (Stops(e))
                        {
                            ctx.PressStopped(c, watch, e);
                            throw;
                        }
                        ctx.Unwatch();
                        SetMouseButton(button, false, (ushort)c, ctx);
                        ctx.Cleanup = null;
                        ctx.Press(c, watch.PressedMs, watch.PressedFrame);
                        await Frames(ctx, 1);
                        ctx.Check($"{button} released #{c}", !ButtonOf(mouse, button).isPressed);
                        if (diagnose) Edge(ctx, $"{button} up #{c}");
                    }
                }
            }, expectedMs: budgetMs + (long)((1 + clickCount) * FrameMs));
        }

        /// <summary>mouse_down leaves the button held (until mouse_up, release_all or the idle release); mouse_up releases it, after moving when x/y is given.</summary>
        private static Func<object> MouseButtonAction(Dictionary<string, object> args, string action, int settle, bool hasPoint, Vector2 point)
        {
            var button = ParseButton(PlayerArgs.Str(args, "button", "left"));
            var down = action == "mouse_down";
            var diagnose = PlayerArgs.Bool(args, "diagnose", false);
            return () => Sequence(action, settle, async ctx =>
            {
                ctx.Pointer = true;
                // After a takeover broke the hold, moving with the button down would replay the drag: release in place.
                var moveSkipped = !down && hasPoint && s_Takeovers.IsInterrupted("mouse");
                var at = moveSkipped ? s_MousePos : point;
                Route(ctx, at);
                // A press outside the image was refused before the session started; a release there only warns.
                if (!down && !PlayerCoords.OnScreen(at, Screen.width, Screen.height))
                    ctx.Extra["warning"] = $"The release point is outside the {Screen.width}x{Screen.height} game image: the pointer left the window with the button held.";
                using (Probe(ctx, diagnose, at))
                {
                    var mouse = MouseDevice;
                    if (moveSkipped)
                        ctx.Extra["moveSkipped"] = "The hold was broken by a takeover: released where the virtual pointer was, without moving there with the button down.";
                    else if (hasPoint || !s_MousePosKnown) await MoveTo(ctx, point);
                    SetMouseButton(button, down, 1, ctx);
                    await Frames(ctx, 1);
                    ctx.Check(down ? $"{button} pressed" : $"{button} released", ButtonOf(mouse, button).isPressed == down);
                    if (diagnose) Edge(ctx, $"{button} {(down ? "down" : "up")}");
                }
            }, expectedMs: (long)(2 * FrameMs));
        }

        private static Func<object> MouseDrag(Dictionary<string, object> args, int settle, bool hasPoint, Vector2 from)
        {
            if (!PlayerArgs.Has(args, "toX") || !PlayerArgs.Has(args, "toY")) throw new PlayerCommandException("INVALID_ARGS", "mouse_drag needs toX and toY (same space as x/y).");
            if (!PlayerCoords.TryToScreen(PlayerArgs.Dbl(args, "toX", 0), PlayerArgs.Dbl(args, "toY", 0), PlayerArgs.Str(args, "space", "screen"), Screen.width, Screen.height, out var to, out var error))
                throw new PlayerCommandException("INVALID_ARGS", error);
            var button = ParseButton(PlayerArgs.Str(args, "button", "left"));
            var durationMs = PlayerArgs.IntStrict(args, "durationMs", 300, 0, PlayerHold.MaxMs);
            var steps = PlayerArgs.IntStrict(args, "steps", 10, 1, 600);
            var budgetMs = (long)Math.Max(durationMs, (steps + 3) * FrameMs);
            CheckBudget(args, budgetMs, "This drag");
            return () => Sequence("mouse_drag", settle, async ctx =>
            {
                ctx.Pointer = true;
                Route(ctx, from);
                if (!PlayerCoords.OnScreen(to, Screen.width, Screen.height))
                    ctx.Extra["warning"] = $"The drag's end is outside the {Screen.width}x{Screen.height} game image: the pointer leaves the window with the button held.";
                var mouse = MouseDevice;
                await MoveTo(ctx, from);
                SetMouseButton(button, true, 1, ctx);
                var watch = ctx.WatchHold("mouse");
                ctx.Cleanup = () => SetMouseButton(button, false, 1, null);
                try
                {
                    await Frames(ctx, 1);
                    ctx.Check($"{button} pressed", ButtonOf(mouse, button).isPressed);
                    var t0 = ctx.Clock.ElapsedMilliseconds;
                    for (var i = 1; i <= steps; i++)
                    {
                        QueueMouse(Vector2.Lerp(from, to, i / (float)steps), Vector2.zero, ctx);
                        await Frames(ctx, 1);
                        while (ctx.Clock.ElapsedMilliseconds - t0 < durationMs * (long)i / steps) await Frames(ctx, 1);
                    }
                }
                catch (Exception e) when (Stops(e))
                {
                    ctx.PressStopped(1, watch, e);
                    throw;
                }
                ctx.Unwatch();
                var pos = mouse.position.ReadValue();
                ctx.Check("end position", (pos - to).magnitude < 0.6f, PlayerArgs.Xy(pos));
                ctx.Check($"{button} held to the end", ButtonOf(mouse, button).isPressed);
                SetMouseButton(button, false, 1, ctx);
                ctx.Cleanup = null;
                ctx.Press(1, watch.PressedMs, watch.PressedFrame);
                await Frames(ctx, 1);
                ctx.Check($"{button} released", !ButtonOf(mouse, button).isPressed);
            }, expectedMs: budgetMs + (long)(2 * FrameMs));
        }

        private static Func<object> Scroll(Dictionary<string, object> args, int settle, Vector2 point)
        {
            var delta = new Vector2((float)PlayerArgs.Dbl(args, "deltaX", 0), (float)PlayerArgs.Dbl(args, "deltaY", 0));
            if (delta == Vector2.zero) throw new PlayerCommandException("INVALID_ARGS", "scroll needs deltaY and/or deltaX (a Windows wheel notch is 120).");
            var diagnose = PlayerArgs.Bool(args, "diagnose", false);
            return () => Sequence("scroll", settle, async ctx =>
            {
                ctx.Pointer = true;
                Route(ctx, point);
                using (Probe(ctx, diagnose, point))
                {
                    QueueMouse(point, delta, ctx);
                    await Frames(ctx, 1);
                    var read = MouseDevice.scroll.ReadValue();
                    var ok = (delta.y == 0 || Math.Sign(read.y) == Math.Sign(delta.y)) && (delta.x == 0 || Math.Sign(read.x) == Math.Sign(delta.x));
                    ctx.Check("scroll", ok, PlayerArgs.Xy(read));
                    if (diagnose) Edge(ctx, "scroll");
                }
            }, expectedMs: (long)FrameMs);
        }

        private static async Task<object> ReleaseAllAsync(bool removeDevices)
        {
            // Calls still running end at their next frame (INPUT_RELEASED) and hold no device from now on.
            ReleaseSession("release_all", queued: true);
            var startFrame = Frame;
            var released = 0;
            // Holds broken by a takeover since an earlier call: released now, and reported.
            var broken = s_Takeovers.Interrupted();
            Dictionary<string, object> restored;
            // Until it answers, release_all holds both devices: a call in its release frame would press on devices it removes.
            var gate = s_Gate.Enter("release_all", InputCallGate.All, Frame, NowMs, (long)FrameMs);
            gate.Phase = InputCallGate.ReleasingPhase;
            try
            {
                if (s_Keyboard != null || s_Mouse != null || s_Gamepad != null)
                {
                    released = QueueRelease(null);
                    // One frame so the game sees the release before the devices disappear.
                    await PlayerBridge.WaitFrames(1);
                }
                s_Takeovers.ReleasedAll();
                if (removeDevices) restored = Restore();
                else
                {
                    // The devices stay (the idle release removes them later); everything else the session changed ends now.
                    restored = new Dictionary<string, object>();
                    if (Gamepad.current == s_Gamepad) RestoreGamepadCurrent();
                    EndIsolation(restored);
                    RestoreBackground(restored);
                    ResetSessionSettings();
                    ScheduleGateRestore(restored);
                }
            }
            finally { s_Gate.Exit(gate); }
            var result = Describe();
            result["ok"] = broken.Count == 0;
            result["action"] = "release_all";
            result["released"] = released;
            foreach (var kv in restored) result[kv.Key] = kv.Value;
            result["frames"] = Frame - startFrame;
            if (broken.Count > 0)
            {
                result["outcome"] = "interrupted";
                result["code"] = "INPUT_INTERRUPTED";
                result["takeovers"] = broken.Select(t => (object)t.Json()).ToList();
                result["error"] = $"{Takers(broken)} became current while virtual input was held from an earlier call: game code reading Keyboard.current / Mouse.current saw that gesture end early. Everything is released now; nothing was replayed.";
            }
            return result;
        }

        // ─── Reporting ─────────────────────────────────────────────────

        private static object Status()
        {
            var d = Describe();
            d["ok"] = true;
            d["action"] = "status";
#if ENABLE_INPUT_SYSTEM && ENABLE_LEGACY_INPUT_MANAGER
            d["activeInputHandling"] = "Both";
#elif ENABLE_INPUT_SYSTEM
            d["activeInputHandling"] = "InputSystem";
#else
            d["activeInputHandling"] = "InputManager (old) — the Input System does not run";
#endif
            d["sessionActive"] = SessionActive;
            d["focusedControl"] = PlayerUi.FocusedPath();
            d["uiInputRoute"] = UiInputRoute.Describe();
            if (s_MousePosKnown) d["uiUnderPointer"] = PlayerUi.PickAtScreen(s_MousePos);
            return d;
        }

        /// <summary>status after exclusive:true parked or handed over the virtual pointer: answered once the input update processed it.</summary>
        private static async Task<object> StatusAfterUpdate()
        {
            await PlayerBridge.WaitFrames(1);
            return Status();
        }

        private static List<object> Pressed(InputDevice dev)
        {
            var list = new List<object>();
            try
            {
                if (dev is Keyboard kb)
                {
                    foreach (var k in kb.allKeys)
                        if (k != null && k.isPressed && list.Count < 16) list.Add(k.keyCode.ToString());
                }
                else if (dev is Mouse m)
                {
                    foreach (MouseButton b in Enum.GetValues(typeof(MouseButton)))
                        if (ButtonOf(m, b).isPressed) list.Add(b.ToString());
                }
                else if (dev is Gamepad pad)
                {
                    foreach (var b in pad.allControls.OfType<ButtonControl>())
                        if (b.isPressed) list.Add(b.name);
                }
                else if (dev is Pointer p && p.press.isPressed) list.Add("press");
            }
            catch { }
            return list;
        }

        private static Dictionary<string, object> Describe()
        {
            var settings = InputSystem.settings;
            var buttons = new List<object>();
            foreach (MouseButton b in Enum.GetValues(typeof(MouseButton)))
                if ((s_MouseButtons & (1 << (int)b)) != 0) buttons.Add(b.ToString());
            var takeovers = s_Takeovers.Since(s_ReportedTakeoverSeq).Select(t => (object)t.Json()).ToList();
            s_ReportedTakeoverSeq = s_Takeovers.Seq;
            var d = new Dictionary<string, object>
            {
                { "held", new Dictionary<string, object>
                    {
                        { "gamepad", GamepadSnapshot() },
                        { "keys", s_Keys.OrderBy(k => k).Select(k => (object)k.ToString()).ToList() },
                        { "mouseButtons", buttons },
                        { "mousePosition", s_MousePosKnown ? PlayerArgs.Xy(s_MousePos) : null }
                    }
                },
                // Physical devices too, read from their own controls (reading does not make a device current).
                { "devices", InputSystem.devices.Where(dev => KindOf(dev) != null).Select(dev =>
                    {
                        var info = new Dictionary<string, object>
                        {
                            { "id", dev.deviceId },
                            { "name", dev.name },
                            { "layout", dev.layout },
                            { "kind", KindOf(dev) },
                            { "virtual", IsVirtual(dev) },
                            { "native", dev.native },
                            { "enabled", dev.enabled },
                            { "current", (dev is Gamepad && Gamepad.current == dev) || (dev is Keyboard && Keyboard.current == dev) || (dev is Mouse && Mouse.current == dev) || (dev is Pointer && !(dev is Mouse) && Pointer.current == dev) },
                            { "pressed", Pressed(dev) }
                        };
                        if (dev is Pointer p) try { info["position"] = PlayerArgs.Xy(p.position.ReadValue()); } catch { }
                        return (object)info;
                    }).ToList()
                },
                { "ownership", new Dictionary<string, object>
                    {
                        { "keyboard", Keyboard.current?.name },
                        { "mouse", Mouse.current?.name },
                        { "pointer", Pointer.current?.name },
                        { "gamepad", Gamepad.current?.name },
                        { "virtualKeyboardCurrent", s_Keyboard != null && s_Keyboard.added && Keyboard.current == s_Keyboard },
                        { "virtualMouseCurrent", s_Mouse != null && s_Mouse.added && Mouse.current == s_Mouse }
                    }
                },
                { "takeoversSinceLastCall", takeovers },
                // Holds broken by a takeover and still held: calls that press or move are refused until released.
                { "interrupted", s_Takeovers.Interrupted().Select(t => (object)t.Json()).ToList() },
                // Calls still holding or sequencing input: another call on their device is refused (INPUT_BUSY).
                { "runningCalls", s_Gate.Running.Select(c => (object)c.Json(Frame, NowMs)).ToList() },
                { "isolation", new Dictionary<string, object>
                    {
                        { "active", s_Isolation.Active },
                        { "disabled", s_Isolation.Disabled.Select(x => (object)x.Json()).ToList() },
                        { "skippedAlreadyDisabled", s_Isolation.SkippedAlreadyDisabled.Select(x => (object)x.Json()).ToList() },
                        { "skippedSoftware", s_Isolation.SkippedSoftware.Select(x => (object)x.Json()).ToList() },
                        { "neutralPointer", s_NeutralPointer.HasValue ? PlayerArgs.Xy(s_NeutralPointer.Value) : null },
                        { "scope", "Input System devices only: legacy UnityEngine.Input (and a StandaloneInputModule) keeps reading the OS" }
                    }
                },
                { "backgroundBehavior", new Dictionary<string, object>
                    {
                        { "current", settings != null ? settings.backgroundBehavior.ToString() : null },
                        { "original", s_Overridden ? s_OrigBackground.ToString() : settings != null ? settings.backgroundBehavior.ToString() : null },
                        { "overridden", s_Overridden }
                    }
                },
                { "updateMode", settings != null ? settings.updateMode.ToString() : null },
                { "focus", new Dictionary<string, object> { { "appFocused", Application.isFocused }, { "runInBackground", Application.runInBackground } } },
                { "uiRoute", UiRoute.Describe() },
                { "releaseAfterMs", s_ReleaseAfterMs },
                { "idleMs", SessionActive ? (object)(long)((Time.realtimeSinceStartup - s_LastActivity) * 1000) : null },
                { "lastAutoRelease", s_LastAutoRelease }
            };
            // Input a virtual device held when game code removed it, no longer held (DropRemoved): reported once.
            if (s_RemovedWhileHeld.Count > 0)
            {
                d["removedWhileHeld"] = s_RemovedWhileHeld.ToList();
                s_RemovedWhileHeld.Clear();
            }
            return d;
        }
        /// <summary>The takeover log (tests).</summary>
        internal static InputTakeoverLog TakeoverLog => s_Takeovers;

        /// <summary>The frame a test runs a call in, frame by frame (edit mode advances no frame); null: Time.frameCount (tests).</summary>
        internal static int? TestFrame;

        /// <summary>A key name's Key value (tests).</summary>
        internal static int KeyValue(string name) => (int)ResolveKey(name);

        /// <summary>Starts a session and replaces the held set as one keys_set step does, without its frames (tests).</summary>
        internal static HeldKeySet.Change ReplaceHeldKeys(IEnumerable<int> keys, out int eventsQueued)
        {
            Activate();
            var ctx = new Ctx { Generation = s_Generation };
            var change = ReplaceKeys(keys, ctx);
            eventsQueued = ctx.Events;
            return change;
        }

        /// <summary>What the virtual keyboard reads as pressed; empty without one (tests).</summary>
        internal static List<int> VirtualKeysPressed() => s_Keyboard != null && s_Keyboard.added ? PressedKeys(s_Keyboard) : new List<int>();

        /// <summary>Ends the session as a bridge stop does: held input released, devices removed, settings restored (tests).</summary>
        internal static void EndSession() => OnStopping();
#else
        public static bool Available => false;

        internal static void ResetSessionSettings() { }
        internal static int ReleaseAfterMs => DefaultReleaseAfterMs;
        internal static InputTakeoverLog TakeoverLog { get; } = new InputTakeoverLog();
        internal static int KeyValue(string name) => throw new NotSupportedException("No Input System package.");
        internal static HeldKeySet.Change ReplaceHeldKeys(IEnumerable<int> keys, out int eventsQueued) => throw new NotSupportedException("No Input System package.");
        internal static List<int> VirtualKeysPressed() => new List<int>();
        internal static void EndSession() { }

        public static object Run(Dictionary<string, object> args) => PlayerArgs.Error("NOT_SUPPORTED",
            "player_input needs the Input System package (com.unity.inputsystem 1.7+), which this build does not include.",
            "Install com.unity.inputsystem and set Active Input Handling to 'Input System Package (New)' or 'Both', or expose a project [MCPPlayerCommand].");
#endif
    }
}
