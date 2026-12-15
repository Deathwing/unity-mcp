using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    [Category("WritesProjectAssets")]
    public class StudioTests
    {
        private string folder, savedSession;
        private string streamingFixture;
        private bool createdStreamingRoot;
        private Scene scene, previous;
        private bool replacedBatchScene;
        private GameObject dock, ramp;
        private const string SessionKey = "UnityMCP.StudioReview.1";

        [SetUp]
        public void SetUp()
        {
            previous = SceneManager.GetActiveScene();
            bool untitled = false;
            for (int i = 0; i < SceneManager.sceneCount; i++)
                untitled |= string.IsNullOrEmpty(SceneManager.GetSceneAt(i).path);
            // Unity rejects additive authoring when an untitled scene is loaded.
            // A runner can explicitly identify its disposable project when earlier
            // fixtures have dirtied its sole untitled bootstrap scene.
            string disposable = Environment.GetEnvironmentVariable("UNITY_MCP_STUDIO_DISPOSABLE_PROJECT");
            string project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var comparison = Application.platform == RuntimePlatform.WindowsEditor ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            bool explicitDisposable = !string.IsNullOrEmpty(disposable) && Path.IsPathRooted(disposable) &&
                string.Equals(Path.GetFullPath(disposable).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    project.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), comparison);
            replacedBatchScene = untitled && Application.isBatchMode && SceneManager.sceneCount == 1 && (!previous.isDirty || explicitDisposable);
            if (untitled && !replacedBatchScene)
                Assert.Ignore("The Studio fixture needs a saved scene or a clean batch-mode bootstrap scene.");
            savedSession = SessionState.GetString(SessionKey, "");
            SessionState.EraseString(SessionKey);
            StudioStore.FileName = "test-" + Guid.NewGuid().ToString("N");
            folder = "Assets/StudioTests_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder));
            if (replacedBatchScene)
                Assert.That(EditorSceneManager.SaveScene(previous, folder + "/Bootstrap.unity"), Is.True, "Save the disposable bootstrap scene before adding a scene.");
            scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            if (SceneManager.GetActiveScene() != scene) SceneManager.SetActiveScene(scene);
            dock = new GameObject("Dock");
            ramp = new GameObject("Ramp");
            SceneManager.MoveGameObjectToScene(dock, scene);
            SceneManager.MoveGameObjectToScene(ramp, scene);
            Assert.That(EditorSceneManager.SaveScene(scene, folder + "/Dock.unity"), Is.True);
        }

        [TearDown]
        public void TearDown()
        {
            if (folder == null) return;
            if (replacedBatchScene)
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (previous.IsValid() && previous.isLoaded) SceneManager.SetActiveScene(previous);
            if (scene.IsValid() && scene.isLoaded) EditorSceneManager.CloseScene(scene, true);
            AssetDatabase.DeleteAsset(folder);
            if (streamingFixture != null)
            {
                AssetDatabase.DeleteAsset(streamingFixture);
                streamingFixture = null;
                if (createdStreamingRoot && Directory.GetFileSystemEntries("Assets/StreamingAssets").Length == 0)
                    AssetDatabase.DeleteAsset("Assets/StreamingAssets");
                createdStreamingRoot = false;
            }
            folder = null;
            File.Delete(StudioStore.Location);
            StudioStore.FileName = "review";
            SessionState.SetString(SessionKey, savedSession);
            StudioWindow.Refresh();
        }

        private static string Id(GameObject go) => GlobalObjectId.GetGlobalObjectIdSlow(go).ToString();
        private static Dictionary<string, object> Move(GameObject go, int x) =>
            new Dictionary<string, object> { { "globalId", Id(go) }, { "localPosition", new object[] { x, 0, 0 } } };
        private Dictionary<string, object> Option(string name, int direction) =>
            new Dictionary<string, object> { { "name", name }, { "changes", new[] { Move(dock, direction), Move(ramp, 2 * direction) } } };
        private StudioReview Prepare() => StudioTools.Prepare(new Dictionary<string, object>
        {
            { "alternatives", new[] { Option("Wide", 1), Option("Narrow", -1) } }
        });

        private void CreateSourceFolder()
        {
            const string streamingRoot = "Assets/StreamingAssets";
            createdStreamingRoot = !AssetDatabase.IsValidFolder(streamingRoot);
            if (createdStreamingRoot) AssetDatabase.CreateFolder("Assets", "StreamingAssets");
            string stagingName = "StudioSource_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder(streamingRoot, stagingName);
            streamingFixture = streamingRoot + "/" + stagingName;
        }

        [Test]
        public void WorkbenchCallbacksReviewSourceCostLocksAcceptanceAndRejection()
        {
            // Studio needs a real imported file and GUID. StreamingAssets keeps this
            // disposable C# source out of the compiler while the callbacks run.
            CreateSourceFolder();
            string sourcePath = streamingFixture + "/DockClearance.cs";
            string original = "// Dock layout\ninternal static class StudioDockClearance_" + Guid.NewGuid().ToString("N") +
                " { internal const int Width = 2; }\n";
            File.WriteAllText(sourcePath, original, new System.Text.UTF8Encoding(false));
            AssetDatabase.ImportAsset(sourcePath, ImportAssetOptions.ForceSynchronousImport);
            var alternatives = new[] { Option("Wide", 1), Option("Sheltered", -2) };
            for (int i = 0; i < alternatives.Length; i++)
                alternatives[i]["sources"] = new[] { new Dictionary<string, object> {
                    ["path"] = sourcePath, ["find"] = "Width = 2", ["replace"] = "Width = " + (i + 3)
                } };
            var prepare = new Dictionary<string, object> { ["action"] = "prepare", ["alternatives"] = alternatives };
            var receipt = (Dictionary<string, object>)StudioTools.Run(prepare);
            Assert.That(receipt.ContainsKey("reviewId"), Is.True, MiniJSON.Serialize(receipt));
            var costs = (Dictionary<string, object>[])receipt["costs"];
            Assert.That(costs[1]["movementWorldUnits"], Is.EqualTo(6f));
            Assert.That(costs[1]["transforms"], Is.EqualTo(2));
            Assert.That(costs[1]["sourceFiles"], Is.EqualTo(1));
            var savedSelection = Selection.activeObject;
            var window = ScriptableObject.CreateInstance<StudioWindow>();
            try
            {
                Assert.That(window.Command("select", "alternative", "Sheltered"), Is.True);
                Assert.That(window.SelectObject(Id(dock)), Is.True);
                Assert.That(Selection.activeGameObject, Is.EqualTo(dock));
                Assert.That(window.Command("lock", "target", Id(dock)), Is.True);
                var compact = (Map)StudioTools.Run(new Map { ["action"] = "inspect", ["compact"] = true });
                Assert.That(compact.ContainsKey("alternatives"), Is.False);
                Assert.That(compact["alternative"], Is.EqualTo("Sheltered"));
                Assert.That(compact["conflictCount"], Is.EqualTo(1));
                Assert.That((Map[])compact["checks"], Has.Length.EqualTo(3));
                Assert.That(MiniJSON.Serialize(compact), Does.Not.Contain("StudioDockClearance_"));
                Assert.That(MiniJSON.Serialize(StudioStore.History("")), Does.Not.Contain("StudioDockClearance_"));
                Assert.That(window.Command("accept"), Is.False);
                Assert.That(ramp.transform.localPosition, Is.EqualTo(Vector3.zero));
                Assert.That(File.ReadAllText(sourcePath), Is.EqualTo(original));
                Assert.That(window.Command("unlock", "target", Id(dock)), Is.True);
                dock.transform.localScale = Vector3.one * 1.5f;
                Assert.That(window.Command("accept"), Is.True, window.LastError);
                Assert.That(File.ReadAllText(sourcePath), Is.EqualTo(original.Replace("Width = 2", "Width = 4")));
                Assert.That(dock.transform.localPosition.x, Is.EqualTo(-2));
                Assert.That(window.Command("revert"), Is.True, window.LastError);
                Assert.That(File.ReadAllText(sourcePath), Is.EqualTo(original));
                Assert.That(dock.transform.localPosition, Is.EqualTo(Vector3.zero));
                Assert.That(dock.transform.localScale, Is.EqualTo(Vector3.one * 1.5f));
                StudioTools.Run(prepare);
                Assert.That(window.Command("reject"), Is.True);
                Assert.That(StudioReview.Current.state, Is.EqualTo("rejected"));
                Assert.That(window.Command("accept"), Is.False);
                Assert.That(File.ReadAllText(sourcePath), Is.EqualTo(original));
            }
            finally
            {
                Selection.activeObject = savedSelection;
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

        [Test, Category("RequiresGraphics")]
        public void FixedCameraRendersAlternativesAndMatchesAcceptedAndRevertedScenes()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore("The Studio camera comparison requires a graphics device. Run without -nographics.");
            var timber = DemoMaterial("Timber", new Color(.78f, .52f, .30f));
            var iron = DemoMaterial("Iron", new Color(.20f, .37f, .40f));
            var paint = DemoMaterial("Paint", new Color(.84f, .77f, .54f));
            for (int i = 0; i < 10; i++)
                Beam(dock, "Deck board " + i, new Vector3(0, .6f, (i - 4.5f) * .32f), new Vector3(2f, .2f, .3f), timber);
            foreach (float x in new[] { -.85f, .85f })
                foreach (float z in new[] { -1.3f, 1.3f })
                {
                    Beam(dock, "Pile", new Vector3(x, 0, z), new Vector3(.22f, 2f, .22f), iron);
                    Beam(dock, "Cap", new Vector3(x, 1.04f, z), new Vector3(.30f, .14f, .30f), paint);
                }
            Beam(ramp, "Gangway", new Vector3(0, .5f, 2.4f), new Vector3(3.2f, .19f, .85f), paint);
            foreach (float z in new[] { 2.04f, 2.76f })
            {
                Beam(ramp, "Handrail", new Vector3(0, 1.1f, z), new Vector3(3.2f, .1f, .09f), timber);
                foreach (float x in new[] { -1.5f, 0f, 1.5f })
                    Beam(ramp, "Stanchion", new Vector3(x, .8f, z), new Vector3(.09f, .6f, .09f), iron);
            }
            Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
            var review = Prepare();
            review.Store();
            var window = ScriptableObject.CreateInstance<StudioWindow>();
            var frames = new Dictionary<string, Texture2D>();
            try
            {
                void Capture(string name, StudioWindow.Pose pose)
                {
                    var image = window.Capture(864, 486, pose);
                    Assert.That(image, Is.Not.Null);
                    Assert.That(image.width, Is.EqualTo(864), "Export uses the requested aspect and resolution.");
                    frames.Add(name, image);
                }
                Capture("01-baseline", StudioWindow.Pose.Live);
                Capture("02-wide", StudioWindow.Pose.Selected);
                Assert.That(window.Command("select", "alternative", "Narrow"), Is.True);
                Capture("03-narrow", StudioWindow.Pose.Selected);
                Assert.That(PixelDifference(frames["02-wide"], frames["03-narrow"]), Is.GreaterThan(.006),
                    "Two layouts must have visibly different geometry under the same camera.");
                Assert.That(dock.transform.localPosition, Is.EqualTo(Vector3.zero));
                Assert.That(window.Command("accept"), Is.True);
                Capture("04-accepted", StudioWindow.Pose.Live);
                Assert.That(PixelDifference(frames["03-narrow"], frames["04-accepted"]), Is.LessThan(.005));
                Assert.That(window.Command("revert"), Is.True);
                Capture("05-reverted", StudioWindow.Pose.Live);
                Assert.That(PixelDifference(frames["01-baseline"], frames["05-reverted"]), Is.LessThan(.005));
                if (Environment.GetEnvironmentVariable("UNITY_MCP_STUDIO_EXPORT_FRAMES") == "1")
                {
                    var dir = Path.GetFullPath(Path.Combine("Library", "UnityMCP", "StudioDemo", review.reviewId));
                    Directory.CreateDirectory(dir);
                    foreach (var frame in frames) File.WriteAllBytes(Path.Combine(dir, frame.Key + ".png"), frame.Value.EncodeToPNG());
                    File.WriteAllText(Path.Combine(dir, "review.json"), JsonUtility.ToJson(StudioReview.Current, true));
                    TestContext.WriteLine("Studio demo frames: " + dir);
                }
            }
            finally
            {
                foreach (var frame in frames.Values) UnityEngine.Object.DestroyImmediate(frame);
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

        Material DemoMaterial(string name, Color color)
        {
            var pipeline = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
            var shader = pipeline ? Shader.Find("Universal Render Pipeline/Unlit") : Shader.Find("Unlit/Color");
            if (!shader) shader = Shader.Find("Standard");
            Assert.That(shader, Is.Not.Null, "The preview needs an available mesh shader.");
            var material = new Material(shader) { name = name, color = color };
            AssetDatabase.CreateAsset(material, folder + "/" + name + ".mat");
            return material;
        }

        static void Beam(GameObject root, string name, Vector3 position, Vector3 scale, Material material)
        {
            var piece = GameObject.CreatePrimitive(PrimitiveType.Cube);
            piece.name = name;
            piece.transform.SetParent(root.transform, false);
            piece.transform.localPosition = position;
            piece.transform.localScale = scale;
            piece.GetComponent<MeshRenderer>().sharedMaterial = material;
        }

        static double PixelDifference(Texture2D a, Texture2D b)
        {
            var left = a.GetPixels32();
            var right = b.GetPixels32();
            Assert.That(left.Length, Is.EqualTo(right.Length));
            int different = 0;
            for (int i = 0; i < left.Length; i++)
                if (Math.Abs(left[i].r - right[i].r) + Math.Abs(left[i].g - right[i].g) + Math.Abs(left[i].b - right[i].b) > 24)
                    different++;
            return (double)different / left.Length;
        }

        [Test]
        public void DisposableSceneCopies_KeepLayoutSelectionsIndependent()
        {
            for (int i = 0; i < 2; i++)
            {
                string copyPath = folder + "/Variant" + i + ".unity";
                Assert.That(AssetDatabase.CopyAsset(scene.path, copyPath), Is.True);
                var copy = EditorSceneManager.OpenScene(copyPath, OpenSceneMode.Additive);
                try
                {
                    var copyDock = Array.Find(copy.GetRootGameObjects(), go => go.name == "Dock");
                    var wide = new Dictionary<string, object> { { "name", "Wide" }, { "changes", new[] { Move(copyDock, 2) } } };
                    var narrow = new Dictionary<string, object> { { "name", "Narrow" }, { "changes", new[] { Move(copyDock, -3) } } };
                    var review = StudioTools.Prepare(new Dictionary<string, object> { { "alternatives", new[] { wide, narrow } } });
                    review.selected = i;
                    copyDock.transform.localScale = Vector3.one * 1.5f;
                    review.Apply(false);
                    Assert.That(copyDock.transform.localPosition.x, Is.EqualTo(i == 0 ? 2 : -3));
                    Assert.That(dock.transform.localPosition, Is.EqualTo(Vector3.zero));
                    review.Apply(true);
                    Assert.That(copyDock.transform.localPosition, Is.EqualTo(Vector3.zero));
                    Assert.That(copyDock.transform.localScale, Is.EqualTo(Vector3.one * 1.5f));
                }
                finally { EditorSceneManager.CloseScene(copy, true); }
            }
        }

        [Test]
        public void TwoLayouts_AcceptAndRevertPreserveManualRotation()
        {
            var review = Prepare();
            review.Store();
            review = StudioReview.Current;
            Assert.That(dock.transform.localPosition, Is.EqualTo(Vector3.zero));
            Assert.That(review.alternatives[1].moves[1].worldAfter, Is.EqualTo(new Vector3(-2, 0, 0)));
            review.selected = 1;
            var manual = Quaternion.Euler(0, 31, 0);
            dock.transform.localRotation = manual;
            review.Apply(false);
            Assert.That(StudioReview.Current.state, Is.EqualTo("accepted"));
            Assert.That(ramp.transform.localPosition.x, Is.EqualTo(-2));
            StudioReview.Current.Apply(true);
            Assert.That(dock.transform.localPosition, Is.EqualTo(Vector3.zero));
            Assert.That(ramp.transform.localPosition, Is.EqualTo(Vector3.zero));
            Assert.That(Quaternion.Angle(dock.transform.localRotation, manual), Is.LessThan(0.01));
        }

        [Test]
        public void SavedMixedReviewReopensFromDiskAndPreservesDesignerEdits()
        {
            CreateSourceFolder();
            var template = new GameObject("Module");
            new GameObject("Socket").transform.SetParent(template.transform, false);
            var prefab = PrefabUtility.SaveAsPrefabAsset(template, folder + "/Module.prefab");
            UnityEngine.Object.DestroyImmediate(template);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
            var socket = instance.transform.GetChild(0);
            Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
            var option = new Map { ["name"] = "Dock and socket", ["changes"] = new[] { Move(dock, 1), Move(socket.gameObject, 3) } };
            var review = StudioTools.Prepare(new Map { ["alternatives"] = new[] { option } });
            var source = AddSource(review, "Mixed");
            review.Apply(false);
            Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
            ramp.name = "Designer title";
            dock.transform.localScale = Vector3.one * 2;
            EditorSceneManager.MarkSceneDirty(scene);
            Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
            string path = scene.path;
            Assert.That(EditorSceneManager.CloseScene(scene, true), Is.True);
            SessionState.EraseString(SessionKey);
            var unavailable = (Map)StudioTools.Run(new Map { ["action"] = "inspect" });
            Assert.That(((Map[])unavailable["checks"])[0]["conflict"], Is.Not.Empty);
            scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
            var receipt = (Map)StudioTools.Run(new Map { ["action"] = "inspect" });
            Assert.That(receipt["reviewId"], Is.EqualTo(review.reviewId));
            Assert.That(receipt["state"], Is.EqualTo("accepted"));
            foreach (var check in (Map[])receipt["checks"])
            {
                Assert.That(check["conflict"], Is.Empty, MiniJSON.Serialize(check));
                Assert.That(check["current"], Is.EqualTo(check["proposed"]));
            }
            dock = StudioReview.Resolve(review.Choice.moves[0].globalId);
            socket = StudioReview.Resolve(review.Choice.moves[1].globalId).transform;
            var request = new Map { ["action"] = "revert", ["reviewId"] = review.reviewId, ["confirm"] = true };
            socket.localPosition = Vector3.right * 5;
            Assert.That(((Map)StudioTools.Run(request)).ContainsKey("error"), Is.True);
            Assert.That(dock.transform.localPosition.x, Is.EqualTo(1));
            Assert.That(File.ReadAllText(source.path), Is.EqualTo(source.after));
            socket.localPosition = Vector3.right * 3;
            request["expectedRevision"] = receipt["revision"];
            var reverted = (Map)StudioTools.Run(request);
            Assert.That(reverted.ContainsKey("error"), Is.False, MiniJSON.Serialize(reverted));
            Assert.That(dock.transform.localPosition, Is.EqualTo(Vector3.zero));
            Assert.That(dock.transform.localScale, Is.EqualTo(Vector3.one * 2));
            Assert.That(Array.Exists(scene.GetRootGameObjects(), go => go.name == "Designer title"), Is.True);
            Assert.That(new SerializedObject(socket).FindProperty("m_LocalPosition.x").prefabOverride, Is.False);
            Assert.That(File.ReadAllText(source.path), Is.EqualTo(source.before));
        }

        [Test]
        public void ReceiptRetriesOnlyTheRenameAndPreservesConcurrentEdits()
        {
            string path = StudioStore.Location;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + ".staged";
            try
            {
                File.WriteAllText(path, "old");
                File.WriteAllText(temp, "new");
                int attempts = 0;
                StudioStore.Publish(temp, path, "old", (from, to, backup) =>
                {
                    if (++attempts == 1) throw new IOException("busy");
                    File.Replace(from, to, backup);
                });
                Assert.That(attempts, Is.GreaterThanOrEqualTo(2));
                Assert.That(File.ReadAllText(path), Is.EqualTo("new"));
                File.WriteAllText(temp, "next");
                Assert.Throws<IOException>(() => StudioStore.Publish(temp, path, "new", (from, to, backup) =>
                {
                    File.WriteAllText(to, "other");
                    throw new IOException("busy");
                }));
                Assert.That(File.ReadAllText(path), Is.EqualTo("other"));
            }
            finally
            {
                File.Delete(temp);
                File.Delete(path);
            }
        }

        [Test]
        public void InterruptedReceiptRequiresManualRecoveryAndConfirmedClose()
        {
            var review = Prepare();
            review.state = "applying";
            review.Store("applying");
            dock.transform.localPosition = Vector3.right;
            var receipt = (Map)StudioTools.Run(new Map { ["action"] = "inspect" });
            Assert.That(receipt["recoveryRequired"], Is.True);
            var request = new Map { ["reviewId"] = review.reviewId, ["confirm"] = true };
            foreach (var action in new[] { "accept", "revert", "reject", "select", "prepare" })
            {
                request["action"] = action;
                Assert.That(((Map)StudioTools.Run(request)).ContainsKey("error"), Is.True);
            }
            Assert.That(dock.transform.localPosition, Is.EqualTo(Vector3.right));
            Assert.That(ramp.transform.localPosition, Is.EqualTo(Vector3.zero));
            request["action"] = "close";
            request["confirm"] = false;
            Assert.That(((Map)StudioTools.Run(request)).ContainsKey("error"), Is.True);
            Assert.That(StudioReview.Current.Interrupted, Is.True);
            request["confirm"] = true;
            StudioTools.Run(request);
            Assert.That(StudioReview.Current, Is.Null);
        }

        [Test]
        public void NamedReviewHandoffTracksOriginsAndFiltersAcrossClosure()
        {
            var prepare = new Map {
                ["action"] = "prepare", ["title"] = "Ferry landing", ["actor"] = "Planner",
                ["alternatives"] = new[] { Option("Wide", 1) }
            };
            var receipt = (Map)StudioTools.Run(prepare);
            string id = (string)receipt["reviewId"];
            var inspect = (Map)StudioTools.Run(new Map { ["action"] = "inspect" });
            Assert.That(inspect["title"], Is.EqualTo("Ferry landing"));
            string cursor = (string)inspect["cursor"];
            Assert.That(cursor, Is.EqualTo(StudioStore.History("")["cursor"]));

            var window = ScriptableObject.CreateInstance<StudioWindow>();
            try
            {
                Assert.That(window.Command("lock", "target", Id(dock)), Is.True);
                Assert.That(window.Command("unlock", "target", Id(dock)), Is.True);
            }
            finally { UnityEngine.Object.DestroyImmediate(window); }
            var accept = new Map { ["action"] = "accept", ["reviewId"] = id, ["actor"] = "QA", ["confirm"] = true };
            Assert.That(((Map)StudioTools.Run(accept))["state"], Is.EqualTo("accepted"));
            Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
            StudioStore.Load(out var entries);
            Assert.That(entries[1].origin, Is.EqualTo("window"));
            Assert.That(entries[1].actor, Is.Null.Or.Empty);
            Assert.That(entries[1].target, Is.EqualTo(Id(dock)));
            Assert.That(entries[1].locks, Is.EqualTo(1));
            Assert.That(StudioWindow.Matches(entries[1], "FERRY"), Is.True);
            Assert.That(StudioWindow.Matches(entries[1], "Planner"), Is.False);
            Assert.That(entries[5].origin, Is.EqualTo("sceneSave"));
            Assert.That(entries[5].actor, Is.Null.Or.Empty);
            Assert.That(entries[5].target, Is.EqualTo(scene.path));

            var query = new Map { ["action"] = "history", ["cursor"] = cursor, ["actor"] = "QA",
                ["reviewId"] = id, ["title"] = "Ferry landing" };
            var result = (Map)StudioTools.Run(query);
            Assert.That(result["scanned"], Is.EqualTo(5));
            var events = (object[])result["events"];
            Assert.That(events, Has.Length.EqualTo(2));
            Assert.That(((Map)events[0])["action"], Is.EqualTo("applying"));
            Assert.That(((Map)events[1])["origin"], Is.EqualTo("tool"));
            Assert.That(((Map)events[1])["transforms"], Is.EqualTo(2));
            Assert.That(((Dictionary<string, int>)result["actionCounts"])["accept"], Is.EqualTo(1));
            Assert.That(result["cursor"], Is.EqualTo(entries[5].cursor));

            StudioTools.Run(new Map { ["action"] = "close", ["reviewId"] = id, ["confirm"] = true });
            Assert.That(StudioReview.Current, Is.Null);
            StudioTools.Run(prepare);
            query["cursor"] = result["cursor"];
            query["actor"] = "Planner";
            var filtered = (Map)StudioTools.Run(query);
            Assert.That(filtered["events"], Is.Empty);
            Assert.That(filtered["cursor"], Is.EqualTo(StudioStore.History("")["cursor"]));
            Assert.That(StudioStore.History("", id)["events"], Has.Length.EqualTo(7));
            Assert.That(StudioStore.History("", title: "other")["events"], Is.Empty);
        }

        [Test]
        public void InvalidLabelsDoNotAdvanceReceiptOrApplyEdits()
        {
            var prepare = new Map { ["action"] = "prepare", ["title"] = "Two\nlines",
                ["alternatives"] = new[] { Option("Wide", 1) } };
            Assert.That(((Map)StudioTools.Run(prepare)).ContainsKey("error"), Is.True);
            Assert.That(StudioReview.Current, Is.Null);
            var review = Prepare();
            review.Store();
            var accept = new Map { ["action"] = "accept", ["reviewId"] = review.reviewId,
                ["actor"] = new string('a', 49), ["confirm"] = true };
            Assert.That(((Map)StudioTools.Run(accept)).ContainsKey("error"), Is.True);
            Assert.That(StudioReview.Current.revision, Is.EqualTo(review.revision));
            Assert.That(dock.transform.localPosition, Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void SecondClientCannotAcceptStaleSelectionAndHistoryReportsExpiredCursors()
        {
            var review = Prepare();
            review.Store();
            string cursor = (string)StudioStore.History("")["cursor"];
            var request = new Map { ["action"] = "select", ["reviewId"] = review.reviewId,
                ["alternative"] = "Narrow", ["expectedRevision"] = review.revision };
            StudioTools.Run(request);
            request["action"] = "accept";
            request["confirm"] = true;
            Assert.That(((Map)StudioTools.Run(request)).ContainsKey("error"), Is.True);
            Assert.That(dock.transform.localPosition, Is.EqualTo(Vector3.zero));
            Assert.That(((object[])StudioStore.History(cursor)["events"]).Length, Is.EqualTo(1));
            var current = StudioReview.Current;
            for (int i = 0; i < StudioStore.Limit; i++) current.Store("select");
            var history = (Map)StudioTools.Run(new Map { ["action"] = "history", ["cursor"] = cursor });
            Assert.That(history["cursorExpired"], Is.True);
            Assert.That(((object[])history["events"]).Length, Is.EqualTo(StudioStore.Limit));
            Assert.That(StudioStore.History((string)history["cursor"])["events"], Is.Empty);
        }

        [Test]
        public void DamagedReceiptDoesNotAllowAnotherReview()
        {
            Prepare().Store();
            File.AppendAllText(StudioStore.Location, "truncated");
            var request = new Map { ["action"] = "prepare", ["alternatives"] = new[] { Option("New", 4) } };
            Assert.That(((Map)StudioTools.Run(request)).ContainsKey("error"), Is.True);
            Assert.That(File.ReadAllText(StudioStore.Location), Does.EndWith("truncated"));
        }

        [Test]
        public void PrefabInstanceRevertPreservesUnrelatedOverrideAndRestoresPositionInheritance()
        {
            var template = new GameObject("DockModule");
            var child = new GameObject("Socket");
            child.transform.SetParent(template.transform, false);
            var prefab = PrefabUtility.SaveAsPrefabAsset(template, folder + "/Module.prefab");
            UnityEngine.Object.DestroyImmediate(template);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
            var socket = instance.transform.GetChild(0);
            socket.localScale = Vector3.one * 2;
            PrefabUtility.RecordPrefabInstancePropertyModifications(socket);
            Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
            string axis = "m_LocalPosition.x";
            Assert.That(new SerializedObject(socket).FindProperty(axis).prefabOverride, Is.False);
            var variant = new Dictionary<string, object> { { "name", "Move socket" }, { "changes", new[] { Move(socket.gameObject, 3) } } };
            var review = StudioTools.Prepare(new Dictionary<string, object> { { "alternatives", new[] { variant } } });
            review.Apply(false);
            Assert.That(new SerializedObject(socket).FindProperty(axis).prefabOverride, Is.True);
            review.Apply(true);
            Assert.That(new SerializedObject(socket).FindProperty(axis).prefabOverride, Is.False);
            Assert.That(socket.localScale, Is.EqualTo(Vector3.one * 2));
            Assert.That(new SerializedObject(socket).FindProperty("m_LocalScale.x").prefabOverride, Is.True);
        }

        [Test]
        public void SourceWriteRetainsBomAndLineEndingsAndRejectsChangedBytes()
        {
            string path = folder + "/Receipt.cs";
            var encoding = new System.Text.UTF8Encoding(true);
            var original = "// old\r\n";
            File.WriteAllText(path, original, encoding);
            try
            {
                var source = new StudioSource { path = path, guid = AssetDatabase.AssetPathToGUID(path), bom = true };
                source.Write(original, "// new\r\n");
                Assert.That(source.Read(out bool bom), Is.EqualTo("// new\r\n"));
                Assert.That(bom, Is.True);
                File.WriteAllText(path, "// manual\n", encoding);
                Assert.Throws<ArgumentException>(() => source.Write("// new\r\n", original));
                Assert.That(File.ReadAllText(path), Is.EqualTo("// manual\n"));
            }
            finally { File.Delete(path); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SourceCleanupFailureStillCommitsTheWholeGroup(bool reverse)
        {
            CreateSourceFolder();
            var review = Prepare();
            var source = AddSource(review, "Clearance");
            if (reverse) review.Apply(false);
            string backup = null;
            UnityEngine.TestTools.LogAssert.Expect(LogType.Warning,
                new System.Text.RegularExpressions.Regex("^Studio retained temporary file "));
            review.Apply(reverse, file =>
            {
                backup = file;
                throw new UnauthorizedAccessException("simulated sharing failure");
            });
            Assert.That(backup, Is.Not.Null);
            Assert.That(File.ReadAllText(backup), Is.EqualTo(reverse ? source.after : source.before));
            Assert.That(File.ReadAllText(source.path), Is.EqualTo(reverse ? source.before : source.after));
            Assert.That(dock.transform.localPosition.x, Is.EqualTo(reverse ? 0 : 1));
            Assert.That(StudioReview.Current.state, Is.EqualTo(reverse ? "reverted" : "accepted"));
            File.Delete(backup);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DisplacedReadFailureRestoresCurrentAndEarlierSourceAndScene(bool reverse)
        {
            CreateSourceFolder();
            var review = Prepare();
            var first = AddSource(review, "First");
            var second = AddSource(review, "Second");
            if (reverse) review.Apply(false);
            review.Store();
            int reads = 0;
            Assert.Throws<IOException>(() => review.Apply(reverse, readDisplaced: backup =>
            {
                if (++reads == 2) throw new IOException("simulated transient read failure");
                return File.ReadAllBytes(backup);
            }));
            Assert.That(reads, Is.EqualTo(2));
            foreach (var source in new[] { first, second })
                Assert.That(File.ReadAllText(source.path), Is.EqualTo(reverse ? source.after : source.before));
            Assert.That(dock.transform.localPosition.x, Is.EqualTo(reverse ? 1 : 0));
            Assert.That(ramp.transform.localPosition.x, Is.EqualTo(reverse ? 2 : 0));
            Assert.That(StudioReview.Current.state, Is.EqualTo(reverse ? "accepted" : "pending"));
            Assert.That(Directory.GetFiles(streamingFixture, "*~"), Is.Empty);
            review.Apply(reverse);
            Assert.That(dock.transform.localPosition.x, Is.EqualTo(reverse ? 0 : 1));
        }

        [Test]
        public void ConflictDuringReplacementRetainsBothConcurrentEdits()
        {
            CreateSourceFolder();
            var review = Prepare();
            var source = AddSource(review, "Concurrent");
            string backup = null;
            var encoding = new System.Text.UTF8Encoding(false);
            Assert.Throws<IOException>(() => review.Apply(false, readDisplaced: displaced =>
            {
                backup = displaced;
                // Simulate the captured original and destination changing on opposite sides of the swap.
                File.WriteAllText(displaced, "// first manual edit", encoding);
                File.WriteAllText(source.path, "// latest manual edit", encoding);
                return File.ReadAllBytes(displaced);
            }));
            Assert.That(File.ReadAllText(source.path), Is.EqualTo("// latest manual edit"));
            Assert.That(File.ReadAllText(backup), Is.EqualTo("// first manual edit"));
            Assert.That(dock.transform.localPosition.x, Is.Zero);
            Assert.That(review.Interrupted, Is.True);
            Assert.That(StudioReview.Current.Interrupted, Is.True);
            File.Delete(backup);
        }

        private StudioSource AddSource(StudioReview review, string name)
        {
            string path = streamingFixture + "/" + name + ".cs";
            string original = "// original " + name;
            File.WriteAllText(path, original, new System.Text.UTF8Encoding(false));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var source = new StudioSource { path = path, guid = AssetDatabase.AssetPathToGUID(path),
                before = original, after = "// changed " + name };
            var sources = new List<StudioSource>(review.Choice.sources) { source };
            review.Choice.sources = sources.ToArray();
            return source;
        }

        [Test]
        public void LockOrPropertyConflictBlocksEntireGroupInBothDirections()
        {
            var review = Prepare();
            review.locks.Add(Id(ramp));
            Assert.Throws<ArgumentException>(() => review.Apply(false));
            Assert.That(dock.transform.localPosition.x, Is.Zero);
            review.locks.Clear();
            ramp.transform.localPosition = Vector3.up;
            Assert.Throws<ArgumentException>(() => review.Apply(false));
            Assert.That(dock.transform.localPosition.x, Is.Zero);
            ramp.transform.localPosition = Vector3.zero;
            review.Apply(false);
            ramp.transform.localPosition = Vector3.up;
            Assert.Throws<ArgumentException>(() => review.Apply(true));
            Assert.That(dock.transform.localPosition.x, Is.EqualTo(1));
            Assert.That(ramp.transform.localPosition, Is.EqualTo(Vector3.up));
        }
    }
}
