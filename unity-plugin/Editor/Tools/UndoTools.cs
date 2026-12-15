// UndoTools — manage_undo: drive the Editor Undo stack (undo / redo N groups)
// and read its history. The history comes from internal UnityEditor.Undo
// APIs bound by reflection and probed per version: GetUndoList (group level —
// what the Undo History window shows) preferred, GetRecords (record level)
// as a fallback. When neither binds the tool still undoes/redoes but reports
// historyAvailable:false instead of failing.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class UndoTools
    {
        internal const int MaxSteps = 50;
        internal const int DefaultHistoryLimit = 20;
        internal const int MaxHistoryLimit = 200;

        [MCPTool("manage_undo",
            Description = "Read history or undo and redo changes. Use 1–50 groups. Includes changes made by people. Only Undo-tracked changes revert. Files already saved, created or deleted stay on disk.",
            Details = "Undo / redo Editor operations and read the Undo history. undo / redo step back or forward `steps` undo groups (default 1, max 50) — exactly like Ctrl+Z / Ctrl+Y — and return the names of the groups they reverted/re-applied. history lists the undo and redo stacks (newest first) plus the current group. Every MCP mutation is one undo group named 'MCP …'. Only Undo-tracked changes revert (scene/object edits, project settings set via manage_project_settings); files already written to disk (saved scenes, created/deleted assets, scripts) are not restored. Works in edit and play mode (play-mode edits are discarded on exit anyway).",
            Destructive = true, Tags = new[] { "editor" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "undo", "redo", "history" }, Description = "undo / redo `steps` groups, or read the history")]
        [MCPParam("steps", Type = "number", Description = "For undo/redo: number of undo groups to step (default 1, max 50). Stops early when the stack runs out.")]
        [MCPParam("limit", Type = "number", Description = "For history: max entries per stack (default 20, max 200).")]
        internal static object Manage(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
            switch (action)
            {
                case "history": return History(args);
                case "undo": return Step(args, redo: false);
                case "redo": return Step(args, redo: true);
                default: return ToolError.InvalidArgs($"Unknown action: {action}");
            }
        }

        /// <summary>Clamp a requested step count to [1, MaxSteps]; null when the value is invalid (≤ 0).</summary>
        internal static int? ClampSteps(Dictionary<string, object> args, out bool clamped)
        {
            clamped = false;
            if (!args.ContainsKey("steps") || args["steps"] == null) return 1;
            var steps = ToolRegistry.GetInt(args, "steps", 1);
            if (steps < 1) return null;
            if (steps > MaxSteps) { clamped = true; return MaxSteps; }
            return steps;
        }

        private static object History(Dictionary<string, object> args)
        {
            var limit = Math.Max(1, Math.Min(MaxHistoryLimit, ToolRegistry.GetInt(args, "limit", DefaultHistoryLimit)));
            var result = EditorStateFields();
            if (UndoHistory.TryRead(out var undo, out var redo, out var granularity))
            {
                result["historyAvailable"] = true;
                result["granularity"] = granularity;
                result["undo"] = undo.Take(limit).Cast<object>().ToList();
                result["redo"] = redo.Take(limit).Cast<object>().ToList();
                result["undoCount"] = undo.Count;
                result["redoCount"] = redo.Count;
                if (undo.Count > limit || redo.Count > limit) result["truncated"] = true;
                result["order"] = "newest first (undo[0] is what the next undo reverts; redo[0] what the next redo re-applies)";
            }
            else
            {
                result["historyAvailable"] = false;
                result["note"] = "This Unity version exposes no readable undo history (Undo.GetUndoList / GetRecords); undo/redo still work but cannot report names.";
            }
            return result;
        }

        private static object Step(Dictionary<string, object> args, bool redo)
        {
            var action = redo ? "redo" : "undo";
            var steps = ClampSteps(args, out var clamped);
            if (steps == null) return ToolError.InvalidArgs("'steps' must be ≥ 1.");

            // Only group-level history can be counted against undo steps.
            var hasHistory = UndoHistory.TryReadGroups(out var undoBefore, out var redoBefore);
            var performed = 0;
            for (var i = 0; i < steps.Value; i++)
            {
                if (hasHistory)
                {
                    var available = redo ? redoBefore.Count - performed : undoBefore.Count - performed;
                    if (available <= 0) break;
                }
                if (redo) Undo.PerformRedo(); else Undo.PerformUndo();
                performed++;
            }

            var result = EditorStateFields();
            result["action"] = action;
            result["requested"] = steps.Value;
            if (clamped) result["clamped"] = $"steps is capped at {MaxSteps}";
            result["historyAvailable"] = hasHistory;

            if (hasHistory && UndoHistory.TryReadGroups(out var undoAfter, out var redoAfter))
            {
                // Groups that moved from one stack to the other, newest first.
                var moved = redo ? redoBefore.Count - redoAfter.Count : undoBefore.Count - undoAfter.Count;
                moved = Math.Max(0, Math.Min(moved, performed));
                var source = redo ? redoBefore : undoBefore;
                result["performed"] = moved;
                result[redo ? "redone" : "undone"] = source.Take(moved).Cast<object>().ToList();
                result["undoCount"] = undoAfter.Count;
                result["redoCount"] = redoAfter.Count;
                result["nextUndo"] = undoAfter.Count > 0 ? undoAfter[0] : null;
                result["nextRedo"] = redoAfter.Count > 0 ? redoAfter[0] : null;
                if (moved < steps.Value)
                    result["note"] = moved == 0
                        ? $"Nothing to {action} — the {(redo ? "redo" : "undo")} stack is empty."
                        : $"Only {moved} of {steps.Value} step(s) were available.";
            }
            else
            {
                result["performed"] = performed;
                result["note"] = "Group-level undo history is not readable on this Unity version: the step(s) were issued but their names (and whether the stack was empty) are unknown.";
            }
            return result;
        }

        private static Dictionary<string, object> EditorStateFields() => new Dictionary<string, object>
        {
            { "currentGroup", Undo.GetCurrentGroup() },
            { "currentGroupName", Undo.GetCurrentGroupName() },
            { "isPlaying", EditorApplication.isPlaying },
            { "isCompiling", EditorApplication.isCompiling }
        };
    }

    /// <summary>
    /// Reflection binding of the internal Undo history APIs, probed once per
    /// domain. Observed on 2022.3 and 6000.x:
    ///   GetUndoList(List&lt;string&gt; groups, out int cursor[, bool serialized])
    ///     — every undo GROUP chronologically (oldest first); cursor is the
    ///       index of the last applied group (-1 = nothing to undo) and the
    ///       entries after it are the redo stack. 6000.x adds a trailing bool
    ///       (pass false — true returns an empty list).
    ///   GetRecords(List&lt;string&gt; undo, List&lt;string&gt; redo)
    ///     — individual RECORDS (a named group contributes its group name and
    ///       each record name), undo oldest first. Fallback only.
    /// </summary>
    internal static class UndoHistory
    {
        private static bool _probed;
        private static MethodInfo _getUndoList;
        private static MethodInfo _getRecords;

        internal static string BoundSignature
        {
            get { Probe(); return (_getUndoList ?? _getRecords)?.ToString(); }
        }

        private static void Probe()
        {
            if (_probed) return;
            _probed = true;
            try
            {
                var methods = typeof(Undo).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                _getUndoList = methods
                    .Where(m => m.Name == "GetUndoList")
                    .Select(m => new { m, p = m.GetParameters() })
                    .Where(x => x.p.Length >= 2
                                && x.p[0].ParameterType == typeof(List<string>)
                                && x.p[1].ParameterType == typeof(int).MakeByRefType()
                                && x.p.Skip(2).All(p => p.ParameterType == typeof(bool) || p.HasDefaultValue))
                    .OrderBy(x => x.p.Length)
                    .Select(x => x.m)
                    .FirstOrDefault();
                _getRecords = methods
                    .Where(m => m.Name == "GetRecords")
                    .Select(m => new { m, p = m.GetParameters() })
                    .Where(x => x.p.Length == 2
                                && x.p[0].ParameterType == typeof(List<string>)
                                && x.p[1].ParameterType == typeof(List<string>))
                    .Select(x => x.m)
                    .FirstOrDefault();
            }
            catch
            {
                _getUndoList = null;
                _getRecords = null;
            }
        }

        /// <summary>Group-level undo and redo stacks, each with [0] = what the next undo/redo touches.</summary>
        internal static bool TryReadGroups(out List<string> undo, out List<string> redo)
        {
            undo = new List<string>();
            redo = new List<string>();
            Probe();
            if (_getUndoList == null) return false;
            try
            {
                var parameters = _getUndoList.GetParameters();
                var all = new List<string>();
                var callArgs = new object[parameters.Length];
                callArgs[0] = all;
                callArgs[1] = 0;
                for (var i = 2; i < parameters.Length; i++)
                    callArgs[i] = parameters[i].ParameterType == typeof(bool) ? (object)false : parameters[i].DefaultValue;
                _getUndoList.Invoke(null, callArgs);
                var cursor = Math.Max(-1, Math.Min(all.Count - 1, (int)callArgs[1]));
                for (var i = cursor; i >= 0; i--) undo.Add(all[i]);
                for (var i = cursor + 1; i < all.Count; i++) redo.Add(all[i]);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityMCP] Undo.GetUndoList failed: {ex.GetBaseException().Message}");
                _getUndoList = null;
                undo.Clear();
                redo.Clear();
                return false;
            }
        }

        /// <summary>
        /// Best available history, newest first. <paramref name="granularity"/>
        /// is "groups" (one entry per Ctrl+Z step) or "records" (fallback).
        /// </summary>
        internal static bool TryRead(out List<string> undo, out List<string> redo, out string granularity)
        {
            granularity = "groups";
            if (TryReadGroups(out undo, out redo)) return true;

            granularity = "records";
            undo = new List<string>();
            redo = new List<string>();
            if (_getRecords == null) return false;
            try
            {
                _getRecords.Invoke(null, new object[] { undo, redo });
                undo.Reverse(); // oldest first → newest first; redo is already next-first
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityMCP] Undo.GetRecords failed: {ex.GetBaseException().Message}");
                undo.Clear();
                redo.Clear();
                return false;
            }
        }
    }
}

#endif
