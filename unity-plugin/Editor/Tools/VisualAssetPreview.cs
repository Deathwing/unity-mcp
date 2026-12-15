#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    // Geometry-only search evidence. No prefab instances, preview scenes,
    // custom inspector callbacks, shader execution or generated project files.
    internal static class VisualAssetPreview
    {
        const int Side = 32;
        static readonly string[] Extensions = { ".prefab", ".mat", ".fbx", ".obj" };
        static readonly Quaternion View = Quaternion.Euler(22, -32, 0);

        // A prefab's own importer hash can remain unchanged when an external
        // mesh changes. Fingerprint each referenced import, ordered by GUID.
        static string Fingerprint(string path)
        {
            var dependencies = AssetDatabase.GetDependencies(path,true);
            if (dependencies.Length > 256) throw new ArgumentException("Dependency limit");
            var versions = dependencies.Append(path).Distinct(StringComparer.Ordinal)
                .Select(p => AssetDatabase.AssetPathToGUID(p) + ":" + AssetDatabase.GetAssetDependencyHash(p))
                .OrderBy(v => v,StringComparer.Ordinal);
            return Hash128.Compute(string.Join("|",versions)).ToString();
        }

        internal static Map Run(Map args)
        {
            if (!SceneAuthoringPlan.Stable || EditorApplication.isUpdating)
                throw new ArgumentException("Thumbnail indexing requires stable Edit mode.");
            var rows = new List<object>();
            foreach (var item in SceneAuthoringPlan.List(args, "assets", 1, 16))
            {
                McpCancellation.ThrowIfCancellationRequested();
                var input = SceneAuthoringPlan.Fields(item, "thumbnail", "path", "guid", "dependencyHash");
                string path = ToolRegistry.GetString(input, "path", ""), guid = ToolRegistry.GetString(input, "guid", "");
                if (path.Length > 512 || !path.StartsWith("Assets/", StringComparison.Ordinal) ||
                    path.Contains("\\") || path.Contains(":") || path.Any(char.IsControl) ||
                    path.Split('/').Any(s => s == "" || s == "." || s == "..") ||
                    !Extensions.Contains(Path.GetExtension(path).ToLowerInvariant()) ||
                    !Guid.TryParseExact(guid, "N", out _))
                    throw new ArgumentException("Expected an Assets prefab, model or material path and GUID.");
                var row = new Map { ["guid"] = guid, ["path"] = path };
                rows.Add(row);
                try
                {
                    if (AssetDatabase.GUIDToAssetPath(guid) != path || AssetDatabase.AssetPathToGUID(path) != guid)
                        throw new ArgumentException("Identity changed");
                    string current = Path.GetDirectoryName(Application.dataPath);
                    foreach (string part in path.Split('/'))
                    {
                        current = Path.Combine(current,part);
                        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                            throw new ArgumentException("Linked path");
                    }
                    var hash = Fingerprint(path);
                    row["dependencyHash"] = hash;
                    if (hash == ToolRegistry.GetString(input, "dependencyHash", ""))
                    {
                        row["unchanged"] = true;
                        continue;
                    }
                    var asset = AssetDatabase.LoadMainAssetAtPath(path);
                    if (asset is Material material) Swatch(material, row);
                    else if (asset is GameObject go) Model(go, row);
                    else throw new ArgumentException("Missing imported asset");
                    if (hash != Fingerprint(path))
                        throw new ArgumentException("Dependency changed");
                }
                catch (Exception ex) when (ex is ArgumentException || ex is UnityException || ex is IndexOutOfRangeException ||
                    ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
                {
                    row.Remove("rgba");
                    row["unavailable"] = true;
                }
            }
            return new Map { ["items"] = rows };
        }

        static Color Tint(Material material)
        {
            if (material)
                foreach (var key in new[] { "_BaseColor", "_Color" })
                    if (material.HasProperty(key)) return material.GetColor(key);
            return new Color(.72f, .72f, .72f);
        }

        static void Set(byte[] pixels, int i, Color tint, float brightness)
        {
            Color32 c = tint * brightness;
            pixels[i*4] = c.r;
            pixels[i*4+1] = c.g;
            pixels[i*4+2] = c.b;
            pixels[i*4+3] = 255;
        }

        static void Swatch(Material material, Map row)
        {
            if (!material.HasProperty("_BaseColor") && !material.HasProperty("_Color"))
                throw new ArgumentException("No base color");
            var bytes = new byte[Side*Side*4];
            var tint = Tint(material);
            for (int i=0; i<Side*Side; i++) Set(bytes, i, tint, 1);
            row["shader"] = material.shader ? material.shader.name : "";
            row["rgba"] = Convert.ToBase64String(bytes);
        }

        static void Model(GameObject root, Map row)
        {
            var pieces = new List<(Vector3[] points, int[] indices, Color tint)>();
            var materials = new HashSet<string>();
            var world = new Bounds();
            var projected = new Bounds();
            int triangles = 0, vertices = 0, nodes = 1;
            var queue = new Stack<Transform>();
            queue.Push(root.transform);
            while (queue.Count > 0)
            {
                var t = queue.Pop();
                if (t != root.transform && !t.gameObject.activeSelf) continue;
                if ((nodes += t.childCount) > 1024) throw new ArgumentException("Hierarchy too large");
                foreach (Transform child in t) queue.Push(child);
                var renderer = t.GetComponent<MeshRenderer>();
                var filter = t.GetComponent<MeshFilter>();
                if (!renderer || !renderer.enabled || !filter || !filter.sharedMesh) continue;
                var mesh = filter.sharedMesh;
                if ((vertices += mesh.vertexCount) > 60000 || mesh.subMeshCount > 64 || pieces.Count + mesh.subMeshCount > 256)
                    throw new ArgumentException("Mesh budget");
#if UNITY_6000_0_OR_NEWER
                using var snapshot = UnityEditor.MeshUtility.AcquireReadOnlyMeshData(mesh);
                var data = snapshot[0];
                Vector3[] points;
                using (var buffer = new Unity.Collections.NativeArray<Vector3>(mesh.vertexCount, Unity.Collections.Allocator.Temp))
                {
                    data.GetVertices(buffer);
                    points = buffer.ToArray();
                }
#else
                if (!mesh.isReadable) throw new ArgumentException("Unreadable mesh");
                var points = mesh.vertices;
#endif
                var matrix = t.localToWorldMatrix;
                for (int i=0; i<points.Length; i++)
                {
                    var p = matrix.MultiplyPoint3x4(points[i]);
                    if (!(p.sqrMagnitude < 1e14f)) throw new ArgumentException("Invalid geometry");
                    points[i] = View * p;
                    if (vertices == points.Length && i == 0)
                    {
                        world.center = p;
                        projected.center = points[i];
                    }
                    world.Encapsulate(p);
                    projected.Encapsulate(points[i]);
                }
                var slots = renderer.sharedMaterials;
                for (int s=0; s<mesh.subMeshCount; s++)
                {
                    long count = mesh.GetIndexCount(s);
                    if (mesh.GetTopology(s) != MeshTopology.Triangles || count%3 != 0 || count/3 + triangles > 60000)
                        throw new ArgumentException("Unsupported mesh topology or triangle count");
                    triangles += (int)(count/3);
                    Material material = s < slots.Length ? slots[s] : null;
                    if (material && materials.Count < 8) materials.Add(material.name);
#if UNITY_6000_0_OR_NEWER
                    using (var indices = new Unity.Collections.NativeArray<int>((int)count, Unity.Collections.Allocator.Temp))
                    {
                        data.GetIndices(indices,s);
                        pieces.Add((points,indices.ToArray(),Tint(material)));
                    }
#else
                    pieces.Add((points,mesh.GetTriangles(s),Tint(material)));
#endif
                }
            }
            var extent = Mathf.Max(projected.size.x,projected.size.y);
            if (!(extent > 0)) throw new ArgumentException("Empty geometry");
            float scale = (Side-2f)/extent;
            var z = Enumerable.Repeat(float.PositiveInfinity,Side*Side).ToArray();
            var pixels = new byte[Side*Side*4];
            int budget = 2000000;
            Vector3 Project(Vector3 point)
            {
                var p = (point-projected.center)*scale;
                return new Vector3(Side*.5f+p.x,Side*.5f-p.y,p.z);
            }
            foreach (var part in pieces)
                for (int i=0; i<part.indices.Length; i+=3)
                {
                    if ((i & 1023) == 0) McpCancellation.ThrowIfCancellationRequested();
                    var a = Project(part.points[part.indices[i]]);
                    var b = Project(part.points[part.indices[i+1]]);
                    var c = Project(part.points[part.indices[i+2]]);
                    var u = b-a;
                    var v = c-a;
                    var n = Vector3.Cross(u,v);
                    if (Mathf.Abs(n.z)<.00001f) continue;
                    var brightness = .48f+.52f*Mathf.Abs(Vector3.Dot(n.normalized,new Vector3(-.25f,-.5f,-.82f)));
                    var min = Vector3.Min(a,Vector3.Min(b,c));
                    var max = Vector3.Max(a,Vector3.Max(b,c));
                    int left = Mathf.Max(0,Mathf.FloorToInt(min.x)), right = Mathf.Min(Side,Mathf.CeilToInt(max.x));
                    int top = Mathf.Max(0,Mathf.FloorToInt(min.y)), bottom = Mathf.Min(Side,Mathf.CeilToInt(max.y));
                    if ((budget -= (right-left)*(bottom-top)) < 0) throw new ArgumentException("Raster work limit");
                    for (int y=top; y<bottom; y++)
                        for (int x=left; x<right; x++)
                        {
                            var px = x+.5f-a.x;
                            var py = y+.5f-a.y;
                            var s = (px*v.y-py*v.x)/n.z;
                            var t = (u.x*py-u.y*px)/n.z;
                            if (s < -.00001f || t < -.00001f || s+t > 1.00001f) continue;
                            var index = y*Side+x;
                            var depth = a.z+s*u.z+t*v.z;
                            if (depth >= z[index]) continue;
                            z[index] = depth;
                            Set(pixels,index,part.tint,brightness);
                        }
                }
            row["rgba"] = Convert.ToBase64String(pixels);
            row["size"] = new List<object> { world.size.x,world.size.y,world.size.z };
            row["materials"] = materials.OrderBy(m=>m,StringComparer.Ordinal).ToList();
            row["triangles"] = triangles;
        }
    }
}
#endif
