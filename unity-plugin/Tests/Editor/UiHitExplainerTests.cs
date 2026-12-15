// UiHitExplainerTests — the plain-language "who gets the click and why"
// reasoning of ui_interact hit_test, on constructed facts.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityEngine;

using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class UiHitExplainerTests
    {
        private static UiHitEntry Hit(string path, string click = null, int order = 0, int depth = 1, string raycaster = "GraphicRaycaster") =>
            new UiHitEntry { Path = path, ClickHandlerPath = click, SortingOrder = order, Depth = depth, Raycaster = raycaster };

        private static string All(UiHitFacts f) => string.Join("\n", UiHitExplainer.Build(f));

        [Test]
        public void NoEventSystem_IsCalledOut()
        {
            var f = new UiHitFacts { HasEventSystem = false };
            f.Hits.Add(Hit("/Canvas/Button", "/Canvas/Button"));
            f.ClickReceiver = "/Canvas/Button";
            StringAssert.Contains("No EventSystem", All(f));
        }

        [Test]
        public void NothingHit_ListsIgnoredGraphics()
        {
            var f = new UiHitFacts();
            f.IgnoredUnderPoint.Add("/Canvas/Label [Text]: raycastTarget is off");
            var text = All(f);
            StringAssert.Contains("No raycastable", text);
            StringAssert.Contains("raycastTarget is off", text);
            Assert.AreEqual("nothing is hit", UiHitExplainer.Verdict(f));
        }

        [Test]
        public void BlockerWithoutHandler_ExplainsWhatIsBehind()
        {
            var f = new UiHitFacts();
            f.Hits.Add(Hit("/Canvas/Overlay", null, order: 0, depth: 5));
            f.Hits.Add(Hit("/Canvas/Play/Text", "/Canvas/Play", depth: 3));
            f.Hits.Add(Hit("/Canvas/Play", "/Canvas/Play", depth: 2));
            var text = All(f);
            StringAssert.Contains("Top hit: /Canvas/Overlay", text);
            StringAssert.Contains("does nothing", text);
            StringAssert.Contains("/Canvas/Play would handle the click", text);
            StringAssert.Contains("blocked by /Canvas/Overlay", text);
            Assert.AreEqual("blocked by /Canvas/Overlay (no click handler)", UiHitExplainer.Verdict(f));
        }

        [Test]
        public void ReceiverAboveTopHit_IsNamed()
        {
            var f = new UiHitFacts { ClickReceiver = "/Canvas/Play", DownReceiver = "/Canvas/Play", ReceiverSelectableType = "Button", ReceiverInteractable = true };
            f.Hits.Add(Hit("/Canvas/Play/Text", "/Canvas/Play"));
            var text = All(f);
            StringAssert.Contains("The click goes to /Canvas/Play (the nearest handler above the top hit /Canvas/Play/Text) [Button]", text);
            Assert.AreEqual("/Canvas/Play receives the click", UiHitExplainer.Verdict(f));
        }

        [Test]
        public void NotInteractable_SaysOnClickWillNotFire()
        {
            var f = new UiHitFacts { ClickReceiver = "/Canvas/Play", ReceiverSelectableType = "Button", ReceiverInteractable = false, NotInteractableReason = "CanvasGroup on /Canvas has interactable=false" };
            f.Hits.Add(Hit("/Canvas/Play", "/Canvas/Play"));
            var text = All(f);
            StringAssert.Contains("not interactable (CanvasGroup on /Canvas has interactable=false)", text);
            StringAssert.Contains("onClick will not fire", text);
            StringAssert.Contains("not interactable", UiHitExplainer.Verdict(f));
        }

        [Test]
        public void TargetBlocked_ReportsBlockerAndOrder()
        {
            var f = new UiHitFacts { Target = "/Canvas/Play" };
            f.Hits.Add(Hit("/Popup/Dim", null, order: 10, depth: 1));
            f.Hits.Add(Hit("/Canvas/Play", "/Canvas/Play", order: 0, depth: 2));
            Assert.AreEqual(1, UiHitExplainer.IndexOfTarget(f, f.Target));
            Assert.IsFalse(UiHitExplainer.TargetReceives(f));
            var text = All(f);
            StringAssert.Contains("BLOCKED by /Popup/Dim", text);
            StringAssert.Contains("sortingOrder 10", text);
        }

        [Test]
        public void TargetHitThroughItsChild_Receives()
        {
            var f = new UiHitFacts { Target = "/Canvas/Play/Text", ClickReceiver = "/Canvas/Play" };
            f.Hits.Add(Hit("/Canvas/Play/Text", "/Canvas/Play"));
            Assert.IsTrue(UiHitExplainer.TargetReceives(f), "a Button's own label is part of the button");

            var g = new UiHitFacts { Target = "/Canvas/Play", ClickReceiver = "/Canvas/Play" };
            g.Hits.Add(Hit("/Canvas/Play/Icon", "/Canvas/Play"));
            Assert.IsTrue(UiHitExplainer.TargetReceives(g));
            StringAssert.Contains("Target /Canvas/Play receives the click", All(g));
        }

        [Test]
        public void TargetNotHit_UsesReason()
        {
            var f = new UiHitFacts { Target = "/Canvas/Hidden", TargetNotHitReason = "it is inactive (activeInHierarchy false)" };
            f.Hits.Add(Hit("/Canvas/Background"));
            StringAssert.Contains("Target /Canvas/Hidden is not hit at this point: it is inactive", All(f));
        }

        [Test]
        public void IndexOfTarget_DoesNotMatchSiblingPrefix()
        {
            var f = new UiHitFacts();
            f.Hits.Add(Hit("/Canvas/Play2"));
            Assert.AreEqual(-1, UiHitExplainer.IndexOfTarget(f, "/Canvas/Play"), "'/Canvas/Play2' is not under '/Canvas/Play'");
        }

        [Test]
        public void InputModuleProblem_AndOffscreen_AreIncluded()
        {
            var f = new UiHitFacts { PointOnScreen = false, ScreenSize = "800x600", InputModuleProblem = "The EventSystem uses StandaloneInputModule …" };
            var lines = UiHitExplainer.Build(f);
            Assert.IsTrue(lines.Any(l => l.Contains("outside the screen (800x600)")));
            Assert.IsTrue(lines.Any(l => l.Contains("StandaloneInputModule")));
            Assert.AreEqual("off-screen", UiHitExplainer.Verdict(f));
        }

        [Test]
        public void UiToolkitPanelOnTop_RoutesToTheElement()
        {
            var f = new UiHitFacts { ClickReceiver = "/EventSystem/Panel", UitkPicked = "VisualElement#menu/Button#play (UIDocument HUD)" };
            f.Hits.Add(new UiHitEntry { Path = "/EventSystem/Panel", Raycaster = "PanelRaycaster", IsUiToolkit = true, ClickHandlerPath = "/EventSystem/Panel" });
            f.Hits.Add(Hit("/Canvas/Play", "/Canvas/Play"));
            StringAssert.StartsWith("UI Toolkit receives the click (VisualElement#menu/Button#play", UiHitExplainer.Verdict(f));
            var text = All(f);
            StringAssert.Contains("PanelEventHandler forwards the click", text);
            StringAssert.Contains("uGUI objects behind it do not get it", text);
        }

        // ─── UI Toolkit without an EventSystem raycast ──

        private static UiHitFacts UitkOnly(bool hasEventSystem = false) => new UiHitFacts
        {
            HasEventSystem = hasEventSystem,
            EventSystemEnabled = hasEventSystem,
            UitkPicked = "VisualElement#menu-root/Button#menu-settings/Label[1] (UIDocument Main Menu)",
            UitkReceiver = "VisualElement#menu-root/Button#menu-settings (UIDocument Main Menu)"
        };

        [Test]
        public void UitkPick_NoRaycastHits_IsNotNothingHit()
        {
            var f = UitkOnly();
            Assert.AreEqual("UI Toolkit receives the click (VisualElement#menu-root/Button#menu-settings (UIDocument Main Menu))", UiHitExplainer.Verdict(f));
            var text = All(f);
            StringAssert.DoesNotContain("hits nothing", text);
            StringAssert.Contains("UI Toolkit takes the click", text);
            StringAssert.Contains("Label[1] (UIDocument Main Menu)", text);
            StringAssert.Contains("inside VisualElement#menu-root/Button#menu-settings", text);
        }

        [Test]
        public void UitkPick_NoEventSystem_GuidanceIsNotAboutUgui()
        {
            var text = All(UitkOnly());
            StringAssert.DoesNotContain("uGUI never receives", text, "missing-EventSystem guidance is for uGUI only");
            StringAssert.Contains("fine for UI Toolkit", text);
        }

        [Test]
        public void UguiTarget_NoEventSystem_KeepsTheUguiGuidance()
        {
            var f = UitkOnly();
            f.Target = "/Canvas/Play";
            f.Hits.Add(Hit("/Canvas/Play", "/Canvas/Play"));
            StringAssert.Contains("uGUI never receives pointer input", All(f));
        }

        [Test]
        public void UguiInFront_NoEventSystem_UitkStillTakesTheClick()
        {
            var f = UitkOnly();
            f.Hits.Add(Hit("/Canvas/Overlay", "/Canvas/Overlay"));
            f.ClickReceiver = "/Canvas/Overlay";
            StringAssert.StartsWith("UI Toolkit receives the click", UiHitExplainer.Verdict(f));
            var text = All(f);
            StringAssert.Contains("get no player input without an enabled EventSystem", text);
            StringAssert.Contains("uGUI never receives pointer input", text);
        }

        [Test]
        public void UguiInFront_WithEventSystem_UitkBehindIsLabelledAsBehind()
        {
            var f = UitkOnly(hasEventSystem: true);
            f.Hits.Add(Hit("/Canvas/Overlay", "/Canvas/Overlay"));
            f.ClickReceiver = "/Canvas/Overlay";
            Assert.AreEqual("/Canvas/Overlay receives the click", UiHitExplainer.Verdict(f));
            StringAssert.Contains("behind that hit (it does not get the click)", All(f));
        }

        [Test]
        public void UitkPick_DisabledControl_IsCalledOut()
        {
            var f = UitkOnly();
            f.UitkReceiverEnabled = false;
            StringAssert.Contains("is disabled", UiHitExplainer.Verdict(f));
            StringAssert.Contains("enabledInHierarchy false", All(f));
        }

        [Test]
        public void SplitDownAndClickReceivers()
        {
            var f = new UiHitFacts { DownReceiver = "/Canvas/Slider", ClickReceiver = "/Canvas" };
            f.Hits.Add(Hit("/Canvas/Slider/Handle", "/Canvas"));
            StringAssert.Contains("Pointer down goes to /Canvas/Slider, click to /Canvas", All(f));
        }

        // ─── Identity by object id (two objects with the same path) ────

        private static UiHitEntry IdHit(string path, string id, string clickId, params string[] ancestorIds) =>
            new UiHitEntry { Path = path, Id = id, AncestorIds = ancestorIds.ToList(), ClickHandlerPath = clickId != null ? path : null, ClickHandlerId = clickId, Raycaster = "GraphicRaycaster", Depth = 1 };

        [Test]
        public void SameNamedObjects_AreDistinguishedById()
        {
            // Two "Dialog(Clone)/OK" buttons; the second dialog is in front and gets the click.
            var f = new UiHitFacts
            {
                ClickReceiver = "/Dialog(Clone)/OK", ClickReceiverId = "200",
                Target = "/Dialog(Clone)/OK", TargetId = "100", TargetAncestorIds = new List<string> { "10" }
            };
            f.Hits.Add(IdHit("/Dialog(Clone)/OK", "200", "200", "20"));
            f.Hits.Add(IdHit("/Dialog(Clone)/OK", "100", "100", "10"));

            Assert.AreEqual(1, UiHitExplainer.IndexOfTarget(f), "the target is the hit BEHIND, not the same-named one in front");
            Assert.IsFalse(UiHitExplainer.TargetReceives(f), "a path-only comparison would wrongly say the target receives the click");
            var text = All(f);
            StringAssert.Contains("BLOCKED by /Dialog(Clone)/OK [id 200]", text);
            StringAssert.Contains("Target /Dialog(Clone)/OK [id 100]", text);

            f.ClickReceiverId = "100";
            Assert.IsTrue(UiHitExplainer.TargetReceives(f));
        }

        [Test]
        public void SameNamedReceiverAndTopHit_ById()
        {
            // The top hit has the receiver's path but is a different object (its own clone).
            var f = new UiHitFacts { ClickReceiver = "/Dialog(Clone)/OK", ClickReceiverId = "2" };
            f.Hits.Add(new UiHitEntry { Path = "/Dialog(Clone)/OK", Id = "1", ClickHandlerPath = "/Dialog(Clone)/OK", ClickHandlerId = "2", Raycaster = "GraphicRaycaster" });
            StringAssert.Contains("the nearest handler above the top hit", All(f), "different objects despite equal paths");
        }

        [Test]
        public void TargetChildOfReceiver_ById()
        {
            var f = new UiHitFacts { ClickReceiver = "/Dialog(Clone)/OK", ClickReceiverId = "5", Target = "/Dialog(Clone)/OK/Text", TargetId = "6", TargetAncestorIds = new List<string> { "5", "4" } };
            f.Hits.Add(IdHit("/Dialog(Clone)/OK/Text", "6", null, "5", "4"));
            Assert.AreEqual(0, UiHitExplainer.IndexOfTarget(f));
            Assert.IsTrue(UiHitExplainer.TargetReceives(f));

            // Same paths, but the label belongs to another clone of the dialog.
            var g = new UiHitFacts { ClickReceiver = "/Dialog(Clone)/OK", ClickReceiverId = "5", Target = "/Dialog(Clone)/OK/Text", TargetId = "9", TargetAncestorIds = new List<string> { "8", "7" } };
            g.Hits.Add(IdHit("/Dialog(Clone)/OK/Text", "6", null, "5", "4"));
            Assert.AreEqual(-1, UiHitExplainer.IndexOfTarget(g));
            Assert.IsFalse(UiHitExplainer.TargetReceives(g));
        }

        [Test]
        public void RealSameNamedObjects_GetDistinctIds()
        {
            var a = new GameObject("Dialog(Clone)");
            var b = new GameObject("Dialog(Clone)");
            try
            {
                var okA = new GameObject("OK");
                okA.transform.SetParent(a.transform, false);
                var okB = new GameObject("OK");
                okB.transform.SetParent(b.transform, false);
                Assert.AreEqual(UiHitTester.PathOf(okA), UiHitTester.PathOf(okB), "precondition: identical hierarchy paths");
                Assert.AreNotEqual(UiHitTester.IdOf(okA), UiHitTester.IdOf(okB));
                CollectionAssert.AreEqual(new[] { UiHitTester.IdOf(a) }, UiHitTester.AncestorIdsOf(okA));

                var f = new UiHitFacts { ClickReceiver = UiHitTester.PathOf(okB), ClickReceiverId = UiHitTester.IdOf(okB), Target = UiHitTester.PathOf(okA), TargetId = UiHitTester.IdOf(okA), TargetAncestorIds = UiHitTester.AncestorIdsOf(okA) };
                f.Hits.Add(new UiHitEntry { Path = UiHitTester.PathOf(okB), Id = UiHitTester.IdOf(okB), AncestorIds = UiHitTester.AncestorIdsOf(okB), Raycaster = "GraphicRaycaster" });
                Assert.IsFalse(UiHitExplainer.TargetReceives(f));
                Assert.AreEqual(-1, UiHitExplainer.IndexOfTarget(f));
            }
            finally
            {
                Object.DestroyImmediate(a);
                Object.DestroyImmediate(b);
            }
        }

        // ─── UI Toolkit panel classification ───────────────────────────

        [TestCase(false, null, "ScreenSpace")]
        [TestCase(false, "ScreenSpaceOverlay", "ScreenSpace")]
        [TestCase(true, null, "RenderTexture")]
        [TestCase(true, "ScreenSpaceOverlay", "RenderTexture")]
        [TestCase(false, "WorldSpace", "WorldSpace")]
        [TestCase(true, "WorldSpace", "WorldSpace")]
        public void ClassifyPanel(bool hasTargetTexture, string renderMode, string expectedSpace)
        {
            var expected = (UitkSupport.PanelSpace)System.Enum.Parse(typeof(UitkSupport.PanelSpace), expectedSpace);
            var space = UitkSupport.ClassifyPanel(hasTargetTexture, renderMode, out var reason);
            Assert.AreEqual(expected, space);
            if (expected == UitkSupport.PanelSpace.ScreenSpace) Assert.IsNull(reason);
            else StringAssert.Contains("screen points do not map", reason);
        }

        [Test]
        public void ClassifyPanel_RealPanelSettings()
        {
            var ps = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            var rt = new RenderTexture(16, 16, 0);
            try
            {
                Assert.AreEqual(UitkSupport.PanelSpace.ScreenSpace, UitkSupport.ClassifyPanel(ps, out _));
                ps.targetTexture = rt;
                Assert.AreEqual(UitkSupport.PanelSpace.RenderTexture, UitkSupport.ClassifyPanel(ps, out var reason));
                StringAssert.Contains("RenderTexture", reason);
                Assert.AreEqual(UitkSupport.PanelSpace.ScreenSpace, UitkSupport.ClassifyPanel((UnityEngine.UIElements.PanelSettings)null, out _));
            }
            finally
            {
                ps.targetTexture = null;
                Object.DestroyImmediate(ps);
                Object.DestroyImmediate(rt);
            }
        }
    }
}

#endif
