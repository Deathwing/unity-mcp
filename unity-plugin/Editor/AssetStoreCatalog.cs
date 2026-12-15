// AssetStoreCatalog — searches the public Asset Store catalog (every product,
// not only the user's purchases), the way assetstore.unity.com's own search
// does: the site hands out an anonymous search token
// (/api/coveo/search-token?anonymous=true) and queries its Coveo index with it.
// The editor itself has no supported catalog search (Package Manager lists
// only purchases), so this is the one place the tool talks to the website's
// backend. No account, cookie or credential is involved; if Unity changes the
// site, search_store answers with the HTTP error and everything else keeps
// working.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UnityMCP
{
    internal sealed class StoreSearchHit
    {
        public long ProductId;
        public string Name;
        public string Publisher;
        public double PriceUsd;
        public bool OnSale;
        /// <summary>Most specific category, e.g. "vfx > particles > fire-explosions".</summary>
        public string Category;
        public double Rating;
        public long RatingCount;
        /// <summary>"2021.3", "6000.0", … (null when unknown).</summary>
        public string MinUnityVersion;
        public string Url;
        public string Image;
    }

    internal sealed class StoreSearchPage
    {
        public long Total;
        public List<StoreSearchHit> Hits = new List<StoreSearchHit>();
    }

    internal static class AssetStoreCatalog
    {
        internal const string TokenUrl = "https://assetstore.unity.com/api/coveo/search-token?searchHub=Assetstore_Search&anonymous=true&v=2";
        internal const string SearchUrl = "https://unitytechnologiesproductionmkahteav.org.coveo.com/rest/search/v2?organizationId=unitytechnologiesproductionmkahteav";
        internal static readonly string[] Sorts = { "relevance", "rating", "price", "newest" };

        private static readonly string[] Fields =
        {
            "ec_name", "ec_price", "ec_price_filter", "ec_sale", "ec_product_id", "publisher_name",
            "ec_category", "ec_rating", "ec_rating_count", "min_unity_version", "ec_thumbnails"
        };

        // One client for the editor session; the token is reused until it nears expiry.
        private static readonly HttpClient s_Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(20);
        private static string s_Token;
        private static DateTime s_TokenAt;

        /// <summary>Pure: the search request body the website would send for these filters.</summary>
        internal static Dictionary<string, object> BuildQuery(string query, bool freeOnly, double? maxPriceUsd, string category, string sort, int limit, int offset, long? productId = null)
        {
            var filters = new List<string>();
            if (productId.HasValue) filters.Add("@ec_product_id==" + productId.Value.ToString(CultureInfo.InvariantCulture));
            if (freeOnly) filters.Add("@ec_price_filter==0");
            else if (maxPriceUsd.HasValue) filters.Add("@ec_price_filter<=" + maxPriceUsd.Value.ToString("0.##", CultureInfo.InvariantCulture));
            var cat = NormalizeCategory(category);
            if (cat != null) filters.Add("@ec_category=\"" + cat.Replace("\"", "") + "\"");

            var body = new Dictionary<string, object>
            {
                { "q", query ?? "" },
                { "searchHub", "Assetstore_Search" },
                { "locale", "en-US" },
                { "tab", "default" },
                { "context", new Dictionary<string, object> { { "website", "assetstore" }, { "language", "en-US" }, { "userGroups", new List<object> { "assetStoreUsers" } } } },
                { "numberOfResults", (long)Math.Max(1, Math.Min(100, limit)) },
                { "firstResult", (long)Math.Max(0, offset) },
                { "fieldsToInclude", Fields.Cast<object>().ToList() },
                { "sortCriteria", SortCriteria(sort) }
            };
            if (filters.Count > 0) body["aq"] = string.Join(" ", filters);
            return body;
        }

        internal static string SortCriteria(string sort)
        {
            switch ((sort ?? "relevance").ToLowerInvariant())
            {
                case "rating": return "@ec_rating descending";
                case "price": return "@ec_price ascending";
                case "newest": return "date descending";
                default: return "relevancy";
            }
        }

        /// <summary>"vfx/particles", "VFX > Particles" → "vfx > particles"; null for empty.</summary>
        internal static string NormalizeCategory(string category)
        {
            if (string.IsNullOrWhiteSpace(category)) return null;
            var parts = category.Split(new[] { '/', '>' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim().ToLowerInvariant()).Where(p => p.Length > 0);
            var joined = string.Join(" > ", parts);
            return joined.Length == 0 ? null : joined;
        }

        /// <summary>The index stores the minimum version as major*100+minor (202103, 600000, 503).</summary>
        internal static string FormatUnityVersion(long encoded)
        {
            if (encoded <= 0) return null;
            return (encoded / 100).ToString(CultureInfo.InvariantCulture) + "." + (encoded % 100).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Whether an editor version ("6000.6.4f1") is at least a "major.minor" minimum; null when either is unreadable.</summary>
        internal static bool? IsCompatible(string editorVersion, string minimum)
        {
            if (string.IsNullOrEmpty(minimum)) return null;
            if (!TryMajorMinor(editorVersion, out var em, out var en) || !TryMajorMinor(minimum, out var mm, out var mn)) return null;
            return em > mm || (em == mm && en >= mn);
        }

        private static bool TryMajorMinor(string version, out int major, out int minor)
        {
            major = minor = 0;
            var parts = (version ?? "").Split('.');
            if (parts.Length < 2 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out major)) return false;
            var digits = new string(parts[1].TakeWhile(char.IsDigit).ToArray());
            return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out minor);
        }

        /// <summary>Pure: the search response → hits.</summary>
        internal static StoreSearchPage Parse(string json)
        {
            var page = new StoreSearchPage();
            object parsed;
            try { parsed = MiniJSON.Deserialize(json); }
            catch { return page; }
            if (!(parsed is Dictionary<string, object> root)) return page;
            page.Total = ToLong(root.TryGetValue("totalCount", out var t) ? t : null);
            if (!(root.TryGetValue("results", out var r) && r is List<object> results)) return page;
            foreach (var item in results.OfType<Dictionary<string, object>>())
            {
                var raw = item.TryGetValue("raw", out var rw) ? rw as Dictionary<string, object> : null;
                if (raw == null) continue;
                var productId = ToLong(First(raw, "ec_product_id"));
                if (productId <= 0) continue;
                var categories = (raw.TryGetValue("ec_category", out var c) ? c as List<object> : null)?.Select(x => x?.ToString().Trim()).Where(x => !string.IsNullOrEmpty(x)).ToList();
                page.Hits.Add(new StoreSearchHit
                {
                    ProductId = productId,
                    Name = First(raw, "ec_name")?.ToString() ?? (item.TryGetValue("title", out var title) ? title?.ToString() : null),
                    Publisher = First(raw, "publisher_name")?.ToString(),
                    PriceUsd = ToDouble(First(raw, "ec_price")),
                    OnSale = IsTrue(First(raw, "ec_sale")),
                    Category = categories != null && categories.Count > 0 ? categories.OrderByDescending(x => x.Length).First() : null,
                    Rating = ToDouble(First(raw, "ec_rating")),
                    RatingCount = ToLong(First(raw, "ec_rating_count")),
                    MinUnityVersion = FormatUnityVersion(ToLong(First(raw, "min_unity_version"))),
                    Url = item.TryGetValue("clickUri", out var u) ? u?.ToString() : null,
                    Image = First(raw, "ec_thumbnails")?.ToString()
                });
            }
            return page;
        }

        /// <summary>Searches the catalog. Throws on network / HTTP failures (the message names the step).</summary>
        public static async Task<StoreSearchPage> SearchAsync(Dictionary<string, object> body, CancellationToken ct)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var token = await TokenAsync(forceNew: attempt > 0, ct);
                using (var request = new HttpRequestMessage(HttpMethod.Post, SearchUrl))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                    request.Content = new StringContent(MiniJSON.Serialize(body), Encoding.UTF8, "application/json");
                    using (var response = await s_Http.SendAsync(request, ct))
                    {
                        var text = await response.Content.ReadAsStringAsync();
                        // An expired token answers 401/419: fetch a fresh one once.
                        if (((int)response.StatusCode == 401 || (int)response.StatusCode == 419) && attempt == 0) continue;
                        if (!response.IsSuccessStatusCode)
                            throw new InvalidOperationException($"the Asset Store search answered HTTP {(int)response.StatusCode}: {Truncate(text, 200)}");
                        return Parse(text);
                    }
                }
            }
            throw new InvalidOperationException("the Asset Store search rejected a fresh token.");
        }

        private static async Task<string> TokenAsync(bool forceNew, CancellationToken ct)
        {
            if (!forceNew && s_Token != null && DateTime.UtcNow - s_TokenAt < TokenLifetime) return s_Token;
            using (var response = await s_Http.GetAsync(TokenUrl, ct))
            {
                var text = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException($"assetstore.unity.com did not hand out a search token (HTTP {(int)response.StatusCode}).");
                var token = (MiniJSON.Deserialize(text) as Dictionary<string, object>)?.TryGetValue("token", out var t) == true ? t as string : null;
                if (string.IsNullOrEmpty(token)) throw new InvalidOperationException("assetstore.unity.com answered without a search token; the store's search may have changed.");
                s_Token = token;
                s_TokenAt = DateTime.UtcNow;
                return token;
            }
        }

        private static object First(Dictionary<string, object> raw, string key)
        {
            if (!raw.TryGetValue(key, out var v) || v == null) return null;
            return v is List<object> list ? list.FirstOrDefault() : v;
        }

        private static long ToLong(object v)
        {
            if (v == null) return 0;
            if (v is long l) return l;
            if (v is double d) return (long)d;
            return long.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 0;
        }

        private static double ToDouble(object v)
        {
            if (v == null) return 0;
            if (v is double d) return d;
            if (v is long l) return l;
            return double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : 0;
        }

        private static bool IsTrue(object v)
        {
            if (v is bool b) return b;
            var s = v?.ToString();
            return s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static string Truncate(string s, int n) => s == null ? "" : s.Length <= n ? s : s.Substring(0, n) + "…";
    }
}

#endif
