using System;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityMCP.Missions;

namespace Asterion.Tests
{
    public sealed class FerryGenerationTests
    {
        [Test]
        public void FailedDraftCanBeRetriedAndAnUnfinishedCopyCannotBeBuilt()
        {
            var builder = Type.GetType("FerryBuild, Assembly-CSharp-Editor", true);
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var create = builder.GetMethod("CreateScene", flags);
            var check = builder.GetMethod("VerifyScene", flags);
            string id = "FerryDraftTests-" + Guid.NewGuid().ToString("N");
            string guid = AssetDatabase.CreateFolder("Assets", id);
            Assert.IsNotEmpty(guid);
            string directory = "Assets/" + id;
            string output = directory + "/LastFerry.unity";
            string source = "Assets/Asterion.unity";
            var original = File.ReadAllBytes(source);
            try
            {
                var failed = Assert.Throws<TargetInvocationException>(() => create.Invoke(null, new object[] { output, null }));
                Assert.IsInstanceOf<InvalidOperationException>(failed.InnerException);
                Assert.IsFalse(File.Exists(output));
                Assert.IsEmpty(Directory.GetFiles(directory, "*.unity"));
                string partial = directory + "/Interrupted.unity";
                Assert.IsTrue(AssetDatabase.CopyAsset(source, partial));
                var invalid = Assert.Throws<TargetInvocationException>(() => check.Invoke(null, new object[] { partial }));
                Assert.IsInstanceOf<InvalidDataException>(invalid.InnerException);

                var definition = ScriptableObject.CreateInstance<MissionDefinition>();
                definition.rules = JsonUtility.FromJson<MissionRules>(File.ReadAllText("Assets/Ferry/LastFerry.json"));
                AssetDatabase.CreateAsset(definition, directory + "/Rules.asset");
                var host = new GameObject("Test runner");
                GameObject prefab;
                try
                {
                    host.AddComponent<MissionRunner>().definition = definition;
                    prefab = PrefabUtility.SaveAsPrefabAsset(host, directory + "/Runner.prefab");
                }
                finally { UnityEngine.Object.DestroyImmediate(host); }
                create.Invoke(null, new object[] { output, prefab });
                check.Invoke(null, new object[] { output });
                var saved = File.ReadAllBytes(output);
                Assert.Throws<TargetInvocationException>(() => create.Invoke(null, new object[] { output, prefab }));
                CollectionAssert.AreEqual(saved, File.ReadAllBytes(output));
                CollectionAssert.AreEqual(original, File.ReadAllBytes(source));
            }
            finally
            {
                if (AssetDatabase.AssetPathToGUID(directory) == guid)
                    AssetDatabase.DeleteAsset(directory);
            }
        }
    }
}
