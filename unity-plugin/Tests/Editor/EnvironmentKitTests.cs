#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    [Category("WritesProjectAssets")]
    public sealed class EnvironmentKitTests
    {
        private readonly List<Scene> scenes = new List<Scene>();
        private Scene previous;
        private bool replacedBootstrap;
        private string folder, day, storm;

        [SetUp]
        public void SetUp()
        {
            previous = SceneManager.GetActiveScene();
            bool untitled = false;
            for (int i = 0; i < SceneManager.sceneCount; i++)
                untitled |= string.IsNullOrEmpty(SceneManager.GetSceneAt(i).path);
            string disposable = Environment.GetEnvironmentVariable("UNITY_MCP_STUDIO_DISPOSABLE_PROJECT");
            string root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var comparison = Application.platform == RuntimePlatform.WindowsEditor ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            bool explicitDisposable = !string.IsNullOrEmpty(disposable) && Path.IsPathRooted(disposable) &&
                string.Equals(Path.GetFullPath(disposable).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), comparison);
            replacedBootstrap = untitled && Application.isBatchMode && SceneManager.sceneCount == 1 && (!previous.isDirty || explicitDisposable);
            if (untitled && !replacedBootstrap)
                Assert.Ignore("The environment kit fixture needs a saved scene or an approved disposable batch project.");

            string name = "EnvironmentKitTests-" + Guid.NewGuid().ToString("N");
            folder = "Assets/" + name;
            AssetDatabase.CreateFolder("Assets", name);
            if (replacedBootstrap) Assert.IsTrue(EditorSceneManager.SaveScene(previous, folder + "/Bootstrap.unity"));
            Scene();
            day = SaveLight("Day", 1f);
            storm = SaveLight("Storm", 3f);
        }

        [TearDown]
        public void Clean()
        {
            if (folder == null) return;
            if (previous.IsValid() && previous.isLoaded) SceneManager.SetActiveScene(previous);
            foreach (var scene in scenes.AsEnumerable().Reverse())
                if (scene.IsValid() && scene.isLoaded) EditorSceneManager.CloseScene(scene, true);
            scenes.Clear();
            if (replacedBootstrap) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (AssetDatabase.IsValidFolder(folder)) AssetDatabase.DeleteAsset(folder);
            folder = null;
        }

        [Test]
        public void AppliesDayAndStormInTwoAreasAndRebuildsInAnotherScene()
        {
            var scene = scenes[0];
            var harbor = Area(scene, "Harbor", "Dock", "Warehouse", "Restricted");
            var lighthouse = Area(scene, "Lighthouse", "Beacon");
            var harborArgs = Harbor(harbor);
            var lighthouseArgs = Kit(lighthouse, "lighthouse", Slot("lamp", "Beacon"));
            string dayGuid = AssetDatabase.AssetPathToGUID(day), stormGuid = AssetDatabase.AssetPathToGUID(storm);
            byte[] dayMeta = File.ReadAllBytes(day + ".meta"), stormMeta = File.ReadAllBytes(storm + ".meta");

            var preview = Call(harborArgs);
            AssertOk(preview);
            Assert.AreEqual(3, preview["changeCount"]);
            Assert.AreEqual(preview["planHash"], Call(harborArgs)["planHash"]);
            Assert.AreEqual(0, harbor.transform.Find("Dock").childCount);
            Assert.AreEqual(true, Apply(harborArgs)["applied"]);
            Assert.AreEqual(true, Apply(lighthouseArgs)["applied"]);
            var light = VisibleLight(harbor, "Dock", "harbor", "dock");
            var lighthouseDay = VisibleLight(lighthouse, "Beacon", "lighthouse", "lamp");
            Assert.AreEqual(1f, light.intensity);

            var overridden = VisibleLight(harbor, "Warehouse", "harbor", "warehouse");
            Undo.RecordObject(overridden, "Edit scene light");
            overridden.intensity = 9f;
            PrefabUtility.RecordPrefabInstancePropertyModifications(overridden);
            var manual = Child(harbor.transform.Find("Dock"), "Hand-placed crate");
            var protectedLight = VisibleLight(harbor, "Restricted", "harbor", "protected");
            var lockArgs = D(("action", "set_lock"), ("target", Handle(harbor.transform.Find("Restricted").gameObject)), ("locked", true));
            Assert.AreEqual(true, Call(lockArgs)["applied"]);

            harborArgs["variant"] = "storm";
            lighthouseArgs["variant"] = "storm";
            var updated = Apply(harborArgs);
            Assert.AreEqual(true, updated["applied"]);
            Assert.AreEqual("update", Status(updated, "dock"));
            Assert.AreEqual("preservedOverride", Status(updated, "warehouse"));
            Assert.AreEqual("locked", Status(updated, "protected"));
            Assert.AreEqual(3f, VisibleLight(harbor, "Dock", "harbor", "dock").intensity);
            var dockPlacement = harbor.transform.Find("Dock/harbor · dock");
            Assert.AreEqual(new Vector3(1, 0, 0), dockPlacement.localPosition);
            Assert.Less(Quaternion.Angle(Quaternion.Euler(0, 15, 0), dockPlacement.localRotation), .001f);
            Assert.AreSame(overridden, VisibleLight(harbor, "Warehouse", "harbor", "warehouse"));
            Assert.AreEqual(9f, overridden.intensity);
            Assert.AreSame(protectedLight, VisibleLight(harbor, "Restricted", "harbor", "protected"));
            Assert.AreSame(manual, harbor.transform.Find("Dock/Hand-placed crate").gameObject);
            Assert.AreEqual(0, Apply(harborArgs)["changeCount"]);

            Assert.AreEqual(true, Apply(lighthouseArgs)["applied"]);
            Assert.AreEqual(3f, VisibleLight(lighthouse, "Beacon", "lighthouse", "lamp").intensity);
            Undo.PerformUndo();
            Assert.AreSame(lighthouseDay, VisibleLight(lighthouse, "Beacon", "lighthouse", "lamp"));
            Assert.AreEqual(true, Apply(lighthouseArgs)["applied"]);

            harborArgs["variant"] = "day";
            Assert.AreEqual(true, Apply(harborArgs)["applied"]);
            Assert.AreSame(light, VisibleLight(harbor, "Dock", "harbor", "dock"));

            var blank = Scene();
            var secondHarbor = Area(blank, "Harbor", "Dock", "Warehouse", "Restricted");
            var secondLighthouse = Area(blank, "Lighthouse", "Beacon");
            string recipe = folder + "/Harbor.json";
            File.WriteAllText(recipe, MiniJSON.Serialize(D(("kitId", harborArgs["kitId"]),
                ("sources", harborArgs["sources"]), ("placements", harborArgs["placements"]))));
            AssetDatabase.ImportAsset(recipe, ImportAssetOptions.ForceSynchronousImport);
            var secondHarborArgs = D(("target", Handle(secondHarbor)), ("manifestPath", recipe));
            var secondLighthouseArgs = Kit(secondLighthouse, "lighthouse", Slot("lamp", "Beacon"));
            Assert.AreEqual(3, Apply(secondHarborArgs)["changeCount"]);
            Assert.AreEqual(1, Apply(secondLighthouseArgs)["changeCount"]);
            Assert.AreEqual(1f, VisibleLight(secondHarbor, "Dock", "harbor", "dock").intensity);
            Assert.AreEqual(0, Apply(secondHarborArgs)["changeCount"]);
            Assert.AreEqual(0, Apply(secondLighthouseArgs)["changeCount"]);
            Assert.AreEqual(dayGuid, AssetDatabase.AssetPathToGUID(day));
            Assert.AreEqual(stormGuid, AssetDatabase.AssetPathToGUID(storm));
            CollectionAssert.AreEqual(dayMeta, File.ReadAllBytes(day + ".meta"));
            CollectionAssert.AreEqual(stormMeta, File.ReadAllBytes(storm + ".meta"));
        }

        [Test]
        public void RejectsStalePreviewAndPreservesMovedAndRemovedInstances()
        {
            var harbor = Area(scenes[0], "Harbor", "Dock", "Warehouse", "Restricted");
            var args = Harbor(harbor);
            var preview = Call(args);
            AssertOk(preview);
            args["action"] = "apply";
            args["expectedPlanHash"] = preview["planHash"];
            harbor.transform.Find("Dock").localPosition = Vector3.left;
            AssertError(Call(args), "STALE_PLAN");
            Assert.AreEqual(0, harbor.transform.Find("Warehouse").childCount);
            Assert.AreEqual(true, Apply(args)["applied"]);

            var dock = harbor.transform.Find("Dock/harbor · dock");
            dock.localPosition = Vector3.up;
            Object.DestroyImmediate(harbor.transform.Find("Warehouse/harbor · warehouse").gameObject);
            args["variant"] = "storm";
            var updated = Apply(args);
            Assert.AreEqual("preservedTransform", Status(updated, "dock"));
            Assert.AreEqual("manuallyRemoved", Status(updated, "warehouse"));
            Assert.AreEqual(Vector3.up, dock.localPosition);
            Assert.AreEqual(0, harbor.transform.Find("Warehouse").childCount);
        }

        private Scene Scene()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            scenes.Add(scene);
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, folder + "/Scene" + scenes.Count + ".unity"));
            SceneManager.SetActiveScene(scene);
            return scene;
        }

        private string SaveLight(string name, float intensity)
        {
            var go = new GameObject(name, typeof(Light));
            string path = folder + "/" + name + ".prefab";
            try
            {
                go.GetComponent<Light>().intensity = intensity;
                Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(go, path));
            }
            finally { Object.DestroyImmediate(go); }
            return path;
        }

        private static GameObject Area(Scene scene, string name, params string[] anchors)
        {
            var area = new GameObject(name);
            if (area.scene != scene) SceneManager.MoveGameObjectToScene(area, scene);
            foreach (string anchor in anchors) Child(area.transform, anchor);
            return area;
        }

        private static GameObject Child(Transform parent, string name)
        {
            var child = new GameObject(name);
            if (child.scene != parent.gameObject.scene) SceneManager.MoveGameObjectToScene(child, parent.gameObject.scene);
            child.transform.SetParent(parent, false);
            return child;
        }

        private Map Harbor(GameObject area) => Kit(area, "harbor",
            Slot("dock", "Dock"), Slot("warehouse", "Warehouse"), Slot("protected", "Restricted"));

        private Map Kit(GameObject area, string key, params Map[] slots) => D(
            ("target", Handle(area)), ("kitId", key), ("variant", "day"),
            ("sources", L(D(("id", "day"), ("assetPath", day), ("assetGuid", AssetDatabase.AssetPathToGUID(day))),
                          D(("id", "storm"), ("assetGuid", AssetDatabase.AssetPathToGUID(storm))))),
            ("placements", slots.Cast<object>().ToList()));

        private static Map Slot(string id, string anchor) => D(("id", id), ("anchorPath", anchor), ("sourceId", "day"),
            ("variants", D(("storm", D(("sourceId", "storm"), ("localPosition", L(1, 0, 0)), ("localEulerAngles", L(0, 15, 0)))))));

        private static Map Handle(GameObject target) => D(("instanceId", ToolRegistry.GetObjectId(target)));
        private static Map Call(Map args) => (Map)ToolRegistry.Execute("environment_kit", args);
        private static string Status(Map result, string id) =>
            (string)((List<Map>)result["placements"]).Single(row => (string)row["id"] == id)["status"];
        private static Light VisibleLight(GameObject area, string anchor, string kit, string slot) =>
            area.transform.Find(anchor + "/" + kit + " · " + slot).GetComponentsInChildren<Light>().Single();

        private static Map Apply(Map args)
        {
            args["action"] = "preview";
            var preview = Call(args);
            AssertOk(preview);
            args["action"] = "apply";
            args["expectedPlanHash"] = preview["planHash"];
            var result = Call(args);
            AssertOk(result);
            return result;
        }
    }
}
#endif
