// BuildReportQuery — filters and pages the uncapped build report that
// manage_build keeps on disk (BuildReportSerializer.FullReport), so an
// inclusion audit can ask "is this asset in the build?" instead of inferring
// absence from the capped packedAssets list. Pure: works on the parsed JSON
// (MiniJSON numbers may be int, long or double) and touches no Unity API, so
// the main-thread-free build_report action can call it.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace UnityMCP
{
    internal sealed class BuildReportFilter
    {
        /// <summary>Substring of bundlePath (case-insensitive), or a glob when it contains * or ?.</summary>
        public string Bundle;
        /// <summary>Substring of the source asset path (case-insensitive), or a glob when it contains * or ?.</summary>
        public string AssetPath;
        /// <summary>Exact object type name, case-insensitive (Texture2D, Mesh, AnimationClip, …).</summary>
        public string AssetType;
        /// <summary>"entry" (one row per packed object, default) or "asset" (one row per source asset).</summary>
        public string GroupBy = "entry";
        public int Offset;
        public int Limit = BuildReportQuery.DefaultLimit;
    }

    internal static class BuildReportQuery
    {
        public const int DefaultLimit = 100;
        public const int MaxLimit = 1000;

        public static Dictionary<string, object> Run(Dictionary<string, object> report, BuildReportFilter filter)
        {
            filter = filter ?? new BuildReportFilter();
            var bundleMatch = Matcher(filter.Bundle);
            var assetMatch = Matcher(filter.AssetPath);
            var byAsset = string.Equals(filter.GroupBy, "asset", StringComparison.OrdinalIgnoreCase);

            var entries = new List<Dictionary<string, object>>();
            long entryTotal = 0;
            var bundles = List(report, "packedAssets").OfType<Dictionary<string, object>>().ToList();
            foreach (var bundle in bundles)
            {
                var bundlePath = Str(bundle, "bundlePath");
                var contents = List(bundle, "contents").OfType<Dictionary<string, object>>().ToList();
                entryTotal += contents.Count;
                if (bundleMatch != null && !bundleMatch(bundlePath)) continue;
                foreach (var c in contents)
                {
                    var assetPath = Str(c, "assetPath");
                    // Built-in / generated objects have no source asset: an assetPath filter never matches them.
                    if (assetMatch != null && (assetPath.Length == 0 || !assetMatch(assetPath))) continue;
                    if (!string.IsNullOrEmpty(filter.AssetType) && !string.Equals(Str(c, "type"), filter.AssetType.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                    var row = new Dictionary<string, object> { { "bundlePath", bundlePath }, { "assetPath", assetPath } };
                    if (c.TryGetValue("type", out var t) && t != null) row["type"] = t;
                    if (c.TryGetValue("guid", out var g) && g != null) row["guid"] = g;
                    row["sizeBytes"] = BuildReportSerializer.Num(c, "sizeBytes", 0L);
                    entries.Add(row);
                }
            }

            var rows = byAsset ? GroupByAsset(entries) : entries;
            rows = rows
                .OrderByDescending(r => BuildReportSerializer.Num(r, "sizeBytes", 0L))
                .ThenBy(r => Str(r, "assetPath"), StringComparer.Ordinal)
                .ThenBy(r => Str(r, "bundlePath"), StringComparer.Ordinal)
                .ToList();

            var offset = Math.Max(0, filter.Offset);
            var limit = filter.Limit <= 0 ? DefaultLimit : Math.Min(filter.Limit, MaxLimit);
            var page = rows.Skip(offset).Take(limit).Cast<object>().ToList();

            var d = new Dictionary<string, object>
            {
                { "groupBy", byAsset ? "asset" : "entry" },
                { "total", rows.Count },
                { "returned", page.Count },
                { "offset", offset },
                { "matchedBytes", entries.Sum(e => BuildReportSerializer.Num(e, "sizeBytes", 0L)) },
                { "bundleCount", bundles.Count },
                { "entryCount", entryTotal },
                { "rows", page }
            };
            if (offset + page.Count < rows.Count) d["nextOffset"] = offset + page.Count;
            return d;
        }

        /// <summary>One row per source asset path; entries without one share a single row flagged noSourceAsset.</summary>
        private static List<Dictionary<string, object>> GroupByAsset(List<Dictionary<string, object>> entries)
        {
            return entries
                .GroupBy(e => Str(e, "assetPath"), StringComparer.Ordinal)
                .Select(g =>
                {
                    var row = new Dictionary<string, object>
                    {
                        { "assetPath", g.Key },
                        { "entryCount", g.Count() },
                        { "sizeBytes", g.Sum(e => BuildReportSerializer.Num(e, "sizeBytes", 0L)) },
                        { "types", g.Select(e => Str(e, "type")).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).Cast<object>().ToList() },
                        { "bundles", g.Select(e => Str(e, "bundlePath")).Distinct(StringComparer.Ordinal).OrderBy(b => b, StringComparer.Ordinal).Cast<object>().ToList() }
                    };
                    var guid = g.Select(e => Str(e, "guid")).FirstOrDefault(x => x.Length > 0);
                    if (guid != null) row["guid"] = guid;
                    if (g.Key.Length == 0) row["noSourceAsset"] = true;
                    return row;
                })
                .ToList();
        }

        /// <summary>
        /// Null (match all) for an empty pattern; otherwise a case-insensitive
        /// substring, or — when the pattern has * or ? — a whole-path glob where
        /// * is any run of characters (folders included) and ? one character.
        /// </summary>
        internal static Func<string, bool> Matcher(string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern)) return null;
            var p = pattern.Trim().Replace('\\', '/');
            if (p.IndexOf('*') < 0 && p.IndexOf('?') < 0)
                return s => s != null && s.Replace('\\', '/').IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0;
            var rx = new StringBuilder("^");
            foreach (var ch in p)
            {
                if (ch == '*') rx.Append(".*");
                else if (ch == '?') rx.Append('.');
                else rx.Append(Regex.Escape(ch.ToString()));
            }
            rx.Append('$');
            var regex = new Regex(rx.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return s => s != null && regex.IsMatch(s.Replace('\\', '/'));
        }

        private static string Str(Dictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out var v) && v != null ? v.ToString() : "";

        private static List<object> List(Dictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out var v) && v is List<object> list ? list : new List<object>();
    }
}

#endif
