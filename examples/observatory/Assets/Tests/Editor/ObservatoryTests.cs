using System;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityMCP;

namespace NorthRidge.Observatory
{
    public sealed class ObservatoryTests
    {
        [Test] public void AdapterGoalAndLogbookRegression() => ObservatoryGate.Verify();
        [Test] public void DuplicatePrefixIsRefused() =>
            Assert.Throws<InvalidOperationException>(() => MissionAdapterGenerator.Generate("observatory"));
        [Test] public void SampleUsesTheGeneratedAdapterUnmodified()
        {
            var template = AssetDatabase.LoadAssetAtPath<TextAsset>("Packages/com.mcp.unity-mcp/Editor/MissionAdapter.cs.txt");
            Assert.IsNotNull(template);
            string generated = File.ReadAllText(Path.Combine(Application.dataPath, "UnityMCPMissionAdapters/MissionAdapter_observatory.cs"));
            Assert.AreEqual(template.text.Replace("__PREFIX__", "observatory").Replace("\r\n", "\n"), generated.Replace("\r\n", "\n"));
        }
    }
}
