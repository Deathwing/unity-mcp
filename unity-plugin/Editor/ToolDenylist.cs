// ToolDenylist — tools this project's Editor refuses, whichever client asks.
//
// ProjectSettings/UnityMCP.json can list them next to maxClients:
//   { "disabledTools": ["run_command", "unity_manage_build"] }
// The unity_ prefix is optional. An MCP server's UNITY_MCP_DISABLED_TOOLS only
// shapes what that one server offers. Any other authenticated client reaches
// the Editor directly: the CLI, or a second server started without the
// variable. This list is enforced where the call runs. ToolRegistry.Execute
// refuses a listed tool (direct calls, batch ops, resumed jobs), MCPServer
// answers TOOL_DISABLED before queueing the call, and the tool metadata leaves
// the tool out. Without the field nothing changes. Tools the MCP server runs
// itself (unity_cli, unity_open_project, unity_pipeline …) never reach the
// Editor, so only UNITY_MCP_DISABLED_TOOLS can block them.
//
// This is a guardrail, not a security boundary. A client holding the session
// token can still run arbitrary code (run_command, script edits plus a
// recompile) unless those tools are listed too.
//
// The file is read again when its timestamp or size changes, so an edit
// applies to the next call without a domain reload. It fails closed:
//   - A file that cannot be read keeps the last list read in this Editor
//     session. That list survives domain reloads (SessionState, written before
//     each reload), so editing a script cannot clear it.
//   - With no such list (an Editor that starts with a broken file), a file that
//     mentions disabledTools refuses every tool call with TOOL_DISABLED and the
//     parse problem, until the file is fixed. A broken file that never mentions
//     the field disables nothing, as before.
//   - A failed read is retried on the next call and logged once per file state.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    [InitializeOnLoad]
    internal static class ToolDenylist
    {
        internal const string SettingsField = "disabledTools";
        internal const string SettingsDisplayPath = "ProjectSettings/UnityMCP.json";
        private const string SessionKeyPrefix = "UnityMCP.DisabledTools.LastGood:";

        private static readonly object s_lock = new object();
        private static string s_projectFile;
        // The stamp (write time, length) of the last successful read; a failed read stores none.
        private static bool s_stamped;
        private static long s_stampTicks;
        private static long s_stampLength;
        // The last list read successfully in this Editor session; null when none is known.
        private static HashSet<string> s_tools;
        // Why the file cannot be read right now; null when the last read succeeded.
        private static string s_problem;
        // True while every tool is refused: the file is unreadable, mentions the field, and no list is known.
        private static bool s_refuseAll;
        private static string s_warnedState;

        /// <summary>Tests replace the project list with this set. Null means the project file is read.</summary>
        internal static HashSet<string> TestOverride;

        static ToolDenylist()
        {
            // Application.dataPath is main-thread only. [InitializeOnLoad] runs this on the main
            // thread at domain load; a request thread that gets here first uses the working
            // directory, which the Editor keeps at the project root.
            try { s_projectFile = Path.Combine(Path.GetDirectoryName(Application.dataPath), "ProjectSettings", "UnityMCP.json"); }
            catch { s_projectFile = Path.Combine(Directory.GetCurrentDirectory(), "ProjectSettings", "UnityMCP.json"); }
            AssemblyReloadEvents.beforeAssemblyReload += Persist;
            Restore();
        }

        /// <summary>
        /// Restores the last good list of this Editor session and reads the file. MCPServer calls
        /// this on the main thread before it accepts connections (SessionState is main-thread only).
        /// </summary>
        internal static void Initialize()
        {
            Restore();
            _ = Current;
        }

        /// <summary>The UnityMCP.json this list comes from. Tests point it at a file of their own.</summary>
        internal static string ProjectFile
        {
            get { lock (s_lock) return s_projectFile; }
            set
            {
                lock (s_lock)
                {
                    s_projectFile = value;
                    ResetLocked();
                }
                Restore();
            }
        }

        /// <summary>True when the project refuses this tool (bare or unity_-prefixed name), or refuses every tool because its list cannot be read.</summary>
        internal static bool IsDisabled(string tool)
        {
            var name = BatchPolicy.NormalizeToolName(tool);
            if (name.Length == 0) return false;
            if (TestOverride != null) return TestOverride.Contains(name);
            lock (s_lock)
            {
                RefreshLocked();
                return s_refuseAll || (s_tools != null && s_tools.Contains(name));
            }
        }

        /// <summary>True when the project lists this tool, so tool lists leave it out. Refusing every tool hides none: the calls explain why.</summary>
        internal static bool IsHidden(string tool)
        {
            var name = BatchPolicy.NormalizeToolName(tool);
            return name.Length > 0 && Current.Contains(name);
        }

        /// <summary>The bare names the project lists (the last good list). Callers must not modify the set.</summary>
        internal static HashSet<string> Current
        {
            get
            {
                var test = TestOverride;
                if (test != null) return test;
                lock (s_lock)
                {
                    RefreshLocked();
                    return s_tools ?? new HashSet<string>(StringComparer.Ordinal);
                }
            }
        }

        private static void RefreshLocked()
        {
            long ticks = 0, length = -1;
            try
            {
                var info = new FileInfo(s_projectFile);
                if (info.Exists) { ticks = info.LastWriteTimeUtc.Ticks; length = info.Length; }
            }
            catch { }
            if (s_stamped && ticks == s_stampTicks && length == s_stampLength) return;

            var read = Read(s_projectFile, out var problem, out var mentionsField);
            if (read != null)
            {
                var changed = s_tools == null || !s_tools.SetEquals(read);
                s_tools = read;
                s_problem = null;
                s_refuseAll = false;
                s_warnedState = null;
                s_stamped = true;
                s_stampTicks = ticks;
                s_stampLength = length;
                if (changed) PersistIfOnMainThread();
                return;
            }
            // Keep the stamp of the last good read, so the next call reads again.
            s_problem = problem;
            s_refuseAll = s_tools == null && mentionsField;
            var state = $"{ticks}:{length}:{problem}";
            if (state == s_warnedState) return;
            s_warnedState = state;
            Debug.LogWarning($"[UnityMCP] Could not read {SettingsField} from {s_projectFile}: {problem} " + (s_tools != null
                ? "The Editor keeps the tools it disabled before."
                : s_refuseAll
                    ? "No earlier list is known in this Editor session, so the Editor refuses every tool call until the file is fixed."
                    : "The file does not mention it, so no tool is disabled."));
        }

        private static void ResetLocked()
        {
            s_stamped = false;
            s_tools = null;
            s_problem = null;
            s_refuseAll = false;
            s_warnedState = null;
        }

        private static string SessionKey(string projectFile) => SessionKeyPrefix + Path.GetFullPath(projectFile);

        private static bool OnMainThread()
        {
            try { return UnityEditorInternal.InternalEditorUtility.CurrentThreadIsMainThread(); }
            catch { return false; }
        }

        /// <summary>Saves the last good list in SessionState, which survives domain reloads. Main thread only.</summary>
        private static void Persist()
        {
            if (!OnMainThread()) return;
            string file, value;
            lock (s_lock)
            {
                if (s_tools == null) return;
                file = s_projectFile;
                value = string.Join("\n", s_tools.OrderBy(name => name, StringComparer.Ordinal));
            }
            try { SessionState.SetString(SessionKey(file), "list:" + value); } catch { }
        }

        private static void PersistIfOnMainThread()
        {
            // Called under s_lock; SessionState is main-thread only. Request threads leave it to
            // the next main-thread read or to the save before the next domain reload.
            if (!OnMainThread() || s_tools == null) return;
            try { SessionState.SetString(SessionKey(s_projectFile), "list:" + string.Join("\n", s_tools.OrderBy(name => name, StringComparer.Ordinal))); } catch { }
        }

        /// <summary>Takes the list saved before the last domain reload as the last good list, unless one is known already.</summary>
        private static void Restore()
        {
            if (!OnMainThread()) return;
            string file;
            lock (s_lock)
            {
                if (s_tools != null) return;
                file = s_projectFile;
            }
            string saved;
            try { saved = SessionState.GetString(SessionKey(file), null); }
            catch { return; }
            if (saved == null || !saved.StartsWith("list:", StringComparison.Ordinal)) return;
            var tools = new HashSet<string>(saved.Substring(5).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
            lock (s_lock)
            {
                if (s_tools != null || s_projectFile != file) return;
                s_tools = tools;
                s_refuseAll = false;
            }
        }

        /// <summary>For tests: what a domain reload does (save, statics reset, restore).</summary>
        internal static void SimulateDomainReload()
        {
            Persist();
            lock (s_lock) ResetLocked();
            Restore();
        }

        /// <summary>For tests: forgets the list saved for <paramref name="projectFile"/>.</summary>
        internal static void ForgetSession(string projectFile)
        {
            try { SessionState.EraseString(SessionKey(projectFile)); } catch { }
        }

        /// <summary>
        /// Reads `disabledTools` from a UnityMCP.json. A missing file or field yields an empty
        /// set. A file that cannot be read or is not valid JSON, or a field that is not an
        /// array of strings, yields null after a warning.
        /// </summary>
        internal static HashSet<string> Read(string projectFile, Action<string> warn)
        {
            var tools = Read(projectFile, out var problem, out _);
            if (tools == null) warn($"Could not read {SettingsField} from {projectFile}: {problem}");
            return tools;
        }

        /// <summary>
        /// Reads `disabledTools`; null with <paramref name="problem"/> when the file cannot be used.
        /// <paramref name="mentionsField"/> says whether the file names the field (true when its
        /// text could not be read at all).
        /// </summary>
        internal static HashSet<string> Read(string projectFile, out string problem, out bool mentionsField)
        {
            var tools = new HashSet<string>(StringComparer.Ordinal);
            problem = null;
            mentionsField = false;
            string text;
            try { text = File.ReadAllText(projectFile); }
            catch (FileNotFoundException) { return tools; }
            catch (DirectoryNotFoundException) { return tools; }
            catch (Exception ex)
            {
                problem = ex.Message;
                mentionsField = true;
                return null;
            }
            mentionsField = text.IndexOf(SettingsField, StringComparison.Ordinal) >= 0;
            try
            {
                var json = Encoding.UTF8.GetBytes(text);
                using var reader = JsonReaderWriterFactory.CreateJsonReader(json, new XmlDictionaryReaderQuotas());
                var root = XDocument.Load(reader).Root;
                if ((string)root?.Attribute("type") != "object") throw new FormatException("Expected a JSON object.");
                var field = root.Elements(SettingsField).SingleOrDefault();
                if (field == null) return tools;
                if ((string)field.Attribute("type") != "array") throw new FormatException($"{SettingsField} requires an array of tool names.");
                foreach (var item in field.Elements())
                {
                    if ((string)item.Attribute("type") != "string") throw new FormatException($"{SettingsField} requires an array of tool names.");
                    var name = BatchPolicy.NormalizeToolName(item.Value);
                    if (name.Length > 0) tools.Add(name);
                }
                return tools;
            }
            catch (Exception ex)
            {
                problem = ex.Message;
                return null;
            }
        }

        /// <summary>The TOOL_DISABLED result for a tool the project disables, or for any tool while the list cannot be read.</summary>
        internal static Dictionary<string, object> Error(string tool)
        {
            var name = BatchPolicy.NormalizeToolName(tool);
            string problem = null;
            bool refuseAll;
            lock (s_lock)
            {
                refuseAll = TestOverride == null && s_refuseAll && (s_tools == null || !s_tools.Contains(name));
                if (refuseAll) problem = s_problem;
            }
            if (refuseAll)
                return ToolError.Make(ToolErrorCodes.ToolDisabled,
                    $"Tool unity_{name} is refused: {SettingsDisplayPath} mentions {SettingsField} but cannot be read ({problem}), so the Editor cannot tell which tools the project disables and refuses every tool call.",
                    $"Ask the user to fix {SettingsDisplayPath}. The next call reads it again.",
                    retryable: false,
                    extra: new Dictionary<string, object> { { "tool", name }, { "disabledBy", SettingsDisplayPath }, { "configError", problem ?? "" } });
            return ToolError.Make(ToolErrorCodes.ToolDisabled,
                $"Tool unity_{name} is disabled for this project by {SettingsField} in {SettingsDisplayPath}.",
                $"Ask the user to remove '{name}' from {SettingsField} in {SettingsDisplayPath}. The Editor refuses it for every client, including batch ops.",
                retryable: false,
                extra: new Dictionary<string, object> { { "tool", name }, { "disabledBy", SettingsDisplayPath } });
        }
    }
}

#endif
