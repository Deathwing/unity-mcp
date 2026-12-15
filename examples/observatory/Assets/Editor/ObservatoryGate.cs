using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityMCP;

namespace NorthRidge.Observatory
{
    public static class ObservatoryGate
    {
        const string ScenePath = "Assets/Observatory.unity";

        [MenuItem("Observatory/Open Observatory Scene")]
        public static void OpenScene()
        {
            if (File.Exists(Path.Combine(Application.dataPath, "Observatory.unity"))) {
                if (Application.isBatchMode || EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) EditorSceneManager.OpenScene(ScenePath);
                return;
            }
            if (!Application.isBatchMode && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
            new GameObject("North Ridge Observatory").AddComponent<ObservatoryGame>();
            var camera = new GameObject("Night sky").AddComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(.035f, .055f, .12f);
            if (!EditorSceneManager.SaveScene(scene, ScenePath)) throw new IOException("Could not save the observatory scene.");
        }

        public static void BuildDevelopment() => Build(true);
        public static void BuildShipping() => Build(false);
        static void Build(bool development)
        {
            OpenScene();
            var target = EditorUserBuildSettings.activeBuildTarget;
            string product;
            if (target == BuildTarget.StandaloneWindows64) product = "Observatory.exe";
            else if (target == BuildTarget.StandaloneLinux64) product = "Observatory.x86_64";
            else if (target == BuildTarget.StandaloneOSX) product = "Observatory.app";
            else throw new InvalidOperationException("Select a desktop build target.");
            var folder = Path.GetFullPath(Path.Combine(Application.dataPath, development ? "../Builds/Development" : "../Builds/Shipping"));
            Directory.CreateDirectory(folder);
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions { scenes = new[] { ScenePath },
                locationPathName = Path.Combine(folder, product), target = target, options = development ? BuildOptions.Development : BuildOptions.None });
            if (report.summary.result != BuildResult.Succeeded) throw new InvalidOperationException("Build failed: " + report.summary.result);
        }

        public static void Verify()
        {
            var go = new GameObject("Isolated observatory gate");
            try {
                var game = go.AddComponent<ObservatoryGame>();
                game.Configure();
                ObservatoryDevelopment.Attach(game).TestConformance();
                var session = game.Runner.Session;
                foreach (var pair in new[] { ("sign_out", "keeper"), ("mount", "optician"), ("open_dome", "operator"), ("expose", "operator") })
                    if (!game.Runner.TryApply(pair.Item1, pair.Item2, session.Sequence, out var reason)) throw new Exception(reason);
                if (!session.Won || session.Tick != 4) throw new Exception("Expected a recorded exposure on tick four.");
                var restored = game.Runner.definition.Open();
                string logbook = ObservatoryGame.WriteLogbook(session);
                ObservatoryGame.ReadLogbook(restored, logbook);
                if (restored.Save() != session.Save()) throw new Exception("Logbook round trip failed.");
                string incomplete = ObservatoryDevelopment.OmitCustodian(logbook);
                bool rejected = false;
                try { ObservatoryGame.ReadLogbook(restored, incomplete); } catch (ArgumentException) { rejected = true; }
                if (!rejected || restored.Save() != session.Save()) throw new Exception("Invalid logbook changed the confirmed observation.");
                var dir = Path.Combine(Application.dataPath, "../Library/UnityMCP/ObservatoryEvidence");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "expected.json"), MiniJSON.Serialize(ObservatoryDevelopment.TraceSave(game.Runner.definition.Open(), false)));
                File.WriteAllText(Path.Combine(dir, "missing-lens.json"), MiniJSON.Serialize(ObservatoryDevelopment.TraceSave(game.Runner.definition.Open(), true)));
                File.WriteAllText(Path.Combine(dir, "missing-logbook.json"), incomplete);
            } finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }
}
