using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityMCP;
using Map = System.Collections.Generic.Dictionary<string, object>;

public static class FerryKit
{
    private const string Generated = "Assets/Ferry/Generated";
    private const string SourceScene = Generated + "/LastFerry.unity";
    private const string KitFolder = Generated + "/EnvironmentKits";
    private const string HarborManifest = KitFolder + "/Harbor.json";
    private const string LighthouseManifest = KitFolder + "/Lighthouse.json";

    [MenuItem("Asterion/Last Ferry/Prepare day and storm kits")]
    public static void PrepareVariants()
    {
        if (!AssetDatabase.LoadAssetAtPath<SceneAsset>(SourceScene))
            throw new InvalidOperationException("Run FerryBuild.Prepare before preparing the environment variants.");
        if (EditorApplication.isPlayingOrWillChangePlaymode)
            throw new InvalidOperationException("Leave Play mode before preparing the environment variants.");
        for (int i = 0; i < SceneManager.sceneCount; i++)
            if (SceneManager.GetSceneAt(i).isDirty) throw new InvalidOperationException("Save open scenes first.");

        FerryBuild.VerifyScene(SourceScene);
        var setup = EditorSceneManager.GetSceneManagerSetup();
        bool openedDraft = false;
        try
        {
            PrepareVariant("day", Generated + "/LastFerryDay.unity", ref openedDraft);
            PrepareVariant("storm", Generated + "/LastFerryStorm.unity", ref openedDraft);
        }
        finally
        {
            if (openedDraft)
            {
                if (setup.Length > 0 && setup.All(scene => !string.IsNullOrEmpty(scene.path)))
                    EditorSceneManager.RestoreSceneManagerSetup(setup);
                else EditorSceneManager.OpenScene(SourceScene, OpenSceneMode.Single);
            }
        }
    }

    private static void PrepareVariant(string variant, string output, ref bool openedDraft)
    {
        if (Exists(output))
        {
            Debug.Log("Retained existing Last Ferry environment variant at " + output);
            return;
        }
        string draft = Generated + "/Variant-" + Guid.NewGuid().ToString("N") + ".unity";
        if (!AssetDatabase.CopyAsset(SourceScene, draft))
            throw new InvalidOperationException("Could not copy the existing Last Ferry scene.");
        try
        {
            var scene = EditorSceneManager.OpenScene(draft, OpenSceneMode.Single);
            openedDraft = true;
            if (!AssetDatabase.IsValidFolder(KitFolder)) AssetDatabase.CreateFolder(Generated, "EnvironmentKits");
            EnsureKitFiles();

            var scenery = scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Transform>(true)).ToArray();
            var landing = scenery.Single(item => item.name == "Ferry landing");
            var station = scenery.Single(item => item.name == "Astronomical relay station");
            var harbor = Area(landing, "Harbor environment kit", FerryView.Pier);
            Anchor(harbor, "Cargo siding", new Vector3(2.85f, .05f, 1.32f), -20);
            Anchor(harbor, "Waterfront lamp", new Vector3(2.03f, .05f, -2.16f), 12);
            Anchor(harbor, "Harbor atmosphere", new Vector3(-.25f, 0, -.2f), 0);
            var lighthouse = Area(station, "Lighthouse environment kit", FerryView.Head);
            Anchor(lighthouse, "Workshop turnout", new Vector3(-4.2f, -.49f, 1.82f), -32);
            Anchor(lighthouse, "Headland lamp", new Vector3(-1.48f, -.53f, -1.72f), -16);
            Anchor(lighthouse, "Headland atmosphere", new Vector3(-.25f, 0, .4f), 0);

            Apply(harbor.gameObject, HarborManifest, variant);
            Apply(lighthouse.gameObject, LighthouseManifest, variant);
            if (variant == "storm") SetStormAtmosphere();
            if (!EditorSceneManager.SaveScene(scene, draft))
                throw new InvalidOperationException("Could not save the work-in-progress environment scene.");
            EditorSceneManager.OpenScene(SourceScene, OpenSceneMode.Single);
            if (Exists(output)) throw new InvalidOperationException("A scene already occupies " + output);
            var failure = AssetDatabase.MoveAsset(draft, output);
            if (!string.IsNullOrEmpty(failure)) throw new InvalidOperationException(failure);
            Debug.Log("Editable Last Ferry " + variant + " environment ready at " + output);
        }
        finally
        {
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(draft))
            {
                var scene = SceneManager.GetSceneByPath(draft);
                if (scene.IsValid() && scene.isLoaded) EditorSceneManager.OpenScene(SourceScene, OpenSceneMode.Single);
                AssetDatabase.DeleteAsset(draft);
            }
        }
    }

    private static void EnsureKitFiles()
    {
        var enamel = FerryKitArt.Material(KitFolder + "/Coastal enamel.mat", "Islands/Enamel");
        var particle = FerryKitArt.Material(KitFolder + "/Rain glints.mat", "Sprites/Default");
        var drizzle = FerryKitArt.Audio(KitFolder + "/Sea air.wav", false);
        var rain = FerryKitArt.Audio(KitFolder + "/Squall.wav", true);
        var harborDay = FerryKitArt.Prefab(KitFolder, "Harbor day", "cargo", false, enamel);
        var harborStorm = FerryKitArt.Prefab(KitFolder, "Harbor storm", "cargo", true, enamel);
        var relayDay = FerryKitArt.Prefab(KitFolder, "Lighthouse day", "workshop", false, enamel);
        var relayStorm = FerryKitArt.Prefab(KitFolder, "Lighthouse storm", "workshop", true, enamel);
        var lamp = FerryKitArt.Prefab(KitFolder, "Compass lantern", "lantern", false, enamel);
        var harborAir = FerryKitArt.Atmosphere(KitFolder, "Harbor air", drizzle, particle, false, 9.5f);
        var harborRain = FerryKitArt.Atmosphere(KitFolder, "Harbor squall", rain, particle, true, 9.5f);
        var headAir = FerryKitArt.Atmosphere(KitFolder, "Headland air", drizzle, particle, false, 8f);
        var headRain = FerryKitArt.Atmosphere(KitFolder, "Headland squall", rain, particle, true, 8f);
        Manifest(HarborManifest, "harbor", harborDay, harborStorm, lamp, harborAir, harborRain, "Cargo siding", "Waterfront lamp", "Harbor atmosphere");
        Manifest(LighthouseManifest, "lighthouse", relayDay, relayStorm, lamp, headAir, headRain, "Workshop turnout", "Headland lamp", "Headland atmosphere");
    }

    private static void Manifest(string path, string id, string day, string storm, string lamp, string air, string rain,
        string structureAnchor, string lampAnchor, string weatherAnchor)
    {
        if (Exists(path)) return;
        var sources = new List<object> { Source("structure_day", day), Source("structure_storm", storm), Source("compass_lantern", lamp),
            Source("sea_air", air), Source("squall", rain) };
        var placements = new List<object> {
            Placement("structure", structureAnchor, "structure_day", new Map { ["sourceId"] = "structure_storm" }),
            Placement("lamp", lampAnchor, "compass_lantern", new Map { ["localEulerAngles"] = new[] { 0, 9, 0 } }),
            Placement("weather", weatherAnchor, "sea_air", new Map { ["sourceId"] = "squall" }),
        };
        var bytes = new System.Text.UTF8Encoding(false).GetBytes(MiniJSON.Serialize(new Map { ["kitId"] = id, ["sources"] = sources, ["placements"] = placements }));
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) stream.Write(bytes, 0, bytes.Length);
        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
    }

    private static Map Source(string id, string path) => new Map { ["id"] = id, ["assetGuid"] = AssetDatabase.AssetPathToGUID(path) };
    private static Map Placement(string id, string anchor, string source, Map storm) => new Map {
        ["id"] = id, ["anchorPath"] = anchor, ["sourceId"] = source, ["variants"] = new Map { ["storm"] = storm },
    };

    private static void Apply(GameObject area, string manifest, string variant)
    {
        var args = new Map {
            ["action"] = "preview", ["target"] = new Map { ["instanceId"] = ToolRegistry.GetObjectId(area) },
            ["manifestPath"] = manifest, ["variant"] = variant,
        };
        var preview = Invoke(args);
        args["action"] = "apply";
        args["expectedPlanHash"] = preview["planHash"];
        var response = Invoke(args);
        if (!response.TryGetValue("applied", out var applied) || !Equals(applied, true) || !Equals(response["changeCount"], 3))
            throw new InvalidOperationException("The fresh copy did not receive all three placements for " + area.name);
    }

    private static Map Invoke(Map args)
    {
        var result = (Map)ToolRegistry.Execute("environment_kit", args);
        if (result.TryGetValue("error", out var error)) throw new InvalidOperationException(error.ToString());
        return result;
    }

    private static Transform Area(Transform parent, string name, Vector3 position)
    {
        var root = new GameObject(name).transform;
        root.SetPositionAndRotation(position, Quaternion.identity);
        root.SetParent(parent, true);
        return root;
    }

    private static void Anchor(Transform area, string name, Vector3 position, float angle)
    {
        var child = new GameObject(name).transform;
        child.SetParent(area, false);
        child.localPosition = position;
        child.localRotation = Quaternion.Euler(0, angle, 0);
    }

    private static void SetStormAtmosphere()
    {
        // The copied scene has its own RenderSettings and directional light.
        // Keep the original camera, geometry and mission data intact.
        RenderSettings.skybox = FerryKitArt.SquallSky(KitFolder + "/Overcast sky.mat");
        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.ExponentialSquared;
        RenderSettings.fogColor = new Color(.40f, .49f, .56f);
        RenderSettings.fogDensity = .022f;
        RenderSettings.ambientIntensity = .72f;
        if (RenderSettings.sun)
        {
            RenderSettings.sun.color = new Color(.67f, .77f, 1f);
            RenderSettings.sun.intensity *= .57f;
        }
    }

    internal static bool Exists(string path) => File.Exists(path) || File.Exists(path + ".meta") || AssetDatabase.LoadMainAssetAtPath(path);
}
