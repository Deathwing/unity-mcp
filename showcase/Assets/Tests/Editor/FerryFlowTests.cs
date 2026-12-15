using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using UnityMCP.Missions;

namespace Asterion.Tests
{
    // Exercises the same production FerryUI and FerryGame as the generated mission.
    // The test owns its game instance, save profile and text-size preference.
    public sealed class FerryFlowTests
    {
        string step = "startup";
        string profilePath;
        RenderTexture frame;
        PanelSettings testPanel;
        GameObject host;
        MissionDefinition definition;
        VisualElement root;
        MissionRunner runner;
        Type gameType;
        Component game;

        [UnityTest]
        public IEnumerator NavigateSwitchInputSaveResumeFinishAndRestart()
        {
            yield return new EnterPlayMode();
            yield return CreateGame();
            Check(Focused() == "mission-pick_up", "First available mission action should receive focus.");

            Submit("mission-pick_up");
            yield return WaitFor("mission-install_crane");
            Check(runner.Session["battery"] == "pack", "Submitting the action must change mission ownership.");
            Touch("pause");
            yield return WaitFor("settings");
            yield return Navigate("settings");
            Submit("settings");
            yield return WaitFor("type");
            Submit("type");
            yield return Frames();
            Check(root.Q("ferry-interface").ClassListContains("large"), "Text-size setting did not reach the live panel.");
            Cancel();
            yield return WaitFor("settings");
            Check(Focused() == "settings", "Back should focus the control that opened settings.");
            Move(NavigationMoveEvent.Direction.Up);
            yield return Frames();
            Check(Focused() == "slots", "Controller move should follow authored order.");
            Submit("slots");
            yield return WaitFor("save-1");
            Submit("save-1");
            yield return Frames();
            Check(Button("load-1").enabledInHierarchy, "Saved slot did not become available.");
            yield return Navigate("back");
            Submit("back");
            yield return WaitFor("resume");
            yield return Navigate("resume");
            Submit("resume");
            yield return WaitFor("mission-install_crane");
            yield return Navigate("mission-install_crane");
            Submit("mission-install_crane");
            yield return Frames();
            Check(runner.Session["battery"] == "crane", "Installing the cell should update the model.");
            yield return Navigate("pause");
            Submit("pause");
            yield return WaitFor("slots");
            yield return Navigate("slots");
            Submit("slots");
            yield return WaitFor("load-1");
            Touch("load-1");
            yield return WaitFor("mission-walk_cliff");
            Check(runner.Session["battery"] == "pack", "Touch load should restore the saved cell and return to the HUD.");
            Check(Focused() == "pause", "Loading must restore live focus to the HUD's remembered Pause button before any controller input.");
            Move(NavigationMoveEvent.Direction.Down);
            yield return Frames();
            Check(Focused() == "mission-install_crane", "Controller Down must continue from the focus restored by touch load.");
            Move(NavigationMoveEvent.Direction.Down);
            yield return Frames();
            Check(Focused() == "mission-walk_cliff", "Controller Down should land on the second available crossing action.");
            Submit("mission-walk_cliff");
            var travel = gameType.GetMethod("SetTraveling");
            travel.Invoke(game, new object[] { true });
            yield return WaitFor("mission-install_beacon");
            Check(!Button("mission-install_beacon").enabledInHierarchy, "Mission action must stay disabled during travel.");
            Check(Focused() == "map", "Busy HUD should temporarily focus the first available navigation control.");
            step = "arrive-without-navigation";
            travel.Invoke(game, new object[] { false });
            yield return Frames();
            Check(Focused() == "mission-install_beacon", "Arrival should focus Power the lighthouse after an automatic fallback to Chart.");
            travel.Invoke(game, new object[] { true });
            yield return Frames();
            Move(NavigationMoveEvent.Direction.Down);
            yield return Frames();
            Check(Focused() == "pause", "The controller should move focus from Chart to Pause during travel.");
            step = "arrive-after-manual-navigation";
            travel.Invoke(game, new object[] { false });
            yield return Frames();
            Check(Focused() == "pause", "Arrival must preserve a deliberate focus choice made during travel.");
            travel.Invoke(game, new object[] { true });
            yield return Frames();
            Submit("pause");
            yield return WaitFor("slots");
            yield return Navigate("slots");
            Submit("slots");
            yield return WaitFor("save-1");
            Check(!Button("save-1").enabledInHierarchy && !Button("load-1").enabledInHierarchy &&
                root.Query<Label>().ToList().Any(l => l.text.Contains("wait until you arrive")),
                "Traveling players need disabled berth controls and instructions to resume the crossing.");
            yield return Navigate("back");
            Submit("back");
            yield return WaitFor("resume");
            yield return Navigate("resume");
            Submit("resume");
            yield return WaitFor("mission-install_beacon");
            travel.Invoke(game, new object[] { false });
            yield return Frames();
            yield return Navigate("mission-install_beacon");
            Submit("mission-install_beacon");
            yield return WaitFor("mission-signal_ferry");
            Submit("mission-signal_ferry");
            yield return WaitFor("restart");
            Check(runner.Session.Won, "Ending must reflect the completed mission.");
            CheckCrewEndGuidance();
            step = "external-restart";
            gameType.GetMethod("Restart").Invoke(game, null);
            yield return WaitFor("mission-pick_up");
            Check(runner.Session.Tick == 0 && !runner.Session.Won, "External restart should restore gameplay and HUD.");
        }

        [UnityTest]
        public IEnumerator ControllerOnlyJourneyScrollsTranslatedLargeControlsAndRestarts()
        {
            yield return new EnterPlayMode();
            yield return CreateGame();
            Submit("mission-pick_up");
            yield return WaitFor("mission-walk_cliff");
            yield return Navigate("pause");
            Submit("pause");
            yield return WaitFor("settings");
            yield return Navigate("settings");
            Submit("settings");
            yield return WaitFor("type");
            Submit("type");
            yield return Frames();
            Check(root.Q("ferry-interface").ClassListContains("large"), "Controller should toggle the larger UI type.");
            Cancel();
            yield return WaitFor("slots");
            Check(Focused() == "settings", "Returning from settings should restore the settings launcher's focus.");
            yield return Navigate("slots");
            Submit("slots");
            yield return WaitFor("save-1");
            yield return CheckTranslatedSlotLayout();
            Submit("back");
            yield return WaitFor("resume");
            yield return Navigate("resume");
            Submit("resume");
            yield return WaitFor("mission-walk_cliff");
            yield return Navigate("mission-walk_cliff");
            Submit("mission-walk_cliff");
            yield return WaitFor("mission-install_beacon");
            yield return Navigate("mission-install_beacon");
            Submit("mission-install_beacon");
            yield return WaitFor("mission-signal_ferry");
            yield return Navigate("mission-signal_ferry");
            Submit("mission-signal_ferry");
            yield return WaitFor("restart");
            Check(runner.Session.Won, "Controller-only journey should reach the ending.");
            Submit("restart");
            yield return WaitFor("mission-pick_up");
            Check(runner.Session.Tick == 0 && Focused() == "mission-pick_up", "Restart should return control to the first HUD action.");
        }

        [UnityTest]
        public IEnumerator TouchOnlyJourneyUsesPickedControlsToSaveReloadAndFinish()
        {
            yield return new EnterPlayMode();
            yield return CreateGame();
            Touch("mission-pick_up");
            yield return WaitFor("mission-install_crane");
            Touch("pause");
            yield return WaitFor("slots");
            Touch("slots");
            yield return WaitFor("save-1");
            Touch("save-1");
            yield return Frames();
            Check(Button("load-1").enabledInHierarchy, "Touch save must create a loadable berth.");
            Touch("back");
            yield return WaitFor("resume");
            Touch("resume");
            yield return WaitFor("mission-install_crane");
            Touch("mission-install_crane");
            yield return WaitFor("mission-remove_crane");
            Check(runner.Session["battery"] == "crane", "Tapping the crane control must commit cell ownership.");
            Touch("pause");
            yield return WaitFor("slots");
            Touch("slots");
            yield return WaitFor("load-1");
            Touch("load-1");
            yield return WaitFor("mission-walk_cliff");
            Check(runner.Session["battery"] == "pack" && runner.Session.Tick == 1, "Tapping Load must restore the saved mission.");
            Touch("mission-walk_cliff");
            yield return WaitFor("mission-install_beacon");
            Touch("mission-install_beacon");
            yield return WaitFor("mission-signal_ferry");
            Touch("mission-signal_ferry");
            yield return WaitFor("restart");
            Check(runner.Session.Won, "Touch-only journey should reach the ending.");
            Touch("restart");
            yield return WaitFor("mission-pick_up");
            Check(runner.Session.Tick == 0 && runner.Session["battery"] == "store", "Touch restart must restore the initial mission.");
        }

        IEnumerator CheckTranslatedSlotLayout()
        {
            step = "translated-large-slots";
            var surface = root.Q("ferry-interface");
            var scroll = root.Q<ScrollView>("content-slots");
            var label = "Den aktuellen Missionsfortschritt mit allen Einstellungen in diesem Speicherplatz auf dem Schiff sichern";
            foreach (var item in scroll.Query<Button>().ToList())
                item.text = item.name == "back" ? "Zum vorherigen Menü zurückkehren" : label;
            const float width = 360, height = 398;
            var safeArea = new Rect(30, 41, 312, 332);
            root.style.width = width;
            root.style.height = height;
            surface.AddToClassList("compact");
            var safe = Type.GetType("UnityMCP.ScreenFlows.ScreenFocus, UnityMCP.ScreenFlows", true).GetMethod("SafeArea");
            safe.Invoke(null, new object[] { surface, safeArea, width, height });
            yield return Frames();

            var outer = root.worldBound;
            var expected = new Rect(outer.xMin + safeArea.xMin, outer.yMin + height - safeArea.yMax, safeArea.width, safeArea.height);
            var viewport = scroll.contentViewport.worldBound;
            Check(Inside(surface.worldBound, expected) && Inside(viewport, expected) && viewport.height > 100 && viewport.width > 180,
                "The scroll viewport must remain inside the asymmetric safe area.");
            var translated = Button("save-1");
            var content = translated.contentRect;
            var measured = translated.MeasureTextSize(translated.text, content.width, VisualElement.MeasureMode.AtMost,
                float.NaN, VisualElement.MeasureMode.Undefined);
            Check(translated.resolvedStyle.fontSize >= 20 && measured.y > translated.resolvedStyle.fontSize * 1.5f,
                "Large type must wrap the translated control onto multiple lines.");
            Check(measured.x <= content.width + 2 && measured.y <= content.height + 2 &&
                  translated.worldBound.height <= viewport.height + 2 && translated.worldBound.width <= viewport.width + 2,
                "The translated label must fit vertically and horizontally in a button that fits the viewport.");
            Check(scroll.verticalScroller.highValue > 0 && Button("back").worldBound.yMax > viewport.yMax + 2,
                "The short safe area must leave the Return control below the fold before navigation.");

            Check(Focused() == "save-1", "The first berth control must receive automatic focus.");
            Move(NavigationMoveEvent.Direction.Down);
            yield return Frames();
            Move(NavigationMoveEvent.Direction.Up);
            yield return Frames();
            Check(Focused() == "save-1" && Inside(translated.worldBound, scroll.contentViewport.worldBound),
                "Scrolling back to the translated control must reveal its full height.");
            if (frame)
            {
                // Exercise the same synchronous readback used for a failed interaction.
                string path = CapturePanel("FerryFlowChecks", "translated-save");
                TestContext.WriteLine("Captured translated control " + path);
            }
            yield return Navigate("back");
            step = "translated-large-scroll";
            Check(scroll.scrollOffset.y > 0 && Inside(Button("back").worldBound, scroll.contentViewport.worldBound),
                "Controller focus must scroll the complete Return control into the visible area.");

            root.style.width = StyleKeyword.Null;
            root.style.height = StyleKeyword.Null;
            var ui = host.GetComponent(Type.GetType("FerryUI, Assembly-CSharp", true));
            ui.GetType().GetMethod("UpdateLayout", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(ui, null);
            yield return Frames();
        }

        static bool Inside(Rect inner, Rect outer) =>
            inner.width > 0 && inner.height > 0 && inner.xMin >= outer.xMin - 2 && inner.xMax <= outer.xMax + 2 &&
            inner.yMin >= outer.yMin - 2 && inner.yMax <= outer.yMax + 2;

        [UnityTest]
        public IEnumerator ExhaustedWatchCanRestartOrLoadWithoutOverwritingPriorBerth()
        {
            yield return new EnterPlayMode();
            yield return CreateGame();
            yield return ExhaustWatch();
            yield return WaitFor("restart-crossing");
            Check(!runner.Session.Won && gameType.GetProperty("Actions").GetValue(game) is string[] remaining && remaining.Length == 0,
                "The full authored watch should end without any legal mission action.");
            Check(Focused() == "restart-crossing", "Restart should receive focus after the last legal action.");
            Check(!Button("load-berth").enabledInHierarchy, "A new player should not be sent to empty berths.");
            CheckCrewEndGuidance();
            // The preview rebuilt the HUD. Wait for ScreenFocus.Restore on the new controls.
            yield return WaitFor("restart-crossing");
            Submit("restart-crossing");
            yield return WaitFor("mission-pick_up");
            Check(runner.Session.Tick == 0, "Restart should recover the original watch without a save.");
            gameType.GetMethod("Save").Invoke(game, new object[] { 1 });
            yield return WaitFor("mission-pick_up");
            yield return ExhaustWatch();
            yield return WaitFor("load-berth");
            yield return Navigate("load-berth");
            Submit("load-berth");
            yield return WaitFor("load-1");
            Check(root.Q<Button>("save-1") == null, "A spent watch must not overwrite the recovery save.");
            Submit("load-1");
            yield return WaitFor("mission-pick_up");
            Check(runner.Session.Tick == 0 && runner.Session["battery"] == "store", "Loading must restore the earlier berth.");
        }

        void CheckCrewEndGuidance()
        {
            // Exercise the terminal crew presentation against the same real mission state.
            // No network endpoint is needed to display the recovery instructions.
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var mode = gameType.GetProperty("CrewMode", flags);
            var ui = host.GetComponent(Type.GetType("FerryUI, Assembly-CSharp", true));
            var draw = ui.GetType().GetMethod("Draw", flags);
            mode.SetValue(game, true);
            try
            {
                draw.Invoke(ui, null);
                Check(root.Query<Label>().ToList().Any(l => l.text.Contains("fresh invite")),
                    "Both crew end states should explain how to start a new session.");
                Check(root.Q<Button>("restart") == null && root.Q<Button>("restart-crossing") == null &&
                    root.Q<Button>("load-berth") == null, "A terminal crew watch should not offer solo recovery.");
            }
            finally
            {
                mode.SetValue(game, false);
                draw.Invoke(ui, null);
            }
        }

        IEnumerator ExhaustWatch()
        {
            Submit("mission-pick_up");
            for (int tick = 1; tick < definition.rules.deadline; tick++)
            {
                string control = tick % 2 == 1 ? "mission-install_crane" : "mission-remove_crane";
                yield return WaitFor(control);
                Submit(control);
            }
        }

        IEnumerator CreateGame()
        {
            profilePath = Path.GetFullPath(Path.Combine("Library", "UnityMCP", "FerryFlowTests", Guid.NewGuid().ToString("N")));
            var rules = AssetDatabase.LoadAssetAtPath<TextAsset>("Assets/Ferry/LastFerry.json");
            Assert.That(rules, Is.Not.Null);
            definition = ScriptableObject.CreateInstance<MissionDefinition>();
            definition.rules = JsonUtility.FromJson<MissionRules>(rules.text);
            host = new GameObject("Ferry flow test");
            host.SetActive(false);
            runner = host.AddComponent<MissionRunner>();
            runner.definition = definition;
            gameType = Type.GetType("FerryGame, Assembly-CSharp", true);
            game = host.AddComponent(gameType);
            var uiType = Type.GetType("FerryUI, Assembly-CSharp", true);
            Component ui = host.AddComponent(uiType);
            uiType.GetField("persistReadingSize").SetValue(ui, false);
            host.SetActive(true);
            // Exercise the runtime save/load methods against a project-local test directory.
            gameType.GetField("saveFolder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .SetValue(game, profilePath);
            yield return Frames();
            var doc = host.GetComponentInChildren<UIDocument>();
            Assert.That(doc, Is.Not.Null);
            // Batch Editors have no Game view backbuffer for CaptureScreenshot.
            // Keep the latest render of this test's own UI available for assertions.
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null)
            {
                testPanel = doc.panelSettings;
                frame = new RenderTexture(1280, 720, 24, RenderTextureFormat.ARGB32);
                testPanel.clearColor = true;
                testPanel.colorClearValue = new Color(.05f, .10f, .13f, 1);
                testPanel.targetTexture = frame;
            }
            root = doc.rootVisualElement;
            yield return WaitFor("mission-pick_up");
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (Application.isPlaying)
            {
                if (frame)
                {
                    if (testPanel) testPanel.targetTexture = null;
                    frame.Release();
                    UnityEngine.Object.Destroy(frame);
                }
                if (host) UnityEngine.Object.Destroy(host);
                if (definition) UnityEngine.Object.Destroy(definition);
                if (profilePath != null && Directory.Exists(profilePath))
                {
                    File.Delete(Path.Combine(profilePath, "berth-1.json"));
                    File.Delete(Path.Combine(profilePath, "berth-1.json.bak"));
                    Directory.Delete(profilePath);
                }
                yield return new ExitPlayMode();
            }
        }

        static IEnumerator Frames()
        {
            for (int i = 0; i < 4; i++) yield return null;
        }

        IEnumerator WaitFor(string id)
        {
            for (int i = 0; i < 90 && root.Q<Button>(id) == null; i++) yield return null;
            yield return Frames();
            Check(root.Q<Button>(id) != null, "Expected visible control " + id);
        }

        string Focused() => (root.panel.focusController.focusedElement as VisualElement)?.name;
        Button Button(string id)
        {
            var control = root.Q<Button>(id);
            Check(control != null, "Missing " + id);
            return control;
        }

        void Submit(string id)
        {
            step = "submit-" + id;
            var control = FocusedButton();
            Check(control.name == id, "Expected live focus on " + id + ", got " + control.name + ".");
            using (var evt = NavigationSubmitEvent.GetPooled())
            {
                evt.target = control;
                control.SendEvent(evt);
            }
        }

        void Touch(string id)
        {
            step = "touch-" + id;
            var control = Button(id);
            var point = control.worldBound.center;
            var panel = control.panel;
            var picked = panel.Pick(point);
            Check(Within(picked, control), "The live panel hit-test missed the requested control.");
            var touch = new Touch { fingerId = 0, position = point, phase = TouchPhase.Began, tapCount = 1 };
            // Tell the panel to recompute its hit cache for this synthetic finger.
            // A background player otherwise retains the last physical pointer position.
            var mark = Type.GetType("UnityMCP.Runtime.UitkPointerDispatch, UnityMCP.Runtime", true).GetMethod("MarkPointerState");
            using (var evt = PointerDownEvent.GetPooled(touch, EventModifiers.None))
            {
                Check((bool)mark.Invoke(null, new object[] { evt }), "Could not update the panel's touch pointer state.");
                evt.target = picked;
                picked.SendEvent(evt);
            }
            touch.phase = TouchPhase.Ended;
            using (var evt = PointerUpEvent.GetPooled(touch, EventModifiers.None))
            {
                Check((bool)mark.Invoke(null, new object[] { evt }), "Could not update the panel's touch pointer state.");
                var target = panel.GetCapturingElement(evt.pointerId) as VisualElement ?? panel.Pick(point);
                Check(Within(target, control), "Touch release did not hit the button or its capture target.");
                evt.target = target;
                target.SendEvent(evt);
            }
        }

        static bool Within(VisualElement picked, VisualElement expected)
        {
            for (var element = picked; element != null; element = element.parent)
                if (element == expected) return true;
            return false;
        }

        Button FocusedButton()
        {
            var control = root.panel.focusController.focusedElement as Button;
            Check(control != null && control.panel == root.panel && control.enabledInHierarchy,
                "Navigation needs a live, enabled button with automatic focus.");
            return control;
        }

        IEnumerator Navigate(string id)
        {
            for (int i = 0; i < 16 && Focused() != id; i++)
            {
                Move(NavigationMoveEvent.Direction.Down);
                yield return Frames();
            }
            Check(Focused() == id, "Controller navigation did not reach " + id + ".");
        }

        void Move(NavigationMoveEvent.Direction direction)
        {
            step = "move-" + direction;
            var control = FocusedButton();
            using (var evt = NavigationMoveEvent.GetPooled(direction))
            {
                evt.target = control;
                control.SendEvent(evt);
            }
        }

        void Cancel()
        {
            step = "cancel";
            var control = FocusedButton();
            using (var evt = NavigationCancelEvent.GetPooled())
            {
                evt.target = control;
                control.SendEvent(evt);
            }
        }

        string CapturePanel(string folder, string id)
        {
            var previous = RenderTexture.active;
            var texture = new Texture2D(frame.width, frame.height, TextureFormat.RGBA32, false);
            try
            {
                RenderTexture.active = frame;
                texture.ReadPixels(new Rect(0, 0, frame.width, frame.height), 0, 0);
                texture.Apply();
                if (!texture.GetPixels32().Any(p => p.r > 128 || p.g > 128 || p.b > 128))
                    throw new InvalidOperationException("The panel has no visible controls yet.");
                string dir = Path.GetFullPath("Library/UnityMCP/" + folder);
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, id + "-" + Time.frameCount + "-" + Guid.NewGuid().ToString("N") + ".png");
                File.WriteAllBytes(path, texture.EncodeToPNG());
                return path;
            }
            finally
            {
                RenderTexture.active = previous;
                UnityEngine.Object.Destroy(texture);
            }
        }

        void Check(bool condition, string message)
        {
            if (condition) return;
            string evidence = "";
            if (frame && frame.IsCreated())
            {
                try { evidence = " Last rendered panel: " + CapturePanel("FerryFlowFailures", step); }
                catch (Exception ex) { evidence = " Could not capture frame: " + ex.Message; }
            }
            Assert.Fail(step + ": " + message + evidence);
        }
    }
}
