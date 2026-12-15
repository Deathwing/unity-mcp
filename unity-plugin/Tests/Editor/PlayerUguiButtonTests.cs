#if UNITY_EDITOR && UNITY_MCP_HAS_UGUI
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    // The production EventSystem registers on enable in Play Mode. Make the
    // same lifecycle run in this EditMode fixture without changing global lists.
    [ExecuteAlways]
    internal sealed class ButtonTestEventSystem : EventSystem { }

    // A batch EditMode Canvas has no rendered Graphic.depth. Feed deterministic
    // hits through the actual EventSystem instead of bypassing receiver checks.
    [ExecuteAlways]
    internal sealed class ButtonTestRaycaster : GraphicRaycaster
    {
        public GameObject Hit;
        public override void Raycast(PointerEventData data, List<RaycastResult> results)
        {
            if (Hit) results.Add(new RaycastResult { module = this, gameObject = Hit, index = results.Count });
        }
    }

    [TestFixture]
    public class PlayerUguiButtonTests
    {
        private GameObject canvas, events;
        private Button button;
        private int dispatched;
        // PlayerBridge injects its timeout into all built-in commands.
        private Map Selector => new Map { { "document", "/" + canvas.name }, { "name", "Continue" }, { PlayerArgs.TimeoutKey, 5000 } };
        private GameObject Child(string name)
        {
            var obj = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer));
            obj.transform.SetParent(canvas.transform, false);
            ((RectTransform)obj.transform).sizeDelta = new Vector2(180, 80);
            return obj;
        }

        [SetUp]
        public void Setup()
        {
            dispatched = 0;
            canvas = new GameObject("MCP_UGUI_test", typeof(RectTransform), typeof(Canvas), typeof(ButtonTestRaycaster));
            canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.GetComponent<Canvas>().sortingOrder = 32000;
            if (!EventSystem.current) events = new GameObject("TestEventSystem", typeof(ButtonTestEventSystem));
            var go = Child("Continue");
            canvas.GetComponent<ButtonTestRaycaster>().Hit = go;
            var image = go.AddComponent<Image>();
            button = go.AddComponent<Button>();
            button.targetGraphic = image;
            button.onClick.AddListener(() => ++dispatched);
            Canvas.ForceUpdateCanvases();
        }

        [TearDown]
        public void Cleanup()
        {
            if (events) Object.DestroyImmediate(events);
            if (canvas) Object.DestroyImmediate(canvas);
        }

        private Map Row(Map args)
        {
            var result = (Map)PlayerUgui.QueryButtons(args);
            Assert.AreEqual(1, result["total"]);
            return ((List<Map>)result["elements"])[0];
        }

        [Test]
        public void SurveyAndClickResolveTheSameButtonOnce()
        {
            var row = Row(Selector);
            Assert.AreEqual("/MCP_UGUI_test/Continue", row["path"]);
            Assert.AreEqual(0, dispatched);
            Assert.AreEqual(true, row["clickableAtCenter"], MiniJSON.Serialize(row));
            var args = Selector;
            args["element"] = row["path"];
            Assert.AreEqual(true, ((Map)PlayerUgui.ClickButton(args))["dispatched"]);
            Assert.AreEqual(1, dispatched);
        }

        [Test]
        public void OverlayInheritedDisableAndDuplicateNamesNeverDispatch()
        {
            var blocker = Child("Curtain");
            canvas.GetComponent<ButtonTestRaycaster>().Hit = blocker;
            blocker.AddComponent<Image>();
            Canvas.ForceUpdateCanvases();
            Assert.AreEqual("/MCP_UGUI_test/Curtain", Row(Selector)["blockedBy"]);
            Assert.AreEqual("CONTROL_NOT_READY", Assert.Throws<PlayerCommandException>(() => PlayerUgui.ClickButton(Selector)).Code);
            blocker.SetActive(false);
            canvas.GetComponent<ButtonTestRaycaster>().Hit = button.gameObject;
            var group = canvas.AddComponent<CanvasGroup>();
            group.interactable = false;
            Assert.AreEqual(false, Row(Selector)["enabled"]);
            Assert.Throws<PlayerCommandException>(() => PlayerUgui.ClickButton(Selector));
            group.interactable = true;
            Child("Continue").AddComponent<Button>();
            Assert.AreEqual("AMBIGUOUS_CONTROL", Assert.Throws<PlayerCommandException>(() => PlayerUgui.ClickButton(Selector)).Code);
            Assert.AreEqual(0, dispatched);
        }

        [Test]
        public void LabelReadsRequireExplicitNameAndClickRequiresCanvas()
        {
            var label = Child("Ticket").AddComponent<Text>();
            label.text = "Boarded";
            var args = new Map { { "type", "Text" }, { "name", "Ticket" }, { "document", "/" + canvas.name } };
            Assert.AreEqual("Boarded", Row(args)["text"]);
            Assert.Throws<PlayerCommandException>(() => PlayerUgui.ClickButton(args));
            args.Remove("name");
            Assert.Throws<PlayerCommandException>(() => PlayerUgui.QueryButtons(args));
            Assert.Throws<PlayerCommandException>(() => PlayerUgui.ClickButton(new Map { { "name", "Continue" } }));
            var force = Selector;
            force["force"] = true;
            Assert.Throws<PlayerCommandException>(() => PlayerUgui.ClickButton(force));
            Assert.AreEqual(0, dispatched);
        }
    }
}
#endif
