using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

internal static class FerryKitArt
{
    internal static Material Material(string path, string shaderName)
    {
        if (FerryKit.Exists(path)) return Existing<Material>(path);
        var shader = Shader.Find(shaderName);
        if (!shader) throw new InvalidOperationException("The environment kit shader is missing: " + shaderName);
        var material = new Material(shader) { name = Path.GetFileNameWithoutExtension(path) };
        AssetDatabase.CreateAsset(material, path);
        return material;
    }

    internal static Material SquallSky(string path)
    {
        if (FerryKit.Exists(path)) return Existing<Material>(path);
        var material = Material(path, "Islands/Alpenglow");
        material.SetFloat("_Squall", 1f);
        EditorUtility.SetDirty(material);
        AssetDatabase.SaveAssetIfDirty(material);
        return material;
    }

    internal static string Prefab(string folder, string name, string model, bool storm, Material material)
    {
        string path = folder + "/" + name + ".prefab";
        if (FerryKit.Exists(path))
        {
            Existing<GameObject>(path);
            return path;
        }
        var root = IslandFilm.FerryKitModel(name, model, storm, material);
        try
        {
            var filter = root.GetComponent<MeshFilter>();
            string meshPath = folder + "/" + name + " mesh.asset";
            if (FerryKit.Exists(meshPath))
            {
                var existing = Existing<Mesh>(meshPath);
                var transient = filter.sharedMesh;
                filter.sharedMesh = existing;
                Object.DestroyImmediate(transient);
            }
            else AssetDatabase.CreateAsset(filter.sharedMesh, meshPath);

            var light = new GameObject("Warm navigation light").AddComponent<Light>();
            light.transform.SetParent(root.transform, false);
            light.transform.localPosition = model == "lantern" ? new Vector3(0, 1.12f, -.10f) : new Vector3(0, 1.4f, -.8f);
            light.type = LightType.Point;
            light.color = new Color(1f, .68f, .36f);
            light.intensity = storm ? 2f : .95f;
            light.range = model == "lantern" ? 4.1f : 5.2f;
            light.shadows = LightShadows.None;
            SavePrefab(root, path);
        }
        finally { Object.DestroyImmediate(root); }
        return path;
    }

    internal static string Atmosphere(string folder, string name, AudioClip clip, Material spray, bool storm, float width)
    {
        string path = folder + "/" + name + ".prefab";
        if (FerryKit.Exists(path))
        {
            Existing<GameObject>(path);
            return path;
        }
        var root = new GameObject(name);
        try
        {
            var source = root.AddComponent<AudioSource>();
            source.clip = clip;
            source.playOnAwake = true;
            source.loop = true;
            source.spatialBlend = 1;
            source.dopplerLevel = 0;
            source.rolloffMode = AudioRolloffMode.Linear;
            source.minDistance = 1.25f;
            source.maxDistance = width * 1.63f;
            source.volume = storm ? .42f : .23f;
            if (storm) AddRain(root.transform, spray, width);
            SavePrefab(root, path);
        }
        finally { Object.DestroyImmediate(root); }
        return path;
    }

    private static void AddRain(Transform parent, Material material, float width)
    {
        var emitter = new GameObject("Wind-driven rain");
        emitter.transform.SetParent(parent, false);
        emitter.transform.localPosition = new Vector3(-1.3f, 6.6f, .3f);
        emitter.transform.localRotation = Quaternion.LookRotation(new Vector3(.31f, -1, .17f).normalized);
        var system = emitter.AddComponent<ParticleSystem>();
        system.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        system.useAutoRandomSeed = false;
        system.randomSeed = 16791;
        var main = system.main;
        main.loop = true;
        main.prewarm = true;
        main.simulationSpace = ParticleSystemSimulationSpace.World;
        main.startLifetime = new ParticleSystem.MinMaxCurve(.48f, .78f);
        main.startSpeed = new ParticleSystem.MinMaxCurve(8.8f, 12.8f);
        main.startSize = new ParticleSystem.MinMaxCurve(.012f, .029f);
        main.startColor = new ParticleSystem.MinMaxGradient(new Color(.55f, .78f, .86f, .31f), new Color(.83f, .93f, 1f, .66f));
        main.maxParticles = 260;
        var emission = system.emission;
        emission.rateOverTime = 212;
        var shape = system.shape;
        shape.shapeType = ParticleSystemShapeType.Box;
        shape.scale = new Vector3(width, width * .73f, .32f);
        var renderer = emitter.GetComponent<ParticleSystemRenderer>();
        renderer.sharedMaterial = material;
        renderer.renderMode = ParticleSystemRenderMode.Stretch;
        renderer.velocityScale = .14f;
        renderer.lengthScale = 4;
        renderer.shadowCastingMode = ShadowCastingMode.Off;
        renderer.receiveShadows = false;
    }

    internal static AudioClip Audio(string path, bool storm)
    {
        if (FerryKit.Exists(path)) return Existing<AudioClip>(path);
        const int rate = 24000;
        const int samples = rate * 6;
        var random = new System.Random(storm ? 731 : 497);
        using (var wav = new BinaryWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write)))
        {
            wav.Write(new[] { 'R', 'I', 'F', 'F' });
            wav.Write(36 + samples * 2);
            wav.Write(new[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' });
            wav.Write(16); wav.Write((short)1); wav.Write((short)1);
            wav.Write(rate); wav.Write(rate * 2); wav.Write((short)2); wav.Write((short)16);
            wav.Write(new[] { 'd', 'a', 't', 'a' });
            wav.Write(samples * 2);
            double air = 0, swell = 0;
            for (int i = 0; i < samples; i++)
            {
                double raw = 2 * random.NextDouble() - 1;
                air += (raw - air) * .029;
                swell += (air - swell) * .0019;
                double t = i / (double)samples;
                double tide = .72 + .28 * Math.Sin(2 * Math.PI * t + .75);
                double edge = Math.Min(1, Math.Min(t, 1 - t) * 55);
                double sound = storm ? .21 * (raw - air) + 1.3 * air + 2.4 * swell : .045 * raw + .69 * air + 1.7 * swell;
                wav.Write((short)(Math.Clamp(sound * edge * tide, -.9, .9) * short.MaxValue));
            }
        }
        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
        return Existing<AudioClip>(path);
    }

    private static T Existing<T>(string path) where T : Object
    {
        var asset = AssetDatabase.LoadAssetAtPath<T>(path);
        if (!asset) throw new InvalidOperationException("Retained a path with conflicting content: " + path);
        return asset;
    }

    private static void SavePrefab(GameObject root, string path)
    {
        if (!PrefabUtility.SaveAsPrefabAsset(root, path))
            throw new InvalidOperationException("Could not save " + path);
    }
}

public partial class IslandFilm
{
    internal static GameObject FerryKitModel(string name, string model, bool storm, Material material)
    {
        var surface = new Surface();
        var timber = C(storm ? "65515E" : "9A694D");
        var enamel = C(storm ? "376068" : "357D72");
        var roofing = C(storm ? "263F55" : "4C6F79");
        var metal = C("344856");
        var brass = C("DCAA68");
        var glass = C("FFE0A1", storm ? .72f : .42f);
        if (model == "lantern")
        {
            surface.Drum(V(0, 0, 0), .14f, .26f, .22f, 8, metal);
            surface.Drum(V(0, .14f, 0), .70f, .092f, .06f, 8, enamel);
            surface.Drum(V(0, .83f, 0), .13f, .23f, .18f, 8, brass);
            surface.Drum(V(0, .96f, 0), .30f, .161f, .146f, 8, glass);
            for (int i = 0; i < 8; i++)
            {
                float a = i * Mathf.PI / 4f;
                surface.Rod(Ring(a, .17f, .17f, .95f), Ring(a, .16f, .16f, 1.29f), .016f, .016f, 5, metal);
            }
            surface.Drum(V(0, 1.28f, 0), .20f, .24f, .03f, 8, roofing);
        }
        else
        {
            bool cargo = model == "cargo";
            float width = cargo ? 1.82f : 1.54f;
            float depth = cargo ? 1.58f : 1.36f;
            float post = cargo ? 1.63f : 1.77f;
            surface.Box(V(0, .13f, 0), V(width + .30f, .25f, depth + .25f), cargo ? timber : C("7C787B"));
            for (int i = 0; i < 7; i++)
                surface.Box(V(0, .29f, Mathf.Lerp(-depth / 2, depth / 2, i / 6f)), V(width + .2f, .09f, .15f), i % 2 == 0 ? timber : Tone(timber, .83f));
            for (int x = -1; x <= 1; x += 2)
            for (int z = -1; z <= 1; z += 2)
            {
                Vector3 p = V(x * width / 2, .38f, z * depth / 2);
                surface.Box(p + V(0, post / 2, 0), V(.105f, post, .105f), enamel);
                surface.Box(p - V(0, .26f, 0), V(.24f, .45f, .24f), metal);
                surface.Beam(p + V(0, post * .57f, 0), p + V(-x * .31f, post * .96f, 0), .07f, .079f, brass);
            }
            float ridge = post + .79f;
            float eave = post + .35f;
            for (int i = 0; i < 7; i++)
            {
                float z = depth * (i / 6f - .5f) * 1.19f;
                Color tile = i % 2 == 0 ? roofing : Tone(roofing, 1.13f);
                surface.Beam(V(-width * .60f, eave, z), V(0, ridge, z), depth * .178f, .078f, tile);
                surface.Beam(V(0, ridge, z), V(width * .60f, eave, z), depth * .178f, .078f, tile);
            }
            surface.Box(V(0, ridge + .025f, 0), V(.075f, .087f, depth * 1.24f), brass);
            surface.Box(V(0, 1.00f, depth * .47f), V(width, 1.39f, .08f), enamel);
            surface.Box(V(0, 1.31f, depth * .42f), V(width * .64f, .44f, .065f), glass);
            surface.Box(V(0, 1.29f, depth * .39f), V(.065f, .58f, .10f), metal);
            surface.Box(V(0, .67f, -depth * .23f), V(width * .67f, .12f, .50f), brass);
            for (int i = -1; i <= 1; i++)
            {
                Color fill = i == 0 && !cargo ? brass : timber;
                surface.Box(V(i * width * .25f, .50f, -.13f), V(.31f, .35f, .36f), fill);
                surface.Box(V(i * width * .25f, .58f, -.32f), V(.20f, .046f, .036f), metal);
            }
            if (storm)
            {
                surface.Box(V(-width * .47f, 1.06f, 0), V(.09f, 1.37f, depth), roofing);
                surface.Beam(V(-width * .5f, .54f, -depth * .47f), V(-width * .5f, 1.70f, depth * .47f), .075f, .07f, brass);
                surface.Beam(V(-width * .5f, 1.70f, -depth * .47f), V(-width * .5f, .54f, depth * .47f), .075f, .07f, brass);
            }
        }
        var previous = facets;
        facets = material;
        try { return surface.Bake(name); }
        finally { facets = previous; }
    }
}
