// TerrainTools — manage_terrain: create terrains (TerrainData asset +
// GameObject + collider), sculpt heights (flat / raise / lower / smooth /
// noise / ramp / crater / plateau), import/export heightmaps, sample heights,
// manage and paint terrain layers (brush or slope/height rules), place and
// clear trees, add and paint detail (grass) layers. Every edit is ONE Undo
// step (Undo.RegisterCompleteObjectUndo on the TerrainData and its splat
// textures), deterministic for a given seed, and returns before/after stats.
// The math lives in TerrainOps (pure, unit-tested).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using UnityEditor;

using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMCP
{
    internal static class TerrainTools
    {
        private const string ArrayOrObject = "{\"type\":[\"array\",\"object\"]}";
        private const string NumberOrArray = "{\"type\":[\"number\",\"array\"]}";
        private const string StringOrNumber = "{\"type\":[\"string\",\"number\"]}";
        private const string ColorSchema = "{\"type\":[\"string\",\"array\",\"object\"]}";
        private const string PointsSchema = "{\"type\":\"array\",\"items\":{\"type\":[\"array\",\"object\"]}}";

        [MCPTool("manage_terrain",
            Description = "Sculpt and paint terrain. Edits cover the whole terrain unless scoped by area, region or circle. TerrainData saves immediately with Undo. Preview with dryRun. Overwrite requires confirm:true.",
            Details = "Built-in Unity terrain authoring: create, get, sculpt heights (set_heights modes, heightmap import/export, sample_height), texture layers, trees and details. " +
                          "Every edit is one Ctrl+Z step, deterministic for a seed, and returns before/after stats; TerrainData edits are saved to the asset at once. " +
                          "Without target, the only Terrain in the loaded scenes. Areas: circle, region or area (world units, or space:'normalized'); none = whole terrain. " +
                          "dryRun:true previews without writing; overwrite:true needs confirm:true." + "\n\n" +
                "create: TerrainData asset (dataPath, authoring-root confined; default <root>/Terrain/<name>.asset) + Terrain GameObject with TerrainCollider; size {x,y,z} (y = max height), resolutions snapped to valid values. get: size, resolutions, layers (+coverage), tree/detail prototypes, height stats. " +
                          "set_heights mode: flat|raise|lower|smooth|noise|ramp|crater|plateau over `circle` {center:[x,z],radius}, `region` {x,z,width,depth} or `area` (either shape, or 'all') (world units by default, space:'normalized' for 0..1; none of them = whole terrain; a malformed area is an error, never the whole terrain), strength 0..1, falloff 0..1 (soft edge). Heights are meters above the terrain's base: flat/plateau use `height` (default: the area's current mean height), raise/lower `amount`, ramp heightFrom→heightTo along axis, crater depth+rimHeight (circle), smooth kernel+iterations, noise = seeded Perlin fBm (scale m per feature, octaves, amplitude m, seed, centered). " +
                          "import_heightmap/export_heightmap: 16-bit PNG or RAW (16-bit little-endian, or bitDepth 8), resampled to the terrain resolution; export path is authoring-root confined, its format must match the extension (an extension-less path gets one). sample_height: points [[x,z],…] → height, steepness, normal, layer weights. " +
                          "add_layer: TerrainLayer from `texture` (creates a .terrainlayer asset) or an existing `layer` asset; tileSize, normalMap. paint_layer: brush a layer (opacity, falloff); paint_by_rule: auto-texture where slopeRange (degrees) / heightRange (m) match, soft edges slopeBlend/heightBlend; remove_layer keeps the other layers' paint (renormalized). " +
                          "add_tree_prototype {prefab} (root needs MeshRenderer or LODGroup); place_trees {prototype, count or density (per hectare), seed, minScale/maxScale, slopeRange, heightRange, minDistance} reports placed + rejections; clear_trees {circle | region | area, prototype?} (no area = every tree on the terrain). " +
                          "add_detail {prefab (instanced mesh) or texture (grass)}; paint_details {detail, density 0..1, erase}. dryRun:true computes the stats and writes nothing. Ctrl+Z reverts TerrainData edits in memory.",
            Destructive = true,
            Tags = new[] { "modeling/terrain" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "create", "get", "set_heights", "import_heightmap", "export_heightmap", "sample_height", "add_layer", "paint_layer", "paint_by_rule", "remove_layer", "add_tree_prototype", "place_trees", "clear_trees", "add_detail", "paint_details" })]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = "Terrain handle. Default sole loaded Terrain.")]
        [MCPParam("name", Description = "Default Terrain")]
        [MCPParam("position", Type = "array", ItemType = "number", Description = "World min [x,y,z], default origin")]
        [MCPParam("size", JsonSchema = ArrayOrObject, Description = "Metres [x,y,z] or object, default [500,100,500]")]
        [MCPParam("heightmapResolution", Type = "number", Description = "33..4097, snaps to 2^n+1 (513)")]
        [MCPParam("alphamapResolution", Type = "number", Description = "16..4096, power of two (512)")]
        [MCPParam("detailResolution", Type = "number", Description = "Grass map (512)")]
        [MCPParam("material", Description = "Terrain material path/guid")]
        [MCPParam("dataPath", Description = "New TerrainData under authoring root (Terrain/<name>.asset)")]
        [MCPParam("mode", EnumValues = new[] { "flat", "raise", "lower", "smooth", "noise", "ramp", "crater", "plateau" }, Description = "set_heights")]
        [MCPParam("area", JsonSchema = "{\"type\":[\"object\",\"array\",\"string\"]}", Description = "Circle, region or 'all'")]
        [MCPParam("region", JsonSchema = ArrayOrObject, Description = "[x,z,width,depth] or object")]
        [MCPParam("circle", Type = "object", Description = "{center:[x,z],radius}")]
        [MCPParam("space", EnumValues = new[] { "world", "normalized" }, Description = "World (default) or normalized 0..1")]
        [MCPParam("strength", Type = "number", Description = "Height blend 0..1 (1)")]
        [MCPParam("falloff", Type = "number", Description = "Soft edge 0..1 (plateau .3, layer .5, else 0)")]
        [MCPParam("height", Type = "number", Description = "Flat/plateau metres above base (area mean)")]
        [MCPParam("amount", Type = "number", Description = "Raise/lower metres (5% of size.y)")]
        [MCPParam("heightFrom", Type = "number", Description = "Ramp start (m)")]
        [MCPParam("heightTo", Type = "number", Description = "Ramp end (m)")]
        [MCPParam("axis", EnumValues = new[] { "x", "z" }, Description = "Ramp axis (x)")]
        [MCPParam("depth", Type = "number", Description = "Crater metres (radius/4, max size.y/2)")]
        [MCPParam("rimHeight", Type = "number", Description = "Crater rim metres (30% depth)")]
        [MCPParam("kernel", Type = "number", Description = "Smooth radius in samples (2)")]
        [MCPParam("iterations", Type = "number", Description = "Smooth passes (1)")]
        [MCPParam("scale", Type = "number", Description = "Noise metres/feature (size.x/4)")]
        [MCPParam("octaves", Type = "number", Description = "Noise 1..8 (4)")]
        [MCPParam("amplitude", Type = "number", Description = "Noise metres (20% size.y)")]
        [MCPParam("persistence", Type = "number", Description = "Noise amplitude decay (.5)")]
        [MCPParam("lacunarity", Type = "number", Description = "Noise frequency gain (2)")]
        [MCPParam("centered", Type = "boolean", Description = "Signed noise")]
        [MCPParam("seed", Type = "number", Description = "Noise/trees (0)")]
        [MCPParam("path", Description = "Heightmap PNG/RAW. Export under authoring root.")]
        [MCPParam("format", EnumValues = new[] { "png", "raw" }, Description = "From extension")]
        [MCPParam("bitDepth", Type = "number", Description = "RAW 16 or 8")]
        [MCPParam("flipVertically", Type = "boolean", Description = "RAW top-down")]
        [MCPParam("rawWidth", Type = "number", Description = "Non-square RAW samples/row")]
        [MCPParam("points", JsonSchema = PointsSchema, Description = "Sample [[x,z],...] or [{x,z},...]")]
        [MCPParam("texture", Description = "Diffuse or grass texture path/guid")]
        [MCPParam("normalMap", Description = "Layer Texture2D path/guid")]
        [MCPParam("tileSize", JsonSchema = NumberOrArray, Description = "Layer metres or [x,z] (15)")]
        [MCPParam("layer", JsonSchema = StringOrNumber, Description = "Add by path/guid, paint/remove by index/name/path")]
        [MCPParam("layerPath", Description = "New .terrainlayer beside TerrainData by default")]
        [MCPParam("metallic", Type = "number", Description = "Layer 0..1")]
        [MCPParam("smoothness", Type = "number", Description = "Layer 0..1")]
        [MCPParam("opacity", Type = "number", Description = "Paint 0..1 (1)")]
        [MCPParam("slopeRange", JsonSchema = ArrayOrObject, Description = "Rule/trees [min,max] degrees")]
        [MCPParam("heightRange", JsonSchema = ArrayOrObject, Description = "Rule/trees [min,max] m above base")]
        [MCPParam("slopeBlend", Type = "number", Description = "Rule edge degrees (5)")]
        [MCPParam("heightBlend", Type = "number", Description = "Rule edge metres (2)")]
        [MCPParam("prefab", Description = "Tree/detail prefab or model path/guid")]
        [MCPParam("bendFactor", Type = "number", Description = "Tree wind")]
        [MCPParam("prototype", JsonSchema = StringOrNumber, Description = "Tree index/prefab path/name. Omit to clear ALL.")]
        [MCPParam("count", Type = "number", Description = "Trees, max 100000")]
        [MCPParam("density", Type = "number", Description = "Trees/ha or detail fill 0..1 (1)")]
        [MCPParam("minScale", Type = "number", Description = "Trees (.8)")]
        [MCPParam("maxScale", Type = "number", Description = "Trees (1.2)")]
        [MCPParam("minDistance", Type = "number", Description = "Tree spacing metres (0)")]
        [MCPParam("detail", JsonSchema = StringOrNumber, Description = "Detail index or prefab/texture name")]
        [MCPParam("renderMode", EnumValues = new[] { "grass", "grass_billboard", "vertex_lit" }, Description = "Texture grass_billboard, prefab vertex_lit")]
        [MCPParam("minWidth", Type = "number", Description = "Detail (1)")]
        [MCPParam("maxWidth", Type = "number", Description = "Detail (2)")]
        [MCPParam("minHeight", Type = "number", Description = "Detail (1)")]
        [MCPParam("maxHeight", Type = "number", Description = "Detail (2)")]
        [MCPParam("healthyColor", JsonSchema = ColorSchema, Description = "Detail #RRGGBB or [r,g,b,a]")]
        [MCPParam("dryColor", JsonSchema = ColorSchema, Description = "Detail #RRGGBB or [r,g,b,a]")]
        [MCPParam("maxPerCell", Type = "number", Description = "Detail at density 1 (8, coverage 255)")]
        [MCPParam("erase", Type = "boolean", Description = "Remove details in area")]
        [MCPParam("overwrite", Type = "boolean", Description = "Replace asset/file with confirm:true")]
        [MCPParam("confirm", Type = "boolean", Description = "Required with overwrite:true.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview without writing")]
        internal static object ManageTerrain(Dictionary<string, object> args)
        {
#if !UNITY_MCP_HAS_TERRAIN
            return ToolError.NotSupported("The built-in Terrain module (com.unity.modules.terrain) is disabled in this project.",
                "Enable it: manage_packages {action:'add', name:'com.unity.modules.terrain'} (Package Manager > Built-in > Terrain).");
#else
            var action = ToolRegistry.GetString(args, "action");
            try
            {
                switch (action)
                {
                    case "create": return Create(args);
                    case "get": return WithTerrain(args, Get);
                    case "set_heights": return WithTerrain(args, SetHeights);
                    case "import_heightmap": return WithTerrain(args, ImportHeightmap);
                    case "export_heightmap": return WithTerrain(args, ExportHeightmap);
                    case "sample_height": return WithTerrain(args, SampleHeight);
                    case "add_layer": return WithTerrain(args, AddLayer);
                    case "paint_layer": return WithTerrain(args, PaintLayer);
                    case "paint_by_rule": return WithTerrain(args, PaintByRule);
                    case "remove_layer": return WithTerrain(args, RemoveLayer);
                    case "add_tree_prototype": return WithTerrain(args, AddTreePrototype);
                    case "place_trees": return WithTerrain(args, PlaceTrees);
                    case "clear_trees": return WithTerrain(args, ClearTrees);
                    case "add_detail": return WithTerrain(args, AddDetail);
                    case "paint_details": return WithTerrain(args, PaintDetails);
                    default: return ToolError.InvalidArgs($"Unknown action: {action}");
                }
            }
            catch (ArgumentException ex)
            {
                return ToolError.InvalidArgs(ex.Message);
            }
#endif
        }

#if UNITY_MCP_HAS_TERRAIN

        // ── Target resolution ─────────────────────────────────────────

        private static object WithTerrain(Dictionary<string, object> args, Func<Dictionary<string, object>, Terrain, object> body)
        {
            if (!TryResolveTerrain(args, out var terrain, out var error)) return error;
            if (terrain.terrainData == null)
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"Terrain '{terrain.name}' has no TerrainData.", "Assign a TerrainData asset, or create a new terrain with manage_terrain create.", false);
            return body(args, terrain);
        }

        internal static bool TryResolveTerrain(Dictionary<string, object> args, out Terrain terrain, out Dictionary<string, object> error)
        {
            terrain = null;
            error = null;
            if (args.TryGetValue("target", out var raw) && raw != null)
            {
                if (!ObjectRefResolver.TryResolve(new Dictionary<string, object> { { "target", raw } }, out var obj, out error))
                    return false;
                terrain = obj as Terrain ?? (obj as GameObject)?.GetComponent<Terrain>() ?? (obj as Component)?.GetComponent<Terrain>();
                if (terrain == null)
                {
                    error = ToolError.Make(ToolErrorCodes.InvalidArgs, $"'{obj.name}' ({obj.GetType().Name}) has no Terrain component.",
                        "Pass the terrain GameObject (manage_terrain get without target lists the scene's terrain when there is exactly one).", false,
                        new Dictionary<string, object> { { "object", ObjectRefResolver.Describe(obj) } });
                    return false;
                }
                return true;
            }

            var all = ScreenGeometry.FindAll<Terrain>(true);
            var inScenes = all.Where(t => t != null && t.gameObject.scene.IsValid() && !EditorUtility.IsPersistent(t)).ToList();
            if (inScenes.Count == 1)
            {
                terrain = inScenes[0];
                return true;
            }
            error = inScenes.Count == 0
                ? ToolError.NotFound("Terrain", null, "No Terrain in the loaded scenes: create one with manage_terrain create.")
                : ToolError.Make(ToolErrorCodes.InvalidArgs, $"{inScenes.Count} terrains are loaded; pass target to pick one.", "Use one of the listed handles as target.", false,
                    new Dictionary<string, object> { { "candidates", inScenes.Select(t => (object)ObjectRefResolver.Describe(t.gameObject)).ToList() } });
            return false;
        }

        // ── Shared helpers ────────────────────────────────────────────

        private static float F(Dictionary<string, object> args, string key, float def)
        {
            if (!args.TryGetValue(key, out var raw) || raw == null) return def;
            if (!SerializedEdit.TryDouble(raw, out var d) || double.IsNaN(d) || double.IsInfinity(d))
                throw new ArgumentException($"'{key}' must be a number.");
            return (float)d;
        }

        private static bool Has(Dictionary<string, object> args, string key) => args.TryGetValue(key, out var v) && v != null;

        private static Dictionary<string, object> Ident(Terrain terrain)
        {
            var d = ObjectRefResolver.Describe(terrain.gameObject);
            var path = AssetDatabase.GetAssetPath(terrain.terrainData);
            if (!string.IsNullOrEmpty(path)) d["terrainData"] = path;
            return d;
        }

        private static void Save(TerrainData td)
        {
            EditorUtility.SetDirty(td);
            if (EditorUtility.IsPersistent(td)) AssetDatabase.SaveAssetIfDirty(td);
        }

        private static UnityEngine.Object[] UndoTargets(TerrainData td, bool includeSplats)
        {
            var list = new List<UnityEngine.Object> { td };
            if (includeSplats)
                foreach (var t in td.alphamapTextures) if (t != null) list.Add(t);
            return list.ToArray();
        }

        private static T LoadAsset<T>(string handle, string argName, out Dictionary<string, object> error) where T : UnityEngine.Object
        {
            error = null;
            if (string.IsNullOrWhiteSpace(handle))
            {
                error = ToolError.InvalidArgs($"{argName} is required.");
                return null;
            }
            UnityEngine.Object obj = null;
            var h = handle.Trim();
            var path = AssetDatabase.GUIDToAssetPath(h);
            if (!string.IsNullOrEmpty(path)) obj = AssetDatabase.LoadAssetAtPath<T>(path);
            if (obj == null) obj = AssetDatabase.LoadAssetAtPath<T>(h);
            if (obj == null && ObjectRefResolver.TryResolve(new Dictionary<string, object> { { "target", h } }, out var resolved, out _))
                obj = resolved as T;
            if (obj == null)
            {
                error = ToolError.NotFound($"{typeof(T).Name} '{handle}' ({argName})", null, $"Pass an asset path or guid of a {typeof(T).Name}.");
                return null;
            }
            return (T)obj;
        }

        private static float[,] AllHeights(TerrainData td) =>
            td.GetHeights(0, 0, td.heightmapResolution, td.heightmapResolution);

        private static Dictionary<string, object> Window(int x, int y, int w, int h, string unit) =>
            new Dictionary<string, object> { { "x", x }, { "y", y }, { "width", w }, { "height", h }, { "unit", unit } };

        // ── create ────────────────────────────────────────────────────

        private static object Create(Dictionary<string, object> args)
        {
            var name = ToolRegistry.GetString(args, "name", "Terrain");
            if (string.IsNullOrWhiteSpace(name)) name = "Terrain";

            var position = Vector3.zero;
            if (Has(args, "position") && !SerializedEdit.TryVector3(args["position"], Vector3.zero, out position, out var posErr))
                return ToolError.InvalidArgs("position " + posErr);
            var size = new Vector3(500, 100, 500);
            if (Has(args, "size") && !SerializedEdit.TryVector3(args["size"], size, out size, out var sizeErr))
                return ToolError.InvalidArgs("size " + sizeErr);
            if (size.x <= 0 || size.y <= 0 || size.z <= 0)
                return ToolError.InvalidArgs("size components must be positive.");

            var hRes = TerrainOps.SnapHeightmapResolution(ToolRegistry.GetInt(args, "heightmapResolution", 513));
            var aRes = TerrainOps.SnapPowerOfTwo(ToolRegistry.GetInt(args, "alphamapResolution", 512), 16, 4096);
            var dRes = Mathf.Clamp(ToolRegistry.GetInt(args, "detailResolution", 512), 0, 4048);

            Material material = null;
            var materialArg = ToolRegistry.GetString(args, "material");
            if (!string.IsNullOrEmpty(materialArg))
            {
                material = LoadAsset<Material>(materialArg, "material", out var matErr);
                if (material == null) return matErr;
            }

            var rawPath = ToolRegistry.GetString(args, "dataPath");
            if (string.IsNullOrEmpty(rawPath)) rawPath = "Terrain/" + SanitizeFileName(name) + ".asset";
            if (!AuthoringAssets.TryResolveNewAssetPath(rawPath, ".asset", "dataPath", out var dataPath, out var pathError))
                return pathError;
            var exists = AuthoringAssets.Exists(dataPath);
            if (exists && !ToolRegistry.GetBool(args, "overwrite"))
                return AuthoringAssets.ExistsError(dataPath, "dataPath", "terrains using the old TerrainData lose it");

            var gate = MutationGate.Check(args, "create",
                $"create terrain '{name}' ({size.x}x{size.y}x{size.z} m at {position}) with TerrainData '{dataPath}'" + (exists ? " REPLACING the existing asset" : ""),
                requiresConfirm: exists,
                preview: () => new Dictionary<string, object>
                {
                    { "dataPath", dataPath }, { "heightmapResolution", hRes }, { "alphamapResolution", aRes }, { "detailResolution", dRes }
                });
            if (gate != null) return gate;

            if (!AuthoringAssets.EnsureParentFolders(dataPath, out var folderError))
                return ToolError.Make(ToolErrorCodes.ToolError, folderError);
            if (exists && !AssetDatabase.DeleteAsset(dataPath))
                return ToolError.Make(ToolErrorCodes.ToolError, $"Could not replace '{dataPath}'.");

            var td = new TerrainData();
            td.heightmapResolution = hRes;
            td.alphamapResolution = aRes;
            td.baseMapResolution = Mathf.Clamp(TerrainOps.SnapPowerOfTwo(aRes, 16, 2048), 16, 2048);
            td.SetDetailResolution(dRes, 32);
            td.size = size;
            td.name = Path.GetFileNameWithoutExtension(dataPath);
            AssetDatabase.CreateAsset(td, dataPath);

            string materialNote = null;
            GameObject go;
            using (new AuthoringUndoScope($"MCP create terrain {name}"))
            {
                go = Terrain.CreateTerrainGameObject(td);
                go.name = name;
                go.transform.position = position;
                var terrain = go.GetComponent<Terrain>();
                if (material == null)
                {
                    material = DefaultPipelineTerrainMaterial();
                    if (material != null) materialNote = "render pipeline default terrain material";
                }
                if (material != null) terrain.materialTemplate = material;
                Undo.RegisterCreatedObjectUndo(go, $"MCP create terrain {name}");
            }
            AssetDatabase.SaveAssetIfDirty(td);
            var t = go.GetComponent<Terrain>();

            var result = new Dictionary<string, object>
            {
                { "created", true },
                { "terrain", Ident(t) },
                { "terrainData", dataPath },
                { "position", Vec(position) },
                { "size", Vec(td.size) },
                { "heightmapResolution", td.heightmapResolution },
                { "alphamapResolution", td.alphamapResolution },
                { "detailResolution", td.detailResolution },
                { "hasCollider", go.GetComponent("TerrainCollider") != null },
                { "material", t.materialTemplate != null ? (AssetDatabase.GetAssetPath(t.materialTemplate) is string mp && mp.Length > 0 ? mp : t.materialTemplate.name) : null },
                { "overwritten", exists }
            };
            if (materialNote != null) result["materialSource"] = materialNote;
            return result;
        }

        /// <summary>The active SRP's default terrain material (reflection: the property is obsolete on newer pipelines but still answers).</summary>
        private static Material DefaultPipelineTerrainMaterial()
        {
            var rp = GraphicsSettings.currentRenderPipeline;
            if (rp == null) return null;
            try
            {
                var prop = rp.GetType().GetProperty("defaultTerrainMaterial");
                if (prop?.GetValue(rp) is Material m && m != null) return m;
            }
            catch { }
            var shader = Shader.Find("Universal Render Pipeline/Terrain/Lit") ?? Shader.Find("HDRP/TerrainLit");
            if (shader == null) return null;
            var guids = AssetDatabase.FindAssets("t:Material TerrainLit");
            foreach (var g in guids)
            {
                var m = AssetDatabase.LoadAssetAtPath<Material>(AssetDatabase.GUIDToAssetPath(g));
                if (m != null && m.shader == shader) return m;
            }
            return null;
        }

        private static string SanitizeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var chars = name.Select(c => invalid.Contains(c) || c == '/' || c == '\\' ? '_' : c).ToArray();
            return new string(chars).Trim();
        }

        private static List<object> Vec(Vector3 v) => new List<object> { TerrainOps.Round(v.x), TerrainOps.Round(v.y), TerrainOps.Round(v.z) };

        // ── get ───────────────────────────────────────────────────────

        private static object Get(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            var layers = td.terrainLayers ?? new TerrainLayer[0];
            float[] coverage = null;
            if (layers.Length > 0 && td.alphamapLayers == layers.Length)
                coverage = TerrainOps.Coverage(td.GetAlphamaps(0, 0, td.alphamapWidth, td.alphamapHeight));

            var trees = td.treeInstances;
            var protos = td.treePrototypes;
            var treeCounts = new int[protos.Length];
            foreach (var ti in trees)
                if (ti.prototypeIndex >= 0 && ti.prototypeIndex < treeCounts.Length) treeCounts[ti.prototypeIndex]++;

            var details = td.detailPrototypes;
            var detailList = new List<object>();
            for (var i = 0; i < details.Length; i++)
            {
                var dp = details[i];
                var layer = td.detailResolution > 0 ? td.GetDetailLayer(0, 0, td.detailWidth, td.detailHeight, i) : new int[0, 0];
                var painted = 0;
                foreach (var v in layer) if (v > 0) painted++;
                detailList.Add(new Dictionary<string, object>
                {
                    { "index", i },
                    { "prefab", dp.prototype != null ? AssetDatabase.GetAssetPath(dp.prototype) : null },
                    { "texture", dp.prototypeTexture != null ? AssetDatabase.GetAssetPath(dp.prototypeTexture) : null },
                    { "renderMode", dp.renderMode.ToString() },
                    { "usePrototypeMesh", dp.usePrototypeMesh },
                    { "paintedCells", painted }
                });
            }

            return new Dictionary<string, object>
            {
                { "terrain", Ident(terrain) },
                { "position", Vec(terrain.transform.position) },
                { "size", Vec(td.size) },
                { "heightmapResolution", td.heightmapResolution },
                { "alphamapResolution", td.alphamapResolution },
                { "baseMapResolution", td.baseMapResolution },
                { "detailResolution", td.detailResolution },
                { "detailScatterMode", DetailScatterModeName(td) },
                { "material", terrain.materialTemplate != null ? (AssetDatabase.GetAssetPath(terrain.materialTemplate) is string mp && mp.Length > 0 ? mp : terrain.materialTemplate.name) : null },
                { "hasCollider", terrain.GetComponent("TerrainCollider") != null },
                { "heights", TerrainOps.HeightStats(AllHeights(td), td.size.y) },
                { "layers", layers.Select((l, i) => (object)LayerInfo(l, i, coverage)).ToList() },
                { "treePrototypes", protos.Select((p, i) => (object)new Dictionary<string, object>
                    {
                        { "index", i },
                        { "prefab", p.prefab != null ? AssetDatabase.GetAssetPath(p.prefab) : null },
                        { "name", p.prefab != null ? p.prefab.name : null },
                        { "instances", treeCounts[i] }
                    }).ToList() },
                { "treeInstanceCount", trees.Length },
                { "detailPrototypes", detailList }
            };
        }

        private static string DetailScatterModeName(TerrainData td)
        {
#if UNITY_2022_2_OR_NEWER
            return td.detailScatterMode.ToString();
#else
            return "InstanceCountMode";
#endif
        }

        private static Dictionary<string, object> LayerInfo(TerrainLayer l, int index, float[] coverage)
        {
            var d = new Dictionary<string, object> { { "index", index } };
            if (l == null) { d["missing"] = true; return d; }
            d["name"] = l.name;
            d["assetPath"] = AssetDatabase.GetAssetPath(l);
            d["diffuse"] = l.diffuseTexture != null ? AssetDatabase.GetAssetPath(l.diffuseTexture) : null;
            d["normalMap"] = l.normalMapTexture != null ? AssetDatabase.GetAssetPath(l.normalMapTexture) : null;
            d["tileSize"] = new List<object> { l.tileSize.x, l.tileSize.y };
            if (coverage != null && index < coverage.Length) d["coverage"] = Math.Round(coverage[index], 4);
            return d;
        }

        // ── set_heights ───────────────────────────────────────────────

        private static object SetHeights(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            var mode = ToolRegistry.GetString(args, "mode");
            if (string.IsNullOrEmpty(mode))
                return ToolError.InvalidArgs($"mode is required: one of {string.Join(", ", TerrainOps.HeightModes)}.");
            if (!TerrainOps.HeightModes.Contains(mode))
                return ToolError.InvalidArgs($"Unknown mode '{mode}'" + (StringSuggest.Closest(mode, TerrainOps.HeightModes) is string s ? $"; did you mean '{s}'?" : "."));

            var size = td.size;
            var area = TerrainOps.ParseArea(args, terrain.transform.position, size, mode == "plateau" ? 0.3f : 0f, out var areaError);
            if (area == null) return ToolError.InvalidArgs(areaError);
            if (mode == "crater" && !area.IsCircle)
                return ToolError.InvalidArgs("mode crater needs a circle {center:[x,z], radius}.");
            if (mode == "ramp" && area.IsCircle)
                return ToolError.InvalidArgs("mode ramp needs a region (or the whole terrain), not a circle.");

            var strength = Mathf.Clamp01(F(args, "strength", 1f));
            var res = td.heightmapResolution;
            var all = AllHeights(td);
            var before = TerrainOps.HeightStats(all, size.y);

            // The window the op touches (craters also raise a rim just outside the radius).
            var windowArea = area;
            if (mode == "crater")
                windowArea = TerrainArea.Circle(area.Cu, area.Cv, area.Ru * 1.35f, area.Rv * 1.35f, 0f);
            if (!windowArea.SampleWindow(res, out var i0, out var j0, out var i1, out var j1))
                return ToolError.InvalidArgs("The area does not overlap the terrain.", null, "Check region/circle against the terrain position and size (manage_terrain get).");
            var w = i1 - i0 + 1;
            var h = j1 - j0 + 1;

            var next = new float[h, w];
            var inv = 1f / Mathf.Max(size.y, 1e-6f);
            var scale = res - 1f;

            // Mode parameters. flat/plateau without `height` level to the area's CURRENT mean
            // height (never silently to 0 = the terrain base).
            float height;
            double? defaultedHeight = null;
            if (Has(args, "height"))
            {
                if (!SerializedEdit.TryDouble(args["height"], out var hd)) return ToolError.InvalidArgs("height must be a number (meters above the terrain base).");
                height = (float)hd * inv;
            }
            else if (mode == "flat" || mode == "plateau")
            {
                double sum = 0;
                var n = 0;
                for (var y = 0; y < h; y++)
                    for (var x = 0; x < w; x++)
                        if (area.Weight((i0 + x) / scale, (j0 + y) / scale) > 0f) { sum += all[j0 + y, i0 + x]; n++; }
                height = n > 0 ? (float)(sum / n) : 0f;
                defaultedHeight = TerrainOps.Round(height * size.y);
            }
            else height = 0f;
            var amount = F(args, "amount", size.y * 0.05f) * inv;
            float[,] blurred = null;
            int margin = 0;
            if (mode == "smooth")
            {
                var kernel = Mathf.Clamp(ToolRegistry.GetInt(args, "kernel", 2), 1, 64);
                var iterations = Mathf.Clamp(ToolRegistry.GetInt(args, "iterations", 1), 1, 32);
                margin = kernel * iterations;
                var ei0 = Math.Max(0, i0 - margin); var ej0 = Math.Max(0, j0 - margin);
                var ei1 = Math.Min(res - 1, i1 + margin); var ej1 = Math.Min(res - 1, j1 + margin);
                var ext = new float[ej1 - ej0 + 1, ei1 - ei0 + 1];
                for (var y = ej0; y <= ej1; y++) for (var x = ei0; x <= ei1; x++) ext[y - ej0, x - ei0] = all[y, x];
                var b = TerrainOps.BoxBlur(ext, kernel, iterations);
                blurred = new float[h, w];
                for (var y = 0; y < h; y++) for (var x = 0; x < w; x++) blurred[y, x] = b[y + j0 - ej0, x + i0 - ei0];
            }
            Vector2[] offsets = null;
            float noiseScale = 0, amplitude = 0, persistence = 0, lacunarity = 0;
            var centered = ToolRegistry.GetBool(args, "centered");
            if (mode == "noise")
            {
                var octaves = Mathf.Clamp(ToolRegistry.GetInt(args, "octaves", 4), 1, 8);
                offsets = TerrainOps.NoiseOffsets(ToolRegistry.GetInt(args, "seed", 0), octaves);
                noiseScale = Mathf.Max(F(args, "scale", size.x / 4f), 1e-3f);
                amplitude = F(args, "amplitude", size.y * 0.2f) * inv;
                persistence = Mathf.Clamp(F(args, "persistence", 0.5f), 0.01f, 1f);
                lacunarity = Mathf.Clamp(F(args, "lacunarity", 2f), 1f, 4f);
            }
            var heightFrom = F(args, "heightFrom", 0f) * inv;
            var heightTo = F(args, "heightTo", size.y * 0.5f) * inv;
            var axis = ToolRegistry.GetString(args, "axis", "x");
            float depth = 0, rim = 0;
            if (mode == "crater")
            {
                var radiusM = area.Ru * size.x;
                depth = Has(args, "depth") ? F(args, "depth", 0) : Mathf.Min(radiusM * 0.25f, size.y * 0.5f);
                rim = Has(args, "rimHeight") ? F(args, "rimHeight", 0) : depth * 0.3f;
            }

            var changed = 0;
            float maxRaise = 0f, maxLower = 0f;
            for (var y = 0; y < h; y++)
            {
                var v = (j0 + y) / scale;
                for (var x = 0; x < w; x++)
                {
                    var u = (i0 + x) / scale;
                    var cur = all[j0 + y, i0 + x];
                    float result;
                    if (mode == "crater")
                    {
                        var d = area.Distance(u, v);
                        result = cur + TerrainOps.CraterOffset(d, depth, rim) * inv * strength;
                    }
                    else
                    {
                        var wgt = area.Weight(u, v) * strength;
                        if (wgt <= 0f) { next[y, x] = cur; continue; }
                        switch (mode)
                        {
                            case "flat": result = Mathf.Lerp(cur, height, wgt); break;
                            case "raise": result = cur + amount * wgt; break;
                            case "lower": result = cur - amount * wgt; break;
                            case "smooth": result = Mathf.Lerp(cur, blurred[y, x], wgt); break;
                            case "noise":
                                {
                                    var n = TerrainOps.Fbm(u * size.x / noiseScale, v * size.z / noiseScale, offsets, persistence, lacunarity);
                                    if (centered) n = n * 2f - 1f;
                                    result = cur + amplitude * n * wgt;
                                    break;
                                }
                            case "ramp":
                                {
                                    var t = axis == "z"
                                        ? (area.MaxV - area.MinV > 1e-9f ? (v - area.MinV) / (area.MaxV - area.MinV) : 0f)
                                        : (area.MaxU - area.MinU > 1e-9f ? (u - area.MinU) / (area.MaxU - area.MinU) : 0f);
                                    result = Mathf.Lerp(cur, Mathf.Lerp(heightFrom, heightTo, Mathf.Clamp01(t)), wgt);
                                    break;
                                }
                            case "plateau": result = Mathf.Lerp(cur, Mathf.Max(cur, height), wgt); break;
                            default: result = cur; break;
                        }
                    }
                    result = Mathf.Clamp01(result);
                    next[y, x] = result;
                    var delta = result - cur;
                    if (Math.Abs(delta) > 1e-7f)
                    {
                        changed++;
                        if (delta > maxRaise) maxRaise = delta;
                        if (-delta > maxLower) maxLower = -delta;
                    }
                }
            }

            for (var y = 0; y < h; y++) for (var x = 0; x < w; x++) all[j0 + y, i0 + x] = next[y, x];
            var after = TerrainOps.HeightStats(all, size.y);
            var dryRun = MutationGate.IsDryRun(args);
            if (!dryRun && changed > 0)
            {
                using (new AuthoringUndoScope($"MCP terrain {mode}"))
                {
                    Undo.RegisterCompleteObjectUndo(td, $"MCP terrain {mode}");
                    td.SetHeights(i0, j0, next);
                }
                Save(td);
            }

            var result2 = new Dictionary<string, object>
            {
                { "terrain", Ident(terrain) },
                { "mode", mode },
                { "area", area.Describe(terrain.transform.position, size) },
                { "window", Window(i0, j0, w, h, "heightmap samples") },
                { "changedSamples", changed },
                { "maxRaise", TerrainOps.Round(maxRaise * size.y) },
                { "maxLower", TerrainOps.Round(maxLower * size.y) },
                { "before", before },
                { "after", after },
                { "applied", !dryRun && changed > 0 }
            };
            if (defaultedHeight.HasValue)
            {
                result2["height"] = defaultedHeight.Value;
                result2["heightDefaulted"] = $"height was not given: used the area's current mean height ({defaultedHeight.Value} m above the base). Pass height to level elsewhere.";
            }
            if (dryRun) { result2["dryRun"] = true; result2["note"] = "Nothing was changed. Re-run without dryRun to apply."; }
            return result2;
        }

        // ── heightmap import/export ───────────────────────────────────

        private static string FormatFor(Dictionary<string, object> args, string path)
        {
            var fmt = ToolRegistry.GetString(args, "format");
            if (!string.IsNullOrEmpty(fmt)) return fmt.ToLowerInvariant();
            var ext = Path.GetExtension(path ?? "").ToLowerInvariant();
            return ext == ".png" ? "png" : ext == ".raw" || ext == ".r16" || ext == ".bytes" ? "raw" : null;
        }

        /// <summary>
        /// export_heightmap: the format and the file name must agree. A path without an
        /// extension gets the format's (.png / .raw, default png); a .png/.raw/.r16/.bytes path
        /// infers the format; a format that contradicts the extension is an error.
        /// </summary>
        internal static bool TryExportFormat(string format, string rawPath, out string resolvedFormat, out string path, out string error)
        {
            resolvedFormat = null;
            error = null;
            path = (rawPath ?? "").Trim().Replace('\\', '/');
            var fmt = string.IsNullOrWhiteSpace(format) ? null : format.Trim().ToLowerInvariant();
            if (fmt != null && fmt != "png" && fmt != "raw") { error = $"format must be png or raw (got '{format}')."; return false; }
            var ext = Path.GetExtension(path).ToLowerInvariant();
            string fromExt = ext == ".png" ? "png" : ext == ".raw" || ext == ".r16" || ext == ".bytes" ? "raw" : null;
            if (string.IsNullOrEmpty(ext))
            {
                resolvedFormat = fmt ?? "png";
                path += resolvedFormat == "png" ? ".png" : ".raw";
                return true;
            }
            if (fromExt == null)
            {
                error = $"path must end with .png or .raw/.r16 (got '{ext}'), or omit the extension and pass format.";
                return false;
            }
            if (fmt != null && fmt != fromExt)
            {
                error = $"format '{fmt}' contradicts the file extension '{ext}' — use a {(fmt == "png" ? ".png" : ".raw")} path or drop format.";
                return false;
            }
            resolvedFormat = fromExt;
            return true;
        }

        private static object ImportHeightmap(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            var rawPath = ToolRegistry.GetString(args, "path");
            if (string.IsNullOrEmpty(rawPath)) return ToolError.InvalidArgs("path is required (.png or .raw).");
            string full;
            if (Path.IsPathRooted(rawPath)) full = rawPath;
            else if (!ProjectPathResolver.TryResolveProjectPath(rawPath, false, out full, out var perr))
                return ToolError.InvalidArgs($"path: {perr}");
            if (!File.Exists(full)) return ToolError.NotFound($"File '{rawPath}'");
            var format = FormatFor(args, full);
            if (format == null) return ToolError.InvalidArgs("Cannot infer the format from the extension; pass format: png|raw.");

            float[,] src;
            var bytes = File.ReadAllBytes(full);
            var flip = ToolRegistry.GetBool(args, "flipVertically");
            var sourceBits = 16;
            if (format == "raw")
            {
                var bitDepth = ToolRegistry.GetInt(args, "bitDepth", 16);
                sourceBits = bitDepth;
                if (bitDepth != 8 && bitDepth != 16) return ToolError.InvalidArgs("bitDepth must be 8 or 16.");
                src = TerrainOps.DecodeRaw(bytes, bitDepth, ToolRegistry.GetInt(args, "rawWidth", 0), flip, out var rawErr);
                if (src == null) return ToolError.InvalidArgs(rawErr);
            }
            else
            {
                src = DecodePng(bytes, out var pngErr, out sourceBits);
                if (src == null) return ToolError.InvalidArgs(pngErr);
            }

            var res = td.heightmapResolution;
            var resampled = TerrainOps.Resample(src, res);
            var before = TerrainOps.HeightStats(AllHeights(td), td.size.y);
            var after = TerrainOps.HeightStats(resampled, td.size.y);
            var dryRun = MutationGate.IsDryRun(args);
            if (!dryRun)
            {
                using (new AuthoringUndoScope("MCP terrain import heightmap"))
                {
                    Undo.RegisterCompleteObjectUndo(td, "MCP terrain import heightmap");
                    td.SetHeights(0, 0, resampled);
                }
                Save(td);
            }
            var r = new Dictionary<string, object>
            {
                { "terrain", Ident(terrain) },
                { "path", rawPath },
                { "format", format },
                { "sourceSize", new List<object> { src.GetLength(1), src.GetLength(0) } },
                { "sourceBitDepth", sourceBits },
                { "heightmapResolution", res },
                { "resampled", src.GetLength(0) != res || src.GetLength(1) != res },
                { "before", before },
                { "after", after },
                { "applied", !dryRun }
            };
            if (dryRun) r["dryRun"] = true;
            return r;
        }

        /// <summary>
        /// Decode a PNG into [h,w] heights 0..1 (row 0 = bottom of the image = terrain z 0).
        /// 16-bit PNGs are decoded exactly by TerrainOps (Unity's loader drops them to 8 bits);
        /// 8-bit PNGs go through ImageConversion (red channel).
        /// </summary>
        internal static float[,] DecodePng(byte[] bytes, out string error, out int bitDepth)
        {
            bitDepth = 16;
            var exact = TerrainOps.DecodePng16(bytes, out error);
            if (exact != null || error != null) return exact;
            bitDepth = 8;
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            try
            {
                if (!ImageConversion.LoadImage(tex, bytes, false))
                {
                    error = "Could not decode the PNG.";
                    return null;
                }
                var w = tex.width;
                var h = tex.height;
                var result = new float[h, w];
                var px = tex.GetPixels();
                for (var y = 0; y < h; y++) for (var x = 0; x < w; x++) result[y, x] = px[y * w + x].r;
                return result;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(tex);
            }
        }

        private static object ExportHeightmap(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            var rawPath = ToolRegistry.GetString(args, "path");
            if (string.IsNullOrEmpty(rawPath)) return ToolError.InvalidArgs("path is required (e.g. 'Heightmaps/island.png' or '.raw').");
            if (!TryExportFormat(ToolRegistry.GetString(args, "format"), rawPath, out var format, out var p, out var formatError))
                return ToolError.InvalidArgs(formatError);
            if (!ProjectPathResolver.TryResolveAuthoringPath(p, false, out var full, out var perr))
                return ToolError.Make(ToolErrorCodes.PathOutsideRoot, perr, "Use a path under the authoring root (manage_editor get_authoring_root).");
            var assetPath = ProjectPathResolver.ToAssetPath(full);
            var exists = File.Exists(full);
            if (exists && !ToolRegistry.GetBool(args, "overwrite"))
                return AuthoringAssets.ExistsError(assetPath, "path", "the file is rewritten in place");
            var bitDepth = ToolRegistry.GetInt(args, "bitDepth", 16);
            if (bitDepth != 8 && bitDepth != 16) return ToolError.InvalidArgs("bitDepth must be 8 or 16.");

            var gate = MutationGate.Check(args, "export_heightmap", $"write the {td.heightmapResolution}x{td.heightmapResolution} heightmap to '{assetPath}' as {format}" + (exists ? " (overwriting)" : ""), exists);
            if (gate != null) return gate;

            var heights = AllHeights(td);
            var bytes = format == "png" ? TerrainOps.EncodePng16(heights) : TerrainOps.EncodeRaw(heights, bitDepth, ToolRegistry.GetBool(args, "flipVertically"));
            if (bytes == null || bytes.Length == 0)
                return ToolError.Make(ToolErrorCodes.ToolError, "Encoding the heightmap failed.");
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllBytes(full, bytes);
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
            return new Dictionary<string, object>
            {
                { "terrain", Ident(terrain) },
                { "path", assetPath },
                { "format", format },
                { "bitDepth", format == "png" ? 16 : bitDepth },
                { "resolution", td.heightmapResolution },
                { "bytes", bytes.LongLength },
                { "overwritten", exists },
                { "heights", TerrainOps.HeightStats(heights, td.size.y) }
            };
        }

        // ── sample_height ─────────────────────────────────────────────

        private static object SampleHeight(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            if (!args.TryGetValue("points", out var raw) || !(raw is List<object> pts) || pts.Count == 0)
                return ToolError.InvalidArgs("points is required: [[x,z], …].");
            if (pts.Count > 1000) return ToolError.InvalidArgs("At most 1000 points per call.");
            var normalized = ToolRegistry.GetString(args, "space", "world") == "normalized";
            var pos = terrain.transform.position;
            var size = td.size;
            var layers = td.terrainLayers ?? new TerrainLayer[0];
            var aRes = td.alphamapResolution;
            var results = new List<object>();
            for (var k = 0; k < pts.Count; k++)
            {
                if (!TerrainOps.TryXZ(pts[k], out var px, out var pz))
                    return ToolError.InvalidArgs($"points[{k}] must be [x,z] or {{x,z}}.");
                float u, v;
                if (normalized) { u = (float)px; v = (float)pz; }
                else { u = (float)((px - pos.x) / size.x); v = (float)((pz - pos.z) / size.z); }
                var entry = new Dictionary<string, object>
                {
                    { "x", normalized ? TerrainOps.Round(pos.x + u * size.x) : px },
                    { "z", normalized ? TerrainOps.Round(pos.z + v * size.z) : pz }
                };
                if (u < 0 || u > 1 || v < 0 || v > 1)
                {
                    entry["outside"] = true;
                    results.Add(entry);
                    continue;
                }
                var hgt = td.GetInterpolatedHeight(u, v);
                entry["height"] = TerrainOps.Round(pos.y + hgt);
                entry["heightAboveBase"] = TerrainOps.Round(hgt);
                entry["normalized"] = Math.Round(hgt / size.y, 6);
                entry["steepness"] = TerrainOps.Round(td.GetSteepness(u, v));
                var n = td.GetInterpolatedNormal(u, v);
                entry["normal"] = new List<object> { Math.Round(n.x, 4), Math.Round(n.y, 4), Math.Round(n.z, 4) };
                if (layers.Length > 0 && td.alphamapLayers == layers.Length)
                {
                    var ax = TerrainOps.SplatTexelIndex(u, aRes);
                    var ay = TerrainOps.SplatTexelIndex(v, aRes);
                    var m = td.GetAlphamaps(ax, ay, 1, 1);
                    var weights = new Dictionary<string, object>();
                    var best = -1; var bestW = -1f;
                    for (var l = 0; l < layers.Length; l++)
                    {
                        var lw = m[0, 0, l];
                        weights[layers[l] != null ? layers[l].name : $"#{l}"] = Math.Round(lw, 4);
                        if (lw > bestW) { bestW = lw; best = l; }
                    }
                    entry["layerWeights"] = weights;
                    if (best >= 0) entry["dominantLayer"] = layers[best] != null ? layers[best].name : $"#{best}";
                }
                results.Add(entry);
            }
            return new Dictionary<string, object> { { "terrain", Ident(terrain) }, { "samples", results } };
        }

        // ── layers ────────────────────────────────────────────────────

        private static int ResolveLayer(TerrainData td, object raw, out Dictionary<string, object> error)
        {
            error = null;
            var layers = td.terrainLayers ?? new TerrainLayer[0];
            if (raw == null)
            {
                error = ToolError.InvalidArgs("layer is required (index, name or asset path).");
                return -1;
            }
            if (SerializedEdit.TryLong(raw, out var idx) && !(raw is string))
            {
                if (idx >= 0 && idx < layers.Length) return (int)idx;
                error = ToolError.InvalidArgs($"layer index {idx} is out of range (terrain has {layers.Length} layer(s)).");
                return -1;
            }
            var s = raw.ToString();
            if (int.TryParse(s, out var si) && si >= 0 && si < layers.Length) return si;
            for (var i = 0; i < layers.Length; i++)
            {
                var l = layers[i];
                if (l == null) continue;
                if (string.Equals(l.name, s, StringComparison.OrdinalIgnoreCase)) return i;
                var p = AssetDatabase.GetAssetPath(l);
                if (string.Equals(p, s, StringComparison.OrdinalIgnoreCase) || string.Equals(AssetDatabase.AssetPathToGUID(p), s, StringComparison.OrdinalIgnoreCase)) return i;
                if (l.diffuseTexture != null && string.Equals(l.diffuseTexture.name, s, StringComparison.OrdinalIgnoreCase)) return i;
            }
            var names = layers.Where(l => l != null).Select(l => l.name).ToList();
            var suggestion = StringSuggest.Closest(s, names);
            error = ToolError.Make(ToolErrorCodes.ObjectNotFound, $"Terrain layer '{s}' not found.",
                suggestion != null ? $"Did you mean '{suggestion}'?" : "Use manage_terrain get to list layers (or add_layer first).", false,
                new Dictionary<string, object> { { "layers", names.Cast<object>().ToList() } });
            return -1;
        }

        private static object AddLayer(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            TerrainLayer layer;
            var created = false;
            string layerAssetPath;
            var layerArg = ToolRegistry.GetString(args, "layer");
            var textureArg = ToolRegistry.GetString(args, "texture");
            var dryRun = MutationGate.IsDryRun(args);

            Vector2? tileSize = null;
            if (Has(args, "tileSize"))
            {
                if (SerializedEdit.TryDouble(args["tileSize"], out var ts)) tileSize = new Vector2((float)ts, (float)ts);
                else if (SerializedEdit.TryFloats(args["tileSize"], new[] { "x", "y" }, new[] { 15f, 15f }, out var tf, out var tErr)) tileSize = new Vector2(tf[0], tf[1]);
                else return ToolError.InvalidArgs("tileSize " + tErr);
                if (tileSize.Value.x <= 0 || tileSize.Value.y <= 0) return ToolError.InvalidArgs("tileSize must be positive.");
            }

            if (!string.IsNullOrEmpty(layerArg))
            {
                layer = LoadAsset<TerrainLayer>(layerArg, "layer", out var lerr);
                if (layer == null) return lerr;
                layerAssetPath = AssetDatabase.GetAssetPath(layer);
            }
            else
            {
                var tex = LoadAsset<Texture2D>(textureArg, "texture", out var terr);
                if (tex == null)
                    return Has(args, "texture") ? terr : ToolError.InvalidArgs("Pass texture (diffuse Texture2D to wrap in a new TerrainLayer) or layer (an existing .terrainlayer).");
                Texture2D normal = null;
                if (Has(args, "normalMap"))
                {
                    normal = LoadAsset<Texture2D>(ToolRegistry.GetString(args, "normalMap"), "normalMap", out var nerr);
                    if (normal == null) return nerr;
                }
                var defaultFolder = Path.GetDirectoryName(AssetDatabase.GetAssetPath(td))?.Replace('\\', '/');
                var rawLayerPath = ToolRegistry.GetString(args, "layerPath");
                if (string.IsNullOrEmpty(rawLayerPath))
                    rawLayerPath = (string.IsNullOrEmpty(defaultFolder) ? "Terrain" : defaultFolder) + "/" + SanitizeFileName(terrain.name + "_" + tex.name) + ".terrainlayer";
                if (!AuthoringAssets.TryResolveNewAssetPath(rawLayerPath, ".terrainlayer", "layerPath", out layerAssetPath, out var perr))
                    return perr;
                var exists = AuthoringAssets.Exists(layerAssetPath);
                if (exists && !ToolRegistry.GetBool(args, "overwrite"))
                    return AuthoringAssets.ExistsError(layerAssetPath, "layerPath", "pass layer:'" + layerAssetPath + "' to reuse it instead");
                if (exists && !dryRun && !ToolRegistry.GetBool(args, "confirm"))
                    return MutationGate.Check(args, "add_layer", $"replace the TerrainLayer '{layerAssetPath}'", true);

                layer = new TerrainLayer
                {
                    diffuseTexture = tex,
                    normalMapTexture = normal,
                    tileSize = tileSize ?? new Vector2(15, 15),
                    metallic = Mathf.Clamp01(F(args, "metallic", 0f)),
                    smoothness = Mathf.Clamp01(F(args, "smoothness", 0f))
                };
                layer.name = Path.GetFileNameWithoutExtension(layerAssetPath);
                if (dryRun)
                {
                    UnityEngine.Object.DestroyImmediate(layer);
                    return new Dictionary<string, object>
                    {
                        { "dryRun", true }, { "action", "add_layer" },
                        { "would", $"create TerrainLayer '{layerAssetPath}' from '{AssetDatabase.GetAssetPath(tex)}' and add it as layer {(td.terrainLayers ?? new TerrainLayer[0]).Length}" },
                        { "note", "Nothing was changed. Re-run without dryRun to apply." }
                    };
                }
                if (!AuthoringAssets.EnsureParentFolders(layerAssetPath, out var ferr))
                    return ToolError.Make(ToolErrorCodes.ToolError, ferr);
                if (exists) AssetDatabase.DeleteAsset(layerAssetPath);
                AssetDatabase.CreateAsset(layer, layerAssetPath);
                AssetDatabase.SaveAssetIfDirty(layer);
                created = true;
            }

            var layers = (td.terrainLayers ?? new TerrainLayer[0]).ToList();
            if (layers.Contains(layer))
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"TerrainLayer '{layer.name}' is already layer {layers.IndexOf(layer)} of this terrain.", "Paint it with paint_layer instead.", false);
            if (!created && dryRun)
                return new Dictionary<string, object>
                {
                    { "dryRun", true }, { "action", "add_layer" },
                    { "would", $"add TerrainLayer '{layerAssetPath}' as layer {layers.Count}" },
                    { "note", "Nothing was changed. Re-run without dryRun to apply." }
                };
            var first = layers.Count == 0;
            using (new AuthoringUndoScope($"MCP terrain add layer {layer.name}"))
            {
                // Inside the scope: the tile-size change and the layer add are ONE undo step.
                if (!created && tileSize.HasValue)
                {
                    Undo.RecordObject(layer, "MCP terrain layer tile size");
                    layer.tileSize = tileSize.Value;
                    EditorUtility.SetDirty(layer);
                    AssetDatabase.SaveAssetIfDirty(layer);
                }
                Undo.RegisterCompleteObjectUndo(UndoTargets(td, true), $"MCP terrain add layer {layer.name}");
                layers.Add(layer);
                td.terrainLayers = layers.ToArray();
                if (first)
                {
                    // The first layer covers the whole terrain (as in the inspector).
                    var res = td.alphamapResolution;
                    var full = new float[res, res, 1];
                    for (var y = 0; y < res; y++) for (var x = 0; x < res; x++) full[y, x, 0] = 1f;
                    td.SetAlphamaps(0, 0, full);
                }
            }
            Save(td);
            var coverage = TerrainOps.Coverage(td.GetAlphamaps(0, 0, td.alphamapWidth, td.alphamapHeight));
            return new Dictionary<string, object>
            {
                { "terrain", Ident(terrain) },
                { "added", layer.name },
                { "index", layers.Count - 1 },
                { "layerAsset", layerAssetPath },
                { "createdLayerAsset", created },
                { "layers", td.terrainLayers.Select((l, i) => (object)LayerInfo(l, i, coverage)).ToList() }
            };
        }

        /// <summary>
        /// Shared splat painter: per texel weight = area weight × extra(u,v) × opacity, applied with
        /// TerrainOps.PaintTexel; reports texels changed and coverage before/after.
        /// </summary>
        private static object Paint(Dictionary<string, object> args, Terrain terrain, int layerIndex, TerrainArea area, float opacity, Func<float, float, float> extra, string label, Dictionary<string, object> extraInfo)
        {
            var td = terrain.terrainData;
            var layers = td.terrainLayers;
            var res = td.alphamapResolution;
            var full = td.GetAlphamaps(0, 0, td.alphamapWidth, td.alphamapHeight);
            var coverageBefore = TerrainOps.Coverage(full);
            // Splat texels sit on the terrain grid like heightmap samples: texel k is shown at
            // k / (res - 1) (Unity's terrain shaders put the tile edges on texel centers), so the
            // brush is evaluated there — not at the cell center (k + 0.5) / res, which shifted
            // painted areas by half a texel.
            if (!area.VertexWindow(res, out var x0, out var y0, out var x1, out var y1))
                return ToolError.InvalidArgs("The area does not overlap the terrain.");
            var w = x1 - x0 + 1;
            var h = y1 - y0 + 1;
            var L = full.GetLength(2);
            var changed = 0;
            for (var y = y0; y <= y1; y++)
            {
                var v = TerrainOps.SplatTexelCoord(y, res);
                for (var x = x0; x <= x1; x++)
                {
                    var u = TerrainOps.SplatTexelCoord(x, res);
                    var wgt = area.Weight(u, v);
                    if (wgt <= 0f) continue;
                    if (extra != null) wgt *= extra(u, v);
                    wgt *= opacity;
                    if (wgt <= 0f) continue;
                    var old = full[y, x, layerIndex];
                    TerrainOps.PaintTexel(full, y, x, layerIndex, wgt);
                    if (Math.Abs(full[y, x, layerIndex] - old) > 1e-6f) changed++;
                }
            }
            var coverageAfter = TerrainOps.Coverage(full);
            var dryRun = MutationGate.IsDryRun(args);
            if (!dryRun && changed > 0)
            {
                var window = new float[h, w, L];
                for (var y = 0; y < h; y++) for (var x = 0; x < w; x++) for (var l = 0; l < L; l++) window[y, x, l] = full[y0 + y, x0 + x, l];
                using (new AuthoringUndoScope($"MCP terrain {label}"))
                {
                    Undo.RegisterCompleteObjectUndo(UndoTargets(td, true), $"MCP terrain {label}");
                    td.SetAlphamaps(x0, y0, window);
                }
                Save(td);
            }
            Dictionary<string, object> Cov(float[] c)
            {
                var d = new Dictionary<string, object>();
                for (var l = 0; l < c.Length && l < layers.Length; l++) d[layers[l] != null ? layers[l].name : $"#{l}"] = Math.Round(c[l], 4);
                return d;
            }
            var r = new Dictionary<string, object>
            {
                { "terrain", Ident(terrain) },
                { "layer", layers[layerIndex] != null ? layers[layerIndex].name : $"#{layerIndex}" },
                { "layerIndex", layerIndex },
                { "area", area.Describe(terrain.transform.position, td.size) },
                { "window", Window(x0, y0, w, h, "alphamap texels") },
                { "texelsChanged", changed },
                { "coverageBefore", Cov(coverageBefore) },
                { "coverageAfter", Cov(coverageAfter) },
                { "applied", !dryRun && changed > 0 }
            };
            if (extraInfo != null) foreach (var kv in extraInfo) r[kv.Key] = kv.Value;
            if (dryRun) { r["dryRun"] = true; r["note"] = "Nothing was changed. Re-run without dryRun to apply."; }
            return r;
        }

        private static object PaintLayer(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            var idx = ResolveLayer(td, args.TryGetValue("layer", out var l) ? l : null, out var lerr);
            if (idx < 0) return lerr;
            var area = TerrainOps.ParseArea(args, terrain.transform.position, td.size, Has(args, "circle") ? 0.5f : 0f, out var aerr);
            if (area == null) return ToolError.InvalidArgs(aerr);
            var opacity = Mathf.Clamp01(F(args, "opacity", 1f));
            return Paint(args, terrain, idx, area, opacity, null, "paint layer", null);
        }

        private static object PaintByRule(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            var idx = ResolveLayer(td, args.TryGetValue("layer", out var l) ? l : null, out var lerr);
            if (idx < 0) return lerr;
            if (!TerrainOps.TryRange(args, "slopeRange", out var sMin, out var sMax, out var serr)) return ToolError.InvalidArgs(serr);
            if (!TerrainOps.TryRange(args, "heightRange", out var hMin, out var hMax, out var herr)) return ToolError.InvalidArgs(herr);
            if (!sMin.HasValue && !sMax.HasValue && !hMin.HasValue && !hMax.HasValue)
                return ToolError.InvalidArgs("paint_by_rule needs slopeRange and/or heightRange (e.g. slopeRange:[30,90] for cliffs).");
            var area = TerrainOps.ParseArea(args, terrain.transform.position, td.size, 0f, out var aerr);
            if (area == null) return ToolError.InvalidArgs(aerr);
            var slopeBlend = Mathf.Max(0f, F(args, "slopeBlend", 5f));
            var heightBlend = Mathf.Max(0f, F(args, "heightBlend", 2f));
            var opacity = Mathf.Clamp01(F(args, "opacity", 1f));
            Func<float, float, float> rule = (u, v) =>
            {
                var m = 1f;
                if (sMin.HasValue || sMax.HasValue) m *= TerrainOps.RangeMask(td.GetSteepness(u, v), sMin, sMax, slopeBlend);
                if (m > 0f && (hMin.HasValue || hMax.HasValue)) m *= TerrainOps.RangeMask(td.GetInterpolatedHeight(u, v), hMin, hMax, heightBlend);
                return m;
            };
            var info = new Dictionary<string, object>
            {
                { "slopeRange", new List<object> { sMin, sMax } },
                { "heightRange", new List<object> { hMin, hMax } },
                { "slopeBlend", slopeBlend },
                { "heightBlend", heightBlend }
            };
            return Paint(args, terrain, idx, area, opacity, rule, "paint by rule", info);
        }

        private static object RemoveLayer(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            var idx = ResolveLayer(td, args.TryGetValue("layer", out var l) ? l : null, out var lerr);
            if (idx < 0) return lerr;
            var layers = td.terrainLayers.ToList();
            var removed = layers[idx];
            var removedName = removed != null ? removed.name : $"#{idx}";
            var gate = MutationGate.Check(args, "remove_layer", $"remove terrain layer {idx} '{removedName}' (its paint is redistributed to the remaining layers)", false);
            if (gate != null) return gate;

            var res = td.alphamapResolution;
            var full = td.GetAlphamaps(0, 0, td.alphamapWidth, td.alphamapHeight);
            var L = full.GetLength(2);
            float[,,] next = null;
            if (L > 1)
            {
                next = new float[res, res, L - 1];
                for (var y = 0; y < res; y++)
                for (var x = 0; x < res; x++)
                {
                    float sum = 0;
                    for (int s = 0, d = 0; s < L; s++)
                    {
                        if (s == idx) continue;
                        next[y, x, d] = full[y, x, s];
                        sum += full[y, x, s];
                        d++;
                    }
                    if (sum > 1e-6f) for (var d = 0; d < L - 1; d++) next[y, x, d] /= sum;
                    else next[y, x, 0] = 1f;
                }
            }
            using (new AuthoringUndoScope($"MCP terrain remove layer {removedName}"))
            {
                Undo.RegisterCompleteObjectUndo(UndoTargets(td, true), $"MCP terrain remove layer {removedName}");
                layers.RemoveAt(idx);
                td.terrainLayers = layers.ToArray();
                if (next != null) td.SetAlphamaps(0, 0, next);
            }
            Save(td);
            float[] coverage = layers.Count > 0 ? TerrainOps.Coverage(td.GetAlphamaps(0, 0, td.alphamapWidth, td.alphamapHeight)) : null;
            return new Dictionary<string, object>
            {
                { "terrain", Ident(terrain) },
                { "removed", removedName },
                { "layers", td.terrainLayers.Select((x, i) => (object)LayerInfo(x, i, coverage)).ToList() },
                { "note", "The TerrainLayer asset itself is kept." }
            };
        }

        // ── trees ─────────────────────────────────────────────────────

        private static object AddTreePrototype(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            var prefab = LoadAsset<GameObject>(ToolRegistry.GetString(args, "prefab"), "prefab", out var perr);
            if (prefab == null) return perr;
            if (prefab.GetComponent<LODGroup>() == null && (prefab.GetComponent<MeshRenderer>() == null || prefab.GetComponent<MeshFilter>() == null))
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"Tree prefab '{prefab.name}' needs a MeshFilter+MeshRenderer or a LODGroup on its ROOT object.",
                    "Use a prefab whose root renders the tree mesh (terrain trees ignore child renderers without a LODGroup).", false);
            var protos = td.treePrototypes.ToList();
            var existing = protos.FindIndex(p => p.prefab == prefab);
            if (existing >= 0)
                return new Dictionary<string, object> { { "terrain", Ident(terrain) }, { "index", existing }, { "added", false }, { "prefab", AssetDatabase.GetAssetPath(prefab) }, { "note", "Already a tree prototype of this terrain." } };
            var gate = MutationGate.Check(args, "add_tree_prototype", $"add '{AssetDatabase.GetAssetPath(prefab)}' as tree prototype {protos.Count}", false);
            if (gate != null) return gate;
            using (new AuthoringUndoScope("MCP terrain add tree prototype"))
            {
                Undo.RegisterCompleteObjectUndo(td, "MCP terrain add tree prototype");
                protos.Add(new TreePrototype { prefab = prefab, bendFactor = F(args, "bendFactor", 0f) });
                td.treePrototypes = protos.ToArray();
                td.RefreshPrototypes();
            }
            Save(td);
            return new Dictionary<string, object>
            {
                { "terrain", Ident(terrain) },
                { "index", protos.Count - 1 },
                { "added", true },
                { "prefab", AssetDatabase.GetAssetPath(prefab) },
                { "treePrototypes", td.treePrototypes.Select((p, i) => (object)new Dictionary<string, object> { { "index", i }, { "prefab", p.prefab != null ? AssetDatabase.GetAssetPath(p.prefab) : null } }).ToList() }
            };
        }

        private static int ResolveTreePrototype(TerrainData td, object raw, out Dictionary<string, object> error)
        {
            error = null;
            var protos = td.treePrototypes;
            if (protos.Length == 0)
            {
                error = ToolError.InvalidArgs("The terrain has no tree prototypes; add one with add_tree_prototype {prefab}.");
                return -1;
            }
            if (raw == null) return protos.Length == 1 ? 0 : Fail(out error, ToolError.InvalidArgs($"prototype is required ({protos.Length} tree prototypes exist)."));
            if (!(raw is string) && SerializedEdit.TryLong(raw, out var idx))
            {
                if (idx >= 0 && idx < protos.Length) return (int)idx;
                return Fail(out error, ToolError.InvalidArgs($"prototype index {idx} is out of range ({protos.Length} prototypes)."));
            }
            var s = raw.ToString();
            if (int.TryParse(s, out var si) && si >= 0 && si < protos.Length) return si;
            for (var i = 0; i < protos.Length; i++)
            {
                var p = protos[i].prefab;
                if (p == null) continue;
                var path = AssetDatabase.GetAssetPath(p);
                if (string.Equals(p.name, s, StringComparison.OrdinalIgnoreCase) || string.Equals(path, s, StringComparison.OrdinalIgnoreCase) || string.Equals(AssetDatabase.AssetPathToGUID(path), s, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return Fail(out error, ToolError.NotFound($"Tree prototype '{s}'", null, "Use manage_terrain get to list treePrototypes."));
        }

        private static int Fail(out Dictionary<string, object> error, Dictionary<string, object> e)
        {
            error = e;
            return -1;
        }

        private static object PlaceTrees(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            var proto = ResolveTreePrototype(td, args.TryGetValue("prototype", out var pr) ? pr : null, out var perr);
            if (proto < 0) return perr;
            var size = td.size;
            var area = TerrainOps.ParseArea(args, terrain.transform.position, size, 0f, out var aerr);
            if (area == null) return ToolError.InvalidArgs(aerr);
            if (!TerrainOps.TryRange(args, "slopeRange", out var sMin, out var sMax, out var serr)) return ToolError.InvalidArgs(serr);
            if (!TerrainOps.TryRange(args, "heightRange", out var hMin, out var hMax, out var herr)) return ToolError.InvalidArgs(herr);

            // Area (m²) of the footprint clipped to the terrain, for density.
            var cu0 = Mathf.Clamp01(area.MinU); var cu1 = Mathf.Clamp01(area.MaxU);
            var cv0 = Mathf.Clamp01(area.MinV); var cv1 = Mathf.Clamp01(area.MaxV);
            var areaM2 = (cu1 - cu0) * size.x * (cv1 - cv0) * size.z * (area.IsCircle ? Mathf.PI / 4f : 1f);
            int count;
            if (Has(args, "count")) count = ToolRegistry.GetInt(args, "count", 0);
            else if (Has(args, "density")) count = Mathf.RoundToInt(F(args, "density", 0) * areaM2 / 10000f);
            else return ToolError.InvalidArgs("Pass count (trees) or density (trees per hectare).");
            if (count <= 0) return ToolError.InvalidArgs("count must be positive.");
            if (count > 100000) return ToolError.InvalidArgs("count is capped at 100000 per call.");
            var minScale = F(args, "minScale", 0.8f);
            var maxScale = F(args, "maxScale", 1.2f);
            if (minScale <= 0 || maxScale < minScale) return ToolError.InvalidArgs("Need 0 < minScale <= maxScale.");
            var minDistance = Mathf.Max(0f, F(args, "minDistance", 0f));
            var seed = ToolRegistry.GetInt(args, "seed", 0);
            var rng = new System.Random(seed);

            var existing = td.treeInstances;
            // Spatial hash (meters) for minDistance against existing + new trees.
            var cell = Mathf.Max(minDistance, 1e-3f);
            var grid = new Dictionary<long, List<Vector2>>();
            long Key(int gx, int gz) => ((long)gx << 32) ^ (uint)gz;
            void AddToGrid(Vector2 p)
            {
                var k = Key(Mathf.FloorToInt(p.x / cell), Mathf.FloorToInt(p.y / cell));
                if (!grid.TryGetValue(k, out var list)) grid[k] = list = new List<Vector2>();
                list.Add(p);
            }
            bool TooClose(Vector2 p)
            {
                var gx = Mathf.FloorToInt(p.x / cell); var gz = Mathf.FloorToInt(p.y / cell);
                for (var dx = -1; dx <= 1; dx++)
                for (var dz = -1; dz <= 1; dz++)
                    if (grid.TryGetValue(Key(gx + dx, gz + dz), out var list))
                        foreach (var q in list) if ((q - p).sqrMagnitude < minDistance * minDistance) return true;
                return false;
            }
            if (minDistance > 0f)
                foreach (var t in existing) AddToGrid(new Vector2(t.position.x * size.x, t.position.z * size.z));

            var placed = new List<TreeInstance>();
            int rejOutside = 0, rejSlope = 0, rejHeight = 0, rejSpacing = 0;
            var maxAttempts = count * 30;
            for (var attempt = 0; attempt < maxAttempts && placed.Count < count; attempt++)
            {
                var u = cu0 + (float)rng.NextDouble() * (cu1 - cu0);
                var v = cv0 + (float)rng.NextDouble() * (cv1 - cv0);
                var roll = (float)rng.NextDouble();
                var scaleRoll = (float)rng.NextDouble();
                var rotRoll = (float)rng.NextDouble();
                var wgt = area.Weight(u, v);
                if (wgt <= 0f || roll > wgt) { rejOutside++; continue; }
                if (sMin.HasValue || sMax.HasValue)
                {
                    var st = td.GetSteepness(u, v);
                    if ((sMin.HasValue && st < sMin.Value) || (sMax.HasValue && st > sMax.Value)) { rejSlope++; continue; }
                }
                if (hMin.HasValue || hMax.HasValue)
                {
                    var hg = td.GetInterpolatedHeight(u, v);
                    if ((hMin.HasValue && hg < hMin.Value) || (hMax.HasValue && hg > hMax.Value)) { rejHeight++; continue; }
                }
                var pm = new Vector2(u * size.x, v * size.z);
                if (minDistance > 0f)
                {
                    if (TooClose(pm)) { rejSpacing++; continue; }
                    AddToGrid(pm);
                }
                var sc = Mathf.Lerp(minScale, maxScale, scaleRoll);
                placed.Add(new TreeInstance
                {
                    position = new Vector3(u, td.GetInterpolatedHeight(u, v) / size.y, v),
                    prototypeIndex = proto,
                    widthScale = sc,
                    heightScale = sc,
                    rotation = rotRoll * Mathf.PI * 2f,
                    color = Color.white,
                    lightmapColor = Color.white
                });
            }

            var dryRun = MutationGate.IsDryRun(args);
            if (!dryRun && placed.Count > 0)
            {
                using (new AuthoringUndoScope("MCP terrain place trees"))
                {
                    Undo.RegisterCompleteObjectUndo(td, "MCP terrain place trees");
                    td.SetTreeInstances(existing.Concat(placed).ToArray(), true);
                }
                Save(td);
                terrain.Flush();
            }
            var r = new Dictionary<string, object>
            {
                { "terrain", Ident(terrain) },
                { "prototype", proto },
                { "requested", count },
                { "placed", placed.Count },
                { "seed", seed },
                { "rejected", new Dictionary<string, object> { { "outsideOrFalloff", rejOutside }, { "slope", rejSlope }, { "height", rejHeight }, { "spacing", rejSpacing } } },
                { "treesBefore", existing.Length },
                { "treesAfter", existing.Length + (dryRun ? 0 : placed.Count) },
                { "area", area.Describe(terrain.transform.position, size) },
                { "applied", !dryRun && placed.Count > 0 }
            };
            if (placed.Count < count)
                r["warning"] = $"Only {placed.Count}/{count} trees fit the constraints after {maxAttempts} attempts (see rejected); relax slopeRange/heightRange/minDistance or enlarge the area.";
            if (dryRun) { r["dryRun"] = true; r["note"] = "Nothing was changed. Re-run without dryRun to apply."; }
            return r;
        }

        private static object ClearTrees(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            var proto = -1;
            if (Has(args, "prototype"))
            {
                proto = ResolveTreePrototype(td, args["prototype"], out var perr);
                if (proto < 0) return perr;
            }
            var area = TerrainOps.ParseArea(args, terrain.transform.position, td.size, 0f, out var aerr);
            if (area == null) return ToolError.InvalidArgs(aerr);
            var all = td.treeInstances;
            var keep = new List<TreeInstance>(all.Length);
            var removed = 0;
            foreach (var t in all)
            {
                var inside = area.Distance(t.position.x, t.position.z) <= 1f;
                if (inside && (proto < 0 || t.prototypeIndex == proto)) removed++;
                else keep.Add(t);
            }
            var dryRun = MutationGate.IsDryRun(args);
            if (!dryRun && removed > 0)
            {
                using (new AuthoringUndoScope("MCP terrain clear trees"))
                {
                    Undo.RegisterCompleteObjectUndo(td, "MCP terrain clear trees");
                    td.SetTreeInstances(keep.ToArray(), false);
                }
                Save(td);
                terrain.Flush();
            }
            var r = new Dictionary<string, object>
            {
                { "terrain", Ident(terrain) },
                { "removed", removed },
                { "treesBefore", all.Length },
                { "treesAfter", dryRun ? all.Length : keep.Count },
                { "area", area.Describe(terrain.transform.position, td.size) },
                { "applied", !dryRun && removed > 0 }
            };
            if (dryRun) { r["dryRun"] = true; r["note"] = "Nothing was changed. Re-run without dryRun to apply."; }
            return r;
        }

        // ── details ───────────────────────────────────────────────────

        private static object AddDetail(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            var p = new DetailPrototype
            {
                minWidth = F(args, "minWidth", 1f),
                maxWidth = F(args, "maxWidth", 2f),
                minHeight = F(args, "minHeight", 1f),
                maxHeight = F(args, "maxHeight", 2f)
            };
            if (p.minWidth <= 0 || p.maxWidth < p.minWidth || p.minHeight <= 0 || p.maxHeight < p.minHeight)
                return ToolError.InvalidArgs("Need 0 < minWidth <= maxWidth and 0 < minHeight <= maxHeight.");
            if (Has(args, "healthyColor"))
            {
                if (!SerializedEdit.TryColor(args["healthyColor"], p.healthyColor, out var c, out var cerr)) return ToolError.InvalidArgs("healthyColor: " + cerr);
                p.healthyColor = c;
            }
            if (Has(args, "dryColor"))
            {
                if (!SerializedEdit.TryColor(args["dryColor"], p.dryColor, out var c, out var cerr)) return ToolError.InvalidArgs("dryColor: " + cerr);
                p.dryColor = c;
            }
            string source;
            if (Has(args, "prefab"))
            {
                var prefab = LoadAsset<GameObject>(ToolRegistry.GetString(args, "prefab"), "prefab", out var perr);
                if (prefab == null) return perr;
                p.prototype = prefab;
                p.usePrototypeMesh = true;
                p.renderMode = DetailRenderMode.VertexLit;
#if UNITY_2022_2_OR_NEWER
                p.useInstancing = true;
#endif
                source = AssetDatabase.GetAssetPath(prefab);
            }
            else if (Has(args, "texture"))
            {
                var tex = LoadAsset<Texture2D>(ToolRegistry.GetString(args, "texture"), "texture", out var terr);
                if (tex == null) return terr;
                p.prototypeTexture = tex;
                p.usePrototypeMesh = false;
                var mode = ToolRegistry.GetString(args, "renderMode", "grass_billboard");
                p.renderMode = mode == "grass" ? DetailRenderMode.Grass : DetailRenderMode.GrassBillboard;
                source = AssetDatabase.GetAssetPath(tex);
            }
            else return ToolError.InvalidArgs("Pass prefab (mesh detail) or texture (grass).");

#if UNITY_2022_2_OR_NEWER
            if (!p.Validate(out var validation))
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"Detail prototype is invalid: {validation}", "Use a prefab with a MeshFilter+MeshRenderer, or a readable texture.", false);
#endif
            var gate = MutationGate.Check(args, "add_detail", $"add detail prototype {td.detailPrototypes.Length} from '{source}'", false);
            if (gate != null) return gate;
            var list = td.detailPrototypes.ToList();
            using (new AuthoringUndoScope("MCP terrain add detail"))
            {
                Undo.RegisterCompleteObjectUndo(td, "MCP terrain add detail");
                list.Add(p);
                td.detailPrototypes = list.ToArray();
                td.RefreshPrototypes();
            }
            Save(td);
            return new Dictionary<string, object>
            {
                { "terrain", Ident(terrain) },
                { "index", list.Count - 1 },
                { "source", source },
                { "renderMode", p.renderMode.ToString() },
                { "detailScatterMode", DetailScatterModeName(td) },
                { "detailResolution", td.detailResolution }
            };
        }

        private static object PaintDetails(Dictionary<string, object> args, Terrain terrain)
        {
            var td = terrain.terrainData;
            var protos = td.detailPrototypes;
            if (protos.Length == 0) return ToolError.InvalidArgs("The terrain has no detail prototypes; add one with add_detail.");
            var res = td.detailResolution;
            if (res <= 0) return ToolError.InvalidArgs("The terrain's detailResolution is 0.");
            int idx;
            var rawIdx = args.TryGetValue("detail", out var dr) ? dr : null;
            if (rawIdx == null) idx = protos.Length == 1 ? 0 : -1;
            else if (!(rawIdx is string) && SerializedEdit.TryLong(rawIdx, out var li)) idx = (int)li;
            else
            {
                var s = rawIdx.ToString();
                idx = int.TryParse(s, out var si) ? si : Array.FindIndex(protos, x =>
                    (x.prototype != null && (string.Equals(x.prototype.name, s, StringComparison.OrdinalIgnoreCase) || string.Equals(AssetDatabase.GetAssetPath(x.prototype), s, StringComparison.OrdinalIgnoreCase))) ||
                    (x.prototypeTexture != null && (string.Equals(x.prototypeTexture.name, s, StringComparison.OrdinalIgnoreCase) || string.Equals(AssetDatabase.GetAssetPath(x.prototypeTexture), s, StringComparison.OrdinalIgnoreCase))));
            }
            if (idx < 0 || idx >= protos.Length)
                return ToolError.InvalidArgs($"detail must be a detail prototype index 0..{protos.Length - 1} (or its prefab/texture name).");

            var area = TerrainOps.ParseArea(args, terrain.transform.position, td.size, 0f, out var aerr);
            if (area == null) return ToolError.InvalidArgs(aerr);
            var erase = ToolRegistry.GetBool(args, "erase");
            var density = Mathf.Clamp01(F(args, "density", 1f));
            var opacity = Mathf.Clamp01(F(args, "opacity", 1f));
            var coverageMode = DetailScatterModeName(td) == "CoverageMode";
            var max = coverageMode ? 255 : Mathf.Clamp(ToolRegistry.GetInt(args, "maxPerCell", 8), 1, 255);

            var full = td.GetDetailLayer(0, 0, td.detailWidth, td.detailHeight, idx);
            var nonZeroBefore = 0;
            foreach (var v in full) if (v > 0) nonZeroBefore++;
            if (!area.CellWindow(res, out var x0, out var y0, out var x1, out var y1))
                return ToolError.InvalidArgs("The area does not overlap the terrain.");
            var w = x1 - x0 + 1;
            var h = y1 - y0 + 1;
            var window = new int[h, w];
            var changed = 0;
            for (var y = 0; y < h; y++)
            {
                var v = (y0 + y + 0.5f) / res;
                for (var x = 0; x < w; x++)
                {
                    var u = (x0 + x + 0.5f) / res;
                    var cur = full[y0 + y, x0 + x];
                    var wgt = area.Weight(u, v) * opacity;
                    var nv = cur;
                    if (wgt > 0f)
                        nv = erase ? Mathf.RoundToInt(cur * (1f - wgt)) : Math.Max(cur, Mathf.RoundToInt(max * density * wgt));
                    window[y, x] = nv;
                    if (nv != cur) { changed++; full[y0 + y, x0 + x] = nv; }
                }
            }
            var nonZeroAfter = 0;
            foreach (var v in full) if (v > 0) nonZeroAfter++;
            var dryRun = MutationGate.IsDryRun(args);
            if (!dryRun && changed > 0)
            {
                using (new AuthoringUndoScope("MCP terrain paint details"))
                {
                    Undo.RegisterCompleteObjectUndo(td, "MCP terrain paint details");
                    td.SetDetailLayer(x0, y0, idx, window);
                }
                Save(td);
            }
            var r = new Dictionary<string, object>
            {
                { "terrain", Ident(terrain) },
                { "detail", idx },
                { "erase", erase },
                { "scatterMode", DetailScatterModeName(td) },
                { "valueAtFullDensity", max },
                { "window", Window(x0, y0, w, h, "detail cells") },
                { "cellsChanged", changed },
                { "paintedCellsBefore", nonZeroBefore },
                { "paintedCellsAfter", dryRun ? nonZeroBefore : nonZeroAfter },
                { "area", area.Describe(terrain.transform.position, td.size) },
                { "applied", !dryRun && changed > 0 }
            };
            if (dryRun) { r["dryRun"] = true; r["note"] = "Nothing was changed. Re-run without dryRun to apply."; }
            return r;
        }

#endif
    }
}

#endif
