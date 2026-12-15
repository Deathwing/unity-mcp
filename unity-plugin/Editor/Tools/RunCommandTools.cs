// RunCommandTools — compile & execute arbitrary C# inside the Unity Editor.
//
// Compilation uses the Roslyn csc.dll bundled with the Unity editor's .NET SDK
// (the same compiler Unity uses for script compilation), run out-of-process on
// a background thread. The resulting assembly is loaded in-memory and executed
// on the main thread with Undo grouping and log capture. No domain reload, no
// temp assets — round-trip is a few seconds.
//
// Entry points, typed arguments, dry-run compilation, extra defines and
// awaited Task results bring it to parity with a pipeline `run_script`; the
// pure pieces (argument coercion, entry resolution, usage fingerprints) live
// in RunCommandArgs / RunCommandUsage so they can be unit-tested.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using UnityEditor;

using UnityEngine;

using Debug = UnityEngine.Debug;

namespace UnityMCP
{
    internal static class RunCommandTools
    {
        // Settable for tests only (a short budget keeps them fast).
        internal static int DefaultTimeoutMs = 30_000;
        // A detached job has no caller waiting on its response, so it is not bound
        // by the 30 s response budget — only by this cap (and the job's own cancel).
        internal static int DetachedDefaultTimeoutMs = 30 * 60_000;

        private static readonly Regex DefineSymbol = new Regex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

        // "path(line,col): error CS0000: message" — also matches lines without a location.
        private static readonly Regex DiagnosticLine = new Regex(
            @"^(?:(?<file>.+?)\((?<line>\d+),(?<col>\d+)(?:,\d+,\d+)?\):\s*)?(?<sev>error|warning)\s+(?<code>[A-Z]+\d+):\s*(?<msg>.*)$",
            RegexOptions.CultureInvariant);

        private sealed class RunOptions
        {
            public string Entry;
            public List<object> Args = new List<object>();
            public bool DryRun;
            public List<string> Defines = new List<string>();
            public bool UseProjectDefines = true;
            public int TimeoutMs = DefaultTimeoutMs;
            /// <summary>Keep the full result in a file when the inline copy is cut (only for recorded runs).</summary>
            public bool KeepFullResult;
            /// <summary>timeoutMs as the caller gave it (DefaultTimeoutMs when not given) — what history records.</summary>
            public int RequestedTimeoutMs = DefaultTimeoutMs;
        }

        private sealed class CompileResult
        {
            public byte[] AssemblyBytes;
            public byte[] PdbBytes;
            /// <summary>Legacy `compilationErrors` entries (null on success).</summary>
            public List<object> Errors;
            /// <summary>Structured errors AND warnings.</summary>
            public List<object> Diagnostics = new List<object>();
        }

        [MCPTool("run_command", Description = "Compile and execute C# code inside the Unity Editor (no domain reload). By default `code` is a series of statements run as a method body with common usings (System, System.Collections.Generic, System.IO, System.Linq, UnityEngine, UnityEditor); end with 'return <value>;' to return data. raw:true takes a full compilation unit (public static class McpCommand { public static object Run() { ... } }, or `entry` + `args`). Prefer codePath (a .cs file outside Assets/) for longer code: no string-escaping problems. dryRun:true only compiles. A returned Task is awaited up to timeoutMs (default 30000); one still running then answers TIMEOUT with continuationJobId: unity_job {action:\"wait\"} returns its real result, never re-run it. The result is JSON. resultTruncated:true means the inline result is partial (resultNote says what; a recorded run writes the complete data to resultPath): never treat it as complete. Console logs are captured; changes form one Undo step where the APIs support Undo. Runs are kept in session history (history, get, export, replay, clear_history; record:false for secrets). toolHints name native tools that cover the APIs used.",
            Details = "Extension methods from other namespaces (e.g. UQuery's root.Q<T>() from UnityEngine.UIElements) need that namespace in `usings`. Set raw=true to provide a full compilation unit instead; the preferred entry is public static class McpCommand { public static object Run() { ... } }, or pass `entry` (\"Ns.Type.Method\", \"Type.Method\" or \"Method\") to run any public static method and `args` (JSON array) for its parameters — numbers, strings, bools, enums (by name or number), string[]/List<string>, Vector2/3/4, Color, Quaternion ({x,y,z,w}/{r,g,b,a}) and UnityEngine.Object handles (instanceId, {instanceId}, {assetPath}, {hierarchyPath}, {name}) are coerced. Without an explicit entry, prefer the public global McpCommand.Run, then a Run matching the supplied argument count, then the sole public static method, then a matching Main. Specify a qualified entry for ambiguous candidates. Methods returning Task/Task<T> are awaited while the editor keeps running (timeoutMs, default 30000; 30 min for a detached run); a Task still running when that budget ends answers TIMEOUT with continuationJobId and stays tracked: unity_job {action:\"wait\", jobId} returns its real result. While awaiting, EditorApplication.update keeps firing but delayCall/inspector/repaint callbacks may not run in an unfocused editor: use a one-shot update callback for follow-up work. dryRun=true only compiles and returns diagnostics (errors and warnings). Compilation is seeded with the project's active scripting defines (UNITY_EDITOR etc.; useProjectDefines=false to opt out) plus any `defines`. Instead of inline `code` you can pass `codePath` (absolute path to a .cs file) — preferred for longer snippets since it avoids string-escaping mangling entirely. Console logs emitted during execution are captured and returned. Changes are grouped into a single Undo step where the APIs used support Undo. The returned value comes back as JSON: dictionaries, lists/arrays, anonymous objects, DTOs/structs (their fields, no getters run), Task<T> results and Unity structs keep their data, Unity objects become {name, type, instanceId} handles, other Unity engine classes (VisualElement, InputAction …) their text form plus scalar fields — return the properties you need — and integers beyond 2^53 are strings. Inline `result` holds up to 1000 entries per collection (10000 per flat list of strings) and ~200 KB; any cut is marked in the data AND reported before `result`: resultTruncated:true, resultNote (what is partial, where the complete data is) and resultTruncations [{path, reason, kept, originalCount, omitted}] — never treat such a `result` as complete. When the inline copy was cut, a recorded run writes the complete conversion to the file `resultPath` (read that); with record:false there is none and resultPathUnavailable says so. Cuts of the conversion itself (depth 32, 100 000 entries per collection, 1 million values for recorded runs (500 000 with record:false), ~32 MiB estimated) are final, in resultPath too (resultPathComplete:false): return less. Small scalar fields among the first 1024 outer fields take priority over samples. Each streamed file is capped at 64 MiB encoded; resultPathComplete reports completeness. The newest 20 resultPath files are kept. An exception reports its innermost cause as `error`, plus exceptionType, hResult/win32Error/ioError (locale-independent) and `exceptionChain` when it was wrapped. report=true returns the local, opt-in API usage aggregate instead of running anything. A recorded run is kept in Editor session history (survives domain reloads until restart; record:false skips it; oldest evicted beyond 50 entries or 1,048,576 serialized characters, newest entry retained; previews 1000 characters) and returns `historyId`: action \"history\" {limit, query, onlyFailed} lists earlier runs newest first, \"get\" {id} returns its retained code, args and outcome; use action \"export\" {id} to save a selected nonsecret entry as JSON, \"replay\" {id} re-runs it (args / dryRun / timeoutMs override the recorded values), \"clear_history\" empties it. When the code uses APIs a native tool already covers, the result carries `toolHints` [{tool, action, reason, example}] — call those tools (as unity_<tool>) next time instead of compiling C#; hints:false hides them. record:false: the run gets no history entry, and a cut result no resultPath file. A run that became a job — detach:true, or EDITOR_BUSY answered with a jobId — still has a job status file under <project>/Temp/UnityMCP: it holds the params (code, args) until the job ends (they resume it after a domain reload), then its response for about an hour. A Task that only outlived timeoutMs gets one with its response alone. code: avoid escaped double-quotes inside interpolated strings ($\"...\\\"...\\\"\") — they can arrive mangled and cause CS1003/CS1073 syntax errors; prefer string concatenation (\"a=\" + x) for quoted output, or use codePath. ensureFresh: STALE_ASSEMBLIES is answered after starting the import and compile. Not retryable with compilationFailed:true (fix the compile errors first) or in play mode, which defers compilation (stop play mode, refresh_assets, then re-send). Without ensureFresh the result carries staleSources when the project code it called was not the code on disk. report: {runs, failures, failureRate, topApis, couldHaveUsed — native tools whose hints fired, most frequent first}. Enable recording with env UNITY_MCP_USAGE_LOG=1 or EditorPrefs \"UnityMCP.UsageLog\"; only API member-chain fingerprints and hint keys are stored, never source.", Destructive = true, Tags = new[] { "scripts/eval" })]
        [MCPParam("action", EnumValues = new[] { "run", "history", "get", "export", "replay", "clear_history" }, Description = "run (default), history (limit, query, onlyFailed), get / export / replay (id; replay takes args/dryRun/timeoutMs overrides), clear_history.")]
        [MCPParam("id", Description = "get / export / replay: history entry id as returned in `historyId` (\"rc-12\" or just 12).")]
        [MCPParam("limit", Type = "number", Description = "history: max entries to return (default 20, max 50).")]
        [MCPParam("query", Description = "history: case-insensitive substring filter over code, codePath, entry, error and id.")]
        [MCPParam("onlyFailed", Type = "boolean", Description = "history: only runs that did not succeed (compile errors, exceptions, timeouts).")]
        [MCPParam("hints", Type = "boolean", Description = "run / replay: attach `toolHints` when the code uses APIs a native tool covers (default true). Hints never change execution.")]
        [MCPParam("record", Type = "boolean", Description = "run / replay: keep this run in session history (default true). false for code or args containing secrets: no history entry, no resultPath file.")]
        [MCPParam("code", Description = "C# statements (a full compilation unit with raw:true). One of code/codePath is required for run. Prefer concatenation to escaped quotes inside interpolated strings, or use codePath.")]
        [MCPParam("codePath", Description = "Absolute path to a .cs file run instead of code (read verbatim, not imported: keep it outside Assets/). Wins over code.")]
        [MCPParam("raw", Type = "boolean", Description = "Treat code as a full compilation unit (types, usings, attributes). Required for `entry`/`args`. Default: false — the code is wrapped as the body of McpCommand.Run().")]
        [MCPParam("usings", Type = "array", ItemType = "string", Description = "Additional using directives for snippet mode, e.g. [\"UnityEngine.UIElements\"] to make UQuery extensions (root.Q<T>()) resolve. Ignored when raw=true.")]
        [MCPParam("entry", Description = "raw:true: \"Ns.Type.Method\", \"Type.Method\" or \"Method\" (public static, non-generic; overloads by args count). Omitted: McpCommand.Run, then a Run matching the args count, the sole public static method, or Main.")]
        [MCPParam("args", Type = "array", Description = "JSON array for the entry's parameters, coerced: primitives, enums by name/number, string[]/List<string>, Vector2/3/4, Color, Quaternion, UnityEngine.Object handles (instanceId, {instanceId|assetPath|hierarchyPath|name}; a GameObject converts to a requested Component).")]
        [MCPParam("dryRun", Type = "boolean", Description = "Compile only: diagnostics (errors and warnings with file/line/column) and compileMs, nothing executed. With replay it overrides the recorded value.")]
        [MCPParam("defines", Type = "array", ItemType = "string", Description = "Extra scripting define symbols for this compilation (e.g. [\"MY_FEATURE\"]), added to the project's active defines.")]
        [MCPParam("useProjectDefines", Type = "boolean", Description = "Seed the compilation with EditorUserBuildSettings.activeScriptCompilationDefines so #if UNITY_EDITOR / platform / version symbols behave like project code (default: true).")]
        [MCPParam("timeoutMs", Type = "number", Description = "How long to await a returned Task before TIMEOUT (default 30000; detached: 30 min). The Task keeps running as job continuationJobId: unity_job wait returns its result, never re-run it. Synchronous code cannot be interrupted.")]
        [MCPParam("detach", Type = "boolean", Description = "Run as a detached job: returns {jobId, state:'queued', terminal:false, next} immediately; wait for the result with unity_job {action:'wait', jobId}. For long-running work.")]
        [MCPParam("ensureFresh", Type = "boolean", Description = "run / replay: refuse with STALE_ASSEMBLIES (code NOT run, retryable) while scripts changed after their last compile; re-send once manage_editor get_state shows ready and sourceFresh:true.")]
        [MCPParam("verificationBudgetMs", Type = "number", Description = "Optional ensureFresh preflight budget in ms. Capped to leave room for the run. Does not change timeoutMs.")]
        [MCPParam("report", Type = "boolean", Description = "Return the opt-in run_command usage aggregate instead of running anything (enable with env UNITY_MCP_USAGE_LOG=1).")]
        internal static object RunCommand(Dictionary<string, object> args)
        {
            if (ToolRegistry.GetBool(args, "report"))
                return RunCommandUsage.BuildReport(RunCommandUsage.ProjectRoot(), RunCommandUsage.IsEnabled());

            var action = ToolRegistry.GetString(args, "action", "run");
            switch (string.IsNullOrWhiteSpace(action) ? "run" : action.Trim())
            {
                // Project code the snippet calls must be the code on disk: warn
                // (or with ensureFresh refuse) when sources are not all loaded.
                case "run": return SourceFreshness.Guard(args, () => Run(args, null));
                case "history": return History(args);
                case "get": return GetHistoryEntry(args);
                case "export": return GetHistoryEntry(args, export: true);
                case "replay": return SourceFreshness.Guard(args, () => Replay(args));
                case "clear_history": return ClearHistory();
                default:
                    return Invalid($"Unknown action \"{action}\".", "Use run (default), history, get, export, replay or clear_history.");
            }
        }

        // ─── History actions ─────────────────────────────────────

        private static RunCommandHistoryStore Store => RunCommandHistoryStore.Default;

        private static object History(Dictionary<string, object> args)
        {
            var store = Store;
            var limit = Math.Max(1, Math.Min(store.Capacity, ToolRegistry.GetInt(args, "limit", 20)));
            var rows = store.Query(limit, ToolRegistry.GetString(args, "query", null), ToolRegistry.GetBool(args, "onlyFailed"))
                .Select(e => (object)RunCommandHistory.Summarize(e))
                .ToList();
            return new Dictionary<string, object>
            {
                { "success", true },
                { "entries", rows },
                { "count", rows.Count },
                { "total", store.Count },
                { "capacity", store.Capacity },
                { "retention", store.Retention() },
                { "note", "Newest first. run_command {action:'get', id} returns retained code and args; {action:'export', id} returns one selected entry to save as JSON; {action:'replay', id} re-runs one. History lives for this editor session (survives domain reloads, not restarts)." },
            };
        }

        private static object GetHistoryEntry(Dictionary<string, object> args, bool export = false)
        {
            var id = ToolRegistry.GetString(args, "id", null);
            if (string.IsNullOrWhiteSpace(id))
                return Invalid("`id` is required to select one recorded history entry.", "List ids with run_command {action:'history'}.");
            var entry = Store.Get(id);
            if (entry == null) return HistoryNotFound(id);
            if (export)
                return new Dictionary<string, object>
                {
                    { "success", true }, { "suggestedFilename", "run-command-" + entry["id"] + ".json" },
                    { "entry", entry },
                };
            var replayable = ReplayBlocker(entry, false) == null;
            return new Dictionary<string, object>
            {
                { "success", true },
                { "entry", entry },
                { "replayable", replayable },
            };
        }

        private static object ClearHistory()
        {
            var cleared = Store.Clear();
            return new Dictionary<string, object> { { "success", true }, { "cleared", cleared } };
        }

        private static object Replay(Dictionary<string, object> args)
        {
            var id = ToolRegistry.GetString(args, "id", null);
            if (string.IsNullOrWhiteSpace(id))
                return Invalid("`id` is required for action 'replay'.", "List ids with run_command {action:'history'}.");
            var entry = Store.Get(id);
            if (entry == null) return HistoryNotFound(id);

            var overrideArgs = args.TryGetValue("args", out var argsOverride) && argsOverride != null;
            var blocker = ReplayBlocker(entry, overrideArgs);
            if (blocker != null) return blocker;

            var code = RunCommandHistoryStore.Str(entry, "code");
            if (RunCommandHistoryStore.Bool(entry, "codeTruncated"))
                code = File.ReadAllText(RunCommandHistoryStore.Str(entry, "codePath")); // ReplayBlocker verified path + hash

            var runArgs = new Dictionary<string, object>
            {
                { "code", code },
                { "raw", RunCommandHistoryStore.Str(entry, "mode") == "raw" },
            };
            foreach (var key in new[] { "usings", "entry", "defines", "useProjectDefines", "timeoutMs", "dryRun" })
                if (entry.TryGetValue(key, out var v) && v != null) runArgs[key] = v;
            // The recorded default was not a choice: a detached replay gets the detached budget.
            if (runArgs.TryGetValue("timeoutMs", out var recordedTimeout) && Convert.ToInt64(recordedTimeout) == DefaultTimeoutMs) runArgs.Remove("timeoutMs");
            if (entry.TryGetValue("args", out var recordedArgs) && recordedArgs != null) runArgs["args"] = recordedArgs;
            // Per-call overrides.
            foreach (var key in new[] { "args", "dryRun", "timeoutMs", "hints", "record" })
                if (args.TryGetValue(key, out var v) && v != null) runArgs[key] = v;

            return Run(runArgs, RunCommandHistoryStore.Str(entry, "id"), RunCommandHistoryStore.Str(entry, "codePath"));
        }

        /// <summary>Why an entry cannot be replayed as recorded (null = replayable).</summary>
        private static Dictionary<string, object> ReplayBlocker(Dictionary<string, object> entry, bool argsOverridden)
        {
            if (RunCommandHistoryStore.Bool(entry, "argsOmitted") && !argsOverridden)
                return Invalid("This entry's `args` were too large to keep in the history, so it cannot be replayed as recorded.",
                    "Pass `args` with the replay call, or re-run the code with run_command directly.");
            if (!RunCommandHistoryStore.Bool(entry, "codeTruncated")) return null;
            var codePath = RunCommandHistoryStore.Str(entry, "codePath");
            if (string.IsNullOrEmpty(codePath) || !File.Exists(codePath))
                return ToolError.NotSupported("This entry's code exceeded the history size cap and only a prefix was kept, so it cannot be replayed.",
                    "Re-send the code with run_command (codePath is preferred for long snippets).");
            string current;
            try { current = File.ReadAllText(codePath); }
            catch (Exception ex) { return ToolError.NotSupported($"Cannot read codePath for replay: {ex.Message}"); }
            if (RunCommandHistory.Hash(current) != RunCommandHistoryStore.Str(entry, "codeHash"))
                return ToolError.NotSupported($"{codePath} changed since this run (content hash differs), and the history only kept a prefix of the original.",
                    "Run the current file with run_command {codePath} instead.");
            return null;
        }

        private static Dictionary<string, object> HistoryNotFound(string id)
        {
            var error = ToolError.NotFound($"run_command history entry '{id}'", null, "List ids with run_command {action:'history'}. History is per editor session.");
            error["missingReason"] = Store.MissingReason(id);
            error["retention"] = Store.Retention();
            error["retentionHint"] = "The oldest entries are evicted at the count or serialized-size limit. Clear and Editor restart also remove history. Export selected nonsecret entries before they expire.";
            error["recentIds"] = Store.RecentIds(10).Cast<object>().ToList();
            return error;
        }

        // ─── run ─────────────────────────────────────────────────

        private static object Run(Dictionary<string, object> args, string replayOf, string replayCodePath = null)
        {
            var code = ToolRegistry.GetString(args, "code");
            var codePath = ToolRegistry.GetString(args, "codePath");
            if (!string.IsNullOrEmpty(codePath))
            {
                if (!File.Exists(codePath))
                    return Invalid($"codePath not found: {codePath}", "Pass an absolute path to an existing .cs file, or use `code`.");
                try { code = File.ReadAllText(codePath); }
                catch (Exception ex)
                {
                    return Invalid($"Failed to read codePath: {ex.Message}");
                }
            }
            if (string.IsNullOrEmpty(code))
                return Invalid("one of code or codePath is required");
            var raw = ToolRegistry.GetBool(args, "raw");

            var extraUsings = new List<string>();
            if (!raw && args.TryGetValue("usings", out var usingsRaw) && usingsRaw is List<object> usingsList)
            {
                foreach (var u in usingsList)
                {
                    var ns = u?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(ns)) extraUsings.Add(ns);
                }
            }

            var options = new RunOptions();

            var entry = ToolRegistry.GetString(args, "entry", null);
            entry = string.IsNullOrWhiteSpace(entry) ? null : entry.Trim();
            if (entry != null)
            {
                if (!raw)
                    return Invalid("`entry` is only valid with raw=true: in snippet mode the code is wrapped as McpCommand.Run() and has no other entry points.",
                        "Set raw=true and provide a full compilation unit declaring the type and method named by `entry`.");
                if (!RunCommandArgs.TryParseEntry(entry, out _, out _, out var entryError))
                    return Invalid(entryError, "Use \"Ns.Type.Method\", \"Type.Method\" or \"Method\".");
                options.Entry = entry;
            }

            if (args.TryGetValue("args", out var argsRaw) && argsRaw != null)
            {
                if (!(argsRaw is List<object> argList))
                    return Invalid("`args` must be a JSON array", "Pass the entry method's arguments positionally, e.g. args: [\"Cube\", 3, {\"x\":1,\"y\":2,\"z\":3}].");
                if (argList.Count > 0 && !raw)
                    return Invalid("`args` requires raw=true and an entry method that declares parameters; the snippet wrapper McpCommand.Run() takes none.",
                        "Set raw=true and declare e.g. public static object Run(string name, int count) { ... }, or inline the values into the snippet.");
                options.Args = argList;
            }

            options.DryRun = ToolRegistry.GetBool(args, "dryRun");
            options.UseProjectDefines = ToolRegistry.GetBool(args, "useProjectDefines", true);

            if (args.TryGetValue("defines", out var definesRaw) && definesRaw != null)
            {
                if (!(definesRaw is List<object> defineList))
                    return Invalid("`defines` must be a JSON array of strings");
                foreach (var d in defineList)
                {
                    var symbol = d?.ToString()?.Trim();
                    if (string.IsNullOrEmpty(symbol)) continue;
                    if (!DefineSymbol.IsMatch(symbol))
                        return Invalid($"invalid define symbol \"{symbol}\": use letters, digits and underscores only");
                    if (!options.Defines.Contains(symbol)) options.Defines.Add(symbol);
                }
            }

            options.TimeoutMs = ToolRegistry.GetInt(args, "timeoutMs", DefaultTimeoutMs);
            if (options.TimeoutMs <= 0)
                return Invalid("`timeoutMs` must be a positive number of milliseconds");
            options.RequestedTimeoutMs = options.TimeoutMs;
            if (McpCancellation.IsDetached && !(args.TryGetValue("timeoutMs", out var explicitTimeout) && explicitTimeout != null))
                options.TimeoutMs = DetachedDefaultTimeoutMs;

            var meta = new RunMeta
            {
                CodePath = string.IsNullOrEmpty(codePath) ? replayCodePath : codePath,
                ReplayOf = replayOf,
                Record = ToolRegistry.GetBool(args, "record", true),
                ShowHints = ToolRegistry.GetBool(args, "hints", true),
            };
            return RunRecordedAsync(code, raw, extraUsings, options, meta);
        }

        private sealed class RunMeta
        {
            public string CodePath;
            public string ReplayOf;
            public bool Record = true;
            public bool ShowHints = true;
            /// <summary>History id once recorded (a timed-out Task's late result updates that entry).</summary>
            public string HistoryId;
            /// <summary>A late result that arrived before the history entry existed.</summary>
            public Dictionary<string, object> LateResponse;
            public long LateDurationMs;
            public List<string> HintKeys;
        }

        /// <summary>
        /// Wraps <see cref="RunCommandAsync"/>: computes the native-tool hints
        /// (pure scan of the code — never blocks execution), attaches them as
        /// `toolHints`, and records the invocation in the session history.
        /// Hint/history failures are swallowed; they must never change the run.
        /// </summary>
        private static async Task<object> RunRecordedAsync(string code, bool raw, List<string> extraUsings, RunOptions options, RunMeta meta)
        {
            List<RunCommandHints.Rule> hintRules;
            try { hintRules = RunCommandHints.Match(code); }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityMCP] run_command hint scan failed: {ex.Message}");
                hintRules = new List<RunCommandHints.Rule>();
            }
            var hintKeys = RunCommandHints.Keys(hintRules);
            List<string> warnings;
            try { warnings = RunCommandHints.Warnings(code); }
            catch { warnings = new List<string>(); }
            // record:false keeps secrets out of history, so nothing is written to disk either.
            options.KeepFullResult = meta.Record;
            meta.HintKeys = hintKeys;

            var watch = Stopwatch.StartNew();
            object response;
            // Code that imports a .unitypackage can open Unity's modal package trust prompt; while it
            // runs, the modal watchdog reports such a window as probably that security prompt (any language).
            var packageImport = !options.DryRun && hintKeys.Contains("unitypackage_import");
            if (packageImport) LongOperations.BeginPackageImport();
            try
            {
                response = await RunCommandAsync(code, raw, extraUsings, options, hintKeys, meta);
            }
            catch (Exception ex)
            {
                watch.Stop();
                if (meta.Record)
                    TryRecordHistory(code, raw, extraUsings, options, meta, new Dictionary<string, object>
                    {
                        { "success", false }, { "code", "TOOL_EXCEPTION" }, { "error", $"{ex.GetType().Name}: {ex.Message}" },
                    }, watch.ElapsedMilliseconds, hintKeys);
                throw;
            }
            finally
            {
                if (packageImport) LongOperations.EndPackageImport();
            }
            watch.Stop();

            if (response is Dictionary<string, object> dict)
            {
                if (meta.ShowHints && hintRules.Count > 0)
                    dict["toolHints"] = RunCommandHints.ToPayload(hintRules);
                if (warnings.Count > 0)
                    dict["warnings"] = warnings.Cast<object>().ToList();
                if (meta.ReplayOf != null)
                    dict["replayOf"] = meta.ReplayOf;
                if (meta.Record)
                {
                    var id = TryRecordHistory(code, raw, extraUsings, options, meta, dict, watch.ElapsedMilliseconds, hintKeys);
                    if (id != null) dict["historyId"] = id;
                    meta.HistoryId = id;
                    if (meta.LateResponse != null) RecordLateOutcome(meta, meta.LateResponse, meta.LateDurationMs);
                }
            }
            return response;
        }

        /// <summary>A timed-out Task settled: its history entry shows the real outcome, not TIMEOUT.</summary>
        private static void RecordLateOutcome(RunMeta meta, Dictionary<string, object> late, long durationMs)
        {
            if (meta == null || !meta.Record) return;
            if (meta.HistoryId == null)
            {
                meta.LateResponse = late;
                meta.LateDurationMs = durationMs;
                return;
            }
            try
            {
                Store.Update(meta.HistoryId, e =>
                {
                    foreach (var key in new[] { "error", "errorCode", "resultPreview", "resultTruncated", "resultNote", "resultPath" }) e.Remove(key);
                    RunCommandHistory.ApplyOutcome(e, late, durationMs, meta.HintKeys);
                    e["settledAfterTimeout"] = true;
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityMCP] run_command history could not record a late result: {ex.Message}");
            }
        }

        private static string TryRecordHistory(string code, bool raw, List<string> extraUsings, RunOptions options, RunMeta meta,
            Dictionary<string, object> response, long durationMs, List<string> hintKeys)
        {
            try
            {
                var entry = RunCommandHistory.BuildRequest(code, meta.CodePath, raw, raw ? null : extraUsings, options.Entry,
                    options.Args, options.Defines, options.UseProjectDefines, options.RequestedTimeoutMs, options.DryRun, meta.ReplayOf);
                RunCommandHistory.ApplyOutcome(entry, response, durationMs, hintKeys);
                return Store.Add(entry);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityMCP] run_command history could not record this run: {ex.Message}");
                return null;
            }
        }

        private static Dictionary<string, object> Invalid(string error, string suggestion = null)
        {
            var response = new Dictionary<string, object>
            {
                { "success", false },
                { "error", error },
                { "code", "INVALID_ARGS" },
            };
            if (!string.IsNullOrEmpty(suggestion)) response["suggestion"] = suggestion;
            return response;
        }

        private static async Task<object> RunCommandAsync(string code, bool raw, List<string> extraUsings, RunOptions options, List<string> hintKeys = null, RunMeta meta = null)
        {
            // In snippet mode, hoist any leading `using`/`extern alias`
            // directives out of the method body (C# forbids them there) and
            // remember how many generated lines precede the snippet so compiler
            // errors can be mapped back to snippet-relative line numbers.
            string source;
            int offset;
            if (raw)
            {
                source = code;
                offset = 0;
            }
            else
            {
                source = WrapSnippet(code, extraUsings, out var preludeLines);
                offset = preludeLines;
            }

            // Capture editor state on the main thread; compile on a worker.
            var contentsPath = EditorApplication.applicationContentsPath;
            var references = CollectReferencePaths();
            var defines = new List<string>();
            if (options.UseProjectDefines)
            {
                try
                {
                    foreach (var d in EditorUserBuildSettings.activeScriptCompilationDefines ?? Array.Empty<string>())
                        if (!string.IsNullOrEmpty(d) && DefineSymbol.IsMatch(d) && !defines.Contains(d)) defines.Add(d);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[UnityMCP] run_command: could not read project defines: {ex.Message}");
                }
            }
            foreach (var d in options.Defines)
                if (!defines.Contains(d)) defines.Add(d);

            // Distinct per compile so repeated in-memory loads never collide.
            var assemblyName = "McpCommand_" + Guid.NewGuid().ToString("N").Substring(0, 8);

            var usageEnabled = RunCommandUsage.IsEnabled();
            var projectRoot = usageEnabled ? RunCommandUsage.ProjectRoot() : null;
            long compileMs = 0;
            long executeMs = 0;

            void RecordUsage(bool ok)
            {
                if (usageEnabled) RunCommandUsage.Record(projectRoot, ok, compileMs, executeMs, code, hintKeys);
            }

            McpProgress.ReportJobPhase("Compiling command");
            var compileWatch = Stopwatch.StartNew();
            var compile = await Task.Run(() => CompileWithCsc(source, contentsPath, references, offset, defines, assemblyName));
            compileWatch.Stop();
            compileMs = compileWatch.ElapsedMilliseconds;
            // The await continuation resumes on Unity's SynchronizationContext →
            // we are back on the main thread for execution.

            if (compile.Errors != null)
            {
                var errorCount = compile.Diagnostics.Count(d => d is Dictionary<string, object> dd && dd.TryGetValue("severity", out var s) && s as string == "error");
                var response = new Dictionary<string, object>
                {
                    { "success", false },
                    { "error", errorCount > 0 ? $"Compilation failed with {errorCount} error(s)." : "Compilation failed." },
                    { "code", "COMPILE_FAILED" },
                    { "compilationErrors", compile.Errors },
                    { "diagnostics", compile.Diagnostics },
                    { "compileMs", compileMs },
                    { "assemblyName", assemblyName },
                    { "hint", raw
                        ? "Fix the compilation errors in the compilation unit."
                        : "Fix the compilation errors. Remember the code runs inside a method body; use raw=true for type/class definitions." }
                };
                RecordUsage(false);
                return response;
            }

            if (options.DryRun)
            {
                var response = new Dictionary<string, object>
                {
                    { "success", true },
                    { "dryRun", true },
                    { "diagnostics", compile.Diagnostics },
                    { "warningCount", compile.Diagnostics.Count },
                    { "compileMs", compileMs },
                    { "assemblyName", assemblyName },
                };
                RecordUsage(true);
                return response;
            }

            Assembly assembly;
            try
            {
                // Loading the PDB alongside gives exception stack traces real
                // file:line info instead of bare IL offsets.
                assembly = compile.PdbBytes != null
                    ? Assembly.Load(compile.AssemblyBytes, compile.PdbBytes)
                    : Assembly.Load(compile.AssemblyBytes);
            }
            catch (Exception ex)
            {
                RecordUsage(false);
                return new Dictionary<string, object>
                {
                    { "success", false },
                    { "error", $"Failed to load compiled assembly: {ex.Message}" },
                    { "code", "TOOL_ERROR" },
                    { "compileMs", compileMs },
                    { "assemblyName", assemblyName },
                };
            }

            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException rtle) { types = rtle.Types.Where(t => t != null).ToArray(); }

            MethodInfo method;
            string resolveError;
            if (options.Entry != null)
                method = RunCommandArgs.ResolveEntry(types, options.Entry, options.Args.Count, out resolveError);
            else
                method = RunCommandArgs.ResolveDefaultEntry(types, options.Args.Count, out resolveError);
            if (method == null)
            {
                RecordUsage(false);
                return new Dictionary<string, object>
                {
                    { "success", false },
                    { "error", resolveError ?? "No public static Run() method found in the compiled code." },
                    { "code", "INVALID_ARGS" },
                    { "suggestion", options.Entry != null
                        ? "Check `entry` against the types and public static methods declared in the code."
                        : "Define `public static object Run()` (or pass `entry`)." },
                    { "compileMs", compileMs },
                    { "assemblyName", assemblyName },
                };
            }

            if (!RunCommandArgs.BindArguments(method, options.Args, out var bound, out var bindError))
            {
                RecordUsage(false);
                return new Dictionary<string, object>
                {
                    { "success", false },
                    { "error", $"Cannot bind `args` to {RunCommandArgs.MethodDisplayName(method)}: {bindError}" },
                    { "code", "INVALID_ARGS" },
                    { "suggestion", "Match `args` positionally to the entry method's parameters; see the tool description for the accepted JSON shapes." },
                    { "compileMs", compileMs },
                    { "assemblyName", assemblyName },
                };
            }

            var entryName = RunCommandArgs.MethodDisplayName(method);

            var logs = new List<object>();
            void CaptureLog(string message, string stackTrace, LogType type)
            {
                if (logs.Count >= 200) return;
                var entry = new Dictionary<string, object> { { "type", type.ToString() }, { "message", message } };
                if (type is LogType.Error or LogType.Exception && !string.IsNullOrEmpty(stackTrace))
                    entry["stackTrace"] = stackTrace.Length > 2000 ? stackTrace.Substring(0, 2000) : stackTrace;
                logs.Add(entry);
            }

            void AddCommon(Dictionary<string, object> response)
            {
                response["compileMs"] = compileMs;
                response["executeMs"] = executeMs;
                response["assemblyName"] = assemblyName;
                response["entry"] = entryName;
                if (compile.Diagnostics.Count > 0) response["diagnostics"] = compile.Diagnostics;
                if (logs.Count > 0) response["logs"] = logs;
            }

            // A cooperative cancellation (unity_cancel / unity_job cancel) is not a
            // failure of the agent's code: report it as canceled so job / batch
            // bookkeeping classifies it correctly — whether it was thrown
            // synchronously or ended an async entry's Task as Canceled.
            Dictionary<string, object> CanceledResponse()
            {
                var canceled = new Dictionary<string, object>
                {
                    { "success", false },
                    { "canceled", true },
                    { "error", "Canceled by client request while executing — the code stopped at UnityMCP.McpCancellation.ThrowIfCancellationRequested(); it may have partially executed (Ctrl+Z reverts registered changes)." },
                    { "code", "CANCELED" },
                };
                AddCommon(canceled);
                return canceled;
            }

            // `root` is the agent's own exception (our Invoke / Task wrapper already
            // removed). The headline is the innermost actionable one, so a failure
            // the agent's code wrapped in reflection shows its real cause the first
            // time; exceptionChain keeps every level with its own stack.
            Dictionary<string, object> ExceptionResponse(Exception root)
            {
                var actionable = ExceptionReport.Actionable(root) ?? root;
                if (actionable is OperationCanceledException && McpCancellation.IsCancellationRequested) return CanceledResponse();
                var response = new Dictionary<string, object>
                {
                    { "success", false },
                    { "error", ExceptionReport.Headline(actionable) },
                    { "code", "TOOL_ERROR" },
                    { "stackTrace", RemapStackTrace(ExceptionReport.TrimStack(ExceptionReport.StackOf(actionable), 20) ?? "", offset) },
                    { "hint", "The command may have partially executed. Check state before retrying; Undo (Ctrl+Z) reverts registered changes." }
                };
                ExceptionReport.AddTo(response, root, s => RemapStackTrace(s, offset));
                AddCommon(response);

                // Unity often logs the REAL cause to the console (only) while
                // the thrown exception is a misleading downstream effect — e.g.
                // AddComponent of an Editor-folder script logs "Can't add script
                // behaviour ... it is an editor script" and then the null
                // component makes a later call throw "Non-static method requires
                // a target". Surface any error/exception logs captured during
                // this run so that root cause isn't buried in the console.
                var errorLogs = logs
                    .OfType<Dictionary<string, object>>()
                    .Where(l => l.TryGetValue("type", out var t) &&
                                (t?.ToString() == "Error" || t?.ToString() == "Exception"))
                    .Select(l => l.TryGetValue("message", out var m) ? m?.ToString() : null)
                    .Where(m => !string.IsNullOrEmpty(m))
                    .ToList();
                if (errorLogs.Count > 0)
                    response["consoleErrors"] = new List<object>(errorLogs.Cast<object>());
                return response;
            }

            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName("MCP run_command");
            var undoGroup = Undo.GetCurrentGroup();
            Application.logMessageReceived += CaptureLog;
            var executeWatch = Stopwatch.StartNew();

            try
            {
                McpProgress.ReportJobPhase("Executing " + entryName);
                object result;
                var invocationId = McpCancellation.CurrentRequestId;
                using (invocationId == null ? null : new MCPServer.SynchronousCommandScope(invocationId))
                    result = method.Invoke(null, bound);

                if (result is Task task)
                {
                    // Await on the Unity synchronization context so the editor
                    // keeps pumping (and MCP heartbeats keep flowing) while the
                    // agent's task runs — EditorApplication.update, that is: an
                    // unfocused editor can hold delayCall / inspector updates back.
                    // Cancellation belongs to the invoked code. Its Task settles only after
                    // async cleanup completes. The ordinary timeout still bounds this await.
                    var remaining = options.TimeoutMs - (int)executeWatch.ElapsedMilliseconds;
                    if (remaining < 1) remaining = 1;
                    Task finished;
                    using (var timer = new System.Threading.CancellationTokenSource())
                    {
                        finished = await Task.WhenAny(task, Task.Delay(remaining, timer.Token));
                        timer.Cancel();
                    }
                    // With a saturated job registry, keep ownership on this relay until
                    // settlement. Returning a timeout without a job would orphan the Task.
                    var requestId = McpCancellation.CurrentTool == "run_command" ? McpCancellation.CurrentRequestId : null;
                    if (finished != task && requestId != null &&
                        !JobRegistry.TrackContinuation(requestId, "run_command", options.TimeoutMs, McpCancellation.CaptureCancel()))
                        finished = await Task.WhenAny(task);
                    if (finished != task)
                    {
                        executeMs = executeWatch.ElapsedMilliseconds;
                        // The Task keeps running: track it to its real result
                        // under the request id (= the job id of a detached call)
                        // instead of letting a TIMEOUT read as the final word.
                        // Only a top-level run_command owns its request id (not one nested in a batch).
                        var timeoutResponse = new Dictionary<string, object>
                        {
                            { "success", false },
                            { "code", "TIMEOUT" },
                            { "retryable", false },
                            { "taskStillRunning", true },
                        };
                        if (requestId != null)
                        {
                            TrackLateResult(task, requestId, options.TimeoutMs, executeWatch, meta, entryName, timeoutResponse,
                                () => { var r = new Dictionary<string, object> { { "success", true } }; AddResult(r, TaskResult(task), options.KeepFullResult); AddCommon(r); return r; },
                                inner => ExceptionResponse(inner));
                            timeoutResponse["continuationJobId"] = requestId;
                            timeoutResponse["error"] = $"The Task returned by {entryName} did not complete within {options.TimeoutMs} ms. It keeps running and is still tracked: unity_job {{action:'wait', jobId:'{requestId}'}} returns its final result — wait for that and do NOT re-run the call (unity_job cancel signals UnityMCP.McpCancellation.Token to it). Later logs go to the Unity console only.";
                            timeoutResponse["suggestion"] = "Wait for the continuation job's real result (unity_job wait). Next time pass a larger timeoutMs, or detach:true (a detached run is not bound by the 30 s default).";
                        }
                        else
                        {
                            timeoutResponse["error"] = $"The Task returned by {entryName} did not complete within {options.TimeoutMs} ms. It keeps running detached in the editor; later logs go to the Unity console only.";
                            timeoutResponse["suggestion"] = "Raise timeoutMs, or split the work so each run_command finishes within the budget.";
                        }
                        AddCommon(timeoutResponse);
                        RecordUsage(false);
                        return timeoutResponse;
                    }
                    if (IsCanceledByClient(task))
                    {
                        executeMs = executeWatch.ElapsedMilliseconds;
                        var canceledResponse = CanceledTaskResponse(entryName);
                        AddCommon(canceledResponse);
                        RecordUsage(false);
                        return canceledResponse;
                    }
                    if (task.IsFaulted)
                    {
                        executeMs = executeWatch.ElapsedMilliseconds;
                        var faultResponse = ExceptionResponse(FaultOf(task));
                        RecordUsage(false);
                        return faultResponse;
                    }
                    if (task.IsCanceled)
                    {
                        executeMs = executeWatch.ElapsedMilliseconds;
                        RecordUsage(false);
                        if (McpCancellation.IsCancellationRequested) return CanceledResponse();
                        var canceledResponse = new Dictionary<string, object>
                        {
                            { "success", false },
                            { "error", $"The Task returned by {entryName} was canceled." },
                            { "code", "TOOL_ERROR" },
                        };
                        AddCommon(canceledResponse);
                        return canceledResponse;
                    }
                    result = TaskResult(task);
                }

                executeMs = executeWatch.ElapsedMilliseconds;
                var response = new Dictionary<string, object> { { "success", true } };
                AddResult(response, result, options.KeepFullResult);
                AddCommon(response);
                RecordUsage(true);
                return response;
            }
            catch (TargetInvocationException tie)
            {
                // tie is our own Invoke wrapper: the agent's exception is its inner one.
                executeMs = executeWatch.ElapsedMilliseconds;
                var response = ExceptionResponse(tie.InnerException ?? tie);
                RecordUsage(false);
                return response;
            }
            finally
            {
                Application.logMessageReceived -= CaptureLog;
                Undo.CollapseUndoOperations(undoGroup);
            }
        }

        /// <summary>
        /// task.Exception is the Task machinery's AggregateException: report from the agent's exception —
        /// the single inner one, or the aggregate when the Task carried several (Task.WhenAll).
        /// </summary>
        internal static Exception FaultOf(Task task)
        {
            var agg = task.Exception;
            return agg == null ? new Exception("Task faulted") : agg.InnerExceptions.Count == 1 ? agg.InnerExceptions[0] : agg;
        }

        /// <summary>
        /// Fields RunRecordedAsync and the freshness guard attach to the immediate answer (the TIMEOUT
        /// dictionary itself): the recorded late result carries them too, since for a detached run that
        /// answer is never seen (the job keeps waiting for the Task instead).
        /// </summary>
        internal static readonly string[] CarriedToLateResult = { "staleSources", "warnings", "toolHints", "historyId", "replayOf" };

        internal static void CarryOver(Dictionary<string, object> from, Dictionary<string, object> into)
        {
            if (from == null || into == null) return;
            foreach (var key in CarriedToLateResult)
                if (!into.ContainsKey(key) && from.TryGetValue(key, out var value)) into[key] = value;
        }

        /// <summary>A Task that stopped because unity_cancel / unity_job cancel signaled McpCancellation.Token.</summary>
        private static bool IsCanceledByClient(Task task)
        {
            if (!McpCancellation.IsCancellationRequested) return false;
            if (task.IsCanceled) return true;
            return task.IsFaulted && FaultOf(task) is OperationCanceledException;
        }

        private static Dictionary<string, object> CanceledTaskResponse(string entryName) => new Dictionary<string, object>
        {
            { "success", false },
            { "canceled", true },
            { "code", ToolErrorCodes.Canceled },
            { "error", $"Canceled by client request: the Task returned by {entryName} stopped at UnityMCP.McpCancellation.Token; it may have partially executed (Ctrl+Z reverts registered changes)." },
        };

        /// <summary>
        /// After a TIMEOUT: when the Task settles, record its real outcome in
        /// the job (JobRegistry.SettleContinuation) and in the history entry.
        /// Runs on the main thread, where the result can be serialized.
        /// </summary>
        private static void TrackLateResult(Task task, string requestId, int timeoutMs, Stopwatch executeWatch, RunMeta meta, string entryName,
            Dictionary<string, object> timeoutResponse, Func<Dictionary<string, object>> success, Func<Exception, Dictionary<string, object>> failure)
        {
            TaskScheduler scheduler;
            try { scheduler = TaskScheduler.FromCurrentSynchronizationContext(); }
            catch (InvalidOperationException) { scheduler = TaskScheduler.Default; }
            task.ContinueWith(done =>
            {
                Dictionary<string, object> late;
                try
                {
                    if (IsCanceledByClient(done)) late = CanceledTaskResponse(entryName);
                    else if (done.IsFaulted) late = failure(FaultOf(done));
                    else if (done.IsCanceled) late = new Dictionary<string, object> { { "success", false }, { "error", $"The Task returned by {entryName} was canceled." }, { "code", "TOOL_ERROR" } };
                    else late = success();
                }
                catch (Exception ex)
                {
                    late = new Dictionary<string, object> { { "success", false }, { "error", $"The Task settled but its result could not be recorded: {ex.Message}" }, { "code", ToolErrorCodes.ToolException } };
                }
                late["executeMs"] = executeWatch.ElapsedMilliseconds;
                late["settledAfterTimeout"] = true;
                late["timedOutAfterMs"] = (long)timeoutMs;
                // Attached to the TIMEOUT answer on this thread right after it returned, before this continuation ran.
                CarryOver(timeoutResponse, late);
                JobRegistry.SettleContinuation(requestId, MiniJSON.Serialize(new Dictionary<string, object> { { "id", requestId }, { "result", late } }));
                RecordLateOutcome(meta, late, executeWatch.ElapsedMilliseconds);
            }, System.Threading.CancellationToken.None, TaskContinuationOptions.None, scheduler);
        }

        /// <summary>Result of a completed Task&lt;T&gt;; null for plain Task / Task&lt;VoidTaskResult&gt;.</summary>
        internal static object TaskResult(Task task) => JsonValue.TaskResult(task);

        // ─── Result shaping ──────────────────────────────────────

        /// <summary>Entries kept per list / dictionary / object in the inline result.</summary>
        internal const int InlineMaxElements = 1000;
        /// <summary>
        /// Entries kept per flat list of strings (asset paths, GUIDs, names) in the inline
        /// result: InlineMaxBytes is what bounds a list of long paths. Numbers and bools keep
        /// InlineMaxElements (10 000 mesh indices are ~30k tokens, rarely what was wanted).
        /// </summary>
        internal const int InlineMaxStringElements = 10_000;
        /// <summary>Approximate inline result size (characters); a larger response would also miss the replay cache.</summary>
        internal const long InlineMaxBytes = 200_000;
        private const int MaxKeptFullResults = 20;
        internal static long MaxEncodedResultBytes = 64L * 1024 * 1024;
        private const int MaxReportedTruncations = 20;
        private const int MaxNamedCuts = 3;

        /// <summary>
        /// Why a record:false run has no resultPath. Only what record:false guarantees: a
        /// detached or timed-out run still has a job status file (JobRegistry) with its response.
        /// </summary>
        internal const string NotRecordedReason = "record:false: no resultPath file (and no history entry) is written for this run";

        // Settable for tests only: where complete results are written (null = <project>/Library/UnityMCP/run-command-results).
        internal static string FullResultDirectory;

        /// <summary>
        /// Converts the returned value ONCE (anonymous objects, DTOs, Task&lt;T&gt;
        /// payloads, nested collections and Unity structs keep their data; ids
        /// beyond 2^53 become strings) and puts a copy cut to the inline budget
        /// into `result` (the original objects are never enumerated twice: lazy
        /// sequences run agent code). A cut result never reads as complete: its
        /// report comes BEFORE `result`, so a reader that only sees the head of
        /// a long answer still sees it — resultTruncated, resultNote (what is
        /// partial and where the complete data is), resultTruncations [{path,
        /// reason, kept, originalCount, omitted}] — and an inline cut either
        /// writes the complete conversion to resultPath (recorded runs) or says
        /// why there is none in resultPathUnavailable.
        /// </summary>
        internal static void AddResult(Dictionary<string, object> response, object value, bool keepFull)
        {
            var full = new JsonValue
            {
                PrioritizeRootScalars = true, MaxDepth = 32, MaxElements = 100_000,
                MaxNodes = keepFull ? 1_000_000 : 500_000, MaxBytes = 32L * 1024 * 1024
            };
            var data = full.ToJson(value);
            var inline = new JsonValue { MaxElements = InlineMaxElements, MaxStringElements = InlineMaxStringElements, MaxBytes = InlineMaxBytes };
            var shown = inline.Shrink(data);

            var count = full.TruncationCount + inline.TruncationCount;
            if (count == 0)
            {
                response["result"] = shown;
                return;
            }

            string path = null;
            string unavailable = null;
            if (inline.Truncated)
            {
                if (!keepFull) unavailable = NotRecordedReason;
                else
                {
                    path = TryWriteFullResult(data, full, out var writeError);
                    if (path == null) unavailable = "writing the complete copy failed: " + writeError;
                }
            }

            response["resultTruncated"] = true;
            var note = TruncationNote(full, inline, path != null, keepFull, unavailable);
            if (note != null) response["resultNote"] = note;
            // The inline cuts first: they are what resultPath resolves, and the list is capped.
            var cuts = new List<object>(inline.Truncations);
            cuts.AddRange(full.Truncations);
            if (cuts.Count > MaxReportedTruncations) cuts.RemoveRange(MaxReportedTruncations, cuts.Count - MaxReportedTruncations);
            response["resultTruncations"] = cuts;
            if (count > cuts.Count) response["resultTruncationCount"] = (long)count;
            if (path != null)
            {
                response["resultPath"] = path;
                response["resultPathComplete"] = ConversionComplete(full);
            }
            if (unavailable != null) response["resultPathUnavailable"] = unavailable;
            response["result"] = shown;
        }

        private static readonly HashSet<string> DataCutReasons = new HashSet<string> { "max depth", "max elements", "size cap", "string length", "engine object" };

        /// <summary>
        /// The conversion lost nothing: no cut (depth, entries, size, engine objects) and no
        /// enumeration that threw part-way. Otherwise the resultPath file is short too
        /// (complete:false, resultPathComplete:false).
        /// </summary>
        private static bool ConversionComplete(JsonValue full) => full.CutCount == 0 && full.EnumerationErrorCount == 0;

        /// <summary>
        /// One sentence for a result that lost data: what was cut (kept of originalCount)
        /// and where the complete data is, and any enumeration that threw part-way (its
        /// items after the throw are missing). Null when nothing was cut (only cycle /
        /// unsupported markers or a single value's error, which no other read would fill in).
        /// </summary>
        internal static string TruncationNote(JsonValue full, JsonValue inline, bool written, bool recorded, string unavailable)
        {
            if (!inline.Truncated && ConversionComplete(full)) return null;
            var text = new StringBuilder("PARTIAL result");
            if (inline.Truncated)
            {
                text.Append(": the inline copy was cut to fit the response (").Append(DescribeCuts(inline.Truncations, inline.TruncationCount)).Append(").");
                if (written)
                    // A conversion cut or an enumeration that threw left the file short too (said below; complete:false).
                    text.Append(ConversionComplete(full)
                        ? " The complete result is in the file resultPath: read it there, `result` is not complete."
                        : " More of it is in the file resultPath, which is not complete either (see below): read it there, `result` is not complete.");
                else if (!recorded)
                    text.Append(" No complete copy was written: a record:false run gets no resultPath file. Write the data to a file in your code and return its path and count" +
                                " (or re-run with record:true, but not when the code or args hold secrets: a recorded run keeps them in the session history).");
                else text.Append(" No complete copy exists (").Append(unavailable).Append("): write the data to a file in your code and return its path and count.");
            }
            if (full.CutCount > 0)
            {
                var conversionCuts = full.Truncations.OfType<Dictionary<string, object>>().Where(t => DataCutReasons.Contains(t["reason"] as string ?? "")).Cast<object>().ToList();
                text.Append(inline.Truncated ? " Also, parts" : ": parts").Append(" of the value were not converted at all (")
                    .Append(DescribeCuts(conversionCuts, full.CutCount)).Append(written ? "; not in resultPath either" : "").Append("): return a narrower value or the properties you need.");
            }
            if (full.EnumerationErrorCount > 0)
            {
                var threw = full.Truncations.OfType<Dictionary<string, object>>().Where(t => t["reason"] as string == "error" && t.ContainsKey("kept"));
                text.Append(inline.Truncated || full.CutCount > 0 ? " Also, enumerating" : ": enumerating").Append(" stopped at an exception (")
                    .Append(DescribeThrows(threw, full.EnumerationErrorCount)).Append("): the items after it are missing").Append(written ? ", in resultPath too" : "")
                    .Append(", and no other read fills them in: catch the exception per item in your code to get the rest.");
            }
            return text.ToString();
        }

        /// <summary>"$.deps: threw after 1852 entries (InvalidOperationException: lookup failed)" (the first few, then "and N more").</summary>
        private static string DescribeThrows(IEnumerable<Dictionary<string, object>> errors, int total)
        {
            var parts = new List<string>();
            foreach (var t in errors)
            {
                if (parts.Count == MaxNamedCuts) break;
                var path = t.TryGetValue("path", out var p) ? p as string : "$";
                var detail = t.TryGetValue("detail", out var d) && d is string s ? " (" + s + ")" : "";
                parts.Add($"{path}: threw after {t["kept"]} entries{detail}");
            }
            if (total > parts.Count) parts.Add($"{total - parts.Count} more (resultTruncations lists up to {MaxReportedTruncations})");
            return string.Join(", ", parts);
        }

        /// <summary>"$.paths: 1000 of 1852 entries kept, $.log: string length" (the first few cuts, then "and N more").</summary>
        private static string DescribeCuts(IEnumerable<object> truncations, int total)
        {
            var parts = new List<string>();
            foreach (var t in truncations.OfType<Dictionary<string, object>>())
            {
                if (parts.Count == MaxNamedCuts) break;
                var path = t.TryGetValue("path", out var p) ? p as string : "$";
                var reason = t.TryGetValue("reason", out var r) ? r as string : "cut";
                if (t.TryGetValue("kept", out var kept) && t.TryGetValue("originalCount", out var original))
                    parts.Add($"{path}: {kept} of {original} entries kept ({reason})");
                else if (t.TryGetValue("kept", out kept))
                    parts.Add($"{path}: first {kept} entries kept ({reason})");
                else if (t.TryGetValue("keptLength", out var keptLength) && t.TryGetValue("originalLength", out var originalLength))
                    parts.Add($"{path}: {keptLength} of {originalLength} chars kept ({reason})");
                else parts.Add($"{path}: {reason}");
            }
            // resultTruncations holds at most MaxReportedTruncations cuts (inline first), so it may not list all of these.
            if (total > parts.Count) parts.Add($"{total - parts.Count} more (resultTruncations lists up to {MaxReportedTruncations})");
            return string.Join(", ", parts);
        }

        // The conversion budget estimates JSON size. Enforce a second, hard limit on the
        // encoded file even for control characters that expand sixfold when escaped.
        private sealed class ReceiptStream : Stream
        {
            private readonly FileStream file;
            public ReceiptStream(string path) { file = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => file.Length;
            public override long Position { get => file.Position; set => throw new NotSupportedException(); }
            public override void Flush() => file.Flush();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count)
            {
                if (file.Position + count > MaxEncodedResultBytes) throw new IOException($"the encoded result exceeds {MaxEncodedResultBytes} bytes");
                file.Write(buffer, offset, count);
            }
            protected override void Dispose(bool disposing)
            {
                if (disposing) file.Dispose();
                base.Dispose(disposing);
            }
        }

        /// <summary>
        /// &lt;project&gt;/Library/UnityMCP/run-command-results/&lt;stamp&gt;.json with the complete converted
        /// result (newest 20 kept); null with <paramref name="error"/> on failure.
        /// </summary>
        private static string TryWriteFullResult(object data, JsonValue full, out string error)
        {
            error = null;
            try
            {
                var dir = FullResultDirectory ?? Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? ".", "Library", "UnityMCP", "run-command-results");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".json");
                // complete:false = the conversion itself was cut (depth 32, 100 000 entries, 32 MB, engine objects)
                // or an enumeration threw part-way (the items after it are missing).
                var doc = new Dictionary<string, object> { { "complete", ConversionComplete(full) } };
                if (full.Truncated) doc["resultTruncations"] = full.Truncations;
                doc["result"] = data;
                var temporary = path + ".tmp";
                try
                {
                    using (var stream = new ReceiptStream(temporary))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                        MiniJSON.Serialize(doc, writer);
                    File.Move(temporary, path);
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
                // Names start with a sortable UTC stamp: drop the oldest beyond the cap.
                var files = Directory.GetFiles(dir, "*.json").Where(f => !StringComparer.Ordinal.Equals(f, path))
                    .OrderByDescending(File.GetLastWriteTimeUtc).ThenByDescending(f => Path.GetFileName(f), StringComparer.Ordinal).ToList();
                foreach (var old in files.Skip(MaxKeptFullResults - 1))
                    try { File.Delete(old); } catch { }
                return path;
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
                Debug.LogWarning($"[UnityMCP] run_command could not keep the full result: {ex.Message}");
                return null;
            }
        }

        private static string WrapSnippet(string snippet, List<string> extraUsings, out int preludeLines)
        {
            // Pull leading `using ...;` / `extern alias ...;` lines out of the
            // snippet — inside a method body they're a compile error (CS1529),
            // which used to force users to switch to raw=true. Only the
            // contiguous run at the very top (ignoring blank/comment lines) is
            // hoisted, so a `using` statement (IDisposable) deeper in the body
            // is untouched.
            var hoisted = new List<string>();
            var bodyStart = 0;
            var snippetLines = snippet.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < snippetLines.Length; i++)
            {
                var t = snippetLines[i].Trim();
                if (t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal))
                {
                    bodyStart = i + 1;
                    continue;
                }
                if ((t.StartsWith("using ", StringComparison.Ordinal) && t.EndsWith(";", StringComparison.Ordinal) && !t.Contains("(")) ||
                    t.StartsWith("extern alias ", StringComparison.Ordinal))
                {
                    hoisted.Add(t);
                    bodyStart = i + 1;
                    continue;
                }
                break;
            }
            var body = bodyStart > 0
                ? string.Join("\n", snippetLines.Skip(bodyStart))
                : snippet;

            var extra = "";
            if (extraUsings != null)
                foreach (var ns in extraUsings)
                    extra += $"using {ns};\n";
            foreach (var u in hoisted)
                extra += u + "\n";

            var header =
"using System;\n" +
"using System.Collections;\n" +
"using System.Collections.Generic;\n" +
"using System.IO;\n" +
"using System.Linq;\n" +
"using UnityEditor;\n" +
"using UnityEngine;\n" +
extra +
"using Object = UnityEngine.Object;\n" +
"using Debug = UnityEngine.Debug;\n" +
"\n" +
"public static class McpCommand\n" +
"{\n" +
"    public static object Run()\n" +
"    {\n";

            // Lines the compiler sees before the first line of `body`. Used to
            // translate absolute error lines back to snippet coordinates.
            preludeLines = CountLines(header) + bodyStart;

            return header + body + "\n" +
"        return null;\n" +
"    }\n" +
"}\n";
        }

        private static int CountLines(string s)
        {
            var n = 0;
            foreach (var c in s) if (c == '\n') n++;
            return n;
        }

        private static List<string> CollectReferencePaths()
        {
            var paths = new List<string>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic) continue;
                string location;
                try { location = asm.Location; } catch { continue; }
                if (!string.IsNullOrEmpty(location) && File.Exists(location))
                    paths.Add(location);
            }
            return paths;
        }

        private static CompileResult CompileWithCsc(string source, string contentsPath, List<string> references, int lineOffset, List<string> defines, string assemblyName)
        {
            // The bundled compiler moved around between editor versions:
            //   - Some editors (e.g. 6000.5+) ship a full .NET SDK:
            //       Data/DotNetSdk/sdk/{version}/Roslyn/bincore/csc.dll  +  Data/DotNetSdk/dotnet
            //   - Others (e.g. 6000.4, 2022.x) ship only the standalone Roslyn:
            //       Data/DotNetSdkRoslyn/csc.dll  +  Data/NetCoreRuntime/dotnet
            // Probe all known locations and report exactly what was checked on failure.
            var exeSuffix = Application.platform == RuntimePlatform.WindowsEditor ? ".exe" : "";
            var probedCsc = new List<string>();
            var probedDotnet = new List<string>();

            string FirstExisting(List<string> log, params string[] candidates)
            {
                foreach (var c in candidates)
                {
                    if (string.IsNullOrEmpty(c)) continue;
                    log.Add(c);
                    if (File.Exists(c)) return c;
                }
                return null;
            }

            // Newer editors (6000.4+) moved the whole scripting stack under
            // Resources/Scripting/, so every layout is probed at both roots.
            var scriptingPath = Path.Combine(contentsPath, "Resources", "Scripting");

            string NewestSdkRoslyn(string root)
            {
                var sdkRoot = Path.Combine(root, "DotNetSdk", "sdk");
                if (!Directory.Exists(sdkRoot)) return null;
                var sdkDir = Directory.GetDirectories(sdkRoot).OrderByDescending(d => d).FirstOrDefault();
                return sdkDir != null ? Path.Combine(sdkDir, "Roslyn", "bincore", "csc.dll") : null;
            }

            var cscDll = FirstExisting(probedCsc,
                NewestSdkRoslyn(contentsPath),
                NewestSdkRoslyn(scriptingPath),
                Path.Combine(contentsPath, "DotNetSdkRoslyn", "csc.dll"),
                Path.Combine(scriptingPath, "DotNetSdkRoslyn", "csc.dll"));
            var dotnet = FirstExisting(probedDotnet,
                Path.Combine(contentsPath, "DotNetSdk", "dotnet" + exeSuffix),
                Path.Combine(scriptingPath, "DotNetSdk", "dotnet" + exeSuffix),
                Path.Combine(contentsPath, "NetCoreRuntime", "dotnet" + exeSuffix),
                Path.Combine(scriptingPath, "NetCoreRuntime", "dotnet" + exeSuffix));

            if (cscDll == null || dotnet == null)
            {
                return Failed(new List<object> { new Dictionary<string, object>
                {
                    { "message", "Bundled Roslyn compiler not found in the Unity installation." },
                    { "probedCscPaths", probedCsc },
                    { "probedDotnetPaths", probedDotnet },
                    { "hint", "This Unity version's compiler layout is not recognized. As a workaround, create a temp editor script with a [MenuItem] via manage_script (waits for compilation) and trigger it with execute_menu_item." },
                } });
            }

            var tempDir = Path.Combine(Path.GetTempPath(), "unity-mcp-runcmd-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(tempDir);
            // The source file keeps its fixed name: StripSourcePath/RemapStackTrace
            // key on "McpCommand.cs" when translating lines back to the snippet.
            var sourcePath = Path.Combine(tempDir, "McpCommand.cs");
            var outPath = Path.Combine(tempDir, assemblyName + ".dll");
            var pdbPath = Path.Combine(tempDir, assemblyName + ".pdb");
            var rspPath = Path.Combine(tempDir, assemblyName + ".rsp");

            try
            {
                File.WriteAllText(sourcePath, source);

                var rsp = new StringBuilder();
                rsp.AppendLine("/nologo");
                // /noconfig must be a command-line option: inside a response
                // file csc ignores it and emits CS2023 on every compile.
                rsp.AppendLine("/nostdlib");
                rsp.AppendLine("/t:library");
                rsp.AppendLine("/langversion:latest");
                rsp.AppendLine("/unsafe+");
                rsp.AppendLine("/deterministic");
                // Portable PDB so runtime exceptions carry file:line instead of IL offsets.
                rsp.AppendLine("/debug:portable");
                rsp.AppendLine($"/pdb:\"{pdbPath}\"");
                rsp.AppendLine("/nowarn:0162,0219,0168,1701,1702");
                if (defines != null && defines.Count > 0)
                    rsp.AppendLine("/define:" + string.Join(";", defines));
                rsp.AppendLine($"/out:\"{outPath}\"");
                foreach (var r in references)
                    rsp.AppendLine($"/r:\"{r}\"");
                rsp.AppendLine($"\"{sourcePath}\"");
                File.WriteAllText(rspPath, rsp.ToString());

                // /shared: compile through the Roslyn compiler server
                // (VBCSCompiler) — the same server Unity's own script
                // compilation (Bee) already uses with /shared, so it is
                // normally running anyway and a run_command compile costs
                // ~100 ms instead of a cold csc start. The server is NOT a leak:
                // it is owned by the dotnet host, shared per user + compiler
                // path, and exits by itself after its idle timeout. Deliberately
                // no /keepalive override: it would also shorten the lifetime of
                // the server Unity's compiles rely on.
                var psi = new ProcessStartInfo
                {
                    FileName = dotnet,
                    Arguments = $"exec \"{cscDll}\" /shared /noconfig \"@{rspPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };

                using var proc = Process.Start(psi);
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                if (!proc.WaitForExit(60_000))
                {
                    const int cleanupTimeoutMs = 2_000;
                    string killFailure = null;
                    string exitWaitFailure = null;
                    var terminationConfirmed = false;
                    try
                    {
                        proc.Kill();
                    }
                    catch (Exception ex)
                    {
                        killFailure = ex.Message;
                    }
                    try
                    {
                        terminationConfirmed = proc.WaitForExit(cleanupTimeoutMs);
                    }
                    catch (Exception ex)
                    {
                        exitWaitFailure = ex.Message;
                    }

                    try { Task.WaitAll(new Task[] { stdoutTask, stderrTask }, cleanupTimeoutMs); } catch { }
                    var timeoutStdout = stdoutTask.Status == TaskStatus.RanToCompletion ? stdoutTask.Result : "";
                    var timeoutStderr = stderrTask.Status == TaskStatus.RanToCompletion ? stderrTask.Result : "";
                    var cleanupStatus = killFailure != null
                        ? $" Killing the compiler failed: {killFailure}. The process may still be running."
                        : exitWaitFailure != null
                            ? $" The kill request was sent, but checking process termination failed: {exitWaitFailure}. The process may still be running."
                        : terminationConfirmed
                            ? " The compiler process was stopped."
                            : " The kill request was sent, but process termination could not be confirmed within 2s; the process may still be running.";
                    if (stdoutTask.Status != TaskStatus.RanToCompletion || stderrTask.Status != TaskStatus.RanToCompletion)
                        cleanupStatus += " Some compiler output could not be collected within 2s.";

                    return Failed(new List<object> { new Dictionary<string, object>
                    {
                        { "message", "Compilation timed out after 60s." + cleanupStatus + " Simplify the command and check the Unity Editor log for compiler hangs." },
                        { "stdout", Truncate(timeoutStdout, 1000) },
                        { "stderr", Truncate(timeoutStderr, 1000) },
                    } });
                }
                Task.WaitAll(stdoutTask, stderrTask);
                var stdout = stdoutTask.Result;
                var stderr = stderrTask.Result;

                var output = stdout + "\n" + stderr;
                var diagnostics = ParseDiagnostics(output, sourcePath, lineOffset);

                if (proc.ExitCode != 0 || !File.Exists(outPath))
                {
                    var errors = new List<object>();
                    foreach (var line in output.Split('\n'))
                    {
                        var trimmed = line.Trim();
                        if (trimmed.Contains("error CS"))
                        {
                            // "path(line,col): error CS0000: message" — surface line/col relative to the snippet
                            var message = StripSourcePath(trimmed, sourcePath, lineOffset);
                            if (trimmed.Contains("CS1061") && trimmed.Contains("extension method"))
                                message += " [hint: extension methods need their namespace in the `usings` param, e.g. [\"UnityEngine.UIElements\"] for UQuery's Q<T>()]";
                            errors.Add(new Dictionary<string, object> { { "message", message } });
                            if (errors.Count >= 20) break;
                        }
                    }
                    if (errors.Count == 0)
                        errors.Add(new Dictionary<string, object> { { "message", $"csc exited with code {proc.ExitCode}: {Truncate(stdout + stderr, 1000)}" } });
                    var failed = Failed(errors);
                    failed.Diagnostics = diagnostics;
                    return failed;
                }

                var pdbBytes = File.Exists(pdbPath) ? File.ReadAllBytes(pdbPath) : null;
                return new CompileResult
                {
                    AssemblyBytes = File.ReadAllBytes(outPath),
                    PdbBytes = pdbBytes,
                    Diagnostics = diagnostics,
                };
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static CompileResult Failed(List<object> errors) => new CompileResult { Errors = errors };

        /// <summary>
        /// Structured errors and warnings from csc output. Lines are
        /// snippet-relative when a wrapper prelude precedes the user code.
        /// </summary>
        private static List<object> ParseDiagnostics(string output, string sourcePath, int lineOffset)
        {
            var result = new List<object>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rawLine in output.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                var m = DiagnosticLine.Match(line);
                if (!m.Success) continue;
                if (!seen.Add(line)) continue;

                var entry = new Dictionary<string, object>
                {
                    { "severity", m.Groups["sev"].Value },
                    { "code", m.Groups["code"].Value },
                    { "message", m.Groups["msg"].Value.Trim() },
                };
                if (m.Groups["file"].Success)
                {
                    var file = m.Groups["file"].Value;
                    entry["file"] = string.Equals(file, sourcePath, StringComparison.OrdinalIgnoreCase)
                        ? "McpCommand.cs"
                        : Path.GetFileName(file);
                    if (int.TryParse(m.Groups["line"].Value, out var absLine))
                    {
                        var snippetLine = absLine - lineOffset;
                        if (lineOffset > 0 && snippetLine >= 1)
                        {
                            entry["line"] = snippetLine;
                            entry["lineIsSnippetRelative"] = true;
                        }
                        else
                        {
                            entry["line"] = absLine;
                        }
                    }
                    if (int.TryParse(m.Groups["col"].Value, out var col))
                        entry["column"] = col;
                }
                result.Add(entry);
                if (result.Count >= 100) break;
            }
            return result;
        }

        private static string StripSourcePath(string line, string sourcePath, int lineOffset = 0)
        {
            var stripped = line.Replace(sourcePath, "McpCommand.cs");
            if (lineOffset <= 0) return stripped;

            // Rewrite "McpCommand.cs(<abs>,<col>):" to snippet-relative line
            // numbers so an error at generated line N reads as snippet line
            // N-lineOffset (the wrapper's using-prelude + method header no
            // longer throws the count off).
            var marker = "McpCommand.cs(";
            var at = stripped.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0) return stripped;
            var open = at + marker.Length;
            var comma = stripped.IndexOf(',', open);
            if (comma < 0) return stripped;
            if (int.TryParse(stripped.Substring(open, comma - open), out var absLine))
            {
                var snippetLine = absLine - lineOffset;
                if (snippetLine >= 1)
                    return stripped.Substring(0, open) + snippetLine + stripped.Substring(comma) +
                        " [line is snippet-relative]";
            }
            return stripped;
        }

        /// <summary>
        /// Rewrites PDB-derived stack-trace frames ("... in ...McpCommand.cs:line N")
        /// to snippet-relative line numbers, mirroring StripSourcePath for
        /// compile-time errors.
        /// </summary>
        private static string RemapStackTrace(string stackTrace, int lineOffset)
        {
            if (string.IsNullOrEmpty(stackTrace)) return stackTrace;
            var lines = stackTrace.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var marker = "McpCommand.cs:";
                var at = line.IndexOf(marker, StringComparison.Ordinal);
                if (at < 0) continue;
                var numStart = at + marker.Length;
                // .NET Framework format is ":line 42", Mono is ":42".
                if (line.Length > numStart + 5 && line.Substring(numStart, 5) == "line ")
                    numStart += 5;
                var numEnd = numStart;
                while (numEnd < line.Length && char.IsDigit(line[numEnd])) numEnd++;
                if (numEnd == numStart) continue;
                if (!int.TryParse(line.Substring(numStart, numEnd - numStart), out var absLine)) continue;
                var snippetLine = absLine - lineOffset;
                if (lineOffset > 0 && snippetLine >= 1)
                    lines[i] = line.Substring(0, numStart) + snippetLine + line.Substring(numEnd) + " [line is snippet-relative]";
            }
            return string.Join("\n", lines);
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";
    }
}

#endif
