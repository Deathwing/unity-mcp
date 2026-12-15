// UiHitTesterTests — uGUI facts and click dispatch on constructed canvases
// (edit mode): interactability reasons, raycast-ignore reasons, element
// descriptions, EventSystem ordering, and ExecuteEvents clicks that really
// fire Button.onClick / flip a Toggle.

#if UNITY_EDITOR && UNITY_MCP_HAS_UGUI

using System.Collections.Generic;

using NUnit.Framework;

using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace UnityMCP.Tests
{
    public class UiHitTesterTests
    {
        private readonly List<GameObject> _created = new List<GameObject>();

        private GameObject Make(string name, Transform parent = null, params System.Type[] components)
        {
            var go = new GameObject(name, components);
            if (parent != null) go.transform.SetParent(parent, false);
            if (parent == null) _created.Add(go);
            return go;
        }

        private GameObject MakeCanvas(string name = "TestCanvas")
        {
            var go = Make(name, null, typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
            go.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
            return go;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _created)
                if (go != null) Object.DestroyImmediate(go);
            _created.Clear();
        }

        [Test]
        public void NotInteractableReason_OwnFlag()
        {
            var canvas = MakeCanvas();
            var button = Make("Btn", canvas.transform, typeof(RectTransform), typeof(Image), typeof(Button)).GetComponent<Button>();
            button.interactable = false;
            StringAssert.Contains("Button.interactable is false", UiHitTester.NotInteractableReason(button));
        }

        [Test]
        public void NotInteractableReason_ParentCanvasGroup()
        {
            var canvas = MakeCanvas();
            var panel = Make("Panel", canvas.transform, typeof(RectTransform), typeof(CanvasGroup));
            panel.GetComponent<CanvasGroup>().interactable = false;
            var button = Make("Btn", panel.transform, typeof(RectTransform), typeof(Image), typeof(Button)).GetComponent<Button>();
            StringAssert.Contains("CanvasGroup on /TestCanvas/Panel has interactable=false", UiHitTester.NotInteractableReason(button));
        }

        [Test]
        public void BlockingGroup_RespectsIgnoreParentGroups()
        {
            var canvas = MakeCanvas();
            var outer = Make("Outer", canvas.transform, typeof(RectTransform), typeof(CanvasGroup));
            outer.GetComponent<CanvasGroup>().blocksRaycasts = false;
            var inner = Make("Inner", outer.transform, typeof(RectTransform), typeof(CanvasGroup));
            var leaf = Make("Leaf", inner.transform, typeof(RectTransform), typeof(Image));
            Assert.AreEqual(outer.GetComponent<CanvasGroup>(), UiHitTester.BlockingGroup(leaf.transform));
            inner.GetComponent<CanvasGroup>().ignoreParentGroups = true;
            Assert.IsNull(UiHitTester.BlockingGroup(leaf.transform));
        }

        [Test]
        public void EffectiveAlpha_MultipliesGroups()
        {
            var canvas = MakeCanvas();
            var a = Make("A", canvas.transform, typeof(RectTransform), typeof(CanvasGroup));
            a.GetComponent<CanvasGroup>().alpha = 0.5f;
            var b = Make("B", a.transform, typeof(RectTransform), typeof(CanvasGroup));
            b.GetComponent<CanvasGroup>().alpha = 0.5f;
            Assert.AreEqual(0.25f, UiHitTester.EffectiveAlpha(b.transform), 1e-4);
        }

        [Test]
        public void GraphicIgnoreReasons()
        {
            var canvas = MakeCanvas();
            var img = Make("Img", canvas.transform, typeof(RectTransform), typeof(Image)).GetComponent<Image>();
            img.raycastTarget = false;
            Assert.AreEqual("raycastTarget is off", UiHitTester.GraphicIgnoreReason(img));

            img.raycastTarget = true;
            var group = img.gameObject.AddComponent<CanvasGroup>();
            group.blocksRaycasts = false;
            StringAssert.Contains("blocksRaycasts=false", UiHitTester.GraphicIgnoreReason(img));
            Object.DestroyImmediate(group);

            var bare = Make("BareCanvas", null, typeof(RectTransform), typeof(Canvas));
            var img2 = Make("Img2", bare.transform, typeof(RectTransform), typeof(Image)).GetComponent<Image>();
            StringAssert.Contains("no enabled GraphicRaycaster", UiHitTester.GraphicIgnoreReason(img2));
        }

        [Test]
        public void DescribeElement_ButtonLabelAndKind()
        {
            var canvas = MakeCanvas();
            var btn = Make("Play", canvas.transform, typeof(RectTransform), typeof(Image), typeof(Button));
            var label = Make("Text", btn.transform, typeof(RectTransform), typeof(Text));
            label.GetComponent<Text>().text = "Play now";
            Assert.AreEqual("button", UiHitTester.KindOf(btn));
            Assert.AreEqual("Play now", UiHitTester.LabelOf(btn));

            var toggle = Make("Sound", canvas.transform, typeof(RectTransform), typeof(Image), typeof(Toggle));
            toggle.GetComponent<Toggle>().isOn = true;
            Assert.AreEqual("toggle", UiHitTester.KindOf(toggle));
            Assert.AreEqual(true, UiHitTester.ValueOf(toggle));

            var row = UiHitTester.DescribeElement(btn, false, new Vector2(800, 600));
            Assert.AreEqual("ugui", row["source"]);
            Assert.AreEqual("button", row["kind"]);
            Assert.AreEqual("Play now", row["label"]);
            Assert.AreEqual(true, row["interactable"]);
            Assert.IsTrue(row.ContainsKey("imageRect"), "rect in image space for capture alignment");
        }

        [Test]
        public void DescribeElement_InputFieldText_IsItsValue()
        {
            // Every editable control carries its edited value under `value`, an input field too.
            var canvas = MakeCanvas();
            var input = Make("Name", canvas.transform, typeof(RectTransform), typeof(Image), typeof(InputField));
            input.GetComponent<InputField>().text = "Mossy rock";
            var row = UiHitTester.DescribeElement(input, false, new Vector2(800, 600));
            Assert.AreEqual("input", row["kind"]);
            Assert.AreEqual("Mossy rock", row["value"]);
            Assert.AreEqual("Mossy rock", row["label"], "label kept as before");

            var slider = Make("Volume", canvas.transform, typeof(RectTransform), typeof(Slider));
            slider.GetComponent<Slider>().value = 0.3f;
            Assert.AreEqual(0.3, UiHitTester.ValueOf(slider), "typed like UI Toolkit fields: the float as set");
        }

        [Test]
        public void CandidateObjects_IncludesSelectablesAndClickHandlers()
        {
            var canvas = MakeCanvas();
            var btn = Make("Play", canvas.transform, typeof(RectTransform), typeof(Image), typeof(Button));
            var custom = Make("Custom", canvas.transform, typeof(RectTransform), typeof(Image), typeof(TestClickHandler));
            var plain = Make("Plain", canvas.transform, typeof(RectTransform), typeof(Image));
            var found = UiHitTester.CandidateObjects();
            CollectionAssert.Contains(found, btn);
            CollectionAssert.Contains(found, custom);
            CollectionAssert.DoesNotContain(found, plain);
            Assert.AreEqual("clickable", UiHitTester.KindOf(custom));
        }

        [Test]
        public void FallbackComparer_SortingOrderThenDepth()
        {
            var canvas = MakeCanvas();
            var raycaster = canvas.GetComponent<GraphicRaycaster>();
            var low = new RaycastResult { module = raycaster, sortingOrder = 0, depth = 9, index = 0 };
            var high = new RaycastResult { module = raycaster, sortingOrder = 5, depth = 1, index = 1 };
            var deep = new RaycastResult { module = raycaster, sortingOrder = 0, depth = 3, index = 2 };
            var list = new List<RaycastResult> { deep, low, high };
            list.Sort(UiHitTester.FallbackCompare);
            Assert.AreEqual(5, list[0].sortingOrder, "higher sortingOrder first");
            Assert.AreEqual(9, list[1].depth, "then the deeper (drawn later) graphic");
            Assert.AreEqual(3, list[2].depth);
            Assert.IsNotNull(UiHitTester.Comparer, "the EventSystem comparer (or the fallback) is available");
        }

        [Test]
        public void DispatchClick_FiresButtonOnClick_ThroughChildLabel()
        {
            var canvas = MakeCanvas();
            var btnGo = Make("Play", canvas.transform, typeof(RectTransform), typeof(Image), typeof(Button));
            var label = Make("Text", btnGo.transform, typeof(RectTransform), typeof(Text));
            var clicks = 0;
            btnGo.GetComponent<Button>().onClick.AddListener(() => clicks++);

            var result = UiHitTester.DispatchClick(null, label, new RaycastResult { gameObject = label }, new Vector2(10, 10), PointerEventData.InputButton.Left, 1);
            Assert.AreEqual(1, clicks, "onClick fired once");
            Assert.AreEqual(1L, result["clickEventsDelivered"]);
            var receiver = (Dictionary<string, object>)result["pointerClickReceiver"];
            Assert.AreEqual("Play", receiver["name"]);
        }

        [Test]
        public void DispatchClick_DoubleClick_FiresTwice()
        {
            var canvas = MakeCanvas();
            var btnGo = Make("Play", canvas.transform, typeof(RectTransform), typeof(Image), typeof(Button));
            var clicks = 0;
            btnGo.GetComponent<Button>().onClick.AddListener(() => clicks++);
            UiHitTester.DispatchClick(null, btnGo, new RaycastResult { gameObject = btnGo }, Vector2.zero, PointerEventData.InputButton.Left, 2);
            Assert.AreEqual(2, clicks);
        }

        [Test]
        public void DispatchClick_TogglesToggle()
        {
            var canvas = MakeCanvas();
            var go = Make("Sound", canvas.transform, typeof(RectTransform), typeof(Image), typeof(Toggle));
            var toggle = go.GetComponent<Toggle>();
            toggle.isOn = false;
            UiHitTester.DispatchClick(null, go, new RaycastResult { gameObject = go }, Vector2.zero, PointerEventData.InputButton.Left, 1);
            Assert.IsTrue(toggle.isOn);
        }

        [Test]
        public void DispatchClick_NonInteractable_DeliversButDoesNotFire()
        {
            var canvas = MakeCanvas();
            var group = canvas.AddComponent<CanvasGroup>();
            group.interactable = false;
            var btnGo = Make("Play", canvas.transform, typeof(RectTransform), typeof(Image), typeof(Button));
            var clicks = 0;
            btnGo.GetComponent<Button>().onClick.AddListener(() => clicks++);
            var result = UiHitTester.DispatchClick(null, btnGo, new RaycastResult { gameObject = btnGo }, Vector2.zero, PointerEventData.InputButton.Left, 1);
            Assert.AreEqual(0, clicks, "a non-interactable Button ignores the click");
            Assert.AreEqual(false, result["interactable"]);
            StringAssert.Contains("interactable=false", (string)result["note"]);
        }

        [Test]
        public void DispatchClick_RightButton_DoesNotFireButton()
        {
            var canvas = MakeCanvas();
            var btnGo = Make("Play", canvas.transform, typeof(RectTransform), typeof(Image), typeof(Button));
            var clicks = 0;
            btnGo.GetComponent<Button>().onClick.AddListener(() => clicks++);
            UiHitTester.DispatchClick(null, btnGo, new RaycastResult { gameObject = btnGo }, Vector2.zero, PointerEventData.InputButton.Right, 1);
            Assert.AreEqual(0, clicks, "Button only reacts to the left button, like a real click");
        }

        [Test]
        public void ClickProbe_Button_ObservesOnClick_AndRemovesItsListener()
        {
            var canvas = MakeCanvas();
            var btnGo = Make("Play", canvas.transform, typeof(RectTransform), typeof(Image), typeof(Button));
            var button = btnGo.GetComponent<Button>();
            var d = new Dictionary<string, object>();
            using (var probe = UguiClickProbe.For(btnGo))
            {
                Assert.AreEqual(false, probe.Activated, "nothing clicked yet");
                UiHitTester.DispatchClick(null, btnGo, new RaycastResult { gameObject = btnGo }, Vector2.zero, PointerEventData.InputButton.Left, 1);
                Assert.AreEqual(true, probe.Activated);
                probe.Report(d);
            }
            Assert.AreEqual(true, d["activated"]);
            Assert.AreEqual(1L, ((Dictionary<string, object>)d["observed"])["buttonOnClick"]);
            Assert.AreEqual(0, button.onClick.GetPersistentEventCount(), "the probe never adds a persistent (serialized) listener");
        }

        [Test]
        public void ClickProbe_NonInteractableButton_IsNotActivated()
        {
            var canvas = MakeCanvas();
            var btnGo = Make("Play", canvas.transform, typeof(RectTransform), typeof(Image), typeof(Button));
            btnGo.GetComponent<Button>().interactable = false;
            using (var probe = UguiClickProbe.For(btnGo))
            {
                UiHitTester.DispatchClick(null, btnGo, new RaycastResult { gameObject = btnGo }, Vector2.zero, PointerEventData.InputButton.Left, 1);
                Assert.AreEqual(false, probe.Activated);
            }
        }

        [Test]
        public void ClickProbe_PlainClickHandler_IsNotObservable()
        {
            var canvas = MakeCanvas();
            var go = Make("Card", canvas.transform, typeof(RectTransform), typeof(Image), typeof(TestClickHandler));
            using (var probe = UguiClickProbe.For(go))
            {
                Assert.IsNull(probe.Activated, "no Button/Toggle: activation cannot be observed");
                var d = new Dictionary<string, object>();
                probe.Report(d);
                Assert.IsNull(d["activated"]);
                StringAssert.Contains("not observable", (string)d["activation"]);
            }
        }

        [Test]
        public void ModuleProblem_NoModule()
        {
            var esGo = Make("ES", null, typeof(EventSystem));
            StringAssert.Contains("no input module", UiHitTester.ModuleProblem(esGo.GetComponent<EventSystem>(), null));
            Assert.IsNull(UiHitTester.ModuleProblem(null, null), "no EventSystem is reported separately");
        }

        public class TestClickHandler : MonoBehaviour, IPointerClickHandler
        {
            public void OnPointerClick(PointerEventData eventData) { }
        }
    }
}

#endif
