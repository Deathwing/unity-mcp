#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using A=UnityMCP.GraphAuthoringApi;
namespace UnityMCP
{
    internal static class AnimationImportTools
    {
        private static readonly string[] ImportFields={"animationType","avatarSetup","sourceAvatar","importAnimation","optimizeGameObjects","animationCompression","animationRotationError","animationPositionError","animationScaleError","resampleCurves"};
        private static readonly string[] ClipFields={"name","takeName","firstFrame","lastFrame","loopTime","loopPose","cycleOffset","mirror","lockRootRotation","lockRootHeightY","lockRootPositionXZ","keepOriginalOrientation","keepOriginalPositionY","keepOriginalPositionXZ","heightFromFeet","heightOffset","rotationOffset","hasAdditiveReferencePose","additiveReferencePoseFrame"};
        [MCPTool("manage_animation_import",Tags=new[]{"animation"},Description="Inspect/configure model animation import, humanoid bone mapping, source avatars and root-motion/loop/retarget clip settings. configure {settings,clips?:[{index,settings}],humanBones?:[{humanName,boneName}]} preserves unspecified settings; reimports the model. bake_clip evaluates a source clip on target's Animator/Avatar with optional foot IK and bakes Transform curves to a new generic .anim, restoring the original pose. Edit mode only, dryRun supported. Humanoid retargeting requires a valid humanoid Avatar on target and a humanoid source clip; no automatic skeleton inference.")]
        [MCPParam("action",Required=true,EnumValues=new[]{"get","configure","bake_clip"})]
        [MCPParam("assetPath",Description="get/configure: imported model path; bake_clip: source clip path/guid.")]
        [MCPParam("clipName",Description="bake_clip: named AnimationClip subasset of an imported model.")]
        [MCPParam("settings",Type="object",Description="ModelImporter fields: animationType,avatarSetup,sourceAvatar,importAnimation,optimizeGameObjects,animationCompression,resampleCurves,animationRotationError,animationPositionError,animationScaleError.")]
        [MCPParam("clips",Type="array",ItemType="object",Description="[{index,settings:{firstFrame,lastFrame,name,loopTime,loopPose,mirror,lockRootRotation,lockRootHeightY,lockRootPositionXZ,keepOriginalOrientation,keepOriginalPositionY,keepOriginalPositionXZ,heightFromFeet,heightOffset,rotationOffset,cycleOffset,...}}]")]
        [MCPParam("humanBones",Type="array",ItemType="object",Description="Humanoid mapping: [{humanName,boneName}]. Replaces human mapping; preserves skeleton/rig settings.")]
        [MCPParam("target",JsonSchema=ReflectionTools.TargetSchema)]
        [MCPParam("path",Description="bake_clip: new .anim path.")]
        [MCPParam("frameRate",Type="number",Description="bake_clip: 1–120 FPS, default 30; max 200000 transform samples.")]
        [MCPParam("footIK",Type="boolean")]
        [MCPParam("dryRun",Type="boolean")]
        internal static object Run(Dictionary<string,object> a)
        {
            try {
                A.Require(!EditorApplication.isPlayingOrWillChangePlaymode,"Animation import/bake requires edit mode.");
                if(A.Str(a,"action")=="bake_clip")return Bake(a);
                var path=A.Str(a,"assetPath");var importer=AssetImporter.GetAtPath(path) as ModelImporter;A.Require(importer!=null,"assetPath must select an imported model.");
                var action=A.Str(a,"action");if(action=="get")return Describe(importer);
                A.Require(action=="configure","Unknown action.");A.Require(ProjectPathResolver.TryResolveExistingFileForWrite(path,out var full,out path,out _,out var why),why);
                var edits=new List<Action>();
                if(a.TryGetValue("settings",out var raw))foreach(var kv in A.Obj(raw)){A.Require(ImportFields.Contains(kv.Key),"Unsupported import setting: "+kv.Key);var member=importer.GetType().GetProperty(kv.Key);A.Require(member!=null&&member.CanWrite,"Setting unavailable in this Unity version: "+kv.Key);var value=A.ConvertValue(kv.Value,member.PropertyType);if(kv.Key.EndsWith("Error"))A.Require((float)value>=0,"Compression errors must be nonnegative.");edits.Add(()=>member.SetValue(importer,value));}
                var clips=(importer.clipAnimations.Length>0?importer.clipAnimations:importer.defaultClipAnimations).Select(c=>(ModelImporterClipAnimation)typeof(object).GetMethod("MemberwiseClone",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance).Invoke(c,null)).ToArray();
                if(a.TryGetValue("clips",out var clipRaw))foreach(var obj in A.Items(clipRaw)) {var spec=A.Obj(obj);A.Require(spec.ContainsKey("index"),"Clip index required.");var index=(int)A.ConvertValue(spec["index"],typeof(int));A.Require(index>=0&&index<clips.Length,"Clip index out of range.");var clip=clips[index];foreach(var kv in A.Obj(spec["settings"])){A.Require(ClipFields.Contains(kv.Key),"Unsupported clip setting: "+kv.Key);A.Set(clip,kv.Key,kv.Value);}A.Require(clip.firstFrame>=0&&clip.lastFrame>=clip.firstFrame,"Clip frame range must be nonnegative and ordered.");}
                if(a.ContainsKey("clips"))edits.Add(()=>importer.clipAnimations=clips);
                if(a.TryGetValue("humanBones",out var boneRaw)) {
                    var names=new HashSet<string>();var skeleton=AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponentsInChildren<Transform>(true).Select(t=>t.name).ToHashSet();
                    var bones=A.Items(boneRaw).Select(obj=>{var bone=A.Obj(obj);var human=A.Str(bone,"humanName");var name=A.Str(bone,"boneName");A.Require(HumanTrait.BoneName.Contains(human)&&names.Add(human)&&skeleton.Contains(name),"Invalid/duplicate human bone or missing skeleton bone.");return new HumanBone{humanName=human,boneName=name,limit=new HumanLimit{useDefaultValues=true}};}).ToArray();
                    A.Require(bones.Length>0,"humanBones cannot be empty.");var description=importer.humanDescription;description.human=bones;edits.Add(()=>importer.humanDescription=description);
                }
                var gate=MutationGate.Check(a,action,"reimport model animation settings for "+path,false);if(gate!=null)return gate;
                var original=EditorJsonUtility.ToJson(importer);var meta=File.ReadAllBytes(full+".meta");
                try {foreach(var edit in edits)edit();importer.SaveAndReimport();return Describe((ModelImporter)AssetImporter.GetAtPath(path));}
                catch {EditorJsonUtility.FromJsonOverwrite(original,importer);File.WriteAllBytes(full+".meta",meta);AssetDatabase.ImportAsset(path,ImportAssetOptions.ForceSynchronousImport|ImportAssetOptions.ForceUpdate);throw;}
            }catch(Exception ex){return ToolError.InvalidArgs("Animation import: "+ex.Message);}
        }
        private static object Describe(ModelImporter importer)=>new Dictionary<string,object>{{"assetPath",importer.assetPath},{"settings",ImportFields.ToDictionary(k=>k,k=>A.JsonValue(A.Get(importer,k)))},{"humanBones",importer.humanDescription.human.Select(b=>(object)new Dictionary<string,object>{{"humanName",b.humanName},{"boneName",b.boneName}}).ToList()},{"avatars",AssetDatabase.LoadAllAssetsAtPath(importer.assetPath).OfType<Avatar>().Select(v=>(object)new Dictionary<string,object>{{"name",v.name},{"valid",v.isValid},{"human",v.isHuman}}).ToList()},{"clips",(importer.clipAnimations.Length>0?importer.clipAnimations:importer.defaultClipAnimations).Select((c,i)=>(object)new Dictionary<string,object>{{"index",i},{"settings",ClipFields.ToDictionary(k=>k,k=>A.JsonValue(A.Get(c,k)))}}).ToList()}};
        private static object Bake(Dictionary<string,object> a)
        {
            var clip=ResolveClip(A.Str(a,"assetPath"),A.Str(a,"clipName"));var go=ToolRegistry.FindGameObject(a);A.Require(go!=null,"Target not found.");var animator=go.GetComponent<Animator>();A.Require(animator!=null,"Target needs Animator.");A.Require(animator.hasTransformHierarchy,"Bake needs a visible bone hierarchy; disable Optimize GameObjects on the target rig.");
            A.Require(!clip.humanMotion || animator.avatar!=null&&animator.avatar.isHuman&&animator.avatar.isValid,"Humanoid source requires a valid humanoid target Avatar.");
            A.Require(AnimationUtility.GetObjectReferenceCurveBindings(clip).Length==0&&AnimationUtility.GetCurveBindings(clip).All(b=>b.type==typeof(Transform)||clip.humanMotion&&b.type==typeof(Animator)&&b.path.Length==0&&HumanoidBinding(b.propertyName)),"Bake supports Transform curves and humanoid muscle/root/IK curves; other animated properties and object references require a separate bake workflow.");
            if(!clip.humanMotion) { var bindingError=GenericBindingError(clip,go);if(bindingError!=null)return bindingError; }
            A.Require(AuthoringAssets.TryResolveNewAssetPath(A.Str(a,"path"),".anim","path",out var path,out var error),error!=null?error["error"].ToString():"Invalid path.");A.Require(!AuthoringAssets.Exists(path),"Destination already exists.");
            var fps=a.ContainsKey("frameRate")?(float)A.ConvertValue(a["frameRate"],typeof(float)):30;A.Require(fps>=1&&fps<=120&&clip.length>0,"Bake needs a nonempty clip and FPS 1–120.");
            var transforms=go.GetComponentsInChildren<Transform>(true);var samples=Math.Ceiling((double)clip.length*fps)+1;A.Require(samples>=2&&samples*transforms.Length<=200000,"Bake exceeds 200000 transform samples.");var count=(int)samples;
            var gate=MutationGate.Check(a,"bake_clip","bake retargeted Transform animation to "+path,false);if(gate!=null)return gate;
            var positions=transforms.Select(t=>t.localPosition).ToArray();var rotations=transforms.Select(t=>t.localRotation).ToArray();var scales=transforms.Select(t=>t.localScale).ToArray();
            var graph=PlayableGraph.Create("MCPAnimationBake");var baked=new AnimationClip{frameRate=fps};var curves=Enumerable.Range(0,transforms.Length*10).Select(_=>new AnimationCurve()).ToArray();var fireEvents=animator.fireEvents;animator.fireEvents=false;
            try {
                graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);var playable=AnimationClipPlayable.Create(graph,clip);playable.SetApplyFootIK(ToolRegistry.GetBool(a,"footIK"));AnimationPlayableOutput.Create(graph,"Pose",animator).SetSourcePlayable(playable);graph.Play();
                for(var frame=0;frame<count;frame++){var time=Math.Min(frame/fps,clip.length);playable.SetTime(time);graph.Evaluate(0);for(var i=0;i<transforms.Length;i++){var t=transforms[i];var p=t.localPosition;var q=t.localRotation;var s=t.localScale;var values=new[]{p.x,p.y,p.z,q.x,q.y,q.z,q.w,s.x,s.y,s.z};for(var k=0;k<10;k++)curves[i*10+k].AddKey(time,values[k]);}}
                var properties=new[]{"m_LocalPosition.x","m_LocalPosition.y","m_LocalPosition.z","m_LocalRotation.x","m_LocalRotation.y","m_LocalRotation.z","m_LocalRotation.w","m_LocalScale.x","m_LocalScale.y","m_LocalScale.z"};
                for(var i=0;i<transforms.Length;i++)for(var k=0;k<10;k++)AnimationUtility.SetEditorCurve(baked,EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(transforms[i],go.transform),typeof(Transform),properties[k]),curves[i*10+k]);
                baked.EnsureQuaternionContinuity();A.Require(AuthoringAssets.EnsureParentFolders(path,out var why),why);AssetDatabase.CreateAsset(baked,path);AssetDatabase.SaveAssetIfDirty(baked);return new Dictionary<string,object>{{"created",path},{"samples",count},{"transformCount",transforms.Length},{"retargeted",clip.humanMotion},{"format","Generic Transform curves"}};
            }finally {if(graph.IsValid())graph.Destroy();animator.fireEvents=fireEvents;for(var i=0;i<transforms.Length;i++){transforms[i].localPosition=positions[i];transforms[i].localRotation=rotations[i];transforms[i].localScale=scales[i];}if(!AssetDatabase.Contains(baked))UnityEngine.Object.DestroyImmediate(baked);}
        }
        // A present component is insufficient: Unity silently ignores unknown
        // property names and absent hierarchy paths while sampling a clip.
        // A null target performs only the empty/humanoid preflight.
        internal static Dictionary<string,object> GenericBindingError(AnimationClip clip,GameObject target)
        {
            if(clip.humanMotion)return ToolError.NotSupported("A generic preview cannot evaluate a humanoid AnimationClip.","Bake the clip on a valid humanoid Animator/Avatar first, or preview the actual rig.");
            var bindings=AnimationUtility.GetCurveBindings(clip).Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip)).ToArray();
            if(bindings.Length==0)return ToolError.NotSupported("AnimationClip has no animated bindings to validate.","Add applicable animation curves before previewing or baking the clip.");
            if(target==null)return null;
            var available=new HashSet<(string path,Type type,string property)>();
            foreach(var transform in target.GetComponentsInChildren<Transform>(true))foreach(var binding in AnimationUtility.GetAnimatableBindings(transform.gameObject,target))available.Add((binding.path,binding.type,binding.propertyName));
            var unmatched=bindings.Where(b=>AnimationUtility.GetAnimatedObject(target,b)==null||!available.Contains((b.path,b.type,b.propertyName))).Select(b=>(object)new Dictionary<string,object>{{"path",b.path},{"type",b.type.FullName},{"property",b.propertyName}}).ToList();
            if(unmatched.Count==0)return null;
            var error=ToolError.NotSupported("AnimationClip contains bindings that cannot animate the selected target.","Use the original hierarchy/components, or bake on a compatible rig; sphere previews support only bindings applicable to the sphere.");error["unmatchedBindings"]=unmatched;return error;
        }
        private static bool HumanoidBinding(string property){
            if(HumanTrait.MuscleName.Contains(property))return true;
            // Imported finger muscle bindings use AnimationClip's dotted names.
            foreach(var side in new[]{"Left","Right"})foreach(var finger in new[]{"Thumb","Index","Middle","Ring","Little"}){var prefix=side+"Hand."+finger+".";if(property==prefix+"Spread"||Enumerable.Range(1,3).Any(i=>property==prefix+i+" Stretched"))return true;}
            foreach(var root in new[]{"Root","Motion","LeftFoot","RightFoot","LeftHand","RightHand"})foreach(var axis in new[]{"x","y","z","w"})if(property==root+"Q."+axis||axis!="w"&&property==root+"T."+axis)return true;
            return new[]{"LeftFootIKWeight","RightFootIKWeight","LeftHandIKWeight","RightHandIKWeight"}.Contains(property);
        }
        internal static AnimationClip ResolveClip(string path,string name=""){
            var guidPath=AssetDatabase.GUIDToAssetPath(path);if(guidPath.Length>0)path=guidPath;
            var clips=AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>().Where(c=>!c.name.StartsWith("__preview__")&&(name.Length==0||c.name==name)).ToArray();A.Require(clips.Length==1,"Select exactly one AnimationClip; imported models with multiple clips require clipName.");return clips[0];
        }
    }
}
#endif
