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
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static class AssetMigrationTools
    {
        const string UndoName = "Migrate visual asset";

        [MCPTool("asset_migrate", Description = "Preview and apply a model swap on existing scene renderers with bone, material, socket and collider checks.",
            Details = "Uses a prefab or imported model as a mesh donor. Keeps target GameObjects, renderer components, scripts, Animator and references. Preview compares slots, bind poses and geometry and issues a planHash for compatible pairs. Apply with identical selectors/options and expectedPlanHash. Changes form one scene Undo step. Optional capture returns an inline before/after contact sheet and image-difference metrics.",
            Tags = new[] { "assets", "animation", "gameobjects" })]
        [MCPParam("action", EnumValues = new[] { "preview", "apply" }, Description = "Default preview.")]
        [MCPParam("target", Required = true, JsonSchema = ReflectionTools.TargetSchema, Description = "Loaded scene GameObject at the root of the existing model.")]
        [MCPParam("sourceAsset", Required = true, Description = "Project asset path of the donor model or prefab.")]
        [MCPParam("rendererMap", Type = "object", Description = "Donor renderer path to target renderer path, relative to each root. Use . for a root. Defaults to matching paths or the only pair.")]
        [MCPParam("boneMap", Type = "object", Description = "Donor bone path to target bone path. Otherwise use the same path or a unique matching name.")]
        [MCPParam("materials", EnumValues = new[] { "keep", "source" }, Description = "Keep target materials by slot (default), or copy donor materials. Require a slot per incoming submesh.")]
        [MCPParam("attachments", Type = "array", ItemType = "object", Description = "Up to 32 pairs {targetPath,sourceSocket}. Anchor each scene attachment using the donor socket's local pose on its mapped parent.")]
        [MCPParam("fitCollider", Description = "Relative path to one target box, sphere or capsule collider. Fit to combined incoming renderer bounds in collider space.")]
        [MCPParam("environmentMask", Type = "integer", Description = "Optional 3D environment layer mask. Check original and proposed bounds for nearby ground and collider intersections, including explicitly transferred equipment.")]
        [MCPParam("capture", Type = "boolean", Description = "Return isolated 256px before/after views as one labeled-by-position PNG contact sheet with difference metrics (default false).")]
        [MCPParam("dryRun", Type = "boolean", Description = "Force preview, including on an apply request.")]
        [MCPParam("expectedPlanHash", Description = "Apply requires this exact planHash from preview.")]
        internal static object Run(Map args)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling)
                return ToolError.NotSupported("Model migration requires stable Edit mode.");
            var action = ToolRegistry.GetString(args, "action", "preview");
            if (action != "preview" && action != "apply") return ToolError.InvalidArgs("Use preview or apply.");
            if (ToolRegistry.GetBool(args, "dryRun")) action = "preview";
            if (!ObjectRefResolver.TryResolve(args, out var obj, out var error)) return error;
            if (!(obj is GameObject target) || EditorUtility.IsPersistent(target) || !target.scene.IsValid() ||
                !target.scene.isLoaded || EditorSceneManager.IsPreviewScene(target.scene) ||
                PrefabStageUtility.GetPrefabStage(target) != null)
                return ToolError.InvalidArgs("target must be a GameObject in a loaded scene outside Prefab Mode.");
            var path = ToolRegistry.GetString(args, "sourceAsset");
            if (string.IsNullOrEmpty(path) || !(path.StartsWith("Assets/") || path.StartsWith("Packages/")))
                return ToolError.InvalidArgs("sourceAsset requires an Assets/ or Packages/ model or prefab path.");
            var donor = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (donor == null) return ToolError.NotFound("Source prefab or model", new[] { path });
            try
            {
                var plan = new Plan(target, donor, args);
                var report = plan.Report;
                report["sourceAsset"] = path;
                report["sourceDependencyHash"] = AssetDatabase.GetAssetDependencyHash(path).ToString();
                report["compatible"] = plan.Problems.Count == 0;
                report["problems"] = plan.Problems;
                report["applied"] = false;
                if (plan.Problems.Count > 0) return action == "preview" ? report :
                    ToolError.Make("INCOMPATIBLE_MODEL", "Resolve the preview problems before applying.", extra: report);
                string hash;
                using (var sha = SHA256.Create())
                    hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(MiniJSON.Serialize(report)))).Replace("-", "").ToLowerInvariant();
                report["planHash"] = hash;
                if (action == "preview") return report;
                if (!Equals(ToolRegistry.GetString(args, "expectedPlanHash"), hash))
                    return ToolError.Make("STALE_PLAN", "Preview this exact migration and use the returned planHash.", extra: report);
                return plan.Apply(ToolRegistry.GetBool(args, "capture"));
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            catch (Exception e) { return ToolError.Make(ToolErrorCodes.ToolException, e.Message); }
        }

        static string Id(Object o) => o == null ? null : ToolRegistry.GetObjectId(o);
        static float[] V(Vector3 p) => new[] { p.x, p.y, p.z };
        static float[] Q(Quaternion q) => new[] { q.x, q.y, q.z, q.w };
        static Map Box(Bounds b) => new Map { ["center"] = V(b.center), ["size"] = V(b.size) };
        static Map Pose(Transform t) => new Map { ["parentId"] = Id(t.parent), ["position"] = V(t.localPosition),
            ["rotation"] = Q(t.localRotation), ["scale"] = V(t.localScale) };
        static string PathOf(Transform t, Transform root) => t == root ? "." : AnimationUtility.CalculateTransformPath(t, root);

        static Map Paths(Map args, string name)
        {
            if (!args.TryGetValue(name, out var raw)) return new Map();
            if (!(raw is Map m) || m.Count > 512 || m.Any(k => string.IsNullOrEmpty(k.Key) || !(k.Value is string s) || string.IsNullOrEmpty(s)))
                throw new ArgumentException(name + " must map up to 512 nonempty paths to nonempty paths.");
            return m;
        }

        // Transform.Find chooses the first duplicate sibling. A migration must never guess.
        sealed class Hierarchy
        {
            internal readonly Transform Root;
            readonly ILookup<string, Transform> paths, names;
            internal Hierarchy(Transform root)
            {
                Root = root;
                var nodes = root.GetComponentsInChildren<Transform>(true);
                paths = nodes.ToLookup(t => PathOf(t, root), StringComparer.Ordinal);
                names = nodes.ToLookup(t => t.name, StringComparer.Ordinal);
            }
            internal Transform Find(string path) => Unique(paths[path]);
            internal Transform Match(Transform other, Hierarchy source, Map overrides)
            {
                if (other == null || !other.IsChildOf(source.Root)) return null;
                var path = PathOf(other, source.Root);
                if (overrides.TryGetValue(path, out var mapped)) return Find((string)mapped);
                return paths.Contains(path) ? Find(path) : Unique(names[other.name]);
            }
            static Transform Unique(IEnumerable<Transform> items)
            {
                var pair = items.Take(2).ToArray();
                return pair.Length == 1 ? pair[0] : null;
            }
        }

        sealed class Swap
        {
            internal Renderer Target;
            internal Mesh Mesh;
            internal Material[] Materials;
            internal Transform[] Bones;
            internal Transform RootBone;
            internal Bounds LocalBounds;
            internal float[] Weights;
            internal Bounds BeforeWorld, ProposedWorld;
            internal void Apply()
            {
                Record(Target);
                if (Target is SkinnedMeshRenderer skin)
                {
                    skin.sharedMesh = Mesh;
                    skin.bones = Bones;
                    skin.rootBone = RootBone;
                    skin.localBounds = LocalBounds;
                    for (int i = 0; i < Weights.Length; ++i) skin.SetBlendShapeWeight(i, Weights[i]);
                }
                else
                {
                    var filter = Target.GetComponent<MeshFilter>();
                    Record(filter);
                    filter.sharedMesh = Mesh;
                    Store(filter);
                }
                Target.sharedMaterials = Materials;
                Store(Target);
            }
        }

        static void Record(Object o) => Undo.RegisterCompleteObjectUndo(o, UndoName);
        static void Store(Object o)
        {
            if (PrefabUtility.IsPartOfPrefabInstance(o)) PrefabUtility.RecordPrefabInstancePropertyModifications(o);
        }
        static Mesh MeshOf(Renderer r) => r is SkinnedMeshRenderer skin ? skin.sharedMesh : r.GetComponent<MeshFilter>()?.sharedMesh;

        sealed class Plan
        {
            internal readonly Map Report = new Map();
            internal readonly List<string> Problems = new List<string>();
            readonly List<string> warnings = new List<string>();
            readonly List<Swap> swaps = new List<Swap>();
            readonly List<(Transform attachment, Transform parent, Transform socket)> attachments = new List<(Transform, Transform, Transform)>();
            readonly Hierarchy source, target;
            readonly Map boneMap;
            readonly List<Map> pairs = new List<Map>();
            readonly HashSet<Transform> protectedTransforms = new HashSet<Transform>();
            readonly PhysicsScene world;
            readonly int? environmentMask;
            readonly Collider[] overlaps = new Collider[64];
            readonly RaycastHit[] groundHits = new RaycastHit[64];
            Collider fit;
            Bounds fitBounds;

            internal Plan(GameObject scene, GameObject donor, Map args)
            {
                target = new Hierarchy(scene.transform);
                source = new Hierarchy(donor.transform);
                world = scene.scene.GetPhysicsScene();
                if (args.ContainsKey("environmentMask"))
                {
                    environmentMask = SceneAuthoringPlan.Integer(args, "environmentMask", 0, int.MinValue, int.MaxValue);
                    Report["environmentMask"] = environmentMask;
                    Physics.SyncTransforms();
                }
                boneMap = Paths(args, "boneMap");
                var rendererMap = Paths(args, "rendererMap");
                string materials = ToolRegistry.GetString(args, "materials", "keep");
                if (materials != "keep" && materials != "source") throw new ArgumentException("materials must be keep or source.");
                Report["target"] = ToolRegistry.GetGameObjectPath(scene);
                Report["targetId"] = Id(scene);
                Report["materials"] = materials;
                Report["renderers"] = pairs;
                Report["warnings"] = warnings;
                var incoming = Renderers(donor);
                var existing = Renderers(scene);
                if (incoming.Length == 0 || incoming.Length > 64) Problems.Add("Donor must contain 1–64 mesh renderers.");
                foreach (var key in rendererMap.Keys)
                    if (!incoming.Any(r => PathOf(r.transform, source.Root) == key)) Problems.Add("Unknown donor rendererMap key: " + key);
                foreach (var mapping in boneMap)
                    if (source.Find(mapping.Key) == null || target.Find((string)mapping.Value) == null)
                        Problems.Add("Missing or ambiguous boneMap path: " + mapping.Key + " → " + mapping.Value);
                foreach (var r in existing)
                {
                    if (!(r is SkinnedMeshRenderer skin)) continue;
                    foreach (var bone in skin.bones) if (bone != null) protectedTransforms.Add(bone);
                    if (skin.rootBone != null) protectedTransforms.Add(skin.rootBone);
                }
                var used = new HashSet<Renderer>();
                foreach (var r in incoming.Take(64))
                {
                    var path = PathOf(r.transform, source.Root);
                    if (source.Find(path) != r.transform) { Problems.Add("Ambiguous donor renderer: " + path); continue; }
                    var mapped = rendererMap.TryGetValue(path, out var to) ? target.Find((string)to) :
                        incoming.Length == 1 && existing.Length == 1 ? existing[0].transform : target.Find(path);
                    var matches = existing.Where(x => x.transform == mapped && x.GetType() == r.GetType()).ToArray();
                    if (matches.Length != 1 || !used.Add(matches[0]))
                    { Problems.Add("Need one unused target renderer of matching type for " + path + "."); continue; }
                    Pair(r, matches[0], materials);
                }
                Report["retainedExtraRenderers"] = existing.Where(r => !used.Contains(r)).Select(r => PathOf(r.transform, target.Root)).ToArray();
                if (target.Root.GetComponentsInChildren<Animator>(true).Length > 0)
                    warnings.Add("The target Animator, avatar and controllers stay bound to the existing hierarchy. Verify animated poses in Play mode.");
                if (args.TryGetValue("attachments", out var raw)) Sockets(raw);
                if (args.TryGetValue("fitCollider", out var colliderPath))
                    PrepareCollider(colliderPath as string);
            }

            static Renderer[] Renderers(GameObject go) => go.GetComponentsInChildren<Renderer>(true)
                .Where(r => r is MeshRenderer || r is SkinnedMeshRenderer).ToArray();

            void Pair(Renderer donor, Renderer current, string materials)
            {
                var path = PathOf(current.transform, target.Root);
                var old = MeshOf(current);
                var mesh = MeshOf(donor);
                if (mesh == null || old == null) { Problems.Add(path + ": both renderers need a mesh."); return; }
                if (!EditorUtility.IsPersistent(mesh)) { Problems.Add(path + ": the donor mesh must be a saved asset."); return; }
                var swap = new Swap { Target = current, Mesh = mesh,
                    LocalBounds = donor is SkinnedMeshRenderer s ? s.localBounds : mesh.bounds,
                    Materials = materials == "keep" ? current.sharedMaterials : donor.sharedMaterials };
                swaps.Add(swap);
                protectedTransforms.Add(current.transform);
                if (mesh.subMeshCount == 0 || swap.Materials.Length != mesh.subMeshCount)
                    Problems.Add(path + ": selected material count must match the donor submesh count (" + mesh.subMeshCount + ").");
                if (swap.Materials.Any(m => m == null)) warnings.Add(path + ": selected material slots include an empty material.");
                if (current.isPartOfStaticBatch) Problems.Add(path + ": target is in a static batch.");
                var oldBounds = current is SkinnedMeshRenderer original ? original.localBounds : old.bounds;
                var oldWorld = TransformBounds(oldBounds, current.localToWorldMatrix);
                var newWorld = TransformBounds(swap.LocalBounds, current.localToWorldMatrix);
                swap.BeforeWorld = oldWorld;
                swap.ProposedWorld = newWorld;
                var floorDelta = newWorld.min.y - oldWorld.min.y;
                var row = new Map { ["sourcePath"] = PathOf(donor.transform, source.Root), ["targetPath"] = path,
                    ["rendererId"] = Id(current), ["meshFilterId"] = Id(current.GetComponent<MeshFilter>()),
                    ["oldMesh"] = old.name, ["oldMeshId"] = Id(old), ["newMesh"] = mesh.name, ["newMeshId"] = Id(mesh),
                    ["oldMaterials"] = current.sharedMaterials.Select(Id).ToArray(), ["newMaterials"] = swap.Materials.Select(Id).ToArray(),
                    ["beforeBounds"] = Box(oldWorld), ["proposedBounds"] = Box(newWorld), ["feetHeightDelta"] = floorDelta };
                if (Mathf.Abs(floorDelta) > .05f) warnings.Add(path + (floorDelta > 0 ? ": model bottom rises" : ": model bottom sinks") +
                    " by more than 5 cm. Inspect footing and clipping.");
                if (environmentMask.HasValue)
                {
                    row["beforeEnvironment"] = EnvironmentAt(oldWorld);
                    row["proposedEnvironment"] = EnvironmentAt(newWorld);
                }
                pairs.Add(row);
                if (donor is SkinnedMeshRenderer donorSkin && current is SkinnedMeshRenderer sceneSkin)
                    Skeleton(donorSkin, sceneSkin, swap, row, path);
            }

            void Skeleton(SkinnedMeshRenderer donor, SkinnedMeshRenderer current, Swap swap, Map row, string path)
            {
                var bones = donor.bones;
                var poses = swap.Mesh.bindposes;
                if (bones.Length > 512 || poses.Length != bones.Length)
                { Problems.Add(path + ": need at most 512 donor bones and a bind pose for each."); return; }
                var oldBones = current.bones;
                var oldPoses = current.sharedMesh.bindposes;
                swap.Bones = new Transform[bones.Length];
                var mapped = new HashSet<Transform>();
                var evidence = new List<Map>();
                for (int i = 0; i < bones.Length; ++i)
                {
                    var from = bones[i];
                    var to = target.Match(from, source, boneMap);
                    if (to == null || !mapped.Add(to))
                    { Problems.Add(path + ": missing, ambiguous or reused target for bone " + (from ? from.name : "#" + i) + "."); continue; }
                    protectedTransforms.Add(to);
                    swap.Bones[i] = to;
                    var index = Array.IndexOf(oldBones, to);
                    var rest = index >= 0 && index < oldPoses.Length ? oldPoses[index] : to.worldToLocalMatrix * current.localToWorldMatrix;
                    float difference = 0;
                    for (int j = 0; j < 16; ++j) difference = Mathf.Max(difference, Mathf.Abs(rest[j] - poses[i][j]));
                    evidence.Add(new Map { ["source"] = PathOf(from, source.Root), ["target"] = PathOf(to, target.Root),
                        ["targetId"] = Id(to), ["bindPoseMaxDelta"] = difference });
                    if (!(difference <= 0.01f)) Problems.Add(path + ": incompatible bind pose for " + from.name + ".");
                }
                row["bones"] = evidence;
                row["oldBones"] = oldBones.Select(Id).ToArray();
                swap.RootBone = target.Match(donor.rootBone, source, boneMap);
                if (donor.rootBone != null && swap.RootBone == null) Problems.Add(path + ": donor root bone has no unique target.");
                if (swap.RootBone != null) protectedTransforms.Add(swap.RootBone);
                row["oldRootBoneId"] = Id(current.rootBone);
                row["newRootBoneId"] = Id(swap.RootBone);
                var old = current.sharedMesh;
                swap.Weights = Enumerable.Range(0, swap.Mesh.blendShapeCount).Select(donor.GetBlendShapeWeight).ToArray();
                for (int i = 0; i < old.blendShapeCount; ++i)
                {
                    var name = old.GetBlendShapeName(i);
                    var newIndex = swap.Mesh.GetBlendShapeIndex(name);
                    if (newIndex < 0) Problems.Add(path + ": donor is missing target blend shape " + name + ".");
                    else swap.Weights[newIndex] = current.GetBlendShapeWeight(i);
                }
                row["blendShapeWeights"] = swap.Weights;
            }

            void Sockets(object raw)
            {
                if (!(raw is List<object> list) || list.Count > 32) throw new ArgumentException("attachments must contain up to 32 pairs.");
                var rows = new List<Map>();
                Report["attachments"] = rows;
                foreach (var item in list)
                {
                    if (!(item is Map m) || m.Count != 2 || !m.TryGetValue("targetPath", out var a) || !(a is string path) ||
                        !m.TryGetValue("sourceSocket", out var s) || !(s is string socketPath))
                        throw new ArgumentException("Each attachment requires targetPath and sourceSocket.");
                    var attachment = target.Find(path);
                    var socket = source.Find(socketPath);
                    var parent = socket != null ? target.Match(socket.parent, source, boneMap) : null;
                    if (attachment == null || attachment == target.Root || parent == null || parent.IsChildOf(attachment) ||
                        protectedTransforms.Any(t => t.IsChildOf(attachment)) ||
                        attachments.Any(p => attachment.IsChildOf(p.attachment) || p.attachment.IsChildOf(attachment) ||
                            parent.IsChildOf(p.attachment) || p.parent.IsChildOf(attachment)))
                    { Problems.Add("Missing, ambiguous, overlapping or rig-owning attachment/socket: " + path + " → " + socketPath); continue; }
                    if (parent != attachment.parent && PrefabUtility.IsPartOfPrefabInstance(attachment) &&
                        !PrefabUtility.IsAddedGameObjectOverride(attachment.gameObject) && !PrefabUtility.IsAnyPrefabInstanceRoot(attachment.gameObject))
                    { Problems.Add("Cannot reparent inherited prefab child " + path + "."); continue; }
                    attachments.Add((attachment, parent, socket));
                    var destination = parent.TransformPoint(socket.localPosition);
                    var delta = Vector3.Distance(attachment.position, destination);
                    var row = new Map { ["attachment"] = path, ["id"] = Id(attachment), ["socket"] = socketPath,
                        ["before"] = Pose(attachment), ["proposedLocalPose"] = Pose(socket), ["targetParent"] = PathOf(parent, target.Root),
                        ["targetParentId"] = Id(parent), ["worldTravel"] = delta };
                    EquipmentBounds(attachment, parent, socket, row);
                    rows.Add(row);
                    if (delta > .25f) warnings.Add(path + ": equipment travels over 25 cm to the proposed socket. Inspect alignment.");
                }
            }

            void EquipmentBounds(Transform attachment, Transform parent, Transform socket, Map row)
            {
                var renderers = attachment.GetComponentsInChildren<Renderer>(true);
                row["equipmentRendererCount"] = renderers.Length;
                if (renderers.Length == 0) return;
                if (renderers.Length > 64) { row["equipmentBoundsStatus"] = "renderer_budget_exceeded"; return; }
                var change = parent.localToWorldMatrix * Matrix4x4.TRS(socket.localPosition, socket.localRotation, socket.localScale) *
                    attachment.worldToLocalMatrix;
                var before = renderers[0].bounds;
                var next = TransformBounds(renderers[0].localBounds, change * renderers[0].localToWorldMatrix);
                foreach (var r in renderers.Skip(1))
                {
                    before.Encapsulate(r.bounds);
                    next.Encapsulate(TransformBounds(r.localBounds, change * r.localToWorldMatrix));
                }
                row["beforeBounds"] = Box(before);
                row["proposedBounds"] = Box(next);
                // Joined renderer AABBs are deliberately a broad-phase lead, including
                // expected contact between a held item and the character's hand.
                row["beforeBodyBoundsOverlaps"] = swaps.Where(s => InteriorOverlap(before, s.BeforeWorld))
                    .Select(s => PathOf(s.Target.transform, target.Root)).ToArray();
                row["proposedBodyBoundsOverlaps"] = swaps.Where(s => InteriorOverlap(next, s.ProposedWorld))
                    .Select(s => PathOf(s.Target.transform, target.Root)).ToArray();
                if (environmentMask.HasValue)
                {
                    row["beforeEnvironment"] = EnvironmentAt(before);
                    row["proposedEnvironment"] = EnvironmentAt(next);
                }
            }
            static bool InteriorOverlap(Bounds a, Bounds b)
            {
                var extent = Vector3.Min(a.max, b.max) - Vector3.Max(a.min, b.min);
                return extent.x > .002f && extent.y > .002f && extent.z > .002f;
            }
            Map EnvironmentAt(Bounds b)
            {
                // Inset the world-space box two millimeters to avoid reporting flush floor contact.
                var half = Vector3.Max(b.extents - Vector3.one * .002f, Vector3.one * .0001f);
                var count = world.OverlapBox(b.center, half, overlaps, Quaternion.identity, environmentMask.Value, QueryTriggerInteraction.Ignore);
                var colliders = overlaps.Take(count).Where(c => !c.transform.IsChildOf(target.Root)).OrderBy(Id, StringComparer.Ordinal).ToArray();
                var result = new Map { ["boundsOverlaps"] = colliders.Select(c => new Map { ["id"] = Id(c),
                    ["path"] = ToolRegistry.GetGameObjectPath(c.gameObject) }).ToArray(), ["overlapQuerySaturated"] = count == overlaps.Length };
                var bottom = new Vector3(b.center.x, b.min.y, b.center.z);
                var hitCount = world.Raycast(bottom + Vector3.up * .101f, Vector3.down, groundHits, 2.101f, environmentMask.Value, QueryTriggerInteraction.Ignore);
                var hit = groundHits.Take(hitCount).Where(h => h.collider != null && !h.collider.transform.IsChildOf(target.Root) && h.normal.y > .25f)
                    .OrderBy(h => h.distance).ThenBy(h => Id(h.collider), StringComparer.Ordinal).FirstOrDefault();
                result["groundProbeSaturated"] = hitCount == groundHits.Length;
                if (hit.collider == null)
                {
                    result["bottomSupport"] = "no_surface_in_probe";
                    return result;
                }
                var gap = bottom.y - hit.point.y;
                result["bottomGap"] = gap;
                result["bottomSupport"] = gap > .05f ? "above_ground" : gap < -.02f ? "below_surface" : "near_surface";
                result["supportCollider"] = ToolRegistry.GetGameObjectPath(hit.collider.gameObject);
                return result;
            }

            void PrepareCollider(string path)
            {
                if (string.IsNullOrEmpty(path)) throw new ArgumentException("fitCollider must name a target path (use . for the root).");
                var node = target.Find(path);
                var colliders = node == null ? Array.Empty<Collider>() : node.GetComponents<Collider>();
                if (colliders.Length != 1 || !(colliders[0] is BoxCollider || colliders[0] is SphereCollider || colliders[0] is CapsuleCollider))
                { Problems.Add("fitCollider must select exactly one box, sphere or capsule collider."); return; }
                if (attachments.Any(a => node.IsChildOf(a.attachment)))
                { Problems.Add("fitCollider cannot travel with a migrated attachment."); return; }
                fit = colliders[0];
                if (swaps.Count == 0) return;
                bool first = true;
                foreach (var pair in swaps)
                {
                    var b = TransformBounds(pair.LocalBounds, node.worldToLocalMatrix * pair.Target.localToWorldMatrix);
                    if (first) { fitBounds = b; first = false; } else fitBounds.Encapsulate(b);
                }
                Report["collider"] = new Map { ["path"] = path, ["id"] = Id(fit), ["type"] = fit.GetType().Name,
                    ["before"] = ColliderState(), ["proposed"] = ColliderState(true) };
            }

            Map ColliderState(bool proposed = false)
            {
                if (fit is BoxCollider b) return Box(proposed ? fitBounds : new Bounds(b.center, b.size));
                if (fit is SphereCollider sphere) return new Map { ["center"] = V(proposed ? fitBounds.center : sphere.center),
                    ["radius"] = proposed ? fitBounds.extents.magnitude : sphere.radius };
                var c = (CapsuleCollider)fit;
                var e = fitBounds.extents;
                var radius = Mathf.Max(e[(c.direction + 1) % 3], e[(c.direction + 2) % 3]);
                return new Map { ["center"] = V(proposed ? fitBounds.center : c.center), ["direction"] = c.direction,
                    ["radius"] = proposed ? radius : c.radius, ["height"] = proposed ? 2 * Mathf.Max(e[c.direction], radius) : c.height };
            }

            void FitCollider()
            {
                Record(fit);
                if (fit is BoxCollider box) { box.center = fitBounds.center; box.size = fitBounds.size; }
                else if (fit is SphereCollider sphere) { sphere.center = fitBounds.center; sphere.radius = fitBounds.extents.magnitude; }
                else if (fit is CapsuleCollider capsule)
                {
                    var dimensions = ColliderState(true);
                    capsule.center = fitBounds.center;
                    capsule.radius = (float)dimensions["radius"];
                    capsule.height = (float)dimensions["height"];
                }
                Store(fit);
            }

            internal Map Apply(bool capture)
            {
                var beforeCapture = capture ? Capture() : null;
                SceneAuthoringPlan.WithUndo(UndoName, () =>
                {
                    foreach (var swap in swaps) swap.Apply();
                    foreach (var (attachment, parent, socket) in attachments)
                    {
                        if (parent != attachment.parent) Undo.SetTransformParent(attachment, parent, UndoName);
                        Record(attachment);
                        attachment.localPosition = socket.localPosition;
                        attachment.localRotation = socket.localRotation;
                        attachment.localScale = socket.localScale;
                        Store(attachment);
                    }
                    if (fit != null) FitCollider();
                    EditorSceneManager.MarkSceneDirty(target.Root.gameObject.scene);
                });
                Report["applied"] = true;
                Report["undoName"] = UndoName;
                Report["after"] = swaps.Select(s => new Map { ["rendererId"] = Id(s.Target), ["meshId"] = Id(MeshOf(s.Target)),
                    ["worldBounds"] = Box(s.Target.bounds), ["materials"] = s.Target.sharedMaterials.Select(Id).ToArray() }).ToArray();
                if (capture) PackCapturePair(Report, beforeCapture, Capture());
                return Report;
            }

            Map Capture()
            {
                try { return (Map)ViewTools.CaptureMultiAngle(new Map { ["instanceIds"] = new List<object> { Id(target.Root.gameObject) },
                    ["isolated"] = true, ["width"] = 256, ["height"] = 256,
                    ["azimuths"] = new List<object> { 30 }, ["elevations"] = new List<object> { 12 } }); }
                catch (Exception ex) { return ToolError.Make("CAPTURE_UNAVAILABLE", ex.Message); }
            }
        }

        internal static void PackCapturePair(Map result, Map before, Map after)
        {
            // Return a normal MCP image block. Keeping the two PNGs inside the text
            // receipt would spend the text budget on base64 and hide the comparison.
            bool a = before.TryGetValue("image", out var left) && left is string;
            bool b = after.TryGetValue("image", out var right) && right is string;
            before.Remove("image"); after.Remove("image");
            result["beforeCapture"] = before;
            result["afterCapture"] = after;
            if (!a && !b) return;
            if (!a || !b)
            {
                var meta = a ? before : after;
                result["image"] = a ? left : right;
                result["width"] = meta["width"];
                result["height"] = meta["height"];
                result["format"] = "png"; result["encoding"] = "base64";
                result["captureLayout"] = a ? "before only" : "after only";
                return;
            }
            Texture2D first = null, second = null, sheet = null;
            try
            {
                first = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                second = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (!first.LoadImage(Convert.FromBase64String((string)left)) || !second.LoadImage(Convert.FromBase64String((string)right)) ||
                    first.width != second.width || first.height != second.height)
                    throw new ArgumentException("Could not decode two equal-sized capture frames.");
                var p = first.GetPixels32();
                var q = second.GetPixels32();
                sheet = new Texture2D(first.width * 2, first.height, TextureFormat.RGBA32, false);
                sheet.SetPixels32(0, 0, first.width, first.height, p);
                sheet.SetPixels32(first.width, 0, first.width, first.height, q);
                sheet.Apply();
                foreach (var kv in CaptureCore.EncodeResult(sheet, null, true, 0)) result[kv.Key] = kv.Value;
                result["captureLayout"] = "left before, right after; each view frames its own visible bounds";
                result["visualDifference"] = VisualDiff.MetricsToDict(VisualDiff.Compare(p, q, first.width, first.height));
            }
            catch (Exception ex) { result["captureComparisonError"] = ex.Message; }
            finally
            {
                if (first != null) Object.DestroyImmediate(first);
                if (second != null) Object.DestroyImmediate(second);
                if (sheet != null) Object.DestroyImmediate(sheet);
            }
        }

        static Bounds TransformBounds(Bounds b, Matrix4x4 matrix)
        {
            var e = b.extents;
            var result = new Bounds(matrix.MultiplyPoint3x4(b.center), Vector3.zero);
            for (int i = 0; i < 8; ++i)
                result.Encapsulate(matrix.MultiplyPoint3x4(b.center + new Vector3(
                    (i & 1) == 0 ? -e.x : e.x, (i & 2) == 0 ? -e.y : e.y, (i & 4) == 0 ? -e.z : e.z)));
            return result;
        }
    }
}
#endif
