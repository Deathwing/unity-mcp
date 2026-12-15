// RunCommandUsage — opt-in, local-only usage fingerprints for run_command.
//
// Records which Unity/.NET APIs agent code reaches for (member-chain heads
// such as `AssetDatabase.Refresh` or `new GameObject`) — never the source
// text — as one JSON line per run under <project>/Library/UnityMCP/. The
// fingerprinter is a pure pass over the source (literals and comments
// stripped first) so it can be unit-tested without an editor.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class RunCommandUsage
    {
        internal const int MaxFingerprints = 200;
        internal const int TopApiCount = 50;
        internal const int TopHintCount = 20;
        internal const long RotateAtBytes = 5L * 1024 * 1024;
        internal const string FileName = "run-command-usage.jsonl";
        internal const string OldFileName = "run-command-usage.old.jsonl";
        internal const string EnvVar = "UNITY_MCP_USAGE_LOG";
        internal const string PrefKey = "UnityMCP.UsageLog";

        private static readonly object WriteLock = new object();

        // ─── Enablement / paths ─────────────────────────────────

        /// <summary>Pure: does the environment variable value switch logging on?</summary>
        internal static bool IsEnabledByEnvValue(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            var v = value.Trim();
            return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Main thread only (reads EditorPrefs).</summary>
        internal static bool IsEnabled()
        {
            try
            {
                if (IsEnabledByEnvValue(Environment.GetEnvironmentVariable(EnvVar))) return true;
                return EditorPrefs.GetBool(PrefKey, false);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Main thread only (Application.dataPath).</summary>
        internal static string ProjectRoot()
        {
            try { return Path.GetDirectoryName(Path.GetFullPath(Application.dataPath)); }
            catch { return null; }
        }

        internal static string LogPath(string projectRoot) =>
            Path.Combine(projectRoot, "Library", "UnityMCP", FileName);

        internal static string OldLogPath(string projectRoot) =>
            Path.Combine(projectRoot, "Library", "UnityMCP", OldFileName);

        // ─── Recording ──────────────────────────────────────────

        /// <summary>
        /// Fingerprints <paramref name="source"/> and appends one JSON line on a
        /// background thread. Never throws; never records the source itself.
        /// </summary>
        internal static void Record(string projectRoot, bool ok, long compileMs, long executeMs, string source, List<string> hints = null)
        {
            if (string.IsNullOrEmpty(projectRoot)) return;
            var snapshot = source ?? "";
            var hintSnapshot = hints == null ? null : new List<string>(hints);
            var ts = DateTime.UtcNow;
            try
            {
                Task.Run(() =>
                {
                    try
                    {
                        var fingerprints = Fingerprint(snapshot);
                        var line = FormatLine(ts, ok, compileMs, executeMs, fingerprints, hintSnapshot);
                        AppendLine(projectRoot, line);
                    }
                    catch
                    {
                        // Usage logging must never affect the tool.
                    }
                });
            }
            catch
            {
            }
        }

        /// <param name="hints">"tool action" keys of the RunCommandHints that matched (omitted from the line when empty).</param>
        internal static string FormatLine(DateTime tsUtc, bool ok, long compileMs, long executeMs, List<string> fingerprints, List<string> hints = null)
        {
            var entry = new Dictionary<string, object>
            {
                { "ts", tsUtc.ToString("o", CultureInfo.InvariantCulture) },
                { "ok", ok },
                { "compileMs", compileMs },
                { "executeMs", executeMs },
                { "fingerprints", new List<object>((fingerprints ?? new List<string>()).Cast<object>()) },
            };
            if (hints != null && hints.Count > 0)
                entry["hints"] = new List<object>(hints.Cast<object>());
            return MiniJSON.Serialize(entry);
        }

        private static void AppendLine(string projectRoot, string line)
        {
            lock (WriteLock)
            {
                var path = LogPath(projectRoot);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length >= RotateAtBytes)
                    {
                        var old = OldLogPath(projectRoot);
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }
                }
                catch
                {
                    // Rotation failure is not fatal; keep appending.
                }
                File.AppendAllText(path, line + "\n", new UTF8Encoding(false));
            }
        }

        // ─── Report ─────────────────────────────────────────────

        /// <summary>Reads both log files and aggregates them. Never throws.</summary>
        internal static Dictionary<string, object> BuildReport(string projectRoot, bool enabled)
        {
            var lines = new List<string>();
            string path = null;
            try
            {
                if (!string.IsNullOrEmpty(projectRoot))
                {
                    path = LogPath(projectRoot);
                    lock (WriteLock)
                    {
                        foreach (var p in new[] { OldLogPath(projectRoot), path })
                            if (File.Exists(p)) lines.AddRange(File.ReadAllLines(p));
                    }
                }
            }
            catch
            {
            }
            var report = Aggregate(lines);
            report["enabled"] = enabled;
            if (path != null) report["path"] = path;
            return report;
        }

        /// <summary>Pure aggregation over JSONL lines (unparsable lines are skipped).</summary>
        internal static Dictionary<string, object> Aggregate(IEnumerable<string> jsonLines)
        {
            var runs = 0;
            var failures = 0;
            var counts = new Dictionary<string, int>();
            var lastSeen = new Dictionary<string, string>();
            var hintCounts = new Dictionary<string, int>();
            var hintLastSeen = new Dictionary<string, string>();
            var hintedRuns = 0;

            foreach (var raw in jsonLines ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                Dictionary<string, object> entry;
                try { entry = MiniJSON.Deserialize(raw) as Dictionary<string, object>; }
                catch { entry = null; }
                if (entry == null) continue;

                runs++;
                if (entry.TryGetValue("ok", out var okRaw) && okRaw is bool okFlag && !okFlag) failures++;
                var ts = entry.TryGetValue("ts", out var tsRaw) && tsRaw != null ? tsRaw.ToString() : "";
                if (entry.TryGetValue("fingerprints", out var fpRaw) && fpRaw is List<object> fps)
                {
                    foreach (var fp in fps)
                    {
                        var key = fp?.ToString();
                        if (string.IsNullOrEmpty(key)) continue;
                        counts[key] = counts.TryGetValue(key, out var c) ? c + 1 : 1;
                        if (!lastSeen.TryGetValue(key, out var seen) || string.CompareOrdinal(ts, seen) > 0)
                            lastSeen[key] = ts;
                    }
                }
                if (entry.TryGetValue("hints", out var hintsRaw) && hintsRaw is List<object> hintList && hintList.Count > 0)
                {
                    hintedRuns++;
                    foreach (var h in hintList.Select(x => x?.ToString()).Where(x => !string.IsNullOrEmpty(x)).Distinct())
                    {
                        hintCounts[h] = hintCounts.TryGetValue(h, out var hc) ? hc + 1 : 1;
                        if (!hintLastSeen.TryGetValue(h, out var hs) || string.CompareOrdinal(ts, hs) > 0)
                            hintLastSeen[h] = ts;
                    }
                }
            }

            // "Could have used" ranking: native tools that matched agent code
            // (RunCommandHints), most frequent first. Keys are "tool action".
            var couldHaveUsed = hintCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(TopHintCount)
                .Select(kv =>
                {
                    var space = kv.Key.IndexOf(' ');
                    var row = new Dictionary<string, object>
                    {
                        { "tool", space < 0 ? kv.Key : kv.Key.Substring(0, space) },
                        { "count", kv.Value },
                        { "lastSeen", hintLastSeen.TryGetValue(kv.Key, out var ls) ? ls : "" },
                    };
                    if (space >= 0) row["action"] = kv.Key.Substring(space + 1);
                    return (object)row;
                })
                .ToList();

            var top = counts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(TopApiCount)
                .Select(kv => (object)new Dictionary<string, object>
                {
                    { "fingerprint", kv.Key },
                    { "count", kv.Value },
                    { "lastSeen", lastSeen.TryGetValue(kv.Key, out var ls) ? ls : "" },
                })
                .ToList();

            var note = runs == 0
                ? $"No run_command usage recorded. Enable local fingerprints with {EnvVar}=1 or EditorPrefs \"{PrefKey}\"=true; only API member-chain heads are stored, never source text."
                : $"Aggregated from Library/UnityMCP/{FileName} (+ .old). Fingerprints are API member-chain heads seen in agent code; no source text is stored.";

            return new Dictionary<string, object>
            {
                { "runs", runs },
                { "failures", failures },
                { "failureRate", runs == 0 ? 0.0 : Math.Round((double)failures / runs, 4) },
                { "topApis", top },
                { "couldHaveUsed", couldHaveUsed },
                { "hintedRuns", hintedRuns },
                { "note", note },
            };
        }

        // ─── Fingerprinting ─────────────────────────────────────

        private static readonly HashSet<string> Keywords = new HashSet<string>(StringComparer.Ordinal)
        {
            "abstract", "as", "base", "break", "case", "catch", "checked", "class", "const", "continue",
            "default", "delegate", "do", "else", "enum", "event", "explicit", "extern", "false", "finally",
            "fixed", "for", "foreach", "goto", "if", "implicit", "in", "interface", "internal", "is", "lock",
            "namespace", "new", "null", "operator", "out", "override", "params", "private", "protected",
            "public", "readonly", "ref", "return", "sealed", "sizeof", "stackalloc", "static", "struct",
            "switch", "this", "throw", "true", "try", "typeof", "unchecked", "unsafe", "using", "virtual",
            "void", "volatile", "while", "var", "await", "async", "yield", "nameof", "when", "where",
            "select", "from", "let", "orderby", "group", "into", "join", "get", "set", "value", "record",
            "dynamic", "partial", "global", "init", "with", "not", "and", "or",
        };

        // Built-in type aliases that legitimately head a chain (string.Join).
        private static readonly HashSet<string> TypeKeywords = new HashSet<string>(StringComparer.Ordinal)
        {
            "string", "int", "long", "float", "double", "bool", "object", "char", "byte", "short", "uint",
            "ulong", "ushort", "sbyte", "decimal",
        };

        // Namespace segments dropped from the front of a chain so
        // `UnityEngine.SceneManagement.SceneManager.GetActiveScene` and
        // `SceneManager.GetActiveScene` fingerprint identically.
        private static readonly HashSet<string> NamespaceRoots = new HashSet<string>(StringComparer.Ordinal)
        {
            "System", "UnityEngine", "UnityEditor", "Unity", "Microsoft", "TMPro", "Cinemachine",
        };

        private static readonly HashSet<string> NamespaceSegments = new HashSet<string>(StringComparer.Ordinal)
        {
            "SceneManagement", "UI", "UIElements", "Rendering", "Animations", "Audio", "Build", "Compilation",
            "Experimental", "IO", "Linq", "Collections", "Generic", "Concurrent", "Text", "Threading", "Tasks",
            "Reflection", "Diagnostics", "Globalization", "AI", "Networking", "Events", "Playables", "Timeline",
            "Tilemaps", "PackageManager", "Presets", "Search", "SearchService", "ShortcutManagement", "Overlays",
            "Toolbars", "Callbacks", "EditorTools", "Profiling", "Serialization", "Video", "XR", "Assertions",
            "U2D", "Sprites", "Requests", "VersionControl", "Analytics", "Jobs", "Mathematics", "Burst",
            "Entities", "Universal", "HighDefinition", "LowLevel", "Reporting", "Player", "Content", "Pipeline",
            "Animation", "Physics", "Windows", "Localization", "AddressableAssets", "ResourceManagement",
            "InputSystem", "TestTools", "Formats", "Fbx", "ProBuilder", "Splines", "VFX", "Runtime", "Editor",
        };

        /// <summary>Distinct member-chain heads found in the source, capped at <see cref="MaxFingerprints"/>.</summary>
        internal static List<string> Fingerprint(string source)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(source)) return result;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var text = StripLiteralsAndComments(source);
            var tokens = Tokenize(text);

            var i = 0;
            while (i < tokens.Count && result.Count < MaxFingerprints)
            {
                var tok = tokens[i];
                if (tok.Kind != TokenKind.Ident) { i++; continue; }

                // `.ident` continuation of something we did not start (e.g. a
                // call result): skip it.
                if (i > 0 && tokens[i - 1].Kind == TokenKind.Dot) { i++; continue; }

                if (tok.Text == "new")
                {
                    var j = i + 1;
                    var segs = ReadChain(tokens, ref j);
                    if (segs.Count > 0)
                    {
                        segs = StripNamespaces(segs);
                        var typeSeg = segs[segs.Count - 1];
                        Add(result, seen, "new " + typeSeg);
                        // `new T(...).Member` — the receiver type is known.
                        if (j < tokens.Count && tokens[j].Kind == TokenKind.Open)
                        {
                            var close = MatchParen(tokens, j);
                            if (close > 0 && close + 2 < tokens.Count && tokens[close + 1].Kind == TokenKind.Dot &&
                                tokens[close + 2].Kind == TokenKind.Ident)
                            {
                                var k = close + 2;
                                var tail = ReadChain(tokens, ref k);
                                if (tail.Count > 0)
                                    Add(result, seen, StripGenericSuffix(typeSeg) + "." + tail[0]);
                                j = k;
                            }
                        }
                    }
                    i = Math.Max(j, i + 1);
                    continue;
                }

                if (Keywords.Contains(tok.Text)) { i++; continue; }

                {
                    var j = i;
                    var segs = ReadChain(tokens, ref j);
                    i = Math.Max(j, i + 1);
                    if (segs.Count < 2) continue;
                    segs = StripNamespaces(segs);
                    if (segs.Count < 2) continue;
                    var head = segs[0];
                    var bare = StripGenericSuffix(head);
                    if (!(TypeKeywords.Contains(bare) || (bare.Length > 0 && char.IsUpper(bare[0])))) continue;
                    Add(result, seen, head + "." + segs[1]);
                }
            }
            return result;
        }

        private static void Add(List<string> result, HashSet<string> seen, string fp)
        {
            if (result.Count >= MaxFingerprints) return;
            if (seen.Add(fp)) result.Add(fp);
        }

        private static string StripGenericSuffix(string seg)
        {
            var lt = seg.IndexOf('<');
            return lt < 0 ? seg : seg.Substring(0, lt);
        }

        private static List<string> StripNamespaces(List<string> segs)
        {
            var start = 0;
            if (segs.Count >= 3 && NamespaceRoots.Contains(segs[0]))
            {
                start = 1;
                while (segs.Count - start >= 3 && NamespaceSegments.Contains(segs[start])) start++;
            }
            return start == 0 ? segs : segs.Skip(start).ToList();
        }

        /// <summary>
        /// Reads `Ident[&lt;...&gt;](.Ident[&lt;...&gt;])*` starting at
        /// <paramref name="i"/>; leaves <paramref name="i"/> on the first token
        /// after the chain. Generic argument lists are normalized to `&lt;T&gt;`.
        /// </summary>
        private static List<string> ReadChain(List<Token> tokens, ref int i)
        {
            var segs = new List<string>();
            while (i < tokens.Count && tokens[i].Kind == TokenKind.Ident)
            {
                var text = tokens[i].Text;
                // Only the chain head is keyword-filtered: contextual keywords
                // (value, get, select, …) are legitimate member names.
                if (segs.Count == 0 && Keywords.Contains(text)) break;
                i++;
                if (i < tokens.Count && tokens[i].Kind == TokenKind.Lt && TryReadGenericArgs(tokens, i, out var after))
                {
                    text += "<T>";
                    i = after;
                }
                segs.Add(text);
                if (i < tokens.Count && tokens[i].Kind == TokenKind.Open) break;
                if (i + 1 < tokens.Count && tokens[i].Kind == TokenKind.Dot && tokens[i + 1].Kind == TokenKind.Ident)
                {
                    i++;
                    continue;
                }
                break;
            }
            return segs;
        }

        /// <summary>Is the `&lt;` at <paramref name="i"/> a balanced generic argument list of type-ish tokens?</summary>
        private static bool TryReadGenericArgs(List<Token> tokens, int i, out int after)
        {
            after = i;
            var depth = 0;
            var j = i;
            while (j < tokens.Count)
            {
                var t = tokens[j];
                switch (t.Kind)
                {
                    case TokenKind.Lt: depth++; break;
                    case TokenKind.Gt:
                        depth--;
                        if (depth == 0)
                        {
                            after = j + 1;
                            return j > i + 1; // at least one token inside
                        }
                        break;
                    case TokenKind.Ident:
                    case TokenKind.Dot:
                    case TokenKind.Comma:
                    case TokenKind.Question:
                    case TokenKind.Bracket:
                        break;
                    default:
                        return false;
                }
                j++;
            }
            return false;
        }

        private static int MatchParen(List<Token> tokens, int open)
        {
            var depth = 0;
            for (var j = open; j < tokens.Count; j++)
            {
                if (tokens[j].Kind == TokenKind.Open) depth++;
                else if (tokens[j].Kind == TokenKind.Close && --depth == 0) return j;
            }
            return -1;
        }

        private enum TokenKind { Ident, Dot, Lt, Gt, Open, Close, Comma, Question, Bracket, Other }

        private readonly struct Token
        {
            public readonly TokenKind Kind;
            public readonly string Text;
            public Token(TokenKind kind, string text) { Kind = kind; Text = text; }
        }

        private static List<Token> Tokenize(string text)
        {
            var tokens = new List<Token>();
            var i = 0;
            while (i < text.Length)
            {
                var c = text[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (char.IsLetter(c) || c == '_' || c == '@')
                {
                    var start = i;
                    i++;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
                    var ident = text.Substring(start, i - start);
                    if (ident.StartsWith("@", StringComparison.Ordinal)) ident = ident.Substring(1);
                    if (ident.Length > 0) tokens.Add(new Token(TokenKind.Ident, ident));
                    continue;
                }
                if (char.IsDigit(c))
                {
                    // Numeric literal (including 1.5f / 0x1F / 1e3): skip whole thing so the
                    // '.' inside a float is not read as member access.
                    i++;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '.' || text[i] == '_')) i++;
                    tokens.Add(new Token(TokenKind.Other, "#"));
                    continue;
                }
                switch (c)
                {
                    case '.':
                        tokens.Add(new Token(TokenKind.Dot, "."));
                        break;
                    case '?':
                        if (i + 1 < text.Length && text[i + 1] == '.')
                        {
                            tokens.Add(new Token(TokenKind.Dot, "?."));
                            i++;
                        }
                        else tokens.Add(new Token(TokenKind.Question, "?"));
                        break;
                    case '<': tokens.Add(new Token(TokenKind.Lt, "<")); break;
                    case '>': tokens.Add(new Token(TokenKind.Gt, ">")); break;
                    case '(': tokens.Add(new Token(TokenKind.Open, "(")); break;
                    case ')': tokens.Add(new Token(TokenKind.Close, ")")); break;
                    case ',': tokens.Add(new Token(TokenKind.Comma, ",")); break;
                    case '[': case ']': tokens.Add(new Token(TokenKind.Bracket, c.ToString())); break;
                    default: tokens.Add(new Token(TokenKind.Other, c.ToString())); break;
                }
                i++;
            }
            return tokens;
        }

        /// <summary>
        /// Removes // and /* */ comments and replaces string/char literals
        /// (regular, verbatim, interpolated) with an empty literal so no user
        /// text survives into the fingerprints.
        /// </summary>
        internal static string StripLiteralsAndComments(string source) => StripLiteralsAndComments(source, false);

        /// <summary>
        /// Same pass with optional literal preservation: when
        /// <paramref name="keepLiterals"/> is true, string/char literals are
        /// copied verbatim and only comments are removed (RunCommandHints
        /// matches a few patterns such as "ProjectSettings/TagManager.asset"
        /// inside literals).
        /// </summary>
        internal static string StripLiteralsAndComments(string source, bool keepLiterals)
        {
            if (string.IsNullOrEmpty(source)) return "";
            var sb = new StringBuilder(source.Length);
            var i = 0;
            var n = source.Length;
            while (i < n)
            {
                var c = source[i];
                var next = i + 1 < n ? source[i + 1] : '\0';

                if (c == '/' && next == '/')
                {
                    while (i < n && source[i] != '\n') i++;
                    continue;
                }
                if (c == '/' && next == '*')
                {
                    i += 2;
                    while (i < n && !(source[i] == '*' && i + 1 < n && source[i + 1] == '/')) i++;
                    i = Math.Min(n, i + 2);
                    sb.Append(' ');
                    continue;
                }
                if (c == '\'')
                {
                    // char literal: 'x', '\n', '\''
                    var charStart = i;
                    i++;
                    while (i < n && source[i] != '\'')
                    {
                        if (source[i] == '\\') i++;
                        i++;
                    }
                    i++;
                    if (keepLiterals) sb.Append(source, charStart, Math.Min(i, n) - charStart);
                    else sb.Append("''");
                    continue;
                }

                // String prefixes: "", @"", $"", $@"", @$""
                var verbatim = false;
                var p = i;
                while (p < n && (source[p] == '@' || source[p] == '$'))
                {
                    if (source[p] == '@') verbatim = true;
                    p++;
                }
                if (p < n && source[p] == '"' && (p == i || IsPrefixStart(source, i)))
                {
                    var literalStart = i;
                    i = p + 1;
                    if (verbatim)
                    {
                        while (i < n)
                        {
                            if (source[i] == '"')
                            {
                                if (i + 1 < n && source[i + 1] == '"') { i += 2; continue; }
                                break;
                            }
                            i++;
                        }
                    }
                    else
                    {
                        while (i < n && source[i] != '"')
                        {
                            if (source[i] == '\\') i++;
                            i++;
                        }
                    }
                    i++;
                    if (keepLiterals) sb.Append(source, literalStart, Math.Min(i, n) - literalStart);
                    else sb.Append("\"\"");
                    continue;
                }

                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        private static bool IsPrefixStart(string source, int i)
        {
            // `@` / `$` only start a string when not glued to an identifier (@name).
            if (i == 0) return true;
            var prev = source[i - 1];
            return !(char.IsLetterOrDigit(prev) || prev == '_');
        }
    }
}

#endif
