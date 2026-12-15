#if UNITY_EDITOR
using System.Collections.Generic;
using NUnit.Framework;
#if UNITY_MCP_HAS_SRP_CORE
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class RenderResourceTests
    {
        const string Stats = "unity://rendering/stats";
        const string Features = "unity://pipeline/renderer-features";
        const string Volumes = "unity://scene/volumes";

        HashSet<string> previous;
        [SetUp]
        public void SetUp()
        {
            previous = ToolDenylist.TestOverride;
            ToolDenylist.TestOverride = new HashSet<string>();
        }

        [TearDown]
        public void TearDown() => ToolDenylist.TestOverride = previous;

        [TestCase(Stats, "manage_profiler")]
        [TestCase(Stats, "manage_rendering")]
        [TestCase(Features, "manage_rendering")]
        [TestCase(Volumes, "manage_rendering")]
        public void DisabledToolsRefuseResourceBeforeReading(string uri, string tool)
        {
            ToolDenylist.TestOverride.Add(tool);
            var result = RenderResources.Describe(uri);
            Assert.AreEqual("TOOL_DISABLED", result["code"]);
            Assert.AreEqual(tool, result["tool"]);
        }

        [Test]
        public void OnlyExactRoutesAreAccepted()
        {
            Assert.AreEqual(false, RenderResources.Describe(Stats + "?capture=true")["supported"]);
        }

        [Test]
        public void StatsExposeCounterAvailabilityWithoutStartingCapture()
        {
            var result = RenderResources.Describe(Stats);
            if ((bool)result["supported"])
            {
                Assert.AreEqual("UnityStats", result["source"]);
                Assert.IsTrue(result.ContainsKey("drawCalls"));
                Assert.AreEqual(result["batches"] == null, ((List<object>)result["unavailable"]).Contains("batches"));
            }
            else StringAssert.Contains("graphics device", (string)result["reason"]);
        }

        [Test]
        public void RendererSlotsAndFeaturesHaveSeparateBounds()
        {
            var result = RenderResources.Describe(Features);
            if (!(bool)result["supported"])
            {
                Assert.IsNotEmpty((string)result["reason"]);
                return;
            }
            var rows = (List<object>)result["renderers"];
            Assert.LessOrEqual(rows.Count, 16);
            int count = 0;
            foreach (Map row in rows)
                if (row.TryGetValue("features", out var items)) count += ((List<object>)items).Count;
            Assert.LessOrEqual(count, 64);
        }

        [Test]
        public void VolumeInspectionNeverCreatesAPrivateProfile()
        {
#if UNITY_MCP_HAS_SRP_CORE
            var go = new GameObject("RenderResourceVolume");
            var profile = ScriptableObject.CreateInstance<VolumeProfile>();
            try
            {
                go.SetActive(false);
                var volume = go.AddComponent<Volume>();
                volume.sharedProfile = profile;
                Assert.IsFalse(volume.HasInstantiatedProfile());
                var result = RenderResources.Describe(Volumes);
                Assert.AreEqual(true, result["supported"]);
                Assert.IsFalse(volume.HasInstantiatedProfile());
                var rows = (List<object>)result["volumes"];
                Assert.LessOrEqual(rows.Count, 48);
                if (!(bool)result["truncated"])
                {
                    var row = rows.Cast<Map>().Single(v => (string)v["instanceId"] == ToolRegistry.GetObjectId(volume));
                    Assert.AreEqual(false, row["enabled"]);
                    Assert.AreEqual(false, row["hasInstantiatedProfile"]);
                }
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(profile);
            }
#else
            var result = RenderResources.Describe(Volumes);
            Assert.AreEqual(false, result["supported"]);
            StringAssert.Contains("SRP Core", (string)result["reason"]);
#endif
        }
    }
}
#endif
