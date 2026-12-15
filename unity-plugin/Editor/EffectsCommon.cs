// EffectsCommon — small shared helpers for the effects / camera tools
// (manage_particles, manage_vfx_graph, manage_cinemachine): resolve a target
// GameObject or one of its components with a structured error, read vector
// arguments, and create a new scene object (name, parent, position,
// rotation) registered with Undo.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;

namespace UnityMCP
{
    internal static class EffectsCommon
    {
        /// <summary>Resolve args[key] (an object handle) to a GameObject (a component handle yields its GameObject).</summary>
        public static GameObject ResolveGameObject(Dictionary<string, object> args, string key, out Dictionary<string, object> error)
        {
            error = null;
            if (args == null || !args.TryGetValue(key, out var raw) || raw == null || (raw is string s && s.Length == 0))
            {
                error = ToolError.InvalidArgs($"{key} is required (object handle: '/Root/Child' hierarchy path, globalId, instanceId or name).");
                return null;
            }
            return ResolveGameObject(raw, key, out error);
        }

        public static GameObject ResolveGameObject(object raw, string key, out Dictionary<string, object> error)
        {
            error = null;
            var handle = ObjectRefResolver.ParseHandle(raw);
            if (handle.IsEmpty)
            {
                error = ToolError.InvalidArgs($"{key} must be an object handle ('/Root/Child' hierarchy path, globalId, instanceId or name).");
                return null;
            }
            var obj = ObjectRefResolver.Resolve(handle, out var why);
            var go = obj as GameObject ?? (obj as Component)?.gameObject;
            if (go == null)
            {
                error = ToolError.NotFound($"GameObject {handle} ({key})", why != null ? new[] { why } : null,
                    "Check the handle with find_scene_objects; prefer the hierarchyPath/globalId a previous result returned.");
                return null;
            }
            return go;
        }

        /// <summary>Component of type T on the target (or in its children when <paramref name="searchChildren"/>), with a clear error.</summary>
        public static T ResolveComponent<T>(Dictionary<string, object> args, string key, string hint, out Dictionary<string, object> error, bool searchChildren = false) where T : Component
        {
            var go = ResolveGameObject(args, key, out error);
            if (go == null) return null;
            var c = go.GetComponent<T>();
            if (c == null && searchChildren) c = go.GetComponentInChildren<T>(true);
            if (c == null)
            {
                var present = go.GetComponents<Component>().Where(x => x != null).Select(x => x.GetType().Name).ToList();
                error = ToolError.Make(ToolErrorCodes.ObjectNotFound,
                    $"'{go.name}' has no {typeof(T).Name}.", hint, false,
                    new Dictionary<string, object> { { "components", present.Cast<object>().ToList() } });
            }
            return c;
        }

        /// <summary>Optional Vector3 argument ([x,y,z] or {x,y,z}); false + error on a malformed value.</summary>
        public static bool TryVector3(Dictionary<string, object> args, string key, out Vector3? value, out Dictionary<string, object> error)
        {
            value = null;
            error = null;
            if (args == null || !args.TryGetValue(key, out var raw) || raw == null) return true;
            if (!SerializedEdit.TryVector3(raw, Vector3.zero, out var v, out var e))
            {
                error = ToolError.InvalidArgs($"{key}: {e}");
                return false;
            }
            value = v;
            return true;
        }

        /// <summary>
        /// New GameObject named <paramref name="name"/> (made unique among its siblings),
        /// parented under args.parent when given, placed at position/rotation, with Undo.
        /// </summary>
        public static GameObject CreateObject(Dictionary<string, object> args, string defaultName, Vector3? defaultPosition, out Dictionary<string, object> error)
        {
            error = null;
            GameObject parent = null;
            if (args.TryGetValue("parent", out var parentRaw) && parentRaw != null && !(parentRaw is string ps && ps.Length == 0))
            {
                parent = ResolveGameObject(parentRaw, "parent", out error);
                if (parent == null) return null;
            }
            if (!TryVector3(args, "position", out var position, out error)) return null;
            if (!TryVector3(args, "rotation", out var rotation, out error)) return null;

            var name = ToolRegistry.GetString(args, "name");
            if (string.IsNullOrWhiteSpace(name)) name = defaultName;
            name = GameObjectUtility.GetUniqueNameForSibling(parent != null ? parent.transform : null, name);

            var go = new GameObject(name);
            if (parent != null)
            {
                go.transform.SetParent(parent.transform, false);
                go.layer = parent.layer;
            }
            else
            {
                var stage = StageUtility.GetCurrentStageHandle();
                if (stage.IsValid() && !stage.Equals(StageUtility.GetMainStageHandle()))
                    StageUtility.PlaceGameObjectInCurrentStage(go);
            }
            var pos = position ?? defaultPosition;
            if (pos.HasValue)
            {
                if (parent != null) go.transform.localPosition = pos.Value;
                else go.transform.position = pos.Value;
            }
            if (rotation.HasValue) go.transform.localEulerAngles = rotation.Value;
            Undo.RegisterCreatedObjectUndo(go, "MCP create " + name);
            return go;
        }

        /// <summary>Did-you-mean INVALID_ARGS for an unknown enum-like argument.</summary>
        public static Dictionary<string, object> UnknownChoice(string what, string value, IEnumerable<string> choices)
        {
            var list = choices.ToList();
            var guess = StringSuggest.Closest(value ?? "", list);
            return ToolError.Make(ToolErrorCodes.InvalidArgs,
                $"Unknown {what} '{value}'" + (guess != null ? $" — did you mean '{guess}'?" : "."),
                $"Valid: {string.Join(", ", list)}.", false,
                guess != null ? new Dictionary<string, object> { { "didYouMean", guess } } : null);
        }

        public static Dictionary<string, object> Vec(Vector3 v) =>
            new Dictionary<string, object> { { "x", Math.Round(v.x, 4) }, { "y", Math.Round(v.y, 4) }, { "z", Math.Round(v.z, 4) } };
    }
}

#endif
