#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class EnvironmentKitTools
    {
        private const string UndoName = "Apply environment kit";
        private const int MaxStoredPlacements = 256;
        private const int MaxStoredSources = 8;
        private static readonly Regex IdPattern = new Regex(@"\A[a-z][a-z0-9_-]{0,31}\z", RegexOptions.CultureInvariant);
        private static readonly Regex GuidPattern = new Regex(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        [MCPTool("environment_kit", Description = "Preview and apply reusable prefab placements and environment variants without changing asset files.",
            Details = "Use approved prefab source IDs, area-relative anchor paths and optional per-variant source and transform overrides. Apply repeats the reviewed parameters with expectedPlanHash. Protected placements retain manual changes and locked subtrees. set_lock controls a scene area's hierarchy lock.",
            Tags = new[] { "level-design", "prefabs", "authoring" })]
        [MCPParam("action", EnumValues = new[] { "preview", "apply", "set_lock" }, Description = "Default preview.")]
        [MCPParam("target", Required = true, JsonSchema = ReflectionTools.TargetSchema, Description = "Scene GameObject for the area.")]
        [MCPParam("manifestPath", Description = "Reusable .json TextAsset with kitId, sources and placements, instead of inline kit data.")]
        [MCPParam("kitId", Description = "Stable lowercase kit identifier within the area.")]
        [MCPParam("variant", Description = "Variant key. Default day. Placements without the key use their base values.")]
        [MCPParam("sources", Type = "array", ItemType = "object", Description = "Approved {id, assetPath?, assetGuid?} prefab sources. Pass either path or GUID, or both to verify identity.")]
        [MCPParam("placements", Type = "array", ItemType = "object", Description = "Placements {id, sourceId, anchorPath?, localPosition?, localEulerAngles?, localScale?, variants?}. Each variant may override sourceId, anchorPath and transform fields.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview only.")]
        [MCPParam("expectedPlanHash", Description = "For a changing apply, the planHash from a preview using the same parameters.")]
        [MCPParam("locked", Type = "boolean", Description = "set_lock: true to protect this hierarchy, false to unlock it.")]
        internal static object Run(Map args)
        {
            if (!SceneAuthoringPlan.Stable || PrefabStageUtility.GetCurrentPrefabStage() != null)
                return ToolError.NotSupported("Environment kits require stable Edit mode outside Prefab Mode.");
            try
            {
                args.TryGetValue("target", out var handle);
                var target = SceneAuthoringPlan.SceneObject(handle);
                var area = target.GetComponent<EnvironmentKitArea>();
                string action = ToolRegistry.GetString(args, "action", "preview");
                if (action == "set_lock") return SetLock(args, target, area);
                if (action != "preview" && action != "apply") return ToolError.InvalidArgs("Use preview, apply or set_lock.");
                return Plan(args, target, area, action == "preview" || ToolRegistry.GetBool(args, "dryRun"));
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            catch (Exception e) { return ToolError.Make(ToolErrorCodes.ToolException, e.Message); }
        }

        private sealed class Source
        {
            public string Id, Guid, Path, DependencyHash;
            public GameObject Asset;
        }

        private sealed class Slot
        {
            public string Id, AnchorPath = "";
            public Source Source;
            public Transform Anchor;
            public Vector3 Position, Angles, Scale = Vector3.one;
            public Quaternion Rotation => Quaternion.Euler(Angles);
        }

        private sealed class Change
        {
            public Slot Slot;
            public EnvironmentKitPlacement Previous;
            public EnvironmentKitPrefab Current, Destination;
            public string Status;
            public bool Changes => Status == "create" || Status == "update";
        }

        private static Map Plan(Map args, GameObject target, EnvironmentKitArea area, bool preview)
        {
            string manifestPath = Text(args, "manifestPath", null);
            var definition = args;
            if (manifestPath != null)
            {
                if (args.ContainsKey("kitId") || args.ContainsKey("sources") || args.ContainsKey("placements") || !ValidAssetPath(manifestPath, ".json"))
                    throw new ArgumentException("Supply a project .json manifestPath or inline kitId, sources and placements.");
                var asset = AssetDatabase.LoadAssetAtPath<TextAsset>(manifestPath);
                if (!asset || asset.bytes.Length > 128 * 1024)
                    throw new ArgumentException("manifestPath must resolve to a JSON TextAsset of at most 128 KiB.");
                definition = SceneAuthoringPlan.Fields(MiniJSON.Deserialize(asset.text), "manifest", "kitId", "sources", "placements");
            }
            string kit = Id(definition, "kitId");
            string variant = Id(args, "variant", "day");
            var sources = ReadSources(definition);
            var slots = ReadSlots(definition, sources, target.transform, variant);
            var existing = area ? area.placements : new List<EnvironmentKitPlacement>();
            if (existing == null || existing.Count > MaxStoredPlacements || existing.Any(p => p == null) ||
                existing.GroupBy(p => (p.kitId, p.id)).Any(group => group.Count() > 1))
                throw new ArgumentException("The area's placement records are inconsistent.");
            if (slots.Any(slot => existing.Any(item => item.root && slot.Anchor.IsChildOf(item.root))))
                throw new ArgumentException("Select authored anchors outside generated placements.");
            var byId = existing.Where(p => p.kitId == kit).ToDictionary(p => p.id, StringComparer.Ordinal);
            var changes = slots.Select(slot => Inspect(target, slot, kit, byId.TryGetValue(slot.Id, out var item) ? item : null)).ToList();
            if (existing.Count + changes.Count(c => c.Status == "create") > MaxStoredPlacements)
                throw new ArgumentException($"An area can store at most {MaxStoredPlacements} placements. Select separate areas for additional placements.");
            var report = new Map {
                ["area"] = ToolRegistry.GetGameObjectPath(target), ["areaId"] = ToolRegistry.GetObjectId(target),
                ["scene"] = target.scene.path, ["sceneHandle"] = target.scene.handle, ["kitId"] = kit, ["variant"] = variant,
                ["placements"] = changes.Select(Describe).ToList(),
                ["retainedOmitted"] = byId.Keys.Except(slots.Select(slot => slot.Id), StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList(),
                ["changeCount"] = changes.Count(change => change.Changes),
            };
            if (manifestPath != null) report["manifestPath"] = manifestPath;
            string hash = SceneAuthoringPlan.Hash(report);
            report["planHash"] = hash;
            report["applied"] = false;
            if (preview || !changes.Any(c => c.Changes)) return report;
            if (ToolRegistry.GetString(args, "expectedPlanHash") != hash)
                return ToolError.Make("STALE_PLAN", "Preview this kit and supply the current planHash before applying changes.", extra: report);

            SceneAuthoringPlan.WithUndo(UndoName, () =>
            {
                if (!area) area = Undo.AddComponent<EnvironmentKitArea>(target);
                Undo.RegisterCompleteObjectUndo(area, UndoName);
                foreach (var change in changes.Where(c => c.Changes)) Apply(area, kit, change);
                PrefabUtility.RecordPrefabInstancePropertyModifications(area);
                EditorUtility.SetDirty(area);
                EditorSceneManager.MarkSceneDirty(target.scene);
            });
            report["applied"] = true;
            return report;
        }

        private static Map SetLock(Map args, GameObject target, EnvironmentKitArea area)
        {
            if (!args.TryGetValue("locked", out var value) || !(value is bool locked))
                return ToolError.InvalidArgs("set_lock requires locked as a boolean.");
            if (IsLocked(target.transform.parent))
                return ToolError.Make("AREA_LOCKED", "Unlock the parent area before changing this area's lock.");
            bool before = area && area.locked;
            var report = new Map { ["area"] = ToolRegistry.GetGameObjectPath(target), ["lockedBefore"] = before, ["locked"] = locked, ["applied"] = false };
            var preview = MutationGate.Check(args, "set_lock", "set the area hierarchy lock", false, () => report);
            if (preview != null || before == locked) return preview ?? report;
            SceneAuthoringPlan.WithUndo("Set environment kit lock", () =>
            {
                if (!area) area = Undo.AddComponent<EnvironmentKitArea>(target);
                Undo.RecordObject(area, "Set environment kit lock");
                area.locked = locked;
                PrefabUtility.RecordPrefabInstancePropertyModifications(area);
                EditorSceneManager.MarkSceneDirty(target.scene);
            });
            report["applied"] = true;
            return report;
        }

        private static Dictionary<string, Source> ReadSources(Map args)
        {
            var sources = new Dictionary<string, Source>(StringComparer.Ordinal);
            foreach (var raw in SceneAuthoringPlan.List(args, "sources", 1, 128))
            {
                var row = SceneAuthoringPlan.Fields(raw, "source", "id", "assetPath", "assetGuid");
                string id = Id(row, "id");
                string guid = Text(row, "assetGuid", null);
                string path = Text(row, "assetPath", null);
                if (guid != null && !GuidPattern.IsMatch(guid))
                    throw new ArgumentException($"Source {id} needs a valid Unity asset GUID.");
                if (path == null && guid != null) path = AssetDatabase.GUIDToAssetPath(guid);
                if (!ValidAssetPath(path, ".prefab"))
                    throw new ArgumentException($"Source {id} must reference a project or package .prefab asset.");
                string actualGuid = AssetDatabase.AssetPathToGUID(path);
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (!asset || !PrefabUtility.IsPartOfPrefabAsset(asset) || !AssetDatabase.IsMainAsset(asset) ||
                    string.IsNullOrEmpty(actualGuid) || (guid != null && !string.Equals(guid, actualGuid, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException($"Source {id} does not match the approved prefab asset.");
                if (sources.ContainsKey(id)) throw new ArgumentException("Source IDs must be unique.");
                sources.Add(id, new Source { Id = id, Guid = actualGuid, Path = path, Asset = asset,
                    DependencyHash = AssetDatabase.GetAssetDependencyHash(path).ToString() });
            }
            return sources;
        }

        private static bool ValidAssetPath(string path, string extension) =>
            path != null && (path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal)) &&
            path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) && !path.Contains("\\") &&
            path.Split('/').All(piece => piece != "." && piece != ".." && piece.Length > 0);

        private static List<Slot> ReadSlots(Map args, Dictionary<string, Source> sources, Transform area, string variant)
        {
            var result = new List<Slot>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in SceneAuthoringPlan.List(args, "placements", 1, 128))
            {
                var row = SceneAuthoringPlan.Fields(raw, "placement", "id", "sourceId", "anchorPath", "localPosition", "localEulerAngles", "localScale", "variants");
                string id = Id(row, "id");
                if (!ids.Add(id)) throw new ArgumentException("Placement IDs must be unique.");
                var baseSlot = ReadSlot(row, new Slot { Id = id }, sources);
                var chosen = baseSlot;
                if (row.TryGetValue("variants", out var rawVariants))
                {
                    if (!(rawVariants is Map variants) || variants.Count > 8)
                        throw new ArgumentException("Use an object with at most eight named variants per placement.");
                    foreach (var pair in variants)
                    {
                        if (!IdPattern.IsMatch(pair.Key)) throw new ArgumentException("Use an identifier for each variant name.");
                        var overrides = SceneAuthoringPlan.Fields(pair.Value, "variant", "sourceId", "anchorPath", "localPosition", "localEulerAngles", "localScale");
                        var candidate = ReadSlot(overrides, baseSlot, sources);
                        if (pair.Key == variant) chosen = candidate;
                    }
                }
                chosen.Anchor = Anchor(area, chosen.AnchorPath);
                result.Add(chosen);
            }
            return result.OrderBy(slot => slot.Id, StringComparer.Ordinal).ToList();
        }

        private static Slot ReadSlot(Map row, Slot baseline, Dictionary<string, Source> sources)
        {
            string source = Id(row, "sourceId", baseline.Source?.Id);
            if (!sources.TryGetValue(source, out var approved))
                throw new ArgumentException($"Placement {baseline.Id} references an unapproved source ID.");
            return new Slot {
                Id = baseline.Id, Source = approved, AnchorPath = Text(row, "anchorPath", baseline.AnchorPath),
                Position = Vector(row, "localPosition", baseline.Position, -100000, 100000),
                Angles = Vector(row, "localEulerAngles", baseline.Angles, -36000, 36000),
                Scale = Vector(row, "localScale", baseline.Scale, .001f, 1000),
            };
        }

        private static Change Inspect(GameObject target, Slot slot, string kit, EnvironmentKitPlacement previous)
        {
            var result = new Change { Slot = slot, Previous = previous };
            if (IsLocked(slot.Anchor) || (previous?.root && IsLocked(previous.root))) result.Status = "locked";
            else if (previous == null)
                result.Status = SceneAuthoringPlan.ChildNamed(target.scene, slot.Anchor, RootName(kit, slot.Id)) ? "nameConflict" : "create";
            else if (!previous.root) result.Status = "manuallyRemoved";
            else if (!previous.root.IsChildOf(target.transform) || previous.root.parent != previous.anchor || slot.Anchor.IsChildOf(previous.root) ||
                previous.root.name != RootName(kit, slot.Id) || !previous.root.gameObject.activeSelf ||
                !PoseMatches(previous.root, previous.position, previous.rotation, previous.scale))
                result.Status = "preservedTransform";
            else if (!TryResolveStoredPrefabs(previous, slot.Source.Guid, result))
                result.Status = "preservedPrefab";
            else if (previous.anchor == slot.Anchor && PoseMatches(previous.root, slot.Position, slot.Rotation, slot.Scale) &&
                result.Current == result.Destination)
                result.Status = "unchanged";
            else if (previous.root.GetComponents<Component>().Length != 1 ||
                previous.root.Cast<Transform>().Any(child => !previous.prefabs.Any(prefab => prefab.gate.transform == child)) ||
                previous.root.GetComponentsInChildren<EnvironmentKitArea>(true).Any(marker => marker.locked) ||
                HasOverrides(result.Current) || (result.Destination != null && HasOverrides(result.Destination)))
                result.Status = "preservedOverride";
            else if (result.Destination == null && previous.prefabs.Count == MaxStoredSources)
                result.Status = "sourceLimit";
            else if (previous.anchor != slot.Anchor && SceneAuthoringPlan.ChildNamed(target.scene, slot.Anchor, RootName(kit, slot.Id)))
                result.Status = "nameConflict";
            else result.Status = "update";
            return result;
        }

        private static bool TryResolveStoredPrefabs(EnvironmentKitPlacement previous, string guid, Change result)
        {
            if (previous.prefabs == null || previous.prefabs.Count > MaxStoredSources) return false;
            var guids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prefab in previous.prefabs)
            {
                if (prefab == null || !prefab.gate || !prefab.instance || !guids.Add(prefab.guid) ||
                    prefab.gate.transform.parent != previous.root || prefab.instance.transform.parent != prefab.gate.transform ||
                    prefab.gate.activeSelf != (prefab.guid == previous.activeGuid))
                    return false;
                string path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(prefab.instance);
                if (string.IsNullOrEmpty(path) || AssetDatabase.AssetPathToGUID(path) != prefab.guid)
                    return false;
                if (prefab.guid == previous.activeGuid) result.Current = prefab;
                if (prefab.guid == guid) result.Destination = prefab;
            }
            return result.Current != null;
        }

        private static bool HasOverrides(EnvironmentKitPrefab prefab) =>
            prefab.gate.GetComponents<Component>().Length != 1 || prefab.gate.transform.childCount != 1 ||
            !PoseMatches(prefab.gate.transform, Vector3.zero, Quaternion.identity, Vector3.one) ||
            !PoseMatches(prefab.instance.transform, prefab.position, prefab.rotation, prefab.scale) ||
            PrefabUtility.HasPrefabInstanceAnyOverrides(prefab.instance, false);

        private static Map Describe(Change change)
        {
            var slot = change.Slot;
            var previous = change.Previous;
            return new Map {
                ["id"] = slot.Id, ["status"] = change.Status, ["anchorPath"] = slot.AnchorPath,
                ["anchorId"] = ToolRegistry.GetObjectId(slot.Anchor.gameObject), ["anchorMatrix"] = Matrix(slot.Anchor.localToWorldMatrix),
                ["sourceId"] = slot.Source.Id, ["assetPath"] = slot.Source.Path, ["assetGuid"] = slot.Source.Guid, ["assetHash"] = slot.Source.DependencyHash,
                ["localPosition"] = Array(slot.Position), ["localEulerAngles"] = Array(slot.Angles), ["localScale"] = Array(slot.Scale),
                ["existingId"] = previous?.root ? ToolRegistry.GetObjectId(previous.root.gameObject) : null,
                ["existingGuid"] = previous?.activeGuid,
                ["existingInstanceId"] = change.Current?.instance ? ToolRegistry.GetObjectId(change.Current.instance) : null,
                ["approvedVariantInstanceId"] = change.Destination?.instance ? ToolRegistry.GetObjectId(change.Destination.instance) : null,
            };
        }

        private static void Apply(EnvironmentKitArea area, string kit, Change change)
        {
            var slot = change.Slot;
            var placement = change.Previous;
            if (placement == null)
            {
                var root = SceneAuthoringPlan.Create(RootName(kit, slot.Id), area.gameObject.scene, slot.Anchor, UndoName);
                placement = new EnvironmentKitPlacement { kitId = kit, id = slot.Id, root = root.transform };
                area.placements.Add(placement);
            }
            else if (placement.anchor != slot.Anchor) Undo.SetTransformParent(placement.root, slot.Anchor, UndoName);
            Undo.RecordObject(placement.root, UndoName);
            placement.root.localPosition = placement.position = slot.Position;
            placement.root.localRotation = placement.rotation = slot.Rotation;
            placement.root.localScale = placement.scale = slot.Scale;
            placement.anchor = slot.Anchor;
            if (change.Current != null && change.Current == change.Destination) return;

            var destination = change.Destination;
            if (destination == null)
            {
                var gate = SceneAuthoringPlan.Create(slot.Source.Asset.name, area.gameObject.scene, placement.root, UndoName);
                var instance = PrefabUtility.InstantiatePrefab(slot.Source.Asset, gate.transform) as GameObject;
                if (!instance) throw new InvalidOperationException($"Unity could not instantiate {slot.Source.Path}.");
                Undo.RegisterCreatedObjectUndo(instance, UndoName);
                destination = new EnvironmentKitPrefab { guid = slot.Source.Guid, gate = gate, instance = instance,
                    position = instance.transform.localPosition, rotation = instance.transform.localRotation, scale = instance.transform.localScale };
                placement.prefabs.Add(destination);
            }
            if (change.Current != null)
            {
                Undo.RecordObject(change.Current.gate, UndoName);
                change.Current.gate.SetActive(false);
            }
            Undo.RecordObject(destination.gate, UndoName);
            destination.gate.SetActive(true);
            placement.activeGuid = slot.Source.Guid;
        }

        private static bool IsLocked(Transform node)
        {
            for (; node; node = node.parent)
            {
                var marker = node.GetComponent<EnvironmentKitArea>();
                if (marker && marker.locked) return true;
            }
            return false;
        }

        private static Transform Anchor(Transform area, string path)
        {
            if (path.Length == 0) return area;
            string[] segments = path.Split('/');
            if (segments.Length > 16 || segments.Any(segment => segment == "." || segment == ".." || segment.Length == 0))
                throw new ArgumentException("anchorPath must be an unambiguous relative path below the area.");
            foreach (string segment in segments)
            {
                var matches = area.Cast<Transform>().Where(child => child.name == segment).Take(2).ToArray();
                if (matches.Length != 1) throw new ArgumentException($"Missing or ambiguous anchorPath {path}.");
                area = matches[0];
            }
            return area;
        }

        private static bool PoseMatches(Transform transform, Vector3 position, Quaternion rotation, Vector3 scale) =>
            transform.localPosition.Equals(position) && transform.localScale.Equals(scale) &&
            Quaternion.Angle(transform.localRotation, rotation) < .001f;

        private static string RootName(string kit, string slot) => $"{kit} · {slot}";
        private static float[] Array(Vector3 vector) => new[] { vector.x, vector.y, vector.z };
        private static float[] Matrix(Matrix4x4 matrix) => Enumerable.Range(0, 16).Select(index => matrix[index]).ToArray();

        private static string Id(Map args, string key, string fallback = null)
        {
            string value = Text(args, key, fallback);
            if (value == null || !IdPattern.IsMatch(value)) throw new ArgumentException($"{key} needs a lowercase identifier.");
            return value;
        }

        private static string Text(Map args, string key, string fallback)
        {
            if (!args.TryGetValue(key, out var raw)) return fallback;
            if (!(raw is string value) || value.Length > 512 || value.Any(char.IsControl))
                throw new ArgumentException($"{key} needs a string of at most 512 characters.");
            return value;
        }

        private static Vector3 Vector(Map args, string key, Vector3 fallback, float min, float max)
        {
            if (!args.ContainsKey(key)) return fallback;
            var values = SceneAuthoringPlan.List(args, key, 3, 3);
            float Read(int i)
            {
                var value = values[i];
                if (value is string || !SerializedEdit.TryDouble(value, out var number) || !(number >= min && number <= max))
                    throw new ArgumentException($"{key} needs three numbers in [{min}, {max}].");
                return (float)number;
            }
            return new Vector3(Read(0), Read(1), Read(2));
        }
    }
}
#endif
