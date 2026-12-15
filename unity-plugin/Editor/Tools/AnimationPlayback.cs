#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using A=UnityMCP.GraphAuthoringApi;
namespace UnityMCP
{
    internal static class AnimationPlayback
    {
        internal static readonly string[] Actions={"play_state","crossfade","sample_clip","get_runtime","configure_animator","create_override_controller","set_overrides","get_overrides"};
        internal static object Run(Dictionary<string,object> a)
        {
            try {
                var action=A.Str(a,"action");
                if(action=="create_override_controller"||action=="set_overrides"||action=="get_overrides")return Overrides(a,action);
                var go=ToolRegistry.FindGameObject(a);A.Require(go!=null,"Target not found.");var animator=go.GetComponent<Animator>();
                if(action=="sample_clip") {
                    A.Require(!EditorApplication.isPlayingOrWillChangePlaymode,"sample_clip is an edit-mode pose operation.");var clip=AnimationImportTools.ResolveClip(A.Str(a,"assetPath"),A.Str(a,"clipName"));A.Require(!clip.humanMotion,"Use bake_clip for avatar-based humanoid evaluation.");
                    var time=a.ContainsKey("normalizedTime")?(float)A.ConvertValue(a["normalizedTime"],typeof(float))*clip.length:a.ContainsKey("time")?(float)A.ConvertValue(a["time"],typeof(float)):0;A.Require(time>=0,"Sample time must be nonnegative.");
                    var animated=AnimationUtility.GetCurveBindings(clip).Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip)).Select(b=>AnimationUtility.GetAnimatedObject(go,b)).Where(o=>o!=null).Distinct().ToArray();
                    var gate=MutationGate.Check(a,action,"sample pose at "+time,false);if(gate!=null)return gate;Undo.RecordObjects(animated,"Sample animation pose");clip.SampleAnimation(go,time);return new Dictionary<string,object>{{"sampled",time},{"object",ObjectRefResolver.Describe(go)}};
                }
                A.Require(animator!=null,"Target needs Animator.");
                if(action=="configure_animator") {var settings=A.Obj(a["settings"]);var edits=new List<Action>();foreach(var kv in settings){A.Require(new[]{"applyRootMotion","avatar","updateMode","cullingMode","speed","fireEvents"}.Contains(kv.Key),"Unsupported Animator setting.");var property=typeof(Animator).GetProperty(kv.Key);var value=A.ConvertValue(kv.Value,property.PropertyType);edits.Add(()=>property.SetValue(animator,value));}var gate=MutationGate.Check(a,action,"configure Animator",false);if(gate!=null)return gate;Undo.RecordObject(animator,"Configure Animator");foreach(var edit in edits)edit();EditorUtility.SetDirty(animator);return new Dictionary<string,object>{{"configured",true}};}
                A.Require(Application.isPlaying,"Runtime playback requires play mode.");var layer=a.ContainsKey("layerIndex")?(int)A.ConvertValue(a["layerIndex"],typeof(int)):0;A.Require(layer>=0&&layer<animator.layerCount,"Layer out of range.");
                if(action=="get_runtime"){var state=animator.GetCurrentAnimatorStateInfo(layer);var next=animator.GetNextAnimatorStateInfo(layer);return new Dictionary<string,object>{{"layer",layer},{"stateHash",state.fullPathHash},{"normalizedTime",state.normalizedTime},{"length",state.length},{"transitioning",animator.IsInTransition(layer)},{"nextStateHash",next.fullPathHash},{"clips",animator.GetCurrentAnimatorClipInfo(layer).Select(c=>(object)new Dictionary<string,object>{{"name",c.clip.name},{"weight",c.weight}}).ToList()}};}
                var name=A.Str(a,"stateName");var hash=Animator.StringToHash(name);A.Require(name.Length>0&&animator.HasState(layer,hash),"State not found; use fully qualified layer/machine/state name.");var normalized=a.ContainsKey("normalizedTime")?(float)A.ConvertValue(a["normalizedTime"],typeof(float)):0;A.Require(normalized>=0,"normalizedTime must be nonnegative.");var duration=a.ContainsKey("duration")?(float)A.ConvertValue(a["duration"],typeof(float)):.1f;A.Require(duration>=0,"duration must be nonnegative.");
                var preview=MutationGate.Check(a,action,action+" "+name,false);if(preview!=null)return preview;
                if(action=="play_state")animator.Play(hash,layer,normalized);else {A.Require(action=="crossfade","Unknown action.");animator.CrossFade(hash,duration,layer,normalized);}return new Dictionary<string,object>{{"requested",action},{"stateHash",hash},{"normalizedTime",normalized}};
            }catch(Exception ex){return ToolError.InvalidArgs("Animation playback: "+ex.Message);}
        }
        private static object Overrides(Dictionary<string,object> a,string action)
        {
            AnimatorOverrideController controller=null;string path=A.Str(a,"assetPath");
            if(action=="create_override_controller") {var source=(RuntimeAnimatorController)A.ConvertValue(path,typeof(RuntimeAnimatorController));A.Require(AuthoringAssets.TryResolveNewAssetPath(A.Str(a,"path"),".overrideController","path",out path,out var error),error!=null?error["error"].ToString():"Invalid path.");A.Require(!AuthoringAssets.Exists(path),"Asset already exists.");var gate=MutationGate.Check(a,action,"create "+path,false);if(gate!=null)return gate;A.Require(AuthoringAssets.EnsureParentFolders(path,out var why),why);controller=new AnimatorOverrideController(source);AssetDatabase.CreateAsset(controller,path);}
            else {controller=(AnimatorOverrideController)A.ConvertValue(path,typeof(AnimatorOverrideController));if(action=="set_overrides")A.Require(ProjectPathResolver.TryResolveExistingFileForWrite(path,out _,out path,out _,out var why),why);}
            var list=new List<KeyValuePair<AnimationClip,AnimationClip>>();controller.GetOverrides(list);
            if(action=="set_overrides") {var changes=A.Obj(a["overrides"]);foreach(var kv in changes){var matches=list.Select((p,i)=>new{p,i}).Where(p=>p.p.Key.name==kv.Key).ToList();A.Require(matches.Count==1,"Original clip name must match exactly one clip: "+kv.Key);var index=matches[0].i;list[index]=new KeyValuePair<AnimationClip,AnimationClip>(list[index].Key,(AnimationClip)A.ConvertValue(kv.Value,typeof(AnimationClip)));}var gate=MutationGate.Check(a,action,"replace animation overrides",false);if(gate!=null)return gate;controller.ApplyOverrides(list);EditorUtility.SetDirty(controller);}
            if(action!="get_overrides")AssetDatabase.SaveAssetIfDirty(controller);return new Dictionary<string,object>{{"assetPath",path},{"overrides",list.Select(p=>(object)new Dictionary<string,object>{{"original",p.Key.name},{"replacement",p.Value==null?null:AssetDatabase.GetAssetPath(p.Value)}}).ToList()}};
        }
    }
}
#endif
