using System;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.Rendering;

public partial class IslandFilm
{

    static Camera cam;


    static void Build(){
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
        facets=new Material(Shader.Find("Islands/Enamel"));RenderSettings.skybox=new Material(Shader.Find("Islands/Alpenglow"));
        var main=Land("Asterion Plateau",Vector3.zero,14.4f,10.15f,12.4f,0,true);
        var little=Land("West landing",V(-24.6f,.2f,-11.8f),4.97f,4.14f,6.85f,.12f);
        var e=Land("Beacon Head",V(20.3f,-1.7f,9.3f),5.1f,4.63f,7.8f,.27f);
        var north=Land("The northern stairs",V(-11,1.8f,16.9f),6.42f,5.6f,11.8f,.33f);
        var skerry=Land("Last station",V(-23.1f,-2.14f,11.8f),3.7f,2.81f,5.72f,.42f);
        Causeway(main);Stream(main);Portal(main);Tower(main);Suspension();
        Meadow(main,420,true);Meadow(little,56);Meadow(e,65);Meadow(north,95);Meadow(skerry,33);
        var s=new Surface();
        s.Drum(e.At(0,0),.28f,1.23f,1.11f,8,bone);
        s.Drum(e.At(0,0,.28f),3.85f,.42f,.26f,8,bone);
        s.Drum(e.At(0,0,2.87f),.34f,.36f,.345f,8,coral);
        s.Drum(e.At(0,0,4.12f),.36f,.57f,.51f,8,iron);s.Drum(e.At(0,0,4.48f),.49f,.31f,.29f,8,light);
        s.Drum(e.At(0,0,4.97f),.43f,.58f,0,8,coral);s.Bake("Coastal survey marker",e.root);
        // A chain of distant needle isles extends into aerial perspective.
        for(int i=0;i<8;i++){
            float x=-80+i*20+R(-6,6),z=R(29,63);
            var far=Land("Outer archipelago",V(x,R(-7,-.5f),z),R(2.4f,6.8f),R(2.2f,4.6f),R(5.2f,15.2f),R(.06f,.50f));
            Meadow(far,25);
        }
        Author(main);Avifauna();
        QualitySettings.shadows=ShadowQuality.All;QualitySettings.shadowDistance=75;QualitySettings.shadowCascades=2;QualitySettings.shadowResolution=ShadowResolution.High;
        var sun=new GameObject("Evening sidelight").AddComponent<Light>();sun.type=LightType.Directional;sun.intensity=1;sun.shadows=LightShadows.Soft;sun.shadowStrength=.82f;sun.shadowBias=.035f;
        sun.transform.rotation=Quaternion.LookRotation(V(.72f,-.8f,.41f));RenderSettings.sun=sun;
        cam=new GameObject("Aerial camera").AddComponent<Camera>();cam.clearFlags=CameraClearFlags.Skybox;cam.nearClipPlane=.15f;cam.farClipPlane=350;cam.renderingPath=RenderingPath.Forward;
        cam.allowHDR=false;cam.allowMSAA=true;cam.useOcclusionCulling=false;
    }
}
