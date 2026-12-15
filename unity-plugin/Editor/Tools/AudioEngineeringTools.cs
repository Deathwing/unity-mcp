#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
#if UNITY_MCP_HAS_AUDIO
using UnityEditor.SceneManagement;
using UnityEngine.Audio;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class AudioEngineeringTools
    {
        [MCPTool("audio_engineering", Tags = new[] { "audio", "diagnostics", "authoring" },
            Description = "Author mixer routing and snapshot gain, measure clip PCM and diagnose scene audio.",
            Details = "analyze_clip measures an exact decoded sample window. audit_scene checks assigned resources, mixer routes, active listeners and spatial ranges. create_mixer never overwrites an asset. set_group_volume changes a named snapshot after checking expectedDb. route_source records Undo on a scene AudioSource. Asset authoring is Edit mode only.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "inspect_mixer", "create_mixer", "add_group", "set_group_volume", "route_source", "analyze_clip", "audit_scene" })]
        [MCPParam("assetPath", Description = "Mixer .mixer path or audio clip asset path.")]
        [MCPParam("groupName", Description = "Exact unique mixer group name.")]
        [MCPParam("newGroupName", Description = "add_group: create a child with this new name under groupName.")]
        [MCPParam("snapshotName", Description = "Exact unique snapshot name for the group fader.")]
        [MCPParam("volumeDb", Type = "number", Description = "New group fader gain, -80 to +20 dB.")]
        [MCPParam("expectedDb", Type = "number", Description = "Required on set_group_volume apply. Compare to current gain within 0.001 dB.")]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = "route_source: scene AudioSource or GameObject with exactly one AudioSource.")]
        [MCPParam("offsetFrame", Type = "number", Description = "analyze_clip: first PCM sample frame, default 0.")]
        [MCPParam("frames", Type = "number", Description = "analyze_clip: samples per channel, 1–262144, clipped at the end. Default 65536.")]
        [MCPParam("temporaryLoad", Type = "boolean", Description = "analyze_clip: allow an unloaded DecompressOnLoad clip to load synchronously for analysis and restore its unloaded state. Default false.")]
        [MCPParam("limit", Type = "number", Description = "audit_scene: maximum sources reported, 1–512 (default 100).")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview an authoring change.")]
        internal static object Run(Map args)
        {
#if UNITY_MCP_HAS_AUDIO
            string action = ToolRegistry.GetString(args, "action");
            string path = ToolRegistry.GetString(args, "assetPath");
            if (action == "audit_scene") return Audit(args);
            if (action == "analyze_clip")
            {
                var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(path);
                if (!clip) return ToolError.InvalidArgs("assetPath must resolve to an AudioClip.");
                return Analyze(clip, ToolRegistry.GetInt(args, "offsetFrame"), ToolRegistry.GetInt(args, "frames", 65536),
                    ToolRegistry.GetBool(args, "temporaryLoad"));
            }
            if (action != "inspect_mixer" && action != "create_mixer" && action != "add_group" && action != "set_group_volume" && action != "route_source")
                return ToolError.InvalidArgs("Unknown audio engineering action.");
            if (action != "inspect_mixer" && EditorApplication.isPlayingOrWillChangePlaymode)
                return ToolError.InvalidArgs("Mixer and routing authoring require Edit mode.");
            if (action == "create_mixer") return Create(args, path);
            var mixer = AssetDatabase.LoadAssetAtPath<AudioMixer>(path);
            if (!mixer) return ToolError.InvalidArgs("assetPath must resolve to an AudioMixer.");
            var objects = AssetDatabase.LoadAllAssetsAtPath(path);
            var groups = objects.OfType<AudioMixerGroup>().ToArray();
            var snapshots = objects.OfType<AudioMixerSnapshot>().ToArray();
            if (action == "inspect_mixer")
            {
                var names = new List<string>();
                using (var serialized = new SerializedObject(mixer))
                {
                    var exposed = serialized.FindProperty("m_ExposedParameters");
                    if (exposed != null && exposed.isArray)
                        for (int i = 0; i < Math.Min(exposed.arraySize, 256); i++)
                            names.Add(exposed.GetArrayElementAtIndex(i).FindPropertyRelative("name")?.stringValue);
                }
                return new Map { ["assetPath"] = path, ["groups"] = groups.Take(256).Select(g => (object)g.name).ToList(),
                    ["groupCount"] = groups.Length, ["snapshots"] = snapshots.Take(256).Select(s => (object)s.name).ToList(),
                    ["snapshotCount"] = snapshots.Length, ["exposedParameters"] = names };
            }
            var matches = groups.Where(g => g.name == ToolRegistry.GetString(args, "groupName")).ToArray();
            if (matches.Length != 1) return ToolError.InvalidArgs("groupName must select exactly one group in this mixer.");
            if (action == "route_source") return Route(args, matches[0]);
            if (!ProjectPathResolver.TryResolveExistingFileForWrite(path, out _, out var assetPath, out _, out var why) ||
                !assetPath.StartsWith("Assets/", StringComparison.Ordinal)) return ToolError.InvalidArgs(why ?? "Select a writable mixer under Assets/.");
            if (action == "add_group") return AddGroup(args, mixer, matches[0], groups);
            var selected = snapshots.Where(s => s.name == ToolRegistry.GetString(args, "snapshotName")).ToArray();
            if (selected.Length != 1) return ToolError.InvalidArgs("snapshotName must select exactly one snapshot in this mixer.");
            return SetVolume(args, mixer, matches[0], selected[0]);
#else
            return ToolError.NotSupported("Install the Unity Audio module for audio_engineering.");
#endif
        }

#if UNITY_MCP_HAS_AUDIO
        private const BindingFlags Methods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        private static Map Create(Map args, string path)
        {
            if (!AuthoringAssets.TryResolveNewAssetPath(path, ".mixer", "assetPath", out path, out var error)) return error;
            if (AuthoringAssets.Exists(path)) return ToolError.InvalidArgs("A mixer or another asset already exists at " + path);
            var controller = typeof(AudioImporter).Assembly.GetType("UnityEditor.Audio.AudioMixerController");
            var create = controller?.GetMethod("CreateMixerControllerAtPath", Methods, null, new[] { typeof(string) }, null);
            if (create == null) return ToolError.NotSupported("This Editor's mixer creation API is unavailable.");
            var gate = MutationGate.Check(args, "create_mixer", "create mixer at " + path, false);
            if (gate != null) return gate;
            if (!AuthoringAssets.EnsureParentFolders(path, out var why)) return ToolError.InvalidArgs(why);
            var mixer = create.Invoke(null, new object[] { path }) as AudioMixer;
            return mixer ? new Map { ["created"] = path, ["mixer"] = mixer.name } : ToolError.Make("CREATE_FAILED", "Unity did not create the mixer.");
        }

        private static Map Route(Map args, AudioMixerGroup group)
        {
            if (!ObjectRefResolver.TryResolve(args, out var obj, out var error)) return error;
            var source = obj as AudioSource;
            if (obj is GameObject go)
            {
                var sources = go.GetComponents<AudioSource>();
                if (sources.Length == 1) source = sources[0];
            }
            if (!source || EditorUtility.IsPersistent(source) || !source.gameObject.scene.IsValid())
                return ToolError.InvalidArgs("Select a live scene AudioSource or a GameObject with exactly one AudioSource.");
            string before = source.outputAudioMixerGroup ? source.outputAudioMixerGroup.name : null;
            var result = new Map { ["sourceId"] = ToolRegistry.GetObjectId(source), ["before"] = before,
                ["after"] = group.name, ["mixerPath"] = AssetDatabase.GetAssetPath(group), ["changed"] = source.outputAudioMixerGroup != group };
            var gate = MutationGate.Check(args, "route_source", "route " + source.name + " to " + group.name, false, () => result);
            if (gate != null) return gate;
            if (source.outputAudioMixerGroup != group)
            {
                Undo.RecordObject(source, "Route audio source");
                source.outputAudioMixerGroup = group;
                PrefabUtility.RecordPrefabInstancePropertyModifications(source);
                EditorSceneManager.MarkSceneDirty(source.gameObject.scene);
            }
            return result;
        }

        private static Map AddGroup(Map args, AudioMixer mixer, AudioMixerGroup parent, AudioMixerGroup[] groups)
        {
            string name = ToolRegistry.GetString(args, "newGroupName").Trim();
            if (name.Length == 0 || name.Length > 80 || name.Contains("/") || name.Any(char.IsControl) ||
                groups.Any(g => string.Equals(g.name, name, StringComparison.OrdinalIgnoreCase)))
                return ToolError.InvalidArgs("newGroupName must be unique, 1–80 characters, without slashes or control characters.");
            Type control = mixer.GetType(), groupType = parent.GetType();
            var create = control.GetMethod("CreateNewGroup", Methods, null, new[] { typeof(string), typeof(bool) }, null);
            var attach = control.GetMethod("AddChildToParent", Methods, null, new[] { groupType, groupType }, null);
            var show = control.GetMethod("AddGroupToCurrentView", Methods, null, new[] { groupType }, null);
            if (create == null || attach == null) return ToolError.NotSupported("This Editor's group authoring API is unavailable.");
            // A new mixer has no view until the mixer window initializes it.
            var views = control.GetProperty("views", Methods)?.GetValue(mixer) as Array;
            var activeView = control.GetProperty("currentViewIndex", Methods)?.GetValue(mixer);
            bool hasView = views != null && activeView is int index && index >= 0 && index < views.Length;
            var result = new Map { ["group"] = name, ["parent"] = parent.name, ["mixerPath"] = AssetDatabase.GetAssetPath(mixer) };
            var gate = MutationGate.Check(args, "add_group", "create a mixer group under " + parent.name, false, () => result);
            if (gate != null) return gate;
            Undo.IncrementCurrentGroup();
            int undo = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Create mixer group");
            try
            {
                Undo.RegisterCompleteObjectUndo(new UnityEngine.Object[] { mixer, parent }, "Create mixer group");
                var child = create.Invoke(mixer, new object[] { name, true }) as AudioMixerGroup;
                if (!child) throw new InvalidOperationException("Unity did not create the group.");
                attach.Invoke(mixer, new object[] { child, parent });
                if (hasView && show != null) show.Invoke(mixer, new object[] { child });
                EditorUtility.SetDirty(parent);
                EditorUtility.SetDirty(mixer);
                AssetDatabase.SaveAssetIfDirty(mixer);
                Undo.CollapseUndoOperations(undo);
                result["instanceId"] = ToolRegistry.GetObjectId(child);
                return result;
            }
            catch
            {
                Undo.RevertAllDownToGroup(undo);
                throw;
            }
        }

        private static Map SetVolume(Map args, AudioMixer mixer, AudioMixerGroup group, AudioMixerSnapshot snapshot)
        {
            float value = ToolRegistry.GetFloat(args, "volumeDb", float.NaN);
            if (!(value >= -80 && value <= 20)) return ToolError.InvalidArgs("volumeDb must be between -80 and 20.");
            var getter = group.GetType().GetMethod("GetValueForVolume", Methods, null, new[] { mixer.GetType(), snapshot.GetType() }, null);
            var setter = group.GetType().GetMethod("SetValueForVolume", Methods, null, new[] { mixer.GetType(), snapshot.GetType(), typeof(float) }, null);
            if (getter == null || setter == null) return ToolError.NotSupported("This Editor's snapshot fader API is unavailable.");
            float before = (float)getter.Invoke(group, new object[] { mixer, snapshot });
            var result = new Map { ["snapshot"] = snapshot.name, ["group"] = group.name, ["beforeDb"] = before, ["afterDb"] = value };
            var gate = MutationGate.Check(args, "set_group_volume", "change the snapshot group fader", false, () => result);
            if (gate != null) return gate;
            if (!(Mathf.Abs(ToolRegistry.GetFloat(args, "expectedDb", float.NaN) - before) <= 0.001f))
                return ToolError.Make("VALUE_MISMATCH", "Read the current fader with dryRun and pass expectedDb.", extra: result);
            Undo.RecordObject(snapshot, "Set mixer snapshot fader");
            setter.Invoke(group, new object[] { mixer, snapshot, value });
            EditorUtility.SetDirty(snapshot);
            AssetDatabase.SaveAssetIfDirty(snapshot);
            result["afterDb"] = (float)getter.Invoke(group, new object[] { mixer, snapshot });
            return result;
        }

        internal static Map Analyze(AudioClip clip, int offset, int frames, bool temporaryLoad = false)
        {
            if (offset < 0 || offset >= clip.samples || frames < 1 || frames > 262144)
                return ToolError.InvalidArgs("offsetFrame must be in the clip and frames must be between 1 and 262144.");
            frames = Math.Min(frames, clip.samples - offset);
            if (clip.channels < 1 || (long)frames * clip.channels > 2097152) return ToolError.InvalidArgs("Choose a smaller sample window.");
            var loadType = clip.loadType;
            var loadState = clip.loadState;
            if (loadType != AudioClipLoadType.DecompressOnLoad)
                return PcmUnavailable(clip, "PCM analysis requires the Decompress On Load import type.");
            if (loadState == AudioDataLoadState.Loaded)
                return MeasurePcm(clip, offset, frames);
            if (loadState != AudioDataLoadState.Unloaded)
                return PcmUnavailable(clip, "The clip must finish loading successfully before PCM analysis.");
            if (clip.loadInBackground)
                return PcmUnavailable(clip, "Temporary PCM loading requires a clip with Load In Background disabled.");
            if (!temporaryLoad)
                return PcmUnavailable(clip, "The clip's PCM data is unloaded.", "Retry with temporaryLoad: true to load it for this analysis.");

            Map result;
            try
            {
                result = clip.LoadAudioData() && clip.loadState == AudioDataLoadState.Loaded
                    ? MeasurePcm(clip, offset, frames)
                    : PcmUnavailable(clip, "Unity could not load the clip's PCM data for analysis.");
            }
            finally
            {
                if (clip.loadState != AudioDataLoadState.Unloaded)
                    clip.UnloadAudioData();
            }

            var finalState = clip.loadState;
            if (finalState != AudioDataLoadState.Unloaded)
                result = ToolError.Make("AUDIO_RESTORE_FAILED", "Unity did not restore the clip to its original unloaded state.",
                    extra: new Map { ["loadType"] = loadType.ToString(), ["loadState"] = finalState.ToString() });
            result["loadStateBefore"] = loadState.ToString();
            result["loadStateAfter"] = finalState.ToString();
            return result;
        }

        private static Map PcmUnavailable(AudioClip clip, string message, string suggestion = null) =>
            ToolError.Make(ToolErrorCodes.NotSupported, message, suggestion, false,
                new Map { ["loadType"] = clip.loadType.ToString(), ["loadState"] = clip.loadState.ToString() });

        private static Map MeasurePcm(AudioClip clip, int offset, int frames)
        {
            var pcm = new float[frames * clip.channels];
            if (!clip.GetData(pcm, offset)) return PcmUnavailable(clip, "Unity could not read this clip's PCM data.");
            var channels = new List<object>();
            for (int channel = 0; channel < clip.channels; channel++)
            {
                double peak = 0, squares = 0, sum = 0;
                int nearFullScale = 0, invalid = 0;
                for (int i = channel; i < pcm.Length; i += clip.channels)
                {
                    float x = pcm[i];
                    if (float.IsNaN(x) || float.IsInfinity(x)) { invalid++; continue; }
                    double abs = Math.Abs(x);
                    peak = Math.Max(peak, abs);
                    sum += x;
                    squares += (double)x * x;
                    if (abs >= 0.999) nearFullScale++;
                }
                int valid = frames - invalid;
                double rms = valid > 0 ? Math.Sqrt(squares / valid) : 0;
                channels.Add(new Map { ["channel"] = channel, ["peak"] = peak, ["rms"] = rms,
                    ["rmsDbFS"] = rms > 0 ? (double?)(20 * Math.Log10(rms)) : null, ["dcOffset"] = valid > 0 ? (double?)(sum / valid) : null,
                    ["nearFullScaleSamples"] = nearFullScale, ["invalidSamples"] = invalid });
            }
            return new Map { ["clip"] = clip.name, ["sampleRateHz"] = clip.frequency, ["totalFrames"] = clip.samples,
                ["offsetFrame"] = offset, ["framesAnalyzed"] = frames, ["channels"] = channels };
        }

        internal static Map Audit(Map args)
        {
            int limit = ToolRegistry.GetInt(args, "limit", 100);
            if (limit < 1 || limit > 512) return ToolError.InvalidArgs("limit must be 1–512.");
            var listeners = ScreenGeometry.FindAll<AudioListener>().Where(l => l.isActiveAndEnabled).ToArray();
            var sources = ScreenGeometry.FindAll<AudioSource>(true);
            var rows = new List<object>();
            foreach (var source in sources.Take(limit))
            {
#if UNITY_6000_0_OR_NEWER
                UnityEngine.Object resource = source.resource;
#else
                UnityEngine.Object resource = source.clip;
#endif
                var issues = new List<string>();
                if (resource == null)
                {
                    using (var serialized = new SerializedObject(source))
                    {
                        var prop = serialized.FindProperty("m_Resource") ?? serialized.FindProperty("m_audioClip");
                        bool missing = prop != null && prop.propertyType == SerializedPropertyType.ObjectReference &&
#if UNITY_6000_5_OR_NEWER
                            EntityId.ToULong(prop.objectReferenceEntityIdValue) != 0;
#else
#pragma warning disable CS0618
                            prop.objectReferenceInstanceIDValue != 0;
#pragma warning restore CS0618
#endif
                        issues.Add(missing ? "missingResourceReference" : "noAssignedResource");
                    }
                }
                float? distance = listeners.Length == 1 ? (float?)Vector3.Distance(listeners[0].transform.position, source.transform.position) : null;
                if (source.spatialBlend > 0 && distance.HasValue && distance.Value > source.maxDistance) issues.Add("beyondMaxDistance");
                if (source.mute || source.volume == 0) issues.Add("mutedOrZeroGain");
                rows.Add(new Map { ["source"] = ToolRegistry.GetGameObjectPath(source.gameObject), ["instanceId"] = ToolRegistry.GetObjectId(source),
                    ["resource"] = resource ? resource.name : null, ["active"] = source.isActiveAndEnabled, ["playOnAwake"] = source.playOnAwake,
                    ["group"] = source.outputAudioMixerGroup ? source.outputAudioMixerGroup.name : null,
                    ["spatialBlend"] = source.spatialBlend, ["minDistance"] = source.minDistance, ["maxDistance"] = source.maxDistance,
                    ["rolloff"] = source.rolloffMode.ToString(), ["listenerDistance"] = distance, ["issues"] = issues });
            }
            return new Map { ["activeListeners"] = listeners.Length, ["listenerIssue"] = listeners.Length == 1 ? null :
                (listeners.Length == 0 ? "noActiveListener" : "multipleActiveListeners"), ["sourceCount"] = sources.Length,
                ["omitted"] = sources.Length - rows.Count, ["sources"] = rows };
        }
#endif
    }
}
#endif
