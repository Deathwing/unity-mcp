// UITools — `ui_interact`: see and drive the game's UI the way a player
// would. uGUI (through the EventSystem) and UI Toolkit runtime panels.
//
//   hit_test        what is under a screen point, in EventSystem order, who
//                   RECEIVES a click there and an explanation of why (blocked
//                   by X, not interactable, raycastTarget off, no EventSystem,
//                   legacy input module …). Edit mode too.
//   click           a click through ExecuteEvents (pointer enter/down/up/click/
//                   exit with a real PointerEventData, so Buttons/Toggles fire)
//                   at a point or on a target; a target covered by something
//                   else is refused with the explanation unless force:true.
//                   UI Toolkit elements get PointerDown/Up (or a submit).
//                   via:"input" routes it through simulate_input instead.
//                   The hit test is taken before dispatch; a UiClickProbe on
//                   the target reports whether it ACTIVATED (`activated`), so
//                   "events sent" is never mistaken for "the button reacted".
//   find_elements   interactable uGUI Selectables / click handlers and UI
//                   Toolkit controls with labels, values, flags and screen
//                   rects consistent with camera_capture source:"screen".
//   screen_rect / world_to_screen   where things are on screen.
//   set_text / submit   InputField / TMP_InputField / UITK TextField.

#if UNITY_MCP_HAS_INPUTSYSTEM && UNITY_6000_0_OR_NEWER
#define UNITY_MCP_INPUT_SIM
#endif

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using UnityEditor;

using UnityEngine;
using UnityEngine.UIElements;

using UitkRuntimeFocus = UnityMCP.Runtime.UitkRuntimeFocus;

#if UNITY_MCP_HAS_UGUI
using UnityEngine.EventSystems;
#endif

namespace UnityMCP
{
    internal static class UITools
    {
        public const string BlockedCode = "UI_BLOCKED";
        public const string NothingHitCode = "UI_NOTHING_HIT";

        public static readonly string[] Actions = { "hit_test", "click", "find_elements", "screen_rect", "world_to_screen", "set_text", "submit" };

        [MCPTool("ui_interact", Tags = new[] { "playtest/ui" },
            Description = "Inspect and drive uGUI and UI Toolkit. Use hit_test before click. Covered targets require force:true. Confirm activated in the result because dispatch alone proves no effect. Click, set_text and submit require Play Mode.",
            Details = "Inspect and drive the game's UI like a player: uGUI (through the EventSystem) and UI Toolkit runtime panels. Actions: hit_test (also in edit mode): what is under a screen point and who would actually RECEIVE a click there (verdict + explanation). click (play mode) on x/y, a uGUI `target` or a UI Toolkit `element`; a covered target is refused with UI_BLOCKED unless force:true; check `activated` in the result: ok:true alone only means the click was dispatched. find_elements: interactable controls with text, label, value, flags and screen rects. screen_rect / world_to_screen: on-screen bounds and projections. set_text / submit (play mode): InputField, TMP_InputField or UI Toolkit TextField." + "\n\n" +
                "Inspect and drive the game's UI like a player — uGUI (through the EventSystem) and UI Toolkit runtime panels. hit_test: everything under a screen point in EventSystem raycast order (uGUI GraphicRaycasters, Physics raycasters, UI Toolkit PanelRaycaster) plus the UI Toolkit panel.Pick, and who would actually RECEIVE a click there (`verdict`), with an `explanation` (blocked by X, not interactable / CanvasGroup.interactable false, raycastTarget off, no EventSystem for uGUI, legacy StandaloneInputModule …); a UI Toolkit element's `document` is the UIDocument that owns it, also when several share one PanelSettings — works in edit mode. click (play mode): dispatch pointer enter/down/up/click through ExecuteEvents at x/y or on `target` (a uGUI GameObject: refused with UI_BLOCKED + explanation if something covers it, unless force:true) or on a UI Toolkit `element` (PointerDown/Up); via:\"input\" sends a real simulated mouse click through simulate_input instead. Click results: `hitTest` and `element` are taken BEFORE dispatch (`afterClick` = what covers the element afterwards); `activated` true/false/null + `observed` say whether the target really reacted (UI Toolkit Button.clicked / Toggle change / click events on a plain element, uGUI Button.onClick / Toggle) — ok:true alone only means the click was dispatched (via:\"input\": the input was processed), so check `activated` (false comes with `reason` and `suggestion`). find_elements: interactable uGUI Selectables/click handlers and UI Toolkit controls with text / label / value (value = the edited value of EVERY editable control — a TextField's or InputField's string, numbers, bools, a DropdownField's choice, a uGUI Dropdown's index; label = a UI Toolkit field's caption, uGUI's visible text; text = the UI Toolkit displayed text, still a TextField's string for compatibility), interactable/visible flags, clickableAtCenter/blockedBy, and screen rects (screenRect bottom-left origin, imageRect top-left = camera_capture source:\"screen\" pixels, center to aim simulate_input at). screen_rect: on-screen bounds of any GameObject (RectTransform, renderer or collider bounds) or UITK element; world_to_screen: project a world point. set_text / submit (play mode): InputField, TMP_InputField or UITK TextField (fires onValueChanged / onSubmit / onEndEdit). Coordinates in `space` screen (default, origin bottom-left), image (origin top-left) or viewport (0–1).")]
        [MCPParam("action", EnumValues = new[] { "hit_test", "click", "find_elements", "screen_rect", "world_to_screen", "set_text", "submit" }, Description = "hit_test (default) | click | find_elements | screen_rect | world_to_screen | set_text | submit.")]
        [MCPParam("x", Type = "number", Description = "Screen point x in `space` (hit_test, click).")]
        [MCPParam("y", Type = "number", Description = "Screen point y in `space`.")]
        [MCPParam("space", EnumValues = new[] { "screen", "image", "viewport" }, Description = "x/y: screen (default; pixels, origin bottom-left), image (pixels, origin top-left, as in a camera_capture PNG) or viewport (0–1).")]
        [MCPParam("target", Type = "object", JsonSchema = InputTools.TargetSchema)]
        [MCPParam("element", Description = "UI Toolkit selector: Type, #name, .class, combinations (Button#play.primary) or a '/' path from find_elements (every returned path works unchanged). Searched in every active UIDocument, then panel overlays; the first visible match is used.")]
        [MCPParam("button", EnumValues = new[] { "left", "right", "middle" }, Description = "click: pointer button (default left).")]
        [MCPParam("clickCount", Type = "number", Description = "click: 1 (default) or 2 for a double click.")]
        [MCPParam("via", EnumValues = new[] { "event", "input" }, Description = "click: event (default; ExecuteEvents / UI Toolkit events, any input module) or input (a real mouse click through simulate_input, end to end).")]
        [MCPParam("force", Type = "boolean", Description = "click on a target that is covered by something else: dispatch to the target anyway (the result warns what the player would have hit). Default false = refuse with UI_BLOCKED.")]
        [MCPParam("mode", EnumValues = new[] { "pointer", "submit" }, Description = "UI Toolkit click: pointer (default; PointerDown/PointerUp) or submit (NavigationSubmitEvent — what keyboard/gamepad 'press' sends; Buttons treat it as a click).")]
        [MCPParam("query", Description = "find_elements: case-insensitive substring matched against label/text, name, type and path.")]
        [MCPParam("kinds", Type = "array", ItemType = "string", Description = "find_elements: only these kinds. uGUI: button, toggle, slider, scrollbar, input, dropdown, selectable, clickable. UI Toolkit: button, toggle, textField, slider, dropdown, foldout, field, scrollView, menuItem, label, text, element.")]
        [MCPParam("document", Description = "UI Toolkit: limit to one UIDocument (its GameObject name), or \"(panel)\" for panel overlays only (open dropdown rows, tooltips). Default: every document, then the overlays.")]
        [MCPParam("source", EnumValues = new[] { "all", "ugui", "uitk" }, Description = "find_elements: which UI system (default all).")]
        [MCPParam("includeHidden", Type = "boolean", Description = "find_elements: include inactive, invisible and off-screen elements (default false).")]
        [MCPParam("includeText", Type = "boolean", Description = "find_elements: also list UI Toolkit Labels/TextElements (default false).")]
        [MCPParam("checkClickable", Type = "boolean", Description = "find_elements: hit-test each visible uGUI element at its center → clickableAtCenter / blockedBy (default true).")]
        [MCPParam("limit", Type = "number", Description = "find_elements: page size (default 50, max 500).")]
        [MCPParam("offset", Type = "number", Description = "find_elements: skip this many (paging).")]
        [MCPParam("text", Description = "set_text: the new text.")]
        [MCPParam("submit", Type = "boolean", Description = "set_text: also submit afterwards (onSubmit/onEndEdit).")]
        [MCPParam("worldPoint", Type = "object", JsonSchema = @"{ ""type"": ""object"", ""description"": ""world_to_screen: {x, y, z} in world space."", ""properties"": { ""x"": { ""type"": ""number"" }, ""y"": { ""type"": ""number"" }, ""z"": { ""type"": ""number"" } } }")]
        [MCPParam("camera", Type = "object", JsonSchema = @"{ ""type"": [""string"", ""number"", ""object""], ""description"": ""screen_rect / world_to_screen: camera GameObject handle to project through (default: the canvas camera / Camera.main)."" }")]
        internal static object UiInteract(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action", "hit_test");
            try
            {
                switch (action)
                {
                    case "hit_test": return HitTest(args);
                    case "click": return Click(args);
                    case "find_elements": return FindElements(args);
                    case "screen_rect": return ScreenRect(args);
                    case "world_to_screen": return WorldToScreen(args);
                    case "set_text": return SetText(args, submitOnly: false);
                    case "submit": return SetText(args, submitOnly: true);
                    default:
                        var s = StringSuggest.Closest(action, Actions);
                        return ToolError.InvalidArgs($"Unknown action '{action}'.", null, s != null ? $"Did you mean '{s}'?" : "See the action enum.");
                }
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolException, $"ui_interact {action} threw {ex.GetType().Name}: {ex.Message}", null, false);
            }
        }

        // ─── Shared helpers ────────────────────────────────────────────

        private static bool Has(Dictionary<string, object> args, string key) => args.TryGetValue(key, out var v) && v != null;

        private static Dictionary<string, object> PlayModeRequired(string action) =>
            ToolError.Make(InputTools.PlayModeRequiredCode,
                $"ui_interact {action} needs play mode: it runs the game's UI event handlers.",
                "Enter play mode first (manage_editor {action:\"play\"}); hit_test, find_elements, screen_rect and world_to_screen work in edit mode.", false);

        private static bool TryResolveGameObject(Dictionary<string, object> args, string key, out GameObject go, out Dictionary<string, object> error)
        {
            go = null;
            error = null;
            var handle = ObjectRefResolver.ParseHandle(args[key]);
            var obj = ObjectRefResolver.Resolve(handle, out var why);
            go = obj as GameObject ?? (obj as Component)?.gameObject;
            if (go != null) return true;
            error = ToolError.NotFound($"{key} '{handle}'", new[] { handle + (why != null ? $" ({why})" : "") },
                "Use ui_interact find_elements (gameObject.hierarchyPath) or find_scene_objects to get a handle.");
            return false;
        }

        private static bool TryResolveElement(Dictionary<string, object> args, out VisualElement el, out UitkSupport.PanelInfo panel, out Dictionary<string, object> extra, out Dictionary<string, object> error)
        {
            el = null;
            panel = null;
            extra = null;
            error = null;
            var selector = ToolRegistry.GetString(args, "element");
            var found = UitkSupport.Find(selector, out var parseError);
            if (parseError != null)
            {
                error = ToolError.InvalidArgs(parseError);
                return false;
            }
            var document = ToolRegistry.GetString(args, "document");
            if (!string.IsNullOrEmpty(document)) found = found.Where(f => UitkSupport.InDocument(f.panel, document)).ToList();
            if (found.Count == 0)
            {
                var docs = UitkSupport.AllPanels().Count;
                error = ToolError.NotFound($"UI Toolkit element '{selector}'", null,
                    docs == 0 ? "No active UIDocument with a live panel exists." : "ui_interact find_elements {source:\"uitk\"} lists the elements and their paths.");
                return false;
            }
            var visible = found.Where(f => UitkSupport.IsVisible(f.el)).ToList();
            var pick = visible.Count > 0 ? visible[0] : found[0];
            el = pick.el;
            panel = pick.panel;
            if (found.Count > 1) extra = new Dictionary<string, object> { { "matches", (long)found.Count }, { "note", $"{found.Count} elements match '{selector}'; used the first visible one ({UitkSupport.PathOf(el, panel)})." } };
            return true;
        }

        /// <summary>NOT_SUPPORTED for screen-coordinate actions on an element of a RenderTexture / world-space panel (null for screen-space panels).</summary>
        internal static Dictionary<string, object> RequireScreenSpace(VisualElement el, UitkSupport.PanelInfo panel, string what)
        {
            if (panel == null || panel.IsScreenSpace) return null;
            var err = ToolError.NotSupported(
                $"{what} needs the element's screen position, but {UitkSupport.PathOf(el, panel)} is on {UitkSupport.DocumentLabel(panel)}, a {panel.SpaceReason}.",
                "Use ui_interact click with element and via:\"event\" (dispatched in panel space) or set_text/submit, which work on any panel; or aim simulate_input at the object that displays the panel.");
            err["panelSpace"] = panel.Space.ToString();
            err["document"] = UitkSupport.DocumentLite(panel);
            return err;
        }

        /// <summary>The screen point of the call: x/y, a target's aim point, or a UITK element's center.</summary>
        private static bool TryPoint(Dictionary<string, object> args, out Vector2 screen, out GameObject target, out Dictionary<string, object> error) =>
            TryPoint(args, false, out screen, out target, out _, out error);

        /// <param name="preferReceivingPoint">For a uGUI target: aim at a point where a click really reaches it (its uncovered part) instead of the plain center.</param>
        private static bool TryPoint(Dictionary<string, object> args, bool preferReceivingPoint, out Vector2 screen, out GameObject target, out string aimNote, out Dictionary<string, object> error)
        {
            screen = default;
            target = null;
            aimNote = null;
            error = null;
            var size = ScreenGeometry.GetScreenSize(out _);
            if (Has(args, "x") || Has(args, "y"))
            {
                if (!Has(args, "x") || !Has(args, "y")) { error = ToolError.InvalidArgs("Pass both x and y."); return false; }
                if (!ScreenCoords.TryParseSpace(ToolRegistry.GetString(args, "space", "screen"), out var space, out var spaceError)) { error = ToolError.InvalidArgs(spaceError); return false; }
                screen = ScreenCoords.ToScreen(new Vector2(ToolRegistry.GetFloat(args, "x"), ToolRegistry.GetFloat(args, "y")), space, size.x, size.y);
                if (Has(args, "target") && !TryResolveGameObject(args, "target", out target, out error)) return false;
                return true;
            }
            // A UI Toolkit element is more specific than a GameObject target (often its UIDocument).
            if (Has(args, "element"))
            {
                if (!TryResolveElement(args, out var el, out var panel, out _, out error)) return false;
                error = RequireScreenSpace(el, panel, "Aiming at this element");
                if (error != null) return false;
                screen = UitkSupport.ScreenRectOf(el, panel, size.y).center;
                return true;
            }
            if (Has(args, "target"))
            {
                if (!TryResolveGameObject(args, "target", out target, out error)) return false;
                if (preferReceivingPoint && UiHitTester.TryReceivingPoint(target, out var receiving, out var centerBlocked))
                {
                    screen = receiving;
                    if (centerBlocked) aimNote = "The target's center is covered; aimed at an uncovered part of it that receives the click.";
                    return true;
                }
                if (!ScreenGeometry.TryGetAimPoint(target, out screen, out var aimError))
                {
                    error = ToolError.Make("TARGET_NOT_ON_SCREEN", aimError, "ui_interact screen_rect shows where it is; scroll/move it into view or pass x/y.", false,
                        new Dictionary<string, object> { { "target", ObjectRefResolver.Describe(target) } });
                    return false;
                }
                return true;
            }
            error = ToolError.InvalidArgs("No point: pass x/y (with space), target, or element.", null,
                "Get coordinates from find_elements (center / imageCenter) or straight off a camera_capture source:\"screen\" image with space:\"image\".");
            return false;
        }

        // ─── hit_test ──────────────────────────────────────────────────

        private static object HitTest(Dictionary<string, object> args)
        {
            if (!TryPoint(args, out var screen, out var target, out var error)) return error;
            var size = ScreenGeometry.GetScreenSize(out var sizeSource);
            Dictionary<string, object> d;
#if UNITY_MCP_HAS_UGUI
            var r = UiHitTester.Test(screen, target);
            d = UiHitTester.ToJson(r);
#else
            var f = new UiHitFacts { HasEventSystem = false, EventSystemEnabled = false, PointOnScreen = ScreenCoords.IsOnScreen(screen, size.x, size.y) };
            UiHitTester.ApplyUitk(f, UitkSupport.PickFacts(screen));
            d = new Dictionary<string, object>
            {
                { "point", ScreenCoords.DescribePoint(screen, size.x, size.y) },
                { "ugui", "com.unity.ugui is not installed: no EventSystem raycasts." },
                { "verdict", UiHitExplainer.Verdict(f) },
                { "explanation", UiHitExplainer.Build(f).Cast<object>().ToList() }
            };
#endif
            var uitk = UitkSupport.PickJson(screen);
            if (uitk != null) d["uiToolkit"] = uitk;
            if (target != null) d["target"] = ObjectRefResolver.Describe(target);
            d["screenSize"] = new Dictionary<string, object> { { "width", (long)size.x }, { "height", (long)size.y }, { "source", sizeSource } };
            if (!Application.isPlaying) d["note"] = "Edit mode: raycasts use the edit-time layout; Screen Space-Overlay canvases are sized to the Game view.";
            return d;
        }

        // ─── click ─────────────────────────────────────────────────────

        private static object Click(Dictionary<string, object> args)
        {
            if (!EditorApplication.isPlaying) return PlayModeRequired("click");
            var clickCount = Mathf.Clamp(ToolRegistry.GetInt(args, "clickCount", 1), 1, 3);
            var buttonName = ToolRegistry.GetString(args, "button", "left");
            var via = ToolRegistry.GetString(args, "via", "event");

            // UI Toolkit element by selector.
            if (Has(args, "element") && !Has(args, "x") && !Has(args, "target"))
            {
                if (!TryResolveElement(args, out var el, out var panel, out var extra, out var err)) return err;
                var size = ScreenGeometry.GetScreenSize(out _);
                // Described BEFORE dispatch: the click may open a panel or start a load that covers it.
                var before = UitkSupport.Describe(el, panel, size, brief: false);
                if (via == "input")
                {
                    var notScreen = RequireScreenSpace(el, panel, "click via:\"input\"");
                    if (notScreen != null) return notScreen;
                    return ViaInput(args, UitkSupport.ScreenRectOf(el, panel, size.y).center, null, el, panel, before, extra);
                }
                var res = ClickUitkElement(el, panel, el.worldBound.center, buttonName, clickCount, ToolRegistry.GetString(args, "mode", "pointer"), before);
                if (extra != null) foreach (var kv in extra) res[kv.Key] = kv.Value;
                return res;
            }

            if (!TryPoint(args, !ToolRegistry.GetBool(args, "force"), out var screen, out var target, out var aimNote, out var error)) return error;
            if (via == "input") return ViaInput(args, screen, target, null, null, null, null);

#if UNITY_MCP_HAS_UGUI
            // Hit-tested BEFORE dispatch: the click may change what is on screen.
            var hit = UiHitTester.Test(screen, target, includeIgnored: true, includeUitk: true);
            var facts = hit.Facts;
            var summary = HitSummary(facts);
            var sizeNow = ScreenGeometry.GetScreenSize(out _);

            if (target != null && !UiHitExplainer.TargetReceives(facts))
            {
                if (!ToolRegistry.GetBool(args, "force"))
                    return ToolError.Make(BlockedCode,
                        $"A click on {UiHitTester.PathOf(target)} would not reach it: {UiHitExplainer.Verdict(facts)}.",
                        "Read `explanation`; fix the blocker, click what actually receives it, or pass force:true to dispatch to the target anyway.", false,
                        new Dictionary<string, object> { { "hitTest", summary }, { "point", ScreenCoords.DescribePoint(screen, sizeNow.x, sizeNow.y) }, { "target", ObjectRefResolver.Describe(target) } });
                Dictionary<string, object> forced;
                using (var probe = UguiClickProbe.For(ExecuteEvents.GetEventHandler<IPointerClickHandler>(target) ?? target))
                {
                    forced = UiHitTester.DispatchClick(hit.EventSystem, target, new RaycastResult { gameObject = target, screenPosition = screen }, screen, ToInputButton(buttonName), clickCount);
                    probe.Report(forced);
                }
                forced["ok"] = true;
                forced["dispatchedTo"] = "ugui";
                forced["forced"] = true;
                forced["warning"] = $"Forced: a player clicking here would hit {(facts.Hits.Count > 0 ? facts.Hits[0].Path : "nothing")}, not the target.";
                forced["hitTest"] = summary;
                forced["point"] = ScreenCoords.DescribePoint(screen, sizeNow.x, sizeNow.y);
                return forced;
            }

            var first = hit.Raw.FirstOrDefault(h => h.gameObject != null);
            var topIsPanel = first.gameObject != null && first.module != null && first.module.GetType().Name == "PanelRaycaster";
            if (first.gameObject == null || topIsPanel)
            {
                var uitk = ClickUitkAt(screen, buttonName, clickCount, ToolRegistry.GetString(args, "mode", "pointer"));
                if (uitk != null)
                {
                    uitk["hitTest"] = summary;
                    return uitk;
                }
                if (first.gameObject == null)
                    return ToolError.Make(NothingHitCode, "Nothing that receives pointer events is under the point.",
                        "Read `explanation`; aim with find_elements centers, or check the point with hit_test.", false,
                        new Dictionary<string, object> { { "hitTest", summary }, { "point", ScreenCoords.DescribePoint(screen, sizeNow.x, sizeNow.y) } });
            }

            Dictionary<string, object> result;
            using (var probe = UguiClickProbe.For(hit.ClickReceiver ?? hit.DownReceiver ?? first.gameObject))
            {
                result = UiHitTester.DispatchClick(hit.EventSystem, first.gameObject, first, screen, ToInputButton(buttonName), clickCount);
                probe.Report(result);
            }
            result["ok"] = true;
            result["dispatchedTo"] = "ugui";
            result["hitObject"] = UiHitTester.Lite(first.gameObject);
            result["hitTest"] = summary;
            result["point"] = ScreenCoords.DescribePoint(screen, sizeNow.x, sizeNow.y);
            if (aimNote != null) result["aimNote"] = aimNote;
            if (hit.EventSystem == null) result["warning"] = "No EventSystem: the click was dispatched directly, but a real player's click would reach nothing.";
            else if (!string.IsNullOrEmpty(facts.InputModuleProblem)) result["warning"] = facts.InputModuleProblem;
            if (target != null) result["target"] = ObjectRefResolver.Describe(target);
            return result;
#else
            var onlyUitk = ClickUitkAt(screen, buttonName, clickCount, ToolRegistry.GetString(args, "mode", "pointer"));
            if (onlyUitk != null) return onlyUitk;
            return ToolError.NotSupported("com.unity.ugui is not installed and no UI Toolkit element is under the point.", "Use element to click a UI Toolkit control, or via:\"input\".");
#endif
        }

        /// <summary>The hit-test summary embedded in click results — always taken BEFORE anything is dispatched.</summary>
        private static Dictionary<string, object> HitSummary(UiHitFacts facts)
        {
            var d = new Dictionary<string, object>
            {
                { "when", "before dispatch" },
                { "verdict", UiHitExplainer.Verdict(facts) },
                { "explanation", UiHitExplainer.Build(facts).Cast<object>().ToList() },
                { "topHit", facts.Hits.Count > 0 ? facts.Hits[0].Path : null }
            };
            if (facts.UitkPicked != null) d["uiToolkit"] = facts.UitkReceiver ?? facts.UitkPicked;
            return d;
        }

        private static Dictionary<string, object> ClickUitkAt(Vector2 screen, string buttonName, int clickCount, string mode)
        {
            var picks = UitkSupport.PickAt(screen);
            if (picks.Count == 0) return null;
            var (el, panel, pp) = picks[0];
            var size = ScreenGeometry.GetScreenSize(out _);
            var res = ClickUitkElement(el, panel, pp, buttonName, clickCount, mode, UitkSupport.Describe(el, panel, size, brief: false));
            res["point"] = ScreenCoords.DescribePoint(screen, size.x, size.y);
            return res;
        }

        /// <summary>Dispatch UI Toolkit events to <paramref name="el"/> and report whether its control activated; <paramref name="before"/> is its description taken before the click.</summary>
        private static Dictionary<string, object> ClickUitkElement(VisualElement el, UitkSupport.PanelInfo panel, Vector2 panelPoint, string buttonName, int clickCount, string mode, Dictionary<string, object> before)
        {
            Dictionary<string, object> res;
            var observed = UitkSupport.ReceiverOf(el) ?? el;
            using (var probe = new UitkClickProbe(observed, UitkSupport.PathOf(observed, panel)))
            {
                res = UitkSupport.Click(el, panel, panelPoint, ButtonIndex(buttonName), clickCount, mode);
                res["ok"] = true;
                res["dispatchedTo"] = "uitk";
                probe.Report(res);
                if (probe.Activated != true) AddNotActivated(res, DiagnoseUitk(probe, null, null, viaInput: false, mode));
            }
            res["element"] = before;
            // After the click, labelled as such: what covers the element now (a panel the click opened, a loading screen …).
            res["afterClick"] = UitkSupport.Occlusion(el, panel, ScreenGeometry.GetScreenSize(out _));
            return res;
        }

        private static int ButtonIndex(string name) => name == "right" ? 1 : name == "middle" ? 2 : 0;

#if UNITY_MCP_HAS_UGUI
        private static PointerEventData.InputButton ToInputButton(string name) =>
            name == "right" ? PointerEventData.InputButton.Right : name == "middle" ? PointerEventData.InputButton.Middle : PointerEventData.InputButton.Left;
#endif

        /// <summary>
        /// A real simulated mouse click through simulate_input, plus what plain input cannot tell:
        /// the hit test BEFORE dispatch, and whether the target actually activated (probe on the
        /// requested element, the UI Toolkit control picked at the point, or the uGUI receiver).
        /// </summary>
        private static object ViaInput(Dictionary<string, object> args, Vector2 screen, GameObject target,
            VisualElement el, UitkSupport.PanelInfo panel, Dictionary<string, object> elementBefore, Dictionary<string, object> extra)
        {
#if UNITY_MCP_INPUT_SIM
            var inputArgs = new Dictionary<string, object>
            {
                { "action", "mouse_click" },
                { "x", (double)screen.x },
                { "y", (double)screen.y },
                { "space", "screen" },
                { "button", ToolRegistry.GetString(args, "button", "left") },
                { "clickCount", (double)Mathf.Clamp(ToolRegistry.GetInt(args, "clickCount", 1), 1, 3) }
            };
            var facts = PreDispatchFacts(screen, target, out var uguiReceiver);
            var hitTest = HitSummary(facts);
            IUiClickProbe probe = null;
            try
            {
                // Observe the requested element, else what a player's click at the point reaches.
                if (el != null)
                {
                    var observed = UitkSupport.ReceiverOf(el) ?? el;
                    probe = new UitkClickProbe(observed, UitkSupport.PathOf(observed, panel));
                }
                else if (target == null && UiHitExplainer.UitkTakesClick(facts))
                {
                    var picks = UitkSupport.PickAt(screen);
                    if (picks.Count > 0)
                    {
                        var observed = UitkSupport.ReceiverOf(picks[0].el) ?? picks[0].el;
                        probe = new UitkClickProbe(observed, $"{UitkSupport.PathOf(observed, picks[0].panel)} ({UitkSupport.DocumentLabel(picks[0].panel)})");
                    }
                }
#if UNITY_MCP_HAS_UGUI
                else if (uguiReceiver != null) probe = UguiClickProbe.For(uguiReceiver);
#endif
                var r = InputTools.SimulateInput(inputArgs);
                if (r is Task<object> t)
                {
                    var p = probe;
                    probe = null; // Annotate owns it now
                    return Annotate(t, target, p, facts, hitTest, el, panel, elementBefore, extra);
                }
                if (r is Dictionary<string, object> err) err["hitTest"] = hitTest;
                return r;
            }
            finally
            {
                probe?.Dispose();
            }
#else
            InputHandlingInfo.CanSimulate(out var reason, out var suggestion);
            return ToolError.NotSupported("via:\"input\" needs simulate_input: " + (reason ?? "Unity 6 + Input System required."), "Use via:\"event\" (the default).");
#endif
        }

        /// <summary>Hit-test facts at the point (uGUI + UI Toolkit) and the uGUI object that would receive the click.</summary>
        private static UiHitFacts PreDispatchFacts(Vector2 screen, GameObject target, out GameObject uguiReceiver)
        {
            uguiReceiver = null;
#if UNITY_MCP_HAS_UGUI
            var hit = UiHitTester.Test(screen, target, includeIgnored: false, includeUitk: true);
            uguiReceiver = target != null
                ? (ExecuteEvents.GetEventHandler<IPointerClickHandler>(target) ?? target)
                : (hit.ClickReceiver ?? hit.DownReceiver);
            return hit.Facts;
#else
            var f = new UiHitFacts { HasEventSystem = false, EventSystemEnabled = false };
            UiHitTester.ApplyUitk(f, UitkSupport.PickFacts(screen));
            return f;
#endif
        }

        /// <summary>Frames the UI gets, after the input sequence completed, to react before a click counts as "not activated".</summary>
        private const int ActivationGraceFrames = 3;

        private static async Task<object> Annotate(Task<object> t, GameObject target, IUiClickProbe probe, UiHitFacts facts,
            Dictionary<string, object> hitTest, VisualElement el, UitkSupport.PanelInfo panel, Dictionary<string, object> elementBefore, Dictionary<string, object> extra)
        {
            try
            {
                var r = await t;
                if (!(r is Dictionary<string, object> d)) return r;
                d["via"] = "input";
                d.Remove("ui"); // superseded by hitTest (same point, same moment, plus UI Toolkit)
                d["hitTest"] = hitTest;
                if (target != null && !d.ContainsKey("target")) d["target"] = ObjectRefResolver.Describe(target);
                if (elementBefore != null) d["element"] = elementBefore;
                if (extra != null) foreach (var kv in extra) d[kv.Key] = kv.Value;
                var completed = d.TryGetValue("state", out var st) && st as string == "completed";
                if (probe != null && completed)
                {
                    // UI reacts in the frame the release is processed; allow a few more before concluding.
                    var startFrame = Time.frameCount;
                    var deadline = EditorApplication.timeSinceStartup + 1.5;
                    while (probe.Activated == false && EditorApplication.isPlaying && Time.frameCount - startFrame < ActivationGraceFrames && EditorApplication.timeSinceStartup < deadline)
                        await Task.Delay(10);
                    probe.Report(d);
                    if (probe.Activated == false)
                    {
                        AddNotActivated(d, probe is UitkClickProbe up ? DiagnoseUitk(up, elementBefore, facts, viaInput: true, "pointer") : DiagnoseUgui(facts));
                        d["warning"] = "ok:true only means the simulated input was delivered and processed; the target did NOT activate (activated:false).";
                    }
                }
                else if (probe == null && completed)
                {
                    d["activated"] = null;
                    d["activation"] = "not observable: no UI Toolkit element or uGUI click receiver at the point — verify the game state the click should change";
                }
                if (el != null && panel != null) d["afterClick"] = UitkSupport.Occlusion(el, panel, ScreenGeometry.GetScreenSize(out _));
                return d;
            }
            finally
            {
                probe?.Dispose();
            }
        }

        private static void AddNotActivated(Dictionary<string, object> d, (string reason, string suggestion) why)
        {
            d["reason"] = why.reason;
            d["suggestion"] = why.suggestion;
        }

        /// <summary>Why a UI Toolkit control did not activate, most specific cause first.</summary>
        private static (string, string) DiagnoseUitk(UitkClickProbe probe, Dictionary<string, object> elementBefore, UiHitFacts facts, bool viaInput, string mode)
        {
            const string verify = "verify the game state the click should change";
            if (!probe.Target.enabledInHierarchy)
                return ("The element is disabled (enabledInHierarchy false): it ignores input — a player could not activate it either.",
                    "Enable it (or wait until the game does), then click again.");
            if (probe.Delivered)
                return ("The events reached the element but it did not activate (a Button fires on a left-button press AND release inside its bounds; a hidden or zero-size element never contains the point).",
                    mode == "submit" ? $"Check the element's handlers and {verify}." : $"Try mode:\"submit\" (NavigationSubmitEvent, what a keyboard/gamepad press sends) and {verify}.");
            if (!viaInput)
                return ("No event reached the element (it is not in a live panel, or a parent stopped the events).", $"Check the element is attached to a visible UIDocument and {verify}.");
            if (elementBefore != null && elementBefore.TryGetValue("blockedBy", out var b))
                return ($"A click at the element's center does not reach it: it is covered by {b}{(elementBefore.TryGetValue("blockedByDocument", out var bd) ? $" ({bd})" : "")}.",
                    "Close or wait for what covers it (hitTest shows it), then click again; via:\"event\" would dispatch to the element anyway, which a player could not do.");
            if (facts != null && !UiHitExplainer.UitkTakesClick(facts))
                return ($"A player's click at this point does not reach UI Toolkit: {UiHitExplainer.Verdict(facts)}.", "hitTest shows what a player's click hits there.");
            if (UitkRuntimeFocus.State == "unavailable" && !Application.isFocused)
                return ("UI Toolkit's runtime event system ignores input while the editor is unfocused, and this Unity version has no hook to lift that.",
                    $"Use via:\"event\" (UI Toolkit pointer events dispatched to the element) or focus the Game view, and {verify}.");
            if (facts != null && !string.IsNullOrEmpty(facts.InputModuleProblem))
                return (facts.InputModuleProblem, "Use via:\"event\", or give the EventSystem an InputSystemUIInputModule.");
            return ("The Input System processed the simulated click, but no pointer event reached the element.",
                $"Retry with via:\"event\" (UI Toolkit pointer events dispatched to the element); simulate_input status shows the routing; {verify}.");
        }

        /// <summary>Why a uGUI Button/Toggle did not activate on a simulated click.</summary>
        private static (string, string) DiagnoseUgui(UiHitFacts facts)
        {
            if (!facts.HasEventSystem || !facts.EventSystemEnabled)
                return ("No enabled EventSystem: uGUI gets no player input.", "Add an EventSystem with InputSystemUIInputModule, or use via:\"event\".");
            if (!string.IsNullOrEmpty(facts.InputModuleProblem))
                return (facts.InputModuleProblem, "Use via:\"event\", or give the EventSystem an InputSystemUIInputModule.");
            if (facts.ReceiverInteractable == false)
                return ($"The receiver is not interactable ({facts.NotInteractableReason ?? "Selectable.IsInteractable() is false"}).", "Make it interactable (or wait until the game does), then click again.");
            if ((facts.Target != null || facts.TargetId != null) && !UiHitExplainer.TargetReceives(facts))
                return ($"A click at this point does not reach the target: {UiHitExplainer.Verdict(facts)}.", "hitTest explains what covers it; fix the blocker or aim at an uncovered point.");
            return ("The Input System processed the simulated click, but the target's onClick/onValueChanged did not fire.", "Retry with via:\"event\" (direct ExecuteEvents dispatch); hitTest shows what a player's click hits.");
        }

        // ─── find_elements ─────────────────────────────────────────────

        private static object FindElements(Dictionary<string, object> args)
        {
            var source = ToolRegistry.GetString(args, "source", "all");
            var query = ToolRegistry.GetString(args, "query", null);
            var includeHidden = ToolRegistry.GetBool(args, "includeHidden");
            var includeText = ToolRegistry.GetBool(args, "includeText");
            var checkClickable = ToolRegistry.GetBool(args, "checkClickable", true);
            var limit = Mathf.Clamp(ToolRegistry.GetInt(args, "limit", 50), 1, 500);
            var offset = Math.Max(0, ToolRegistry.GetInt(args, "offset", 0));
            var kinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (args.TryGetValue("kinds", out var rawKinds) && rawKinds is List<object> kl)
                foreach (var k in kl) if (k != null) kinds.Add(k.ToString());

            var size = ScreenGeometry.GetScreenSize(out var sizeSource);
            var rows = new List<Dictionary<string, object>>();
            var notes = new List<object>();

            if (source == "all" || source == "ugui")
            {
#if UNITY_MCP_HAS_UGUI
                foreach (var go in UiHitTester.CandidateObjects())
                {
                    if (!includeHidden && !go.activeInHierarchy) continue;
                    if (kinds.Count > 0 && !kinds.Contains(UiHitTester.KindOf(go))) continue;
                    var row = UiHitTester.DescribeElement(go, false, size);
                    if (!includeHidden && !(row.TryGetValue("visible", out var v) && v is bool vb && vb)) continue;
                    if (!MatchesQuery(row, query)) continue;
                    row["__go"] = go;
                    rows.Add(row);
                }
#else
                notes.Add("com.unity.ugui is not installed: no uGUI elements.");
#endif
            }
            if (source == "all" || source == "uitk")
            {
                var document = ToolRegistry.GetString(args, "document");
                foreach (var (el, panel) in UitkSupport.Interactables(includeText || kinds.Contains("label") || kinds.Contains("text")))
                {
                    if (!string.IsNullOrEmpty(document) && !UitkSupport.InDocument(panel, document)) continue;
                    if (kinds.Count > 0 && !kinds.Contains(UitkSupport.KindOf(el))) continue;
                    var row = UitkSupport.Describe(el, panel, size, brief: false);
                    if (!includeHidden && !(row.TryGetValue("visible", out var v) && v is bool vb && vb)) continue;
                    if (!MatchesQuery(row, query)) continue;
                    rows.Add(row);
                }
                foreach (var skipped in UitkSupport.SkippedPanels())
                {
                    var sd = (Dictionary<string, object>)skipped;
                    var doc = sd["document"] as Dictionary<string, object>;
                    notes.Add($"UI Toolkit document '{(doc != null ? doc["name"] : "?")}' skipped: {sd["reason"]}. Its elements have no screen position; ui_interact click {{element, via:\"event\"}} and set_text still work on them.");
                }
            }

            // Reading order: top to bottom, then left to right (image space).
            rows.Sort((a, b) =>
            {
                var ay = ImageY(a);
                var by = ImageY(b);
                if (Math.Abs(ay - by) > 4) return ay.CompareTo(by);
                return ImageX(a).CompareTo(ImageX(b));
            });

            var page = rows.Skip(offset).Take(limit).ToList();
#if UNITY_MCP_HAS_UGUI
            if (checkClickable)
            {
                foreach (var row in page)
                {
                    if (!(row.TryGetValue("__go", out var g) && g is GameObject go)) continue;
                    var full = UiHitTester.DescribeElement(go, true, size);
                    if (full.TryGetValue("clickableAtCenter", out var c)) row["clickableAtCenter"] = c;
                    if (full.TryGetValue("blockedBy", out var bb)) row["blockedBy"] = bb;
                    if (full.TryGetValue("clickablePoint", out var cp)) row["clickablePoint"] = cp;
                }
            }
#endif
            foreach (var row in rows) row.Remove("__go");

            var d = new Dictionary<string, object>
            {
                { "elements", page.Cast<object>().ToList() },
                { "count", (long)page.Count },
                { "total", (long)rows.Count },
                { "offset", (long)offset },
                { "hasMore", offset + page.Count < rows.Count },
                { "screenSize", new Dictionary<string, object> { { "width", (long)size.x }, { "height", (long)size.y }, { "source", sizeSource } } },
                { "coordinates", "screenRect/center: pixels, origin bottom-left (simulate_input default space). imageRect/imageCenter: pixels, origin top-left — same pixels as camera_capture source:\"screen\"." }
            };
            if (notes.Count > 0) d["notes"] = notes;
            if (!Application.isPlaying) d["note"] = "Edit mode: rects come from the edit-time layout sized to the Game view.";
            return d;
        }

        private static double ImageY(Dictionary<string, object> row) =>
            row.TryGetValue("imageRect", out var r) && r is Dictionary<string, object> d && d.TryGetValue("y", out var y) ? Convert.ToDouble(y) : double.MaxValue;

        private static double ImageX(Dictionary<string, object> row) =>
            row.TryGetValue("imageRect", out var r) && r is Dictionary<string, object> d && d.TryGetValue("x", out var x) ? Convert.ToDouble(x) : double.MaxValue;

        internal static bool MatchesQuery(Dictionary<string, object> row, string query)
        {
            if (string.IsNullOrEmpty(query)) return true;
            bool Hit(object o) => o != null && o.ToString().IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            foreach (var key in new[] { "label", "text", "name", "type", "path", "kind" })
                if (row.TryGetValue(key, out var v) && Hit(v)) return true;
            if (row.TryGetValue("gameObject", out var g) && g is Dictionary<string, object> gd)
                if ((gd.TryGetValue("name", out var n) && Hit(n)) || (gd.TryGetValue("hierarchyPath", out var p) && Hit(p))) return true;
            return false;
        }

        // ─── screen_rect / world_to_screen ─────────────────────────────

        private static bool TryCamera(Dictionary<string, object> args, out Camera cam, out Dictionary<string, object> error)
        {
            cam = null;
            error = null;
            if (!Has(args, "camera")) return true;
            if (!TryResolveGameObject(args, "camera", out var go, out error)) return false;
            cam = go.GetComponent<Camera>();
            if (cam == null) { error = ToolError.InvalidArgs($"'{go.name}' has no Camera component."); return false; }
            return true;
        }

        private static object ScreenRect(Dictionary<string, object> args)
        {
            if (!TryCamera(args, out var cam, out var error)) return error;
            if (Has(args, "element"))
            {
                if (!TryResolveElement(args, out var el, out var panel, out var extra, out error)) return error;
                var notScreen = RequireScreenSpace(el, panel, "screen_rect");
                if (notScreen != null) return notScreen;
                var size = ScreenGeometry.GetScreenSize(out _);
                var d = UitkSupport.Describe(el, panel, size, brief: false);
                if (extra != null) foreach (var kv in extra) d[kv.Key] = kv.Value;
                return d;
            }
            if (!Has(args, "target")) return ToolError.InvalidArgs("screen_rect needs target (a GameObject handle) or element (a UI Toolkit selector).");
            if (!TryResolveGameObject(args, "target", out var go, out error)) return error;
            var r = ScreenGeometry.Describe(go, cam, out var why);
            if (r == null) return ToolError.Make(ToolErrorCodes.ToolError, why ?? "Could not compute a screen rect.", "Pass camera, or make sure a Camera.main exists.", false);
            r["object"] = ObjectRefResolver.Describe(go);
            r["activeInHierarchy"] = go.activeInHierarchy;
            if (!Application.isPlaying) r["note"] = "Edit mode: Screen Space-Overlay canvases are laid out for the Game view size.";
            return r;
        }

        private static object WorldToScreen(Dictionary<string, object> args)
        {
            if (!TryCamera(args, out var cam, out var error)) return error;
            if (!(args.TryGetValue("worldPoint", out var raw) && raw is Dictionary<string, object> wp))
                return ToolError.InvalidArgs("world_to_screen needs worldPoint {x, y, z}.");
            cam = cam != null ? cam : ScreenGeometry.DefaultCamera();
            if (cam == null) return ToolError.Make(ToolErrorCodes.ToolError, "No camera to project through (no Camera.main).", "Pass camera.", false);
            var world = new Vector3(ToolRegistry.GetFloat(wp, "x"), ToolRegistry.GetFloat(wp, "y"), ToolRegistry.GetFloat(wp, "z"));
            var p = cam.WorldToScreenPoint(world);
            var size = ScreenGeometry.GetScreenSize(out _);
            var d = ScreenCoords.DescribePoint(new Vector2(p.x, p.y), size.x, size.y);
            d["depth"] = Math.Round(p.z, 4);
            d["behindCamera"] = p.z <= 0;
            if (p.z <= 0) d["onScreen"] = false;
            d["camera"] = cam.name;
            return d;
        }

        // ─── set_text / submit ─────────────────────────────────────────

        private static object SetText(Dictionary<string, object> args, bool submitOnly)
        {
            var action = submitOnly ? "submit" : "set_text";
            if (!EditorApplication.isPlaying) return PlayModeRequired(action);
            var text = ToolRegistry.GetString(args, "text", null);
            if (!submitOnly && text == null) return ToolError.InvalidArgs("set_text needs `text`.");
            var submit = submitOnly || ToolRegistry.GetBool(args, "submit");

            if (Has(args, "element"))
            {
                if (!TryResolveElement(args, out var el, out var panel, out var extra, out var err)) return err;
                var d = new Dictionary<string, object> { { "ok", true }, { "action", action } };
                if (!submitOnly)
                {
                    if (!UitkSupport.SetText(el, text, out var how, out var setError))
                        return ToolError.Make(ToolErrorCodes.InvalidArgs, setError, "Target a TextField (find_elements {kinds:[\"textField\"]}).", false);
                    d["set"] = how;
                }
                if (submit) { UitkSupport.Submit(el); d["submitted"] = "NavigationSubmitEvent + KeyDown(Return)"; }
                var size = ScreenGeometry.GetScreenSize(out _);
                d["element"] = UitkSupport.Describe(el, panel, size, brief: false);
                if (extra != null) foreach (var kv in extra) d[kv.Key] = kv.Value;
                return d;
            }

            if (!Has(args, "target")) return ToolError.InvalidArgs($"{action} needs target (an InputField / TMP_InputField GameObject) or element (a UI Toolkit TextField selector).");
            if (!TryResolveGameObject(args, "target", out var go, out var error)) return error;

            var field = go.GetComponents<Component>().FirstOrDefault(c => c != null && (c.GetType().Name == "InputField" || c.GetType().Name == "TMP_InputField" || InheritsName(c.GetType(), "TMP_InputField") || InheritsName(c.GetType(), "InputField")));
            var result = new Dictionary<string, object> { { "ok", true }, { "action", action }, { "object", ObjectRefResolver.Describe(go) } };
            if (field != null)
            {
                var textProp = field.GetType().GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                if (!submitOnly)
                {
                    textProp?.SetValue(field, text);
                    result["set"] = field.GetType().Name + ".text";
                }
                var current = textProp?.GetValue(field) as string ?? "";
                result["text"] = current;
                if (submit)
                {
                    var fired = new List<object>();
                    foreach (var evName in new[] { "onSubmit", "onEndEdit" })
                    {
                        var ev = field.GetType().GetProperty(evName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(field);
                        var invoke = ev?.GetType().GetMethod("Invoke", new[] { typeof(string) });
                        if (invoke == null) continue;
                        invoke.Invoke(ev, new object[] { current });
                        fired.Add(evName);
                    }
                    result["submitted"] = fired;
                }
                return result;
            }

            if (!submitOnly)
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"'{go.name}' has no InputField or TMP_InputField.", "Target the input field object (find_elements {kinds:[\"input\"]}).", false);

#if UNITY_MCP_HAS_UGUI
            var es = UiHitTester.FindEventSystem();
            var handler = ExecuteEvents.GetEventHandler<ISubmitHandler>(go);
            if (handler == null)
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"Neither '{go.name}' nor its parents handle submit (ISubmitHandler).", "Submit a Button / InputField, or use click.", false);
            ExecuteEvents.Execute(handler, new BaseEventData(es), ExecuteEvents.submitHandler);
            result["submitted"] = new List<object> { "ISubmitHandler.OnSubmit" };
            result["receiver"] = ObjectRefResolver.Describe(handler);
            return result;
#else
            return ToolError.NotSupported("com.unity.ugui is not installed.");
#endif
        }

        private static bool InheritsName(Type t, string name)
        {
            for (; t != null; t = t.BaseType) if (t.Name == name) return true;
            return false;
        }
    }
}

#endif
