// AddressablesToolsTests — manage_addressables through ToolRegistry.Execute.
// With com.unity.addressables (2.0+): init/status, groups, mark/unmark with
// labels and addresses (all-or-nothing), find, analyze and a real content
// build of a tiny project. Without it: every action answers NOT_SUPPORTED.
// Test assets live under Assets/__UnityMcpTestsWorld; test groups are named
// McpTest*; settings created by the fixture are deleted afterwards.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;

#if UNITY_MCP_HAS_ADDRESSABLES
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
#endif

using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class AddressablesToolsTests
    {
        private const string WorldRoot = "Assets/__UnityMcpTestsWorld";

#if UNITY_MCP_HAS_ADDRESSABLES
        private bool _hadSettings;

        [OneTimeSetUp]
        public void OneTimeSetUp() => _hadSettings = AddressableAssetSettingsDefaultObject.Settings != null;

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            if (_hadSettings) return;
            // Unregister the config object and clear the cached settings BEFORE deleting the
            // folder (setting Settings = null would recreate DefaultObject.asset).
            EditorBuildSettings.RemoveConfigObject(AddressableAssetSettingsDefaultObject.kDefaultConfigObjectName);
            typeof(AddressableAssetSettingsDefaultObject)
                .GetField("s_DefaultSettingsObject", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(null, null);
            AssetDatabase.DeleteAsset(AddressableAssetSettingsDefaultObject.kDefaultConfigFolder);
        }

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (!AssetDatabase.IsValidFolder(WorldRoot)) AssetDatabase.CreateFolder("Assets", "__UnityMcpTestsWorld");
            AssertOk(Exec("manage_addressables", ("action", "init")));
        }

        [TearDown]
        public void TearDown()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings != null)
                foreach (var g in settings.groups.Where(g => g != null && g.Name.StartsWith("McpTest")).ToList())
                    settings.RemoveGroup(g);
            AssetDatabase.DeleteAsset(WorldRoot);
        }

        private static string MakeText(string relative, string content = "hello")
        {
            var path = $"{WorldRoot}/{relative}";
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            return path;
        }

        private static Dictionary<string, object> AA(params (string key, object value)[] args) => Exec("manage_addressables", args);

        private static List<Dictionary<string, object>> Results(Dictionary<string, object> r) =>
            ((List<object>)r["results"]).Cast<Dictionary<string, object>>().ToList();

        [Test]
        public void InitAndStatus()
        {
            var again = AA(("action", "init"));
            AssertOk(again);
            Assert.AreEqual(false, again["initialized"], "idempotent");
            var s = AA(("action", "status"));
            AssertOk(s);
            Assert.AreEqual(true, s["installed"]);
            Assert.AreEqual(true, s["settingsExist"]);
            Assert.IsNotNull(s["defaultGroup"]);
            Assert.IsNotNull(s["activeProfile"]);
            Assert.IsTrue(((Dictionary<string, object>)s["profileVariables"]).ContainsKey("Local.BuildPath"));
        }

        [Test]
        public void Groups_CreateListRemoveWithConfirm()
        {
            AssertOk(AA(("action", "create_group"), ("group", "McpTestA")));
            AssertError(AA(("action", "create_group"), ("group", "McpTestA")), ToolErrorCodes.InvalidArgs);
            var list = AA(("action", "list_groups"));
            var a = ((List<object>)list["groups"]).Cast<Dictionary<string, object>>().Single(g => (string)g["name"] == "McpTestA");
            Assert.IsTrue(((List<object>)a["schemas"]).Contains("BundledAssetGroupSchema"));
            Assert.IsNotNull(a["buildPath"]);

            AssertError(AA(("action", "remove_group"), ("group", "McpTestA")), ToolErrorCodes.ConfirmRequired);
            var dry = AA(("action", "remove_group"), ("group", "McpTestA"), ("dryRun", true));
            Assert.AreEqual(true, dry["dryRun"]);
            Assert.IsNotNull(AddressableAssetSettingsDefaultObject.Settings.FindGroup("McpTestA"));
            AssertOk(AA(("action", "remove_group"), ("group", "McpTestA"), ("confirm", true)));
            Assert.IsNull(AddressableAssetSettingsDefaultObject.Settings.FindGroup("McpTestA"));
            AssertError(AA(("action", "remove_group"), ("group", "McpTestA"), ("confirm", true)), ToolErrorCodes.ObjectNotFound);
        }

        [Test]
        public void MarkFindLabelsAddressUnmark()
        {
            var a = MakeText("a.txt");
            var b = MakeText("sub/b.txt");
            var m = AA(("action", "mark"), ("assets", L(a, b)), ("group", "McpTestB"), ("createGroup", true), ("labels", L("mcp-test")));
            AssertOk(m);
            Assert.AreEqual(2, m["marked"]);
            Assert.AreEqual(true, m["createdGroup"]);
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var ea = settings.FindAssetEntry(AssetDatabase.AssetPathToGUID(a));
            Assert.IsNotNull(ea);
            Assert.AreEqual(a, ea.address, "default address is the asset path");
            Assert.AreEqual("McpTestB", ea.parentGroup.Name);
            Assert.IsTrue(ea.labels.Contains("mcp-test"));

            Assert.AreEqual(2, AA(("action", "find"), ("label", "mcp-test"))["total"]);
            Assert.AreEqual(2, AA(("action", "find"), ("group", "McpTestB"))["total"]);
            Assert.AreEqual(1, AA(("action", "find"), ("address", "sub/b"))["total"]);

            var sa = AA(("action", "set_address"), ("asset", a), ("address", "hero"));
            AssertOk(sa);
            Assert.AreEqual("hero", sa["after"]);
            Assert.AreEqual(a, Results(AA(("action", "find"), ("address", "hero")))[0]["path"]);

            AssertOk(AA(("action", "add_label"), ("assets", L(b)), ("labels", L("extra"))));
            Assert.AreEqual(1, AA(("action", "find"), ("label", "extra"))["total"]);
            AssertOk(AA(("action", "remove_label"), ("assets", L(b)), ("labels", L("extra"))));
            Assert.AreEqual(0, AA(("action", "find"), ("label", "extra"))["total"]);

            var u = AA(("action", "unmark"), ("assets", L(a)));
            AssertOk(u);
            Assert.AreEqual(1, u["unmarked"]);
            Assert.IsNull(settings.FindAssetEntry(AssetDatabase.AssetPathToGUID(a)));
            Assert.AreEqual(1, AA(("action", "find"), ("group", "McpTestB"))["total"]);
        }

        [Test]
        public void Mark_IsAllOrNothing_AndRefusesResourcesAndUnknown()
        {
            var a = MakeText("c.txt");
            var r = MakeText("Resources/r.txt");
            var settings = AddressableAssetSettingsDefaultObject.Settings;

            AssertError(AA(("action", "mark"), ("assets", L(a, $"{WorldRoot}/missing.txt"))), ToolErrorCodes.InvalidArgs);
            Assert.IsNull(settings.FindAssetEntry(AssetDatabase.AssetPathToGUID(a)), "nothing marked when one asset is unknown");

            var refused = AA(("action", "mark"), ("assets", L(r)));
            AssertError(refused, ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(1, ((List<object>)refused["refused"]).Count);

            // A folder expands, skipping Resources content.
            var folder = AA(("action", "mark"), ("assets", L(WorldRoot)), ("group", "McpTestC"), ("createGroup", true), ("addressFromName", true));
            AssertOk(folder);
            Assert.AreEqual(1, folder["marked"]);
            Assert.AreEqual("c", settings.FindAssetEntry(AssetDatabase.AssetPathToGUID(a)).address);
            Assert.IsTrue(((List<object>)folder["skipped"]).Cast<Dictionary<string, object>>().Any(s => ((string)s["path"]).EndsWith("Resources/r.txt")));

            var dry = AA(("action", "unmark"), ("assets", L(a)), ("dryRun", true));
            Assert.AreEqual(true, dry["dryRun"]);
            Assert.IsNotNull(settings.FindAssetEntry(AssetDatabase.AssetPathToGUID(a)));
            AssertError(AA(("action", "mark"), ("assets", L(a)), ("group", "NoSuchGroupX")), ToolErrorCodes.ObjectNotFound);
        }

        [Test]
        public void Build_RefusesDirtyScenes_ThenBuildsBundles()
        {
            var a = MakeText("payload.txt", new string('x', 2048));
            AssertOk(AA(("action", "mark"), ("assets", L(a)), ("group", "McpTestBuild"), ("createGroup", true)));

            var go = new GameObject("dirty");
            Undo.RegisterCreatedObjectUndo(go, "dirty");
            EditorSceneManager.MarkSceneDirty(go.scene);
            var refused = AA(("action", "build"));
            AssertError(refused, ToolErrorCodes.InvalidArgs);
            Assert.IsTrue(refused.ContainsKey("dirtyScenes"));
            AssertError(AA(("action", "build"), ("saveScenes", true)), ToolErrorCodes.InvalidArgs);
            Object.DestroyImmediate(go);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            var r = AA(("action", "build"));
            AssertOk(r);
            Assert.AreEqual("Succeeded", r["result"], MiniJSON.Serialize(r));
            Assert.GreaterOrEqual((int)r["bundleCount"], 1);
            var bundles = ((List<object>)r["bundles"]).Cast<Dictionary<string, object>>().ToList();
            Assert.IsTrue(bundles.Any(b => (string)b["group"] == "McpTestBuild"));
            Assert.IsTrue(bundles.All(b => File.Exists((string)b["file"])));

            var status = AA(("action", "build_status"), ("buildId", r["buildId"]));
            Assert.AreEqual("completed", status["status"]);
            Assert.AreEqual("Succeeded", status["result"]);

            var an = AA(("action", "analyze"), ("rules", L("CheckBundleDupeDependencies")));
            AssertOk(an);
            Assert.AreEqual(1, an["rulesRun"]);
            Assert.IsFalse(((Dictionary<string, object>)((List<object>)an["rules"])[0]).ContainsKey("error"), MiniJSON.Serialize(an));
        }

        // ── review / QA regressions ──

        [Test]
        public void Mark_MovingEntries_SavesTheSourceGroupToo_AndReadsTheDefaultWithoutSideEffects()
        {
            var a = MakeText("move.txt");
            AssertOk(AA(("action", "mark"), ("assets", L(a)), ("group", "McpTestFrom"), ("createGroup", true)));
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var from = settings.FindGroup("McpTestFrom");
            Assert.IsNotNull(from);

            var m = AA(("action", "mark"), ("assets", L(a)), ("group", "McpTestTo"), ("createGroup", true));
            AssertOk(m);
            CollectionAssert.Contains((List<object>)m["movedFromGroups"], "McpTestFrom");
            Assert.IsFalse(EditorUtility.IsDirty(from), "the group the entry moved out of is saved as well");
            Assert.AreEqual(0, from.entries.Count);
            StringAssert.DoesNotContain(AssetDatabase.AssetPathToGUID(a), File.ReadAllText(AssetDatabase.GetAssetPath(from)), "on disk too");

            var groupsBefore = settings.groups.Count;
            var peek = AddressablesTools.PeekDefaultGroup(settings);
            Assert.AreEqual(settings.DefaultGroup, peek, "same answer as the property…");
            AssertOk(AA(("action", "status")));
            AssertOk(AA(("action", "list_groups")));
            Assert.AreEqual(groupsBefore, settings.groups.Count, "…and reading it never creates a group");
        }
#else
        [Test]
        public void WithoutPackage_EveryActionIsNotSupported()
        {
            foreach (var a in new[] { "status", "init", "mark", "build", "build_status" })
            {
                var r = Exec("manage_addressables", ("action", a));
                AssertError(r, ToolErrorCodes.NotSupported);
                StringAssert.Contains("manage_packages", (string)r["suggestion"]);
            }
        }
#endif
    }
}

#endif
