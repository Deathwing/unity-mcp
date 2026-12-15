using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

public partial class IslandFilm
{
    // Build the edited scene as it stands. Prepare an initial scene for fresh copies.
    [MenuItem("Asterion/Build Windows development player")]
    public static void BuildWindows() => BuildWindowsPlayer(true);

    [MenuItem("Asterion/Build Windows showcase")]
    public static void BuildShowcase() => BuildWindowsPlayer(false);

    static void BuildWindowsPlayer(bool development)
    {
        const string scene = "Assets/Asterion.unity";
        if (!Application.isBatchMode && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
        if (!File.Exists(scene)) PrepareScene();
        if (!File.Exists(scene)) return;
        string output = Environment.GetEnvironmentVariable("ASTERION_PLAYER_PATH");
        if (string.IsNullOrEmpty(output)) output = development ? "Builds/Windows/Asterion.exe" : "Builds/Showcase/Asterion.exe";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output)));
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
            scenes = new[]{scene}, locationPathName = output,
            target = BuildTarget.StandaloneWindows64, options = development ? BuildOptions.Development : BuildOptions.None
        });
        if (report.summary.result != BuildResult.Succeeded)
            throw new InvalidOperationException("Windows player build ended with "+report.summary.result);
    }
}

