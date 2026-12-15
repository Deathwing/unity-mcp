#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using A = UnityMCP.GraphAuthoringApi;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static class AnimationRetargetTools
    {
        [MCPTool("retarget_animation", Tags = new[] { "animation" }, StrictParameters = true,
            Description = "Retarget generic clips with optional rest pose and foot contact correction.",
            Details = "Edit Mode only. Preview exact or explicitly mapped paths, then apply with expectedPlanHash. Pass sourceRig to convert Transform motion between the current rest poses. For humanoid baking use manage_animation_import. See docs/animation-retarget.md.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "preview", "apply" })]
        [MCPParam("assetPath", Required = true, Description = "Source .anim or imported model path or GUID.")]
        [MCPParam("clipName", Description = "Exact source clip name for multi-clip models.")]
        [MCPParam("target", Required = true, JsonSchema = ReflectionTools.TargetSchema, Description = "Destination rig root GameObject handle, prefab or model asset path.")]
        [MCPParam("outputPath", Required = true, Description = "New .anim under the authoring root. Never overwrites.")]
        [MCPParam("mappings", Type = "array", ItemType = "object", Description = "Up to 512 exact {from,to} relative path pairs. Empty string means root. No prefix substitution.")]
        [MCPParam("matchByName", Type = "boolean", Description = "Try unique leaf names for missing paths. Default false.")]
        [MCPParam("sourceRig", JsonSchema = ReflectionTools.TargetSchema, Description = "Source rest root. Enables sampled pose conversion.")]
        [MCPParam("poseSpace", EnumValues = new[] { "world", "local" }, Description = "World rotation deltas (default) or local bone deltas.")]
        [MCPParam("sampleRate", Type = "number", Description = "1–120 Hz plus original keys. Default clip frame rate.")]
        [MCPParam("positionScale", Type = "number", Description = "Override automatic rest length ratios with one translation multiplier.")]
        [MCPParam("contacts", Type = "object", Description = "Foot locking with sourceRig. Optional feet:[{from,to,pole}], sourceGround, targetGround or surface:{target,align,offset,maxSlope,probe,motion:{keys|assetPath}}, height, maxSpeed, minSeconds, blendSeconds, maxCorrection.")]
        [MCPParam("expectedPlanHash", Description = "Pass the compatible preview's planHash to apply.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Always preview, even for apply.")]
        internal static object Run(Map args)
        {
            try
            {
                A.Require(!EditorApplication.isPlayingOrWillChangePlaymode, "Retarget in Edit Mode.");
                string action = A.Str(args, "action");
                A.Require(action == "preview" || action == "apply", "Use preview or apply.");
                if (!AuthoringAssets.TryResolveNewAssetPath(A.Str(args, "outputPath"), ".anim", "outputPath",
                    out var path, out var error)) return error;
                if (Occupied(path)) return ToolError.Make("DESTINATION_EXISTS", "Choose an unused .anim path without an existing meta file.");
                var clip = AnimationImportTools.ResolveClip(A.Str(args, "assetPath"), A.Str(args, "clipName"));
                if (clip.humanMotion) return ToolError.NotSupported("Use manage_animation_import bake_clip for humanoid motion.");
                bool convert = args.ContainsKey("sourceRig");
                var rig = convert ? PoseRoot(args, "target") : ToolRegistry.FindGameObject(args);
                A.Require(rig != null, "Select a destination rig root with target.");
                A.Require(convert || !args.Keys.Any(k => k == "poseSpace" || k == "sampleRate" || k == "positionScale" || k == "contacts"),
                    "Pass sourceRig to convert poses.");
                var report = Plan(clip, rig, path, args, out var paths);
                AnimationPoseConversion pose = null;
                if (convert && (bool)report["compatible"])
                {
                    var source = PoseRoot(args, "sourceRig");
                    pose = AnimationPoseConversion.Prepare(clip, source, rig, paths, args);
                    report["pose"] = pose.Report;
                    report["planHash"] = SceneAuthoringPlan.Hash(report);
                }
                if (action == "preview" || ToolRegistry.GetBool(args, "dryRun")) return report;
                if (!(bool)report["compatible"])
                    return ToolError.Make("INCOMPATIBLE_BINDINGS", "Resolve the binding problems before applying.", extra: report);
                if (!Equals(A.Str(args, "expectedPlanHash"), report["planHash"]))
                    return ToolError.Make("STALE_PLAN", "Preview again and pass the current planHash.", extra: report);

                var result = Copy(clip, paths, Path.GetFileNameWithoutExtension(path), pose);
                try
                {
                    if (!AuthoringAssets.EnsureParentFolders(path, out var why)) throw new IOException(why);
                    if (Occupied(path)) return ToolError.Make("DESTINATION_EXISTS", "Destination became occupied.");
                    AssetDatabase.CreateAsset(result, path);
                    if (!AssetDatabase.Contains(result) || AssetDatabase.GetAssetPath(result) != path)
                        throw new IOException("Could not create " + path);
                    AssetDatabase.SaveAssetIfDirty(result);
                    report["created"] = path;
                    report["guid"] = AssetDatabase.AssetPathToGUID(path);
                    return report;
                }
                finally { if (!AssetDatabase.Contains(result)) Object.DestroyImmediate(result); }
            }
            catch (ArgumentException ex) { return ToolError.InvalidArgs(ex.Message); }
            catch (IOException ex) { return ToolError.Make("ASSET_WRITE_FAILED", ex.Message); }
        }

        internal static GameObject PoseRoot(Map args, string key)
        {
            A.Require(args.TryGetValue(key, out var raw) && raw != null, $"Select a rest rig with {key}.");
            var handle = ObjectRefResolver.ParseHandle(raw);
            if (handle.Kind == "name" || handle.Kind == "hierarchyPath")
            {
                var path = handle.HierarchyPath?.TrimStart('/');
                var roots = ScreenGeometry.FindAll<Transform>(includeInactive: true).Where(t =>
                    path == null ? t.name == handle.Name : ToolRegistry.GetGameObjectPath(t.gameObject) == path).Take(2).ToArray();
                A.Require(roots.Length == 1, $"Expected a unique {key}. Pass an instanceId or globalId.");
                return roots[0].gameObject;
            }
            var root = ToolRegistry.FindGameObject(new Map { ["target"] = raw });
            A.Require(root != null, $"Could not resolve {key} to a rig root.");
            return root;
        }

        static bool Occupied(string path) => AuthoringAssets.Exists(path) || Directory.Exists(path) ||
            File.Exists(path + ".meta") || !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));

        static string Relative(Map pair, string key)
        {
            A.Require(pair.TryGetValue(key, out var value) && value is string, $"Each mapping needs a string {key}.");
            string path = (string)value;
            A.Require(path.Length <= 1024 && !path.Contains("\\") && !path.Any(char.IsControl) &&
                (path.Length == 0 || !path.Split('/').Any(s => s == "" || s == "." || s == "..")),
                $"Use an exact relative {key} path, or an empty string for the root.");
            return path;
        }

        static string Leaf(string path) => path.Substring(path.LastIndexOf('/') + 1);

        internal static Map Plan(AnimationClip clip, GameObject rig, string path, Map args, out Dictionary<string, string> paths)
        {
            var floats = AnimationUtility.GetCurveBindings(clip);
            var objects = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            var bindings = floats.Concat(objects).ToArray();
            A.Require(bindings.Length > 0 && bindings.Length <= 4096, "Expected 1–4096 animation bindings.");
            var events = AnimationUtility.GetAnimationEvents(clip);
            A.Require(events.Length <= 1024, "At most 1024 animation events.");
            int keys = 0;
            foreach (var binding in floats)
            {
                keys += AnimationUtility.GetEditorCurve(clip, binding).length;
                A.Require(keys <= 200000, "At most 200000 keys.");
            }
            foreach (var binding in objects)
            {
                var curve = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                keys += curve.Length;
                A.Require(keys <= 200000, "At most 200000 keys.");
                A.Require(curve.All(k => !k.value || EditorUtility.IsPersistent(k.value)), "Curve references must be persistent assets.");
            }
            A.Require(events.All(e => !e.objectReferenceParameter || EditorUtility.IsPersistent(e.objectReferenceParameter)),
                "Event references must be persistent assets.");

            var bones = rig.GetComponentsInChildren<Transform>(true);
            A.Require(bones.Length <= 4096 && bones.All(b => b == rig.transform ||
                (!string.IsNullOrEmpty(b.name) && !b.name.Contains("/"))), "Use up to 4096 transforms with nonempty names without slashes.");
            var targets = bones.ToLookup(t => AnimationUtility.CalculateTransformPath(t, rig.transform), StringComparer.Ordinal);
            // A unique full string can still pass through identically named siblings.
            // Unity can stop at the first one and fail to reach the intended child.
            bool Ambiguous(string destination)
            {
                for (int end = destination.Length; end > 0; end = destination.LastIndexOf('/', end - 1))
                    if (targets[destination.Substring(0, end)].Count() != 1) return true;
                return false;
            }
            var names = targets.Where(g => g.Key.Length > 0).ToLookup(g => Leaf(g.Key), g => g.Key, StringComparer.Ordinal);
            var groups = bindings.GroupBy(b => b.path, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
            var sourcePaths = new HashSet<string>(groups.Select(g => g.Key), StringComparer.Ordinal);
            var sourceNames = sourcePaths.ToLookup(Leaf, StringComparer.Ordinal);
            var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
            if (args.ContainsKey("mappings"))
            {
                foreach (var item in SceneAuthoringPlan.List(args, "mappings", 0, 512))
                {
                    var pair = SceneAuthoringPlan.Fields(item, "mapping", "from", "to");
                    var from = Relative(pair, "from");
                    A.Require(sourcePaths.Contains(from) && !overrides.ContainsKey(from), "Each from must select one distinct animated source path.");
                    overrides.Add(from, Relative(pair, "to"));
                }
            }

            var mapped = new List<Map>();
            var problems = new List<Map>();
            var used = new HashSet<string>(StringComparer.Ordinal);
            paths = new Dictionary<string, string>(StringComparer.Ordinal);
            bool byName = ToolRegistry.GetBool(args, "matchByName");
            foreach (var group in groups)
            {
                string from = group.Key;
                bool specified = overrides.TryGetValue(from, out var to);
                if (!specified) to = from;
                string method = specified ? "explicit" : "exact";
                string issue = null;
                if (!specified && !targets.Contains(to) && byName && from.Length > 0)
                {
                    string leaf = Leaf(from);
                    if (names[leaf].Count() > 1 || sourceNames[leaf].Count() > 1) issue = "ambiguousName";
                    else if (names.Contains(leaf)) { to = names[leaf].Single(); method = "uniqueName"; }
                }
                if (issue == null)
                {
                    if (!targets.Contains(to)) issue = "unmapped";
                    else if (Ambiguous(to)) issue = "ambiguousPath";
                    else if (!used.Add(to)) issue = "destinationCollision";
                }
                if (issue != null)
                {
                    problems.Add(new Map { ["from"] = from, ["to"] = to, ["reason"] = issue, ["bindings"] = group.Count() });
                    continue;
                }

                var node = targets[to].Single();
                var available = AnimationUtility.GetAnimatableBindings(node.gameObject, rig)
                    .Select(b => (b.path, b.type, b.propertyName, b.isPPtrCurve)).ToHashSet();
                foreach (var binding in group)
                {
                    // Quaternion channels can be exposed as Euler angles by the inspector.
                    // The pose converter checks every Transform channel before baking.
                    if (args.ContainsKey("sourceRig") && binding.type == typeof(Transform)) continue;
                    var dest = binding;
                    dest.path = to;
                    var animated = dest.type == null ? null : AnimationUtility.GetAnimatedObject(rig, dest);
                    var owner = animated as GameObject ?? (animated as Component)?.gameObject;
                    if (owner != node.gameObject || !available.Contains((to, dest.type, dest.propertyName, dest.isPPtrCurve)))
                        issue = "missingComponentOrProperty";
                    else if (typeof(Component).IsAssignableFrom(dest.type) && node.GetComponents(dest.type).Length > 1)
                        issue = "ambiguousComponent";
                    else continue;
                    problems.Add(new Map { ["from"] = from, ["to"] = to, ["type"] = dest.type?.FullName,
                        ["property"] = dest.propertyName, ["reason"] = issue });
                }
                paths.Add(from, to);
                mapped.Add(new Map { ["from"] = from, ["to"] = to, ["via"] = method,
                    ["bindings"] = group.Count(), ["targetId"] = ToolRegistry.GetObjectId(node) });
            }
            var report = new Map {
                ["assetPath"] = AssetDatabase.GetAssetPath(clip), ["clipName"] = clip.name,
                ["target"] = ObjectRefResolver.Describe(rig), ["outputPath"] = path,
                ["floatCurves"] = floats.Length, ["objectCurves"] = objects.Length, ["events"] = events.Length,
                ["keys"] = keys, ["lengthSeconds"] = clip.length, ["frameRate"] = clip.frameRate,
                ["mappedPaths"] = mapped.Take(64).ToList(), ["omittedPaths"] = Math.Max(0, mapped.Count - 64),
                ["problems"] = problems.Take(64).ToList(), ["omittedProblems"] = Math.Max(0, problems.Count - 64),
                ["compatible"] = problems.Count == 0
            };
            if (problems.Count == 0)
            {
                var evidence = new Map {
                    ["report"] = report, ["allPaths"] = mapped, ["sourceId"] = ToolRegistry.GetObjectId(clip),
                    ["source"] = A.Hash(EditorJsonUtility.ToJson(clip)),
                    ["dependencies"] = AssetDatabase.GetAssetDependencyHash(AssetDatabase.GetAssetPath(clip)).ToString()
                };
                report["planHash"] = SceneAuthoringPlan.Hash(evidence);
            }
            return report;
        }

        // Read every curve from the original, so a swap A -> B and B -> A cannot
        // overwrite a source curve that has yet to be copied.
        internal static AnimationClip Copy(AnimationClip clip, Dictionary<string, string> paths, string name,
            AnimationPoseConversion pose = null)
        {
            EditorCurveBinding Remap(EditorCurveBinding b)
            {
                b.path = paths[b.path];
                return b;
            }
            var floats = AnimationUtility.GetCurveBindings(clip);
            var objects = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            var copy = Object.Instantiate(clip);
            try
            {
                copy.name = name;
                copy.hideFlags = HideFlags.None;
                copy.ClearCurves();
                if (pose != null) pose.Write(copy);
                else if (floats.Length > 0)
                    AnimationUtility.SetEditorCurves(copy, floats.Select(Remap).ToArray(),
                        floats.Select(b => AnimationUtility.GetEditorCurve(clip, b)).ToArray());
                if (objects.Length > 0)
                    AnimationUtility.SetObjectReferenceCurves(copy, objects.Select(Remap).ToArray(),
                        objects.Select(b => AnimationUtility.GetObjectReferenceCurve(clip, b)).ToArray());
                AnimationUtility.SetAnimationClipSettings(copy, AnimationUtility.GetAnimationClipSettings(clip));
                AnimationUtility.SetAnimationEvents(copy, AnimationUtility.GetAnimationEvents(clip));
                A.Require(AnimationUtility.GetCurveBindings(copy).Length == (pose?.CurveCount ?? floats.Length) &&
                    AnimationUtility.GetObjectReferenceCurveBindings(copy).Length == objects.Length &&
                    Mathf.Approximately(copy.length, clip.length), "Unity changed curve count or timing during conversion. No asset written.");
                return copy;
            }
            catch { Object.DestroyImmediate(copy); throw; }
        }
    }
}
#endif
