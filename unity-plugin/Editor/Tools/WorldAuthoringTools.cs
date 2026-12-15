#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    // Shared by the scene authoring workflows. Hash only serializable plan evidence.
    internal static class SceneAuthoringPlan
    {
        internal static string Hash(Map plan)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(MiniJSON.Serialize(plan)))).Replace("-", "").ToLowerInvariant();
        }
        internal static double Number(Map args, string key, double fallback, double min, double max)
        {
            if (!args.TryGetValue(key, out var raw)) return fallback;
            if (raw is string || !SerializedEdit.TryDouble(raw, out var n) || !(n >= min && n <= max))
                throw new ArgumentException($"{key} must be a number in [{min}, {max}].");
            return n;
        }
        internal static int Integer(Map args, string key, int fallback, int min, int max)
        {
            var n = Number(args, key, fallback, min, max);
            if (n != Math.Truncate(n)) throw new ArgumentException(key + " must be an integer.");
            return (int)n;
        }
        internal static string Name(object raw, string key)
        {
            if (!(raw is string s) || string.IsNullOrWhiteSpace(s) || s.Length > 80 || s.Contains("/") || s.Contains("\\") || s.Any(char.IsControl))
                throw new ArgumentException(key + " requires a nonempty object name of at most 80 characters without slashes.");
            return s;
        }
        internal static List<object> List(Map m, string key, int min, int max)
        {
            if (!m.TryGetValue(key, out var raw) || !(raw is List<object> list) || list.Count < min || list.Count > max)
                throw new ArgumentException($"{key} requires {min}–{max} entries.");
            return list;
        }
        internal static Map Fields(object raw, string name, params string[] allowed)
        {
            if (!(raw is Map obj) || obj.Keys.Except(allowed).Any()) throw new ArgumentException(name + " accepts " + string.Join(", ", allowed) + ".");
            return obj;
        }
        internal static GameObject SceneObject(object raw)
        {
            var obj = ObjectRefResolver.Resolve(ObjectRefResolver.ParseHandle(raw), out var why);
            var go = obj as GameObject ?? (obj as Component)?.gameObject;
            if (go == null || !go.scene.IsValid() || !go.scene.isLoaded || EditorSceneManager.IsPreviewScene(go.scene) || PrefabStageUtility.GetPrefabStage(go) != null)
                throw new ArgumentException("Expected a loaded scene GameObject outside Prefab Mode. " + why);
            return go;
        }
        internal static bool ChildNamed(Scene scene, Transform parent, string name) =>
            parent == null ? scene.GetRootGameObjects().Any(go => go.name == name) : parent.Cast<Transform>().Any(t => t.name == name);
        internal static GameObject Create(string name, Scene scene, Transform parent, string undoName)
        {
            var go = new GameObject(name);
            Undo.RegisterCreatedObjectUndo(go, undoName);
            if (go.scene != scene) SceneManager.MoveGameObjectToScene(go, scene);
            if (parent != null) Undo.SetTransformParent(go.transform, parent, undoName);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            return go;
        }
        internal static void WithUndo(string name, Action apply)
        {
            using (var scope = new AuthoringUndoScope(name))
            {
                try { apply(); }
                catch { scope.Revert(); throw; }
            }
        }
        internal static bool Stable => !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling;
    }

    internal static class WorldAuthoringTools
    {
        const string UndoName = "Generate procedural environment";
        const string Vec = PhysicsTools.Vec3Schema;
        [MCPTool("world_authoring", Description = "Generate a seeded environment from biome rules, sampled ground and weighted prefab palettes.",
            Details = "Preview a layout inside a world-space box. Rules filter raycast hits by height, slope and coherent noise. Jittered-grid or random sampling, density, footprint spacing and an obstacle mask control distribution. Apply the reviewed planHash to create an Undo-tracked scene group with prefab instances organized by biome.",
            Tags = new[] { "level-design", "prefabs", "physics" })]
        [MCPParam("action", EnumValues = new[] { "preview", "apply" }, Description = "Default preview.")]
        [MCPParam("name", Required = true, Description = "Unique name for the generated scene group.")]
        [MCPParam("parent", JsonSchema = ReflectionTools.TargetSchema, Description = "Optional scene parent. Its world scale must be one.")]
        [MCPParam("center", Required = true, JsonSchema = Vec, Description = "World-space center of the ground search volume.")]
        [MCPParam("size", Required = true, JsonSchema = Vec, Description = "Positive world-space dimensions of the search volume.")]
        [MCPParam("biomes", Required = true, Type = "array", ItemType = "object", Description = "1–16 {name,assets,height?,slope?,noise?,weight?,density?,spacing?,alignToNormal?}. Ranges are [min,max]. assets entries are {path,weight?,scale?,yaw?}.")]
        [MCPParam("seed", Type = "integer", Description = "Deterministic seed. Default 1.")]
        [MCPParam("samples", Type = "integer", Description = "Number of ground candidates. 1–2048, default 128.")]
        [MCPParam("limit", Type = "integer", Description = "Stop after placing this many prefabs (1–256, default 64).")]
        [MCPParam("distribution", EnumValues = new[] { "jittered", "random" }, Description = "Default jittered. Both use a local seeded PRNG.")]
        [MCPParam("noiseScale", Type = "number", Description = "World units per biome noise unit (default 25).")]
        [MCPParam("groundMask", Type = "integer", Description = "Signed solid collider layer mask for ground (default -1).")]
        [MCPParam("obstacleMask", Type = "integer", Description = "Check scaled spacing-radius footprints against these obstacle layers (default 0, disabled).")]
        [MCPParam("dryRun", Type = "boolean", Description = "Force preview, including on an apply request.")]
        [MCPParam("expectedPlanHash", Description = "Required on apply. Repeat the preview parameters.")]
        internal static object Run(Map args)
        {
            if (!SceneAuthoringPlan.Stable) return ToolError.NotSupported("World authoring requires stable Edit mode.");
            try
            {
                var action = ToolRegistry.GetString(args, "action", "preview");
                if (action != "preview" && action != "apply") return ToolError.InvalidArgs("Use preview or apply.");
                if (ToolRegistry.GetBool(args, "dryRun")) action = "preview";
                var parent = args.TryGetValue("parent", out var handle) ? SceneAuthoringPlan.SceneObject(handle).transform : null;
                var scene = parent == null ? SceneManager.GetActiveScene() : parent.gameObject.scene;
                if (!scene.IsValid() || !scene.isLoaded || EditorSceneManager.IsPreviewScene(scene)) return ToolError.InvalidArgs("Use a loaded scene.");
                if (parent != null && (parent.lossyScale - Vector3.one).sqrMagnitude > .000001f)
                    return ToolError.InvalidArgs("The parent needs unit world scale to preserve sampled spacing and prefab proportions.");
                var name = SceneAuthoringPlan.Name(ToolRegistry.GetString(args, "name"), "name");
                if (SceneAuthoringPlan.ChildNamed(scene, parent, name)) return ToolError.Make("NAME_IN_USE", "An object already uses the generated group name under this parent.");
                var run = new Generator(args, scene.GetPhysicsScene());
                Physics.SyncTransforms();
                var report = run.Sample();
                report["name"] = name;
                report["scene"] = scene.name;
                report["sceneHandle"] = scene.handle;
                report["parentId"] = parent == null ? null : ToolRegistry.GetObjectId(parent);
                var hash = SceneAuthoringPlan.Hash(report);
                report["planHash"] = hash;
                report["applied"] = false;
                if (action == "preview") return report;
                if (!Equals(hash, ToolRegistry.GetString(args, "expectedPlanHash")))
                    return ToolError.Make("STALE_PLAN", "Preview this scene and use its current planHash.", extra: report);
                if (run.Placements.Count == 0) return ToolError.Make("EMPTY_LAYOUT", "No candidate met the supplied biome rules.", extra: report);
                SceneAuthoringPlan.WithUndo(UndoName, () =>
                {
                    var root = SceneAuthoringPlan.Create(name, scene, parent, UndoName);
                    root.transform.position = run.Center;
                    var groups = new Dictionary<Biome, Transform>();
                    foreach (var placement in run.Placements)
                    {
                        if (!groups.TryGetValue(placement.Biome, out var group))
                            groups[placement.Biome] = group = SceneAuthoringPlan.Create(placement.Biome.Name, scene, root.transform, UndoName).transform;
                        var go = (GameObject)PrefabUtility.InstantiatePrefab(placement.Asset.Prefab, scene);
                        Undo.RegisterCreatedObjectUndo(go, UndoName);
                        Undo.SetTransformParent(go.transform, group, UndoName);
                        go.transform.SetPositionAndRotation(placement.Position, placement.Rotation);
                        go.transform.localScale = placement.Asset.Prefab.transform.localScale * placement.Scale;
                        PrefabUtility.RecordPrefabInstancePropertyModifications(go.transform);
                    }
                    EditorSceneManager.MarkSceneDirty(scene);
                    report["groupId"] = ToolRegistry.GetObjectId(root);
                });
                report["applied"] = true;
                return report;
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            catch (Exception e) { return ToolError.Make(ToolErrorCodes.ToolException, e.Message); }
        }

        sealed class Palette
        {
            internal GameObject Prefab;
            internal string Path;
            internal float Weight;
            internal Vector2 Scale, Yaw;
        }
        sealed class Biome
        {
            internal string Name;
            internal Vector2 Height, Slope, Noise;
            internal float Weight, Density, Spacing;
            internal bool Align;
            internal readonly List<Palette> Assets = new List<Palette>();
        }
        sealed class Placement
        {
            internal Biome Biome;
            internal Palette Asset;
            internal Vector3 Position;
            internal Quaternion Rotation;
            internal float Scale, Radius;
        }
        static Vector3 Point(Map m, string key)
        {
            if (!m.TryGetValue(key, out var raw) || !(raw is List<object> l && l.Count == 3 ||
                raw is Map f && f.Count == 3 && f.ContainsKey("x") && f.ContainsKey("y") && f.ContainsKey("z")) ||
                !SerializedEdit.TryVector3(raw, Vector3.zero, out var p, out _) ||
                !(Mathf.Abs(p.x) <= 100000 && Mathf.Abs(p.y) <= 100000 && Mathf.Abs(p.z) <= 100000))
                throw new ArgumentException(key + " requires three coordinates within ±100000.");
            return p;
        }
        static Vector2 Range(Map args, string key, float a, float b, float min, float max)
        {
            if (!args.TryGetValue(key, out var raw)) return new Vector2(a, b);
            if (!(raw is List<object> list) || list.Count != 2 || list.Any(x => x is string) ||
                !SerializedEdit.TryDouble(list[0], out var low) || !SerializedEdit.TryDouble(list[1], out var high) ||
                !(low >= min && high <= max && low <= high)) throw new ArgumentException($"{key} must be an ordered [min,max] within [{min},{max}].");
            return new Vector2((float)low, (float)high);
        }
        static bool Within(float n, Vector2 range) => range.x <= n && n <= range.y;
        static float[] V(Vector3 p) => new[] { p.x, p.y, p.z };

        sealed class Generator
        {
            readonly PhysicsScene world;
            internal readonly List<Placement> Placements = new List<Placement>();
            internal readonly Vector3 Center;
            readonly Vector3 size;
            readonly int seed, samples, limit, groundMask, obstacleMask;
            readonly float noiseScale;
            readonly string distribution;
            readonly List<Biome> biomes = new List<Biome>();
            readonly Map paletteHashes = new Map(), rejected = new Map();
            readonly System.Random random;
            readonly Collider[] blockers = new Collider[16];
            internal Generator(Map args, PhysicsScene physics)
            {
                world = physics;
                Center = Point(args, "center"); size = Point(args, "size");
                if (size.x <= .001f || size.y <= .001f || size.z <= .001f) throw new ArgumentException("All size axes must exceed .001.");
                seed = SceneAuthoringPlan.Integer(args, "seed", 1, int.MinValue, int.MaxValue);
                samples = SceneAuthoringPlan.Integer(args, "samples", 128, 1, 2048);
                limit = SceneAuthoringPlan.Integer(args, "limit", 64, 1, 256);
                groundMask = SceneAuthoringPlan.Integer(args, "groundMask", -1, int.MinValue, int.MaxValue);
                obstacleMask = SceneAuthoringPlan.Integer(args, "obstacleMask", 0, int.MinValue, int.MaxValue);
                noiseScale = (float)SceneAuthoringPlan.Number(args, "noiseScale", 25, .01, 100000);
                distribution = ToolRegistry.GetString(args, "distribution", "jittered");
                if (distribution != "jittered" && distribution != "random") throw new ArgumentException("distribution must be jittered or random.");
                random = new System.Random(seed);
                foreach (var raw in SceneAuthoringPlan.List(args, "biomes", 1, 16))
                {
                    var m = SceneAuthoringPlan.Fields(raw, "biome", "name", "assets", "height", "slope", "noise", "weight", "density", "spacing", "alignToNormal");
                    var b = new Biome { Name = SceneAuthoringPlan.Name(ToolRegistry.GetString(m, "name"), "biome name"),
                        Height = Range(m, "height", -150000, 150000, -150000, 150000), Slope = Range(m, "slope", 0, 90, 0, 90),
                        Noise = Range(m, "noise", 0, 1, 0, 1), Weight = (float)SceneAuthoringPlan.Number(m, "weight", 1, .001, 10000),
                        Density = (float)SceneAuthoringPlan.Number(m, "density", 1, 0, 1), Spacing = (float)SceneAuthoringPlan.Number(m, "spacing", 1, 0, 1000),
                        Align = ToolRegistry.GetBool(m, "alignToNormal") };
                    if (biomes.Any(o => o.Name == b.Name)) throw new ArgumentException("Biome names must be distinct.");
                    foreach (var item in SceneAuthoringPlan.List(m, "assets", 1, 16))
                    {
                        var a = SceneAuthoringPlan.Fields(item, "palette entry", "path", "weight", "scale", "yaw");
                        string path = ToolRegistry.GetString(a, "path");
                        if (!(path.StartsWith("Assets/") || path.StartsWith("Packages/"))) throw new ArgumentException("Expected an Assets/ or Packages/ prefab path.");
                        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                        if (prefab == null || !PrefabUtility.IsPartOfPrefabAsset(prefab)) throw new ArgumentException("Missing prefab/model: " + path);
                        var entry = new Palette { Path = path, Prefab = prefab, Weight = (float)SceneAuthoringPlan.Number(a, "weight", 1, .001, 10000),
                            Scale = Range(a, "scale", 1, 1, .001f, 1000), Yaw = Range(a, "yaw", 0, 360, -360, 360) };
                        b.Assets.Add(entry);
                        if (!paletteHashes.ContainsKey(path)) paletteHashes[path] = AssetDatabase.GetAssetDependencyHash(path).ToString();
                    }
                    biomes.Add(b);
                }
            }
            T Weighted<T>(List<T> items, Func<T, float> weight)
            {
                var value = random.NextDouble() * items.Sum(x => (double)weight(x));
                foreach (var item in items) { value -= weight(item); if (value <= 0) return item; }
                return items[items.Count - 1];
            }
            float Unit() => (float)random.NextDouble();
            void Skip(string key) => rejected[key] = rejected.TryGetValue(key, out var n) ? (int)n + 1 : 1;
            internal Map Sample()
            {
                int columns = Mathf.Clamp(Mathf.CeilToInt(Mathf.Sqrt(samples * size.x / size.z)), 1, samples);
                int rows = Mathf.CeilToInt((float)samples / columns);
                // Shuffle cells before applying the placement limit so a small limit covers the full volume.
                var cells = Enumerable.Range(0, columns * rows).ToArray();
                for (int i = cells.Length - 1; i > 0; --i) { var j = random.Next(i + 1); (cells[i], cells[j]) = (cells[j], cells[i]); }
                var offset = new Vector2(Unit() * 256, Unit() * 256);
                var evidence = new List<Map>();
                int count = 0;
                for (; count < samples && Placements.Count < limit; ++count)
                {
                    var cell = cells[count];
                    float u = distribution == "random" ? Unit() : (cell % columns + Unit()) / columns;
                    float v = distribution == "random" ? Unit() : (cell / columns + Unit()) / rows;
                    var origin = Center + new Vector3((u - .5f) * size.x, size.y / 2, (v - .5f) * size.z);
                    if (!world.Raycast(origin, Vector3.down, out var hit, size.y, groundMask, QueryTriggerInteraction.Ignore))
                    { Skip("noGround"); continue; }
                    var slope = Vector3.Angle(hit.normal, Vector3.up);
                    var noise = Mathf.Clamp01(Mathf.PerlinNoise(offset.x + hit.point.x / noiseScale, offset.y + hit.point.z / noiseScale));
                    var eligible = biomes.Where(b => Within(hit.point.y, b.Height) && Within(slope, b.Slope) && Within(noise, b.Noise)).ToList();
                    if (eligible.Count == 0) { Skip("outsideBiomes"); continue; }
                    var biome = Weighted(eligible, b => b.Weight);
                    if (random.NextDouble() >= biome.Density) { Skip("density"); continue; }
                    var asset = Weighted(biome.Assets, a => a.Weight);
                    float scale = Mathf.Lerp(asset.Scale.x, asset.Scale.y, Unit());
                    float radius = scale * biome.Spacing / 2;
                    var xz = new Vector2(hit.point.x, hit.point.z);
                    if (Placements.Any(p => (new Vector2(p.Position.x, p.Position.z) - xz).sqrMagnitude < (p.Radius + radius) * (p.Radius + radius)))
                    { Skip("spacing"); continue; }
                    if (obstacleMask != 0)
                    {
                        float r = Mathf.Max(.005f, radius);
                        var hits = world.OverlapSphere(hit.point + hit.normal * (r + .001f), r, blockers, obstacleMask, QueryTriggerInteraction.Ignore);
                        if (hits == blockers.Length || blockers.Take(hits).Any(c => c != hit.collider)) { Skip("obstacle"); continue; }
                    }
                    var tilt = biome.Align ? Quaternion.FromToRotation(Vector3.up, hit.normal) : Quaternion.identity;
                    var rot = tilt * Quaternion.Euler(0, Mathf.Lerp(asset.Yaw.x, asset.Yaw.y, Unit()), 0) * asset.Prefab.transform.localRotation;
                    Placements.Add(new Placement { Biome = biome, Asset = asset, Position = hit.point, Scale = scale, Radius = radius, Rotation = rot });
                    evidence.Add(new Map { ["biome"] = biome.Name, ["asset"] = asset.Path, ["position"] = V(hit.point),
                        ["rotation"] = new[] { rot.x, rot.y, rot.z, rot.w }, ["scaleMultiplier"] = scale, ["footprintRadius"] = radius,
                        ["slope"] = slope, ["noise"] = noise, ["groundId"] = ToolRegistry.GetObjectId(hit.collider) });
                }
                return new Map { ["seed"] = seed, ["distribution"] = distribution, ["center"] = V(Center), ["size"] = V(size),
                    ["sampled"] = count, ["placedCount"] = Placements.Count, ["rejected"] = rejected, ["placements"] = evidence,
                    ["assetHashes"] = paletteHashes };
            }
        }
    }
}
#endif
