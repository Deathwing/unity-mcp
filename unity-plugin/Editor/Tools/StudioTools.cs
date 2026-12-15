using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using A = UnityMCP.GraphAuthoringApi;

namespace UnityMCP
{
    internal static class StudioTools
    {
        [MCPTool("studio_review", Tags = new[] { "authoring", "scene" }, Destructive = true, StrictParameters = true,
            Description = "Compare, approve and reverse scene layout and source edits in Unity MCP Studio. Accept, revert, reject and close require confirm:true. Use dryRun to preview.",
            Details = "prepare alternatives:[{name,changes:[{globalId,localPosition:[x,y,z]}],sources:[{path,find,replace}]}]. Use saved scene GameObjects including prefab instances and existing UTF-8 Assets/*.cs files with one unique literal match. inspect without reviewId resumes the active review across saves and restarts, including current conflicts. history returns the last 64 Studio transitions after cursor. Other actions require reviewId. select uses alternative name. lock/unlock use target (globalId or source path). accept/revert/reject/close require confirm:true. Scene edits remain unsaved. close discards reversal. If recoveryRequired, inspect and reconcile manually before closing.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "prepare", "inspect", "history", "open", "select", "lock", "unlock", "accept", "reject", "revert", "close", "contrast" })]
        [MCPParam("offset", Type = "integer", Description = "contrast prefab cursor")]
        [MCPParam("limit", Type = "integer", Description = "contrast page size (1–16)")]
        [MCPParam("alternatives", Type = "array", ItemType = "object")]
        [MCPParam("reviewId")]
        [MCPParam("expectedRevision", Type = "integer", Description = "Reject stale actions using the revision from inspect.")]
        [MCPParam("cursor", Description = "Resume history after this opaque cursor.")]
        [MCPParam("title", Description = "Name a prepared review (1–80 characters), or filter history by exact title. History also accepts reviewId.")]
        [MCPParam("actor", Description = "Self-reported label for this transition (1–48 characters), or exact actor filter for history.")]
        [MCPParam("compact", Type = "boolean", Description = "Inspect without source snapshots or full alternatives. Keeps costs, target checks and cursor.")]
        [MCPParam("alternative")]
        [MCPParam("target")]
        [MCPParam("confirm", Type = "boolean")]
        [MCPParam("dryRun", Type = "boolean")]
        internal static object Run(Dictionary<string, object> args) => Execute(args, "tool");

        internal static object FromWindow(Dictionary<string, object> args) => Execute(args, "window");

        private static string Label(Dictionary<string, object> args, string key, int limit)
        {
            if (!args.TryGetValue(key, out var raw)) return "";
            string value = (raw as string)?.Trim();
            A.Require(!string.IsNullOrEmpty(value) && value.Length <= limit && !value.Any(char.IsControl),
                key + " must be a single line of 1–" + limit + " characters.");
            return value;
        }

        private static object Execute(Dictionary<string, object> args, string origin)
        {
            try
            {
                string action = A.Str(args, "action");
                if (action == "contrast") return StudioContrast.Inspect(args);
                string actor = Label(args, "actor", 48);
                if (action == "history")
                    return StudioStore.History(A.Str(args, "cursor"), A.Str(args, "reviewId"), actor, Label(args, "title", 80));
                A.Require(action == "prepare" || !args.ContainsKey("title"), "Use title with prepare or history.");
                var review = StudioStore.Load(out var events);
                if (action == "prepare")
                {
                    A.Require(review == null || review.state == "reverted" || review.state == "rejected" || review.state == "closed",
                        "Close or resolve the current Studio review first.");
                    review = Prepare(args);
                    review.title = Label(args, "title", 80);
                    review.actor = actor;
                    review.origin = origin;
                    var gate = MutationGate.Check(args, action, "prepare " + review.alternatives.Length + " alternatives", false);
                    if (gate != null) return gate;
                }
                else
                {
                    A.Require(review != null && review.state != "closed" &&
                        ((action == "inspect" && !args.ContainsKey("reviewId")) || review.reviewId == A.Str(args, "reviewId")),
                        "Unknown or closed reviewId. Use history to check recent transitions.");
                    if (args.TryGetValue("expectedRevision", out var revision))
                        A.Require(int.TryParse(revision?.ToString(), out int expected) && expected == review.revision,
                            "Stale Studio revision. Inspect the active review again.");
                    if (action == "inspect")
                        return Describe(review, events.LastOrDefault()?.cursor ?? "", ToolRegistry.GetBool(args, "compact"));
                    review.actor = actor;
                    review.origin = origin;
                    A.Require(!review.Interrupted || action == "open" || action == "close",
                        "Recovery required. Inspect and reconcile manually, then close this review.");
                    if (action == "accept" || action == "revert") review.Validate(action == "revert");
                    var gate = MutationGate.Check(args, action, action + " " + review.Choice.name,
                        action == "accept" || action == "reject" || action == "revert" || action == "close");
                    if (gate != null) return gate;
                    switch (action)
                    {
                        case "open": StudioWindow.ShowStudio(); break;
                        case "select":
                            A.Require(review.state == "pending", "Only pending alternatives can be selected.");
                            int index = Array.FindIndex(review.alternatives, opt => opt.name == A.Str(args, "alternative"));
                            A.Require(index >= 0, "Unknown alternative.");
                            review.selected = index;
                            break;
                        case "lock":
                        case "unlock":
                            A.Require(review.state == "pending", "Only pending reviews can be locked.");
                            string target = A.Str(args, "target");
                            A.Require(review.alternatives.Any(opt => opt.moves.Any(m => m.globalId == target) || opt.sources.Any(s => s.path == target)), "Unknown target.");
                            review.eventTarget = target;
                            review.locks.Remove(target);
                            if (action == "lock") review.locks.Add(target);
                            break;
                        case "accept": review.Apply(false); break;
                        case "revert": review.Apply(true); break;
                        case "reject":
                            A.Require(review.state == "pending", "Only pending proposals can be rejected.");
                            review.state = "rejected"; break;
                        case "close": review.state = "closed"; break;
                        default: throw new ArgumentException("Unknown Studio action.");
                    }
                }
                if (action != "open" && action != "accept" && action != "revert") review.Store(action);
                StudioWindow.Refresh();
                return Describe(review);
            }
            catch (Exception ex)
            {
                // A failed operation may have advanced the revision during rollback
                // or left an interrupted receipt that the window needs to display.
                StudioWindow.Refresh();
                return ToolError.InvalidArgs("Studio review: " + ex.Message);
            }
        }

        private static object Describe(StudioReview review, string cursor = null, bool compact = false)
        {
            var result = compact ? new Dictionary<string, object> {
                ["reviewId"] = review.reviewId, ["title"] = review.title, ["state"] = review.state,
                ["revision"] = review.revision, ["selected"] = review.selected, ["locks"] = review.locks.ToArray()
            } : (Dictionary<string, object>)MiniJSON.Deserialize(JsonUtility.ToJson(review));
            result["costs"] = review.alternatives.Select(option => new Dictionary<string, object> {
                ["alternative"] = option.name, ["transforms"] = option.moves.Length, ["sourceFiles"] = option.sources.Length,
                ["movementWorldUnits"] = option.CombinedMovement
            }).ToArray();
            result["recoveryRequired"] = review.Interrupted;
            if (cursor != null)
            {
                bool approved = review.state == "accepted" || review.state == "reverting";
                var checks = review.Checks(approved).ToArray();
                result["cursor"] = cursor;
                result["alternative"] = review.Choice.name;
                result["expected"] = approved ? "proposed" : "before";
                result["checks"] = checks;
                result["conflictCount"] = checks.Count(c => !string.IsNullOrEmpty((string)c["conflict"]));
                if (review.Interrupted)
                    result["recovery"] = "Operation interrupted. Verify and reconcile all targets manually. Close with confirm:true to discard the receipt.";
            }
            return result;
        }

        private static List<object> ArrayArg(Dictionary<string, object> args, string key, int max)
        {
            if (!args.TryGetValue(key, out var value)) return new List<object>();
            A.Require(value is System.Collections.IList, key + " must be an array.");
            var list = A.Items(value);
            A.Require(list.Count <= max, key + " exceeds limit " + max);
            return list;
        }

        internal static StudioReview Prepare(Dictionary<string, object> args)
        {
            var options = new List<StudioOption>();
            int sourceBytes = 0;
            var hashes = new Dictionary<string, string>();
            foreach (var raw in ArrayArg(args, "alternatives", 4))
            {
                var opt = A.Obj(raw);
                string name = A.Str(opt, "name");
                A.Require(!string.IsNullOrWhiteSpace(name) && name.Length <= 80 && options.All(o => o.name != name), "Use distinct alternative names of 1–80 characters.");
                var moves = new List<StudioMove>();
                foreach (var item in ArrayArg(opt, "changes", 32))
                {
                    var change = A.Obj(item);
                    var coords = ArrayArg(change, "localPosition", 3);
                    A.Require(coords.Count == 3 && coords.All(x => x is float || x is double || x is int || x is long), "localPosition requires three numbers.");
                    var xyz = coords.Select(x => Convert.ToSingle(x)).ToArray();
                    A.Require(xyz.All(x => !float.IsInfinity(x) && !float.IsNaN(x)), "Coordinates must be finite.");
                    var move = StudioReview.Capture(A.Str(change, "globalId"), new Vector3(xyz[0], xyz[1], xyz[2]), hashes);
                    var root = StudioReview.Resolve(move.globalId).transform;
                    foreach (var previous in options.SelectMany(o => o.moves).Concat(moves))
                    {
                        if (move.globalId == previous.globalId && !moves.Contains(previous)) continue;
                        var other = StudioReview.Resolve(previous.globalId).transform;
                        A.Require(!root.IsChildOf(other) && !other.IsChildOf(root), "Use distinct independent layout roots in each alternative.");
                    }
                    moves.Add(move);
                }
                var sources = new List<StudioSource>();
                foreach (var item in ArrayArg(opt, "sources", 8))
                {
                    var change = A.Obj(item);
                    var source = new StudioSource { path = A.Str(change, "path") };
                    A.Require(sources.All(s => !s.path.Equals(source.path, StringComparison.OrdinalIgnoreCase)), "Duplicate source path.");
                    source.before = source.Read(out source.bom);
                    source.guid = AssetDatabase.AssetPathToGUID(source.path);
                    A.Require(!string.IsNullOrEmpty(source.guid), "Source must have an imported asset identity.");
                    string find = A.Str(change, "find");
                    A.Require(change.TryGetValue("replace", out var replacement) && replacement is string && find.Length > 0, "Supply find and replace strings.");
                    int start = source.before.IndexOf(find, StringComparison.Ordinal);
                    A.Require(start >= 0 && source.before.IndexOf(find, start + 1, StringComparison.Ordinal) < 0, "Source must contain exactly one match: " + source.path);
                    source.after = source.before.Remove(start, find.Length).Insert(start, (string)replacement);
                    A.Require(Encoding.UTF8.GetByteCount(source.after) + (source.bom ? 3 : 0) <= 65536, "Replacement exceeds 64 KiB.");
                    sourceBytes += Encoding.UTF8.GetByteCount(source.before) + Encoding.UTF8.GetByteCount(source.after);
                    A.Require(sourceBytes <= 524288, "Combined source preview exceeds 512 KiB.");
                    sources.Add(source);
                }
                A.Require(moves.Count + sources.Count > 0, "Each alternative needs changes or sources.");
                options.Add(new StudioOption { name = name, moves = moves.ToArray(), sources = sources.ToArray() });
            }
            A.Require(options.Count > 0, "Supply one to four alternatives.");
            return new StudioReview { reviewId = Guid.NewGuid().ToString("N"), alternatives = options.ToArray() };
        }
    }
}
