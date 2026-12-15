using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public partial class IslandFilm
{
    [MenuItem("Asterion/Prepare playable scene")]
    public static void PrepareScene()
    {
        if (!Application.isBatchMode && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
        random = new System.Random(17821);
        growth.Clear(); falls.Clear(); birds.Clear(); birdBase.Clear(); dust.Clear(); dustBase.Clear();
        Build();
        for (int i = 0; i < birds.Count; i++) birds[i].position = birdBase[i];
        for (int i = 0; i < dust.Count; i++) dust[i].position = dustBase[i];
        UnityEngine.Object.DestroyImmediate(veil.gameObject);
        var game = Group("Asterion expedition", Vector3.zero).AddComponent<IslandExpedition>();
        game.birds = birds.ToArray();
        game.falls = falls.ToArray();
        game.lens = cam;
        game.portal = gate;
        game.bridge = GameObject.Find("Copper suspension footbridge");
        var traveler = new Surface();
        traveler.Drum(V(0,.1f,0),.78f,.36f,.20f,8,coral);
        traveler.Drum(V(0,.86f,0),.35f,.2f,.21f,8,bone);
        traveler.Drum(V(0,1.18f,0),.09f,.35f,.30f,10,iron);
        traveler.Drum(V(0,1.26f,0),.13f,.23f,.16f,10,iron);
        traveler.Box(V(0,.64f,-.21f),V(.31f,.42f,.17f),Quaternion.identity,copper);
        for (int i=-1;i<=1;i+=2) traveler.Beam(V(i*.14f,.38f,0),V(i*.15f,.03f,.03f),.13f,.17f,iron);
        game.traveler = traveler.Bake("The surveyor",game.transform).transform;
        game.traveler.position = V(-5,.8f,-5);
        game.crystals = new Transform[3];
        Vector3[] places = { V(-8,1,-2), V(7,1,-4), V(-24.6f,1,-11.8f) };
        Color[] colors = {gold, aqua, snow};
        for (int i=0;i<places.Length;i++) {
            var shard = new Surface();
            shard.Drum(Vector3.zero,.36f,0,.33f,5,colors[i]);
            shard.Drum(Vector3.up*.36f,.58f,.33f,0,5,colors[i]);
            shard.Drum(Vector3.up*.35f,.08f,.36f,.36f,5,bone);
            game.crystals[i] = shard.Bake(IslandExpedition.Names[i]+" prism",game.transform).transform;
            game.crystals[i].position = places[i];
        }
        cam.transform.position = game.traveler.position + IslandExpedition.CameraOffset;
        cam.transform.LookAt(game.traveler.position + Vector3.up);
        cam.fieldOfView = 52;
        cam.tag = "MainCamera";
        var archive = ScriptableObject.CreateInstance<IslandArt>();
        string artPath = AssetDatabase.GenerateUniqueAssetPath("Assets/Art/Island geometry.asset");
        AssetDatabase.CreateAsset(archive,artPath);
        void Keep(UnityEngine.Object asset) {
            if (asset && !EditorUtility.IsPersistent(asset)) AssetDatabase.AddObjectToAsset(asset,archive);
        }
        Keep(RenderSettings.skybox);
        foreach (var filter in UnityEngine.Object.FindObjectsByType<MeshFilter>())
            Keep(filter.sharedMesh);
        foreach (var renderer in UnityEngine.Object.FindObjectsByType<Renderer>())
            foreach (var mat in renderer.sharedMaterials) Keep(mat);
        AssetDatabase.SaveAssets();
        const string scenePath = "Assets/Asterion.unity";
        if (!EditorSceneManager.SaveScene(game.gameObject.scene,scenePath))
            throw new InvalidOperationException("Could not save Asterion scene");
        EditorBuildSettings.scenes = new[]{new EditorBuildSettingsScene(scenePath,true)};
    }
}

