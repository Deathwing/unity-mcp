#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    // Same lifetime as the Editor domain. Resource reads must never start
    // discovery, block the main thread waiting for it or alter a run.
    internal static class TestInventoryResources
    {
        const string Prefix = "unity://tests/";
        const int PageSize = 50;
        const int MaxTests = 10000;
        const int MaxRowBytes = 4096;
        const int MaxBytes = 8 * 1024 * 1024;

        static readonly Cache Current = new Cache();

        internal static bool Matches(string uri) => Parse(uri, out _, out _);
        internal static Map Describe(string uri) => Current.Describe(uri);
        internal static string Version(string uri) => Current.Version(uri);
        internal static void Publish(string mode, List<object> tests) => Current.Publish(mode, tests);

        static bool Parse(string uri, out string mode, out int page)
        {
            mode = null;
            page = 0;
            if (uri == null || uri.Length > 40 || !uri.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            int slash = uri.IndexOf('/', Prefix.Length);
            mode = slash < 0 ? uri.Substring(Prefix.Length) : uri.Substring(Prefix.Length, slash - Prefix.Length);
            if (mode != "editmode" && mode != "playmode") return false;
            if (slash < 0) return true;
            string suffix = uri.Substring(slash + 1);
            return int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out page) &&
                page < MaxTests / PageSize && suffix == page.ToString(CultureInfo.InvariantCulture);
        }

        // Capture detached rows. A truncated fullName or category could select
        // a different test, so omit the whole row when it exceeds its budget.
        static string Capture(object raw)
        {
            if (!(raw is Map row) || row.Count != 6 ||
                !row.TryGetValue("isExplicit", out var flag) || !(flag is bool) ||
                !row.TryGetValue("categories", out var value) || !(value is List<object> categories) ||
                categories.Count > 64) return null;
            int remaining = MaxRowBytes;
            foreach (string field in new[] { "fullName", "name", "class", "assembly" })
            {
                if (!row.TryGetValue(field, out var item)) return null;
                if (item == null && field != "fullName") continue;
                if (!(item is string text) || (remaining -= text.Length) < 0) return null;
            }
            foreach (var category in categories)
                if (!(category is string name) || (remaining -= name.Length) < 0) return null;
            var json = MiniJSON.Serialize(row);
            return Encoding.UTF8.GetByteCount(json) <= MaxRowBytes ? json : null;
        }

        internal sealed class Cache
        {
            sealed class Snapshot
            {
                public readonly string PublishedAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                public readonly string Id = Guid.NewGuid().ToString("N");
                public readonly List<string> Rows = new List<string>();
                public int Total;
            }

            readonly Dictionary<string, Snapshot> snapshots = new Dictionary<string, Snapshot>();

            internal void Publish(string mode, List<object> tests)
            {
                if (mode != "editmode" && mode != "playmode") throw new ArgumentException("Expected editmode or playmode.");
                var next = new Snapshot { Total = tests.Count };
                int remaining = MaxBytes;
                for (int i = 0; i < Math.Min(tests.Count, MaxTests); i++)
                {
                    var json = Capture(tests[i]);
                    if (json == null) continue;
                    remaining -= Encoding.UTF8.GetByteCount(json);
                    if (remaining < 0) break;
                    next.Rows.Add(json);
                }
                snapshots[mode] = next;
            }

            internal string Version(string uri)
            {
                if (!Parse(uri, out var mode, out _)) return null;
                return snapshots.TryGetValue(mode, out var state) ? state.Id : "unpublished";
            }

            internal Map Describe(string uri)
            {
                if (!Parse(uri, out var mode, out var page)) throw new ArgumentException("Invalid test inventory URI.");
                bool available = snapshots.TryGetValue(mode, out var state);
                int start = page * PageSize, cached = state?.Rows.Count ?? 0, total = state?.Total ?? 0;
                var tests = new List<object>();
                for (int i = start; i < Math.Min(start + PageSize, cached); i++)
                    tests.Add(MiniJSON.Deserialize(state.Rows[i]));
                return new Map {
                    ["mode"] = mode, ["available"] = available, ["publishedAt"] = state?.PublishedAt,
                    ["snapshotId"] = state?.Id, ["total"] = total, ["cached"] = cached, ["omitted"] = total - cached,
                    ["truncated"] = total > cached, ["page"] = page, ["pageSize"] = PageSize, ["tests"] = tests,
                    ["next"] = start + PageSize < cached ? Prefix + mode + "/" + (page + 1).ToString(CultureInfo.InvariantCulture) : null,
                    ["refresh"] = new Map {
                        ["tool"] = "unity_run_tests",
                        ["arguments"] = new Map { ["action"] = "list", ["mode"] = mode == "editmode" ? "edit" : "play" }
                    }
                };
            }
        }
    }
}
#endif
