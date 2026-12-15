// ShaderGraphToolsTests — manage_shader_graph through ToolRegistry.Execute.
// shader_info and create_material work for any shader (always tested); with
// Shader Graph installed every template must import as a Shader without
// errors, info must list the exposed properties created with the graph, and
// set_property_default must change only that default (verified through the
// regenerated shader). Plus pure ShaderGraphFile parsing/splicing tests.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;

using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class ShaderGraphToolsTests
    {
        private const string WorldRoot = "Assets/__UnityMcpTestsWorld";
        private readonly List<GameObject> _objects = new List<GameObject>();

        [SetUp]
        public void SetUp()
        {
            if (!AssetDatabase.IsValidFolder(WorldRoot)) AssetDatabase.CreateFolder("Assets", "__UnityMcpTestsWorld");
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _objects) if (go != null) Object.DestroyImmediate(go);
            _objects.Clear();
            AssetDatabase.DeleteAsset(WorldRoot);
        }

        private static Dictionary<string, object> SG(params (string key, object value)[] args) => Exec("manage_shader_graph", args);

        private static bool ShaderGraphInstalled =>
            ToolRegistry.LoadedAssemblies().Any(a => a.GetName().Name == "Unity.ShaderGraph.Editor");

        // A new graph targets URP when URP is installed, else the Built-in pipeline, and draws only while that pipeline is active.
        private static bool TemplateGraphDraws
        {
            get
            {
                var pipeline = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
                if (!ToolRegistry.LoadedAssemblies().Any(a => a.GetType("UnityEditor.Rendering.Universal.ShaderGraph.UniversalTarget", false) != null)) return pipeline == null;
                return pipeline != null && pipeline.GetType().FullName == "UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset";
            }
        }

        // ── any shader ────────────────────────────────────────────────

        [Test]
        public void ShaderInfo_WorksForBuiltinShaders()
        {
            var r = SG(("action", "shader_info"), ("shader", "Unlit/Color"));
            AssertOk(r);
            Assert.AreEqual("Unlit/Color", r["name"]);
            Assert.AreEqual(false, r["hasErrors"]);
            var props = ((List<object>)r["properties"]).Cast<Dictionary<string, object>>().ToList();
            var color = props.Single(p => (string)p["name"] == "_Color");
            Assert.AreEqual("Color", color["type"]);
            Assert.AreEqual(4, ((List<object>)color["default"]).Count);
            var subs = (List<object>)r["subshaders"];
            Assert.GreaterOrEqual(subs.Count, 1);
            Assert.GreaterOrEqual(((List<object>)((Dictionary<string, object>)subs[0])["passes"]).Count, 1);

            var miss = SG(("action", "shader_info"), ("shader", "Unlit/Colr"));
            AssertError(miss, ToolErrorCodes.ObjectNotFound);
            StringAssert.Contains("Unlit/Color", (string)miss["suggestion"]);
        }

        [Test]
        public void CreateMaterial_FromShaderName_SetsPropertiesAndAssigns()
        {
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _objects.Add(cube);
            var r = SG(("action", "create_material"), ("asset", "Unlit/Color"), ("path", $"{WorldRoot}/Red.mat"),
                ("properties", D(("_Color", "#FF0000"))), ("assignTo", ObjectRefResolver.HierarchyPath(cube)));
            AssertOk(r);
            var mat = AssetDatabase.LoadAssetAtPath<Material>($"{WorldRoot}/Red.mat");
            Assert.IsNotNull(mat);
            Assert.AreEqual(Color.red, mat.GetColor("_Color"));
            Assert.AreEqual(mat, cube.GetComponent<Renderer>().sharedMaterial);
            Undo.PerformUndo();
            Assert.AreNotEqual(mat, cube.GetComponent<Renderer>().sharedMaterial, "assignment is one undo step");

            var bad = SG(("action", "create_material"), ("asset", "Unlit/Color"), ("path", $"{WorldRoot}/Bad.mat"), ("properties", D(("_Colour", "#FF0000"))));
            AssertError(bad, ToolErrorCodes.InvalidArgs);
            Assert.IsFalse(File.Exists($"{WorldRoot}/Bad.mat"), "nothing created on a property problem");
            AssertError(SG(("action", "create_material"), ("asset", "Unlit/Color"), ("path", $"{WorldRoot}/Red.mat")), ToolErrorCodes.InvalidArgs);
        }

        // ── Shader Graph ──────────────────────────────────────────────

        [Test]
        public void WithoutShaderGraph_GraphActionsAreNotSupported()
        {
            if (ShaderGraphInstalled) Assert.Ignore("Shader Graph is installed; covered by the graph tests.");
            AssertError(SG(("action", "create"), ("path", $"{WorldRoot}/G.shadergraph")), ToolErrorCodes.NotSupported);
            AssertError(SG(("action", "info"), ("asset", $"{WorldRoot}/G.shadergraph")), ToolErrorCodes.NotSupported);
        }

        [Test]
        public void Create_EveryTemplateImportsWithoutErrors()
        {
            if (!ShaderGraphInstalled) Assert.Ignore("Shader Graph not installed.");
            var urp = ToolRegistry.LoadedAssemblies().Any(a => a.GetName().Name == "Unity.RenderPipelines.Universal.Editor");
            foreach (var template in urp ? new[] { "unlit", "lit", "sprite_unlit", "fullscreen", "blank" } : new[] { "unlit", "lit", "blank" })
            {
                var path = $"{WorldRoot}/{template}.shadergraph";
                var r = SG(("action", "create"), ("path", path), ("template", template));
                AssertOk(r);
                Assert.AreEqual(true, r["importedAsShader"], template + ": " + MiniJSON.Serialize(r));
                if (template != "blank")
                    Assert.AreEqual(false, r["hasErrors"], template + ": " + MiniJSON.Serialize(r));
                var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
                Assert.IsNotNull(shader, template);
                Assert.AreEqual("Shader Graphs/" + template, shader.name);
                var info = SG(("action", "info"), ("asset", path));
                AssertOk(info);
                var targets = (List<object>)info["targets"];
                Assert.AreEqual(template == "blank" ? 0 : 1, targets.Count, template);
            }
            AssertError(SG(("action", "create"), ("path", $"{WorldRoot}/lit.shadergraph")), ToolErrorCodes.InvalidArgs);
            AssertError(SG(("action", "create"), ("path", $"{WorldRoot}/x.shadergraph"), ("template", "sprite_unlit"), ("pipeline", "builtin")), ToolErrorCodes.NotSupported);
        }

        private static string CreateGraphWithProperties(string name)
        {
            var path = $"{WorldRoot}/{name}.shadergraph";
            var r = SG(("action", "create"), ("path", path), ("template", "unlit"), ("properties", L(
                D(("name", "Speed"), ("type", "float"), ("default", 2.5), ("range", L(0.0, 10.0))),
                D(("name", "Tint"), ("type", "color"), ("default", "#00FF00")),
                D(("name", "Offset"), ("type", "vector3"), ("default", L(1.0, 2.0, 3.0))),
                D(("name", "Flip"), ("type", "boolean"), ("default", true)),
                D(("name", "Mask"), ("type", "texture2d"), ("reference", "_MaskTex")))));
            AssertOk(r);
            Assert.AreEqual(false, r["hasErrors"], MiniJSON.Serialize(r));
            return path;
        }

        [Test, Category("WritesProjectAssets")]
        public void SpliceExistingGraphEdgeAndRenderTheImportedRevision()
        {
            if (!ShaderGraphInstalled) Assert.Ignore("Shader Graph not installed.");
            var path=CreateGraphWithProperties("Revision");
            var graph=SG(("action","get_graph"),("asset",path));
            AssertOk(graph);
            var nodes=((List<object>)graph["nodes"]).Cast<Dictionary<string,object>>();
            var target=nodes.Single(n=>((string)n["type"]).EndsWith(".BlockNode") &&
                (string)n["name"]=="SurfaceDescription.BaseColor");
            var from=D(("node","color"),("slot",0));
            var to=D(("node",target["id"]),("slot",0));
            var setup=SG(("action","edit_graph"),("asset",path),("operations",L(
                D(("op","add_node"),("type","PropertyNode"),("id","color"),("configuration",D(("property","Tint")))),
                D(("op","connect"),("from",from),("to",to)))));
            AssertOk(setup);
            from["node"]=((Dictionary<string,object>)setup["created"])["color"];
            var revision=L(D(("op","add_node"),("type","OneMinusNode"),("id","invert")),
                D(("op","splice_edge"),("from",from),("to",to),("node","invert"),("inputSlot",0),("outputSlot",1)));
            var initial=File.ReadAllText(path);
            AssertOk(SG(("action","edit_graph"),("asset",path),("operations",revision),("dryRun",true)));
            Assert.AreEqual(initial,File.ReadAllText(path));
            var edited=SG(("action","edit_graph"),("asset",path),("operations",revision),("expectedSha256",setup["sha256"]));
            AssertOk(edited);
            Assert.AreEqual(2,((List<object>)edited["edges"]).Count);
            var after=File.ReadAllText(path);
            AssertError(SG(("action","edit_graph"),("asset",path),("operations",revision)),ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(after,File.ReadAllText(path));
            AssertError(SG(("action","render_preview"),("asset",path),("expectedSha256",setup["sha256"])),"STALE_PLAN");
            var render=SG(("action","render_preview"),("asset",path),("surface","quad"),("size",96),("properties",D(("_Tint","#EE0000"))));
            if (SystemInfo.graphicsDeviceType==UnityEngine.Rendering.GraphicsDeviceType.Null ||
                !AssetDatabase.LoadAssetAtPath<Shader>(path).isSupported)
                AssertError(render,ToolErrorCodes.NotSupported);
            else
            {
                AssertOk(render);
                Assert.AreEqual(96,render["width"]);
                var alternate=SG(("action","render_preview"),("asset",path),("surface","quad"),("size",96),("properties",D(("_Tint","#0000EE"))));
                AssertOk(alternate);
                if (TemplateGraphDraws) Assert.AreNotEqual(render["pixelHash"],alternate["pixelHash"]);
            }
            Assert.AreEqual(after,File.ReadAllText(path));
        }

        [Test]
        public void Info_ListsCreatedProperties()
        {
            if (!ShaderGraphInstalled) Assert.Ignore("Shader Graph not installed.");
            var path = CreateGraphWithProperties("Props");
            var info = SG(("action", "info"), ("asset", path));
            AssertOk(info);
            var props = ((List<object>)info["properties"]).Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual(5, props.Count, MiniJSON.Serialize(info));
            var speed = props.Single(p => (string)p["name"] == "Speed");
            Assert.AreEqual("_Speed", speed["referenceName"]);
            Assert.AreEqual("Float", speed["type"]);
            Assert.AreEqual(2.5, (double)speed["default"], 1e-6);
            Assert.AreEqual("Slider", speed["floatMode"]);
            Assert.AreEqual("_MaskTex", props.Single(p => (string)p["name"] == "Mask")["referenceName"]);
            Assert.AreEqual("Texture2D", props.Single(p => (string)p["name"] == "Mask")["type"]);
            Assert.AreEqual(false, info["hasErrors"]);

            // The generated shader exposes them (shader_info on the graph asset).
            var si = SG(("action", "shader_info"), ("shader", path));
            AssertOk(si);
            Assert.AreEqual(true, si["isShaderGraph"]);
            var names = ((List<object>)si["properties"]).Cast<Dictionary<string, object>>().Select(p => (string)p["name"]).ToList();
            CollectionAssert.IsSupersetOf(names, new[] { "_Speed", "_Tint", "_Offset", "_Flip", "_MaskTex" });
        }

        [Test]
        public void SetPropertyDefault_EditsOnlyThatValue_AndVerifies()
        {
            if (!ShaderGraphInstalled) Assert.Ignore("Shader Graph not installed.");
            var path = CreateGraphWithProperties("Edit");
            var tex = new Texture2D(2, 2);
            File.WriteAllBytes($"{WorldRoot}/mask.png", tex.EncodeToPNG());
            Object.DestroyImmediate(tex);
            AssetDatabase.ImportAsset($"{WorldRoot}/mask.png", ImportAssetOptions.ForceSynchronousImport);
            var before = File.ReadAllText(path);

            var dry = SG(("action", "set_property_default"), ("asset", path), ("property", "Speed"), ("value", 7.0), ("dryRun", true));
            AssertOk(dry);
            Assert.AreEqual(before, File.ReadAllText(path), "dryRun writes nothing");

            var r = SG(("action", "set_property_default"), ("asset", path), ("properties", D(
                ("Speed", 7.0), ("_Tint", L(0.0, 0.0, 1.0, 1.0)), ("Offset", D(("y", 9.0))), ("Flip", false), ("Mask", $"{WorldRoot}/mask.png"))));
            AssertOk(r);
            Assert.AreEqual(true, r["verified"], MiniJSON.Serialize(r));
            Assert.AreEqual(false, r["hasErrors"]);

            var info = SG(("action", "info"), ("asset", path));
            var props = ((List<object>)info["properties"]).Cast<Dictionary<string, object>>().ToDictionary(p => (string)p["name"]);
            Assert.AreEqual(7.0, (double)props["Speed"]["default"], 1e-6);
            var offset = (Dictionary<string, object>)props["Offset"]["default"];
            Assert.AreEqual(1.0, (double)offset["x"], 1e-6, "untouched components are kept");
            Assert.AreEqual(9.0, (double)offset["y"], 1e-6);
            Assert.AreEqual($"{WorldRoot}/mask.png", props["Mask"]["default"]);

            var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
            var m = new Material(shader);
            Assert.AreEqual(7f, m.GetFloat("_Speed"), 1e-5f);
            Object.DestroyImmediate(m);

            // Unknown property / wrong type: nothing written.
            var now = File.ReadAllText(path);
            AssertError(SG(("action", "set_property_default"), ("asset", path), ("property", "Sped"), ("value", 1.0)), ToolErrorCodes.InvalidArgs);
            AssertError(SG(("action", "set_property_default"), ("asset", path), ("property", "Flip"), ("value", "maybe")), ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(now, File.ReadAllText(path));
        }

        [Test]
        public void CreateMaterial_FromGraph()
        {
            if (!ShaderGraphInstalled) Assert.Ignore("Shader Graph not installed.");
            var path = CreateGraphWithProperties("ForMat");
            var r = SG(("action", "create_material"), ("asset", path), ("path", $"{WorldRoot}/FromGraph.mat"), ("properties", D(("_Speed", 4.0), ("_Tint", "#FF00FF"))));
            AssertOk(r);
            var mat = AssetDatabase.LoadAssetAtPath<Material>($"{WorldRoot}/FromGraph.mat");
            Assert.AreEqual(AssetDatabase.LoadAssetAtPath<Shader>(path), mat.shader);
            Assert.AreEqual(4f, mat.GetFloat("_Speed"), 1e-5f);
        }

        // ── ShaderGraphFile (pure) ────────────────────────────────────

        private const string Sample =
            "{\n    \"m_SGVersion\": 3,\n    \"m_Type\": \"UnityEditor.ShaderGraph.GraphData\",\n    \"m_ObjectId\": \"root\",\n    \"m_Properties\": [\n        {\n            \"m_Id\": \"p1\"\n        }\n    ],\n    \"m_Keywords\": [],\n    \"m_ActiveTargets\": []\n}\n\n" +
            "{\n    \"m_SGVersion\": 1,\n    \"m_Type\": \"UnityEditor.ShaderGraph.Internal.Vector1ShaderProperty\",\n    \"m_ObjectId\": \"p1\",\n    \"m_Name\": \"Speed {x}\",\n    \"m_DefaultReferenceName\": \"_Speed\",\n    \"m_OverrideReferenceName\": \"\",\n    \"m_Nested\": {\"m_Value\": 99},\n    \"m_Value\": 0.5,\n    \"m_FloatType\": 0\n}\n";

        [Test]
        public void ShaderGraphFile_ParsesAndSplicesOneField()
        {
            var g = ShaderGraphFile.Parse(Sample, out var err);
            Assert.IsNull(err);
            Assert.AreEqual(2, g.Objects.Count);
            var props = g.RootList("m_Properties");
            Assert.AreEqual(1, props.Count);
            Assert.AreEqual("Float", ShaderGraphFile.PropertyKind(props[0]));
            Assert.AreEqual("_Speed", ShaderGraphFile.ReferenceName(props[0]));
            Assert.AreEqual("Speed {x}", ShaderGraphFile.DisplayName(props[0]), "braces inside strings do not confuse the splitter");

            var edited = ShaderGraphFile.ReplaceField(Sample, props[0], "m_Value", ShaderGraphFile.Num(2));
            StringAssert.Contains("\"m_Value\": 2.0,", edited);
            StringAssert.Contains("{\"m_Value\": 99}", edited, "nested fields of the same name are untouched");
            Assert.AreEqual(Sample.Length - "0.5".Length + "2.0".Length, edited.Length, "nothing else changes");
            Assert.IsNull(ShaderGraphFile.ReplaceField(Sample, props[0], "m_Missing", "1"));

            Assert.IsNull(ShaderGraphFile.Parse("{\"m_Type\": \"Other\"}", out var notGraph));
            Assert.IsNotNull(notGraph);
            Assert.IsNull(ShaderGraphFile.Parse("{\"m_Type\": ", out var truncated));
            Assert.IsNotNull(truncated);
        }

        [Test]
        public void ShaderGraphFile_TextureValueRoundTrip()
        {
            var json = ShaderGraphFile.TextureValue("0123456789abcdef0123456789abcdef", 2800000);
            var parsed = MiniJSON.Deserialize(json);
            Assert.AreEqual("0123456789abcdef0123456789abcdef", ShaderGraphFile.TextureGuid(parsed));
            Assert.IsNull(ShaderGraphFile.TextureGuid(MiniJSON.Deserialize(ShaderGraphFile.TextureValue(null, 0))));
        }
    }
}

#endif
