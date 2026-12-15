// UitkValidation — what Unity thinks of a UXML / USS / TSS file, right after
// it was written:
//
//   importer   AssetDatabase.ImportAsset (synchronous) and the asset's import
//              log (AssetImporter.GetImportLog, by reflection): XML syntax
//              errors, unresolved Style/Template references, USS parse errors
//              and warnings (unknown properties with did-you-mean, bad values).
//   schema     UXML only. The importer accepts unknown element types and
//              attributes silently, so the file is checked against the
//              registered UXML types (UxmlSerializedDataRegistry in Unity 6):
//              unknown elements are errors (they become plain VisualElements or
//              fail to instantiate), unknown attributes warnings (ignored).
//   instantiate  UXML only. VisualTreeAsset.Instantiate() with the console
//              captured, for whatever the factories still complain about.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;

using UnityEditor;

using UnityEngine;
using UnityEngine.UIElements;

namespace UnityMCP
{
    internal static class UitkValidation
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        /// <summary>Attributes the UXML importer handles itself (never "unknown").</summary>
        private static readonly HashSet<string> SpecialAttributes = new HashSet<string>(StringComparer.Ordinal)
        {
            "class", "style", "content-container", "slot", "slot-name", "template", "editor-extension-mode", "name"
        };

        private static readonly Regex LineRx = new Regex(@"\((\d+),(\d+)\)|line (\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>Import synchronously and collect importer + schema + instantiate diagnostics.</summary>
        public static Dictionary<string, object> ImportAndValidate(string assetPath, string content = null)
        {
            var errors = new List<object>();
            var warnings = new List<object>();
            var captured = new List<(LogType type, string message)>();
            Application.LogCallback cb = (msg, stack, type) => captured.Add((type, msg));
            Application.logMessageReceived += cb;
            try
            {
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            }
            finally
            {
                Application.logMessageReceived -= cb;
            }

            var logEntries = ImportLogEntries(assetPath);
            if (logEntries != null)
            {
                foreach (var (isError, message, line) in logEntries)
                    (isError ? errors : warnings).Add(Diag("importer", message, line));
            }
            else
            {
                foreach (var (type, message) in captured)
                {
                    if (type == LogType.Log) continue;
                    var isError = type == LogType.Error || type == LogType.Exception || type == LogType.Assert;
                    (isError ? errors : warnings).Add(Diag("importer", message, 0));
                }
            }

            var mainType = AssetDatabase.GetMainAssetTypeAtPath(assetPath);
            var ext = System.IO.Path.GetExtension(assetPath).ToLowerInvariant();
            if (ext == ".uxml")
            {
                var flaggedTypes = new HashSet<string>(StringComparer.Ordinal);
                if (content == null)
                {
                    try { content = System.IO.File.ReadAllText(assetPath); } catch { }
                }
                if (content != null && UxmlDocument.TryParse(content, out var doc, out _))
                    CheckSchema(doc, errors, warnings, flaggedTypes);

                var vta = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(assetPath);
                if (vta != null)
                {
                    var inst = new List<(LogType type, string message)>();
                    Application.LogCallback icb = (msg, stack, type) => inst.Add((type, msg));
                    Application.logMessageReceived += icb;
                    try { vta.Instantiate(); }
                    catch (Exception ex) { inst.Add((LogType.Exception, ex.GetBaseException().Message)); }
                    finally { Application.logMessageReceived -= icb; }
                    foreach (var (type, message) in inst)
                    {
                        if (type == LogType.Log) continue;
                        if (flaggedTypes.Any(t => message.IndexOf("'" + t + "'", StringComparison.Ordinal) >= 0)) continue;
                        var isError = type == LogType.Error || type == LogType.Exception || type == LogType.Assert;
                        (isError ? errors : warnings).Add(Diag("instantiate", message, 0));
                    }
                }
                else if (errors.Count == 0)
                    errors.Add(Diag("importer", "The file did not import as a VisualTreeAsset.", 0));
            }
            else if ((ext == ".uss" || ext == ".tss") && mainType == null && errors.Count == 0)
                errors.Add(Diag("importer", "The file did not import as a style sheet.", 0));

            return new Dictionary<string, object>
            {
                { "ok", errors.Count == 0 },
                { "errors", errors },
                { "warnings", warnings },
                { "importedAs", mainType?.Name }
            };
        }

        private static Dictionary<string, object> Diag(string source, string message, int line, string extraKey = null, object extraValue = null)
        {
            var msg = CleanMessage(message);
            if (line <= 0)
            {
                var m = LineRx.Match(msg);
                if (m.Success) int.TryParse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Value, out line);
            }
            var d = new Dictionary<string, object> { { "source", source }, { "message", msg } };
            if (line > 0) d["line"] = (long)line;
            if (extraKey != null) d[extraKey] = extraValue;
            return d;
        }

        /// <summary>First lines of a log message, without managed stack frames.</summary>
        internal static string CleanMessage(string message)
        {
            if (string.IsNullOrEmpty(message)) return "";
            var s = message.Replace("\r\n", "\n");
            var at = s.IndexOf("\n  at ", StringComparison.Ordinal);
            if (at >= 0) s = s.Substring(0, at);
            return s.Trim();
        }

        /// <summary>(isError, message, line) from the asset's import log; null when the API is unavailable.</summary>
        private static List<(bool, string, int)> ImportLogEntries(string assetPath)
        {
            try
            {
                var m = typeof(AssetImporter).GetMethod("GetImportLog", Any, null, new[] { typeof(string) }, null);
                if (m == null) return null;
                var log = m.Invoke(null, new object[] { assetPath });
                if (log == null) return new List<(bool, string, int)>();
                var entries = log.GetType().GetProperty("logEntries", Any)?.GetValue(log) as IEnumerable;
                var result = new List<(bool, string, int)>();
                if (entries == null) return result;
                foreach (var e in entries)
                {
                    var t = e.GetType();
                    var message = (t.GetField("message", Any)?.GetValue(e) ?? t.GetProperty("message", Any)?.GetValue(e)) as string ?? "";
                    var flags = (t.GetField("flags", Any)?.GetValue(e) ?? t.GetProperty("flags", Any)?.GetValue(e))?.ToString() ?? "";
                    var lineObj = t.GetField("line", Any)?.GetValue(e) ?? t.GetProperty("line", Any)?.GetValue(e);
                    var line = lineObj is int li ? li : 0;
                    result.Add((flags.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0, message, line));
                }
                return result;
            }
            catch { return null; }
        }

        // ── Schema check ──────────────────────────────────────────────

        private static Type s_RegistryType;
        private static bool s_RegistryLooked;

        private static Type Registry
        {
            get
            {
                if (!s_RegistryLooked)
                {
                    s_RegistryLooked = true;
                    foreach (var asm in ToolRegistry.LoadedAssemblies())
                    {
                        var t = asm.GetType("UnityEditor.UIElements.UxmlSerializedDataRegistry", false);
                        if (t != null) { s_RegistryType = t; break; }
                    }
                }
                return s_RegistryType;
            }
        }

        /// <summary>Full names of every registered UXML element / UxmlObject type (Unity 6), or null.</summary>
        internal static HashSet<string> RegisteredTypeNames()
        {
            try
            {
                if (!(Registry?.GetProperty("SerializedDataTypes", Any)?.GetValue(null) is IDictionary dict)) return null;
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var k in dict.Keys) if (k != null) set.Add(k.ToString());
                return set.Count > 0 ? set : null;
            }
            catch { return null; }
        }

        /// <summary>UXML attribute names the type accepts (Unity 6 registry), or null when unknown.</summary>
        internal static List<string> AttributeNames(string fullTypeName)
        {
            try
            {
                var desc = Registry?.GetMethod("GetDescription", Any, null, new[] { typeof(string) }, null)?.Invoke(null, new object[] { fullTypeName });
                if (desc == null) return null;
                if (!(desc.GetType().GetProperty("serializedAttributes", Any)?.GetValue(desc) is IEnumerable attrs)) return null;
                var names = new List<string>();
                foreach (var a in attrs)
                {
                    var n = a?.GetType().GetProperty("name", Any)?.GetValue(a) as string;
                    if (!string.IsNullOrEmpty(n)) names.Add(n);
                }
                return names;
            }
            catch { return null; }
        }

        internal static void CheckSchema(UxmlDocument doc, List<object> errors, List<object> warnings, HashSet<string> flaggedTypes)
        {
            var registered = RegisteredTypeNames();
            var veTypes = UxmlDocument.VisualElementTypes;
            var attrCache = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var stack = new Stack<XElement>(UxmlDocument.VisualChildren(doc.Root).Reverse());
            while (stack.Count > 0)
            {
                var e = stack.Pop();
                var local = e.Name.LocalName;
                if (local == "Instance") continue;
                var full = UxmlDocument.FullTypeName(e);
                var known = veTypes.ContainsKey(full) || (registered != null && registered.Contains(full));
                if (!known)
                {
                    flaggedTypes.Add(full);
                    var guess = StringSuggest.Closest(UxmlDocument.TypeSegment(e),
                        veTypes.Values.Where(t => t.IsPublic && !t.IsAbstract && t.Namespace == (string.IsNullOrEmpty(e.Name.NamespaceName) ? t.Namespace : e.Name.NamespaceName)).Select(t => t.Name).Distinct());
                    var msg = $"Unknown element type <{QualifiedName(e)}> ('{full}')" + (guess != null ? $" — did you mean '{guess}'?" : ".") +
                        " Check the spelling and the xmlns declaration; custom elements need [UxmlElement] and a compiled class.";
                    var d = Diag("schema", msg, UxmlDocument.LineOf(e));
                    d["element"] = doc.PathOf(e);
                    if (guess != null) d["didYouMean"] = guess;
                    errors.Add(d);
                    continue;
                }
                if (!attrCache.TryGetValue(full, out var names)) attrCache[full] = names = AttributeNames(full);
                if (names != null)
                {
                    foreach (var a in e.Attributes())
                    {
                        if (a.IsNamespaceDeclaration || !string.IsNullOrEmpty(a.Name.NamespaceName)) continue;
                        var an = a.Name.LocalName;
                        if (SpecialAttributes.Contains(an) || names.Contains(an)) continue;
                        var guess = StringSuggest.Closest(an, names);
                        var msg = $"<{QualifiedName(e)}> has no attribute '{an}' — Unity ignores it" + (guess != null ? $"; did you mean '{guess}'?" : ".");
                        var d = Diag("schema", msg, UxmlDocument.LineOf(e));
                        d["element"] = doc.PathOf(e);
                        d["attribute"] = an;
                        if (guess != null) d["didYouMean"] = guess;
                        warnings.Add(d);
                    }
                }
                foreach (var c in UxmlDocument.VisualChildren(e).Reverse()) stack.Push(c);
            }
        }

        private static string QualifiedName(XElement e)
        {
            var prefix = e.GetPrefixOfNamespace(e.Name.Namespace);
            return string.IsNullOrEmpty(prefix) ? e.Name.LocalName : prefix + ":" + e.Name.LocalName;
        }
    }
}

#endif
