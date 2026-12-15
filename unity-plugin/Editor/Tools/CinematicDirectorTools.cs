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
        [MCPTool("cinematic_director", Tags = new[] { "camera", "cinematics", "capture" },
            Description = "Plan, record and play camera motion, bake editable clips, and compare storyboards with sampled Timeline animation, framing and cues.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "plan", "storyboard", "timeline_audit", "timeline_storyboard", "save_clip", "play", "stop", "record_start", "record_stop", "status" })]
        [MCPParam("directorId", Description = "timeline_audit/timeline_storyboard: PlayableDirector with an assigned Timeline asset. Supply the output cameraId and optional reference keys.")]
        [MCPParam("subjectIds", Type = "array", ItemType = "string", Description = "Timeline: up to 16 scene object IDs for sampled viewport framing and continuity.")]
        [MCPParam("cues", Type = "array", ItemType = "object", Description = "Timeline: expected {name,time,tolerance?} audio clip starts and signal markers in seconds.")]
        [MCPParam("keys", Type = "array", ItemType = "object", Description = "plan/storyboard/save_clip/play: 2–64 keys {time,position,lookAt|rotation,fov?,cut?}. World vectors; first time zero; subsequent times strictly increase. cut:true holds the previous key until the cut.")]
        [MCPParam("assetPath", Description = "save_clip: new .anim asset path under the authoring root.")]
        [MCPParam("expectedPlanHash", Description = "save_clip: hash from plan for identical keys and assetPath.")]
        [MCPParam("sampleHz", Type = "integer", Description = "record_start: 1–30 camera samples/second, stops after 64 keys. Default 5.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview save_clip without writing.")]
        [MCPParam("samples", Type = "integer", Description = "Number of uniformly spaced samples including the endpoints (2–32, default 6).")]
        [MCPParam("cameraId", Description = "Optional reference camera for layer mask, clear flags and clipping planes.")]
        [MCPParam("width", Type = "integer", Description = "Storyboard panel width, 64–640, default 256.")]
        [MCPParam("height", Type = "integer", Description = "Storyboard panel height, 64–360, default 144.")]
        internal static object Run(Map args)
        {
            try
            {
                string action = ToolRegistry.GetString(args,"action");
                if (action == "record_start" || action == "record_stop" || action == "stop" || action == "status") return SessionAction(args, action);
                bool timeline = action == "timeline_audit" || action == "timeline_storyboard";
                if (!timeline && action != "plan" && action != "storyboard" && action != "save_clip" && action != "play") return ToolError.InvalidArgs("Unknown cinematic director action.");
                var keys = new List<Pose>();
                foreach (var raw in timeline && !args.ContainsKey("keys") ? new List<object>() : SceneAuthoringPlan.List(args,"keys",2,64))
                {
                    var key = SceneAuthoringPlan.Fields(raw,"key","time","position","lookAt","rotation","fov","cut");
                    if (!key.ContainsKey("time") || key.ContainsKey("lookAt") == key.ContainsKey("rotation"))
                        throw new ArgumentException("Every key needs time, position and exactly one of rotation or lookAt.");
                    float time = (float)SceneAuthoringPlan.Number(key,"time",0,0,3600);
                    if (keys.Count == 0 ? time != 0 : time <= keys[keys.Count-1].Time) throw new ArgumentException("Start at time zero and strictly increase key times.");
                    var position = LabInputs.Point(key,"position");
                    Quaternion rotation;
                    if (key.ContainsKey("lookAt"))
                    {
                        var direction = LabInputs.Point(key,"lookAt")-position;
                        if (direction.sqrMagnitude < 1e-8f) throw new ArgumentException("lookAt must differ from the camera position.");
                        var up = Mathf.Abs(Vector3.Dot(direction.normalized,Vector3.up)) > .9999f ? Vector3.forward : Vector3.up;
                        rotation = Quaternion.LookRotation(direction,up);
                    }
                    else rotation = Quaternion.Euler(LabInputs.Point(key,"rotation"));
                    if (key.TryGetValue("cut",out var cut) && !(cut is bool)) throw new ArgumentException("cut must be a boolean.");
                    keys.Add(new Pose { Time=time,Position=position,Rotation=rotation,Fov=(float)SceneAuthoringPlan.Number(key,"fov",55,1,170),Cut=ToolRegistry.GetBool(key,"cut") });
                }
                int samples = SceneAuthoringPlan.Integer(args,"samples",6,2,32);
                Camera source = null;
                if (args.TryGetValue("cameraId",out var id))
                {
                    var go = LabInputs.Id(id);
                    source = go ? go.GetComponent<Camera>() : null;
                    if (!source || !go.scene.IsValid()) return ToolError.InvalidArgs("cameraId requires a scene camera.");
                }
                int width = SceneAuthoringPlan.Integer(args,"width",256,64,640);
                int height = SceneAuthoringPlan.Integer(args,"height",144,64,360);
                if (timeline) return TimelineAudit(args,keys,source,samples,width,height,action == "timeline_storyboard");
                float duration = keys[keys.Count-1].Time;
                var frames = Enumerable.Range(0,samples).Select(i=>Sample(keys,i==samples-1 ? duration : i*duration/(samples-1))).ToList();
                var report = new Map { ["duration"] = duration, ["cuts"] = keys.Skip(1).Where(k=>k.Cut).Select(k=>k.Time).ToArray(),
                    ["frames"] = frames.Select(p=>new Map { ["time"]=p.Time, ["position"]=LabInputs.V(p.Position),
                        ["rotation"]=LabInputs.V(p.Rotation.eulerAngles), ["fov"]=p.Fov }).ToList() };
                if (action == "play") return StartPlayback(keys,source);
                if (action == "save_clip" || args.ContainsKey("assetPath"))
                    return ClipAsset(args,keys,report,action=="save_clip" && !ToolRegistry.GetBool(args,"dryRun"));
                if (action == "storyboard") Render(frames,source,width,height,report);
                return report;
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            catch (Exception e) { return ToolError.Make(ToolErrorCodes.ToolException,e.Message); }
        }
        sealed class Pose { internal float Time,Fov; internal Vector3 Position; internal Quaternion Rotation; internal bool Cut; }

        static Pose Sample(List<Pose> keys,float time)
        {
            int right = keys.FindIndex(k=>k.Time>=time);
            if (right <= 0) return keys[0];
            var a = keys[right-1]; var b = keys[right];
            float t = b.Cut ? (time>=b.Time ? 1 : 0) : Mathf.InverseLerp(a.Time,b.Time,time);
            return new Pose { Time=time,Position=Vector3.Lerp(a.Position,b.Position,t),Rotation=Quaternion.Slerp(a.Rotation,b.Rotation,t),Fov=Mathf.Lerp(a.Fov,b.Fov,t) };
        }

        static void Render(List<Pose> frames,Camera source,int width,int height,Map report)
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                throw new ArgumentException("Storyboard rendering requires an Editor with a graphics device.");
            int cols=Mathf.CeilToInt(Mathf.Sqrt(frames.Count)), rows=Mathf.CeilToInt(frames.Count/(float)cols);
            var sheet = new Texture2D(cols*width,rows*height,TextureFormat.RGB24,false);
            var go = EditorUtility.CreateGameObjectWithHideFlags("Storyboard camera",HideFlags.HideAndDontSave,typeof(Camera));
            try
            {
                var camera = go.GetComponent<Camera>();
                if (source) camera.CopyFrom(source);
                camera.enabled=false;
                camera.orthographic=false;
                camera.usePhysicalProperties=false;
                camera.aspect=width/(float)height;
                camera.ResetProjectionMatrix();
                var background = new Color32[sheet.width*sheet.height];
                sheet.SetPixels32(background);
                for (int i=0;i<frames.Count;i++)
                {
                    var pose=frames[i];
                    camera.transform.SetPositionAndRotation(pose.Position,pose.Rotation);
                    camera.fieldOfView=pose.Fov;
                    var frame=CaptureCore.RenderCamera(camera,width,height);
                    try { sheet.SetPixels32((i%cols)*width,(rows-1-i/cols)*height,width,height,frame.GetPixels32()); }
                    finally { Object.DestroyImmediate(frame); }
                }
                sheet.Apply();
                foreach (var entry in CaptureCore.EncodeResult(sheet,null,true,0)) report[entry.Key]=entry.Value;
                report["columns"]=cols; report["rows"]=rows; report["panelWidth"]=width; report["panelHeight"]=height;
            }
            finally { Object.DestroyImmediate(go); Object.DestroyImmediate(sheet); }
        }
    }
}
#endif
