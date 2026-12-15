#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class CharacterRigBuilderTests
    {
        string folder;
        string prefab => folder+"/Runner.prefab";
        string skin => folder+"/Runner_Skin.asset";
        GameObject source;
        Mesh mesh;

        // A single unskinned neutral mesh. Tapered cross-sections form a
        // torso, neck, head and bilateral limbs with elbows, knees and feet.
        static Mesh Biped()
        {
            var points=new List<Vector3>();
            var faces=new List<int>();
            const int count=12;
            void Tube(bool horizontal,float offset,float sign, params (float at,float width,float depth,float forward)[] sections)
            {
                int start=points.Count;
                for (int r=0;r<sections.Length;r++)
                {
                    var s=sections[r];
                    for (int i=0;i<count;i++)
                    {
                        float a=i*Mathf.PI*2/count;
                        float lateral=Mathf.Cos(a)*s.width,z=s.forward+Mathf.Sin(a)*s.depth;
                        points.Add(horizontal ? new Vector3(s.at*sign,offset+lateral,z) : new Vector3(offset+lateral,s.at,z));
                        if (r==0) continue;
                        int p=start+(r-1)*count+i,q=start+(r-1)*count+(i+1)%count;
                        faces.AddRange(new[]{p,p+count,q,q,p+count,q+count});
                    }
                }
                int end=points.Count-count;
                for (int i=1;i<count-1;i++)
                    faces.AddRange(new[]{start,start+i,start+i+1,end,end+i+1,end+i});
            }
            Tube(false,0,1,(.47f,.085f,.047f,0),(.52f,.093f,.064f,0),(.6f,.068f,.048f,0),
                (.7f,.102f,.057f,0),(.77f,.109f,.055f,0),(.8f,.068f,.045f,0),
                (.825f,.033f,.035f,0),(.852f,.032f,.034f,0),(.88f,.055f,.062f,.005f),
                (.94f,.066f,.067f,0),(.98f,.049f,.052f,0),(1,.024f,.025f,0));
            foreach (var side in new[]{-1f,1f})
            {
                Tube(true,.76f,side,(.081f,.041f,.038f,0),(.114f,.043f,.042f,0),(.184f,.036f,.033f,0),
                    (.256f,.026f,.027f,0),(.278f,.025f,.026f,0),(.3f,.03f,.027f,0),
                    (.365f,.023f,.019f,0),(.43f,.018f,.015f,0),(.456f,.026f,.016f,0),(.5f,.014f,.011f,0));
                Tube(false,side*.057f,1,(0,.031f,.074f,.034f),(.029f,.034f,.07f,.033f),(.053f,.025f,.035f,0),
                    (.102f,.025f,.024f,0),(.19f,.039f,.034f,0),(.251f,.03f,.03f,.009f),
                    (.274f,.032f,.035f,.011f),(.302f,.035f,.04f,.008f),(.4f,.046f,.054f,0),(.5f,.048f,.054f,0));
            }
            var result=new Mesh {name="Runner",vertices=points.ToArray(),triangles=faces.ToArray()};
            result.RecalculateBounds();
            result.RecalculateNormals();
            return result;
        }

        [SetUp]
        public void SetUp()
        {
            var name="Rig_"+Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets",name);
            folder="Assets/"+name;
            mesh=Biped();
            AssetDatabase.CreateAsset(mesh,folder+"/Body.asset");
            var material=new Material(Shader.Find("Hidden/Internal-Colored"));
            AssetDatabase.CreateAsset(material,folder+"/Body.mat");
            source=new GameObject("RunnerSource");
            source.AddComponent<MeshFilter>().sharedMesh=mesh;
            source.AddComponent<MeshRenderer>().sharedMaterial=material;
            source.transform.position=Vector3.one*4;
        }

        [TearDown]
        public void TearDown()
        {
            if (source) Object.DestroyImmediate(source);
            AssetDatabase.DeleteAsset(folder);
        }

        Map Request() => new Map {["action"]="preview_rig",["assetPath"]=prefab,["instanceId"]=ToolRegistry.GetObjectId(source)};
        static Map Call(Map args) => (Map)ToolRegistry.Execute("character_lab",args);

        [Test]
        public void PreviewAndApplyVerifiedSkinReopenAndDeformWithoutTouchingSource()
        {
            byte[] original=File.ReadAllBytes(folder+"/Body.asset");
            var args=Request();
            var preview=Call(args);
            Assert.IsFalse(preview.ContainsKey("error"),MiniJSON.Serialize(preview));
            Assert.AreEqual(false,preview["applied"]);
            var plan=(Map)preview["plan"];
            var poses=(List<Map>)plan["poses"];
            Assert.AreEqual(true,plan["canApply"],MiniJSON.Serialize(poses.Select(p=>p.Where(k=>k.Key!="thumbnailPngBase64").ToDictionary(k=>k.Key,k=>k.Value)).ToList()));
            Assert.AreEqual(0,((Map)plan["weights"])["unweightedVertices"]);
            Assert.AreEqual(17,((Map)plan["landmarks"]).Count);
            CollectionAssert.AreEqual(new[]{"rest","walkLeft","walkRight","reach"},poses.Select(p=>p["pose"]));
            foreach (var pose in poses.Skip(1))
            {
                Assert.Greater((int)pose["movedVertices"],15);
                Assert.Greater((float)pose["terminalTravelHeights"],.04f);
                Assert.AreEqual(0,pose["severeEdges"]);
                Assert.Greater(Convert.FromBase64String((string)pose["thumbnailPngBase64"]).Length,100);
            }
            args["action"]="apply_rig";
            args["expectedPlanHash"]=preview["planHash"];
            args["dryRun"]=true;
            Assert.AreEqual(false,Call(args)["applied"]);
            Assert.IsFalse(File.Exists(prefab) || File.Exists(skin));
            args.Remove("dryRun");
            var report=Call(args);
            Assert.IsFalse(report.ContainsKey("error"), MiniJSON.Serialize(report));
            Assert.AreEqual(true,report["applied"]);
            Assert.AreEqual(4,report["reopenedPoseCount"]);
            try
            {
                var root=PrefabUtility.LoadPrefabContents(prefab);
                try
                {
                    var renderer=root.GetComponent<SkinnedMeshRenderer>();
                    Assert.AreSame(AssetDatabase.LoadAssetAtPath<Mesh>(skin),renderer.sharedMesh);
                    Assert.AreNotSame(mesh,renderer.sharedMesh);
                    Assert.AreEqual(17,renderer.bones.Length);
                    Assert.AreEqual(17,renderer.sharedMesh.bindposeCount);
                    Assert.AreEqual(mesh.vertexCount,renderer.sharedMesh.boneWeights.Length);
                    foreach (var w in renderer.sharedMesh.boneWeights)
                        Assert.AreEqual(1,w.weight0+w.weight1+w.weight2+w.weight3,.001f);
                    var baked=new Mesh();
                    try
                    {
                        var rest=mesh.vertices;
                        renderer.BakeMesh(baked);
                        Assert.Less(rest.Zip(baked.vertices,Vector3.Distance).Max(),.0001f);
                        root.transform.Find("Hips/Spine/Chest/RightUpperArm/RightLowerArm").localRotation=Quaternion.Euler(0,-45,0);
                        renderer.BakeMesh(baked);
                        var actual=baked.vertices;
                        Assert.Greater(rest.Zip(actual,Vector3.Distance).Max(),.1f);
                        Assert.IsTrue(rest.Select((p,i)=>p.x>-.35f || Vector3.Distance(p,actual[i])<.0001f).All(v=>v));
                    }
                    finally { Object.DestroyImmediate(baked); }
                }
                finally { PrefabUtility.UnloadPrefabContents(root); }
                Assert.IsTrue(Call(args).ContainsKey("error"),"Existing assets must not be overwritten.");
                Assert.AreEqual(0,mesh.bindposeCount);
                Assert.AreEqual(0,source.transform.childCount);
                Assert.IsNull(source.GetComponent<SkinnedMeshRenderer>());
                CollectionAssert.AreEqual(original,File.ReadAllBytes(folder+"/Body.asset"));
            }
            finally
            {
                AssetCheckpointTools.Run(new Map {["action"]="delete",["checkpoint"]=report["checkpoint"],["confirm"]=true});
            }
        }

        [Test]
        public void RejectsStaleLandmarksSourceEditsAndOccupiedOutputs()
        {
            var args=Request();
            var preview=Call(args);
            Assert.IsFalse(preview.ContainsKey("error"),MiniJSON.Serialize(preview));
            args["action"]="apply_rig";
            args["expectedPlanHash"]=preview["planHash"];
            args["landmarks"]=new Map {["RightLowerArm"]=new List<object>{.28f,.76f,.005f}};
            Assert.AreEqual("STALE_PLAN",Call(args)["code"]);
            args.Remove("landmarks");
            var vertices=mesh.vertices;
            vertices[20]+=new Vector3(.001f,0,0);
            mesh.vertices=vertices;
            EditorUtility.SetDirty(mesh);
            AssetDatabase.SaveAssetIfDirty(mesh);
            Assert.AreEqual("STALE_PLAN",Call(args)["code"]);
            Assert.IsFalse(File.Exists(prefab) || File.Exists(skin));
            var blocker=new Mesh { name="Occupied" };
            AssetDatabase.CreateAsset(blocker,skin);
            Assert.IsTrue(Call(args).ContainsKey("error"));
            Assert.AreSame(blocker,AssetDatabase.LoadAssetAtPath<Mesh>(skin));
            Assert.IsFalse(File.Exists(prefab));
        }

        [Test]
        public void RejectsInvalidJointsAndUnsupportedPose()
        {
            var args=Request();
            foreach (var key in new[]{"Unknown","LeftHand","Hips"})
            {
                args["landmarks"]=new Map { [key]=new List<object>{20,1,1} };
                Assert.IsTrue(Call(args).ContainsKey("error"));
            }
            args.Remove("landmarks");
            mesh.vertices=mesh.vertices.Select(p=>new Vector3(p.x*.25f,p.y,p.z)).ToArray();
            Assert.IsTrue(Call(args).ContainsKey("error"));
            Assert.IsFalse(File.Exists(prefab) || File.Exists(skin));
        }
    }
}
#endif
