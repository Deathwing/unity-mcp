// PrefabContentOps — the declarative operation language of manage_prefab
// edit_contents / create_variant. Ops run in order against a prefab root that
// lives in an ISOLATED scene (PrefabUtility.LoadPrefabContents or a preview
// scene), so they use plain APIs — no Undo, no selection, nothing touches the
// user's open scenes. The first failing op stops the run; the caller then
// discards the contents without saving (all-or-nothing).
//
// Paths are relative to the prefab root ("" or "/" = root, "Body/Arm" = a
// grandchild); a leading root-name segment is tolerated. Inside these ops an
// object-reference value may also be {prefabPath:"Child/Path"} to point at an
// object of the same prefab (a Component field gets that object's component).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;

using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityMCP
{
    internal static class PrefabContentOps
    {
        public const int MaxOperations = 200;

        public static readonly string[] OpNames =
        {
            "set_properties", "add_component", "remove_component", "create_child", "delete",
            "rename", "set_active", "set_parent", "set_transform", "instantiate_prefab"
        };

        private static readonly string[] Primitives = { "Cube", "Sphere", "Capsule", "Cylinder", "Plane", "Quad" };

        /// <summary>Parse and shape-check the `operations` argument (null list → error).</summary>
        public static List<Dictionary<string, object>> Parse(object raw, bool required, out Dictionary<string, object> error)
        {
            error = null;
            var ops = new List<Dictionary<string, object>>();
            if (raw == null)
            {
                if (required) error = ToolError.InvalidArgs("operations is required: a non-empty array of {op, …} objects.");
                return ops;
            }
            if (!(raw is List<object> list))
            {
                error = ToolError.InvalidArgs("operations must be an array of {op, …} objects.");
                return ops;
            }
            if (required && list.Count == 0)
            {
                error = ToolError.InvalidArgs("operations must not be empty.");
                return ops;
            }
            if (list.Count > MaxOperations)
            {
                error = ToolError.InvalidArgs($"at most {MaxOperations} operations per call (got {list.Count}).");
                return ops;
            }
            var problems = new List<object>();
            for (var i = 0; i < list.Count; i++)
            {
                if (!(list[i] is Dictionary<string, object> op))
                {
                    problems.Add(Problem(i, null, "operation must be an object {op, …}"));
                    continue;
                }
                var name = OpName(op);
                if (string.IsNullOrEmpty(name))
                    problems.Add(Problem(i, null, "missing 'op' (one of: " + string.Join(", ", OpNames) + ")"));
                else if (!OpNames.Contains(name))
                {
                    var guess = StringSuggest.Closest(name, OpNames);
                    var p = Problem(i, name, $"unknown op '{name}'" + (guess != null ? $" (did you mean '{guess}'?)" : "") + "; ops: " + string.Join(", ", OpNames));
                    if (guess != null) p["didYouMean"] = guess;
                    problems.Add(p);
                }
                ops.Add(op);
            }
            if (problems.Count > 0)
                error = ToolError.InvalidArgs("Invalid operations: " + string.Join("; ", problems.OfType<Dictionary<string, object>>().Select(p => $"#{p["index"]}: {p["message"]}")), problems);
            return ops;
        }

        private static Dictionary<string, object> Problem(int index, string op, string message)
        {
            var d = new Dictionary<string, object> { { "index", index }, { "message", message } };
            if (op != null) d["op"] = op;
            return d;
        }

        private static string OpName(Dictionary<string, object> op) =>
            Str(op, "op") ?? Str(op, "action");

        /// <summary>
        /// Run every op against <paramref name="root"/>. Returns false at the
        /// first failure with <paramref name="failure"/> = that op's error
        /// envelope (+ failedOp index and op name). <paramref name="targetAssetPath"/>
        /// is the asset being written (nested-prefab cycle check).
        /// </summary>
        public static bool Run(GameObject root, List<Dictionary<string, object>> ops, string targetAssetPath,
            List<object> results, out Dictionary<string, object> failure)
        {
            failure = null;
            for (var i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                var name = OpName(op);
                Dictionary<string, object> result;
                Dictionary<string, object> error;
                try
                {
                    result = Apply(root, name, op, targetAssetPath, out error);
                }
                catch (Exception ex)
                {
                    result = null;
                    error = ToolError.Make(ToolErrorCodes.ToolException, ex.Message, null, false);
                }
                if (error != null || result == null)
                {
                    failure = error ?? ToolError.Make(ToolErrorCodes.ToolError, "operation returned no result");
                    failure["failedOp"] = i;
                    failure["op"] = name;
                    return false;
                }
                var shaped = new Dictionary<string, object> { { "index", i }, { "op", name } };
                foreach (var kv in result) shaped[kv.Key] = kv.Value;
                results.Add(shaped);
            }
            return true;
        }

        /// <summary>The tool-level error for a failed run: names the op, lists what had succeeded, says nothing was saved.</summary>
        public static Dictionary<string, object> RunFailure(Dictionary<string, object> failure, List<object> completed, string action, string assetPath)
        {
            var index = failure.TryGetValue("failedOp", out var fi) ? fi : -1;
            var op = failure.TryGetValue("op", out var fo) ? fo : "?";
            var message = failure.TryGetValue("error", out var fe) ? fe : "";
            var code = failure.TryGetValue("code", out var fc) && fc is string c ? c : ToolErrorCodes.ToolError;
            var extra = new Dictionary<string, object>
            {
                { "failedOp", index },
                { "op", op },
                { "opError", failure },
                { "completed", completed },
                { "saved", false },
                { "assetPath", assetPath }
            };
            var suggestion = failure.TryGetValue("suggestion", out var fs) && fs is string s ? s + " " : "";
            return ToolError.Make(code,
                $"{action}: operation #{index} ({op}) failed: {message} Nothing was saved.",
                suggestion + "Fix that operation and resend the whole list (dryRun:true validates without saving).",
                false, extra);
        }

        // ── Dispatch ─────────────────────────────────────────────────

        private static Dictionary<string, object> Apply(GameObject root, string name, Dictionary<string, object> op, string targetAssetPath, out Dictionary<string, object> error)
        {
            error = null;
            switch (name)
            {
                case "set_properties": return SetProperties(root, op, out error);
                case "add_component": return AddComponent(root, op, out error);
                case "remove_component": return RemoveComponent(root, op, out error);
                case "create_child": return CreateChild(root, op, out error);
                case "delete": return Delete(root, op, out error);
                case "rename": return Rename(root, op, out error);
                case "set_active": return SetActive(root, op, out error);
                case "set_parent": return SetParent(root, op, out error);
                case "set_transform": return SetTransform(root, op, out error);
                case "instantiate_prefab": return InstantiatePrefab(root, op, targetAssetPath, out error);
                default:
                    error = ToolError.InvalidArgs($"unknown op '{name}'");
                    return null;
            }
        }

        // ── Ops ──────────────────────────────────────────────────────

        private static Dictionary<string, object> SetProperties(GameObject root, Dictionary<string, object> op, out Dictionary<string, object> error)
        {
            var go = FindNode(root, Str(op, "path"), out error);
            if (go == null) return null;
            var component = Str(op, "component") ?? Str(op, "componentType");
            if (string.IsNullOrEmpty(component))
            {
                error = ToolError.InvalidArgs("set_properties needs 'component' (a component type name, or \"GameObject\" for the GameObject's own fields such as m_Layer).");
                return null;
            }
            var properties = op.TryGetValue("properties", out var raw) ? raw as Dictionary<string, object> : null;
            if (properties == null || properties.Count == 0)
            {
                error = ToolError.InvalidArgs("set_properties needs a non-empty 'properties' object.");
                return null;
            }
            var target = ResolveTarget(go, component, Int(op, "index", 0), out error);
            if (target == null) return null;
            var changes = ApplyProperties(root, target, properties, out error);
            if (changes == null) return null;
            return new Dictionary<string, object> { { "path", RelPath(root, go.transform) }, { "component", target.GetType().Name }, { "changes", changes } };
        }

        private static Dictionary<string, object> AddComponent(GameObject root, Dictionary<string, object> op, out Dictionary<string, object> error)
        {
            var go = FindNode(root, Str(op, "path"), out error);
            if (go == null) return null;
            var type = SerializedEdit.ResolveType(Str(op, "component") ?? Str(op, "componentType"), typeof(Component), out error);
            if (type == null) return null;
            if (typeof(Transform).IsAssignableFrom(type))
            {
                error = ToolError.InvalidArgs("Every GameObject already has a Transform; it cannot be added.");
                return null;
            }
            if (Attribute.IsDefined(type, typeof(DisallowMultipleComponent), true) && go.GetComponent(type) != null)
            {
                error = ToolError.InvalidArgs($"'{go.name}' already has a {type.Name} and the type disallows multiple instances.");
                return null;
            }
            var comp = go.AddComponent(type);
            if (comp == null)
            {
                error = ToolError.Make(ToolErrorCodes.ToolError, $"Unity refused to add {type.Name} to '{go.name}' (see the Console).");
                return null;
            }
            var result = new Dictionary<string, object> { { "path", RelPath(root, go.transform) }, { "component", type.FullName } };
            var properties = op.TryGetValue("properties", out var raw) ? raw as Dictionary<string, object> : null;
            if (properties != null && properties.Count > 0)
            {
                var changes = ApplyProperties(root, comp, properties, out error);
                if (changes == null) return null;
                result["changes"] = changes;
            }
            return result;
        }

        private static Dictionary<string, object> RemoveComponent(GameObject root, Dictionary<string, object> op, out Dictionary<string, object> error)
        {
            var go = FindNode(root, Str(op, "path"), out error);
            if (go == null) return null;
            var comp = SerializedEdit.FindComponent(go, Str(op, "component") ?? Str(op, "componentType"), Int(op, "index", 0), out error);
            if (comp == null) return null;
            if (comp is Transform)
            {
                error = ToolError.InvalidArgs("A Transform cannot be removed; use the delete op on the GameObject.");
                return null;
            }
            var dependents = SerializedEdit.DependentsOf(go, comp);
            if (dependents.Count > 0)
            {
                error = ToolError.InvalidArgs($"Cannot remove {comp.GetType().Name} from '{go.name}': required by {string.Join(", ", dependents)} ([RequireComponent]).",
                    suggestion: "Remove the dependent component(s) first (earlier in the same operations list).");
                return null;
            }
            var typeName = comp.GetType().Name;
            UnityEngine.Object.DestroyImmediate(comp);
            if (comp != null)
            {
                error = ToolError.Make(ToolErrorCodes.NotSupported, $"Unity refused to remove {typeName} from '{go.name}' (it may belong to a nested/base prefab instance).");
                return null;
            }
            return new Dictionary<string, object> { { "path", RelPath(root, go.transform) }, { "removed", typeName } };
        }

        private static Dictionary<string, object> CreateChild(GameObject root, Dictionary<string, object> op, out Dictionary<string, object> error)
        {
            var parent = FindNode(root, Str(op, "parentPath") ?? Str(op, "path"), out error);
            if (parent == null) return null;
            var name = Str(op, "name");
            if (string.IsNullOrEmpty(name))
            {
                error = ToolError.InvalidArgs("create_child needs 'name'.");
                return null;
            }
            var primitive = Str(op, "primitive") ?? Str(op, "primitiveType");
            PrimitiveType? pt = null;
            if (!string.IsNullOrEmpty(primitive) && !string.Equals(primitive, "empty", StringComparison.OrdinalIgnoreCase))
            {
                if (!Enum.TryParse<PrimitiveType>(primitive, true, out var parsed) || !Enum.IsDefined(typeof(PrimitiveType), parsed))
                {
                    error = ToolError.InvalidArgs($"unknown primitive '{primitive}'; use one of {string.Join(", ", Primitives)} (or omit for an empty GameObject).");
                    return null;
                }
                pt = parsed;
            }
            // Validate the transform values before creating anything.
            if (!TryReadTransform(op, parent.transform, null, out var pos, out var rot, out var scale, out error)) return null;

            var child = CreateInScene(parent.scene, name, pt);
            child.transform.SetParent(parent.transform, false);
            child.layer = parent.layer;
            if (pos.HasValue) child.transform.localPosition = pos.Value;
            if (rot.HasValue) child.transform.localRotation = rot.Value;
            if (scale.HasValue) child.transform.localScale = scale.Value;
            return new Dictionary<string, object>
            {
                { "path", RelPath(root, child.transform) },
                { "name", child.name },
                { "primitive", pt.HasValue ? pt.Value.ToString() : "empty" }
            };
        }

        /// <summary>
        /// A new GameObject in <paramref name="scene"/> (the isolated prefab
        /// scene). Unity can only create into the active scene, so it is created
        /// there and moved before anything observes it: measured on 2022.3 and
        /// 6000.x, create+move leaves the open scene clean (not dirty, no roots),
        /// whereas ObjectFactory.CreateGameObject(scene, …) ignores a preview
        /// scene and leaks the object into the active scene.
        /// </summary>
        private static GameObject CreateInScene(Scene scene, string name, PrimitiveType? primitive)
        {
            var go = primitive.HasValue ? GameObject.CreatePrimitive(primitive.Value) : new GameObject();
            go.name = name;
            SceneManager.MoveGameObjectToScene(go, scene);
            return go;
        }

        private static Dictionary<string, object> Delete(GameObject root, Dictionary<string, object> op, out Dictionary<string, object> error)
        {
            var go = FindNode(root, Str(op, "path"), out error);
            if (go == null) return null;
            if (go == root)
            {
                error = ToolError.InvalidArgs("The prefab root cannot be deleted (delete the asset with manage_asset instead).");
                return null;
            }
            var path = RelPath(root, go.transform);
            UnityEngine.Object.DestroyImmediate(go);
            if (go != null)
            {
                error = ToolError.Make(ToolErrorCodes.NotSupported,
                    $"Unity refused to delete '{path}': it belongs to a nested or base prefab instance.",
                    "Deactivate it with set_active instead, or edit the prefab it comes from.");
                return null;
            }
            return new Dictionary<string, object> { { "path", path }, { "deleted", true } };
        }

        private static Dictionary<string, object> Rename(GameObject root, Dictionary<string, object> op, out Dictionary<string, object> error)
        {
            var go = FindNode(root, Str(op, "path"), out error);
            if (go == null) return null;
            var name = Str(op, "name");
            if (string.IsNullOrEmpty(name) || name.IndexOf('/') >= 0)
            {
                error = ToolError.InvalidArgs("rename needs a non-empty 'name' without '/'.");
                return null;
            }
            if (go == root)
            {
                error = ToolError.InvalidArgs("The prefab root's name always follows the asset file name; rename the asset (manage_asset move) instead.");
                return null;
            }
            var before = RelPath(root, go.transform);
            go.name = name;
            return new Dictionary<string, object> { { "path", RelPath(root, go.transform) }, { "previousPath", before } };
        }

        private static Dictionary<string, object> SetActive(GameObject root, Dictionary<string, object> op, out Dictionary<string, object> error)
        {
            var go = FindNode(root, Str(op, "path"), out error);
            if (go == null) return null;
            if (!op.TryGetValue("active", out var raw) || !SerializedEdit.TryBool(raw, out var active))
            {
                error = ToolError.InvalidArgs("set_active needs 'active' (true/false).");
                return null;
            }
            go.SetActive(active);
            return new Dictionary<string, object> { { "path", RelPath(root, go.transform) }, { "active", active } };
        }

        private static Dictionary<string, object> SetParent(GameObject root, Dictionary<string, object> op, out Dictionary<string, object> error)
        {
            var go = FindNode(root, Str(op, "path"), out error);
            if (go == null) return null;
            if (go == root)
            {
                error = ToolError.InvalidArgs("The prefab root cannot be re-parented.");
                return null;
            }
            var parent = FindNode(root, Str(op, "newParentPath") ?? Str(op, "parentPath"), out error);
            if (parent == null) return null;
            if (parent.transform == go.transform || parent.transform.IsChildOf(go.transform))
            {
                error = ToolError.InvalidArgs($"Cannot parent '{go.name}' under itself or one of its descendants.");
                return null;
            }
            var stays = !op.TryGetValue("worldPositionStays", out var raw) || !SerializedEdit.TryBool(raw, out var b) || b;
            var before = RelPath(root, go.transform);
            go.transform.SetParent(parent.transform, stays);
            if (go.transform.parent != parent.transform)
            {
                error = ToolError.Make(ToolErrorCodes.NotSupported, $"Unity refused to move '{before}' (objects of a nested/base prefab instance cannot be re-parented).");
                return null;
            }
            return new Dictionary<string, object> { { "path", RelPath(root, go.transform) }, { "previousPath", before } };
        }

        private static Dictionary<string, object> SetTransform(GameObject root, Dictionary<string, object> op, out Dictionary<string, object> error)
        {
            var go = FindNode(root, Str(op, "path"), out error);
            if (go == null) return null;
            var t = go.transform;
            if (!TryReadTransform(op, t, t, out var pos, out var rot, out var scale, out error)) return null;
            if (!pos.HasValue && !rot.HasValue && !scale.HasValue)
            {
                error = ToolError.InvalidArgs("set_transform needs at least one of localPosition, localEulerAngles (or localRotation), localScale.");
                return null;
            }
            if (pos.HasValue) t.localPosition = pos.Value;
            if (rot.HasValue) t.localRotation = rot.Value;
            if (scale.HasValue) t.localScale = scale.Value;
            return new Dictionary<string, object>
            {
                { "path", RelPath(root, t) },
                { "localPosition", Vec(t.localPosition) },
                { "localEulerAngles", Vec(t.localEulerAngles) },
                { "localScale", Vec(t.localScale) }
            };
        }

        private static Dictionary<string, object> InstantiatePrefab(GameObject root, Dictionary<string, object> op, string targetAssetPath, out Dictionary<string, object> error)
        {
            var parent = FindNode(root, Str(op, "parentPath") ?? Str(op, "path"), out error);
            if (parent == null) return null;
            var assetPath = Str(op, "assetPath");
            if (string.IsNullOrEmpty(assetPath))
            {
                error = ToolError.InvalidArgs("instantiate_prefab needs 'assetPath' (the prefab to nest).");
                return null;
            }
            assetPath = assetPath.Replace('\\', '/');
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            if (prefab == null || PrefabUtility.GetPrefabAssetType(prefab) == PrefabAssetType.NotAPrefab)
            {
                error = ToolError.NotFound($"Prefab '{assetPath}'", null, "Use manage_prefab find_prefab_assets to list prefab paths.");
                return null;
            }
            if (!string.IsNullOrEmpty(targetAssetPath))
            {
                var cyclic = string.Equals(assetPath, targetAssetPath, StringComparison.OrdinalIgnoreCase)
                    || AssetDatabase.GetDependencies(assetPath, true).Any(d => string.Equals(d, targetAssetPath, StringComparison.OrdinalIgnoreCase));
                if (cyclic)
                {
                    error = ToolError.InvalidArgs($"Nesting '{assetPath}' into '{targetAssetPath}' would create a cycle.");
                    return null;
                }
            }
            if (!TryReadTransform(op, parent.transform, null, out var pos, out var rot, out var scale, out error)) return null;

            var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, parent.scene);
            instance.transform.SetParent(parent.transform, false);
            var name = Str(op, "name");
            if (!string.IsNullOrEmpty(name)) instance.name = name;
            if (pos.HasValue) instance.transform.localPosition = pos.Value;
            if (rot.HasValue) instance.transform.localRotation = rot.Value;
            if (scale.HasValue) instance.transform.localScale = scale.Value;
            return new Dictionary<string, object> { { "path", RelPath(root, instance.transform) }, { "assetPath", assetPath } };
        }

        // ── Helpers ──────────────────────────────────────────────────

        private static UnityEngine.Object ResolveTarget(GameObject go, string component, int index, out Dictionary<string, object> error)
        {
            error = null;
            if (string.Equals(component, "GameObject", StringComparison.OrdinalIgnoreCase)) return go;
            return SerializedEdit.FindComponent(go, component, index, out error);
        }

        /// <summary>TryApply + ApplyModifiedPropertiesWithoutUndo (the contents are isolated); null + error on any problem.</summary>
        private static List<object> ApplyProperties(GameObject root, UnityEngine.Object target, Dictionary<string, object> properties, out Dictionary<string, object> error)
        {
            error = null;
            var so = new SerializedObject(target);
            var changes = new List<object>();
            var problems = new List<object>();
            LocalReferenceResolver local = (object value, out string err) =>
            {
                err = null;
                if (!(value is Dictionary<string, object> d) || !d.TryGetValue("prefabPath", out var p)) return null;
                var node = FindNode(root, p?.ToString(), out var notFound);
                if (node == null) err = notFound.TryGetValue("error", out var e) ? e.ToString() : "prefabPath not found";
                return node;
            };
            if (!SerializedEdit.TryApply(so, properties, changes, problems, local))
            {
                error = ToolError.Make(ToolErrorCodes.InvalidArgs,
                    $"{target.GetType().Name} on '{target.name}': " + SerializedEdit.Summarize(problems),
                    "Use exact property paths (get_object_data on the asset lists them) or field names.", false,
                    new Dictionary<string, object> { { "propertyProblems", problems } });
                return null;
            }
            so.ApplyModifiedPropertiesWithoutUndo();
            return changes;
        }

        private static bool TryReadTransform(Dictionary<string, object> op, Transform parent, Transform current,
            out Vector3? position, out Quaternion? rotation, out Vector3? scale, out Dictionary<string, object> error)
        {
            position = null; rotation = null; scale = null; error = null;
            var basePos = current != null ? current.localPosition : Vector3.zero;
            var baseRot = current != null ? current.localRotation : Quaternion.identity;
            var baseScale = current != null ? current.localScale : Vector3.one;
            string err;

            var rawPos = Get(op, "localPosition", "position");
            if (rawPos != null)
            {
                if (!SerializedEdit.TryVector3(rawPos, basePos, out var p, out err)) { error = ToolError.InvalidArgs("localPosition: " + err); return false; }
                position = p;
            }
            var rawRot = Get(op, "localEulerAngles", "rotation", "localRotation", "eulerAngles");
            if (rawRot != null)
            {
                if (!SerializedEdit.TryQuaternion(rawRot, baseRot, out var r, out err)) { error = ToolError.InvalidArgs("localEulerAngles: " + err); return false; }
                rotation = r;
            }
            var rawScale = Get(op, "localScale", "scale");
            if (rawScale != null)
            {
                if (rawScale is double || rawScale is long)
                {
                    SerializedEdit.TryDouble(rawScale, out var uniform);
                    scale = Vector3.one * (float)uniform;
                }
                else
                {
                    if (!SerializedEdit.TryVector3(rawScale, baseScale, out var s, out err)) { error = ToolError.InvalidArgs("localScale: " + err); return false; }
                    scale = s;
                }
            }
            return true;
        }

        private static object Get(Dictionary<string, object> op, params string[] keys)
        {
            foreach (var k in keys)
                if (op.TryGetValue(k, out var v) && v != null) return v;
            return null;
        }

        private static Dictionary<string, object> Vec(Vector3 v) =>
            new Dictionary<string, object> { { "x", v.x }, { "y", v.y }, { "z", v.z } };

        /// <summary>Node at a root-relative path ("" or "/" = root); NOT_FOUND with did-you-mean otherwise.</summary>
        public static GameObject FindNode(GameObject root, string path, out Dictionary<string, object> error)
        {
            error = null;
            var p = (path ?? "").Trim().Replace('\\', '/').Trim('/');
            if (p.Length == 0) return root;
            var t = Walk(root.transform, p);
            if (t == null)
            {
                var slash = p.IndexOf('/');
                var first = slash < 0 ? p : p.Substring(0, slash);
                if (first == root.name)
                    t = slash < 0 ? root.transform : Walk(root.transform, p.Substring(slash + 1));
            }
            if (t != null) return t.gameObject;

            var all = AllPaths(root, 500);
            var guess = StringSuggest.Closest(p, all);
            var extra = new Dictionary<string, object> { { "paths", all.Take(40).Cast<object>().ToList() } };
            if (guess != null) extra["didYouMean"] = guess;
            error = ToolError.Make(ToolErrorCodes.ObjectNotFound,
                $"No object at path '{path}' in prefab '{root.name}'" + (guess != null ? $" — did you mean '{guess}'?" : "."),
                "Paths are relative to the prefab root ('' = root); get_contents lists them.", false, extra);
            return null;
        }

        private static Transform Walk(Transform t, string path)
        {
            foreach (var segment in path.Split('/'))
            {
                Transform next = null;
                for (var i = 0; i < t.childCount; i++)
                {
                    var c = t.GetChild(i);
                    if (c.name == segment) { next = c; break; }
                }
                if (next == null) return null;
                t = next;
            }
            return t;
        }

        /// <summary>Root-relative path of <paramref name="t"/> ("" for the root).</summary>
        public static string RelPath(GameObject root, Transform t)
        {
            if (t == null || t == root.transform) return "";
            var parts = new List<string>();
            while (t != null && t != root.transform)
            {
                parts.Add(t.name);
                t = t.parent;
            }
            parts.Reverse();
            return string.Join("/", parts);
        }

        public static List<string> AllPaths(GameObject root, int cap)
        {
            var result = new List<string>();
            var stack = new Stack<Transform>();
            stack.Push(root.transform);
            while (stack.Count > 0 && result.Count < cap)
            {
                var t = stack.Pop();
                if (t != root.transform) result.Add(RelPath(root, t));
                for (var i = t.childCount - 1; i >= 0; i--) stack.Push(t.GetChild(i));
            }
            return result;
        }

        private static string Str(Dictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out var v) && v != null ? v.ToString() : null;

        private static int Int(Dictionary<string, object> d, string key, int fallback) =>
            d != null && d.TryGetValue(key, out var v) && SerializedEdit.TryLong(v, out var l) ? (int)l : fallback;
    }
}

#endif
