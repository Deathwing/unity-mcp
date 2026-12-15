// MutationGate — the confirm / dryRun convention for destructive actions
// (borrowed from Unity's pipeline package):
//
//   dryRun:true  → validate and DESCRIBE the change, mutate nothing, return a
//                  preview. Wins even when confirm is also true.
//   confirm:false on an action that requires it → refuse with CONFIRM_REQUIRED
//                  (nothing happens). Only a handful of irreversible actions
//                  require confirm; most mutations merely support dryRun.
//   otherwise    → proceed (the caller performs the mutation).
//
// Pure: reads two booleans from the args and builds dictionaries.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;

namespace UnityMCP
{
    internal static class MutationGate
    {
        /// <summary>
        /// Returns null when the mutation may proceed, otherwise the response
        /// to return instead (a dryRun preview or a CONFIRM_REQUIRED error).
        /// <paramref name="preview"/> adds action-specific fields to the dryRun
        /// response (what would be deleted, where a file would land, …).
        /// </summary>
        public static Dictionary<string, object> Check(
            Dictionary<string, object> args,
            string action,
            string description,
            bool requiresConfirm,
            Func<Dictionary<string, object>> preview = null)
        {
            var dryRun = ToolRegistry.GetBool(args, "dryRun");
            var confirm = ToolRegistry.GetBool(args, "confirm");

            if (dryRun)
            {
                var d = new Dictionary<string, object>
                {
                    { "dryRun", true },
                    { "action", action },
                    { "would", description },
                    { "note", requiresConfirm
                        ? "Nothing was changed. Re-run with confirm:true (and without dryRun) to apply."
                        : "Nothing was changed. Re-run without dryRun to apply." }
                };
                if (preview != null)
                {
                    try
                    {
                        var extra = preview();
                        if (extra != null)
                            foreach (var kv in extra) d[kv.Key] = kv.Value;
                    }
                    catch (Exception ex)
                    {
                        d["previewError"] = ex.Message;
                    }
                }
                return d;
            }

            if (requiresConfirm && !confirm)
            {
                return ToolError.Make(
                    ToolErrorCodes.ConfirmRequired,
                    $"Refusing '{action}': {description}",
                    "Pass confirm:true to apply, or dryRun:true to preview what would happen.",
                    retryable: false,
                    extra: new Dictionary<string, object> { { "action", action }, { "would", description } });
            }

            return null;
        }

        /// <summary>True when the caller asked for a dry run (helper for tools that branch themselves).</summary>
        public static bool IsDryRun(Dictionary<string, object> args) => ToolRegistry.GetBool(args, "dryRun");
    }
}

#endif
