// AssetToolsTests — manage_asset import reports what Unity actually registered:
// a missing path is OBJECT_NOT_FOUND (dryRun included) with same-named assets
// as didYouMean, an existing file returns its guid/mainType, folders stay
// non-recursive by default, and a file Unity ignores is an error, not success.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class AssetToolsTests
    {
        [SetUp]
        public void SetUp() => EnsureRoot();

        [TearDown]
        public void TearDown() => AssetDatabase.DeleteAsset(Root);

        private static string WriteText(string assetPath, string text = "x")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(assetPath));
            File.WriteAllText(assetPath, text);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            return assetPath;
        }

        [UnityTest]
        public System.Collections.IEnumerator ReverseReferences_ScopesIncomingEdgesAndLabelsOutgoingDeletePreview()
        {
            const string target = Root + "/Target.prefab";
            var source = new GameObject("Target");
            try { PrefabUtility.SaveAsPrefabAsset(source, target); }
            finally { Object.DestroyImmediate(source); }
            AssetDatabase.CreateFolder(Root, "Scope");
            string inside = Root + "/Scope/Inside.asset";
            foreach (var file in new[] { inside, Root + "/Outside.asset" })
            {
                var data = ScriptableObject.CreateInstance<UnityMcpTestScriptableObject>();
                data.prefab = AssetDatabase.LoadAssetAtPath<GameObject>(target);
                AssetDatabase.CreateAsset(data, file);
            }
            AssetDatabase.SaveAssets();
            var task = (Task<object>)ToolRegistry.Execute("find_asset_references",
                D(("path", target), ("scope", Root + "/Scope"), ("timeoutMs", 30000)));
            while (!task.IsCompleted) yield return null;
            var result = (Dictionary<string, object>)task.GetAwaiter().GetResult();
            AssertOk(result);
            Assert.AreEqual(true, result["complete"]);
            CollectionAssert.AreEquivalent(new[] { inside }, (List<string>)result["referrers"]);

            var preview = Exec("manage_asset", ("action", "delete"), ("path", inside), ("dryRun", true));
            Assert.IsFalse(preview.ContainsKey("dependents"));
            CollectionAssert.Contains((List<object>)preview["dependencies"], target);
            Assert.IsNotNull(AssetDatabase.LoadMainAssetAtPath(inside));

            var bounded = (Task<object>)ToolRegistry.Execute("find_asset_references",
                D(("path", target), ("scope", Root), ("maxCandidates", 1), ("timeoutMs", 30000)));
            while (!bounded.IsCompleted) yield return null;
            result = (Dictionary<string, object>)bounded.GetAwaiter().GetResult();
            Assert.AreEqual(false, result["complete"]);
            Assert.AreEqual("maxCandidates", result["stopReason"]);
        }

        [Test]
        public void ReverseReferences_CancelledBeforeDiscoveryIsPartial()
        {
            string path = WriteText(Root + "/Cancel.txt");
            using (var cts = new CancellationTokenSource())
            using (McpCancellation.Enter("asset-references-cancel-test", cts))
            {
                cts.Cancel();
                var task = (Task<object>)ToolRegistry.Execute("find_asset_references", D(("path", path), ("scope", Root)));
                Assert.IsTrue(task.IsCompleted);
                var result = (Dictionary<string, object>)task.GetAwaiter().GetResult();
                Assert.AreEqual(false, result["complete"]);
                Assert.AreEqual("cancelled", result["stopReason"]);
                Assert.AreEqual(0, result["count"]);
            }
        }

        [Test]
        public void GetInfo_DeletedAssetDoesNotReportHistoricalGuidAsLive()
        {
            var path = WriteText(Root + "/Deleted.txt");
            var live = Exec("manage_asset", ("action", "get_info"), ("path", path));
            var guid = (string)live["guid"];
            Assert.AreEqual(true, live["existsInAssetDatabase"]);
            Assert.IsTrue(AssetDatabase.DeleteAsset(path));
            var missing = Exec("manage_asset", ("action", "get_info"), ("path", path));
            AssertError(missing, "OBJECT_NOT_FOUND");
            Assert.AreEqual(false, missing["existsInAssetDatabase"]);
            Assert.AreEqual("", missing["guid"]);
            if (AssetDatabase.AssetPathToGUID(path) == guid) Assert.AreEqual(guid, missing["recentlyDeletedGuid"]);
        }

        [Test]
        public void VerifyAssetDependencies_NamesOwnersAfterMovingAStylesheet()
        {
            string sheet = WriteText(Root + "/Original.uss", ".panel { color: red; }");
            string target = Root + "/Moved.uss";
            const string empty = "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><ui:VisualElement /></ui:UXML>";
            const string ownerMarkup = "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><ui:Template name=\"Shared\" src=\"Shared.uxml\"/><ui:Instance template=\"Shared\"/></ui:UXML>";
            string Template(string filename) => $"<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><Style src=\"{filename}\"/></ui:UXML>";
            string template = WriteText(Root + "/Shared.uxml", Template("Original.uss"));
            string panel = WriteText(Root + "/Panel.uxml", ownerMarkup);
            string pause = WriteText(Root + "/Pause.uxml", ownerMarkup);
            string other = WriteText(Root + "/Other.uxml", empty);
            var owners = new[] { template, panel, pause };
            var args = D(("path", sheet), ("owners", owners));
            Dictionary<string, object> Check() =>
                (Dictionary<string, object>)ToolRegistry.Execute("verify_asset_dependencies", args);
            Assert.AreEqual(true, Check()["verified"]);

            AssetDatabase.StartAssetEditing();
            try
            {
                Assert.AreEqual("", AssetDatabase.MoveAsset(sheet, target));
                File.WriteAllText(template, Template("Moved.uss"));
            }
            finally { AssetDatabase.StopAssetEditing(); }
            AssetDatabase.Refresh();
            args["path"] = target;
            args["owners"] = new[] { template, panel, pause, other, Root + "/Unknown.uxml" };
            var refreshed = Check();
            var imported = new[] { template, panel, pause, other };
            CollectionAssert.AreEquivalent(imported.Where(owner => !AssetDatabase.GetDependencies(owner, true).Contains(target)),
                (List<string>)refreshed["missingDependency"]);
            foreach (var owner in owners)
                AssetDatabase.ImportAsset(owner, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            var after = Check();
            CollectionAssert.AreEquivalent(owners, (List<string>)after["matchedOwners"]);
            CollectionAssert.AreEqual(new[] { other }, (List<string>)after["missingDependency"]);
            CollectionAssert.AreEqual(new[] { Root + "/Unknown.uxml" }, (List<string>)after["unimportedOwners"]);
            Assert.AreEqual(false, after["verified"]);
            args["owners"] = owners;
            Assert.AreEqual(true, Check()["verified"]);
        }

        [Test]
        public void Import_MetadataGuidConflict_ReportsBothIdentitiesWithoutRepair()
        {
            string path = WriteText(Root + "/GuidConflict.txt");
            string registered = AssetDatabase.AssetPathToGUID(path);
            string meta = File.ReadAllText(path + ".meta");
            string disk = System.Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(path + ".meta", meta.Replace(registered, disk));
                var result = Exec("manage_asset", ("action", "import"), ("path", path));
                AssertError(result, "GUID_CONFLICT");
                Assert.AreEqual(registered, result["registeredGuid"]);
                Assert.AreEqual(disk, result["diskGuid"]);
                Assert.AreEqual(registered, AssetDatabase.AssetPathToGUID(path));
                StringAssert.Contains(disk, File.ReadAllText(path + ".meta"));
                var refreshCall = AssetRefresh.RunAsync(new Dictionary<string, object>
                {
                    { "paths", new List<object> { path } }
                });
                Assert.IsTrue(refreshCall.IsCompleted, "refresh must refuse the metadata conflict before starting the import");
                var refresh = (Dictionary<string, object>)refreshCall.GetAwaiter().GetResult();
                AssertError(refresh, "GUID_CONFLICT");
                Assert.AreEqual(registered, AssetDatabase.AssetPathToGUID(path));
                StringAssert.Contains(disk, File.ReadAllText(path + ".meta"));
            }
            finally { File.WriteAllText(path + ".meta", meta); }
            Assert.IsNull(AssetTools.DetectGuidConflict(path));
        }

        [Test]
        public void Import_MissingPath_IsNotFound_WithSameNamedSuggestions()
        {
            var real = WriteText(Root + "/MainMenu/F081Settings.txt");
            var missing = Root + "/Settings/F081Settings.txt";

            var r = Exec("manage_asset", ("action", "import"), ("path", missing));
            AssertError(r, "OBJECT_NOT_FOUND");
            CollectionAssert.Contains((List<object>)r["didYouMean"], real);
            Assert.IsFalse(Directory.Exists(Root + "/Settings"), "nothing is created for a missing path");
        }

        [Test]
        public void Import_MissingPath_DryRun_IsNotFoundToo()
        {
            var r = Exec("manage_asset", ("action", "import"), ("path", Root + "/Nope/F081Missing.txt"), ("dryRun", true));
            AssertError(r, "OBJECT_NOT_FOUND");
            Assert.IsFalse(r.ContainsKey("didYouMean"), "no same-named asset exists");
        }

        [Test]
        public void Import_ExistingFile_ReturnsRegisteredGuidAndType()
        {
            var path = WriteText(Root + "/F081Real.txt");
            var dry = Exec("manage_asset", ("action", "import"), ("path", path), ("dryRun", true));
            AssertOk(dry);
            Assert.AreEqual(true, dry["dryRun"]);
            Assert.AreEqual(false, dry["isFolder"]);
            Assert.AreEqual(AssetDatabase.AssetPathToGUID(path), dry["guid"]);

            var r = Exec("manage_asset", ("action", "import"), ("path", path));
            AssertOk(r);
            Assert.AreEqual(path, r["imported"]);
            Assert.AreEqual(AssetDatabase.AssetPathToGUID(path), r["guid"]);
            Assert.IsNotEmpty((string)r["guid"]);
            Assert.AreEqual(typeof(UnityEngine.TextAsset).FullName, r["mainType"]);
            Assert.AreEqual(false, r["isFolder"]);
        }

        [Test]
        public void Import_Folder_IsNonRecursiveUnlessAsked()
        {
            WriteText(Root + "/F081Folder/inner.txt");
            var plain = Exec("manage_asset", ("action", "import"), ("path", Root + "/F081Folder"));
            AssertOk(plain);
            Assert.AreEqual(true, plain["isFolder"]);
            Assert.AreEqual(false, plain["recursive"], "a folder import stays non-recursive by default");

            var deep = Exec("manage_asset", ("action", "import"), ("path", Root + "/F081Folder"), ("recursive", true));
            AssertOk(deep);
            Assert.AreEqual(true, deep["recursive"]);
        }

        [Test]
        public void Import_FileUnityIgnores_IsAnError()
        {
            var path = Root + "/F081Ignored.txt~";
            File.WriteAllText(path, "x");
            var r = Exec("manage_asset", ("action", "import"), ("path", path));
            AssertError(r, "TOOL_ERROR");
            StringAssert.Contains("did not register", (string)r["error"]);
        }

        [Test]
        public void CopyAndDelete_Failures_AreErrors()
        {
            var copy = Exec("manage_asset", ("action", "copy"), ("path", Root + "/F081None.txt"), ("destination", Root + "/F081Copy.txt"));
            AssertError(copy, "TOOL_ERROR");
            var delete = Exec("manage_asset", ("action", "delete"), ("path", Root + "/F081None.txt"), ("confirm", true));
            AssertError(delete, "TOOL_ERROR");
        }
    }
}

#endif
