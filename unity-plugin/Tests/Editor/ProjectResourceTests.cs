#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class ProjectResourceTests
    {
        const string Prefix = "unity://custom/";
        static int calls;
        readonly List<string> warnings = new List<string>();

        [SetUp]
        public void Reset()
        {
            calls = 0;
            warnings.Clear();
        }

        // Never publish the test handler to clients of an Editor running these tests.
        [MCPResource(Prefix + "test-hidden", Enabled = false)]
        static string Read(Dictionary<string, string> args)
        {
            calls++;
            if (!args.TryGetValue("id", out var id)) return "summary";
            if (id == "large") return new string('é', 131073);
            if (id == "error") throw new Exception("sensitive");
            if (id == "null") return null;
            return id;
        }

        static readonly MethodInfo Reader = typeof(ProjectResourceTests).GetMethod(nameof(Read), BindingFlags.Static | BindingFlags.NonPublic);
        ProjectResources Build(params string[] paths) => new ProjectResources(
            paths.Select(path => (Reader, new MCPResourceAttribute(Prefix + path))), warnings.Add);

        [Test]
        public void StaticAndTemplateListings_DoNotInvokeHandlers()
        {
            var registry = Build("items/{id}", "summary", "a");
            var resources = new List<object>();
            var templates = new List<object>();
            registry.AppendTo(resources, templates);
            CollectionAssert.AreEqual(new[] { Prefix + "a", Prefix + "summary" }, resources.Cast<Map>().Select(r => r["uri"]));
            Assert.AreEqual(Prefix + "items/{id}", ((Map)templates.Single())["uriTemplate"]);
            Assert.AreEqual(0, calls);
            Assert.AreEqual("summary", registry.Read(Prefix + "summary")["text"]);
            var result = registry.Read(Prefix + "items/Red-2");
            Assert.AreEqual(Prefix + "items/Red-2", result["uri"]);
            Assert.AreEqual("Red-2", result["text"]);
            Assert.AreEqual("text/plain", result["mimeType"]);
            Assert.AreEqual(2, calls);
        }

        [Test]
        public void Overlaps_DisableAllParticipantsRegardlessOfDiscoveryOrder()
        {
            var paths = new[] { "a/{id}", "{name}/b", "c/b", "group", "group", "ok" };
            foreach (var registry in new[] { Build(paths), Build(paths.Reverse().ToArray()) })
            {
                foreach (var path in new[] { "a/d", "a/b", "c/b", "group" })
                    Assert.Throws<ArgumentException>(() => registry.Read(Prefix + path));
                Assert.AreEqual("summary", registry.Read(Prefix + "ok")["text"]);
            }
            Assert.AreEqual(10, warnings.Count);
            Assert.AreEqual(2, calls);
        }

        [Test]
        public void InvalidOrDisabledDeclarations_AreNeverInvoked()
        {
            var registry = new ProjectResources(new[]
            {
                (Reader, Reader.GetCustomAttribute<MCPResourceAttribute>()),
                (Reader, new MCPResourceAttribute("unity://server/tools")),
                (Reader, new MCPResourceAttribute(Prefix + "{id}/{id}")),
                (Reader, new MCPResourceAttribute(Prefix + "invalid") { MimeType = "text/plain\n" }),
                (typeof(ProjectResourceTests).GetMethod(nameof(Reset)), new MCPResourceAttribute(Prefix + "wrong"))
            }, warnings.Add);
            Assert.AreEqual(4, warnings.Count);
            Assert.Throws<ArgumentException>(() => registry.Read(Prefix + "test-hidden"));
            Assert.Throws<ArgumentException>(() => registry.Read("unity://server/tools"));
            Assert.Throws<ArgumentException>(() => registry.Read(Prefix + "a/b"));
            Assert.AreEqual(0, calls);
        }

        [Test]
        public void PathAndTextLimits_FailClosed()
        {
            var registry = Build("items/{id}");
            foreach (var id in new[] { "", ".", "..", "%2F", "a/b", "a?b", "a#b", "{id}", new string('a', 65) })
                Assert.Throws<ArgumentException>(() => registry.Read(Prefix + "items/" + id));
            Assert.AreEqual(0, calls);
            foreach (var id in new[] { "large", "null", "error" })
                StringAssert.DoesNotContain("sensitive", Assert.Throws<InvalidOperationException>(() => registry.Read(Prefix + "items/" + id)).Message);
            var tooMany = Build(Enumerable.Range(0, 129).Select(i => i.ToString()).ToArray());
            Assert.Throws<ArgumentException>(() => tooMany.Read(Prefix + "0"));
            Assert.AreEqual(1, warnings.Count);
        }

        [Test]
        public void ProjectDenylist_BlocksDirectReadsAndPreservesBuiltIns()
        {
            var prior = ToolDenylist.TestOverride;
            try
            {
                ToolDenylist.TestOverride = new HashSet<string> { "project_resources" };
                var list = (Map)ResourceRegistry.ListResources();
                var templates = ((List<object>)list["resourceTemplates"]).Cast<Map>().Select(t => (string)t["uriTemplate"]).ToList();
                Assert.IsFalse(templates.Any(t => t.StartsWith(Prefix, StringComparison.Ordinal)));
                CollectionAssert.Contains(templates, "unity://scene/gameobject/{instanceId}");
                Assert.IsTrue(((List<object>)list["resources"]).Cast<Map>().Any(r => (string)r["uri"] == "unity://scene/hierarchy"));
                Assert.Throws<InvalidOperationException>(() => ResourceRegistry.ReadResource(Prefix + "test-hidden"));
            }
            finally { ToolDenylist.TestOverride = prior; }
        }

        static byte[] Binary(Dictionary<string, string> args)
        {
            calls++;
            return args["id"] == "large" ? new byte[262145] : new byte[] { 0, 1, 254, 255 };
        }

        [Test]
        public void BinaryRoutes_AreBoundedAndDoNotInvokeOnLookup()
        {
            var handler = typeof(ProjectResourceTests).GetMethod(nameof(Binary), BindingFlags.Static | BindingFlags.NonPublic);
            var routes = new ProjectResources(new[] { (handler, new MCPResourceAttribute(Prefix + "picture/{id}")) }, warnings.Add);
            Assert.IsTrue(routes.Contains(Prefix + "picture/2"));
            Assert.IsFalse(routes.Contains(Prefix + "picture/{id}"));
            Assert.AreEqual(0, calls);
            var content = routes.Read(Prefix + "picture/2");
            Assert.AreEqual("AAH+/w==", content["blob"]);
            Assert.IsFalse(content.ContainsKey("text"));
            Assert.AreEqual("application/octet-stream", content["mimeType"]);
            Assert.Throws<InvalidOperationException>(() => routes.Read(Prefix + "picture/large"));
        }

        [Test]
        public void MenuResources_PageWithoutInvocationAndRespectTheMenuDenylist()
        {
            const string uri = "unity://editor/menu-items";
            var prior = ToolDenylist.TestOverride;
            try
            {
                ToolDenylist.TestOverride = new HashSet<string>();
                var first = Payload(uri);
                var paths = ((List<object>)first["items"]).Cast<string>().ToList();
                Assert.That(paths.Count, Is.InRange(1, 128));
                CollectionAssert.AreEqual(paths.OrderBy(p => p, StringComparer.Ordinal).ToList(), paths);
                CollectionAssert.AreEqual(paths, (List<object>)Payload(uri + "/0")["items"]);
                if (first["next"] is string next)
                {
                    Assert.AreEqual(uri + "/1", next);
                    var second = (List<object>)Payload(next)["items"];
                    Assert.Less(StringComparer.Ordinal.Compare(paths.Last(), (string)second.First()), 0);
                }
                foreach (var invalid in new[] { "/", "/01", "/-1", "/1/2", "/999999", "/0?x" })
                    Assert.Throws<ArgumentException>(() => Payload(uri + invalid));
                ToolDenylist.TestOverride = new HashSet<string> { "execute_menu_item" };
                Assert.Throws<InvalidOperationException>(() => Payload(uri));
                Assert.Throws<InvalidOperationException>(() => Payload(uri + "/0"));
                var list = (Map)ResourceRegistry.ListResources();
                Assert.IsFalse(((List<object>)list["resources"]).Cast<Map>().Any(r => (string)r["uri"] == uri));
                Assert.IsFalse(((List<object>)list["resourceTemplates"]).Cast<Map>().Any(r => (string)r["uriTemplate"] == uri + "/{page}"));
            }
            finally { ToolDenylist.TestOverride = prior; }
        }

        [Test]
        public void ResourceVersions_AreBoundedAndNeverReadContentFromHandlers()
        {
            var uris = new List<object> { "unity://editor/selection", "unity://scene/hierarchy",
                "unity://editor/state", "unity://project/layers", Prefix + "test-hidden", "unity://unknown" };
            string[] ReadVersions() => (string[])ResourceVersions.Read(uris)["versions"];
            var before = ReadVersions();
            CollectionAssert.AreEqual(before, ReadVersions());
            Assert.IsTrue(before.Take(4).All(t => !string.IsNullOrEmpty(t)));
            Assert.IsTrue(before.Skip(4).All(t => t == null));
            foreach (string token in new[] { "components", "/components", " 12", "0001", "+1", "-0", "1/path" })
            {
                var invalid = "unity://scene/gameobject/" + token;
                Assert.IsFalse(EditorResources.IsObject(invalid, out _, out _, out _), token);
                Assert.Throws<ArgumentException>(() => Payload(invalid));
            }
            Assert.IsFalse(ResourceRegistry.NotifyChanged(Prefix + "test-hidden"));
            Assert.IsFalse(ResourceRegistry.NotifyChanged("unity://editor/selection"));
            Assert.AreEqual(0, calls);
            Assert.Throws<ArgumentException>(() => ResourceVersions.Read(Enumerable.Repeat<object>("unity://editor/state", 33).ToList()));
        }

        static Map Payload(string uri)
        {
            var data = (Map)ResourceRegistry.ReadResource(uri);
            Assert.AreEqual(uri, data["uri"]);
            return (Map)MiniJSON.Deserialize((string)data["text"]);
        }

        [Test]
        public void EditorResources_ResolveOnlyConcreteLiveIdsAndPreserveInspectorOrder()
        {
            var parent = new UnityEngine.GameObject("ResourceParent");
            try
            {
                var child = new UnityEngine.GameObject("Child");
                child.transform.SetParent(parent.transform);
                var camera = parent.AddComponent<UnityEngine.Camera>();
                camera.enabled = false;
                string path = "unity://scene/gameobject/" + ToolRegistry.GetObjectId(parent);
                var data = Payload(path);
                Assert.AreEqual("ResourceParent", data["name"]);
                var children = (List<object>)data["children"];
                Assert.AreEqual(ToolRegistry.GetObjectId(child), ((Map)children.Single())["instanceId"]);
                var components = (Map)Payload(path + "/components")["components"];
                var items = ((List<object>)components["items"]).Cast<Map>().ToList();
                Assert.AreEqual(ToolRegistry.GetObjectId(parent.transform), items[0]["instanceId"]);
                Assert.AreEqual(ToolRegistry.GetObjectId(camera), items[1]["instanceId"]);
                Assert.Throws<ArgumentException>(() => Payload(path + "/components?x"));
                Assert.Throws<ArgumentException>(() => Payload("unity://scene/gameobject/" + ToolRegistry.GetObjectId(camera)));
                Assert.Throws<ArgumentException>(() => Payload("unity://project/asset/../path"));
                Assert.AreEqual(32, ((List<object>)Payload("unity://project/layers")["items"]).Count);
                foreach (var uri in new[] { "editor/state", "editor/active-tool", "editor/selection", "editor/windows",
                    "editor/prefab-stage", "project/tags", "scene/cameras" })
                    Assert.IsNotNull(Payload("unity://" + uri));
                UnityEngine.Object.DestroyImmediate(parent);
                Assert.Throws<ArgumentException>(() => Payload(path));
            }
            finally { if (parent) UnityEngine.Object.DestroyImmediate(parent); }
        }
    }
}
#endif
