// PlayerUiTests — the development-player UI Toolkit commands (player_ui_query /
// player_ui_click / player_ui_scroll) against live runtime panels: which
// UIDocument owns an element when several share one PanelSettings, panel
// overlays (dropdown rows, tooltips on the panel root), transparent but
// reachable controls, escaped paths, self-dismissing popups and WheelEvent
// scrolling. Pointer events are routed by position, so every test forces a
// layout pass first; without a live panel (or a usable screen) it is ignored.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEngine;
using UnityEngine.UIElements;

using UnityMCP.Runtime;

using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class PlayerUiTests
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

        // ─── Helpers ───────────────────────────────────────────────────

        private PanelSettings Settings(string name, bool theme = true)
        {
            var ps = ScriptableObject.CreateInstance<PanelSettings>();
            ps.name = name;
            ps.scaleMode = PanelScaleMode.ConstantPixelSize;
            ps.scale = 1f;
            if (theme)
            {
                var t = UitkPanels.BuiltinTheme();
                if (t == null) Assert.Ignore("No built-in UI Toolkit theme in this editor.");
                ps.themeStyleSheet = t;
            }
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
            if (d.rootVisualElement == null || d.rootVisualElement.panel == null)
                Assert.Ignore("UIDocuments have no live panel in this editor state.");
            return d;
        }

        private static T Place<T>(T e, float x, float y, float w, float h) where T : VisualElement
        {
            e.style.position = Position.Absolute;
            e.style.left = x;
            e.style.top = y;
            e.style.width = w;
            e.style.height = h;
            return e;
        }

        /// <summary>Styles + layout now: picking and position-routed pointer events need geometry.</summary>
        private static void Layout(UIDocument d)
        {
            UitkPanels.UpdatePanel(d.rootVisualElement.panel);
            UitkPanels.UpdatePanel(d.rootVisualElement.panel);
        }

        private static void RequireScreen()
        {
            if (Screen.width < 420 || Screen.height < 320) Assert.Ignore($"The editor reports a {Screen.width}x{Screen.height} screen: too small for on-screen checks.");
        }

#if UNITY_MCP_HAS_INPUTSYSTEM
        [TestCase(false)]
        [TestCase(true)]
        public void PlayerInput_NavigationReportsFocusAfterGameProcessesInput(bool keyboard)
        {
#if !ENABLE_INPUT_SYSTEM
            Assert.Ignore("Active Input Handling excludes the Input System package (Player Settings > Active Input Handling: Both or Input System Package), so its devices never update.");
#endif
            var doc = Doc("Input journey", Settings("Input journey panel"));
            var courses = new Button { name = "Courses" };
            var search = new TextField { name = "Search" };
            var play = new Button { name = "Play" };
            var controls = new VisualElement[] { courses, search, play };
            foreach (var control in controls) doc.rootVisualElement.Add(control);
            Layout(doc);
            courses.Focus();
            Layout(doc);
            var index = 0;
            var submitted = false;
            try
            {
                Dictionary<string, object> Press(bool accept)
                {
                    var args = keyboard ? Args("action", "key_press", "key", accept ? "enter" : "down")
                        : Args("action", "gamepad", "button", accept ? "South" : "D-pad Down");
                    var call = (Task<object>)PlayerInput.Run(args);
                    var wasPressed = false;
                    for (var frame = 0; frame < 12 && !call.IsCompleted; frame++)
                    {
                        UnityEngine.InputSystem.InputSystem.Update();
                        // Editor updates change devices, but InputActionState ignores them. This fixture's
                        // Update polls real control edges; the standalone smoke uses InputSystemUIInputModule.
                        bool pressed;
                        if (keyboard)
                        {
                            var device = UnityEngine.InputSystem.Keyboard.current;
                            pressed = (accept ? device.enterKey : device.downArrowKey).isPressed;
                        }
                        else
                        {
                            var device = UnityEngine.InputSystem.Gamepad.current;
                            pressed = (accept ? device.buttonSouth : device.dpad.down).isPressed;
                        }
                        if (pressed && !wasPressed)
                        {
                            if (accept) submitted = doc.rootVisualElement.panel.focusController.focusedElement == play;
                            else
                            {
                                controls[++index].Focus();
                                Layout(doc);
                            }
                        }
                        wasPressed = pressed;
                        PlayerBridge.CompleteFrameWaiters();
                    }
                    Assert.IsTrue(call.IsCompleted);
                    var result = (Dictionary<string, object>)call.Result;
                    Assert.AreEqual("observed", result["outcome"]);
                    Assert.AreEqual(keyboard ? "UnityMCPKeyboard" : "UnityMCPGamepad",
                        ((Dictionary<string, object>)result["inputDevice"])["name"]);
                    return result;
                }
                var first = Press(false);
                StringAssert.Contains("Courses", (string)first["focusedBefore"]);
                StringAssert.Contains("Search", (string)first["focusedAfterFrame"]);
                var second = Press(false);
                StringAssert.Contains("Search", (string)second["focusedBefore"]);
                StringAssert.Contains("Play", (string)second["focusedAfterFrame"]);
                Press(true);
                Assert.IsTrue(submitted, "Submit went to the control reached through both direction inputs");
            }
            finally
            {
                PlayerBridge.CancelFrameWaiters();
                PlayerInput.EndSession();
            }
        }
#endif

        private static Dictionary<string, object> Args(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (var i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        /// <summary>A command result; settleFrames 0 makes the click/scroll Task complete synchronously.</summary>
        private static Dictionary<string, object> Run(object r)
        {
            if (r is Task<object> t)
            {
                Assert.IsTrue(t.IsCompleted, "settleFrames 0 completes synchronously");
                return (Dictionary<string, object>)t.Result;
            }
            return (Dictionary<string, object>)r;
        }

        private static List<Dictionary<string, object>> Elements(Dictionary<string, object> q) =>
            ((List<object>)q["elements"]).Cast<Dictionary<string, object>>().ToList();

        private static Dictionary<string, object> One(params object[] queryArgs)
        {
            var els = Elements((Dictionary<string, object>)PlayerUi.Query(Args(queryArgs)));
            Assert.AreEqual(1, els.Count, "exactly one match for " + string.Join(" ", queryArgs));
            return els[0];
        }

        private static Vector2 ImageCenter(Dictionary<string, object> element, float fx = 0.5f, float fy = 0.5f)
        {
            if (!(element.TryGetValue("imageRect", out var r) && r is Dictionary<string, object> rect)) { Assert.Ignore("No screen mapping for the test panel."); return default; }
            return new Vector2((float)((double)rect["x"] + (double)rect["width"] * fx), (float)((double)rect["y"] + (double)rect["height"] * fy));
        }

        private static Dictionary<string, object> ClickAt(Vector2 image, string mode = "pointer") =>
            Run(PlayerUi.Click(Args("x", (double)image.x, "y", (double)image.y, "space", "image", "mode", mode, "settleFrames", 0)));

        private static List<string> Received(Dictionary<string, object> r) => ((List<object>)r["received"]).Cast<string>().ToList();

        private static Dictionary<string, object> Dict(Dictionary<string, object> d, string key) => (Dictionary<string, object>)d[key];

        // ─── Shared panels ─────────────────────────────────────────────

        [Test]
        public void SharedPanel_CoordinateClick_AttributesTheOwningDocument_AndProbesTheRightRoot()
        {
            var ps = Settings("Shared Panel");
            var loading = Doc("Loading Screen", ps, sortingOrder: 10);
            var menu = Doc("Main Menu", ps);
            Assert.AreSame(loading.rootVisualElement.panel, menu.rootVisualElement.panel, "documents sharing a PanelSettings share one panel");
            loading.rootVisualElement.pickingMode = PickingMode.Ignore; // a loading screen sorted over the menu, hidden

            var playClicks = 0;
            var play = Place(new Button(() => playClicks++) { name = "menu-play", text = "Play" }, 20, 20, 120, 40);
            var apply = Place(new Button { name = "menu-apply", text = "Apply" }, 20, 80, 120, 40);
            apply.SetEnabled(false);
            var cardClicks = 0;
            var card = Place(new VisualElement { name = "menu-card" }, 20, 140, 120, 40);
            card.RegisterCallback<ClickEvent>(_ => cardClicks++);
            menu.rootVisualElement.Add(play);
            menu.rootVisualElement.Add(apply);
            menu.rootVisualElement.Add(card);
            Layout(menu);

            var r = ClickAt(ImageCenter(One("element", "#menu-play")));
            Assert.IsFalse(r.ContainsKey("code"), r.ContainsKey("error") ? (string)r["error"] : null);
            var element = Dict(r, "element");
            Assert.AreEqual("Main Menu", element["document"], "owner by ancestry, not the first document on the shared panel");
            Assert.AreEqual("Button#menu-play", element["path"], "relative to the Main Menu root, no panel-root segments");
            CollectionAssert.Contains(Received(r), "PointerDownEvent");
            CollectionAssert.Contains(Received(r), "PointerUpEvent");
            Assert.AreEqual(true, r["clickableInvoked"]);
            Assert.AreEqual(1, playClicks);
            Assert.AreEqual("Main Menu", Dict(r, "elementAfter")["document"]);

            // The returned path is a selector for the same element.
            var again = Run(PlayerUi.Click(Args("element", element["path"], "mode", "pointer", "settleFrames", 0)));
            Assert.AreEqual("Button#menu-play", Dict(again, "element")["path"]);
            Assert.AreEqual(2, playClicks);

            var denied = ClickAt(ImageCenter(One("element", "#menu-apply")));
            Assert.AreEqual("ELEMENT_DISABLED", denied["code"]);
            Assert.AreEqual("Main Menu", Dict(denied, "element")["document"]);

            // auto on a ClickEvent-only card: the native ClickEvent is seen on the panel root, so no second one is synthesized.
            var auto = ClickAt(ImageCenter(One("element", "#menu-card")), "auto");
            Assert.AreEqual(1, cardClicks, "the card's handler runs once (a missed native ClickEvent used to add a synthesized second one)");
            CollectionAssert.Contains(Received(auto), "ClickEvent");
        }

        [Test]
        public void Click_ArrivingHostFormAndLaterUserClickCannotActivateTheOriginalCall()
        {
            var doc = Doc("Arriving host form", Settings("Host panel"));
            var host = Place(new Button { name = "join-button" }, 10, 10, 120, 40);
            var requests = 0;
            host.clicked += () => requests++;
            var root = doc.rootVisualElement;
            root.Add(host);
            var form = new VisualElement { name = "host-form" };
            EventCallback<PointerDownEvent> presenting = e =>
            {
                root.Add(form);
                for (var n = 0; n < 12; n++) form.Add(new Label("Incoming row " + n));
                e.StopImmediatePropagation();
            };
            root.RegisterCallback(presenting, TrickleDown.TrickleDown);
            Layout(doc);
            var pending = (Task<object>)PlayerUi.Click(Args("name", "join-button", "mode", "pointer", "settleFrames", 1));
            Assert.IsFalse(pending.IsCompleted);
            Assert.AreEqual(0, requests);
            root.UnregisterCallback(presenting, TrickleDown.TrickleDown);
            // A separate input on the now-settled button is genuine, but belongs to the later caller.
            var later = Run(PlayerUi.Click(Args("name", "join-button", "mode", "submit", "settleFrames", 0)));
            Assert.AreEqual(true, later["clickableInvoked"]);
            Assert.AreEqual(1, requests);
            PlayerBridge.CompleteFrameWaiters();
            var original = (Dictionary<string, object>)pending.Result;
            Assert.Greater(Convert.ToInt32(Dict(original, "observed")["documentChanges"]), 0);
            Assert.AreEqual("delivered", original["dispatchOutcome"], "the original PointerUp reached the button");
            Assert.AreEqual("dispatched", original["outcome"]);
            Assert.AreEqual(false, original["clickableInvoked"]);
            Assert.AreEqual(0, Dict(original, "buttonAction")["invocations"]);
            Assert.IsFalse(original.ContainsKey("observedBy"));
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator Click_InvocationAndOwnedCoroutineClosingDocumentAreSeparateObservations()
        {
            yield return new UnityEngine.TestTools.EnterPlayMode();
            yield return ExerciseCoroutineButtonInPlayMode();
            yield return new UnityEngine.TestTools.ExitPlayMode();
        }

        // Create every captured object after entering Play Mode. A test iterator's
        // compiler-generated closure does not survive the domain reload.
        private static System.Collections.IEnumerator ExerciseCoroutineButtonInPlayMode()
        {
            var fixture = new PlayerUiTests();
            try
            {
                yield return fixture.ExerciseCoroutineButton();
            }
            finally { fixture.TearDown(); }
        }

        private System.Collections.IEnumerator ExerciseCoroutineButton()
        {
            var doc = Doc("Workshop browser", Settings("Load panel"));
            var starts = 0;
            var completions = 0;
            System.Collections.IEnumerator Load()
            {
                starts++;
                yield return null;
                doc.enabled = false;
                completions++;
            }
            var load = Place(new Button(() => doc.StartCoroutine(Load())) { name = "load" }, 20, 20, 120, 40);
            doc.rootVisualElement.Add(load);
            Layout(doc);
            var call = (Task<object>)PlayerUi.Click(Args("name", "load", "mode", "auto", "settleFrames", 2));
            Assert.AreEqual(1, starts, "one pointer gesture started exactly one owned coroutine");
            Assert.AreEqual(0, completions, "callback invocation precedes completion");
            for (int n = 0; n < 5 && completions == 0; n++) yield return null;
            Assert.AreEqual(1, completions);
            PlayerBridge.CompleteFrameWaiters();
            Assert.IsTrue(call.IsCompleted, "the dispatch settled before its result was read");
            var result = (Dictionary<string, object>)call.Result;
            Assert.AreEqual("observed", result["outcome"]);
            Assert.AreEqual("delivered", result["dispatchOutcome"]);
            Assert.AreEqual(false, result["synthesizedClickEvent"]);
            var action = Dict(result, "buttonAction");
            Assert.AreEqual(1, action["invocations"]);
            Assert.AreEqual("unverified", action["completion"], "only the fixture knows whether its load completed");
            Assert.AreEqual(true, action["targetDetached"]);
            Assert.AreEqual(true, action["ownerDetached"]);
            Assert.IsNull(result["elementAfter"]);
        }

        // ─── Transparent controls ──────────────────────────────────────

        [Test]
        public void TransparentSliderTracker_IsReachable_AndTheCapturedUpIsReported()
        {
            RequireScreen();
            var ps = Settings("Slider Panel");
            var doc = Doc("Replay Doc", ps);
            var slider = Place(new Slider(0, 1) { name = "replay-slider" }, 20, 20, 300, 30);
            doc.rootVisualElement.Add(slider);
            Layout(doc);
            var tracker = slider.Q("unity-tracker");
            Assert.IsNotNull(tracker);
            tracker.style.opacity = 0f; // decorated: not drawn, still hit by the pointer
            Layout(doc);
            var changes = 0;
            slider.RegisterValueChangedCallback(_ => changes++);

            var described = One("element", "#unity-tracker", "document", "Replay Doc");
            Assert.AreEqual(true, described["transparent"]);
            Assert.AreEqual(true, described["hitTestable"]);
            Assert.AreEqual(false, described["visible"]);

            var r = ClickAt(ImageCenter(described, 0.75f, 0.5f));
            Assert.IsFalse(r.ContainsKey("code"), r.ContainsKey("error") ? (string)r["error"] : null);
            Assert.Greater(slider.value, 0.5f, "the slider jumped to the clicked point");
            Assert.AreEqual(1, changes, "the value moved exactly once");
            var received = Received(r);
            CollectionAssert.Contains(received, "PointerDownEvent");
            Assert.IsTrue(received.Any(x => x == "PointerUpEvent" || x.StartsWith("PointerUpEvent (captured by ", StringComparison.Ordinal)), string.Join(", ", received));

            // Selector mode: allowed with a warning while the pointer reaches its center.
            var bySelector = Run(PlayerUi.Click(Args("element", "#unity-tracker", "mode", "pointer", "settleFrames", 0)));
            Assert.IsFalse(bySelector.ContainsKey("code"), bySelector.ContainsKey("error") ? (string)bySelector["error"] : null);
            StringAssert.Contains("transparent", (string)bySelector["warning"]);

            // display:none / visibility:hidden still refuse a selector click.
            tracker.style.visibility = Visibility.Hidden;
            Layout(doc);
            Assert.AreEqual("ELEMENT_HIDDEN", Run(PlayerUi.Click(Args("element", "#unity-tracker", "settleFrames", 0)))["code"]);
        }

        // ─── Focus diagnostics ─────────────────────────────────────────

        [Test]
        public void FocusedElement_IsReportedOncePerPanel_WithItsOwner()
        {
            var ps = Settings("Focus Panel");
            var a = Doc("Focus Doc A", ps, 2);
            var b = Doc("Focus Doc B", ps, 1);
            Doc("Focus Doc C", ps, 0);
            var btn = Place(new Button { name = "focus-button", text = "Settings", focusable = true }, 10, 10, 100, 30);
            b.rootVisualElement.Add(btn);
            Layout(b);
            btn.Focus();
            if (b.rootVisualElement.panel.focusController.focusedElement != btn) Assert.Ignore("Focus did not move in this editor state.");

            List<Dictionary<string, object>> Focused() => ((List<object>)((Dictionary<string, object>)PlayerUi.Query(Args()))["focusedElements"])
                .Cast<Dictionary<string, object>>().Where(f => (string)f["panel"] == "Focus Panel").ToList();
            var focused = Focused();
            Assert.AreEqual(1, focused.Count, "one entry per panel, not per document sharing it");
            Assert.AreEqual("Focus Doc B", focused[0]["document"]);
            Assert.AreEqual("Button#focus-button", focused[0]["path"]);
            Assert.AreEqual("document", focused[0]["owner"]);
            var overlayOnly = Run(PlayerUi.Key(Args("scope", "overlays", "submit", true, "settleFrames", 0)));
            Assert.AreEqual("ELEMENT_NOT_FOUND", overlayOnly["code"]);
            Assert.Throws<PlayerCommandException>(() => PlayerUi.Key(Args("scope", "documents", "document", "(panel)", "submit", true)));

            var overlay = Place(new VisualElement { name = "overlay-focus", focusable = true }, 200, 10, 50, 30);
            a.rootVisualElement.panel.visualTree.Add(overlay);
            Layout(a);
            overlay.Focus();
            if (a.rootVisualElement.panel.focusController.focusedElement != overlay) Assert.Ignore("Focus did not move to the overlay.");
            focused = Focused();
            Assert.AreEqual(1, focused.Count);
            Assert.IsNull(focused[0]["document"]);
            Assert.AreEqual("panelOverlay", focused[0]["owner"]);
            Assert.AreEqual("VisualElement#overlay-focus", focused[0]["path"]);
            var documentOnly = Run(PlayerUi.Key(Args("scope", "documents", "document", "Focus Doc B", "submit", true, "settleFrames", 0)));
            Assert.AreEqual("ELEMENT_NOT_FOUND", documentOnly["code"]);
            btn.Focus();
            int leaked = 0;
            overlay.RegisterCallback<KeyDownEvent>(_ => leaked++);
            overlay.RegisterCallback<KeyUpEvent>(_ => leaked++);
            btn.RegisterCallback<KeyDownEvent>(_ => overlay.Focus());
            var typing = (Task<object>)PlayerUi.Key(Args("scope", "documents", "document", "Focus Doc B", "typeText", "ab", "settleFrames", 0));
            Assert.Throws<PlayerCommandException>(() => typing.GetAwaiter().GetResult());
            Assert.AreEqual(0, leaked, "no later key reaches an overlay after a focus change");
        }

        // ─── Panel overlays ────────────────────────────────────────────

        [Test]
        public void PanelRootOverlay_IsListedOnce_ScopedAndClickable()
        {
            var ps = Settings("Overlay Panel");
            var a = Doc("Overlay Doc A", ps, 1);
            Doc("Overlay Doc B", ps, 0);
            var tooltip = Place(new VisualElement(), 220, 20, 120, 30);
            tooltip.AddToClassList("overlay-tooltip");
            var downs = 0;
            tooltip.RegisterCallback<PointerDownEvent>(_ => downs++);
            a.rootVisualElement.panel.visualTree.Add(tooltip);
            Layout(a);

            var el = One("element", ".overlay-tooltip");
            Assert.IsNull(el["document"]);
            Assert.AreEqual("panelOverlay", el["owner"]);
            Assert.AreEqual("Overlay Panel", el["panel"]);
            Assert.AreEqual("VisualElement.overlay-tooltip", el["path"], "the overlay root by type + class: its index shifts as documents come and go");
            Assert.IsTrue(el.ContainsKey("imageRect"));
            One("element", el["path"]);
            One("element", ".overlay-tooltip", "document", "(panel)");
            One("element", ".overlay-tooltip", "scope", "overlays");
            Assert.AreEqual(0, Elements((Dictionary<string, object>)PlayerUi.Query(Args("element", ".overlay-tooltip", "document", "Overlay Doc A"))).Count);
            Assert.AreEqual(0, Elements((Dictionary<string, object>)PlayerUi.Query(Args("element", ".overlay-tooltip", "scope", "documents"))).Count);

            var r = Run(PlayerUi.Click(Args("element", ".overlay-tooltip", "mode", "pointer", "settleFrames", 0)));
            Assert.IsFalse(r.ContainsKey("code"), r.ContainsKey("error") ? (string)r["error"] : null);
            Assert.AreEqual(1, downs);
            CollectionAssert.Contains(Received(r), "PointerDownEvent");
            Assert.AreEqual("panelOverlay", Dict(r, "element")["owner"]);
        }

        [Test]
        public void DropdownRows_AreMenuItems_FoundByText_AndGuarded()
        {
            RequireScreen();
            var ps = Settings("Dropdown Panel");
            var a = Doc("Settings Doc", ps, 1);
            Doc("Loading Doc", ps, 0);
            var tree = a.rootVisualElement.panel.visualTree;
            var menu = Place(new VisualElement(), 0, 0, 400, 300);
            menu.AddToClassList(GenericDropdownMenu.ussClassName);
            var row = Place(new VisualElement(), 40, 40, 160, 24);
            row.AddToClassList(GenericDropdownMenu.itemUssClassName);
            var label = new Label("800 x 600") { pickingMode = PickingMode.Ignore };
            label.AddToClassList(GenericDropdownMenu.labelUssClassName);
            row.Add(label);
            menu.Add(row);
            tree.Add(menu);
            var rowDowns = 0;
            row.RegisterCallback<PointerDownEvent>(_ => rowDowns++);
            Layout(a);

            var q = (Dictionary<string, object>)PlayerUi.Query(Args("text", "800"));
            var first = Elements(q)[0];
            Assert.AreEqual("menuItem", first["kind"], "the row comes before its label");
            Assert.AreEqual("800 x 600", first["text"]);
            Assert.IsNull(first["document"]);
            Assert.AreEqual("panelOverlay", first["owner"]);
            Assert.AreEqual(true, ((Dictionary<string, object>)first["overlay"])["popup"]);
            Assert.AreEqual("menuItem", One("element", first["path"])["kind"], "the overlay path round-trips");

            var listed = Elements((Dictionary<string, object>)PlayerUi.Query(Args("limit", 500))).Where(e => (string)e["kind"] == "menuItem").ToList();
            Assert.AreEqual(1, listed.Count, "listed as an interactable, once although two documents share the panel");
            Assert.IsFalse(Elements((Dictionary<string, object>)PlayerUi.Query(Args("text", "800", "scope", "documents"))).Any());
            var overlays = (List<object>)q["overlays"];
            Assert.IsTrue(overlays.Cast<Dictionary<string, object>>().Any(o => (bool)o["popup"]), "diagnostics list the open popup");

            Assert.AreEqual("INVALID_ARGS", Run(PlayerUi.Click(Args("text", "800", "mode", "submit", "settleFrames", 0)))["code"], "submit applies the highlighted row, not this one");

            // A click on the label (picking ignored) is taken by the row.
            var r = Run(PlayerUi.Click(Args("element", "." + GenericDropdownMenu.labelUssClassName, "mode", "pointer", "settleFrames", 0)));
            Assert.IsFalse(r.ContainsKey("code"), r.ContainsKey("error") ? (string)r["error"] : null);
            Assert.AreEqual(1, rowDowns);
            CollectionAssert.Contains(Received(r), "PointerDownEvent");
            Assert.AreEqual("menuItem", Dict(r, "receiver")["kind"]);

            // A row covered (scrolled out of the popup viewport, or under something) is refused.
            var cover = Place(new VisualElement(), 30, 30, 200, 60);
            menu.Add(cover);
            Layout(a);
            var blocked = Run(PlayerUi.Click(Args("text", "800", "settleFrames", 0)));
            Assert.AreEqual("ELEMENT_BLOCKED", blocked["code"]);
            Assert.AreEqual(1, rowDowns, "nothing dispatched");
        }

        [Test]
        public void RealGenericDropdownMenu_RowsAreFoundOnThePanelRoot()
        {
            var ps = Settings("Real Dropdown Panel");
            var doc = Doc("Real Settings Doc", ps);
            var anchor = Place(new Button { name = "resolution-anchor", text = "Resolution" }, 20, 20, 160, 24);
            doc.rootVisualElement.Add(anchor);
            Layout(doc);
            var menu = new GenericDropdownMenu();
            menu.AddItem("800 x 600", false, () => { });
            menu.AddItem("1280 x 720", true, () => { });
            var drop = typeof(GenericDropdownMenu).GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .Where(m => m.Name == "DropDown").OrderBy(m => m.GetParameters().Length).FirstOrDefault(m => m.GetParameters().Length >= 2 && m.GetParameters()[0].ParameterType == typeof(Rect));
            if (drop == null) Assert.Ignore("GenericDropdownMenu.DropDown(Rect, VisualElement, …) not found.");
            var ps0 = drop.GetParameters();
            var callArgs = new object[ps0.Length];
            callArgs[0] = anchor.worldBound;
            callArgs[1] = anchor;
            for (var i = 2; i < ps0.Length; i++) callArgs[i] = ps0[i].HasDefaultValue ? ps0[i].DefaultValue : (ps0[i].ParameterType.IsValueType ? Activator.CreateInstance(ps0[i].ParameterType) : null);
            drop.Invoke(menu, callArgs);
            Layout(doc);
            var container = menu.contentContainer;
            var top = container;
            while (top != null && top.parent != doc.rootVisualElement.panel.visualTree) top = top.parent;
            if (top == null) Assert.Ignore("The menu did not mount on the panel root (no theme style sheet on the visual tree).");

            var rows = Elements((Dictionary<string, object>)PlayerUi.Query(Args("text", "x 600", "includeHidden", true))).Where(e => (string)e["kind"] == "menuItem").ToList();
            Assert.AreEqual(1, rows.Count);
            Assert.IsNull(rows[0]["document"]);
            var checkedRow = Elements((Dictionary<string, object>)PlayerUi.Query(Args("text", "1280", "includeHidden", true))).First(e => (string)e["kind"] == "menuItem");
            if (checkedRow.ContainsKey("checked")) Assert.AreEqual(true, checkedRow["checked"], "the selected row carries the :checked pseudo state");
            top.RemoveFromHierarchy();
        }

        // ─── Self-dismissing popups ────────────────────────────────────

        [Test]
        public void OverlayRemovedOnPointerDown_IsObserved_WithLifecycle_AndLeavesNoButtonPressed()
        {
            var ps = Settings("Popup Panel");
            var a = Doc("Inspector Doc", ps, 1);
            var b = Doc("Other Doc", ps, 0);
            var popup = Place(new VisualElement(), 200, 40, 150, 80);
            popup.AddToClassList("dismissing-popup");
            popup.RegisterCallback<PointerDownEvent>(e =>
            {
                e.StopPropagation(); // stopped at the target: the root-level probe still saw it
                popup.RemoveFromHierarchy();
            });
            a.rootVisualElement.panel.visualTree.Add(popup);
            var clicks = 0;
            var next = Place(new Button(() => clicks++) { name = "next-button", text = "Next" }, 20, 200, 100, 30);
            b.rootVisualElement.Add(next);
            Layout(a);

            var r = ClickAt(ImageCenter(One("element", ".dismissing-popup")), "auto");
            Assert.AreEqual("observed", r["outcome"]);
            CollectionAssert.Contains(Received(r), "PointerDownEvent");
            Assert.AreEqual(true, r["targetDetached"]);
            StringAssert.Contains("PointerDownEvent", (string)r["lifecycle"]);
            var dispatched = ((List<object>)r["dispatched"]).Cast<string>().ToList();
            CollectionAssert.Contains(dispatched, "PointerUpEvent not dispatched: target detached");
            Assert.AreEqual(false, r["synthesizedClickEvent"], "no ClickEvent for a detached target");
            Assert.IsNull(r["elementAfter"]);
            var closed = (List<object>)((Dictionary<string, object>)Dict(r, "observed")["overlays"])["closed"];
            Assert.AreEqual(1, closed.Count);

            var stateType = typeof(VisualElement).Assembly.GetType("UnityEngine.UIElements.PointerDeviceState");
            var pressed = stateType?.GetMethod("GetPressedButtons", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
            if (pressed != null) Assert.AreEqual(0, (int)pressed.Invoke(null, new object[] { PointerId.mousePointerId }), "the skipped PointerUp still released UI Toolkit's button state");

            Layout(b);
            var after = Run(PlayerUi.Click(Args("element", "#next-button", "mode", "pointer", "settleFrames", 0)));
            Assert.AreEqual(true, after["clickableInvoked"]);
            Assert.AreEqual(1, clicks);
        }

        // ─── Escaped paths ─────────────────────────────────────────────

        [Test]
        public void DottedNames_HierarchyChildren_AndDuplicates_RoundTrip()
        {
            var ps = Settings("Paths Panel");
            var a = Doc("Workshop Doc", ps, 1);
            var b = Doc("Palette Doc", ps, 0);
            var scroll = Place(new ScrollView { name = "item-list" }, 10, 10, 200, 150);
            var tile = new Button { name = "palette-tile.mossy_rock", text = "Mossy Rock" };
            scroll.Add(tile);
            var item = new VisualElement(); // an unnamed list item (a dropdown row is one): its logical parent is the ScrollView
            item.AddToClassList("palette-item");
            scroll.Add(item);
            var hierarchyOnly = new VisualElement();
            hierarchyOnly.AddToClassList("palette-hierarchy-child");
            scroll.hierarchy.Add(hierarchyOnly); // not in the content container: IndexOf would say -1
            a.rootVisualElement.Add(scroll);
            a.rootVisualElement.Add(Place(new Button { name = "duplicate-button", text = "Dup A" }, 220, 10, 80, 30));
            b.rootVisualElement.Add(Place(new Button { name = "duplicate-button", text = "Dup B" }, 220, 60, 80, 30));
            Layout(a);

            var path = (string)One("name", "palette-tile.mossy_rock")["path"];
            StringAssert.EndsWith("Button#palette-tile\\.mossy_rock", path);
            Assert.AreEqual("palette-tile.mossy_rock", One("element", path)["name"]);
            Assert.AreEqual("palette-tile.mossy_rock", One("element", "#palette-tile\\.mossy_rock")["name"], "hand-written escaped selector");
            Assert.AreEqual("palette-tile.mossy_rock", One("element", path.Replace("\\.", "."))["name"], "the unescaped path of earlier versions still resolves exactly");
            var click = Run(PlayerUi.Click(Args("element", path, "mode", "pointer", "settleFrames", 0)));
            Assert.AreEqual("palette-tile.mossy_rock", Dict(click, "element")["name"]);

            var childPath = (string)One("className", "palette-hierarchy-child", "includeHidden", true)["path"];
            StringAssert.DoesNotContain("[-1]", childPath);
            Assert.AreEqual("palette-hierarchy-child", ((List<object>)One("element", childPath, "includeHidden", true)["classes"])[0]);
            var itemPath = (string)One("className", "palette-item", "includeHidden", true)["path"];
            Assert.AreEqual("ScrollView#item-list/VisualElement[1]", itemPath, "the index counts within the content container");
            Assert.AreEqual("palette-item", ((List<object>)One("element", itemPath, "includeHidden", true)["classes"])[0]);

            Assert.AreEqual(2, (int)((Dictionary<string, object>)PlayerUi.Query(Args("element", "#duplicate-button")))["total"]);
            Assert.AreEqual("Dup B", One("element", "#duplicate-button", "document", "Palette Doc")["text"]);
        }

        // ─── player_ui_scroll ──────────────────────────────────────────

        [Test]
        public void Scroll_WheelEventMovesTheScrollView_ReportsLimits_AndRefusesACoveredViewport()
        {
            RequireScreen();
            var ps = Settings("Scroll Panel");
            var doc = Doc("Brushes Doc", ps);
            var sv = Place(new ScrollView { name = "brush-list" }, 20, 20, 200, 120);
            for (var i = 0; i < 20; i++) sv.Add(new Label("row-" + i) { style = { height = 30 } });
            doc.rootVisualElement.Add(sv);
            var plain = Place(new VisualElement { name = "plain-box" }, 260, 20, 60, 60);
            doc.rootVisualElement.Add(plain);
            Layout(doc);
            Layout(doc);
            if (sv.verticalScroller.highValue <= 0) Assert.Ignore("The ScrollView has no scroll range after layout in this editor state.");

            var r = Run(PlayerUi.Scroll(Args("element", "#brush-list", "notches", 2, "settleFrames", 0)));
            Assert.IsFalse(r.ContainsKey("code"), r.ContainsKey("error") ? (string)r["error"] : null);
            Assert.AreEqual("observed", r["outcome"]);
            Assert.AreEqual(true, r["moved"]);
            var down = (double)((Dictionary<string, object>)Dict(r, "after")["scrollOffset"])["y"];
            Assert.Greater(down, 0.0, "direction down (default) increases scrollOffset.y");
            Assert.AreEqual(3.0, (double)Dict(r, "wheelDelta")["y"], 1e-6, "UI Toolkit wheel convention: +y = down, 3 lines per notch");
            Assert.IsTrue(((List<object>)r["received"]).Any());

            var up = Run(PlayerUi.Scroll(Args("element", "#brush-list", "direction", "up", "settleFrames", 0)));
            Assert.Less((double)((Dictionary<string, object>)Dict(up, "after")["scrollOffset"])["y"], down);

            sv.scrollOffset = new Vector2(0, sv.verticalScroller.highValue); // the test places it at the end
            var atEnd = Run(PlayerUi.Scroll(Args("element", "#brush-list", "settleFrames", 0)));
            Assert.AreEqual(true, atEnd["atLimit"]);
            Assert.AreEqual(false, atEnd["moved"]);

            var none = Run(PlayerUi.Scroll(Args("element", "#plain-box", "settleFrames", 0)));
            Assert.IsNull(none["scrollView"]);

            var offset = sv.scrollOffset;
            doc.rootVisualElement.Add(Place(new VisualElement { name = "tab-cover" }, 0, 0, 400, 300)); // covers the whole list
            Layout(doc);
            var blocked = Run(PlayerUi.Scroll(Args("element", "#brush-list", "direction", "up", "settleFrames", 0)));
            Assert.AreEqual("ELEMENT_BLOCKED", blocked["code"]);
            StringAssert.Contains("tab-cover", (string)blocked["blockedBy"]);
            Assert.AreEqual(offset, sv.scrollOffset, "nothing scrolled");
        }

#if UNITY_MCP_HAS_UGUI
        // ─── player_ui_scroll, uGUI route ─────────────

        /// <summary>An overlay Canvas with a vertical ScrollRect: 200×150 viewport, 1000-unit content, scrollSensitivity 10.</summary>
        private UnityEngine.UI.ScrollRect UguiList(string canvasName, string listName, UnityEngine.UI.ScrollRect.MovementType movement = UnityEngine.UI.ScrollRect.MovementType.Clamped)
        {
            var canvas = new GameObject(canvasName, typeof(RectTransform), typeof(Canvas), typeof(UnityEngine.UI.GraphicRaycaster));
            _created.Add(canvas);
            canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
            var list = new GameObject(listName, typeof(RectTransform), typeof(UnityEngine.UI.Image), typeof(UnityEngine.UI.ScrollRect));
            list.transform.SetParent(canvas.transform, false);
            ((RectTransform)list.transform).sizeDelta = new Vector2(200, 150);
            var viewport = new GameObject("Viewport", typeof(RectTransform), typeof(UnityEngine.UI.RectMask2D));
            viewport.transform.SetParent(list.transform, false);
            var view = (RectTransform)viewport.transform;
            view.anchorMin = Vector2.zero;
            view.anchorMax = Vector2.one;
            view.sizeDelta = Vector2.zero;
            var content = new GameObject("Content", typeof(RectTransform));
            content.transform.SetParent(viewport.transform, false);
            var c = (RectTransform)content.transform;
            c.anchorMin = new Vector2(0, 1);
            c.anchorMax = new Vector2(1, 1);
            c.pivot = new Vector2(0.5f, 1);
            c.sizeDelta = new Vector2(0, 1000);
            c.anchoredPosition = Vector2.zero;
            for (var i = 0; i < 3; i++) new GameObject("Row " + i, typeof(RectTransform)).transform.SetParent(content.transform, false);
            var sr = list.GetComponent<UnityEngine.UI.ScrollRect>();
            sr.viewport = view;
            sr.content = c;
            sr.horizontal = false;
            sr.vertical = true;
            sr.movementType = movement;
            sr.inertia = false;
            sr.scrollSensitivity = 10;
            return sr;
        }

        private static double Normalized(Dictionary<string, object> r, string state) =>
            (double)((Dictionary<string, object>)Dict(r, state)["normalizedPosition"])["y"];

        [Test]
        public void UguiScroll_GameObjectTarget_MovesTheScrollRectThroughItsOwnOnScroll()
        {
            var sr = UguiList("Scroll Canvas", "Scroll List");
            var content = sr.content;
            if (UnityEngine.EventSystems.EventSystem.current == null)
            {
                var refused = Run(PlayerUi.Scroll(Args("gameObject", "Scroll Canvas/Scroll List", "settleFrames", 0)));
                Assert.AreEqual("NO_EVENT_SYSTEM", refused["code"], "no input module would deliver a real wheel to uGUI");
                Assert.AreEqual(Vector2.zero, content.anchoredPosition);
            }

            var r = Run(PlayerUi.Scroll(Args("gameObject", "Scroll Canvas/Scroll List", "notches", 3, "force", true, "settleFrames", 0)));
            Assert.IsFalse(r.ContainsKey("code"), r.ContainsKey("error") ? (string)r["error"] : null);
            Assert.AreEqual("ugui", r["route"]);
            Assert.AreEqual("observed", r["outcome"]);
            Assert.AreEqual(true, r["moved"]);
            Assert.AreEqual("down", r["scrolled"]);
            Assert.AreEqual(3, r["events"]);
            Assert.AreEqual(-1.0, (double)Dict(r, "scrollDelta")["y"], 1e-6, "uGUI convention: wheel down = scrollDelta.y −1 per tick");
            Assert.AreEqual(30f, content.anchoredPosition.y, 0.01f, "3 ticks × scrollSensitivity 10, applied by ScrollRect.OnScroll");
            Assert.AreEqual("/Scroll Canvas/Scroll List", r["receiver"]);
            CollectionAssert.Contains(Received(r), "OnScroll → /Scroll Canvas/Scroll List (ScrollRect)");
            Assert.AreEqual(1.0, Normalized(r, "before"), 1e-3);
            Assert.Less(Normalized(r, "after"), Normalized(r, "before"), "normalizedPosition.y falls towards the bottom (0)");
            Assert.AreEqual(false, r["atLimit"]);
            Assert.AreEqual(true, r["forced"]);

            // A row inside the list resolves to the ScrollRect above it, as a wheel over the row would.
            var up = Run(PlayerUi.Scroll(Args("gameObject", "Content/Row 1", "direction", "up", "notches", 5, "force", true, "settleFrames", 0)));
            Assert.AreEqual("/Scroll Canvas/Scroll List", Dict(up, "scrollRect")["path"]);
            Assert.AreEqual(true, up["moved"]);
            Assert.AreEqual("up", up["scrolled"]);
            Assert.AreEqual(0f, content.anchoredPosition.y, 0.01f, "Clamped: stops at the top");
            Assert.AreEqual(true, up["atLimit"]);

            var again = Run(PlayerUi.Scroll(Args("gameObject", "Scroll List", "direction", "up", "force", true, "settleFrames", 0)));
            Assert.AreEqual(false, again["moved"]);
            Assert.AreEqual(true, again["atLimit"]);
            Assert.AreEqual("dispatched", again["outcome"], "delivered to the ScrollRect, nothing to move");
            StringAssert.Contains("limit", (string)again["hint"]);
        }

        [Test]
        public void UguiScroll_ElasticOverscrollIsNoMove_AContainerResolvesItsOneScrollRect()
        {
            var sr = UguiList("Elastic Canvas", "Elastic List", UnityEngine.UI.ScrollRect.MovementType.Elastic);
            var r = Run(PlayerUi.Scroll(Args("gameObject", "Elastic Canvas", "direction", "up", "notches", 2, "force", true, "settleFrames", 0)));
            Assert.IsFalse(r.ContainsKey("code"), r.ContainsKey("error") ? (string)r["error"] : null);
            Assert.AreEqual("/Elastic Canvas/Elastic List", Dict(r, "scrollRect")["path"], "a container holding one ScrollRect resolves to it");
            Assert.AreEqual(-20f, sr.content.anchoredPosition.y, 0.01f, "Elastic: OnScroll pushes the content past the top");
            Assert.AreEqual(true, r["overscroll"]);
            Assert.AreEqual(false, r["moved"], "an overscroll that springs back is no scroll");
            Assert.AreEqual(true, r["atLimit"]);

            var second = UguiList("Spare Canvas", "Second List");
            second.transform.SetParent(sr.transform.parent, false);
            var ambiguous = Run(PlayerUi.Scroll(Args("gameObject", "Elastic Canvas", "force", true, "settleFrames", 0)));
            Assert.AreEqual("INVALID_ARGS", ambiguous["code"], "two ScrollRects under the target: the caller picks one");

            var none = Run(PlayerUi.Scroll(Args("gameObject", "No Such List", "settleFrames", 0)));
            Assert.AreEqual("ELEMENT_NOT_FOUND", none["code"]);
            CollectionAssert.Contains(((List<object>)none["scrollRects"]).Cast<Dictionary<string, object>>().Select(d => (string)d["path"]).ToList(), "/Elastic Canvas/Elastic List");
            Assert.Throws<PlayerCommandException>(() => PlayerUi.Scroll(Args("gameObject", "Elastic List", "element", "#x")), "uGUI and UI Toolkit targets at once");
        }

        [Test]
        public void UguiScroll_GameObjectOnAUiDocumentOrSceneObject_PointsAtTheUiToolkitTargets()
        {
            // gameObject is the uGUI route: a UIDocument's ScrollViews are no GameObjects.
            var menu = new GameObject("Menu Doc", typeof(UIDocument));
            _created.Add(menu);
            var doc = Run(PlayerUi.Scroll(Args("gameObject", "Menu Doc", "settleFrames", 0)));
            Assert.AreEqual("ELEMENT_NOT_FOUND", doc["code"]);
            StringAssert.StartsWith("/Menu Doc is a UI Toolkit UIDocument, not a uGUI ScrollRect", (string)doc["error"]);
            StringAssert.Contains("element / name / text", (string)doc["hint"]);
            StringAssert.Contains("document:\"Menu Doc\"", (string)doc["hint"]);
            Assert.AreEqual("/Menu Doc", doc["uiDocument"]);

            // A parent of the UIDocument: the same pointer.
            var root = new GameObject("Hud Root");
            _created.Add(root);
            var hud = new GameObject("Hud Doc", typeof(UIDocument));
            hud.transform.SetParent(root.transform, false);
            var parent = Run(PlayerUi.Scroll(Args("gameObject", "Hud Root", "settleFrames", 0)));
            Assert.AreEqual("ELEMENT_NOT_FOUND", parent["code"]);
            StringAssert.StartsWith("/Hud Root holds a UI Toolkit UIDocument (/Hud Root/Hud Doc)", (string)parent["error"]);
            Assert.AreEqual("/Hud Root/Hud Doc", parent["uiDocument"]);
            StringAssert.Contains("document:\"Hud Doc\"", (string)parent["hint"]);

            // Any other non-uGUI object, or no GameObject at all (a ScrollView's name passed as gameObject).
            var prop = new GameObject("Scene Prop");
            _created.Add(prop);
            foreach (var spec in new[] { "Scene Prop", "no-such-scrollview" })
            {
                var r = Run(PlayerUi.Scroll(Args("gameObject", spec, "settleFrames", 0)));
                Assert.AreEqual("ELEMENT_NOT_FOUND", r["code"], spec);
                StringAssert.Contains("element / name / text", (string)r["hint"], spec);
                StringAssert.Contains("x/y", (string)r["hint"], spec);
                Assert.IsFalse(r.ContainsKey("uiDocument"), spec);
            }
        }

        [Test]
        public void Scroll_UiToolkitAndUgui_EachWheelGoesOneWayOnly()
        {
            RequireScreen();
            var ps = Settings("Mixed Panel");
            var doc = Doc("Mixed Doc", ps);
            var sv = Place(new ScrollView { name = "mixed-scrollview" }, 20, 20, 200, 120);
            for (var i = 0; i < 20; i++) sv.Add(new Label("row-" + i) { style = { height = 30 } });
            doc.rootVisualElement.Add(sv);
            Layout(doc);
            Layout(doc);
            if (sv.verticalScroller.highValue <= 0) Assert.Ignore("The ScrollView has no scroll range after layout in this editor state.");
            var sr = UguiList("Mixed Canvas", "Mixed List");

            var ugui = Run(PlayerUi.Scroll(Args("gameObject", "Mixed List", "notches", 2, "force", true, "settleFrames", 0)));
            Assert.AreEqual("ugui", ugui["route"]);
            Assert.AreEqual(0, ugui["uiToolkitWheelEvents"], "the uGUI scroll sent nothing into UI Toolkit");
            Assert.AreEqual(Vector2.zero, sv.scrollOffset);
            var contentY = sr.content.anchoredPosition.y;
            Assert.AreEqual(20f, contentY, 0.01f);

            // No EventSystem raycast here: a picked UI Toolkit element takes the wheel, once per notch.
            var image = ImageCenter(One("element", "#mixed-scrollview"));
            var uitk = Run(PlayerUi.Scroll(Args("x", (double)image.x, "y", (double)image.y, "space", "image", "notches", 3, "settleFrames", 0)));
            Assert.AreEqual("uiToolkit", uitk["route"]);
            StringAssert.Contains("UI Toolkit element is picked", (string)uitk["routeReason"]);
            Assert.AreEqual(3, uitk["wheelEventsReceived"], "one WheelEvent per notch: no second copy");
            Assert.AreEqual(true, uitk["moved"]);
            Assert.AreEqual(contentY, sr.content.anchoredPosition.y, 0.001f, "the ScrollRect did not move");
        }
#endif

        // ─── Field values ──────────────────────────────────────────────

        private static int Occurrences(string s, string part) => (s.Length - s.Replace(part, "").Length) / part.Length;

        [Test]
        public void UiFieldValue_TypesEveryFieldValueAlike()
        {
            Assert.AreEqual("Mossy rock", UiFieldValue.ToJson("Mossy rock"));
            Assert.AreEqual("", UiFieldValue.ToJson(""));
            Assert.IsNull(UiFieldValue.ToJson(null));
            Assert.AreEqual(true, UiFieldValue.ToJson(true));
            Assert.AreEqual(0.3, UiFieldValue.ToJson(0.3f), "shortest round-trip form, not 0.30000001192…");
            Assert.AreEqual(0.1234567, UiFieldValue.ToJson(0.1234567f), "no rounding to 4 decimals: the number as typed");
            Assert.AreEqual(7L, UiFieldValue.ToJson(7));
            Assert.AreEqual(1234567890123L, UiFieldValue.ToJson(1234567890123L), "a long is a number, not its text");
            Assert.AreEqual(4000000000L, UiFieldValue.ToJson(4000000000u));
            Assert.AreEqual(ulong.MaxValue.ToString(), UiFieldValue.ToJson(ulong.MaxValue));
            Assert.AreEqual("Center", UiFieldValue.ToJson(Align.Center), "an EnumField's value by name");
            Assert.AreEqual("NaN", UiFieldValue.ToJson(float.NaN));
            var v = (Dictionary<string, object>)UiFieldValue.ToJson(new Vector2(0.25f, 0.1f));
            Assert.AreEqual(0.25, v["x"]);
            Assert.AreEqual(0.1, v["y"]);

            Assert.AreEqual("", UiFieldValue.Text(null));
            Assert.AreEqual("Mossy rock", UiFieldValue.Text("Mossy rock"));
            Assert.AreEqual("true", UiFieldValue.Text(true));
            Assert.AreEqual("0.5", UiFieldValue.Text(0.5), "culture-independent");
            Assert.AreEqual("{\"x\":0.25,\"y\":0.1}", UiFieldValue.Text(v), "a vector changes the snapshot when it moves");

            // Change detection compares values, never references: each snapshot of a vector is a new dictionary.
            Assert.IsTrue(UiFieldValue.Same(UiFieldValue.ToJson(new Vector2(0.25f, 0.75f)), UiFieldValue.ToJson(new Vector2(0.25f, 0.75f))));
            Assert.IsTrue(UiFieldValue.Same(UiFieldValue.ToJson(new Rect(1, 2, 3, 4)), UiFieldValue.ToJson(new Rect(1, 2, 3, 4))));
            Assert.IsTrue(UiFieldValue.Same(UiFieldValue.ToJson(Color.red), UiFieldValue.ToJson(Color.red)));
            Assert.IsFalse(UiFieldValue.Same(UiFieldValue.ToJson(new Vector2(0.25f, 0.75f)), UiFieldValue.ToJson(new Vector2(0.3f, 0.75f))));
            Assert.IsTrue(UiFieldValue.Same(0.5, 0.5));
            Assert.IsFalse(UiFieldValue.Same(null, ""), "no value is not an empty string");
            Assert.IsTrue(UiFieldValue.Same(null, null));
        }

        [Test]
        public void EditableControls_CarryTheirEditedValue_TextStaysCompatible_AndASnapshotListsAnEditOnce()
        {
            var ps = Settings("Fields Panel");
            var doc = Doc("Fields Doc", ps);
            var message = Place(new TextField("Message") { name = "field-message", value = "Mossy rock" }, 20, 10, 300, 24);
            var empty = Place(new TextField { name = "field-empty" }, 20, 40, 300, 24);
            var speed = Place(new FloatField("Speed") { name = "field-speed", value = 0.1234567f }, 20, 70, 300, 24);
            var count = Place(new IntegerField("Count") { name = "field-count", value = 7 }, 20, 100, 300, 24);
            var seed = Place(new LongField("Seed") { name = "field-seed", value = 1234567890123L }, 20, 130, 300, 24);
            var sound = Place(new Toggle("Sound") { name = "field-sound", value = true }, 20, 160, 300, 24);
            var mode = Place(new DropdownField("Mode", new List<string> { "Easy", "Hard" }, 1) { name = "field-mode" }, 20, 190, 300, 24);
            var unset = Place(new DropdownField { name = "field-unset" }, 20, 220, 300, 24);
            var range = Place(new MinMaxSlider("Range", 0.25f, 0.75f, 0f, 1f) { name = "field-range" }, 20, 250, 300, 24);
            var apply = Place(new Button(() => message.value = "Ice wall") { name = "field-apply", text = "Apply" }, 20, 290, 120, 30);
            foreach (var e in new VisualElement[] { message, empty, speed, count, seed, sound, mode, unset, range, apply }) doc.rootVisualElement.Add(e);
            Layout(doc);

            var m = One("element", "#field-message");
            Assert.AreEqual("textField", m["kind"]);
            Assert.AreEqual("Mossy rock", m["value"], "a TextField's edited string under value, like every other field");
            Assert.AreEqual("Mossy rock", m["text"], "text kept for existing checks");
            Assert.AreEqual("Message", m["label"], "the caption, apart from the edited value");
            var e0 = One("element", "#field-empty");
            Assert.IsTrue(e0.ContainsKey("value"), "an empty TextField still has a value");
            Assert.AreEqual("", e0["value"]);
            Assert.IsFalse(e0.ContainsKey("label"), "no caption, no label");

            var s = One("element", "#field-speed");
            Assert.AreEqual(0.1234567, s["value"]);
            Assert.AreEqual("Speed", s["label"]);
            Assert.AreEqual("Speed", s["text"], "another field's text stays its label");
            Assert.AreEqual(7L, One("element", "#field-count")["value"]);
            Assert.AreEqual(1234567890123L, One("element", "#field-seed")["value"]);
            Assert.AreEqual(true, One("element", "#field-sound")["value"]);
            Assert.AreEqual("Hard", One("element", "#field-mode")["value"]);
            var u = One("element", "#field-unset");
            Assert.IsTrue(u.ContainsKey("value"), "every field carries value, also unset");
            Assert.AreEqual(unset.value, u["value"]);
            var r = (Dictionary<string, object>)One("element", "#field-range")["value"];
            Assert.AreEqual(0.25, r["x"]);
            Assert.AreEqual(0.75, r["y"]);
            var b = One("element", "#field-apply");
            Assert.IsFalse(b.ContainsKey("value"), "a Button is no field: no value");
            Assert.IsFalse(b.ContainsKey("label"));

            // The change-detection snapshot lists a TextField's edit once (its text IS its value).
            var click = Run(PlayerUi.Click(Args("element", "#field-apply", "mode", "pointer", "settleFrames", 0)));
            Assert.IsFalse(click.ContainsKey("code"), click.ContainsKey("error") ? (string)click["error"] : null);
            Assert.AreEqual("Ice wall", message.value);
            var samples = ((List<object>)Dict(click, "observed")["samples"]).Cast<Dictionary<string, object>>().ToList();
            var field = samples.FirstOrDefault(x => ((string)x["element"]).EndsWith("TextField#field-message", StringComparison.Ordinal));
            Assert.IsNotNull(field, "the TextField's change is sampled: " + string.Join("; ", samples.Select(x => x["element"])));
            Assert.AreEqual(1, Occurrences((string)field["after"], "Ice wall"), (string)field["after"]);
            Assert.AreEqual(1, Occurrences((string)field["before"], "Mossy rock"), (string)field["before"]);
        }

        // ─── Editor ui_interact parity ─────────────────────────────────

        [Test]
        public void EditorSelectors_ShareTheEscapedGrammar_AndHierarchyIndices()
        {
            Assert.IsTrue(UitkSupport.TryParseSelector("VisualElement#menu/Button#palette-tile\\.mossy_rock", out var segs, out var error), error);
            Assert.AreEqual("palette-tile.mossy_rock", segs[1].name);
            Assert.AreEqual(0, segs[1].classes.Count);
            Assert.IsFalse(UitkSupport.TryParseSelector("#a b", out _, out _));

            var root = new VisualElement();
            var scroll = new ScrollView();
            root.Add(scroll);
            var tile = new Button { name = "a.b c" };
            scroll.Add(tile);
            var item = new VisualElement();
            scroll.Add(item);
            var hierarchyOnly = new VisualElement();
            scroll.hierarchy.Add(hierarchyOnly);
            Assert.AreEqual("ScrollView[0]/VisualElement[1]", UitkSupport.PathUnder(item, root), "a ScrollView item counts within the content container, never -1");
            CollectionAssert.AreEqual(new[] { item }, UitkSupport.FindIn(root, "ScrollView[0]/VisualElement[1]", out _));
            var tilePath = UitkSupport.PathUnder(tile, root);
            StringAssert.Contains("Button#a\\.b\\ c", tilePath);
            CollectionAssert.AreEqual(new[] { tile }, UitkSupport.FindIn(root, tilePath, out _));
            var childPath = UitkSupport.PathUnder(hierarchyOnly, root);
            StringAssert.DoesNotContain("[-1]", childPath);
            CollectionAssert.AreEqual(new[] { hierarchyOnly }, UitkSupport.FindIn(root, childPath, out _));
        }

        [Test]
        public void EditorRows_ShareTheFieldValueContract()
        {
            var root = new VisualElement();
            var message = new TextField("Message") { name = "msg", value = "Mossy rock" };
            var speed = new FloatField("Speed") { value = 0.1234567f };
            var range = new MinMaxSlider("Range", 0.25f, 0.75f, 0f, 1f);
            var apply = new Button { text = "Apply" };
            foreach (var e in new VisualElement[] { message, speed, range, apply }) root.Add(e);
            var info = new UitkSupport.PanelInfo { Root = root, Space = UitkSupport.PanelSpace.RenderTexture, SpaceReason = "test" };
            Dictionary<string, object> Row(VisualElement e) => UitkSupport.Describe(e, info, new Vector2(800, 600), brief: false);

            // ui_interact find_elements / click / set_text rows.
            var m = Row(message);
            Assert.AreEqual("Mossy rock", m["value"], "a TextField's edited string under value, as player_ui_query");
            Assert.AreEqual("Mossy rock", m["text"]);
            Assert.AreEqual("Message", m["label"]);
            Assert.AreEqual(0.1234567, Row(speed)["value"], "the float as typed, not 0.12345670163631439");
            Assert.AreEqual("Speed", Row(speed)["text"]);
            var r = (Dictionary<string, object>)Row(range)["value"];
            Assert.AreEqual(0.25, r["x"]);
            Assert.AreEqual(0.75, r["y"]);
            Assert.IsFalse(Row(apply).ContainsKey("value"));

            // manage_uitk get_visual_tree rows.
            var tree = UitkTools.Describe(message, root, false);
            Assert.AreEqual("Mossy rock", tree["value"]);
            Assert.AreEqual("Message", tree["label"]);
            Assert.AreEqual("Mossy rock", tree["text"]);
        }
    }
}

#endif
