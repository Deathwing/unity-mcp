#if UNITY_EDITOR
using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;

public static class FerryBenchBuild
{
    private const string Output = "Builds/LastFerry/BenchRT";
    private static readonly string[] Scenes = {
        "Assets/Ferry/Generated/LastFerryDay.unity",
        "Assets/Ferry/Generated/LastFerryStorm.unity",
    };

    public static void BuildWindows()
    {
        if (UnityEngine.Application.platform != UnityEngine.RuntimePlatform.WindowsEditor ||
            !BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.Standalone, BuildTarget.StandaloneWindows64))
            throw new InvalidOperationException("Use the Windows Unity Editor with Windows x64 build support.");
        if (EditorApplication.isPlayingOrWillChangePlaymode)
            throw new InvalidOperationException("Run the benchmark build from Edit mode.");
        if (Directory.Exists(Output) || File.Exists(Output))
            throw new InvalidOperationException("The disposable benchmark output already exists: " + Output);
        foreach (string scene in Scenes)
            if (!AssetDatabase.LoadAssetAtPath<SceneAsset>(scene))
                throw new InvalidOperationException("Prepare the day/storm scenes first. Missing " + scene);

        var result = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
            scenes = Scenes,
            locationPathName = Output + "/LastFerryBench.exe",
            target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.Development,
            extraScriptingDefines = new[] { "FERRY_BENCH_CAPTURE" },
        });
        if (result.summary.result != BuildResult.Succeeded)
            throw new InvalidOperationException("The benchmark build ended with " + result.summary.result);
        UnityEngine.Debug.Log("Built the isolated Windows benchmark at " + result.summary.outputPath);
    }
}
#endif
