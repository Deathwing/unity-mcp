#if UNITY_EDITOR && UNITY_MCP_HAS_AUDIO
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class AudioEngineeringToolsTests
    {
        private static Map Call(params (string, object)[] args) =>
            (Map)AudioEngineeringTools.Run(args.ToDictionary(x => x.Item1, x => x.Item2));

        [Test]
        public void StereoWindowMeasuresEachChannelAndDoesNotWrapAtEnd()
        {
            var clip = AudioClip.Create("stereo", 4, 2, 8000, false);
            try
            {
                Assert.IsTrue(clip.SetData(new float[] { 0, 0, 1, .5f, -1, .5f, 0, 0 }, 0));
                var result = AudioEngineeringTools.Analyze(clip, 1, 2);
                var channels = ((List<object>)result["channels"]).Cast<Map>().ToArray();
                Assert.AreEqual(2, channels[0]["nearFullScaleSamples"]);
                Assert.AreEqual(0.0, channels[0]["dcOffset"]);
                Assert.AreEqual(1.0, channels[0]["rms"]);
                Assert.AreEqual(-6.0206, (double)channels[1]["rmsDbFS"], 0.0001);
                Assert.AreEqual(1, AudioEngineeringTools.Analyze(clip, 3, 10)["framesAnalyzed"]);
                Assert.AreEqual("INVALID_ARGS", AudioEngineeringTools.Analyze(clip, 4, 2)["code"]);
            }
            finally { UnityEngine.Object.DestroyImmediate(clip); }
        }

        [Test, Category("WritesProjectAssets")]
        public void AnalyzeClipTemporarilyLoadsAndRestoresUnloadedPcm()
        {
            string path = "Assets/AudioEngineering-" + Guid.NewGuid().ToString("N") + ".wav";
            try
            {
                var clip = ImportClip(path, AudioClipLoadType.DecompressOnLoad, false);
                Assert.AreEqual(AudioDataLoadState.Unloaded, clip.loadState);
                var args = new Map { ["action"] = "analyze_clip", ["assetPath"] = path };
                var refusal = (Map)AudioEngineeringTools.Run(args);
                Assert.AreEqual("NOT_SUPPORTED", refusal["code"]);
                Assert.AreEqual("DecompressOnLoad", refusal["loadType"]);
                Assert.AreEqual("Unloaded", refusal["loadState"]);
                StringAssert.Contains("temporaryLoad", (string)refusal["suggestion"]);
                Assert.AreEqual(AudioDataLoadState.Unloaded, clip.loadState);

                args["temporaryLoad"] = true;
                args["offsetFrame"] = -1;
                Assert.AreEqual("INVALID_ARGS", ((Map)AudioEngineeringTools.Run(args))["code"]);
                Assert.AreEqual(AudioDataLoadState.Unloaded, clip.loadState);
                args.Remove("offsetFrame");

                byte[] importerBefore = File.ReadAllBytes(path + ".meta");
                var result = (Map)AudioEngineeringTools.Run(args);
                Assert.IsFalse(result.ContainsKey("error"), result.TryGetValue("error", out var error) ? (string)error : null);
                Assert.AreEqual(1600, result["framesAnalyzed"]);
                Assert.AreEqual(.5, (double)((Map)((List<object>)result["channels"]).Single())["peak"], .0001);
                Assert.AreEqual("Unloaded", result["loadStateBefore"]);
                Assert.AreEqual("Unloaded", result["loadStateAfter"]);
                Assert.AreEqual(AudioDataLoadState.Unloaded, clip.loadState);
                CollectionAssert.AreEqual(importerBefore, File.ReadAllBytes(path + ".meta"));

                Assert.IsTrue(clip.LoadAudioData());
                result = (Map)AudioEngineeringTools.Run(args);
                Assert.AreEqual(1600, result["framesAnalyzed"]);
                Assert.AreEqual(AudioDataLoadState.Loaded, clip.loadState);
            }
            finally { DeleteClip(path); }
        }

        [TestCase(AudioClipLoadType.CompressedInMemory, false)]
        [TestCase(AudioClipLoadType.Streaming, false)]
        [TestCase(AudioClipLoadType.DecompressOnLoad, true)]
        [Category("WritesProjectAssets")]
        public void AnalyzeClipRefusesUnsupportedTemporaryLoad(AudioClipLoadType loadType, bool loadInBackground)
        {
            string path = "Assets/AudioEngineering-" + Guid.NewGuid().ToString("N") + ".wav";
            try
            {
                var clip = ImportClip(path, loadType, loadInBackground);
                var loadState = clip.loadState;
                if (loadInBackground) Assert.AreEqual(AudioDataLoadState.Unloaded, loadState);
                var result = Call(("action", "analyze_clip"), ("assetPath", path), ("temporaryLoad", true));
                Assert.AreEqual("NOT_SUPPORTED", result["code"]);
                Assert.AreEqual(loadType.ToString(), result["loadType"]);
                Assert.AreEqual(loadState.ToString(), result["loadState"]);
                Assert.IsFalse(result.ContainsKey("suggestion"));
                Assert.AreEqual(loadState, clip.loadState);
            }
            finally { DeleteClip(path); }
        }

        private static AudioClip ImportClip(string path, AudioClipLoadType loadType, bool loadInBackground)
        {
            const int frames = 1600;
            const int sampleRate = 8000;
            const int bytesPerSample = sizeof(short);
            using (var wav = new BinaryWriter(File.Create(path)))
            {
                wav.Write(new[] { 'R', 'I', 'F', 'F' });
                wav.Write(36 + frames * bytesPerSample);
                wav.Write(new[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' });
                wav.Write(16); // PCM format chunk size
                wav.Write((short)1); // PCM
                wav.Write((short)1); // Mono
                wav.Write(sampleRate);
                wav.Write(sampleRate * bytesPerSample);
                wav.Write((short)bytesPerSample);
                wav.Write((short)(bytesPerSample * 8));
                wav.Write(new[] { 'd', 'a', 't', 'a' });
                wav.Write(frames * bytesPerSample);
                for (int i = 0; i < frames; i++) wav.Write((short)(i % 2 == 0 ? 16384 : -16384));
            }

            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (AudioImporter)AssetImporter.GetAtPath(path);
            importer.loadInBackground = loadInBackground;
            var settings = importer.defaultSampleSettings;
            settings.loadType = loadType;
            settings.preloadAudioData = false;
            settings.compressionFormat = loadType == AudioClipLoadType.DecompressOnLoad
                ? AudioCompressionFormat.PCM : AudioCompressionFormat.Vorbis;
            settings.sampleRateSetting = AudioSampleRateSetting.PreserveSampleRate;
            importer.defaultSampleSettings = settings;
            importer.SaveAndReimport();
            var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(path);
            Assert.IsNotNull(clip);
            Assert.AreEqual(loadType, clip.loadType);
            return clip;
        }

        private static void DeleteClip(string path)
        {
            if (!AssetDatabase.DeleteAsset(path)) File.Delete(path);
        }

        [Test, Category("WritesProjectAssets")]
        public void CreateRoutePreviewAndGuardedSnapshotGain()
        {
            var path = "AudioEngineering-" + Guid.NewGuid().ToString("N") + ".mixer";
            Assert.IsTrue(AuthoringAssets.TryResolveNewAssetPath(path, ".mixer", "assetPath", out var full, out _));
            var go = new GameObject("audio-route");
            try
            {
                var create = Call(("action", "create_mixer"), ("assetPath", path), ("dryRun", true));
                Assert.AreEqual(true, create["dryRun"]);
                Assert.IsFalse(AuthoringAssets.Exists(full));
                Assert.AreEqual(full, Call(("action", "create_mixer"), ("assetPath", path))["created"]);
                var mixer = Call(("action", "inspect_mixer"), ("assetPath", full));
                string group = (string)((List<object>)mixer["groups"]).Single();
                string snap = (string)((List<object>)mixer["snapshots"]).Single();
                var add = new Map { ["action"] = "add_group", ["assetPath"] = full, ["groupName"] = group,
                    ["newGroupName"] = "Music", ["dryRun"] = true };
                Assert.AreEqual(true, ((Map)AudioEngineeringTools.Run(add))["dryRun"]);
                add.Remove("dryRun");
                Assert.AreEqual("Music", ((Map)AudioEngineeringTools.Run(add))["group"]);
                Assert.AreEqual("INVALID_ARGS", ((Map)AudioEngineeringTools.Run(add))["code"]);
                group = "Music";
                var fader = new Map { ["action"] = "set_group_volume", ["assetPath"] = full, ["groupName"] = group,
                    ["snapshotName"] = snap, ["volumeDb"] = -6.0, ["dryRun"] = true };
                var preview = (Map)AudioEngineeringTools.Run(fader);
                fader["dryRun"] = false;
                fader["expectedDb"] = -55;
                Assert.AreEqual("VALUE_MISMATCH", ((Map)AudioEngineeringTools.Run(fader))["code"]);
                fader["expectedDb"] = preview["beforeDb"];
                Assert.AreEqual(-6f, ((Map)AudioEngineeringTools.Run(fader))["afterDb"]);
                var source = go.AddComponent<AudioSource>();
                var route = new Map { ["action"] = "route_source", ["assetPath"] = full, ["groupName"] = group,
                    ["target"] = new Map { ["instanceId"] = ToolRegistry.GetObjectId(source) }, ["dryRun"] = true };
                Assert.AreEqual(true, ((Map)AudioEngineeringTools.Run(route))["dryRun"]);
                Assert.IsNull(source.outputAudioMixerGroup);
                route["dryRun"] = false;
                Assert.AreEqual(true, ((Map)AudioEngineeringTools.Run(route))["changed"]);
                Assert.AreEqual(group, source.outputAudioMixerGroup.name);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                if (AssetDatabase.LoadMainAssetAtPath(full)) AssetDatabase.DeleteAsset(full);
            }
        }
    }
}
#endif
