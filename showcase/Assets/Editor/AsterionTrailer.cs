using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object=UnityEngine.Object;

// Each pose is a pure function of shot and frame, including flock, water and bridge motion.
// Batch captures and individual pickup renders therefore cut together on the same timeline.
public static class AsterionTrailer
{
    const int Width=1920, Height=1080, Frames=180;
    const string ScenePath="Assets/Asterion.unity";
    static string Output => Path.Combine(Application.dataPath,"../Library/AsterionTrailer");
    static Vector3 V(float x,float y,float z)=>new Vector3(x,y,z);
    static float Ramp(float a,float b,float t)=>Mathf.SmoothStep(0,1,Mathf.InverseLerp(a,b,t));
    static Vector3 Bezier(Vector3 a,Vector3 b,Vector3 c,Vector3 d,float t)
    {
        float s=1-t;
        return s*s*s*a+3*s*s*t*b+3*s*t*t*c+t*t*t*d;
    }

    [MenuItem("Asterion/Trailer/Render five six-second shots")]
    public static void RenderAll()=>Render(1,5,false);
    [MenuItem("Asterion/Trailer/Render five preview stills")]
    public static void RenderStills()=>Render(1,5,true);
    public static void RenderShot()
    {
        if(!int.TryParse(Environment.GetEnvironmentVariable("ASTERION_TRAILER_SHOT"),out var shot) || shot<1 || shot>5)
            throw new ArgumentException("Set ASTERION_TRAILER_SHOT to 1, 2, 3, 4 or 5.");
        Render(shot,shot,false);
    }
    static void Render(int first,int last,bool stills)
    {
        if(SystemInfo.graphicsDeviceType==GraphicsDeviceType.Null) throw new InvalidOperationException("Trailer rendering needs a graphics device.");
        var scene=EditorSceneManager.OpenPreviewScene(ScenePath);
        var active=RenderTexture.active;
        var filmTime=Shader.GetGlobalFloat("_FilmTime");
        var opening=Shader.GetGlobalFloat("_Opening");
        RenderTexture target=null;
        Texture2D buffer=null;
        Director director=null;
        try
        {
            var game=scene.GetRootGameObjects().SelectMany(r=>r.GetComponentsInChildren<IslandExpedition>(true)).Single();
            director=new Director(scene,game);
            target=new RenderTexture(Width,Height,24,RenderTextureFormat.ARGB32) { antiAliasing=1 };
            if(!target.Create()) throw new InvalidOperationException("Could not allocate trailer render target.");
            buffer=new Texture2D(Width,Height,TextureFormat.RGB24,false);
            var camera=game.lens;
            camera.targetTexture=target;
            for(int shot=first;shot<=last;shot++)
            {
                string folder=Path.Combine(Output,stills?"stills":"shot"+shot);
                Directory.CreateDirectory(folder);
                int start=stills?Frames/2:0, end=stills?start+1:Frames;
                for(int frame=start;frame<end;frame++)
                {
                    director.Pose(shot,frame);
                    camera.Render();
                    RenderTexture.active=target;
                    buffer.ReadPixels(new Rect(0,0,Width,Height),0,0,false);
                    buffer.Apply(false,false);
                    string name=stills?"shot"+shot:frame.ToString("D4");
                    File.WriteAllBytes(Path.Combine(folder,name+".jpg"),buffer.EncodeToJPG(94));
                }
                Debug.Log("Asterion trailer rendered shot "+shot+" ("+(end-start)+" frames).");
            }
        }
        finally
        {
            RenderTexture.active=active;
            Shader.SetGlobalFloat("_FilmTime",filmTime); Shader.SetGlobalFloat("_Opening",opening);
            if(scene.IsValid()) EditorSceneManager.ClosePreviewScene(scene);
            director?.Dispose();
            if(buffer) Object.DestroyImmediate(buffer);
            if(target){target.Release();Object.DestroyImmediate(target);}
        }
    }

    sealed class LandPatch
    {
        readonly Transform transform;
        readonly Vector3[] vertices;
        readonly int[] triangles;
        public LandPatch(MeshCollider collider)
        {
            transform=collider.transform; vertices=collider.sharedMesh.vertices; triangles=collider.sharedMesh.triangles;
        }
        public bool HeightAt(Vector3 position,out float y)
        {
            var p=transform.InverseTransformPoint(position); y=0;
            for(int i=0;i<triangles.Length;i+=3)
            {
                Vector3 a=vertices[triangles[i]], b=vertices[triangles[i+1]], c=vertices[triangles[i+2]];
                float det=(b.z-c.z)*(a.x-c.x)+(c.x-b.x)*(a.z-c.z);
                if(Mathf.Abs(det)<.00001f) continue;
                float u=((b.z-c.z)*(p.x-c.x)+(c.x-b.x)*(p.z-c.z))/det;
                float v=((c.z-a.z)*(p.x-c.x)+(a.x-c.x)*(p.z-c.z))/det;
                if(u<0 || v<0 || u+v>1) continue;
                y=transform.TransformPoint(V(p.x,u*a.y+v*b.y+(1-u-v)*c.y,p.z)).y;
                return true;
            }
            return false;
        }
    }

    sealed class Director : IDisposable
    {
        const int Spans=10;
        readonly IslandExpedition game;
        readonly Transform[] segments=new Transform[Spans];
        readonly List<Mesh> temporaryMeshes=new List<Mesh>();
        readonly Vector3[] birds,crystals;
        readonly LandPatch[] ground;
        readonly Vector3 gate;
        static readonly Vector3 West=V(-23,1.15f,-11.6f), East=V(-10.2f,.94f,-6.27f);

        public Director(Scene scene,IslandExpedition game)
        {
            this.game=game;
            var roots=scene.GetRootGameObjects();
            birds=game.birds.Select(b=>b.position).ToArray();
            crystals=game.crystals.Select(c=>c.position).ToArray();
            ground=roots.SelectMany(r=>r.GetComponentsInChildren<MeshCollider>(true))
                .Where(c=>c.gameObject.layer==8 && c.sharedMesh).Select(c=>new LandPatch(c)).ToArray();
            gate=game.portal.position;
            Camera cam=game.lens;
            cam.enabled=false; cam.scene=scene; cam.cameraType=CameraType.Preview;
            cam.clearFlags=CameraClearFlags.Skybox; cam.nearClipPlane=.07f; cam.farClipPlane=350;
            cam.aspect=(float)Width/Height;
            string archive=AssetDatabase.GetAssetPath(game.bridge.GetComponent<MeshFilter>().sharedMesh);
            var sky=AssetDatabase.LoadAllAssetsAtPath(archive).OfType<Material>().First(m=>m.shader.name=="Islands/Alpenglow");
            cam.gameObject.AddComponent<Skybox>().material=sky;
            CreateBridgeSpans();
        }
        public void Dispose()
        {
            foreach(var mesh in temporaryMeshes) if(mesh) Object.DestroyImmediate(mesh);
        }
        void CreateBridgeSpans()
        {
            // Split the actual cinematic bridge by triangle centroid. Keep vertex colors, normals and copper fittings.
            var source=game.bridge.GetComponent<MeshFilter>().sharedMesh;
            var material=game.bridge.GetComponent<Renderer>().sharedMaterial;
            var triangles=source.triangles; var vertices=source.vertices;
            var buckets=Enumerable.Range(0,Spans).Select(_=>new List<int>()).ToArray();
            var direction=West-East;
            for(int i=0;i<triangles.Length;i+=3)
            {
                var centroid=(vertices[triangles[i]]+vertices[triangles[i+1]]+vertices[triangles[i+2]])/3;
                float progress=Vector3.Dot(centroid-East,direction)/direction.sqrMagnitude;
                var bucket=buckets[Mathf.Clamp(Mathf.FloorToInt(progress*Spans),0,Spans-1)];
                bucket.Add(triangles[i]);bucket.Add(triangles[i+1]);bucket.Add(triangles[i+2]);
            }
            for(int i=0;i<Spans;i++)
            {
                var piece=new GameObject("Trailer bridge span "+i);
                SceneManager.MoveGameObjectToScene(piece,game.gameObject.scene);
                piece.transform.SetParent(game.bridge.transform.parent,false);
                var mesh=Object.Instantiate(source); mesh.triangles=buckets[i].ToArray();
                temporaryMeshes.Add(mesh);
                piece.AddComponent<MeshFilter>().sharedMesh=mesh;
                piece.AddComponent<MeshRenderer>().sharedMaterial=material;
                segments[i]=piece.transform;
            }
            game.bridge.SetActive(false);
        }
        Vector3 Land(Vector3 p)
        {
            foreach(var patch in ground) if(patch.HeightAt(p,out var y)) return V(p.x,y,p.z);
            return p;
        }
        static Vector3 Deck(float progress)
        {
            return Vector3.Lerp(East,West,progress)+Vector3.up*(.1f-.74f*Mathf.Sin(progress*Mathf.PI));
        }
        void Surveyor(Vector3 at,Vector3 ahead,float time,float gait)
        {
            var tr=game.traveler;
            at.y+=.045f*gait*Mathf.Abs(Mathf.Sin(time*8));
            tr.position=at;
            var direction=ahead-at; direction.y=0;
            if(direction.sqrMagnitude<.00001f) direction=Vector3.forward;
            tr.rotation=Quaternion.LookRotation(direction)*Quaternion.Euler(0,0,gait*2*Mathf.Sin(time*8));
        }
        void Frame(Vector3 eye,Vector3 aim,float fov,float roll=0)
        {
            var cam=game.lens;
            cam.transform.SetPositionAndRotation(eye,Quaternion.LookRotation(aim-eye)*Quaternion.Euler(0,0,roll));
            cam.fieldOfView=fov;
        }
        public void Pose(int shot,int frame)
        {
            float t=frame/(float)(Frames-1);
            float clock=(shot-1)*6+frame/30f;
            float drift=.35f*t+.65f*Mathf.SmoothStep(0,1,t);
            Shader.SetGlobalFloat("_FilmTime",clock+7);
            Shader.SetGlobalFloat("_Opening",shot==5?Mathf.Lerp(.04f,1.02f,Ramp(.16f,.69f,t)):.04f);
            for(int i=0;i<birds.Length;i++)
            {
                float phase=clock*.28f+i*.20f;
                var b=game.birds[i];
                b.position=birds[i]+V(6*Mathf.Sin(phase),.46f*Mathf.Sin(phase*1.35f),2.4f*Mathf.Cos(phase));
                b.rotation=Quaternion.LookRotation(V(6*Mathf.Cos(phase),.12f*Mathf.Cos(phase*1.35f),-2.4f*Mathf.Sin(phase)));
                float flap=15*Mathf.Sin(clock*4.2f+i*1.35f);
                b.GetChild(1).localRotation=Quaternion.Euler(0,0,-flap); b.GetChild(2).localRotation=Quaternion.Euler(0,0,flap);
            }
            for(int i=0;i<game.falls.Length;i++)
            {
                var f=game.falls[i]; var p=f.localPosition;
                p.y=.07f-9.4f*Mathf.Repeat(clock*.34f+i*.381966f,1);p.z=-10.715f+.19f*Mathf.Cos(p.x*2)+Mathf.Min(0,p.y)*.12f; f.localPosition=p;
            }
            for(int i=0;i<Spans;i++)
            {
                float restored=1;
                if(i>=3 && i<=6)
                {
                    float start=.06f+(i-3)*.10f;
                    restored=shot==2?0:shot==3?Ramp(start,start+.26f,t):1;
                }
                segments[i].gameObject.SetActive(restored>.001f);
                segments[i].localPosition=Vector3.down*(1-restored)*4.5f;
            }
            for(int i=0;i<crystals.Length;i++)
            {
                float scale=1;
                if(i==0 && shot>=2) scale=0;
                if(i==0 && shot==1) scale=1-Ramp(.75f,.89f,t);
                if(i==1 && shot>=2) scale=0;
                if(i==2 && shot==4) scale=1-Ramp(.56f,.76f,t);
                if(i==2 && shot==5) scale=0;
                var c=game.crystals[i];
                c.gameObject.SetActive(scale>.001f); c.localScale=Vector3.one*scale;
                c.position=crystals[i]+Vector3.up*(.12f*Mathf.Sin(clock*2.7f+i)+.35f*(1-scale));
                c.rotation=Quaternion.Euler(0,clock*68+i*64,8*Mathf.Sin(clock+i));
            }

            switch(shot)
            {
                case 1:
                {
                    // Rush over the hanging river, settle behind the field surveyor as the amber prism is collected.
                    var actor=Land(Vector3.Lerp(V(-6.3f,.6f,-4.8f),crystals[0],Ramp(.23f,.84f,t)));
                    Surveyor(actor,crystals[0]+V(-.8f,0,1),clock,1);
                    var eye=Bezier(V(-15,3.8f,-23),V(-13,6.1f,-14.5f),V(-7.3f,4.4f,-10.8f),V(-5.4f,2.7f,-7.4f),drift);
                    Frame(eye,Vector3.Lerp(V(-5,.2f,-6.8f),actor+Vector3.up*.89f,drift),Mathf.Lerp(52,42,drift),Mathf.Lerp(-3,0,drift));
                    break;
                }
                case 2:
                {
                    // Countershot from the far side: the missing centre leaves both landings and the halted traveler in frame.
                    var actor=Deck(Mathf.Lerp(.02f,.21f,Ramp(0,.61f,t)));
                    Surveyor(actor,West,clock,1-Ramp(.43f,.65f,t));
                    var eye=Bezier(V(-24.4f,4.1f,-17.4f),V(-23.3f,5.5f,-18.7f),V(-19.1f,6.5f,-19.2f),V(-17.2f,5.3f,-19),drift);
                    Frame(eye,Vector3.Lerp(actor+Vector3.up*.85f,Deck(.47f)+Vector3.up*.34f,drift),Mathf.Lerp(45,53,drift));
                    break;
                }
                case 3:
                {
                    // Lateral crane follows the reinstated planks and the first crossing.
                    float crossing=Mathf.Lerp(.18f,.95f,Ramp(.38f,1,t));
                    var actor=Deck(crossing); Surveyor(actor,West,clock,Ramp(.33f,.54f,t));
                    var eye=Bezier(V(-13.5f,-.2f,-15.8f),V(-15,3.8f,-16.7f),V(-20,5.2f,-17),V(-23.6f,3.7f,-17.1f),drift);
                    var aim=Vector3.Lerp(Deck(.45f)+Vector3.up*.25f,actor+Vector3.up*.75f,Ramp(.30f,.82f,t));
                    Frame(eye,aim,Mathf.Lerp(53,42,drift),-2*(1-drift));break;
                }
                case 4:
                {
                    // Low orbit around the frost prism; lift above the west landing to reveal the distant return route.
                    var actor=Land(Vector3.Lerp(West,crystals[2],Ramp(.05f,.70f,t)));
                    Surveyor(actor,crystals[2]+V(-1,0,.2f),clock,1-Ramp(.69f,.88f,t));
                    var eye=Bezier(V(-27.9f,2.0f,-15.7f),V(-29.2f,3.6f,-11.8f),V(-30.8f,7.3f,-10.1f),V(-28.5f,9.3f,-16.2f),drift);
                    var aim=Vector3.Lerp(crystals[2]+Vector3.up*.48f,V(-17.5f,1,-7),Ramp(.56f,1,t));
                    Frame(eye,aim,Mathf.Lerp(40,54,drift));break;
                }
                default:
                {
                    // Follow the surveyor up the plaza; crane past their shoulder into the opening aperture.
                    var front=-game.portal.forward;
                    var actor=gate+front*Mathf.Lerp(5.2f,.45f,Ramp(0,.75f,t));
                    actor=Land(actor);
                    if(Vector2.Distance(new Vector2(actor.x,actor.z),new Vector2(gate.x,gate.z))<4.1f)
                        actor.y=Mathf.Max(actor.y,gate.y-3.44f);
                    Surveyor(actor,gate,clock,1-Ramp(.70f,.85f,t));
                    var eye=Bezier(gate+front*12+V(3.2f,-1.7f,0),gate+front*7+V(2,-1.2f,0),
                        gate+front*4+V(.4f,.3f,0),gate+front*2.5f+V(.15f,.05f,0),drift);
                    Frame(eye,Vector3.Lerp(actor+Vector3.up*1.2f,gate,Ramp(.08f,.75f,t)),Mathf.Lerp(50,62,drift));break;
                }
            }
        }
    }
}

