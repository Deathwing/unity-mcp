#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;
using LabelInfo = UnityMCP.InterfaceAudit.LabelInfo;

namespace UnityMCP
{
    internal static class LocalizationAudit
    {
        [MCPTool("localization", Description = "Check translation coverage, placeholders, glyphs and per-locale text overflow.",
            Details = "Supply translations by locale or existing Unity Localization StringTable assets. Use bindings to map keys to unique live label names or paths. With neither input, audit visible text in the current locale. No locale switch or scene edit.",
            Tags = new[] { "ui", "testing", "localization" })]
        [MCPParam("translations", Type = "object", Description = "Locale to {key:text} dictionaries. Up to 16 locales, 2000 entries each.")]
        [MCPParam("tables", Type = "object", Description = "Locale to Assets/... StringTable asset paths instead of translations.")]
        [MCPParam("reference", Description = "Source locale defining required keys. Otherwise use the union.")]
        [MCPParam("bindings", Type = "object", Description = "Translation key to exact scene label name or returned path.")]
        [MCPParam("limit", Type = "number", Description = "Maximum example findings, 1–200 (default 50).")]
        internal static object Run(Row args)
        {
            try
            {
                var translations = ReadTables(args);
                string source = ToolRegistry.GetString(args, "reference", null);
                if (source != null && !translations.ContainsKey(source)) throw new ArgumentException("Unknown reference locale.");
                Row bindings = args.TryGetValue("bindings", out var b) ? b as Row : new Row();
                if (bindings == null || bindings.Count > 64 || bindings.Values.Any(v => !(v is string name) || string.IsNullOrWhiteSpace(name)))
                    throw new ArgumentException("Provide at most 64 key to label name or path bindings.");
                if (bindings.Count > 0 && translations.Count == 0) throw new ArgumentException("Bindings require translations or tables.");
                var labels = translations.Count == 0 || bindings.Count > 0 ? InterfaceAudit.Labels().Take(513).ToList() : new List<LabelInfo>();
                return Evaluate(translations, source, bindings, labels, (int)InterfaceAudit.Number(args, "limit", 50, 1, 200));
            }
            catch (ArgumentException ex) { return ToolError.InvalidArgs(ex.Message); }
        }

        private static Dictionary<string, Row> ReadTables(Row args)
        {
            var output = new Dictionary<string, Row>();
            if (args.ContainsKey("translations") && args.ContainsKey("tables")) throw new ArgumentException("Choose translations or tables.");
            bool assets = args.ContainsKey("tables");
            if (!args.TryGetValue(assets ? "tables" : "translations", out var value)) return output;
            if (!(value is Row data) || data.Count < 1 || data.Count > 16) throw new ArgumentException("Expected 1–16 locales.");
            int chars = 0;
            foreach (var pair in data)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 64) throw new ArgumentException("Invalid locale.");
                var entries = assets ? Asset(pair.Value as string) : pair.Value as Row;
                if (entries == null || entries.Count > 2000) throw new ArgumentException("Each locale needs up to 2000 key to text entries.");
                foreach (var entry in entries)
                {
                    if (string.IsNullOrEmpty(entry.Key) || entry.Key.Length > 256 || !(entry.Value is string text) || text.Length > 4096 ||
                        (chars += text.Length + entry.Key.Length) > 2000000)
                        throw new ArgumentException("Use keys of 1–256 characters and values up to 4096. Limit total text to two million characters.");
                }
                output.Add(pair.Key, entries);
            }
            return output;
        }

        private static Row Asset(string path)
        {
            if (path == null || !path.StartsWith("Assets/", StringComparison.Ordinal) || path.Contains("\\") || path.Split('/').Contains("..") ||
                !path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Provide a StringTable asset under Assets.");
            var table = AssetDatabase.LoadMainAssetAtPath(path);
            if (!table || table.GetType().FullName != "UnityEngine.Localization.Tables.StringTable")
                throw new ArgumentException("Expected a Unity Localization StringTable at " + path);
            var result = new Row();
            if (!(table.GetType().GetProperty("Values")?.GetValue(table) is IEnumerable entries))
                throw new ArgumentException("StringTable does not expose entries in this package version.");
            foreach (var e in entries)
            {
                var key = e?.GetType().GetProperty("Key")?.GetValue(e) as string;
                if (string.IsNullOrEmpty(key) || result.ContainsKey(key) || result.Count == 2000)
                    throw new ArgumentException("StringTable has missing or duplicate shared keys, or exceeds 2000 entries.");
                result[key] = e.GetType().GetProperty("LocalizedValue")?.GetValue(e) as string ?? "";
            }
            return result;
        }

        private static string[] Tokens(string value) =>
            Regex.Matches(value, @"(?<!\{)\{([a-zA-Z0-9_.-]+)(?=[,:}])").Cast<Match>().Select(m => m.Groups[1].Value).OrderBy(s => s, StringComparer.Ordinal).ToArray();

        internal static Row Evaluate(Dictionary<string, Row> tables, string source, Row bindings, List<LabelInfo> labels, int limit)
        {
            if (labels.Count > 512) throw new ArgumentException("Limit scene checks to 512 visible labels.");
            var issues = new List<Row>();
            var counts = new Dictionary<string, int>();
            var coverage = new List<Row>();
            int measured = 0, glyphs = 0, unverifiedGlyphs = 0, budget = 500000;
            void Issue(string kind, string locale, string key, object evidence = null)
            {
                counts.TryGetValue(kind, out var n); counts[kind] = n + 1;
                if (issues.Count < limit) issues.Add(new Row { ["kind"] = kind, ["locale"] = locale, ["key"] = key, ["evidence"] = evidence });
            }
            void Check(string locale, string key, string text, LabelInfo label)
            {
                if (string.IsNullOrEmpty(text)) return;
                if (text.Length > 4096 || (budget -= text.Length) < 0)
                    throw new ArgumentException("Reduce layout checks to at most 4096 characters per string and 500,000 total.");
                if (label.Width > 0 && label.Height > 0 && label.Measure != null)
                {
                    try
                    {
                        Vector2 size = label.Measure(text);
                        if (!(size.x >= 0 && size.y >= 0)) throw new InvalidOperationException();
                        measured++;
                        if (size.x > label.Width + .5f || size.y > label.Height + .5f)
                            Issue("overflowRisk", locale, key, new Row { ["label"] = label.Path,
                                ["available"] = new[] { label.Width, label.Height }, ["preferred"] = new[] { size.x, size.y } });
                    }
                    catch (Exception) { Issue("measurementUnavailable", locale, key, label.Path); }
                }
                else Issue("layoutUnavailable", locale, key, label.Path);
                string plain = label.Rich ? Regex.Replace(text, @"<[^<>]{1,256}>", "") : text;
                var unique = new HashSet<int>();
                var missing = new List<string>();
                for (int i = 0; i < plain.Length; i++)
                {
                    if (char.IsWhiteSpace(plain[i]) || char.IsControl(plain[i])) continue;
                    int code = plain[i];
                    if (char.IsSurrogatePair(plain, i)) { code = char.ConvertToUtf32(plain, i); i++; }
                    if (!unique.Add(code)) continue;
                    bool? present;
                    try { present = label.Glyph?.Invoke(code); } catch (Exception) { present = null; }
                    if (present == null) { unverifiedGlyphs++; continue; }
                    glyphs++;
                    if (!present.Value && missing.Count < 32) missing.Add("U+" + code.ToString("X4"));
                }
                if (missing.Count > 0) Issue("missingPrimaryGlyph", locale, key, missing);
            }

            var keys = new SortedSet<string>(StringComparer.Ordinal);
            if (source == null) foreach (var table in tables.Values) keys.UnionWith(table.Keys);
            else keys.UnionWith(tables[source].Keys);
            if (keys.Count > 4000) throw new ArgumentException("Limit required keys to 4000 or select a reference locale.");
            if (tables.Count > 0 && keys.Count == 0) throw new ArgumentException("No required translation keys.");
            foreach (var key in bindings.Keys) if (!keys.Contains(key)) throw new ArgumentException("Unknown binding key " + key);
            foreach (var table in tables)
            {
                int present = 0;
                foreach (var key in keys)
                {
                    if (!table.Value.TryGetValue(key, out var item) || string.IsNullOrWhiteSpace((string)item))
                    { Issue("missingTranslation", table.Key, key); continue; }
                    present++;
                    var text = (string)item;
                    if (source != null && source != table.Key && !Tokens((string)tables[source][key]).SequenceEqual(Tokens(text)))
                        Issue("placeholderMismatch", table.Key, key);
                    if (!bindings.TryGetValue(key, out var selector)) continue;
                    var matches = labels.Where(l => l.Name == (string)selector || l.Path == (string)selector).Take(2).ToList();
                    if (matches.Count == 1) Check(table.Key, key, text, matches[0]);
                    else Issue(matches.Count == 0 ? "labelMissing" : "labelAmbiguous", table.Key, key, selector);
                }
                coverage.Add(new Row { ["locale"] = table.Key, ["present"] = present, ["required"] = keys.Count,
                    ["extra"] = table.Value.Keys.Count(k => !keys.Contains(k)) });
            }
            if (tables.Count == 0)
                foreach (var label in labels) Check("current", label.Path, label.Text, label);
            return new Row { ["coverage"] = coverage, ["labels"] = labels.Count, ["measured"] = measured,
                ["glyphsChecked"] = glyphs, ["glyphsUnverified"] = unverifiedGlyphs, ["counts"] = counts,
                ["findings"] = issues, ["omitted"] = counts.Values.Sum() - issues.Count };
        }
    }
}
#endif
