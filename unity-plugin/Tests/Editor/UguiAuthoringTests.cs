// UguiAuthoringTests — manage_ugui end to end through ToolRegistry.Execute:
// canvas + EventSystem setup, DefaultControls hierarchies for every element
// type, anchor presets on real RectTransforms, layout components, and
// persistent UnityEvent listeners that fire on a real (ExecuteEvents) click.

#if UNITY_EDITOR && UNITY_MCP_HAS_UGUI

using System;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace UnityMCP.Tests
{
    public class UguiAuthoringTests
    {
        private const string Prefix = "__McpUgui";
        private readonly HashSet<GameObject> _preexisting = new HashSet<GameObject>();
        private readonly List<GameObject> _extra = new List<GameObject>();

        private static Dictionary<string, object> Exec(params (string key, object value)[] args) => PrefabAuthoringTests.Exec("manage_ugui", args);
        private static Dictionary<string, object> D(params (string key, object value)[] e) => PrefabAuthoringTests.D(e);
        private static List<object> L(params object[] items) => PrefabAuthoringTests.L(items);
        private static void AssertOk(Dictionary<string, object> r) => PrefabAuthoringTests.AssertOk(r);
        private static void AssertError(Dictionary<string, object> r, string code) => PrefabAuthoringTests.AssertError(r, code);

        private static IEnumerable<GameObject> SceneRoots() =>
            ScreenGeometry.FindAll<Transform>(true).Where(t => t.parent == null).Select(t => t.gameObject);

        [SetUp]
        public void SetUp()
        {
            _preexisting.Clear();
            foreach (var go in SceneRoots()) _preexisting.Add(go);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var go in SceneRoots().ToList())
                if (go != null && !_preexisting.Contains(go)) UnityEngine.Object.DestroyImmediate(go);
            foreach (var go in _extra) if (go != null) UnityEngine.Object.DestroyImmediate(go);
            _extra.Clear();
        }

        private static GameObject Go(Dictionary<string, object> r) =>
            ObjectRefResolver.FindByHierarchyPath((string)((Dictionary<string, object>)r["object"])["hierarchyPath"]);

        private GameObject Canvas(string name = Prefix + "Canvas")
        {
            var r = Exec(("action", "create_canvas"), ("name", name));
            AssertOk(r);
            return Go(r);
        }

        private static GameObject Element(GameObject parent, string type, params (string key, object value)[] extra)
        {
            var args = new List<(string, object)> { ("action", "create_element"), ("type", type), ("parent", ObjectRefResolver.HierarchyPath(parent)) };
            args.AddRange(extra);
            var r = Exec(args.ToArray());
            AssertOk(r);
            return Go(r);
        }

        private static void Click(GameObject go) =>
            UiHitTester.DispatchClick(null, go, new RaycastResult { gameObject = go }, Vector2.zero, PointerEventData.InputButton.Left, 1);

        // ── canvas ──

        [Test]
        public void CreateCanvas_ScalerRaycasterAndEventSystemWithMatchingModule()
        {
            var r = Exec(("action", "create_canvas"), ("name", Prefix + "Canvas"), ("referenceResolution", L(1280, 720)), ("match", 1.0), ("sortingOrder", 5.0));
            AssertOk(r);
            var go = Go(r);
            var canvas = go.GetComponent<Canvas>();
            Assert.AreEqual(RenderMode.ScreenSpaceOverlay, canvas.renderMode);
            Assert.AreEqual(5, canvas.sortingOrder);
            var scaler = go.GetComponent<CanvasScaler>();
            Assert.AreEqual(CanvasScaler.ScaleMode.ScaleWithScreenSize, scaler.uiScaleMode);
            Assert.AreEqual(new Vector2(1280, 720), scaler.referenceResolution);
            Assert.AreEqual(1f, scaler.matchWidthOrHeight);
            Assert.IsNotNull(go.GetComponent<GraphicRaycaster>());
            Assert.AreEqual(LayerMask.NameToLayer("UI"), go.layer);

            var es = ScreenGeometry.FindAll<EventSystem>(true);
            Assert.GreaterOrEqual(es.Length, 1);
            var esInfo = (Dictionary<string, object>)r["eventSystem"];
            if ((bool)esInfo["created"])
            {
                var expected = UguiTools.PreferInputSystemModule() ? "InputSystemUIInputModule" : "StandaloneInputModule";
                Assert.AreEqual(expected, esInfo["inputModule"]);
                Assert.IsTrue(es[0].GetComponents<BaseInputModule>().Any(m => m.GetType().Name == expected));
            }
            // A second canvas reuses the EventSystem.
            var again = Exec(("action", "create_canvas"), ("name", Prefix + "Canvas2"));
            Assert.AreEqual(false, ((Dictionary<string, object>)again["eventSystem"])["created"]);
        }

        [Test]
        public void CreateCanvas_WorldAndCameraModes()
        {
            var w = Exec(("action", "create_canvas"), ("name", Prefix + "World"), ("renderMode", "world"), ("size", L(400, 300)), ("eventSystem", false));
            AssertOk(w);
            var wgo = Go(w);
            Assert.AreEqual(RenderMode.WorldSpace, wgo.GetComponent<Canvas>().renderMode);
            Assert.AreEqual(new Vector2(400, 300), ((RectTransform)wgo.transform).sizeDelta);
            Assert.AreEqual(0.01f, wgo.transform.localScale.x, 1e-5);

            var camGo = new GameObject(Prefix + "Cam", typeof(Camera));
            var c = Exec(("action", "create_canvas"), ("name", Prefix + "CamCanvas"), ("renderMode", "camera"), ("camera", "/" + camGo.name), ("planeDistance", 5.0), ("eventSystem", false));
            AssertOk(c);
            var canvas = Go(c).GetComponent<Canvas>();
            Assert.AreEqual(RenderMode.ScreenSpaceCamera, canvas.renderMode);
            Assert.AreEqual(camGo.GetComponent<Camera>(), canvas.worldCamera);
            Assert.AreEqual(5f, canvas.planeDistance);
        }

        // ── elements ──

        [Test]
        public void CreateElement_EveryType_BuildsItsHierarchy()
        {
            var canvas = Canvas();
            var expectMain = new Dictionary<string, Type>
            {
                { "panel", typeof(Image) }, { "image", typeof(Image) }, { "raw_image", typeof(RawImage) }, { "button", typeof(Button) },
                { "toggle", typeof(Toggle) }, { "slider", typeof(Slider) }, { "scrollbar", typeof(Scrollbar) }, { "scroll_view", typeof(ScrollRect) },
                { "layout_group", typeof(VerticalLayoutGroup) }, { "empty", typeof(RectTransform) }
            };
            foreach (var type in UguiTools.ElementTypes)
            {
                var r = Exec(("action", "create_element"), ("type", type), ("parent", "/" + canvas.name), ("name", Prefix + type));
                AssertOk(r);
                var go = Go(r);
                Assert.IsNotNull(go, type);
                Assert.AreEqual(canvas.transform, go.transform.parent, type);
                Assert.AreEqual(canvas.layer, go.layer, type);
                if (expectMain.TryGetValue(type, out var t)) Assert.IsNotNull(go.GetComponent(t), $"{type} has {t.Name}");
            }
            Assert.IsNotNull(canvas.transform.Find(Prefix + "slider/Handle Slide Area/Handle"), "slider sub-hierarchy");
            Assert.IsNotNull(canvas.transform.Find(Prefix + "scroll_view/Viewport/Content"), "scroll view sub-hierarchy");
            Assert.IsNotNull(canvas.transform.Find(Prefix + "dropdown/Template"), "dropdown template");
            Assert.IsTrue(canvas.transform.Find(Prefix + "text").GetComponents<Component>().Any(c => c is Text || c.GetType().Name == "TextMeshProUGUI"));
        }

        [Test]
        public void CreateElement_ButtonTextRectPropertiesAndOptions()
        {
            var canvas = Canvas();
            var r = Exec(("action", "create_element"), ("type", "button"), ("parent", "/" + canvas.name), ("name", Prefix + "Play"), ("text", "Play"), ("fontSize", 28.0),
                ("rect", D(("anchorPreset", "bottom-stretch"), ("insets", D(("left", 10), ("right", 10))), ("height", 50), ("anchoredPosition", D(("y", 20))))),
                ("properties", D(("Image", D(("color", "#3366CC"))))));
            AssertOk(r);
            var go = Go(r);
            var rt = (RectTransform)go.transform;
            Assert.AreEqual(new Vector2(0, 0), rt.anchorMin);
            Assert.AreEqual(new Vector2(1, 0), rt.anchorMax);
            Assert.AreEqual(new Vector2(0.5f, 0), rt.pivot);
            Assert.AreEqual(10f, rt.offsetMin.x, 1e-3);
            Assert.AreEqual(-10f, rt.offsetMax.x, 1e-3);
            Assert.AreEqual(50f, rt.rect.height, 1e-3);
            Assert.AreEqual(20f, rt.anchoredPosition.y, 1e-3);
            Assert.AreEqual(((RectTransform)canvas.transform).rect.width - 20f, rt.rect.width, 1e-2);
            Assert.AreEqual((Color)new Color32(0x33, 0x66, 0xCC, 0xFF), go.GetComponent<Image>().color);
            var label = go.GetComponentsInChildren<Component>().First(c => c is Text || c.GetType().Name == "TextMeshProUGUI");
            Assert.AreEqual("Play", label.GetType().GetProperty("text").GetValue(label));
            Assert.AreEqual(28f, Convert.ToSingle(label.GetType().GetProperty("fontSize").GetValue(label)));

            var slider = Element(canvas, "slider", ("properties", D(("Slider", D(("minValue", 0), ("maxValue", 10), ("value", 5))))));
            Assert.AreEqual(5f, slider.GetComponent<Slider>().value);

            var dd = Exec(("action", "create_element"), ("type", "dropdown"), ("parent", "/" + canvas.name), ("options", L("Low", "Medium", "High")));
            AssertOk(dd);
            var ddComp = Go(dd).GetComponents<Component>().First(c => c is Dropdown || c.GetType().Name == "TMP_Dropdown");
            Assert.AreEqual(3, ((System.Collections.IList)ddComp.GetType().GetProperty("options").GetValue(ddComp)).Count);

            var title = Element(canvas, "text", ("textMode", "legacy"), ("siblingIndex", 0.0), ("textAlign", "top-right"));
            Assert.AreEqual(0, title.transform.GetSiblingIndex());
            Assert.AreEqual(TextAnchor.UpperRight, title.GetComponent<Text>().alignment);
            AssertOk(Exec(("action", "set_rect"), ("target", ObjectRefResolver.HierarchyPath(title)), ("siblingIndex", -1.0)));
            Assert.AreEqual(canvas.transform.childCount - 1, title.transform.GetSiblingIndex());
            AssertError(Exec(("action", "create_element"), ("type", "text"), ("parent", "/" + canvas.name), ("textAlign", "diagonal")), ToolErrorCodes.InvalidArgs);

            AssertError(Exec(("action", "create_element"), ("type", "button"), ("parent", "/" + canvas.name), ("rect", D(("anchorPrest", "center")))), ToolErrorCodes.InvalidArgs);
            AssertError(Exec(("action", "create_element"), ("type", "image"), ("parent", "/" + canvas.name), ("properties", D(("colour", "#fff")))), ToolErrorCodes.InvalidArgs);
            var plain = new GameObject(Prefix + "Plain");
            AssertError(Exec(("action", "create_element"), ("type", "button"), ("parent", "/" + plain.name)), ToolErrorCodes.InvalidArgs);
        }

        [Test]
        public void CreateElement_IsOneUndoStep()
        {
            var canvas = Canvas();
            var go = Element(canvas, "toggle", ("name", Prefix + "Undo"));
            Assert.IsNotNull(go);
            Undo.PerformUndo();
            Assert.IsNull(canvas.transform.Find(Prefix + "Undo"));
        }

        // ── rect / layout ──

        [Test]
        public void SetRect_KeepsVisualRect_SnapFills_UnknownPresetSuggests()
        {
            var canvas = Canvas();
            var go = Element(canvas, "empty", ("rect", D(("sizeDelta", L(200, 100)), ("anchoredPosition", L(30, -40)))));
            var rt = (RectTransform)go.transform;
            UnityEngine.Canvas.ForceUpdateCanvases();
            var before = new Vector3[4];
            rt.GetWorldCorners(before);
            var r = Exec(("action", "set_rect"), ("target", ObjectRefResolver.HierarchyPath(go)), ("rect", D(("anchorPreset", "top-left"))));
            AssertOk(r);
            Assert.AreEqual(new Vector2(0, 1), rt.anchorMin);
            Assert.AreEqual(new Vector2(0, 1), rt.pivot);
            var after = new Vector3[4];
            rt.GetWorldCorners(after);
            for (var i = 0; i < 4; i++) Assert.AreEqual(0f, Vector3.Distance(before[i], after[i]), 1e-2, "corner " + i);
            Assert.AreEqual("top-left", ((Dictionary<string, object>)r["after"])["anchorPreset"]);

            AssertOk(Exec(("action", "set_rect"), ("target", ObjectRefResolver.HierarchyPath(go)), ("rect", D(("anchorPreset", "stretch"), ("snap", true)))));
            Assert.AreEqual(Vector2.zero, rt.offsetMin);
            Assert.AreEqual(Vector2.zero, rt.offsetMax);
            Assert.AreEqual(((RectTransform)canvas.transform).rect.size, rt.rect.size);

            var bad = Exec(("action", "set_rect"), ("target", ObjectRefResolver.HierarchyPath(go)), ("rect", D(("anchorPreset", "top-lft"))));
            AssertError(bad, ToolErrorCodes.InvalidArgs);
            StringAssert.Contains("top-left", (string)bad["error"]);
        }

        [Test]
        public void Layout_AddConfigureReplaceRemove()
        {
            var canvas = Canvas();
            var group = Element(canvas, "layout_group", ("layoutGroup", D(("spacing", 8), ("padding", 12), ("childAlignment", "middle-center"))));
            var v = group.GetComponent<VerticalLayoutGroup>();
            Assert.IsNotNull(v);
            Assert.AreEqual(8f, v.spacing);
            Assert.AreEqual(12, v.padding.left);
            Assert.AreEqual(12, v.padding.bottom);
            Assert.AreEqual(TextAnchor.MiddleCenter, v.childAlignment);

            var path = ObjectRefResolver.HierarchyPath(group);
            var r = Exec(("action", "layout"), ("target", path), ("layoutGroup", D(("type", "grid"), ("cellSize", L(50, 40)), ("constraint", "fixed-column-count"), ("constraintCount", 3))),
                ("contentSizeFitter", "preferred"), ("layoutElement", D(("preferredHeight", 60))));
            AssertOk(r);
            Assert.IsNull(group.GetComponent<VerticalLayoutGroup>(), "replaced");
            var grid = group.GetComponent<GridLayoutGroup>();
            Assert.AreEqual(new Vector2(50, 40), grid.cellSize);
            Assert.AreEqual(GridLayoutGroup.Constraint.FixedColumnCount, grid.constraint);
            Assert.AreEqual(3, grid.constraintCount);
            var fitter = group.GetComponent<ContentSizeFitter>();
            Assert.AreEqual(ContentSizeFitter.FitMode.PreferredSize, fitter.horizontalFit);
            Assert.AreEqual(ContentSizeFitter.FitMode.PreferredSize, fitter.verticalFit);
            Assert.AreEqual(60f, group.GetComponent<LayoutElement>().preferredHeight);

            AssertOk(Exec(("action", "layout"), ("target", path), ("layoutGroup", false), ("contentSizeFitter", false), ("layoutElement", false)));
            Assert.IsNull(group.GetComponent<LayoutGroup>());
            Assert.IsNull(group.GetComponent<ContentSizeFitter>());
            Assert.IsNull(group.GetComponent<LayoutElement>());
        }

        // ── events ──

        [Test]
        public void WireEvent_PersistentListener_FiresOnClick()
        {
            var canvas = Canvas();
            var button = Element(canvas, "button", ("name", Prefix + "Btn"));
            var target = new GameObject(Prefix + "Target");
            var r = Exec(("action", "wire_event"), ("target", ObjectRefResolver.HierarchyPath(button)), ("targetObject", "/" + target.name),
                ("method", "GameObject.SetActive"), ("argument", false), ("callState", "editor_and_runtime"));
            AssertOk(r);
            Assert.AreEqual("static", r["mode"]);
            var onClick = button.GetComponent<Button>().onClick;
            Assert.AreEqual(1, onClick.GetPersistentEventCount(), "persistent (serialized), not a runtime listener");
            Assert.AreEqual(target, onClick.GetPersistentTarget(0));
            Assert.AreEqual("SetActive", onClick.GetPersistentMethodName(0));
            Assert.IsTrue(target.activeSelf);
            Click(button);
            Assert.IsFalse(target.activeSelf, "the click ran GameObject.SetActive(false)");

            var dup = Exec(("action", "wire_event"), ("target", ObjectRefResolver.HierarchyPath(button)), ("targetObject", "/" + target.name), ("method", "SetActive"), ("argument", false));
            Assert.AreEqual(true, dup["alreadyWired"]);
            Assert.AreEqual(1, onClick.GetPersistentEventCount());
        }

        [Test]
        public void WireEvent_VoidStaticAndDynamic_OnBuiltInComponents()
        {
            var canvas = Canvas();
            var button = Element(canvas, "button", ("name", Prefix + "Btn"));
            var slider = Element(canvas, "slider", ("name", Prefix + "Slider"));
            var label = Element(canvas, "text", ("name", Prefix + "Label"), ("textMode", "legacy"));
            var group = label.AddComponent<CanvasGroup>();
            var holder = new GameObject(Prefix + "Holder");
            new GameObject(Prefix + "Child").transform.SetParent(holder.transform);
            var btnPath = ObjectRefResolver.HierarchyPath(button);
            var labelPath = ObjectRefResolver.HierarchyPath(label);

            var v = Exec(("action", "wire_event"), ("target", btnPath), ("targetObject", "/" + holder.name), ("method", "Transform.DetachChildren"), ("callState", "editor_and_runtime"));
            AssertOk(v);
            Assert.AreEqual("void", v["mode"]);
            var i = Exec(("action", "wire_event"), ("target", btnPath), ("targetObject", labelPath), ("method", "Text.fontSize"), ("argument", 33), ("callState", "editor_and_runtime"));
            AssertOk(i);
            Assert.AreEqual("static", i["mode"]);
            AssertOk(Exec(("action", "wire_event"), ("target", btnPath), ("targetObject", labelPath), ("method", "Text.text"), ("argument", "hi"), ("callState", "editor_and_runtime")));
            Click(button);
            Assert.AreEqual(0, holder.transform.childCount, "void listener ran");
            var text = label.GetComponent<Text>();
            Assert.AreEqual(33, text.fontSize, "static int listener ran");
            Assert.AreEqual("hi", text.text, "static string listener ran");

            var dyn = Exec(("action", "wire_event"), ("target", ObjectRefResolver.HierarchyPath(slider)), ("targetObject", labelPath), ("method", "CanvasGroup.alpha"), ("callState", "editor_and_runtime"));
            AssertOk(dyn);
            Assert.AreEqual("dynamic", dyn["mode"], "the slider's float is passed through");
            Assert.AreEqual("Slider.onValueChanged", dyn["event"]);
            slider.GetComponent<Slider>().value = 0.25f;
            Assert.AreEqual(0.25f, group.alpha, 1e-5);

            var list = Exec(("action", "list_events"), ("target", btnPath));
            AssertOk(list);
            var evt = ((List<object>)list["events"]).Cast<Dictionary<string, object>>().First(e => (string)e["event"] == "onClick");
            var listeners = ((List<object>)evt["listeners"]).Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual(3, listeners.Count);
            Assert.AreEqual("int", listeners[1]["mode"]);
            Assert.AreEqual(33L, listeners[1]["argument"]);
            Assert.AreEqual("set_fontSize", listeners[1]["method"]);
            Assert.AreEqual("editor_and_runtime", listeners[0]["callState"]);

            var un = Exec(("action", "unwire_event"), ("target", btnPath), ("targetObject", labelPath), ("method", "Text.text"));
            AssertOk(un);
            Assert.AreEqual(1L, un["removed"]);
            Assert.AreEqual(2, button.GetComponent<Button>().onClick.GetPersistentEventCount());
            Undo.PerformUndo();
            Assert.AreEqual(3, button.GetComponent<Button>().onClick.GetPersistentEventCount(), "unwire is one Ctrl+Z step");

            var missing = Exec(("action", "wire_event"), ("target", btnPath), ("targetObject", labelPath), ("method", "NoSuchMethod"));
            AssertError(missing, ToolErrorCodes.InvalidArgs);
            var badEvent = Exec(("action", "wire_event"), ("target", btnPath), ("event", "onClik"), ("targetObject", labelPath), ("method", "Text.text"), ("argument", "x"));
            AssertError(badEvent, ToolErrorCodes.InvalidArgs);
            StringAssert.Contains("onClick", (string)badEvent["error"]);
        }

        // ── review / QA regressions ──

        private static void EmptyScene() =>
            UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.EmptyScene, UnityEditor.SceneManagement.NewSceneMode.Single);

        private static int Count<T>() where T : Component => ScreenGeometry.FindAll<T>(true).Count(c => c != null && !EditorUtility.IsPersistent(c));

        [Test]
        public void CreateElement_LayoutGroup_UndoIsOneSafeStep_WithAnExistingCanvas()
        {
            var canvas = Canvas();
            Undo.IncrementCurrentGroup();
            var r = Exec(("action", "create_element"), ("type", "layout_group"), ("parent", "/" + canvas.name), ("name", Prefix + "Group"), ("layout", "horizontal"), ("layoutGroup", D(("spacing", 8.0))));
            AssertOk(r);
            var group = canvas.transform.Find(Prefix + "Group");
            Assert.IsNotNull(group);
            Assert.IsNotNull(group.GetComponent<HorizontalLayoutGroup>());
            Assert.AreEqual(8f, group.GetComponent<HorizontalLayoutGroup>().spacing);

            Undo.PerformUndo(); // used to crash the editor (UndoManager::PostApply)
            Assert.IsNull(canvas.transform.Find(Prefix + "Group"), "one Ctrl+Z removes the element with its layout group");
            Assert.IsTrue(canvas != null, "the canvas from the earlier call stays");

            Undo.PerformRedo();
            var again = canvas.transform.Find(Prefix + "Group");
            Assert.IsNotNull(again);
            Assert.IsNotNull(again.GetComponent<HorizontalLayoutGroup>(), "redo restores the component too");
        }

        [Test]
        public void CreateElement_LayoutGroup_WithoutCanvas_UndoRemovesEverythingInOneStep()
        {
            EmptyScene();
            Undo.IncrementCurrentGroup();
            AssertOk(Exec(("action", "create_element"), ("type", "layout_group"), ("name", Prefix + "Auto"), ("layoutGroup", "grid")));
            Assert.AreEqual(1, Count<Canvas>());
            Assert.AreEqual(1, Count<EventSystem>());
            Assert.IsNotNull(ScreenGeometry.FindAll<GridLayoutGroup>(true).FirstOrDefault());
            Undo.PerformUndo();
            Assert.AreEqual(0, Count<Canvas>(), "canvas, EventSystem and element are one undo step");
            Assert.AreEqual(0, Count<EventSystem>());
            Assert.AreEqual(0, Count<GridLayoutGroup>());
        }

        [Test]
        public void CreateElement_FailedCall_LeavesNoCanvasOrEventSystem()
        {
            EmptyScene();
            AssertError(Exec(("action", "create_element"), ("type", "image"), ("properties", D(("colour", "#fff")))), ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(0, Count<Canvas>(), "the auto-created canvas is reverted with the failed call");
            Assert.AreEqual(0, Count<EventSystem>());
            AssertError(Exec(("action", "create_element"), ("type", "layout_group"), ("layoutGroup", D(("type", "diagonal")))), ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(0, Count<Canvas>());
            AssertError(Exec(("action", "create_element"), ("type", "image"), ("rect", "middle")), ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(0, Count<Canvas>());
        }

        [Test]
        public void WireEvent_RanksOverloadsByTheArgumentsJsonType()
        {
            var canvas = Canvas();
            var button = Element(canvas, "button", ("name", Prefix + "Btn"));
            var btnPath = ObjectRefResolver.HierarchyPath(button);
            var animGo = new GameObject(Prefix + "Anim");
            _extra.Add(animGo);
            animGo.AddComponent<Animator>();
            var animPath = "/" + animGo.name;

            Dictionary<string, object> Last(Dictionary<string, object> r) => ((List<object>)r["listeners"]).Cast<Dictionary<string, object>>().Last();

            var asInt = Exec(("action", "wire_event"), ("target", btnPath), ("targetObject", animPath), ("method", "Animator.Play"), ("argument", 12345L));
            AssertOk(asInt);
            Assert.AreEqual("int", Last(asInt)["mode"], "12345 picks Play(int), not Play(string)");
            Assert.AreEqual(12345L, Last(asInt)["argument"]);

            var asString = Exec(("action", "wire_event"), ("target", btnPath), ("targetObject", animPath), ("method", "Animator.Play"), ("argument", "Idle"), ("allowDuplicate", true));
            AssertOk(asString);
            Assert.AreEqual("string", Last(asString)["mode"]);
            Assert.AreEqual("Idle", Last(asString)["argument"]);

            var forced = Exec(("action", "wire_event"), ("target", btnPath), ("targetObject", animPath), ("method", "Animator.Play"), ("argument", 777L), ("argumentType", "string"), ("allowDuplicate", true));
            AssertOk(forced);
            Assert.AreEqual("string", Last(forced)["mode"]);
            Assert.AreEqual("777", Last(forced)["argument"]);

            AssertError(Exec(("action", "wire_event"), ("target", btnPath), ("targetObject", animPath), ("method", "Animator.Play"), ("argumentType", "int")), ToolErrorCodes.InvalidArgs);
            Assert.AreEqual(0, UguiTools.StaticArgumentRank(typeof(int), 5L));
            Assert.Less(UguiTools.StaticArgumentRank(typeof(float), 1.5), UguiTools.StaticArgumentRank(typeof(int), 1.5));
            Assert.Less(UguiTools.StaticArgumentRank(typeof(string), "x"), UguiTools.StaticArgumentRank(typeof(UnityEngine.Object), "x"));
            Assert.AreEqual(0, UguiTools.StaticArgumentRank(typeof(bool), true));
        }
    }
}

#endif
