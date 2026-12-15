#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static class ModelRevisionTools
    {
        [MCPTool("model_revision", Description = "Compare a staged static model export with a scene prop and apply a reviewed mesh update in place.",
            Details = "Import a fresh FBX or prefab under Assets/ for each revision. Preview checks mapped renderer bounds, pivot offsets, sockets, collision and LOD bindings. Optional walk checks support and clearance. Apply repeats the checks and requires expectedPlanHash. Keeps scene transforms, scripts, colliders and LOD groups. One scene Undo step.",
            StrictParameters = true, Tags = new[] { "assets", "gameobjects", "physics" })]
        [MCPParam("action", EnumValues = new[] { "preview", "apply" }, Description = "Default preview.")]
        [MCPParam("target", Required = true, JsonSchema = ReflectionTools.TargetSchema, Description = "Loaded scene GameObject containing the original static meshes.")]
        [MCPParam("sourceAsset", Required = true, Description = "Newly imported Assets/ model or prefab, separate from the live model.")]
        [MCPParam("rendererMap", Type = "object", Description = "Source renderer paths to retained target paths. Use . for a root. Defaults to matching paths or the only pair. Review suggestedRendererMap for moved meshes.")]
        [MCPParam("materials", EnumValues = new[] { "keep", "source" }, Description = "Keep scene material slots (default) or use staged slots.")]
        [MCPParam("socketMap", Type = "object", Description = "Required source socket paths to existing target socket paths. Up to 32 pairs.")]
        [MCPParam("maxSocketDrift", Type = "number", Description = "Maximum socket position difference in world units. Default 0.02.")]
        [MCPParam("maxSocketAngle", Type = "number", Description = "Optional maximum socket rotation difference in degrees (0–180).")]
        [MCPParam("maxPlacementDrift", Type = "number", Description = "Optional world distance limit for incoming mesh bounds corners between root-aligned export and retained placement.")]
        [MCPParam("maxSizeDelta", Type = "number", Description = "Optional maximum absolute world bounds size change per renderer axis.")]
        [MCPParam("maxPivotDrift", Type = "number", Description = "Optional maximum displacement of each bounds center relative to its retained pivot, in world units.")]
        [MCPParam("walk", Type = "object", Description = "Check a straight passage {from,to,height,radius} between two target socketMap paths at floor level. Height and radius default to 1.8 and 0.3 world units.")]
        [MCPParam("capture", Type = "boolean", Description = "Preview only. Render mapped meshes side by side from a shared camera.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Force preview even on apply.")]
        [MCPParam("expectedPlanHash", Description = "Apply requires this exact planHash from preview.")]
        internal static object Run(Map args)
        {
            try
            {
                if (ToolDenylist.IsDisabled("asset_migrate")) return ToolDenylist.Error("asset_migrate");
                var action = ToolRegistry.GetString(args, "action", "preview");
                if (action != "preview" && action != "apply") return ToolError.InvalidArgs("Use preview or apply.");
                var apply = action == "apply" && !ToolRegistry.GetBool(args, "dryRun");
                var path = ToolRegistry.GetString(args, "sourceAsset");
                if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", StringComparison.Ordinal) ||
                    path.Contains("\\") || path.Split('/').Any(p => p == ".." || p == "." || p.Length == 0))
                    return ToolError.InvalidArgs("Stage a new model or prefab at an Assets/ path.");

                // Forward only supported operations. In particular a revision never changes
                // the retained collision geometry or moves scene attachments.
                var request = new Map { ["sourceAsset"] = path };
                foreach (var key in new[] { "target", "rendererMap", "materials" })
                    if (args.TryGetValue(key, out var value)) request[key] = value;
                var report = (Map)AssetMigrationTools.Run(request);
                if (report.ContainsKey("error")) return report;
                report.TryGetValue("planHash", out var migrationHash);
                report.Remove("planHash");
                if (!ObjectRefResolver.TryResolve(request, out var obj, out var error)) return error;
                var target = (GameObject)obj;
                var source = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                var problems = (List<string>)report["problems"];
                var pairs = (List<Map>)report["renderers"];
                if (problems.Count > 0) SuggestMappings(request, source, target, pairs, report);
                var sockets = SocketPairs(args, source.transform, target.transform, report, problems);
                var models = new List<Binding>();
                CompareMeshes(args, source, target, pairs, models, report, problems);
                Physics.SyncTransforms();
                report["retained"] = Inventory(target);
                report["staged"] = Inventory(source);
                report["sourceGuid"] = AssetDatabase.AssetPathToGUID(path);
                if (args.TryGetValue("walk", out var walk))
                    report["walk"] = Passage(walk, target, sockets, models, problems);

                report["compatible"] = problems.Count == 0;
                if (problems.Count == 0) report["planHash"] = SceneAuthoringPlan.Hash(report);
                if (!apply)
                {
                    if (ToolRegistry.GetBool(args, "capture") && models.Count > 0) Capture(models, report);
                    return report;
                }
                if (problems.Count > 0)
                    return ToolError.Make("INCOMPATIBLE_MODEL", "Resolve the revision problems first.", extra: report);
                if (!Equals(ToolRegistry.GetString(args, "expectedPlanHash"), report["planHash"]))
                    return ToolError.Make("STALE_PLAN", "Review the current revision and use its planHash.", extra: report);

                request["action"] = "apply";
                request["expectedPlanHash"] = migrationHash;
                var receipt = (Map)AssetMigrationTools.Run(request);
                if (receipt.ContainsKey("error")) return receipt;
                foreach (var key in new[] { "applied", "undoName", "after" }) report[key] = receipt[key];
                return report;
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
        }

        static string Id(Object o) => o ? ToolRegistry.GetObjectId(o) : null;
        static float[] V(Vector3 p) => new[] { p.x, p.y, p.z };
        static string PathOf(Transform node, Transform root) =>
            node == root ? "." : AnimationUtility.CalculateTransformPath(node, root);
        static Transform Unique(ILookup<string, Transform> paths, string path) =>
            paths[path].Count() == 1 ? paths[path].First() : null;
        static ILookup<string, Transform> Paths(Transform root) =>
            root.GetComponentsInChildren<Transform>(true).ToLookup(t => PathOf(t, root), StringComparer.Ordinal);

        // Suggestions are never forwarded to migration. A second preview must
        // validate the user's chosen map before there can be an approval hash.
        static void SuggestMappings(Map request, GameObject source, GameObject target, List<Map> pairs, Map report)
        {
            var incoming = source.GetComponentsInChildren<MeshRenderer>(true);
            if (incoming.Length > 64 || incoming.Length <= pairs.Count) return;
            var existing = target.GetComponentsInChildren<MeshRenderer>(true);
            var from = Paths(source.transform);
            var to = Paths(target.transform);
            var names = existing.ToLookup(r => r.name, StringComparer.Ordinal);
            var suggestions = request.TryGetValue("rendererMap", out var raw) ? new Map((Map)raw) : new Map();
            var reserved = new HashSet<string>(suggestions.Values.Cast<string>(), StringComparer.Ordinal);
            foreach (var row in pairs) reserved.Add((string)row["targetPath"]);
            int explicitCount = suggestions.Count;
            foreach (var group in incoming.GroupBy(r => r.name, StringComparer.Ordinal))
            {
                if (group.Count() != 1 || names[group.Key].Count() != 1) continue;
                var a = group.First().transform;
                var b = names[group.Key].First().transform;
                var path = PathOf(a, source.transform);
                var match = PathOf(b, target.transform);
                if (suggestions.ContainsKey(path) || pairs.Any(row => Equals(row["sourcePath"], path)) ||
                    Unique(from, path) != a || Unique(to, match) != b || !reserved.Add(match)) continue;
                suggestions[path] = match;
            }
            if (suggestions.Count > explicitCount) report["suggestedRendererMap"] = suggestions;
        }

        static Dictionary<string, Transform> SocketPairs(Map args, Transform source, Transform target, Map report, List<string> problems)
        {
            var found = new Dictionary<string, Transform>();
            var rows = new List<Map>();
            report["sockets"] = rows;
            var limit = (float)SceneAuthoringPlan.Number(args, "maxSocketDrift", .02, 0, 1e6);
            report["maxSocketDrift"] = limit;
            var maxAngle = SceneAuthoringPlan.Number(args, "maxSocketAngle", 180, 0, 180);
            if (args.ContainsKey("maxSocketAngle"))
            {
                if (!(args.TryGetValue("socketMap", out var required) && required is Map entries && entries.Count > 0))
                    throw new ArgumentException("maxSocketAngle requires a nonempty socketMap.");
                report["maxSocketAngle"] = maxAngle;
            }
            if (!args.TryGetValue("socketMap", out var raw)) return found;
            if (!(raw is Map map) || map.Count > 32 || map.Values.Distinct().Count() != map.Count)
                throw new ArgumentException("socketMap requires up to 32 unique path pairs.");
            var from = Paths(source);
            var to = Paths(target);
            foreach (var pair in map.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!(pair.Value is string path) || string.IsNullOrEmpty(path) || string.IsNullOrEmpty(pair.Key))
                    throw new ArgumentException("socketMap requires nonempty path strings.");
                var a = Unique(from, pair.Key);
                var b = Unique(to, path);
                if (!a || !b)
                {
                    problems.Add($"Missing or ambiguous socket: {pair.Key} → {path}.");
                    continue;
                }
                found.Add(path, b);
                var position = target.TransformPoint(source.InverseTransformPoint(a.position));
                var drift = Vector3.Distance(position, b.position);
                var angle = Quaternion.Angle(target.rotation * Quaternion.Inverse(source.rotation) * a.rotation, b.rotation);
                rows.Add(new Map { ["source"] = pair.Key, ["target"] = path, ["targetId"] = Id(b),
                    ["stagedPosition"] = V(position), ["retainedPosition"] = V(b.position), ["drift"] = drift,
                    ["angleDegrees"] = angle });
                if (!(drift <= limit)) problems.Add(path + ": socket drift exceeds maxSocketDrift.");
                if (!(angle <= maxAngle)) problems.Add(path + ": socket rotation exceeds maxSocketAngle.");
            }
            return found;
        }

        sealed class Binding
        {
            public Mesh Before, Proposed;
            public Material[] BeforeSlots, ProposedSlots;
            public Bounds OriginalBounds, ProposedBounds;
            public Matrix4x4 Matrix;
            public string Path;
        }

        static Bounds ReadBounds(Map row, string key)
        {
            var box = (Map)row[key];
            Vector3 Read(float[] v) => new Vector3(v[0], v[1], v[2]);
            return new Bounds(Read((float[])box["center"]), Read((float[])box["size"]));
        }

        static void CompareMeshes(Map args, GameObject source, GameObject target, List<Map> pairs,
            List<Binding> bindings, Map report, List<string> problems)
        {
            var maxSize = SceneAuthoringPlan.Number(args, "maxSizeDelta", double.PositiveInfinity, 0, 1e6);
            var maxPivot = SceneAuthoringPlan.Number(args, "maxPivotDrift", double.PositiveInfinity, 0, 1e6);
            var maxPlacement = SceneAuthoringPlan.Number(args, "maxPlacementDrift", double.PositiveInfinity, 0, 1e6);
            if (args.ContainsKey("maxPlacementDrift")) report["maxPlacementDrift"] = maxPlacement;
            if (args.ContainsKey("maxSizeDelta")) report["maxSizeDelta"] = maxSize;
            if (args.ContainsKey("maxPivotDrift")) report["maxPivotDrift"] = maxPivot;
            var sources = Paths(source.transform);
            var targets = Paths(target.transform);
            foreach (var row in pairs)
            {
                var path = (string)row["targetPath"];
                var a = Unique(sources, (string)row["sourcePath"]);
                var b = Unique(targets, path);
                if (!a || !b || !a.TryGetComponent<MeshRenderer>(out var incoming) ||
                    !b.TryGetComponent<MeshRenderer>(out var current) || Id(current) != (string)row["rendererId"])
                {
                    problems.Add(path + ": requires unambiguous static meshes. Use asset_migrate for skinned models.");
                    continue;
                }
                var filter = b.GetComponent<MeshFilter>();
                var binding = new Binding { Before = filter.sharedMesh, Proposed = a.GetComponent<MeshFilter>().sharedMesh,
                    BeforeSlots = current.sharedMaterials, Matrix = current.localToWorldMatrix, Path = path,
                    ProposedSlots = Equals(report["materials"], "keep") ? current.sharedMaterials : incoming.sharedMaterials,
                    OriginalBounds = ReadBounds(row, "beforeBounds"), ProposedBounds = ReadBounds(row, "proposedBounds") };
                bindings.Add(binding);
                var delta = binding.ProposedBounds.size - binding.OriginalBounds.size;
                var drift = Vector3.Distance(binding.ProposedBounds.center, binding.OriginalBounds.center);
                row["sizeDelta"] = V(delta);
                row["retainedPivot"] = V(b.position);
                row["beforeCenterOffset"] = V(binding.OriginalBounds.center - b.position);
                row["proposedCenterOffset"] = V(binding.ProposedBounds.center - b.position);
                row["pivotDrift"] = drift;
                var staged = target.transform.localToWorldMatrix * source.transform.worldToLocalMatrix * a.localToWorldMatrix;
                row["stagedPivot"] = V(staged.MultiplyPoint3x4(Vector3.zero));
                var placementDrift = CornerDrift(binding.Proposed.bounds, staged, binding.Matrix);
                row["placementDrift"] = placementDrift;
                if (!(placementDrift <= maxPlacement)) problems.Add(path + ": staged placement differs by more than maxPlacementDrift.");
                var stale = b.GetComponents<MeshCollider>().Where(c => c.sharedMesh == binding.Before &&
                    c.sharedMesh != binding.Proposed).Select(Id).ToArray();
                if (stale.Length > 0)
                {
                    row["retainedOldMeshColliderIds"] = stale;
                    ((List<string>)report["warnings"]).Add(path + ": MeshCollider keeps the previous visual mesh. Verify contact surfaces.");
                }
                row["oldMeshAsset"] = AssetDatabase.GetAssetPath(binding.Before);
                row["newMeshAsset"] = AssetDatabase.GetAssetPath(binding.Proposed);
                var previous = (string)row["oldMeshAsset"] ?? "";
                if (previous.StartsWith("Assets/", StringComparison.Ordinal) || previous.StartsWith("Packages/", StringComparison.Ordinal))
                    row["oldDependencyHash"] = AssetDatabase.GetAssetDependencyHash(previous).ToString();
                row["retainedMatrix"] = MatrixValues(binding.Matrix);
                row["prefabAsset"] = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(b.gameObject);
                row["meshOverride"] = Override(filter, "m_Mesh");
                row["materialOverrides"] = Enumerable.Range(0, binding.BeforeSlots.Length)
                    .Where(i => Override(current, $"m_Materials.Array.data[{i}]")).ToArray();
                if (previous == AssetDatabase.GetAssetPath(source))
                    problems.Add(path + ": export to a fresh asset path. The current mesh already uses this file.");
                if (V(delta).Any(d => !(Math.Abs(d) <= maxSize))) problems.Add(path + ": size change exceeds maxSizeDelta.");
                if (!(drift <= maxPivot)) problems.Add(path + ": center offset change exceeds maxPivotDrift.");
            }
        }

        // Compare corresponding corners, not enclosing world boxes. A rotated
        // or mirrored export can occupy the same box but face the wrong way.
        static float CornerDrift(Bounds bounds, Matrix4x4 staged, Matrix4x4 retained)
        {
            float distance = 0;
            var min = bounds.min;
            var max = bounds.max;
            for (int i = 0; i < 8; i++)
            {
                var point = new Vector3((i & 1) == 0 ? min.x : max.x, (i & 2) == 0 ? min.y : max.y,
                    (i & 4) == 0 ? min.z : max.z);
                distance = Mathf.Max(distance, Vector3.Distance(staged.MultiplyPoint3x4(point), retained.MultiplyPoint3x4(point)));
            }
            return distance;
        }

        static bool Override(Object component, string property)
        {
            if (!PrefabUtility.IsPartOfPrefabInstance(component)) return false;
            using (var serialized = new SerializedObject(component))
                return serialized.FindProperty(property)?.prefabOverride ?? false;
        }

        // The scene keeps its collision. Probe it directly and check the proposed
        // visual bounds separately so an overhanging new mesh cannot pass unnoticed.
        static Map Passage(object raw, GameObject target, Dictionary<string, Transform> sockets,
            List<Binding> models, List<string> problems)
        {
            var walk = SceneAuthoringPlan.Fields(raw, "walk", "from", "to", "height", "radius");
            string from = ToolRegistry.GetString(walk, "from"), to = ToolRegistry.GetString(walk, "to");
            float radius = (float)SceneAuthoringPlan.Number(walk, "radius", .3, .01, 100);
            float height = (float)SceneAuthoringPlan.Number(walk, "height", 1.8, .05, 200);
            if (from == to || string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to) || height < 2 * radius)
                throw new ArgumentException("walk requires distinct from and to paths and height >= twice radius.");
            var result = new Map { ["from"] = from, ["to"] = to, ["height"] = height, ["radius"] = radius };
            if (!sockets.TryGetValue(from, out var start) || !sockets.TryGetValue(to, out var end) ||
                Vector3.Distance(start.position, end.position) < .001f)
            {
                problems.Add("walk requires two separate floor sockets mapped by socketMap.");
                return result;
            }
            int segments = Mathf.Clamp(Mathf.CeilToInt(Vector3.Distance(start.position, end.position) / radius), 1, 128);
            result["samples"] = segments + 1;
            var world = target.scene.GetPhysicsScene();
            var hits = new Collider[32];
            var before = new SortedSet<string>(StringComparer.Ordinal);
            var proposed = new SortedSet<string>(StringComparer.Ordinal);
            for (int i = 0; i <= segments; ++i)
            {
                var feet = Vector3.Lerp(start.position, end.position, (float)i / segments);
                var body = new Bounds(feet + Vector3.up * (height / 2 + .01f),
                    new Vector3(2 * radius, height - .02f, 2 * radius));
                foreach (var model in models)
                {
                    if (model.OriginalBounds.Intersects(body)) before.Add(model.Path);
                    if (model.ProposedBounds.Intersects(body)) proposed.Add(model.Path);
                }
                if (result.ContainsKey("firstFailure")) continue;
                if (!world.Raycast(feet + Vector3.up * .02f, Vector3.down, out var floor, .07f, ~0,
                    QueryTriggerInteraction.Ignore) || !floor.collider.transform.IsChildOf(target.transform))
                {
                    result["firstFailure"] = V(feet);
                    problems.Add("walk: missing solid target support within 5 cm below the path.");
                }
                else if (world.OverlapCapsule(feet + Vector3.up * (radius + .02f),
                    feet + Vector3.up * Mathf.Max(radius + .02f, height - radius), radius, hits, ~0,
                    QueryTriggerInteraction.Ignore) > 0)
                {
                    result["firstFailure"] = V(feet);
                    result["blocker"] = ToolRegistry.GetGameObjectPath(hits[0].gameObject);
                    problems.Add("walk: insufficient collision clearance.");
                }
            }
            result["beforeBoundsOverlaps"] = before.ToArray();
            result["proposedBoundsOverlaps"] = proposed.ToArray();
            if (proposed.Count > 0) problems.Add("walk: proposed mesh bounds intersect the passage. Check clearance or split the mesh.");
            return result;
        }

        static void Capture(List<Binding> models, Map report)
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                report["captureError"] = "Preview requires a graphics device.";
                return;
            }
            var frame = models[0].OriginalBounds;
            foreach (var item in models)
            {
                frame.Encapsulate(item.OriginalBounds);
                frame.Encapsulate(item.ProposedBounds);
            }
            var preview = new PreviewRenderUtility();
            try
            {
                float radius = Mathf.Max(frame.extents.magnitude, .1f);
                var camera = preview.camera;
                camera.orthographic = true;
                camera.orthographicSize = radius * 1.1f;
                camera.transform.rotation = Quaternion.Euler(25, -35, 0);
                camera.transform.position = frame.center - camera.transform.forward * (radius * 3);
                camera.nearClipPlane = radius * .01f;
                camera.farClipPlane = radius * 6;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = new Color(.07f, .12f, .19f);
                preview.lights[0].intensity = 1.3f;
                preview.lights[0].transform.rotation = Quaternion.Euler(40, -40, 0);
                Map Render(bool proposed)
                {
                    preview.BeginStaticPreview(new Rect(0, 0, 256, 256));
                    Texture2D texture = null;
                    try
                    {
                        try
                        {
                            foreach (var item in models)
                            {
                                var mesh = proposed ? item.Proposed : item.Before;
                                var slots = proposed ? item.ProposedSlots : item.BeforeSlots;
                                for (int i = 0; i < Mathf.Min(slots.Length, mesh.subMeshCount); ++i)
                                    if (slots[i]) preview.DrawMesh(mesh, item.Matrix, slots[i], i);
                            }
                            preview.Render(true);
                        }
                        finally { texture = preview.EndStaticPreview(); }
                        return CaptureCore.EncodeResult(texture, null, true, 0);
                    }
                    finally { if (texture) Object.DestroyImmediate(texture); }
                }
                AssetMigrationTools.PackCapturePair(report, Render(false), Render(true));
                report["captureLayout"] = "left before, right proposed; mapped static meshes, same camera and scale";
            }
            catch (Exception e) { report["captureError"] = e.Message; }
            finally { preview.Cleanup(); }
        }

        static float[] MatrixValues(Matrix4x4 matrix) => Enumerable.Range(0, 16).Select(i => matrix[i]).ToArray();

        static Map Inventory(GameObject root)
        {
            string Path(Component component) => component ? PathOf(component.transform, root.transform) : null;
            return new Map {
                ["colliders"] = root.GetComponentsInChildren<Collider>(true).Select(c => new Map {
                    ["path"] = Path(c), ["id"] = Id(c), ["type"] = c.GetType().Name, ["enabled"] = c.enabled,
                    ["activeInHierarchy"] = c.gameObject.activeInHierarchy,
                    ["worldMatrix"] = MatrixValues(c.transform.localToWorldMatrix),
                    ["trigger"] = c.isTrigger, ["geometryHash"] = Hash128.Compute(EditorJsonUtility.ToJson(c)).ToString(),
                    ["meshId"] = c is MeshCollider mesh ? Id(mesh.sharedMesh) : null,
                    ["size"] = c is BoxCollider box ? V(box.size) : null }).ToArray(),
                ["lodGroups"] = root.GetComponentsInChildren<LODGroup>(true).Select(group => new Map {
                    ["path"] = Path(group), ["id"] = Id(group), ["levels"] = group.GetLODs().Select(level => new Map {
                        ["screenHeight"] = level.screenRelativeTransitionHeight,
                        ["renderers"] = level.renderers.Select(Path).ToArray(),
                        ["rendererIds"] = level.renderers.Select(Id).ToArray() }).ToArray() }).ToArray()
            };
        }
    }
}
#endif
