// AssetStoreCatalogTests — search_store's pure parts: the request the store
// website would send (filters, sort), parsing its index results, the encoded
// minimum Unity version, compatibility and the "how to get it" labels.

#if UNITY_EDITOR

using System.Collections.Generic;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class AssetStoreCatalogTests
    {
        // Shaped like a live response: array-valued raw fields, child categories with a leading space.
        private const string Sample = @"{""totalCount"":123,""results"":[
            {""title"":""Free Fire VFX - URP"",""clickUri"":""https://assetstore.unity.com/packages/package/266226"",
             ""raw"":{""ec_name"":""Free Fire VFX - URP"",""ec_price"":0,""ec_price_filter"":0,""ec_product_id"":[""266226""],
                      ""ec_category"":[""vfx"","" vfx > particles"","" vfx > particles > fire-explosions""],
                      ""ec_rating"":4.77,""ec_rating_count"":35,""min_unity_version"":202103,""publisher_name"":""Vefects"",
                      ""ec_thumbnails"":""https://example.invalid/key.jpg""}},
            {""title"":""Epic Toon FX"",""clickUri"":""https://assetstore.unity.com/packages/package/57772"",
             ""raw"":{""ec_name"":""Epic Toon FX"",""ec_price"":40,""ec_sale"":""1"",""ec_product_id"":[""57772""],""ec_category"":[""vfx"","" vfx > particles""],
                      ""ec_rating"":4.92,""ec_rating_count"":245,""min_unity_version"":503,""publisher_name"":""Archanor VFX""}},
            {""title"":""broken"",""raw"":{""ec_name"":""no id""}}
        ]}";

        [Test]
        public void Parse_ReadsTheIndexFields()
        {
            var page = AssetStoreCatalog.Parse(Sample);
            Assert.AreEqual(123, page.Total);
            Assert.AreEqual(2, page.Hits.Count, "a result without a product id is skipped");
            var fire = page.Hits[0];
            Assert.AreEqual(266226, fire.ProductId);
            Assert.AreEqual("Free Fire VFX - URP", fire.Name);
            Assert.AreEqual("Vefects", fire.Publisher);
            Assert.AreEqual(0, fire.PriceUsd);
            Assert.AreEqual("vfx > particles > fire-explosions", fire.Category, "the most specific category, trimmed");
            Assert.AreEqual("2021.3", fire.MinUnityVersion);
            Assert.AreEqual("https://assetstore.unity.com/packages/package/266226", fire.Url);
            var toon = page.Hits[1];
            Assert.AreEqual(40, toon.PriceUsd);
            Assert.IsTrue(toon.OnSale);
            Assert.AreEqual("5.3", toon.MinUnityVersion);
            Assert.AreEqual(0, AssetStoreCatalog.Parse("not json").Hits.Count);
        }

        [Test]
        public void BuildQuery_TranslatesFiltersAndSort()
        {
            var free = AssetStoreCatalog.BuildQuery("fire particles", true, 10, "VFX/Particles", "rating", 500, 20);
            Assert.AreEqual("fire particles", free["q"]);
            Assert.AreEqual("@ec_price_filter==0 @ec_category=\"vfx > particles\"", free["aq"], "freeOnly wins over maxPriceUsd");
            Assert.AreEqual("@ec_rating descending", free["sortCriteria"]);
            Assert.AreEqual(100L, free["numberOfResults"], "the page size is capped");
            Assert.AreEqual(20L, free["firstResult"]);
            Assert.AreEqual("Assetstore_Search", free["searchHub"]);

            var cheap = AssetStoreCatalog.BuildQuery("rain", false, 4.99, null, null, 5, 0);
            Assert.AreEqual("@ec_price_filter<=4.99", cheap["aq"]);
            Assert.AreEqual("relevancy", cheap["sortCriteria"]);

            Assert.IsFalse(AssetStoreCatalog.BuildQuery("x", false, null, null, null, 5, 0).ContainsKey("aq"));
            Assert.AreEqual("@ec_product_id==4010", AssetStoreCatalog.BuildQuery("", false, null, null, null, 1, 0, 4010)["aq"]);
            Assert.AreEqual("@ec_price ascending", AssetStoreCatalog.SortCriteria("price"));
        }

        [Test]
        public void Versions_DecodeAndCompare()
        {
            Assert.AreEqual("6000.0", AssetStoreCatalog.FormatUnityVersion(600000));
            Assert.AreEqual("2022.3", AssetStoreCatalog.FormatUnityVersion(202203));
            Assert.IsNull(AssetStoreCatalog.FormatUnityVersion(0));
            Assert.AreEqual(true, AssetStoreCatalog.IsCompatible("6000.6.4f1", "2021.3"));
            Assert.AreEqual(true, AssetStoreCatalog.IsCompatible("6000.6.4f1", "6000.6"));
            Assert.AreEqual(false, AssetStoreCatalog.IsCompatible("2022.3.62f2", "6000.0"));
            Assert.IsNull(AssetStoreCatalog.IsCompatible("6000.6.4f1", null));
            Assert.AreEqual("vfx > particles", AssetStoreCatalog.NormalizeCategory(" VFX / Particles "));
            Assert.IsNull(AssetStoreCatalog.NormalizeCategory("  "));
        }

        [Test]
        public void StoreHit_SaysHowToGetIt()
        {
            var page = AssetStoreCatalog.Parse(Sample);
            var notSignedIn = AssetStoreTools.StoreHitDict(page.Hits[0], null, null, "6000.6.4f1");
            Assert.IsNull(notSignedIn["owned"], "ownership is unknown without a sign-in");
            Assert.AreEqual(true, notSignedIn["free"]);
            Assert.AreEqual(true, notSignedIn["compatible"]);
            StringAssert.Contains("Add to My Assets", (string)notSignedIn["getIt"]);

            var owned = AssetStoreTools.StoreHitDict(page.Hits[1], new HashSet<long> { 57772 }, null, "6000.6.4f1");
            Assert.AreEqual(true, owned["owned"]);
            StringAssert.StartsWith("owned", (string)owned["getIt"]);

            var paid = AssetStoreTools.StoreHitDict(page.Hits[1], new HashSet<long>(), null, "6000.6.4f1");
            Assert.AreEqual(false, paid["owned"]);
            StringAssert.Contains("only the user can buy", (string)paid["getIt"]);
        }
    }
}

#endif
