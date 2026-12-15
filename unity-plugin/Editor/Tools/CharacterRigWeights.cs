#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    // One convention throughout: coordinates in the original MeshFilter's
    // local space. The bind pose skeleton has identity rotations and scale.
    internal sealed class CharacterRigWeights
    {
        internal static readonly string[] Names = {
            "Hips","Spine","Chest","Neck","Head",
            "LeftUpperArm","LeftLowerArm","LeftHand","RightUpperArm","RightLowerArm","RightHand",
            "LeftUpperLeg","LeftLowerLeg","LeftFoot","RightUpperLeg","RightLowerLeg","RightFoot"
        };
        internal static readonly int[] Parents = { -1,0,1,2,3, 2,5,6, 2,8,9, 0,11,12, 0,14,15 };
        static readonly int[] Next = { 1,2,3,4,-1, 6,7,-1, 9,10,-1, 12,13,-1, 15,16,-1 };
        internal readonly Vector3[] Points = new Vector3[Names.Length];
        internal readonly Vector3[] Rest;
        internal readonly int[] Triangles;
        internal readonly BoneWeight[] Weights;
        internal readonly Bounds Box;
        internal readonly float Height;
        internal readonly Map Quality;
        internal readonly List<string> Issues = new List<string>();

        static void Need(bool condition, string reason)
        {
            if (!condition) throw new ArgumentException(reason);
        }

        internal CharacterRigWeights(Mesh mesh, Map landmarks)
        {
            Need(mesh && mesh.isReadable && mesh.vertexCount >= 48 && mesh.vertexCount <= 30000 &&
                mesh.bindposeCount == 0 && mesh.blendShapeCount == 0 && mesh.subMeshCount >= 1 && mesh.subMeshCount <= 16,
                "Use one readable unskinned triangle mesh with 48–30000 vertices, 1–16 submeshes and no blend shapes.");
            long indices = 0;
            for (int i=0; i<mesh.subMeshCount; i++)
            {
                indices += mesh.GetIndexCount(i);
                Need(mesh.GetTopology(i) == MeshTopology.Triangles && indices <= 180000, "Use at most 60000 triangles.");
            }
            Rest = mesh.vertices;
            Triangles = mesh.triangles;
            Need(indices >= 72 && indices == Triangles.Length && indices%3 == 0 && Triangles.All(i=>i>=0 && i<Rest.Length),
                "Expected valid indexed triangles.");
            var bounds = new Bounds(Rest[0],Vector3.zero);
            foreach (var p in Rest)
            {
                Need(p.sqrMagnitude < 1e10f, "Nonfinite or out-of-range mesh coordinate.");
                bounds.Encapsulate(p);
            }
            Box = bounds;
            Height = bounds.size.y;
            float w = bounds.size.x, h = Height, d = bounds.size.z;
            Need(h >= .05f && h <= 500 && w >= .72f*h && w <= 1.45f*h && d >= .025f*h && d <= .55f*h,
                "Expected an upright T-pose biped, +Y up, arms along X, facing +Z.");
            int degenerate = 0;
            var used = new bool[Rest.Length];
            for (int i=0; i<Triangles.Length; i+=3)
            {
                int a=Triangles[i], b=Triangles[i+1], c=Triangles[i+2];
                if (Vector3.Cross((Rest[b]-Rest[a])/h,(Rest[c]-Rest[a])/h).sqrMagnitude < 1e-16f) degenerate++;
                else used[a] = used[b] = used[c] = true;
            }
            Need(degenerate*60 <= Triangles.Length && used.All(b=>b), "Remove unused vertices and degenerate faces first.");
            float z = Rest.Select(p=>p.z).OrderBy(v=>v).ElementAt(Rest.Length/2);
            float x = bounds.center.x;
            Vector3 Joint(float dx,float y,float dz=0) => new Vector3(x+dx*w,bounds.min.y+y*h,z+dz*h);
            Points[0]=Joint(0,.52f);
            Points[1]=Joint(0,.61f);
            Points[2]=Joint(0,.72f);
            Points[3]=Joint(0,.82f);
            Points[4]=Joint(0,.87f);
            for (int side=0; side<2; side++)
            {
                int sign = side == 0 ? -1 : 1, arm = 5+3*side, leg = 11+3*side;
                var tips = Rest.Where(p=>sign*(p.x-x) > .40f*w).ToArray();
                var feet = Rest.Where(p=>sign*(p.x-x) > .012f*h && p.y < bounds.min.y+.11f*h).ToArray();
                Need(tips.Length>=3 && feet.Length>=3, "The mesh must have two extended arms and separated feet.");
                float level=(tips.Average(p=>p.y)-bounds.min.y)/h;
                Need(level >= .69f && level <= .86f && tips.All(p=>Mathf.Abs(p.y-Joint(0,level).y)<.11f*h),
                    "Expected hands near shoulder height. Pose the mesh before rigging.");
                float hip = Mathf.Clamp(Mathf.Abs(feet.Average(p=>p.x)-x)/h,.037f,.105f)*h/w;
                Points[arm]=Joint(sign*.108f,level);
                Points[arm+1]=Joint(sign*.278f,level);
                Points[arm+2]=Joint(sign*.432f,level);
                Points[leg]=Joint(sign*hip,.49f);
                Points[leg+1]=Joint(sign*hip,.275f,.01f);
                Points[leg+2]=Joint(sign*hip,.055f);
            }
            Need(Mathf.Abs(Points[5].y-Points[8].y)<.065f*h,"Pose the hands at similar heights.");
            Need(Rest.Any(p=>p.y>bounds.min.y+.91f*h && Mathf.Abs(p.x-x)<.12f*h) &&
                Rest.Any(p=>Mathf.Abs(p.x-x)<.13f*h && Mathf.Abs(p.y-Points[1].y)<.105f*h),
                "Expected a central torso and head.");
            foreach (var key in landmarks.Keys)
            {
                int i = Array.IndexOf(Names,key);
                Need(i>=0,"Unknown landmark: "+key);
                var p = LabInputs.Point(landmarks,key);
                Need((Points[i]-p).magnitude<=.075f*h && bounds.Contains(p),key+" must be inside the body bounds near the proposed joint.");
                Points[i]=p;
            }
            for (int i=1;i<Points.Length;i++)
            {
                var delta=Points[i]-Points[Parents[i]];
                float along = i<=4 ? delta.y : i<=10 ? (i<8?-delta.x:delta.x) : -delta.y;
                Need(along>.009f*h && delta.magnitude<.38f*h,"Joint order or bone length is invalid at "+Names[i]);
                if (i>=11) Need((i<14?-1:1)*(Points[i].x-x)>.01f*h,"Keep left and right legs on opposite sides.");
            }
            Weights = new BoneWeight[Rest.Length];
            Quality = Fit(degenerate);
        }

        Vector3 Tip(int i)
        {
            if (Next[i]>=0) return Points[Next[i]];
            if (i==4) return Points[i]+Vector3.up*(Box.max.y-Points[i].y);
            if (i==7 || i==10) return Points[i]+Vector3.right*((i==7?Box.min.x:Box.max.x)-Points[i].x);
            return Points[i]+new Vector3(0,-.025f,.075f)*Height;
        }

        // Distance to bone segments gives continuous influence across elbows,
        // shoulders and knees. Restrict distant segments to avoid cross-talk.
        Map Fit(int degenerate)
        {
            var ends = Enumerable.Range(0,Names.Length).Select(Tip).ToArray();
            var totals = new float[Names.Length];
            var nearest = new float[4];
            var bones = new int[4];
            var weights = new float[4];
            int distant=0,unweighted=0,nonUnit=0,blended=0;
            for (int v=0; v<Rest.Length; v++)
            {
                if ((v&255)==0) McpCancellation.ThrowIfCancellationRequested();
                var p=Rest[v];
                for (int n=0;n<4;n++) { nearest[n]=float.MaxValue; bones[n]=0; }
                for (int i=0;i<Names.Length;i++)
                {
                    if (i>=5 && ((i>=11 ? i<14 : i<8) ? p.x>Box.center.x : p.x<Box.center.x)) continue;
                    var segment=ends[i]-Points[i];
                    float t=Mathf.Clamp01(Vector3.Dot(p-Points[i],segment)/Mathf.Max(1e-12f,segment.sqrMagnitude));
                    float distance=(p-Points[i]-segment*t).sqrMagnitude/(Height*Height);
                    int k=3;
                    if (distance>=nearest[k]) continue;
                    while (k>0 && distance<nearest[k-1])
                    {
                        nearest[k]=nearest[k-1]; bones[k]=bones[k-1]; k--;
                    }
                    nearest[k]=distance; bones[k]=i;
                }
                if (nearest[0]>.18f*.18f) distant++;
                float sum=0;
                for (int k=0;k<4;k++)
                {
                    float d=nearest[k];
                    float falloff=Mathf.Max(0,1-(d-nearest[0])/.009f);
                    float strength=falloff/(.0009f+d);
                    weights[k]=strength*strength;
                    sum+=weights[k];
                }
                if (!(sum>0)) { unweighted++; continue; }
                float total=0;
                for (int k=0;k<4;k++)
                {
                    weights[k]/=sum;
                    totals[bones[k]]+=weights[k];
                    total+=weights[k];
                }
                if (Mathf.Abs(total-1)>.0001f) nonUnit++;
                if (weights[1]>.05f) blended++;
                Weights[v]=new BoneWeight {
                    boneIndex0=bones[0],boneIndex1=bones[1],boneIndex2=bones[2],boneIndex3=bones[3],
                    weight0=weights[0],weight1=weights[1],weight2=weights[2],weight3=weights[3]
                };
            }
            if (unweighted+nonUnit+distant>0) Issues.Add("Some vertices are outside the skeleton envelope or have invalid weights.");
            var empty=Enumerable.Range(0,Names.Length).Where(i=>totals[i]<.05f).Select(i=>Names[i]).ToArray();
            if (empty.Length>0) Issues.Add("Insufficient surface near one or more bones.");
            return new Map { ["vertices"]=Rest.Length,["triangles"]=Triangles.Length/3,["degenerateFaces"]=degenerate,
                ["unweightedVertices"]=unweighted,["nonUnitVertices"]=nonUnit,["distantVertices"]=distant,
                ["blendedVertices"]=blended,["unsupportedBones"]=empty,["weightPerBone"]=totals };
        }

        internal Map Landmarks()
        {
            var result = new Map();
            for (int i=0; i<Names.Length;i++) result[Names[i]]=LabInputs.V(Points[i]);
            return result;
        }
    }
}
#endif
