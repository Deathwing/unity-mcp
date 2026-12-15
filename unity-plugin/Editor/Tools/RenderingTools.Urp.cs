// RenderingTools.Urp — URP-specific authoring for manage_rendering:
// create_urp_asset, get/set_camera (UniversalAdditionalCameraData) and the
// renderer-feature list of a UniversalRendererData. Compiled only with
// UNITY_MCP_HAS_URP (com.unity.render-pipelines.universal 17+); otherwise the
// actions answer NOT_SUPPORTED with an install hint.
//
// Renderer features mirror ScriptableRendererDataEditor.AddComponent /
// RemoveComponent: the feature is a sub-asset of the renderer data (hidden in
// the hierarchy), m_RendererFeatures and m_RendererFeatureMap (the features'
// local file ids) grow and shrink together through one SerializedObject, the
// created/destroyed sub-asset is registered with Undo, and the renderer data is
// invalidated (SetDirty) so the pipeline rebuilds its passes.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using UnityEditor;

using UnityEngine;
using UnityEngine.Rendering;
#if UNITY_MCP_HAS_URP
using UnityEngine.Rendering.Universal;
#endif

namespace UnityMCP
{
    internal static partial class RenderingTools
    {
        internal static readonly (string alias, string path)[] CameraAliases =
        {
            ("postProcessing", "m_RenderPostProcessing"),
            ("renderPostProcessing", "m_RenderPostProcessing"),
            ("antialiasing", "m_Antialiasing"),
            ("antialiasingMode", "m_Antialiasing"),
            ("antialiasingQuality", "m_AntialiasingQuality"),
            ("renderer", "m_RendererIndex"),
            ("rendererIndex", "m_RendererIndex"),
            ("stopNaN", "m_StopNaN"),
            ("stopNaNs", "m_StopNaN"),
            ("dithering", "m_Dithering"),
            ("renderShadows", "m_RenderShadows"),
            ("depthTexture", "m_RequiresDepthTextureOption"),
            ("requiresDepthTexture", "m_RequiresDepthTextureOption"),
            ("opaqueTexture", "m_RequiresOpaqueTextureOption"),
            ("requiresOpaqueTexture", "m_RequiresOpaqueTextureOption"),
            ("volumeLayerMask", "m_VolumeLayerMask"),
            ("volumeTrigger", "m_VolumeTrigger"),
            ("volumeUpdateMode", "m_VolumeFrameworkUpdateModeOption"),
            ("cameraType", "m_CameraType"),
            ("renderType", "m_CameraType"),
            ("clearDepth", "m_ClearDepth"),
            ("allowHDROutput", "m_AllowHDROutput"),
            ("allowXRRendering", "m_AllowXRRendering"),
        };

        internal static readonly string[] FeatureSuffixes = { "RendererFeature", "Feature", "Renderer Feature" };

#if UNITY_MCP_HAS_URP

        // ── create_urp_asset ──────────────────────────────────────────

        internal const string DefaultPostProcessDataPath = "Packages/com.unity.render-pipelines.universal/Runtime/Data/PostProcessData.asset";

        private static object CreateUrpAsset(Dictionary<string, object> args)
        {
            if (!TryNewAssetPath(args, ToolRegistry.GetString(args, "assetPath"), "assetPath", out var assetPath, out var assetExists, out var error)) return error;
            var rendererRaw = ToolRegistry.GetString(args, "rendererPath");
            if (string.IsNullOrEmpty(rendererRaw))
                rendererRaw = assetPath.Substring(0, assetPath.Length - ".asset".Length) + "_Renderer.asset";
            if (!TryNewAssetPath(args, rendererRaw, "rendererPath", out var rendererPath, out var rendererExists, out error)) return error;
            if (string.Equals(assetPath, rendererPath, StringComparison.OrdinalIgnoreCase))
                return ToolError.InvalidArgs("assetPath and rendererPath must differ.");

            var properties = args.TryGetValue("properties", out var rawProps) ? rawProps as Dictionary<string, object> : null;
            var activate = ToolRegistry.GetBool(args, "activate");

            // Validate the property values on a throwaway instance first (all-or-nothing).
            var changes = new List<object>();
            if (properties != null && properties.Count > 0)
            {
                var probe = ScriptableObject.CreateInstance<UniversalRenderPipelineAsset>();
                try
                {
                    var problems = new List<object>();
                    if (!TryApplyAliased(new SerializedObject(probe), properties, UrpAssetAliases, changes, problems))
                        return PropertyError("create_urp_asset", problems, "get_asset_settings on any URP asset lists the aliases; exact m_ paths work too.");
                }
                finally { UnityEngine.Object.DestroyImmediate(probe); }
            }

            var replacing = assetExists || rendererExists;
            var gate = MutationGate.Check(args, "create_urp_asset",
                $"create URP asset '{assetPath}' with renderer '{rendererPath}'" + (replacing ? " REPLACING existing asset(s) (new GUIDs)" : "") + (activate ? " and activate it on the Graphics default + every quality level" : ""),
                replacing, () => new Dictionary<string, object> { { "assetPath", assetPath }, { "rendererPath", rendererPath }, { "changes", changes } });
            if (gate != null) return gate;

            if (!AuthoringAssets.EnsureParentFolders(assetPath, out var folderError) || !AuthoringAssets.EnsureParentFolders(rendererPath, out folderError))
                return ToolError.Make(ToolErrorCodes.ToolError, folderError);
            if (assetExists) AssetDatabase.DeleteAsset(assetPath);
            if (rendererExists) AssetDatabase.DeleteAsset(rendererPath);

            // Same steps as UniversalRenderPipelineAsset.CreateRendererAsset + Create.
            var rendererData = ScriptableObject.CreateInstance<UniversalRendererData>();
            rendererData.postProcessData = AssetDatabase.LoadAssetAtPath<PostProcessData>(DefaultPostProcessDataPath);
            AssetDatabase.CreateAsset(rendererData, rendererPath);
            try { ResourceReloader.ReloadAllNullIn(rendererData, UniversalRenderPipelineAsset.packagePath); } catch (Exception) { /* best effort, as in URP */ }

            var asset = UniversalRenderPipelineAsset.Create(rendererData);
            if (properties != null && properties.Count > 0)
            {
                changes.Clear();
                var so = new SerializedObject(asset);
                TryApplyAliased(so, properties, UrpAssetAliases, changes, new List<object>());
                so.ApplyModifiedPropertiesWithoutUndo();
            }
            AssetDatabase.CreateAsset(asset, assetPath);
            EditorUtility.SetDirty(rendererData);
            AssetDatabase.SaveAssets();

            var result = new Dictionary<string, object>
            {
                { "created", assetPath },
                { "asset", DescribeAsset(asset) },
                { "renderer", ObjectRefResolver.Describe(rendererData) },
                { "changes", changes },
                { "overwritten", replacing }
            };
            if (activate)
            {
                var levels = Enumerable.Range(0, QualitySettings.names.Length).ToList();
                var applied = ApplyPipelineAsset(new Dictionary<string, object>(), asset, levels, true) as Dictionary<string, object>;
                result["activated"] = applied;
            }
            else result["next"] = "Activate it with set_pipeline_asset {asset:'" + assetPath + "', qualityLevel:'all'} (or pass activate:true).";
            return result;
        }

        // ── get/set_camera ────────────────────────────────────────────

        private static Camera ResolveCamera(Dictionary<string, object> args, out Dictionary<string, object> error)
        {
            error = null;
            if (args.TryGetValue("camera", out var raw) && raw != null && raw.ToString().Length > 0)
            {
                var o = ResolveHandle(raw, out var why);
                var cam = o as Camera ?? (o as GameObject)?.GetComponent<Camera>() ?? (o as Component)?.GetComponent<Camera>();
                if (cam == null)
                    error = o == null
                        ? ToolError.NotFound($"Camera {raw}", new[] { why }, "Pass a Camera GameObject (hierarchy path / globalId / name).")
                        : ToolError.InvalidArgs($"'{o.name}' has no Camera component.");
                return cam;
            }
            var main = Camera.main;
            if (main != null) return main;
            var any = ScreenGeometry.FindAll<Camera>().FirstOrDefault();
            if (any == null) error = ToolError.NotFound("Camera", null, "The open scenes have no camera; create one with manage_gameobject.");
            return any;
        }

        private static Dictionary<string, object> DescribeCameraData(Camera cam, UniversalAdditionalCameraData data)
        {
            var d = new Dictionary<string, object>
            {
                { "camera", ObjectRefResolver.Describe(cam) },
                { "hasAdditionalData", data != null }
            };
            if (data == null)
            {
                d["note"] = "No UniversalAdditionalCameraData yet (URP defaults apply); set_camera adds it.";
                return d;
            }
            var so = new SerializedObject(data);
            var values = new Dictionary<string, object>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (alias, path) in CameraAliases)
            {
                // report each path once, under its first (canonical) alias
                if (!seen.Add(path)) continue;
                var p = so.FindProperty(path);
                if (p != null) values[alias] = SnapshotValue(p);
            }
            d["settings"] = values;
            var asset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            if (asset != null)
            {
                var renderers = DescribeRenderers(new SerializedObject(asset));
                if (renderers != null) d["renderers"] = renderers;
            }
            return d;
        }

        private static object GetCamera(Dictionary<string, object> args)
        {
            var cam = ResolveCamera(args, out var error);
            if (cam == null) return error;
            cam.TryGetComponent<UniversalAdditionalCameraData>(out var data);
            return DescribeCameraData(cam, data);
        }

        private static object SetCamera(Dictionary<string, object> args)
        {
            var cam = ResolveCamera(args, out var error);
            if (cam == null) return error;
            var properties = args.TryGetValue("properties", out var raw) ? raw as Dictionary<string, object> : null;
            if (properties == null || properties.Count == 0)
                return ToolError.InvalidArgs("'properties' is required, e.g. {\"postProcessing\": true, \"antialiasing\": \"SubpixelMorphologicalAntiAliasing\", \"renderer\": 0}.");

            // Validate a renderer index against the active asset's renderer list.
            var rewritten = ApplyAliases(properties, CameraAliases, null);
            if (rewritten.TryGetValue("m_RendererIndex", out var idxRaw) && SerializedEdit.TryLong(idxRaw, out var idx))
            {
                var asset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
                var count = asset != null ? (new SerializedObject(asset).FindProperty("m_RendererDataList")?.arraySize ?? 0) : 0;
                if (idx < -1 || (asset != null && idx >= count))
                    return ToolError.InvalidArgs($"renderer index {idx} is out of range: the active URP asset has {count} renderer(s) (0..{count - 1}; -1 = the asset's default).");
            }

            var existing = cam.GetComponent<UniversalAdditionalCameraData>();
            var dryRun = MutationGate.IsDryRun(args);
            var added = false;
            var changes = new List<object>();
            var problems = new List<object>();
            using (var scope = new AuthoringUndoScope($"MCP set camera {cam.name}"))
            {
                var data = existing;
                GameObject temp = null;
                if (data == null)
                {
                    if (dryRun)
                    {
                        temp = new GameObject("__mcp_probe") { hideFlags = HideFlags.HideAndDontSave };
                        temp.AddComponent<Camera>();
                        data = temp.AddComponent<UniversalAdditionalCameraData>();
                    }
                    else
                    {
                        data = Undo.AddComponent<UniversalAdditionalCameraData>(cam.gameObject);
                        added = true;
                    }
                }
                try
                {
                    var so = new SerializedObject(data);
                    if (!TryApplyAliased(so, properties, CameraAliases, changes, problems))
                    {
                        if (added) scope.Revert();
                        return PropertyError($"set_camera on '{cam.name}'", problems, "Aliases: " + string.Join(", ", CameraAliases.Select(a => a.alias)) + "; exact m_ paths of UniversalAdditionalCameraData work too.");
                    }
                    if (dryRun)
                        return new Dictionary<string, object>
                        {
                            { "dryRun", true }, { "action", "set_camera" },
                            { "would", $"set {changes.Count} value(s) on {cam.name}'s UniversalAdditionalCameraData" + (existing == null ? " (adding the component)" : "") },
                            { "changes", changes }, { "note", "Nothing was changed. Re-run without dryRun to apply." }
                        };
                    so.ApplyModifiedProperties();
                    Refresh(changes, data);
                    var result = DescribeCameraData(cam, data);
                    result["set"] = true;
                    result["changes"] = changes;
                    if (added) result["addedComponent"] = "UniversalAdditionalCameraData";
                    if (!(GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset))
                        result["warning"] = "The active pipeline is not URP, so these camera settings have no visible effect until a URP asset is assigned (set_pipeline_asset).";
                    return result;
                }
                finally
                {
                    if (temp != null) UnityEngine.Object.DestroyImmediate(temp);
                }
            }
        }

        // ── Renderer features ─────────────────────────────────────────

        /// <summary>The `renderer` argument: a renderer data handle, or an index into the asset's renderer list (default: the asset's default renderer).</summary>
        private static ScriptableRendererData ResolveRendererData(Dictionary<string, object> args, out Dictionary<string, object> error)
        {
            error = null;
            args.TryGetValue("renderer", out var raw);
            var rawString = raw?.ToString().Trim() ?? "";
            var isIndex = raw is double || raw is long || raw is int || (rawString.Length > 0 && int.TryParse(rawString, out _) && rawString.Length < 4);
            if (raw != null && rawString.Length > 0 && !isIndex)
            {
                var o = ResolveHandle(raw, out var why);
                if (o == null)
                {
                    error = ToolError.NotFound($"Renderer data {raw}", new[] { why }, "pipeline_info lists the renderers of the active asset (pass the assetPath or the index).");
                    return null;
                }
                if (o is ScriptableRendererData rd) return rd;
                if (o is UniversalRenderPipelineAsset ua)
                    return DefaultRenderer(ua, out error);
                error = ToolError.InvalidArgs($"'{o.name}' is a {o.GetType().Name}, not a URP renderer data asset (UniversalRendererData).");
                return null;
            }

            var assetObj = ResolvePipelineAsset(args, out error);
            if (assetObj == null) return null;
            if (!(assetObj is UniversalRenderPipelineAsset asset))
            {
                error = ToolError.Make(ToolErrorCodes.NotSupported, $"'{assetObj.name}' is a {PipelineKind(assetObj.GetType())} asset; renderer features are a URP concept.",
                    "Pass renderer as a UniversalRendererData handle, or activate a URP asset.", false);
                return null;
            }
            if (!isIndex) return DefaultRenderer(asset, out error);
            var index = (int)Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture);
            var list = new SerializedObject(asset).FindProperty("m_RendererDataList");
            if (list == null || index < 0 || index >= list.arraySize)
            {
                error = ToolError.InvalidArgs($"renderer index {index} is out of range ({list?.arraySize ?? 0} renderer(s) on '{asset.name}').");
                return null;
            }
            var r = list.GetArrayElementAtIndex(index).objectReferenceValue as ScriptableRendererData;
            if (r == null) error = ToolError.NotFound($"Renderer {index} of '{asset.name}' (slot is empty or missing)");
            return r;
        }

        private static ScriptableRendererData DefaultRenderer(UniversalRenderPipelineAsset asset, out Dictionary<string, object> error)
        {
            error = null;
            var so = new SerializedObject(asset);
            var list = so.FindProperty("m_RendererDataList");
            var def = so.FindProperty("m_DefaultRendererIndex")?.intValue ?? 0;
            var r = list != null && def >= 0 && def < list.arraySize ? list.GetArrayElementAtIndex(def).objectReferenceValue as ScriptableRendererData : null;
            if (r == null) error = ToolError.NotFound($"Default renderer of '{asset.name}'", null, "Assign a renderer with set_asset_settings {properties:{renderers:['Assets/…_Renderer.asset']}}.");
            return r;
        }

        private static bool FeatureSupportedOn(Type featureType, Type rendererType)
        {
            var attr = featureType.GetCustomAttribute<SupportedOnRendererAttribute>();
            return attr == null || attr.rendererTypes == null || attr.rendererTypes.Any(t => t == rendererType || (t != null && t.IsAssignableFrom(rendererType)));
        }

        private static List<(Type type, string[] names)> FeatureTypeCandidates()
        {
            var list = new List<(Type, string[])>();
            foreach (var t in TypeCache.GetTypesDerivedFrom<ScriptableRendererFeature>())
            {
                if (t.IsAbstract || t.ContainsGenericParameters || t.GetCustomAttribute<ObsoleteAttribute>() != null) continue;
                var names = new List<string> { t.Name, t.FullName, ObjectNames.NicifyVariableName(t.Name) };
                var single = t.GetCustomAttribute<DisallowMultipleRendererFeature>();
                if (single != null && !string.IsNullOrEmpty(single.customTitle)) names.Add(single.customTitle);
                if (t.Name == "ScreenSpaceAmbientOcclusion") names.Add("SSAO");
                if (t.Name == "ScreenSpaceReflectionRendererFeature") names.Add("SSR");
                if (t.Name == "FullScreenPassRendererFeature") names.Add("FullScreenPass");
                list.Add((t, names.ToArray()));
            }
            return list;
        }

        private static List<object> AddableFeatureTypes(ScriptableRendererData data)
        {
            var result = new List<object>();
            foreach (var (t, names) in FeatureTypeCandidates().OrderBy(c => c.type.Name))
            {
                if (!FeatureSupportedOn(t, data.GetType())) continue;
                var single = t.GetCustomAttribute<DisallowMultipleRendererFeature>() != null;
                var present = data.rendererFeatures.Any(f => f != null && f.GetType() == t);
                result.Add(new Dictionary<string, object>
                {
                    { "type", t.Name },
                    { "fullType", t.FullName },
                    { "title", names.Length > 3 ? names[3] : ObjectNames.NicifyVariableName(t.Name) },
                    { "single", single },
                    { "addable", !(single && present) }
                });
            }
            return result;
        }

        private static Dictionary<string, object> DescribeFeature(ScriptableRendererFeature f, int index, long mapId)
        {
            var d = new Dictionary<string, object> { { "index", index } };
            if (f == null)
            {
                d["missing"] = true;
                d["note"] = "Missing renderer feature (script deleted or failed to compile).";
                return d;
            }
            d["name"] = f.name;
            d["type"] = f.GetType().Name;
            d["fullType"] = f.GetType().FullName;
            d["active"] = f.isActive;
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(f, out _, out long localId);
            d["localId"] = localId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            d["mapConsistent"] = localId == mapId;
            var so = new SerializedObject(f);
            var props = new Dictionary<string, object>();
            var it = so.GetIterator();
            if (it.NextVisible(true))
            {
                do
                {
                    if (it.propertyPath == "m_Script" || it.propertyPath == "m_Active") continue;
                    props[it.propertyPath] = ObjectDataTools.SerializeProperty(it.Copy(), 0);
                } while (it.NextVisible(false));
            }
            d["properties"] = props;
            d["object"] = ObjectRefResolver.Describe(f);
            return d;
        }

        private static Dictionary<string, object> DescribeFeatures(ScriptableRendererData data, bool includeAddable)
        {
            var so = new SerializedObject(data);
            var features = so.FindProperty("m_RendererFeatures");
            var map = so.FindProperty("m_RendererFeatureMap");
            var list = new List<object>();
            for (var i = 0; i < features.arraySize; i++)
            {
                var f = features.GetArrayElementAtIndex(i).objectReferenceValue as ScriptableRendererFeature;
                var mapId = map != null && i < map.arraySize ? map.GetArrayElementAtIndex(i).longValue : 0;
                list.Add(DescribeFeature(f, i, mapId));
            }
            var d = new Dictionary<string, object>
            {
                { "renderer", ObjectRefResolver.Describe(data) },
                { "rendererType", data.GetType().Name },
                { "features", list },
                { "count", features.arraySize },
                { "mapCount", map?.arraySize ?? 0 },
                { "consistent", map != null && map.arraySize == features.arraySize && list.OfType<Dictionary<string, object>>().All(x => !x.ContainsKey("mapConsistent") || (bool)x["mapConsistent"]) }
            };
            if (includeAddable) d["availableTypes"] = AddableFeatureTypes(data);
            return d;
        }

        private static object ListRendererFeatures(Dictionary<string, object> args)
        {
            var data = ResolveRendererData(args, out var error);
            if (data == null) return error;
            return DescribeFeatures(data, true);
        }

        /// <summary>Index of the feature named / typed / indexed by <paramref name="raw"/>; -1 with an error.</summary>
        private static int FindFeature(ScriptableRendererData data, object raw, out Dictionary<string, object> error)
        {
            error = null;
            var features = data.rendererFeatures;
            var present = features.Select((f, i) => f == null ? $"[{i}] <missing>" : $"[{i}] {f.name} ({f.GetType().Name})").ToList();
            if (raw == null || raw.ToString().Trim().Length == 0)
            {
                error = ToolError.InvalidArgs("'feature' (or 'type') is required: the feature's name, index or type.", null, "Present: " + string.Join(", ", present));
                return -1;
            }
            var s = raw is double d ? ((long)d).ToString() : raw.ToString().Trim();
            if (int.TryParse(s, out var idx))
            {
                if (idx >= 0 && idx < features.Count) return idx;
                error = ToolError.InvalidArgs($"feature index {idx} is out of range ({features.Count} feature(s)).", null, "Present: " + string.Join(", ", present));
                return -1;
            }
            var typeAliases = FeatureTypeCandidates().ToDictionary(c => c.type, c => c.names);
            var names = features.Select(f => f == null ? new string[0]
                : new[] { f.name }.Concat(typeAliases.TryGetValue(f.GetType(), out var aliases) ? aliases : new[] { f.GetType().Name, f.GetType().FullName }).ToArray()).ToList();
            // A feature's own name wins over type names / aliases.
            var byName = MatchNames(s, features.Select(f => f == null ? new string[0] : new[] { f.name }).ToList());
            if (byName.Count == 1) return byName[0];
            var hits = MatchNames(s, names, FeatureSuffixes);
            if (hits.Count == 1) return hits[0];
            if (hits.Count > 1)
            {
                error = ToolError.InvalidArgs($"feature '{s}' matches {hits.Count} features — pass the index.", null, "Present: " + string.Join(", ", present));
                return -1;
            }
            var guess = StringSuggest.Closest(s, names.SelectMany(n => n).Where(n => n != null).Distinct());
            error = ToolError.Make(ToolErrorCodes.ObjectNotFound,
                $"No renderer feature '{s}' on '{data.name}'" + (guess != null ? $" — did you mean '{guess}'?" : "."),
                "Present: " + (present.Count == 0 ? "(none) — add one with add_renderer_feature" : string.Join(", ", present)), false,
                guess != null ? new Dictionary<string, object> { { "didYouMean", guess } } : null);
            return -1;
        }

        private static void InvalidateRenderer(ScriptableRendererData data)
        {
            data.SetDirty(); // ScriptableRendererData.SetDirty: rebuild the renderer's passes
            EditorUtility.SetDirty(data);
        }

        private static object AddRendererFeature(Dictionary<string, object> args)
        {
            var data = ResolveRendererData(args, out var error);
            if (data == null) return error;
            var type = ResolveNamedType(ToolRegistry.GetString(args, "type"), FeatureTypeCandidates(), "ScriptableRendererFeature", FeatureSuffixes,
                t => t.Namespace == "UnityEngine.Rendering.Universal" ? 1 : 0, out var typeError);
            if (type == null) return typeError;
            if (!FeatureSupportedOn(type, data.GetType()))
                return ToolError.InvalidArgs($"{type.Name} is not supported on a {data.GetType().Name} (its [SupportedOnRenderer] lists {string.Join(", ", type.GetCustomAttribute<SupportedOnRendererAttribute>().rendererTypes.Select(t => t.Name))}).");
            if (data.rendererFeatures.Any(f => f != null && f.GetType() == type) && type.GetCustomAttribute<DisallowMultipleRendererFeature>() != null)
                return ToolError.InvalidArgs($"{type.Name} is [DisallowMultipleRendererFeature] and '{data.name}' already has one.", null,
                    "Edit the existing one with set_renderer_feature.");
            if (!EditorUtility.IsPersistent(data))
                return ToolError.InvalidArgs($"'{data.name}' is not an asset; renderer features can only be added to a saved renderer data asset.");

            var properties = args.TryGetValue("properties", out var rawProps) ? rawProps as Dictionary<string, object> : null;
            var name = ToolRegistry.GetString(args, "name");
            var hasActive = args.TryGetValue("active", out var activeRaw) && activeRaw != null;

            var component = (ScriptableRendererFeature)ScriptableObject.CreateInstance(type);
            if (component == null)
                return ToolError.Make(ToolErrorCodes.ToolError, $"ScriptableObject.CreateInstance({type.FullName}) returned null.");
            component.name = string.IsNullOrEmpty(name) ? type.Name : name;
            component.hideFlags |= HideFlags.HideInHierarchy;
            var kept = false;
            try
            {
                var changes = new List<object>();
                var featureSo = new SerializedObject(component);
                if (properties != null && properties.Count > 0)
                {
                    var problems = new List<object>();
                    if (!SerializedEdit.TryApply(featureSo, properties, changes, problems))
                        return PropertyError($"add_renderer_feature {type.Name}", problems, "list_renderer_features shows each feature's exact property paths.");
                    featureSo.ApplyModifiedPropertiesWithoutUndo();
                }
                if (hasActive) component.SetActive(ToolRegistry.GetBool(args, "active", true));

                var gate = MutationGate.Check(args, "add_renderer_feature", $"add {type.Name} '{component.name}' to renderer '{data.name}' ({AssetDatabase.GetAssetPath(data)})", false,
                    () => new Dictionary<string, object> { { "type", type.FullName }, { "changes", changes } });
                if (gate != null) return gate;

                using (new AuthoringUndoScope($"MCP add renderer feature {type.Name}"))
                {
                    var so = new SerializedObject(data);
                    so.Update();
                    Undo.RegisterCreatedObjectUndo(component, "Add Renderer Feature");
                    AssetDatabase.AddObjectToAsset(component, data);
                    kept = true;
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(component, out _, out long localId);
                    var features = so.FindProperty("m_RendererFeatures");
                    var map = so.FindProperty("m_RendererFeatureMap");
                    features.arraySize++;
                    features.GetArrayElementAtIndex(features.arraySize - 1).objectReferenceValue = component;
                    map.arraySize++;
                    map.GetArrayElementAtIndex(map.arraySize - 1).longValue = localId;
                    so.ApplyModifiedProperties();
                }
                InvalidateRenderer(data);
                AssetDatabase.SaveAssetIfDirty(data);

                var index = data.rendererFeatures.IndexOf(component);
                var result = new Dictionary<string, object>
                {
                    { "added", type.Name },
                    { "feature", DescribeFeature(component, index, data.rendererFeatures.Count == index + 1 ? LocalIdAt(data, index) : 0) },
                    { "changes", changes },
                    { "renderer", ObjectRefResolver.Describe(data) },
                    { "count", data.rendererFeatures.Count }
                };
                AddRendererWarnings(result, data);
                return result;
            }
            finally
            {
                if (!kept) UnityEngine.Object.DestroyImmediate(component);
            }
        }

        private static long LocalIdAt(ScriptableRendererData data, int index)
        {
            var map = new SerializedObject(data).FindProperty("m_RendererFeatureMap");
            return map != null && index >= 0 && index < map.arraySize ? map.GetArrayElementAtIndex(index).longValue : 0;
        }

        private static void AddRendererWarnings(Dictionary<string, object> result, ScriptableRendererData data)
        {
            var asset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            if (asset == null)
            {
                result["warning"] = "The active pipeline is not URP: the feature renders only once a URP asset using this renderer is active.";
                return;
            }
            var list = new SerializedObject(asset).FindProperty("m_RendererDataList");
            var used = false;
            for (var i = 0; list != null && i < list.arraySize; i++)
                if (list.GetArrayElementAtIndex(i).objectReferenceValue == data) used = true;
            if (!used) result["warning"] = $"'{data.name}' is not in the active URP asset's renderer list ('{asset.name}'), so the feature does not render yet.";
        }

        private static object SetRendererFeature(Dictionary<string, object> args)
        {
            var data = ResolveRendererData(args, out var error);
            if (data == null) return error;
            var index = FindFeature(data, args.TryGetValue("feature", out var f) && f != null ? f : (args.TryGetValue("type", out var t) ? t : null), out error);
            if (index < 0) return error;
            var feature = data.rendererFeatures[index];
            if (feature == null) return ToolError.InvalidArgs($"Feature {index} is missing (script deleted or failed to compile); remove it with remove_renderer_feature.");

            var properties = args.TryGetValue("properties", out var rawProps) ? rawProps as Dictionary<string, object> : null;
            var name = ToolRegistry.GetString(args, "name");
            var hasActive = args.TryGetValue("active", out var activeRaw) && activeRaw != null;
            if ((properties == null || properties.Count == 0) && string.IsNullOrEmpty(name) && !hasActive)
                return ToolError.InvalidArgs("Nothing to set: pass properties, active and/or name.");

            var so = new SerializedObject(feature);
            var changes = new List<object>();
            var problems = new List<object>();
            var props = properties != null ? new Dictionary<string, object>(properties) : new Dictionary<string, object>();
            if (hasActive) props["m_Active"] = ToolRegistry.GetBool(args, "active", true);
            if (props.Count > 0 && !SerializedEdit.TryApply(so, props, changes, problems))
                return PropertyError($"set_renderer_feature '{feature.name}'", problems, "list_renderer_features shows each feature's exact property paths.");
            if (!string.IsNullOrEmpty(name) && name != feature.name)
                changes.Add(new Dictionary<string, object> { { "property", "name" }, { "before", feature.name }, { "after", name } });

            var gate = MutationGate.Check(args, "set_renderer_feature", $"set {changes.Count} value(s) on renderer feature '{feature.name}' of '{data.name}'", false,
                () => new Dictionary<string, object> { { "changes", changes } });
            if (gate != null) return gate;

            using (new AuthoringUndoScope($"MCP set renderer feature {feature.name}"))
            {
                so.ApplyModifiedProperties();
                if (!string.IsNullOrEmpty(name) && name != feature.name)
                {
                    Undo.RecordObject(feature, "Rename Renderer Feature");
                    feature.name = name;
                }
            }
            EditorUtility.SetDirty(feature);
            InvalidateRenderer(data);
            AssetDatabase.SaveAssetIfDirty(data);
            Refresh(changes, feature);
            var result = new Dictionary<string, object>
            {
                { "set", true },
                { "changes", changes },
                { "feature", DescribeFeature(feature, index, LocalIdAt(data, index)) }
            };
            AddRendererWarnings(result, data);
            return result;
        }

        private static object RemoveRendererFeature(Dictionary<string, object> args)
        {
            var data = ResolveRendererData(args, out var error);
            if (data == null) return error;
            var index = FindFeature(data, args.TryGetValue("feature", out var f) && f != null ? f : (args.TryGetValue("type", out var t) ? t : null), out error);
            if (index < 0) return error;
            var component = data.rendererFeatures[index];
            var label = component != null ? $"{component.name} ({component.GetType().Name})" : "<missing>";

            var gate = MutationGate.Check(args, "remove_renderer_feature", $"remove renderer feature [{index}] {label} from '{data.name}' (its sub-asset is deleted)", false,
                () => new Dictionary<string, object> { { "index", index } });
            if (gate != null) return gate;

            using (new AuthoringUndoScope($"MCP remove renderer feature {label}"))
            {
                var so = new SerializedObject(data);
                so.Update();
                var features = so.FindProperty("m_RendererFeatures");
                var map = so.FindProperty("m_RendererFeatureMap");
                features.GetArrayElementAtIndex(index).objectReferenceValue = null;
                features.DeleteArrayElementAtIndex(index);
                if (map != null && index < map.arraySize) map.DeleteArrayElementAtIndex(index);
                so.ApplyModifiedProperties();
                // Destroy after ApplyModifiedProperties so redo replays in the right order (as URP's editor does).
                if (component != null)
                {
                    Undo.DestroyObjectImmediate(component);
                    component.Dispose();
                }
            }
            InvalidateRenderer(data);
            AssetDatabase.SaveAssetIfDirty(data);
            var result = DescribeFeatures(data, false);
            result["removed"] = label;
            return result;
        }

#else

        private static object CreateUrpAsset(Dictionary<string, object> args) => UrpNotSupported("create_urp_asset");
        private static object GetCamera(Dictionary<string, object> args) => UrpNotSupported("get_camera");
        private static object SetCamera(Dictionary<string, object> args) => UrpNotSupported("set_camera");
        private static object ListRendererFeatures(Dictionary<string, object> args) => UrpNotSupported("list_renderer_features");
        private static object AddRendererFeature(Dictionary<string, object> args) => UrpNotSupported("add_renderer_feature");
        private static object SetRendererFeature(Dictionary<string, object> args) => UrpNotSupported("set_renderer_feature");
        private static object RemoveRendererFeature(Dictionary<string, object> args) => UrpNotSupported("remove_renderer_feature");

#endif
    }
}

#endif
