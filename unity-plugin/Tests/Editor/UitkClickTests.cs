// UitkClickTests — UI Toolkit side of ui_interact clicks: which UIDocument owns
// an element when several share one PanelSettings (one panel), which control
// receives a click on a child, the activation probe, and lifting UI Toolkit's
// "ignore input while unfocused" gate for simulated input.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using NUnit.Framework;

using UnityEngine;
using UnityEngine.UIElements;

using UitkRuntimeFocus = UnityMCP.Runtime.UitkRuntimeFocus;

using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class UitkClickTests
    {
        private readonly List<Object> _created = new List<Object>();

        [TearDown]
        public void TearDown()
        {
            // Documents before the PanelSettings they use.
            for (var i = _created.Count - 1; i >= 0; i--)
                if (_created[i] != null) Object.DestroyImmediate(_created[i]);
            _created.Clear();
        }

        private PanelSettings Settings()
        {
            var ps = ScriptableObject.CreateInstance<PanelSettings>();
            _created.Add(ps);
            return ps;
        }

        private UIDocument Doc(string name, PanelSettings ps, int sortingOrder = 0)
        {
            var go = new GameObject(name, typeof(UIDocument));
            _created.Add(go);
            var d = go.GetComponent<UIDocument>();
            d.panelSettings = ps;
            d.sortingOrder = sortingOrder;
            return d;
        }

        private static UitkSupport.PanelInfo Info(UIDocument d) =>
            new UitkSupport.PanelInfo { Document = d, Root = d.rootVisualElement, Panel = d.rootVisualElement.panel };

        private static void RequireLivePanel(UIDocument d)
        {
            if (d.rootVisualElement == null || d.rootVisualElement.panel == null)
                Assert.Ignore("UIDocuments have no live panel in this editor state.");
        }

        // ─── Ownership / receiver ──────────────────────────────────────

        [Test]
        public void OwnerOf_IsTheDocumentWhoseRootContainsTheElement_NotTheFirstOnThePanel()
        {
            var panelRoot = new VisualElement();
            var rootA = new VisualElement { name = "loading-container" };
            var rootB = new VisualElement { name = "menu-container" };
            panelRoot.Add(rootA);
            panelRoot.Add(rootB);
            var btn = new Button { name = "menu-settings" };
            var label = new Label("Settings");
            btn.Add(label);
            rootB.Add(btn);

            var a = new UitkSupport.PanelInfo { Root = rootA };
            var b = new UitkSupport.PanelInfo { Root = rootB };
            var panels = new List<UitkSupport.PanelInfo> { a, b };
            Assert.AreSame(b, UitkSupport.OwnerOf(label, panels));
            Assert.AreSame(a, UitkSupport.OwnerOf(rootA, panels));
            Assert.IsNull(UitkSupport.OwnerOf(new VisualElement(), panels), "under no document root");
            Assert.AreEqual("Button#menu-settings/Label[0]", UitkSupport.PathOf(label, b));

            // A nested (parentUI) document's root sits inside its parent's: the innermost owns.
            var nestedRoot = new VisualElement();
            rootB.Add(nestedRoot);
            var inner = new Label("inner");
            nestedRoot.Add(inner);
            var nested = new UitkSupport.PanelInfo { Root = nestedRoot };
            panels.Add(nested);
            Assert.AreSame(nested, UitkSupport.OwnerOf(inner, panels));
            Assert.AreSame(b, UitkSupport.OwnerOf(label, panels));
        }

        [Test]
        public void ReceiverOf_ChildLabel_IsItsControl()
        {
            var root = new VisualElement();
            var container = new VisualElement();
            root.Add(container);
            var btn = new Button();
            var label = new Label("Play");
            btn.Add(label);
            container.Add(btn);
            Assert.AreSame(btn, UitkSupport.ReceiverOf(label));
            Assert.AreSame(btn, UitkSupport.ReceiverOf(btn));

            var card = new VisualElement { focusable = true };
            var cardLabel = new Label("Course");
            card.Add(cardLabel);
            container.Add(card);
            Assert.AreSame(card, UitkSupport.ReceiverOf(cardLabel), "a focusable, pickable element takes the click");

            var plain = new Label("Title");
            container.Add(plain);
            Assert.IsNull(UitkSupport.ReceiverOf(plain));
        }

        [Test]
        public void TextOf_ButtonWithLabelChild_UsesTheLabel()
        {
            var btn = new Button();
            btn.Add(new Label("Settings"));
            Assert.AreEqual("Settings", UitkSupport.TextOf(btn));
            Assert.AreEqual("Trials", UitkSupport.TextOf(new Button { text = "Trials" }));
        }

        [Test]
        public void SharedPanelSettings_OnePanel_FindReportsTheOwningDocument()
        {
            var ps = Settings();
            var loading = Doc("UitkClickTests Loading Screen", ps, sortingOrder: 10);
            var menu = Doc("UitkClickTests Main Menu", ps);
            RequireLivePanel(loading);
            RequireLivePanel(menu);
            Assert.AreSame(loading.rootVisualElement.panel, menu.rootVisualElement.panel, "documents sharing a PanelSettings share one panel");

            var btn = new Button { name = "uitkclicktests-settings" };
            btn.Add(new Label("Settings"));
            menu.rootVisualElement.Add(btn);

            var panels = new List<UitkSupport.PanelInfo> { Info(loading), Info(menu) };
            var owner = UitkSupport.OwnerOf(btn[0], panels);
            Assert.AreSame(menu, owner.Document);
            Assert.AreEqual("Button#uitkclicktests-settings/Label[0]", UitkSupport.PathOf(btn[0], owner));

            var found = UitkSupport.Find("#uitkclicktests-settings", out var error);
            Assert.IsNull(error);
            Assert.AreEqual(1, found.Count);
            Assert.AreSame(menu, found[0].panel.Document);
        }

        // ─── Activation probe ──────────────────────────────────────────

        [Test]
        public void ClickProbe_ButtonSubmit_ObservesClicked_AndUnregisters()
        {
            var ps = Settings();
            var doc = Doc("UitkClickTests Probe", ps);
            RequireLivePanel(doc);
            var btn = new Button { name = "probe-ok" };
            var label = new Label("OK");
            btn.Add(label);
            doc.rootVisualElement.Add(btn);
            var gameClicks = 0;
            btn.clicked += () => gameClicks++;

            var d = new Dictionary<string, object>();
            var probe = new UitkClickProbe(label);
            using (probe)
            {
                Assert.AreSame(btn, probe.Target, "a Label inside a Button is observed on the Button");
                Assert.AreEqual(false, probe.Activated);
                UitkSupport.Click(btn, Info(doc), Vector2.zero, 0, 1, "submit");
                Assert.AreEqual(1, gameClicks);
                Assert.AreEqual(1, probe.Clicked);
                Assert.AreEqual(true, probe.Activated);
                probe.Report(d);
            }
            Assert.AreEqual(true, d["activated"]);
            Assert.AreEqual("Button.clicked fired", d["activation"]);

            UitkSupport.Click(btn, Info(doc), Vector2.zero, 0, 1, "submit");
            Assert.AreEqual(2, gameClicks);
            Assert.AreEqual(1, probe.Clicked, "disposed probes stop counting");
        }

        [Test]
        public void ClickProbe_DisabledButton_IsNotActivated()
        {
            var ps = Settings();
            var doc = Doc("UitkClickTests Disabled", ps);
            RequireLivePanel(doc);
            var btn = new Button { name = "probe-disabled" };
            doc.rootVisualElement.Add(btn);
            btn.SetEnabled(false);
            using (var probe = new UitkClickProbe(btn))
            {
                UitkSupport.Click(btn, Info(doc), Vector2.zero, 0, 1, "submit");
                Assert.AreEqual(false, probe.Activated);
                var d = new Dictionary<string, object>();
                probe.Report(d);
                Assert.AreEqual(false, d["activated"]);
            }
        }

        // ─── Unfocused-input gate ──────────────────────

        private const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        [Test]
        public void RuntimeFocus_LiftThenRestore_PutsTheOriginalBehaviourBack()
        {
            if (UitkRuntimeFocus.IsLifted) Assert.Ignore("simulate_input holds the UI Toolkit focus routing right now.");
            var asm = typeof(VisualElement).Assembly;
            var modeProp = asm.GetType("UnityEngine.UIElements.UIElementsRuntimeUtility")?.GetProperty("eventSystemUpdateMode", Statics);
            var remoteField = asm.GetType("UnityEngine.UIElements.DefaultEventSystem")?.GetField("IsEditorRemoteConnected", Statics);
            var modeBefore = modeProp?.GetValue(null);
            var remoteBefore = remoteField?.GetValue(null);
            try
            {
                if (!UitkRuntimeFocus.Lift()) Assert.Ignore("No UI Toolkit focus hook in this Unity version (State " + UitkRuntimeFocus.State + ").");
                Assert.IsTrue(UitkRuntimeFocus.IsLifted);
                if (UitkRuntimeFocus.State == "eventSystemUpdateMode")
                    Assert.AreEqual("Always", modeProp.GetValue(null).ToString());
                else
                    Assert.IsTrue(((Func<bool>)remoteField.GetValue(null))(), "the focus check sees a 'remote' editor and stops ignoring input");
                Assert.IsTrue(UitkRuntimeFocus.Lift(), "idempotent");
            }
            finally
            {
                UitkRuntimeFocus.Restore();
            }
            Assert.AreEqual("none", UitkRuntimeFocus.State);
            if (modeProp != null) Assert.AreEqual(modeBefore, modeProp.GetValue(null));
            if (remoteField != null) Assert.AreSame(remoteBefore, remoteField.GetValue(null));
        }

        [Test]
        public void RuntimeFocus_StaysLiftedUntilEveryOwnerRestored()
        {
            if (UitkRuntimeFocus.IsLifted) Assert.Ignore("simulate_input holds the UI Toolkit focus routing right now.");
            try
            {
                if (!UitkRuntimeFocus.Lift("test-a")) Assert.Ignore("No UI Toolkit focus hook in this Unity version.");
                UitkRuntimeFocus.Lift("test-b");
                UitkRuntimeFocus.Restore("test-a");
                Assert.IsTrue(UitkRuntimeFocus.IsLifted, "player_input and simulate_input lift independently");
                Assert.AreEqual("lifted", UitkRuntimeFocus.Gate(appFocused: false));
                Assert.GreaterOrEqual(UitkRuntimeFocus.PendingEvents(), -1);
            }
            finally
            {
                UitkRuntimeFocus.Restore("test-a");
                UitkRuntimeFocus.Restore("test-b");
            }
            Assert.AreEqual("none", UitkRuntimeFocus.State);
            Assert.AreEqual("open", UitkRuntimeFocus.Gate(appFocused: true));
        }

#if UNITY_MCP_HAS_UITK
        // ─── Targeted pointer dispatch ──────────

        /// <summary>A document whose panel is laid out (batch mode never runs a panel update) and has a size.</summary>
        private UIDocument LaidOutDoc(string name)
        {
            var doc = Doc(name, Settings());
            RequireLivePanel(doc);
            var tree = doc.rootVisualElement.panel.visualTree;
            Layout(doc);
            if (tree.layout.width < 10 || tree.layout.height < 10)
            {
                tree.style.width = 800;
                tree.style.height = 600;
                Layout(doc);
            }
            if (tree.layout.width < 10) Assert.Ignore("The runtime panel has no size in this editor state.");
            return doc;
        }

        private static void Layout(UIDocument doc)
        {
            var panel = doc.rootVisualElement.panel;
            panel.GetType().GetMethod("ValidateLayout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(panel, null);
        }

        private static T Place<T>(UIDocument doc, T el, float left, float top, float width, float height) where T : VisualElement
        {
            el.style.position = Position.Absolute;
            el.style.left = left;
            el.style.top = top;
            el.style.width = width;
            el.style.height = height;
            doc.rootVisualElement.Add(el);
            Layout(doc);
            if (el.worldBound.width < 1) Assert.Ignore("Elements are not laid out in this editor state.");
            return el;
        }

        private static void RequirePointerState()
        {
            if (UnityMCP.Runtime.UitkPointerDispatch.PointerStateMode == UnityMCP.Runtime.UitkPointerDispatch.StateUnavailable)
                Assert.Ignore("No pointer-state hook in this Unity version.");
        }

        [Test]
        public void PointerClick_ReachesTheTarget_NotTheStaleHoveredElement()
        {
            RequirePointerState();
            var doc = LaidOutDoc("UitkClickTests Pointer");
            var decoy = Place(doc, new Button { name = "decoy" }, 300, 20, 120, 40);
            var btn = Place(doc, new Button { name = "play" }, 20, 20, 120, 40);
            int clicks = 0, decoyClicks = 0;
            btn.clicked += () => clicks++;
            decoy.clicked += () => decoyClicks++;
            var panel = doc.rootVisualElement.panel;
            // A stale "element under the pointer", as the last real (or another player's) pointer event leaves it.
            UnityMCP.Runtime.UitkPointerDispatch.Move(panel, decoy.worldBound.center, 0, dragging: false);

            using (var log = new UnityMCP.Runtime.UitkEventLog(panel))
            {
                var r = UnityMCP.Runtime.UitkPointerDispatch.Click(btn, btn.worldBound.center, 0, 1);
                Assert.AreEqual(1, clicks, "Button.clicked fired");
                Assert.AreEqual(0, decoyClicks, "the stale hovered Button must not be clicked");
                Assert.IsFalse(r.Covered);
                Assert.AreSame(btn, log.Entries.First(e => e.Event == "PointerDownEvent").Target);
                Assert.AreSame(btn, log.Entries.First(e => e.Event == "PointerUpEvent").Target);
            }
            Assert.IsNull(UnityMCP.Runtime.UitkPointerDispatch.CapturingElement(panel), "the click leaves no capture behind");
        }

        [Test]
        public void EditorUiInteract_PointerMode_ClicksTheButtonDespiteStaleHover()
        {
            RequirePointerState();
            var doc = LaidOutDoc("UitkClickTests Editor");
            var decoy = Place(doc, new Button { name = "ed-decoy" }, 300, 20, 120, 40);
            var btn = Place(doc, new Button { name = "ed-play" }, 20, 20, 120, 40);
            var label = new Label("Play");
            btn.Add(label);
            Layout(doc);
            int clicks = 0, decoyClicks = 0;
            btn.clicked += () => clicks++;
            decoy.clicked += () => decoyClicks++;
            UnityMCP.Runtime.UitkPointerDispatch.Move(doc.rootVisualElement.panel, decoy.worldBound.center, 0, dragging: false);
            using (var probe = new UitkClickProbe(label))
            {
                // ui_interact x/y picks the Label inside the Button; the Button captures and fires.
                var r = UitkSupport.Click(label, Info(doc), label.worldBound.center, 0, 1, "pointer");
                Assert.AreEqual(1, clicks);
                Assert.AreEqual(0, decoyClicks);
                Assert.AreEqual(true, probe.Activated);
                Assert.IsTrue(r.ContainsKey("pointerState"));
            }
        }

        [Test]
        public void PointerClick_ForeignCaptureDoesNotSwallowTheClick()
        {
            RequirePointerState();
            var doc = LaidOutDoc("UitkClickTests Capture");
            var other = Place(doc, new VisualElement { name = "scrollbar" }, 300, 200, 50, 50);
            var btn = Place(doc, new Button { name = "ok" }, 20, 20, 120, 40);
            var clicks = 0;
            btn.clicked += () => clicks++;
            var panel = doc.rootVisualElement.panel;
            other.CapturePointer(PointerId.mousePointerId);
            UnityMCP.Runtime.UitkPointerDispatch.Move(panel, other.worldBound.center, 0, dragging: false); // commits the pending capture
            Assert.AreSame(other, UnityMCP.Runtime.UitkPointerDispatch.CapturingElement(panel));

            var r = UnityMCP.Runtime.UitkPointerDispatch.Click(btn, btn.worldBound.center, 0, 1);
            Assert.AreEqual(1, clicks);
            Assert.AreSame(other, r.CaptureBefore, "reported, so a caller can tell another element held the pointer");
        }

        [Test]
        public void PointerClick_CoveredButton_IsReportedAndDoesNotFire()
        {
            RequirePointerState();
            var doc = LaidOutDoc("UitkClickTests Covered");
            var btn = Place(doc, new Button { name = "under" }, 20, 20, 120, 40);
            var cover = Place(doc, new VisualElement { name = "overlay" }, 0, 0, 400, 300);
            var clicks = 0;
            btn.clicked += () => clicks++;
            var r = UnityMCP.Runtime.UitkPointerDispatch.Click(btn, btn.worldBound.center, 0, 1);
            Assert.IsTrue(r.Covered);
            Assert.AreSame(cover, r.Picked);
            Assert.AreEqual(0, clicks, "a real click there would hit the overlay");
        }

        [Test]
        public void PlayerUiClick_PointerMode_ObservesTheClick_AndNamesWhereEventsWent()
        {
            RequirePointerState();
            var doc = LaidOutDoc("UitkClickTests PlayerUi");
            var decoy = Place(doc, new Button { name = "ptr-decoy" }, 300, 20, 120, 40);
            var btn = Place(doc, new Button { name = "ptr-play" }, 20, 20, 120, 40);
            var clicks = 0;
            btn.clicked += () => clicks++;
            UnityMCP.Runtime.UitkPointerDispatch.Move(doc.rootVisualElement.panel, decoy.worldBound.center, 0, dragging: false);

            var task = (System.Threading.Tasks.Task<object>)UnityMCP.Runtime.PlayerUi.Click(new Dictionary<string, object> { { "element", "#ptr-play" }, { "mode", "pointer" }, { "settleFrames", 0.0 } });
            Assert.IsTrue(task.IsCompleted, "settleFrames 0 completes synchronously");
            var d = (Dictionary<string, object>)task.Result;
            Assert.AreEqual(1, clicks);
            Assert.AreEqual(true, d["clickableInvoked"]);
            Assert.AreEqual("observed", d["outcome"]);
            CollectionAssert.Contains((List<object>)d["received"], "PointerDownEvent");
            var delivered = ((List<object>)d["deliveredTo"]).Cast<Dictionary<string, object>>().ToList();
            Assert.IsTrue(delivered.Any(x => (string)x["event"] == "PointerDownEvent" && ((string)x["target"]).EndsWith("Button#ptr-play")), "deliveredTo names the target");
            Assert.IsNotNull(d["pointerState"]);
        }

        [Test]
        public void PlayerUiClick_ParentStopsTheEvents_NotDeliveredNamesTheirTarget()
        {
            RequirePointerState();
            var doc = LaidOutDoc("UitkClickTests Stopped");
            var wall = Place(doc, new VisualElement { name = "wall" }, 0, 0, 400, 300);
            var btn = new Button { name = "stopped-btn" };
            btn.style.position = Position.Absolute;
            btn.style.left = 20; btn.style.top = 20; btn.style.width = 120; btn.style.height = 40;
            wall.Add(btn);
            Layout(doc);
            EventCallback<PointerDownEvent> stopDown = e => e.StopPropagation();
            EventCallback<PointerUpEvent> stopUp = e => e.StopPropagation();
            EventCallback<ClickEvent> stopClick = e => e.StopPropagation();
            wall.RegisterCallback(stopDown, TrickleDown.TrickleDown);
            wall.RegisterCallback(stopUp, TrickleDown.TrickleDown);
            wall.RegisterCallback(stopClick, TrickleDown.TrickleDown);
            // 2022.3 also sends compatibility mouse events to the target of the stopped pointer events.
            wall.RegisterCallback<MouseDownEvent>(e => e.StopPropagation(), TrickleDown.TrickleDown);
            wall.RegisterCallback<MouseUpEvent>(e => e.StopPropagation(), TrickleDown.TrickleDown);
            var clicks = 0;
            btn.clicked += () => clicks++;

            var task = (System.Threading.Tasks.Task<object>)UnityMCP.Runtime.PlayerUi.Click(new Dictionary<string, object> { { "element", "#stopped-btn" }, { "mode", "pointer" }, { "settleFrames", 0.0 } });
            var d = (Dictionary<string, object>)task.Result;
            Assert.AreEqual(0, clicks, "the parent intercepted the entire button press");
            Assert.AreEqual("not_delivered", d["outcome"]);
            Assert.IsEmpty((List<object>)d["received"]);
            var delivered = ((List<object>)d["deliveredTo"]).Cast<Dictionary<string, object>>().ToList();
            Assert.IsTrue(delivered.Any(x => ((string)x["target"]).EndsWith("Button#stopped-btn")), "the events were aimed at the Button");
        }

        [Test]
        public void Hover_DeliversPointerEnter_AndSetsHover()
        {
            RequirePointerState();
            var doc = LaidOutDoc("UitkClickTests Hover");
            var icon = Place(doc, new VisualElement { name = "buff-icon" }, 40, 40, 32, 32);
            var entered = 0;
            icon.RegisterCallback<PointerEnterEvent>(_ => entered++);
            UnityMCP.Runtime.UitkPointerDispatch.Move(doc.rootVisualElement.panel, icon.worldBound.center, 0, dragging: false);
            Assert.AreEqual(1, entered, "PointerEnterEvent");
            Assert.AreEqual(true, UnityMCP.Runtime.UitkPointerDispatch.IsHovered(icon), ":hover");
        }

        [Test]
        public void Drag_MovesASlider_AndAFailedDragLeavesNoCapture()
        {
            RequirePointerState();
            var doc = LaidOutDoc("UitkClickTests Drag");
            var slider = Place(doc, new Slider(0, 100) { name = "strength", value = 0 }, 20, 100, 300, 30);
            var panel = doc.rootVisualElement.panel;
            var dragger = slider.Q("unity-dragger");
            Assert.IsNotNull(dragger);
            var start = dragger.worldBound.center;
            var end = new Vector2(slider.worldBound.xMax - 5, start.y);

            var picked = UnityMCP.Runtime.UitkPointerDispatch.Pick(panel, start);
            UnityMCP.Runtime.UitkPointerDispatch.Move(panel, start, 0, dragging: false);
            UnityMCP.Runtime.UitkPointerDispatch.Down(picked, start, 0);
            Assert.IsNotNull(UnityMCP.Runtime.UitkPointerDispatch.CapturingElement(panel), "the slider's dragger captures the pointer");
            for (var i = 1; i <= 5; i++) UnityMCP.Runtime.UitkPointerDispatch.Move(panel, Vector2.Lerp(start, end, i / 5f), 0, dragging: true);
            UnityMCP.Runtime.UitkPointerDispatch.Up(panel, end, 0);
            Assert.Greater(slider.value, 50f, "dragged towards the high end");
            Assert.IsNull(UnityMCP.Runtime.UitkPointerDispatch.CapturingElement(panel));

            // A drag that fails midway (the control leaves the panel): the cleanup leaves nothing captured.
            slider.value = 0;
            Layout(doc);
            start = dragger.worldBound.center;
            picked = UnityMCP.Runtime.UitkPointerDispatch.Pick(panel, start);
            UnityMCP.Runtime.UitkPointerDispatch.Move(panel, start, 0, dragging: false);
            UnityMCP.Runtime.UitkPointerDispatch.Down(picked, start, 0);
            UnityMCP.Runtime.UitkPointerDispatch.Move(panel, start + new Vector2(20, 0), 0, dragging: true);
            slider.RemoveFromHierarchy();
            Assert.IsTrue(UnityMCP.Runtime.UitkPointerDispatch.EnsureReleased(panel, start, 0, upSent: false));
            Assert.IsNull(UnityMCP.Runtime.UitkPointerDispatch.CapturingElement(panel));
        }

        [Test]
        public void Drag_StopsWhenTheSliderLeavesThePanel_AndSendsNothingToWhatIsUnderThePoint()
        {
            RequirePointerState();
            var doc = LaidOutDoc("UitkClickTests DragAbort");
            // Under the slider: what the point would hit once the slider is gone.
            var bystander = Place(doc, new VisualElement { name = "bystander" }, 0, 80, 400, 80);
            var slider = Place(doc, new Slider(0, 100) { name = "abort-strength", value = 0 }, 20, 100, 300, 30);
            var panel = doc.rootVisualElement.panel;
            var dragger = slider.Q("unity-dragger");
            var start = dragger.worldBound.center;
            var end = new Vector2(slider.worldBound.xMax - 5, start.y);
            var picked = UnityMCP.Runtime.UitkPointerDispatch.Pick(panel, start);

            // A whole drag through the shared helper: value moved, the press arrived, nothing left captured.
            var full = UnityMCP.Runtime.UitkPointerDispatch.Drag(panel, picked, start, end, 0, 5, 1, _ => System.Threading.Tasks.Task.CompletedTask);
            Assert.IsTrue(full.IsCompleted);
            Assert.Greater(slider.value, 50f);
            Assert.IsNull(full.Result.Aborted);
            Assert.IsTrue(full.Result.Released);
            CollectionAssert.Contains(full.Result.Received, "PointerDownEvent");

            slider.value = 0;
            Layout(doc);
            start = dragger.worldBound.center;
            picked = UnityMCP.Runtime.UitkPointerDispatch.Pick(panel, start);
            int strayUps = 0, strayMoves = 0, waits = 0;
            bystander.RegisterCallback<PointerUpEvent>(_ => strayUps++, TrickleDown.TrickleDown);
            bystander.RegisterCallback<PointerMoveEvent>(_ => strayMoves++, TrickleDown.TrickleDown);
            var aborted = UnityMCP.Runtime.UitkPointerDispatch.Drag(panel, picked, start, end, 0, 5, 1, _ =>
            {
                // The slider leaves the panel midway (a screen change, a rebuilt list …).
                if (++waits == 3) { slider.RemoveFromHierarchy(); strayUps = strayMoves = 0; }
                return System.Threading.Tasks.Task.CompletedTask;
            });
            Assert.IsTrue(aborted.IsCompleted);
            StringAssert.Contains("left the panel", aborted.Result.Aborted);
            Assert.IsTrue(aborted.Result.Released);
            Assert.IsNull(UnityMCP.Runtime.UitkPointerDispatch.CapturingElement(panel));
            Assert.AreEqual(0, strayMoves, "no move after the slider left");
            Assert.AreEqual(0, strayUps, "the PointerUp did not go to the element under the point");
        }

        [Test]
        public void PlayerUiHover_HoveredElement_IsObserved_AndReportsWhatArrived()
        {
            RequirePointerState();
            var doc = LaidOutDoc("UitkClickTests HoverCmd");
            Place(doc, new VisualElement { name = "hover-buff" }, 40, 40, 32, 32);
            var task = (System.Threading.Tasks.Task<object>)UnityMCP.Runtime.PlayerUi.Pointer(new Dictionary<string, object> { { "action", "hover" }, { "element", "#hover-buff" }, { "settleFrames", 0.0 } });
            Assert.IsTrue(task.IsCompleted);
            var d = (Dictionary<string, object>)task.Result;
            Assert.AreEqual(true, d["hovered"]);
            Assert.AreEqual("observed", d["outcome"], ":hover is the reaction a hover asks for");
            CollectionAssert.Contains((List<object>)d["received"], "PointerEnterEvent");
        }

        // ─── player_ui_key ─────────────────────

        private static Dictionary<string, object> Key(Dictionary<string, object> args)
        {
            args["settleFrames"] = 0.0;
            var task = (System.Threading.Tasks.Task<object>)UnityMCP.Runtime.PlayerUi.Key(args);
            Assert.IsTrue(task.IsCompleted);
            return (Dictionary<string, object>)task.Result;
        }

        [Test]
        public void UiKey_NavigateNextAndTab_MoveFocusExactlyOnce()
        {
            var doc = LaidOutDoc("UitkClickTests Keys");
            var a = Place(doc, new Button { name = "card-a" }, 20, 20, 80, 30);
            var b = Place(doc, new Button { name = "card-b" }, 20, 60, 80, 30);
            var c = Place(doc, new Button { name = "card-c" }, 20, 100, 80, 30);
            a.Focus();
            if (doc.rootVisualElement.panel.focusController.focusedElement != a) Assert.Ignore("The runtime panel does not take focus in this editor state.");

            var d = Key(new Dictionary<string, object> { { "navigate", "next" } });
            Assert.AreSame(b, doc.rootVisualElement.panel.focusController.focusedElement, "next: A → B");
            Assert.AreEqual("observed", d["outcome"]);
            StringAssert.EndsWith("Button#card-b", (string)d["focusedAfter"]);

            Key(new Dictionary<string, object> { { "key", "tab" } });
            Assert.AreSame(c, doc.rootVisualElement.panel.focusController.focusedElement, "one Tab = one step (KeyDown + exactly one NavigationMove)");

            Key(new Dictionary<string, object> { { "key", "tab" }, { "modifiers", "shift" } });
            Assert.AreSame(b, doc.rootVisualElement.panel.focusController.focusedElement, "shift+tab goes back");

            Key(new Dictionary<string, object> { { "navigate", "down" } });
            Assert.AreSame(c, doc.rootVisualElement.panel.focusController.focusedElement, "player panels (NavigateFocusRing) move focus spatially: B → C below it");
        }

        [Test]
        public void UiKey_EnterReachesTheFocusedTextFieldsKeyDownHandler()
        {
            var doc = LaidOutDoc("UitkClickTests TextField");
            var field = Place(doc, new TextField { name = "lobby-code" }, 20, 20, 200, 30);
            var enters = 0;
            field.RegisterCallback<KeyDownEvent>(e => { if (e.keyCode == KeyCode.Return) enters++; }, TrickleDown.TrickleDown);
            var d = Key(new Dictionary<string, object> { { "key", "enter" }, { "element", "#lobby-code" }, { "focus", true } });
            Assert.AreEqual(1, enters, "the join callback sees Enter");
            Assert.AreNotEqual("not_delivered", d["outcome"]);
            CollectionAssert.Contains((List<object>)d["received"], "KeyDownEvent");
            CollectionAssert.DoesNotContain(((List<object>)d["dispatched"]).Cast<string>().ToList(), "NavigationSubmitEvent", "Enter never adds a submit on its own");
        }

        [Test]
        public void UiKey_ParentStopsTheKeys_IsNotDelivered()
        {
            var doc = LaidOutDoc("UitkClickTests KeyStopped");
            var wall = Place(doc, new VisualElement { name = "key-wall" }, 0, 0, 400, 300);
            var btn = new Button { name = "key-target" };
            btn.style.width = 120;
            btn.style.height = 40;
            wall.Add(btn);
            Layout(doc);
            wall.RegisterCallback<KeyDownEvent>(e => e.StopPropagation(), TrickleDown.TrickleDown);
            wall.RegisterCallback<KeyUpEvent>(e => e.StopPropagation(), TrickleDown.TrickleDown);
            var d = Key(new Dictionary<string, object> { { "key", "a" }, { "element", "#key-target" }, { "focus", true } });
            Assert.AreEqual("not_delivered", d["outcome"], "sent, but stopped on the way: not 'dispatched'");
            Assert.IsEmpty((List<object>)d["received"]);
            var delivered = ((List<object>)d["deliveredTo"]).Cast<Dictionary<string, object>>().ToList();
            Assert.IsTrue(delivered.Any(x => (string)x["event"] == "KeyDownEvent" && ((string)x["target"]).EndsWith("Button#key-target")), "deliveredTo names where it was sent");
        }

        [Test]
        public void UiKey_AVectorValueThatDoesNotChange_IsNoValueChange()
        {
            // A MinMaxSlider's value is a fresh {x,y} dictionary per snapshot: equal snapshots are no change.
            var doc = LaidOutDoc("UitkClickTests RangeKey");
            var range = Place(doc, new MinMaxSlider("Range", 0.25f, 0.75f, 0f, 1f) { name = "key-range" }, 20, 20, 300, 24);
            var d = Key(new Dictionary<string, object> { { "key", "a" }, { "element", "#key-range" } });
            var value = (Dictionary<string, object>)d["value"];
            Assert.AreEqual(UnityMCP.Runtime.UiFieldValue.Text(value["before"]), UnityMCP.Runtime.UiFieldValue.Text(value["after"]));
            Assert.AreEqual(new Vector2(0.25f, 0.75f), range.value, "nothing moved the range");
            Assert.AreEqual(false, ((Dictionary<string, object>)d["observed"])["valueChanged"], "the same vector in two snapshots is no value change");
        }

        [Test]
        public void UiKey_ToADocumentWhoseSharedFocusIsInAnotherDocument_IsRefused()
        {
            // Two documents on one PanelSettings share one focus: the named one must not take the other's keys.
            var ps = Settings();
            var menu = Doc("UitkClickTests Main Menu", ps, 1);
            var loading = Doc("UitkClickTests Loading Screen", ps, 0);
            RequireLivePanel(menu);
            RequireLivePanel(loading);
            Assert.AreSame(menu.rootVisualElement.panel, loading.rootVisualElement.panel);
            var tree = menu.rootVisualElement.panel.visualTree;
            Layout(menu);
            if (tree.layout.width < 10 || tree.layout.height < 10)
            {
                tree.style.width = 800;
                tree.style.height = 600;
                Layout(menu);
            }
            if (tree.layout.width < 10) Assert.Ignore("The runtime panel has no size in this editor state.");
            Place(menu, new Button { name = "menu-play" }, 20, 20, 120, 30);
            var cont = Place(loading, new Button { name = "loading-continue" }, 20, 80, 120, 30);
            var submits = 0;
            cont.RegisterCallback<NavigationSubmitEvent>(_ => submits++, TrickleDown.TrickleDown);
            cont.Focus();
            if (menu.rootVisualElement.panel.focusController.focusedElement != cont) Assert.Ignore("The runtime panel does not take focus in this editor state.");

            var r = UnityMCP.Runtime.PlayerUi.Key(new Dictionary<string, object> { { "document", "UitkClickTests Main Menu" }, { "submit", true }, { "settleFrames", 0.0 } });
            var d = r as Dictionary<string, object> ?? (Dictionary<string, object>)((System.Threading.Tasks.Task<object>)r).Result;
            Assert.AreEqual("ELEMENT_NOT_FOUND", d["code"]);
            StringAssert.Contains("UitkClickTests Loading Screen", (string)d["error"]);
            Assert.AreEqual(0, submits, "nothing was sent to the other document's element");
        }

        [Test]
        public void UiKey_NavigateLeftChangesAFocusedSlider()
        {
            var doc = LaidOutDoc("UitkClickTests SliderKey");
            var slider = Place(doc, new Slider(0, 1) { name = "music", value = 0.55f }, 20, 20, 200, 30);
            var d = Key(new Dictionary<string, object> { { "navigate", "left" }, { "element", "#music" }, { "focus", true } });
            Assert.Less(slider.value, 0.55f, "the slider handles NavigationMove left");
            Assert.AreEqual("observed", d["outcome"]);
        }
#endif
    }
}

#endif
