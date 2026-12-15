using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

public partial class IslandFilm
{
    static Vector3 V(float x,float y,float z) => new Vector3(x,y,z);
    static Color C(string hex, float emission=0) {
        ColorUtility.TryParseHtmlString("#"+hex,out var value);
        value.a=1-emission;return value;
    }
    static readonly Color basalt=C("41455D"), slate=C("555A71"), shale=C("706977"), soil=C("826B64"), moss=C("788A62"), mossLight=C("A2A572"), grass=C("889963"), gold=C("F6AB63"), bone=C("ECE1C5"), iron=C("354B5B"), coral=C("F08557"), light=C("AFFFEA",1), aqua=C("67DCCA",.70f), deep=C("256568"), pine=C("296964"), fern=C("4E8570"), snow=C("EDE9D8"), copper=C("A55D49");
    static System.Random random=new System.Random(17821);
    static float R(float lo,float hi)=>Mathf.Lerp(lo,hi,(float)random.NextDouble());
    static float Frac(float x)=>x-Mathf.Floor(x);
    static float Smooth(float x)=>Mathf.SmoothStep(0,1,Mathf.Clamp01(x));
    static Color Tone(Color c,float level){return new Color(c.r*level,c.g*level,c.b*level,c.a);}
    static Vector3 Ring(float a,float x,float z,float y)=>V(Mathf.Cos(a)*x,y,Mathf.Sin(a)*z);
    static Material facets;
    class Surface
    {
        public readonly List<Vector3> pos=new List<Vector3>(),norm=new List<Vector3>();
        public readonly List<Color> color=new List<Color>();
        List<int> indices=new List<int>();
        public void T(Vector3 a,Vector3 b,Vector3 c,Color tint){
            var n=Vector3.Cross(b-a,c-a).normalized;
            int k=pos.Count;
            pos.Add(a);pos.Add(b);pos.Add(c);
            for(int i=0;i<3;i++){color.Add(tint);norm.Add(n);indices.Add(k+i);}
        }
        public void Q(Vector3 a,Vector3 b,Vector3 c,Vector3 d,Color tint){T(a,b,c,tint);T(a,c,d,tint);}
        public void Box(Vector3 center,Vector3 size,Quaternion q,Color c) {
            var v=new Vector3[8];for(int i=0;i<8;i++) v[i]=center+q*Vector3.Scale(size,V((i&1)-.5f,((i>>1)&1)-.5f,((i>>2)&1)-.5f));
            Q(v[0],v[2],v[3],v[1],c);Q(v[5],v[7],v[6],v[4],c);Q(v[4],v[6],v[2],v[0],c);Q(v[1],v[3],v[7],v[5],c);Q(v[2],v[6],v[7],v[3],c);Q(v[4],v[0],v[1],v[5],c);
        }
        public void Box(Vector3 center,Vector3 size,Color c)=>Box(center,size,Quaternion.identity,c);
        public void Rod(Vector3 start,Vector3 end,float r0,float r1,int sides,Color c,float phase=0){
            var rot=Quaternion.FromToRotation(Vector3.up,end-start);
            for(int i=0;i<sides;i++){
                var a=phase+Mathf.PI*2*i/sides;var b=phase+Mathf.PI*2*(i+1)/sides;
                var ra=rot*Ring(a,1,1,0);var rb=rot*Ring(b,1,1,0);
                Q(start+ra*r0,end+ra*r1,end+rb*r1,start+rb*r0,c);
                if(r1>.001f)T(end,end+rb*r1,end+ra*r1,c);
                if(r0>.001f)T(start,start+ra*r0,start+rb*r0,c);
            }
        }
        public void Drum(Vector3 p,float h,float r0,float r1,int sides,Color c,float phase=0)=>Rod(p,p+Vector3.up*h,r0,r1,sides,c,phase);
        public void Beam(Vector3 a,Vector3 b,float w,float h,Color c)=>Box((a+b)*.5f,V(w,h,(b-a).magnitude),Quaternion.LookRotation((b-a).normalized),c);
        public GameObject Bake(string name,Transform parent=null) {
            var go=new GameObject(name);if(parent)go.transform.SetParent(parent,false);
            var mesh=new Mesh{name=name,indexFormat=pos.Count>65000?IndexFormat.UInt32:IndexFormat.UInt16};mesh.SetVertices(pos);mesh.SetNormals(norm);mesh.SetColors(color);mesh.SetTriangles(indices,0);mesh.RecalculateBounds();
            go.AddComponent<MeshFilter>().sharedMesh=mesh;go.AddComponent<MeshRenderer>().sharedMaterial=facets;return go;
        }
    }
    static GameObject Group(string name,Vector3 p,Transform parent=null){
        var go=new GameObject(name);if(parent)go.transform.SetParent(parent,false);go.transform.localPosition=p;return go;
    }
}

