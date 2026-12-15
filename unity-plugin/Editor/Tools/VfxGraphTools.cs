// VfxGraphTools — manage_vfx_graph: Visual Effect Graph assets and
// VisualEffect components. Creating a graph asset copies one of the package's
// templates (or the minimal empty graph); everything else drives the
// VisualEffect component: exposed properties (written into the component's
// serialized property sheet exactly like the inspector, so overrides persist
// and Ctrl+Z works), events, playback and per-system runtime info.
// Graph authoring uses a transient copy of the package's VFX model.
//
// Requires com.unity.visualeffectgraph (UNITY_MCP_HAS_VFXGRAPH); without it
// every action except status answers NOT_SUPPORTED with an install hint.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using UnityEditor;

using UnityEngine;
#if UNITY_MCP_HAS_VFXGRAPH
using UnityEngine.VFX;
#endif

namespace UnityMCP
{
    internal static partial class VfxGraphTools
    {
        internal const string PackageName = "com.unity.visualeffectgraph";
        internal const string TemplateFolder = "Packages/com.unity.visualeffectgraph/Editor/Templates";
        internal static readonly string[] Actions = { "status", "list_templates", "create_asset", "create_subgraph", "instantiate", "get_info", "list_exposed", "set_exposed", "reset_exposed", "send_event", "play", "stop", "pause", "reinit", "simulate", "list_node_types", "get_graph", "edit_graph", "bake_sdf" };

        [MCPTool("manage_vfx_graph", Tags = new[] { "effects" },
            Description = "Edit VFX Graph, bake SDFs and control effects.",
            Details = "Requires com.unity.visualeffectgraph. Render with URP or HDRP. Close graph windows before editing. " +
                "Use status and list_templates, then create_asset from a template or existing .vfx. Replacements need overwrite and confirm. " +
                "get_graph returns snapshot paths and sha256. Pass expectedSha256 for edit_graph. Preview writes with dryRun. Graph edits must compile. " +
                "Use list_node_types and reference snapshot IDs or earlier aliases in ordered operations. " +
                "add_node {id,type,parent?,settings?} needs a context parent for blocks. add_parameter {id,name,type,value?,exposed?,isOutput?} accepts float/int/uint/bool/Vector2/Vector3/Vector4/Color/AnimationCurve/Gradient/Texture2D/Texture3D/Mesh. " +
                "set_parameter {node,value?,name?,exposed?}, set_setting {node,setting,value}, set_slot {node,slot,value}, connect/disconnect {from:{node,slot},to:{node,slot}}, link_flow/unlink_flow {from,to,fromIndex?,toIndex?}, remove_node {node}, add_subgraph {id,asset,parent?}, configure_system {node,settings,bounds:{center,size}}, replace_output {node,id,type,settings?}. " +
                "Instantiate an effect to control it. list_exposed accepts target or asset. set_exposed writes component overrides in one Undo step, reset_exposed clears them. Pass curves by preset or keys, gradients by stops, textures and meshes by path or GUID. " +
                "Use simulate in Edit mode. GPU counts in get_info update asynchronously while rendering. bake_sdf accepts a static MeshFilter target or sdf.source mesh asset and an optional new sdf.graphPath. See docs/mesh-sdf.md.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "status", "list_templates", "create_asset", "create_subgraph", "instantiate", "get_info", "list_exposed", "set_exposed", "reset_exposed", "send_event", "play", "stop", "pause", "reinit", "simulate", "list_node_types", "get_graph", "edit_graph", "bake_sdf" }, Description = "Action to perform.")]
        [MCPParam("sdf", Type = "object", Description = "bake_sdf: {source?,resolution?,padding?,graphPath?,expectedPlanHash?}. Preview then apply to new path (.asset). See docs/mesh-sdf.md.")]
        [MCPParam("kind", EnumValues = new[]{"operator","block"}, Description = "create_subgraph: reusable operator or block asset.")]
        [MCPParam("filter", Description = "list_node_types: case-insensitive type-name substring.")]
        [MCPParam("operations", Type = "array", ItemType = "object", Description = "edit_graph: ordered graph operations, each {op, …} (max 200); node references are get_graph paths or earlier ids.")]
        [MCPParam("expectedSha256", Description = "edit_graph: optional get_graph sha256; rejects stale graph/node paths.")]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = "GameObject with a VisualEffect (hierarchy path, globalId, instanceId, name, or object handle).")]
        [MCPParam("asset", Description = "instantiate/list_exposed/get_graph/edit_graph: VisualEffectAsset (.vfx asset path or guid).")]
        [MCPParam("path", Description = "Output .vfx or baked .asset inside the authoring root.")]
        [MCPParam("template", Description = "create_asset: template name from list_templates (default Simple_Loop on VFX 17, SimpleParticleSystem on VFX 14), 'empty' for the minimal graph, or a .vfx asset path to copy.")]
        [MCPParam("name", Description = "instantiate: GameObject name (default: the asset name).")]
        [MCPParam("parent", Description = "instantiate: parent object handle.")]
        [MCPParam("position", Type = "array", ItemType = "number", Description = "instantiate: position [x,y,z].")]
        [MCPParam("rotation", Type = "array", ItemType = "number", Description = "instantiate: Euler rotation [x,y,z].")]
        [MCPParam("properties", Type = "object", Description = "set_exposed: {exposedName: value}; struct types take {field: value} (e.g. {\"Bounds\": {center:[0,1,0], size:[2,2,2]}}) or flattened names (\"Bounds_size\"). Unknown names/fields fail with did-you-mean and nothing changes.")]
        [MCPParam("names", Type = "array", ItemType = "string", Description = "reset_exposed: exposed names (or flattened field names) to reset (default: all overrides).")]
        [MCPParam("event", Description = "send_event: event name (get_info lists them; OnPlay / OnStop are built in).")]
        [MCPParam("attributes", Type = "object", Description = "send_event: event attributes {position:[x,y,z], color:\"#FF0000\", size:0.5, lifetime:2, velocity:[…]}.")]
        [MCPParam("time", Type = "number", Description = "simulate: seconds to advance (default 1).")]
        [MCPParam("steps", Type = "number", Description = "simulate: number of steps the time is split into (default 30).")]
        [MCPParam("paused", Type = "boolean", Description = "pause: true pauses (default), false resumes.")]
        [MCPParam("overwrite", Type = "boolean", Description = "create_asset: replace an existing asset at path (also requires confirm:true).")]
        [MCPParam("confirm", Type = "boolean", Description = "Required with overwrite:true.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview asset writes and component overrides.")]
        internal static object ManageVfxGraph(Dictionary<string, object> args)
        {
            if (ToolRegistry.RequireObjectArgs(args, "properties") is Dictionary<string, object> notAnObject) return notAnObject;
            var action = ToolRegistry.GetString(args, "action");
            if (!Actions.Contains(action)) return EffectsCommon.UnknownChoice("action", action, Actions);
#if UNITY_MCP_HAS_VFXGRAPH
            try
            {
                switch (action)
                {
                    case "bake_sdf": return BakeSdf(args);
                    case "list_node_types": case "get_graph": case "edit_graph": case "create_subgraph": return AuthorGraph(action, args);
                    case "status": return Status();
                    case "list_templates": return ListTemplates();
                    case "create_asset": return CreateAsset(args);
                    case "instantiate": return Instantiate(args);
                    case "get_info": return GetInfo(args);
                    case "list_exposed": return ListExposed(args);
                    case "set_exposed": return SetExposed(args);
                    case "reset_exposed": return ResetExposed(args);
                    case "send_event": return SendEvent(args);
                    default: return Playback(action, args);
                }
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolException, $"manage_vfx_graph {action} failed: {ex.Message}");
            }
#else
            if (action == "status")
                return new Dictionary<string, object> { { "installed", false }, { "package", PackageName }, { "pipeline", EffectMaterials.Pipeline() }, { "hint", NotInstalledHint } };
            return ToolError.NotSupported("Visual Effect Graph is not installed (com.unity.visualeffectgraph).", NotInstalledHint);
#endif
        }

        internal const string NotInstalledHint = "Install it with manage_packages add com.unity.visualeffectgraph (use the version matching your render pipeline package, e.g. 17.x for URP 17.x). VFX Graph needs URP or HDRP; for the Built-in pipeline use manage_particles.";

#if UNITY_MCP_HAS_VFXGRAPH

        // ── status / templates ────────────────────────────────────────

        private static object Status()
        {
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssetPath("Packages/" + PackageName);
            var pipeline = EffectMaterials.Pipeline();
            var supported = SupportsVfxGraph();
            var result = new Dictionary<string, object>
            {
                { "installed", true },
                { "package", PackageName },
                { "version", info?.version },
                { "pipeline", pipeline },
                { "pipelineSupported", supported },
                { "templates", ListTemplateNames().Cast<object>().ToList() },
                { "scope", "assets, contexts, operators, blocks, settings, slots, data/flow links, VisualEffect components, exposed properties, events, playback" }
            };
            if (pipeline == "BuiltIn") result["warning"] = "VFX Graph does not render with the Built-in render pipeline — switch to URP/HDRP or use manage_particles.";
            else if (!supported) result["warning"] = NoPipelineAsset;
            return result;
        }

        internal static List<string> ListTemplateNames() =>
            TemplatePaths().Select(p => Path.GetFileNameWithoutExtension(p)).ToList();

        /// <summary>"02_Simple_Loop" → "Simple_Loop" (VFX Graph 17.0 numbers its templates; 17.6 does not).</summary>
        internal static string TemplateKey(string name) =>
            System.Text.RegularExpressions.Regex.Replace(name ?? "", @"^\d+_", "");

        private static string DefaultTemplate()
        {
            var names = ListTemplateNames().Select(TemplateKey).ToList();
            return names.Contains("Simple_Loop") ? "Simple_Loop" : names.Contains("SimpleParticleSystem") ? "SimpleParticleSystem" : "empty";
        }

        private static List<string> TemplatePaths()
        {
            var list = new List<string>();
            if (!AssetDatabase.IsValidFolder(TemplateFolder)) return list;
            foreach (var guid in AssetDatabase.FindAssets("t:VisualEffectAsset", new[] { TemplateFolder }))
                list.Add(AssetDatabase.GUIDToAssetPath(guid));
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        private static object ListTemplates()
        {
            var items = new List<object>();
            foreach (var p in TemplatePaths())
                items.Add(new Dictionary<string, object> { { "name", Path.GetFileNameWithoutExtension(p) }, { "path", p } });
            return new Dictionary<string, object>
            {
                { "templates", items },
                { "default", DefaultTemplate() },
                { "note", "create_asset {path, template}; 'empty' writes the minimal graph with no systems." }
            };
        }

        // ── create_asset ──────────────────────────────────────────────

        private const string EmptyGraph =
@"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!114 &114350483966674976
MonoBehaviour:
  m_Script: {fileID: 11500000, guid: 7d4c867f6b72b714dbb5fd1780afe208, type: 3}
--- !u!2058629511 &1
VisualEffectResource:
  m_Graph: {fileID: 114350483966674976}
";

        private static object CreateAsset(Dictionary<string, object> args)
        {
            var raw = ToolRegistry.GetString(args, "path");
            if (string.IsNullOrEmpty(raw)) raw = ToolRegistry.GetString(args, "assetPath");
            if (!AuthoringAssets.TryResolveNewAssetPath(raw, ".vfx", "path", out var assetPath, out var pathError)) return pathError;

            var template = ToolRegistry.GetString(args, "template");
            if (string.IsNullOrWhiteSpace(template)) template = DefaultTemplate();
            string sourcePath = null;
            string content;
            var key = template.Trim();
            if (string.Equals(key, "empty", StringComparison.OrdinalIgnoreCase) || string.Equals(key, "minimal", StringComparison.OrdinalIgnoreCase) || string.Equals(key, "none", StringComparison.OrdinalIgnoreCase))
                content = EmptyGraph;
            else
            {
                if (key.EndsWith(".vfx", StringComparison.OrdinalIgnoreCase))
                    sourcePath = key;
                else
                {
                    var norm = key.Replace(" ", "_").Replace("-", "_");
                    var paths = TemplatePaths();
                    // Exact file name first, then without the numeric prefix VFX Graph 17.0
                    // puts on its templates ("02_Simple_Loop" answers to "Simple Loop").
                    sourcePath = paths.FirstOrDefault(p => string.Equals(Path.GetFileNameWithoutExtension(p), norm, StringComparison.OrdinalIgnoreCase))
                                 ?? paths.FirstOrDefault(p => string.Equals(TemplateKey(Path.GetFileNameWithoutExtension(p)), TemplateKey(norm), StringComparison.OrdinalIgnoreCase));
                    if (sourcePath == null)
                        return EffectsCommon.UnknownChoice("VFX template", template, ListTemplateNames().Select(TemplateKey).Distinct().Concat(new[] { "empty" }));
                }
                var full = Path.GetFullPath(sourcePath);
                if (!File.Exists(full))
                    return ToolError.NotFound($"VFX template '{sourcePath}'", null, "list_templates shows the available templates.");
                content = File.ReadAllText(full);
            }

            var exists = AuthoringAssets.Exists(assetPath);
            if (exists && !ToolRegistry.GetBool(args, "overwrite"))
                return AuthoringAssets.ExistsError(assetPath, "path", "the file is rewritten in place");
            var gate = MutationGate.Check(args, "create_asset",
                $"write VFX graph '{assetPath}' from {(sourcePath ?? "the empty graph")}" + (exists ? " REPLACING the existing file" : ""), requiresConfirm: exists,
                () => new Dictionary<string, object> { { "path", assetPath }, { "template", sourcePath ?? "empty" }, { "exists", exists } });
            if (gate != null) return gate;

            if (!AuthoringAssets.EnsureParentFolders(assetPath, out var folderError))
                return ToolError.Make(ToolErrorCodes.ToolError, folderError);
            File.WriteAllText(Path.GetFullPath(assetPath), content);
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
            var asset = AssetDatabase.LoadAssetAtPath<VisualEffectAsset>(assetPath);
            if (asset == null)
                return ToolError.Make(ToolErrorCodes.ToolError, $"'{assetPath}' was written but did not import as a VisualEffectAsset (see read_console).");
            var result = new Dictionary<string, object>
            {
                { "created", assetPath },
                { "template", sourcePath ?? "empty" },
                { "overwritten", exists },
                { "object", ObjectRefResolver.Describe(asset) },
                { "exposed", ExposedList(asset, null) },
                { "events", Events(asset) },
                { "note", "edit_graph authors nodes, parameters and links; instantiate places the effect in the scene." }
            };
            return result;
        }

        // ── instantiate ───────────────────────────────────────────────

        private static VisualEffectAsset ResolveAsset(object raw, out Dictionary<string, object> error)
        {
            error = null;
            var h = ObjectRefResolver.ParseHandle(raw);
            if (h.IsEmpty)
            {
                error = ToolError.InvalidArgs("asset is required: a .vfx asset path or guid.");
                return null;
            }
            var obj = ObjectRefResolver.Resolve(h, out var why);
            VisualEffectAsset asset = obj as VisualEffectAsset;
            if (asset == null && obj != null)
            {
                var p = AssetDatabase.GetAssetPath(obj);
                if (!string.IsNullOrEmpty(p)) asset = AssetDatabase.LoadAssetAtPath<VisualEffectAsset>(p);
            }
            if (asset == null)
                error = ToolError.NotFound($"VisualEffectAsset {h}", why != null ? new[] { why } : null, "Pass a .vfx asset path (create_asset makes one).");
            return asset;
        }

        private static object Instantiate(Dictionary<string, object> args)
        {
            if (!args.TryGetValue("asset", out var raw) || raw == null) return ToolError.InvalidArgs("asset is required: a .vfx asset path or guid.");
            var asset = ResolveAsset(raw, out var err);
            if (asset == null) return err;
            using (var scope = new AuthoringUndoScope("MCP instantiate VFX " + asset.name))
            {
                var go = EffectsCommon.CreateObject(args, asset.name, null, out var createError);
                if (go == null) return createError;
                if (MutationGate.IsDryRun(args))
                {
                    var name = go.name;
                    scope.Revert();
                    return new Dictionary<string, object>
                    {
                        { "dryRun", true }, { "action", "instantiate" }, { "would", $"create '{name}' with a VisualEffect playing '{AssetDatabase.GetAssetPath(asset)}'" },
                        { "note", "Nothing was changed. Re-run without dryRun to apply." }
                    };
                }
                var vfx = Undo.AddComponent<VisualEffect>(go);
                vfx.visualEffectAsset = asset;
                Selection.activeGameObject = go;
                return new Dictionary<string, object>
                {
                    { "created", true },
                    { "object", ObjectRefResolver.Describe(go) },
                    { "asset", AssetDatabase.GetAssetPath(asset) },
                    { "exposed", ExposedList(asset, vfx) },
                    { "events", Events(asset) },
                    { "pipeline", EffectMaterials.Pipeline() }
                };
            }
        }

        // ── info ──────────────────────────────────────────────────────

        private static VisualEffect ResolveVfx(Dictionary<string, object> args, out Dictionary<string, object> error) =>
            EffectsCommon.ResolveComponent<VisualEffect>(args, "target", "instantiate {asset} creates one.", out error, searchChildren: true);

        private static List<object> Events(VisualEffectAsset asset)
        {
            var events = new List<string>();
            try { asset.GetEvents(events); } catch { }
            return events.Cast<object>().ToList();
        }

        private static object GetInfo(Dictionary<string, object> args)
        {
            var vfx = ResolveVfx(args, out var err);
            if (vfx == null) return err;
            var asset = vfx.visualEffectAsset;
            var systems = new List<object>();
            var spawners = new List<object>();
            if (asset != null)
            {
                var names = new List<string>();
                vfx.GetParticleSystemNames(names);
                foreach (var n in names)
                {
                    var i = vfx.GetParticleSystemInfo(n);
                    systems.Add(new Dictionary<string, object> { { "name", n }, { "aliveCount", (long)i.aliveCount }, { "capacity", (long)i.capacity }, { "sleeping", i.sleeping } });
                }
                names.Clear();
                vfx.GetSpawnSystemNames(names);
                foreach (var n in names)
                {
                    var i = vfx.GetSpawnSystemInfo(n);
                    spawners.Add(new Dictionary<string, object> { { "name", n }, { "playing", i.playing }, { "spawnCount", Math.Round(i.spawnCount, 3) } });
                }
            }
            var result = new Dictionary<string, object>
            {
                { "object", ObjectRefResolver.Describe(vfx.gameObject) },
                { "asset", asset != null ? AssetDatabase.GetAssetPath(asset) : null },
                { "enabled", vfx.enabled },
                { "paused", vfx.pause },
                { "playRate", Math.Round(vfx.playRate, 4) },
                { "aliveParticleCount", vfx.aliveParticleCount },
                { "anySystemAwake", vfx.HasAnySystemAwake() },
                { "culled", vfx.culled },
                { "initialEvent", vfx.initialEventName },
                { "seed", (long)vfx.startSeed },
                { "resetSeedOnPlay", vfx.resetSeedOnPlay },
                { "particleSystems", systems },
                { "spawnSystems", spawners },
                { "events", asset != null ? Events(asset) : new List<object>() },
                { "playMode", Application.isPlaying },
                { "pipeline", EffectMaterials.Pipeline() }
            };
            if (!Application.isPlaying) result["note"] = "Alive counts are read back from the GPU asynchronously and update only while the effect renders (Scene/Game view, or simulate).";
            return result;
        }

        // ── exposed properties ────────────────────────────────────────
        //
        // Parameters come from the graph model (VfxExposedParameters: the list the
        // VisualEffect inspector draws), which exists as soon as the .vfx imported —
        // the compiled runtime sheet (GetExposedProperties) is empty until the graph
        // compiles, and it compiles only while URP/HDRP is the active pipeline.
        // Struct/space types (AABox, Sphere, TCone, Transform, Position …) are listed
        // whole and written through their flattened leaves ("<name>_<field>…") into
        // the component's property sheet, exactly like the inspector.

        internal static string SheetField(Type t)
        {
            if (t == typeof(Vector2)) return "m_Vector2f";
            if (t == typeof(Vector3)) return "m_Vector3f";
            if (t == typeof(Vector4) || t == typeof(Color)) return "m_Vector4f";
            if (t == typeof(AnimationCurve)) return "m_AnimationCurve";
            if (t == typeof(Gradient)) return "m_Gradient";
            if (t == typeof(float)) return "m_Float";
            if (t == typeof(int)) return "m_Int";
            if (t == typeof(uint)) return "m_Uint";
            if (t == typeof(bool)) return "m_Bool";
            if (t == typeof(Matrix4x4)) return "m_Matrix4x4f";
            if (typeof(Texture).IsAssignableFrom(t) || t == typeof(Mesh) || t == typeof(SkinnedMeshRenderer)) return "m_NamedObject";
            return null;
        }

        /// <summary>"float", "int", "uint", "bool", "Vector3", "Gradient", "Texture2D" …</summary>
        internal static string TypeName(Type t)
        {
            if (t == null) return "?";
            if (t == typeof(float)) return "float";
            if (t == typeof(int)) return "int";
            if (t == typeof(uint)) return "uint";
            if (t == typeof(bool)) return "bool";
            return t.Name;
        }

        private static readonly string[] SheetFields = { "m_Float", "m_Vector2f", "m_Vector3f", "m_Vector4f", "m_Uint", "m_Int", "m_Matrix4x4f", "m_AnimationCurve", "m_Gradient", "m_NamedObject", "m_Bool" };

        /// <summary>The compiled runtime sheet (empty until the graph compiled for URP/HDRP).</summary>
        private static List<VFXExposedProperty> Exposed(VisualEffectAsset asset)
        {
            var list = new List<VFXExposedProperty>();
            if (asset != null) asset.GetExposedProperties(list);
            return list;
        }

        /// <summary>The graph model's exposed parameters; null when the model is unavailable (e.g. an asset from a bundle).</summary>
        private static List<VfxParam> Params(VisualEffectAsset asset)
        {
            if (asset == null) return null;
            var path = AssetDatabase.GetAssetPath(asset);
            if (!VfxExposedParameters.TryRead(path, out var roots)) return null;
            if (roots.Any(r => r.Leaves().Any()) && Exposed(asset).Count == 0 && SupportsVfxGraph())
            {
                // The graph should be compiled under URP/HDRP but is not (copied/edited without import): import it synchronously.
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                VfxExposedParameters.TryRead(path, out roots);
            }
            return roots;
        }

        internal static bool SupportsVfxGraph()
        {
            var asset = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
            var kind = RenderingTools.PipelineKind(asset != null ? asset.GetType() : null);
            return kind == "URP" || kind == "HDRP";
        }

        /// <summary>Adds compiled/note keys: whether the runtime has the parameters (overrides take effect once it does).</summary>
        private static void AddRuntimeState(Dictionary<string, object> result, VisualEffectAsset asset, List<VfxParam> roots)
        {
            if (asset == null || roots == null || !roots.Any(r => r.Leaves().Any())) return;
            var compiled = Exposed(asset).Count > 0;
            result["compiled"] = compiled;
            if (!compiled)
                result["runtimeNote"] = "The graph is not compiled for the active render pipeline (" + EffectMaterials.Pipeline() + "; VFX Graph compiles only under URP/HDRP), so the effect does not run yet. " +
                    "Listed values come from the graph and the component's serialized overrides; overrides take effect once it compiles.";
        }

        private static object ReadValue(VisualEffect vfx, string name, Type t)
        {
            if (vfx == null) return null;
            try
            {
                if (t == typeof(float)) return Math.Round(vfx.GetFloat(name), 5);
                if (t == typeof(int)) return vfx.GetInt(name);
                if (t == typeof(uint)) return (long)vfx.GetUInt(name);
                if (t == typeof(bool)) return vfx.GetBool(name);
                if (t == typeof(Vector2)) { var v = vfx.GetVector2(name); return new List<object> { R(v.x), R(v.y) }; }
                if (t == typeof(Vector3)) { var v = vfx.GetVector3(name); return new List<object> { R(v.x), R(v.y), R(v.z) }; }
                if (t == typeof(Vector4) || t == typeof(Color)) { var v = vfx.GetVector4(name); return new List<object> { R(v.x), R(v.y), R(v.z), R(v.w) }; }
                if (t == typeof(Gradient)) return CurveValues.GradientToJson(vfx.GetGradient(name));
                if (t == typeof(AnimationCurve)) return CurveValues.CurveToJson(vfx.GetAnimationCurve(name));
                if (typeof(Texture).IsAssignableFrom(t)) { var tex = vfx.GetTexture(name); return tex == null ? null : (object)Ref(tex); }
                if (t == typeof(Mesh)) { var m = vfx.GetMesh(name); return m == null ? null : (object)Ref(m); }
                if (t == typeof(SkinnedMeshRenderer)) { var s = vfx.GetSkinnedMeshRenderer(name); return s == null ? null : (object)Ref(s); }
                if (t == typeof(Matrix4x4)) return vfx.GetMatrix4x4(name).ToString();
            }
            catch (Exception ex)
            {
                return "<unreadable: " + ex.Message + ">";
            }
            return null;
        }

        private static Dictionary<string, object> Ref(UnityEngine.Object o) => VfxExposedParameters.Ref(o);

        private static double R(float f) => Math.Round(f, 5);

        private static SerializedProperty SheetEntry(SerializedObject so, string field, string name)
        {
            var arr = so.FindProperty($"m_PropertySheet.{field}.m_Array");
            if (arr == null) return null;
            for (var i = 0; i < arr.arraySize; i++)
            {
                var e = arr.GetArrayElementAtIndex(i);
                if (e.FindPropertyRelative("m_Name")?.stringValue == name) return e;
            }
            return null;
        }

        /// <summary>Current value of a leaf: the component's override when set, otherwise the graph default.</summary>
        private static object LeafValue(VfxParam leaf, SerializedObject so, out bool overridden)
        {
            overridden = false;
            if (so != null)
            {
                var entry = SheetEntry(so, leaf.Sheet, leaf.Path);
                if (entry != null && (entry.FindPropertyRelative("m_Overridden")?.boolValue ?? false))
                {
                    overridden = true;
                    return VfxExposedParameters.ReadSheetValue(entry.FindPropertyRelative("m_Value"), leaf.RealType);
                }
            }
            return VfxExposedParameters.ParseDefault(leaf.Sheet, leaf.RealType, leaf.DefaultJson);
        }

        /// <summary>A leaf's value, or a struct as {field: value} (nested for nested structs).</summary>
        private static object NodeValue(VfxParam p, SerializedObject so, ref bool anyOverridden)
        {
            if (p.IsLeaf)
            {
                var v = LeafValue(p, so, out var ov);
                anyOverridden |= ov;
                return v;
            }
            var d = new Dictionary<string, object>();
            foreach (var c in p.Children) d[c.Name] = NodeValue(c, so, ref anyOverridden);
            return d;
        }

        private static Dictionary<string, object> ParamJson(VfxParam p, SerializedObject so)
        {
            var d = new Dictionary<string, object> { { "name", p.Name }, { "type", VfxExposedParameters.FriendlyType(p.RealType) } };
            if (p.Category != null) d["category"] = p.Category;
            if (p.Spaceable && VfxExposedParameters.SpaceName(p.Space) != null) d["space"] = VfxExposedParameters.SpaceName(p.Space);
            var anyOverridden = false;
            d["value"] = NodeValue(p, so, ref anyOverridden);
            if (so != null)
            {
                d["overridden"] = anyOverridden;
                if (anyOverridden)
                {
                    var ignored = false;
                    d["default"] = NodeValue(p, null, ref ignored);
                }
            }
            if (!p.IsLeaf)
            {
                // The flattened names this struct is set through (set_exposed also takes {field: value} on the struct name).
                var fields = new List<object>();
                foreach (var leaf in p.Leaves())
                {
                    var f = new Dictionary<string, object> { { "name", leaf.Path }, { "type", VfxExposedParameters.FriendlyType(leaf.RealType) } };
                    if (so != null)
                    {
                        LeafValue(leaf, so, out var ov);
                        f["overridden"] = ov;
                    }
                    fields.Add(f);
                }
                d["fields"] = fields;
                if (fields.Count == 0) d["settable"] = false;
            }
            else
            {
                if (!float.IsInfinity(p.Min) && !float.IsInfinity(p.Max)) d["range"] = new List<object> { R(p.Min), R(p.Max) };
                if (p.EnumValues != null) d["enumValues"] = p.EnumValues.Cast<object>().ToList();
            }
            if (p.Tooltip != null) d["tooltip"] = p.Tooltip;
            return d;
        }

        private static List<object> ExposedList(VisualEffectAsset asset, VisualEffect vfx)
        {
            var roots = Params(asset);
            if (roots == null) return ExposedListCompiled(asset, vfx);
            var so = vfx != null ? new SerializedObject(vfx) : null;
            return roots.Select(r => (object)ParamJson(r, so)).ToList();
        }

        /// <summary>Fallback without the graph model: the compiled runtime sheet (flattened names, runtime values).</summary>
        private static List<object> ExposedListCompiled(VisualEffectAsset asset, VisualEffect vfx)
        {
            VisualEffect reader = vfx;
            GameObject temp = null;
            try
            {
                if (reader == null && asset != null)
                {
                    temp = new GameObject("MCP_VfxReader") { hideFlags = HideFlags.HideAndDontSave };
                    temp.SetActive(false);
                    reader = temp.AddComponent<VisualEffect>();
                    reader.visualEffectAsset = asset;
                }
                SerializedObject so = vfx != null ? new SerializedObject(vfx) : null;
                var list = new List<object>();
                foreach (var p in Exposed(asset))
                {
                    var d = new Dictionary<string, object>
                    {
                        { "name", p.name },
                        { "type", TypeName(p.type) },
                        { "value", ReadValue(reader, p.name, p.type) }
                    };
                    if (so != null)
                    {
                        var field = SheetField(p.type);
                        var entry = field != null ? SheetEntry(so, field, p.name) : null;
                        d["overridden"] = entry != null && (entry.FindPropertyRelative("m_Overridden")?.boolValue ?? false);
                    }
                    if (SheetField(p.type) == null) d["settable"] = false;
                    list.Add(d);
                }
                return list;
            }
            finally
            {
                if (temp != null) UnityEngine.Object.DestroyImmediate(temp);
            }
        }

        private static object ListExposed(Dictionary<string, object> args)
        {
            if (args.TryGetValue("target", out var t) && t != null && !(t is string ts && ts.Length == 0))
            {
                var vfx = ResolveVfx(args, out var err);
                if (vfx == null) return err;
                var result = new Dictionary<string, object>
                {
                    { "object", ObjectRefResolver.Describe(vfx.gameObject) },
                    { "asset", vfx.visualEffectAsset != null ? AssetDatabase.GetAssetPath(vfx.visualEffectAsset) : null },
                    { "exposed", ExposedList(vfx.visualEffectAsset, vfx) }
                };
                AddRuntimeState(result, vfx.visualEffectAsset, Params(vfx.visualEffectAsset));
                return result;
            }
            if (!args.TryGetValue("asset", out var raw) || raw == null) return ToolError.InvalidArgs("Pass target (a VisualEffect GameObject) or asset (a .vfx path).");
            var asset = ResolveAsset(raw, out var aerr);
            if (asset == null) return aerr;
            var assetResult = new Dictionary<string, object>
            {
                { "asset", AssetDatabase.GetAssetPath(asset) },
                { "exposed", ExposedList(asset, null) },
                { "note", "Values are the graph defaults; set_exposed on a VisualEffect overrides them per instance. Struct types (AABox, Sphere, Transform …) take {field: value} or their flattened field names." }
            };
            AddRuntimeState(assetResult, asset, Params(asset));
            return assetResult;
        }

        private static object SetExposed(Dictionary<string, object> args)
        {
            var vfx = ResolveVfx(args, out var err);
            if (vfx == null) return err;
            if (vfx.visualEffectAsset == null) return ToolError.InvalidArgs($"'{vfx.name}' has no VisualEffectAsset assigned.");
            var properties = args.TryGetValue("properties", out var raw) ? raw as Dictionary<string, object> : null;
            if (properties == null || properties.Count == 0) return ToolError.InvalidArgs("properties is required: {exposedName: value}.");

            var roots = Params(vfx.visualEffectAsset);
            if (roots == null) return SetExposedCompiled(args, vfx, properties);

            var so = new SerializedObject(vfx);
            var changes = new List<object>();
            var problems = new List<object>();
            foreach (var kv in properties)
            {
                var node = VfxExposedParameters.Find(roots, kv.Key, out var guess);
                if (node == null)
                {
                    var problem = new Dictionary<string, object>
                    {
                        { "property", kv.Key },
                        { "error", $"no exposed property '{kv.Key}'" + (guess != null ? $" — did you mean '{guess}'?" : ".") },
                        { "exposed", VfxExposedParameters.Keys(roots).Cast<object>().ToList() }
                    };
                    if (guess != null) problem["didYouMean"] = guess;
                    problems.Add(problem);
                    continue;
                }
                if (!node.Leaves().Any())
                {
                    problems.Add(new Dictionary<string, object> { { "property", kv.Key }, { "error", $"exposed type {VfxExposedParameters.FriendlyType(node.RealType)} has no property-sheet field and cannot be set by this tool." } });
                    continue;
                }
                var leaves = new List<KeyValuePair<VfxParam, object>>();
                if (!VfxExposedParameters.TryFlatten(node, kv.Value, leaves, out var flattenError))
                {
                    problems.Add(new Dictionary<string, object> { { "property", kv.Key }, { "type", VfxExposedParameters.FriendlyType(node.RealType) }, { "error", flattenError } });
                    continue;
                }
                foreach (var lv in leaves)
                {
                    var leaf = lv.Key;
                    var arr = so.FindProperty($"m_PropertySheet.{leaf.Sheet}.m_Array");
                    if (arr == null)
                    {
                        problems.Add(new Dictionary<string, object> { { "property", leaf.Path }, { "error", $"VisualEffect has no serialized sheet '{leaf.Sheet}'." } });
                        continue;
                    }
                    var before = LeafValue(leaf, so, out _);
                    var entry = SheetEntry(so, leaf.Sheet, leaf.Path);
                    if (entry == null)
                    {
                        arr.arraySize++;
                        entry = arr.GetArrayElementAtIndex(arr.arraySize - 1);
                        entry.FindPropertyRelative("m_Name").stringValue = leaf.Path;
                        // arraySize++ duplicates the previous entry: start from a clean value.
                        VfxExposedParameters.ResetFreshEntry(entry, leaf.RealType);
                    }
                    var valueProp = entry.FindPropertyRelative("m_Value");
                    if (!VfxExposedParameters.TryConvertLeaf(leaf, lv.Value, out var converted, out var convError) || !SerializedEdit.TryAssign(valueProp, converted, out convError)
                        || !VfxExposedParameters.CheckObjectType(valueProp, VfxExposedParameters.ObjectTypeFor(leaf.RealType), out convError))
                    {
                        problems.Add(new Dictionary<string, object> { { "property", leaf.Path }, { "type", VfxExposedParameters.FriendlyType(leaf.RealType) }, { "error", convError } });
                        continue;
                    }
                    entry.FindPropertyRelative("m_Overridden").boolValue = true;
                    changes.Add(new Dictionary<string, object>
                    {
                        { "property", leaf.Path }, { "type", VfxExposedParameters.FriendlyType(leaf.RealType) }, { "before", before },
                        { "after", VfxExposedParameters.ReadSheetValue(valueProp, leaf.RealType) }
                    });
                }
            }
            if (problems.Count > 0)
                return ToolError.Make(ToolErrorCodes.InvalidArgs, "set_exposed: nothing was changed — " + SerializedEdit.Summarize(problems),
                    "list_exposed shows names, types and current values; struct types take {field: value} or '<name>_<field>'.", false, new Dictionary<string, object> { { "propertyProblems", problems } });
            if (MutationGate.IsDryRun(args))
                return new Dictionary<string, object>
                {
                    { "dryRun", true }, { "action", "set_exposed" }, { "would", $"override {changes.Count} exposed propert{(changes.Count == 1 ? "y" : "ies")} on '{vfx.name}'" },
                    { "changes", changes }, { "note", "Nothing was changed. Re-run without dryRun to apply." }
                };
            using (new AuthoringUndoScope("MCP set VFX exposed " + vfx.name))
                so.ApplyModifiedProperties();
            var result = new Dictionary<string, object> { { "set", true }, { "changes", changes }, { "object", ObjectRefResolver.Describe(vfx.gameObject) } };
            AddRuntimeState(result, vfx.visualEffectAsset, roots);
            return result;
        }

        /// <summary>Fallback without the graph model: names and types from the compiled runtime sheet.</summary>
        private static object SetExposedCompiled(Dictionary<string, object> args, VisualEffect vfx, Dictionary<string, object> properties)
        {
            var exposed = Exposed(vfx.visualEffectAsset);
            var so = new SerializedObject(vfx);
            var changes = new List<object>();
            var problems = new List<object>();
            foreach (var kv in properties)
            {
                var p = exposed.FirstOrDefault(e => e.name == kv.Key);
                if (p.name == null) p = exposed.FirstOrDefault(e => string.Equals(e.name, kv.Key, StringComparison.OrdinalIgnoreCase));
                if (p.name == null)
                {
                    var guess = StringSuggest.Closest(kv.Key, exposed.Select(e => e.name));
                    problems.Add(new Dictionary<string, object>
                    {
                        { "property", kv.Key },
                        { "error", $"no exposed property '{kv.Key}'" + (guess != null ? $" — did you mean '{guess}'?" : ".") },
                        { "exposed", exposed.Select(e => (object)e.name).ToList() }
                    });
                    continue;
                }
                var field = SheetField(p.type);
                if (field == null)
                {
                    problems.Add(new Dictionary<string, object> { { "property", kv.Key }, { "error", $"exposed type {TypeName(p.type)} cannot be set by this tool." } });
                    continue;
                }
                var arr = so.FindProperty($"m_PropertySheet.{field}.m_Array");
                if (arr == null)
                {
                    problems.Add(new Dictionary<string, object> { { "property", kv.Key }, { "error", $"VisualEffect has no serialized sheet '{field}'." } });
                    continue;
                }
                var entry = SheetEntry(so, field, p.name);
                if (entry == null)
                {
                    arr.arraySize++;
                    entry = arr.GetArrayElementAtIndex(arr.arraySize - 1);
                    entry.FindPropertyRelative("m_Name").stringValue = p.name;
                    VfxExposedParameters.ResetFreshEntry(entry, p.type?.Name);
                }
                var valueProp = entry.FindPropertyRelative("m_Value");
                var leaf = new VfxParam { Name = p.name, Path = p.name, Sheet = field, RealType = p.type?.Name };
                if (!VfxExposedParameters.TryConvertLeaf(leaf, kv.Value, out var converted, out var convError) || !SerializedEdit.TryAssign(valueProp, converted, out convError)
                    || !VfxExposedParameters.CheckObjectType(valueProp, p.type != null && typeof(UnityEngine.Object).IsAssignableFrom(p.type) ? p.type : null, out convError))
                {
                    problems.Add(new Dictionary<string, object> { { "property", kv.Key }, { "type", TypeName(p.type) }, { "error", convError } });
                    continue;
                }
                entry.FindPropertyRelative("m_Overridden").boolValue = true;
                changes.Add(new Dictionary<string, object>
                {
                    { "property", p.name }, { "type", TypeName(p.type) }, { "before", ReadValue(vfx, p.name, p.type) }, { "after", SerializedEdit.Snapshot(valueProp) }
                });
            }
            if (problems.Count > 0)
                return ToolError.Make(ToolErrorCodes.InvalidArgs, "set_exposed: nothing was changed — " + SerializedEdit.Summarize(problems),
                    "list_exposed shows names, types and current values.", false, new Dictionary<string, object> { { "propertyProblems", problems } });
            if (MutationGate.IsDryRun(args))
                return new Dictionary<string, object>
                {
                    { "dryRun", true }, { "action", "set_exposed" }, { "would", $"override {changes.Count} exposed propert{(changes.Count == 1 ? "y" : "ies")} on '{vfx.name}'" },
                    { "changes", changes }, { "note", "Nothing was changed. Re-run without dryRun to apply." }
                };
            using (new AuthoringUndoScope("MCP set VFX exposed " + vfx.name))
                so.ApplyModifiedProperties();
            foreach (var c in changes.Cast<Dictionary<string, object>>())
            {
                var p = exposed.First(e => e.name == (string)c["property"]);
                c["after"] = ReadValue(vfx, p.name, p.type);
            }
            return new Dictionary<string, object> { { "set", true }, { "changes", changes }, { "object", ObjectRefResolver.Describe(vfx.gameObject) } };
        }

        private static object ResetExposed(Dictionary<string, object> args)
        {
            var vfx = ResolveVfx(args, out var err);
            if (vfx == null) return err;
            var names = args.TryGetValue("names", out var raw) && raw is List<object> l ? l.Select(o => o?.ToString()).Where(s => !string.IsNullOrEmpty(s)).ToList() : null;
            // A struct name (or a struct field path) resets every leaf under it.
            HashSet<string> sheetNames = null;
            if (names != null)
            {
                var roots = Params(vfx.visualEffectAsset);
                sheetNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var n in names)
                {
                    var node = roots != null ? VfxExposedParameters.Find(roots, n, out _) : null;
                    if (node != null) foreach (var leaf in node.Leaves()) sheetNames.Add(leaf.Path);
                    else sheetNames.Add(n);
                }
            }
            var so = new SerializedObject(vfx);
            var reset = new List<object>();
            var sheet = so.FindProperty("m_PropertySheet");
            if (sheet == null) return ToolError.Make(ToolErrorCodes.ToolError, "VisualEffect has no serialized property sheet.");
            foreach (var field in SheetFields)
            {
                var arr = so.FindProperty($"m_PropertySheet.{field}.m_Array");
                if (arr == null) continue;
                for (var i = 0; i < arr.arraySize; i++)
                {
                    var e = arr.GetArrayElementAtIndex(i);
                    var n = e.FindPropertyRelative("m_Name").stringValue;
                    var ov = e.FindPropertyRelative("m_Overridden");
                    if (ov == null || !ov.boolValue) continue;
                    if (sheetNames != null && !sheetNames.Contains(n)) continue;
                    ov.boolValue = false;
                    reset.Add(n);
                }
            }
            if (names != null && reset.Count == 0)
                return ToolError.InvalidArgs($"No override named {string.Join(", ", names)} on '{vfx.name}' (list_exposed shows overridden:true entries).");
            if (MutationGate.IsDryRun(args))
                return new Dictionary<string, object> { { "dryRun", true }, { "action", "reset_exposed" }, { "would", $"clear {reset.Count} override(s)" }, { "reset", reset }, { "note", "Nothing was changed. Re-run without dryRun to apply." } };
            using (new AuthoringUndoScope("MCP reset VFX exposed " + vfx.name))
                so.ApplyModifiedProperties();
            return new Dictionary<string, object> { { "reset", reset }, { "object", ObjectRefResolver.Describe(vfx.gameObject) } };
        }

        // ── events / playback ─────────────────────────────────────────

        private static object SendEvent(Dictionary<string, object> args)
        {
            var vfx = ResolveVfx(args, out var err);
            if (vfx == null) return err;
            var name = ToolRegistry.GetString(args, "event");
            if (string.IsNullOrEmpty(name)) return ToolError.InvalidArgs("event is required (get_info lists the graph's events; OnPlay / OnStop are built in).");
            var known = vfx.visualEffectAsset != null ? Events(vfx.visualEffectAsset).Cast<string>().ToList() : new List<string>();
            var warnings = new List<object>();
            if (known.Count > 0 && !known.Contains(name) && name != "OnPlay" && name != "OnStop")
            {
                var guess = StringSuggest.Closest(name, known);
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"The graph has no event '{name}'" + (guess != null ? $" — did you mean '{guess}'?" : "."),
                    "Events: " + string.Join(", ", known), false, guess != null ? new Dictionary<string, object> { { "didYouMean", guess } } : null);
            }
            VFXEventAttribute attr = null;
            if (args.TryGetValue("attributes", out var rawAttr) && rawAttr is Dictionary<string, object> attrs && attrs.Count > 0)
            {
                attr = vfx.CreateVFXEventAttribute();
                foreach (var kv in attrs)
                {
                    if (!SetAttribute(attr, kv.Key, kv.Value, out var why)) warnings.Add($"attribute '{kv.Key}': {why}");
                }
            }
            if (attr != null) vfx.SendEvent(name, attr); else vfx.SendEvent(name);
            var result = new Dictionary<string, object> { { "sent", name }, { "object", ObjectRefResolver.Describe(vfx.gameObject) } };
            if (warnings.Count > 0) result["warnings"] = warnings;
            if (!Application.isPlaying) result["note"] = "Edit mode: the effect reacts when it next renders (Scene/Game view) or on simulate.";
            return result;
        }

        private static bool SetAttribute(VFXEventAttribute a, string name, object value, out string why)
        {
            why = null;
            if (value is bool b)
            {
                if (a.HasBool(name)) { a.SetBool(name, b); return true; }
            }
            else if (SerializedEdit.TryDouble(value, out var d) && !(value is string))
            {
                if (a.HasFloat(name)) { a.SetFloat(name, (float)d); return true; }
                if (a.HasUint(name)) { a.SetUint(name, (uint)Math.Max(0, d)); return true; }
                if (a.HasInt(name)) { a.SetInt(name, (int)d); return true; }
            }
            else if (value is string || value is List<object> || value is Dictionary<string, object>)
            {
                if (value is string && a.HasVector3(name) && SerializedEdit.TryColor(value, Color.white, out var c, out _)) { a.SetVector3(name, new Vector3(c.r, c.g, c.b)); return true; }
                if (a.HasVector3(name) && SerializedEdit.TryVector3(value, Vector3.zero, out var v3, out _)) { a.SetVector3(name, v3); return true; }
                if (a.HasVector2(name) && SerializedEdit.TryFloats(value, new[] { "x", "y" }, new[] { 0f, 0f }, out var v2, out _)) { a.SetVector2(name, new Vector2(v2[0], v2[1])); return true; }
                if (a.HasVector4(name) && SerializedEdit.TryFloats(value, new[] { "x", "y", "z", "w" }, new[] { 0f, 0f, 0f, 0f }, out var v4, out _)) { a.SetVector4(name, new Vector4(v4[0], v4[1], v4[2], v4[3])); return true; }
            }
            why = "not an attribute of this graph's events, or the value type does not match (standard attributes: position, velocity, color, size, lifetime, alpha, …)";
            return false;
        }

        private static object Playback(string action, Dictionary<string, object> args)
        {
            var vfx = ResolveVfx(args, out var err);
            if (vfx == null) return err;
            switch (action)
            {
                case "play": vfx.pause = false; vfx.Play(); break;
                case "stop": vfx.Stop(); break;
                case "pause": vfx.pause = ToolRegistry.GetBool(args, "paused", true); break;
                case "reinit": vfx.Reinit(); break;
                case "simulate":
                    {
                        var time = ToolRegistry.GetFloat(args, "time", 1f);
                        var steps = Math.Max(1, ToolRegistry.GetInt(args, "steps", 30));
                        if (time <= 0f || time > 600f) return ToolError.InvalidArgs("time must be between 0 and 600 seconds.");
                        vfx.Simulate(time / steps, (uint)steps);
                        break;
                    }
            }
            return new Dictionary<string, object>
            {
                { "action", action },
                { "object", ObjectRefResolver.Describe(vfx.gameObject) },
                { "paused", vfx.pause },
                { "aliveParticleCount", vfx.aliveParticleCount },
                { "playMode", Application.isPlaying }
            };
        }
#endif
    }
}

#endif
