// PrefabAuthoringTests — manage_prefab create / create_variant / edit_contents /
// get_contents end to end through ToolRegistry.Execute, plus the stricter
// shared set_properties path of manage_gameobject. Every asset lands under
// Assets/__UnityMcpTests, which TearDown deletes.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityMCP.Tests
{
    public class PrefabAuthoringTests
    {
        internal const string Root = "Assets/__UnityMcpTests";

        private readonly List<GameObject> _sceneObjects = new List<GameObject>();

        internal static Dictionary<string, object> Exec(string tool, params (string key, object value)[] args)
        {
            var d = new Dictionary<string, object>();
            foreach (var (k, v) in args) d[k] = v;
            return (Dictionary<string, object>)ToolRegistry.Execute(tool, d);
        }

        internal static Dictionary<string, object> D(params (string key, object value)[] entries)
        {
            var d = new Dictionary<string, object>();
            foreach (var (k, v) in entries) d[k] = v;
            return d;
        }

        internal static List<object> L(params object[] items) => new List<object>(items);

        internal static void AssertOk(Dictionary<string, object> r) =>
            Assert.IsFalse(r.ContainsKey("error"), "unexpected error: " + MiniJSON.Serialize(r));

        internal static void AssertError(Dictionary<string, object> r, string code)
        {
            Assert.IsTrue(r.ContainsKey("error"), "expected an error: " + MiniJSON.Serialize(r));
            Assert.AreEqual(code, r["code"], MiniJSON.Serialize(r));
        }

        internal static void EnsureRoot()
        {
            if (!AssetDatabase.IsValidFolder(Root))
                AssetDatabase.CreateFolder("Assets", "__UnityMcpTests");
        }

        private GameObject Track(GameObject go)
        {
            _sceneObjects.Add(go);
            return go;
        }

        /// <summary>Prefab "{name}" = root + "Child" (Rigidbody), written directly with PrefabUtility.</summary>
        private static string MakePrefab(string name)
        {
            var go = new GameObject(name);
            var child = new GameObject("Child");
            child.transform.SetParent(go.transform, false);
            child.AddComponent<Rigidbody>();
            var path = $"{Root}/{name}.prefab";
            PrefabUtility.SaveAsPrefabAsset(go, path);
            Object.DestroyImmediate(go);
            return path;
        }

        [SetUp]
        public void SetUp() => EnsureRoot();

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _sceneObjects)
                if (go != null) Object.DestroyImmediate(go);
            _sceneObjects.Clear();
            AssetDatabase.DeleteAsset(Root);
        }

        // ── create ───────────────────────────────────────────────────

        [Test]
        public void Create_Connect_MakesTheSceneObjectAnInstance()
        {
            var go = Track(new GameObject("UmcpCreateSrc"));
            go.AddComponent<BoxCollider>();

            var r = Exec("manage_prefab", ("action", "create"), ("target", "/UmcpCreateSrc"), ("assetPath", Root + "/Created"));
            AssertOk(r);
            Assert.AreEqual(Root + "/Created.prefab", r["assetPath"], "extension appended");
            Assert.IsFalse(string.IsNullOrEmpty((string)r["guid"]));
            Assert.AreEqual("Regular", r["assetType"]);
            Assert.AreEqual(true, r["connected"]);
            Assert.IsNotNull(r["instance"]);
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(Root + "/Created.prefab");
            Assert.IsNotNull(asset);
            Assert.IsNotNull(asset.GetComponent<BoxCollider>());
            Assert.AreEqual(PrefabInstanceStatus.Connected, PrefabUtility.GetPrefabInstanceStatus(go));
            Assert.AreEqual(asset, PrefabUtility.GetCorrespondingObjectFromSource(go));
        }

        [Test]
        public void Create_NoConnect_LeavesTheSceneObjectAlone()
        {
            var go = Track(new GameObject("UmcpCreateLoose"));
            var r = Exec("manage_prefab", ("action", "create"), ("target", "/UmcpCreateLoose"), ("assetPath", Root + "/Loose.prefab"), ("connect", false));
            AssertOk(r);
            Assert.AreEqual(false, r["connected"]);
            Assert.IsNull(r["instance"]);
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<GameObject>(Root + "/Loose.prefab"));
            Assert.AreEqual(PrefabInstanceStatus.NotAPrefab, PrefabUtility.GetPrefabInstanceStatus(go));
        }

        [Test]
        public void Create_RefusesOverwrite_UnlessOverwriteAndConfirm()
        {
            Track(new GameObject("UmcpOverwrite"));
            var path = Root + "/Over.prefab";
            AssertOk(Exec("manage_prefab", ("action", "create"), ("target", "/UmcpOverwrite"), ("assetPath", path), ("connect", false)));
            var guid = AssetDatabase.AssetPathToGUID(path);

            var refused = Exec("manage_prefab", ("action", "create"), ("target", "/UmcpOverwrite"), ("assetPath", path), ("connect", false));
            AssertError(refused, "INVALID_ARGS");
            Assert.AreEqual(true, refused["exists"]);

            var unconfirmed = Exec("manage_prefab", ("action", "create"), ("target", "/UmcpOverwrite"), ("assetPath", path), ("connect", false), ("overwrite", true));
            AssertError(unconfirmed, "CONFIRM_REQUIRED");

            var replaced = Exec("manage_prefab", ("action", "create"), ("target", "/UmcpOverwrite"), ("assetPath", path), ("connect", false), ("overwrite", true), ("confirm", true));
            AssertOk(replaced);
            Assert.AreEqual(true, replaced["overwritten"]);
            Assert.AreEqual(guid, replaced["guid"], "replacing keeps the GUID");
        }

        [Test]
        public void Create_DryRun_WritesNothing()
        {
            Track(new GameObject("UmcpDry"));
            var r = Exec("manage_prefab", ("action", "create"), ("target", "/UmcpDry"), ("assetPath", Root + "/Dry.prefab"), ("dryRun", true));
            AssertOk(r);
            Assert.AreEqual(true, r["dryRun"]);
            Assert.IsFalse(File.Exists(Root + "/Dry.prefab"));
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(Root + "/Dry.prefab"));
        }

        [Test]
        public void Create_IsConfinedToTheAuthoringRoot()
        {
            Track(new GameObject("UmcpConfined"));
            var previous = ProjectPathResolver.AuthoringRoot;
            try
            {
                Assert.IsNotNull(ProjectPathResolver.TrySetAuthoringRoot(Root + "/Sandbox", out _));
                var outside = Exec("manage_prefab", ("action", "create"), ("target", "/UmcpConfined"), ("assetPath", Root + "/Outside.prefab"));
                AssertError(outside, "PATH_OUTSIDE_ROOT");
                var bare = Exec("manage_prefab", ("action", "create"), ("target", "/UmcpConfined"), ("assetPath", "Inside"), ("connect", false));
                AssertOk(bare);
                Assert.AreEqual(Root + "/Sandbox/Inside.prefab", bare["assetPath"], "bare paths resolve against the authoring root");
            }
            finally
            {
                ProjectPathResolver.TrySetAuthoringRoot(previous, out _);
            }
        }

        // ── create_variant ───────────────────────────────────────────

        [Test]
        public void CreateVariant_IsAVariant_AppliesOps_AndInherits()
        {
            var basePath = MakePrefab("Base");
            var variantPath = Root + "/BaseVariant.prefab";
            var rootCount = SceneManager.GetActiveScene().rootCount;

            var r = Exec("manage_prefab", ("action", "create_variant"), ("assetPath", basePath), ("variantPath", variantPath),
                ("operations", L(D(("op", "add_component"), ("path", "Child"), ("component", "BoxCollider")))),
                ("properties", D(("m_LocalScale", L(2.0, 2.0, 2.0)))));
            AssertOk(r);
            Assert.AreEqual("Variant", r["assetType"]);
            Assert.AreEqual(SceneManager.GetActiveScene().rootCount, rootCount, "no scene residue");

            var variant = AssetDatabase.LoadAssetAtPath<GameObject>(variantPath);
            Assert.AreEqual(PrefabAssetType.Variant, PrefabUtility.GetPrefabAssetType(variant));
            Assert.AreEqual(basePath, AssetDatabase.GetAssetPath(PrefabUtility.GetCorrespondingObjectFromSource(variant)));
            Assert.IsNotNull(variant.transform.Find("Child").GetComponent<BoxCollider>());
            Assert.AreEqual(new Vector3(2, 2, 2), variant.transform.localScale);

            // Inheritance: a change to the base shows up in the variant.
            AssertOk(Exec("manage_prefab", ("action", "edit_contents"), ("assetPath", basePath),
                ("operations", L(D(("op", "create_child"), ("name", "AddedToBase"))))));
            variant = AssetDatabase.LoadAssetAtPath<GameObject>(variantPath);
            Assert.IsNotNull(variant.transform.Find("AddedToBase"), "variant inherits children added to the base");

            var contents = Exec("manage_prefab", ("action", "get_contents"), ("assetPath", variantPath));
            AssertOk(contents);
            Assert.AreEqual(basePath, contents["variantBase"]);
        }

        [Test]
        public void CreateVariant_DryRun_WritesNothing()
        {
            var basePath = MakePrefab("DryBase");
            var r = Exec("manage_prefab", ("action", "create_variant"), ("assetPath", basePath), ("variantPath", Root + "/DryVariant"), ("dryRun", true),
                ("operations", L(D(("op", "rename"), ("path", "Child"), ("name", "Kid")))));
            AssertOk(r);
            Assert.AreEqual(true, r["dryRun"]);
            Assert.AreEqual(1, ((List<object>)r["results"]).Count);
            Assert.IsFalse(File.Exists(Root + "/DryVariant.prefab"));
        }

        // ── edit_contents ────────────────────────────────────────────

        [Test]
        public void EditContents_AllOrNothing_SecondOpFails_AssetUnchanged()
        {
            var path = MakePrefab("Atomic");
            var before = File.ReadAllText(path);

            var r = Exec("manage_prefab", ("action", "edit_contents"), ("assetPath", path), ("operations", L(
                D(("op", "rename"), ("path", "Child"), ("name", "Renamed")),
                D(("op", "set_properties"), ("path", "Renamed"), ("component", "Rigidbody"), ("properties", D(("masss", 3.0))))
            )));
            AssertError(r, "INVALID_ARGS");
            Assert.AreEqual(1, r["failedOp"]);
            Assert.AreEqual("set_properties", r["op"]);
            Assert.AreEqual(false, r["saved"]);
            Assert.AreEqual(1, ((List<object>)r["completed"]).Count, "the first op had run (in the discarded copy)");
            var opError = (Dictionary<string, object>)r["opError"];
            var problem = (Dictionary<string, object>)((List<object>)opError["propertyProblems"])[0];
            Assert.AreEqual("m_Mass", problem["didYouMean"]);

            Assert.AreEqual(before, File.ReadAllText(path), "asset file untouched");
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Assert.IsNotNull(asset.transform.Find("Child"));
            Assert.IsNull(asset.transform.Find("Renamed"));
        }

        [Test]
        public void EditContents_UnknownOp_And_BadPath_HaveDidYouMean()
        {
            var path = MakePrefab("Hints");
            var badOp = Exec("manage_prefab", ("action", "edit_contents"), ("assetPath", path),
                ("operations", L(D(("op", "set_propertys"), ("path", "")))));
            AssertError(badOp, "INVALID_ARGS");
            StringAssert.Contains("set_properties", (string)badOp["error"]);

            var badPath = Exec("manage_prefab", ("action", "edit_contents"), ("assetPath", path),
                ("operations", L(D(("op", "set_active"), ("path", "Chlid"), ("active", false)))));
            AssertError(badPath, "OBJECT_NOT_FOUND");
            Assert.AreEqual("Child", ((Dictionary<string, object>)badPath["opError"])["didYouMean"]);
        }

        [Test]
        public void EditContents_DryRun_ValidatesEverything_WritesNothing()
        {
            var path = MakePrefab("DryEdit");
            var before = File.ReadAllText(path);
            var r = Exec("manage_prefab", ("action", "edit_contents"), ("assetPath", path), ("dryRun", true), ("operations", L(
                D(("op", "create_child"), ("name", "New"), ("primitive", "Sphere")),
                D(("op", "set_properties"), ("path", "New"), ("component", "SphereCollider"), ("properties", D(("radius", 2.0))))
            )));
            AssertOk(r);
            Assert.AreEqual(true, r["dryRun"]);
            Assert.AreEqual(2, ((List<object>)r["results"]).Count);
            Assert.AreEqual(before, File.ReadAllText(path));
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.Find("New"));
        }

        [Test]
        public void EditContents_AppliesEveryOpKind()
        {
            var nested = MakePrefab("Nested");
            var path = MakePrefab("Host");

            var r = Exec("manage_prefab", ("action", "edit_contents"), ("assetPath", path), ("operations", L(
                D(("op", "create_child"), ("parentPath", ""), ("name", "Arm"), ("primitive", "Cube"), ("localPosition", L(1.0, 2.0, 3.0))),
                D(("op", "add_component"), ("path", ""), ("component", "Rigidbody"), ("properties", D(("mass", 5.0)))),
                D(("op", "add_component"), ("path", "/"), ("component", "FixedJoint"), ("properties", D(("connectedBody", D(("prefabPath", "Child")))))),
                D(("op", "set_transform"), ("path", "Arm"), ("localScale", 2.0), ("localEulerAngles", D(("y", 90.0)))),
                D(("op", "set_active"), ("path", "Child"), ("active", false)),
                D(("op", "instantiate_prefab"), ("parentPath", "Arm"), ("assetPath", nested), ("name", "NestedOne")),
                D(("op", "set_parent"), ("path", "Child"), ("newParentPath", "Arm"), ("worldPositionStays", false)),
                D(("op", "rename"), ("path", "Arm/Child"), ("name", "Kid")),
                D(("op", "remove_component"), ("path", "Arm"), ("component", "BoxCollider")),
                D(("op", "set_properties"), ("path", "Arm"), ("component", "GameObject"), ("properties", D(("m_Layer", 2L)))),
                D(("op", "create_child"), ("name", "Temp")),
                D(("op", "delete"), ("path", "Temp"))
            )));
            AssertOk(r);
            Assert.AreEqual(true, r["saved"]);
            Assert.AreEqual(12, ((List<object>)r["results"]).Count);

            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            var arm = asset.transform.Find("Arm");
            Assert.IsNotNull(arm);
            Assert.AreEqual(new Vector3(1, 2, 3), arm.localPosition);
            Assert.AreEqual(new Vector3(2, 2, 2), arm.localScale);
            Assert.AreEqual(90f, arm.localEulerAngles.y, 0.01f);
            Assert.IsNull(arm.GetComponent<BoxCollider>());
            Assert.IsNotNull(arm.GetComponent<MeshFilter>());
            Assert.AreEqual(2, arm.gameObject.layer);
            Assert.AreEqual(5f, asset.GetComponent<Rigidbody>().mass);
            var kid = asset.transform.Find("Arm/Kid");
            Assert.IsNotNull(kid);
            Assert.IsFalse(kid.gameObject.activeSelf);
            Assert.AreEqual(kid.GetComponent<Rigidbody>(), asset.GetComponent<FixedJoint>().connectedBody, "{prefabPath} reference resolved to the child's Rigidbody");
            Assert.IsNull(asset.transform.Find("Temp"));
            var nestedOne = asset.transform.Find("Arm/NestedOne");
            Assert.IsNotNull(nestedOne);
            Assert.IsTrue(PrefabUtility.IsAnyPrefabInstanceRoot(nestedOne.gameObject));

            var contents = Exec("manage_prefab", ("action", "get_contents"), ("assetPath", path));
            AssertOk(contents);
            var nodes = ((List<object>)contents["nodes"]).Cast<Dictionary<string, object>>().ToList();
            var nestedNode = nodes.Single(n => (string)n["path"] == "Arm/NestedOne");
            Assert.AreEqual(nested, nestedNode["nestedPrefab"]);
            Assert.IsFalse(contents.ContainsKey("variantBase"));
            var rootNode = nodes.Single(n => (string)n["path"] == "");
            CollectionAssert.Contains((List<object>)rootNode["components"], "FixedJoint");

            var shallow = Exec("manage_prefab", ("action", "get_contents"), ("assetPath", path), ("maxDepth", 1L), ("pageSize", 1L));
            AssertOk(shallow);
            Assert.AreEqual(2, shallow["total"], "root + Arm within depth 1");
            Assert.AreEqual(1, ((List<object>)shallow["nodes"]).Count);
            Assert.AreEqual(2, shallow["pageCount"]);
            Assert.Greater((int)shallow["hiddenByDepth"], 0);
        }

        [Test]
        public void EditContents_LeavesTheOpenSceneAlone()
        {
            var path = MakePrefab("Isolated");
            var inner = MakePrefab("Inner");
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var scene = SceneManager.GetActiveScene();
            Assume.That(scene.isDirty, Is.False);

            AssertOk(Exec("manage_prefab", ("action", "edit_contents"), ("assetPath", path), ("operations", L(
                D(("op", "create_child"), ("name", "Box"), ("primitive", "Cube")),
                D(("op", "create_child"), ("name", "Empty")),
                D(("op", "instantiate_prefab"), ("assetPath", inner))
            ))));
            Assert.AreEqual(0, scene.rootCount, "nothing leaked into the open scene");
            Assert.IsFalse(scene.isDirty, "the open scene was not dirtied");
        }

        [Test]
        public void EditContents_RefusesNestingCycles()
        {
            var path = MakePrefab("Cyclic");
            var r = Exec("manage_prefab", ("action", "edit_contents"), ("assetPath", path),
                ("operations", L(D(("op", "instantiate_prefab"), ("assetPath", path)))));
            AssertError(r, "INVALID_ARGS");
            StringAssert.Contains("cycle", (string)r["error"]);
        }

        // ── manage_gameobject set_properties (shared SerializedEdit path) ──

        [Test]
        public void GameObjectSetProperties_IsAllOrNothing_WithDidYouMean()
        {
            var go = Track(new GameObject("UmcpProps"));
            var rb = go.AddComponent<Rigidbody>();

            var bad = Exec("manage_gameobject", ("action", "set_properties"), ("target", "/UmcpProps"), ("componentType", "Rigidbody"),
                ("properties", D(("mass", 3.0), ("drgg", 1.0))));
            AssertError(bad, "INVALID_ARGS");
            Assert.AreEqual(1f, rb.mass, "nothing applied when one key is bad");

            var ok = Exec("manage_gameobject", ("action", "set_properties"), ("target", "/UmcpProps"), ("componentType", "Rigidbody"),
                ("properties", D(("mass", 3.0), ("isKinematic", true))));
            AssertOk(ok);
            Assert.AreEqual(3f, rb.mass);
            Assert.IsTrue(rb.isKinematic);
            var change = (Dictionary<string, object>)((List<object>)ok["changes"])[0];
            Assert.AreEqual("m_Mass", change["propertyPath"]);
            Assert.AreEqual(1f, change["before"]);
            Assert.AreEqual(3f, change["after"]);

            var badType = Exec("manage_gameobject", ("action", "add_component"), ("target", "/UmcpProps"), ("componentType", "BoxColider"));
            AssertError(badType, "INVALID_ARGS");
            Assert.AreEqual("UnityEngine.BoxCollider", badType["didYouMean"]);
        }
    }
}

#endif
