// ScreenGeometry — where a GameObject is on screen (for aiming clicks and
// cropping captures), in the ScreenCoords spaces.
//
// Resolution order for a GameObject's screen rect:
//   1. RectTransform under a Canvas — world corners; Screen Space-Overlay
//      corners already ARE screen pixels, camera/world-space canvases are
//      projected through the canvas camera (worldCamera, else Camera.main).
//   2. Renderers (own + children) — bounds corners projected through the camera.
//   3. Colliders (own + children) — same.
//   4. The transform position — a zero-size rect.
// Projection reports `behindCamera` when any corner is behind the near plane
// (the rect is then unreliable) and `camera` naming the camera used.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEngine;

namespace UnityMCP
{
    internal static class ScreenGeometry
    {
        /// <summary>
        /// The game screen size: Screen.width/height in play mode; outside play
        /// mode the Game view's render-target size when one is open (Screen.*
        /// then describes whichever editor view is repainting).
        /// </summary>
        public static Vector2 GetScreenSize(out string source)
        {
            if (Application.isPlaying && Screen.width > 0 && Screen.height > 0)
            {
                source = "Screen";
                return new Vector2(Screen.width, Screen.height);
            }
            try
            {
                var size = CaptureCore.GetMainPlayModeViewTargetSize(out _);
                if (size.x >= 1 && size.y >= 1)
                {
                    source = "GameView";
                    return size;
                }
            }
            catch { }
            source = "Screen";
            return new Vector2(Mathf.Max(1, Screen.width), Mathf.Max(1, Screen.height));
        }

        /// <summary>
        /// Scene objects of <typeparamref name="T"/>, unsorted, across Unity
        /// versions (FindObjectsSortMode is deprecated from 6000.4; the
        /// FindObjectsByType family does not exist before 2022.2).
        /// </summary>
        internal static T[] FindAll<T>(bool includeInactive = false) where T : UnityEngine.Object
        {
#if UNITY_6000_4_OR_NEWER
            return UnityEngine.Object.FindObjectsByType<T>(includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude);
#elif UNITY_2022_2_OR_NEWER
            return UnityEngine.Object.FindObjectsByType<T>(includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#else
            return UnityEngine.Object.FindObjectsOfType<T>(includeInactive);
#endif
        }

        public static Camera DefaultCamera()
        {
            var cam = Camera.main;
            if (cam != null && cam.isActiveAndEnabled) return cam;
            var all = FindAll<Camera>();
            return all.Where(c => c != null && c.isActiveAndEnabled && c.targetTexture == null).OrderByDescending(c => c.depth).FirstOrDefault();
        }

        /// <summary>
        /// Screen rect (bottom-left origin) of <paramref name="go"/>. False only
        /// when no camera exists for a world-space object.
        /// </summary>
        public static bool TryGetScreenRect(GameObject go, Camera cameraOverride, out Rect rect, out Dictionary<string, object> info, out string error)
        {
            rect = default;
            error = null;
            info = new Dictionary<string, object>();
            if (go == null) { error = "No GameObject."; return false; }

            var rt = go.transform as RectTransform;
            var canvas = rt != null ? go.GetComponentInParent<Canvas>() : null;
            if (rt != null && canvas != null)
            {
                var root = canvas.rootCanvas != null ? canvas.rootCanvas : canvas;
                var corners = new Vector3[4];
                rt.GetWorldCorners(corners);
                Camera cam = null;
                if (root.renderMode != RenderMode.ScreenSpaceOverlay)
                    cam = cameraOverride != null ? cameraOverride : (root.worldCamera != null ? root.worldCamera : (root.renderMode == RenderMode.WorldSpace ? DefaultCamera() : null));
                info["source"] = "RectTransform";
                info["canvas"] = root.name;
                info["renderMode"] = root.renderMode.ToString();
                if (cam != null) info["camera"] = cam.name;
                if (root.renderMode == RenderMode.WorldSpace && cam == null)
                {
                    error = "World-space canvas but no camera to project it through (no Canvas.worldCamera and no Camera.main).";
                    return false;
                }
                var pts = corners.Select(c => (Vector2)RectTransformUtility.WorldToScreenPoint(cam, c)).ToList();
                rect = ScreenCoords.BoundsOf(pts);
                if (cam != null && corners.Any(c => cam.WorldToScreenPoint(c).z <= 0)) info["behindCamera"] = true;
                return true;
            }

            var bounds = default(Bounds);
            var have = false;
            var renderers = go.GetComponentsInChildren<Renderer>().Where(r => r != null && r.enabled && r.GetType().Name != "ParticleSystemRenderer").ToList();
            foreach (var r in renderers)
            {
                if (!have) { bounds = r.bounds; have = true; }
                else bounds.Encapsulate(r.bounds);
            }
            if (have) info["source"] = "Renderer";
            else
            {
                foreach (var c in go.GetComponentsInChildren<Collider>().Where(c => c != null && c.enabled))
                {
                    if (!have) { bounds = c.bounds; have = true; }
                    else bounds.Encapsulate(c.bounds);
                }
                if (have) info["source"] = "Collider";
            }

            var camera = cameraOverride != null ? cameraOverride : DefaultCamera();
            if (camera == null)
            {
                error = "No camera to project the object through (no Camera.main and no enabled camera).";
                return false;
            }
            info["camera"] = camera.name;

            if (!have)
            {
                info["source"] = "Transform";
                var p = camera.WorldToScreenPoint(go.transform.position);
                if (p.z <= 0) info["behindCamera"] = true;
                rect = new Rect(p.x, p.y, 0, 0);
                return true;
            }

            var min = bounds.min;
            var max = bounds.max;
            var worldCorners = new[]
            {
                new Vector3(min.x, min.y, min.z), new Vector3(max.x, min.y, min.z), new Vector3(min.x, max.y, min.z), new Vector3(min.x, min.y, max.z),
                new Vector3(max.x, max.y, min.z), new Vector3(max.x, min.y, max.z), new Vector3(min.x, max.y, max.z), new Vector3(max.x, max.y, max.z)
            };
            var projected = worldCorners.Select(c => camera.WorldToScreenPoint(c)).ToList();
            if (projected.Any(p => p.z <= 0)) info["behindCamera"] = true;
            rect = ScreenCoords.BoundsOf(projected.Select(p => new Vector2(p.x, p.y)));
            return true;
        }

        /// <summary>Full description of a GameObject's on-screen placement for tool results.</summary>
        public static Dictionary<string, object> Describe(GameObject go, Camera cameraOverride, out string error)
        {
            if (!TryGetScreenRect(go, cameraOverride, out var rect, out var info, out error)) return null;
            var size = GetScreenSize(out var sizeSource);
            var d = ScreenCoords.DescribeRect(rect, size.x, size.y);
            foreach (var kv in info) d[kv.Key] = kv.Value;
            if (info.TryGetValue("behindCamera", out var behind) && behind is bool b && b)
            {
                d["visibleOnScreen"] = false;
                d["note"] = "Part of the object is behind the camera; the projected rect is unreliable.";
            }
            d["screenSize"] = new Dictionary<string, object> { { "width", (long)size.x }, { "height", (long)size.y }, { "source", sizeSource } };
            return d;
        }

        /// <summary>Screen point to aim at for <paramref name="go"/>: the center of its visible part.</summary>
        public static bool TryGetAimPoint(GameObject go, out Vector2 screenPoint, out string error)
        {
            screenPoint = default;
            if (!TryGetScreenRect(go, null, out var rect, out var info, out error)) return false;
            var size = GetScreenSize(out _);
            if (info.TryGetValue("behindCamera", out var behind) && behind is bool b && b)
            {
                error = $"'{go.name}' is (partly) behind the camera; it has no reliable screen position.";
                return false;
            }
            if (!ScreenCoords.Intersects(rect, size.x, size.y) && !(rect.width == 0 && ScreenCoords.IsOnScreen(rect.position, size.x, size.y)))
            {
                error = $"'{go.name}' is off-screen (screen rect {rect.xMin:F0},{rect.yMin:F0} {rect.width:F0}x{rect.height:F0} vs screen {size.x:F0}x{size.y:F0}).";
                return false;
            }
            screenPoint = rect.width > 0 ? ScreenCoords.ClipToScreen(rect, size.x, size.y).center : rect.position;
            return true;
        }
    }
}

#endif
