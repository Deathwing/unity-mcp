#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEditor.SceneManagement;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class LabInputs
    {
        internal static Vector3 Point(Map args, string key)
        {
            if (!args.TryGetValue(key, out var raw) || !(raw is List<object> array && array.Count == 3 ||
                raw is Map fields && fields.Count == 3 && fields.ContainsKey("x") && fields.ContainsKey("y") && fields.ContainsKey("z")) ||
                !SerializedEdit.TryVector3(raw, Vector3.zero, out var point, out _) ||
                !Finite(point.x) || !Finite(point.y) || !Finite(point.z))
                throw new ArgumentException(key + " needs a finite three-dimensional vector.");
            return point;
        }
        internal static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        internal static float[] V(Vector3 p) => new[] { p.x, p.y, p.z };
        internal static GameObject Id(object raw)
        {
            if (!ObjectRefResolver.TryParseId(raw?.ToString(), out var id)) return null;
            var obj = ToolRegistry.ObjectFromId(id);
            return obj as GameObject ?? (obj as Component)?.gameObject;
        }
        internal static GameObject Target(Map args)
        {
            if (args.TryGetValue("target", out var handle)) return SceneAuthoringPlan.SceneObject(handle);
            var go = args.TryGetValue("instanceId", out var raw) ? Id(raw) : null;
            if (!go || !go.scene.IsValid() || !go.scene.isLoaded || EditorSceneManager.IsPreviewScene(go.scene) || PrefabStageUtility.GetPrefabStage(go) != null)
                throw new ArgumentException("Select a loaded scene GameObject by target or instanceId.");
            return go;
        }
    }
}
#endif
