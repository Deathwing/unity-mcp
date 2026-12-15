// InputTools — `simulate_input`: keyboard / mouse / touch / gamepad input
// injected into the Input System during play mode, plus input recording and
// replay. See InputSimulator for the engine (virtual devices, frame-exact
// sequences, Game-view focus routing) and InputHandlingInfo for what the
// project's input stack lets simulated input reach.
//
// Every injecting action is a sequence that ends with a one-frame "settle"
// step, so the call returns only after the game has PROCESSED the last event
// (settleFrames:0 opts out): `simulate_input key_down` followed by a read or
// wait_for is deterministic. The handler returns Task<object> — the main
// thread keeps running frames while it waits; detach:true / unity_cancel
// work as for any long tool call (cancel releases whatever the action held).

#if UNITY_MCP_HAS_INPUTSYSTEM && UNITY_6000_0_OR_NEWER
#define UNITY_MCP_INPUT_SIM
#endif

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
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
    internal static class InputTools
    {
        public const string PlayModeRequiredCode = "PLAY_MODE_REQUIRED";
        public const string EditorPausedCode = "EDITOR_PAUSED";
        public const string SimulationFailedCode = "INPUT_SIMULATION_FAILED";

        public const int MaxHoldMs = 60000;
        public const int MaxHoldFrames = 3600;
        public const int MaxSteps = 600;
        public const int MaxTextLength = 2000;

        internal const string TargetSchema = @"{ ""type"": [""string"", ""number"", ""object""], ""description"": ""Object handle aimed at instead of x/y (globalId, '/Root/Child' path, instanceId or name): the center of its visible screen rect."" }";

        public static readonly string[] Actions =
        {
            "status", "list_devices", "key_down", "key_up", "key_press", "combo", "type_text",
            "mouse_move", "mouse_click", "mouse_drag", "scroll", "touch_tap", "touch_swipe", "gamepad",
            "release_all", "record_start", "record_stop", "replay"
        };

        [MCPTool("simulate_input", Tags = new[] { "playtest/input" },
            Description = "Replay or send input. Play Mode, new Input System only. No Game View focus needed. Cancel detached actions with unity_cancel to release inputs.",
            Details = "Simulate keyboard, mouse, touch and gamepad input in PLAY MODE through the Input System (com.unity.inputsystem). Game code reading Keyboard.current / Mouse.current / InputAction / PlayerInput / InputSystemUIInputModule sees it as hardware input, even with the Game view unfocused. " +
                "Legacy UnityEngine.Input cannot be injected (action status says what works). Timed actions advance over real frames and support detach:true and unity_cancel (cancel releases what was held). " +
                "Aim with x/y in `space` or at `target`. record_start/record_stop/replay handle .inputtrace files. Pair with wait_for, camera_capture source:\"screen\" and read_console." + "\n\n" +
                "Legacy UnityEngine.Input (Input.GetKey, StandaloneInputModule, OnMouseDown) can NOT be injected: action status reports the project's Active Input Handling and what works. Virtual devices named UnityMCP* are added on first use and removed when play mode exits. Every injecting action returns after the game processed its last event (one 'settle' frame); timed actions (holdFrames/holdMs, drags, swipes, typing) advance over real frames without blocking the editor. " +
                "Coordinates: x/y in `space` screen (pixels, origin bottom-left — Input.mousePosition), image (pixels, origin top-left — the PNG of camera_capture source:\"screen\"), or viewport (0–1); or aim at `target` (GameObject handle → center of the visible part of its screen rect: uGUI objects use their RectTransform rect, 3D objects their renderer/collider bounds through the main camera; see ui_interact screen_rect). " +
                "Results: {ok, action, frames, startFrame, endFrame, durationMs, eventsQueued, routing, held:{keys, mouseButtons, mousePosition, touches, gamepad}, pointer?, ui? (uGUI object under the pointer and who receives the click)}. record_start/record_stop capture ALL Input System events (real devices too) to an .inputtrace file; replay plays one back onto the virtual devices with the recorded timing. " +
                "Actions: status (default; works in edit mode): input handling, devices, held state. list_devices: every Input System device. key_down/key_up: press or release `key`/`keys` and leave them. key_press: down, hold holdFrames (default 2) / holdMs, up. combo: press `keys` in order one frame apart (e.g. [\"ctrl\",\"s\"]), hold, release in reverse. type_text: `text` as key presses + text events (US layout). mouse_move: move to x/y|target (durationMs > 0 interpolates over `steps`). mouse_click: move, press `button`, release (clickCount 2 = double click). mouse_drag: press at x/y|target, move to toX/toY|toTarget over durationMs/steps, release. scroll: deltaY/deltaX at x/y|target or the current pointer. touch_tap / touch_swipe: like click / drag with a touch. gamepad: `button` (press|down|up), or `stick` left|right with x/y (-1..1), or `trigger` left|right with value 0..1. release_all: cancel running actions, release everything, end the focus override (removeDevices:true also drops the virtual devices). record_start / record_stop {path} / replay {path}: Input System event traces. " +
                "Key names ignore case. Try leftCtrl, f5, digit1 or upArrow, or aliases ctrl, enter, esc, up and 1. Gamepad buttons include South/East/West/North (a/b/x/y), DpadUp/Down/Left/Right, LeftShoulder/RightShoulder (lb/rb), LeftTrigger/RightTrigger (lt/rt), LeftStick/RightStick (l3/r3), Start and Select. " +
                "type_text: each mappable US-layout character is a key press (Shift added for capitals/symbols) plus a text event (Keyboard.onTextInput); others are text events only.")]
        [MCPParam("action", EnumValues = new[] { "status", "list_devices", "key_down", "key_up", "key_press", "combo", "type_text", "mouse_move", "mouse_click", "mouse_drag", "scroll", "touch_tap", "touch_swipe", "gamepad", "release_all", "record_start", "record_stop", "replay" },
            Description = "Default status works in Edit Mode")]
        [MCPParam("key", Description = "Key name or alias, e.g. leftCtrl, esc")]
        [MCPParam("keys", Type = "array", ItemType = "string", Description = "Combo chord in order, otherwise simultaneous")]
        [MCPParam("text", Description = "US layout. Use ui_interact set_text for uGUI/TMP fields")]
        [MCPParam("x", Type = "number", Description = "Pointer/touch start or stick -1..1")]
        [MCPParam("y", Type = "number", Description = "Pointer/touch start or stick -1..1 (+1 up)")]
        [MCPParam("space", EnumValues = new[] { "screen", "image", "viewport" }, Description = "Screen px bottom-left, image px top-left, viewport 0..1")]
        [MCPParam("target", Type = "object", JsonSchema = TargetSchema)]
        [MCPParam("toX", Type = "number", Description = "Drag/swipe end")]
        [MCPParam("toY", Type = "number", Description = "Drag/swipe end")]
        [MCPParam("toTarget", Type = "object", JsonSchema = @"{ ""type"": [""string"", ""number"", ""object""], ""description"": ""End of mouse_drag / touch_swipe as an object handle (instead of toX/toY)."" }")]
        [MCPParam("button", Description = "Mouse left/right/middle/back/forward or gamepad button e.g. South, DpadUp, lb")]
        [MCPParam("clickCount", Type = "number", Description = "1 or 2")]
        [MCPParam("holdFrames", Type = "number", Description = "Keys 2, clicks/taps 1, max 3600")]
        [MCPParam("holdMs", Type = "number", Description = "Minimum alongside holdFrames, max 60000. Omit to keep stick/trigger set.")]
        [MCPParam("durationMs", Type = "number", Description = "Travel ms (drag/swipe 300) or gamepad holdMs")]
        [MCPParam("steps", Type = "number", Description = "Move/drag/swipe steps (10, max 600)")]
        [MCPParam("deltaX", Type = "number", Description = "Raw horizontal scroll")]
        [MCPParam("deltaY", Type = "number", Description = "Raw vertical scroll (+up)")]
        [MCPParam("stick", EnumValues = new[] { "left", "right" }, Description = "Gamepad x/y")]
        [MCPParam("trigger", EnumValues = new[] { "left", "right" }, Description = "Gamepad value")]
        [MCPParam("value", Type = "number", Description = "Trigger 0..1")]
        [MCPParam("mode", EnumValues = new[] { "press", "down", "up" }, Description = "Gamepad press, down holds, up resets")]
        [MCPParam("touchId", Type = "number", Description = "Finger (1). Distinct IDs for simultaneous touches.")]
        [MCPParam("intervalMs", Type = "number", Description = "Extra delay per character (0)")]
        [MCPParam("settleFrames", Type = "number", Description = "After last event (1, 0 returns on queue)")]
        [MCPParam("removeDevices", Type = "boolean", Description = "release_all also removes virtual devices")]
        [MCPParam("device", EnumValues = new[] { "all", "keyboard", "mouse", "touchscreen", "gamepad" }, Description = "Record all including hardware (default) or one virtual device")]
        [MCPParam("path", Description = "Record/replay .inputtrace path (absolute or project-relative, default Temp/UnityMCP/InputTraces)")]
        [MCPParam("frameByFrame", Type = "boolean", Description = "Replay one frame per player frame instead of timestamps")]
        internal static object SimulateInput(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action", "status");
            if (action == "status") return Status();
            if (action == "list_devices") return ListDevices();

            if (!InputHandlingInfo.CanSimulate(out var reason, out var suggestion))
                return ToolError.Make(ToolErrorCodes.NotSupported, reason, suggestion, false,
                    new Dictionary<string, object> { { "inputHandling", InputHandlingInfo.Describe() } });

#if UNITY_MCP_INPUT_SIM
            if (!EditorApplication.isPlaying)
                return ToolError.Make(PlayModeRequiredCode,
                    $"simulate_input {action} needs play mode: input is injected into the running game (virtual devices exist only while playing).",
                    "Enter play mode first (manage_editor {action:\"play\"}, then wait_for UnityEditor.EditorApplication.isPlaying equals true). status and list_devices work in edit mode.",
                    false);
            if (EditorApplication.isPaused)
                return ToolError.Make(EditorPausedCode,
                    "Play mode is paused: no frames run, so simulated input would never be processed.",
                    "Unpause (manage_editor {action:\"pause\"} toggles) or advance frames with manage_editor step.", false);
            try
            {
                return Dispatch(action, args);
            }
            catch (Exception ex)
            {
                return ToolError.Make(SimulationFailedCode, $"simulate_input {action} threw {ex.GetType().Name}: {ex.Message}", null, false);
            }
#else
            return ToolError.NotSupported("simulate_input requires Unity 6 and the Input System package.");
#endif
        }

        // ─── status / list_devices (edit mode OK) ──────────────────────

        private static object Status()
        {
            var size = ScreenGeometry.GetScreenSize(out var sizeSource);
            var d = new Dictionary<string, object>
            {
                { "inputHandling", InputHandlingInfo.Describe() },
                { "playing", EditorApplication.isPlaying },
                { "paused", EditorApplication.isPaused },
                { "screen", new Dictionary<string, object> { { "width", (long)size.x }, { "height", (long)size.y }, { "source", sizeSource } } },
                { "coordinateSpaces", "screen = pixels, origin bottom-left (default); image = pixels, origin top-left (camera_capture source:\"screen\" PNG); viewport = 0–1, origin bottom-left." }
            };
#if UNITY_MCP_INPUT_SIM
            d["routing"] = InputSimulator.Routing;
            d["uitkRouting"] = UitkRuntimeFocus.State;
            d["routingNote"] = "Simulated keyboard/pointer events are routed to the game even when the Game view is unfocused (editorEventPassthrough on Input System 1.19+, otherwise a temporary InputSettings override restored on release_all / play-mode exit). uitkRouting: UI Toolkit's own runtime event system (scenes without an EventSystem) ignores input while the editor is unfocused; that gate is lifted for the same span.";
            d["held"] = InputSimulator.DescribeHeld();
            d["ownership"] = InputSimulator.DescribeOwnership();
            d["running"] = InputSimulator.Running.Select(s => (object)new Dictionary<string, object>
            {
                { "id", s.Id }, { "action", s.Action }, { "step", (long)s.Index }, { "steps", (long)s.Steps.Count }
            }).ToList();
            d["virtualDevices"] = InputSystem.devices.Where(InputSimulator.IsVirtual).Select(x => (object)InputSimulator.DescribeDevice(x)).ToList();
            d["recording"] = InputSimulator.IsRecording;
            var settings = InputSimulator.DescribeSettings();
            if (settings != null) d["inputSettings"] = settings;
            d["playerInputUpdates"] = InputSimulator.PlayerUpdates;
#endif
            return d;
        }

        private static object ListDevices()
        {
#if UNITY_MCP_INPUT_SIM
            return new Dictionary<string, object>
            {
                { "devices", InputSystem.devices.Select(x => (object)InputSimulator.DescribeDevice(x)).ToList() },
                { "current", new Dictionary<string, object>
                    {
                        { "keyboard", Keyboard.current?.name }, { "mouse", Mouse.current?.name },
                        { "touchscreen", Touchscreen.current?.name }, { "gamepad", Gamepad.current?.name }
                    }
                },
                { "inputHandling", InputHandlingInfo.Describe() }
            };
#else
            InputHandlingInfo.CanSimulate(out var reason, out var suggestion);
            return ToolError.Make(ToolErrorCodes.NotSupported, reason ?? "Input System devices are unavailable.", suggestion, false,
                new Dictionary<string, object> { { "inputHandling", InputHandlingInfo.Describe() } });
#endif
        }

#if UNITY_MCP_INPUT_SIM
        // ─── Dispatch ──────────────────────────────────────────────────

        private static object Dispatch(string action, Dictionary<string, object> args)
        {
            switch (action)
            {
                case "key_down": return KeyAction(args, "key_down");
                case "key_up": return KeyAction(args, "key_up");
                case "key_press": return KeyAction(args, "key_press");
                case "combo": return Combo(args);
                case "type_text": return TypeText(args);
                case "mouse_move": return MouseMove(args);
                case "mouse_click": return MouseClick(args);
                case "mouse_drag": return PointerDrag(args, touch: false);
                case "scroll": return Scroll(args);
                case "touch_tap": return TouchTap(args);
                case "touch_swipe": return PointerDrag(args, touch: true);
                case "gamepad": return GamepadAction(args);
                case "release_all": return ReleaseAll(args);
                case "record_start": return RecordStart(args);
                case "record_stop": return RecordStop(args);
                case "replay": return Replay(args);
                default:
                    var s = StringSuggest.Closest(action, Actions);
                    return ToolError.InvalidArgs($"Unknown action '{action}'.", null, s != null ? $"Did you mean '{s}'?" : "See the action enum.");
            }
        }

        // ─── Argument helpers ──────────────────────────────────────────

        private static bool TryKeys(Dictionary<string, object> args, bool allowSingle, out List<Key> keys, out Dictionary<string, object> error)
        {
            keys = new List<Key>();
            error = null;
            var names = new List<string>();
            if (args.TryGetValue("keys", out var raw) && raw is List<object> list)
                names.AddRange(list.Where(o => o != null).Select(o => o.ToString()));
            else if (args.TryGetValue("keys", out var rawStr) && rawStr is string ks && ks.Length > 0)
                names.AddRange(ks.Split(new[] { '+', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
            if (allowSingle)
            {
                var single = ToolRegistry.GetString(args, "key");
                if (!string.IsNullOrEmpty(single))
                {
                    // "ctrl+s" is a convenient chord spelling; a lone "+" is the key itself.
                    if (single.Length > 1 && single.Contains("+")) names.AddRange(single.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
                    else names.Add(single);
                }
            }
            if (names.Count == 0)
            {
                error = ToolError.InvalidArgs("No key given.", null, "Pass key (e.g. \"space\") or keys (e.g. [\"leftCtrl\",\"s\"]).");
                return false;
            }
            var enumNames = Enum.GetNames(typeof(Key));
            var problems = new List<object>();
            foreach (var n in names)
            {
                var canonical = InputKeyNames.ResolveKey(n, enumNames, out var didYouMean);
                if (canonical == null || !Enum.TryParse(canonical, true, out Key k) || k == Key.None)
                {
                    var p = new Dictionary<string, object> { { "kind", "unknownKey" }, { "name", "key" }, { "given", n }, { "message", $"Unknown key '{n}'{(didYouMean != null ? $"; did you mean '{didYouMean}'?" : ".")}" } };
                    if (didYouMean != null) p["didYouMean"] = didYouMean;
                    problems.Add(p);
                    continue;
                }
                if (!keys.Contains(k)) keys.Add(k);
            }
            if (problems.Count > 0)
            {
                var first = (Dictionary<string, object>)problems[0];
                error = ToolError.InvalidArgs(string.Join(" ", problems.Cast<Dictionary<string, object>>().Select(p => p["message"])), problems,
                    "Use Input System Key names (space, enter, leftCtrl, a, digit1, f5, upArrow …) or the aliases ctrl/shift/alt/cmd/esc/up/down/left/right.");
                if (first.TryGetValue("didYouMean", out var dym)) error["didYouMean"] = dym;
                return false;
            }
            return true;
        }

        private static int ReadInt(Dictionary<string, object> args, string key, int fallback, int min, int max)
        {
            if (!args.ContainsKey(key) || args[key] == null) return fallback;
            var v = ToolRegistry.GetFloat(args, key, fallback);
            return (int)Math.Round(Mathf.Clamp(v, min, max));
        }

        private static bool Has(Dictionary<string, object> args, string key) => args.TryGetValue(key, out var v) && v != null;

        private static void ReadHold(Dictionary<string, object> args, int defaultFrames, out int frames, out double ms)
        {
            ms = Has(args, "holdMs") ? Mathf.Clamp(ToolRegistry.GetFloat(args, "holdMs"), 0, MaxHoldMs) : 0;
            frames = Has(args, "holdFrames") ? ReadInt(args, "holdFrames", defaultFrames, 1, MaxHoldFrames) : (ms > 0 ? 1 : defaultFrames);
        }

        private static int Settle(Dictionary<string, object> args) => ReadInt(args, "settleFrames", 1, 0, 600);

        private static bool TryPoint(Dictionary<string, object> args, string xKey, string yKey, string targetKey, bool allowCurrentMouse,
            out Vector2 screen, out Dictionary<string, object> targetInfo, out Dictionary<string, object> error)
        {
            screen = default;
            targetInfo = null;
            error = null;
            var size = ScreenGeometry.GetScreenSize(out _);

            if (Has(args, targetKey))
            {
                var handle = ObjectRefResolver.ParseHandle(args[targetKey]);
                var obj = ObjectRefResolver.Resolve(handle, out var why);
                var go = obj as GameObject ?? (obj as Component)?.gameObject;
                if (go == null)
                {
                    error = ToolError.NotFound($"{targetKey} '{handle}'", new[] { handle + (why != null ? $" ({why})" : "") },
                        "Use ui_interact find_elements or find_scene_objects to get a handle, or pass x/y.");
                    return false;
                }
                // uGUI targets: aim where a click really reaches them (an uncovered part when the center is covered).
                if (UiHitTester.TryReceivingPoint(go, out var receiving, out var centerBlocked))
                {
                    screen = receiving;
                    targetInfo = ObjectRefResolver.Describe(go);
                    if (centerBlocked) targetInfo["aimNote"] = "The target's center is covered; aimed at an uncovered part of it.";
                    return true;
                }
                if (!ScreenGeometry.TryGetAimPoint(go, out screen, out var aimError))
                {
                    error = ToolError.Make("TARGET_NOT_ON_SCREEN", aimError, "Check ui_interact screen_rect for the target, move the camera, or pass x/y.", false);
                    return false;
                }
                targetInfo = ObjectRefResolver.Describe(go);
                return true;
            }

            if (Has(args, xKey) || Has(args, yKey))
            {
                if (!Has(args, xKey) || !Has(args, yKey))
                {
                    error = ToolError.InvalidArgs($"Pass both {xKey} and {yKey}.");
                    return false;
                }
                if (!ScreenCoords.TryParseSpace(ToolRegistry.GetString(args, "space", "screen"), out var space, out var spaceError))
                {
                    error = ToolError.InvalidArgs(spaceError);
                    return false;
                }
                var p = new Vector2(ToolRegistry.GetFloat(args, xKey), ToolRegistry.GetFloat(args, yKey));
                screen = ScreenCoords.ToScreen(p, space, size.x, size.y);
                return true;
            }

            if (allowCurrentMouse && InputSimulator.MousePositionKnown)
            {
                screen = InputSimulator.MousePosition;
                return true;
            }
            error = ToolError.InvalidArgs($"No position: pass {xKey}/{yKey} (with space) or {targetKey}.", null,
                "Coordinates come from ui_interact find_elements / screen_rect, or straight off a camera_capture source:\"screen\" image with space:\"image\".");
            return false;
        }

        // ─── Sequence runner ───────────────────────────────────────────

        private static object Run(InputSequence seq, Dictionary<string, object> args)
        {
            var settle = Settle(args);
            if (settle > 0) seq.Then(settle, 0, "settle", null);
            if (!InputSimulator.TryStart(seq, out var error)) return error;
            return CompleteAsync(seq, McpCancellation.Token);
        }

        private static async Task<object> CompleteAsync(InputSequence seq, CancellationToken ct)
        {
            await InputSimulator.AwaitAsync(seq, ct);
            return Shape(seq);
        }

        private static Dictionary<string, object> Shape(InputSequence seq)
        {
            var frames = seq.EndUpdate >= 0 ? seq.EndUpdate - seq.StartUpdate : InputSimulator.PlayerUpdates - seq.StartUpdate;
            var d = new Dictionary<string, object>
            {
                { "ok", seq.State == "completed" },
                { "state", seq.State },
                { "action", seq.Action },
                { "frames", frames },
                { "startFrame", (long)seq.StartFrame },
                { "endFrame", (long)(seq.EndFrame >= 0 ? seq.EndFrame : Time.frameCount) },
                { "durationMs", (long)seq.Clock.Elapsed.TotalMilliseconds },
                { "eventsQueued", (long)seq.EventsQueued },
                { "stepsCompleted", (long)seq.Index },
                { "steps", (long)seq.Steps.Count },
                { "routing", InputSimulator.Routing },
                { "uitkRouting", UitkRuntimeFocus.State },
                { "held", InputSimulator.DescribeHeld() },
                { "ownership", InputSimulator.DescribeOwnership() }
            };
            foreach (var kv in seq.Extra) d[kv.Key] = kv.Value;
            var takeovers = InputSimulator.TakeoversSince(seq.TakeoverSeq, heldOnly: true);
            if (takeovers.Count > 0)
            {
                d["takeovers"] = takeovers;
                d["ownershipWarning"] = "A physical device became Keyboard.current / Mouse.current while simulated input was held: game code reading .current saw the input end there (nothing was replayed).";
            }
            if (seq.State == "canceled")
            {
                d["canceled"] = true;
                d["note"] = "Canceled: everything this action pressed was released.";
                return d;
            }
            if (seq.State == "failed")
            {
                var suggestion = seq.Error != null && seq.Error.Contains("paused")
                    ? "Unpause play mode and retry."
                    : seq.Error != null && seq.Error.Contains("frames")
                        ? "Make sure play mode is running (not paused) and the editor is not throttled; manage_editor get_state shows the state."
                        : "Check simulate_input status and read_console.";
                return ToolError.Make(SimulationFailedCode, seq.Error ?? "input simulation failed", suggestion, false, d);
            }
            return d;
        }

        /// <param name="press">A press point (click, tap, drag start): off the Game view it warns, as no player could press there (still sent; a drag's end may leave the view).</param>
        private static void AddPointerInfo(InputSequence seq, Vector2 screen, Dictionary<string, object> targetInfo, string key = "pointer", bool press = false)
        {
            var size = ScreenGeometry.GetScreenSize(out _);
            seq.Extra[key] = ScreenCoords.DescribePoint(screen, size.x, size.y);
            if (targetInfo != null) seq.Extra[key == "pointer" ? "target" : key + "Target"] = targetInfo;
            if (press && !ScreenCoords.IsOnScreen(screen, size.x, size.y))
                seq.Extra["warning"] = FormattableString.Invariant($"The press point ({screen.x:0.#}, {screen.y:0.#}) is outside the {size.x:0}x{size.y:0} Game view, where no player could press; the game may still react (a camera ray extrapolates past the view), so do not count it as a reachable click.");
        }

        // ─── Keyboard ──────────────────────────────────────────────────

        private static object KeyAction(Dictionary<string, object> args, string action)
        {
            if (!TryKeys(args, true, out var keys, out var error)) return error;
            var seq = new InputSequence { Action = action };
            seq.Extra["keys"] = keys.Select(k => (object)k.ToString()).ToList();
            switch (action)
            {
                case "key_down":
                    seq.Then(0, 0, "down", () => InputSimulator.SetKeys(keys, true, seq));
                    break;
                case "key_up":
                    seq.Then(0, 0, "up", () => InputSimulator.SetKeys(keys, false, seq));
                    break;
                default:
                    ReadHold(args, 2, out var frames, out var ms);
                    seq.Then(0, 0, "down", () => InputSimulator.SetKeys(keys, true, seq));
                    seq.Then(frames, ms, "up", () => InputSimulator.SetKeys(keys, false, seq));
                    seq.Cleanup = () => InputSimulator.SetKeys(keys, false, null);
                    seq.Extra["holdFrames"] = (long)frames;
                    if (ms > 0) seq.Extra["holdMs"] = ms;
                    break;
            }
            return Run(seq, args);
        }

        private static object Combo(Dictionary<string, object> args)
        {
            if (!TryKeys(args, true, out var keys, out var error)) return error;
            ReadHold(args, 2, out var frames, out var ms);
            var seq = new InputSequence { Action = "combo" };
            seq.Extra["keys"] = keys.Select(k => (object)k.ToString()).ToList();
            for (var i = 0; i < keys.Count; i++)
            {
                var k = keys[i];
                seq.Then(i == 0 ? 0 : 1, 0, "down " + k, () => InputSimulator.SetKeys(new[] { k }, true, seq));
            }
            for (var i = keys.Count - 1; i >= 0; i--)
            {
                var k = keys[i];
                seq.Then(i == keys.Count - 1 ? frames : 1, i == keys.Count - 1 ? ms : 0, "up " + k, () => InputSimulator.SetKeys(new[] { k }, false, seq));
            }
            seq.Cleanup = () => InputSimulator.SetKeys(keys, false, null);
            return Run(seq, args);
        }

        private static object TypeText(Dictionary<string, object> args)
        {
            var text = ToolRegistry.GetString(args, "text", null);
            if (string.IsNullOrEmpty(text)) return ToolError.InvalidArgs("type_text needs `text`.");
            if (text.Length > MaxTextLength) return ToolError.InvalidArgs($"text is {text.Length} characters; the limit is {MaxTextLength}.");
            var intervalMs = Has(args, "intervalMs") ? Mathf.Clamp(ToolRegistry.GetFloat(args, "intervalMs"), 0, 5000) : 0;
            var seq = new InputSequence { Action = "type_text" };
            var textOnly = 0;
            var first = true;
            var pressedForCleanup = new HashSet<Key>();
            foreach (var c in text)
            {
                var keys = new List<Key>();
                if (InputKeyNames.TryCharToKey(c, out var keyName, out var shift) && Enum.TryParse(keyName, out Key key))
                {
                    if (shift) keys.Add(Key.LeftShift);
                    keys.Add(key);
                }
                else textOnly++;
                foreach (var k in keys) pressedForCleanup.Add(k);
                var ch = c;
                var down = keys;
                seq.Then(first ? 0 : 1, first ? 0 : intervalMs, $"type '{ch}'", () =>
                {
                    if (down.Count > 0) InputSimulator.SetKeys(down, true, seq);
                    if (ch != '\b' && ch != '\r') InputSimulator.QueueText(ch, seq);
                });
                if (down.Count > 0) seq.Then(1, 0, $"release '{ch}'", () => InputSimulator.SetKeys(down, false, seq));
                first = false;
            }
            seq.Cleanup = () => InputSimulator.SetKeys(pressedForCleanup, false, null);
            seq.Extra["characters"] = (long)text.Length;
            if (textOnly > 0) seq.Extra["textEventOnly"] = (long)textOnly;
            seq.Extra["note"] = "Keys reach Input System readers and Keyboard.onTextInput; uGUI InputField/TMP_InputField read IMGUI events instead — use ui_interact set_text for those.";
            return Run(seq, args);
        }

        // ─── Mouse ─────────────────────────────────────────────────────

        private static bool TryMouseButton(Dictionary<string, object> args, out MouseButton button, out Dictionary<string, object> error)
        {
            button = MouseButton.Left;
            error = null;
            var given = ToolRegistry.GetString(args, "button", "left");
            var name = InputKeyNames.ResolveMouseButton(given, out var dym);
            if (name == null || !Enum.TryParse(name, true, out button))
            {
                error = ToolError.InvalidArgs($"Unknown mouse button '{given}'{(dym != null ? $"; did you mean '{dym}'?" : ".")}", null, "Use left, right, middle, back or forward.");
                if (dym != null) error["didYouMean"] = dym;
                return false;
            }
            return true;
        }

        private static void AddMoves(InputSequence seq, Vector2 from, Vector2 to, int steps, double durationMs, bool touch, int touchId)
        {
            steps = Math.Max(1, steps);
            var perStepMs = steps > 0 ? durationMs / steps : 0;
            for (var i = 1; i <= steps; i++)
            {
                var p = Vector2.Lerp(from, to, i / (float)steps);
                if (touch) seq.Then(1, perStepMs, $"move {i}/{steps}", () => InputSimulator.Touch(touchId, ISTouchPhase.Moved, p, seq));
                else seq.Then(1, perStepMs, $"move {i}/{steps}", () => InputSimulator.MoveMouse(p, seq));
            }
        }

        private static object MouseMove(Dictionary<string, object> args)
        {
            if (!TryPoint(args, "x", "y", "target", false, out var to, out var targetInfo, out var error)) return error;
            var durationMs = Has(args, "durationMs") ? Mathf.Clamp(ToolRegistry.GetFloat(args, "durationMs"), 0, MaxHoldMs) : 0;
            var steps = ReadInt(args, "steps", durationMs > 0 ? 10 : 1, 1, MaxSteps);
            var seq = new InputSequence { Action = "mouse_move" };
            if (durationMs > 0 || steps > 1)
            {
                var from = InputSimulator.MousePositionKnown ? InputSimulator.MousePosition : to;
                seq.Then(0, 0, "start", () => InputSimulator.MoveMouse(from, seq));
                AddMoves(seq, from, to, steps, durationMs, false, 0);
            }
            else seq.Then(0, 0, "move", () => InputSimulator.MoveMouse(to, seq));
            AddPointerInfo(seq, to, targetInfo);
            AddUiInfo(seq, to);
            return Run(seq, args);
        }

        private static object MouseClick(Dictionary<string, object> args)
        {
            if (!TryPoint(args, "x", "y", "target", true, out var pos, out var targetInfo, out var error)) return error;
            if (!TryMouseButton(args, out var button, out error)) return error;
            var clicks = ReadInt(args, "clickCount", 1, 1, 3);
            ReadHold(args, 1, out var frames, out var ms);
            var seq = new InputSequence { Action = "mouse_click" };
            seq.Then(0, 0, "move", () => InputSimulator.MoveMouse(pos, seq));
            for (var c = 1; c <= clicks; c++)
            {
                var count = (ushort)c;
                seq.Then(1, 0, $"press {c}", () => InputSimulator.SetMouseButton(button, true, seq, count));
                seq.Then(frames, ms, $"release {c}", () => InputSimulator.SetMouseButton(button, false, seq, count));
            }
            seq.Cleanup = () => InputSimulator.SetMouseButton(button, false, null);
            seq.Extra["button"] = button.ToString();
            seq.Extra["clickCount"] = (long)clicks;
            AddPointerInfo(seq, pos, targetInfo, press: true);
            AddUiInfo(seq, pos);
            return Run(seq, args);
        }

        private static object Scroll(Dictionary<string, object> args)
        {
            var hasPoint = Has(args, "x") || Has(args, "y") || Has(args, "target");
            Vector2 pos = InputSimulator.MousePosition;
            Dictionary<string, object> targetInfo = null;
            if (hasPoint && !TryPoint(args, "x", "y", "target", true, out pos, out targetInfo, out var error)) return error;
            if (!hasPoint && !InputSimulator.MousePositionKnown)
            {
                var size = ScreenGeometry.GetScreenSize(out _);
                pos = size / 2f;
            }
            var delta = new Vector2(ToolRegistry.GetFloat(args, "deltaX"), ToolRegistry.GetFloat(args, "deltaY"));
            if (delta == Vector2.zero) return ToolError.InvalidArgs("scroll needs deltaY and/or deltaX (non-zero).");
            var seq = new InputSequence { Action = "scroll" };
            seq.Then(0, 0, "move", () => InputSimulator.MoveMouse(pos, seq));
            seq.Then(1, 0, "scroll", () => InputSimulator.MoveMouse(pos, seq, delta));
            seq.Extra["delta"] = ScreenCoords.Xy(delta);
            AddPointerInfo(seq, pos, targetInfo);
            return Run(seq, args);
        }

        private static object PointerDrag(Dictionary<string, object> args, bool touch)
        {
            if (!TryPoint(args, "x", "y", "target", !touch, out var from, out var fromInfo, out var error)) return error;
            if (!TryPoint(args, "toX", "toY", "toTarget", false, out var to, out var toInfo, out error)) return error;
            var durationMs = Has(args, "durationMs") ? Mathf.Clamp(ToolRegistry.GetFloat(args, "durationMs"), 0, MaxHoldMs) : 300;
            var steps = ReadInt(args, "steps", 10, 1, MaxSteps);
            var seq = new InputSequence { Action = touch ? "touch_swipe" : "mouse_drag" };
            if (touch)
            {
                var id = ReadInt(args, "touchId", 1, 1, 10);
                seq.Then(0, 0, "touch began", () => InputSimulator.Touch(id, ISTouchPhase.Began, from, seq));
                AddMoves(seq, from, to, steps, durationMs, true, id);
                seq.Then(1, 0, "touch ended", () => InputSimulator.Touch(id, ISTouchPhase.Ended, to, seq));
                seq.Cleanup = () => InputSimulator.Touch(id, ISTouchPhase.Canceled, to, null);
                seq.Extra["touchId"] = (long)id;
            }
            else
            {
                if (!TryMouseButton(args, out var button, out error)) return error;
                seq.Then(0, 0, "move to start", () => InputSimulator.MoveMouse(from, seq));
                seq.Then(1, 0, "press", () => InputSimulator.SetMouseButton(button, true, seq, 1));
                AddMoves(seq, from, to, steps, durationMs, false, 0);
                seq.Then(1, 0, "release", () => InputSimulator.SetMouseButton(button, false, seq, 1));
                seq.Cleanup = () => InputSimulator.SetMouseButton(button, false, null);
                seq.Extra["button"] = button.ToString();
            }
            AddPointerInfo(seq, from, fromInfo, "from", press: true);
            AddPointerInfo(seq, to, toInfo, "to");
            seq.Extra["durationMsRequested"] = durationMs;
            seq.Extra["moveSteps"] = (long)steps;
            AddUiInfo(seq, from);
            return Run(seq, args);
        }

        private static object TouchTap(Dictionary<string, object> args)
        {
            if (!TryPoint(args, "x", "y", "target", false, out var pos, out var targetInfo, out var error)) return error;
            ReadHold(args, 1, out var frames, out var ms);
            var id = ReadInt(args, "touchId", 1, 1, 10);
            var seq = new InputSequence { Action = "touch_tap" };
            seq.Then(0, 0, "touch began", () => InputSimulator.Touch(id, ISTouchPhase.Began, pos, seq));
            seq.Then(frames, ms, "touch ended", () => InputSimulator.Touch(id, ISTouchPhase.Ended, pos, seq));
            seq.Cleanup = () => InputSimulator.Touch(id, ISTouchPhase.Canceled, pos, null);
            seq.Extra["touchId"] = (long)id;
            AddPointerInfo(seq, pos, targetInfo, press: true);
            AddUiInfo(seq, pos);
            return Run(seq, args);
        }

        // ─── Gamepad ───────────────────────────────────────────────────

        private static object GamepadAction(Dictionary<string, object> args)
        {
            var mode = ToolRegistry.GetString(args, "mode", "press");
            var seq = new InputSequence { Action = "gamepad" };
            var buttonName = ToolRegistry.GetString(args, "button");
            var stick = ToolRegistry.GetString(args, "stick");
            var trigger = ToolRegistry.GetString(args, "trigger");
            var holdGiven = Has(args, "holdMs") || Has(args, "holdFrames") || Has(args, "durationMs");
            var holdMs = Has(args, "holdMs") ? Mathf.Clamp(ToolRegistry.GetFloat(args, "holdMs"), 0, MaxHoldMs)
                : Has(args, "durationMs") ? Mathf.Clamp(ToolRegistry.GetFloat(args, "durationMs"), 0, MaxHoldMs) : 0;
            var holdFrames = Has(args, "holdFrames") ? ReadInt(args, "holdFrames", 1, 1, MaxHoldFrames) : (holdGiven ? 1 : 2);

            if (!string.IsNullOrEmpty(buttonName))
            {
                // LeftTrigger/RightTrigger are trigger AXES (value 1 / 0), not GamepadState.buttons
                // bits: their GamepadButton values 32/33 would wrap onto DpadUp/DpadDown.
                if (!InputKeyNames.TryResolveGamepadControl(buttonName, out var control, out var dym))
                {
                    var err = ToolError.InvalidArgs($"Unknown gamepad button '{buttonName}'{(dym != null ? $"; did you mean '{dym}'?" : ".")}", null,
                        "Use South/East/West/North (a/b/x/y), DpadUp/Down/Left/Right, LeftShoulder/RightShoulder, LeftTrigger/RightTrigger, LeftStick/RightStick, Start, Select.");
                    if (dym != null) err["didYouMean"] = dym;
                    return err;
                }
                seq.Extra["button"] = control.Canonical;
                if (control.Kind == InputKeyNames.GamepadControlKind.TriggerAxis) seq.Extra["drivenAs"] = (control.Left ? "leftTrigger" : "rightTrigger") + " axis (1 pressed, 0 released)";
                switch (mode)
                {
                    case "down": seq.Then(0, 0, "down", () => InputSimulator.SetGamepadControl(control, true, seq)); break;
                    case "up": seq.Then(0, 0, "up", () => InputSimulator.SetGamepadControl(control, false, seq)); break;
                    default:
                        seq.Then(0, 0, "down", () => InputSimulator.SetGamepadControl(control, true, seq));
                        seq.Then(holdFrames, holdMs, "up", () => InputSimulator.SetGamepadControl(control, false, seq));
                        seq.Cleanup = () => InputSimulator.SetGamepadControl(control, false, null);
                        seq.Extra["holdFrames"] = (long)holdFrames;
                        break;
                }
                return Run(seq, args);
            }

            if (!string.IsNullOrEmpty(stick))
            {
                var left = InputKeyNames.ResolveSide(stick) != "right";
                var value = mode == "up" ? Vector2.zero : new Vector2(ToolRegistry.GetFloat(args, "x"), ToolRegistry.GetFloat(args, "y"));
                seq.Extra["stick"] = left ? "left" : "right";
                seq.Extra["value"] = ScreenCoords.Xy(value);
                seq.Then(0, 0, "set stick", () => InputSimulator.SetGamepadStick(left, value, seq));
                if (holdGiven && mode != "up")
                {
                    seq.Then(holdFrames, holdMs, "neutral", () => InputSimulator.SetGamepadStick(left, Vector2.zero, seq));
                    seq.Cleanup = () => InputSimulator.SetGamepadStick(left, Vector2.zero, null);
                }
                else if (mode != "up") seq.Extra["note"] = "Stick left deflected; send mode:\"up\" (or release_all) to return it to neutral, or pass holdMs/holdFrames for a timed push.";
                return Run(seq, args);
            }

            if (!string.IsNullOrEmpty(trigger))
            {
                var left = InputKeyNames.ResolveSide(trigger) != "right";
                var value = mode == "up" ? 0f : (Has(args, "value") ? ToolRegistry.GetFloat(args, "value") : 1f);
                seq.Extra["trigger"] = left ? "left" : "right";
                seq.Extra["value"] = (double)value;
                seq.Then(0, 0, "set trigger", () => InputSimulator.SetGamepadTrigger(left, value, seq));
                if (holdGiven && mode != "up")
                {
                    seq.Then(holdFrames, holdMs, "release trigger", () => InputSimulator.SetGamepadTrigger(left, 0f, seq));
                    seq.Cleanup = () => InputSimulator.SetGamepadTrigger(left, 0f, null);
                }
                return Run(seq, args);
            }

            return ToolError.InvalidArgs("gamepad needs `button`, `stick` (with x/y) or `trigger` (with value).", null,
                "e.g. {action:\"gamepad\", button:\"south\"} or {action:\"gamepad\", stick:\"left\", x:0, y:1, holdMs:500}.");
        }

        // ─── release / record / replay ─────────────────────────────────

        private static object ReleaseAll(Dictionary<string, object> args)
        {
            var running = InputSimulator.Running.Count;
            // Canceling runs each action's cleanup (a replay's releases what it drove);
            // ReleaseAllState below then resets whatever any virtual device still reports held.
            InputSimulator.CancelAll();
            InputSimulator.StopReplay();
            var removeDevices = ToolRegistry.GetBool(args, "removeDevices");
            var seq = new InputSequence { Action = "release_all" };
            var released = 0;
            seq.Then(0, 0, "release", () => released = InputSimulator.ReleaseAllState(seq));
            seq.Then(1, 0, "end routing", () =>
            {
                if (removeDevices) seq.Extra["devicesRemoved"] = (long)InputSimulator.RemoveVirtualDevices();
                InputSimulator.ReleaseRouting();
                seq.Extra["released"] = (long)released;
            });
            seq.Extra["canceledActions"] = (long)running;
            if (!InputSimulator.TryStart(seq, out var error)) return error;
            return CompleteAsync(seq, McpCancellation.Token);
        }

        private static object RecordStart(Dictionary<string, object> args)
        {
            var which = ToolRegistry.GetString(args, "device", "all");
            InputDevice only = null;
            switch (which)
            {
                case "keyboard": only = InputSimulator.KeyboardDevice; break;
                case "mouse": only = InputSimulator.MouseDevice; break;
                case "touchscreen": only = InputSimulator.TouchscreenDevice; break;
                case "gamepad": only = InputSimulator.GamepadDevice; break;
            }
            var wasRecording = InputSimulator.IsRecording;
            InputSimulator.StartRecording(only);
            var d = new Dictionary<string, object>
            {
                { "recording", true },
                { "device", only != null ? only.name : "all" },
                { "startFrame", (long)Time.frameCount },
                { "note", "Recording every Input System event (real hardware and simulated). Stop with simulate_input record_stop {path?}; the recording is dropped if play mode exits first." }
            };
            if (wasRecording) d["replacedPreviousRecording"] = true;
            return d;
        }

        private static object RecordStop(Dictionary<string, object> args)
        {
            if (!InputSimulator.IsRecording)
                return ToolError.Make("NOT_RECORDING", "No input recording is running.", "Start one with simulate_input record_start.", false);
            var path = ToolRegistry.GetString(args, "path");
            if (string.IsNullOrWhiteSpace(path))
                path = $"Temp/UnityMCP/InputTraces/trace-{DateTime.Now:yyyyMMdd-HHmmss}.inputtrace";
            var resolved = CaptureCore.ResolveOutputPath(path);
            var summary = InputSimulator.StopRecording(resolved);
            summary["recording"] = false;
            return summary;
        }

        private static object Replay(Dictionary<string, object> args)
        {
            var path = ToolRegistry.GetString(args, "path");
            if (string.IsNullOrWhiteSpace(path)) return ToolError.InvalidArgs("replay needs `path` (an .inputtrace file from record_stop).");
            var resolved = CaptureCore.ResolveOutputPath(path);
            if (!System.IO.File.Exists(resolved))
                return ToolError.NotFound($"Input trace '{resolved}'", null, "Pass the `path` returned by simulate_input record_stop.");
            var seq = InputSimulator.StartReplay(resolved, ToolRegistry.GetBool(args, "frameByFrame"), out var error);
            if (seq == null) return error;
            return Run(seq, args);
        }

        // ─── UI hint ───────────────────────────────────────────────────

        private static void AddUiInfo(InputSequence seq, Vector2 screen)
        {
            try
            {
                var brief = UiHitTester.BriefAt(screen);
                if (brief != null) seq.Extra["ui"] = brief;
            }
            catch { }
        }
#endif
    }
}

#endif
