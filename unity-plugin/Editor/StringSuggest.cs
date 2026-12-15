// StringSuggest — "did you mean" for tool/action/parameter names.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;

namespace UnityMCP
{
    internal static class StringSuggest
    {
        /// <summary>Case-insensitive Levenshtein distance.</summary>
        public static int Distance(string a, string b)
        {
            a = (a ?? "").ToLowerInvariant();
            b = (b ?? "").ToLowerInvariant();
            if (a.Length == 0) return b.Length;
            if (b.Length == 0) return a.Length;
            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (var j = 0; j <= b.Length; j++) prev[j] = j;
            for (var i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (var j = 1; j <= b.Length; j++)
                {
                    var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                }
                var tmp = prev; prev = cur; cur = tmp;
            }
            return prev[b.Length];
        }

        /// <summary>
        /// The closest candidate to <paramref name="given"/>, or null when nothing
        /// is close enough. An exact case-insensitive match wins; then a candidate
        /// that contains (or is contained in) the given text; otherwise the
        /// smallest edit distance within <paramref name="maxDistance"/> (scaled
        /// up for long names).
        /// </summary>
        public static string Closest(string given, IEnumerable<string> candidates, int maxDistance = 3)
        {
            if (string.IsNullOrEmpty(given) || candidates == null) return null;
            var g = given.ToLowerInvariant();
            string best = null;
            var bestDistance = int.MaxValue;
            string substringHit = null;
            foreach (var candidate in candidates)
            {
                if (string.IsNullOrEmpty(candidate)) continue;
                var c = candidate.ToLowerInvariant();
                if (c == g) return candidate;
                if (substringHit == null && g.Length >= 3 && (c.Contains(g) || g.Contains(c)))
                    substringHit = candidate;
                var d = Distance(g, c);
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = candidate;
                }
            }
            if (substringHit != null && (best == null || bestDistance > 1)) return substringHit;
            var allowed = Math.Max(maxDistance, given.Length / 3);
            return bestDistance <= allowed ? best : null;
        }
    }
}

#endif
