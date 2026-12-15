#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using Map = System.Collections.Generic.Dictionary<string, object>;
using ViewState = UnityMCP.GameViewAdapter.ViewState;

namespace UnityMCP
{
    internal static class GameViewTools
    {
        static readonly GameViewSession Session = new GameViewSession();

        static GameViewTools()
        {
            AssemblyReloadEvents.beforeAssemblyReload += Session.TryRestore;
            EditorApplication.quitting += Session.TryRestore;
        }

        [MCPTool("game_view", Description = "Inspect or temporarily change an open Game view resolution or Simulator device and rotation. set previews first. Repeat with expectedPlanHash to apply, then restore with restoreToken before closing the tab or reloading. One active change per Editor. abandon releases a token without restoring anything.", Tags = new[] { "editor", "capture" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "get", "list", "set", "restore", "abandon" })]
        [MCPParam("mode", EnumValues = new[] { "game", "simulator" }, Description = "Open tab type. Default game. Restore uses the saved tab.")]
        [MCPParam("windowId", Description = "Exact open tab ID from list. Required for get/set when several tabs match.")]
        [MCPParam("index", Type = "number", Description = "Zero-based preset or Simulator device index from list.")]
        [MCPParam("width", Type = "number", Description = "Fixed resolution in pixels with height, instead of index. Temporary presets require a single Game tab.")]
        [MCPParam("height", Type = "number", Description = "Fixed resolution height in pixels.")]
        [MCPParam("rotation", Type = "number", Description = "Physical Simulator rotation in degrees (0, 90, 180 or 270). Application orientation can remain locked.")]
        [MCPParam("expectedPlanHash", Description = "Exact planHash of the preview to apply.")]
        [MCPParam("restoreToken", Description = "Token from set. Use with restore or abandon.")]
        internal static object GameView(Map args)
        {
            string action = ToolRegistry.GetString(args, "action");
            if (action == "restore") return Session.Restore(ToolRegistry.GetString(args, "restoreToken"));
            if (action == "abandon") return Session.Abandon(ToolRegistry.GetString(args, "restoreToken"));
            if (action != "get" && action != "list" && action != "set")
                return ToolError.InvalidArgs("Use get, list, set, restore or abandon.");
            string mode = ToolRegistry.GetString(args, "mode", "game");
            if (mode != "game" && mode != "simulator") return ToolError.InvalidArgs("Use game or simulator.");
            string type = mode == "game" ? EditorGameView.GameType : EditorGameView.SimulatorType;
            string id = ToolRegistry.GetString(args, "windowId");
            var views = EditorWindowCapture.OpenWindows().Where(w => w.GetType().FullName == type)
                .Select(w => new EditorGameView(w)).Where(v => !args.ContainsKey("windowId") || v.WindowId == id).ToList();
            if (views.Count == 0)
            {
                if (mode == "simulator" && !TypeCache.GetTypesDerivedFrom<EditorWindow>().Any(t => t.FullName == type))
                    return ToolError.Make("SIMULATOR_UNAVAILABLE", "Unity's Device Simulator module is unavailable or not loaded.",
                        "Check Device Simulator support in this Editor and open the Simulator tab.");
                return ToolError.Make("VIEW_NOT_OPEN", "No matching open " + mode + " tab.", "Open the tab and list again without windowId.");
            }
            if (action == "list")
                return new Map { ["windows"] = views.Select(v => (object)Session.Run(v, args, action)).ToList() };
            if (views.Count != 1)
                return ToolError.InvalidArgs("Several tabs match. Supply windowId from list.");
            return Session.Run(views[0], args, action);
        }
    }

    internal sealed class GameViewSession
    {
        // Indices, labels and even device names can be reused. Include object
        // identity so replacing a preset with an identical copy invalidates a plan.
        static readonly ConditionalWeakTable<object, string> Ids = new ConditionalWeakTable<object, string>();
        static string Id(object value) => Ids.GetValue(value, _ => Guid.NewGuid().ToString("N"));
        static string Digest(params object[] data)
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(MiniJSON.Serialize(data)))).Replace("-", "");
        }

        sealed class Change
        {
            internal GameViewAdapter View;
            internal ViewState Before;
            internal int Index;
            internal object Temporary;
            internal string Token = Guid.NewGuid().ToString("N"), BeforeHash, AfterHash, CleanupHash;
        }
        Change active;

        static Map Describe(GameViewAdapter view, ViewState state) => new Map {
            ["windowId"] = view.WindowId, ["group"] = state.GroupName, ["selected"] = state.Rows[state.Index],
            ["rotation"] = state.Rotation, ["actual"] = state.Actual
        };

        static string Fingerprint(GameViewAdapter view, ViewState s, int? index = null, int? rotation = null) =>
            Digest(view.WindowId, Id(s.Group), s.GroupName, s.Items.Select(Id).ToArray(),
                s.Rows, index ?? s.Index, rotation ?? s.Rotation, s.Actual.TryGetValue("screenIndex", out var screen) ? screen : null);

        static int Number(Map args, string name, int min, int max)
        {
            if (!args.TryGetValue(name, out var raw) || !int.TryParse(raw?.ToString(), out int n) || n < min || n > max)
                throw new ArgumentException(name + " must be an integer from " + min + " to " + max + ".");
            return n;
        }

        internal Map Run(GameViewAdapter view, Map args, string action)
        {
            try
            {
                var before = view.Read();
                var result = Describe(view, before);
                if (action == "list") result["choices"] = before.Rows;
                if (action != "set") return result;
                if (active != null)
                    return ToolError.Make("VIEW_BUSY", "Restore the previous change before setting a new one.");
                bool dimensions = args.ContainsKey("width") || args.ContainsKey("height");
                bool indexed = args.ContainsKey("index"), rotated = args.ContainsKey("rotation");
                if (view.Simulator ? dimensions || !(indexed || rotated) : rotated || indexed == dimensions)
                    return ToolError.InvalidArgs(view.Simulator ? "Supply device index and/or rotation." : "Use index or a width and height pair.");
                int index = indexed ? Number(args, "index", 0, before.Rows.Length - 1) : before.Index;
                int rotation = rotated ? Number(args, "rotation", 0, 270) : before.Rotation;
                if (rotation % 90 != 0) return ToolError.InvalidArgs("Rotation must be a multiple of 90 degrees.");
                if (view.Simulator && (int)before.Actual["screenIndex"] != 0 && index != before.Index)
                    return ToolError.Make("UNSUPPORTED_VIEW", "Switching devices requires the primary Simulator screen.");
                int width = 0, height = 0;
                if (dimensions)
                {
                    width = Number(args, "width", 16, 8192);
                    height = Number(args, "height", 16, 8192);
                    if (width * height > 16777216) return ToolError.InvalidArgs("Use at most 16 megapixels.");
                    index = Array.FindIndex(before.Rows, row => (string)row["kind"] == "FixedResolution" &&
                        (int)row["width"] == width && (int)row["height"] == height);
                    if (index < 0) index = before.Rows.Length;
                }
                bool temporary = index == before.Rows.Length;
                string original = Fingerprint(view, before);
                string hash = Digest(original, index, rotation, width, height);
                var change = new Change { View = view, Before = before, Index = index, BeforeHash = original };
                if (temporary) view.CheckTemporarySize();
                result["target"] = temporary ? new Map { ["width"] = width, ["height"] = height, ["index"] = index } : before.Rows[index];
                result["targetRotation"] = rotation;
                result["temporaryPreset"] = temporary;
                result["planHash"] = hash;
                result["applied"] = false;
                if (!args.TryGetValue("expectedPlanHash", out var expected)) return result;
                if (expected as string != hash)
                    return ToolError.Make("STALE_PLAN", "The view or request changed. Preview again.");
                // Constructing even an unattached GameViewSize increments Unity's
                // shared size change counter. Do that only after approval.
                if (temporary) change.Temporary = view.Create(width, height, "MCP " + hash.Substring(0, 10));
                active = change;
                try
                {
                    if (temporary) view.Append(change.Temporary);
                    view.Select(index, rotation);
                    var after = view.Read();
                    VerifyCatalog(change, after, temporary);
                    if (after.Index != index || after.Rotation != rotation ||
                        (view.Simulator && !Equals(after.Actual["screenIndex"], before.Actual["screenIndex"])))
                        throw new InvalidOperationException("Unity did not select the requested view.");
                    change.AfterHash = Fingerprint(view, after);
                    if (dimensions && (Convert.ToDouble(after.Actual["width"]) != width ||
                                       Convert.ToDouble(after.Actual["height"]) != height))
                        throw new InvalidOperationException($"Requested {width}x{height}, Unity reports {after.Actual["width"]}x{after.Actual["height"]}.");
                    result["after"] = Describe(view, after);
                    result["restoreToken"] = change.Token;
                    result["applied"] = true;
                    return result;
                }
                catch (Exception e)
                {
                    var error = ToolError.Make("VIEW_APPLY_FAILED", e.GetBaseException().Message);
                    error["rollback"] = Restore(change.Token, true);
                    if (active != null) error["restoreToken"] = change.Token;
                    return error;
                }
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            catch (Exception e) { return ToolError.Make("UNSUPPORTED_VIEW", e.GetBaseException().Message,
                extra: new Map { ["windowId"] = view.WindowId }); }
        }

        static void VerifyCatalog(Change change, ViewState current, bool temporary)
        {
            var original = change.Before;
            int n = original.Items.Length;
            if (!ReferenceEquals(current.Group, original.Group) || current.GroupName != original.GroupName ||
                current.Items.Length != n + (temporary ? 1 : 0) ||
                original.Items.Where((item, i) => !ReferenceEquals(item, current.Items[i])).Any() ||
                Digest(original.Rows) != Digest(current.Rows.Take(n).ToArray()) ||
                (temporary && !ReferenceEquals(current.Items[n], change.Temporary)))
                throw new InvalidOperationException("The view group or preset list changed.");
        }

        internal Map Abandon(string token)
        {
            if (active == null || token != active.Token)
                return ToolError.Make("INVALID_RESTORE_TOKEN", "No matching active Game view change.");
            bool temporary = active.Temporary != null;
            active = null;
            return new Map { ["abandoned"] = true, ["restored"] = false, ["checkTemporaryPreset"] = temporary };
        }

        Map Finish(Change change, ViewState state)
        {
            var result = Describe(change.View, state);
            result["restored"] = true;
            active = null;
            return result;
        }

        internal Map Restore(string token, bool immediateRollback = false)
        {
            var change = active;
            if (change == null || token != change.Token)
                return ToolError.Make("INVALID_RESTORE_TOKEN", "No matching active Game view change.");
            try
            {
                var view = change.View;
                var before = change.Before;
                var now = view.Read();
                string current = Fingerprint(view, now);
                if (current == change.BeforeHash) return Finish(change, now);
                bool appended = change.Temporary != null && now.Items.Length > before.Items.Length;
                VerifyCatalog(change, now, appended);
                // Only the synchronous apply failure can establish a partial
                // selection as ours. A later retry must match a known state.
                if (immediateRollback && change.AfterHash == null) change.AfterHash = current;
                if (current != change.AfterHash && current != change.CleanupHash)
                    throw new InvalidOperationException("The view selection changed outside the session.");
                if (current != change.CleanupHash)
                {
                    // Set this before Select. A repaint can throw after Unity
                    // has already restored the selection but before cleanup.
                    if (appended) change.CleanupHash = Fingerprint(view, now, before.Index, before.Rotation);
                    view.Select(before.Index, before.Rotation);
                    now = view.Read();
                }
                if (appended)
                {
                    if (Fingerprint(view, now) != change.CleanupHash)
                        throw new InvalidOperationException("The original selection or temporary preset changed.");
                    view.Remove(change.Index);
                    now = view.Read();
                }
                if (Fingerprint(view, now) != change.BeforeHash)
                    throw new InvalidOperationException("Unity did not restore the original view and screen.");
                return Finish(change, now);
            }
            catch (Exception e)
            {
                // Remove or Select may have completed before throwing. Verify
                // the entire original snapshot before releasing the token.
                try
                {
                    var observed = change.View.Read();
                    if (Fingerprint(change.View, observed) == change.BeforeHash)
                    {
                        var result = Finish(change, observed);
                        result["warning"] = e.GetBaseException().Message;
                        return result;
                    }
                }
                catch (Exception) { /* Preserve the original failure if the tab closed. */ }
                return ToolError.Make("VIEW_RESTORE_FAILED", e.GetBaseException().Message,
                    "Retry restore with the same token. If recovery is impossible, abandon the token and check the tab and temporary MCP size manually.");
            }
        }

        internal void TryRestore()
        {
            if (active != null) Restore(active.Token);
        }
    }
}
#endif
