using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;

public static class FerryStandaloneQABuild
{
    public static void Build()
    {
        const string scene = "Assets/Ferry/Generated/LastFerry.unity";
        const string output = "Builds/LastFerry/StandaloneQA/LastFerry.exe";
        if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64 || !File.Exists(scene) || File.Exists(output))
            throw new InvalidOperationException("Use a prepared Windows staging project and fresh QA output.");
        if (!File.ReadAllText("Assets/Ferry/FerryGame.cs").Contains("saveFolder = FerryStandaloneQA.IsolatedBerthDirectory;"))
            throw new InvalidOperationException("Apply the QA-only save namespace to this staging copy before building.");
        FerryBuild.VerifyScene(scene);
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
            scenes = new[] { scene }, locationPathName = output, target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.None, extraScriptingDefines = new[] { "FERRY_STANDALONE_QA" }
        });
        if (report.summary.result != BuildResult.Succeeded) throw new InvalidOperationException("Standalone QA build failed.");
    }
}
