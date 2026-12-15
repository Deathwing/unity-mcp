using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityMCP;
using Map=System.Collections.Generic.Dictionary<string,object>;

public partial class IslandFilm
{
    static List<Transform> falls=new List<Transform>(),birds=new List<Transform>(),dust=new List<Transform>();
    static List<Vector3> birdBase=new List<Vector3>(),dustBase=new List<Vector3>();
    static Transform veil;
    static Vector3 WaterLip(float x,float y)=>V(x,y,-10.65f+.19f*Mathf.Cos(x*2)+Mathf.Min(0,y)*.12f);
    static void Stream(Islet land){
        var s=new Surface();
        for(int i=0;i<24;i++){
            float t=i/24f,tn=(i+1)/24f;
            float z=Mathf.Lerp(-2.2f,-10.8f,t),z1=Mathf.Lerp(-2.2f,-10.8f,tn);
            float x=-4.08f+Mathf.Sin(t*5)*(.64f+.2f*t),x1=-4.08f+Mathf.Sin(tn*5)*(.64f+.2f*tn);
            float w=.49f+t*.42f;
            var a=land.At(x-w,z,.126f);var b=land.At(x+w,z,.126f);var c=land.At(x1+w,z1,.126f);var d=land.At(x1-w,z1,.126f);
            s.Q(a,b,c,d,Color.Lerp(deep,aqua,.45f+t*.23f));
            s.Beam(a,d,.075f,.058f,C("B6D7BC"));
            if(i%4==0)s.Beam(a+V(.27f,.025f,0),b-V(.38f,-.025f,0),.046f,.024f,C("9DDECB"));
        }
        for(int i=0;i<17;i++){
            float x=-5.87f+i*.12f;float y=land.Y(x,-10.55f)+.10f,drop=R(7.7f,11.4f);
            var col=i%4==0?C("B8EBDA",.52f):Color.Lerp(C("459B9D",.35f),C("8AD7C8",.54f),R(0,1));
            var a=WaterLip(x,y);var b=WaterLip(x+.126f,y);
            s.Q(a,b,b-V(0,.63f,.15f),a-V(0,.63f,.15f),col);
            s.Q(a-V(0,.63f,.15f),b-V(0,.63f,.15f),WaterLip(x+.11f,-drop),WaterLip(x,-drop),col);
        }
        s.Bake("Hanging river and falls",land.root);
        for(int i=0;i<27;i++){
            var sparkle=new Surface();float x=R(-5.83f,-3.94f);
            sparkle.Box(Vector3.zero,V(R(.025f,.055f),R(.25f,.9f),.02f),light);
            var g=sparkle.Bake("Falling streak",land.root);g.transform.localPosition=V(x,0,0);falls.Add(g.transform);
        }
    }
    static void Avifauna(){
        for(int i=0;i<15;i++){
            var b=Group("Tern",Vector3.zero).transform;
            var body=new Surface();body.Rod(V(0,0,-.17f),V(0,0,.24f),.061f,.032f,5,iron);body.Bake("Body",b);
            for(int j=-1;j<=1;j+=2){
                var w=new Surface();var inside=V(0,0,0);var elbow=V(j*.37f,.15f,-.06f);var tip=V(j*.69f,.12f,-.23f);
                w.T(inside,elbow,V(j*.25f,.1f,-.22f),slate);w.T(elbow,tip,V(j*.25f,.1f,-.22f),iron);
                w.Bake("Wing",b);
            }
            float distance=i<6?1:1.75f;var pos=V(-9+(i%6)*1.24f+(i/6)*10,6+(i%3)*.51f+(i/6)*1.3f,4+(i%4)*1.4f+(i/6)*6)*distance;
            birds.Add(b);birdBase.Add(pos);b.localScale=Vector3.one*R(.50f,.90f);
        }
        for(int i=0;i<40;i++){var s=new Surface();s.Drum(Vector3.zero,.075f,.033f,.006f,4,i%3==0?gold:light);
            var d=s.Bake("Airborne pollen");dust.Add(d.transform);dustBase.Add(V(R(-13,10),R(1,7),R(-13,4)));}
        var q=GameObject.CreatePrimitive(PrimitiveType.Quad);q.name="Foreground cloud bank";veil=q.transform;
        q.GetComponent<Renderer>().sharedMaterial=new Material(Shader.Find("Islands/Cloud veil"));
        q.GetComponent<Renderer>().shadowCastingMode=UnityEngine.Rendering.ShadowCastingMode.Off;
    }
    static void Author(Islet land){
        const string folder="Assets/Art/";const string prefab=folder+"Alpine gentians.prefab";
        if(!AssetDatabase.LoadAssetAtPath<GameObject>(prefab)){
            if(File.Exists(prefab) || File.Exists(prefab+".meta"))
                throw new System.InvalidOperationException("The gentian prefab path is occupied by an unreadable asset. Restore or repair that asset first.");
            var s=new Surface();
            for(int i=0;i<6;i++){
                float angle=i*2.39f;var p=Ring(angle,.20f,.2f,0);float h=.21f+(i%3)*.1f;
                s.Rod(p,p+V(.024f,h,0),.017f,.014f,4,fern);
                s.T(p,p+Ring(angle,.19f,.19f,.19f),p+Ring(angle+1.6f,.054f,.054f,.06f),mossLight);
                s.Drum(p+V(.024f,h,0),.10f,.048f,.094f,5,i%2==0?coral:gold);s.Drum(p+V(.024f,h+.10f,0),.02f,.06f,.045f,5,bone);
            }
            var go=s.Bake("Alpine gentians");
            AssetDatabase.CreateAsset(go.GetComponent<MeshFilter>().sharedMesh,AssetDatabase.GenerateUniqueAssetPath(folder+"Gentian mesh.asset"));
            var mat=new Material(facets);AssetDatabase.CreateAsset(mat,AssetDatabase.GenerateUniqueAssetPath(folder+"Gentian material.mat"));go.GetComponent<MeshRenderer>().sharedMaterial=mat;
            PrefabUtility.SaveAsPrefabAsset(go,prefab);Object.DestroyImmediate(go);AssetDatabase.SaveAssets();
        }
        var args=(Map)MiniJSON.Deserialize("{\"action\":\"preview\",\"name\":\"Gentian meadow\",\"seed\":1200,\"center\":[-3,1,3],\"size\":[12,8,7],\"samples\":135,\"limit\":58,\"groundMask\":256,\"biomes\":[{\"name\":\"Alpine flowers\",\"spacing\":0.55,\"assets\":[{\"path\":\"Assets/Art/Alpine gentians.prefab\",\"scale\":[0.72,1.26]}]}]}");
        var plan=(Map)ToolRegistry.Execute("world_authoring",args);
        if(!plan.ContainsKey("planHash"))throw new System.Exception("Biome preview failed "+MiniJSON.Serialize(plan));
        args["action"]="apply";args["expectedPlanHash"]=plan["planHash"];
        var result=(Map)ToolRegistry.Execute("world_authoring",args);
        if(!result.ContainsKey("applied")||!true.Equals(result["applied"]))throw new System.Exception("Biome apply failed "+MiniJSON.Serialize(result));
        var meadow=GameObject.Find("Gentian meadow");meadow.transform.SetParent(land.root,true);
    }
}

