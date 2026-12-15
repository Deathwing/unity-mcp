// RenderingTools — manage_rendering: render-pipeline setup (URP-first, Unity 6).
//
//   pipeline     pipeline_info, set_pipeline_asset, get/set_asset_settings —
//                native (GraphicsSettings / QualitySettings / SerializedObject),
//                so they also report Built-in and HDRP projects.
//   URP          create_urp_asset, get/set_camera, *_renderer_feature(s) —
//                RenderingTools.Urp.cs, compiled with UNITY_MCP_HAS_URP.
//   volumes      list_volumes, create_volume, create_profile, get_profile,
//                list_override_types, add/set/remove_override —
//                RenderingTools.Volumes.cs, compiled with UNITY_MCP_HAS_SRP_CORE
//                (the Volume framework lives in the SRP Core package, so it
//                works for URP and HDRP alike).
//   lighting     get/set_lighting, bake_lighting, bake_status, bake_cancel,
//                bake_reflection_probes, clear_baked — native
//                (RenderingTools.Lighting.cs).
//
// Writes go through SerializedEdit (shared coercion, did-you-mean) inside one
// AuthoringUndoScope; asset writes are saved immediately. Without the package
// an action answers NOT_SUPPORTED with a manage_packages install hint.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using UnityEditor;

using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMCP
{
    internal static partial class RenderingTools
    {
        internal const string HandleSchema = "{\"type\":[\"string\",\"number\",\"object\"]}";
        internal const string NameOrIndexSchema = "{\"type\":[\"string\",\"number\"]}";
        internal const string SizeSchema = "{\"type\":[\"number\",\"array\",\"object\"],\"items\":{\"type\":\"number\"}}";
        internal const string UrpPackage = "com.unity.render-pipelines.universal";
        internal const string CorePackage = "com.unity.render-pipelines.core";

        internal static readonly string[] Actions =
        {
            "pipeline_info", "set_pipeline_asset", "create_urp_asset", "get_asset_settings", "set_asset_settings",
            "list_volumes", "create_volume", "create_profile", "get_profile", "list_override_types", "add_override", "set_override", "remove_override",
            "get_camera", "set_camera",
            "list_renderer_features", "add_renderer_feature", "set_renderer_feature", "remove_renderer_feature",
            "get_lighting", "set_lighting", "bake_lighting", "bake_status", "bake_cancel", "bake_reflection_probes", "clear_baked"
        };

        [MCPTool("manage_rendering", Destructive = true, Tags = new[] { "rendering" }, Description = "Edit rendering. Configure lighting, pipelines, URP features, camera data and volumes. Preview with dryRun. Assets save immediately and Undo reverts in memory. Clearing baked maps and overwriting require confirm:true. Poll asynchronous bakes with bake_status.",
            Details = "Render-pipeline setup (URP-first; Built-in/HDRP reported). Covers pipeline assets and their settings, SRP volumes and overrides, URP camera data and renderer features, scene lighting and baking. " +
            "Mutations are one Ctrl+Z step (asset files are saved at once; Ctrl+Z reverts in memory) and support dryRun:true. clear_baked deletes baked lightmaps and REQUIRES confirm:true; overwrite:true needs confirm:true. " +
            "bake_lighting is async by default: poll manage_rendering {action:\"bake_status\"}, stop with bake_cancel. Draw calls / batches: manage_profiler counters; per-draw detail: frame_debugger; before/after images: visual_compare / capture_ab." + "\n\n" +
                "PIPELINE: pipeline_info (active pipeline Built-in/URP/HDRP, default + per-quality-level assets, URP renderer list with feature counts, key asset settings, color space, graphics API, installed packages); set_pipeline_asset {asset ('none' = Built-in), qualityLevel: index|name|'all' (omitted = the Graphics default)}; create_urp_asset {assetPath, rendererPath?, properties?, activate?} (URP asset + UniversalRendererData, like Assets > Create > Rendering > URP Asset); get_asset_settings / set_asset_settings {asset?, properties} on any pipeline asset (aliases hdr, msaa, renderScale, shadowDistance, shadowCascades, depthTexture, opaqueTexture, srpBatcher, softShadows, …, or exact m_ paths; did-you-mean). " +
            "VOLUMES (SRP Core: URP or HDRP): list_volumes; create_volume {target existing GameObject | name, mode global|local (local adds a trigger Box/Sphere collider: shape, size), priority, weight, blendDistance, profile (existing) | profilePath (new .asset; default VolumeProfiles/<name> Profile.asset), overrides {Bloom:{intensity:1}, …}}; create_profile {profilePath, overrides?}; get_profile {profile | target volume} (every override: active + each parameter's overrideState, value, min/max); list_override_types; add_override {type e.g. Bloom, Tonemapping, ColorAdjustments, Vignette, DepthOfField, MotionBlur, ChromaticAberration, FilmGrain, LiftGammaGain, WhiteBalance, ShadowsMidtonesHighlights, SplitToning, ChannelMixer, PaniniProjection, LensDistortion — did-you-mean, parameters?}; set_override {type, parameters {name: value | {value, overrideState}}, active?} (overrideState set to true automatically; clamped parameters are clamped and reported; colors '#RRGGBB'/{r,g,b,a}, enums by name, textures by handle); remove_override. " +
            "URP CAMERA: get_camera / set_camera {camera, properties {postProcessing, antialiasing (None|FastApproximateAntialiasing|SubpixelMorphologicalAntiAliasing|TemporalAntiAliasing), antialiasingQuality, renderer (index into the asset's renderer list, -1 = default), stopNaN, dithering, renderShadows, depthTexture, opaqueTexture, volumeLayerMask, volumeTrigger}} (adds UniversalAdditionalCameraData when missing). " +
            "URP RENDERER FEATURES: list_renderer_features {renderer?: handle | index into the active asset (default renderer)} (+ addable types); add_renderer_feature {type e.g. ScreenSpaceAmbientOcclusion/SSAO, FullScreenPassRendererFeature, RenderObjects, DecalRendererFeature, ScreenSpaceShadows — did-you-mean, name?, properties?, active?} (sub-asset of the renderer data, m_RendererFeatures and m_RendererFeatureMap kept in sync, DisallowMultiple/SupportedOnRenderer honoured); set_renderer_feature {feature: name|index|type, properties, active, name}; remove_renderer_feature. " +
            "LIGHTING (native): get_lighting; set_lighting {properties (scene RenderSettings: ambientMode, ambientIntensity, ambientSkyColor/EquatorColor/GroundColor, skybox, sun, fog, fogMode, fogColor, fogDensity, fogStart, fogEnd, reflectionIntensity, defaultReflectionMode, reflectionBounces …), bakeSettings (scene LightingSettings asset: bakedGI, realtimeGI, lightmapper, lightmapResolution, lightmapMaxSize, lightmapPadding, mixedBakeMode, directionality, ao, maxBounces, directSamples, indirectSamples, environmentSamples …; enums by C# name, e.g. lightmapper:'ProgressiveCPU'), lightingSettingsPath (create + assign a LightingSettings asset when the scene has none)}; bake_lighting {async (default true: Lightmapping.BakeAsync, poll manage_rendering {action:\"bake_status\"} / stop with {action:\"bake_cancel\"}), wait:true blocks with progress until done (unity_cancel or detach:true + unity_job also work), async:false = blocking Lightmapping.Bake}; bake_reflection_probes {target?} (baked/custom probes → EXR next to the scene; realtime probes re-rendered); clear_baked (Lightmapping.Clear — deletes baked lightmaps, REQUIRES confirm:true).")]
        [MCPParam("action", Required = true, EnumValues = new[]
        {
            "pipeline_info", "set_pipeline_asset", "create_urp_asset", "get_asset_settings", "set_asset_settings",
            "list_volumes", "create_volume", "create_profile", "get_profile", "list_override_types", "add_override", "set_override", "remove_override",
            "get_camera", "set_camera",
            "list_renderer_features", "add_renderer_feature", "set_renderer_feature", "remove_renderer_feature",
            "get_lighting", "set_lighting", "bake_lighting", "bake_status", "bake_cancel", "bake_reflection_probes", "clear_baked"
        }, Description = "Action to perform (see the tool description).")]
        [MCPParam("asset", JsonSchema = HandleSchema, Description = "set_pipeline_asset: the RenderPipelineAsset handle (path/guid/globalId) or 'none' for Built-in. get/set_asset_settings, list_renderer_features (index form): the pipeline asset (default: the active one).")]
        [MCPParam("qualityLevel", JsonSchema = NameOrIndexSchema, Description = "set_pipeline_asset: quality level index or name, 'current', or 'all' (Graphics default + every level). Omitted: the Graphics default asset only.")]
        [MCPParam("assetPath", Description = "create_urp_asset: NEW pipeline asset path (authoring-root confined, '.asset' appended).")]
        [MCPParam("rendererPath", Description = "create_urp_asset: NEW renderer data path (default '<assetPath>_Renderer.asset').")]
        [MCPParam("activate", Type = "boolean", Description = "create_urp_asset: also assign it as the Graphics default AND on every quality level (= set_pipeline_asset qualityLevel:'all').")]
        [MCPParam("properties", Type = "object", Description = "{alias or serialized path: value}: pipeline asset (create_urp_asset/set_asset_settings), camera (set_camera), feature fields (add/set_renderer_feature) or RenderSettings (set_lighting). Unknown keys fail with did-you-mean; nothing changes.")]
        [MCPParam("bakeSettings", Type = "object", Description = "set_lighting: LightingSettings values {alias or m_ path: value}.")]
        [MCPParam("lightingSettingsPath", Description = "set_lighting: create a LightingSettings asset at this path and assign it to the active scene (when it has none, or to replace it).")]
        [MCPParam("filter", Description = "get_asset_settings: also dump every serialized property whose path contains this text ('*' = all).")]
        [MCPParam("target", JsonSchema = HandleSchema, Description = "create_volume: existing GameObject to add the Volume to. get_profile/add/set/remove_override: a Volume (GameObject or component) whose profile is used. bake_reflection_probes: one ReflectionProbe.")]
        [MCPParam("name", Description = "create_volume: name of the new GameObject. add_renderer_feature/set_renderer_feature: the feature's (new) display name.")]
        [MCPParam("mode", EnumValues = new[] { "global", "local" }, Description = "create_volume: global (default) or local (blends inside a collider).")]
        [MCPParam("shape", EnumValues = new[] { "box", "sphere" }, Description = "create_volume mode local: collider shape (default box).")]
        [MCPParam("size", JsonSchema = SizeSchema, Description = "create_volume mode local: box size [x,y,z] / {x,y,z} or sphere radius (default 10).")]
        [MCPParam("priority", Type = "number", Description = "create_volume: Volume priority (default 0).")]
        [MCPParam("weight", Type = "number", Description = "create_volume: Volume weight 0..1 (default 1).")]
        [MCPParam("blendDistance", Type = "number", Description = "create_volume (local): blend distance (default 0).")]
        [MCPParam("profile", JsonSchema = HandleSchema, Description = "VolumeProfile handle (asset path/guid). create_volume: existing profile to use; get_profile/*_override: the profile to read/edit.")]
        [MCPParam("profilePath", Description = "create_volume/create_profile: NEW VolumeProfile asset path (authoring-root confined).")]
        [MCPParam("overrides", Type = "object", Description = "create_volume/create_profile: {OverrideType: {parameter: value}} added in the same call, e.g. {\"Bloom\": {\"intensity\": 1.5}, \"Vignette\": {\"intensity\": 0.4}}.")]
        [MCPParam("type", Description = "add/set/remove_override: VolumeComponent type (Bloom, ColorAdjustments, …). add_renderer_feature: ScriptableRendererFeature type. set/remove_renderer_feature: alternative to feature.")]
        [MCPParam("parameters", Type = "object", Description = "add_override/set_override: {parameter: value} or {parameter: {value, overrideState}}.")]
        [MCPParam("active", Type = "boolean", Description = "add/set_override: the override's active toggle. add/set_renderer_feature: the feature's active toggle.")]
        [MCPParam("camera", JsonSchema = HandleSchema, Description = "get_camera/set_camera: Camera GameObject or component handle (default: Camera.main, else the first camera).")]
        [MCPParam("renderer", JsonSchema = HandleSchema, Description = "*_renderer_feature(s): UniversalRendererData handle, or index into the pipeline asset's renderer list (default: its default renderer).")]
        [MCPParam("feature", JsonSchema = NameOrIndexSchema, Description = "set/remove_renderer_feature: feature name, index, or type name.")]
        [MCPParam("async", Type = "boolean", Description = "bake_lighting: true (default) starts Lightmapping.BakeAsync and returns; false runs the blocking Lightmapping.Bake.")]
        [MCPParam("wait", Type = "boolean", Description = "bake_lighting: block (async bake) until it finishes, reporting progress; unity_cancel cancels the bake.")]
        [MCPParam("timeoutSeconds", Type = "number", Description = "bake_lighting wait:true: give up waiting after this many seconds (default 300; the bake keeps running).")]
        [MCPParam("overwrite", Type = "boolean", Description = "create_urp_asset/create_profile/create_volume: replace an existing asset at the path (also needs confirm:true).")]
        [MCPParam("confirm", Type = "boolean", Description = "Required for clear_baked and with overwrite:true.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Mutations: validate and describe the change (before/after) without applying it.")]
        internal static object ManageRendering(Dictionary<string, object> args)
        {
            if (ToolRegistry.RequireObjectArgs(args, "properties", "overrides", "bakeSettings") is Dictionary<string, object> notAnObject) return notAnObject;
            var action = ToolRegistry.GetString(args, "action");
            switch (action)
            {
                case "pipeline_info": return PipelineInfo();
                case "set_pipeline_asset": return SetPipelineAsset(args);
                case "create_urp_asset": return CreateUrpAsset(args);
                case "get_asset_settings": return GetAssetSettings(args);
                case "set_asset_settings": return SetAssetSettings(args);
                case "list_volumes": return ListVolumes(args);
                case "create_volume": return CreateVolume(args);
                case "create_profile": return CreateProfile(args);
                case "get_profile": return GetProfile(args);
                case "list_override_types": return ListOverrideTypes(args);
                case "add_override": return AddOverride(args);
                case "set_override": return SetOverride(args);
                case "remove_override": return RemoveOverride(args);
                case "get_camera": return GetCamera(args);
                case "set_camera": return SetCamera(args);
                case "list_renderer_features": return ListRendererFeatures(args);
                case "add_renderer_feature": return AddRendererFeature(args);
                case "set_renderer_feature": return SetRendererFeature(args);
                case "remove_renderer_feature": return RemoveRendererFeature(args);
                case "get_lighting": return GetLighting(args);
                case "set_lighting": return SetLighting(args);
                case "bake_lighting": return BakeLighting(args);
                case "bake_status": return BakeStatus();
                case "bake_cancel": return BakeCancel(args);
                case "bake_reflection_probes": return BakeReflectionProbes(args);
                case "clear_baked": return ClearBaked(args);
                default: return ToolError.InvalidArgs($"Unknown action: {action}");
            }
        }

        // ── Package availability ──────────────────────────────────────

#if UNITY_MCP_HAS_URP
        internal const bool UrpAvailable = true;
#else
        internal const bool UrpAvailable = false;
#endif
#if UNITY_MCP_HAS_SRP_CORE
        internal const bool SrpCoreAvailable = true;
#else
        internal const bool SrpCoreAvailable = false;
#endif

        internal static Dictionary<string, object> UrpNotSupported(string action) =>
            ToolError.Make(ToolErrorCodes.NotSupported,
                $"manage_rendering {action} needs the Universal Render Pipeline package ({UrpPackage} 17+, Unity 6), which is not installed in this project.",
                $"Install it with manage_packages {{action:'add', packageName:'{UrpPackage}'}} (the editor reloads), then create and activate an asset with create_urp_asset {{assetPath:'Rendering/URP.asset', activate:true}}.",
                false, new Dictionary<string, object> { { "package", UrpPackage } });

        internal static Dictionary<string, object> CoreNotSupported(string action) =>
            ToolError.Make(ToolErrorCodes.NotSupported,
                $"manage_rendering {action} needs the Volume framework from a Scriptable Render Pipeline ({CorePackage} 17+, pulled in by URP or HDRP), which is not installed in this project.",
                $"Install URP with manage_packages {{action:'add', packageName:'{UrpPackage}'}}; the Built-in pipeline has no Volume framework (its post-processing is the separate Post Processing v2 package).",
                false, new Dictionary<string, object> { { "package", CorePackage } });

        // ── Pipeline kind / description ───────────────────────────────

        /// <summary>"Built-in" | "URP" | "HDRP" | "Custom" from a pipeline asset's type (null → Built-in).</summary>
        internal static string PipelineKind(Type assetType)
        {
            if (assetType == null) return "Built-in";
            // The pipeline packages are optional. Match their asset types without linking either assembly.
            if (assetType.FullName == "UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset" &&
                assetType.Assembly.GetName().Name == "Unity.RenderPipelines.Universal.Runtime") return "URP";
            if (assetType.FullName == "UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset" &&
                assetType.Assembly.GetName().Name == "Unity.RenderPipelines.HighDefinition.Runtime") return "HDRP";
            return "Custom";
        }

        internal static Dictionary<string, object> DescribeAsset(UnityEngine.Object asset)
        {
            if (asset == null) return null;
            var d = ObjectRefResolver.Describe(asset);
            d["kind"] = PipelineKind(asset.GetType());
            d["fullType"] = asset.GetType().FullName;
            return d;
        }

        // ── Aliases (friendly names → serialized paths) ───────────────

        /// <summary>URP asset aliases, in the order the curated key settings are reported.</summary>
        internal static readonly (string alias, string path)[] UrpAssetAliases =
        {
            ("hdr", "m_SupportsHDR"),
            ("hdrPrecision", "m_HDRColorBufferPrecision"),
            ("msaa", "m_MSAA"),
            ("renderScale", "m_RenderScale"),
            ("upscalingFilter", "m_UpscalingFilter"),
            ("shadowDistance", "m_ShadowDistance"),
            ("shadowCascades", "m_ShadowCascadeCount"),
            ("mainLightShadows", "m_MainLightShadowsSupported"),
            ("mainLightShadowResolution", "m_MainLightShadowmapResolution"),
            ("additionalLights", "m_AdditionalLightsRenderingMode"),
            ("additionalLightShadows", "m_AdditionalLightShadowsSupported"),
            ("softShadows", "m_SoftShadowsSupported"),
            ("depthTexture", "m_RequireDepthTexture"),
            ("opaqueTexture", "m_RequireOpaqueTexture"),
            ("srpBatcher", "m_UseSRPBatcher"),
            ("dynamicBatching", "m_SupportsDynamicBatching"),
            ("colorGradingMode", "m_ColorGradingMode"),
            ("volumeProfile", "m_VolumeProfile"),
            ("defaultRendererIndex", "m_DefaultRendererIndex"),
            ("renderers", "m_RendererDataList"),
            // extra spellings (not reported as separate key settings)
            ("supportsHDR", "m_SupportsHDR"),
            ("cascadeCount", "m_ShadowCascadeCount"),
            ("shadowCascadeCount", "m_ShadowCascadeCount"),
            ("requireDepthTexture", "m_RequireDepthTexture"),
            ("requireOpaqueTexture", "m_RequireOpaqueTexture"),
            ("useSRPBatcher", "m_UseSRPBatcher"),
            ("defaultRenderer", "m_DefaultRendererIndex"),
            ("rendererList", "m_RendererDataList"),
        };

        /// <summary>Number of leading UrpAssetAliases entries that make up the curated keySettings.</summary>
        internal const int UrpKeySettingCount = 20;

        /// <summary>
        /// Rewrite alias keys (case-insensitive, also ignoring '_'/' ') to their
        /// serialized path when that path exists on <paramref name="so"/>; other
        /// keys pass through untouched for SerializedEdit (m_ convention, did-you-mean).
        /// </summary>
        internal static Dictionary<string, object> ApplyAliases(Dictionary<string, object> properties, IEnumerable<(string alias, string path)> aliases, Func<string, bool> pathExists)
        {
            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            if (properties == null) return result;
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (alias, path) in aliases)
            {
                var k = NormalizeKey(alias);
                if (!map.ContainsKey(k)) map[k] = path;
            }
            foreach (var kv in properties)
            {
                var key = kv.Key;
                if (map.TryGetValue(NormalizeKey(key), out var path) && (pathExists == null || pathExists(path)))
                    key = path;
                result[key] = kv.Value;
            }
            return result;
        }

        internal static string NormalizeKey(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
                if (char.IsLetterOrDigit(c) || c == '.' || c == '[' || c == ']') sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }

        /// <summary>Apply aliased <paramref name="properties"/> through SerializedEdit; problems mention the aliases.</summary>
        internal static bool TryApplyAliased(SerializedObject so, Dictionary<string, object> properties, IEnumerable<(string alias, string path)> aliases,
            List<object> changes, List<object> problems, IDictionary<string, Type> enumHints = null)
        {
            var rewritten = ApplyAliases(properties, aliases, p => so.FindProperty(p) != null);
            // Report each change / problem under the key the caller used ("hdr", not "m_SupportsHDR").
            var original = new Dictionary<string, string>(StringComparer.Ordinal);
            if (properties != null)
                foreach (var key in properties.Keys)
                {
                    var single = ApplyAliases(new Dictionary<string, object> { { key, null } }, aliases, p => so.FindProperty(p) != null);
                    var rk = single.Keys.First();
                    if (rk != key) original[rk] = key;
                }
            var changeStart = changes.Count;
            var ok = TryConvertEnumNames(so, rewritten, enumHints ?? new Dictionary<string, Type>(), problems)
                     && SerializedEdit.TryApply(so, rewritten, changes, problems);
            foreach (var d in changes.Skip(changeStart).Concat(problems).OfType<Dictionary<string, object>>())
                if (d.TryGetValue("property", out var pk) && pk is string ps && original.TryGetValue(ps, out var orig)) d["property"] = orig;
            if (!ok && aliases != null)
            {
                var names = aliases.Where(a => so.FindProperty(a.path) != null).Select(a => a.alias).Distinct().ToList();
                foreach (var p in problems.OfType<Dictionary<string, object>>())
                {
                    if (!p.ContainsKey("didYouMean") && p.TryGetValue("property", out var key) && key is string ks)
                    {
                        var guess = StringSuggest.Closest(ks, names);
                        if (guess != null) p["didYouMeanAlias"] = guess;
                    }
                    if (names.Count > 0) p["aliases"] = names.Cast<object>().ToList();
                }
            }
            return ok;
        }

        /// <summary>
        /// Some settings objects serialize enums as plain ints (RenderSettings.m_AmbientMode,
        /// LightingSettings.m_BakeBackend, …): turn enum NAMES given for those paths into
        /// their numeric value (case-insensitive, did-you-mean) so SerializedEdit can write them.
        /// </summary>
        internal static bool TryConvertEnumNames(SerializedObject so, Dictionary<string, object> properties, IDictionary<string, Type> enumHints, List<object> problems)
        {
            foreach (var key in properties.Keys.ToList())
            {
                if (!(properties[key] is string s) || long.TryParse(s.Trim(), out _)) continue;
                var prop = SerializedEdit.FindProperty(so, key);
                if (prop == null) continue;
                enumHints.TryGetValue(prop.propertyPath, out var enumType);
                if (prop.propertyType == SerializedPropertyType.Enum)
                {
                    // Native enums report display-style names ("Progressive CPU"): accept the C# name too.
                    var enumNames = prop.enumNames ?? Array.Empty<string>();
                    var display = prop.enumDisplayNames ?? Array.Empty<string>();
                    if (enumNames.Concat(display).Any(n => string.Equals(n, s.Trim(), StringComparison.OrdinalIgnoreCase))) continue;
                    if (enumType != null && TryParseEnumName(enumType, s, out var hinted)) { properties[key] = hinted; continue; }
                    var idx = Array.FindIndex(enumNames, n => Norm(n) == Norm(s));
                    if (idx < 0) idx = Array.FindIndex(display, n => Norm(n) == Norm(s));
                    if (idx >= 0) properties[key] = enumNames[idx];
                    continue; // SerializedEdit reports a miss with did-you-mean
                }
                if (enumType == null || prop.propertyType != SerializedPropertyType.Integer) continue;
                if (TryParseEnumName(enumType, s, out var value)) { properties[key] = value; continue; }
                var names = Enum.GetNames(enumType);
                var guess = StringSuggest.Closest(s.Trim(), names);
                var problem = new Dictionary<string, object>
                {
                    { "property", key },
                    { "error", $"'{s}' is not a {enumType.Name} value" + (guess != null ? $" (did you mean '{guess}'?)" : "") + $"; values: {string.Join(", ", names)}." },
                    { "values", names.Cast<object>().ToList() }
                };
                if (guess != null) problem["didYouMean"] = guess;
                problems.Add(problem);
            }
            return problems.Count == 0;
        }

        internal static bool TryParseEnumName(Type enumType, string name, out long value)
        {
            value = 0;
            var trimmed = (name ?? "").Trim();
            foreach (var n in Enum.GetNames(enumType))
            {
                if (!string.Equals(n, trimmed, StringComparison.OrdinalIgnoreCase) && Norm(n) != Norm(trimmed)) continue;
                value = Convert.ToInt64(Enum.Parse(enumType, n), System.Globalization.CultureInfo.InvariantCulture);
                return true;
            }
            return false;
        }

        internal static Dictionary<string, object> PropertyError(string what, List<object> problems, string suggestion) =>
            ToolError.Make(ToolErrorCodes.InvalidArgs,
                $"{what}: nothing was changed — " + SerializedEdit.Summarize(problems),
                suggestion, false,
                new Dictionary<string, object> { { "propertyProblems", problems } });

        internal static Dictionary<string, object> Curated(SerializedObject so, IEnumerable<(string alias, string path)> aliases, int count, IDictionary<string, Type> enumHints = null)
        {
            var d = new Dictionary<string, object>();
            foreach (var (alias, path) in aliases.Take(count))
            {
                var p = so.FindProperty(path);
                if (p == null) continue;
                if (enumHints != null && (p.propertyType == SerializedPropertyType.Integer || p.propertyType == SerializedPropertyType.Enum)
                    && enumHints.TryGetValue(path, out var enumType) && Enum.IsDefined(enumType, ToEnumUnderlying(enumType, p.intValue)))
                    d[alias] = Enum.GetName(enumType, ToEnumUnderlying(enumType, p.intValue));
                else d[alias] = SnapshotValue(p);
            }
            return d;
        }

        /// <summary>SerializedEdit.Snapshot, with LayerMasks as a list of layer names ("Everything" / [] for all / none) that set accepts back.</summary>
        internal static object SnapshotValue(SerializedProperty p)
        {
            if (p.propertyType != SerializedPropertyType.LayerMask) return SerializedEdit.Snapshot(p);
            var mask = p.intValue;
            if (mask == -1) return "Everything";
            var layers = new List<object>();
            for (var i = 0; i < 32; i++)
            {
                if ((mask & (1 << i)) == 0) continue;
                var n = LayerMask.LayerToName(i);
                layers.Add(string.IsNullOrEmpty(n) ? (object)i : n);
            }
            return layers;
        }

        private static object ToEnumUnderlying(Type enumType, int value) =>
            Convert.ChangeType(value, Enum.GetUnderlyingType(enumType), System.Globalization.CultureInfo.InvariantCulture);

        internal static Dictionary<string, object> DumpFiltered(SerializedObject so, string filter)
        {
            var data = new Dictionary<string, object>();
            var all = filter == "*";
            var it = so.GetIterator();
            if (it.NextVisible(true))
            {
                do
                {
                    if (it.propertyPath == "m_Script") continue;
                    if (!all && it.propertyPath.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    data[it.propertyPath] = ObjectDataTools.SerializeProperty(it.Copy(), 0);
                } while (it.NextVisible(false));
            }
            return data;
        }

        // ── Type-name matching (pure) ─────────────────────────────────

        /// <summary>
        /// Indices of the candidates whose names best match <paramref name="query"/>:
        /// exact (ordinal) → case-insensitive → normalized (letters/digits only)
        /// → normalized with common suffixes stripped. Empty when nothing matches.
        /// </summary>
        internal static List<int> MatchNames(string query, IList<string[]> namesPerCandidate, string[] stripSuffixes = null)
        {
            var hits = new List<int>();
            if (string.IsNullOrWhiteSpace(query) || namesPerCandidate == null) return hits;
            query = query.Trim();
            Func<string, string, bool>[] tiers =
            {
                (q, n) => string.Equals(q, n, StringComparison.Ordinal),
                (q, n) => string.Equals(q, n, StringComparison.OrdinalIgnoreCase),
                (q, n) => Norm(q) == Norm(n),
                (q, n) => Strip(Norm(q), stripSuffixes) == Strip(Norm(n), stripSuffixes),
            };
            foreach (var tier in tiers)
            {
                for (var i = 0; i < namesPerCandidate.Count; i++)
                {
                    var names = namesPerCandidate[i];
                    if (names == null) continue;
                    if (names.Any(n => !string.IsNullOrEmpty(n) && tier(query, n))) hits.Add(i);
                }
                if (hits.Count > 0) return hits;
            }
            return hits;
        }

        private static string Norm(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var c in s) if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }

        private static string Strip(string normalized, string[] suffixes)
        {
            if (suffixes == null) return normalized;
            foreach (var s in suffixes)
            {
                var ns = Norm(s);
                if (ns.Length > 0 && normalized.Length > ns.Length && normalized.EndsWith(ns, StringComparison.Ordinal))
                    return normalized.Substring(0, normalized.Length - ns.Length);
            }
            return normalized;
        }

        /// <summary>
        /// Resolve a type among <paramref name="candidates"/> (each with its alias
        /// names). Ties are broken by <paramref name="preference"/> (higher wins);
        /// a remaining tie is ambiguous. Misses carry didYouMean + the valid names.
        /// </summary>
        internal static Type ResolveNamedType(string query, List<(Type type, string[] names)> candidates, string kind, string[] stripSuffixes,
            Func<Type, int> preference, out Dictionary<string, object> error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(query))
            {
                error = ToolError.InvalidArgs($"'type' is required: a {kind} type name.", null,
                    "Valid: " + string.Join(", ", candidates.Select(c => c.type.Name).Distinct().OrderBy(n => n)));
                return null;
            }
            var hits = MatchNames(query, candidates.Select(c => c.names).ToList(), stripSuffixes);
            if (hits.Count == 1) return candidates[hits[0]].type;
            if (hits.Count > 1)
            {
                var types = hits.Select(i => candidates[i].type).Distinct().ToList();
                if (types.Count == 1) return types[0];
                if (preference != null)
                {
                    var best = types.Max(preference);
                    var top = types.Where(t => preference(t) == best).ToList();
                    if (top.Count == 1) return top[0];
                }
                error = ToolError.Make(ToolErrorCodes.InvalidArgs,
                    $"{kind} type '{query}' is ambiguous ({types.Count} matches) — pass the full name.", "Use one of the listed full names.", false,
                    new Dictionary<string, object> { { "candidates", types.Select(t => (object)t.FullName).ToList() } });
                return null;
            }
            var allNames = candidates.SelectMany(c => c.names).Where(n => !string.IsNullOrEmpty(n)).Distinct().ToList();
            var guess = StringSuggest.Closest(query, allNames, Math.Max(3, query.Length / 3));
            Type guessType = null;
            if (guess != null)
            {
                var gi = MatchNames(guess, candidates.Select(c => c.names).ToList());
                if (gi.Count > 0) guessType = candidates[gi[0]].type;
            }
            var extra = new Dictionary<string, object>
            {
                { "valid", candidates.Select(c => (object)c.type.Name).Distinct().OrderBy(n => (string)n).ToList() }
            };
            if (guessType != null) extra["didYouMean"] = guessType.Name;
            error = ToolError.Make(ToolErrorCodes.InvalidArgs,
                $"Unknown {kind} type '{query}'" + (guessType != null ? $" — did you mean '{guessType.Name}'?" : "."),
                guessType != null ? $"Did you mean '{guessType.Name}'?" : "Pick one of the listed types.", false, extra);
            return null;
        }

        // ── Asset resolution ──────────────────────────────────────────

        internal static UnityEngine.Object ResolveHandle(object raw, out string reason)
        {
            reason = null;
            var h = ObjectRefResolver.ParseHandle(raw);
            if (h.IsEmpty) { reason = "empty handle"; return null; }
            var o = ObjectRefResolver.Resolve(h, out reason);
            if (o == null && reason == null) reason = $"{h} not found";
            return o;
        }

        /// <summary>The `asset` argument, else the active (effective) pipeline asset.</summary>
        internal static RenderPipelineAsset ResolvePipelineAsset(Dictionary<string, object> args, out Dictionary<string, object> error)
        {
            error = null;
            if (args.TryGetValue("asset", out var raw) && raw != null && raw.ToString().Length > 0)
            {
                var o = ResolveHandle(raw, out var why);
                if (o == null)
                {
                    error = ToolError.NotFound($"Pipeline asset {raw}", new[] { why }, "Pass the asset path or guid of a RenderPipelineAsset (pipeline_info lists the assigned ones).");
                    return null;
                }
                if (!(o is RenderPipelineAsset rpa))
                {
                    error = ToolError.InvalidArgs($"'{o.name}' is a {o.GetType().Name}, not a RenderPipelineAsset.");
                    return null;
                }
                return rpa;
            }
            var current = GraphicsSettings.currentRenderPipeline;
            if (current == null)
                error = ToolError.Make(ToolErrorCodes.NotSupported,
                    "The Built-in Render Pipeline is active: there is no pipeline asset to read.",
                    "Pass asset, or create and activate one: create_urp_asset {assetPath:'Rendering/URP.asset', activate:true}.", false);
            return current;
        }

        // ── pipeline_info ─────────────────────────────────────────────

        private static object PipelineInfo()
        {
            var current = GraphicsSettings.currentRenderPipeline;
            var def = GraphicsSettings.defaultRenderPipeline;
            var names = QualitySettings.names;
            var currentLevel = QualitySettings.GetQualityLevel();
            var levels = new List<object>();
            for (var i = 0; i < names.Length; i++)
            {
                var a = QualitySettings.GetRenderPipelineAssetAt(i);
                var eff = a != null ? a : def;
                levels.Add(new Dictionary<string, object>
                {
                    { "index", i },
                    { "name", names[i] },
                    { "current", i == currentLevel },
                    { "asset", a != null ? DescribeAsset(a) : null },
                    { "effectiveKind", PipelineKind(eff != null ? eff.GetType() : null) },
                    { "effectiveAsset", eff != null ? AssetDatabase.GetAssetPath(eff) : null }
                });
            }

            var result = new Dictionary<string, object>
            {
                { "pipeline", PipelineKind(current != null ? current.GetType() : null) },
                { "currentAsset", DescribeAsset(current) },
                { "defaultAsset", DescribeAsset(def) },
                { "currentQualityLevel", currentLevel },
                { "qualityLevels", levels },
                { "colorSpace", PlayerSettings.colorSpace.ToString() },
                { "graphicsDevice", SystemInfo.graphicsDeviceType.ToString() },
                { "graphicsAPIs", PlayerSettings.GetGraphicsAPIs(EditorUserBuildSettings.activeBuildTarget).Select(g => (object)g.ToString()).ToList() },
                { "packages", new Dictionary<string, object>
                    {
                        { "urp", UrpAvailable },
                        { "srpCore", SrpCoreAvailable },
                        { "hdrp", FindTypeByName("UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset") != null }
                    }
                },
                { "supports", new Dictionary<string, object>
                    {
                        { "volumes", SrpCoreAvailable },
                        { "urpAuthoring", UrpAvailable },
                        { "lighting", true }
                    }
                }
            };

            if (current != null)
            {
                var so = new SerializedObject(current);
                var key = Curated(so, UrpAssetAliases, UrpKeySettingCount);
                key.Remove("renderers");
                result["keySettings"] = key;
                var renderers = DescribeRenderers(so);
                if (renderers != null) result["renderers"] = renderers;
                if (PipelineKind(current.GetType()) == "HDRP")
                    result["note"] = "HDRP is reported read-only here: get/set_asset_settings and the Volume actions work on HDRP assets; URP-specific authoring (create_urp_asset, renderer features, set_camera) does not apply.";
            }
            else
            {
                result["note"] = "Built-in Render Pipeline: URP authoring needs a URP asset — create_urp_asset {assetPath, activate:true}" + (UrpAvailable ? "." : $" after installing {UrpPackage}.");
            }
            return result;
        }

        /// <summary>m_RendererDataList of a URP-like asset (null when the asset has none).</summary>
        internal static List<object> DescribeRenderers(SerializedObject assetSo)
        {
            var list = assetSo.FindProperty("m_RendererDataList");
            if (list == null || !list.isArray) return null;
            var defIndex = assetSo.FindProperty("m_DefaultRendererIndex")?.intValue ?? 0;
            var result = new List<object>();
            for (var i = 0; i < list.arraySize; i++)
            {
                var r = list.GetArrayElementAtIndex(i).objectReferenceValue;
                var d = new Dictionary<string, object> { { "index", i }, { "default", i == defIndex } };
                if (r == null) d["missing"] = true;
                else
                {
                    foreach (var kv in ObjectRefResolver.Describe(r)) d[kv.Key] = kv.Value;
                    var features = new SerializedObject(r).FindProperty("m_RendererFeatures");
                    if (features != null) d["featureCount"] = features.arraySize;
                }
                result.Add(d);
            }
            return result;
        }

        /// <summary>A loaded RenderPipelineAsset subclass by full name (detects HDRP without referencing it).</summary>
        internal static Type FindTypeByName(string fullName) =>
            TypeCache.GetTypesDerivedFrom<RenderPipelineAsset>().FirstOrDefault(t => t.FullName == fullName);

        // ── set_pipeline_asset ────────────────────────────────────────

        /// <summary>
        /// Parse qualityLevel: null → Graphics default only; "all" → default + every
        /// level; "current"; an index; or a level name (case-insensitive, did-you-mean).
        /// </summary>
        internal static bool TryParseQualityLevels(object raw, string[] names, int current, out List<int> levels, out bool includeDefault, out string error)
        {
            levels = new List<int>();
            includeDefault = false;
            error = null;
            if (raw == null || raw.ToString().Trim().Length == 0)
            {
                includeDefault = true;
                return true;
            }
            var s = raw is double d ? ((long)d).ToString() : raw.ToString().Trim();
            if (string.Equals(s, "all", StringComparison.OrdinalIgnoreCase))
            {
                includeDefault = true;
                for (var i = 0; i < names.Length; i++) levels.Add(i);
                return true;
            }
            if (string.Equals(s, "default", StringComparison.OrdinalIgnoreCase))
            {
                includeDefault = true;
                return true;
            }
            if (string.Equals(s, "current", StringComparison.OrdinalIgnoreCase))
            {
                levels.Add(current);
                return true;
            }
            if (int.TryParse(s, out var idx))
            {
                if (idx < 0 || idx >= names.Length)
                {
                    error = $"qualityLevel {idx} is out of range (0..{names.Length - 1}: {string.Join(", ", names)}).";
                    return false;
                }
                levels.Add(idx);
                return true;
            }
            var byName = Array.FindIndex(names, n => string.Equals(n, s, StringComparison.OrdinalIgnoreCase));
            if (byName >= 0)
            {
                levels.Add(byName);
                return true;
            }
            var guess = StringSuggest.Closest(s, names);
            error = $"Unknown quality level '{s}'" + (guess != null ? $" — did you mean '{guess}'?" : "") + $" Levels: {string.Join(", ", names)}; or 'all' / 'current' / 'default'.";
            return false;
        }

        private static object SetPipelineAsset(Dictionary<string, object> args)
        {
            if (!args.TryGetValue("asset", out var raw) || raw == null || raw.ToString().Trim().Length == 0)
                return ToolError.InvalidArgs("'asset' is required: a RenderPipelineAsset handle, or 'none' for the Built-in pipeline.");
            RenderPipelineAsset asset = null;
            var s = raw.ToString().Trim();
            if (!(string.Equals(s, "none", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "builtin", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(s, "built-in", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "null", StringComparison.OrdinalIgnoreCase)))
            {
                var o = ResolveHandle(raw, out var why);
                if (o == null) return ToolError.NotFound($"Pipeline asset {raw}", new[] { why }, "Pass the asset path or guid of a RenderPipelineAsset, or 'none'.");
                asset = o as RenderPipelineAsset;
                if (asset == null) return ToolError.InvalidArgs($"'{o.name}' is a {o.GetType().Name}, not a RenderPipelineAsset.");
            }

            var names = QualitySettings.names;
            if (!TryParseQualityLevels(args.TryGetValue("qualityLevel", out var q) ? q : null, names, QualitySettings.GetQualityLevel(),
                    out var levels, out var includeDefault, out var levelError))
                return ToolError.InvalidArgs(levelError);
            return ApplyPipelineAsset(args, asset, levels, includeDefault);
        }

        internal static object ApplyPipelineAsset(Dictionary<string, object> args, RenderPipelineAsset asset, List<int> levels, bool includeDefault)
        {
            var names = QualitySettings.names;
            var changes = new List<object>();
            var defBefore = GraphicsSettings.defaultRenderPipeline;
            if (includeDefault)
                changes.Add(new Dictionary<string, object> { { "slot", "graphicsDefault" }, { "before", PathOf(defBefore) }, { "after", PathOf(asset) } });
            foreach (var i in levels)
                changes.Add(new Dictionary<string, object> { { "slot", $"quality[{i}] {names[i]}" }, { "before", PathOf(QualitySettings.GetRenderPipelineAssetAt(i)) }, { "after", PathOf(asset) } });

            var target = asset == null ? "Built-in" : AssetDatabase.GetAssetPath(asset);
            var gate = MutationGate.Check(args, "set_pipeline_asset", $"assign {target} to {changes.Count} slot(s)", false,
                () => new Dictionary<string, object> { { "changes", changes } });
            if (gate != null) return gate;

            var qualityObj = ProjectSettingsTools.LoadSettings(ProjectSettingsTools.FindCategory("quality"));
            var graphicsObj = ProjectSettingsTools.LoadSettings(ProjectSettingsTools.FindCategory("graphics"));
            using (new AuthoringUndoScope("MCP set render pipeline asset"))
            {
                if (includeDefault)
                {
                    if (graphicsObj != null) Undo.RecordObject(graphicsObj, "MCP set render pipeline asset");
                    GraphicsSettings.defaultRenderPipeline = asset;
                }
                if (levels.Count > 0 && qualityObj != null)
                {
                    var so = new SerializedObject(qualityObj);
                    foreach (var i in levels)
                    {
                        var p = so.FindProperty($"m_QualitySettings.Array.data[{i}].customRenderPipeline");
                        if (p != null) p.objectReferenceValue = asset;
                    }
                    so.ApplyModifiedProperties();
                }
            }
            if (graphicsObj != null) EditorUtility.SetDirty(graphicsObj);
            if (qualityObj != null) EditorUtility.SetDirty(qualityObj);
            AssetDatabase.SaveAssets();

            var current = GraphicsSettings.currentRenderPipeline;
            var result = new Dictionary<string, object>
            {
                { "set", true },
                { "changes", changes },
                { "pipeline", PipelineKind(current != null ? current.GetType() : null) },
                { "currentAsset", DescribeAsset(current) },
                { "saved", true }
            };
            if (includeDefault && levels.Count == 0)
            {
                var cur = QualitySettings.GetQualityLevel();
                var overrideAsset = QualitySettings.GetRenderPipelineAssetAt(cur);
                if (overrideAsset != null && overrideAsset != asset)
                    result["warning"] = $"The current quality level '{names[cur]}' overrides the default with '{AssetDatabase.GetAssetPath(overrideAsset)}', so the active pipeline did not change. Use qualityLevel:'all' (or 'current').";
            }
            return result;
        }

        private static object PathOf(UnityEngine.Object o) => o == null ? "Built-in (none)" : AssetDatabase.GetAssetPath(o);

        // ── get/set_asset_settings ────────────────────────────────────

        private static object GetAssetSettings(Dictionary<string, object> args)
        {
            var asset = ResolvePipelineAsset(args, out var error);
            if (asset == null) return error;
            var so = new SerializedObject(asset);
            var result = new Dictionary<string, object>
            {
                { "asset", DescribeAsset(asset) },
                { "keySettings", Curated(so, UrpAssetAliases, UrpKeySettingCount) },
                { "aliases", UrpAssetAliases.Where(a => so.FindProperty(a.path) != null).Select(a => (object)$"{a.alias} → {a.path}").ToList() }
            };
            var renderers = DescribeRenderers(so);
            if (renderers != null) result["renderers"] = renderers;
            var filter = ToolRegistry.GetString(args, "filter");
            if (!string.IsNullOrEmpty(filter))
            {
                var data = DumpFiltered(so, filter);
                result["properties"] = data;
                result["propertyCount"] = data.Count;
            }
            else result["note"] = "filter:'shadow' (or '*' for everything) adds the matching serialized properties with their exact paths.";
            return result;
        }

        private static object SetAssetSettings(Dictionary<string, object> args)
        {
            var asset = ResolvePipelineAsset(args, out var error);
            if (asset == null) return error;
            var properties = args.TryGetValue("properties", out var raw) ? raw as Dictionary<string, object> : null;
            if (properties == null || properties.Count == 0)
                return ToolError.InvalidArgs("'properties' is required: {alias or serialized path: value}, e.g. {\"hdr\": true, \"msaa\": 4, \"renderScale\": 0.8}.");

            var so = new SerializedObject(asset);
            var changes = new List<object>();
            var problems = new List<object>();
            if (!TryApplyAliased(so, properties, UrpAssetAliases, changes, problems))
                return PropertyError($"set_asset_settings on '{asset.name}'", problems, "get_asset_settings lists the aliases; filter:'*' shows every exact path.");

            var gate = MutationGate.Check(args, "set_asset_settings", $"set {changes.Count} value(s) on {AssetDatabase.GetAssetPath(asset)}", false,
                () => new Dictionary<string, object> { { "changes", changes } });
            if (gate != null) return gate;

            using (new AuthoringUndoScope($"MCP set {asset.name} settings"))
                so.ApplyModifiedProperties();
            EditorUtility.SetDirty(asset);
            AssetDatabase.SaveAssetIfDirty(asset);
            Refresh(changes, asset);
            return new Dictionary<string, object>
            {
                { "set", true },
                { "asset", DescribeAsset(asset) },
                { "changes", changes },
                { "saved", true }
            };
        }

        /// <summary>Re-read "after" values from a fresh SerializedObject (native clamping / OnValidate).</summary>
        internal static void Refresh(List<object> changes, UnityEngine.Object target)
        {
            var fresh = new SerializedObject(target);
            foreach (var c in changes.OfType<Dictionary<string, object>>())
            {
                if (!c.TryGetValue("propertyPath", out var p) || !(p is string path)) continue;
                var prop = fresh.FindProperty(path);
                if (prop != null) c["after"] = SerializedEdit.Snapshot(prop);
            }
        }

        // ── Shared helpers for new assets ─────────────────────────────

        /// <summary>Resolve a new asset path, enforcing overwrite+confirm for an existing file. Returns false with an error/gate response.</summary>
        internal static bool TryNewAssetPath(Dictionary<string, object> args, string raw, string argName, out string assetPath, out bool exists, out Dictionary<string, object> error)
        {
            exists = false;
            if (!AuthoringAssets.TryResolveNewAssetPath(raw, ".asset", argName, out assetPath, out error)) return false;
            exists = AuthoringAssets.Exists(assetPath);
            if (exists && !ToolRegistry.GetBool(args, "overwrite"))
            {
                error = AuthoringAssets.ExistsError(assetPath, argName, "the replacement gets a new GUID; references to the old asset break");
                return false;
            }
            return true;
        }
    }
}

#endif
