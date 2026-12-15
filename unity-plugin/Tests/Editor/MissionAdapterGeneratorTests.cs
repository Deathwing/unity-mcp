using System;
using System.IO;
using NUnit.Framework;

namespace UnityMCP.Tests
{
    public sealed class MissionAdapterGeneratorTests
    {
        [TestCase("player")]
        [TestCase("../escape")]
        [TestCase("two words")]
        [TestCase("Upper")]
        public void InvalidPrefixNeverRendersCode(string prefix)
        {
            Assert.Throws<ArgumentException>(() => MissionAdapterGenerator.Render(prefix));
        }

        [Test]
        public void GeneratesOnlyChosenCommandsAndPreservesExistingProjectEdits()
        {
            string source = MissionAdapterGenerator.Render("observatory");
            StringAssert.DoesNotContain("__PREFIX__", source);
            StringAssert.Contains("[MCPPlayerCommand(\"observatory_inspect\", ReadOnly = true)]", source);
            StringAssert.Contains("[MCPPlayerCommand(\"observatory_step\")]", source);
            StringAssert.Contains("[MCPPlayerCommand(\"observatory_restart\")]", source);
            StringAssert.Contains("public void TestConformance()", source);
            string dir = Path.Combine(Path.GetTempPath(), "mission-adapter-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                MissionAdapterGenerator.WriteNew(dir, "observatory", source);
                string path = Path.Combine(dir, "UnityMCPMissionAdapters", "MissionAdapter_observatory.cs");
                Assert.AreEqual(source, File.ReadAllText(path));
                File.WriteAllText(path, "// project edit");
                Assert.Throws<IOException>(() => MissionAdapterGenerator.WriteNew(dir, "observatory", source));
                Assert.AreEqual("// project edit", File.ReadAllText(path));
                Assert.AreEqual(1, Directory.GetFiles(Path.GetDirectoryName(path)).Length);
            }
            finally { Directory.Delete(dir, true); }
        }
    }
}
