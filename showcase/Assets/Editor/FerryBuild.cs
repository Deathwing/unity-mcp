using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityMCP;
using UnityMCP.Missions;
using Map = System.Collections.Generic.Dictionary<string, object>;

// Keep the original expedition intact. Prepare a second, editable scene once,
// then build the designer's saved copy. Repeating Prepare never replaces a scene.
public static class FerryBuild
{
    const string Folder = "Assets/Ferry/Generated";
    const string ScenePath = Folder + "/LastFerry.unity";
    const string Source = "Assets/Ferry/LastFerry.json";
    const string Asset = Folder + "/Harbor.asset";

    static Map Generate()
    {
        var request = new Map { ["action"] = "preview", ["source"] = Source, ["output"] = Asset };
        var preview = (Map)MissionTools.Run(request);
        if (preview.ContainsKey("error")) throw new InvalidOperationException(preview["error"].ToString());
        request["expectedPlanHash"] = preview["planHash"];
        request["action"] = "generate";
        var result = (Map)MissionTools.Run(request);
        if (result.ContainsKey("error")) throw new InvalidOperationException(result["error"].ToString());
        return result;
    }

    [MenuItem("Asterion/Last Ferry/Prepare mission")]
    public static void Prepare()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
            throw new InvalidOperationException("Leave Play mode before preparing a scene.");
        for (int i = 0; i < SceneManager.sceneCount; i++)
            if (SceneManager.GetSceneAt(i).isDirty)
                throw new InvalidOperationException("Save open scenes before preparing the mission.");
        if (File.Exists(ScenePath))
        {
            VerifyScene(ScenePath);
            Debug.Log("Retained existing Last Ferry scene. Open " + ScenePath + " to review local changes.");
            return;
        }
        var plan = Generate();
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>((string)plan["prefab"]);
        CreateScene(ScenePath, prefab);
        EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
        Debug.Log("Last Ferry ready at " + ScenePath + " with rules " + plan["fingerprint"]);
    }

    // Only the finished, serialized and verified scene receives the public name.
    // Unique output paths let a retry coexist with drafts left by a process crash.
    static void CreateScene(string output, GameObject prefab)
    {
        if (FerryKit.Exists(output)) throw new IOException("An asset already occupies " + output);
        string directory = Path.GetDirectoryName(output).Replace('\\', '/');
        string draft = directory + "/FerryDraft-" + Guid.NewGuid().ToString("N") + ".unity";
        string geometry = AssetDatabase.GenerateUniqueAssetPath(directory + "/Ferry geometry.asset");
        var previous = SceneManager.GetActiveScene();
        if (!AssetDatabase.CopyAsset("Assets/Asterion.unity", draft))
            throw new InvalidOperationException("Could not copy the survey scene.");
        try
        {
            var scene = EditorSceneManager.OpenScene(draft, OpenSceneMode.Additive);
            if (!SceneManager.SetActiveScene(scene)) throw new InvalidOperationException("Could not activate draft.");
            Furnish(scene, prefab, geometry);
            if (!EditorSceneManager.SaveScene(scene, draft)) throw new IOException("Could not save ferry scene.");
            SceneManager.SetActiveScene(previous);
            if (!EditorSceneManager.CloseScene(scene, true)) throw new IOException("Could not close the draft.");
            VerifyScene(draft);
            if (FerryKit.Exists(output)) throw new IOException("A scene already occupies " + output);
            string failure = AssetDatabase.MoveAsset(draft, output);
            if (!string.IsNullOrEmpty(failure)) throw new IOException(failure);
        }
        finally
        {
            var open = SceneManager.GetSceneByPath(draft);
            if (open.IsValid() && open.isLoaded)
            {
                if (previous.IsValid() && previous.isLoaded) SceneManager.SetActiveScene(previous);
                EditorSceneManager.CloseScene(open, true);
            }
            if (AssetDatabase.LoadMainAssetAtPath(draft)) AssetDatabase.DeleteAsset(draft);
        }
    }

    internal static void VerifyScene(string path)
    {
        var scene = EditorSceneManager.OpenPreviewScene(path);
        if (!scene.IsValid()) throw new IOException("Cannot read the ferry scene at " + path);
        try
        {
            var hosts = scene.GetRootGameObjects().SelectMany(go => go.GetComponentsInChildren<FerryGame>(true)).ToArray();
            if (hosts.Length != 1 || !hosts[0].enabled || !hosts[0].gameObject.activeSelf || !hosts[0].runner ||
                hosts[0].runner.gameObject != hosts[0].gameObject || !hosts[0].runner.definition ||
                hosts[0].runner.definition.Open().Id != "last_ferry" || !hosts[0].GetComponent<FerryUI>() ||
                !hosts[0].TryGetComponent<FerryView>(out var view) || view.game != hosts[0] ||
                !view.cameraRig || !view.ferry || !view.craneSocket || !view.lanternSocket || !view.cell || !view.surveyor)
                throw new InvalidDataException("Incomplete Last Ferry scene at " + path + ". Preserve your edits and prepare a fresh scene copy.");
        }
        finally { EditorSceneManager.ClosePreviewScene(scene); }
    }

    static void Furnish(Scene scene, GameObject prefab, string geometry)
    {
        if (!prefab || !prefab.GetComponent<MissionRunner>())
            throw new InvalidOperationException("The generated runner prefab is missing.");
        var island = scene.GetRootGameObjects().SelectMany(go => go.GetComponentsInChildren<IslandExpedition>()).Single();
        var root = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
        var game = root.AddComponent<FerryGame>();
        game.runner = root.GetComponent<MissionRunner>();
        var view = root.AddComponent<FerryView>();
        view.game = game;
        view.cameraRig = island.lens;
        view.surveyor = island.traveler;
        if (!scene.GetRootGameObjects().Any(go => go.GetComponentInChildren<AudioListener>()))
            view.surveyor.gameObject.AddComponent<AudioListener>();
        view.gangway = island.bridge;
        view.cell = island.crystals[0];
        view.lighthouse = scene.GetRootGameObjects().SelectMany(go => go.GetComponentsInChildren<Transform>())
            .Single(t => t.name == "Astronomical relay station");
        foreach (var c in island.crystals.Skip(1)) c.gameObject.SetActive(false);
        island.portal.gameObject.SetActive(false);
        UnityEngine.Object.DestroyImmediate(island);
        // Keep the landing, walkway and drop-off visible in this scene copy.
        foreach (var tree in scene.GetRootGameObjects().SelectMany(go => go.GetComponentsInChildren<Transform>()))
        {
            if (tree.name != "Alpine fir") continue;
            var delta = Vector3.ProjectOnPlane(tree.position - FerryView.Head, Vector3.up);
            var siding = tree.position - (FerryView.Pier + new Vector3(2.85f, 0, 1.32f));
            if (delta.sqrMagnitude < 6.25f || (delta.z < 0 && delta.sqrMagnitude < 14) ||
                (delta - new Vector3(-4.2f, 0, 1.82f)).sqrMagnitude < 3.5f ||
                siding.x * siding.x + siding.z * siding.z < 3.5f)
                tree.gameObject.SetActive(false);
        }
        IslandFilm.FurnishHarbor(view, geometry);
        root.AddComponent<FerryUI>();
        view.surveyor.position = FerryView.Pier;
        view.cameraRig.transform.position = FerryView.Pier + new Vector3(5, 6.65f, -10.6f);
        view.cameraRig.transform.LookAt(FerryView.Pier + Vector3.up * 1.45f);
        view.cell.position = view.cellRack.position;
        view.beaconGlow.SetActive(false);
        view.gangway.SetActive(false);
    }

    [MenuItem("Asterion/Last Ferry/Export QA fixtures")]
    public static void Fixtures()
    {
        var model = JsonUtility.FromJson<MissionRules>(File.ReadAllText(Source));
        var game = new MissionSession(model);
        string directory = "Library/LastFerry/Fixtures";
        Directory.CreateDirectory(directory);
        void Do(string id)
        {
            if (!game.TryApply(id, "", game.Sequence, out var reason)) throw new InvalidOperationException(id + ": " + reason);
        }
        Do("pick_up");
        Do("install_crane");
        File.WriteAllText(directory + "/crane.json", game.Save());
        var broken = game.Snapshot();
        broken.values = broken.values.Where(v => v.key != "battery").ToArray();
        File.WriteAllText(directory + "/crane-missing-owner.json", JsonUtility.ToJson(broken));
        var plan = game.FindRoute();
        if (plan.outcome != "found") throw new InvalidOperationException("Ferry is unreachable.");
        File.WriteAllText(directory + "/resume-route.json", JsonUtility.ToJson(plan, true));
        foreach (string action in plan.actions) Do(action);
        if (!game.Won) throw new InvalidOperationException("Route did not bring the ferry home.");
        Debug.Log("Verified ferry fixtures in " + directory);
    }

    [MenuItem("Asterion/Last Ferry/Build Windows")]
    public static void BuildWindows() => Build(false, false);

    [MenuItem("Asterion/Last Ferry/Build development player")]
    public static void BuildDevelopment() => Build(true, false);

    public static void BuildRegression() => Build(true, true);

    // Platform selection is explicit. Never switch an open designer project
    // to another target or modify its scripting backend as a side effect.
    public static void BuildLinuxServer() =>
        BuildTargetPlayer(BuildTarget.StandaloneLinux64, "Linux/LastFerry", true, false, (int)StandaloneBuildSubtarget.Server);

    public static void BuildMac() =>
        BuildTargetPlayer(BuildTarget.StandaloneOSX, "Mac/LastFerry.app", true, false);

    public static void BuildMacRegression() =>
        BuildTargetPlayer(BuildTarget.StandaloneOSX, "MacReproduction/LastFerry.app", true, true);

    public static void BuildAndroid()
    {
        if (PlayerSettings.GetApplicationIdentifier(UnityEditor.Build.NamedBuildTarget.Android) != "com.unitymcp.lastferry.qa")
            throw new InvalidOperationException("Set the Android ID to com.unitymcp.lastferry.qa in a disposable copy.");
        BuildTargetPlayer(BuildTarget.Android, "Android/LastFerry.apk", true, false);
    }

    static void Build(bool development, bool broken)
    {
        string output = broken ? "Reproduction" : development ? "Development" : "Windows";
        BuildTargetPlayer(BuildTarget.StandaloneWindows64, output + "/LastFerry.exe", development, broken);
    }

    static void BuildTargetPlayer(BuildTarget target, string output, bool development, bool broken, int subtarget = 0)
    {
        if (EditorUserBuildSettings.activeBuildTarget != target)
            throw new InvalidOperationException("Select the target before building the ferry: " + target);
        if (!File.Exists(ScenePath)) Prepare();
        VerifyScene(ScenePath);
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
            scenes = new[] { ScenePath },
            locationPathName = "Builds/LastFerry/" + output,
            target = target,
            subtarget = subtarget,
            options = development ? BuildOptions.Development : BuildOptions.None,
            extraScriptingDefines = broken ? new[] { "ASTERION_BROKEN_SAVE" } : Array.Empty<string>()
        });
        if (report.summary.result != BuildResult.Succeeded)
            throw new InvalidOperationException("Last Ferry build ended with " + report.summary.result);
    }
}
