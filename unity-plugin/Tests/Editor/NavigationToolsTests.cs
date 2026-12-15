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
#if UNITY_MCP_HAS_AI
using UnityEngine.AI;
#endif
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    [Category("WritesProjectAssets")]
    public class NavigationToolsTests
    {
        static Map Call(Map args) => (Map)ToolRegistry.Execute("navigation", args);

        [Test]
        public void AgentsReportsWhetherAuthoringIsAvailable()
        {
            var report = Call(D(("action", "agents")));
            AssertOk(report);
            Assert.AreEqual("com.unity.ai.navigation", report["authoringPackage"]);
#if UNITY_MCP_HAS_AI
            Assert.AreEqual(NavigationTools.Surface != null && NavigationTools.Link != null, report["authoringAvailable"]);
            Assert.AreEqual(NavMesh.GetSettingsCount(), ((List<Map>)report["agents"]).Count);
#else
            Assert.AreEqual(false, report["authoringAvailable"]);
#endif
            if (Equals(report["authoringAvailable"], false))
                AssertError(Call(D(("action", "preview_surface"))), ToolErrorCodes.NotSupported);
        }

#if UNITY_MCP_HAS_AI
        Scene scene;
        Scene previous;
        bool savedBootstrap;
        GameObject root;
        string folder;
        Vector3 origin = new Vector3(1180, 60, 890);
        int agent;

        void OpenFixture()
        {
            if (NavigationTools.Surface == null || NavigationTools.Link == null)
                Assert.Ignore("Install com.unity.ai.navigation to exercise the authoring integration.");
            Assert.Greater(NavMesh.GetSettingsCount(), 0);
            previous = SceneManager.GetActiveScene();
            bool untitled = Enumerable.Range(0, SceneManager.sceneCount).Any(i => string.IsNullOrEmpty(SceneManager.GetSceneAt(i).path));
            if (untitled)
            {
                var disposable = Environment.GetEnvironmentVariable("UNITY_MCP_STUDIO_DISPOSABLE_PROJECT");
                var project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                bool dedicated = !string.IsNullOrEmpty(disposable) && Path.IsPathRooted(disposable) &&
                    string.Equals(Path.GetFullPath(disposable).TrimEnd('/', '\\'), project,
                        Application.platform == RuntimePlatform.WindowsEditor ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                if (!Application.isBatchMode || SceneManager.sceneCount != 1 || (previous.isDirty && !dedicated))
                    Assert.Ignore("Use a saved scene or a disposable batch project to exercise NavMesh authoring.");
            }
            agent = NavMesh.GetSettingsByIndex(0).agentTypeID;
            string guid = AssetDatabase.CreateFolder(ProjectPathResolver.AuthoringRoot, "Navigation_" + Guid.NewGuid().ToString("N"));
            folder = AssetDatabase.GUIDToAssetPath(guid);
            if (untitled)
            {
                savedBootstrap = EditorSceneManager.SaveScene(previous, folder + "/Bootstrap.unity");
                Assert.IsTrue(savedBootstrap);
            }
            scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            root = new GameObject("Navigation fixture");
            SceneManager.MoveGameObjectToScene(root, scene);
            root.transform.position = origin;
            Platform("West", 0);
            Platform("East", 12);
        }

        [TearDown]
        public void CloseFixture()
        {
            if (scene.IsValid() && scene.isLoaded) EditorSceneManager.CloseScene(scene, true);
            if (savedBootstrap)
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                savedBootstrap = false;
            }
            else if (previous.IsValid() && previous.isLoaded) SceneManager.SetActiveScene(previous);
            if (!string.IsNullOrEmpty(folder)) AssetDatabase.DeleteAsset(folder);
            folder = null;
        }

        BoxCollider Platform(string name, float x)
        {
            var go = new GameObject(name);
            SceneManager.MoveGameObjectToScene(go, scene);
            go.transform.SetParent(root.transform, false);
            go.transform.localPosition = new Vector3(x, -.5f, 0);
            var box = go.AddComponent<BoxCollider>();
            box.size = new Vector3(8, 1, 8);
            return box;
        }

        Map SurfaceRequest() => D(("action", "preview_surface"), ("instanceId", ToolRegistry.GetObjectId(root)),
            ("assetPath", folder + "/Walkable.asset"), ("agentTypeId", agent));

        List<object> Point(float x) => L(origin.x + x, origin.y, origin.z);

        string PathStatus(float from, float to)
        {
            var route = Call(D(("action", "route"), ("agentTypeId", agent), ("start", Point(from)), ("end", Point(to))));
            AssertOk(route);
            return (string)route["status"];
        }

        static Map Apply(Map request)
        {
            var preview = Call(request);
            AssertOk(preview);
            Assert.AreEqual(false, preview["applied"]);
            request["expectedPlanHash"] = preview["planHash"];
            request["action"] = ((string)request["action"]).Replace("preview_", "apply_");
            var result = Call(request);
            AssertOk(result);
            Assert.AreEqual(true, result["applied"]);
            return result;
        }

        [Test]
        public void ScopedBakeAndOneWayLinkSurviveSceneReloadAndRespectUndo()
        {
            OpenFixture();
            var outside = Platform("Unselected bridge", 6);
            outside.transform.SetParent(null, true);
            Assert.AreEqual("start_off_mesh", PathStatus(0, 12));
            var baked = Apply(SurfaceRequest());
            Assert.AreEqual(2, baked["colliderCount"]);
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<NavMeshData>((string)baked["assetPath"]));
            Assert.AreEqual("PathComplete", PathStatus(-1, 1));
            Assert.AreEqual("PathPartial", PathStatus(0, 12));

            var request = D(("action", "preview_link"), ("instanceId", ToolRegistry.GetObjectId(root)), ("agentTypeId", agent),
                ("start", Point(2)), ("end", Point(10)), ("bidirectional", false), ("width", .5f), ("area", "Jump"));
            var preview = Call(request);
            AssertOk(preview);
            Assert.IsNull(root.GetComponent(NavigationTools.Link));
            var linked = Apply(request);
            Assert.AreEqual("PathPartial", linked["forwardBefore"]);
            Assert.AreEqual("PathComplete", linked["forwardAfter"]);
            var restricted = Call(D(("action", "route"), ("agentTypeId", agent), ("start", Point(0)), ("end", Point(12)),
                ("areaMask", ~(1 << NavMesh.GetAreaFromName("Jump")))));
            AssertOk(restricted);
            Assert.AreEqual("PathPartial", restricted["status"]);
            Assert.AreEqual("PathComplete", PathStatus(0, 12));
            Assert.AreEqual("PathPartial", PathStatus(12, 0));
            Undo.PerformUndo();
            Assert.IsNull(root.GetComponent(NavigationTools.Link));
            Assert.AreEqual("PathPartial", PathStatus(0, 12));
            Undo.PerformRedo();
            Assert.AreEqual("PathComplete", PathStatus(0, 12));

            var scenePath = folder + "/Crossing.unity";
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, scenePath));
            EditorSceneManager.CloseScene(scene, true);
            Assert.AreEqual("start_off_mesh", PathStatus(0, 12));
            scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
            Assert.AreEqual("PathComplete", PathStatus(0, 12));
            Assert.AreEqual("PathPartial", PathStatus(12, 0));
        }

        [Test]
        public void RotatedAnchorIncludesDistantGeometryInBakeBudget()
        {
            OpenFixture();
            root.transform.rotation = Quaternion.Euler(0, 40, 0);
            var near = Call(SurfaceRequest());
            AssertOk(near);
            Assert.Greater((int)near["estimatedTiles"], 0);
            foreach (Transform child in root.transform) child.localPosition += Vector3.right * 20000;
            var refused = Call(SurfaceRequest());
            AssertError(refused, ToolErrorCodes.InvalidArgs);
            StringAssert.Contains("anchor", (string)refused["error"]);
            Assert.IsNull(root.GetComponent(NavigationTools.Surface));
        }

        [Test]
        public void ExistingAgentVoxelAndTileOverridesLimitTheSynchronousBake()
        {
            var agentSettings = NavMesh.GetSettingsByIndex(0);
            var small = new Bounds(Vector3.zero, Vector3.one * 8);
            agentSettings.overrideVoxelSize = true;
            agentSettings.voxelSize = .00001f;
            Assert.Throws<ArgumentException>(() => NavigationTools.CheckBakeBudget(small, agentSettings, new Map()));
            agentSettings.voxelSize = .15f;
            agentSettings.overrideTileSize = true;
            agentSettings.tileSize = 4096;
            Assert.Throws<ArgumentException>(() => NavigationTools.CheckBakeBudget(small, agentSettings, new Map()));
        }

        [Test]
        public void StagingCollisionKeepsTheForeignAssetAndCleansUpTheStage()
        {
            OpenFixture();
            var baked = Apply(SurfaceRequest());
            var path = (string)baked["assetPath"];
            string guid = AssetDatabase.AssetPathToGUID(path);
            var before = File.ReadAllBytes(path);
            var secondBake = new NavMeshData(agent);
            try
            {
                Assert.Throws<IOException>(() => NavigationTools.PublishBake(secondBake, folder, path));
                Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
                CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
                Assert.IsEmpty(Directory.GetFiles(folder, "NavMeshBake-*"));
            }
            finally { if (secondBake && !EditorUtility.IsPersistent(secondBake)) UnityEngine.Object.DestroyImmediate(secondBake); }
        }

        [Test]
        public void ReviewRejectsChangedColliderAndAgentAndLeavesExistingAssetsIntact()
        {
            OpenFixture();
            var request = SurfaceRequest();
            var preview = Call(request);
            AssertOk(preview);
            Assert.IsNull(root.GetComponent(NavigationTools.Surface));
            Assert.IsFalse(AuthoringAssets.Exists((string)request["assetPath"]));
            request["expectedPlanHash"] = preview["planHash"];
            request["action"] = "apply_surface";
            request["dryRun"] = true;
            Assert.AreEqual(false, Call(request)["applied"]);
            Assert.IsNull(root.GetComponent(NavigationTools.Surface));
            request.Remove("dryRun");
            root.transform.GetChild(0).GetComponent<BoxCollider>().size += Vector3.right;
            AssertError(Call(request), "STALE_PLAN");
            Assert.IsNull(root.GetComponent(NavigationTools.Surface));
            Assert.IsFalse(AuthoringAssets.Exists((string)request["assetPath"]));
            request["agentTypeId"] = Enumerable.Range(1, NavMesh.GetSettingsCount() + 1)
                .First(id => !Enumerable.Range(0, NavMesh.GetSettingsCount()).Any(i => NavMesh.GetSettingsByIndex(i).agentTypeID == id));
            AssertError(Call(request), ToolErrorCodes.InvalidArgs);
            var baked = Apply(SurfaceRequest());
            var path = (string)baked["assetPath"];
            var guid = AssetDatabase.AssetPathToGUID(path);
            Undo.PerformUndo();
            Assert.IsNull(root.GetComponent(NavigationTools.Surface));
            Assert.AreEqual("start_off_mesh", PathStatus(0, 12));
            AssertError(Call(SurfaceRequest()), ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
        }
#endif
    }
}
#endif
