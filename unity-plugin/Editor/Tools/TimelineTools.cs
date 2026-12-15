#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Playables;
using A = UnityMCP.GraphAuthoringApi;

namespace UnityMCP
{
    // Timeline is optional. Reflect its public API to avoid a mandatory assembly dependency.
    internal static class TimelineTools
    {
        [MCPTool("manage_timeline", Tags = new[] { "animation" }, Description = "Create and inspect Timeline assets; add/update/remove tracks and clips, assign a PlayableDirector, bind tracks, and evaluate at a time. Author SignalAssets/emitters/typed persistent receiver reactions, non-overlap easing and overlap clip blends, AnimationPlayableAsset settings, and Cinemachine 3 shots with director camera references. Runtime play/pause/stop supported. Requires com.unity.timeline. Track paths (e.g. Cinematic/Actor) come from get. Asset writes support dryRun and cannot be rolled back by transactional batches; removals require confirm:true.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "create_signal", "add_signal", "update_signal", "remove_signal", "wire_signal", "get_reactions", "status", "create", "get", "add_track", "update_track", "remove_track", "add_clip", "update_clip", "remove_clip", "assign", "bind", "evaluate", "play", "pause", "stop" })]
        [MCPParam("assetPath", Description = "Timeline .playable asset path; create paths are confined to the authoring root.")]
        [MCPParam("frameRate", Type = "number", Description = "create: frames per second (default 60).")]
        [MCPParam("trackType", EnumValues = new[] { "Animation", "Audio", "Activation", "Control", "Playable", "Signal", "Marker", "Group", "Cinemachine" }, Description = "add_track: track type.")]
        [MCPParam("trackName", Description = "add_track/update_track: name without '/'.")]
        [MCPParam("parentTrack", Description = "add_track: optional parent track path.")]
        [MCPParam("track", Description = "Track path from get.")]
        [MCPParam("muted", Type = "boolean", Description = "update_track: mute the track.")]
        [MCPParam("locked", Type = "boolean", Description = "update_track: lock the track in Timeline UI.")]
        [MCPParam("clipAsset", Description = "add_clip: AnimationClip or AudioClip asset path/guid. Other supported tracks create a default clip.")]
        [MCPParam("clipIndex", Type = "number", Description = "update_clip/remove_clip: zero-based clip index from get.")]
        [MCPParam("displayName", Description = "add_clip/update_clip: clip label.")]
        [MCPParam("start", Type = "number", Description = "add_clip/update_clip: start time, seconds (nonnegative).")]
        [MCPParam("duration", Type = "number", Description = "add_clip/update_clip: duration, seconds (positive).")]
        [MCPParam("clipIn", Type = "number", Description = "add_clip/update_clip: source offset, seconds (nonnegative).")]
        [MCPParam("timeScale", Type = "number", Description = "add_clip/update_clip: playback rate (0.001 to 1000).")]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = "assign/bind/evaluate: GameObject with PlayableDirector (assign adds one if missing).")]
        [MCPParam("binding", JsonSchema = ReflectionTools.TargetSchema, Description = "bind: track binding object handle; GameObjects automatically resolve Animator/AudioSource for those tracks.")]
        [MCPParam("time", Type = "number", Description = "evaluate: nonnegative time in seconds.")]
        [MCPParam("camera", JsonSchema=ReflectionTools.TargetSchema, Description="Cinemachine add_clip: camera handle; target selects the assigned PlayableDirector.")]
        [MCPParam("clipSettings", Type="object", Description="Animation clip asset settings: applyFootIK,loop,removeStartOffset.")]
        [MCPParam("signal", Description="SignalAsset .signal path (create_signal: new path).")]
        [MCPParam("markerIndex", Type="number")]
        [MCPParam("emitOnce", Type="boolean")]
        [MCPParam("retroactive", Type="boolean")]
        [MCPParam("targetObject", JsonSchema=ReflectionTools.TargetSchema)]
        [MCPParam("method", Description="wire_signal: public void Method or Component.Method.")]
        [MCPParam("argument", JsonSchema="{\"type\":[\"boolean\",\"integer\",\"number\",\"string\"]}")]
        [MCPParam("easeInDuration", Type="number", Description="Non-overlap ease-in seconds. Overlap blends are computed by Timeline from clip start/duration.")]
        [MCPParam("easeOutDuration", Type="number", Description="Non-overlap ease-out seconds.")]
        [MCPParam("dryRun", Type = "boolean")]
        [MCPParam("confirm", Type = "boolean", Description = "Required for remove_track/remove_clip.")]
        internal static object ManageTimeline(Dictionary<string, object> args)
        {
            var timelineType = ToolRegistry.FindType("UnityEngine.Timeline.TimelineAsset");
            var action = A.Str(args, "action");
            if (action == "status") return new Dictionary<string, object> { { "available", timelineType != null }, { "package", "com.unity.timeline" } };
            if (timelineType == null) return ToolError.NotSupported("Timeline is not installed.", "Install com.unity.timeline with manage_packages.");
            try { return Run(action, args, timelineType); }
            catch (Exception ex) { while (ex is System.Reflection.TargetInvocationException && ex.InnerException != null) ex = ex.InnerException; return ToolError.InvalidArgs("Timeline: " + ex.Message); }
        }
        private static double Number(Dictionary<string, object> a, string key, double fallback) => a.TryGetValue(key, out var v) ? (double)A.ConvertValue(v, typeof(double)) : fallback;
        private static string Name(Dictionary<string, object> a, string key)
        { var n = A.Str(a, key).Trim(); A.Require(n.Length > 0 && !n.Contains("/"), key + " requires a name without '/'."); return n; }
        private static Dictionary<string, object> TrackMap(object timeline)
        { var map = new Dictionary<string, object>(); Walk(A.Items(A.Call(timeline, "GetRootTracks")), "", map); return map; }
        private static void Walk(List<object> tracks, string parent, Dictionary<string, object> map)
        {
            foreach (var t in tracks) { var path = parent + ((UnityEngine.Object)t).name; A.Require(!map.ContainsKey(path), "Duplicate track path: " + path); map.Add(path, t); Walk(A.Items(A.Call(t, "GetChildTracks")), path + "/", map); }
        }
        private static object Run(string action, Dictionary<string, object> a, Type timelineType)
        {
            if (new[]{"create_signal","wire_signal","get_reactions"}.Contains(action)) return TimelineSignals.Run(a,null,null);
            var path = A.Str(a, "assetPath");
            if (action == "create")
            {
                A.Require(AuthoringAssets.TryResolveNewAssetPath(path, ".playable", "assetPath", out path, out var error), error != null ? error["error"].ToString() : "Invalid path.");
                A.Require(!AuthoringAssets.Exists(path), "Asset already exists.");
                var fps = Number(a, "frameRate", 60); A.Require(fps > 0 && fps <= 1000, "frameRate must be positive and at most 1000.");
                var gate = MutationGate.Check(a, action, "create " + path, false); if (gate != null) return gate;
                if (!AuthoringAssets.EnsureParentFolders(path, out var why)) return ToolError.InvalidArgs(why);
                var created = ScriptableObject.CreateInstance(timelineType); created.name = System.IO.Path.GetFileNameWithoutExtension(path);
                A.Set(A.Get(created, "editorSettings"), "frameRate", fps); AssetDatabase.CreateAsset(created, path); Save(created); return Describe(created);
            }
            A.Require(ProjectPathResolver.TryResolveExistingFileForWrite(path, out _, out path, out _, out var reason), reason);
            var timeline = AssetDatabase.LoadAssetAtPath(path, timelineType); A.Require(timeline != null, "assetPath must select a TimelineAsset.");
            if (action == "get") return Describe(timeline);
            var tracks = TrackMap(timeline);
            if (TimelineSignals.Actions.Contains(action)) return TimelineSignals.Run(a,timeline,tracks);
            if (action == "assign" || action == "bind" || action == "evaluate" || action == "play" || action == "pause" || action == "stop") return Director(action, a, (PlayableAsset)timeline, tracks);
            object track = null; var key = A.Str(a, "track");
            if (action != "add_track") A.Require(tracks.TryGetValue(key, out track), "track path not found; use get.");
            if (action == "add_track")
            {
                var n = Name(a, "trackName"); var kind = A.Str(a, "trackType");
                A.Require(new[] { "Animation", "Audio", "Activation", "Control", "Playable", "Signal", "Marker", "Group", "Cinemachine" }.Contains(kind), "Unknown trackType.");
                var type = ToolRegistry.FindType(kind == "Cinemachine" ? "Unity.Cinemachine.CinemachineTrack" : "UnityEngine.Timeline." + kind + "Track"); A.Require(type != null, "Track type unavailable.");
                var parentKey = A.Str(a, "parentTrack"); object parent = null;
                A.Require(parentKey.Length == 0 || tracks.TryGetValue(parentKey, out parent), "parentTrack not found.");
                A.Require(!tracks.ContainsKey((parentKey.Length == 0 ? "" : parentKey + "/") + n), "Track already exists.");
                A.Require(parent == null || parent.GetType().Name == "GroupTrack" || parent.GetType() == type && kind == "Animation", "Parent must be a GroupTrack, or an AnimationTrack for an Animation override track.");
                var gate = MutationGate.Check(a, action, "add " + kind + " track " + n, false); if (gate != null) return gate;
                A.Call(timeline, "CreateTrack", type, parent, n); Save(timeline); return Describe(timeline);
            }
            if (action == "update_track" || action == "remove_track")
            {
                var n = a.ContainsKey("trackName") ? Name(a, "trackName") : ((UnityEngine.Object)track).name;
                var prefix = key.Contains("/") ? key.Substring(0, key.LastIndexOf('/') + 1) : "";
                A.Require(prefix + n == key || !tracks.ContainsKey(prefix + n), "Track name already exists.");
                foreach (var field in new[] { "muted", "locked" }) if (a.ContainsKey(field)) A.Require(a[field] is bool, field + " must be boolean.");
                var gate = MutationGate.Check(a, action, action + " " + key, action == "remove_track"); if (gate != null) return gate;
                if (action == "remove_track") A.Require((bool)A.Call(timeline, "DeleteTrack", track), "Track deletion failed.");
                else { ((UnityEngine.Object)track).name = n; foreach (var field in new[] { "muted", "locked" }) if (a.ContainsKey(field)) A.Set(track, field, a[field]); Save((UnityEngine.Object)track); }
                Save(timeline); return Describe(timeline);
            }
            if (action == "add_clip" || action == "update_clip" || action == "remove_clip")
            {
                object clip = null; UnityEngine.Object source = null;
                if (action == "add_clip")
                {
                    var sourcePath = A.Str(a, "clipAsset"); if (sourcePath.Length > 0) source = (UnityEngine.Object)A.ConvertValue(sourcePath, typeof(UnityEngine.Object));
                    A.Require(track.GetType().Name != "AnimationTrack" || source is AnimationClip, "Animation tracks need an AnimationClip.");
                    A.Require(track.GetType().Name != "AudioTrack" || source is AudioClip, "Audio tracks need an AudioClip.");
                    A.Require(!new[] { "GroupTrack", "MarkerTrack", "SignalTrack" }.Contains(track.GetType().Name), "This track does not support clips.");
                    A.Require(source == null || track.GetType().GetMethods(A.Flags).Any(m => m.Name == "CreateClip" && !m.IsGenericMethod && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsInstanceOfType(source)), "clipAsset is incompatible with the track.");
                }
                else
                {
                    A.Require(a.ContainsKey("clipIndex"), "clipIndex is required."); var index = (int)A.ConvertValue(a["clipIndex"], typeof(int)); var clips = A.Items(A.Call(track, "GetClips"));
                    A.Require(index >= 0 && index < clips.Count, "clipIndex out of range."); clip = clips[index];
                }
                var start = Number(a, "start", clip != null ? (double)A.Get(clip, "start") : 0); var duration = Number(a, "duration", clip != null ? (double)A.Get(clip, "duration") : source is AnimationClip ac ? ac.length : source is AudioClip audio ? audio.length : 1);
                var offset = Number(a, "clipIn", clip != null ? (double)A.Get(clip, "clipIn") : 0); var scale = Number(a, "timeScale", clip != null ? (double)A.Get(clip, "timeScale") : 1);
                A.Require(start >= 0 && duration > 0 && offset >= 0 && scale >= .001 && scale <= 1000, "Invalid clip timing: start/clipIn nonnegative, duration positive, timeScale 0.001–1000.");
                A.Require(!a.ContainsKey("blendInDuration") && !a.ContainsKey("blendOutDuration"),"Overlap blends are computed by Timeline; set clip start/duration to overlap, or use easeInDuration/easeOutDuration."); var easeIn=Number(a,"easeInDuration",clip!=null?(double)A.Get(clip,"easeInDuration"):0); var easeOut=Number(a,"easeOutDuration",clip!=null?(double)A.Get(clip,"easeOutDuration"):0); A.Require(easeIn>=0&&easeOut>=0&&easeIn+easeOut<=duration,"Ease durations must fit within the clip.");
                UnityEngine.Object shotCamera = null; PlayableDirector shotDirector = null;
                if(track.GetType().Name=="CinemachineTrack" && action=="add_clip") { A.Require(a.ContainsKey("camera"),"Cinemachine shot needs camera."); A.Require(ObjectRefResolver.TryResolve(new Dictionary<string,object>{{"target",a["camera"]}},out shotCamera,out _),"Camera not found."); var cameraType=ToolRegistry.FindType("Unity.Cinemachine.CinemachineVirtualCameraBase"); if(shotCamera is GameObject shotGo)shotCamera=shotGo.GetComponent(cameraType); A.Require(shotCamera!=null&&cameraType.IsInstanceOfType(shotCamera),"Camera must be CinemachineVirtualCameraBase."); var directorGo=ToolRegistry.FindGameObject(a); shotDirector=directorGo==null?null:directorGo.GetComponent<PlayableDirector>(); A.Require(shotDirector!=null&&shotDirector.playableAsset==(PlayableAsset)timeline,"target needs a director assigned to this Timeline."); }
                var clipSettings=a.ContainsKey("clipSettings")?A.Obj(a["clipSettings"]):new Dictionary<string,object>(); foreach(var kv in clipSettings) { A.Require(track.GetType().Name=="AnimationTrack" && new[]{"applyFootIK","loop","removeStartOffset"}.Contains(kv.Key),"Unsupported clip setting."); var member=ToolRegistry.FindType("UnityEngine.Timeline.AnimationPlayableAsset").GetProperty(kv.Key); A.Require(member!=null&&member.CanWrite,"Clip setting unavailable."); A.ConvertValue(kv.Value,member.PropertyType); }
                var trackExtensions=ToolRegistry.FindType("UnityEditor.Timeline.TrackExtensions");
                A.Require(trackExtensions!=null,"Installed Timeline package lacks overlap calculation.");
                var gate = MutationGate.Check(a, action, action + " on " + key, action == "remove_clip"); if (gate != null) return gate;
                if (action == "remove_clip") A.Require((bool)A.Call(timeline, "DeleteClip", clip), "Clip deletion failed.");
                else
                {
                    if (clip == null) clip = source == null ? A.Call(track, "CreateDefaultClip") : A.Call(track, "CreateClip", source);
                    A.Require(clip != null, "Track could not create a clip."); A.Set(clip, "start", start); A.Set(clip, "duration", duration); A.Set(clip, "clipIn", offset); A.Set(clip, "timeScale", scale); A.Set(clip,"easeInDuration",easeIn); A.Set(clip,"easeOutDuration",easeOut);
                    if (a.ContainsKey("displayName")) A.Set(clip, "displayName", A.Str(a, "displayName"));
                    var clipObject=(UnityEngine.Object)A.Get(clip,"asset"); foreach(var kv in clipSettings)A.Set(clipObject,kv.Key,kv.Value);
                    if(shotCamera!=null) {
                        var field=clipObject.GetType().GetField("VirtualCamera"); A.Require(field!=null,"Cinemachine shot VirtualCamera unavailable.");
                        var reference=Activator.CreateInstance(field.FieldType); var id=new PropertyName(Guid.NewGuid().ToString("N"));
                        field.FieldType.GetField("exposedName").SetValue(reference,id); field.FieldType.GetField("defaultValue").SetValue(reference,shotCamera); field.SetValue(clipObject,reference);
                        Undo.RecordObject(shotDirector,"Bind Cinemachine shot"); shotDirector.SetReferenceValue(id,shotCamera); EditorUtility.SetDirty(shotDirector);
                    }
                    EditorUtility.SetDirty(clipObject);
                }
                // Older Timeline packages compute overlaps only when the Timeline UI
                // refreshes. Run the same native calculation for headless authoring.
                A.Call(trackExtensions,"ComputeBlendsFromOverlaps",track);
                Save((UnityEngine.Object)track);
                Save(timeline); return Describe(timeline);
            }
            throw new ArgumentException("Unknown action.");
        }
        private static object Director(string action, Dictionary<string, object> a, PlayableAsset timeline, Dictionary<string, object> tracks)
        {
            var go = ToolRegistry.FindGameObject(a); A.Require(go != null, "target must select a GameObject."); var director = go.GetComponent<PlayableDirector>();
            if (action == "assign")
            {
                var gate = MutationGate.Check(a, action, "assign Timeline to " + go.name, false); if (gate != null) return gate;
                if (director == null) director = Undo.AddComponent<PlayableDirector>(go); Undo.RecordObject(director, "Assign Timeline"); director.playableAsset = timeline;
            }
            else
            {
                A.Require(director != null && director.playableAsset == timeline, "target needs a PlayableDirector assigned to this Timeline.");
                if (new[]{"play","pause","stop"}.Contains(action)) { A.Require(Application.isPlaying,"Director playback requires play mode."); var gate=MutationGate.Check(a,action,action+" Timeline",false); if(gate!=null)return gate; A.Call(director,char.ToUpperInvariant(action[0])+action.Substring(1)); }
                else if (action == "evaluate") { var time = Number(a, "time", 0); A.Require(time >= 0, "time must be nonnegative."); var gate = MutationGate.Check(a, action, "evaluate Timeline at " + time, false); if (gate != null) return gate; director.time = time; director.Evaluate(); }
                else
                {
                    A.Require(tracks.TryGetValue(A.Str(a, "track"), out var track), "track not found."); A.Require(a.ContainsKey("binding"), "binding is required.");
                    var bindingArgs = new Dictionary<string, object> { { "target", a["binding"] } };
                    A.Require(ObjectRefResolver.TryResolve(bindingArgs, out var bound, out var error), error != null ? error["error"].ToString() : "Binding not found.");
                    var outputs = ((PlayableAsset)track).outputs.ToList(); A.Require(outputs.Count == 1, "Track must have exactly one playable output.");
                    var required = outputs[0].outputTargetType; if (bound is GameObject boundGo && required != typeof(GameObject)) bound = boundGo.GetComponent(required);
                    A.Require(bound != null && required.IsInstanceOfType(bound), "Binding requires " + required.Name);
                    var gate = MutationGate.Check(a, action, "bind " + A.Str(a, "track"), false); if (gate != null) return gate;
                    Undo.RecordObject(director, "Bind Timeline track"); director.SetGenericBinding((UnityEngine.Object)track, bound);
                }
            }
            EditorUtility.SetDirty(director); UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(go.scene);
            return new Dictionary<string, object> { { "object", ObjectRefResolver.Describe(director) }, { "assetPath", AssetDatabase.GetAssetPath(timeline) }, { "time", director.time } };
        }
        private static void Save(UnityEngine.Object obj) { EditorUtility.SetDirty(obj); AssetDatabase.SaveAssetIfDirty(obj); }
        private static object DescribeClipAsset(UnityEngine.Object asset) { var settings=new Dictionary<string,object>(); if(asset==null)return settings; if(asset.GetType().Name=="AnimationPlayableAsset")foreach(var key in new[]{"applyFootIK","loop","removeStartOffset"})settings[key]=A.JsonValue(A.Get(asset,key)); if(asset.GetType().Name=="CinemachineShot"){var reference=A.Get(asset,"VirtualCamera");settings["camera"]=ObjectRefResolver.Describe((UnityEngine.Object)A.Get(reference,"defaultValue"));settings["exposedName"]=A.Get(reference,"exposedName").ToString();}return settings; }
        private static object Describe(UnityEngine.Object timeline) => new Dictionary<string, object>
        {
            { "assetPath", AssetDatabase.GetAssetPath(timeline) }, { "frameRate", A.Get(A.Get(timeline, "editorSettings"), "frameRate") }, { "duration", A.Get(timeline, "duration") },
            { "tracks", TrackMap(timeline).Select(t => (object)new Dictionary<string, object>
            {
                { "path", t.Key }, { "type", t.Value.GetType().Name }, { "muted", A.Get(t.Value, "muted") }, { "locked", A.Get(t.Value, "locked") },
                { "markers", TimelineSignals.DescribeMarkers(t.Value) },
                { "clips", A.Items(A.Call(t.Value, "GetClips")).Select((c, i) => (object)new Dictionary<string, object> { { "index", i }, { "displayName", A.Get(c, "displayName") }, { "start", A.Get(c, "start") }, { "duration", A.Get(c, "duration") }, { "clipIn", A.Get(c, "clipIn") }, { "timeScale", A.Get(c, "timeScale") }, { "easeInDuration", A.Get(c,"easeInDuration") }, { "easeOutDuration", A.Get(c,"easeOutDuration") }, { "blendInDuration", A.Get(c,"blendInDuration") }, { "blendOutDuration", A.Get(c,"blendOutDuration") }, { "asset", AssetDatabase.GetAssetPath((UnityEngine.Object)A.Get(c, "asset")) }, { "settings", DescribeClipAsset((UnityEngine.Object)A.Get(c,"asset")) } }).ToList() }
            }).ToList() }
        };
    }
}
#endif
