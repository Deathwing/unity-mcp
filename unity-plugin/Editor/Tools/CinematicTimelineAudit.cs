#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Rendering;
using A = UnityMCP.GraphAuthoringApi;
using Plan = UnityMCP.SceneAuthoringPlan;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static partial class CinematicDirectorTools
    {
        static object TimelineAudit(Map args, List<Pose> keys, Camera camera, int samples, int width, int height, bool visual)
        {
            if (!Plan.Stable) return ToolError.NotSupported("Timeline audit requires stable Edit mode.");
            var timelineType = ToolRegistry.FindType("UnityEngine.Timeline.TimelineAsset");
            if (timelineType == null) return ToolError.NotSupported("Install com.unity.timeline to sample Timeline animation.");
            var selected = args.TryGetValue("directorId",out var id) ? LabInputs.Id(id) : null;
            var director = selected ? selected.GetComponent<PlayableDirector>() : null;
            A.Require(director && timelineType.IsInstanceOfType(director.playableAsset) && camera && camera.gameObject.scene.IsValid()
                && camera.gameObject.scene.isLoaded && director.gameObject.scene == camera.gameObject.scene,
                "Select a PlayableDirector with an assigned Timeline and a camera in the same loaded scene.");
            A.Require(!camera.orthographic && !camera.usePhysicalProperties, "Select a perspective camera with physical properties off.");
            var asset = director.playableAsset;
            double duration = asset.duration;
            A.Require(duration > 0 && duration <= 3600, "Timeline duration must be in (0,3600] seconds.");
            if (keys.Count > 0) A.Require(Math.Abs(duration-keys.Last().Time) < .02,
                "Reference keys must span the Timeline duration (within 20 milliseconds).");
            var subjects = args.ContainsKey("subjectIds") ? Plan.List(args,"subjectIds",0,16).Select(LabInputs.Id).ToArray() : Array.Empty<GameObject>();
            A.Require(subjects.All(s => s && s.scene == camera.gameObject.scene), "Each subject must belong to the camera scene.");
            if (visual && SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                return ToolError.NotSupported("Timeline storyboard rendering requires an Editor with a graphics device.");
            var tracks = new List<Object>();
            void Walk(object track)
            {
                if ((bool)A.Get(track,"mutedInHierarchy")) return;
                tracks.Add((Object)track);
                A.Require(tracks.Count <= 128,"Timeline audit supports up to 128 active tracks.");
                foreach (var child in A.Items(A.Call(track,"GetChildTracks"))) Walk(child);
            }
            foreach (var track in A.Items(A.Call(asset,"GetRootTracks"))) Walk(track);
            if (A.Get(asset,"markerTrack") is Object markerTrack && markerTrack && !tracks.Contains(markerTrack)) Walk(markerTrack);
            var cues = new List<Map>();
            var bindings = new List<Map>();
            foreach (var track in tracks)
            {
                string kind = track.GetType().FullName;
                if (!new[]{"AnimationTrack","AudioTrack","ActivationTrack","SignalTrack","MarkerTrack","GroupTrack"}
                    .Any(k => kind == "UnityEngine.Timeline."+k))
                    return ToolError.NotSupported("Active track type "+kind+" cannot be sampled in the isolated preview. Mute this track to inspect the remaining animation.");
                var target = director.GetGenericBinding(track);
                string type = track.GetType().Name;
                bindings.Add(new Map { ["track"]=track.name, ["type"]=type, ["bound"]=target != null,
                    ["targetId"]=target ? ToolRegistry.GetObjectId(target) : null });
                foreach (var clip in A.Items(A.Call(track,"GetClips")))
                {
                    var source = A.Get(clip,"asset") as Object;
                    if (!source || !new[]{"AnimationPlayableAsset","AudioPlayableAsset","ActivationPlayableAsset"}
                        .Any(k => source.GetType().FullName == "UnityEngine.Timeline."+k))
                        return ToolError.NotSupported("Unsupported clip asset on track "+track.name+".");
                    if (type == "AudioTrack") cues.Add(new Map { ["track"]=track.name, ["type"]="audio",
                        ["name"]=A.Get(clip,"displayName"), ["time"]=A.Get(clip,"start"), ["duration"]=A.Get(clip,"duration") });
                }
                foreach (var marker in A.Items(A.Call(track,"GetMarkers")))
                {
                    if (marker.GetType().FullName != "UnityEngine.Timeline.SignalEmitter") continue;
                    var signal = A.Get(marker,"asset") as Object;
                    cues.Add(new Map { ["track"]=track.name, ["type"]="signal", ["name"]=signal ? signal.name : "",
                        ["time"]=A.Get(marker,"time"), ["assigned"]=signal != null });
                }
            }
            var cueChecks = new List<Map>();
            if (args.ContainsKey("cues"))
                foreach (var raw in Plan.List(args,"cues",0,64))
                {
                    var cue = Plan.Fields(raw,"cue","name","time","tolerance");
                    string name = Plan.Name(A.Str(cue,"name"),"cue name");
                    A.Require(cue.ContainsKey("time"),"Cue requires a time in seconds.");
                    double time = Plan.Number(cue,"time",0,0,duration), tolerance = Plan.Number(cue,"tolerance",.1,0,10);
                    var closest = cues.Where(c => Equals(c["name"],name)).OrderBy(c => Math.Abs(Convert.ToDouble(c["time"])-time)).FirstOrDefault();
                    double? delta = closest != null ? Convert.ToDouble(closest["time"])-time : (double?)null;
                    cueChecks.Add(new Map { ["name"]=name, ["expectedTime"]=time, ["actualTime"]=closest?["time"],
                        ["offsetSeconds"]=delta, ["status"]=!delta.HasValue ? "missing" : Math.Abs(delta.Value)<=tolerance ? "on_time" : "off_time" });
                }
            var roots = camera.gameObject.scene.GetRootGameObjects();
            A.Require(roots.Sum(r => r.GetComponentsInChildren<Transform>(true).Length) <= 8192,
                "Timeline preview supports scenes with up to 8192 transforms.");
            using (var preview = IsolatedCapture.Create(visual ? roots : Array.Empty<GameObject>(), animate:true))
            {
                var sampleCamera = preview.CopyTransform(camera.transform).gameObject.AddComponent<Camera>();
                sampleCamera.CopyFrom(camera);
                sampleCamera.scene = sampleCamera.gameObject.scene;
                sampleCamera.enabled = false;
                sampleCamera.aspect = width/(float)height;
                var standins = subjects.Select(s => preview.CopyTransform(s.transform)).ToArray();
                var playback = preview.NewObject("Timeline sampling").AddComponent<PlayableDirector>();
                playback.playOnAwake = false;
                playback.timeUpdateMode = DirectorUpdateMode.Manual;
                playback.playableAsset = asset;
                playback.extrapolationMode = DirectorWrapMode.Hold;
                foreach (var track in tracks)
                {
                    var binding = director.GetGenericBinding(track);
                    var go = binding as GameObject ?? (binding as Component)?.gameObject;
                    if (!go) continue;
                    A.Require(go.scene == camera.gameObject.scene,"Sampled track bindings must be in the camera scene.");
                    if (track.GetType().Name == "ActivationTrack") playback.SetGenericBinding(track,preview.CopyTransform(go.transform).gameObject);
                    if (track.GetType().Name != "AnimationTrack") continue;
                    var original = go.GetComponent<Animator>();
                    if (!original) continue;
                    foreach (var child in go.GetComponentsInChildren<Transform>(true)) preview.CopyTransform(child);
                    var copy = preview.CopyTransform(go.transform).gameObject;
                    var animator = copy.GetComponent<Animator>();
                    if (!animator) animator = copy.AddComponent<Animator>();
                    animator.avatar = original.avatar;
                    animator.applyRootMotion = original.applyRootMotion;
                    animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                    animator.fireEvents = false;
                    playback.SetGenericBinding(track,animator);
                }
                var frames = new List<Map>();
                var report = new Map { ["duration"]=duration, ["sampleSource"]="isolated_timeline_graph", ["tracks"]=bindings,
                    ["cues"]=cues, ["cueChecks"]=cueChecks, ["frames"]=frames, ["renderers"]=preview.RendererCount,
                    ["skippedRenderers"]=preview.SkippedRendererCount };
                int panels = keys.Count > 0 ? 2 : 1;
                int cols = Mathf.CeilToInt(Mathf.Sqrt(samples)), rows = Mathf.CeilToInt(samples/(float)cols);
                var sheet = visual ? new Texture2D(cols*width*panels,rows*height,TextureFormat.RGB24,false) : null;
                try
                {
                    if (sheet) sheet.SetPixels32(new Color32[sheet.width*sheet.height]);
                    Pose previous = null;
                    playback.RebuildGraph();
                    for (int i = 0; i < samples; i++)
                    {
                        double time = duration*i/(samples-1);
                        playback.time = time;
                        playback.Evaluate();
                        var pose = new Pose { Time=(float)time, Position=sampleCamera.transform.position,
                            Rotation=sampleCamera.transform.rotation, Fov=sampleCamera.fieldOfView };
                        var framing = new List<Map>();
                        for (int j=0; j<standins.Length; j++)
                        {
                            var view = sampleCamera.WorldToViewportPoint(standins[j].position);
                            bool visible = standins[j].gameObject.activeInHierarchy && view.z>=sampleCamera.nearClipPlane &&
                                view.z<=sampleCamera.farClipPlane && view.x>=0 && view.y>=0 && view.x<=1 && view.y<=1;
                            framing.Add(new Map { ["subjectId"]=ToolRegistry.GetObjectId(subjects[j]), ["viewport"]=LabInputs.V(view),
                                ["inFrame"]=visible, ["edgeMargin"]=Mathf.Min(Mathf.Min(view.x,1-view.x),Mathf.Min(view.y,1-view.y)) });
                        }
                        var frame = new Map { ["time"]=time, ["position"]=LabInputs.V(pose.Position), ["rotation"]=LabInputs.V(pose.Rotation.eulerAngles),
                            ["fov"]=pose.Fov, ["subjects"]=framing };
                        var planned = keys.Count > 0 ? Sample(keys,Mathf.Min((float)time,keys.Last().Time)) : null;
                        if (previous != null)
                        {
                            float distance = Vector3.Distance(previous.Position,pose.Position), angle = Quaternion.Angle(previous.Rotation,pose.Rotation);
                            bool cut = keys.Any(k=>k.Cut && k.Time>previous.Time && k.Time<=pose.Time);
                            frame["continuity"] = new Map { ["translation"]=distance, ["rotationDegrees"]=angle,
                                ["speed"]=distance/(pose.Time-previous.Time), ["plannedCut"]=cut, ["largeUnmarkedTurn"]=!cut && angle>=60 };
                        }
                        if (planned != null) frame["planError"] = new Map { ["position"]=Vector3.Distance(planned.Position,pose.Position),
                            ["rotationDegrees"]=Quaternion.Angle(planned.Rotation,pose.Rotation), ["fovDegrees"]=Mathf.Abs(planned.Fov-pose.Fov) };
                        if (sheet)
                        {
                            int x = (i%cols)*panels*width, y = (rows-1-i/cols)*height;
                            var output = preview.Camera;
                            output.CopyFrom(sampleCamera);
                            output.scene = output.gameObject.scene;
                            output.enabled = false;
                            Color32[] Draw(Pose sample, int column)
                            {
                                output.transform.SetPositionAndRotation(sample.Position,sample.Rotation);
                                output.fieldOfView = sample.Fov;
                                var image = CaptureCore.RenderCamera(output,width,height);
                                try
                                {
                                    var pixels = image.GetPixels32();
                                    sheet.SetPixels32(x+width*column,y,width,height,pixels);
                                    return pixels;
                                }
                                finally { Object.DestroyImmediate(image); }
                            }
                            var actual = Draw(pose,panels-1);
                            if (planned != null)
                            {
                                var expected = Draw(planned,0);
                                long sum = 0;
                                for (int k=0;k<actual.Length;k++) sum += Math.Abs(actual[k].r-expected[k].r)+
                                    Math.Abs(actual[k].g-expected[k].g)+Math.Abs(actual[k].b-expected[k].b);
                                frame["meanPixelError"] = sum/(actual.Length*3.0*255.0);
                            }
                        }
                        frames.Add(frame);
                        previous=pose;
                    }
                    if (sheet)
                    {
                        sheet.Apply();
                        foreach (var kv in CaptureCore.EncodeResult(sheet,null,true,0)) report[kv.Key]=kv.Value;
                        report["panelOrder"]=panels==2 ? new[]{"planned","evaluated"} : new[]{"evaluated"};
                        report["columns"]=cols*panels; report["rows"]=rows; report["panelWidth"]=width; report["panelHeight"]=height;
                    }
                    return report;
                }
                finally { if (sheet) Object.DestroyImmediate(sheet); }
            }
        }
    }
}
#endif
