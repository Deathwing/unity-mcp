// RenderingToolsTests — manage_rendering through ToolRegistry.Execute.
// Pure helpers (type-name matching, quality-level parsing, aliases) always run;
// lighting runs natively in an additive temp scene; the URP / Volume round
// trips compile only with UNITY_MCP_HAS_URP / UNITY_MCP_HAS_SRP_CORE, and the
// NOT_SUPPORTED paths are asserted when those packages are absent. Assets land
// under Assets/__UnityMcpTests (deleted in TearDown); pipeline assignments are
// restored in TearDown.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using NUnit.Framework;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

using static UnityMCP.Tests.PrefabAuthoringTests;

#if UNITY_MCP_HAS_URP
using UnityEngine.Rendering.Universal;
#endif

namespace UnityMCP.Tests
{
    public class RenderingToolsTests
    {
        private const string Tool = "manage_rendering";

        private RenderPipelineAsset _defaultBefore;
        private RenderPipelineAsset[] _levelsBefore;
        private bool _profilesFolderExisted;

        [SetUp]
        public void SetUp()
        {
            EnsureRoot();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            _profilesFolderExisted = AssetDatabase.IsValidFolder("Assets/VolumeProfiles");
            _defaultBefore = GraphicsSettings.defaultRenderPipeline;
            _levelsBefore = Enumerable.Range(0, QualitySettings.names.Length).Select(QualitySettings.GetRenderPipelineAssetAt).ToArray();
        }

        [TearDown]
        public void TearDown()
        {
            if (Lightmapping.isRunning) Lightmapping.Cancel();
            RestorePipeline();
            AssetDatabase.DeleteAsset(Root);
            if (!_profilesFolderExisted && AssetDatabase.IsValidFolder("Assets/VolumeProfiles"))
                AssetDatabase.DeleteAsset("Assets/VolumeProfiles");
        }

        private void RestorePipeline()
        {
            var changed = GraphicsSettings.defaultRenderPipeline != _defaultBefore;
            for (var i = 0; i < _levelsBefore.Length; i++)
                changed |= QualitySettings.GetRenderPipelineAssetAt(i) != _levelsBefore[i];
            if (!changed) return;
            GraphicsSettings.defaultRenderPipeline = _defaultBefore;
            var quality = ProjectSettingsTools.LoadSettings(ProjectSettingsTools.FindCategory("quality"));
            var so = new SerializedObject(quality);
            for (var i = 0; i < _levelsBefore.Length; i++)
            {
                var p = so.FindProperty($"m_QualitySettings.Array.data[{i}].customRenderPipeline");
                if (p != null) p.objectReferenceValue = _levelsBefore[i];
            }
            so.ApplyModifiedPropertiesWithoutUndo();
            AssetDatabase.SaveAssets();
        }

        private static Dictionary<string, object> Act(string action, params (string key, object value)[] args) =>
            Exec(Tool, new[] { ("action", (object)action) }.Concat(args).ToArray());

        private static string ReadAssetText(string assetPath) =>
            File.ReadAllText(Path.Combine(Directory.GetParent(Application.dataPath).FullName, assetPath));

        // ── Pure helpers ──────────────────────────────────────────────

        [Test]
        public void MatchNames_TiersAndSuffixes()
        {
            var names = new List<string[]>
            {
                new[] { "ScreenSpaceAmbientOcclusion", "SSAO" },
                new[] { "DecalRendererFeature", "Decal" },
                new[] { "RenderObjects" },
                new[] { "FullScreenPassRendererFeature" }
            };
            CollectionAssert.AreEqual(new[] { 0 }, RenderingTools.MatchNames("SSAO", names));
            CollectionAssert.AreEqual(new[] { 0 }, RenderingTools.MatchNames("ssao", names));
            CollectionAssert.AreEqual(new[] { 0 }, RenderingTools.MatchNames("Screen Space Ambient Occlusion", names));
            CollectionAssert.AreEqual(new[] { 2 }, RenderingTools.MatchNames("render_objects", names));
            CollectionAssert.AreEqual(new[] { 3 }, RenderingTools.MatchNames("FullScreenPass", names, RenderingTools.FeatureSuffixes));
            CollectionAssert.IsEmpty(RenderingTools.MatchNames("FullScreenPass", names), "suffix stripping is opt-in");
            CollectionAssert.IsEmpty(RenderingTools.MatchNames("Bloom", names));
            CollectionAssert.IsEmpty(RenderingTools.MatchNames("", names));
        }

        [Test]
        public void ResolveNamedType_DidYouMean_AndPreference()
        {
            var candidates = new List<(Type, string[])>
            {
                (typeof(Camera), new[] { "Camera" }),
                (typeof(Light), new[] { "Light" }),
                (typeof(Rigidbody), new[] { "Rigidbody", "Body" }),
                (typeof(Rigidbody2D), new[] { "Rigidbody2D", "Body" })
            };
            Assert.AreEqual(typeof(Light), RenderingTools.ResolveNamedType("light", candidates, "Thing", null, null, out _));
            Assert.IsNull(RenderingTools.ResolveNamedType("Ligth", candidates, "Thing", null, null, out var miss));
            Assert.AreEqual("INVALID_ARGS", miss["code"]);
            Assert.AreEqual("Light", miss["didYouMean"]);
            Assert.IsNull(RenderingTools.ResolveNamedType("Body", candidates, "Thing", null, null, out var ambiguous));
            Assert.IsTrue(ambiguous.ContainsKey("candidates"));
            Assert.AreEqual(typeof(Rigidbody2D), RenderingTools.ResolveNamedType("Body", candidates, "Thing", null, t => t == typeof(Rigidbody2D) ? 1 : 0, out _));
        }

        [Test]
        public void TryParseQualityLevels_AllForms()
        {
            var names = new[] { "Low", "Medium", "High" };
            Assert.IsTrue(RenderingTools.TryParseQualityLevels(null, names, 1, out var levels, out var def, out _));
            Assert.IsTrue(def);
            CollectionAssert.IsEmpty(levels);
            Assert.IsTrue(RenderingTools.TryParseQualityLevels("all", names, 1, out levels, out def, out _));
            Assert.IsTrue(def);
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, levels);
            Assert.IsTrue(RenderingTools.TryParseQualityLevels("current", names, 1, out levels, out def, out _));
            Assert.IsFalse(def);
            CollectionAssert.AreEqual(new[] { 1 }, levels);
            Assert.IsTrue(RenderingTools.TryParseQualityLevels(2.0, names, 1, out levels, out _, out _));
            CollectionAssert.AreEqual(new[] { 2 }, levels);
            Assert.IsTrue(RenderingTools.TryParseQualityLevels("medium", names, 0, out levels, out _, out _));
            CollectionAssert.AreEqual(new[] { 1 }, levels);
            Assert.IsFalse(RenderingTools.TryParseQualityLevels(5L, names, 0, out _, out _, out var range));
            StringAssert.Contains("out of range", range);
            Assert.IsFalse(RenderingTools.TryParseQualityLevels("Hihg", names, 0, out _, out _, out var unknown));
            StringAssert.Contains("did you mean 'High'", unknown);
        }

        [Test]
        public void ApplyAliases_RewritesKnownKeysOnly()
        {
            var props = D(("HDR", true), ("render_scale", 0.5), ("m_MSAA", 4L), ("unknownThing", 1L));
            var rewritten = RenderingTools.ApplyAliases(props, RenderingTools.UrpAssetAliases, null);
            Assert.AreEqual(true, rewritten["m_SupportsHDR"]);
            Assert.AreEqual(0.5, rewritten["m_RenderScale"]);
            Assert.AreEqual(4L, rewritten["m_MSAA"]);
            Assert.AreEqual(1L, rewritten["unknownThing"]);
            var gated = RenderingTools.ApplyAliases(D(("hdr", true)), RenderingTools.UrpAssetAliases, p => false);
            Assert.IsTrue(gated.ContainsKey("hdr"), "aliases only apply when the target path exists");

            Assert.IsTrue(RenderingTools.TryParseEnumName(typeof(FogMode), "exponential_squared", out var fog));
            Assert.AreEqual((long)FogMode.ExponentialSquared, fog);
            Assert.IsFalse(RenderingTools.TryParseEnumName(typeof(FogMode), "Cubic", out _));
        }

        [Test]
        public void Schema_ListsEveryAction_AndEachDispatches()
        {
            var actionParam = ToolRegistry.GetParams(Tool).Single(p => p.Name == "action");
            CollectionAssert.AreEquivalent(RenderingTools.Actions, actionParam.EnumValues);
            var unknown = Act("no_such_action");
            AssertError(unknown, "INVALID_ARGS");
        }

        // ── Pipeline (native) ─────────────────────────────────────────

        [Test]
        public void PipelineInfo_ReportsQualityLevelsAndColorSpace()
        {
            var r = Act("pipeline_info");
            AssertOk(r);
            Assert.AreEqual(QualitySettings.names.Length, ((List<object>)r["qualityLevels"]).Count);
            Assert.AreEqual(PlayerSettings.colorSpace.ToString(), r["colorSpace"]);
            var current = GraphicsSettings.currentRenderPipeline;
            Assert.AreEqual(RenderingTools.PipelineKind(current != null ? current.GetType() : null), r["pipeline"]);
            var packages = (Dictionary<string, object>)r["packages"];
            Assert.AreEqual(RenderingTools.UrpAvailable, packages["urp"]);
        }

        private sealed class HighDefinitionCustomAsset : RenderPipelineAsset
        {
            protected override RenderPipeline CreatePipeline() => null;
        }

        [Test]
        public void PipelineKind_RecognizesOnlyStockPipelineAssets()
        {
            Assert.AreEqual("Built-in", RenderingTools.PipelineKind(null));
            Assert.AreEqual("Custom", RenderingTools.PipelineKind(typeof(ScriptableObject)));
            Assert.AreEqual("Custom", RenderingTools.PipelineKind(typeof(HighDefinitionCustomAsset)));
            foreach (var assembly in ToolRegistry.LoadedAssemblies())
            {
                var urp = assembly.GetType("UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset", false);
                var hdrp = assembly.GetType("UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset", false);
                if (urp != null) Assert.AreEqual("URP", RenderingTools.PipelineKind(urp));
                if (hdrp != null) Assert.AreEqual("HDRP", RenderingTools.PipelineKind(hdrp));
            }
        }

        [Test]
        public void SetPipelineAsset_Validates()
        {
            AssertError(Act("set_pipeline_asset"), "INVALID_ARGS");
            AssertError(Act("set_pipeline_asset", ("asset", "Assets/__UnityMcpTests/Nope.asset")), "OBJECT_NOT_FOUND");
            var bad = Act("set_pipeline_asset", ("asset", "none"), ("qualityLevel", "Ultra Mega"));
            AssertError(bad, "INVALID_ARGS");
            var dry = Act("set_pipeline_asset", ("asset", "none"), ("qualityLevel", "all"), ("dryRun", true));
            AssertOk(dry);
            Assert.AreEqual(true, dry["dryRun"]);
            Assert.AreEqual(QualitySettings.names.Length + 1, ((List<object>)dry["changes"]).Count);
            Assert.AreEqual(_defaultBefore, GraphicsSettings.defaultRenderPipeline, "dryRun changes nothing");
        }

        // ── Lighting (native) ─────────────────────────────────────────

        [Test]
        public void Lighting_EnvironmentRoundTrip_WithUndo()
        {
            var before = Act("get_lighting");
            AssertOk(before);
            Assert.IsTrue(before.ContainsKey("environment"), "RenderSettings object must be reachable: " + MiniJSON.Serialize(before));

            var r = Act("set_lighting", ("properties", D(("fog", true), ("fogColor", "#336699"), ("fogMode", "Exponential"), ("fogDensity", 0.05), ("ambientIntensity", 1.5), ("ambientMode", "Flat"))));
            AssertOk(r);
            Assert.IsTrue(RenderSettings.fog);
            Assert.AreEqual(FogMode.Exponential, RenderSettings.fogMode);
            Assert.AreEqual(0.05f, RenderSettings.fogDensity, 1e-5f);
            Assert.AreEqual(1.5f, RenderSettings.ambientIntensity, 1e-5f);
            Assert.AreEqual(UnityEngine.Rendering.AmbientMode.Flat, RenderSettings.ambientMode);
            Assert.AreEqual(new Color(0.2f, 0.4f, 0.6f, 1f).ToString(), RenderSettings.fogColor.ToString());

            var env = (Dictionary<string, object>)Act("get_lighting")["environment"];
            Assert.AreEqual(true, env["fog"]);
            Assert.AreEqual("Exponential", env["fogMode"]);

            Undo.PerformUndo();
            Assert.IsFalse(RenderSettings.fog, "one Ctrl+Z reverts the call");

            var typo = Act("set_lighting", ("properties", D(("fogDensty", 0.2))));
            AssertError(typo, "INVALID_ARGS");
            StringAssert.Contains("fogDensity", MiniJSON.Serialize(typo));
        }

        [Test]
        public void Lighting_BakeSettings_CreateAssignAndPersist()
        {
            var path = $"{Root}/Test.lighting";
            var noAsset = Act("set_lighting", ("bakeSettings", D(("lightmapResolution", 12L))));
            if (Lightmapping.TryGetLightingSettings(out _) == false)
                AssertError(noAsset, "INVALID_ARGS");

            var r = Act("set_lighting", ("lightingSettingsPath", path), ("bakeSettings", D(("lightmapResolution", 12L), ("lightmapper", "ProgressiveCPU"), ("lightmapMaxSize", 512L), ("directionality", "NonDirectional"))));
            AssertOk(r);
            Assert.IsTrue(Lightmapping.TryGetLightingSettings(out var ls));
            Assert.AreEqual(path, AssetDatabase.GetAssetPath(ls));
            Assert.AreEqual(12f, ls.lightmapResolution, 1e-4f);
            Assert.AreEqual(512, ls.lightmapMaxSize);
            Assert.AreEqual(1, (int)ls.lightmapper, "ProgressiveCPU");
            Assert.AreEqual(LightmapsMode.NonDirectional, ls.directionalityMode);
            var text = ReadAssetText(path);
            StringAssert.Contains("m_BakeResolution: 12", text);

            var get = (Dictionary<string, object>)Act("get_lighting")["lightingSettings"];
            var settings = (Dictionary<string, object>)get["settings"];
            Assert.AreEqual("ProgressiveCPU", settings["lightmapper"], "int/native enums are reported by C# name");
            Assert.AreEqual("NonDirectional", settings["directionality"]);
            var badEnum = Act("set_lighting", ("bakeSettings", D(("lightmapper", "ProgresiveGPU"))));
            AssertError(badEnum, "INVALID_ARGS");

            var again = Act("set_lighting", ("bakeSettings", D(("maxBounces", 3L))));
            AssertOk(again);
            Assert.AreEqual(3, ls.maxBounces);
        }

        [Test]
        public void Bake_StatusCancelClearAndDryRun()
        {
            var status = Act("bake_status");
            AssertOk(status);
            Assert.AreEqual(false, status["running"]);
            var cancel = Act("bake_cancel");
            AssertOk(cancel);
            Assert.AreEqual(false, cancel["canceled"]);
            AssertError(Act("clear_baked"), "CONFIRM_REQUIRED");
            var dry = Act("bake_lighting", ("dryRun", true));
            AssertOk(dry);
            Assert.AreEqual(true, dry["dryRun"]);
            Assert.IsFalse(Lightmapping.isRunning);
            var probes = Act("bake_reflection_probes");
            AssertOk(probes);
            Assert.AreEqual(0, probes["baked"]);
        }

        [Test]
        public void BakeReflectionProbes_RealtimeProbeIsRendered()
        {
            var go = new GameObject("Probe");
            var probe = go.AddComponent<ReflectionProbe>();
            probe.mode = ReflectionProbeMode.Realtime;
            var r = Act("bake_reflection_probes", ("target", "/Probe"));
            AssertOk(r);
            Assert.AreEqual(1, r["baked"]);
        }

#if !UNITY_MCP_HAS_URP
        [Test]
        public void WithoutUrp_UrpActionsAreNotSupported()
        {
            foreach (var a in new[] { "create_urp_asset", "get_camera", "set_camera", "list_renderer_features", "add_renderer_feature", "set_renderer_feature", "remove_renderer_feature" })
            {
                var r = Act(a, ("assetPath", "X.asset"), ("type", "SSAO"), ("properties", D(("postProcessing", true))));
                AssertError(r, "NOT_SUPPORTED");
                StringAssert.Contains("manage_packages", (string)r["suggestion"], a);
            }
        }
#endif

#if !UNITY_MCP_HAS_SRP_CORE
        [Test]
        public void WithoutSrpCore_VolumeActionsAreNotSupported()
        {
            foreach (var a in new[] { "list_volumes", "create_volume", "create_profile", "get_profile", "list_override_types", "add_override", "set_override", "remove_override" })
            {
                var r = Act(a, ("type", "Bloom"));
                AssertError(r, "NOT_SUPPORTED");
                StringAssert.Contains("manage_packages", (string)r["suggestion"], a);
            }
        }
#endif

#if UNITY_MCP_HAS_URP
        // ── URP asset ─────────────────────────────────────────────────

        private string CreateUrp(string name = "TestURP", params (string, object)[] props)
        {
            var path = $"{Root}/{name}.asset";
            var args = new List<(string, object)> { ("assetPath", path) };
            if (props.Length > 0) args.Add(("properties", D(props)));
            var r = Act("create_urp_asset", args.ToArray());
            AssertOk(r);
            return path;
        }

        [Test]
        public void CreateUrpAsset_WithRendererAndProperties()
        {
            var path = CreateUrp("TestURP", ("hdr", false), ("renderScale", 0.75), ("shadowCascades", 2L));
            var asset = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(path);
            Assert.IsNotNull(asset);
            var rendererPath = $"{Root}/TestURP_Renderer.asset";
            var renderer = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(rendererPath);
            Assert.IsNotNull(renderer, "renderer data asset next to the pipeline asset");
            Assert.AreEqual(renderer, asset.rendererDataList[0]);
            Assert.IsNotNull(renderer.postProcessData, "default PostProcessData assigned like the URP menu does");
            Assert.IsFalse(asset.supportsHDR);
            Assert.AreEqual(0.75f, asset.renderScale, 1e-5f);
            Assert.AreEqual(2, asset.shadowCascadeCount);
            var text = ReadAssetText(path);
            StringAssert.Contains("m_SupportsHDR: 0", text);
            StringAssert.Contains("m_RenderScale: 0.75", text);

            AssertError(Act("create_urp_asset", ("assetPath", path)), "INVALID_ARGS"); // exists, no overwrite
            var badProp = Act("create_urp_asset", ("assetPath", $"{Root}/Other.asset"), ("properties", D(("renderScal", 1.0))));
            AssertError(badProp, "INVALID_ARGS");
            Assert.IsFalse(File.Exists($"{Root}/Other.asset"), "a property error creates nothing");
        }

        [Test]
        public void SetPipelineAsset_CurrentLevel_ThenAll()
        {
            var path = CreateUrp();
            var asset = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(path);
            var r = Act("set_pipeline_asset", ("asset", path), ("qualityLevel", "current"));
            AssertOk(r);
            Assert.AreEqual(asset, QualitySettings.GetRenderPipelineAssetAt(QualitySettings.GetQualityLevel()));
            Assert.AreEqual(asset, GraphicsSettings.currentRenderPipeline);
            Assert.AreEqual("URP", r["pipeline"]);

            var all = Act("set_pipeline_asset", ("asset", path), ("qualityLevel", "all"));
            AssertOk(all);
            Assert.AreEqual(asset, GraphicsSettings.defaultRenderPipeline);
            for (var i = 0; i < QualitySettings.names.Length; i++)
                Assert.AreEqual(asset, QualitySettings.GetRenderPipelineAssetAt(i), "level " + i);

            var info = Act("pipeline_info");
            Assert.AreEqual("URP", info["pipeline"]);
            var renderers = (List<object>)info["renderers"];
            Assert.AreEqual(1, renderers.Count);
            Assert.IsTrue(((Dictionary<string, object>)info["keySettings"]).ContainsKey("hdr"));
        }

        [Test]
        public void AssetSettings_GetSet_DidYouMean()
        {
            var path = CreateUrp();
            var get = Act("get_asset_settings", ("asset", path), ("filter", "shadow"));
            AssertOk(get);
            Assert.IsTrue(((Dictionary<string, object>)get["properties"]).Keys.Any(k => k.Contains("Shadow")));

            var set = Act("set_asset_settings", ("asset", path), ("properties", D(("msaa", "_4x"), ("shadowDistance", 80.0), ("depthTexture", true))));
            AssertOk(set);
            var asset = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(path);
            Assert.AreEqual(4, asset.msaaSampleCount);
            Assert.AreEqual(80f, asset.shadowDistance, 1e-4f);
            Assert.IsTrue(asset.supportsCameraDepthTexture);
            StringAssert.Contains("m_ShadowDistance: 80", ReadAssetText(path));

            var typo = Act("set_asset_settings", ("asset", path), ("properties", D(("shadowDistanc", 10.0))));
            AssertError(typo, "INVALID_ARGS");
            StringAssert.Contains("shadowDistance", MiniJSON.Serialize(typo));
            Assert.AreEqual(80f, asset.shadowDistance, 1e-4f, "nothing changed");
        }

        // ── Renderer features ─────────────────────────────────────────

        /// <summary>Feature list / map / sub-assets agree — what ScriptableRendererData.ValidateRendererFeatures checks.</summary>
        private static void AssertRendererConsistent(string rendererPath, int expectedCount)
        {
            // Re-import from disk and inspect both the YAML and the loaded object.
            AssetDatabase.ImportAsset(rendererPath, ImportAssetOptions.ForceUpdate);
            var data = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(rendererPath);
            var so = new SerializedObject(data);
            var features = so.FindProperty("m_RendererFeatures");
            var map = so.FindProperty("m_RendererFeatureMap");
            Assert.AreEqual(expectedCount, features.arraySize);
            Assert.AreEqual(features.arraySize, map.arraySize, "feature map length == features length");
            var subAssets = AssetDatabase.LoadAllAssetsAtPath(rendererPath).OfType<ScriptableRendererFeature>().ToList();
            Assert.AreEqual(expectedCount, subAssets.Count, "no orphan / missing feature sub-assets");
            for (var i = 0; i < features.arraySize; i++)
            {
                var f = features.GetArrayElementAtIndex(i).objectReferenceValue as ScriptableRendererFeature;
                Assert.IsNotNull(f, $"feature {i} resolves");
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(f, out _, out long localId));
                Assert.AreEqual(localId, map.GetArrayElementAtIndex(i).longValue, $"map[{i}] is feature {i}'s local id");
            }
            // On disk the List<long> is either a YAML list or a hex blob (16 hex digits per entry, 'l' type suffix).
            var text = ReadAssetText(rendererPath);
            var hex = Regex.Match(text, @"m_RendererFeatureMap: ?(?<hex>[0-9a-fA-F]*)l?\r?\n");
            var listItems = Regex.Match(text, @"m_RendererFeatureMap:(?<items>(\r?\n\s*-\s*-?\d+)+)");
            var persisted = listItems.Success ? Regex.Matches(listItems.Groups["items"].Value, @"-?\d+").Count
                : hex.Success ? hex.Groups["hex"].Value.Length / 16 : -1;
            var at = text.IndexOf("m_RendererFeatureMap", StringComparison.Ordinal);
            Assert.AreEqual(expectedCount, persisted, "map persisted on disk: " + (at < 0 ? "<absent>" : text.Substring(at, Math.Min(200, text.Length - at))));
            var validate = typeof(ScriptableRendererData).GetMethod("ValidateRendererFeatures", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (validate != null) Assert.IsTrue((bool)validate.Invoke(data, null), "URP's own validation passes");
        }

        [Test]
        public void RendererFeatures_AddSetRemove_KeepDataValid()
        {
            var path = CreateUrp();
            var rendererPath = $"{Root}/TestURP_Renderer.asset";

            var list = Act("list_renderer_features", ("renderer", rendererPath));
            AssertOk(list);
            Assert.AreEqual(0, list["count"]);
            Assert.IsTrue(((List<object>)list["availableTypes"]).Cast<Dictionary<string, object>>().Any(t => (string)t["type"] == "ScreenSpaceAmbientOcclusion"));

            var ssao = Act("add_renderer_feature", ("renderer", rendererPath), ("type", "SSAO"), ("properties", D(("settings.Intensity", 2.0))));
            AssertOk(ssao);
            Assert.AreEqual("ScreenSpaceAmbientOcclusion", ssao["added"]);
            AssertRendererConsistent(rendererPath, 1);

            var dup = Act("add_renderer_feature", ("renderer", rendererPath), ("type", "ScreenSpaceAmbientOcclusion"));
            AssertError(dup, "INVALID_ARGS");
            StringAssert.Contains("DisallowMultiple", (string)dup["error"]);

            var typo = Act("add_renderer_feature", ("renderer", rendererPath), ("type", "RenderObject"));
            AssertError(typo, "INVALID_ARGS");
            Assert.AreEqual("RenderObjects", typo["didYouMean"]);
            AssertRendererConsistent(rendererPath, 1);
        }

        [Test]
        public void RendererFeatures_FullLifecycle()
        {
            CreateUrp();
            var rendererPath = $"{Root}/TestURP_Renderer.asset";
            AssertOk(Act("add_renderer_feature", ("renderer", rendererPath), ("type", "RenderObjects"), ("name", "Outline A")));
            AssertOk(Act("add_renderer_feature", ("renderer", rendererPath), ("type", "RenderObjects"), ("name", "Outline B"), ("active", false)));
            AssertOk(Act("add_renderer_feature", ("renderer", rendererPath), ("type", "Screen Space Ambient Occlusion")));
            AssertRendererConsistent(rendererPath, 3);

            var miss = Act("add_renderer_feature", ("renderer", rendererPath), ("type", "ScreenSpaceAmbientOclusion"));
            AssertError(miss, "INVALID_ARGS");
            Assert.AreEqual("ScreenSpaceAmbientOcclusion", miss["didYouMean"]);

            var set = Act("set_renderer_feature", ("renderer", rendererPath), ("feature", "Outline B"), ("active", true), ("name", "Outline Main"));
            AssertOk(set);
            var data = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(rendererPath);
            Assert.IsTrue(data.rendererFeatures[1].isActive);
            Assert.AreEqual("Outline Main", data.rendererFeatures[1].name);

            var ssao = Act("set_renderer_feature", ("renderer", rendererPath), ("feature", "ScreenSpaceAmbientOcclusion"), ("properties", D(("settings.Intensity", 1.25))));
            AssertOk(ssao);
            StringAssert.Contains("Intensity: 1.25", ReadAssetText(rendererPath));
            var badProp = Act("set_renderer_feature", ("renderer", rendererPath), ("feature", 2L), ("properties", D(("settings.Intensty", 1.0))));
            AssertError(badProp, "INVALID_ARGS");

            var removed = Act("remove_renderer_feature", ("renderer", rendererPath), ("feature", 0L));
            AssertOk(removed);
            AssertRendererConsistent(rendererPath, 2);
            Assert.AreEqual("Outline Main", data.rendererFeatures[0].name);
            AssertError(Act("remove_renderer_feature", ("renderer", rendererPath), ("feature", "Nope")), "OBJECT_NOT_FOUND");

            var described = Act("list_renderer_features", ("renderer", rendererPath));
            Assert.AreEqual(true, described["consistent"]);
        }

        [Test]
        public void RendererFeatures_DefaultRendererOfActiveAsset()
        {
            var path = CreateUrp();
            AssertOk(Act("set_pipeline_asset", ("asset", path), ("qualityLevel", "all")));
            var r = Act("add_renderer_feature", ("type", "FullScreenPass"));
            AssertOk(r);
            Assert.IsFalse(r.ContainsKey("warning"), MiniJSON.Serialize(r));
            var byIndex = Act("list_renderer_features", ("renderer", 0L));
            Assert.AreEqual(1, byIndex["count"]);
            AssertError(Act("list_renderer_features", ("renderer", 3L)), "INVALID_ARGS");
        }

        // ── Camera ────────────────────────────────────────────────────

        [Test]
        public void Camera_SetGet_AddsAdditionalData()
        {
            var go = new GameObject("TestCam");
            go.AddComponent<Camera>();
            Assert.IsNull(go.GetComponent<UniversalAdditionalCameraData>());

            var dry = Act("set_camera", ("camera", "/TestCam"), ("properties", D(("postProcessing", true))), ("dryRun", true));
            AssertOk(dry);
            Assert.IsNull(go.GetComponent<UniversalAdditionalCameraData>(), "dryRun adds nothing");

            var r = Act("set_camera", ("camera", "/TestCam"), ("properties", D(("postProcessing", true), ("antialiasing", "SubpixelMorphologicalAntiAliasing"),
                ("stopNaN", true), ("dithering", true), ("renderShadows", false), ("renderer", -1L))));
            AssertOk(r);
            var data = go.GetComponent<UniversalAdditionalCameraData>();
            Assert.IsNotNull(data);
            Assert.IsTrue(data.renderPostProcessing);
            Assert.AreEqual(AntialiasingMode.SubpixelMorphologicalAntiAliasing, data.antialiasing);
            Assert.IsTrue(data.stopNaN);
            Assert.IsTrue(data.dithering);
            Assert.IsFalse(data.renderShadows);

            var get = Act("get_camera", ("camera", "/TestCam"));
            var settings = (Dictionary<string, object>)get["settings"];
            Assert.AreEqual(true, settings["postProcessing"]);
            Assert.AreEqual("SubpixelMorphologicalAntiAliasing", settings["antialiasing"]);

            Undo.PerformUndo(); // one step: the added component and its values
            Assert.IsNull(go.GetComponent<UniversalAdditionalCameraData>());

            AssertError(Act("set_camera", ("camera", "/TestCam"), ("properties", D(("ditherin", true)))), "INVALID_ARGS");
            Assert.IsNull(go.GetComponent<UniversalAdditionalCameraData>(), "a failed set adds nothing");
            var path = CreateUrp();
            AssertOk(Act("set_pipeline_asset", ("asset", path), ("qualityLevel", "all")));
            AssertError(Act("set_camera", ("camera", "/TestCam"), ("properties", D(("renderer", 4L)))), "INVALID_ARGS");
        }
#endif

#if UNITY_MCP_HAS_SRP_CORE
        // ── Volumes ───────────────────────────────────────────────────

        private static T Override<T>(VolumeProfile profile) where T : VolumeComponent =>
            profile.components.OfType<T>().FirstOrDefault();

        // Shader Graph can install SRP Core without a pipeline's post-processing overrides.
        // Check the installed types independently of manage_rendering's own type resolver.
        private static bool HasVolumeEffect(string name) =>
            TypeCache.GetTypesDerivedFrom<VolumeComponent>().Any(t => t.Name == name && !t.IsAbstract);

        [Test]
        public void Volumes_CoreOverride_RoundTripsWithoutPostProcessing()
        {
            var path = $"{Root}/Probes.asset";
            var type = nameof(ProbeVolumesOptions);
            AssertOk(Act("create_profile", ("profilePath", path),
                ("overrides", D((type, D(("normalBias", 0.3)))))));
            var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(path);
            var probes = Override<ProbeVolumesOptions>(profile);
            Assert.IsNotNull(probes);
            Assert.IsTrue(probes.normalBias.overrideState);
            Assert.AreEqual(0.3f, probes.normalBias.value, 1e-5f);
            AssertOk(Act("set_override", ("profile", path), ("type", type),
                ("parameters", D(("normalBias", 0.2)))));
            Assert.AreEqual(0.2f, probes.normalBias.value, 1e-5f);
            AssertOk(Act("remove_override", ("profile", path), ("type", type)));
            Assert.IsEmpty(profile.components);
            AssertOk(Act("add_override", ("profile", path), ("type", type)));
            Assert.IsNotNull(Override<ProbeVolumesOptions>(profile));
        }

        [Test]
        public void Volumes_CreateWithOverrides_SetAddRemove()
        {
            var profilePath = $"{Root}/Post.asset";
            var create = Act("create_volume", ("name", "PostFX"), ("priority", 2.0), ("profilePath", profilePath),
                ("overrides", D(("Bloom", D(("intensity", 1.5), ("tint", "#FF0000"))), ("Vignette", D(("intensity", 0.4))))));
#if !UNITY_MCP_HAS_URP
            if (!HasVolumeEffect("Bloom"))
            {
                AssertError(create, "INVALID_ARGS");
                StringAssert.Contains("Bloom", (string)create["error"]);
                Assert.IsNull(GameObject.Find("PostFX"));
                Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(profilePath));
                return;
            }
#endif
            AssertOk(create);
            var go = GameObject.Find("PostFX");
            Assert.IsNotNull(go);
            var volume = go.GetComponent<Volume>();
            Assert.IsTrue(volume.isGlobal);
            Assert.AreEqual(2f, volume.priority);
            var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(profilePath);
            Assert.AreEqual(profile, volume.sharedProfile);
            Assert.AreEqual(2, profile.components.Count);
            var subAssets = AssetDatabase.LoadAllAssetsAtPath(profilePath).OfType<VolumeComponent>().Count();
            Assert.AreEqual(2, subAssets, "overrides are sub-assets of the profile");

            var bloomType = profile.components[0].GetType();
            var intensity = (VolumeParameter<float>)bloomType.GetField("intensity").GetValue(profile.components[0]);
            Assert.AreEqual(1.5f, intensity.value, 1e-5f);
            Assert.IsTrue(intensity.overrideState);
            StringAssert.Contains("m_Value: 1.5", ReadAssetText(profilePath));

            // add with clamping
            var add = Act("add_override", ("target", "/PostFX"), ("type", "colorAdjustments"), ("parameters", D(("saturation", 500.0), ("postExposure", 0.5))));
            AssertOk(add);
            Assert.IsTrue(MiniJSON.Serialize(add["changes"]).Contains("\"clamped\":true"), MiniJSON.Serialize(add));
            Assert.AreEqual(3, profile.components.Count);

            // did-you-mean on type, duplicate add, missing override
            var typo = Act("add_override", ("profile", profilePath), ("type", "Blom"));
            AssertError(typo, "INVALID_ARGS");
            StringAssert.Contains("Bloom", (string)typo["didYouMean"]);
            AssertError(Act("add_override", ("profile", profilePath), ("type", "Bloom")), "INVALID_ARGS");
            AssertError(Act("set_override", ("profile", profilePath), ("type", "Tonemapping"), ("parameters", D(("mode", "ACES")))), "OBJECT_NOT_FOUND");

            // enum + color + explicit overrideState
            AssertOk(Act("add_override", ("profile", profilePath), ("type", "Tonemapping"), ("parameters", D(("mode", "ACES")))));
            var set = Act("set_override", ("profile", profilePath), ("type", "Vignette"),
                ("parameters", D(("color", "#00FF00"), ("smoothness", D(("value", 0.5), ("overrideState", false))))), ("active", false));
            AssertOk(set);
            var vignette = profile.components.First(c => c.GetType().Name == "Vignette");
            Assert.IsFalse(vignette.active);
            var color = (VolumeParameter<Color>)vignette.GetType().GetField("color").GetValue(vignette);
            Assert.AreEqual(Color.green, color.value);
            Assert.IsTrue(color.overrideState);
            var smooth = (VolumeParameter<float>)vignette.GetType().GetField("smoothness").GetValue(vignette);
            Assert.AreEqual(0.5f, smooth.value, 1e-5f);
            Assert.IsFalse(smooth.overrideState);

            var badParam = Act("set_override", ("profile", profilePath), ("type", "Vignette"), ("parameters", D(("intensty", 0.1))));
            AssertError(badParam, "INVALID_ARGS");
            StringAssert.Contains("intensity", MiniJSON.Serialize(badParam));

            var get = Act("get_profile", ("profile", profilePath));
            AssertOk(get);
            Assert.AreEqual(4, get["count"]);
            var bloomInfo = ((List<object>)get["overrides"]).Cast<Dictionary<string, object>>().First(o => (string)o["type"] == "Bloom");
            var p = ((List<object>)bloomInfo["parameters"]).Cast<Dictionary<string, object>>().First(x => (string)x["name"] == "intensity");
            Assert.AreEqual(true, p["overrideState"]);
            Assert.IsTrue(p.ContainsKey("min"));

            var remove = Act("remove_override", ("profile", profilePath), ("type", "Vignette"));
            AssertOk(remove);
            Assert.AreEqual(3, profile.components.Count);
            Assert.AreEqual(3, AssetDatabase.LoadAllAssetsAtPath(profilePath).OfType<VolumeComponent>().Count(), "sub-asset removed");
            Assert.IsFalse(AssetDatabase.LoadAllAssetsAtPath(profilePath).Any(o => o != null && o.GetType().Name == "Vignette"));

            var volumes = Act("list_volumes");
            Assert.IsTrue(((List<object>)volumes["volumes"]).Cast<Dictionary<string, object>>().Any(v => ((Dictionary<string, object>)v["object"])["name"].Equals("PostFX")));
            var types = Act("list_override_types");
            Assert.IsTrue(((List<object>)types["types"]).Cast<Dictionary<string, object>>().Any(t => (string)t["type"] == "Bloom"));
        }

        [Test]
        public void Volumes_LocalVolume_DefaultProfilePath_AndExistingProfile()
        {
            var created = Act("create_volume", ("name", "Zone"), ("mode", "local"), ("shape", "sphere"), ("size", 4.0), ("blendDistance", 1.0));
            AssertOk(created);
            var go = GameObject.Find("Zone");
            var sphere = go.GetComponent<SphereCollider>();
            Assert.IsNotNull(sphere);
            Assert.IsTrue(sphere.isTrigger);
            Assert.AreEqual(4f, sphere.radius);
            Assert.IsFalse(go.GetComponent<Volume>().isGlobal);
            var profilePath = (string)created["createdProfile"];
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<VolumeProfile>(profilePath));
            try
            {
                var second = new GameObject("Second");
                var reuse = Act("create_volume", ("target", "/Second"), ("profile", profilePath), ("weight", 0.5));
                AssertOk(reuse);
                Assert.AreEqual(profilePath, AssetDatabase.GetAssetPath(second.GetComponent<Volume>().sharedProfile));
                AssertError(Act("create_volume", ("target", "/Second")), "INVALID_ARGS"); // already has a Volume
                AssertError(Act("create_volume", ("weight", 2.0)), "INVALID_ARGS");

                var profileOnly = Act("create_profile", ("profilePath", $"{Root}/Only.asset"), ("overrides", D(("FilmGrain", D(("intensity", 0.3))))));
#if !UNITY_MCP_HAS_URP
                if (!HasVolumeEffect("FilmGrain"))
                {
                    AssertError(profileOnly, "INVALID_ARGS");
                    StringAssert.Contains("FilmGrain", (string)profileOnly["error"]);
                    Assert.IsNull(AssetDatabase.LoadMainAssetAtPath($"{Root}/Only.asset"));
                    return;
                }
#endif
                AssertOk(profileOnly);
                Assert.AreEqual(1, AssetDatabase.LoadAssetAtPath<VolumeProfile>($"{Root}/Only.asset").components.Count);
            }
            finally
            {
                AssetDatabase.DeleteAsset(profilePath);
            }
        }
#endif
    }
}

#endif
