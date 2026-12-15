// ToolError — the structured error envelope every Unity-side tool returns.
//
// Agents branch on `code` (stable token), read `error` (human text) and act on
// `suggestion`; `retryable` says whether re-sending the same call can succeed.
// Built as plain Dictionary<string, object> so MiniJSON serializes it and so
// the TS side can flag it uniformly (a result with a top-level string `error`
// renders as an MCP isError content block).

#if UNITY_EDITOR

using System.Collections.Generic;

namespace UnityMCP
{
    /// <summary>Stable error codes shared by tool results and wire-level frames.</summary>
    internal static class ToolErrorCodes
    {
        public const string InvalidArgs = "INVALID_ARGS";
        public const string UnknownTool = "UNKNOWN_TOOL";
        /// <summary>The project disables the tool (`disabledTools` in ProjectSettings/UnityMCP.json); it did not run.</summary>
        public const string ToolDisabled = "TOOL_DISABLED";
        public const string ObjectNotFound = "OBJECT_NOT_FOUND";
        public const string ConfirmRequired = "CONFIRM_REQUIRED";
        public const string PathOutsideRoot = "PATH_OUTSIDE_ROOT";
        public const string NotSupported = "NOT_SUPPORTED";
        public const string EditorBusy = "EDITOR_BUSY";
        public const string QueueFull = "QUEUE_FULL";
        public const string ServerStopping = "SERVER_STOPPING";
        public const string ToolException = "TOOL_EXCEPTION";
        public const string RequestIdConflict = "REQUEST_ID_CONFLICT";
        public const string InvalidRequest = "INVALID_REQUEST";
        public const string UnknownRequestType = "UNKNOWN_REQUEST_TYPE";
        public const string Timeout = "TIMEOUT";
        public const string ToolError = "TOOL_ERROR";
        /// <summary>A re-sent call that already started before a domain reload; it was not run again.</summary>
        public const string Interrupted = "INTERRUPTED";
        /// <summary>Stopped by unity_cancel / unity_job cancel (results carry canceled:true).</summary>
        public const string Canceled = "CANCELED";
        /// <summary>
        /// execute_menu_item: an exception escaped the item's own method (Unity
        /// caught and logged it). The item DID run; its partial work is kept.
        /// </summary>
        public const string MenuItemThrew = "MENU_ITEM_THREW";
        /// <summary>ensureFresh refused: script sources changed after their assembly was last compiled; the call was not run.</summary>
        public const string StaleAssemblies = "STALE_ASSEMBLIES";
        /// <summary>ensureFresh has insufficient checksum evidence to run the command.</summary>
        public const string FreshnessCheckIncomplete = "FRESHNESS_CHECK_INCOMPLETE";
        public const string FreshnessVerificationUnavailable = "FRESHNESS_VERIFICATION_UNAVAILABLE";
        /// <summary>manage_build: the target's platform module is not installed; refused before any build step ran.</summary>
        public const string BuildTargetUnsupported = "BUILD_TARGET_UNSUPPORTED";
        /// <summary>manage_build: the standalone Player / Dedicated Server subtarget (or its backend) is not installed; refused before any build step ran.</summary>
        public const string BuildSubtargetUnsupported = "BUILD_SUBTARGET_UNSUPPORTED";
    }

    internal static class ToolError
    {
        /// <summary>Generic envelope builder.</summary>
        public static Dictionary<string, object> Make(
            string code,
            string message,
            string suggestion = null,
            bool? retryable = null,
            Dictionary<string, object> extra = null)
        {
            var d = new Dictionary<string, object>
            {
                { "error", message ?? "" },
                { "code", code ?? ToolErrorCodes.ToolError }
            };
            if (!string.IsNullOrEmpty(suggestion)) d["suggestion"] = suggestion;
            if (retryable.HasValue) d["retryable"] = retryable.Value;
            if (extra != null)
                foreach (var kv in extra) d[kv.Key] = kv.Value;
            return d;
        }

        public static Dictionary<string, object> InvalidArgs(string message, List<object> argProblems = null, string suggestion = null)
        {
            var extra = argProblems != null && argProblems.Count > 0
                ? new Dictionary<string, object> { { "argProblems", argProblems } }
                : null;
            return Make(ToolErrorCodes.InvalidArgs, message, suggestion, false, extra);
        }

        public static Dictionary<string, object> UnknownTool(string name, string didYouMean)
        {
            var extra = new Dictionary<string, object>();
            if (!string.IsNullOrEmpty(didYouMean)) extra["didYouMean"] = didYouMean;
            return Make(ToolErrorCodes.UnknownTool, $"Unknown tool: {name}",
                didYouMean != null ? $"Did you mean '{didYouMean}'? Use unity_list_tools for the live catalog." : "Use unity_list_tools for the live catalog.",
                false, extra);
        }

        /// <summary>
        /// UNKNOWN_TOOL with the complete next call: didYouMean (tool name),
        /// didYouMeanCall {tool, params:{action}} when an action was meant, or
        /// candidates [{tool, action?}] when several tools fit equally.
        /// </summary>
        public static Dictionary<string, object> UnknownTool(string name, ToolSuggestion s)
        {
            if (s == null || s.IsEmpty) return UnknownTool(name, (string)null);
            var extra = new Dictionary<string, object>();
            string suggestion;
            if (s.Tool != null)
            {
                extra["didYouMean"] = s.Tool;
                if (s.Action != null)
                    extra["didYouMeanCall"] = new Dictionary<string, object>
                    {
                        { "tool", s.Tool },
                        { "params", new Dictionary<string, object> { { "action", s.Action } } }
                    };
                suggestion = s.Action != null
                    ? $"'{name}' is an action, not a tool: call {ToolSuggestion.CallText(s.Tool, s.Action)}. Use unity_list_tools for the live catalog."
                    : $"Did you mean '{s.Tool}'? Use unity_list_tools for the live catalog.";
            }
            else
            {
                var list = new List<object>();
                foreach (var c in s.Candidates)
                {
                    var entry = new Dictionary<string, object> { { "tool", c.Key } };
                    if (c.Value != null) entry["action"] = c.Value;
                    list.Add(entry);
                }
                extra["candidates"] = list;
                suggestion = "Several tools fit: " + string.Join(", ", s.Candidates.ConvertAll(c => ToolSuggestion.CallText(c.Key, c.Value))) +
                             ". Use unity_list_tools for the live catalog.";
            }
            return Make(ToolErrorCodes.UnknownTool, $"Unknown tool: {name}", suggestion, false, extra);
        }

        public static Dictionary<string, object> NotFound(string what, IEnumerable<string> tried = null, string suggestion = null)
        {
            var extra = new Dictionary<string, object>();
            if (tried != null) extra["tried"] = new List<object>(tried);
            return Make(ToolErrorCodes.ObjectNotFound, $"{what} not found.", suggestion, false, extra);
        }

        public static Dictionary<string, object> NotSupported(string reason, string suggestion = null) =>
            Make(ToolErrorCodes.NotSupported, reason, suggestion, false);

        /// <summary>True when <paramref name="result"/> is a tool-error dictionary; yields its code (or null when untagged).</summary>
        public static bool IsError(object result, out string code)
        {
            code = null;
            if (result is Dictionary<string, object> d && d.TryGetValue("error", out var e) && e is string)
            {
                if (d.TryGetValue("code", out var c) && c is string cs) code = cs;
                return true;
            }
            return false;
        }

        /// <summary>Tags a legacy {error:"…"} result with a generic code so clients can treat all errors alike.</summary>
        public static void EnsureCode(Dictionary<string, object> errorDict)
        {
            if (errorDict != null && !errorDict.ContainsKey("code"))
                errorDict["code"] = ToolErrorCodes.ToolError;
        }
    }
}

#endif
