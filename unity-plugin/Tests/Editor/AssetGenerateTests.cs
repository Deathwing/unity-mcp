#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class AssetGenerateTests
    {
        string root;
        static Map Call(Map args) => (Map)ToolRegistry.Execute("asset_generate", args);

        [SetUp]
        public void SetUp()
        {
            string name = "Generate_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", name);
            root = "Assets/" + name + "/";
        }

        [TearDown]
        public void TearDown() => AssetDatabase.DeleteAsset(root.TrimEnd('/'));

        static Map Apply(Map args)
        {
            var preview = Call(args);
            Assert.IsFalse(preview.ContainsKey("error"), MiniJSON.Serialize(preview));
            Assert.AreEqual(preview["planHash"], Call(args)["planHash"]);
            Assert.IsFalse(File.Exists((string)args["path"]));
            args["action"] = "apply";
            args["expectedPlanHash"] = preview["planHash"];
            var result = Call(args);
            Assert.IsFalse(result.ContainsKey("error"), MiniJSON.Serialize(result));
            Assert.AreEqual(true, result["applied"]);
            foreach (var id in ((Map)result["checkpoints"]).Values)
                AssetCheckpointTools.Run(new Map { ["action"] = "delete", ["checkpoint"] = id, ["confirm"] = true });
            return (Map)result["plan"];
        }

        [TestCase("waves")]
        [TestCase("checker")]
        [TestCase("noise")]
        public void HeightWrapsBothAxes(string pattern)
        {
            float H(float x, float y) => AssetGenerateTools.Height(pattern, x, y, 4, 17);
            Assert.AreEqual(H(.25f, .75f), H(4.25f, .75f), .00001f);
            Assert.AreEqual(H(.25f, .75f), H(.25f, 4.75f), .00001f);
        }

        [Test]
        public void ImportsPairAndRejectsOverwrite()
        {
            var path = root + "Rock.png";
            var normal = root + "Rock_Normal.png";
            var args = new Map { ["kind"] = "texture", ["path"] = path, ["size"] = 64, ["normalStrength"] = 3 };
            var plan = Apply(args);
            Assert.IsNotEmpty(Convert.FromBase64String((string)plan["thumbnailPngBase64"]));
            Assert.AreEqual(64, AssetDatabase.LoadAssetAtPath<Texture2D>(path).width);
            var importer = (TextureImporter)AssetImporter.GetAtPath(normal);
            Assert.AreEqual(TextureImporterType.NormalMap, importer.textureType);
            Assert.AreEqual(TextureWrapMode.Repeat, importer.wrapMode);
            var original = File.ReadAllBytes(normal);
            Assert.IsTrue(Call(args).ContainsKey("error"));
            AssetDatabase.DeleteAsset(path);
            Assert.IsTrue(Call(args).ContainsKey("error"));
            CollectionAssert.AreEqual(original, File.ReadAllBytes(normal));
            Assert.IsFalse(File.Exists(path));
        }

        [Test]
        public void RecoveryRefusesPartialSourceAndUnexpectedOrChangedMetadata()
        {
            string path = root + "Recover.png";
            var checkpoint = (Map)AssetCheckpointTools.Run(new Map {
                ["action"] = "create", ["paths"] = new System.Collections.Generic.List<object> { path }
            });
            object id = checkpoint["checkpoint"];
            try
            {
                var args = new Map { ["kind"] = "texture", ["path"] = path, ["size"] = 16 };
                var bytes = Convert.FromBase64String((string)((Map)Call(args)["plan"])["thumbnailPngBase64"]);
                Map Recover(string meta) => (Map)AssetGenerateTools.Recover(id, path, bytes, meta);
                File.WriteAllBytes(path, bytes.Take(8).ToArray());
                Assert.IsTrue(Recover(null).ContainsKey("error"));
                Assert.AreEqual(8, File.ReadAllBytes(path).Length);
                File.WriteAllBytes(path, bytes);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                var metadata = File.ReadAllBytes(path + ".meta");
                Assert.IsTrue(Recover(null).ContainsKey("error"));
                Assert.IsTrue(Recover(new string('0', 64)).ContainsKey("error"));
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
                CollectionAssert.AreEqual(metadata, File.ReadAllBytes(path + ".meta"));
            }
            finally { AssetCheckpointTools.Run(new Map { ["action"] = "delete", ["checkpoint"] = id, ["confirm"] = true }); }
        }

        [Test]
        public void SingleSpriteLoads()
        {
            var path = root + "Grid.png";
            Apply(new Map { ["kind"] = "sprite", ["path"] = path, ["pattern"] = "checker", ["lowColor"] = "#00000000" });
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Sprite>(path));
        }

        [TestCase("sine")]
        [TestCase("noise")]
        public void SynthesizesMonoPcmWithSilentEndpoints(string waveform)
        {
            var path = root + "Cue.wav";
            var plan = Apply(new Map { ["kind"] = "sound", ["path"] = path, ["duration"] = .1, ["waveform"] = waveform });
            var bytes = File.ReadAllBytes(path);
            Assert.AreEqual(44 + 4410 * 2, bytes.Length);
            Assert.AreEqual(0, BitConverter.ToInt16(bytes, 44));
            Assert.AreEqual(0, BitConverter.ToInt16(bytes, bytes.Length - 2));
            Assert.Greater(((int[])plan["peakEnvelope"]).Max(), 10000);
            Assert.AreEqual(1, AssetDatabase.LoadAssetAtPath<AudioClip>(path).channels);
        }

        [Test]
        public void DryRunAndChangedRecipeDoNotWrite()
        {
            var path = root + "Tile.png";
            var args = new Map { ["kind"] = "texture", ["path"] = path, ["size"] = 16, ["seed"] = 31 };
            var hash = Call(args)["planHash"];
            args["action"] = "apply";
            Assert.AreEqual("STALE_PLAN", Call(args)["code"]);
            args["expectedPlanHash"] = hash;
            args["dryRun"] = true;
            Assert.AreEqual(false, Call(args)["applied"]);
            args["dryRun"] = false;
            args["seed"] = 32;
            Assert.AreEqual("STALE_PLAN", Call(args)["code"]);
            Assert.IsFalse(File.Exists(path));
            Assert.IsFalse(File.Exists(path + ".meta"));
        }

        [TestCase("texture", "size", 2048)]
        [TestCase("texture", "size", 129)]
        [TestCase("texture", "tiles", 0)]
        [TestCase("texture", "lowColor", "green")]
        [TestCase("texture", "path", "Assets/../Bad.png")]
        [TestCase("texture", "path", "Assets/Bad.cs")]
        [TestCase("sprite", "normalStrength", 1)]
        [TestCase("sound", "attack", .25)]
        [TestCase("sound", "duration", 6)]
        [TestCase("sound", "startHz", 10000)]
        public void RefusesInvalidSettings(string kind, string key, object value)
        {
            var args = new Map { ["kind"] = kind, ["path"] = root + (kind == "sound" ? "Bad.wav" : "Bad.png") };
            args[key] = value;
            Assert.IsTrue(Call(args).ContainsKey("error"));
        }
    }
}
#endif
