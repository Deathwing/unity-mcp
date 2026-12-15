// FrameDebuggerTools — frame_debugger: enable / disable / status, the list of
// render events of the frozen frame (paged), and per-event detail (shader,
// pass, keywords, draw/vertex/index/instance counts, render target, batch
// break cause). Reflection over Unity's internal FrameDebuggerUtility via
// FrameDebuggerBridge; FrameDebuggerGuard switches off whatever MCP turned on
// (play-mode change, domain reload, quit, idle timeout).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class FrameDebuggerTools
    {
        [MCPTool("frame_debugger", Description = "Unity Frame Debugger: enable (freezes rendering on one frame; pauses play mode — always disable when done, MCP also auto-disables on play-mode change, reload or after idleTimeoutSeconds), disable, status, events (paged render-event list with type/name/object counts by type; details:true adds shader/pass/draw counts/render target per event, slower), event {index} (full detail of one event: shader, pass, keywords, vertex/index/instance/draw-call counts, render target, batch-break cause).", Tags = new[] { "observability/performance" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "status", "enable", "disable", "events", "event" }, Description = "Frame Debugger action")]
        [MCPParam("offset", Type = "number", Description = "events: first event index (default 0).")]
        [MCPParam("limit", Type = "number", Description = "events: page size (default 50, max 500; details:true max 100).")]
        [MCPParam("filter", Description = "events: case-insensitive substring of the event name, type or object.")]
        [MCPParam("details", Type = "boolean", Description = "events: replay each listed event to add shader/pass/counts/render target (one replay per event).")]
        [MCPParam("index", Type = "number", Description = "event: event index (from events).")]
        [MCPParam("timeoutSeconds", Type = "number", Description = "enable/event/events: seconds to wait for the frame debugger to capture or replay (default 5).")]
        [MCPParam("idleTimeoutSeconds", Type = "number", Description = "enable: auto-disable after this many seconds without frame_debugger calls (default 120, 0 = never).")]
        internal static object FrameDebuggerTool(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
            FrameDebuggerGuard.Touch();
            var problems = ValidateArgs(action, args);
            if (problems.Count > 0) return ToolError.InvalidArgs(string.Join(" ", problems));

            if (action == "status") return Status();
            if (action == "disable") return FrameDebuggerGuard.Disable("requested");

            if (!FrameDebuggerBridge.Bind(out var bindError))
                return ToolError.NotSupported("Frame Debugger API unavailable: " + bindError, "Use the Frame Debugger window (Window > Analysis > Frame Debugger) manually.");

            switch (action)
            {
                case "enable": return EnableAsync(args);
                case "events":
                    {
                        var notOn = RequireEnabled();
                        if (notOn != null) return notOn;
                        return ToolRegistry.GetBool(args, "details") ? (object)EventsWithDetailsAsync(args) : Events(args);
                    }
                case "event":
                    {
                        var notOn = RequireEnabled();
                        if (notOn != null) return notOn;
                        return EventAsync(args);
                    }
                default:
                    return ToolError.InvalidArgs($"Unknown action: {action}");
            }
        }

        /// <summary>Pure per-action argument checks (unit-tested).</summary>
        internal static List<string> ValidateArgs(string action, Dictionary<string, object> args)
        {
            var problems = new List<string>();
            var offset = ProfilerArgs.OptInt(args, "offset");
            if (offset.HasValue && offset.Value < 0) problems.Add("'offset' must be >= 0.");
            var limit = ProfilerArgs.OptInt(args, "limit");
            var max = ToolRegistry.GetBool(args, "details") ? 100 : 500;
            if (limit.HasValue && (limit.Value < 1 || limit.Value > max)) problems.Add($"'limit' must be between 1 and {max}.");
            if (action == "event")
            {
                var index = ProfilerArgs.OptInt(args, "index");
                if (!index.HasValue) problems.Add("'index' is required for action 'event' (events lists them).");
                else if (index.Value < 0) problems.Add("'index' must be >= 0.");
            }
            var timeout = ProfilerArgs.OptDouble(args, "timeoutSeconds");
            if (timeout.HasValue && (timeout.Value <= 0 || timeout.Value > 120)) problems.Add("'timeoutSeconds' must be between 0 and 120.");
            var idle = ProfilerArgs.OptInt(args, "idleTimeoutSeconds");
            if (idle.HasValue && idle.Value < 0) problems.Add("'idleTimeoutSeconds' must be >= 0.");
            return problems;
        }

        private static Dictionary<string, object> Status()
        {
            var bound = FrameDebuggerBridge.Bind(out var bindError);
            var d = new Dictionary<string, object>
            {
                { "supported", bound },
                { "enabled", FrameDebuggerBridge.IsEnabled },
                { "enabledByMcp", FrameDebuggerGuard.EnabledByMcp },
                { "pausedPlayModeByMcp", FrameDebuggerGuard.PausedByMcp },
                { "idleTimeoutSeconds", FrameDebuggerGuard.IdleTimeoutSeconds },
                { "isPlaying", EditorApplication.isPlaying },
                { "graphicsDevice", SystemInfo.graphicsDeviceType.ToString() },
                { "batchMode", Application.isBatchMode }
            };
            if (!bound) d["reason"] = bindError;
            else
            {
                d["locallySupported"] = FrameDebuggerBridge.LocallySupported;
                d["eventDetails"] = FrameDebuggerBridge.HasEventDetails;
                if (FrameDebuggerBridge.IsEnabled)
                {
                    d["eventCount"] = FrameDebuggerBridge.Count;
                    d["limit"] = FrameDebuggerBridge.Limit;
                }
            }
            return d;
        }

        private static Dictionary<string, object> RequireEnabled()
        {
            if (FrameDebuggerBridge.IsEnabled) return null;
            return ToolError.Make("NOT_ENABLED", "The Frame Debugger is not enabled.", "Call frame_debugger {action:'enable'} first (and disable when done).", false);
        }

        private static int Timeout(Dictionary<string, object> args) =>
            (int)Math.Round(1000 * (ProfilerArgs.OptDouble(args, "timeoutSeconds") ?? 5));

        /// <summary>
        /// Pauses a running play mode (the debugger freezes one frame), then
        /// enables. When enabling throws, the pause this call made is undone
        /// before returning false — play mode is never left paused by a failed
        /// enable. Injectable for tests.
        /// </summary>
        internal static bool EnableWithPause(Action enable, Func<bool> isPlaying, Func<bool> isPaused, Action<bool> setPaused, out bool pausedByUs, out Exception error)
        {
            pausedByUs = false;
            error = null;
            var paused = false;
            try
            {
                if (isPlaying() && !isPaused())
                {
                    setPaused(true);
                    paused = true;
                }
                enable();
                pausedByUs = paused;
                return true;
            }
            catch (Exception ex)
            {
                error = ex;
                if (paused)
                {
                    try { setPaused(false); } catch { }
                }
                return false;
            }
        }

        private static string Unwrap(Exception e)
        {
            while (e is System.Reflection.TargetInvocationException && e.InnerException != null) e = e.InnerException;
            return e?.Message ?? "unknown error";
        }

        // ─── enable ────────────────────────────────────────────────

        private static async Task<object> EnableAsync(Dictionary<string, object> args)
        {
            if (Application.isBatchMode)
                return ToolError.NotSupported("The Frame Debugger is unavailable in a batch-mode editor (Unity reports it as not locally supported: there are no Game/Scene views to capture).",
                    "Run the editor with a window; counters (manage_profiler counters) and analyze_profiler frame_summary work in batch mode.");
            if (!FrameDebuggerBridge.LocallySupported)
                return ToolError.NotSupported("The Frame Debugger is not supported by this editor's graphics device.", "It needs a real graphics device (not -nographics).");
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                return ToolError.NotSupported("No graphics device (editor started with -nographics): nothing is rendered, so the Frame Debugger has no events.");

            var idle = ProfilerArgs.OptInt(args, "idleTimeoutSeconds");
            if (idle.HasValue) FrameDebuggerGuard.IdleTimeoutSeconds = idle.Value;

            var alreadyOn = FrameDebuggerBridge.IsEnabled;
            var paused = false;
            string captureMethod = null;
            if (!alreadyOn)
            {
                if (!EnableWithPause(() => FrameDebuggerBridge.SetEnabled(true), () => EditorApplication.isPlaying,
                        () => EditorApplication.isPaused, v => EditorApplication.isPaused = v, out paused, out var enableError))
                {
                    var off = FrameDebuggerGuard.Disable("enable failed");
                    return ToolError.Make(ToolErrorCodes.ToolException, "Enabling the Frame Debugger failed: " + Unwrap(enableError),
                        "It was switched off again" + (EditorApplication.isPlaying ? " and play mode's pause state restored." : "."), false,
                        new Dictionary<string, object> { { "cleanup", off } });
                }
                FrameDebuggerGuard.MarkEnabled(paused);
            }
            try
            {
                var timeoutMs = Timeout(args);
                var start = DateTime.UtcNow;
                while (FrameDebuggerBridge.Count == 0 && (DateTime.UtcNow - start).TotalMilliseconds < timeoutMs)
                {
                    if (McpCancellation.IsCancellationRequested) break;
                    captureMethod = FrameDebuggerBridge.ForceCapture() ?? captureMethod;
                    if (FrameDebuggerBridge.Count > 0) break;
                    FrameDebuggerBridge.NudgeRepaint();
                    EditorAutoTick.ArmAuto(1000);
                    McpProgress.Report("frame_debugger", "waiting for the frame debugger to capture a frame");
                    await Task.Delay(50);
                }
            }
            catch (Exception ex)
            {
                var off = FrameDebuggerGuard.Disable("enable failed");
                return ToolError.Make(ToolErrorCodes.ToolException, "Enabling the Frame Debugger failed: " + ex.Message, "It was switched off again.", false,
                    new Dictionary<string, object> { { "cleanup", off } });
            }

            var count = FrameDebuggerBridge.Count;
            if (!alreadyOn && count == 0 && !FrameDebuggerBridge.IsEnabled && !McpCancellation.IsCancellationRequested)
            {
                // SetEnabled returned but the debugger never came on: undo the pause too.
                var off = FrameDebuggerGuard.Disable("enable failed");
                return ToolError.Make(ToolErrorCodes.ToolError, "The Frame Debugger did not switch on.",
                    "Open Window > Analysis > Frame Debugger to check whether it is available for this editor / graphics device; play mode's pause state was restored.", true,
                    new Dictionary<string, object> { { "cleanup", off } });
            }
            var d = new Dictionary<string, object>
            {
                { "enabled", FrameDebuggerBridge.IsEnabled },
                { "eventCount", count },
                { "pausedPlayMode", paused },
                { "idleTimeoutSeconds", FrameDebuggerGuard.IdleTimeoutSeconds }
            };
            if (captureMethod != null) d["capturedVia"] = captureMethod == "gameView"
                ? "gameView (painted the Game view immediately — the editor was not repainting on its own)"
                : "cameraScope (rendered the cameras inside the debugger's capture scope — not the Game view frame itself; Built-in overlay UI may be missing)";
            if (alreadyOn) d["note"] = "The Frame Debugger was already enabled (not by this call); MCP leaves its lifetime to whoever enabled it.";
            if (count == 0)
                d["warning"] = Application.isBatchMode
                    ? "No events captured: a batch-mode editor has no Game/Scene view repainting, so the frame debugger never sees a frame. Run the editor with a window, or render a camera manually."
                    : "No events captured yet: make sure a Game or Scene view is visible and repainting (enter play mode, or focus the editor).";
            d["next"] = "frame_debugger {action:'events'} → {action:'event', index:N}; finish with {action:'disable'}.";
            return d;
        }

        // ─── events ────────────────────────────────────────────────

        private static List<FrameDebuggerBridge.EventInfo> FilteredEvents(Dictionary<string, object> args, out int total, out Dictionary<string, object> byType)
        {
            if (FrameDebuggerBridge.Count == 0) FrameDebuggerBridge.ForceCapture();
            var all = FrameDebuggerBridge.GetEvents();
            total = all.Count;
            byType = all.GroupBy(e => e.Type).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => (object)g.Count());
            var filter = ToolRegistry.GetString(args, "filter").Trim();
            if (filter.Length == 0) return all;
            return all.Where(e =>
                (e.Name ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (e.Type ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (e.ObjectName ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        }

        private static Dictionary<string, object> EventToDict(FrameDebuggerBridge.EventInfo e)
        {
            var d = new Dictionary<string, object> { { "index", e.Index }, { "type", e.Type } };
            if (!string.IsNullOrEmpty(e.Name)) d["name"] = e.Name;
            if (!string.IsNullOrEmpty(e.ObjectName)) d["object"] = e.ObjectName + (string.IsNullOrEmpty(e.ObjectType) ? "" : $" ({e.ObjectType})");
            return d;
        }

        private static object Events(Dictionary<string, object> args)
        {
            var list = FilteredEvents(args, out var total, out var byType);
            var offset = ProfilerArgs.OptInt(args, "offset") ?? 0;
            var limit = ProfilerArgs.OptInt(args, "limit") ?? 50;
            var page = list.Skip(offset).Take(limit).ToList();
            var d = new Dictionary<string, object>
            {
                { "eventCount", total },
                { "matched", list.Count },
                { "offset", offset },
                { "returned", page.Count },
                { "byType", byType },
                { "events", page.Select(e => (object)EventToDict(e)).ToList() }
            };
            if (offset + page.Count < list.Count) d["nextOffset"] = offset + page.Count;
            if (total == 0) d["note"] = "No events: the frame debugger has not captured a frame yet (see the warning frame_debugger {action:\"enable\"} returned).";
            return d;
        }

        /// <summary>Replay up to <paramref name="index"/> and read its data; null on timeout.</summary>
        private static async Task<Dictionary<string, object>> ReplayAsync(int index, int timeoutMs)
        {
            FrameDebuggerBridge.Limit = index + 1;
            var start = DateTime.UtcNow;
            while (true)
            {
                var data = FrameDebuggerBridge.TryReadEventData(index);
                if (data != null) return data;
                if ((DateTime.UtcNow - start).TotalMilliseconds > timeoutMs || McpCancellation.IsCancellationRequested) return null;
                // An unfocused editor never repaints by itself: re-render now so the
                // debugger replays up to the new limit.
                FrameDebuggerBridge.RenderOnce(stopWhenCaptured: false);
                data = FrameDebuggerBridge.TryReadEventData(index);
                if (data != null) return data;
                FrameDebuggerBridge.NudgeRepaint();
                EditorAutoTick.ArmAuto(1000);
                await Task.Delay(30);
            }
        }

        private static async Task<object> EventsWithDetailsAsync(Dictionary<string, object> args)
        {
            if (!FrameDebuggerBridge.HasEventDetails)
                return ToolError.NotSupported("This Unity version's frame debugger does not expose per-event data.", "Use events without details.");
            var list = FilteredEvents(args, out var total, out var byType);
            var offset = ProfilerArgs.OptInt(args, "offset") ?? 0;
            var limit = ProfilerArgs.OptInt(args, "limit") ?? 20;
            var page = list.Skip(offset).Take(limit).ToList();
            var timeoutMs = Timeout(args);
            var rows = new List<object>();
            var missing = 0;
            var originalLimit = FrameDebuggerBridge.Limit;
            try
            {
                for (var i = 0; i < page.Count; i++)
                {
                    if (McpCancellation.IsCancellationRequested) break;
                    McpProgress.Report("frame_debugger", $"replaying event {page[i].Index}", i + 1, page.Count);
                    var row = EventToDict(page[i]);
                    var data = await ReplayAsync(page[i].Index, timeoutMs);
                    if (data != null)
                    {
                        data.Remove("index");
                        foreach (var kv in data) row[kv.Key] = kv.Value;
                    }
                    else missing++;
                    rows.Add(row);
                }
            }
            finally
            {
                try { FrameDebuggerBridge.Limit = originalLimit > 0 ? originalLimit : FrameDebuggerBridge.Count; } catch { }
            }
            var d = new Dictionary<string, object>
            {
                { "eventCount", total },
                { "matched", list.Count },
                { "offset", offset },
                { "returned", rows.Count },
                { "byType", byType },
                { "events", rows }
            };
            if (offset + page.Count < list.Count) d["nextOffset"] = offset + page.Count;
            if (missing > 0) d["detailsUnavailable"] = missing;
            if (McpCancellation.IsCancellationRequested) d["canceled"] = true;
            return d;
        }

        private static async Task<object> EventAsync(Dictionary<string, object> args)
        {
            var index = ProfilerArgs.OptInt(args, "index") ?? 0;
            var count = FrameDebuggerBridge.Count;
            if (index >= count)
                return ToolError.InvalidArgs($"'index' {index} is out of range (the frame has {count} events).");
            var events = FrameDebuggerBridge.GetEvents();
            var originalLimit = FrameDebuggerBridge.Limit;
            Dictionary<string, object> data;
            try
            {
                data = await ReplayAsync(index, Timeout(args));
            }
            finally
            {
                try { FrameDebuggerBridge.Limit = originalLimit > 0 ? originalLimit : FrameDebuggerBridge.Count; } catch { }
            }
            var d = index < events.Count ? EventToDict(events[index]) : new Dictionary<string, object> { { "index", index } };
            d["eventCount"] = count;
            if (data == null)
            {
                d["detailsAvailable"] = false;
                d["note"] = FrameDebuggerBridge.HasEventDetails
                    ? "The frame debugger did not replay this event in time (the Game/Scene view must repaint); retry with a larger timeoutSeconds."
                    : "This Unity version's frame debugger does not expose per-event data.";
                return d;
            }
            data.Remove("index");
            foreach (var kv in data) d[kv.Key] = kv.Value;
            return d;
        }
    }
}

#endif
