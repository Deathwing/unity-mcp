// ReflectionSafetyTests — invoke_member's static-call policy (confirm for
// framework statics, hard deny-list for destructive ones) and the
// instancing-getter / dry-run guards of MemberPathResolver (Renderer.material,
// MeshFilter.mesh, Collider.material read as their shared* counterparts
// outside play mode; set_value dryRun runs no project getters).
//
// Deny-listed members are never actually invoked here: EditorPrefs.DeleteAll
// and friends are checked through the pure policy, and the one tool-level
// refusal uses File.Delete on a throwaway temp file (whose survival proves the
// call never ran).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;

namespace UnityMCP.Tests
{
    public static class SafetyStatics
    {
        public static int Calls;
        public static int Twice(int x)
        {
            Calls++;
            return x * 2;
        }
    }

    public class SafetyGetterProbe : MonoBehaviour
    {
        public static int GetterCalls;

        public class Box
        {
            public int value = 1;
        }

        private readonly Box m_Box = new Box();
        private int m_Level = 3;

        public Box Boxed
        {
            get
            {
                GetterCalls++;
                return m_Box;
            }
        }

        public int Level
        {
            get
            {
                GetterCalls++;
                return m_Level;
            }
            set => m_Level = value;
        }

        public int RawLevel => m_Level;
        public int RawBoxValue => m_Box.value;
    }

    public class StaticCallPolicyTests
    {
        [TestCase("UnityEditor", "UnityEditor.EditorPrefs", "DeleteAll")]
        [TestCase("UnityEngine", "UnityEngine.PlayerPrefs", "DeleteAll")]
        [TestCase("System.IO", "System.IO.File", "Delete")]
        [TestCase("System.IO", "System.IO.File", "Move")]
        [TestCase("System.IO", "System.IO.File", "Replace")]
        [TestCase("System.IO", "System.IO.Directory", "Delete")]
        [TestCase("System.IO", "System.IO.Directory", "Move")]
        [TestCase("UnityEditor", "UnityEditor.FileUtil", "DeleteFileOrDirectory")]
        [TestCase("UnityEditor", "UnityEditor.FileUtil", "MoveFileOrDirectory")]
        [TestCase("UnityEditor", "UnityEditor.FileUtil", "ReplaceFile")]
        [TestCase("UnityEditor", "UnityEditor.FileUtil", "ReplaceDirectory")]
        [TestCase("UnityEditor", "UnityEditor.AssetDatabase", "DeleteAsset")]
        [TestCase("UnityEditor", "UnityEditor.AssetDatabase", "DeleteAssets")]
        [TestCase("UnityEditor", "UnityEditor.AssetDatabase", "MoveAssetToTrash")]
        [TestCase("UnityEditor", "UnityEditor.AssetDatabase", "MoveAssetsToTrash")]
        [TestCase("System.Diagnostics", "System.Diagnostics.Process", "Start")]
        [TestCase("System", "System.Environment", "Exit")]
        [TestCase("System", "System.Environment", "FailFast")]
        [TestCase("UnityEditor", "UnityEditor.EditorApplication", "Exit")]
        [TestCase("UnityEngine", "UnityEngine.Application", "Quit")]
        public void DestructiveStatics_AreBlocked(string ns, string type, string member)
        {
            Assert.AreEqual(StaticCallRisk.Blocked, StaticCallPolicy.Classify(ns, type, member));
        }

        [TestCase("System.IO", "System.IO.Path", "GetTempFileName")]
        [TestCase("System.IO", "System.IO.File", "WriteAllText")]
        [TestCase("UnityEditor", "UnityEditor.EditorApplication", "ExecuteMenuItem")]
        [TestCase("UnityEditor", "UnityEditor.EditorApplication", "set_isPlaying")]
        [TestCase("UnityEditor", "UnityEditor.EditorPrefs", "SetInt")]
        [TestCase("UnityEditor", "UnityEditor.AssetDatabase", "Refresh")]
        [TestCase("UnityEngine", "UnityEngine.Debug", "Log")]
        [TestCase("UnityEditorInternal", "UnityEditorInternal.InternalEditorUtility", "RequestScriptReload")]
        [TestCase("UnityEngine.SceneManagement", "UnityEngine.SceneManagement.SceneManager", "LoadScene")]
        public void FrameworkStatics_OutsideAllowList_NeedConfirm(string ns, string type, string member)
        {
            Assert.AreEqual(StaticCallRisk.NeedsConfirm, StaticCallPolicy.Classify(ns, type, member));
        }

        [TestCase("System.IO", "System.IO.File", "Exists")]
        [TestCase("System.IO", "System.IO.Directory", "Exists")]
        [TestCase("System.IO", "System.IO.Path", "Combine")]
        [TestCase("System", "System.Math", "Max")]
        [TestCase("System", "System.String", "Format")]
        [TestCase("UnityEngine", "UnityEngine.Mathf", "Clamp")]
        [TestCase("UnityEngine", "UnityEngine.Vector3", "Distance")]
        [TestCase("UnityEditor", "UnityEditor.AssetDatabase", "GetAssetPath")]
        [TestCase("UnityEditor", "UnityEditor.AssetDatabase", "FindAssets")]
        [TestCase("UnityEngine", "UnityEngine.JsonUtility", "ToJson")]
        [TestCase("UnityEngine", "UnityEngine.Application", "get_unityVersion")]
        [TestCase("UnityEditor", "UnityEditor.EditorPrefs", "GetInt")]
        [TestCase("UnityMCP.Tests", "UnityMCP.Tests.SafetyStatics", "Twice")]
        [TestCase(null, "GlobalHelper", "Delete")]
        [TestCase("Unity.Collections", "Unity.Collections.Something", "Run")]
        public void SafeOrProjectStatics_AreFree(string ns, string type, string member)
        {
            Assert.AreEqual(StaticCallRisk.Free, StaticCallPolicy.Classify(ns, type, member));
        }

        [Test]
        public void AllowListedTypes_StillGateSettersAndExceptions()
        {
            Assert.IsFalse(StaticCallPolicy.IsAllowListed("UnityEngine.Application", "set_targetFrameRate"));
            Assert.IsTrue(StaticCallPolicy.IsAllowListed("UnityEngine.Application", "get_targetFrameRate"));
            Assert.IsFalse(StaticCallPolicy.IsAllowListed("System.IO.Path", "GetTempFileName"));
            Assert.IsFalse(StaticCallPolicy.IsAllowListed("UnityEditor.AssetDatabase", "get_something"), "only listed AssetDatabase lookups are free");
        }

        [Test]
        public void Classify_RealMethods()
        {
            Assert.AreEqual(StaticCallRisk.Blocked, StaticCallPolicy.Classify(typeof(EditorPrefs).GetMethod("DeleteAll", Type.EmptyTypes)));
            Assert.AreEqual(StaticCallRisk.Blocked, StaticCallPolicy.Classify(typeof(FileUtil).GetMethods().First(m => m.Name == "DeleteFileOrDirectory")));
            Assert.AreEqual(StaticCallRisk.Blocked, StaticCallPolicy.Classify(typeof(File).GetMethod("Delete", new[] { typeof(string) })));
            Assert.AreEqual(StaticCallRisk.NeedsConfirm, StaticCallPolicy.Classify(typeof(Path).GetMethod("GetTempFileName", Type.EmptyTypes)));
            Assert.AreEqual(StaticCallRisk.Free, StaticCallPolicy.Classify(typeof(File).GetMethod("Exists", new[] { typeof(string) })));
            Assert.AreEqual(StaticCallRisk.Free, StaticCallPolicy.Classify(typeof(int).GetMethod("Parse", new[] { typeof(string) })));
            Assert.AreEqual(StaticCallRisk.Free, StaticCallPolicy.Classify(typeof(SafetyStatics).GetMethod("Twice")));
            // Instance methods are not covered by the static policy.
            Assert.AreEqual(StaticCallRisk.Free, StaticCallPolicy.Classify(typeof(GameObject).GetMethod("SetActive", new[] { typeof(bool) })));
        }

        [Test]
        public void FrameworkNamespace_Boundaries()
        {
            Assert.IsTrue(MemberPathResolver.IsFrameworkNamespace("System"));
            Assert.IsTrue(MemberPathResolver.IsFrameworkNamespace("System.IO"));
            Assert.IsTrue(MemberPathResolver.IsFrameworkNamespace("UnityEditorInternal"));
            Assert.IsTrue(MemberPathResolver.IsFrameworkNamespace("UnityEngine.Rendering"));
            Assert.IsFalse(MemberPathResolver.IsFrameworkNamespace("SystemShock.Gameplay"));
            Assert.IsFalse(MemberPathResolver.IsFrameworkNamespace("MyGame"));
            Assert.IsFalse(MemberPathResolver.IsFrameworkNamespace(null));
        }
    }

    public class InvokeMemberSafetyTests
    {
        private string _tempFile;

        [SetUp]
        public void SetUp()
        {
            _tempFile = Path.Combine(Path.GetTempPath(), "mcp-refl-safety-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(_tempFile, "keep me");
            SafetyStatics.Calls = 0;
        }

        [TearDown]
        public void TearDown()
        {
            try { if (File.Exists(_tempFile)) File.Delete(_tempFile); } catch { /* best effort */ }
        }

        private static Dictionary<string, object> Invoke(params (string key, object value)[] entries)
        {
            var d = new Dictionary<string, object>();
            foreach (var (k, v) in entries) d[k] = v;
            return (Dictionary<string, object>)ToolRegistry.Execute("invoke_member", d);
        }

        private static string Dump(Dictionary<string, object> r) => MiniJSON.Serialize(r);

        [Test]
        public void BlockedStatic_IsRefused_EvenWithConfirm_AndNeverRuns()
        {
            var r = Invoke(("action", "call"), ("type", "System.IO.File"), ("member", "Delete"),
                ("args", new List<object> { _tempFile }), ("confirm", true));
            Assert.AreEqual(ToolErrorCodes.NotSupported, r["code"], Dump(r));
            Assert.AreEqual(true, r["destructive"]);
            Assert.AreEqual(true, r["blocked"]);
            StringAssert.Contains("destructive", (string)r["error"]);
            StringAssert.Contains("confirm:true does NOT unlock", (string)r["error"]);
            Assert.IsTrue(File.Exists(_tempFile), "the deny-listed call must not have run");

            var dry = Invoke(("action", "call"), ("type", "System.IO.File"), ("member", "Delete"),
                ("args", new List<object> { _tempFile }), ("dryRun", true));
            Assert.AreEqual(ToolErrorCodes.NotSupported, dry["code"], Dump(dry));
            Assert.IsTrue(File.Exists(_tempFile));
        }

        [Test]
        public void FrameworkStatic_NeedsConfirm_DryRunDoesNot()
        {
            var refused = Invoke(("action", "call"), ("type", "System.IO.Path"), ("member", "GetTempFileName"));
            Assert.AreEqual(ToolErrorCodes.ConfirmRequired, refused["code"], Dump(refused));
            Assert.IsTrue(refused.ContainsKey("reason"));

            var dry = Invoke(("action", "call"), ("type", "System.IO.Path"), ("member", "GetTempFileName"), ("dryRun", true));
            Assert.AreEqual(true, dry["dryRun"], Dump(dry));
            Assert.AreEqual(true, dry["requiresConfirm"]);

            var logRefused = Invoke(("action", "call"), ("type", "UnityEngine.Debug"), ("member", "Log"), ("args", new List<object> { "mcp safety" }));
            Assert.AreEqual(ToolErrorCodes.ConfirmRequired, logRefused["code"], Dump(logRefused));
            var logged = Invoke(("action", "call"), ("type", "UnityEngine.Debug"), ("member", "Log"), ("args", new List<object> { "mcp safety" }), ("confirm", true));
            Assert.AreEqual(true, logged["success"], Dump(logged));
        }

        [Test]
        public void AllowListedFrameworkStatic_AndProjectStatic_RunWithoutConfirm()
        {
            var exists = Invoke(("action", "call"), ("type", "System.IO.File"), ("member", "Exists"), ("args", new List<object> { _tempFile }));
            Assert.AreEqual(true, exists["success"], Dump(exists));
            Assert.AreEqual(true, exists["result"]);

            var twice = Invoke(("action", "call"), ("type", "UnityMCP.Tests.SafetyStatics"), ("member", "Twice"), ("args", new List<object> { 21L }));
            Assert.AreEqual(42L, twice["result"], Dump(twice));
            Assert.AreEqual(1, SafetyStatics.Calls);
        }

        [Test]
        public void StaticFrameworkSetValue_NeedsConfirm()
        {
            var current = Time.timeScale;
            var refused = Invoke(("action", "set_value"), ("type", "UnityEngine.Time"), ("path", "timeScale"), ("value", (double)current));
            Assert.AreEqual(ToolErrorCodes.ConfirmRequired, refused["code"], Dump(refused));

            var dry = Invoke(("action", "set_value"), ("type", "UnityEngine.Time"), ("path", "timeScale"), ("value", (double)current), ("dryRun", true));
            Assert.AreEqual(true, dry["dryRun"], Dump(dry));
            Assert.AreEqual(true, dry["requiresConfirm"]);

            var applied = Invoke(("action", "set_value"), ("type", "UnityEngine.Time"), ("path", "timeScale"), ("value", (double)current), ("confirm", true));
            Assert.AreEqual(true, applied["success"], Dump(applied));
            Assert.AreEqual(current, Time.timeScale);
        }
    }

    public class InstancingGetterTests
    {
        private const string RendererName = "McpSafetyRenderer";
        private const string ProbeName = "McpSafetyGetterProbe";
        private GameObject _go;
        private GameObject _probeGo;
        private MeshRenderer _renderer;
        private MeshFilter _filter;
        private BoxCollider _collider;
        private Material _material;
        private Mesh _mesh;
        private SafetyGetterProbe _probe;

        [SetUp]
        public void SetUp()
        {
            _go = new GameObject(RendererName);
            _filter = _go.AddComponent<MeshFilter>();
            _renderer = _go.AddComponent<MeshRenderer>();
            _collider = _go.AddComponent<BoxCollider>();
            _material = new Material(Shader.Find("Sprites/Default") ?? Shader.Find("Hidden/InternalErrorShader")) { name = "McpSafetyMaterial" };
            _mesh = new Mesh { name = "McpSafetyMesh" };
            _renderer.sharedMaterial = _material;
            _filter.sharedMesh = _mesh;

            _probeGo = new GameObject(ProbeName);
            _probe = _probeGo.AddComponent<SafetyGetterProbe>();
            SafetyGetterProbe.GetterCalls = 0;
        }

        [TearDown]
        public void TearDown()
        {
            if (_go != null) UnityEngine.Object.DestroyImmediate(_go);
            if (_probeGo != null) UnityEngine.Object.DestroyImmediate(_probeGo);
            if (_material != null) UnityEngine.Object.DestroyImmediate(_material);
            if (_mesh != null) UnityEngine.Object.DestroyImmediate(_mesh);
        }

        private static Dictionary<string, object> Exec(string tool, params (string key, object value)[] entries)
        {
            var d = new Dictionary<string, object>();
            foreach (var (k, v) in entries) d[k] = v;
            return (Dictionary<string, object>)ToolRegistry.Execute(tool, d);
        }

        private static string Dump(Dictionary<string, object> r) => MiniJSON.Serialize(r);

        private static int MaterialCount() => Resources.FindObjectsOfTypeAll<Material>().Length;
        private static int MeshCount() => Resources.FindObjectsOfTypeAll<Mesh>().Length;

        [Test]
        public void SharedCounterpartTable()
        {
            Assert.AreEqual("sharedMaterial", MemberPathResolver.SharedCounterpartName("UnityEngine.Renderer", "material"));
            Assert.AreEqual("sharedMaterials", MemberPathResolver.SharedCounterpartName("UnityEngine.Renderer", "materials"));
            Assert.AreEqual("sharedMesh", MemberPathResolver.SharedCounterpartName("UnityEngine.MeshFilter", "mesh"));
            Assert.AreEqual("sharedMaterial", MemberPathResolver.SharedCounterpartName("UnityEngine.Collider", "material"));
            Assert.IsNull(MemberPathResolver.SharedCounterpartName("UnityEngine.Renderer", "enabled"));
            Assert.IsNull(MemberPathResolver.SharedCounterpartName("MyGame.Renderer", "material"));
            Assert.AreEqual("sharedMaterial", MemberPathResolver.SharedCounterpartName(typeof(Renderer).FullName, "material"));
            Assert.IsNotNull(MemberPathResolver.SharedCounterpart(typeof(Renderer).GetProperty("material")));
            Assert.IsNotNull(MemberPathResolver.SharedCounterpart(typeof(MeshFilter).GetProperty("mesh")));
            Assert.IsNotNull(MemberPathResolver.SharedCounterpart(typeof(Collider).GetProperty("material")));
        }

        [Test]
        public void Resolver_MapsMaterialToShared_InEditMode()
        {
            Assume.That(!Application.isPlaying);
            var before = MaterialCount();
            var r = MemberPathResolver.Resolve(_renderer, null, "material");
            Assert.IsTrue(r.Ok, r.Error);
            Assert.AreSame(_material, r.Value);
            Assert.AreEqual("material", r.Steps[0].MappedFrom);
            Assert.AreEqual(1, r.Mappings.Count);
            StringAssert.Contains("sharedMaterial", r.Mappings[0]);
            Assert.AreSame(_material, _renderer.sharedMaterial);
            Assert.AreEqual(before, MaterialCount(), "no Material may be instantiated");
        }

        [Test]
        public void GetValue_Material_ReadsSharedMaterial_NoInstance()
        {
            Assume.That(!Application.isPlaying);
            var before = MaterialCount();
            var r = Exec("reflect", ("action", "get_value"), ("target", "/" + RendererName), ("component", "MeshRenderer"),
                ("paths", new List<object> { "material", "materials", "material.name" }));
            Assert.IsFalse(r.ContainsKey("error"), Dump(r));
            var values = ((List<object>)r["values"]).Cast<Dictionary<string, object>>().ToList();

            var handle = (Dictionary<string, object>)values[0]["value"];
            Assert.AreEqual(Convert.ToInt64(ToolRegistry.GetObjectId(_material)), Convert.ToInt64(handle["instanceId"]), Dump(r));
            Assert.IsTrue(values[0].ContainsKey("mappedTo"), Dump(r));
            StringAssert.Contains("sharedMaterial", (string)values[0]["note"]);
            Assert.IsTrue(values[1].ContainsKey("mappedTo"), Dump(r));
            Assert.AreEqual("McpSafetyMaterial", values[2]["value"]);

            Assert.AreSame(_material, _renderer.sharedMaterial, "the renderer must still reference the original material");
            Assert.AreEqual(before, MaterialCount(), "reading .material must not clone the material");
        }

        [Test]
        public void GetValue_MeshAndColliderMaterial_AreMapped()
        {
            Assume.That(!Application.isPlaying);
            var meshes = MeshCount();
            var mesh = Exec("reflect", ("action", "get_value"), ("target", "/" + RendererName), ("component", "MeshFilter"), ("path", "mesh"));
            var meshEntry = (Dictionary<string, object>)((List<object>)mesh["values"])[0];
            Assert.IsTrue(meshEntry.ContainsKey("mappedTo"), Dump(mesh));
            Assert.AreEqual(Convert.ToInt64(ToolRegistry.GetObjectId(_mesh)), Convert.ToInt64(((Dictionary<string, object>)meshEntry["value"])["instanceId"]));
            Assert.AreSame(_mesh, _filter.sharedMesh);
            Assert.AreEqual(meshes, MeshCount(), "reading .mesh must not clone the mesh");

            var col = Exec("reflect", ("action", "get_value"), ("target", "/" + RendererName), ("component", "BoxCollider"), ("path", "material"));
            var colEntry = (Dictionary<string, object>)((List<object>)col["values"])[0];
            Assert.IsTrue(colEntry.ContainsKey("mappedTo"), Dump(col));
            Assert.IsNull(_collider.sharedMaterial, "reading Collider.material must not create/assign a physics material");
        }

        [Test]
        public void SetValue_ThroughInstancingGetter_IsRefused_DryRunToo()
        {
            Assume.That(!Application.isPlaying);
            var before = MaterialCount();
            foreach (var dry in new[] { true, false })
            {
                var r = Exec("invoke_member", ("action", "set_value"), ("target", "/" + RendererName), ("component", "MeshRenderer"),
                    ("path", "material.color"), ("value", new Dictionary<string, object> { { "r", 1.0 }, { "g", 0.0 }, { "b", 0.0 }, { "a", 1.0 } }), ("dryRun", dry));
                Assert.AreEqual(ToolErrorCodes.InvalidArgs, r["code"], Dump(r));
                Assert.AreEqual("instancing_getter", r["reason"]);
                Assert.AreEqual("sharedMaterial.color", r["didYouMean"]);
            }
            Assert.AreSame(_material, _renderer.sharedMaterial);
            Assert.AreEqual(before, MaterialCount(), "set_value must not clone the material");

            var shared = Exec("invoke_member", ("action", "set_value"), ("target", "/" + RendererName), ("component", "MeshRenderer"),
                ("path", "sharedMaterial.name"), ("value", "Renamed"), ("dryRun", true));
            Assert.AreEqual(true, shared["dryRun"], Dump(shared));
            Assert.AreEqual("McpSafetyMaterial", shared["previous"]);
            Assert.AreEqual("McpSafetyMaterial", _material.name);
        }

        [Test]
        public void SetValue_DryRun_RunsNoProjectGetters()
        {
            var nested = Exec("invoke_member", ("action", "set_value"), ("target", "/" + ProbeName), ("component", "SafetyGetterProbe"),
                ("path", "Boxed.value"), ("value", 7L), ("dryRun", true));
            Assert.AreEqual(true, nested["dryRun"], Dump(nested));
            Assert.AreEqual(false, nested["evaluated"]);
            Assert.IsTrue(nested.ContainsKey("previewNote"));
            Assert.AreEqual(0, SafetyGetterProbe.GetterCalls, "dryRun must not invoke the Boxed getter");
            Assert.AreEqual(1, _probe.RawBoxValue);

            var last = Exec("invoke_member", ("action", "set_value"), ("target", "/" + ProbeName), ("component", "SafetyGetterProbe"),
                ("path", "Level"), ("value", 5L), ("dryRun", true));
            Assert.AreEqual(true, last["dryRun"], Dump(last));
            Assert.IsTrue(last.ContainsKey("previousNotRead"), Dump(last));
            Assert.AreEqual(0, SafetyGetterProbe.GetterCalls, "dryRun must not invoke the Level getter");
            Assert.AreEqual(3, _probe.RawLevel);

            var applied = Exec("invoke_member", ("action", "set_value"), ("target", "/" + ProbeName), ("component", "SafetyGetterProbe"),
                ("path", "Boxed.value"), ("value", 7L));
            Assert.AreEqual(true, applied["success"], Dump(applied));
            Assert.AreEqual(7, _probe.RawBoxValue);
        }
    }
}

#endif
