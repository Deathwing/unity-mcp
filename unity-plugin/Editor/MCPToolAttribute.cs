// MCPToolAttribute — Attribute-based tool registration for UnityMCP.
// Decorate static methods with [MCPTool] and [MCPParam] to auto-register
// them as MCP tools with full metadata (name, description, JSON Schema).

using System;

namespace UnityMCP
{
    /// <summary>
    /// Marks a static method as an MCP tool.
    /// The method must have signature: static object MethodName(Dictionary&lt;string, object&gt; args)
    ///
    /// Annotation convention: annotations are optional MCP hints and are only
    /// emitted when explicitly set. Only set a hint when it is honest for EVERY
    /// action of the tool — mixed read/write "manage_*" tools must never be
    /// marked ReadOnly; if any of their actions can destroy user data, mark
    /// them Destructive, otherwise leave them un-annotated.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class MCPToolAttribute : Attribute
    {
        private bool _readOnly;
        private bool _destructive;
        private bool _idempotent;

        public string Name { get; }

        /// <summary>
        /// What tools/list advertises: what an agent needs to choose and call the
        /// tool, every safety rule (confirm, dryRun) included. The first sentence
        /// is the tool's one-line summary.
        /// </summary>
        public string Description { get; set; } = "";

        /// <summary>
        /// Reference text kept out of tools/list: worked examples, edge cases and
        /// per-action or per-parameter notes. unity_list_tools returns it after the
        /// Description whenever it gives full descriptions ({tools:[…]} or
        /// descriptions:"full"); tools/list carries a pointer to it instead.
        /// </summary>
        public string Details { get; set; }

        /// <summary>Optional human-readable title (MCP annotations.title).</summary>
        public string Title { get; set; }

        /// <summary>
        /// The tool touches NO Unity API and may therefore run directly on the
        /// request thread instead of the main-thread queue. Reserve this for
        /// tools that must work while the main thread is blocked (see
        /// manage_dialog): anything calling into UnityEditor/UnityEngine from
        /// another thread throws or corrupts editor state.
        /// </summary>
        public bool MainThreadFree { get; set; }

        /// <summary>
        /// Actions (values of the tool's "action" parameter) that may run on the
        /// request thread even though the tool as a whole is not MainThreadFree.
        /// Same rules as MainThreadFree: such an action must touch no Unity API —
        /// only plain statics (EditorHealth snapshots) and status files. Lets a
        /// tool offer a `*_status` / `get_state` action that answers while the
        /// main thread is blocked, without inflating the tool count.
        /// </summary>
        public string[] MainThreadFreeActions { get; set; }

        /// <summary>
        /// The tool handles being re-sent after a domain reload interrupted it
        /// (ExecutionLedger.Resumed is set): it verifies what already happened
        /// instead of applying the change twice. Tools without it, whose call
        /// was interrupted mid-execution, answer INTERRUPTED and are not re-run.
        /// </summary>
        public bool ResumesAfterReload { get; set; }

        /// <summary>Per-action variant of <see cref="ResumesAfterReload"/> (values of the tool's "action" parameter).</summary>
        public string[] ResumableActions { get; set; }

        /// <summary>
        /// Refuse a call that passes a parameter the tool does not declare, with
        /// INVALID_ARGS, instead of running it with an argWarnings entry. For tools
        /// where a misspelled parameter changes what the call does, such as a test
        /// filter that is then not applied. Declare every alias the tool accepts.
        /// </summary>
        public bool StrictParameters { get; set; }

        /// <summary>
        /// Hierarchical catalog tags (lowercase, "/"-separated paths such as
        /// "scripts" or "scripts/eval"). Drive the compact/tag/query filters of
        /// unity_list_tools and the generated README table; never part of the
        /// MCP inputSchema.
        /// </summary>
        public string[] Tags { get; set; }

        /// <summary>MCP readOnlyHint — the tool does not modify its environment. Only emitted when explicitly set.</summary>
        public bool ReadOnly
        {
            get { return _readOnly; }
            set { _readOnly = value; ReadOnlySet = true; }
        }

        /// <summary>MCP destructiveHint — the tool may perform destructive updates. Only emitted when explicitly set.</summary>
        public bool Destructive
        {
            get { return _destructive; }
            set { _destructive = value; DestructiveSet = true; }
        }

        /// <summary>MCP idempotentHint — repeated calls with the same args have no additional effect. Only emitted when explicitly set.</summary>
        public bool Idempotent
        {
            get { return _idempotent; }
            set { _idempotent = value; IdempotentSet = true; }
        }

        /// <summary>True when ReadOnly was explicitly assigned.</summary>
        public bool ReadOnlySet { get; private set; }

        /// <summary>True when Destructive was explicitly assigned.</summary>
        public bool DestructiveSet { get; private set; }

        /// <summary>True when Idempotent was explicitly assigned.</summary>
        public bool IdempotentSet { get; private set; }

        public MCPToolAttribute(string name) => Name = name;
    }

    /// <summary>
    /// Describes a parameter for an MCP tool. Apply multiple times for multiple parameters.
    /// The generated JSON Schema maps directly to the MCP inputSchema.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    public sealed class MCPParamAttribute : Attribute
    {
        public string Name { get; }
        public string Description { get; set; } = "";
        public bool Required { get; set; }

        /// <summary>JSON Schema type: "string", "number", "boolean", "array", "object".</summary>
        public string Type { get; set; } = "string";

        /// <summary>If set, turns the parameter into a string enum with these allowed values.</summary>
        public string[] EnumValues { get; set; }

        /// <summary>For Type="array": the JSON Schema type of each item ("string", "number", etc.).</summary>
        public string ItemType { get; set; }

        /// <summary>
        /// Raw JSON Schema override. When set, replaces the auto-generated schema for this parameter.
        /// Useful for complex types like arrays of objects.
        /// </summary>
        public string JsonSchema { get; set; }

        public MCPParamAttribute(string name) => Name = name;
    }
}
