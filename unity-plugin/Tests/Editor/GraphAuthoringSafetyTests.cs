#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using A = UnityMCP.GraphAuthoringApi;
using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class GraphAuthoringSafetyTests
    {
        private const string Root = "Assets/__UnityMcpGraphSafetyTests";

        [SetUp]
        public void SetUp()
        {
            if (!AssetDatabase.IsValidFolder(Root)) AssetDatabase.CreateFolder("Assets", "__UnityMcpGraphSafetyTests");
        }

        [TearDown]
        public void TearDown() => AssetDatabase.DeleteAsset(Root);

        private static Dictionary<string, object> Shader(params (string, object)[] args) => Exec("manage_shader_graph", args);
        private static List<Dictionary<string, object>> Nodes(Dictionary<string, object> graph) => ((List<object>)graph["nodes"]).Cast<Dictionary<string, object>>().ToList();

        [Test]
        public void ReferencedShaderPropertyRemoval_LeavesFileAndNodeIdsUntouched()
        {
            if (!ToolRegistry.LoadedAssemblies().Any(a => a.GetName().Name == "Unity.ShaderGraph.Editor")) Assert.Ignore("Shader Graph is not installed.");
            var path = Root + "/Guard.shadergraph";
            AssertOk(Shader(("action", "create"), ("path", path), ("template", "unlit")));
            AssertOk(Shader(("action", "edit_graph"), ("asset", path), ("operations", L(
                D(("op", "add_property"), ("id", "guarded"), ("property", D(("name", "Guarded"), ("reference", "_Guarded"), ("type", "float"), ("default", 0.25)))),
                D(("op", "add_node"), ("id", "reader"), ("type", "PropertyNode"), ("configuration", D(("property", "guarded"))))))));
            var before = Shader(("action", "get_graph"), ("asset", path));
            var bytes = File.ReadAllBytes(path);
            var rejected = Shader(("action", "edit_graph"), ("asset", path), ("operations", L(
                D(("op", "update_property"), ("property", "_Guarded"), ("value", 0.75)),
                D(("op", "remove_property"), ("property", "_Guarded"), ("confirm", true)))));
            AssertError(rejected, ToolErrorCodes.InvalidArgs);
            StringAssert.Contains("Remove referencing PropertyNodes first", (string)rejected["error"]);
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
            Assert.AreEqual(MiniJSON.Serialize(before), MiniJSON.Serialize(Shader(("action", "get_graph"), ("asset", path))));
        }

#if UNITY_MCP_HAS_VFXGRAPH
        private static Dictionary<string, object> Vfx(params (string, object)[] args) => Exec("manage_vfx_graph", args);

        private static string CreateEffect(string name)
        {
            var templates = ((List<object>)Vfx(("action", "list_templates"))["templates"]).Cast<Dictionary<string, object>>().Select(t => (string)t["name"]).ToList();
            var template = templates.FirstOrDefault(t => VfxGraphTools.TemplateKey(t) == "Simple_Loop") ?? templates.First(t => t == "SimpleParticleSystem");
            var path = Root + "/" + name + ".vfx";
            AssertOk(Vfx(("action", "create_asset"), ("path", path), ("template", template)));
            return path;
        }

        private sealed class UniversalCustomAsset : UnityEngine.Rendering.RenderPipelineAsset
        {
            protected override UnityEngine.Rendering.RenderPipeline CreatePipeline() => null;
        }

        [Test]
        public void CustomPipeline_RejectsVfxEditsBeforeChangingTheGraph()
        {
            var path = CreateEffect("CustomPipeline");
            var bytes = File.ReadAllBytes(path);
            var previous = QualitySettings.renderPipeline;
            var custom = ScriptableObject.CreateInstance<UniversalCustomAsset>();
            try
            {
                QualitySettings.renderPipeline = custom;
                Assert.AreSame(custom, UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline);
                var status = Vfx(("action", "status"));
                AssertOk(status);
                Assert.AreEqual(false, status["pipelineSupported"]);
                Assert.AreEqual(nameof(UniversalCustomAsset), status["pipeline"]);
                AssertOk(Vfx(("action", "get_graph"), ("asset", path)));
                foreach (var preview in new[] { true, false })
                {
                    var rejected = Vfx(("action", "edit_graph"), ("asset", path), ("dryRun", preview), ("operations", L(
                        D(("op", "add_parameter"), ("id", "unused"), ("name", "Unused"), ("type", "float"), ("value", 0.5)))));
                    AssertError(rejected, ToolErrorCodes.InvalidArgs);
                    StringAssert.Contains("set_pipeline_asset", (string)rejected["error"]);
                    CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
                }
            }
            finally
            {
                QualitySettings.renderPipeline = previous;
                UnityEngine.Object.DestroyImmediate(custom);
            }
        }

        [Test]
        public void EditWithoutRenderPipeline_NamesTheMissingPipelineAsset()
        {
            if (UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline != null) Assert.Ignore("A render pipeline asset is active.");
            var path = CreateEffect("NoPipeline");
            var bytes = File.ReadAllBytes(path);
            var rejected = Vfx(("action", "edit_graph"), ("asset", path), ("operations", L(
                D(("op", "add_parameter"), ("id", "unused"), ("name", "Unused"), ("type", "float"), ("value", 0.5)))));
            AssertError(rejected, ToolErrorCodes.InvalidArgs);
            StringAssert.Contains("set_pipeline_asset", (string)rejected["error"]);
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }

        [Test]
        public void ReplaceOutput_PreservesFlowFromContextAddedInSameEdit()
        {
            if (!VfxGraphTools.SupportsVfxGraph()) Assert.Ignore("VFX Graph compiles only with an active HDRP or URP asset.");
            var path = CreateEffect("Flows");
            var nodes = Nodes(Vfx(("action", "get_graph"), ("asset", path)));
            var initialize = nodes.First(n => ((string)n["type"]).EndsWith(".VFXBasicInitialize"));
            var update = nodes.First(n => ((string)n["type"]).EndsWith(".VFXBasicUpdate"));
            var output = nodes.First(n => ((string)n["name"]).StartsWith("Output"));
            var edited = Vfx(("action", "edit_graph"), ("asset", path), ("operations", L(
                D(("op", "remove_node"), ("node", update["id"])),
                D(("op", "add_node"), ("id", "newUpdate"), ("type", "VFXBasicUpdate")),
                D(("op", "link_flow"), ("from", initialize["id"]), ("to", "newUpdate")),
                D(("op", "link_flow"), ("from", "newUpdate"), ("to", output["id"])),
                D(("op", "replace_output"), ("node", output["id"]), ("id", "newOutput"), ("type", "VFXMeshOutput")))));
            AssertOk(edited);
            var created = (Dictionary<string, object>)edited["created"];
            var savedUpdate = Nodes(Vfx(("action", "get_graph"), ("asset", path))).Single(n => Equals(n["id"], created["newUpdate"]));
            Assert.IsTrue(((List<object>)savedUpdate["flowOutputs"]).Cast<Dictionary<string, object>>().Any(link => Equals(link["to"], created["newOutput"])));
        }

        [Test]
        public void DirtyVfxGraphRejection_PreservesUnsavedStateAndDisk()
        {
            if (!VfxGraphTools.SupportsVfxGraph()) Assert.Ignore("VFX Graph compiles only with an active HDRP or URP asset.");
            var path = CreateEffect("Dirty");
            var resourceType = ToolRegistry.LoadedAssemblies().Select(a => a.GetType("UnityEditor.VFX.VisualEffectResource", false)).First(t => t != null);
            var extensions = ToolRegistry.LoadedAssemblies().Select(a => a.GetType("UnityEditor.VFX.VisualEffectResourceExtensions", false)).First(t => t != null);
            var resource = A.Call(resourceType, "GetResourceAtPath", path);
            var method = extensions.GetMethods(A.Flags).Any(m => m.Name == "GetGraph") ? "GetGraph" : "GetOrCreateGraph";
            var graph = (UnityEngine.Object)A.Call(extensions, method, resource);
            var previousName = graph.name;
            var bytes = File.ReadAllBytes(path);
            try
            {
                graph.name = "Unsaved graph safety marker";
                EditorUtility.SetDirty(graph);
                var rejected = Vfx(("action", "edit_graph"), ("asset", path), ("operations", L(
                    D(("op", "add_parameter"), ("id", "newParameter"), ("name", "ShouldNotSave"), ("type", "float"), ("value", 0.5)))));
                AssertError(rejected, ToolErrorCodes.InvalidArgs);
                StringAssert.Contains("Save or discard dirty VFX graph", (string)rejected["error"]);
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
                var live = (UnityEngine.Object)A.Call(extensions, method, A.Call(resourceType, "GetResourceAtPath", path));
                Assert.AreSame(graph, live);
                Assert.AreEqual("Unsaved graph safety marker", live.name);
                Assert.IsTrue(EditorUtility.IsDirty(live));
            }
            finally
            {
                graph.name = previousName;
                EditorUtility.ClearDirty(graph);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            }
        }
#endif
    }
}
#endif
