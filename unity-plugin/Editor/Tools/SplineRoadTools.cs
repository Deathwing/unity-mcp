#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
#if UNITY_MCP_HAS_SPLINES
using UnityEngine.Splines;
#endif
using A = UnityMCP.GraphAuthoringApi;
using Plan = UnityMCP.SceneAuthoringPlan;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Road = UnityMCP.UnityMcpRoad;

namespace UnityMCP
{
    internal static partial class SplineRoadTools
    {
        const string Label = "Build spline road";
#if UNITY_MCP_HAS_SPLINES
        static readonly bool Native = true;
#else
        static readonly bool Native = false;
#endif

        sealed class Part
        {
            public string Key, Hash;
            public Surface Geometry;
            public bool Deck, Camera;
            public Vector3 Position, Scale = Vector3.one;
            public Quaternion Rotation = Quaternion.identity;
            public Road.Piece Prior;
            public bool Changed => Prior == null || Prior.hash != Hash;
        }

        static float[] V(Vector3 p) => new[] { p.x, p.y, p.z };
        static string PathHash(IEnumerable<Vector3> path) => Plan.Hash(new Map { ["path"] = path.Select(V).ToArray() });
        static Vector3 Triple(Map args, string key)
        {
            var v = Plan.List(args, key, 3, 3);
            A.Require(v.All(n => !(n is string) && SerializedEdit.TryDouble(n, out var f) && Math.Abs(f) <= 10000),
                $"{key} needs three coordinates within ±10000.");
            return new Vector3(Convert.ToSingle(v[0]), Convert.ToSingle(v[1]), Convert.ToSingle(v[2]));
        }

        static Road.Knot Knot(object raw)
        {
            var k = Plan.Fields(raw, "knot", "position", "bank", "tangent");
            bool manual = k.ContainsKey("tangent");
            return new Road.Knot { position = Triple(k, "position"), bank = (float)Plan.Number(k, "bank", 0, -35, 35),
                manual = manual, tangent = manual ? Triple(k, "tangent") : Vector3.zero };
        }

        static Road.Shape Read(Map args, Road marker, Map options)
        {
            var s = marker ? JsonUtility.FromJson<Road.Shape>(JsonUtility.ToJson(marker.shape)) : new Road.Shape();
            if (options.ContainsKey("knots")) s.knots = Plan.List(options, "knots", 2, 32).Select(Knot).ToList();
            if (options.TryGetValue("edit", out var raw))
            {
                A.Require(marker && !options.ContainsKey("knots"), "edit requires rootId and cannot accompany knots.");
                var edit = Plan.Fields(raw, "edit", "index", "position", "tangent", "bank");
                int i = Plan.Integer(edit, "index", -1, 0, s.knots.Count - 1);
                A.Require(i >= 0 && edit.Count > 1, "Supply a zero-based knot index and changes.");
                var k = s.knots[i];
                if (edit.ContainsKey("position")) k.position = Triple(edit, "position");
                if (edit.ContainsKey("tangent"))
                {
                    k.manual = !Equals(edit["tangent"], "auto");
                    k.tangent = k.manual ? Triple(edit, "tangent") : Vector3.zero;
                }
                k.bank = (float)Plan.Number(edit, "bank", k.bank, -35, 35);
            }
            s.width = (float)Plan.Number(args, "width", s.width, 2, 64);
            s.samples = Plan.Integer(options, "samples", s.samples, 4, 32);
            s.maxGrade = (float)Plan.Number(options, "maxGrade", s.maxGrade, .001, 1);
            s.cameraHeight = (float)Plan.Number(options, "cameraHeight", s.cameraHeight, .1, 50);
            s.railSpacing = (float)Plan.Number(options, "railSpacing", s.railSpacing, .5, 25);
            if (options.TryGetValue("nativeCamera", out var camera))
            {
                A.Require(camera is bool, "nativeCamera requires a boolean.");
                s.nativeCamera = (bool)camera;
            }
            if (options.TryGetValue("railPrefab", out var prefab))
            {
                A.Require(prefab is string, "railPrefab requires a prefab asset path.");
                s.railPrefab = (string)prefab;
            }
            A.Require(s.knots.Count >= 2 && s.knots.Count <= 32 && s.knots.All(k => k != null &&
                Mathf.Abs(k.bank) <= 35 && k.position.magnitude <= 18000 && k.tangent.magnitude <= 18000),
                "Provide 2–32 finite road knots with bank within ±35 degrees.");
            A.Require(s.width >= 2 && s.width <= 64 && s.samples >= 4 && s.samples <= 32 && s.maxGrade >= .001f &&
                s.maxGrade <= 1 && s.cameraHeight >= .1f && s.cameraHeight <= 50 && s.railSpacing >= .5f && s.railSpacing <= 25,
                "Invalid stored road settings. Check width, samples, maxGrade, cameraHeight and railSpacing.");
            return s;
        }

        static string NativeHash(GameObject go)
        {
#if UNITY_MCP_HAS_SPLINES
            var c = go.GetComponent<SplineContainer>();
            A.Require(c && c.Splines.Count == 1 && !c.Spline.Closed, "The generated camera spline has changed.");
            var points = new List<Vector3>();
            for (int i = 0; i < c.Spline.Count; i++)
            {
                A.Require(c.Spline.GetTangentMode(i) == TangentMode.Linear, "Camera path tangents have changed.");
                points.Add(c.Spline[i].Position);
            }
            return PathHash(points);
#else
            throw new ArgumentException("The generated camera spline requires com.unity.splines.");
#endif
        }

        static void Validate(Road.Piece piece, GameObject root, GameObject prefab)
        {
            var go = piece.instance;
            A.Require(go && go.transform.parent == root.transform && go.transform.localPosition == piece.position &&
                go.transform.localRotation == piece.rotation && go.transform.localScale == piece.scale,
                $"Owned object '{piece.key}' moved, was deleted or was reparented. Restore it before regenerating.");
            if (piece.key.StartsWith("Post-", StringComparison.Ordinal) && prefab)
            {
                A.Require(PrefabUtility.GetCorrespondingObjectFromSource(go) == prefab &&
                    PrefabUtility.GetPrefabInstanceStatus(go) == PrefabInstanceStatus.Connected,
                    "Rail post prefab identity changed. Restore the original or use another root.");
                return;
            }
            A.Require(!PrefabUtility.IsPartOfPrefabInstance(go), "Generated road geometry cannot be replaced by prefab instances.");
            if (piece.key == "CameraPath")
                A.Require(NativeHash(go) == piece.hash, "The generated camera spline has changed.");
            else if (!piece.key.StartsWith("Post-", StringComparison.Ordinal))
            {
                var filter = go.GetComponent<MeshFilter>();
                var collider = go.GetComponent<MeshCollider>();
                A.Require(piece.mesh && !EditorUtility.IsPersistent(piece.mesh) && filter && filter.sharedMesh == piece.mesh &&
                    go.GetComponent<MeshRenderer>() && (piece.key.StartsWith("Trim-", StringComparison.Ordinal) ||
                    (collider && collider.sharedMesh == piece.mesh)) && Surface.Fingerprint(piece.mesh) == piece.hash,
                    "Generated mesh or collider changed. Restore it before regenerating.");
            }
        }

        static bool SafeRemove(Road.Piece piece, GameObject prefab)
        {
            var go = piece.instance;
            if (PrefabUtility.IsPartOfPrefabInstance(go))
                return prefab && !PrefabUtility.HasPrefabInstanceAnyOverrides(go, false) &&
                    !go.GetComponentsInChildren<Transform>(true).Any(t => t != go.transform &&
                        (PrefabUtility.IsAddedGameObjectOverride(t.gameObject) || !PrefabUtility.GetCorrespondingObjectFromSource(t.gameObject)));
            if (go.transform.childCount != 0) return false;
            var components = go.GetComponents<Component>();
            if (piece.key == "CameraPath") return components.Length == 2;
            int count = piece.key.StartsWith("Trim-", StringComparison.Ordinal) ? 3 : 4;
            return components.Length == count && go.GetComponent<MeshFilter>() && go.GetComponent<MeshRenderer>() &&
                (count == 3 || (piece.mesh ? (Component)go.GetComponent<MeshCollider>() : go.GetComponent<BoxCollider>()));
        }

        internal static object Run(Map args, string action)
        {
            A.Require(A.Str(args, "recipe") == "road", "spline requires recipe road.");
            foreach (var key in new[] { "lockedAreas", "palette", "prefabPath", "length", "height", "seed", "density" })
                A.Require(!args.ContainsKey(key), $"Spline roads do not use {key}.");
            var options = Plan.Fields(args["spline"], "spline", "knots", "edit", "railSpacing", "samples", "maxGrade",
                "cameraHeight", "nativeCamera", "railPrefab", "includePath", "grading");
            var root = args.ContainsKey("rootId") ? LabInputs.Id(args["rootId"]) : null;
            var marker = root ? root.GetComponent<Road>() : null;
            A.Require(!args.ContainsKey("rootId") || (marker && !root.transform.parent && root.transform.rotation == Quaternion.identity &&
                root.transform.localScale == Vector3.one && !PrefabUtility.IsPartOfPrefabInstance(root)),
                "Use a generated spline road scene root with identity rotation and unit scale outside prefab instances.");
            var scene = root ? root.scene : SceneManager.GetActiveScene();
            A.Require(scene.IsValid() && scene.isLoaded && !EditorSceneManager.IsPreviewScene(scene), "Use a loaded scene.");
            string name = Plan.Name(ToolRegistry.GetString(args, "name", root ? root.name : "Road"), "name");
            A.Require(root ? root.name == name : !Plan.ChildNamed(scene, null, name), "Use the existing root name or an unused new name.");
            var origin = root ? root.transform.position : Vector3.zero;
            if (root) A.Require(!args.ContainsKey("x") && !args.ContainsKey("y") && !args.ContainsKey("z"), "The existing root defines the anchor.");
            else for (int i = 0; i < 3; i++) origin[i] = (float)Plan.Number(args, "xyz"[i].ToString(), 0, -100000, 100000);
            var shape = Read(args, marker, options);
            if (shape.nativeCamera && !Native)
                return ToolError.NotSupported("nativeCamera needs com.unity.splines. Omit it and use includePath for sampled points.");
            GameObject prefab = null;
            if (!string.IsNullOrEmpty(shape.railPrefab))
            {
                A.Require(shape.railPrefab.StartsWith("Assets/", StringComparison.Ordinal) && !shape.railPrefab.Contains("..") &&
                    shape.railPrefab.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase), "railPrefab needs an Assets/*.prefab path.");
                prefab = AssetDatabase.LoadAssetAtPath<GameObject>(shape.railPrefab);
                A.Require(prefab && PrefabUtility.IsPartOfPrefabAsset(prefab) && prefab.activeSelf &&
                    prefab.GetComponentInChildren<Renderer>(true) && prefab.GetComponentsInChildren<Transform>(true).Length <= 64,
                    "Use a visible rail post prefab with at most 64 transforms.");
            }
            var layout = new Layout(shape);
            var existing = new Dictionary<string, Road.Piece>();
            var state = new List<object>();
            if (marker)
            {
                foreach (var piece in marker.pieces)
                {
                    Validate(piece, root, prefab);
                    existing.Add(piece.key, piece);
                    state.Add(new object[] { piece.key, piece.hash, ToolRegistry.GetObjectId(piece.instance),
                        piece.mesh ? ToolRegistry.GetObjectId(piece.mesh) : "", piece.instance.name, V(piece.position) });
                }
                A.Require(marker.materials != null && marker.materials.Length == 3 && marker.materials.All(m => m),
                    "Restore the generated road materials before regeneration.");
            }
            foreach (var part in layout.Parts)
            {
                if (part.Hash == null)
                {
                    if (prefab) part.Scale = prefab.transform.localScale;
                    else
                    {
                        part.Scale = new Vector3(.13f, .9f, .13f);
                        part.Position += part.Rotation * Vector3.up * .45f;
                    }
                    part.Hash = Plan.Hash(new Map { ["position"] = V(part.Position), ["rotation"] = V(part.Rotation.eulerAngles),
                        ["scale"] = V(part.Scale), ["prefab"] = shape.railPrefab });
                }
                if (existing.TryGetValue(part.Key, out part.Prior)) existing.Remove(part.Key);
                else A.Require(!root || !Plan.ChildNamed(scene, root.transform, part.Key), "An unowned object uses " + part.Key + ".");
            }
            foreach (var old in existing.Values) A.Require(SafeRemove(old, prefab),
                "A retired section has overrides, extra components or children. Preserve them outside the generated hierarchy first.");
            var changed = layout.Parts.Where(p => p.Changed).ToList();
            var report = new Map {
                ["sceneHandle"] = scene.handle, ["scene"] = scene.path, ["recipe"] = "road", ["name"] = name, ["anchor"] = V(origin),
                ["rootId"] = root ? ToolRegistry.GetObjectId(root) : null, ["nativeAvailable"] = Native,
                ["nativeCamera"] = shape.nativeCamera, ["cameraSamples"] = layout.Camera.Count, ["cameraHash"] = PathHash(layout.Camera),
                ["length"] = layout.Length, ["maxGrade"] = layout.Grade, ["maxSeam"] = layout.Seam, ["maxRailSpacing"] = layout.MaxSpacing,
                ["triangles"] = layout.Triangles, ["posts"] = layout.Posts, ["sections"] = shape.knots.Count-1,
                ["shape"] = MiniJSON.Deserialize(JsonUtility.ToJson(shape)), ["prior"] = marker ? A.Hash(JsonUtility.ToJson(marker.shape)) : null,
                ["ownershipHash"] = Plan.Hash(new Map { ["state"] = state }),
                ["geometryHash"] = Plan.Hash(new Map { ["parts"] = layout.Parts.Select(p => p.Hash).ToArray() }),
                ["railAssetHash"] = prefab ? AssetDatabase.GetAssetDependencyHash(shape.railPrefab).ToString() : null,
                ["createCount"] = changed.Count(p => p.Prior == null), ["updateCount"] = changed.Count(p => p.Prior != null),
                ["preserveCount"] = layout.Parts.Count - changed.Count, ["removeCount"] = existing.Count,
                ["changedSections"] = changed.Where(p => p.Deck).Select(p => p.Key).ToArray(),
                ["remove"] = existing.Keys.ToArray()
            };
            var grading = options.TryGetValue("grading", out var settings)
                ? new Grading(settings, scene, layout.Centerline, origin, shape.width) : null;
            if (grading != null) report["grading"] = grading.Report;
            var hash = Plan.Hash(report);
            report["planHash"] = hash;
            report["applied"] = false;
            if (ToolRegistry.GetBool(options, "includePath")) report["points"] = layout.Camera.Select(p => V(p+origin)).ToArray();
            if (action == "preview") return report;
            if (A.Str(args, "expectedPlanHash") != hash)
                return ToolError.Make("STALE_PLAN", "Preview this spline road again and pass its planHash.", extra: report);
            if (grading != null && !grading.FitsLimits)
                return ToolError.InvalidArgs("The terrain cut/fill exceeds the requested limits or the heightmap range. Inspect grading in the preview.");
            if ((grading == null || !grading.Changed) && marker && changed.Count == 0 && existing.Count == 0 &&
                JsonUtility.ToJson(marker.shape) == JsonUtility.ToJson(shape) && marker.cameraPoints.SequenceEqual(layout.Camera))
            {
                var camera = layout.Parts.FirstOrDefault(p => p.Camera);
                if (camera != null) report["cameraId"] = ToolRegistry.GetObjectId(camera.Prior.instance);
                report["applied"] = true;
                report["unchanged"] = true;
                return report;
            }
            Plan.WithUndo(Label, () =>
            {
                grading?.Apply();
                if (!root)
                {
                    root = Plan.Create(name, scene, null, Label);
                    root.transform.position = origin;
                    marker = Undo.AddComponent<Road>(root);
                    marker.materials = Materials();
                }
                Undo.RegisterCompleteObjectUndo(marker, Label);
                foreach (var old in existing.Values) Undo.DestroyObjectImmediate(old.instance);
                foreach (var part in changed) Write(part, marker, prefab, layout.Camera);
                marker.shape = shape;
                marker.cameraPoints = layout.Camera;
                marker.pieces = layout.Parts.Select(p => p.Prior).ToList();
                EditorUtility.SetDirty(marker);
                EditorSceneManager.MarkSceneDirty(scene);
                report["rootId"] = ToolRegistry.GetObjectId(root);
                report["applied"] = true;
                var camera = layout.Parts.FirstOrDefault(p => p.Camera);
                if (camera != null) report["cameraId"] = ToolRegistry.GetObjectId(camera.Prior.instance);
            });
            return report;
        }

        static Material[] Materials()
        {
            var pipeline = GraphicsSettings.currentRenderPipeline;
            var template = pipeline ? pipeline.defaultMaterial : AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat");
            A.Require(template, "The render pipeline needs a default material.");
            Material Create(string name, Color color)
            {
                var m = new Material(template) { name = name, color = color };
                Undo.RegisterCreatedObjectUndo(m, Label);
                return m;
            }
            return new[] { Create("Road", new Color(.21f,.23f,.25f)), Create("Paint", new Color(1,.94f,.7f)),
                Create("Steel", new Color(.59f,.64f,.68f)) };
        }

        static void Write(Part part, Road marker, GameObject prefab, List<Vector3> camera)
        {
            bool create = part.Prior == null;
            var scene = marker.gameObject.scene;
            var go = part.Prior?.instance;
            if (create)
            {
                if (part.Geometry != null || part.Camera) go = Plan.Create(part.Key, scene, marker.transform, Label);
                else
                {
                    go = prefab ? (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene) : GameObject.CreatePrimitive(PrimitiveType.Cube);
                    Undo.RegisterCreatedObjectUndo(go, Label);
                    if (go.scene != scene) SceneManager.MoveGameObjectToScene(go, scene);
                    Undo.SetTransformParent(go.transform, marker.transform, Label);
                    go.name = part.Key;
                    if (!prefab) go.GetComponent<MeshRenderer>().sharedMaterial = marker.materials[2];
                }
            }
            Undo.RegisterCompleteObjectUndo(go.transform, Label);
            go.transform.localPosition = part.Position;
            go.transform.localRotation = part.Rotation;
            go.transform.localScale = part.Scale;
            if (PrefabUtility.IsPartOfPrefabInstance(go))
            {
                PrefabUtility.RecordPrefabInstancePropertyModifications(go.transform);
                PrefabUtility.RecordPrefabInstancePropertyModifications(go);
            }
            var entry = new Road.Piece { key = part.Key, instance = go, hash = part.Hash,
                position = part.Position, rotation = part.Rotation, scale = part.Scale };
            if (part.Geometry != null)
            {
                var filter = create ? Undo.AddComponent<MeshFilter>(go) : go.GetComponent<MeshFilter>();
                var renderer = create ? Undo.AddComponent<MeshRenderer>(go) : go.GetComponent<MeshRenderer>();
                if (create) renderer.sharedMaterials = part.Deck ? new[] { marker.materials[0] } :
                    new[] { marker.materials[1], marker.materials[2] };
                entry.mesh = part.Geometry.Create(part.Key);
                Undo.RegisterCreatedObjectUndo(entry.mesh, Label);
                Undo.RegisterCompleteObjectUndo(filter, Label);
                filter.sharedMesh = entry.mesh;
                if (part.Deck)
                {
                    var collider = create ? Undo.AddComponent<MeshCollider>(go) : go.GetComponent<MeshCollider>();
                    Undo.RegisterCompleteObjectUndo(collider, Label);
                    collider.sharedMesh = entry.mesh;
                }
            }
#if UNITY_MCP_HAS_SPLINES
            else if (part.Camera)
            {
                var container = create ? Undo.AddComponent<SplineContainer>(go) : go.GetComponent<SplineContainer>();
                Undo.RegisterCompleteObjectUndo(container, Label);
                var spline = new Spline();
                foreach (var point in camera) spline.Add(new BezierKnot(point), TangentMode.Linear);
                container.Spline = spline;
                EditorUtility.SetDirty(container);
            }
#endif
            part.Prior = entry;
        }
    }
}
#endif
