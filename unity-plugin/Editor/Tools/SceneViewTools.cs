// SceneViewTools — manage_scene_view: read and drive the Scene view camera.
// look_through aligns the Scene view to a camera (pivot, rotation, field of
// view, projection), frame fits objects in view, align_camera moves a camera
// to the Scene view (Unity's "Align With View", with Undo), set places the
// view explicitly. camera_capture view:"scene" then renders what the agent
// arranged. No Scene view open → one is opened when the editor has graphics.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class SceneViewTools
    {
        internal static readonly string[] Actions = { "get", "frame", "look_through", "align_camera", "set" };

        [MCPTool("manage_scene_view", Tags = new[] { "capture" },
            Description = "Scene view camera. get: pivot, rotation, size, distance, orthographic, 2D mode, camera position/FOV. " +
            "look_through {camera}: align the Scene view to a Camera (or CinemachineCamera GameObject) — position, rotation, field of view, ortho size — so camera_capture view:\"scene\" shows that shot. " +
            "frame {targets | target, instant}: fit objects (renderer bounds incl. children) in view, like pressing F. " +
            "align_camera {camera}: move a Camera or CinemachineCamera GameObject to the current Scene view pose (Align With View; one Ctrl+Z step). " +
            "set {pivot, rotation, size, orthographic, in2DMode}: place the view explicitly. Opens a Scene view when none exists (needs graphics; fails under -nographics).")]
        [MCPParam("action", Required = true, EnumValues = new[] { "get", "frame", "look_through", "align_camera", "set" }, Description = "Action to perform.")]
        [MCPParam("camera", Description = "look_through/align_camera: GameObject with a Camera (default Camera.main).")]
        [MCPParam("target", Description = "frame: one object handle.")]
        [MCPParam("targets", Type = "array", Description = "frame: object handles to fit together.")]
        [MCPParam("instant", Type = "boolean", Description = "frame/look_through/set: jump without the animated transition (default true).")]
        [MCPParam("pivot", Type = "array", ItemType = "number", Description = "set: point the view orbits [x,y,z].")]
        [MCPParam("rotation", Type = "array", ItemType = "number", Description = "set: view Euler rotation [x,y,z].")]
        [MCPParam("size", Type = "number", Description = "set: view size (distance-equivalent half extent).")]
        [MCPParam("orthographic", Type = "boolean", Description = "set: orthographic projection.")]
        [MCPParam("in2DMode", Type = "boolean", Description = "set: Scene view 2D mode.")]
        internal static object ManageSceneView(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
            if (!Actions.Contains(action)) return EffectsCommon.UnknownChoice("action", action, Actions);
            var view = GetOrOpen(out var opened, out var openError);
            if (view == null) return openError;
            var instant = ToolRegistry.GetBool(args, "instant", true);
            Dictionary<string, object> result;
            switch (action)
            {
                case "get":
                    result = Describe(view);
                    break;
                case "look_through":
                    {
                        var cam = ResolveCamera(args, out var err);
                        if (cam == null) return err;
                        view.orthographic = cam.orthographic;
                        if (!cam.orthographic)
                        {
                            try { view.cameraSettings.fieldOfView = cam.fieldOfView; } catch { }
                        }
                        if (instant)
                        {
                            // SceneView.AlignViewToObject without the animation: the view camera sits
                            // cameraDistance behind the pivot, so put the pivot that far in front.
                            view.rotation = cam.transform.rotation;
                            view.size = cam.orthographic ? cam.orthographicSize : 10f;
                            view.pivot = cam.transform.position + cam.transform.forward * view.cameraDistance;
                        }
                        else view.AlignViewToObject(cam.transform);
                        view.Repaint();
                        if (instant) SyncCamera(view);
                        result = Describe(view);
                        result["camera"] = ObjectRefResolver.Describe(cam.gameObject);
                        result["hint"] = "camera_capture view:\"scene\" now renders this shot.";
                        break;
                    }
                case "frame":
                    {
                        var objects = new List<GameObject>();
                        var handles = new List<object>();
                        if (args.TryGetValue("target", out var t) && t != null) handles.Add(t);
                        if (args.TryGetValue("targets", out var ts) && ts is List<object> tl) handles.AddRange(tl.Where(x => x != null));
                        if (handles.Count == 0) return ToolError.InvalidArgs("frame needs target or targets.");
                        var missing = new List<object>();
                        foreach (var h in handles)
                        {
                            var go = EffectsCommon.ResolveGameObject(h, "target", out _);
                            if (go != null) objects.Add(go); else missing.Add(h);
                        }
                        if (objects.Count == 0) return ToolError.NotFound("Objects to frame", missing.Select(m => m?.ToString()));
                        var bounds = BoundsOf(objects);
                        view.Frame(bounds, instant);
                        view.Repaint();
                        if (instant) SyncCamera(view);
                        result = Describe(view);
                        result["framed"] = objects.Select(o => (object)ObjectRefResolver.HierarchyPath(o)).ToList();
                        result["bounds"] = new Dictionary<string, object> { { "center", EffectsCommon.Vec(bounds.center) }, { "size", EffectsCommon.Vec(bounds.size) } };
                        if (missing.Count > 0) result["notFound"] = missing;
                        break;
                    }
                case "align_camera":
                    {
                        // The pose goes onto the GameObject the agent named: a Camera's, or a
                        // CinemachineCamera's own transform (never a temporary look-through holder).
                        var target = ResolveCameraObject(args, out var isVirtual, out var err);
                        if (target == null) return err;
                        using (new AuthoringUndoScope("MCP align camera with view"))
                        {
                            Undo.RecordObject(target.transform, "MCP align camera with view");
                            target.transform.SetPositionAndRotation(view.camera.transform.position, view.camera.transform.rotation);
                            PrefabUtility.RecordPrefabInstancePropertyModifications(target.transform);
                        }
                        result = Describe(view);
                        result["camera"] = ObjectRefResolver.Describe(target);
                        result["cameraPosition"] = EffectsCommon.Vec(target.transform.position);
                        result["cameraRotation"] = EffectsCommon.Vec(target.transform.eulerAngles);
                        result["note"] = isVirtual
                            ? "Moved the CinemachineCamera itself; with Follow/LookAt targets its Body/Aim components re-position it in play mode."
                            : "A CinemachineBrain overrides this camera's pose while a CinemachineCamera is live.";
                        break;
                    }
                default: // set
                    {
                        // Validate everything before the view changes.
                        if (!EffectsCommon.TryVector3(args, "pivot", out var pivot, out var err)) return err;
                        if (!EffectsCommon.TryVector3(args, "rotation", out var rot, out err)) return err;
                        var size = args.ContainsKey("size") && args["size"] != null ? ToolRegistry.GetFloat(args, "size", view.size) : view.size;
                        if (args.ContainsKey("size") && args["size"] != null && !SerializedEdit.TryDouble(args["size"], out _)) return ToolError.InvalidArgs("size must be a number > 0.");
                        if (size <= 0f || float.IsNaN(size) || float.IsInfinity(size)) return ToolError.InvalidArgs("size must be > 0.");
                        if (args.ContainsKey("in2DMode") && args["in2DMode"] != null) view.in2DMode = ToolRegistry.GetBool(args, "in2DMode");
                        if (args.ContainsKey("orthographic") && args["orthographic"] != null) view.orthographic = ToolRegistry.GetBool(args, "orthographic");
                        if (instant)
                        {
                            if (pivot.HasValue) view.pivot = pivot.Value;
                            if (rot.HasValue) view.rotation = Quaternion.Euler(rot.Value);
                            view.size = size;
                        }
                        else view.LookAt(pivot ?? view.pivot, rot.HasValue ? Quaternion.Euler(rot.Value) : view.rotation, size);
                        view.Repaint();
                        if (instant) SyncCamera(view);
                        result = Describe(view);
                        break;
                    }
            }
            if (opened) result["openedSceneView"] = true;
            return result;
        }

        /// <summary>
        /// Put the Scene view camera where the view's pivot/rotation/size say it is. Unity only
        /// does this on the next repaint, which a batchmode / unfocused editor may never run
        /// before camera_capture view:"scene" renders the camera.
        /// </summary>
        private static void SyncCamera(SceneView view)
        {
            var cam = view.camera;
            if (cam == null) return;
            cam.orthographic = view.orthographic;
            if (view.orthographic) cam.orthographicSize = view.size;
            else
            {
                try { cam.fieldOfView = view.cameraSettings.fieldOfView; } catch { }
            }
            cam.transform.rotation = view.rotation;
            cam.transform.position = view.pivot - view.rotation * Vector3.forward * view.cameraDistance;
        }

        private static SceneView GetOrOpen(out bool opened, out Dictionary<string, object> error)
        {
            opened = false;
            error = null;
            var view = SceneView.lastActiveSceneView;
            if (view == null && SceneView.sceneViews.Count > 0) view = SceneView.sceneViews[0] as SceneView;
            if (view != null) return view;
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                error = ToolError.NotSupported("No Scene view, and the editor runs without graphics (-nographics) so none can be opened.",
                    "Run the editor with graphics, or use camera_capture view:\"game\".");
                return null;
            }
            try
            {
                view = EditorWindow.GetWindow<SceneView>();
                opened = view != null;
            }
            catch (Exception ex)
            {
                error = ToolError.Make(ToolErrorCodes.ToolError, "Could not open a Scene view: " + ex.Message);
                return null;
            }
            if (view == null) error = ToolError.Make(ToolErrorCodes.ToolError, "Could not open a Scene view.");
            return view;
        }

        private static Camera ResolveCamera(Dictionary<string, object> args, out Dictionary<string, object> error)
        {
            error = null;
            if (args.TryGetValue("camera", out var raw) && raw != null && !(raw is string s && s.Length == 0))
            {
                var go = EffectsCommon.ResolveGameObject(raw, "camera", out error);
                if (go == null) return null;
                var cam = go.GetComponent<Camera>();
                if (cam != null) return cam;
                // A CinemachineCamera (no Camera component): look through a temporary pose holder.
                if (go.GetComponents<MonoBehaviour>().Any(m => m != null && m.GetType().Name == "CinemachineCamera"))
                    return PoseCamera(go);
                error = ToolError.InvalidArgs($"'{go.name}' has no Camera component.");
                return null;
            }
            if (Camera.main != null) return Camera.main;
            error = ToolError.NotFound("Main camera", null, "Pass camera (a GameObject with a Camera), or tag one MainCamera.");
            return null;
        }

        /// <summary>
        /// The GameObject align_camera moves: one with a Camera, or a CinemachineCamera
        /// (<paramref name="isVirtual"/>). Default Camera.main.
        /// </summary>
        private static GameObject ResolveCameraObject(Dictionary<string, object> args, out bool isVirtual, out Dictionary<string, object> error)
        {
            error = null;
            isVirtual = false;
            if (args.TryGetValue("camera", out var raw) && raw != null && !(raw is string s && s.Length == 0))
            {
                var go = EffectsCommon.ResolveGameObject(raw, "camera", out error);
                if (go == null) return null;
                if (EditorUtility.IsPersistent(go))
                {
                    error = ToolError.InvalidArgs($"'{go.name}' is a prefab asset; pass a scene camera.");
                    return null;
                }
                if (go.GetComponent<Camera>() != null) return go;
                if (IsCinemachineCamera(go)) { isVirtual = true; return go; }
                error = ToolError.InvalidArgs($"'{go.name}' has no Camera (or CinemachineCamera) component.");
                return null;
            }
            if (Camera.main != null) return Camera.main.gameObject;
            error = ToolError.NotFound("Main camera", null, "Pass camera (a GameObject with a Camera or CinemachineCamera), or tag one MainCamera.");
            return null;
        }

        private static bool IsCinemachineCamera(GameObject go) =>
            go.GetComponents<MonoBehaviour>().Any(m => m != null && m.GetType().Name == "CinemachineCamera");

        /// <summary>A hidden Camera mirroring a CinemachineCamera's transform and lens (destroyed on the next domain reload / scene change).</summary>
        private static Camera PoseCamera(GameObject vcam)
        {
            var holder = new GameObject("MCP_LookThrough") { hideFlags = HideFlags.HideAndDontSave };
            var cam = holder.AddComponent<Camera>();
            cam.enabled = false;
            holder.transform.SetPositionAndRotation(vcam.transform.position, vcam.transform.rotation);
            try
            {
                var lensField = vcam.GetComponents<MonoBehaviour>().First(m => m != null && m.GetType().Name == "CinemachineCamera").GetType().GetField("Lens");
                var lens = lensField?.GetValue(vcam.GetComponents<MonoBehaviour>().First(m => m != null && m.GetType().Name == "CinemachineCamera"));
                if (lens != null)
                {
                    var fov = lens.GetType().GetField("FieldOfView")?.GetValue(lens);
                    if (fov is float f) cam.fieldOfView = f;
                }
            }
            catch { }
            EditorApplication.delayCall += () => { if (holder != null) UnityEngine.Object.DestroyImmediate(holder); };
            return cam;
        }

        internal static Bounds BoundsOf(IEnumerable<GameObject> objects)
        {
            Bounds? b = null;
            void Add(Bounds add)
            {
                if (b == null) b = add;
                else { var x = b.Value; x.Encapsulate(add); b = x; }
            }
            foreach (var go in objects)
            {
                var any = false;
                // Empty renderers (a particle system with no live particles, an empty
                // line) report zero-size bounds at the origin: skip them.
                foreach (var r in go.GetComponentsInChildren<Renderer>(true))
                    if (r.bounds.size.sqrMagnitude > 1e-8f) { Add(r.bounds); any = true; }
                foreach (var c in go.GetComponentsInChildren<Collider>(true))
                    if (c.bounds.size.sqrMagnitude > 1e-8f) { Add(c.bounds); any = true; }
                if (!any) Add(new Bounds(go.transform.position, Vector3.one));
            }
            var result = b ?? new Bounds(Vector3.zero, Vector3.one);
            if (result.size.magnitude < 0.01f) result.size = Vector3.one;
            return result;
        }

        private static Dictionary<string, object> Describe(SceneView view)
        {
            var cam = view.camera;
            return new Dictionary<string, object>
            {
                { "pivot", EffectsCommon.Vec(view.pivot) },
                { "rotation", EffectsCommon.Vec(view.rotation.eulerAngles) },
                { "size", Math.Round(view.size, 4) },
                { "orthographic", view.orthographic },
                { "in2DMode", view.in2DMode },
                { "cameraPosition", cam != null ? EffectsCommon.Vec(cam.transform.position) : null },
                { "fieldOfView", cam != null ? Math.Round(cam.fieldOfView, 3) : (double?)null }
            };
        }
    }
}

#endif
