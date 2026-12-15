#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class ScenePerceptionTools
    {
        [MCPTool("scene_perception", ReadOnly = true, Tags = new[] { "scene", "camera", "geometry" },
            Description = "Survey camera composition, inspect bounds, project world points, pick bounds and find placement surfaces.",
            Details = "Uses world-axis-aligned renderer bounds. Visibility is a frustum test and sampled bounds occlusion estimate, independent of colliders. Viewport origin is bottom left. Select a camera by its or its GameObject's ID, otherwise uses Camera.main.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "survey", "inspect", "project", "pick", "candidates" })]
        [MCPParam("cameraId", Description = "Camera or camera GameObject id as a string.")]
        [MCPParam("instanceId", Description = "inspect: GameObject or component id as a string.")]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = "inspect: scene object handle.")]
        [MCPParam("x", Type = "number", Description = "World coordinate for project, viewport coordinate for pick.")]
        [MCPParam("y", Type = "number", Description = "World coordinate for project, viewport coordinate for pick.")]
        [MCPParam("z", Type = "number", Description = "World coordinate for project.")]
        [MCPParam("limit", Type = "integer", Description = "Maximum rows, 1–128 (default 24).")]
        internal static object Run(Map args)
        {
            try
            {
                var camera = Camera.main;
                if (args.ContainsKey("cameraId"))
                {
                    var go = LabInputs.Id(args["cameraId"]);
                    camera = go ? go.GetComponent<Camera>() : null;
                }
                if (!camera || !camera.gameObject.scene.IsValid() || EditorSceneManager.IsPreviewScene(camera.gameObject.scene))
                    return ToolError.InvalidArgs("Select a loaded scene camera using cameraId.");
                string action = ToolRegistry.GetString(args, "action");
                var reply = new Map { ["cameraId"] = ToolRegistry.GetObjectId(camera), ["cameraPath"] = ToolRegistry.GetGameObjectPath(camera.gameObject) };
                if (action == "project")
                {
                    var point = new Vector3(Coord(args, "x"), Coord(args, "y"), Coord(args, "z"));
                    var viewport = camera.WorldToViewportPoint(point);
                    reply["viewport"] = Vec(viewport);
                    reply["screenPixels"] = Vec(camera.WorldToScreenPoint(point));
                    reply["inView"] = viewport.x >= 0 && viewport.x <= 1 && viewport.y >= 0 && viewport.y <= 1 &&
                        viewport.z >= camera.nearClipPlane && viewport.z <= camera.farClipPlane;
                    return reply;
                }
                var renderers = new List<Renderer>();
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var scene = SceneManager.GetSceneAt(i);
                    if (!scene.isLoaded || EditorSceneManager.IsPreviewScene(scene)) continue;
                    foreach (var root in scene.GetRootGameObjects())
                        renderers.AddRange(root.GetComponentsInChildren<Renderer>(true));
                }
                var planes = GeometryUtility.CalculateFrustumPlanes(camera);
                var visible = renderers.Where(r => r.enabled && !r.forceRenderingOff && r.gameObject.activeInHierarchy &&
                    (camera.cullingMask & (1 << r.gameObject.layer)) != 0 && GeometryUtility.TestPlanesAABB(planes, r.bounds)).ToArray();
                var limit = SceneAuthoringPlan.Integer(args, "limit", 24, 1, 128);
                reply["rendererCount"] = renderers.Count;
                reply["inFrustumCount"] = visible.Length;
                if (action == "pick")
                {
                    var ray = camera.ViewportPointToRay(new Vector3(Coord(args, "x", 0, 1), Coord(args, "y", 0, 1), 0));
                    reply["rayOrigin"] = Vec(ray.origin);
                    reply["rayDirection"] = Vec(ray.direction);
                    var hits = new List<KeyValuePair<float, Map>>();
                    foreach (var r in visible)
                        if (r.bounds.IntersectRay(ray, out var dist))
                        {
                            var hit = ray.GetPoint(dist);
                            if (camera.WorldToViewportPoint(hit).z > camera.farClipPlane) continue;
                            hits.Add(new KeyValuePair<float, Map>(dist, new Map { ["instanceId"] = ToolRegistry.GetObjectId(r.gameObject),
                                ["path"] = ToolRegistry.GetGameObjectPath(r.gameObject), ["point"] = Vec(hit), ["distanceFromNearPlane"] = dist }));
                        }
                    reply["hits"] = hits.OrderBy(h => h.Key).Take(limit).Select(h => h.Value).ToList();
                    reply["hitCount"] = hits.Count;
                    return reply;
                }
                IEnumerable<Renderer> rows;
                if (action == "inspect")
                {
                    var go = LabInputs.Target(args);
                    if (!go || !go.scene.IsValid()) return ToolError.InvalidArgs("inspect requires a scene object.");
                    rows = renderers.Where(r => r.transform.IsChildOf(go.transform));
                }
                else if (action == "survey" || action == "candidates")
                    rows = visible.OrderBy(r => (r.bounds.center - camera.transform.position).sqrMagnitude);
                else return ToolError.InvalidArgs("Unknown scene perception action.");
                if (action == "candidates") rows = rows.Where(r => r.bounds.size.x > .1f && r.bounds.size.z > .1f)
                    .OrderByDescending(r => r.bounds.size.x * r.bounds.size.z);
                var selected = rows.ToArray();
                reply["total"] = selected.Length;
                reply["objects"] = selected.Take(limit).Select(r => Describe(camera, r, visible, action == "candidates")).ToList();
                return reply;
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
        }

        static float Coord(Map args, string key, float min = -1e7f, float max = 1e7f)
        {
            if (!args.ContainsKey(key)) throw new ArgumentException(key + " is required.");
            return (float)SceneAuthoringPlan.Number(args, key, 0, min, max);
        }

        static float[] Vec(Vector3 v) => new[] { v.x, v.y, v.z };

        static Map Describe(Camera camera, Renderer renderer, Renderer[] visible, bool candidate)
        {
            var b = renderer.bounds;
            var center = camera.WorldToViewportPoint(b.center);
            var row = new Map { ["instanceId"] = ToolRegistry.GetObjectId(renderer.gameObject), ["rendererId"] = ToolRegistry.GetObjectId(renderer),
                ["path"] = ToolRegistry.GetGameObjectPath(renderer.gameObject), ["boundsMin"] = Vec(b.min), ["boundsMax"] = Vec(b.max),
                ["viewportCenter"] = Vec(center), ["inFrustum"] = Array.IndexOf(visible, renderer) >= 0 };
            // Clip the twelve box edges against the near and far planes before perspective division.
            var corners = new Vector3[8];
            for (int i = 0; i < 8; i++)
                corners[i] = new Vector3((i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z);
            var points = new List<Vector3>();
            for (int i = 0; i < 8; i++)
            {
                var a = camera.WorldToViewportPoint(corners[i]);
                if (a.z >= camera.nearClipPlane && a.z <= camera.farClipPlane) points.Add(a);
                for (int bit = 1; bit <= 4; bit <<= 1)
                {
                    if ((i & bit) != 0) continue;
                    var other = corners[i | bit];
                    var otherZ = camera.WorldToViewportPoint(other).z;
                    foreach (float plane in new[] { camera.nearClipPlane, camera.farClipPlane })
                        if ((a.z < plane && otherZ > plane) || (a.z > plane && otherZ < plane))
                            points.Add(camera.WorldToViewportPoint(Vector3.Lerp(corners[i], other, (plane - a.z) / (otherZ - a.z))));
                }
            }
            if (points.Count > 0)
            {
                float left = Mathf.Clamp01(points.Min(p => p.x)), right = Mathf.Clamp01(points.Max(p => p.x));
                float bottom = Mathf.Clamp01(points.Min(p => p.y)), top = Mathf.Clamp01(points.Max(p => p.y));
                row["viewportRect"] = new[] { left, bottom, right, top };
                row["viewportArea"] = (right - left) * (top - bottom);
                int hits = 0, blocked = 0;
                var blockers = new HashSet<string>();
                if ((bool)row["inFrustum"] && right > left && top > bottom)
                    for (int ix = 0; ix < 3; ix++)
                        for (int iy = 0; iy < 3; iy++)
                        {
                            var ray = camera.ViewportPointToRay(new Vector3(Mathf.Lerp(left, right, (ix + .5f) / 3), Mathf.Lerp(bottom, top, (iy + .5f) / 3), 0));
                            if (!b.IntersectRay(ray, out var depth)) continue;
                            hits++;
                            Renderer nearest = null;
                            foreach (var other in visible)
                                if (other != renderer && other.bounds.IntersectRay(ray, out var d) && d < depth - .0001f)
                                { nearest = other; depth = d; }
                            if (nearest) { blocked++; blockers.Add(ToolRegistry.GetObjectId(nearest.gameObject)); }
                        }
                row["boundsSamples"] = hits;
                row["blockedSamples"] = blocked;
                row["blockerIds"] = blockers.OrderBy(id => id).ToArray();
            }
            if (candidate)
            {
                var top = new Vector3(b.center.x, b.max.y, b.center.z);
                row["topCenter"] = Vec(top);
                row["footprintXZ"] = new[] { b.size.x, b.size.z };
                var ray = new Ray(top + Vector3.up * .05f, Vector3.down);
                var collider = renderer.GetComponent<Collider>();
                if (collider && collider.enabled && !collider.isTrigger && collider.Raycast(ray, out var hit, b.size.y + .1f))
                {
                    row["surfacePoint"] = Vec(hit.point);
                    row["surfaceNormal"] = Vec(hit.normal);
                    row["slopeDegrees"] = Vector3.Angle(hit.normal, Vector3.up);
                }
            }
            return row;
        }
    }
}
#endif
