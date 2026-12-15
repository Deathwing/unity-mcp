#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object=UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class AuthoringValidationSafetyTests
    {
        private string _root;
        private string _previousRoot;
        private readonly List<Object> _objects=new List<Object>();
        private readonly List<string> _tokens=new List<string>();

        [SetUp] public void SetUp()
        {
            var name="__McpValidationSafety_"+Guid.NewGuid().ToString("N");
            _root="Assets/"+name;AssetDatabase.CreateFolder("Assets",name);
            _previousRoot=ProjectPathResolver.AuthoringRoot;ProjectPathResolver.TrySetAuthoringRoot(_root,out _);
            // Additive previews need a saved fixture scene. An untitled test
            // runner scene would fail before the binding checks under test.
            var fixture=EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
            Assert.IsTrue(EditorSceneManager.SaveScene(fixture,_root+"/Fixture.unity"));
        }
        [TearDown] public void TearDown()
        {
            foreach(var token in _tokens)AssetPreviewTools.Run(Args(("action","end"),("token",token)));
            _tokens.Clear();foreach(var obj in _objects)if(obj!=null&&!EditorUtility.IsPersistent(obj))Object.DestroyImmediate(obj);
            _objects.Clear();EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
            AssetDatabase.DeleteAsset(_root);ProjectPathResolver.TrySetAuthoringRoot(_previousRoot,out _);
        }
        private static Dictionary<string,object> Args(params (string key,object value)[] entries)
        {var result=new Dictionary<string,object>();foreach(var item in entries)result[item.key]=item.value;return result;}
        private GameObject Target(bool sphere=false)
        {var target=sphere?GameObject.CreatePrimitive(PrimitiveType.Sphere):new GameObject("McpValidationTarget_"+Guid.NewGuid().ToString("N"));_objects.Add(target);return target;}
        private AnimationClip Clip(string name,string bindingPath="",Type type=null,string property="m_LocalPosition.x",float duration=1)
        {
            var clip=new AnimationClip();AnimationUtility.SetEditorCurve(clip,EditorCurveBinding.FloatCurve(bindingPath,type??typeof(Transform),property),AnimationCurve.Linear(0,0,duration,2));
            AssetDatabase.CreateAsset(clip,_root+"/"+name+".anim");AssetDatabase.SaveAssetIfDirty(clip);return clip;
        }
        private static void Error(object result,string code)
        {var error=result as Dictionary<string,object>;Assert.IsNotNull(error);Assert.IsTrue(error.ContainsKey("error"),MiniJSON.Serialize(error));Assert.AreEqual(code,error["code"],MiniJSON.Serialize(error));}

        [Test] public void RootTransformBinding_IsApplicableAndActuallyMovesSphere()
        {
            var sphere=Target(true);var clip=Clip("Root");Assert.IsNull(AnimationImportTools.GenericBindingError(clip,sphere));
            clip.SampleAnimation(sphere,.5f);Assert.AreEqual(1,sphere.transform.localPosition.x,1e-4f);
        }
        [Test] public void ChildBinding_IsApplicableWhenTheTargetHierarchyExists()
        {
            var root=Target();var child=new GameObject("Child");child.transform.SetParent(root.transform,false);
            var clip=Clip("Child","Child");Assert.IsNull(AnimationImportTools.GenericBindingError(clip,root));
            clip.SampleAnimation(root,.5f);Assert.AreEqual(1,child.transform.localPosition.x,1e-4f);
        }
        [TestCase("Child","transform","m_LocalPosition.x")]
        [TestCase("","camera","field of view")]
        [TestCase("","transform","bogusProperty")]
        public void MissingPathComponentOrProperty_IsNotReportedAsApplicable(string path,string component,string property)
        {
            var error=AnimationImportTools.GenericBindingError(Clip("Unsupported",path,component=="camera"?typeof(Camera):typeof(Transform),property),Target(true));
            Error(error,ToolErrorCodes.NotSupported);Assert.AreEqual(1,((List<object>)error["unmatchedBindings"]).Count);
        }
        [TestCase("inspect")]
        [TestCase("begin")]
        public void EmptyPreview_IsRejectedBeforeAllocatingAScene(string action)
        {
            var clip=new AnimationClip();AssetDatabase.CreateAsset(clip,_root+"/Empty.anim");var scenes=SceneManager.sceneCount;var active=SceneManager.GetActiveScene();
            Error(AssetPreviewTools.Run(Args(("action",action),("asset",_root+"/Empty.anim"))),ToolErrorCodes.NotSupported);
            Assert.AreEqual(scenes,SceneManager.sceneCount);Assert.AreEqual(active,SceneManager.GetActiveScene());
        }
        [TestCase("Child","m_LocalPosition.x")]
        [TestCase("","bogusProperty")]
        public void UnsupportedPreview_RestoresSceneAndErasesRecoveryState(string path,string property)
        {
            Clip("Unsupported",path,typeof(Transform),property);var token=Guid.NewGuid().ToString("N");_tokens.Add(token);
            var scenes=SceneManager.sceneCount;var active=SceneManager.GetActiveScene();
            Error(AssetPreviewTools.Run(Args(("action","begin"),("asset",_root+"/Unsupported.anim"),("token",token))),ToolErrorCodes.NotSupported);
            Assert.AreEqual(scenes,SceneManager.sceneCount);Assert.AreEqual(active,SceneManager.GetActiveScene());Assert.IsFalse(SceneManager.GetSceneByName("MCPPreview_"+token).IsValid());
            foreach(var suffix in new[]{"",".asset",".activePath"})Assert.IsEmpty(SessionState.GetString("UnityMCP.Preview."+token+suffix,""));
        }
        [Test] public void UntitledScenePreviewFailure_DoesNotLeakRecoveryState()
        {
            Clip("Root");var token="d21c849e639c4e7fa5c8711d41f9105a";_tokens.Add(token);
            var active=EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);var scenes=SceneManager.sceneCount;
            Error(AssetPreviewTools.Run(Args(("action","begin"),("asset",_root+"/Root.anim"),("token",token))),ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(active,SceneManager.GetActiveScene());Assert.AreEqual(scenes,SceneManager.sceneCount);
            Assert.IsFalse(SceneManager.GetSceneByName("MCPPreview_"+token).IsValid());
            foreach(var suffix in new[]{"",".asset",".activePath"})Assert.IsEmpty(SessionState.GetString("UnityMCP.Preview."+token+suffix,""));
        }
        [Test] public void ValidPreview_SamplesAndCleansUpItsScene()
        {
            Clip("Root");var token=Guid.NewGuid().ToString("N");_tokens.Add(token);var scenes=SceneManager.sceneCount;var active=SceneManager.GetActiveScene();
            var begin=(Dictionary<string,object>)AssetPreviewTools.Run(Args(("action","begin"),("asset",_root+"/Root.anim"),("token",token)));Assert.IsFalse(begin.ContainsKey("error"),MiniJSON.Serialize(begin));
            var sample=(Dictionary<string,object>)AssetPreviewTools.Run(Args(("action","sample"),("token",token),("time",.5)));Assert.IsFalse(sample.ContainsKey("error"),MiniJSON.Serialize(sample));
            Assert.AreEqual(1,GameObject.Find("MCPSubject_"+token).transform.localPosition.x,1e-4f);
            AssetPreviewTools.Run(Args(("action","end"),("token",token)));Assert.AreEqual(scenes,SceneManager.sceneCount);Assert.AreEqual(active,SceneManager.GetActiveScene());
        }
        [TestCase(true,"Child","m_LocalPosition.x")]
        [TestCase(false,"Child","m_LocalPosition.x")]
        [TestCase(true,"","bogusProperty")]
        [TestCase(false,"","bogusProperty")]
        public void InapplicableGenericBake_RejectsWithoutWritingOrChangingPose(bool dryRun,string path,string property)
        {
            Clip("Missing",path,typeof(Transform),property);AssertBakeRejected("Missing",dryRun,ToolErrorCodes.NotSupported);
        }
        [TestCase(true)]
        [TestCase(false)]
        public void EmptyBake_IsRejectedWithoutWritingOrChangingPose(bool dryRun)
        {
            AssetDatabase.CreateAsset(new AnimationClip(),_root+"/Empty.anim");AssertBakeRejected("Empty",dryRun,ToolErrorCodes.NotSupported);
        }
        [TestCase(true)]
        [TestCase(false)]
        public void HugeFiniteBakeDuration_IsBoundedBeforeIntegerConversion(bool dryRun)
        {
            var clip=Clip("Huge",duration:100000000);Assert.Greater(clip.length*30.0,int.MaxValue);
            AssertBakeRejected("Huge",dryRun,ToolErrorCodes.InvalidArgs);
        }
        private void AssertBakeRejected(string clipName,bool dryRun,string code)
        {
            var target=Target();var animator=target.AddComponent<Animator>();target.transform.localPosition=new Vector3(3,4,5);target.transform.localRotation=Quaternion.Euler(20,30,40);target.transform.localScale=new Vector3(2,3,4);
            var position=target.transform.localPosition;var rotation=target.transform.localRotation;var scale=target.transform.localScale;var fireEvents=animator.fireEvents;var output=_root+"/Rejected.anim";
            Error(AnimationImportTools.Run(Args(("action","bake_clip"),("assetPath",_root+"/"+clipName+".anim"),("target",ToolRegistry.GetObjectId(target)),("path",output),("frameRate",30.0),("dryRun",dryRun))),code);
            Assert.IsFalse(File.Exists(output));Assert.IsFalse(File.Exists(output+".meta"));Assert.AreEqual(position,target.transform.localPosition);Assert.AreEqual(rotation,target.transform.localRotation);Assert.AreEqual(scale,target.transform.localScale);Assert.AreEqual(fireEvents,animator.fireEvents);
        }
    }
}
#endif
