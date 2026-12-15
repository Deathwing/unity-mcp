#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static class CharacterRigMotion
    {
        // Front-oblique projection. Draw the deformed geometry first and the
        // sampled joints on top so a reviewer can see fit and limb travel.
        static string Preview(Vector3[] vertices, CharacterRigWeights fit, Transform[] bones)
        {
            const int size=112;
            var pixels = new Color32[size*size];
            var rotation=Quaternion.Euler(8,26,0);
            Vector2Int Project(Vector3 point)
            {
                var p=rotation*(point-fit.Box.center)*(76f/fit.Height);
                return new Vector2Int(Mathf.Clamp(Mathf.RoundToInt(p.x+56),0,size-1),
                    Mathf.Clamp(Mathf.RoundToInt(p.y+56),0,size-1));
            }
            void Draw(Vector2Int a, Vector2Int b, Color32 color)
            {
                int dx=b.x-a.x,dy=b.y-a.y,n=Math.Max(1,Math.Max(Math.Abs(dx),Math.Abs(dy)));
                for (int i=0;i<=n;i++) pixels[(a.y+i*dy/n)*size+a.x+i*dx/n]=color;
            }
            var points=vertices.Select(Project).ToArray();
            var wire=new Color32(70,144,191,255);
            for (int i=0;i<fit.Triangles.Length;i+=3)
            {
                var a=points[fit.Triangles[i]];
                var b=points[fit.Triangles[i+1]];
                var c=points[fit.Triangles[i+2]];
                Draw(a,b,wire); Draw(b,c,wire); Draw(c,a,wire);
            }
            for (int i=1;i<bones.Length;i++)
                Draw(Project(bones[i].position),Project(bones[CharacterRigWeights.Parents[i]].position),new Color32(255,164,45,255));
            var texture = new Texture2D(size,size,TextureFormat.RGBA32,false,true);
            try
            {
                texture.SetPixels32(pixels);
                return Convert.ToBase64String(texture.EncodeToPNG());
            }
            finally { Object.DestroyImmediate(texture); }
        }

        static void Pose(Transform[] bones,string name)
        {
            foreach (var t in bones) t.localRotation=Quaternion.identity;
            if (name=="rest") return;
            if (name=="reach")
            {
                bones[8].localRotation=Quaternion.Euler(0,-38,24);
                bones[9].localRotation=Quaternion.Euler(0,-27,0);
                return;
            }
            bool left=name=="walkLeft";
            bones[left?11:14].localRotation=Quaternion.Euler(-24,0,0);
            bones[left?12:15].localRotation=Quaternion.Euler(18,0,0);
            bones[left?14:11].localRotation=Quaternion.Euler(16,0,0);
            bones[left?15:12].localRotation=Quaternion.Euler(9,0,0);
            bones[5].localRotation=Quaternion.Euler(0,left?-12:12,48);
            bones[8].localRotation=Quaternion.Euler(0,left?-12:12,-48);
        }

        internal static List<Map> Sample(SkinnedMeshRenderer renderer, CharacterRigWeights fit)
        {
            var poses=new List<Map>();
            var bones=renderer.bones;
            var baked=new Mesh();
            var bounds=fit.Box;
            try
            {
                foreach (var name in new[] {"rest","walkLeft","walkRight","reach"})
                {
                    McpCancellation.ThrowIfCancellationRequested();
                    Pose(bones,name);
                    renderer.BakeMesh(baked);
                    var vertices=baked.vertices;
                    if (vertices.Length!=fit.Rest.Length) throw new ArgumentException("BakeMesh returned the wrong vertex count.");
                    int moved=0,abnormal=0, severe=0, edges=0;
                    float max=0, peak=0, minimum=float.MaxValue, travel=0;
                    int terminal=name=="reach" ? 10 : name=="walkRight" ? 16 : 13;
                    for (int i=0; i<vertices.Length; i++)
                    {
                        float delta=(vertices[i]-fit.Rest[i]).magnitude/fit.Height;
                        if (!LabInputs.Finite(delta)) throw new ArgumentException("Nonfinite skin deformation.");
                        if (delta>.005f) moved++;
                        max=Mathf.Max(max,delta);
                        if (fit.Weights[i].boneIndex0==terminal) travel=Mathf.Max(travel,delta);
                        bounds.Encapsulate(vertices[i]);
                    }
                    // Count face edges with multiplicity. Ignore sub-resolution
                    // edges whose ratio is dominated by floating point error.
                    var indices=fit.Triangles;
                    for (int t=0;t<indices.Length;t+=3)
                    {
                        for (int j=0;j<3;j++)
                        {
                            int a=indices[t+j], b=indices[t+(j+1)%3];
                            float original=(fit.Rest[a]-fit.Rest[b]).magnitude;
                            if (original<fit.Height*.0001f) continue;
                            float ratio=(vertices[a]-vertices[b]).magnitude/original;
                            edges++;
                            if (ratio>1.8f || ratio<.45f) abnormal++;
                            if (ratio>3f || ratio<.15f) severe++;
                            peak=Mathf.Max(peak,ratio);
                            minimum=Mathf.Min(minimum,ratio);
                        }
                    }
                    if (edges==0 || severe>0 || abnormal>edges*.025f || max>.9f ||
                        (name=="rest" ? max>.0001f : travel<.04f))
                        fit.Issues.Add("Inspect "+name+" deformation, terminal influence or bind pose.");
                    poses.Add(new Map {
                        ["pose"]=name,["movedVertices"]=moved,["maxDisplacementHeights"]=max,
                        ["terminal"]=CharacterRigWeights.Names[terminal],["terminalTravelHeights"]=travel,
                        ["edges"]=edges,["abnormalEdges"]=abnormal,["severeEdges"]=severe,
                        ["minEdgeRatio"]=minimum,["maxEdgeRatio"]=peak,
                        ["thumbnailPngBase64"]=Preview(vertices,fit,bones)
                    });
                }
                bounds.Expand(fit.Height*.05f);
                renderer.localBounds=bounds;
                return poses;
            }
            finally
            {
                Pose(bones,"rest");
                Object.DestroyImmediate(baked);
            }
        }
    }
}
#endif
