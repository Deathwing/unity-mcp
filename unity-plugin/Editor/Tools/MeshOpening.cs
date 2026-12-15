#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using Map = System.Collections.Generic.Dictionary<string, object>;
using A = UnityMCP.GraphAuthoringApi;
using Plan = UnityMCP.SceneAuthoringPlan;

namespace UnityMCP
{
    internal static partial class MeshTopologyAuthoring
    {
        // Independent, planar, hard-normal faces. Equal positions are welded
        // for the topology audit while UV and normal seams remain independent.
        sealed class Builder
        {
            readonly List<Vector3> positions = new List<Vector3>();
            readonly List<Vector2> uv = new List<Vector2>();
            readonly List<Vector3> normals = new List<Vector3>();
            readonly List<int>[] slots;

            public Builder(int count) => slots = Enumerable.Range(0,count).Select(_ => new List<int>()).ToArray();

            public void Triangle(Vector3 a, Vector3 b, Vector3 c, int slot)
            {
                A.Require(positions.Count < 120000, "Output exceeds 40000 triangles.");
                var ab = b-a;
                var ac = c-a;
                var normal = Vector3.Cross(ab,ac).normalized;
                // A fixed reference axis gives both triangles of a planar
                // quad the same UV basis even when their first edges differ.
                var axis = Mathf.Abs(normal.y) > .9f ? Vector3.forward : Vector3.up;
                var u = Vector3.Cross(axis,normal).normalized;
                var v = Vector3.Cross(normal, u);
                foreach (var p in new[] { a,b,c })
                {
                    slots[slot].Add(positions.Count);
                    positions.Add(p);
                    normals.Add(normal);
                    uv.Add(new Vector2(Vector3.Dot(p,u), Vector3.Dot(p,v)));
                }
            }

            public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, int slot)
            {
                var n = Vector3.Cross(b-a,c-a);
                A.Require(Vector3.Dot(n,Vector3.Cross(c-a,d-a)) > 0, "Degenerate or folded bridge quad.");
                Triangle(a,b,c,slot);
                Triangle(a,c,d,slot);
            }

            public Mesh Finish()
            {
                var mesh = new Mesh { indexFormat = positions.Count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
                mesh.SetVertices(positions);
                mesh.SetNormals(normals);
                mesh.SetUVs(0,uv);
                mesh.subMeshCount = slots.Length;
                for (int i = 0; i < slots.Length; i++) mesh.SetTriangles(slots[i],i);
                mesh.RecalculateBounds();
                mesh.RecalculateTangents();
                return mesh;
            }
        }

        static Mesh Opening(Map spec, Bounds wall, Map details)
        {
            var low = wall.min;
            var high = wall.max;
            float w = (float)Plan.Number(spec, "width", wall.size.x*.35f, .01, 1000);
            float h = (float)Plan.Number(spec, "height", wall.size.y*.7f, .01, 1000);
            float bottom = (float)Plan.Number(spec,"sill",0,0,1000);
            float mid = wall.center.x + (float)Plan.Number(spec,"offset",0,-1000,1000);
            float bevel = (float)Plan.Number(spec,"bevel",0,0,100);
            float innerL = mid - w*.5f, innerR = mid + w*.5f, innerB = low.y + bottom, innerT = innerB + h;
            A.Require(innerL - bevel > low.x && innerR + bevel < high.x && innerT + bevel < high.y &&
                (bottom == 0 || bottom > bevel) && wall.size.z > 2 * bevel,
                "The opening and bevel must fit inside the wall, leaving jambs, a header and positive throat depth.");
            var builder = new Builder(2);
            int hole = bottom > 0 ? 1 : 0;
            bool Solid(int i,int j) => i >= 0 && i < 3 && j >= 0 && j < hole+2 && (i != 1 || j != hole);
            var levels = bevel == 0 ? new[] { low.z, high.z } :
                new[] { low.z, low.z + bevel, high.z - bevel, high.z };
            Vector3[,] Slice(int k)
            {
                float e = k == 0 || k == levels.Length-1 ? bevel : 0;
                var xs = new[] { low.x,innerL-e,innerR+e,high.x };
                var ys = bottom > 0 ? new[] { low.y,innerB-e,innerT+e,high.y } : new[] { low.y,innerT+e,high.y };
                var points = new Vector3[xs.Length,ys.Length];
                for (int i = 0; i < xs.Length; i++)
                    for (int j = 0; j < ys.Length; j++) points[i,j] = new Vector3(xs[i],ys[j],levels[k]);
                return points;
            }
            var layers = Enumerable.Range(0,levels.Length).Select(Slice).ToArray();
            int bridges = 0;
            for (int i = 0; i < 3; i++)
            for (int j = 0; j < hole+2; j++)
            {
                if (!Solid(i,j)) continue;
                var front = layers.Last();
                var back = layers[0];
                builder.Quad(front[i,j],front[i+1,j],front[i+1,j+1],front[i,j+1],0);
                builder.Quad(back[i,j],back[i,j+1],back[i+1,j+1],back[i+1,j],0);
                void Side(int dx, int dy, int x, int y, int xx, int yy)
                {
                    if (Solid(i+dx,j+dy)) return;
                    bool reveal = i+dx == 1 && j+dy == hole;
                    for (int k = 1; k < layers.Length; k++)
                    {
                        var a = layers[k-1];
                        var b = layers[k];
                        builder.Quad(a[x,y],a[xx,yy],b[xx,yy],b[x,y],reveal ? 1 : 0);
                        if (reveal) bridges++;
                    }
                }
                Side(0,-1,i,j,i+1,j);
                Side(1,0,i+1,j,i+1,j+1);
                Side(0,1,i+1,j+1,i,j+1);
                Side(-1,0,i,j+1,i,j);
            }
            details["bridgeQuads"] = bridges;
            details["bevel"] = bevel;
            details["clearance"] = new Map { ["width"] = w, ["height"] = h, ["sill"] = bottom,
                ["center"] = V(new Vector3(mid,innerB + h*.5f,wall.center.z)), ["depth"] = wall.size.z };
            return builder.Finish();
        }

        // Chamfer a solid axis-aligned box. The six inset faces are joined by
        // twelve edge strips and eight corner triangles on the trim slot.
        static Mesh Bevel(Bounds bounds, Map spec)
        {
            float a = (float)Plan.Number(spec,"bevel",0,0,100);
            var e = bounds.extents;
            A.Require(a > 0 && a < Mathf.Min(e.x,e.y,e.z),"bevel must be positive and smaller than each half extent.");
            var builder = new Builder(2);
            Vector3 Point(Vector3 sign,int axis)
            {
                var inset = e - Vector3.one*a;
                inset[axis] = e[axis];
                return bounds.center + Vector3.Scale(sign,inset);
            }
            void Quad(Vector3 p,Vector3 q,Vector3 r,Vector3 s,int slot)
            {
                if (Vector3.Dot(Vector3.Cross(q-p,r-p),p-bounds.center) > 0) builder.Quad(p,q,r,s,slot);
                else builder.Quad(p,s,r,q,slot);
            }
            var signs = new[] { -1,1 };
            for (int k=0;k<3;k++)
            foreach (int i in signs)
            {
                var side = Vector3.zero;
                side[k] = i;
                int u = (k+1)%3, v = (k+2)%3;
                Vector3 S(int x,int y) { var s = side; s[u]=x; s[v]=y; return s; }
                Quad(Point(S(-1,-1),k),Point(S(1,-1),k),Point(S(1,1),k),Point(S(-1,1),k),0);
                foreach (int j in signs)
                    Quad(Point(S(j,-1),k),Point(S(j,1),k),Point(S(j,1),u),Point(S(j,-1),u),1);
            }
            foreach (int x in signs)
            foreach (int y in signs)
            foreach (int z in signs)
            {
                var sign = new Vector3(x,y,z);
                builder.Triangle(Point(sign,0),Point(sign,x*y*z>0 ? 1:2),Point(sign,x*y*z>0 ? 2:1),1);
            }
            return builder.Finish();
        }

        static Mesh Rebuild(Mesh source, Map spec, bool bridge)
        {
            var vertices = source.vertices;
            var builder = new Builder(source.subMeshCount + (bridge ? 1 : 0));
            for (int slot = 0; slot < source.subMeshCount; slot++)
            {
                var t = source.GetTriangles(slot);
                for (int i = 0; i < t.Length; i+=3)
                {
                    var a=vertices[t[i]]; var b=vertices[t[i+1]]; var c=vertices[t[i+2]];
                    if (bridge) { builder.Triangle(a,b,c,slot); continue; }
                    var ab=(a+b)*.5f; var bc=(b+c)*.5f; var ca=(c+a)*.5f;
                    builder.Triangle(a,ab,ca,slot);
                    builder.Triangle(ab,b,bc,slot);
                    builder.Triangle(ca,bc,c,slot);
                    builder.Triangle(ab,bc,ca,slot);
                }
            }
            if (bridge)
            {
                Vector3[] Ring(string key) => Plan.List(spec,key,3,128).Select(v => {
                    A.Require(!(v is string) && SerializedEdit.TryDouble(v,out var n) && n >= 0 && n < vertices.Length &&
                        n == Math.Truncate(n),"Use valid zero-based vertex indices for both loops.");
                    return vertices[Convert.ToInt32(v)];
                }).ToArray();
                var a = Ring("first");
                var b = Ring("second");
                A.Require(a.Length == b.Length && a.Concat(b).Distinct().Count() == 2*a.Length,
                    "Use equally sized disjoint rings without a repeated endpoint.");
                for (int i=0;i<a.Length;i++)
                {
                    int j = (i+1)%a.Length;
                    builder.Quad(a[i],a[j],b[j],b[i],source.subMeshCount);
                }
            }
            return builder.Finish();
        }
    }
}
#endif
