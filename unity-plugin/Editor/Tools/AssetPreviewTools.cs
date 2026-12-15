#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using A = UnityMCP.GraphAuthoringApi;
namespace UnityMCP
{
    internal static class AssetPreviewTools
    {
        [MCPTool("asset_preview", Tags=new[]{"capture"}, Description="Preview lifecycle used by unity_preview_asset. begin creates an additive temporary scene for a shader/material/AnimationClip/VFX asset. sample evaluates a clip; background enables unfocused runtime frames and remembers the previous value; end closes only this temporary scene and restores the active scene/background. A token survives domain reloads. Never saves the user's scenes.")]
        [MCPParam("action",Required=true,EnumValues=new[]{"list","inspect","begin","sample","background","end","thumbnails"})]
        [MCPParam("assets",Type="array",ItemType="object",Description="thumbnails: 1–16 {path,guid,dependencyHash?} for project memory.")]
        [MCPParam("asset",Description="Asset path/guid.")]
        [MCPParam("token",Description="Opaque begin token.")]
        [MCPParam("time",Type="number")]
        internal static object Run(Dictionary<string,object> a)
        {
            try {
                var action=A.Str(a,"action"); var token=A.Str(a,"token");
                if(action=="thumbnails") return VisualAssetPreview.Run(a);
                if(action=="list") {var tokens=new HashSet<string>();for(var i=0;i<SceneManager.sceneCount;i++){var s=SceneManager.GetSceneAt(i);if(s.name.StartsWith("MCPPreview_"))tokens.Add(s.name.Substring(11));if(s.isLoaded)foreach(var root in s.GetRootGameObjects())if(root.name.StartsWith("MCPCamera_")){var id=root.name.Substring(10);if(Guid.TryParseExact(id,"N",out _)&&FindPreview(id).IsValid())tokens.Add(id);}}return new Dictionary<string,object>{{"tokens",new List<string>(tokens)}};}
                if(action=="begin"||action=="inspect") {
                    A.Require(!EditorApplication.isPlayingOrWillChangePlaymode,"Begin requires stable edit mode.");
                    var path=A.Str(a,"asset"); var guidPath=AssetDatabase.GUIDToAssetPath(path); if(guidPath.Length>0)path=guidPath;
                    var asset=AssetDatabase.LoadMainAssetAtPath(path); A.Require(asset!=null,"Asset not found.");
                    var vfxType=ToolRegistry.FindType("UnityEngine.VFX.VisualEffect");
                    var kind=asset is Shader || asset is Material ? "shader" : asset is AnimationClip ? "animation" : asset.GetType().FullName=="UnityEngine.VFX.VisualEffectAsset" && vfxType!=null ? "vfx" : null;
                    A.Require(kind!=null,"Preview supports Shader, Material, AnimationClip and VisualEffectAsset.");
                    if(kind=="animation") { var bindingError=AnimationImportTools.GenericBindingError((AnimationClip)asset,null);if(bindingError!=null)return bindingError; }
                    if(action=="inspect")return new Dictionary<string,object>{{"kind",kind},{"asset",path}};
                    if(token.Length==0)token=Guid.NewGuid().ToString("N");A.Require(Guid.TryParseExact(token,"N",out _),"Invalid preview token.");
                    var key="UnityMCP.Preview."+token;var existing=FindPreview(token);
                    if(existing.IsValid()&&SessionState.GetString(key,"").Length>0)return new Dictionary<string,object>{{"token",token},{"kind",kind},{"target","MCPSubject_"+token},{"camera","MCPCamera_"+token},{"asset",path}};
                    var active=SceneManager.GetActiveScene();
                    SessionState.SetString(key,"active:"+active.handle); SessionState.SetString(key+".activePath",active.path); SessionState.SetString(key+".asset",path);
                    var scene=default(Scene);
                    try {
                        scene=EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Additive); scene.name="MCPPreview_"+token;
                        SceneManager.SetActiveScene(scene);
                        var subject=kind=="vfx"?new GameObject("MCPSubject_"+token):GameObject.CreatePrimitive(PrimitiveType.Sphere); subject.name="MCPSubject_"+token; subject.layer=31;
                        if(kind=="vfx") A.Set(subject.AddComponent(vfxType),"visualEffectAsset",asset);
                        else if(kind=="shader") {
                            var material=asset as Material ?? new Material((Shader)asset); if(!(asset is Material)){material.hideFlags=HideFlags.DontSave;material.name="MCPMaterial_"+token;}
                            subject.GetComponent<Renderer>().sharedMaterial=material;
                        } else {var bindingError=AnimationImportTools.GenericBindingError((AnimationClip)asset,subject);if(bindingError!=null){CloseFailedPreview(scene,active,key,token);return bindingError;}((AnimationClip)asset).SampleAnimation(subject,0);}
                        var cameraGo=new GameObject("MCPCamera_"+token); cameraGo.layer=31; var camera=cameraGo.AddComponent<Camera>();
                        camera.cullingMask=1<<31; camera.clearFlags=CameraClearFlags.SolidColor; camera.backgroundColor=new Color(.04f,.04f,.04f,1); camera.fieldOfView=45; camera.nearClipPlane=.05f; camera.farClipPlane=100;
                        camera.transform.position=new Vector3(0,2,-8); camera.transform.LookAt(new Vector3(0,1,0));
                        var lightGo=new GameObject("MCPLight_"+token); lightGo.layer=31; var light=lightGo.AddComponent<Light>(); light.type=LightType.Directional;light.intensity=2;light.cullingMask=1<<31;light.transform.rotation=Quaternion.Euler(35,-25,0);
                        SceneManager.SetActiveScene(active);
                        return new Dictionary<string,object>{{"token",token},{"kind",kind},{"target",subject.name},{"camera",cameraGo.name},{"asset",path}};
                    } catch { CloseFailedPreview(scene,active,key,token); throw; }
                }
                A.Require(token.Length==32 && Guid.TryParseExact(token,"N",out _),"Invalid preview token.");
                if(action=="end"&&SessionState.GetString("UnityMCP.Preview."+token,"").Length==0){var orphan=FindPreview(token);A.Require(!EditorApplication.isPlayingOrWillChangePlaymode,"Stop play mode before ending the preview.");var alreadyClosed=!orphan.IsValid();if(!alreadyClosed){DestroyOwnedMaterial(orphan,token);EditorSceneManager.CloseScene(orphan,true);}return new Dictionary<string,object>{{"restored",true},{"alreadyClosed",alreadyClosed},{"backgroundStateAvailable",false}};}
                A.Require(SessionState.GetString("UnityMCP.Preview."+token,"").Length>0,"Unknown preview token.");
                var session="UnityMCP.Preview."+token;
                if(action=="background") { if(!SessionState.GetBool(session+".backgroundSet",false)){SessionState.SetBool(session+".background",Application.runInBackground);SessionState.SetBool(session+".backgroundSet",true);} Application.runInBackground=true;return new Dictionary<string,object>{{"enabled",true}}; }
                if(action=="sample") { var clip=AssetDatabase.LoadAssetAtPath<AnimationClip>(SessionState.GetString(session+".asset","")); A.Require(clip!=null,"Preview asset is not an AnimationClip.");var time=a.ContainsKey("time")?(float)A.ConvertValue(a["time"],typeof(float)):0; A.Require(time>=0,"Time must be nonnegative.");var subject=GameObject.Find("MCPSubject_"+token);A.Require(subject!=null,"Preview subject not found.");var bindingError=AnimationImportTools.GenericBindingError(clip,subject);if(bindingError!=null)return bindingError;clip.SampleAnimation(subject,time); return new Dictionary<string,object>{{"sampled",time}}; }
                A.Require(action=="end","Unknown preview action."); A.Require(!EditorApplication.isPlayingOrWillChangePlaymode,"Stop play mode before ending the preview.");
                var preview=FindPreview(token);
                if(SessionState.GetBool(session+".backgroundSet",false))Application.runInBackground=SessionState.GetBool(session+".background",false);
                var saved=SessionState.GetString(session,"");var activePath=SessionState.GetString(session+".activePath",""); for(var i=0;i<SceneManager.sceneCount;i++) { var previous=SceneManager.GetSceneAt(i);if((previous.handle.ToString()==saved.Substring(7)||activePath.Length>0&&previous.path==activePath)&&previous.isLoaded)SceneManager.SetActiveScene(previous); }
                if(preview.IsValid()) { DestroyOwnedMaterial(preview,token);EditorSceneManager.CloseScene(preview,true); }
                SessionState.EraseString(session);SessionState.EraseString(session+".asset");SessionState.EraseString(session+".activePath");SessionState.EraseBool(session+".backgroundSet");SessionState.EraseBool(session+".background");
                return new Dictionary<string,object>{{"restored",true}};
            } catch(OperationCanceledException) { throw; }
            catch(Exception ex) { return ToolError.InvalidArgs(ex.Message); }
        }
        private static void CloseFailedPreview(Scene scene,Scene previous,string key,string token){try {if(previous.IsValid()&&previous.isLoaded)SceneManager.SetActiveScene(previous);if(scene.IsValid()){DestroyOwnedMaterial(scene,token);EditorSceneManager.CloseScene(scene,true);}}finally{SessionState.EraseString(key);SessionState.EraseString(key+".asset");SessionState.EraseString(key+".activePath");}}
        // DontSave alone does not imply ownership: VFXRenderer's native runtime
        // materials also use it. Destroy only the material allocated by begin.
        private static void DestroyOwnedMaterial(Scene scene,string token){foreach(var root in scene.GetRootGameObjects())if(root.name=="MCPSubject_"+token){var renderer=root.GetComponent<MeshRenderer>();var material=renderer==null?null:renderer.sharedMaterial;if(material!=null&&material.name=="MCPMaterial_"+token&&(material.hideFlags&HideFlags.DontSave)!=0&&!EditorUtility.IsPersistent(material))UnityEngine.Object.DestroyImmediate(material);}}
        private static Scene FindPreview(string token){var scene=SceneManager.GetSceneByName("MCPPreview_"+token);if(scene.IsValid())return scene;for(var i=0;i<SceneManager.sceneCount;i++){var candidate=SceneManager.GetSceneAt(i);if(!candidate.isLoaded)continue;var subject=false;var camera=false;foreach(var root in candidate.GetRootGameObjects()){subject|=root.name=="MCPSubject_"+token;camera|=root.name=="MCPCamera_"+token;}if(subject&&camera)return candidate;}return default;}
    }
}
#endif
