#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEngine;
using A = UnityMCP.GraphAuthoringApi;
using Road = UnityMCP.UnityMcpRoad;

namespace UnityMCP
{
    internal static partial class SplineRoadTools
    {
        sealed class Frame
        {
            public Vector3 P, R, U, F;
            public float Distance;
            public Vector3 Point(float x, float y) => P + x * R + y * U;
        }

        // Separate deck and trim so painted stripes never create collider steps.
        sealed class Surface
        {
            public readonly List<Vector3> Vertices = new List<Vector3>();
            public readonly List<Vector3> Normals = new List<Vector3>();
            public readonly List<Vector2> UV = new List<Vector2>();
            public readonly List<int>[] Faces;
            public Surface(int count) => Faces = Enumerable.Range(0, count).Select(i => new List<int>()).ToArray();

            public void Strip(Frame[] frames, float x, float y, float x1, float y1, int slot)
            {
                int tiles = Mathf.Max(1, Mathf.RoundToInt(frames.Last().Distance / 4));
                foreach (var f in frames)
                {
                    int i = Vertices.Count;
                    Vertices.Add(f.Point(x, y));
                    Vertices.Add(f.Point(x1, y1));
                    var normal = ((x1 - x) * f.U - (y1 - y) * f.R).normalized;
                    Normals.Add(normal);
                    Normals.Add(normal);
                    float v = tiles * f.Distance / frames.Last().Distance;
                    UV.Add(new Vector2(0, v));
                    UV.Add(new Vector2(1, v));
                    if (f != frames[0]) Faces[slot].AddRange(new[] { i-2, i, i-1, i-1, i, i+1 });
                }
            }

            public Mesh Create(string key)
            {
                var m = new Mesh { name = key };
                m.SetVertices(Vertices);
                m.SetNormals(Normals);
                m.SetUVs(0, UV);
                m.subMeshCount = Faces.Length;
                for (int i = 0; i < Faces.Length; i++) m.SetTriangles(Faces[i], i);
                m.RecalculateBounds();
                m.RecalculateTangents();
                return m;
            }

            public string Hash() => Fingerprint(Vertices, Normals, UV, Faces);
            public static string Fingerprint(Mesh m) => Fingerprint(m.vertices, m.normals, m.uv,
                Enumerable.Range(0, m.subMeshCount).Select(i => (IList<int>)m.GetTriangles(i)));

            static string Fingerprint(IList<Vector3> points, IList<Vector3> normals, IList<Vector2> uv, IEnumerable<IList<int>> faces)
            {
                using (var buffer = new MemoryStream())
                using (var writer = new BinaryWriter(buffer))
                using (var sha = SHA256.Create())
                {
                    foreach (var list in new[] { points, normals })
                    {
                        writer.Write(list.Count);
                        foreach (var v in list) { writer.Write(v.x); writer.Write(v.y); writer.Write(v.z); }
                    }
                    writer.Write(uv.Count);
                    foreach (var v in uv) { writer.Write(v.x); writer.Write(v.y); }
                    foreach (var list in faces)
                    {
                        writer.Write(list.Count);
                        foreach (int i in list) writer.Write(i);
                    }
                    return BitConverter.ToString(sha.ComputeHash(buffer.ToArray())).Replace("-", "").ToLowerInvariant();
                }
            }
        }

        // Every sampled quad must be convex in XZ. The separating-axis test
        // rejects overlapping non-neighbours, including hairpins with clear centrelines.
        sealed class Footprint
        {
            readonly Vector2[] q;
            readonly Rect bounds;
            static Vector2 XZ(Vector3 p) => new Vector2(p.x, p.z);
            public Footprint(Frame a, Frame b, float w)
            {
                q = new[] { XZ(a.Point(-w, 0)), XZ(b.Point(-w, 0)), XZ(b.Point(w, 0)), XZ(a.Point(w, 0)) };
                bounds = Rect.MinMaxRect(q.Min(p => p.x), q.Min(p => p.y), q.Max(p => p.x), q.Max(p => p.y));
                for (int i = 0; i < 4; i++)
                {
                    var edge = q[(i+1)%4] - q[i];
                    var next = q[(i+2)%4] - q[(i+1)%4];
                    A.Require(edge.x * next.y - edge.y * next.x < -.00001f,
                        "Folded road profile. Reduce width or soften the curve.");
                }
            }
            bool Outside(Footprint other)
            {
                for (int i = 0; i < 4; i++)
                {
                    var edge = q[(i+1)%4] - q[i];
                    bool separate = true;
                    foreach (var p in other.q)
                    {
                        var d = p - q[i];
                        if (edge.x * d.y - edge.y * d.x <= 0) { separate = false; break; }
                    }
                    if (separate) return true;
                }
                return false;
            }
            public bool Hits(Footprint other) => bounds.xMin <= other.bounds.xMax && bounds.xMax >= other.bounds.xMin &&
                bounds.yMin <= other.bounds.yMax && bounds.yMax >= other.bounds.yMin && !Outside(other) && !other.Outside(this);
        }

        sealed class Layout
        {
            public readonly List<Part> Parts = new List<Part>();
            public readonly List<Vector3> Camera = new List<Vector3>();
            public readonly List<Frame> Centerline = new List<Frame>();
            public float Length, Grade, Seam, MaxSpacing;
            public int Triangles, Posts;

            public Layout(Road.Shape shape)
            {
                float w = shape.width * .5f;
                var knots = shape.knots;
                var tangents = new Vector3[knots.Count];
                for (int i = 0; i < knots.Count; i++)
                {
                    int lo = Math.Max(0, i-1), hi = Math.Min(knots.Count-1, i+1);
                    tangents[i] = knots[i].manual ? knots[i].tangent : (knots[hi].position - knots[lo].position) / (hi - lo);
                }
                var footprints = new List<Footprint>();
                Frame last = null;
                for (int i = 0; i < knots.Count-1; i++)
                {
                    var a = knots[i];
                    var b = knots[i+1];
                    var d = b.position - a.position;
                    var m = tangents[i];
                    var n = tangents[i+1];
                    var frames = new Frame[shape.samples+1];
                    for (int j = 0; j <= shape.samples; j++)
                    {
                        float t = j / (float)shape.samples, s = 1 - t;
                        var p = a.position + t*t*(3-2*t)*d + s*s*t*m - t*t*s*n;
                        var forward = 6*t*s*d + s*(1-3*t)*m + t*(3*t-2)*n;
                        if (j == shape.samples) p = b.position;
                        float flat = new Vector2(forward.x, forward.z).magnitude;
                        A.Require(flat > .001f, "Degenerate or vertical road tangent.");
                        Grade = Mathf.Max(Grade, Mathf.Abs(forward.y) / flat);
                        A.Require(Grade <= shape.maxGrade + .00001f, "Road exceeds maxGrade (rise/run).");
                        forward.Normalize();
                        float bank = Mathf.SmoothStep(a.bank, b.bank, t);
                        var right = Quaternion.AngleAxis(bank, forward) * Vector3.Cross(Vector3.up, forward).normalized;
                        var f = new Frame { P = p, F = forward, R = right, U = Vector3.Cross(forward, right).normalized };
                        if (j > 0)
                        {
                            var prev = frames[j-1];
                            float step = Vector3.Distance(prev.P, p);
                            A.Require(step > .01f && step <= 20 && Vector3.Dot(prev.F, f.F) >= .9f,
                                "Road sample spacing or curvature is unsafe. Adjust samples, knots or tangents.");
                            f.Distance = prev.Distance + step;
                            var footprint = new Footprint(prev, f, w);
                            for (int k = 0; k < footprints.Count - 1; k++)
                                A.Require(!footprint.Hits(footprints[k]), "Self-intersecting road profile in XZ.");
                            footprints.Add(footprint);
                        }
                        if (j == 0 && last != null)
                        {
                            foreach (int side in new[] { -1, 1 }) Seam = Mathf.Max(Seam,
                                Vector3.Distance(last.Point(side*w, 0), f.Point(side*w, 0)));
                            A.Require(Seam <= .0001f, "Road seam exceeds tolerance.");
                        }
                        else
                        {
                            Camera.Add(p + f.U * shape.cameraHeight);
                            Centerline.Add(f);
                        }
                        frames[j] = f;
                        last = f;
                    }
                    Length += last.Distance;
                    var deck = new Surface(1);
                    deck.Strip(frames, -w, 0, w, 0, 0);
                    var trim = new Surface(2);
                    trim.Strip(frames, -.065f, .012f, .065f, .012f, 0);
                    foreach (int side in new[] { -1, 1 })
                    {
                        float line = side * (w - .48f);
                        trim.Strip(frames, line-.05f, .012f, line+.05f, .012f, 0);
                        float x = side * (w - .15f), l = x-.055f, r = x+.055f;
                        trim.Strip(frames, l, .9f, r, .9f, 1);
                        trim.Strip(frames, r, .9f, r, .68f, 1);
                        trim.Strip(frames, r, .68f, l, .68f, 1);
                        trim.Strip(frames, l, .68f, l, .9f, 1);
                        AddPosts(frames, i, side, x, shape.railSpacing, i == 0);
                    }
                    Parts.Add(new Part { Key = "Deck-" + i, Geometry = deck, Hash = deck.Hash(), Deck = true });
                    Parts.Add(new Part { Key = "Trim-" + i, Geometry = trim, Hash = trim.Hash() });
                    Triangles += shape.samples * 24;
                }
                if (shape.nativeCamera) Parts.Add(new Part { Key = "CameraPath", Camera = true, Hash = PathHash(Camera) });
            }

            void AddPosts(Frame[] frames, int section, int side, float x, float spacing, bool first)
            {
                var arc = new float[frames.Length];
                for (int j = 1; j < arc.Length; j++) arc[j] = arc[j-1] +
                    Vector3.Distance(frames[j-1].Point(x, 0), frames[j].Point(x, 0));
                int count = Mathf.CeilToInt(arc.Last() / spacing);
                A.Require(count > 0 && Posts + count + (first ? 1 : 0) <= 512,
                    "Limit of 512 posts exceeded. Increase railSpacing or shorten the route.");
                MaxSpacing = Mathf.Max(MaxSpacing, arc.Last()/count);
                int k = 1;
                for (int j = first ? 0 : 1; j <= count; j++)
                {
                    float d = j * arc.Last() / count;
                    while (k < arc.Length - 1 && arc[k] < d) k++;
                    float t = Mathf.InverseLerp(arc[k-1], arc[k], d);
                    var a = frames[k-1];
                    var b = frames[k];
                    var rotation = Quaternion.LookRotation(Vector3.Lerp(a.F, b.F, t), Vector3.Lerp(a.U, b.U, t));
                    Parts.Add(new Part { Key = $"Post-{section}-{(side < 0 ? "L" : "R")}-{j}", Rotation = rotation,
                        Position = Vector3.Lerp(a.Point(x, 0), b.Point(x, 0), t) });
                    Posts++;
                }
            }
        }
    }
}
#endif
