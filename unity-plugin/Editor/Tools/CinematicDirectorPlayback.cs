#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static partial class CinematicDirectorTools
    {
        static Camera sessionCamera;
        static AnimationModeDriver driver;
        static AnimationClip playbackClip;
        static List<Map> recorded;
        static bool recording;
        static int captureHz;
        static double started;
        static string lastStatus = "idle";

        static object ClipAsset(Map args,List<Pose> keys,Map report,bool write)
        {
            if (!AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args,"assetPath"),".anim","assetPath",out var path,out var error)) return error;
            if (AuthoringAssets.Exists(path)) return ToolError.InvalidArgs("Choose a new camera clip path.");
            var evidence = new Map { ["assetPath"]=path, ["keys"]=keys.Select(p=>new Map { ["time"]=p.Time, ["position"]=LabInputs.V(p.Position),
                ["rotation"]=new[]{p.Rotation.x,p.Rotation.y,p.Rotation.z,p.Rotation.w}, ["fov"]=p.Fov, ["cut"]=p.Cut }).ToList() };
            var hash = SceneAuthoringPlan.Hash(evidence);
            report["planHash"]=hash; report["assetPath"]=path; report["saved"]=false;
            if (!write) return report;
            if (!SceneAuthoringPlan.Stable) return ToolError.InvalidArgs("Saving a camera clip requires stable Edit mode.");
            if (!Equals(hash,ToolRegistry.GetString(args,"expectedPlanHash"))) return ToolError.Make("STALE_PLAN","Preview the keys and assetPath and pass their current hash.");
            if (!AuthoringAssets.EnsureParentFolders(path,out var why)) return ToolError.InvalidArgs(why);
            var clip=Bake(keys);
            try
            {
                AssetDatabase.CreateAsset(clip,path);
                if (AssetDatabase.GetAssetPath(clip)!=path) throw new InvalidOperationException("Unity did not create the camera clip.");
                report["saved"]=true;
                return report;
            }
            finally { if (clip && !EditorUtility.IsPersistent(clip)) Object.DestroyImmediate(clip); }
        }

        static AnimationClip Bake(List<Pose> keys)
        {
            var samples=new List<Pose>{keys[0]};
            var cutStarts=new HashSet<int>();
            for (int i=1;i<keys.Count;i++)
            {
                var a=keys[i-1]; var b=keys[i];
                if (b.Cut) cutStarts.Add(samples.Count-1);
                int divisions=b.Cut ? 1 : Mathf.Max(1,Mathf.CeilToInt(Quaternion.Angle(a.Rotation,b.Rotation)/8));
                for (int j=1;j<=divisions;j++)
                {
                    float t=j==divisions ? b.Time : Mathf.Lerp(a.Time,b.Time,j/(float)divisions);
                    if (t<=samples[samples.Count-1].Time) continue;
                    samples.Add(j==divisions ? b : Sample(keys,t));
                }
            }
            var clip=new AnimationClip { name="Camera track",frameRate=30 };
            try
            {
                var rotations=new Quaternion[samples.Count];
                for(int i=0;i<samples.Count;i++)
                {
                    var q=samples[i].Rotation;
                    if(i>0 && Quaternion.Dot(q,rotations[i-1])<0) q=new Quaternion(-q.x,-q.y,-q.z,-q.w);
                    rotations[i]=q;
                }
                void Curve(Type type,string field,Func<int,float> value)
                {
                    var curve=new AnimationCurve(samples.Select((p,i)=>new Keyframe(p.Time,value(i))).ToArray());
                    for (int i=0;i<curve.length;i++)
                    {
                        AnimationUtility.SetKeyBroken(curve,i,true);
                        AnimationUtility.SetKeyLeftTangentMode(curve,i,cutStarts.Contains(i-1) ? AnimationUtility.TangentMode.Constant : AnimationUtility.TangentMode.Linear);
                        AnimationUtility.SetKeyRightTangentMode(curve,i,cutStarts.Contains(i) ? AnimationUtility.TangentMode.Constant : AnimationUtility.TangentMode.Linear);
                    }
                    AnimationUtility.SetEditorCurve(clip,EditorCurveBinding.FloatCurve("",type,field),curve);
                }
                for(int axis=0;axis<3;axis++) { int k=axis; Curve(typeof(Transform),"m_LocalPosition."+"xyz"[k],i=>samples[i].Position[k]); }
                for(int axis=0;axis<4;axis++) { int k=axis; Curve(typeof(Transform),"m_LocalRotation."+"xyzw"[k],i=>rotations[i][k]); }
                Curve(typeof(Camera),"field of view",i=>samples[i].Fov);
                return clip;
            }
            catch { Object.DestroyImmediate(clip); throw; }
        }

        static object StartPlayback(List<Pose> keys,Camera camera)
        {
            if (!camera || camera.transform.parent || camera.orthographic || camera.usePhysicalProperties)
                return ToolError.InvalidArgs("Play needs an unparented perspective camera with physical properties off.");
            if (!SceneAuthoringPlan.Stable || AnimationMode.InAnimationMode() || recording || driver)
                return ToolError.InvalidArgs("Finish the current animation preview or recording and use stable Edit mode.");
            var animator = camera.GetComponent<Animator>();
            if (animator && !animator.runtimeAnimatorController) return ToolError.InvalidArgs("The selected camera has an Animator without a controller.");
            try
            {
                playbackClip=Bake(keys);
                driver=ScriptableObject.CreateInstance<AnimationModeDriver>();
                driver.hideFlags=HideFlags.HideAndDontSave;
                AnimationMode.StartAnimationMode(driver);
                if (!AnimationMode.InAnimationMode(driver)) throw new InvalidOperationException("Unity did not grant the preview driver Animation Mode.");
                sessionCamera=camera; started=EditorApplication.timeSinceStartup; lastStatus="playing";
                Subscribe(); SamplePlayback(0);
                return Status();
            }
            catch { FinishSession("playback_failed"); throw; }
        }

        static object SessionAction(Map args,string action)
        {
            if (action=="status") return Status();
            if (action=="stop")
            {
                if (recording) return ToolError.InvalidArgs("Use record_stop to retrieve this recording.");
                if (driver) FinishSession("stopped");
                return Status();
            }
            if (action=="record_stop")
            {
                if (recorded==null) return ToolError.InvalidArgs("No camera recording is available.");
                if (recording && sessionCamera && recorded.Count<64) CapturePose();
                if (recording) FinishSession("recorded");
                var result=Status();
                result["keys"]=recorded; recorded=null;
                return result;
            }
            if (recorded!=null || driver) return ToolError.InvalidArgs("Finish the current playback or retrieve the previous recording with record_stop.");
            var obj=args.TryGetValue("cameraId",out var id) ? LabInputs.Id(id) : null;
            var camera=obj ? obj.GetComponent<Camera>() : null;
            if (!camera || !camera.gameObject.scene.IsValid() || camera.orthographic || camera.usePhysicalProperties)
                return ToolError.InvalidArgs("record_start requires a perspective scene camera with physical properties off.");
            captureHz=SceneAuthoringPlan.Integer(args,"sampleHz",5,1,30);
            sessionCamera=camera; recorded=new List<Map>(); recording=true; started=EditorApplication.timeSinceStartup;
            lastStatus="recording"; CapturePose(); Subscribe();
            return Status();
        }

        static Map Status() => new Map { ["state"]=lastStatus, ["samples"]=recorded?.Count ?? 0,
            ["cameraId"]=sessionCamera ? ToolRegistry.GetObjectId(sessionCamera) : null, ["recordingAvailable"]=recorded!=null };
        static void CapturePose()
        {
            float t=recorded.Count==0 ? 0 : (float)(EditorApplication.timeSinceStartup-started);
            if (recorded.Count>0 && t<=(float)recorded[recorded.Count-1]["time"]) return;
            var transform=sessionCamera.transform;
            recorded.Add(new Map { ["time"]=t, ["position"]=LabInputs.V(transform.position),
                ["rotation"]=LabInputs.V(transform.eulerAngles), ["fov"]=sessionCamera.fieldOfView });
        }
        static void SamplePlayback(float time)
        {
            AnimationMode.BeginSampling();
            try { AnimationMode.SampleAnimationClip(sessionCamera.gameObject,playbackClip,time); }
            finally { AnimationMode.EndSampling(); }
            EditorApplication.QueuePlayerLoopUpdate();
            SceneView.RepaintAll();
        }
        static void Subscribe()
        {
            EditorApplication.update+=Tick;
            AssemblyReloadEvents.beforeAssemblyReload+=Reload;
            EditorApplication.playModeStateChanged+=ModeChanged;
        }
        static void Reload() => FinishSession("interrupted");
        static void ModeChanged(PlayModeStateChange change) => FinishSession("interrupted");
        static void Tick()
        {
            try
            {
                if (!sessionCamera) { FinishSession("camera_removed"); return; }
                float time=(float)(EditorApplication.timeSinceStartup-started);
                if (recording)
                {
                    if (time-(float)recorded[recorded.Count-1]["time"]>=1f/captureHz) CapturePose();
                    if (recorded.Count>=64) FinishSession("recorded");
                }
                else if (!driver || !AnimationMode.InAnimationMode(driver)) FinishSession("interrupted");
                else if (time>playbackClip.length) FinishSession("completed");
                else SamplePlayback(time);
            }
            catch (Exception ex) { FinishSession("failed: "+ex.Message); }
        }
        static void FinishSession(string status)
        {
            EditorApplication.update-=Tick;
            AssemblyReloadEvents.beforeAssemblyReload-=Reload;
            EditorApplication.playModeStateChanged-=ModeChanged;
            try { if (driver && AnimationMode.InAnimationMode(driver)) AnimationMode.StopAnimationMode(driver); }
            finally
            {
                if (driver) Object.DestroyImmediate(driver);
                if (playbackClip) Object.DestroyImmediate(playbackClip);
                recording=false; sessionCamera=null; driver=null; playbackClip=null; lastStatus=status;
            }
        }
    }
}
#endif
