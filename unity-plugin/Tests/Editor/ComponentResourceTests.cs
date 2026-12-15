#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class ComponentResourceProbe : MonoBehaviour
    {
        public int lives = 7;
        public string note = "unpublished text";
        public byte mask = 123;
        public byte[] payload = { 196, 197 };
        public int api_key = 123456;
        public bool hasPassword = true;
        public Vector3 velocity = Vector3.up;
        public Object other;
        public int a, b, c, d, e, f, g, h, i, j, k, l, m, n, o, p, q;
        public static int GetterCalls;
        public int Computed => ++GetterCalls;
    }

    public class ComponentResourceTests
    {
        const string Prefix = "unity://scene/component/";

        [Test]
        public void AcceptsOnlyCanonicalComponentAndPageIds()
        {
            foreach (var suffix in new[] { "1", "-345/0", "18446744073709551615/31" })
                Assert.IsTrue(ComponentResources.Matches(Prefix + suffix), suffix);
            foreach (var suffix in new[] { "", "0", "01", "-0", "+1", "1/", "1/01", "1/32", "1/0/1", "1/-1",
                "1?x=1", "1\n", "1/%31", "18446744073709551616", "1/1#fragment" })
            {
                Assert.IsFalse(ComponentResources.Matches(Prefix + suffix), suffix);
                Assert.Throws<ArgumentException>(() => ComponentResources.Describe(Prefix + suffix));
            }
        }

        [Test]
        public void FollowsResourcePagesWithoutExposingStringsBytesReferencesOrInvokingGetters()
        {
            var go = new GameObject("unpublished object name");
            var previous = ToolDenylist.TestOverride;
            ToolDenylist.TestOverride = new HashSet<string>();
            try
            {
                go.SetActive(false);
                var probe = go.AddComponent<ComponentResourceProbe>();
                probe.other = go;
                ComponentResourceProbe.GetterCalls = 0;
                string uri = Prefix + ToolRegistry.GetObjectId(probe);
                var fields = new Dictionary<string, Map>();
                int pages = 0;
                while (uri != null)
                {
                    var response = EditorResources.Read(uri);
                    string json = (string)response["text"];
                    StringAssert.DoesNotContain("unpublished", json);
                    var page = (Map)MiniJSON.Deserialize(json);
                    Assert.AreEqual(ToolRegistry.GetObjectId(probe), page["instanceId"]);
                    Assert.AreEqual(ToolRegistry.GetObjectId(go), page["gameObjectId"]);
                    Assert.AreEqual(pages++, page["page"]);
                    var entries = (List<object>)page["fields"];
                    Assert.LessOrEqual(entries.Count, 16);
                    foreach (Map field in entries) fields.Add((string)field["path"], field);
                    uri = page["next"] as string;
                    Assert.LessOrEqual(pages, 32);
                }
                Assert.Greater(pages, 1);
                Assert.AreEqual(0, ComponentResourceProbe.GetterCalls);
                Assert.AreEqual(7, fields["lives"]["value"]);
                Assert.AreEqual(1, ((Map)fields["velocity"]["value"])["y"]);
                foreach (string key in new[] { "mask", "note", "payload", "other" })
                    Assert.IsFalse(fields[key].ContainsKey("value"), key);
                foreach (string key in new[] { "Computed", "hasPassword", "api_key", "m_Script" })
                    Assert.IsFalse(fields.ContainsKey(key), key);
                Assert.Throws<ArgumentException>(() => ComponentResources.Describe(Prefix + ToolRegistry.GetObjectId(probe) + "/31"));
            }
            finally
            {
                ToolDenylist.TestOverride = previous;
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void RefusesGameObjectsTransientAssetsAndDeadComponentIds()
        {
            var go = new GameObject();
            var mesh = new Mesh();
            try
            {
                foreach (Object value in new Object[] { go, mesh })
                    Assert.Throws<ArgumentException>(() => ComponentResources.Describe(Prefix + ToolRegistry.GetObjectId(value)));
                var collider = go.AddComponent<BoxCollider>();
                string uri = Prefix + ToolRegistry.GetObjectId(collider);
                var fields = (List<object>)ComponentResources.Describe(uri)["fields"];
                Assert.IsTrue(fields.Cast<Map>().Any(f => (string)f["path"] == "m_Size"));
                Object.DestroyImmediate(collider);
                Assert.Throws<ArgumentException>(() => ComponentResources.Describe(uri));
            }
            finally
            {
                Object.DestroyImmediate(mesh);
                Object.DestroyImmediate(go);
            }
        }
    }
}
#endif
