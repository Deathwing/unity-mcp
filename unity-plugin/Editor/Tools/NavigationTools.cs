#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
#if UNITY_MCP_HAS_AI
using UnityEngine.AI;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static class NavigationTools
    {
        const string UndoName = "Author navigation";
        const string Package = "com.unity.ai.navigation";
        internal static readonly Type Surface = Type.GetType("Unity.AI.Navigation.NavMeshSurface, Unity.AI.Navigation");
        internal static readonly Type Link = Type.GetType("Unity.AI.Navigation.NavMeshLink, Unity.AI.Navigation");
        static readonly Type Modifier = Type.GetType("Unity.AI.Navigation.NavMeshModifier, Unity.AI.Navigation");
        static readonly Type ModifierVolume = Type.GetType("Unity.AI.Navigation.NavMeshModifierVolume, Unity.AI.Navigation");

        [MCPTool("navigation", StrictParameters = true, Tags = new[] { "navigation", "authoring" },
            Description = "Bake scoped NavMesh surfaces, author links and check routes for a selected agent.",
            Details = "Inspect agents first. Preview a surface on an active root with collider geometry or a link on its anchor. Apply with the same arguments and expectedPlanHash. A surface writes a fresh NavMeshData asset. Scene Undo removes the authored component. Link and route endpoints use world coordinates.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "agents", "route", "preview_surface", "apply_surface", "preview_link", "apply_link" })]
        [MCPParam("instanceId", Description = "Surface root or link anchor.")]
        [MCPParam("agentTypeId", Type = "integer", Description = "Defaults to the first configured agent.")]
        [MCPParam("assetPath", Description = "Surface bake destination, a new .asset.")]
        [MCPParam("layerMask", Type = "integer", Description = "Surface collider layers.")]
        [MCPParam("start", JsonSchema = PhysicsTools.Vec3Schema)]
        [MCPParam("end", JsonSchema = PhysicsTools.Vec3Schema)]
        [MCPParam("width", Type = "number", Description = "Link width in metres.")]
        [MCPParam("bidirectional", Type = "boolean", Description = "Link default true.")]
        [MCPParam("area", Description = "Surface or link area name. Default Walkable.")]
        [MCPParam("areaMask", Type = "integer", Description = "Route area mask.")]
        [MCPParam("snapDistance", Type = "number", Description = "Endpoint search radius, 0.01–5 m.")]
        [MCPParam("expectedPlanHash", Description = "Matching preview hash for apply.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Force preview.")]
        internal static object Run(Map args)
        {
#if UNITY_MCP_HAS_AI
            try
            {
                var action = ToolRegistry.GetString(args, "action");
                var agents = Enumerable.Range(0, NavMesh.GetSettingsCount()).Select(NavMesh.GetSettingsByIndex).ToArray();
                if (action == "agents")
                {
                    SceneAuthoringPlan.Fields(args, action, "action");
                    return new Map { ["agents"] = agents.Select(Agent).ToList(),
                        ["authoringAvailable"] = Surface != null && Link != null, ["authoringPackage"] = Package };
                }
                if (agents.Length == 0) return ToolError.NotSupported("Configure an agent type in the Navigation window.");
                var id = SceneAuthoringPlan.Integer(args, "agentTypeId", agents[0].agentTypeID, int.MinValue, int.MaxValue);
                if (!agents.Any(s => s.agentTypeID == id)) return ToolError.InvalidArgs("agentTypeId must name a configured agent.");
                var settings = NavMesh.GetSettingsByID(id);
                if (action == "route")
                {
                    SceneAuthoringPlan.Fields(args, action, "action", "agentTypeId", "start", "end", "areaMask", "snapDistance");
                    var mask = SceneAuthoringPlan.Integer(args, "areaMask", NavMesh.AllAreas, int.MinValue, int.MaxValue);
                    return NpcLabTools.QueryPath(LabInputs.Point(args, "start"), LabInputs.Point(args, "end"),
                        new NavMeshQueryFilter { agentTypeID = id, areaMask = mask }, Snap(args));
                }
                bool surface = action == "preview_surface" || action == "apply_surface";
                if (!surface && action != "preview_link" && action != "apply_link") return ToolError.InvalidArgs("Unknown navigation action.");
                var type = surface ? Surface : Link;
                if (type == null) return ToolError.NotSupported("Install AI Navigation (" + Package + ") to author navigation.");
                if (surface) SceneAuthoringPlan.Fields(args, action, "action", "instanceId", "agentTypeId", "assetPath", "area", "layerMask", "expectedPlanHash", "dryRun");
                else SceneAuthoringPlan.Fields(args, action, "action", "instanceId", "agentTypeId", "start", "end", "area", "width", "bidirectional", "snapDistance", "expectedPlanHash", "dryRun");
                if (!SceneAuthoringPlan.Stable || PrefabStageUtility.GetCurrentPrefabStage() != null)
                    return ToolError.NotSupported("Navigation authoring requires stable Edit mode outside Prefab Mode.");
                var target = LabInputs.Target(args);
                if (!target.activeInHierarchy || target.GetComponent(type) != null)
                    return ToolError.InvalidArgs("Select an active scene object without an existing " + type.Name + ".");
                if ((target.transform.lossyScale - Vector3.one).sqrMagnitude > 1e-8f)
                    return ToolError.InvalidArgs("Use an anchor with unit world scale. Its child geometry may be scaled.");
                var plan = new Map { ["component"] = type.Name, ["sceneHandle"] = target.scene.handle, ["scene"] = target.scene.path,
                    ["instanceId"] = ToolRegistry.GetObjectId(target), ["anchorMatrix"] = Matrix(target.transform),
                    ["agent"] = Agent(settings), ["buildSettings"] = JsonUtility.ToJson(settings) };
                var area = ToolRegistry.GetString(args, "area", "Walkable");
                int areaId = NavMesh.GetAreaFromName(area);
                if (areaId < 0 || areaId == NavMesh.GetAreaFromName("Not Walkable"))
                    return ToolError.InvalidArgs("Select a configured traversable NavMesh area.");
                plan["area"] = area;
                plan["areaId"] = areaId;
                bool apply = action.StartsWith("apply_", StringComparison.Ordinal) && !ToolRegistry.GetBool(args, "dryRun");
                return surface ? SurfacePlan(target, settings, args, plan, apply) : LinkPlan(target, settings, args, plan, apply);
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            catch (Exception e) { return ToolError.Make(ToolErrorCodes.ToolException, e.GetBaseException().Message); }
#else
            if (ToolRegistry.GetString(args, "action") == "agents")
                return new Map { ["agents"] = new object[0], ["authoringAvailable"] = false, ["authoringPackage"] = Package };
            return ToolError.NotSupported("Enable the Unity AI module (com.unity.modules.ai).");
#endif
        }

#if UNITY_MCP_HAS_AI
        static Map Agent(NavMeshBuildSettings s) => new Map { ["id"] = s.agentTypeID,
            ["name"] = NavMesh.GetSettingsNameFromID(s.agentTypeID), ["radius"] = s.agentRadius, ["height"] = s.agentHeight,
            ["climb"] = s.agentClimb, ["slope"] = s.agentSlope };

        static float Snap(Map args) => (float)SceneAuthoringPlan.Number(args, "snapDistance", .5, .01, 5);

        static float[] Matrix(Transform t)
        {
            var m = t.localToWorldMatrix;
            return Enumerable.Range(0, 16).Select(i => m[i]).ToArray();
        }

        static Map Review(Map args, Map plan, bool apply, Action mutate)
        {
            var hash = SceneAuthoringPlan.Hash(plan);
            plan["planHash"] = hash;
            plan["applied"] = false;
            if (!apply) return plan;
            if (ToolRegistry.GetString(args, "expectedPlanHash") != hash)
                return ToolError.Make("STALE_PLAN", "Preview again and supply its current planHash.", extra: plan);
            SceneAuthoringPlan.WithUndo(UndoName, mutate);
            plan["applied"] = true;
            return plan;
        }

        static Map SurfacePlan(GameObject target, NavMeshBuildSettings agent, Map args, Map plan, bool apply)
        {
            if (!AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args, "assetPath"), ".asset", "assetPath", out var path, out var error))
                return error;
            if (!BakePathFree(path))
                return ToolError.InvalidArgs("Choose an unused bake asset path.");
            var parent = Path.GetDirectoryName(path)?.Replace('\\', '/');
            if (!AssetDatabase.IsValidFolder(parent)) return ToolError.InvalidArgs("Select an existing asset folder.");
            int mask = SceneAuthoringPlan.Integer(args, "layerMask", -1, int.MinValue, int.MaxValue);
            plan["assetPath"] = path;
            plan["layerMask"] = mask;
            plan["geometry"] = "PhysicsColliders";
            plan["collectObjects"] = "Children";
            plan["sceneUndoKeepsAsset"] = true;
            CollectGeometry(target, mask, agent, plan);
            return Review(args, plan, apply, () =>
            {
                var component = Undo.AddComponent(target, Surface);
                Set(component, "agentTypeID", agent.agentTypeID);
                var collect = Surface.GetProperty("collectObjects");
                collect.SetValue(component, Enum.Parse(collect.PropertyType, "Children"));
                Set(component, "useGeometry", NavMeshCollectGeometry.PhysicsColliders);
                Set(component, "layerMask", (LayerMask)mask);
                Set(component, "defaultArea", (int)plan["areaId"]);
                Surface.GetProperty("generateLinks")?.SetValue(component, false);
                NavMeshData data = null;
                NavMeshData published = null;
                string publishedGuid = null;
                try
                {
                    Surface.GetMethod("BuildNavMesh", Type.EmptyTypes).Invoke(component, null);
                    data = Surface.GetProperty("navMeshData").GetValue(component) as NavMeshData;
                    if (!data) throw new InvalidOperationException("Unity could not bake the selected colliders.");
                    // Importing and moving a native asset can replace its loaded instance.
                    // Release the live registration before publishing, then bind the final imported object.
                    Surface.GetMethod("RemoveData", Type.EmptyTypes).Invoke(component, null);
                    publishedGuid = PublishBake(data, parent, path);
                    published = AssetDatabase.LoadAssetAtPath<NavMeshData>(path);
                    if (!published || AssetDatabase.AssetPathToGUID(path) != publishedGuid)
                        throw new IOException("Unity could not load the published NavMesh asset.");
                    Set(component, "navMeshData", published);
                    Surface.GetMethod("AddData", Type.EmptyTypes).Invoke(component, null);
                    Finish(component, plan);
                }
                catch
                {
                    if (published && AssetDatabase.AssetPathToGUID(path) == publishedGuid &&
                        AssetDatabase.LoadMainAssetAtPath(path) == published) AssetDatabase.DeleteAsset(path);
                    if (data && !EditorUtility.IsPersistent(data)) Object.DestroyImmediate(data);
                    throw;
                }
            });
        }

        static bool BakePathFree(string path) => !File.Exists(path) && !Directory.Exists(path) &&
            !File.Exists(path + ".meta") && !AuthoringAssets.Exists(path);

        internal static string PublishBake(NavMeshData data, string parent, string path)
        {
            string stage = parent + "/NavMeshBake-" + Guid.NewGuid().ToString("N") + ".asset";
            if (!BakePathFree(stage)) throw new IOException("The temporary bake path is occupied.");
            try
            {
                AssetDatabase.CreateAsset(data, stage);
                if (AssetDatabase.GetAssetPath(data) != stage) throw new IOException("Unity could not stage the NavMesh asset.");
                string guid = AssetDatabase.AssetPathToGUID(stage);
                if (string.IsNullOrEmpty(guid)) throw new IOException("Unity did not assign the staged bake an asset GUID.");
                MoveNewBake(stage, path);
                return guid;
            }
            finally
            {
                if (data && AssetDatabase.GetAssetPath(data) == stage && AssetDatabase.LoadMainAssetAtPath(stage) == data)
                    AssetDatabase.DeleteAsset(stage);
            }
        }

        static void MoveNewBake(string stage, string destination)
        {
            if (!BakePathFree(destination)) throw new IOException("The bake destination became occupied.");
            string reason = AssetDatabase.ValidateMoveAsset(stage, destination);
            if (!string.IsNullOrEmpty(reason)) throw new IOException(reason);
            if (!BakePathFree(destination)) throw new IOException("The bake destination became occupied.");
            reason = AssetDatabase.MoveAsset(stage, destination);
            if (!string.IsNullOrEmpty(reason)) throw new IOException(reason);
        }

        // Digest the inputs used by the package's Children / PhysicsColliders bake.
        // Cap the hierarchy, mesh complexity and sampled extent before invoking the synchronous builder.
        static void CollectGeometry(GameObject root, int mask, NavMeshBuildSettings agent, Map plan)
        {
            var todo = new Stack<Transform>();
            todo.Push(root.transform);
            var geometry = new List<Map>();
            var bounds = new Bounds();
            int visited = 0;
            long indices = 0;
            Physics.SyncTransforms();
            while (todo.Count > 0)
            {
                var node = todo.Pop();
                if (++visited + todo.Count + node.childCount > 512) throw new ArgumentException("Select a hierarchy of at most 512 active objects.");
                for (int i = node.childCount - 1; i >= 0; --i)
                    if (node.GetChild(i).gameObject.activeSelf) todo.Push(node.GetChild(i));
                if (node.GetComponents<MonoBehaviour>().Any(b => b && b.isActiveAndEnabled &&
                    (Modifier?.IsInstanceOfType(b) == true || ModifierVolume?.IsInstanceOfType(b) == true)))
                    throw new ArgumentException("Select a collider hierarchy without NavMesh modifiers.");
                if ((mask & (1 << node.gameObject.layer)) == 0 || node.GetComponent<NavMeshAgent>() || node.GetComponent<NavMeshObstacle>()) continue;
                foreach (var collider in node.GetComponents<Collider>())
                {
                    if (!collider.enabled || collider.isTrigger) continue;
                    if (geometry.Count >= 256) throw new ArgumentException("Select at most 256 colliders.");
                    if (!(collider is BoxCollider || collider is SphereCollider || collider is CapsuleCollider || collider is MeshCollider))
                        throw new ArgumentException("Supported geometry is box, sphere, capsule and saved mesh colliders.");
                    var entry = new Map { ["id"] = ToolRegistry.GetObjectId(collider), ["matrix"] = Matrix(node),
                        ["collider"] = EditorJsonUtility.ToJson(collider) };
                    if (collider is MeshCollider meshCollider)
                    {
                        var mesh = meshCollider.sharedMesh;
                        if (!mesh) continue;
                        var path = AssetDatabase.GetAssetPath(mesh);
                        if (string.IsNullOrEmpty(path) || EditorUtility.IsDirty(mesh)) throw new ArgumentException("Save collider meshes before preview.");
                        for (int s = 0; s < mesh.subMeshCount; ++s) indices += mesh.GetIndexCount(s);
                        if (indices > 1500000) throw new ArgumentException("Select at most 500,000 mesh triangles.");
                        entry["meshHash"] = AssetDatabase.GetAssetDependencyHash(path).ToString();
                    }
                    if (geometry.Count == 0) bounds = collider.bounds;
                    else bounds.Encapsulate(collider.bounds);
                    geometry.Add(entry);
                }
            }
            if (geometry.Count == 0) throw new ArgumentException("The selected hierarchy and layers contain no active collider geometry.");
            var sourceBounds = BakeBounds(root.transform, mask, bounds);
            CheckBakeBudget(sourceBounds, agent, plan);
            plan["localBakeMin"] = LabInputs.V(sourceBounds.min);
            plan["localBakeMax"] = LabInputs.V(sourceBounds.max);
            plan["colliderCount"] = geometry.Count;
            plan["boundsMin"] = LabInputs.V(bounds.min);
            plan["boundsMax"] = LabInputs.V(bounds.max);
            plan["geometryHash"] = SceneAuthoringPlan.Hash(new Map { ["colliders"] = geometry });
        }

        static void EncapsulateBox(ref Bounds hull, Matrix4x4 transform, Bounds box)
        {
            for (int corner = 0; corner < 8; corner++)
                hull.Encapsulate(transform.MultiplyPoint3x4(new Vector3(
                    (corner & 1) == 0 ? box.min.x : box.max.x,
                    (corner & 2) == 0 ? box.min.y : box.max.y,
                    (corner & 4) == 0 ? box.min.z : box.max.z)));
        }

        static Bounds BakeBounds(Transform anchor, int mask, Bounds colliderBounds)
        {
            var sources = new List<NavMeshBuildSource>();
            UnityEngine.AI.NavMeshBuilder.CollectSources(anchor, mask, NavMeshCollectGeometry.PhysicsColliders, 0,
                new List<NavMeshBuildMarkup>(), sources);
            if (sources.Count > 512) throw new ArgumentException("Select a smaller collider hierarchy.");
            // NavMeshSurface includes the local origin even when all geometry is far from the anchor.
            var bounds = new Bounds(Vector3.zero, Vector3.zero);
            var worldToLocal = Matrix4x4.TRS(anchor.position, anchor.rotation, Vector3.one).inverse;
            EncapsulateBox(ref bounds, worldToLocal, colliderBounds);
            foreach (var source in sources)
            {
                if (source.component && (source.component.GetComponent<NavMeshAgent>() || source.component.GetComponent<NavMeshObstacle>())) continue;
                var shape = new Bounds(Vector3.zero, source.size);
                if (source.shape == NavMeshBuildSourceShape.Mesh && source.sourceObject is Mesh mesh) shape = mesh.bounds;
                else if (source.shape != NavMeshBuildSourceShape.Box && source.shape != NavMeshBuildSourceShape.Sphere &&
                    source.shape != NavMeshBuildSourceShape.Capsule) throw new ArgumentException("Unsupported NavMesh build source.");
                EncapsulateBox(ref bounds, worldToLocal * source.transform, shape);
            }
            bounds.Expand(.1f);
            return bounds;
        }

        internal static void CheckBakeBudget(Bounds bounds, NavMeshBuildSettings agent, Map plan)
        {
            var size = bounds.size;
            float span = Mathf.Min(512, agent.agentRadius * 2048);
            if (!(size.magnitude <= span)) throw new ArgumentException("Select a smaller region or move the surface anchor nearer the colliders.");
            double voxel = agent.overrideVoxelSize ? agent.voxelSize : agent.agentRadius / 3.0;
            int tile = agent.overrideTileSize ? agent.tileSize : 256;
            if (!(voxel > 0) || double.IsInfinity(voxel) || tile < 16 || tile > 1024)
                throw new ArgumentException("The selected agent needs a positive finite voxel size and a tile size of 16–1024 voxels.");
            double x = Math.Ceiling(size.x / voxel), z = Math.Ceiling(size.z / voxel);
            double tiles = Math.Ceiling(x / tile) * Math.Ceiling(z / tile);
            if (agent.agentRadius / voxel > 64 || Math.Max(x, z) > 16384 || size.y / voxel > 16384 ||
                x * z > 4194304 || tiles > 1024)
                throw new ArgumentException("The selected region exceeds the synchronous voxel or tile budget for this agent.");
            var violations = agent.ValidationReport(bounds);
            if (violations.Length != 0) throw new ArgumentException("Invalid agent build settings: " + string.Join(" ", violations));
            plan["voxelSize"] = voxel;
            plan["tileSize"] = tile;
            plan["estimatedTiles"] = (int)tiles;
        }

        static Map LinkPlan(GameObject target, NavMeshBuildSettings agent, Map args, Map plan, bool apply)
        {
            var start = LabInputs.Point(args, "start");
            var end = LabInputs.Point(args, "end");
            var filter = new NavMeshQueryFilter { agentTypeID = agent.agentTypeID, areaMask = NavMesh.AllAreas };
            float snap = Snap(args);
            if (!NavMesh.SamplePosition(start, out var a, snap, filter) || !NavMesh.SamplePosition(end, out var b, snap, filter))
                return ToolError.InvalidArgs("Both link endpoints must sample onto a NavMesh for the selected agent.");
            float length = Vector3.Distance(a.position, b.position);
            if (!(length >= .05f && length <= 512)) return ToolError.InvalidArgs("Snapped link endpoints must be 0.05–512 metres apart.");
            float width = (float)SceneAuthoringPlan.Number(args, "width", 0, 0, 32);
            if (args.TryGetValue("bidirectional", out var raw) && !(raw is bool)) return ToolError.InvalidArgs("bidirectional must be boolean.");
            bool both = ToolRegistry.GetBool(args, "bidirectional", true);
            plan["requestedStart"] = LabInputs.V(start);
            plan["requestedEnd"] = LabInputs.V(end);
            plan["start"] = LabInputs.V(a.position);
            plan["end"] = LabInputs.V(b.position);
            plan["snapDistance"] = snap;
            plan["width"] = width;
            plan["bidirectional"] = both;
            string Traversal(Vector3 from, Vector3 to) => (string)NpcLabTools.QueryPath(from, to, filter, snap)["status"];
            plan["forwardBefore"] = Traversal(a.position, b.position);
            plan["reverseBefore"] = Traversal(b.position, a.position);
            return Review(args, plan, apply, () =>
            {
                var component = Undo.AddComponent(target, Link);
                Set(component, "agentTypeID", agent.agentTypeID);
                Set(component, "startPoint", Quaternion.Inverse(target.transform.rotation) * (a.position - target.transform.position));
                Set(component, "endPoint", Quaternion.Inverse(target.transform.rotation) * (b.position - target.transform.position));
                Set(component, "width", width);
                Set(component, "area", (int)plan["areaId"]);
                Set(component, "bidirectional", both);
                var forward = Traversal(a.position, b.position);
                var reverse = Traversal(b.position, a.position);
                if (forward != "PathComplete" || (both && reverse != "PathComplete"))
                    throw new InvalidOperationException("Unity could not connect the reviewed endpoints for this agent.");
                plan["forwardAfter"] = forward;
                plan["reverseAfter"] = reverse;
                Finish(component, plan);
            });
        }

        static void Set(Component component, string property, object value) =>
            component.GetType().GetProperty(property).SetValue(component, value);

        static void Finish(Component component, Map plan)
        {
            EditorUtility.SetDirty(component);
            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
            EditorSceneManager.MarkSceneDirty(component.gameObject.scene);
            plan["componentId"] = ToolRegistry.GetObjectId(component);
        }
#endif
    }
}
#endif
