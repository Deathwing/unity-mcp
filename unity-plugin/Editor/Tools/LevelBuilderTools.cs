#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class LevelBuilderTools
    {
        const string UndoName = "Build editable level";
        [MCPTool("level_builder", Tags = new[] { "scene", "authoring", "level-design" },
            Description = "Build editable islands, spline roads, bridges, interiors, caves and groves. Preview terrain cut/fill, shoulder paint and vegetation clearing for roads.",
            Details = "Preview deterministic pieces and apply their current plan hash in one Undo group. Regenerate a previously built root by ID. Locked world XZ rectangles preserve intersecting owned pieces and suppress new pieces. Unowned root children remain editable and survive regeneration.")]
        [MCPParam("action", EnumValues = new[] { "preview", "apply" }, Description = "Defaults to preview.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Force preview even when action is apply.")]
        [MCPParam("recipe", Required = true, EnumValues = new[] { "island", "road", "bridge", "interior", "cave", "grove" })]
        [MCPParam("name", Description = "New root name. Defaults to the recipe name.")]
        [MCPParam("rootId", Description = "ID of a previously built root to regenerate in place.")]
        [MCPParam("seed", Type = "integer", Description = "Local pseudo-random seed.")]
        [MCPParam("width", Type = "number", Description = "X extent in world units, 2–2048.")]
        [MCPParam("length", Type = "number", Description = "Z extent in world units, 2–2048.")]
        [MCPParam("height", Type = "number", Description = "Relief, clearance, or tree height, 1–256.")]
        [MCPParam("density", Type = "integer", Description = "Grid resolution, segment count or tree count, 3–24.")]
        [MCPParam("x", Type = "number", Description = "World-space anchor X, default 0 or existing root X.")]
        [MCPParam("y", Type = "number", Description = "World-space base height, default 0 or existing root Y.")]
        [MCPParam("z", Type = "number", Description = "World-space anchor Z, default 0 or existing root Z.")]
        [MCPParam("prefabPath", Description = "grove: optional vegetation prefab asset.")]
        [MCPParam("palette", Type = "array", ItemType = "string", Description = "grove: choose deterministically among 1–16 prefab paths.")]
        [MCPParam("spline", Type = "object", Description = "road: {knots:[{position:[x,y,z],bank?,tangent?}],samples,maxGrade,railSpacing,railPrefab,cameraHeight,nativeCamera,includePath}. With rootId, edit:{index,position?,bank?,tangent?}. grading:{terrainId,shoulder?,clearance?,maxCut?,maxFill?,paintLayer?,clearTrees?,clearDetails?} previews bounded terrain changes with Undo.")]
        [MCPParam("lockedAreas", Type = "array", ItemType = "object", Description = "World-space XZ rectangles {minX,maxX,minZ,maxZ}.")]
        [MCPParam("expectedPlanHash", Description = "Apply requires the matching preview hash.")]
        internal static object Run(Map args)
        {
            if (!SceneAuthoringPlan.Stable || PrefabStageUtility.GetCurrentPrefabStage() != null)
                return ToolError.NotSupported("Level building requires stable Edit mode outside Prefab Mode.");
            try
            {
                var action = ToolRegistry.GetString(args, "action", "preview");
                if (action != "preview" && action != "apply") return ToolError.InvalidArgs("Use preview or apply.");
                if (ToolRegistry.GetBool(args, "dryRun")) action = "preview";
                var recipe = ToolRegistry.GetString(args, "recipe");
                if (args.ContainsKey("spline")) return SplineRoadTools.Run(args, action);
                GameObject root = null;
                UnityMcpGeneratedLevel marker = null;
                if (args.ContainsKey("rootId"))
                {
                    root = LabInputs.Id(args["rootId"]);
                    marker = root ? root.GetComponent<UnityMcpGeneratedLevel>() : null;
                    if (!marker || root.transform.parent || root.transform.rotation != Quaternion.identity || root.transform.localScale != Vector3.one)
                        return ToolError.InvalidArgs("rootId must select a generated scene root with identity rotation and unit scale.");
                }
                var scene = root ? root.scene : SceneManager.GetActiveScene();
                if (!scene.IsValid() || !scene.isLoaded || EditorSceneManager.IsPreviewScene(scene)) return ToolError.InvalidArgs("Select a loaded scene.");
                var name = SceneAuthoringPlan.Name(ToolRegistry.GetString(args, "name", root ? root.name : recipe), "name");
                if (root && name != root.name) return ToolError.InvalidArgs("Regeneration uses the existing root name.");
                if (!root && SceneAuthoringPlan.ChildNamed(scene, null, name)) return ToolError.Make("NAME_IN_USE", "Select an unused root name.");
                var origin = root ? root.transform.position : Vector3.zero;
                origin = new Vector3(Number(args, "x", origin.x), Number(args, "y", origin.y), Number(args, "z", origin.z));
                var zones = ReadLocks(args);
                var pieces = Generate(args, recipe, origin);
                var keep = new Dictionary<string, GameObject>();
                var remove = new List<GameObject>();
                var existing = new List<Map>();
                if (marker)
                {
                    if (marker.keys.Count != marker.pieces.Count) return ToolError.InvalidArgs("The root's generated ownership record is inconsistent.");
                    for (int i = 0; i < marker.keys.Count; i++)
                    {
                        var obj = marker.pieces[i];
                        if (!obj || obj.transform.parent != root.transform) continue;
                        var bounds = WorldBounds(obj);
                        bool locked = zones.Any(zone => Overlaps(zone, bounds)) || HasManualDescendants(obj);
                        if (locked) keep.Add(marker.keys[i], obj);
                        else remove.Add(obj);
                        existing.Add(new Map { ["key"] = marker.keys[i], ["id"] = ToolRegistry.GetObjectId(obj), ["locked"] = locked,
                            ["min"] = Vec(bounds.min), ["max"] = Vec(bounds.max), ["name"] = obj.name });
                    }
                }
                var added = pieces.Where(p => !keep.ContainsKey(p.Key) && !zones.Any(zone => Overlaps(zone, p.Bounds))).ToList();
                var report = new Map { ["sceneHandle"] = scene.handle, ["scene"] = scene.path, ["recipe"] = recipe, ["name"] = name,
                    ["rootId"] = root ? ToolRegistry.GetObjectId(root) : null, ["anchor"] = Vec(origin), ["existing"] = existing,
                    ["pieces"] = added.Select(p => p.Description()).ToList(), ["createCount"] = added.Count,
                    ["removeCount"] = remove.Count, ["preserveCount"] = keep.Count, ["skippedCount"] = pieces.Count - added.Count };
                var hash = SceneAuthoringPlan.Hash(report);
                report["planHash"] = hash;
                report["applied"] = false;
                if (action == "preview") return report;
                if (ToolRegistry.GetString(args, "expectedPlanHash") != hash)
                    return ToolError.Make("STALE_PLAN", "Preview this layout and supply its current planHash.", extra: report);
                SceneAuthoringPlan.WithUndo(UndoName, () =>
                {
                    if (!root)
                    {
                        root = SceneAuthoringPlan.Create(name, scene, null, UndoName);
                        root.transform.position = origin;
                        marker = Undo.AddComponent<UnityMcpGeneratedLevel>(root);
                    }
                    Undo.RecordObject(marker, UndoName);
                    foreach (var obj in remove) Undo.DestroyObjectImmediate(obj);
                    marker.keys.Clear();
                    marker.pieces.Clear();
                    foreach (var pair in keep) { marker.keys.Add(pair.Key); marker.pieces.Add(pair.Value); }
                    foreach (var p in added)
                    {
                        var go = p.Asset ? (GameObject)PrefabUtility.InstantiatePrefab(p.Asset, scene) : GameObject.CreatePrimitive(p.Shape);
                        Undo.RegisterCreatedObjectUndo(go, UndoName);
                        if (go.scene != scene) SceneManager.MoveGameObjectToScene(go, scene);
                        Undo.SetTransformParent(go.transform, root.transform, UndoName);
                        go.name = p.Key;
                        go.transform.SetPositionAndRotation(p.Position, Quaternion.Euler(0, p.Yaw, 0));
                        go.transform.localScale = p.Scale;
                        if (p.Asset) { PrefabUtility.RecordPrefabInstancePropertyModifications(go); PrefabUtility.RecordPrefabInstancePropertyModifications(go.transform); }
                        marker.keys.Add(p.Key);
                        marker.pieces.Add(go);
                    }
                    EditorUtility.SetDirty(marker);
                    EditorSceneManager.MarkSceneDirty(scene);
                    report["rootId"] = ToolRegistry.GetObjectId(root);
                });
                report["applied"] = true;
                return report;
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            catch (Exception e) { return ToolError.Make(ToolErrorCodes.ToolException, e.Message); }
        }

        static float[] Vec(Vector3 v) => new[] { v.x, v.y, v.z };
        static float Number(Map a, string key, float fallback, float min = -1e6f, float max = 1e6f) =>
            (float)SceneAuthoringPlan.Number(a, key, fallback, min, max);
        static List<Rect> ReadLocks(Map args)
        {
            var zones = new List<Rect>();
            if (!args.ContainsKey("lockedAreas")) return zones;
            foreach (var raw in SceneAuthoringPlan.List(args, "lockedAreas", 0, 64))
            {
                var area = SceneAuthoringPlan.Fields(raw, "lockedAreas", "minX", "minZ", "maxX", "maxZ");
                if (area.Count != 4) throw new ArgumentException("Supply all four lock coordinates.");
                var zone = Rect.MinMaxRect(Number(area, "minX", 0), Number(area, "minZ", 0), Number(area, "maxX", 0), Number(area, "maxZ", 0));
                if (zone.width <= 0 || zone.height <= 0) throw new ArgumentException("Lock rectangles need positive width and length.");
                zones.Add(zone);
            }
            return zones;
        }
        static bool Overlaps(Rect zone, Bounds b) => zone.xMin <= b.max.x && zone.xMax >= b.min.x && zone.yMin <= b.max.z && zone.yMax >= b.min.z;
        static Bounds WorldBounds(GameObject go)
        {
            var bounds = new Bounds(go.transform.position, Vector3.zero);
            foreach (var r in go.GetComponentsInChildren<Renderer>(true)) bounds.Encapsulate(r.bounds);
            return bounds;
        }
        static bool HasManualDescendants(GameObject go)
        {
            if (go.transform.childCount == 0) return false;
            if (!PrefabUtility.IsPartOfPrefabInstance(go)) return true;
            return go.GetComponentsInChildren<Transform>(true).Any(t => t != go.transform &&
                (PrefabUtility.IsAddedGameObjectOverride(t.gameObject) || PrefabUtility.GetCorrespondingObjectFromSource(t.gameObject) == null));
        }

        sealed class Piece
        {
            internal string Key, Path, DependencyHash;
            internal Vector3 Position, Scale;
            internal float Yaw;
            internal PrimitiveType Shape;
            internal GameObject Asset;
            internal Bounds Bounds;
            internal Map Description() => new Map { ["key"] = Key, ["shape"] = Asset ? "prefab" : Shape.ToString(), ["assetPath"] = Path,
                ["assetHash"] = DependencyHash, ["position"] = Vec(Position), ["scale"] = Vec(Scale), ["yaw"] = Yaw,
                ["min"] = Vec(Bounds.min), ["max"] = Vec(Bounds.max) };
        }

        static List<Piece> Generate(Map args, string recipe, Vector3 origin)
        {
            float w = Number(args, "width", 20, 2, 2048), l = Number(args, "length", 32, 2, 2048), h = Number(args, "height", 4, 1, 256);
            int n = SceneAuthoringPlan.Integer(args, "density", 8, 3, 24);
            var rng = new System.Random(SceneAuthoringPlan.Integer(args, "seed", 1, -1000000000, 1000000000));
            float Next() => (float)rng.NextDouble();
            var parts = new List<Piece>();
            void Add(string key, float x, float y, float z, float sx, float sy, float sz, PrimitiveType shape = PrimitiveType.Cube)
            {
                var position = origin + new Vector3(x, y, z);
                var size = new Vector3(sx, sy, sz);
                parts.Add(new Piece { Key = key, Position = position, Scale = size, Shape = shape, Bounds = new Bounds(position, size) });
            }
            if (recipe != "grove" && (args.ContainsKey("palette") || args.ContainsKey("prefabPath")))
                throw new ArgumentException("Vegetation prefabs apply to the grove recipe.");
            switch (recipe)
            {
                case "island":
                    for (int ix = 0; ix < n; ix++)
                        for (int iz = 0; iz < n; iz++)
                        {
                            float u = (ix + .5f) * 2 / n - 1, v = (iz + .5f) * 2 / n - 1;
                            float radial = 1 - u * u - v * v;
                            if (radial <= 0) continue;
                            float elevation = h * (.12f + .88f * radial * (.75f + .25f * Next()));
                            Add($"Land-{ix}-{iz}", u*w/2, elevation/2, v*l/2, w/n, elevation, l/n);
                        }
                    break;
                case "road":
                case "bridge":
                    float deck = recipe == "bridge" ? h : 0;
                    for (int i = 0; i < n; i++)
                    {
                        float z = (i + .5f) * l/n - l/2;
                        Add("Deck-" + i, 0, deck+.1f, z, w, .2f, l/n);
                        for (int side = -1; side <= 1; side += 2)
                        {
                            float x = side * w * .47f;
                            Add($"Edge-{side}-{i}", x, deck + (deck > 0 ? 1f : .22f), z, w*.06f, .16f, l/n);
                            if (deck > 0) Add($"Pier-{side}-{i}", x, (deck+1)/2, z, w*.06f, deck+1, Mathf.Min(l/n,.35f));
                        }
                    }
                    break;
                case "interior":
                    Add("Floor", 0, .1f, 0, w,.2f,l);
                    Add("Back wall", 0, h/2, l*.48f, w,h,l*.04f);
                    for (int side = -1; side <= 1; side += 2)
                    {
                        Add("Side wall " + side, side*w*.48f,h/2,0,w*.04f,h,l);
                        Add("Entrance wall " + side, side*w*.34f,h/2,-l*.48f,w*.32f,h,l*.04f);
                    }
                    for (int i = 1; i < n; i++)
                        Add("Partition-" + i, (i%2 == 0 ? 1 : -1)*w*.17f,h/2,-l/2+i*l/n,w*.66f,h,Mathf.Min(.25f,l/n*.25f));
                    break;
                case "cave":
                    for (int i = 0; i < n; i++)
                    {
                        float z = (i+.5f)*l/n-l/2, roof = h*(.75f+.25f*Next());
                        for (int side = -1; side <= 1; side += 2)
                            Add($"Rock-{side}-{i}", side*w*.39f,roof*.45f,z,w*.22f,roof,l/n*1.35f,PrimitiveType.Sphere);
                        Add("Ceiling-" + i,0,roof*.88f,z,w*.9f,roof*.25f,l/n*1.35f,PrimitiveType.Sphere);
                    }
                    Add("Cave floor",0,.05f,0,w,.1f,l);
                    break;
                case "grove":
                    var paths = new List<string>();
                    if (args.ContainsKey("palette")) paths.AddRange(SceneAuthoringPlan.List(args,"palette",1,16).Select(p => p as string));
                    if (args.ContainsKey("prefabPath")) paths.Add(ToolRegistry.GetString(args,"prefabPath"));
                    var assets = paths.Select(path => string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path)).ToArray();
                    if (assets.Any(asset => !asset || !PrefabUtility.IsPartOfPrefabAsset(asset)))
                        throw new ArgumentException("Every grove palette entry must resolve to a prefab or model asset.");
                    for (int i = 0; i < n; i++)
                    {
                        float x = (Next()-.5f)*w*.85f, z = (Next()-.5f)*l*.85f, tree = h*(.65f+.35f*Next());
                        float diameter = Mathf.Min(tree*.55f, Mathf.Min(w,l)*.15f);
                        if (assets.Length == 0)
                        {
                            Add("Trunk-"+i,x,tree*.31f,z,diameter*.22f,tree*.62f,diameter*.22f);
                            Add("Canopy-"+i,x,tree*.69f,z,diameter,tree*.62f,diameter,PrimitiveType.Sphere);
                            continue;
                        }
                        int choice = rng.Next(assets.Length);
                        var asset = assets[choice];
                        var local = new Bounds(Vector3.zero, Vector3.zero);
                        foreach (var r in asset.GetComponentsInChildren<Renderer>(true))
                        {
                            var matrix = asset.transform.worldToLocalMatrix * r.transform.localToWorldMatrix;
                            Encapsulate(ref local, r.localBounds, matrix);
                        }
                        if (local.size.y < .0001f) throw new ArgumentException("Vegetation prefabs require non-empty renderer bounds.");
                        float yaw = Next()*360, scale = tree / local.size.y;
                        var pos = origin + new Vector3(x, -local.min.y*scale, z);
                        var matrixWorld = Matrix4x4.TRS(pos, Quaternion.Euler(0,yaw,0), Vector3.one*scale);
                        var bounds = new Bounds(matrixWorld.MultiplyPoint3x4(local.center), Vector3.zero);
                        Encapsulate(ref bounds, local, matrixWorld);
                        parts.Add(new Piece { Key = "Plant-"+i, Position = pos, Scale = Vector3.one*scale, Yaw = yaw, Asset = asset,
                            Path = paths[choice], DependencyHash = AssetDatabase.GetAssetDependencyHash(paths[choice]).ToString(), Bounds = bounds });
                    }
                    break;
                default: throw new ArgumentException("Unknown level recipe.");
            }
            return parts;
        }

        static void Encapsulate(ref Bounds result, Bounds local, Matrix4x4 matrix)
        {
            for (int i = 0; i < 8; i++)
                result.Encapsulate(matrix.MultiplyPoint3x4(new Vector3((i&1)==0 ? local.min.x : local.max.x,
                    (i&2)==0 ? local.min.y : local.max.y, (i&4)==0 ? local.min.z : local.max.z)));
        }
    }
}
#endif
