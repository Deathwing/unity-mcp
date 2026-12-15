// ToolRegistry — reflection-based tool discovery from [MCPTool] attributes + shared helpers.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    public static class ToolRegistry
    {
        private sealed class ToolInfo
        {
            public MCPToolAttribute Tool;
            public MCPParamAttribute[] Params;
            public Func<Dictionary<string, object>, object> Handler;
            /// <summary>Declaring assembly — surfaced as `package` in the catalog.</summary>
            public string Package;
        }

        // Replaced wholesale by DiscoverTools (never mutated in place) so that
        // MainThreadFree tools, which execute on a request thread rather than
        // the main thread, can read it concurrently with an assembly reload.
        // Readers must snapshot it into a local first.
        private static volatile Dictionary<string, ToolInfo> _tools = new Dictionary<string, ToolInfo>();

        static ToolRegistry()
        {
            DiscoverTools();
        }

        /// <summary>
        /// Re-discover tools from all loaded assemblies. Called automatically after assembly reload.
        /// </summary>
        public static void Reload()
        {
            DiscoverTools();
        }

        private static void DiscoverTools()
        {
            var tools = new Dictionary<string, ToolInfo>();
            var toolMethods = new Dictionary<string, List<string>>();
            var handlerType = typeof(Func<Dictionary<string, object>, object>);
            var attrType = typeof(MCPToolAttribute);

            // Scan ALL assemblies that reference UnityMCP (not just our own)
            foreach (var assembly in LoadedAssemblies())
            {
                // Skip dynamic/system assemblies for performance
                if (assembly.IsDynamic) continue;

                // Quick check: does this assembly reference UnityMCP or IS UnityMCP?
                if (assembly != attrType.Assembly)
                {
                    bool referencesUs = false;
                    try
                    {
                        foreach (var refAsm in assembly.GetReferencedAssemblies())
                        {
                            if (refAsm.Name == attrType.Assembly.GetName().Name)
                            {
                                referencesUs = true;
                                break;
                            }
                        }
                    }
                    catch { continue; }
                    if (!referencesUs) continue;
                }

                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
                catch { continue; }

                foreach (var type in types)
                {
                    if (!type.IsClass) continue;

                    foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    {
                        var toolAttr = method.GetCustomAttribute<MCPToolAttribute>();
                        if (toolAttr == null) continue;

                        try
                        {
                            var handler = (Func<Dictionary<string, object>, object>)method.CreateDelegate(handlerType);
                            var qualifiedMethod = $"{method.DeclaringType.FullName}.{method.Name} ({method.Module.Assembly.FullName})";
                            if (toolMethods.TryGetValue(toolAttr.Name, out var existingMethods))
                            {
                                existingMethods.Add(qualifiedMethod);
                                tools.Remove(toolAttr.Name);
                                Debug.LogWarning($"[UnityMCP] Ambiguous tool name '{toolAttr.Name}' is disabled because it is declared by: {string.Join(", ", existingMethods)}");
                                continue;
                            }

                            if (toolAttr.Name.StartsWith("unity_", StringComparison.Ordinal))
                                Debug.LogWarning($"[UnityMCP] Tool '{toolAttr.Name}' starts with 'unity_' — it will be advertised but uninvocable because the TS server strips that prefix when dispatching. Rename it without the prefix.");

                            toolMethods[toolAttr.Name] = new List<string> { qualifiedMethod };
                            tools[toolAttr.Name] = new ToolInfo
                            {
                                Tool = toolAttr,
                                Params = method.GetCustomAttributes<MCPParamAttribute>().ToArray(),
                                Handler = handler,
                                Package = method.Module.Assembly.GetName().Name
                            };
                        }
                        catch (Exception ex)
                        {
                            Debug.LogWarning($"[UnityMCP] Failed to bind tool '{toolAttr.Name}' on {type.Name}.{method.Name}: {ex.Message}");
                        }
                    }
                }
            }

            // Single reference swap: a concurrent reader sees either the old
            // table or the fully-built new one, never a half-filled dictionary.
            lock (CatalogLock)
            {
                _tools = tools;
                _welcomeCatalog = null;
            }
            Debug.Log($"[UnityMCP] Discovered {tools.Count} tools via attributes");
        }

        public static List<string> GetToolNames() => _tools.Keys.ToList();

        /// <summary>Stable snapshot of the tool table for the duration of a call.</summary>
        private static Dictionary<string, ToolInfo> Snapshot() => _tools;

        /// <summary>
        /// True when the tool declared <see cref="MCPToolAttribute.MainThreadFree"/>
        /// and may be executed on the calling (request) thread — the escape hatch
        /// that keeps manage_dialog callable while the main thread is blocked.
        /// </summary>
        public static bool IsMainThreadFree(string name) =>
            name != null && Snapshot().TryGetValue(name, out var info) && info.Tool.MainThreadFree;

        /// <summary>
        /// Per-call variant: also true when the tool declares the requested
        /// `action` in <see cref="MCPToolAttribute.MainThreadFreeActions"/> —
        /// a status/get_state action that reads only snapshots may answer while
        /// the main thread is blocked without making the whole tool off-thread.
        /// </summary>
        public static bool IsMainThreadFree(string name, Dictionary<string, object> args)
        {
            if (name == null || !Snapshot().TryGetValue(name, out var info)) return false;
            if (info.Tool.MainThreadFree) return true;
            var actions = info.Tool.MainThreadFreeActions;
            if (actions == null || actions.Length == 0 || args == null) return false;
            if (!args.TryGetValue("action", out var raw) || raw == null) return false;
            var action = raw.ToString();
            foreach (var a in actions)
                if (string.Equals(a, action, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// Whether a call is recorded in the <see cref="ExecutionLedger"/>: every call
        /// of a known tool that is not read-only and not answered off the main thread.
        /// </summary>
        public static bool TracksExecution(string name, Dictionary<string, object> args)
        {
            if (name == null || !Snapshot().TryGetValue(name, out var info)) return false;
            if (info.Tool.ReadOnlySet && info.Tool.ReadOnly) return false;
            return !IsMainThreadFree(name, args);
        }

        /// <summary>True when the tool (or the requested action) declared it can resume after a domain reload interrupted it.</summary>
        public static bool ResumesAfterReload(string name, Dictionary<string, object> args)
        {
            if (name == null || !Snapshot().TryGetValue(name, out var info)) return false;
            if (info.Tool.ResumesAfterReload) return true;
            var actions = info.Tool.ResumableActions;
            if (actions == null || actions.Length == 0 || args == null) return false;
            if (!args.TryGetValue("action", out var raw) || raw == null) return false;
            var action = raw.ToString();
            foreach (var a in actions)
                if (string.Equals(a, action, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>What an unknown tool name most likely meant: a tool, a tool + action, or candidates (see ToolSuggest).</summary>
        internal static ToolSuggestion SuggestForUnknownTool(string name) => SuggestForUnknownTool(name, Snapshot());

        private static ToolSuggestion SuggestForUnknownTool(string name, Dictionary<string, ToolInfo> snapshot)
        {
            var actions = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var kv in snapshot)
            {
                var action = kv.Value.Params?.FirstOrDefault(p => p != null && p.Name == "action");
                actions[kv.Key] = action?.EnumValues ?? Array.Empty<string>();
            }
            return ToolSuggest.Resolve(name, actions);
        }

        /// <summary>Declared parameters of a tool (empty when unknown) — used by validators and batch dry runs.</summary>
        public static MCPParamAttribute[] GetParams(string name) =>
            name != null && Snapshot().TryGetValue(name, out var info) ? info.Params : Array.Empty<MCPParamAttribute>();

        /// <summary>
        /// Dispatch with central validation: unknown tool → UNKNOWN_TOOL (+ did
        /// you mean); declared enum/required/type problems → INVALID_ARGS with
        /// accumulated `argProblems`; enum casing normalized before the handler
        /// runs; a legacy {error:"…"} result gets a generic `code`; unknown
        /// parameter names are reported as `argWarnings` (with did-you-mean),
        /// and rejected only for a tool with StrictParameters (others accept
        /// undeclared aliases) — on failures too, where a
        /// misspelled key is most often the cause. Deferred (Task) results
        /// carry no argWarnings.
        /// </summary>
        // Only the top-level handler may defer its execution ledger. A batch or a
        // user command calling another tool may already have applied changes.
        [ThreadStatic] private static Dictionary<string, object> s_TrackedArgs;
        [ThreadStatic] private static string s_BatchToken;
        internal static bool IsTrackedInvocation(Dictionary<string, object> args) =>
            args != null && ReferenceEquals(args, s_TrackedArgs);

        public static object Execute(string name, Dictionary<string, object> args) => Execute(name, args, false);

        internal static object Execute(string name, Dictionary<string, object> args, bool trackedInvocation)
        {
            // Every caller passes here (direct calls, batch ops, resumed jobs), so a
            // tool the project disables never reaches its handler.
            if (ToolDenylist.IsDisabled(name)) return ToolDenylist.Error(name);
            var snapshot = Snapshot();
            if (!snapshot.TryGetValue(name ?? "", out var info))
                return ToolError.UnknownTool(name ?? "", SuggestForUnknownTool(name, snapshot));

            object credential = null;
            bool supplied = args != null && args.TryGetValue("teamToken", out credential);
            if (supplied)
            {
                if (!(credential is string key) || key.Length != 64)
                    return ToolError.Make("RESERVATION_EXPIRED", "Supply the token from an active claim.");
                args = new Dictionary<string, object>(args);
                args.Remove("teamToken");
            }
            var token = credential as string ?? s_BatchToken;
            if (s_BatchToken != null && token != s_BatchToken)
                return ToolError.Make("OUTSIDE_RESERVATION", "Batch operations must use the batch reservation.");

            var validation = ArgValidator.Validate(info.Params, args, info.Tool.StrictParameters, name);
            if (!validation.Ok)
            {
                var invalid = ToolError.InvalidArgs(validation.Summary(), validation.Problems,
                    "Fix the listed argProblems and retry; unity_list_tools {includeSchemas:true, filter:\"" + name + "\"} shows the schema.");
                if (validation.Warnings.Count > 0) invalid["argWarnings"] = validation.Warnings;
                return invalid;
            }

            var blocked = TeamTools.GuardDispatch(name, validation.Args, token, info.Handler.Method,
                info.Tool.ReadOnlySet && info.Tool.ReadOnly);
            if (blocked != null) return blocked;
            if (token != null && (name == "scene_query_edit" || name == "optimize"))
                validation.Args["teamToken"] = token;

            var undoGroup = BeginCallUndoGroup(name, info, validation.Args, out var undoCountBefore);
            object result;
            var previousBatchToken = s_BatchToken;
            if (name == "batch") s_BatchToken = token;
            var previousArgs = s_TrackedArgs;
            s_TrackedArgs = trackedInvocation ? validation.Args : null;
            try
            {
                result = info.Handler(validation.Args);
            }
            catch
            {
                RevertCall(undoGroup, undoCountBefore);
                throw;
            }
            finally { s_TrackedArgs = previousArgs; s_BatchToken = previousBatchToken; }
            if (result is Dictionary<string, object> dict)
            {
                if (ToolError.IsError(dict, out var errorCode))
                {
                    ToolError.EnsureCode(dict);
                    // A failed call must not leave half its work behind: every
                    // Undo-tracked change it made (also inside its own
                    // AuthoringUndoScope, which nests in this group) is reverted —
                    // unless the error reports work that already ran on purpose.
                    if (KeepsWorkOnError(errorCode)) NameCallUndoGroup(undoGroup, undoCountBefore, name, validation.Args);
                    else RevertCall(undoGroup, undoCountBefore);
                }
                else NameCallUndoGroup(undoGroup, undoCountBefore, name, validation.Args);
                // Also on errors: a misspelled key (timeout vs timeoutMs) that fell back to a default is often the cause.
                if (validation.Warnings.Count > 0 && !dict.ContainsKey("argWarnings"))
                    dict["argWarnings"] = validation.Warnings;
            }
            else
            {
                NameCallUndoGroup(undoGroup, undoCountBefore, name, validation.Args);
                // Async tools (run_command, waits…) answer later: attach the warnings to that answer.
                if (validation.Warnings.Count > 0 && result is System.Threading.Tasks.Task<object> pending)
                    result = WithArgWarnings(pending, validation.Warnings);
            }
            return result;
        }

        /// <summary>
        /// Error codes whose call still did its work: MENU_ITEM_THREW — the
        /// project's own menu code ran and threw part-way; reverting would
        /// silently undo what it created before the throw.
        /// </summary>
        internal static bool KeepsWorkOnError(string code) => code == ToolErrorCodes.MenuItemThrew;

        private static async System.Threading.Tasks.Task<object> WithArgWarnings(System.Threading.Tasks.Task<object> pending, List<object> warnings)
        {
            var result = await pending;
            if (result is Dictionary<string, object> dict && !dict.ContainsKey("argWarnings")) dict["argWarnings"] = warnings;
            return result;
        }

        /// <summary>Tools that manage the undo stack themselves (they must not get a group opened / reverted around them).</summary>
        private static readonly HashSet<string> SelfManagedUndoTools = new HashSet<string>(StringComparer.Ordinal) { "manage_undo", "batch", "run_command" };

        /// <summary>
        /// Starts a fresh undo group for a call that may mutate (not read-only, on the main
        /// thread), so its Undo-tracked changes never merge into the previous call's Ctrl+Z
        /// step. Only the group COUNTER moves: naming an empty group puts an empty entry on
        /// the undo stack and clears the redo stack, so the name ("MCP &lt;tool&gt; &lt;action&gt;") is
        /// given afterwards and only when the call recorded something (NameCallUndoGroup).
        /// Returns the group, or -1 when none was opened; undoCountBefore is the undo-stack
        /// fingerprint (null when unreadable).
        /// </summary>
        internal static int BeginCallUndoGroup(string name, MCPToolAttribute tool, Dictionary<string, object> args, out string undoCountBefore)
        {
            undoCountBefore = null;
            if (tool == null || (tool.ReadOnlySet && tool.ReadOnly) || SelfManagedUndoTools.Contains(name ?? "")) return -1;
            try
            {
                if (!UnityEditorInternal.InternalEditorUtility.CurrentThreadIsMainThread()) return -1;
                undoCountBefore = UndoDepth();
                Undo.IncrementCurrentGroup();
                return Undo.GetCurrentGroup();
            }
            catch
            {
                return -1;
            }
        }

        private static int BeginCallUndoGroup(string name, ToolInfo info, Dictionary<string, object> args, out string undoCountBefore) =>
            BeginCallUndoGroup(name, info?.Tool, args, out undoCountBefore);

        private const char FingerprintSeparator = '\u001f';

        /// <summary>
        /// A fingerprint of the undo history (undo depth, redo depth, newest undo step, next
        /// redo step), or null when the history cannot be read on this version.
        /// </summary>
        private static string UndoDepth() => UndoHistory.TryReadGroups(out var undo, out var redo)
            ? UndoFingerprint(undo.Count, redo?.Count ?? 0, undo.Count > 0 ? undo[0] : "", redo != null && redo.Count > 0 ? redo[0] : "")
            : null;

        internal static string UndoFingerprint(int undoCount, int redoCount, string undoTop, string redoTop) =>
            string.Join(FingerprintSeparator.ToString(), undoCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                redoCount.ToString(System.Globalization.CultureInfo.InvariantCulture), undoTop ?? "", redoTop ?? "");

        /// <summary>
        /// True when the call added to the undo stack (unknown → true). A call that performed an
        /// undo or redo itself (Edit/Undo, Edit/Redo, Undo.PerformUndo) recorded nothing: naming
        /// or reverting its empty group would add an empty step or clear the redo stack.
        /// </summary>
        private static bool RecordedSince(string undoCountBefore)
        {
            if (undoCountBefore == null) return true;
            // Undo.RecordObject snapshots are committed lazily: flush them so they count.
            Undo.FlushUndoRecordObjects();
            var now = UndoDepth();
            return now == null || RecordedBetween(undoCountBefore, now);
        }

        /// <summary>
        /// Pure: did the history go from fingerprint <paramref name="before"/> to
        /// <paramref name="after"/> by recording? Not when it shrank (an undo), and not when the
        /// next redo step moved onto the undo stack (a redo); otherwise any change counts.
        /// </summary>
        internal static bool RecordedBetween(string before, string after)
        {
            if (before == after) return false;
            if (!TryParseFingerprint(before, out var b) || !TryParseFingerprint(after, out var a)) return true;
            if (a.undoCount < b.undoCount) return false;
            var wasRedo = a.undoCount == b.undoCount + 1 && a.redoCount == b.redoCount - 1 && b.redoTop.Length > 0 && a.undoTop == b.redoTop;
            return !wasRedo;
        }

        private static bool TryParseFingerprint(string fingerprint, out (int undoCount, int redoCount, string undoTop, string redoTop) parsed)
        {
            parsed = default;
            var parts = fingerprint?.Split(FingerprintSeparator);
            if (parts == null || parts.Length != 4) return false;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (!int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, inv, out var undoCount) ||
                !int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, inv, out var redoCount)) return false;
            parsed = (undoCount, redoCount, parts[2], parts[3]);
            return true;
        }

        /// <summary>
        /// Names the call's undo step "MCP &lt;tool&gt; &lt;action&gt;" when the call recorded something and
        /// no AuthoringUndoScope inside the call already named it.
        /// </summary>
        internal static void NameCallUndoGroup(int group, string undoCountBefore, string name, Dictionary<string, object> args)
        {
            if (group < 0 || undoCountBefore == null) return;
            try
            {
                if (!RecordedSince(undoCountBefore)) return;
                // An AuthoringUndoScope inside the call already named its step.
                if (AuthoringUndoScope.LastOpenedGroup >= group) return;
                var action = args != null && args.TryGetValue("action", out var a) && a != null ? " " + a : "";
                Undo.SetCurrentGroupName("MCP " + name + action);
            }
            catch { }
        }

        /// <summary>
        /// Reverts every Undo-tracked change registered since group opened (no-op for -1, and
        /// when the call recorded nothing: a revert would still disturb the redo stack).
        /// </summary>
        internal static void RevertCall(int group, string undoCountBefore = null)
        {
            if (group < 0) return;
            try
            {
                if (undoCountBefore != null && !RecordedSince(undoCountBefore)) return;
                Undo.RevertAllDownToGroup(group);
            }
            catch (Exception ex) { Debug.LogWarning($"[UnityMCP] Could not revert a failed call's changes: {ex.Message}"); }
        }

        // A registry table belongs to this domain. Discovery swaps it wholesale.
        // Project policy can change on disk during a main-thread tool call.
        private static readonly object CatalogLock = new object();
        private static WelcomeCatalog _welcomeCatalog;

        private sealed class WelcomeCatalog
        {
            internal readonly HashSet<string> Hidden;
            internal readonly object Metadata;
            internal readonly string Hash;

            internal WelcomeCatalog(Dictionary<string, ToolInfo> table, HashSet<string> hidden)
            {
                Hidden = new HashSet<string>(hidden, StringComparer.Ordinal);
                Metadata = BuildMetadata(table, Hidden);
                using var sha = System.Security.Cryptography.SHA256.Create();
                byte[] bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(MiniJSON.Serialize(Metadata)));
                Hash = BitConverter.ToString(bytes, 0, 8).Replace("-", "").ToLowerInvariant();
            }
        }

        // Prime this on the Editor thread before accepting sockets. A connection
        // then only reads managed catalog data, even if a tool or modal owns that thread.
        internal static void AddWelcomeCatalog(Dictionary<string, object> welcome, string clientHash)
        {
            lock (CatalogLock)
            {
                var hidden = ToolDenylist.Current;
                if (_welcomeCatalog == null || !_welcomeCatalog.Hidden.SetEquals(hidden))
                    _welcomeCatalog = new WelcomeCatalog(_tools, hidden);
                welcome["toolsHash"] = _welcomeCatalog.Hash;
                if (clientHash != _welcomeCatalog.Hash)
                    welcome["tools"] = _welcomeCatalog.Metadata;
            }
        }

        /// <summary>
        /// Returns full MCP-compatible tool metadata including inputSchema for each tool.
        /// The TS server uses this to dynamically register tools.
        /// </summary>
        public static object GetToolsMetadata() => BuildMetadata(Snapshot(), ToolDenylist.Current);

        private static object BuildMetadata(Dictionary<string, ToolInfo> table, HashSet<string> hidden)
        {
            var tools = new List<object>();

            foreach (var kv in table)
            {
                if (hidden.Contains(BatchPolicy.NormalizeToolName(kv.Key))) continue;
                var info = kv.Value;
                var properties = new Dictionary<string, object>();
                var required = new List<string>();

                foreach (var p in info.Params)
                {
                    Dictionary<string, object> propSchema;

                    // Raw JSON Schema override
                    if (!string.IsNullOrEmpty(p.JsonSchema))
                    {
                        propSchema = MiniJSON.Deserialize(p.JsonSchema) as Dictionary<string, object>
                                     ?? new Dictionary<string, object> { { "type", p.Type } };
                    }
                    else if (p.EnumValues?.Length > 0)
                    {
                        propSchema = new Dictionary<string, object>
                        {
                            { "type", "string" },
                            { "enum", p.EnumValues.ToList() }
                        };
                    }
                    else if (p.Type == "array")
                    {
                        propSchema = new Dictionary<string, object> { { "type", "array" } };
                        if (!string.IsNullOrEmpty(p.ItemType))
                            propSchema["items"] = new Dictionary<string, object> { { "type", p.ItemType } };
                    }
                    else
                    {
                        propSchema = new Dictionary<string, object> { { "type", p.Type } };
                    }

                    if (!string.IsNullOrEmpty(p.Description))
                        propSchema["description"] = p.Description;

                    properties[p.Name] = propSchema;
                    if (p.Required) required.Add(p.Name);
                }

                var inputSchema = new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", properties }
                };
                if (required.Count > 0)
                    inputSchema["required"] = required;

                var tool = new Dictionary<string, object>
                {
                    { "name", info.Tool.Name },
                    { "description", info.Tool.Description },
                    { "inputSchema", inputSchema }
                };
                // Reference text: unity_list_tools appends it to full descriptions; tools/list leaves it out.
                if (!string.IsNullOrEmpty(info.Tool.Details))
                    tool["details"] = info.Tool.Details;
                // Catalog metadata (stripped from the MCP Tool by the TS side;
                // drives unity_list_tools filters and the generated README).
                if (info.Tool.Tags != null && info.Tool.Tags.Length > 0)
                    tool["tags"] = info.Tool.Tags.Cast<object>().ToList();
                if (!string.IsNullOrEmpty(info.Package))
                    tool["package"] = info.Package;

                var annotations = new Dictionary<string, object>();
                if (!string.IsNullOrEmpty(info.Tool.Title))
                    annotations["title"] = info.Tool.Title;
                if (info.Tool.ReadOnlySet)
                    annotations["readOnlyHint"] = info.Tool.ReadOnly;
                if (info.Tool.DestructiveSet)
                    annotations["destructiveHint"] = info.Tool.Destructive;
                if (info.Tool.IdempotentSet)
                    annotations["idempotentHint"] = info.Tool.Idempotent;
                if (annotations.Count > 0)
                    tool["annotations"] = annotations;

                tools.Add(tool);
            }

            return new Dictionary<string, object> { { "tools", tools } };
        }

        // ─── Shared parameter helpers ─────────────────────────────

        /// <summary>
        /// INVALID_ARGS when any of <paramref name="keys"/> is present but not a JSON object
        /// (e.g. properties:[…] or properties:"{…}"), so a malformed map is never silently
        /// treated as "no properties"; null when they are absent or objects.
        /// </summary>
        internal static Dictionary<string, object> RequireObjectArgs(Dictionary<string, object> args, params string[] keys)
        {
            if (args == null) return null;
            foreach (var key in keys)
            {
                if (!args.TryGetValue(key, out var v) || v == null || v is Dictionary<string, object>) continue;
                var kind = v is List<object> ? "an array" : v is string ? "a string" : v is bool ? "a boolean" : "a number";
                return ToolError.InvalidArgs($"'{key}' must be an object {{name: value, …}}, got {kind}.", null, $"Pass {key} as a JSON object, e.g. {{\"{key}\": {{\"field\": 1}}}}.");
            }
            return null;
        }

        public static string GetString(Dictionary<string, object> args, string key, string defaultValue = "")
        {
            return args.ContainsKey(key) && args[key] != null ? args[key].ToString() : defaultValue;
        }

        public static int GetInt(Dictionary<string, object> args, string key, int defaultValue = 0)
        {
            if (args.ContainsKey(key) && args[key] != null)
            {
                if (args[key] is double d) return (int)d;
                if (args[key] is long l) return (int)l;
                if (int.TryParse(args[key].ToString(), out int v)) return v;
            }
            return defaultValue;
        }

        public static bool GetBool(Dictionary<string, object> args, string key, bool defaultValue = false)
        {
            if (args.ContainsKey(key) && args[key] != null)
            {
                if (args[key] is bool b) return b;
                if (bool.TryParse(args[key].ToString(), out bool v)) return v;
            }
            return defaultValue;
        }

        public static float GetFloat(Dictionary<string, object> args, string key, float defaultValue = 0f)
        {
            if (args.ContainsKey(key) && args[key] != null)
            {
                if (args[key] is double d) return (float)d;
                if (args[key] is float f) return f;
                if (float.TryParse(args[key].ToString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float v)) return v;
            }
            return defaultValue;
        }

        // ─── Instance-ID compatibility (Unity 6000.5 deprecated GetInstanceID) ───

        /// <summary>
        /// Version-safe object → id (EntityId on 6000.5+, InstanceID before).
        /// Returned as a string: EntityIds exceed JavaScript's 2^53 safe-integer
        /// range, so numeric JSON would silently lose precision on the TS side.
        /// </summary>
        public static string GetObjectId(UnityEngine.Object obj)
        {
#if UNITY_6000_5_OR_NEWER
            return EntityId.ToULong(obj.GetEntityId()).ToString();
#else
#pragma warning disable CS0618
            return obj.GetInstanceID().ToString();
#pragma warning restore CS0618
#endif
        }

        /// <summary>Version-safe id → object (EntityId on 6000.5+, InstanceID before).</summary>
        public static UnityEngine.Object ObjectFromId(long id)
        {
#if UNITY_6000_5_OR_NEWER
            return EditorUtility.EntityIdToObject(EntityId.FromULong((ulong)id));
#elif UNITY_6000_3_OR_NEWER
            // Intentional int→EntityId implicit conversion (deprecated in 6000.4):
            // ids on these versions are int-ranged InstanceIDs; the FromULong API
            // used above only exists on 6000.5+.
#pragma warning disable CS0618
            return EditorUtility.EntityIdToObject((int)id);
#pragma warning restore CS0618
#else
#pragma warning disable CS0618
            return EditorUtility.InstanceIDToObject((int)id);
#pragma warning restore CS0618
#endif
        }

        public static long GetLong(Dictionary<string, object> args, string key, long defaultValue = 0)
        {
            if (args.ContainsKey(key) && args[key] != null)
            {
                if (args[key] is double d) return (long)d;
                if (args[key] is long l) return l;
                if (args[key] is int i) return i;
                if (long.TryParse(args[key].ToString(), out long v)) return v;
            }
            return defaultValue;
        }

        /// <summary>
        /// The GameObject a tool call refers to: the `target` handle when given
        /// (any identity form — see ObjectRefResolver), else the legacy
        /// `instanceId` / `name` arguments. A Component handle yields its
        /// GameObject.
        /// </summary>
        public static GameObject FindGameObject(Dictionary<string, object> args)
        {
            if (args == null) return null;
            if (args.TryGetValue("target", out var raw) && raw != null)
            {
                var handle = ObjectRefResolver.ParseHandle(raw);
                var resolved = ObjectRefResolver.Resolve(handle, out _);
                var fromTarget = resolved as GameObject ?? (resolved as Component)?.gameObject;
                if (fromTarget != null) return fromTarget;
            }

            if (args.ContainsKey("instanceId"))
            {
                var id = GetLong(args, "instanceId");
                if (id != 0)
                {
                    var obj = ObjectFromId(id);
                    var go = obj as GameObject ?? (obj as Component)?.gameObject;
                    if (go != null) return go;
                }
            }

            var name = GetString(args, "name");
            if (!string.IsNullOrEmpty(name))
                return GameObject.Find(name) ?? ObjectRefResolver.FindByHierarchyPath(name);

            return null;
        }

        public static string GetGameObjectPath(GameObject go)
        {
            var path = go.name;
            var parent = go.transform.parent;
            while (parent != null)
            {
                path = parent.name + "/" + path;
                parent = parent.parent;
            }
            return path;
        }

        /// <summary>
        /// The assemblies Unity currently has loaded. Unity 6.6+ exposes them through
        /// CurrentAssemblies (AppDomain.GetAssemblies may also return unloaded ones — analyzer
        /// UAC0005); older editors use the AppDomain.
        /// </summary>
        internal static IEnumerable<Assembly> LoadedAssemblies()
        {
#if UNITY_6000_6_OR_NEWER
            return UnityEngine.Assemblies.CurrentAssemblies.GetLoadedAssemblies();
#else
            return AppDomain.CurrentDomain.GetAssemblies();
#endif
        }

        public static Type FindType(string typeName)
        {
            foreach (var assembly in LoadedAssemblies())
            {
                var type = assembly.GetType(typeName);
                if (type != null) return type;

                type = assembly.GetType("UnityEngine." + typeName);
                if (type != null) return type;

                type = assembly.GetType("UnityEditor." + typeName);
                if (type != null) return type;
            }
            return null;
        }

        public static object SerializedPropertyToValue(SerializedProperty prop)
        {
            switch (prop.propertyType)
            {
                case SerializedPropertyType.Integer: return SerializedEdit.IntegerValue(prop);
                case SerializedPropertyType.Boolean: return prop.boolValue;
                case SerializedPropertyType.Float: return prop.floatValue;
                case SerializedPropertyType.String: return prop.stringValue;
                case SerializedPropertyType.Enum:
                    // Flag combinations / undeclared values have no index (-1): report the raw value.
                    var enumIndex = prop.enumValueIndex;
                    return enumIndex >= 0 && enumIndex < prop.enumNames.Length ? (object)prop.enumNames[enumIndex] : prop.intValue;
                case SerializedPropertyType.Vector2:
                    var v2 = prop.vector2Value;
                    return new Dictionary<string, object> { { "x", v2.x }, { "y", v2.y } };
                case SerializedPropertyType.Vector3:
                    var v3 = prop.vector3Value;
                    return new Dictionary<string, object> { { "x", v3.x }, { "y", v3.y }, { "z", v3.z } };
                case SerializedPropertyType.Vector4:
                    var v4 = prop.vector4Value;
                    return new Dictionary<string, object> { { "x", v4.x }, { "y", v4.y }, { "z", v4.z }, { "w", v4.w } };
                case SerializedPropertyType.Quaternion:
                    var q = prop.quaternionValue;
                    return new Dictionary<string, object> { { "x", q.x }, { "y", q.y }, { "z", q.z }, { "w", q.w } };
                case SerializedPropertyType.Color:
                    var c = prop.colorValue;
                    return new Dictionary<string, object> { { "r", c.r }, { "g", c.g }, { "b", c.b }, { "a", c.a } };
                case SerializedPropertyType.Rect:
                    var r = prop.rectValue;
                    return new Dictionary<string, object> { { "x", r.x }, { "y", r.y }, { "width", r.width }, { "height", r.height } };
                case SerializedPropertyType.ObjectReference:
                    var obj = prop.objectReferenceValue;
                    if (obj == null) return null;
                    var refValue = new Dictionary<string, object>
                    {
                        { "name", obj.name },
                        { "type", obj.GetType().Name },
                        { "instanceID", GetObjectId(obj) }
                    };
                    if (EditorUtility.IsPersistent(obj))
                    {
                        var refPath = AssetDatabase.GetAssetPath(obj);
                        if (!string.IsNullOrEmpty(refPath)) refValue["assetPath"] = refPath;
                    }
                    return refValue;
                case SerializedPropertyType.ArraySize:
                    return prop.intValue;
                case SerializedPropertyType.AnimationCurve:
                    return CurveValues.CurveToJson(prop.animationCurveValue);
                case SerializedPropertyType.Gradient:
                    return CurveValues.GradientToJson(CurveValues.GetGradient(prop));
                case SerializedPropertyType.Generic when CurveValues.IsMinMax(prop):
                    return CurveValues.MinMaxToJson(prop);
                default:
                    // For generic/nested types, try to iterate children
                    if (prop.isArray)
                    {
                        var arr = new List<object>();
                        for (int i = 0; i < prop.arraySize; i++)
                            arr.Add(SerializedPropertyToValue(prop.GetArrayElementAtIndex(i)));
                        return arr;
                    }
                    if (prop.hasChildren)
                    {
                        var dict = new Dictionary<string, object>();
                        var iter = prop.Copy();
                        var end = iter.GetEndProperty();
                        if (iter.NextVisible(true))
                        {
                            do
                            {
                                if (SerializedProperty.EqualContents(iter, end)) break;
                                dict[iter.name] = SerializedPropertyToValue(iter.Copy());
                            } while (iter.NextVisible(false));
                        }
                        return dict;
                    }
                    return prop.propertyType.ToString();
            }
        }

        /// <summary>
        /// Legacy entry point: best-effort assignment that ignores coercion
        /// errors. New code calls <see cref="SerializedEdit.TryAssign"/> (or
        /// SerializedEdit.TryApply) to get structured errors and did-you-mean.
        /// </summary>
        public static void SetSerializedProperty(SerializedProperty prop, object value)
        {
            SerializedEdit.TryAssign(prop, value, out _);
        }
    }
}

#endif
