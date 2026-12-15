// VfxGraphToolsTests — manage_vfx_graph. With com.unity.visualeffectgraph:
// create_asset from a template (overwrite gate, did-you-mean), instantiate,
// get_info, exposed properties listed straight after create_asset (from the
// graph model — no compile, no active SRP needed), set → get round trips for a
// plain Vector3 and a struct (AABox) parameter (persisted component override,
// one Undo step, reset), events and playback. Without it: NOT_SUPPORTED.
// The exposed-parameter model (tree, lookup, struct flattening, default
// parsing) is tested on synthetic data either way.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;
using UnityEngine.TestTools;
#if UNITY_MCP_HAS_VFXGRAPH
using UnityEngine.VFX;
#endif

using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class VfxGraphToolsTests
    {
        private static Dictionary<string, object> Vfx(params (string, object)[] args) => Exec("manage_vfx_graph", args);

        // ── exposed-parameter model (pure) ────────────────────────────

        private static void AssertVec(List<object> v, float x, float y, float z, string message = null)
        {
            Assert.IsNotNull(v, message);
            Assert.AreEqual(3, v.Count, message);
            Assert.AreEqual(x, (double)v[0], 1e-4, message);
            Assert.AreEqual(y, (double)v[1], 1e-4, message);
            Assert.AreEqual(z, (double)v[2], 1e-4, message);
        }

        private static VfxExposedParameters.RawInfo Info(string name, string path, string realType, string sheet, int desc = 0, string def = null, int space = -1, bool spaceable = false) =>
            new VfxExposedParameters.RawInfo
            {
                name = name, path = path, realType = realType, sheetType = sheet, descendantCount = desc, defaultJson = def,
                space = space, spaceable = spaceable, min = float.NegativeInfinity, max = float.PositiveInfinity
            };

        /// <summary>Spawn Rate (float) · category Shape: Bounds (AABox) · Cone (TCone with a nested Transform).</summary>
        private static List<VfxParam> SampleTree() => VfxExposedParameters.BuildTree(new List<VfxExposedParameters.RawInfo>
        {
            Info("Spawn Rate", "Spawn Rate", "Single", "m_Float", def: "32"),
            Info("Shape", null, "", ""),
            Info("Bounds", "", "AABox", "", desc: 2, space: 0, spaceable: true),
            Info("center", "Bounds_center", "Vector3", "m_Vector3f", def: "{\"x\":0.0,\"y\":1.0,\"z\":0.0}"),
            Info("size", "Bounds_size", "Vector3", "m_Vector3f", def: "{\"x\":2.0,\"y\":3.0,\"z\":2.0}"),
            Info("Cone", "", "TCone", "", desc: 4, space: 1, spaceable: true),
            Info("transform", "Cone_transform", "Transform", "", desc: 3),
            Info("position", "Cone_transform_position", "Vector3", "m_Vector3f"),
            Info("angles", "Cone_transform_angles", "Vector3", "m_Vector3f"),
            Info("scale", "Cone_transform_scale", "Vector3", "m_Vector3f"),
            Info("baseRadius", "Cone_baseRadius", "Single", "m_Float", def: "0.5"),
            Info("topRadius", "Cone_topRadius", "Single", "m_Float", def: "0"),
            Info("height", "Cone_height", "Single", "m_Float", def: "1"),
            Info("Start", "", "Position", "", desc: 1, space: 0, spaceable: true),
            Info("position", "Start_position", "Vector3", "m_Vector3f"),
        });

        [Test]
        public void ParameterTree_NestsStructsAndCategories()
        {
            var roots = SampleTree();
            CollectionAssert.AreEqual(new[] { "Spawn Rate", "Bounds", "Cone", "Start" }, roots.Select(r => r.Name).ToArray());
            Assert.IsNull(roots[0].Category);
            Assert.AreEqual("Shape", roots[1].Category);
            Assert.AreEqual("Shape", roots[2].Category);
            Assert.AreEqual("Bounds", roots[1].Path);
            CollectionAssert.AreEqual(new[] { "Bounds_center", "Bounds_size" }, roots[1].Leaves().Select(l => l.Path).ToArray());
            CollectionAssert.AreEqual(new[] { "Cone_transform_position", "Cone_transform_angles", "Cone_transform_scale", "Cone_baseRadius", "Cone_topRadius", "Cone_height" },
                roots[2].Leaves().Select(l => l.Path).ToArray());
            Assert.AreEqual("float", VfxExposedParameters.FriendlyType(roots[0].RealType));
            Assert.AreEqual("AABox", VfxExposedParameters.FriendlyType(roots[1].RealType));
            Assert.AreEqual("World", VfxExposedParameters.SpaceName(roots[2].Space));
        }

        [Test]
        public void ParameterLookup_ExactDottedCaseInsensitiveAndDidYouMean()
        {
            var roots = SampleTree();
            Assert.AreEqual("Bounds", VfxExposedParameters.Find(roots, "Bounds", out _).Path);
            Assert.AreEqual("Bounds_size", VfxExposedParameters.Find(roots, "Bounds_size", out _).Path);
            Assert.AreEqual("Bounds_size", VfxExposedParameters.Find(roots, "Bounds.size", out _).Path);
            Assert.AreEqual("Cone_transform", VfxExposedParameters.Find(roots, "cone.transform", out _).Path);
            Assert.AreEqual("Spawn Rate", VfxExposedParameters.Find(roots, "spawn rate", out _).Path);
            Assert.IsNull(VfxExposedParameters.Find(roots, "Bounds_sise", out var guess));
            Assert.AreEqual("Bounds_size", guess);
            CollectionAssert.IsSubsetOf(new[] { "Spawn Rate", "Bounds", "Bounds_center", "Cone_transform_scale" }, VfxExposedParameters.Keys(roots));
        }

        [Test]
        public void StructValues_FlattenToLeaves()
        {
            var roots = SampleTree();
            var leaves = new List<KeyValuePair<VfxParam, object>>();
            Assert.IsTrue(VfxExposedParameters.TryFlatten(roots[1], D(("center", L(1.0, 2.0, 3.0)), ("Size", L(4.0, 5.0, 6.0))), leaves, out var error), error);
            CollectionAssert.AreEqual(new[] { "Bounds_center", "Bounds_size" }, leaves.Select(l => l.Key.Path).ToArray());

            leaves.Clear();
            Assert.IsTrue(VfxExposedParameters.TryFlatten(roots[2], D(("transform", D(("scale", L(2.0, 2.0, 2.0)))), ("height", 3.0)), leaves, out error), error);
            CollectionAssert.AreEqual(new[] { "Cone_transform_scale", "Cone_height" }, leaves.Select(l => l.Key.Path).ToArray());

            leaves.Clear();
            Assert.IsTrue(VfxExposedParameters.TryFlatten(roots[3], L(1.0, 2.0, 3.0), leaves, out error), "a single-field struct takes the field value directly: " + error);
            Assert.AreEqual("Start_position", leaves.Single().Key.Path);

            Assert.IsFalse(VfxExposedParameters.TryFlatten(roots[1], D(("cetner", L(1.0, 2.0, 3.0))), new List<KeyValuePair<VfxParam, object>>(), out error));
            StringAssert.Contains("did you mean 'center'", error);
            Assert.IsFalse(VfxExposedParameters.TryFlatten(roots[1], L(1.0, 2.0, 3.0), new List<KeyValuePair<VfxParam, object>>(), out error));
            StringAssert.Contains("center:[x,y,z]", error);
        }

        [Test]
        public void SerializedDefaults_Parse()
        {
            Assert.AreEqual(0.5, VfxExposedParameters.ParseDefault("m_Float", "Single", "0.5"));
            Assert.AreEqual(3L, VfxExposedParameters.ParseDefault("m_Int", "Int32", "3"));
            Assert.AreEqual(true, VfxExposedParameters.ParseDefault("m_Bool", "Boolean", "True"));
            AssertVec((List<object>)VfxExposedParameters.ParseDefault("m_Vector3f", "Vector3", "{\"x\":-0.06068992614746094,\"y\":4.2447285652160648,\"z\":0.0}"), -0.06069f, 4.24473f, 0f);
            var color = (List<object>)VfxExposedParameters.ParseDefault("m_Vector4f", "Color", "{\"r\":1.0,\"g\":0.5,\"b\":0.0,\"a\":1.0}");
            Assert.AreEqual(4, color.Count);
            Assert.AreEqual(0.5, (double)color[1], 1e-6);
            var g = (Dictionary<string, object>)VfxExposedParameters.ParseDefault("m_Gradient", "Gradient",
                "{\"colorKeys\":[{\"color\":{\"r\":1.0,\"g\":0.0,\"b\":0.0,\"a\":1.0},\"time\":0.0},{\"color\":{\"r\":0.0,\"g\":0.0,\"b\":1.0,\"a\":1.0},\"time\":1.0}],\"alphaKeys\":[{\"alpha\":1.0,\"time\":0.0},{\"alpha\":0.0,\"time\":1.0}],\"gradientMode\":0}");
            Assert.AreEqual(2, ((List<object>)g["colorKeys"]).Count);
            var c = (Dictionary<string, object>)VfxExposedParameters.ParseDefault("m_AnimationCurve", "AnimationCurve",
                "{\"frames\":[{\"time\":0.0,\"value\":1.0,\"inTangent\":0.0,\"outTangent\":0.0,\"tangentMode\":0},{\"time\":1.0,\"value\":0.0,\"inTangent\":0.0,\"outTangent\":0.0,\"tangentMode\":0}],\"preWrapMode\":8,\"postWrapMode\":8,\"version\":1}");
            Assert.AreEqual(2, ((List<object>)c["keys"]).Count);
            Assert.IsNull(VfxExposedParameters.ParseDefault("m_NamedObject", "Texture2D", ""));
        }

#if UNITY_MCP_HAS_VFXGRAPH
        private readonly List<GameObject> _objects = new List<GameObject>();

        [SetUp]
        public void SetUp() => EnsureRoot();

        [TearDown]
        public void TearDown()
        {
            LogAssert.ignoreFailingMessages = false;
            foreach (var go in _objects)
                if (go != null) Object.DestroyImmediate(go);
            _objects.Clear();
            AssetDatabase.DeleteAsset(Root);
        }

        private const string SamplesRoot = "Packages/com.unity.visualeffectgraph/Samples~";

        /// <summary>Both supported package generations ship a real exposed AABox sample.</summary>
        private static (string path, string name, Vector3 center, Vector3 size) StructFixture()
        {
            var gizmo = SamplesRoot + "/VFXLearningTemplates/VFX/BoundsGizmo.vfx";
            if (File.Exists(Path.GetFullPath(gizmo)))
                return (gizmo, "New Axis Aligned Box", new Vector3(-0.06069f, 4.24473f, 0f), new Vector3(1.2f, 2.58741f, 1.2f));
            var smoke = SamplesRoot + "/VFXGraphAdditions/VFX/Smoke.vfx";
            Assert.IsTrue(File.Exists(Path.GetFullPath(smoke)), "The installed package must ship a supported AABox fixture: " + gizmo + " or " + smoke);
            return (smoke, "Bounds", new Vector3(0f, 1f, 0f), new Vector3(2f, 3f, 2f));
        }

        private static string LoopTemplate()
        {
            var templates = Vfx(("action", "list_templates"));
            AssertOk(templates);
            var names = ((List<object>)templates["templates"]).Cast<Dictionary<string, object>>().Select(t => VfxGraphTools.TemplateKey((string)t["name"])).ToList();
            var loop = names.FirstOrDefault(n => n == "Simple_Loop") ?? names.FirstOrDefault(n => n == "SimpleParticleSystem");
            Assert.IsNotNull(loop, "The installed VFX package must ship its basic particle-loop template.");
            return loop;
        }

        // A root-level plain Vector3 in a .vfx's serialized m_ParameterInfo (path == name).
        private static readonly Regex RootVector3 = new Regex(@"\n  - name: ([^\r\n]+)\r?\n    path: \1\r?\n(?:    [^\r\n]*\r?\n)*?    realType: Vector3\r?\n");

        /// <summary>The smallest package sample graph exposing a plain Vector3 (asserted to exist: the package ships several).</summary>
        private static (string path, string name) Vector3Fixture()
        {
            var root = Path.GetFullPath(SamplesRoot);
            Assert.IsTrue(Directory.Exists(root), "com.unity.visualeffectgraph ships its Samples~ folder: " + root);
            foreach (var file in Directory.GetFiles(root, "*.vfx", SearchOption.AllDirectories).OrderBy(f => new FileInfo(f).Length).ThenBy(f => f, System.StringComparer.Ordinal))
            {
                var m = RootVector3.Match(File.ReadAllText(file));
                if (m.Success) return (SamplesRoot + "/" + file.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/'), m.Groups[1].Value.Trim());
            }
            Assert.Fail("No VFX package sample graph exposes a plain Vector3 under " + root);
            return (null, null);
        }

        private GameObject Track(Dictionary<string, object> r)
        {
            AssertOk(r);
            var go = ObjectRefResolver.FindByHierarchyPath((string)((Dictionary<string, object>)r["object"])["hierarchyPath"]);
            Assert.IsNotNull(go);
            _objects.Add(go);
            return go;
        }

        private static List<Dictionary<string, object>> ExposedOf(Dictionary<string, object> r) =>
            ((List<object>)r["exposed"]).Cast<Dictionary<string, object>>().ToList();

        private static Dictionary<string, object> Entry(Dictionary<string, object> r, string name)
        {
            var e = ExposedOf(r).FirstOrDefault(x => (string)x["name"] == name);
            Assert.IsNotNull(e, $"'{name}' listed: " + MiniJSON.Serialize(r));
            return e;
        }

        /// <summary>The component's serialized override for a property-sheet entry (null when absent / not overridden).</summary>
        private static Vector3? SheetOverride(VisualEffect vfx, string name)
        {
            var so = new SerializedObject(vfx);
            var arr = so.FindProperty("m_PropertySheet.m_Vector3f.m_Array");
            for (var i = 0; i < arr.arraySize; i++)
            {
                var e = arr.GetArrayElementAtIndex(i);
                if (e.FindPropertyRelative("m_Name").stringValue != name) continue;
                return e.FindPropertyRelative("m_Overridden").boolValue ? e.FindPropertyRelative("m_Value").vector3Value : (Vector3?)null;
            }
            return null;
        }

        [Test]
        public void Status_AndTemplates()
        {
            var s = Vfx(("action", "status"));
            AssertOk(s);
            Assert.AreEqual(true, s["installed"]);
            var t = Vfx(("action", "list_templates"));
            var names = ((List<object>)t["templates"]).Cast<Dictionary<string, object>>().Select(x => (string)x["name"]).ToList();
            CollectionAssert.Contains(names.Select(VfxGraphTools.TemplateKey).ToList(), LoopTemplate(), "VFX 14 uses SimpleParticleSystem; VFX 17 uses Simple_Loop, sometimes numbered.");
            Assert.AreEqual(LoopTemplate(), t["default"], "The advertised default must exist in the installed package.");
        }

        [Test]
        public void CreateAsset_Instantiate_Info_Playback()
        {
            var path = Root + "/Loop.vfx";
            var template = LoopTemplate();
            var c = Vfx(("action", "create_asset"), ("path", path), ("template", template));
            AssertOk(c);
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<VisualEffectAsset>(path));

            var defaultPath = Root + "/Default.vfx";
            var defaultCreated = Vfx(("action", "create_asset"), ("path", defaultPath));
            AssertOk(defaultCreated);
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<VisualEffectAsset>(defaultPath));
            Assert.AreEqual(template, VfxGraphTools.TemplateKey(Path.GetFileNameWithoutExtension((string)defaultCreated["template"])));
            var blankPath = Root + "/BlankDefault.vfx";
            var blankPreview = Vfx(("action", "create_asset"), ("path", blankPath), ("template", " "), ("dryRun", true));
            AssertOk(blankPreview);
            Assert.AreEqual(true, blankPreview["dryRun"]);
            Assert.AreEqual(template, VfxGraphTools.TemplateKey(Path.GetFileNameWithoutExtension((string)blankPreview["template"])));
            Assert.IsFalse(File.Exists(blankPath), "Blank-template dryRun must select the installed default without writing.");

            AssertError(Vfx(("action", "create_asset"), ("path", path)), "INVALID_ARGS");
            AssertError(Vfx(("action", "create_asset"), ("path", path), ("overwrite", true)), "CONFIRM_REQUIRED");
            var badTemplate = Vfx(("action", "create_asset"), ("path", Root + "/X.vfx"), ("template", template.Substring(0, template.Length - 1)));
            AssertError(badTemplate, "INVALID_ARGS");
            Assert.AreEqual(template, VfxGraphTools.TemplateKey((string)badTemplate["didYouMean"]));
            AssertOk(Vfx(("action", "create_asset"), ("path", Root + "/Empty.vfx"), ("template", "empty")));

            var go = Track(Vfx(("action", "instantiate"), ("asset", path), ("name", "LoopFx"), ("position", L(1.0, 2.0, 3.0))));
            var vfx = go.GetComponent<VisualEffect>();
            Assert.IsNotNull(vfx);
            Assert.AreEqual(new Vector3(1, 2, 3), go.transform.position);

            var info = Vfx(("action", "get_info"), ("target", "/LoopFx"));
            AssertOk(info);
            Assert.AreEqual(path, info["asset"]);
            Assert.IsTrue(info.ContainsKey("particleSystems"));

            foreach (var a in new[] { "play", "pause", "stop", "reinit" })
                AssertOk(Vfx(("action", a), ("target", "/LoopFx")));
            AssertOk(Vfx(("action", "simulate"), ("target", "/LoopFx"), ("time", 0.5), ("steps", 5L)));
            AssertOk(Vfx(("action", "send_event"), ("target", "/LoopFx"), ("event", "OnPlay"), ("attributes", D(("position", L(0.0, 1.0, 0.0))))));

            var noExposed = Vfx(("action", "set_exposed"), ("target", "/LoopFx"), ("properties", D(("Rate", 3.0))));
            AssertError(noExposed, "INVALID_ARGS");

            var missing = Vfx(("action", "get_info"), ("target", "/NoSuchFx"));
            AssertError(missing, "OBJECT_NOT_FOUND");
        }

        [Test]
        public void ExposedProperties_SetGetRoundTrip_PersistAndUndo()
        {
            var (fixture, name) = Vector3Fixture();
            LogAssert.ignoreFailingMessages = true; // sample graphs may log missing-reference / shader warnings on import
            var path = Root + "/Exposed.vfx";
            var created = Vfx(("action", "create_asset"), ("path", path), ("template", fixture));
            AssertOk(created);
            Assert.AreEqual("Vector3", Entry(created, name)["type"], "create_asset lists the exposed parameters");

            var listed = Vfx(("action", "list_exposed"), ("asset", path));
            AssertOk(listed);
            var vec = Entry(listed, name);
            Assert.AreEqual("Vector3", vec["type"]);
            Assert.IsInstanceOf<List<object>>(vec["value"], "graph default listed");

            var go = Track(Vfx(("action", "instantiate"), ("asset", path), ("name", "ExposedFx")));
            var vfx = go.GetComponent<VisualEffect>();
            Undo.IncrementCurrentGroup();
            var set = Vfx(("action", "set_exposed"), ("target", "/ExposedFx"), ("properties", D((name, L(2.0, 3.0, 4.0)))));
            AssertOk(set);
            Assert.AreEqual(new Vector3(2, 3, 4), SheetOverride(vfx, name), "written as a serialized component override");
            if (vfx.HasVector3(name)) Assert.AreEqual(new Vector3(2, 3, 4), vfx.GetVector3(name), "the compiled runtime sees the override");

            var after = Vfx(("action", "list_exposed"), ("target", "/ExposedFx"));
            var entry = Entry(after, name);
            Assert.AreEqual(true, entry["overridden"]);
            AssertVec((List<object>)entry["value"], 2, 3, 4);

            var bad = Vfx(("action", "set_exposed"), ("target", "/ExposedFx"), ("properties", D((name + "x", 1.0))));
            AssertError(bad, "INVALID_ARGS");
            StringAssert.Contains($"did you mean '{name}'", (string)bad["error"]);

            Undo.PerformUndo();
            Assert.IsNull(SheetOverride(vfx, name), "one Ctrl+Z reverts the override");
            Assert.AreEqual(false, Entry(Vfx(("action", "list_exposed"), ("target", "/ExposedFx")), name)["overridden"]);

            AssertOk(Vfx(("action", "set_exposed"), ("target", "/ExposedFx"), ("properties", D((name, L(1.0, 1.0, 1.0))))));
            var reset = Vfx(("action", "reset_exposed"), ("target", "/ExposedFx"));
            AssertOk(reset);
            CollectionAssert.Contains((List<object>)reset["reset"], name);
            Assert.IsNull(SheetOverride(vfx, name));
        }

        [Test]
        public void StructExposed_AABox_ListSetResetUndo()
        {
            var (fixture, structName, defaultCenter, defaultSize) = StructFixture();
            LogAssert.ignoreFailingMessages = true;
            var path = Root + "/Bounds.vfx";
            AssertOk(Vfx(("action", "create_asset"), ("path", path), ("template", fixture)));

            var listed = Vfx(("action", "list_exposed"), ("asset", path));
            AssertOk(listed);
            Assert.AreEqual(1, ExposedOf(listed).Count(e => (string)e["name"] == structName && (string)e["type"] == "AABox"), MiniJSON.Serialize(listed));
            var box = Entry(listed, structName);
            Assert.AreEqual("AABox", box["type"]);
            var value = (Dictionary<string, object>)box["value"];
            AssertVec((List<object>)value["center"], defaultCenter.x, defaultCenter.y, defaultCenter.z, "default center");
            AssertVec((List<object>)value["size"], defaultSize.x, defaultSize.y, defaultSize.z, "default size");
            CollectionAssert.AreEqual(new[] { structName + "_center", structName + "_size" },
                ((List<object>)box["fields"]).Cast<Dictionary<string, object>>().Select(f => (string)f["name"]).ToArray());

            var go = Track(Vfx(("action", "instantiate"), ("asset", path), ("name", "BoundsFx")));
            var vfx = go.GetComponent<VisualEffect>();

            // Whole struct as {field: value}.
            Undo.IncrementCurrentGroup();
            var set = Vfx(("action", "set_exposed"), ("target", "/BoundsFx"), ("properties", D((structName, D(("center", L(1.0, 2.0, 3.0)), ("size", L(4.0, 5.0, 6.0)))))));
            AssertOk(set);
            Assert.AreEqual(2, ((List<object>)set["changes"]).Count);
            Assert.AreEqual(new Vector3(1, 2, 3), SheetOverride(vfx, structName + "_center"));
            Assert.AreEqual(new Vector3(4, 5, 6), SheetOverride(vfx, structName + "_size"));
            if (vfx.HasVector3(structName + "_center")) Assert.AreEqual(new Vector3(1, 2, 3), vfx.GetVector3(structName + "_center"));

            var after = Entry(Vfx(("action", "list_exposed"), ("target", "/BoundsFx")), structName);
            Assert.AreEqual(true, after["overridden"]);
            AssertVec((List<object>)((Dictionary<string, object>)after["value"])["size"], 4, 5, 6);
            AssertVec((List<object>)((Dictionary<string, object>)after["default"])["size"], defaultSize.x, defaultSize.y, defaultSize.z);

            // One field by flattened and by dotted name.
            AssertOk(Vfx(("action", "set_exposed"), ("target", "/BoundsFx"), ("properties", D((structName + "_size", L(7.0, 7.0, 7.0))))));
            Assert.AreEqual(new Vector3(7, 7, 7), SheetOverride(vfx, structName + "_size"));
            AssertOk(Vfx(("action", "set_exposed"), ("target", "/BoundsFx"), ("properties", D((structName + ".size", L(8.0, 8.0, 8.0)))), ("dryRun", true)));
            Assert.AreEqual(new Vector3(7, 7, 7), SheetOverride(vfx, structName + "_size"), "dryRun changes nothing");

            // Unknown field: did-you-mean, nothing changes.
            var bad = Vfx(("action", "set_exposed"), ("target", "/BoundsFx"), ("properties", D((structName, D(("sise", L(1.0, 1.0, 1.0)))))));
            AssertError(bad, "INVALID_ARGS");
            StringAssert.Contains("did you mean 'size'", (string)bad["error"]);
            var badName = Vfx(("action", "set_exposed"), ("target", "/BoundsFx"), ("properties", D((structName.Substring(0, structName.Length - 1), D(("size", L(1.0, 1.0, 1.0)))))));
            AssertError(badName, "INVALID_ARGS");
            StringAssert.Contains($"did you mean '{structName}'", (string)badName["error"]);
            Assert.AreEqual(new Vector3(7, 7, 7), SheetOverride(vfx, structName + "_size"));

            // Ctrl+Z reverts the last call (size back to 4,5,6).
            Undo.PerformUndo();
            Assert.AreEqual(new Vector3(4, 5, 6), SheetOverride(vfx, structName + "_size"));

            // reset by struct name clears every field.
            var reset = Vfx(("action", "reset_exposed"), ("target", "/BoundsFx"), ("names", L(structName)));
            AssertOk(reset);
            CollectionAssert.AreEquivalent(new[] { structName + "_center", structName + "_size" }, ((List<object>)reset["reset"]).Cast<string>().ToArray());
            Assert.IsNull(SheetOverride(vfx, structName + "_center"));
            Assert.AreEqual(false, Entry(Vfx(("action", "list_exposed"), ("target", "/BoundsFx")), structName)["overridden"]);
        }

        // ── review / QA regressions ──

        [Test]
        public void FreshSheetEntries_StartClean_ColorsOpaque_ObjectRefsTypeChecked()
        {
            var go = new GameObject("VfxSheetFix");
            _objects.Add(go);
            var vfx = go.AddComponent<VisualEffect>();
            var so = new SerializedObject(vfx);
            var arr = so.FindProperty("m_PropertySheet.m_Vector4f.m_Array");
            Assert.IsNotNull(arr);
            arr.arraySize = 1;
            var first = arr.GetArrayElementAtIndex(0);
            first.FindPropertyRelative("m_Name").stringValue = "Previous";
            first.FindPropertyRelative("m_Value").vector4Value = new Vector4(0.2f, 0.3f, 0.4f, 0f);
            first.FindPropertyRelative("m_Overridden").boolValue = true;

            // arraySize++ copies the previous entry — exactly what set_exposed does for a new override.
            arr.arraySize++;
            var fresh = arr.GetArrayElementAtIndex(1);
            VfxExposedParameters.ResetFreshEntry(fresh, "Color");
            Assert.AreEqual(new Vector4(0, 0, 0, 1), fresh.FindPropertyRelative("m_Value").vector4Value, "zeroed, alpha 1 for a Color");
            Assert.IsFalse(fresh.FindPropertyRelative("m_Overridden").boolValue);

            var leaf = new VfxParam { Name = "Tint", Path = "Tint", Sheet = "m_Vector4f", RealType = "Color" };
            Assert.IsTrue(VfxExposedParameters.TryConvertLeaf(leaf, L(1.0, 0.0, 0.0), out var converted, out _));
            Assert.IsTrue(SerializedEdit.TryAssign(fresh.FindPropertyRelative("m_Value"), converted, out var e));
            Assert.AreEqual(new Vector4(1, 0, 0, 1), fresh.FindPropertyRelative("m_Value").vector4Value, e ?? "a Color given as [r,g,b] stays opaque");

            arr.arraySize++;
            var vec = arr.GetArrayElementAtIndex(2);
            VfxExposedParameters.ResetFreshEntry(vec, "Vector4");
            Assert.AreEqual(Vector4.zero, vec.FindPropertyRelative("m_Value").vector4Value);

            var objects = so.FindProperty("m_PropertySheet.m_NamedObject.m_Array");
            Assert.IsNotNull(objects);
            objects.arraySize = 1;
            var objValue = objects.GetArrayElementAtIndex(0).FindPropertyRelative("m_Value");
            var mat = new Material(Shader.Find("Hidden/InternalErrorShader"));
            var tex = new Texture2D(2, 2);
            try
            {
                Assert.AreEqual(typeof(Texture2D), VfxExposedParameters.ObjectTypeFor("Texture2D"));
                Assert.AreEqual(typeof(Mesh), VfxExposedParameters.ObjectTypeFor("Mesh"));
                objValue.objectReferenceValue = mat;
                Assert.IsFalse(VfxExposedParameters.CheckObjectType(objValue, typeof(Texture2D), out var typeError), "a Material in a Texture2D parameter is refused");
                StringAssert.Contains("Texture2D", typeError);
                objValue.objectReferenceValue = tex;
                Assert.IsTrue(VfxExposedParameters.CheckObjectType(objValue, typeof(Texture2D), out _));
                Assert.IsTrue(VfxExposedParameters.CheckObjectType(objValue, typeof(Texture), out _), "base types accept subclasses");
            }
            finally
            {
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(tex);
            }
        }
#else
        [Test]
        public void WithoutPackage_IsNotSupported_WithInstallHint()
        {
            var r = Vfx(("action", "instantiate"), ("asset", "Assets/X.vfx"));
            AssertError(r, "NOT_SUPPORTED");
            StringAssert.Contains("manage_packages add com.unity.visualeffectgraph", (string)r["suggestion"]);
            var s = Vfx(("action", "status"));
            Assert.AreEqual(false, s["installed"]);
        }
#endif
    }
}

#endif
