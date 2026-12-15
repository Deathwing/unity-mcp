#if UNITY_EDITOR && UNITY_MCP_HAS_UGUI
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class DesignSyncTests
    {
        GameObject canvas;
        Map target;

        [SetUp]
        public void SetUp()
        {
            canvas = new GameObject("Design Canvas", typeof(RectTransform), typeof(Canvas));
            target = D(("instanceId", ToolRegistry.GetObjectId(canvas)));
        }

        [TearDown]
        public void TearDown()
        {
            if (canvas) Object.DestroyImmediate(canvas);
        }

        static Map Design(int x = 20, string label = "Continue", string fill = "#203060")
        {
            return D(("layers", L(
                D(("key", "Menu"), ("kind", "frame"), ("x", 10), ("y", 20), ("width", 500), ("height", 320)),
                D(("key", "42:1"), ("parent", "Menu"), ("name", "Continue"), ("kind", "button"),
                    ("x", x), ("y", 40), ("width", 240), ("height", 64), ("color", fill)),
                D(("key", "Title"), ("parent", "42:1"), ("kind", "text"), ("text", label), ("fontSize", 22),
                    ("x", 0), ("y", 0), ("width", 240), ("height", 64), ("color", "#FFFFFF"))
            )));
        }

        Map Call(Map design, Map previous = null, string hash = null)
        {
            var args = D(("action", hash == null ? "preview" : "apply"), ("target", target), ("design", design));
            if (previous != null) args["previous"] = previous;
            if (hash != null) args["expectedPlanHash"] = hash;
            return (Map)ToolRegistry.Execute("design_sync", args);
        }

        Map Import(Map design, Map previous = null)
        {
            var preview = Call(design, previous);
            AssertOk(preview);
            Assert.AreEqual(true, preview["canApply"], MiniJSON.Serialize(preview));
            var result = Call(design, previous, (string)preview["planHash"]);
            AssertOk(result);
            return result;
        }

        [Test]
        public void RefusesPreviewScenesBeforePlanningAnyWrites()
        {
            var preview = EditorSceneManager.NewPreviewScene();
            try
            {
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(canvas, preview);
                AssertError(Call(Design()), "INVALID_ARGS");
                Assert.AreEqual(0, canvas.transform.childCount);
            }
            finally { EditorSceneManager.ClosePreviewScene(preview); }
        }

        [Test]
        public void PreviewIsReadOnlyAndReapplyingIsANoOp()
        {
            var design = Design();
            Assert.AreEqual(3, Call(design)["create"]);
            Assert.AreEqual(0, canvas.transform.childCount);
            AssertError(Call(design, null, "wrong"), "STALE_DESIGN_PLAN");
            Assert.AreEqual(0, canvas.transform.childCount);
            Import(design);
            var button = canvas.GetComponentInChildren<Button>();
            var rt = button.GetComponent<RectTransform>();
            Assert.AreEqual(new Vector2(20, -40), rt.anchoredPosition);
            Assert.AreEqual(new Vector2(240, 64), rt.sizeDelta);
            Assert.AreSame(button.GetComponent<Image>(), button.targetGraphic);
            Assert.IsFalse(button.GetComponentInChildren<Text>().raycastTarget);
            Assert.AreEqual(3, Import(design)["unchanged"]);
            Assert.AreEqual(1, canvas.GetComponentsInChildren<Button>().Length);
            Assert.AreSame(button, canvas.GetComponentInChildren<Button>());
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            Assert.AreEqual(0, canvas.transform.childCount, "No extra undo entry for an identical import");
        }

        [Test]
        public void MovePreservesTranslationListenerNavigationAndUnrelatedPositionEdit()
        {
            var first = Design();
            Import(first);
            var button = canvas.GetComponentInChildren<Button>();
            var title = button.GetComponentInChildren<Text>();
            title.text = "Abenteuer fortsetzen";
            var rt = button.GetComponent<RectTransform>();
            rt.anchoredPosition = new Vector2(20, -75);
            button.navigation = new Navigation { mode = Navigation.Mode.Explicit, selectOnUp = button };
            UnityEventTools.AddBoolPersistentListener(button.onClick, title.gameObject.SetActive, false);
            button.onClick.SetPersistentListenerState(0, UnityEventCallState.EditorAndRuntime);
            int runtimeCalls = 0;
            button.onClick.AddListener(() => runtimeCalls++);

            var revised = Design(130, fill: "#3366CC");
            var result = Import(revised, first);
            Assert.AreEqual(1, result["update"]);
            Assert.AreEqual(new Vector2(130, -75), rt.anchoredPosition);
            Assert.AreEqual("3366CCFF", ColorUtility.ToHtmlStringRGBA(button.image.color));
            Assert.AreEqual("Abenteuer fortsetzen", title.text);
            Assert.AreEqual(3, Import(revised, revised)["unchanged"]);
            Assert.AreSame(button, button.navigation.selectOnUp);
            Assert.AreSame(title.gameObject, button.onClick.GetPersistentTarget(0));
            Assert.AreEqual(0, runtimeCalls);
            button.OnPointerClick(new PointerEventData(null) { button = PointerEventData.InputButton.Left });
            Assert.AreEqual(1, runtimeCalls);
            Assert.IsFalse(title.gameObject.activeSelf);
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            Assert.AreEqual(new Vector2(20, -75), rt.anchoredPosition);
            Assert.AreEqual("203060FF", ColorUtility.ToHtmlStringRGBA(button.image.color));
        }

        [Test]
        public void RevisedMenuKeepsFocusAndTracedClickAtTwoCanvasSizes()
        {
            canvas.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            var area = (RectTransform)canvas.transform;
            var initial = Design();
            Import(initial);
            var button = canvas.GetComponentInChildren<Button>();
            var caption = button.GetComponentInChildren<Text>();
            caption.text = "Abenteuer fortsetzen";
            UnityEventTools.AddBoolPersistentListener(button.onClick, caption.gameObject.SetActive, false);
            button.onClick.SetPersistentListenerState(0, UnityEventCallState.EditorAndRuntime);

            // Keep selection local without installing a second active EventSystem in the test scene.
            var input = new GameObject("Design focus");
            input.transform.SetParent(area, false);
            input.SetActive(false);
            var events = input.AddComponent<EventSystem>();
            events.SetSelectedGameObject(button.gameObject, new BaseEventData(events));
            Import(Design(120), initial);
            var query = Exec("scene_query", ("rootId", ToolRegistry.GetObjectId(canvas)), ("components", L(
                D(("type", "UnityEngine.UI.Button"), ("fields", L("m_Interactable"))),
                D(("type", "UnityEngine.RectTransform"), ("fields", L("m_SizeDelta"))))));
            AssertOk(query);
            Assert.AreEqual(true, query["complete"], MiniJSON.Serialize(query));
            Assert.AreEqual(1, query["matched"]);
            var row = (Map)((List<object>)query["rows"])[0];
            Assert.AreEqual(ToolRegistry.GetObjectId(events.currentSelectedGameObject), row["instanceId"]);
            var trace = Exec("trace_control", ("target", D(("instanceId", row["instanceId"]))));
            AssertOk(trace);
            Assert.AreEqual(1, trace["listenerCount"]);
            var listener = (Map)((List<object>)trace["listeners"])[0];
            Assert.AreEqual("SetActive", listener["method"]);
            Assert.AreEqual(ToolRegistry.GetObjectId(caption.gameObject), ((Map)listener["target"])["instanceId"]);

            foreach (var size in new[] { new Vector2(1280, 720), new Vector2(1024, 768) })
            {
                area.sizeDelta = size;
                area.ForceUpdateRectTransforms();
                var bounds = RectTransformUtility.CalculateRelativeRectTransformBounds(area, caption.rectTransform);
                Assert.IsTrue(area.rect.Contains((Vector2)bounds.min));
                Assert.IsTrue(area.rect.Contains((Vector2)bounds.max));
                Assert.AreEqual("Abenteuer fortsetzen", caption.text);
                Assert.Greater(caption.preferredHeight, 0f);
                Assert.LessOrEqual(caption.preferredHeight, caption.rectTransform.rect.height);
                ExecuteEvents.Execute(events.currentSelectedGameObject, new PointerEventData(events)
                    { button = PointerEventData.InputButton.Left }, ExecuteEvents.pointerClickHandler);
                Assert.IsFalse(caption.gameObject.activeSelf);
                caption.gameObject.SetActive(true);
            }
        }

        [Test]
        public void StretchRevisionKeepsTranslationAndClickAcrossWidthsAndRejectsCompetingAnchors()
        {
            canvas.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            var area = (RectTransform)canvas.transform;
            var original = Design();
            Import(original);
            var button = canvas.GetComponentInChildren<Button>();
            var text = button.GetComponentInChildren<Text>();
            const string translation = "Das zuletzt gespeicherte Abenteuer fortsetzen";
            text.text = translation;
            int calls = 0;
            button.onClick.AddListener(() => calls++);
            var revised = Design();
            var rows = (List<object>)revised["layers"];
            foreach (Map row in rows) row["anchors"] = L(0, 0, 1, 0);
            ((Map)rows[0])["x"] = 0;
            ((Map)rows[1])["width"] = 460;
            ((Map)rows[2])["width"] = 460;
            Import(revised, original);
            foreach (int width in new[] { 400, 900 })
            {
                area.sizeDelta = new Vector2(width, 480);
                area.ForceUpdateRectTransforms();
                Assert.AreEqual(width - 40, text.rectTransform.rect.width);
                Assert.AreEqual(translation, text.text);
                Assert.Greater(text.preferredHeight, 0);
                Assert.LessOrEqual(text.preferredHeight, text.rectTransform.rect.height);
                Assert.AreEqual(3, Import(revised, revised)["unchanged"]);
                button.onClick.Invoke();
            }
            Assert.AreEqual(2, calls);
            button.image.rectTransform.anchorMax = new Vector2(.8f, 1);
            Assert.AreEqual(false, Call(original, revised)["canApply"]);
            Assert.AreEqual(3, Import(revised, revised)["unchanged"]);
            Assert.AreEqual(.8f, button.image.rectTransform.anchorMax.x);
            button.image.rectTransform.anchorMax = Vector2.one;
            button.image.rectTransform.anchoredPosition += Vector2.right;
            Assert.AreEqual(false, Call(original, revised)["canApply"]);
        }

        [Test]
        public void PlainArtworkStackRejectsReorderingAndInsertionButAllowsAppending()
        {
            Map Stack(params string[] keys)
            {
                var rows = new List<object> { D(("key", "psd"), ("kind", "frame"), ("name", "PSD"),
                    ("x", 0), ("y", 0), ("width", 100), ("height", 100)) };
                foreach (string key in keys)
                    rows.Add(D(("key", key), ("parent", "psd"), ("kind", "image"), ("color", "#FFFFFF"),
                        ("x", 0), ("y", 0), ("width", 100), ("height", 100)));
                return D(("layers", rows));
            }
            var first = Stack("Back", "Front");
            Import(first);
            foreach (var revised in new[] { Stack("Front", "Back"), Stack("Back", "Middle", "Front") })
            {
                var preview = Call(revised, first);
                Assert.AreEqual(false, preview["canApply"]);
                var order = (Map)((List<object>)preview["conflicts"])[0];
                Assert.AreEqual("siblingOrder", order["field"]);
                AssertError(Call(revised, first, "blocked"), "DESIGN_CONFLICT");
            }
            var group = canvas.transform.Find("PSD");
            Assert.AreEqual(2, group.childCount);
            var appended = Stack("Back", "Front", "Overlay");
            var hash = (string)Call(appended, first)["planHash"];
            group.GetChild(0).SetAsLastSibling();
            AssertError(Call(appended, first, hash), "DESIGN_CONFLICT");
            group.GetChild(0).SetAsLastSibling();
            Assert.AreEqual(1, Import(appended, first)["create"]);
            Assert.AreEqual("Overlay", group.GetChild(2).name);
        }

        static Map DynamicMenu(int spacing = 8)
        {
            Map Flow(string direction) => D(("direction", direction), ("padding", L(6, 4, 6, 4)),
                ("spacing", spacing), ("alignment", L("MIN", "CENTER")));
            return D(("layers", L(
                D(("key", "Menu"), ("kind", "frame"), ("x", 0), ("y", 0), ("width", 500), ("height", 48),
                    ("anchors", L(0, 0, 1, 0)), ("sizing", L("fixed", "hug")), ("flow", Flow("column"))),
                D(("key", "Bar"), ("kind", "frame"), ("parent", "Menu"), ("x", 6), ("y", 4), ("width", 488),
                    ("height", 40), ("sizing", L("fill", "hug")), ("flow", Flow("row"))),
                D(("key", "Caption"), ("kind", "text"), ("parent", "Bar"), ("text", "Go"), ("fontSize", 18),
                    ("color", "#FFFFFF"), ("x", 6), ("y", 4), ("width", 24), ("height", 32), ("sizing", L("hug", "hug"))),
                D(("key", "Action"), ("kind", "button"), ("parent", "Bar"), ("x", 38), ("y", 4), ("width", 444),
                    ("height", 32), ("color", "#FFFFFF"), ("sizing", L("fill", "fixed")))
            )));
        }

        [Test]
        public void NativeFlowReactsToTranslationsAndCanvasResizeWithoutResync()
        {
            canvas.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            var area = (RectTransform)canvas.transform;
            area.sizeDelta = new Vector2(640, 480);
            var design = DynamicMenu();
            Import(design);
            var menu = canvas.GetComponentInChildren<ContentSizeFitter>();
            var root = (RectTransform)menu.transform;
            var caption = canvas.GetComponentInChildren<Text>();
            var action = (RectTransform)canvas.GetComponentInChildren<Button>().transform;
            LayoutRebuilder.ForceRebuildLayoutImmediate(root);
            float left = action.anchoredPosition.x;
            Assert.AreEqual(48, root.rect.height, .1f);
            caption.text = "Abenteuer fortsetzen\nmit diesem Spielstand";
            LayoutRebuilder.ForceRebuildLayoutImmediate(root);
            Assert.Greater(action.anchoredPosition.x, left);
            Assert.Greater(root.rect.height, 48);
            float width = action.rect.width;
            area.sizeDelta += new Vector2(200, 0);
            LayoutRebuilder.ForceRebuildLayoutImmediate(root);
            Assert.AreEqual(width + 200, action.rect.width, .1f);
            Assert.AreEqual(4, Import(design, design)["unchanged"]);
            var revised = DynamicMenu(16);
            Assert.AreEqual(2, Import(revised, design)["update"]);
            LayoutRebuilder.ForceRebuildLayoutImmediate(root);
            Assert.AreEqual(width + 192, action.rect.width, .1f);
            Assert.IsTrue(caption.text.StartsWith("Abenteuer"));
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            Assert.AreEqual(8, canvas.GetComponentInChildren<HorizontalLayoutGroup>().spacing);
        }

        [Test]
        public void HuggingAxisStillChecksCompetingPositionAndAnchorChanges()
        {
            var first = DynamicMenu();
            Import(first);
            var menu = (RectTransform)canvas.transform.Find("Menu");
            menu.anchoredPosition += Vector2.up;
            var next = DynamicMenu();
            ((Map)((List<object>)next["layers"])[0])["anchors"] = L(0, 1, 1, 1);
            var preview = Call(next, first);
            Assert.AreEqual(false, preview["canApply"]);
            Assert.AreEqual("yAxis", ((Map)((List<object>)preview["conflicts"])[0])["field"]);
        }

        [Test]
        public void PreservedFillCannotCombineWithAnIncomingHug()
        {
            var first = DynamicMenu();
            var rows = (List<object>)first["layers"];
            ((Map)rows[3])["sizing"] = L("fixed", "fixed");
            Import(first);
            var item = canvas.GetComponentInChildren<Button>().GetComponent<LayoutElement>();
            item.minWidth = item.preferredWidth = 0;
            item.flexibleWidth = 1;
            var next = DynamicMenu();
            rows = (List<object>)next["layers"];
            ((Map)rows[1])["sizing"] = L("hug", "hug");
            ((Map)rows[3])["sizing"] = L("fixed", "fixed");
            var preview = Call(next, first);
            Assert.AreEqual(false, preview["canApply"]);
            Assert.AreEqual("sizing", ((Map)((List<object>)preview["conflicts"])[0])["field"]);
        }

        [Test]
        public void NativeFlowProtectsSiblingsDriversAndLocalSpacing()
        {
            var first = DynamicMenu();
            var next = DynamicMenu(13);
            var altered = DynamicMenu();
            var rows = (List<object>)altered["layers"];
            ((Map)((Map)rows[1])["flow"])["direction"] = "column";
            AssertError(Call(altered, null, (string)Call(first)["planHash"]), "STALE_DESIGN_PLAN");
            ((Map)rows[3])["sizing"] = L("fill", "fill");
            AssertError(Call(altered), "INVALID_ARGS");
            Import(first);
            var group = canvas.GetComponentInChildren<HorizontalLayoutGroup>();
            group.spacing = 12;
            Assert.AreEqual(false, Call(next, first)["canApply"]);
            Assert.AreEqual(4, Import(first, first)["unchanged"]);
            group.childForceExpandWidth = true;
            AssertError(Call(first, first), "INVALID_ARGS");
            group.childForceExpandWidth = false;
            var extra = new GameObject("Local", typeof(RectTransform));
            extra.transform.SetParent(group.transform, false);
            AssertError(Call(first, first), "INVALID_ARGS");
            Object.DestroyImmediate(extra);
            group.transform.GetChild(0).SetAsLastSibling();
            AssertError(Call(first, first), "INVALID_ARGS");
        }

        static Map RasterArgs(string folder)
        {
            var pixels = new byte[] {
                255, 0, 0, 255, 0, 255, 0, 128, 0, 0, 255, 0,
                1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12
            };
            var layers = L(
                D(("key", "psd"), ("kind", "frame"), ("x", 0), ("y", 0), ("width", 32), ("height", 32)),
                D(("key", "14"), ("parent", "psd"), ("kind", "button"), ("color", "#FFFFFF80"),
                    ("x", 2), ("y", 3), ("width", 3), ("height", 2)),
                D(("key", "11"), ("parent", "psd"), ("kind", "image"), ("color", "#FFFFFFFF"),
                    ("x", 5), ("y", 3), ("width", 1), ("height", 1)));
            var rasters = L(
                D(("key", "14"), ("rgbaBase64", System.Convert.ToBase64String(pixels))),
                D(("key", "11"), ("rgbaBase64", "/////w==")));
            return D(("action", "preview_sprites"), ("spriteFolder", folder), ("design", D(("layers", layers), ("rasters", rasters))));
        }

        static Map Sprites(Map args) => (Map)ToolRegistry.Execute("design_sync", args);
        static Map Raster(Map args, int index = 0) => (Map)((List<object>)((Map)args["design"])["rasters"])[index];

        [Test]
        public void SpriteImportRejectsUnsafeFoldersAndMalformedOrUnusedPixels()
        {
            foreach (var folder in new[] { "../Assets", "Assets/../Assets", "Packages", "Assets//Foo" })
                AssertError(Sprites(RasterArgs(folder)), "INVALID_ARGS");
            var args = RasterArgs("Assets");
            Raster(args)["rgbaBase64"] = "AAAA";
            AssertError(Sprites(args), "INVALID_ARGS");
            args = RasterArgs("Assets");
            Raster(args, 1)["key"] = "14";
            AssertError(Sprites(args), "INVALID_ARGS");
            args = RasterArgs("Assets");
            Raster(args)["key"] = "missing";
            AssertError(Sprites(args), "INVALID_ARGS");
            args = RasterArgs("Assets");
            Raster(args)["path"] = "Assets/DoNotWrite.png";
            AssertError(Sprites(args), "INVALID_ARGS");
            args = RasterArgs("Assets");
            args["target"] = target;
            AssertError(Sprites(args), "INVALID_ARGS");
        }

        [Test, Category(TestCategories.WritesProjectAssets)]
        public void ReviewedSpritesRoundTripPixelsAndBindOnlyAfterSeparateSceneApproval()
        {
            string name = "DesignRaster_" + System.Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", name);
            string folder = "Assets/" + name;
            var args = RasterArgs(folder);
            Map applied = null;
            var png = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            try
            {
                var preview = Sprites(args);
                AssertOk(preview);
                var outputs = (List<Map>)((Map)preview["plan"])["outputs"];
                Assert.AreEqual(2, outputs.Count);
                string path = (string)outputs[0]["path"];
                Assert.IsTrue(path.StartsWith(folder + "/PSD_"));
                Assert.AreEqual(preview["planHash"], Sprites(args)["planHash"]);
                args["action"] = "apply_sprites";
                AssertError(Sprites(args), "STALE_PLAN");
                args["expectedPlanHash"] = preview["planHash"];
                Raster(args, 1)["rgbaBase64"] = "AAAA/w==";
                AssertError(Sprites(args), "STALE_PLAN");
                Raster(args, 1)["rgbaBase64"] = "/////w==";
                args["dryRun"] = true;
                Assert.AreEqual(false, Sprites(args)["applied"]);
                Assert.IsFalse(File.Exists(path));
                args.Remove("dryRun");
                applied = Sprites(args);
                AssertOk(applied);
                Assert.AreEqual(true, applied["applied"]);
                Assert.AreEqual(0, canvas.transform.childCount);
                var hashes = (Map)applied["sha256"];
                Assert.AreEqual(outputs[0]["sha256"], hashes[path]);
                Assert.AreEqual(64, ((string)hashes[path + ".meta"]).Length);
                byte[] source = File.ReadAllBytes(path);
                Assert.IsTrue(png.LoadImage(source));
                Assert.AreEqual(3, png.width);
                Assert.AreEqual(2, png.height);
                var pixels = png.GetPixels32();
                Assert.AreEqual(new Color32(1, 2, 3, 4), pixels[0]);
                Assert.AreEqual(new Color32(255, 0, 0, 255), pixels[3]);
                Assert.AreEqual(new Color32(0, 255, 0, 128), pixels[4]);
                Assert.AreEqual(new Color32(0, 0, 255, 0), pixels[5]);
                AssertError(Sprites(args), "INVALID_ARGS");
                CollectionAssert.AreEqual(source, File.ReadAllBytes(path));
                var design = (Map)applied["design"];
                Assert.AreEqual(((Map)applied["spriteMap"])["14"], ((Map)((List<object>)design["layers"])[1])["sprite"]);
                Import(design);
                var image = canvas.GetComponentInChildren<Button>().image;
                Assert.AreSame(AssetDatabase.LoadAssetAtPath<Sprite>(path), image.sprite);
                Assert.AreEqual("FFFFFF80", ColorUtility.ToHtmlStringRGBA(image.color));
            }
            finally
            {
                Object.DestroyImmediate(png);
                if (applied != null && applied.TryGetValue("checkpoints", out var ids))
                    foreach (var id in ((Map)ids).Values)
                        AssetCheckpointTools.Run(D(("action", "delete"), ("checkpoint", id), ("confirm", true)));
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void SpritePreviewRejectsSceneGuidWithoutDeserializingSceneObjects()
        {
            string path = AssetDatabase.GenerateUniqueAssetPath("Assets/DesignSyncSprite.unity");
            try
            {
                // The runner may start with a dirty untitled scene. Unity disallows
                // additive creation then. Save a disposable copy with the fixture canvas.
                string original = canvas.scene.path;
                Assert.IsTrue(EditorSceneManager.SaveScene(canvas.scene, path, true));
                Assert.AreEqual(original, canvas.scene.path);
                var design = Design();
                ((Map)((List<object>)design["layers"])[1])["sprite"] = AssetDatabase.AssetPathToGUID(path) + ":1";
                AssertError(Call(design), "INVALID_ARGS");
                Assert.AreEqual(0, canvas.transform.childCount);
            }
            finally
            {
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void SpriteIdentitySelectsExactSubassetAndProtectsLocalReplacement()
        {
            string path = AssetDatabase.GenerateUniqueAssetPath("Assets/DesignSyncSheet.asset");
            try
            {
                var texture = new Texture2D(8, 8);
                AssetDatabase.CreateAsset(texture, path);
                var keys = new List<string>();
                for (int i = 0; i < 3; i++)
                {
                    var sprite = Sprite.Create(texture, new Rect(i, 0, 4, 4), Vector2.zero);
                    sprite.name = "Slice" + i;
                    AssetDatabase.AddObjectToAsset(sprite, texture);
                }
                AssetDatabase.SaveAssetIfDirty(texture);
                AssetDatabase.ImportAsset(path);
                foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
                    if (asset is Sprite)
                    {
                        Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long id));
                        keys.Add(guid + ":" + id);
                    }
                Assert.AreEqual(3, keys.Count);
                Map WithSprite(string key)
                {
                    var design = Design();
                    ((Map)((List<object>)design["layers"])[1])["sprite"] = key;
                    return design;
                }
                AssertError(Call(WithSprite(AssetDatabase.AssetPathToGUID(path) + ":1")), "INVALID_ARGS");
                AssertError(Call(WithSprite(path)), "INVALID_ARGS");
                Assert.AreEqual(0, canvas.transform.childCount);
                var first = WithSprite(keys[1]);
                Import(first);
                var image = canvas.GetComponentInChildren<Image>();
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(image.sprite, out string actual, out long fileId));
                Assert.AreEqual(keys[1], actual + ":" + fileId);
                var omitted = Call(Design(), first);
                AssertOk(omitted);
                var buttonReport = ((List<Map>)omitted["layers"])[1];
                Assert.AreEqual(keys[1], buttonReport["retainedSprite"]);
                Assert.IsFalse(((Map)buttonReport["write"]).ContainsKey("sprite"));
                Import(WithSprite(keys[0]), first);
                var local = image.sprite;
                Assert.AreEqual(false, Call(WithSprite(keys[2]), first)["canApply"]);
                Assert.AreEqual(3, Import(first, first)["unchanged"]);
                Assert.AreSame(local, image.sprite);
            }
            finally { AssetDatabase.DeleteAsset(path); }
        }

        [Test]
        public void LateTextConflictPreventsEveryWriteAndExposesThreeValues()
        {
            var first = Design();
            var revised = Design(90, "Resume");
            Import(first);
            var preview = Call(revised, first);
            var label = canvas.GetComponentInChildren<Text>();
            label.text = "Weiter";
            var blocked = Call(revised, first, (string)preview["planHash"]);
            AssertError(blocked, "DESIGN_CONFLICT");
            var conflict = (Map)((List<object>)blocked["conflicts"])[0];
            Assert.AreEqual("Title", conflict["key"]);
            Assert.AreEqual("text", conflict["field"]);
            Assert.AreEqual("Continue", conflict["previous"]);
            Assert.AreEqual("Weiter", conflict["current"]);
            Assert.AreEqual("Resume", conflict["incoming"]);
            Assert.AreEqual(false, Call(revised, first)["canApply"]);
            Assert.AreEqual(20, canvas.GetComponentInChildren<Image>().rectTransform.anchoredPosition.x);
            Assert.AreEqual("Weiter", label.text);
        }

        [Test]
        public void ChangedPreviewAndMissingOrAmbiguousChildrenAreRejected()
        {
            var first = Design();
            Import(first);
            var revised = Design(35);
            var hash = (string)Call(revised, first)["planHash"];
            var label = canvas.GetComponentInChildren<Text>();
            label.text = "Changed locally";
            AssertError(Call(revised, first, hash), "STALE_DESIGN_PLAN");
            Assert.AreEqual(false, Call(revised)["canApply"], "An omitted baseline cannot authorize overwrites");
            label.name = "Renamed";
            AssertError(Call(revised, first), "INVALID_ARGS");
            label.name = "Title";
            var duplicate = new GameObject("Title", typeof(RectTransform));
            duplicate.transform.SetParent(label.transform.parent, false);
            AssertError(Call(revised, first), "INVALID_ARGS");
            Assert.AreEqual(20, canvas.GetComponentInChildren<Image>().rectTransform.anchoredPosition.x);
        }

        [Test]
        public void RejectsUnknownFieldsInvalidNumbersAndDuplicateKeysBeforeCreation()
        {
            var design = Design();
            var rows = (List<object>)design["layers"];
            var label = (Map)rows[2];
            label["onClick"] = "Unsafe";
            AssertError(Call(design), "INVALID_ARGS");
            label.Remove("onClick");
            label["width"] = float.NaN;
            AssertError(Call(design), "INVALID_ARGS");
            label["width"] = 240;
            label["key"] = "Menu";
            AssertError(Call(design), "INVALID_ARGS");
            Assert.AreEqual(0, canvas.transform.childCount);
        }
    }
}
#endif
