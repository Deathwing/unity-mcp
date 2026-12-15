#if UNITY_EDITOR
using System.Collections.Generic;
using System;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Playables;
using Object = UnityEngine.Object;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class CinematicDirectorTests
    {
        [Test]
        public void TimelineAuditSamplesBoundAnimationAndLeavesTheSelectedDirectorUntouched()
        {
            var type=ToolRegistry.FindType("UnityEngine.Timeline.TimelineAsset");
            if (type==null) Assert.Ignore("Timeline package unavailable.");
            var timeline=(PlayableAsset)ScriptableObject.CreateInstance(type);
            var camera=new GameObject("Shot camera").AddComponent<Camera>();
            var subject=GameObject.CreatePrimitive(PrimitiveType.Cube);
            subject.name="Framing target";
            var director=new GameObject("Test timeline").AddComponent<PlayableDirector>();
            var clip=new AnimationClip();
            Object track=null, playable=null;
            try
            {
                var animator=camera.gameObject.AddComponent<Animator>();
                subject.transform.position=Vector3.forward*10;
                AnimationUtility.SetEditorCurve(clip,EditorCurveBinding.FloatCurve("",typeof(Transform),"m_LocalPosition.x"),
                    AnimationCurve.Linear(0,0,1,4));
                track=(Object)GraphAuthoringApi.Call(timeline,"CreateTrack",ToolRegistry.FindType("UnityEngine.Timeline.AnimationTrack"),null,"Camera");
                var shot=GraphAuthoringApi.Call(track,"CreateClip",clip);
                playable=GraphAuthoringApi.Get(shot,"asset") as Object;
                GraphAuthoringApi.Set(shot,"duration",1d);
                director.playableAsset=timeline;
                director.SetGenericBinding(track,animator);
                director.time=.25;
                var result=Exec("cinematic_director",("action","timeline_audit"),("directorId",ToolRegistry.GetObjectId(director)),
                    ("cameraId",ToolRegistry.GetObjectId(camera)),("subjectIds",L(ToolRegistry.GetObjectId(subject))),
                    ("cues",L(D(("name","Bell"),("time",.5)))),("samples",3));
                AssertOk(result);
                var frames=(List<Map>)result["frames"];
                Assert.AreEqual(2,((float[])frames[1]["position"])[0],.1);
                Assert.AreEqual(true,((List<Map>)frames[1]["subjects"])[0]["inFrame"]);
                Assert.AreEqual("missing",((List<Map>)result["cueChecks"])[0]["status"]);
                Assert.AreEqual(Vector3.zero,camera.transform.position);
                Assert.AreEqual(.25,director.time,1e-5);
                if (SystemInfo.graphicsDeviceType!=UnityEngine.Rendering.GraphicsDeviceType.Null)
                {
                    var keys=L(D(("time",0),("position",L(0,0,0)),("rotation",L(0,0,0))),
                        D(("time",1),("position",L(0,0,0)),("rotation",L(0,0,0))));
                    var visual=Exec("cinematic_director",("action","timeline_storyboard"),("directorId",ToolRegistry.GetObjectId(director)),
                        ("cameraId",ToolRegistry.GetObjectId(camera)),("keys",keys),("samples",3),("width",96),("height",96));
                    AssertOk(visual);
                    CollectionAssert.AreEqual(new[]{"planned","evaluated"},(string[])visual["panelOrder"]);
                    Assert.Greater((double)((List<Map>)visual["frames"])[1]["meanPixelError"],0);
                    Assert.AreEqual(Vector3.zero,camera.transform.position);
                    Assert.AreEqual(.25,director.time,1e-5);
                }
            }
            finally
            {
                Object.DestroyImmediate(director.gameObject);
                Object.DestroyImmediate(subject);
                Object.DestroyImmediate(camera.gameObject);
                if (track) Object.DestroyImmediate(track);
                if (playable) Object.DestroyImmediate(playable);
                Object.DestroyImmediate(timeline);
                Object.DestroyImmediate(clip);
            }
        }
        [Test] public void PoseInterpolationAndHardCutAreTimeAccurate()
        {
            var keys=L(D(("time",0),("position",L(0,0,0)),("lookAt",L(0,0,1)),("fov",40)),
                D(("time",1),("position",L(2,0,0)),("rotation",L(0,45,0)),("fov",60)),
                D(("time",2),("position",L(10,0,0)),("rotation",L(0,90,0)),("cut",true)));
            var result=Exec("cinematic_director",("action","plan"),("keys",keys),("samples",5));
            AssertOk(result);
            var frames=(List<Map>)result["frames"];
            Assert.AreEqual(1,((float[])frames[1]["position"])[0]);
            Assert.AreEqual(50,frames[1]["fov"]);
            Assert.AreEqual(2,((float[])frames[3]["position"])[0]);
            Assert.AreEqual(10,((float[])frames[4]["position"])[0]);
        }
        [Test] public void RejectsDegenerateLookAndDuplicateTime()
        {
            var keys=L(D(("time",0),("position",L(0,0,0)),("lookAt",L(0,0,0))),
                D(("time",0),("position",L(1,0,0)),("rotation",L(0,0,0))));
            AssertError(Exec("cinematic_director",("action","plan"),("keys",keys)),"INVALID_ARGS");
        }

        [Test] public void RecordAndPlayCameraAndRestoreOriginalPose()
        {
            var camera=new GameObject("Camera track test").AddComponent<Camera>();
            try
            {
                var id=ToolRegistry.GetObjectId(camera);
                AssertOk(Exec("cinematic_director",("action","record_start"),("cameraId",id)));
                camera.transform.position=Vector3.one;
                var recording=Exec("cinematic_director",("action","record_stop"));
                AssertOk(recording);
                Assert.That(((List<Map>)recording["keys"]).Count,Is.GreaterThanOrEqualTo(2));
                var keys=L(D(("time",0),("position",L(3,4,5)),("rotation",L(0,0,0))),
                    D(("time",4),("position",L(4,5,6)),("rotation",L(0,30,0))));
                AssertOk(Exec("cinematic_director",("action","play"),("cameraId",id),("keys",keys)));
                Assert.That(Vector3.Distance(camera.transform.position,new Vector3(3,4,5)),Is.LessThan(.0001f));
                AssertOk(Exec("cinematic_director",("action","stop")));
                Assert.That(Vector3.Distance(camera.transform.position,Vector3.one),Is.LessThan(.0001f));
            }
            finally
            {
                Exec("cinematic_director",("action","record_stop"));
                Exec("cinematic_director",("action","stop"));
                Object.DestroyImmediate(camera.gameObject);
            }
        }

        [Test, Category("WritesProjectAssets")]
        public void SavedCameraClipHasEditableCurvesAndAHardCut()
        {
            string path = "CameraTrackTest-" + Guid.NewGuid().ToString("N") + ".anim";
            var keys = L(D(("time",0),("position",L(0,0,0)),("rotation",L(0,0,0))),
                D(("time",1),("position",L(3,0,0)),("rotation",L(0,90,0)),("cut",true)));
            var plan = Exec("cinematic_director",("action","plan"),("keys",keys),("assetPath",path));
            AssertOk(plan);
            string resolved = (string)plan["assetPath"];
            try
            {
                var result = Exec("cinematic_director",("action","save_clip"),("keys",keys),("assetPath",path),("expectedPlanHash",plan["planHash"]));
                AssertOk(result);
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(resolved);
                Assert.IsNotNull(clip);
                var binding = EditorCurveBinding.FloatCurve("",typeof(Transform),"m_LocalPosition.x");
                var curve = AnimationUtility.GetEditorCurve(clip,binding);
                Assert.AreEqual(0,curve.Evaluate(.99f));
                Assert.AreEqual(3,curve.Evaluate(1));
            }
            finally { AssetDatabase.DeleteAsset(resolved); }
        }
    }
}
#endif
