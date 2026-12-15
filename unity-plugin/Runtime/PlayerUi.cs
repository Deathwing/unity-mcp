// PlayerUi — built-in UI Toolkit commands of the development-player bridge:
// player_ui_query (visible elements by selector / name / class / text),
// player_ui_click (pointer events, an explicit ClickEvent, or focus +
// NavigationSubmitEvent), player_ui_scroll (WheelEvent; a uGUI ScrollRect
// through PlayerUgui when the EventSystem's topmost hit is uGUI), player_ui_key (key /
// text / navigation / submit / cancel events to the innermost focused element, as
// real keys reach it: UitkTextInput) and
// player_ui_pointer (hover, drag), each with an observed outcome.
//
// The element model and selector grammar are a runtime copy of the Editor's
// ui_interact (Editor/UitkSupport.cs) — the Runtime assembly cannot reference
// the Editor one — so paths, rects and modes read the same in Editor play mode
// and in a built player. Pointer dispatch is shared (UitkPointerDispatch):
// events are targeted and update the panel's pointer state, so they reach the
// chosen element whatever the real cursor, window focus or other players do.
//
// Ownership: UIDocuments that share one PanelSettings share ONE panel, so a
// panel-wide fact (a pick, the focused element) belongs to the document whose
// root is the element's nearest ancestor (OwnerOf), never "the first document
// on that panel". Elements under no document root — dropdown popups
// (GenericDropdownMenu mounts on the panel's visualTree), tooltips a game
// attaches to the panel root — are panel overlays: document null, owner
// "panelOverlay", paths relative to the panel root. Panels are walked once
// each however many documents share them.
//
// Outcome: events are dispatched synchronously into the panel, then the
// command waits settleFrames frames (layout, bindings, scene loads) and
// compares a snapshot of every visible element (path → type/text/classes/
// enabled/value), overlays included, taken before and after. A probe on the
// panel root records where every pointer / click / navigation / key event went
// (deliveredTo), a probe on the element itself (and on the control that
// captured the pointer, which alone gets the PointerUp) what actually arrived
// (received), and a Button's Clickable is watched. "observed" = a handler,
// focus / value or a visible UI change, or the target leaving the panel after
// receiving the events (a popup dismissing itself); "dispatched" = events
// arrived but nothing visible changed; "not_delivered" = none reached the
// element (a parent stopped them).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using UnityEngine;

#if UNITY_MCP_HAS_UITK
using UnityEngine.UIElements;
#endif

namespace UnityMCP.Runtime
{
    internal static class PlayerUi
    {
        private static (string path, IDisposable subscription, Func<object> receipt) NoSubmitObservation(string path, string reason) =>
            (path, null, () => SubmitReceipt(path, null, null, null, reason));

        private static object SubmitReceipt(string path, int? invocations, bool? targetDetached, bool? clickableChanged, string reason) =>
            new Dictionary<string, object>
            {
                { "target", path }, { "invocations", invocations }, { "reason", reason },
                { "targetDetached", targetDetached }, { "clickableChanged", clickableChanged }, { "completion", "unverified" }
            };

        public const string QueryDescription =
            "UI Toolkit elements of the running player: every active UIDocument, plus panel overlays (elements under no UIDocument on a panel's root, e.g. an open dropdown's rows or a tooltip). Params: element (selector: Type, #name, .class, combinations like Button#play.primary, or a '/' path exactly as returned in `path`; escape other characters with a backslash, e.g. #tile\\.mossy_rock), name, className, text (case-insensitive substring of the element's text/label), type, document (a UIDocument's name, or \"(panel)\" for panel overlays only), scope (all [default] | documents | overlays), includeHidden (default false; a filtered query also finds transparent elements the pointer still reaches), includeText (default false: without a filter only interactable controls are listed; true adds Labels/text), limit (default 50, max 500), offset. Each element: path (relative to its owner: the UIDocument root, or the panel root for overlays), type, kind (menuItem for dropdown rows, with checked), name, classes, text (the displayed text: a Button / Label caption, a Foldout title; unchanged for compatibility, a TextField's edited string and another field's label), label (a field's caption), value (the edited value, on EVERY field: TextField and other text inputs as a string, numeric fields as numbers, Toggle as a boolean, DropdownField / EnumField as text, null when unset — read edits from value), enabled, visible (painted and on screen), hitTestable, transparent (opacity 0 but reachable by the pointer), focusable, focused, interactable, document, owner (document | panelOverlay), panel (PanelSettings), imageRect (top-left origin = player_capture PNG pixels), screenRect + center (bottom-left origin = player_input x/y), clickableAtCenter / blockedBy (+ blockedByDocument / blockedByOwner when another owner covers it). Also returns the focused element per panel, open overlays and focus / Run In Background diagnostics.";

        public const string ClickDescription =
            "Click or submit a UI Toolkit element in the running player. Target: element / name / className / text / type / document / scope like player_ui_query (first visible match, or index), or x/y (+space screen|image|viewport) to hit the topmost element there (attributed to the UIDocument that owns it, or the panel overlay). mode: auto (default: pointer events, plus an explicit ClickEvent when the pointer produced neither a Button click nor a ClickEvent — covers Buttons and ClickEvent-only cards), pointer (PointerMove/Down/Up targeted at the element — or the pickable ancestor that takes the pointer for it — updating UI Toolkit's pointer state so Button.clicked fires as for a real click, whatever the real cursor or window focus; the point stays the panel's hover position until the real mouse moves), click (an explicit ClickEvent only), submit (focus the element, then NavigationSubmitEvent — keyboard/gamepad 'press'; refused on dropdown rows, which apply the highlighted row instead). Params: button (left|right|middle), clickCount (1|2), force (dispatch to a disabled / hidden / covered element, default false), settleFrames (frames to wait before observing, default 2). A transparent element (opacity 0) the pointer reaches is clicked with a warning. Result: dispatched events (only those sent to a live panel), received (events that actually arrived at the element; 'PointerUpEvent (captured by …)' when a control holding pointer capture took it), deliveredTo (every probed event in the panel and its target), receiver (when a pickable ancestor takes the pointer), dispatchOutcome (delivered|not_delivered), clickableInvoked (Button.clicked fired during dispatch; null without a Clickable), buttonAction for Buttons (invocations, completion unverified, targetDetached and ownerDetached by settle). A Button is observed only when its own clicked callback fired. Panel/scene changes are contextual evidence; verify a load or other application action through game state, synthesizedClickEvent, pointerState (recompute|triggeredByOS; unavailable = pointer mode fails with POINTER_STATE_UNAVAILABLE and auto submits Buttons), pointerCaptureBefore (another element held the pointer), coveredBy (the topmost element at the point is another one: a covered Button does not fire), observed {uiChanged, added, removed, changed, documentChanges, overlayChanges, overlays {opened, closed}, samples, focusChanged, editingChanged (a text field), sceneChanged}, observedBy (why it counts as observed, a text field's editing that started or ended included), textField {element, editorFocusedBefore, editorFocusedAfter} for a text field (its text editor holds the focus while it is edited), targetDetached + lifecycle (the element left the panel, e.g. a popup dismissing itself), dropdownField (value before/after for a dropdown row), outcome observed|dispatched|not_delivered (a parent stopped the events), and the element before/after (elementAfter null when it left the panel).";

        public const string ScrollDescription =
            "Scroll UI in the running player the way a mouse wheel does, whatever input module the EventSystem uses (player_input scroll only moves the virtual Input System mouse, which a StandaloneInputModule never reads): UI Toolkit gets WheelEvents sent into the panel; uGUI gets PointerEventData.scrollDelta sent through ExecuteEvents to the IScrollHandler (ScrollRect) the EventSystem's topmost hit leads to, as StandaloneInputModule does. Target: element / name / className / text / type / document like player_ui_query (a UI Toolkit ScrollView: aims at a visible point of its viewport; refused with blockedBy when something else, a uGUI canvas included, covers it, unless force), gameObject (a uGUI ScrollRect: hierarchy path like /Canvas/Settings/Scroll View, a trailing part or a name, +index; its own or a parent's IScrollHandler, else the one ScrollRect under it; aims at a point of its viewport where the EventSystem's topmost hit leads to it, refused with blockedBy unless force; NO_EVENT_SYSTEM without an EventSystem; an unknown name lists scrollRects), or x/y (+space): the EventSystem's topmost raycast hit there picks the route — a UI Toolkit panel → WheelEvent, a uGUI object → its IScrollHandler (none = not_delivered, as for a real wheel); without an EventSystem only UI Toolkit. Never both. Params: direction (down [default] | up | left | right), notches (default 1, max 100; one notch = one wheel tick: a WheelEvent of 3 lines × the ScrollView's mouseWheelScrollSize pixels, or a uGUI scrollDelta of one tick (1 under StandaloneInputModule) × the ScrollRect's scrollSensitivity units), settleFrames (default 2), force, index. Result: route (uiToolkit | ugui), routeReason, moved, atLimit, outcome observed|dispatched|not_delivered, observedBy. UI Toolkit: scrollView (path, document), before / after {scrollOffset, vertical / horizontal {value, lowValue, highValue}}, movedScrollViews (an outer ScrollView scrolls when the inner one is at its limit), wheelDelta (per event, UI Toolkit convention: +y = down), received (WheelEvent targets), wheelEventsReceived (one per notch), picked (the element under the aim point: the pointer hover moves there, which can open hover tooltips), observed. uGUI: hit (the topmost raycast hit), receiver (the IScrollHandler that took it), received, scrollRect (path, content, vertical, horizontal, movementType, scrollSensitivity, overflow), before / after {normalizedPosition (0–1, y 1 = top), contentPosition}, scrolled (the way the view moved: the ScrollRect maps the wheel itself, e.g. a horizontal-only rect turns wheel down into a horizontal move), overscroll (Elastic: past the end, springs back), scrollDelta (per event, uGUI / Input System convention: +y = up), uiToolkitWheelEvents (WheelEvents UI Toolkit saw meanwhile: 0), point. Positions are never assigned: Unity's own ScrollView / ScrollRect handler moves them.";

        public const string KeyDescription =
            "Synthetic UI Toolkit keyboard / text / navigation events sent where a player's real keys go — the innermost focused element, a TextField's text editor while it is edited (not device input: for what player_input's virtual keyboard cannot reach — UI Toolkit takes key, text and Tab navigation from OS key events, and a StandaloneInputModule reads the legacy Input Manager). Params: key (KeyCode name or alias: tab, enter, esc, space, backspace, delete, up/down/left/right, home, end, a, 1, f5 …; KeyDown + KeyUp as InputForUI sends them — in player panels the character the key types as its own text KeyDown (KeyCode.None), editing keys with the FunctionKey modifier — plus for tab / arrows the NavigationMoveEvent a player's UI input derives: next / previous with shift / a direction), character (the text the key types; default from the key), typeText (text typed key by key, e.g. into a focused TextField: letters, digits, symbols, space, \\n = Enter, \\t = Tab, others as text input alone; up to 500 characters; sent before key), modifiers (shift|ctrl|alt|cmd, string or array), navigate (next|previous|up|down|left|right: a NavigationMoveEvent only — next / previous follow the focus order, directions move focus spatially in player panels or drive the focused control, e.g. a Slider), submit:true (NavigationSubmitEvent), cancel:true (NavigationCancelEvent), document (which UIDocument's focus, or \"(panel)\" for a focused panel overlay such as an open dropdown; default the first panel with a focused element), element / name / className / text / type / scope (+index) to target an element instead of the focused one (keys reach its focused text editor when the focus is inside it), focus:true (focus that element first — an explicit, labelled focus change; a TextField that is not being edited then starts editing with its text selected (selectAllOnFocus), as when tabbing in; one already being edited keeps its caret and selection: send key a with modifiers ctrl (cmd on macOS) to select its text before replacing it), settleFrames (default 1). Result: dispatched, received (events that reached the element they were sent to), deliveredTo (where they were sent), sentTo (the element the first event went to), document / owner, focusedBefore / focusedAfter (the focused control), focusedLeaf (the innermost focused element when the keys were sent), value {before, after}, textField when the keys address a text field {element, editor, editable, readOnly, enabled (false only), editorFocusedAtSend / editorFocusedAfter, valueBefore, valueAfter, changed, typedAll (typeText: the field's text now contains it), delayed, textBefore / textAfter (a delayed field, or text whose change the value did not follow, e.g. a numeric field's \"1.\"), maxLength, selectionBefore / selectionAfter, detached + detachedAfter (the field left the panel during the call; its own value is still read)}, observed {uiChanged, focusChanged, editingChanged (a text field's editing started or ended), valueChanged, selectionChanged, sceneChanged …}, outcome observed|dispatched|not_delivered (a parent stopped them, or the element is disabled) — and when the call types or deletes text in a field (typeText, a character key, Backspace, Delete): applied (its value changed) | pending (a delayed field's text changed; its value waits for Enter or blur) | dispatched_unchanged (delivered but the value did not change; hint says why: read-only, editor not focused, full, text that does not parse to a new value …) | not_delivered.";

        public const string PointerDescription =
            "UI Toolkit pointer gestures in the running player, routed like real input (pointer state updated, so :hover, PointerEnter/Leave and pointer capture work in a background window too). action: hover (default: move the pointer to the point; tooltips / hover styles; it stays the panel's hover position until the real mouse moves) | drag (PointerDown on the element at the start, one PointerMove per stepFrames frames to the end, PointerUp — always released, also when the drag fails midway). Start: element / name / className / text / type / document / scope (+index; its center) or x/y + space (screen|image|viewport). drag end: toX / toY (same space). Params: button (left|right|middle), steps (drag, default 10, max 120), stepFrames (default 1), settleFrames (default 2). Result: elementUnderPointer + hovered / hoveredBefore (hover); start / end elements, capture {before, afterDown, released}, value {element, before, after} of the dragged field (Slider …), focusBefore / focusAfter, aborted (the dragged element left the panel midway: the drag stopped and released there) (drag); received (events that reached the hovered / pressed element), deliveredTo (where the panel's events were sent; targets as '<UIDocument>:<path>', or '(panel <PanelSettings>):<path>' for a panel overlay), observed, outcome observed (UI or value changed; hover: the element is :hover) | dispatched | not_delivered.";

#if UNITY_MCP_HAS_UITK
        public static bool Available => true;

        private const int MaxSnapshotElements = 4000;

        /// <summary>The owner of elements: one UIDocument's root, or a panel's overlay area (Document null, Root = panel.visualTree).</summary>
        private sealed class Doc
        {
            public UIDocument Document;
            public VisualElement Root;
            public IPanel Panel;
            public string PanelName;
            public bool ScreenSpace;
            public string SpaceReason;
            /// <summary>panel = Origin + Scale × image (image = top-left-origin pixels).</summary>
            public Vector2 Origin, Scale = Vector2.one;
            /// <summary>PanelSettings.sortingOrder: how the panel sorts against uGUI canvases in EventSystem raycasts.</summary>
            public float SortingOrder;

            public bool IsOverlay => Document == null;
            public string DocumentName => Document != null ? Document.name : null;
            public string OwnerKind => IsOverlay ? "panelOverlay" : "document";
            public string Label => Document != null ? $"UIDocument {Document.name}" : $"a panel overlay (PanelSettings {PanelName})";
        }

        /// <summary>The scene's UI for one command: per-document entries plus one overlay owner per distinct panel.</summary>
        private sealed class Ui
        {
            /// <summary>One entry per active UIDocument with a live panel: screen-space first, highest PanelSettings.sortingOrder, then UIDocument.sortingOrder.</summary>
            public readonly List<Doc> Docs = new List<Doc>();
            /// <summary>One overlay owner per distinct panel, in the same order (the order panels are picked in).</summary>
            public readonly List<Doc> Panels = new List<Doc>();
            private readonly Dictionary<VisualElement, Doc> _byRoot = new Dictionary<VisualElement, Doc>();

            public void Index()
            {
                foreach (var d in Docs) _byRoot[d.Root] = d;
                foreach (var d in Docs)
                {
                    if (Panels.Any(p => p.Panel == d.Panel)) continue;
                    Panels.Add(new Doc { Document = null, Root = d.Panel.visualTree, Panel = d.Panel, PanelName = d.PanelName, ScreenSpace = d.ScreenSpace, SpaceReason = d.SpaceReason, Origin = d.Origin, Scale = d.Scale, SortingOrder = d.SortingOrder });
                }
            }

            public bool IsDocumentRoot(VisualElement e) => e != null && _byRoot.ContainsKey(e);

            /// <summary>The innermost document whose root is an ancestor-or-self of <paramref name="el"/>, else its panel's overlay owner; null when detached.</summary>
            public Doc OwnerOf(VisualElement el)
            {
                for (var e = el; e != null; e = e.parent)
                    if (_byRoot.TryGetValue(e, out var d)) return d;
                var p = el?.panel;
                return p == null ? null : Panels.FirstOrDefault(x => x.Panel == p);
            }

            /// <summary>Children of the panel root that are no document root and hold none: popups, tooltips, project overlays.</summary>
            public List<VisualElement> OverlayRoots(Doc panel)
            {
                var tree = panel.Root;
                var holders = new HashSet<VisualElement>();
                foreach (var d in Docs)
                    if (d.Panel == panel.Panel)
                        for (var e = d.Root; e != null && e != tree; e = e.parent) holders.Add(e);
                return tree.hierarchy.Children().Where(c => !holders.Contains(c)).ToList();
            }
        }

        // ─── Panels ────────────────────────────────────────────────────

        private static UIDocument[] FindDocuments()
        {
#if UNITY_6000_4_OR_NEWER
            return UnityEngine.Object.FindObjectsByType<UIDocument>(FindObjectsInactive.Exclude);
#else
            return UnityEngine.Object.FindObjectsByType<UIDocument>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#endif
        }

        /// <summary>Active UIDocuments that have no live panel, with the reason (diagnostics for an empty result).</summary>
        private static readonly List<object> s_SkippedDocuments = new List<object>();

        private static Ui Model()
        {
            var w = Screen.width;
            var h = Screen.height;
            var list = new List<Doc>();
            s_SkippedDocuments.Clear();
            foreach (var d in FindDocuments())
            {
                if (d == null || !d.isActiveAndEnabled) continue;
                VisualElement root;
                try { root = d.rootVisualElement; } catch { root = null; }
                if (root == null || root.panel == null)
                {
                    s_SkippedDocuments.Add(new Dictionary<string, object>
                    {
                        { "document", d.name },
                        { "reason", d.panelSettings == null ? "UIDocument.panelSettings is not assigned, so it has no panel and renders nothing" : "the document has no live panel yet" }
                    });
                    continue;
                }
                var doc = new Doc { Document = d, Root = root, Panel = root.panel, PanelName = d.panelSettings != null ? d.panelSettings.name : null, SortingOrder = d.panelSettings != null ? d.panelSettings.sortingOrder : 0f };
                doc.ScreenSpace = IsScreenSpace(d.panelSettings, out doc.SpaceReason);
                try
                {
                    // RuntimePanelUtils.ScreenToPanel takes top-left-origin pixels; two samples give the linear map.
                    var a = RuntimePanelUtils.ScreenToPanel(root.panel, Vector2.zero);
                    var b = RuntimePanelUtils.ScreenToPanel(root.panel, new Vector2(w, h));
                    doc.Origin = a;
                    doc.Scale = new Vector2(w > 0 ? (b.x - a.x) / w : 1f, h > 0 ? (b.y - a.y) / h : 1f);
                }
                catch { }
                list.Add(doc);
            }
            var ui = new Ui();
            ui.Docs.AddRange(list
                .OrderBy(x => x.ScreenSpace ? 0 : 1)
                .ThenByDescending(x => x.Document.panelSettings != null ? x.Document.panelSettings.sortingOrder : 0)
                .ThenByDescending(x => x.Document.sortingOrder));
            ui.Index();
            return ui;
        }

        private static bool IsScreenSpace(PanelSettings ps, out string reason)
        {
            reason = null;
            if (ps == null) return true;
            string renderMode = null;
            try { renderMode = typeof(PanelSettings).GetProperty("renderMode", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ps)?.ToString(); } catch { }
            if (renderMode != null && renderMode.IndexOf("world", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                reason = "world-space panel: drawn on a quad in the scene, so it has no screen rect";
                return false;
            }
            if (ps.targetTexture != null)
            {
                reason = "panel renders into a RenderTexture (PanelSettings.targetTexture): no screen rect";
                return false;
            }
            return true;
        }

        // ─── Element facts ─────────────────────────────────────────────

        private static bool IsBaseField(VisualElement el)
        {
            for (var t = el.GetType(); t != null && t != typeof(VisualElement); t = t.BaseType)
                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(BaseField<>)) return true;
            return false;
        }

        /// <summary>A GenericDropdownMenu row (a plain VisualElement: not focusable, so not a control by type).</summary>
        private static bool IsMenuItem(VisualElement el) => el.ClassListContains(GenericDropdownMenu.itemUssClassName);

        private static string KindOf(VisualElement el)
        {
            if (IsMenuItem(el)) return "menuItem";
            if (el is Button) return "button";
            if (el is Toggle) return "toggle";
            if (el is TextField) return "textField";
            if (el is Foldout) return "foldout";
            if (el is DropdownField) return "dropdown";
            if (el is Slider || el is SliderInt || el is MinMaxSlider) return "slider";
            if (el is ScrollView) return "scrollView";
            if (IsBaseField(el)) return "field";
            if (el is Label) return "label";
            if (el is TextElement) return "text";
            return "element";
        }

        private static bool IsControl(VisualElement el) => el is Button || el is Toggle || el is Foldout || IsBaseField(el) || IsMenuItem(el);

        private static bool IsInteractableKind(VisualElement el) =>
            IsControl(el) || (el.focusable && el.pickingMode == PickingMode.Position && !(el is TextElement));

        private static bool IsInsideControl(VisualElement e, VisualElement root)
        {
            for (var a = e.parent; a != null && a != root; a = a.parent)
                if (IsControl(a)) return true;
            return false;
        }

        /// <summary>The control that handles a click on <paramref name="el"/>: a Label inside a Button resolves to the Button (Editor UitkSupport.ReceiverOf).</summary>
        private static VisualElement ReceiverOf(VisualElement el)
        {
            for (var e = el; e != null; e = e.parent)
            {
                if (e.parent == null) break; // the panel's visual tree root
                if (IsControl(e)) return e;
                if (e.focusable && e.pickingMode == PickingMode.Position && !(e is TextElement)) return e;
            }
            return null;
        }

        /// <summary>
        /// The displayed text. Kept as it always was for compatibility: a TextField's edited string, another
        /// field's label. The edited value of every field is <see cref="ValueOf"/>, its caption <see cref="LabelOf"/>.
        /// </summary>
        private static string TextOf(VisualElement el)
        {
            if (IsMenuItem(el)) return el.Q<TextElement>(className: GenericDropdownMenu.labelUssClassName)?.text;
            if (el is TextField tf) return tf.value;
            if (el is TextElement te) return te.text;
            if (el is Foldout fo) return fo.text;
            if (IsBaseField(el)) return LabelOf(el);
            return null;
        }

        /// <summary>A field's caption (BaseField.label), null when it has none.</summary>
        private static string LabelOf(VisualElement el)
        {
            if (!IsBaseField(el)) return null;
            try { return el.GetType().GetProperty("label")?.GetValue(el) as string; } catch { return null; }
        }

        /// <summary>The edited value of every field — TextField included — typed by UiFieldValue (same as the Editor's ui_interact).</summary>
        private static object ValueOf(VisualElement el)
        {
            if (el is TextField tf) return tf.value;
            if (!IsBaseField(el)) return null;
            try { return UiFieldValue.ToJson(el.GetType().GetProperty("value")?.GetValue(el)); }
            catch { return null; }
        }

        private static PropertyInfo s_PseudoStates;
        private static int s_CheckedFlag = -1;

        /// <summary>A dropdown row's selection: GenericDropdownMenu sets the :checked pseudo state on the row (internal, read by reflection).</summary>
        private static bool? IsChecked(VisualElement el)
        {
            try
            {
                if (s_CheckedFlag < 0)
                {
                    s_PseudoStates = typeof(VisualElement).GetProperty("pseudoStates", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    s_CheckedFlag = s_PseudoStates != null ? Convert.ToInt32(Enum.Parse(s_PseudoStates.PropertyType, "Checked")) : 0;
                }
                if (s_PseudoStates == null || s_CheckedFlag == 0) return null;
                return (Convert.ToInt32(s_PseudoStates.GetValue(el)) & s_CheckedFlag) != 0;
            }
            catch { return null; }
        }

        /// <summary>Painted: display, visibility and opacity on the element and every parent.</summary>
        private static bool SelfVisible(VisualElement e)
        {
            if (!e.visible) return false;
            var rs = e.resolvedStyle;
            return rs.display != DisplayStyle.None && rs.opacity > 0.001f;
        }

        private static bool IsVisible(VisualElement el)
        {
            for (var e = el; e != null; e = e.parent)
                if (!SelfVisible(e)) return false;
            return true;
        }

        /// <summary>Reachable by the pointer as far as styles go: picking ignores opacity, only display and visibility hide an element from it.</summary>
        private static bool IsHitTestable(VisualElement el)
        {
            for (var e = el; e != null; e = e.parent)
                if (!e.visible || e.resolvedStyle.display == DisplayStyle.None) return false;
            return true;
        }

        /// <summary>
        /// "[i]" of a path: the index among the PHYSICAL parent's children. VisualElement.parent is the logical parent
        /// (a ScrollView for its items, whose own IndexOf misses its internal parts: -1), so an item counts within the
        /// content container and a composite's internal part within the composite.
        /// </summary>
        private static int ChildIndex(VisualElement e)
        {
            var p = e.hierarchy.parent;
            return p != null ? p.hierarchy.IndexOf(e) : 0;
        }

        private static string Seg(VisualElement e, bool escape)
        {
            var type = e.GetType().Name;
            var index = ChildIndex(e);
            if (escape) return UiSelector.Segment(type, e.name, index);
            return !string.IsNullOrEmpty(e.name) ? $"{type}#{e.name}" : $"{type}[{index}]";
        }

        /// <summary>An overlay root by name, else by type + first class: its index among the panel root's children shifts as documents come and go.</summary>
        private static string OverlayRootSegment(VisualElement r, bool escape = true)
        {
            if (!string.IsNullOrEmpty(r.name)) return Seg(r, escape);
            var first = r.GetClasses().FirstOrDefault();
            if (first == null) return Seg(r, escape);
            var type = r.GetType().Name;
            return escape ? UiSelector.ClassSegment(type, new[] { first }) : $"{type}.{first}";
        }

        /// <summary>"VisualElement#menu/Button#play" relative to the owner's root ("Type[i]" for unnamed, i = ChildIndex); "(root)" for the root itself.</summary>
        private static string PathOf(VisualElement el, Doc owner, bool escape = true)
        {
            var root = owner.Root;
            var segments = new List<string>();
            for (var e = el; e != null && e != root; e = e.parent)
                segments.Add(owner.IsOverlay && e.parent == root ? OverlayRootSegment(e, escape) : Seg(e, escape));
            segments.Reverse();
            return segments.Count == 0 ? "(root)" : string.Join("/", segments);
        }

        private static VisualElement OverlayRootOf(VisualElement el, Doc owner)
        {
            for (var e = el; e != null; e = e.parent) if (e.parent == owner.Root) return e;
            return null;
        }

        private static Dictionary<string, object> OverlayInfo(VisualElement root, Doc owner) => new Dictionary<string, object>
        {
            { "root", OverlayRootSegment(root) },
            { "panel", owner.PanelName },
            { "classes", root.GetClasses().Cast<object>().ToList() },
            { "popup", root.ClassListContains(GenericDropdownMenu.ussClassName) }
        };

        private static bool TypeMatches(Type t, string name)
        {
            for (; t != null && t != typeof(object); t = t.BaseType)
                if (string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool Matches(VisualElement e, UiSelectorSegment seg)
        {
            if (seg.Type != null && !TypeMatches(e.GetType(), seg.Type)) return false;
            if (seg.Name != null && e.name != seg.Name) return false;
            foreach (var c in seg.Classes) if (!e.ClassListContains(c)) return false;
            if (seg.Index.HasValue && (e.hierarchy.parent == null || ChildIndex(e) != seg.Index.Value)) return false;
            return true;
        }

        private static bool MatchesSelector(VisualElement e, VisualElement root, List<UiSelectorSegment> segs)
        {
            if (!Matches(e, segs[segs.Count - 1])) return false;
            var si = segs.Count - 2;
            for (var anc = e.parent; anc != null && si >= 0; anc = anc.parent)
            {
                if (anc == root.parent) break;
                if (Matches(anc, segs[si])) si--;
            }
            return si < 0;
        }

        private static Rect ImageRect(VisualElement el, Doc owner) => PlayerCoords.PanelToImage(el.worldBound, owner.Origin, owner.Scale);

        private static Dictionary<string, object> Describe(VisualElement el, Doc owner, Ui ui, bool brief = false)
        {
            var d = new Dictionary<string, object>
            {
                { "path", PathOf(el, owner) },
                { "type", el.GetType().Name },
                { "kind", KindOf(el) },
                { "name", el.name }
            };
            var classes = el.GetClasses().ToList();
            if (classes.Count > 0) d["classes"] = classes.Cast<object>().ToList();
            var text = TextOf(el);
            if (text != null) d["text"] = text;
            if (brief)
            {
                d["document"] = owner.DocumentName;
                return d;
            }
            if (IsBaseField(el))
            {
                // Every field carries `value` (null when unset), so its presence marks an editable control.
                d["value"] = ValueOf(el);
                var label = LabelOf(el);
                if (!string.IsNullOrEmpty(label)) d["label"] = label;
            }
            if (IsMenuItem(el))
            {
                var isChecked = IsChecked(el);
                if (isChecked != null) d["checked"] = isChecked.Value;
            }
            var painted = IsVisible(el);
            var hitTestable = IsHitTestable(el);
            d["enabled"] = el.enabledInHierarchy;
            d["focusable"] = el.focusable;
            d["focused"] = el.panel?.focusController?.focusedElement == el;
            d["interactable"] = el.enabledInHierarchy && (el.pickingMode == PickingMode.Position || el.focusable);
            d["document"] = owner.DocumentName;
            d["owner"] = owner.OwnerKind;
            d["panel"] = owner.PanelName;
            if (owner.IsOverlay)
            {
                var overlayRoot = OverlayRootOf(el, owner);
                if (overlayRoot != null) d["overlay"] = OverlayInfo(overlayRoot, owner);
            }
            d["hitTestable"] = hitTestable;
            // Picking ignores opacity: an opacity-0 element is not drawn but a pointer still reaches it.
            if (!painted && hitTestable) d["transparent"] = true;
            if (!owner.ScreenSpace)
            {
                d["visible"] = painted;
                d["screenRectNote"] = owner.SpaceReason;
                return d;
            }
            float w = Screen.width, h = Screen.height;
            var image = ImageRect(el, owner);
            var screen = PlayerCoords.ImageToScreen(image, h);
            var onScreen = image.xMax > 0 && image.yMax > 0 && image.xMin < w && image.yMin < h && image.width > 0 && image.height > 0;
            d["visible"] = painted && onScreen;
            d["imageRect"] = PlayerArgs.RectJson(image);
            d["screenRect"] = PlayerArgs.RectJson(screen);
            d["center"] = PlayerArgs.Xy(screen.center);
            if (hitTestable && onScreen && el.panel != null)
            {
                VisualElement picked = null;
                try { picked = el.panel.Pick(el.worldBound.center); } catch { }
                var hit = IsSelfOrDescendant(picked, el);
                d["clickableAtCenter"] = hit && el.enabledInHierarchy;
                if (!hit && picked != null)
                {
                    // The blocker may belong to another document on this panel, or be an overlay (an open popup).
                    var blocker = ui.OwnerOf(picked) ?? owner;
                    d["blockedBy"] = PathOf(picked, blocker);
                    if (blocker != owner)
                    {
                        d["blockedByDocument"] = blocker.DocumentName;
                        d["blockedByOwner"] = blocker.OwnerKind;
                    }
                }
            }
            return d;
        }

        // ─── Matching ──────────────────────────────────────────────────

        private sealed class Filter
        {
            public string ElementText;
            public List<UiSelectorSegment> Selector;
            public string SelectorError;
            public string Name, ClassName, Text, Type;
            /// <summary>Scope: a UIDocument name; "all" / "documents" / "overlays".</summary>
            public string Document, Scope = "all";
            public bool Any => ElementText != null || Name != null || ClassName != null || Text != null || Type != null;

            public bool InScope(Doc owner)
            {
                if (Scope == "documents" && owner.IsOverlay) return false;
                if (Scope == "overlays" && !owner.IsOverlay) return false;
                return Document == null || owner.DocumentName == Document;
            }

            public bool AcceptsExceptSelector(VisualElement e)
            {
                if (Name != null && e.name != Name) return false;
                if (ClassName != null && !e.ClassListContains(ClassName)) return false;
                if (Type != null && !TypeMatches(e.GetType(), Type)) return false;
                if (Text != null)
                {
                    var t = TextOf(e);
                    if (t == null || t.IndexOf(Text, StringComparison.OrdinalIgnoreCase) < 0) return false;
                }
                return true;
            }
        }

        private static Filter ParseFilter(Dictionary<string, object> args)
        {
            var f = new Filter
            {
                Name = PlayerArgs.Str(args, "name"),
                ClassName = PlayerArgs.Str(args, "className")?.TrimStart('.'),
                Text = PlayerArgs.Str(args, "text"),
                Type = PlayerArgs.Str(args, "type"),
                Document = PlayerArgs.Str(args, "document")
            };
            var scope = (PlayerArgs.Str(args, "scope", "all") ?? "all").ToLowerInvariant();
            if (scope != "all" && scope != "documents" && scope != "overlays")
                throw new PlayerCommandException("INVALID_ARGS", $"Unknown scope '{scope}': use all, documents or overlays.");
            f.Scope = scope;
            if (f.Document == "(panel)" || f.Document == "(overlay)" || f.Document == "(overlays)")
            {
                if (scope == "documents") throw new PlayerCommandException("INVALID_ARGS", "A panel overlay cannot be in scope 'documents'.");
                f.Document = null;
                f.Scope = "overlays";
            }
            f.ElementText = PlayerArgs.Str(args, "element");
            if (f.ElementText != null)
            {
                // Parsed lazily: a returned path matches by exact text first, whatever it contains.
                if (UiSelector.TryParse(f.ElementText, out var segs, out var error)) f.Selector = segs;
                else f.SelectorError = error;
            }
            return f;
        }

        /// <summary>Document elements first (back-compat order), then each panel's overlays.</summary>
        private static List<(VisualElement el, Doc owner)> AllElements(Ui ui, Filter f)
        {
            var list = new List<(VisualElement, Doc)>();
            foreach (var doc in ui.Docs)
            {
                if (!f.InScope(doc)) continue;
                var all = new List<VisualElement>();
                doc.Root.Query<VisualElement>().ForEach(all.Add);
                foreach (var e in all)
                    // A nested (parentUI) document's elements are reported under that document only.
                    if (e != doc.Root && ui.OwnerOf(e) == doc) list.Add((e, doc));
            }
            foreach (var p in ui.Panels)
            {
                if (!f.InScope(p)) continue;
                foreach (var r in ui.OverlayRoots(p))
                {
                    var all = new List<VisualElement>();
                    r.Query<VisualElement>().ForEach(all.Add);
                    foreach (var e in all)
                        if (ui.OwnerOf(e) == p) list.Add((e, p));
                }
            }
            return list;
        }

        private static List<(VisualElement el, Doc owner)> Find(Ui ui, Filter f, bool includeHidden, bool includeText)
        {
            var all = AllElements(ui, f);
            // An explicit filter also finds transparent elements: opacity 0 hides them from view, not from the pointer.
            bool Shown(VisualElement e) => includeHidden || IsVisible(e) || (f.Any && IsHitTestable(e));
            if (f.ElementText != null)
            {
                // Every returned path resolves by exact text (escaped or the raw names), whatever characters it holds.
                var exact = all.Where(x => f.AcceptsExceptSelector(x.el) && Shown(x.el)
                    && (PathOf(x.el, x.owner) == f.ElementText || PathOf(x.el, x.owner, escape: false) == f.ElementText)).ToList();
                if (exact.Count > 0) return exact;
                if (f.Selector == null) throw new PlayerCommandException("INVALID_ARGS", f.SelectorError ?? "Empty element selector.");
            }
            var found = new List<(VisualElement, Doc)>();
            foreach (var (e, owner) in all)
            {
                if (f.Any)
                {
                    if (f.Selector != null && !MatchesSelector(e, owner.Root, f.Selector)) continue;
                    if (!f.AcceptsExceptSelector(e)) continue;
                }
                else
                {
                    if (IsInsideControl(e, owner.Root)) continue;
                    if (!(IsInteractableKind(e) || (includeText && e is TextElement te && !string.IsNullOrEmpty(te.text)))) continue;
                }
                if (!Shown(e)) continue;
                found.Add((e, owner));
            }
            return found;
        }

        private static Dictionary<string, object> Diagnostics(Ui ui)
        {
            // The focused element belongs to the panel: once per panel, with the document that owns it.
            var focused = new List<object>();
            foreach (var p in ui.Panels)
            {
                VisualElement fe = null;
                try { fe = p.Panel.focusController?.focusedElement as VisualElement; } catch { }
                if (fe == null) continue;
                var o = ui.OwnerOf(fe) ?? p;
                focused.Add(new Dictionary<string, object> { { "document", o.DocumentName }, { "owner", o.OwnerKind }, { "panel", p.PanelName }, { "path", PathOf(fe, o) } });
            }
            var overlays = new List<object>();
            foreach (var p in ui.Panels)
                foreach (var r in ui.OverlayRoots(p))
                    if (IsVisible(r))
                    {
                        var info = OverlayInfo(r, p);
                        info["children"] = r.hierarchy.childCount;
                        overlays.Add(info);
                    }
            var d0 = new Dictionary<string, object>
            {
                { "documents", ui.Docs.Select(d => (object)new Dictionary<string, object>
                    {
                        { "name", d.Document.name },
                        { "panel", d.PanelName },
                        { "screenSpace", d.ScreenSpace },
                        { "sortingOrder", d.Document.panelSettings != null ? (double)d.Document.panelSettings.sortingOrder : 0.0 }
                    }).ToList() },
                { "focusedElements", focused },
                { "screen", new Dictionary<string, object> { { "width", Screen.width }, { "height", Screen.height } } },
                { "appFocused", Application.isFocused },
                { "runInBackground", Application.runInBackground }
            };
            if (overlays.Count > 0) d0["overlays"] = overlays;
            if (s_SkippedDocuments.Count > 0) d0["skippedDocuments"] = s_SkippedDocuments.ToList();
            return d0;
        }

        private static string NoPanelMessage() => s_SkippedDocuments.Count > 0
            ? $"No UIDocument has a live panel: {s_SkippedDocuments.Count} active document(s) were skipped (see skippedDocuments)."
            : "No active UIDocument with a live panel in the loaded scenes.";

        private static (VisualElement el, Doc owner)? PickFirst(List<(VisualElement el, Doc owner)> found, Dictionary<string, object> args, out Dictionary<string, object> error, out Dictionary<string, object> matchInfo)
        {
            error = null;
            matchInfo = null;
            var index = PlayerArgs.Int(args, "index", -1, -1, int.MaxValue);
            (VisualElement el, Doc owner) pick;
            if (index >= 0)
            {
                if (index >= found.Count)
                {
                    error = PlayerArgs.Error("ELEMENT_NOT_FOUND", $"index {index} is out of range: {found.Count} elements match.");
                    return null;
                }
                pick = found[index];
            }
            else
            {
                var visible = found.Where(x => IsVisible(x.el)).ToList();
                pick = visible.Count > 0 ? visible[0] : found[0];
            }
            if (found.Count > 1)
            {
                var owners = found.Select(x => x.owner.Label).Distinct().ToList();
                matchInfo = new Dictionary<string, object>
                {
                    { "matches", found.Count },
                    { "note", $"{found.Count} elements match{(owners.Count > 1 ? $" in {owners.Count} owners ({string.Join(", ", owners.Take(4))})" : "")}; used {PathOf(pick.el, pick.owner)} in {pick.owner.Label} (pass index, or document / scope, to pick another)." }
                };
            }
            return pick;
        }

        /// <summary>The topmost element at a screen point: panels in sort order, each picked once, attributed to its owner.</summary>
        private static (VisualElement el, Doc owner, Vector2 panelPoint)? PickAt(Ui ui, Vector2 screen)
        {
            foreach (var p in ui.Panels.Where(x => x.ScreenSpace))
            {
                var pp = PlayerCoords.ScreenToPanel(screen, Screen.height, p.Origin, p.Scale);
                VisualElement picked = null;
                try { picked = p.Panel.Pick(pp); } catch { }
                if (picked != null) return (picked, ui.OwnerOf(picked) ?? p, pp);
            }
            return null;
        }

        // ─── player_ui_query ───────────────────────────────────────────

        public static object Query(Dictionary<string, object> args)
        {
            var ui = Model();
            var filter = ParseFilter(args);
            var includeHidden = PlayerArgs.Bool(args, "includeHidden", false);
            var includeText = PlayerArgs.Bool(args, "includeText", false);
            var limit = PlayerArgs.Int(args, "limit", 50, 1, 500);
            var offset = PlayerArgs.Int(args, "offset", 0, 0, int.MaxValue);
            var found = Find(ui, filter, includeHidden, includeText);
            var page = found.Skip(offset).Take(limit).Select(x => (object)Describe(x.el, x.owner, ui)).ToList();
            var result = Diagnostics(ui);
            result["elements"] = page;
            result["total"] = found.Count;
            result["returned"] = page.Count;
            result["offset"] = offset;
            if (ui.Docs.Count == 0) result["hint"] = NoPanelMessage();
            else if (found.Count == 0 && filter.Any) result["hint"] = "Nothing matches; call player_ui_query without filters (or includeHidden:true / includeText:true) to see the elements and their paths.";
            return result;
        }

        // ─── Snapshot ──────────────────────────────────────────────────

        private sealed class Snap
        {
            public readonly Dictionary<string, string> Keys = new Dictionary<string, string>();
            /// <summary>Visible overlay roots → their panel's overlay owner (opened / closed between two snapshots).</summary>
            public readonly Dictionary<VisualElement, Doc> Overlays = new Dictionary<VisualElement, Doc>();
        }

        /// <summary>Every visible element of every panel, once per panel: documents keyed by name, overlays by "(panel &lt;PanelSettings&gt;):".</summary>
        private static Snap Snapshot(Ui ui)
        {
            var snap = new Snap();
            foreach (var p in ui.Panels)
                foreach (var child in p.Root.hierarchy.Children())
                    Collect(child, ui.IsDocumentRoot(child) ? ui.OwnerOf(child) : p, ui, snap);
            return snap;
        }

        private static void Collect(VisualElement e, Doc owner, Ui ui, Snap snap)
        {
            if (snap.Keys.Count >= MaxSnapshotElements || !SelfVisible(e)) return;
            if (ui.IsDocumentRoot(e)) owner = ui.OwnerOf(e);
            else
            {
                var prefix = owner.IsOverlay ? UiFingerprint.OverlayKeyPrefix(owner.PanelName) : $"{owner.Document.name}:";
                var path = PathOf(e, owner);
                var key = prefix + path;
                for (var n = 2; snap.Keys.ContainsKey(key); n++) key = $"{prefix}{path}~{n}";
                // A TextField's text already is its value: in the state once, so a sample shows the edit once.
                var value = e is TextField ? null : ValueOf(e);
                snap.Keys[key] = $"{TextOf(e)}|{string.Join(".", e.GetClasses())}|{(e.enabledInHierarchy ? "on" : "off")}|{UiFieldValue.Text(value)}";
                if (owner.IsOverlay && e.parent == owner.Root) snap.Overlays[e] = owner;
            }
            foreach (var child in e.hierarchy.Children()) Collect(child, owner, ui, snap);
        }

        private static Dictionary<string, object> OverlayDiff(Snap before, Snap after)
        {
            var opened = after.Overlays.Where(kv => !before.Overlays.ContainsKey(kv.Key)).Select(kv => (object)OverlayInfo(kv.Key, kv.Value)).ToList();
            var closed = before.Overlays.Where(kv => !after.Overlays.ContainsKey(kv.Key)).Select(kv => (object)OverlayInfo(kv.Key, kv.Value)).ToList();
            if (opened.Count == 0 && closed.Count == 0) return null;
            return new Dictionary<string, object> { { "opened", opened }, { "closed", closed } };
        }

        // ─── player_ui_click ───────────────────────────────────────────

        private static int ButtonIndex(string name)
        {
            switch ((name ?? "left").Trim().ToLowerInvariant())
            {
                case "left": case "primary": case "0": return 0;
                case "right": case "secondary": case "1": return 1;
                case "middle": case "2": return 2;
                default: throw new PlayerCommandException("INVALID_ARGS", $"Unknown button '{name}': use left, right or middle.");
            }
        }

        private static bool IsSelfOrDescendant(VisualElement candidate, VisualElement el) => UitkPointerDispatch.IsSelfOrDescendant(candidate, el);

        private static bool IsTrue(Dictionary<string, object> d, string key) => d.TryGetValue(key, out var v) && v is bool b && b;

        public static object Click(Dictionary<string, object> args)
        {
            var mode = (PlayerArgs.Str(args, "mode", "auto") ?? "auto").ToLowerInvariant();
            if (mode != "auto" && mode != "pointer" && mode != "click" && mode != "submit")
                throw new PlayerCommandException("INVALID_ARGS", $"Unknown mode '{mode}': use auto, pointer, click or submit.");
            var button = ButtonIndex(PlayerArgs.Str(args, "button", "left"));
            var clickCount = PlayerArgs.Int(args, "clickCount", 1, 1, 2);
            var force = PlayerArgs.Bool(args, "force", false);
            var settleFrames = PlayerArgs.Int(args, "settleFrames", 2, 0, 600);
            var ui = Model();
            if (ui.Docs.Count == 0)
                return PlayerArgs.Error("UI_NOT_FOUND", NoPanelMessage(), null, Diagnostics(ui));

            VisualElement el;
            Doc owner;
            Vector2? panelPoint = null;
            Dictionary<string, object> matchInfo = null;
            var byPoint = false;
            var filter = ParseFilter(args);
            if (filter.Any)
            {
                var found = Find(ui, filter, includeHidden: true, includeText: true);
                if (found.Count == 0)
                    return PlayerArgs.Error("ELEMENT_NOT_FOUND", "No UI Toolkit element matches the selector.", "player_ui_query lists the visible elements with their paths, names and texts.", Diagnostics(ui));
                var pick = PickFirst(found, args, out var indexError, out matchInfo);
                if (pick == null) return indexError;
                el = pick.Value.el;
                owner = pick.Value.owner;
            }
            else if (PlayerArgs.Has(args, "x") && PlayerArgs.Has(args, "y"))
            {
                if (!PlayerCoords.TryToScreen(PlayerArgs.Dbl(args, "x", 0), PlayerArgs.Dbl(args, "y", 0), PlayerArgs.Str(args, "space", "screen"), Screen.width, Screen.height, out var screen, out var spaceError))
                    throw new PlayerCommandException("INVALID_ARGS", spaceError);
                var hit = PickAt(ui, screen);
                if (hit == null)
                    return PlayerArgs.Error("ELEMENT_NOT_FOUND", FormattableString.Invariant($"No pickable UI Toolkit element at screen ({screen.x:0.#}, {screen.y:0.#})."), "Aim at an element's center from player_ui_query, or pass element/name/text.", Diagnostics(ui));
                (el, owner, _) = hit.Value;
                panelPoint = hit.Value.panelPoint;
                byPoint = true;
            }
            else
            {
                throw new PlayerCommandException("INVALID_ARGS", "Pass element, name, className, text or type (see player_ui_query), or x and y.");
            }

            var before = Describe(el, owner, ui);
            var where = $"{PathOf(el, owner)} ({owner.Label})";
            // Submit goes to the menu's focused content container, which applies its HIGHLIGHTED row: another value.
            if (mode == "submit" && IsMenuItem(el))
                return PlayerArgs.Error("INVALID_ARGS", $"{where} is a dropdown menu row: mode submit would apply the menu's highlighted row, not this one.", "Use mode pointer or auto.", new Dictionary<string, object> { { "element", before } });
            if (!force)
            {
                if (!el.enabledInHierarchy)
                    return PlayerArgs.Error("ELEMENT_DISABLED", $"{where} is disabled (enabledInHierarchy false): a player could not click it.", "Pass force:true to dispatch anyway.", new Dictionary<string, object> { { "element", before } });
                // A coordinate pick already proves the pointer reaches the element; picking ignores opacity.
                if (!byPoint && !IsVisible(el))
                {
                    if (!IsHitTestable(el))
                        return PlayerArgs.Error("ELEMENT_HIDDEN", $"{where} is not visible (display none or visibility hidden on it or a parent).", "Pass force:true to dispatch anyway.", new Dictionary<string, object> { { "element", before } });
                    if (!IsTrue(before, "clickableAtCenter"))
                        return PlayerArgs.Error("ELEMENT_HIDDEN", $"{where} is transparent (opacity 0 on it or a parent) and a pointer at its center does not reach it.", "Pass force:true to dispatch anyway.", new Dictionary<string, object> { { "element", before } });
                }
                // A row scrolled out of the popup's viewport: the press would land on the menu container and close it.
                if (!byPoint && IsMenuItem(el) && !IsTrue(before, "clickableAtCenter"))
                {
                    var there = before.TryGetValue("blockedBy", out var blocker) ? $" ({blocker} is there)" : "";
                    return PlayerArgs.Error("ELEMENT_BLOCKED", $"{where} is not reachable at its center{there}: a press there would dismiss the menu without selecting.", "Scroll the menu first (player_ui_scroll on the row), or pass force:true.", new Dictionary<string, object> { { "element", before } });
                }
            }
            return ClickAsync(el, owner, ui, mode, button, clickCount, settleFrames, panelPoint ?? el.worldBound.center, before, matchInfo);
        }

        private static readonly Dictionary<Type, FieldInfo> s_MenuFields = new Dictionary<Type, FieldInfo>();

        /// <summary>The popup field (DropdownField / EnumField …) whose GenericDropdownMenu shows <paramref name="row"/>, or null.</summary>
        private static VisualElement DropdownFieldOf(VisualElement row, Doc owner, Ui ui)
        {
            var menuRoot = OverlayRootOf(row, owner);
            if (menuRoot == null) return null;
            try
            {
                foreach (var doc in ui.Docs.Where(d => d.Panel == owner.Panel))
                {
                    var all = new List<VisualElement>();
                    doc.Root.Query<VisualElement>().ForEach(all.Add);
                    foreach (var e in all)
                    {
                        if (!IsBaseField(e)) continue;
                        var type = e.GetType();
                        if (!s_MenuFields.TryGetValue(type, out var fi))
                        {
                            fi = null;
                            // BasePopupField keeps its open menu in an internal m_GenericMenu field.
                            for (var t = type; t != null && fi == null && t != typeof(VisualElement); t = t.BaseType)
                                fi = t.GetField("m_GenericMenu", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                            s_MenuFields[type] = fi;
                        }
                        if (fi?.GetValue(e) is GenericDropdownMenu menu && IsSelfOrDescendant(menu.contentContainer, menuRoot)) return e;
                    }
                }
            }
            catch { }
            return null;
        }

        private static async Task<object> ClickAsync(VisualElement el, Doc owner, Ui ui, string mode, int button, int clickCount, int settleFrames,
            Vector2 panelPoint, Dictionary<string, object> before, Dictionary<string, object> matchInfo)
        {
            // Without a pointer-state hook a Button cannot fire from synthetic pointer events (Clickable checks the
            // real pointer); say so instead of reporting a click that only reached the element.
            var pointerState = UitkPointerDispatch.PointerStateMode;
            string fallback = null;
            if (pointerState == UitkPointerDispatch.StateUnavailable && (mode == "pointer" || mode == "auto"))
            {
                if (mode == "pointer")
                    return PlayerArgs.Error("POINTER_STATE_UNAVAILABLE", "This Unity version has no hook to update UI Toolkit's pointer state, so synthetic pointer events cannot activate a Button.",
                        "Use mode \"submit\" (Buttons, focusable controls) or \"click\" (ClickEvent handlers).", new Dictionary<string, object> { { "element", before }, { "pointerState", pointerState } });
                if (el is Button)
                {
                    mode = "submit";
                    fallback = "auto used submit (focus + NavigationSubmitEvent): this Unity version cannot update UI Toolkit's pointer state, so pointer events could not activate the Button.";
                }
            }

            var panel = el.panel;
            var tree = panel.visualTree;
            var ownerRoot = owner.Root;
            var snapBefore = Snapshot(ui);
            var sceneBefore = UnityEngine.SceneManagement.SceneManager.GetActiveScene().path;
            var focusBefore = panel.focusController?.focusedElement;
            var startFrame = Time.frameCount;
            var dropdownField = IsMenuItem(el) ? DropdownFieldOf(el, owner, ui) : null;
            var fieldBefore = dropdownField != null ? ValueOf(dropdownField) : null;
            // A click into a text field starts editing (its text editor takes the leaf focus) while the focused control
            // stays the field: no focus change, so it is checked by itself.
            var textField = UitkTextInput.FieldOf(el);
            bool Editing() => textField != null && textField.panel != null && UitkTextInput.LeafFocused(panel) == UitkTextInput.EditorOf(textField);
            var editingBefore = Editing();

            // Pointer events go where a real pointer would: a pickable ancestor takes them for an element that ignores
            // picking (a dropdown row's label, a Button's caption). They are targeted at it.
            var receiver = el;
            if (mode != "submit")
            {
                VisualElement atPoint = null;
                try { atPoint = panel.Pick(panelPoint); } catch { }
                if (atPoint != null && atPoint != el && atPoint != ownerRoot && IsSelfOrDescendant(el, atPoint) && IsSelfOrDescendant(atPoint, ownerRoot))
                    receiver = atPoint;
                // A text field's own text editor takes a real click on it: its focus starts editing and its selecting
                // manipulator places the caret (pressing the TextField itself does neither while the field holds the focus).
                else if (atPoint != null && UitkTextInput.FieldOf(el) == el && IsSelfOrDescendant(atPoint, UitkTextInput.EditorOf(el)))
                    receiver = atPoint;
            }
            // A ClickEvent on an ancestor that contains the receiver (a card around a Label) counts, below the owner's
            // root only — never the document or panel root itself.
            bool AncestorClick(VisualElement t) =>
                t != null && t != receiver && t != ownerRoot && t != tree && IsSelfOrDescendant(receiver, t) && IsSelfOrDescendant(t, ownerRoot);

            // Probe on the PANEL root: it sees every event dispatched in the panel, also those that went to another
            // element or document — so a miss can name where the events went (deliveredTo).
            var log = new UitkEventLog(panel);
            // And on the receiver itself: what actually ARRIVED there (a parent may stop what the root saw pass).
            var received = new List<string>();
            EventCallback<PointerDownEvent> onDown = e => received.Add("PointerDownEvent");
            EventCallback<PointerUpEvent> onUp = e => received.Add("PointerUpEvent");
            EventCallback<ClickEvent> onClick = e => received.Add("ClickEvent");
            EventCallback<NavigationSubmitEvent> onSubmit = e => received.Add("NavigationSubmitEvent");
            receiver.RegisterCallback(onDown, TrickleDown.TrickleDown);
            receiver.RegisterCallback(onUp, TrickleDown.TrickleDown);
            receiver.RegisterCallback(onClick, TrickleDown.TrickleDown);
            receiver.RegisterCallback(onSubmit, TrickleDown.TrickleDown);
            // A control that captured the pointer on PointerDown (a Button's Clickable, a Slider's dragger) gets the Up at
            // its target phase only — no trickle-down through its ancestors or the receiver — so probe the capturer itself.
            IDisposable WatchCapturedUp(VisualElement capturer)
            {
                if (capturer == receiver) return null; // the receiver's own probe sees it
                EventCallback<PointerUpEvent> onCapturedUp = e =>
                {
                    if (IsSelfOrDescendant(capturer, receiver)) received.Add("PointerUpEvent");
                    else if (IsSelfOrDescendant(receiver, capturer)) received.Add($"PointerUpEvent (captured by {PathOf(capturer, ui.OwnerOf(capturer) ?? owner)})");
                };
                capturer.RegisterCallback(onCapturedUp, TrickleDown.TrickleDown);
                return new Unregister(() => capturer.UnregisterCallback(onCapturedUp, TrickleDown.TrickleDown));
            }
            var control = ReceiverOf(receiver);
            var targetButton = control as Button;
            var clickable = targetButton?.clickable;
            var valueTarget = dropdownField ?? control;
            var valueBeforeDispatch = valueTarget != null ? ValueOf(valueTarget) : null;
            var buttonClicks = new ButtonClickCounter(clickable);

            var dispatched = new List<object>();
            var synthesized = false;
            string detachedAfter = null;
            UitkPointerDispatch.ClickReport pointer = null;
            try
            {
                if (mode == "submit")
                {
                    // Navigation events go to the FOCUSED element, not the event target.
                    if (el.focusable) el.Focus();
                    // Sent to a live panel only (a detached element's SendEvent is a no-op).
                    if (el.panel != null)
                    {
                        using (var submit = NavigationSubmitEvent.GetPooled()) { submit.target = el; el.SendEvent(submit); }
                        if (el.panel == null) detachedAfter = "NavigationSubmitEvent";
                        dispatched.Add(el.focusable ? "Focus + NavigationSubmitEvent" : "NavigationSubmitEvent (element not focusable)");
                    }
                }
                else if (mode == "click")
                {
                    if (UitkPointerDispatch.SendClickEvent(receiver, panelPoint, button, clickCount, alive: el))
                    {
                        dispatched.Add("ClickEvent");
                        if (el.panel == null) detachedAfter = "ClickEvent";
                    }
                }
                else
                {
                    // Targeted, with the pointer state updated; the dispatch notes the event after which the element
                    // left the panel (dispatch runs synchronously, focus-out handlers included) and sends nothing more.
                    pointer = UitkPointerDispatch.Click(receiver, panelPoint, button, clickCount, WatchCapturedUp);
                    dispatched.AddRange(pointer.Sent);
                    detachedAfter = pointer.DetachedAfter;
                    // The native ClickEvent, seen on the panel root wherever it went: a ClickEvent-only card's handler runs once.
                    var clickEventSeen = log.Entries.Any(e => e.Event == "ClickEvent" && (IsSelfOrDescendant(e.Target, receiver) || AncestorClick(e.Target)));
                    if (mode == "auto" && el.panel != null && buttonClicks.Invocations == 0 && !clickEventSeen)
                    {
                        // The pointer produced neither a Button click nor a ClickEvent: elements that
                        // only listen to ClickEvent (cards, tiles) need it explicitly.
                        if (UitkPointerDispatch.SendClickEvent(receiver, panelPoint, button, clickCount, alive: el))
                        {
                            dispatched.Add("ClickEvent (synthesized)");
                            synthesized = true;
                            if (el.panel == null && detachedAfter == null) detachedAfter = "ClickEvent";
                        }
                    }
                }

            }
            finally
            {
                // Only this synchronous dispatch owns these probes. Another click during settling belongs to its caller.
                log.Dispose();
                receiver.UnregisterCallback(onDown, TrickleDown.TrickleDown);
                receiver.UnregisterCallback(onUp, TrickleDown.TrickleDown);
                receiver.UnregisterCallback(onClick, TrickleDown.TrickleDown);
                receiver.UnregisterCallback(onSubmit, TrickleDown.TrickleDown);
                buttonClicks.Dispose();
            }

            int clickedCount = buttonClicks.Invocations;
            if (log.Entries.Any(e => e.Event == "ClickEvent" && AncestorClick(e.Target))) received.Add("ClickEvent");
            var editingAtDispatch = Editing();
            var valueChangedAtDispatch = valueTarget != null && !UiFieldValue.Same(valueBeforeDispatch, ValueOf(valueTarget));
            await PlayerBridge.WaitFrames(settleFrames);
            var uiAfter = Model();
            var snapAfter = Snapshot(uiAfter);
            var observed = UiFingerprint.Diff(snapBefore.Keys, snapAfter.Keys, 10);
            var overlays = OverlayDiff(snapBefore, snapAfter);
            if (overlays != null) observed["overlays"] = overlays;
            var sceneAfter = UnityEngine.SceneManagement.SceneManager.GetActiveScene().path;
            var sceneChanged = sceneAfter != sceneBefore;
            var focusChanged = false;
            try { focusChanged = panel.focusController?.focusedElement != focusBefore; } catch { }
            observed["sceneChanged"] = sceneChanged;
            if (sceneChanged) observed["scene"] = sceneAfter;
            observed["focusChanged"] = focusChanged;
            var editingAfter = Editing();
            if (textField != null) observed["editingChanged"] = editingAfter != editingBefore;
            // Layout and scene changes describe the observation window. A form may be arriving independently.
            var observedBy = new List<string>();
            if (clickedCount > 0) observedBy.Add("Button.clicked fired");
            if (targetButton == null && received.Count > 0)
            {
                if (detachedAfter != null) observedBy.Add($"the target left the panel after {detachedAfter}");
                if (valueChangedAtDispatch) observedBy.Add("the target field's value changed during dispatch");
                if (editingAtDispatch != editingBefore) observedBy.Add(editingAtDispatch ? "editing started in the text field" : "editing in the text field ended");
            }
            var delivered = received.Count > 0 || clickedCount > 0;
            var outcome = observedBy.Count > 0 ? "observed" : delivered ? "dispatched" : "not_delivered";
            var result = new Dictionary<string, object>
            {
                { "ok", true },
                { "mode", mode },
                { "outcome", outcome },
                { "element", before },
                { "dispatched", dispatched },
                { "received", received.Distinct().Cast<object>().ToList() },
                { "deliveredTo", DeliveredTo(log, ui) },
                { "dispatchOutcome", delivered ? "delivered" : "not_delivered" },
                { "clickableInvoked", clickable != null ? (object)(clickedCount > 0) : null },
                { "synthesizedClickEvent", synthesized },
                { "observed", observed },
                { "frames", Time.frameCount - startFrame },
                { "panelPoint", PlayerArgs.Xy(panelPoint) },
                { "pointerState", pointerState }
            };
            if (observedBy.Count > 0) result["observedBy"] = observedBy.Cast<object>().ToList();
            if (targetButton != null)
            {
                result["buttonAction"] = new Dictionary<string, object>
                {
                    { "invocations", clickedCount },
                    { "completion", "unverified" },
                    { "targetDetached", el.panel != panel },
                    { "ownerDetached", ownerRoot.panel != panel }
                };
            }
            if (textField != null)
                result["textField"] = new Dictionary<string, object> { { "element", TargetPath(textField, ui) }, { "editorFocusedBefore", editingBefore }, { "editorFocusedAfter", editingAfter } };
            if (fallback != null) result["fallback"] = fallback;
            if (pointer != null)
            {
                if (pointer.CaptureBefore != null) result["pointerCaptureBefore"] = TargetPath(pointer.CaptureBefore, ui);
                if (pointer.CaptureAfter != null) result["pointerCaptureAfter"] = TargetPath(pointer.CaptureAfter, ui);
                if (pointer.Covered)
                {
                    result["coveredBy"] = pointer.Picked != null ? TargetPath(pointer.Picked, ui) : null;
                    result["coverNote"] = pointer.Picked != null
                        ? "The topmost element at the click point is not this element: the events were still sent to it, but a covered Button does not fire (as with a real click)."
                        : "Nothing pickable is at the click point (zero-size, hidden or pickingMode Ignore): a Button there does not fire.";
                }
            }
            if (matchInfo != null) foreach (var kv in matchInfo) result[kv.Key] = kv.Value;
            if (receiver != el) result["receiver"] = Describe(receiver, owner, ui, brief: true);
            if (IsTrue(before, "transparent")) result["warning"] = "The element is transparent (opacity 0 on it or a parent): not drawn, but the pointer reaches it.";
            if (detachedAfter != null || el.panel != panel)
            {
                result["targetDetached"] = true;
                result["lifecycle"] = detachedAfter != null
                    ? $"the element left the panel after {detachedAfter} ({(owner.IsOverlay ? "its panel overlay closed" : "removed from " + owner.Label)})"
                    : "the element left its original panel during the settle frames";
            }
            if (dropdownField != null)
            {
                var fieldOwner = uiAfter.OwnerOf(dropdownField) ?? ui.OwnerOf(dropdownField) ?? owner;
                var fieldAfter = ValueOf(dropdownField);
                result["dropdownField"] = new Dictionary<string, object>
                {
                    { "path", PathOf(dropdownField, fieldOwner) },
                    { "document", fieldOwner.DocumentName },
                    { "valueBefore", fieldBefore },
                    { "valueAfter", fieldAfter },
                    { "changed", !UiFieldValue.Same(fieldBefore, fieldAfter) }
                };
            }
            // Same shape as before for a detached element: harnesses parse elementAfter.
            if (el.panel != null) result["elementAfter"] = Describe(el, uiAfter.OwnerOf(el) ?? owner, uiAfter);
            else result["elementAfter"] = null;
            if (outcome == "dispatched")
                result["hint"] = targetButton != null
                    ? "Events reached the target. Its Button.clicked callback was not observed during dispatch. Inspect the settled target and application state before retrying."
                    : "Events reached the target. Check the game's state for the expected effect.";
            else if (outcome == "not_delivered")
                result["hint"] = "No probed event reached the element (deliveredTo lists where the panel's events went): a parent stopped propagation, the element left the panel, or the mode does not apply (submit needs a focusable element).";
            else if (clickedCount > 0)
                result["hint"] = "Button.clicked fired. Check the game's state for the operation it started, especially when the handler runs asynchronously.";
            if (dropdownField != null && !IsTrue((Dictionary<string, object>)result["dropdownField"], "changed") && outcome != "not_delivered")
                result["hint"] = "The dropdown field's value did not change: the menu closed (or stayed open) without selecting this row.";
            return result;
        }

        private sealed class Unregister : IDisposable
        {
            private Action _undo;
            public Unregister(Action undo) { _undo = undo; }
            public void Dispose() { _undo?.Invoke(); _undo = null; }
        }

        /// <summary>
        /// An event target as "&lt;UIDocument&gt;:&lt;path&gt;" (its owner: the innermost document root containing it), or
        /// "(panel &lt;PanelSettings&gt;):&lt;path&gt;" for a panel overlay — the keys snapshots use — or "(panel root)".
        /// </summary>
        private static string TargetPath(VisualElement t, Ui ui)
        {
            if (t == null) return null;
            if (t.panel != null && t == t.panel.visualTree) return "(panel root)";
            var owner = ui.OwnerOf(t);
            if (owner == null)
            {
                // Detached meanwhile (or on a panel this command did not see): its path up to the top.
                var segments = new List<string>();
                for (var e = t; e != null; e = e.parent) segments.Add(Seg(e, escape: true));
                segments.Reverse();
                return (t.panel == null ? "(detached) " : "(other panel) ") + string.Join("/", segments);
            }
            var prefix = owner.IsOverlay ? UiFingerprint.OverlayKeyPrefix(owner.PanelName) : $"{owner.Document.name}:";
            return prefix + PathOf(t, owner);
        }

        /// <summary>Every probed event of the call with its target ("PointerMoveEvent" grouped with a count).</summary>
        private static List<object> DeliveredTo(UitkEventLog log, Ui ui)
        {
            var list = new List<object>();
            foreach (var g in log.Entries.GroupBy(e => (e.Event, TargetPath(e.Target, ui))))
            {
                var d = new Dictionary<string, object> { { "event", g.Key.Event }, { "target", g.Key.Item2 } };
                var n = g.Count();
                if (n > 1) d["count"] = n;
                list.Add(d);
            }
            return list;
        }

        // ─── player_ui_scroll ──────────────────────────────────────────

        private static ScrollView NearestScrollView(VisualElement el)
        {
            for (var e = el; e != null; e = e.parent) if (e is ScrollView sv) return sv;
            return null;
        }

        private static Dictionary<string, object> ScrollerJson(Scroller s) => s == null ? null : new Dictionary<string, object>
        {
            { "value", Math.Round(s.value, 2) }, { "lowValue", Math.Round(s.lowValue, 2) }, { "highValue", Math.Round(s.highValue, 2) }
        };

        private static Dictionary<string, object> ScrollState(ScrollView sv) => new Dictionary<string, object>
        {
            { "scrollOffset", PlayerArgs.Xy(sv.scrollOffset) },
            { "vertical", ScrollerJson(sv.verticalScroller) },
            { "horizontal", ScrollerJson(sv.horizontalScroller) }
        };

        /// <summary>
        /// A point of <paramref name="rect"/> where a pick lands inside <paramref name="container"/> and no uGUI object
        /// takes the wheel instead (<paramref name="coveredByUgui"/>: the EventSystem's topmost hit there, or null): the
        /// center first, then a 3×3 grid (a control half-hidden behind a tab bar still has a reachable part).
        /// </summary>
        private static bool TryAim(IPanel panel, Rect rect, VisualElement container, Func<Vector2, string> coveredByUgui, out Vector2 point, out VisualElement blocker, out string uguiBlocker)
        {
            blocker = null;
            uguiBlocker = null;
            var candidates = new List<Vector2> { rect.center };
            foreach (var fy in new[] { 0.25f, 0.5f, 0.75f })
                foreach (var fx in new[] { 0.25f, 0.5f, 0.75f })
                    candidates.Add(new Vector2(rect.xMin + rect.width * fx, rect.yMin + rect.height * fy));
            foreach (var p in candidates)
            {
                VisualElement picked = null;
                try { picked = panel.Pick(p); } catch { }
                if (picked != null && IsSelfOrDescendant(picked, container))
                {
                    var ugui = coveredByUgui?.Invoke(p);
                    if (ugui == null) { point = p; return true; }
                    if (uguiBlocker == null && blocker == null) uguiBlocker = ugui;
                    continue;
                }
                if (blocker == null && uguiBlocker == null) blocker = picked;
            }
            point = rect.center;
            return false;
        }

        public static object Scroll(Dictionary<string, object> args)
        {
            var req = UiScrollRequest.Parse(args);
            var filter = ParseFilter(args);
            var target = PlayerArgs.Str(args, "gameObject");
            if (target != null)
            {
                if (filter.Any)
                    throw new PlayerCommandException("INVALID_ARGS", "Pass gameObject (a uGUI ScrollRect) or element / name / className / text / type (a UI Toolkit ScrollView), not both.");
                return PlayerUgui.ScrollTarget(target, PlayerArgs.Int(args, "index", -1, -1, int.MaxValue), req, CountWheelEvents);
            }
            var ui = Model();
            if (filter.Any) return ScrollElement(args, filter, ui, req);
            if (PlayerArgs.Has(args, "x") && PlayerArgs.Has(args, "y")) return ScrollPoint(args, ui, req);
            throw new PlayerCommandException("INVALID_ARGS", "Pass element, name, className, text or type (a UI Toolkit ScrollView, see player_ui_query), gameObject (a uGUI ScrollRect), or x and y.");
        }

        private static object ScrollElement(Dictionary<string, object> args, Filter filter, Ui ui, UiScrollRequest req)
        {
            if (ui.Docs.Count == 0)
                return PlayerArgs.Error("UI_NOT_FOUND", NoPanelMessage(), null, Diagnostics(ui));
            var found = Find(ui, filter, includeHidden: true, includeText: true);
            if (found.Count == 0)
                return PlayerArgs.Error("ELEMENT_NOT_FOUND", "No UI Toolkit element matches the selector.", "player_ui_query lists the visible elements with their paths, names and texts.", Diagnostics(ui));
            var pick = PickFirst(found, args, out var indexError, out var matchInfo);
            if (pick == null) return indexError;
            var el = pick.Value.el;
            var owner = pick.Value.owner;
            // Aim at the ScrollView's viewport, not the element: a clipped element's own center can lie under
            // other UI (a tab bar), and the wheel goes to whatever is under the pointer.
            var sv0 = NearestScrollView(el);
            var container = (VisualElement)sv0 ?? el;
            var rect = sv0 != null ? sv0.contentViewport.worldBound : el.worldBound;
            var panelRect = el.panel.visualTree.worldBound;
            if (panelRect.width > 0 && panelRect.height > 0)
                rect = Rect.MinMaxRect(Math.Max(rect.xMin, panelRect.xMin), Math.Max(rect.yMin, panelRect.yMin), Math.Min(rect.xMax, panelRect.xMax), Math.Min(rect.yMax, panelRect.yMax));
            // A uGUI canvas above the panel takes a real wheel there: the EventSystem's topmost hit decides.
            string CoveredByUgui(Vector2 p)
            {
                var ug = PlayerUgui.Probe(PlayerCoords.PanelToScreen(p, Screen.height, owner.Origin, owner.Scale));
                return UiScrollRoute.Decide(ug.TopHit, ug.TopHitIsPanel, ug.AnyPanelHit, true, ug.TopHitSortOrder, owner.SortingOrder, out _) == UiScrollRoute.Ugui ? ug.TopHitPath : null;
            }
            if (!TryAim(el.panel, rect, container, owner.ScreenSpace ? CoveredByUgui : (Func<Vector2, string>)null, out var panelPoint, out var blocker, out var uguiBlocker) && !req.Force)
            {
                var extra = new Dictionary<string, object> { { "element", Describe(el, owner, ui) } };
                var where = PathOf(container, ui.OwnerOf(container) ?? owner);
                string message;
                if (uguiBlocker != null)
                {
                    extra["blockedBy"] = uguiBlocker;
                    extra["blockedByUgui"] = true;
                    message = $"No visible point of {where} reaches it: the uGUI object {uguiBlocker} is the EventSystem's topmost hit there, so a wheel would go to it instead.";
                }
                else if (blocker != null)
                {
                    var bo = ui.OwnerOf(blocker) ?? owner;
                    extra["blockedBy"] = PathOf(blocker, bo);
                    extra["blockedByDocument"] = bo.DocumentName;
                    message = $"No visible point of {where} reaches it: {extra["blockedBy"]} covers it, so the wheel would scroll that instead.";
                }
                else message = $"Nothing pickable under {where}: a wheel there would go to the panel root.";
                return PlayerArgs.Error("ELEMENT_BLOCKED", message, "Pass force:true to send the wheel at its center anyway, or x/y to aim yourself.", extra);
            }
            return ScrollAsync(el, owner, ui, panelPoint, req, matchInfo, null);
        }

        /// <summary>x/y: the EventSystem's topmost raycast hit decides between the UI Toolkit WheelEvent and the uGUI scroll — one of them, never both.</summary>
        private static object ScrollPoint(Dictionary<string, object> args, Ui ui, UiScrollRequest req)
        {
            if (!PlayerCoords.TryToScreen(PlayerArgs.Dbl(args, "x", 0), PlayerArgs.Dbl(args, "y", 0), PlayerArgs.Str(args, "space", "screen"), Screen.width, Screen.height, out var screen, out var spaceError))
                throw new PlayerCommandException("INVALID_ARGS", spaceError);
            var hit = ui.Docs.Count > 0 ? PickAt(ui, screen) : null;
            var ug = PlayerUgui.Probe(screen);
            var route = UiScrollRoute.Decide(ug.TopHit, ug.TopHitIsPanel, ug.AnyPanelHit, hit != null, ug.TopHitSortOrder, hit?.owner.SortingOrder ?? 0f, out var reason);
            if (route == UiScrollRoute.Ugui) return PlayerUgui.ScrollAt(ug, req, reason, CountWheelEvents);
            if (route == UiScrollRoute.UiToolkit && hit != null)
            {
                var (el, owner, panelPoint) = hit.Value;
                return ScrollAsync(el, owner, ui, panelPoint, req, null, reason);
            }
            var at = FormattableString.Invariant($"screen ({screen.x:0.#}, {screen.y:0.#})");
            var extra = Diagnostics(ui);
            if (ug.TopHit) extra["eventSystemHit"] = ug.TopHitPath;
            if (PlayerUgui.Available) extra["scrollRects"] = PlayerUgui.ScrollRectsOnScreen(20);
            var message = route == UiScrollRoute.UiToolkit
                ? $"The EventSystem's topmost hit at {at} is the UI Toolkit panel {ug.TopHitPath}, but no screen-space UI Toolkit element is picked there (a world-space panel, or another element holds the pointer)."
                : $"Nothing to scroll at {at}: no UI Toolkit element is picked there and {(ug.HasEventSystem ? "the EventSystem raycast hits nothing" : PlayerUgui.Available ? "there is no active EventSystem for uGUI" : "uGUI is not in this build")}.";
            return PlayerArgs.Error(ui.Docs.Count == 0 && !ug.TopHit ? "UI_NOT_FOUND" : "ELEMENT_NOT_FOUND", message,
                "Aim inside a ScrollView (player_ui_query) or a ScrollRect (scrollRects), or pass element / gameObject.", extra);
        }

        /// <summary>Counts the WheelEvents every panel receives until the returned function is called (it stops and returns the count).</summary>
        private static Func<int> CountWheelEvents()
        {
            var trees = new List<VisualElement>();
            try { trees.AddRange(Model().Panels.Select(p => p.Panel.visualTree)); } catch { }
            var n = 0;
            EventCallback<WheelEvent> count = _ => n++;
            foreach (var t in trees) t.RegisterCallback(count, TrickleDown.TrickleDown);
            return () =>
            {
                foreach (var t in trees) t.UnregisterCallback(count, TrickleDown.TrickleDown);
                return n;
            };
        }

        private static async Task<object> ScrollAsync(VisualElement el, Doc owner, Ui ui, Vector2 panelPoint, UiScrollRequest req, Dictionary<string, object> matchInfo, string routeReason)
        {
            var step = req.WheelDelta;
            var notches = req.Notches;
            var panel = el.panel;
            var tree = panel.visualTree;
            VisualElement picked = null;
            try { picked = panel.Pick(panelPoint); } catch { }
            var sender = picked ?? el;
            // The chain the wheel can move: the ScrollView under the pointer and its outer ScrollViews.
            var chain = new List<ScrollView>();
            for (var sv = NearestScrollView(sender); sv != null; sv = NearestScrollView(sv.parent)) chain.Add(sv);
            var before = chain.Select(ScrollState).ToList();
            var valuesBefore = chain.Select(sv => sv.scrollOffset).ToList();
            var snapBefore = Snapshot(ui);
            var startFrame = Time.frameCount;

            var received = new List<string>();
            EventCallback<WheelEvent> onWheel = e =>
            {
                var t = e.target as VisualElement;
                received.Add(t == null ? "WheelEvent" : $"WheelEvent → {PathOf(t, ui.OwnerOf(t) ?? owner)}");
            };
            tree.RegisterCallback(onWheel, TrickleDown.TrickleDown);
            var sent = 0;
            var arrived = 0;
            try
            {
                for (var i = 0; i < notches && sender.panel != null; i++)
                {
                    using (var wheel = WheelEvent.GetPooled(new Event { type = EventType.ScrollWheel, delta = step, mousePosition = panelPoint, modifiers = EventModifiers.None }))
                        sender.SendEvent(wheel);
                    sent++;
                }
                // Counted before the settle frames: one per notch proves no second copy arrived (e.g. through uGUI).
                arrived = received.Count;
                await PlayerBridge.WaitFrames(req.SettleFrames);
            }
            finally
            {
                tree.UnregisterCallback(onWheel, TrickleDown.TrickleDown);
            }

            var uiAfter = Model();
            var observed = UiFingerprint.Diff(snapBefore.Keys, Snapshot(uiAfter).Keys, 10);
            var movedPaths = new List<object>();
            for (var i = 0; i < chain.Count; i++)
                if ((chain[i].scrollOffset - valuesBefore[i]).sqrMagnitude > 0.0001f)
                    movedPaths.Add(PathOf(chain[i], uiAfter.OwnerOf(chain[i]) ?? ui.OwnerOf(chain[i]) ?? owner));
            var moved = movedPaths.Count > 0;
            var outcome = UiOutcome.Classify(false, Convert.ToInt32(observed["documentChanges"]), Convert.ToInt32(observed["overlayChanges"]), false, received.Count, null, out var observedBy);
            if (moved)
            {
                outcome = "observed";
                observedBy.Insert(0, $"ScrollView moved: {string.Join(", ", movedPaths)}");
            }
            var result = new Dictionary<string, object>
            {
                { "ok", true },
                { "route", UiScrollRoute.UiToolkit },
                { "outcome", outcome },
                { "direction", req.Direction },
                { "notches", notches },
                { "events", sent },
                { "wheelDelta", PlayerArgs.Xy(step) },
                { "element", Describe(el, owner, ui, brief: true) },
                { "picked", picked != null ? Describe(picked, ui.OwnerOf(picked) ?? owner, ui, brief: true) : null },
                { "panelPoint", PlayerArgs.Xy(panelPoint) },
                { "received", received.Distinct().Cast<object>().ToList() },
                { "wheelEventsReceived", arrived },
                { "moved", moved },
                { "movedScrollViews", movedPaths },
                { "observed", observed },
                { "frames", Time.frameCount - startFrame }
            };
            if (routeReason != null) result["routeReason"] = routeReason;
            if (observedBy.Count > 0) result["observedBy"] = observedBy.Cast<object>().ToList();
            if (matchInfo != null) foreach (var kv in matchInfo) result[kv.Key] = kv.Value;
            if (chain.Count > 0)
            {
                var sv = chain[0];
                var svOwner = ui.OwnerOf(sv) ?? owner;
                result["scrollView"] = new Dictionary<string, object> { { "path", PathOf(sv, svOwner) }, { "document", svOwner.DocumentName } };
                result["before"] = before[0];
                result["after"] = ScrollState(sv);
                var s = step.y != 0 ? sv.verticalScroller : sv.horizontalScroller;
                if (s != null)
                {
                    var forward = step.y > 0 || step.x > 0;
                    result["atLimit"] = forward ? s.value >= s.highValue - 0.5f : s.value <= s.lowValue + 0.5f;
                }
                if (chain.Count > 1) result["outerScrollViews"] = chain.Skip(1).Select(o => (object)PathOf(o, ui.OwnerOf(o) ?? owner)).ToList();
            }
            else
            {
                result["scrollView"] = null;
                result["hint"] = "No ScrollView under the aim point: the WheelEvent went to the element there (game code may handle it).";
            }
            if (outcome == "dispatched" && chain.Count > 0)
                result["hint"] = IsTrue(result, "atLimit") ? "The ScrollView is already at its limit in that direction." : "The WheelEvent arrived but nothing moved: the content may not overflow, or a handler stopped the wheel.";
            else if (outcome == "not_delivered")
                result["hint"] = "No WheelEvent reached the panel at the aim point.";
            return result;
        }

        // ─── player_input routing diagnostics ──────────────────────────

        /// <summary>The topmost UI Toolkit element under a screen point on every screen-space panel, with its owner (player_input).</summary>
        internal static List<object> PickAtScreen(Vector2 screen)
        {
            var list = new List<object>();
            try
            {
                var ui = Model();
                foreach (var p in ui.Panels.Where(x => x.ScreenSpace))
                {
                    var pp = PlayerCoords.ScreenToPanel(screen, Screen.height, p.Origin, p.Scale);
                    VisualElement picked = null;
                    try { picked = p.Panel.Pick(pp); } catch { }
                    if (picked == null) continue;
                    var o = ui.OwnerOf(picked) ?? p;
                    var d = Describe(picked, o, ui, brief: true);
                    d["owner"] = o.OwnerKind;
                    d["panel"] = p.PanelName;
                    d["panelPoint"] = PlayerArgs.Xy(pp);
                    d["pickingMode"] = picked.pickingMode.ToString();
                    var receiver = ReceiverOf(picked);
                    if (receiver != null && receiver != picked) d["receiver"] = PathOf(receiver, ui.OwnerOf(receiver) ?? o);
                    list.Add(d);
                }
            }
            catch { }
            return list;
        }

        /// <summary>
        /// Pointer / wheel events UI Toolkit panels dispatch while a player_input action runs, each attributed to the
        /// injected point or another source (UI Toolkit events carry no device: position is the only clue). A PointerUp
        /// that a control captured goes to that control only and is not seen here; the PointerDown before it is.
        /// </summary>
        internal sealed class PointerProbe : IDisposable
        {
            private readonly List<(VisualElement tree, Vector2 injected, Doc panel)> _trees = new List<(VisualElement, Vector2, Doc)>();
            private readonly Ui _ui;
            public readonly List<object> Entries = new List<object>();
            private readonly EventCallback<PointerDownEvent> _down;
            private readonly EventCallback<PointerUpEvent> _up;
            private readonly EventCallback<WheelEvent> _wheel;

            public PointerProbe(Vector2 injectedScreen)
            {
                _down = e => Record("PointerDownEvent", e.target, e.position);
                _up = e => Record("PointerUpEvent", e.target, e.position);
                _wheel = e => Record("WheelEvent", e.target, e.mousePosition);
                try
                {
                    _ui = Model();
                    foreach (var p in _ui.Panels.Where(x => x.ScreenSpace))
                    {
                        var tree = p.Panel.visualTree;
                        _trees.Add((tree, PlayerCoords.ScreenToPanel(injectedScreen, Screen.height, p.Origin, p.Scale), p));
                        tree.RegisterCallback(_down, TrickleDown.TrickleDown);
                        tree.RegisterCallback(_up, TrickleDown.TrickleDown);
                        tree.RegisterCallback(_wheel, TrickleDown.TrickleDown);
                    }
                }
                catch { }
            }

            private void Record(string name, IEventHandler target, Vector2 position)
            {
                if (Entries.Count >= 50) return;
                var t = target as VisualElement;
                var entry = (tree: (VisualElement)null, injected: Vector2.zero, panel: (Doc)null);
                foreach (var x in _trees) if (t != null && t.panel != null && x.tree == t.panel.visualTree) { entry = x; break; }
                var o = t != null ? _ui?.OwnerOf(t) ?? entry.panel : null;
                Entries.Add(new Dictionary<string, object>
                {
                    { "event", name },
                    { "target", t != null && o != null ? PathOf(t, o) : null },
                    { "document", o?.DocumentName },
                    { "panelPosition", PlayerArgs.Xy(position) },
                    { "source", entry.panel != null ? UiInputRoute.AttributePointer(position, entry.injected) : "unknown panel" }
                });
            }

            public void Dispose()
            {
                foreach (var (tree, _, _) in _trees)
                {
                    tree.UnregisterCallback(_down, TrickleDown.TrickleDown);
                    tree.UnregisterCallback(_up, TrickleDown.TrickleDown);
                    tree.UnregisterCallback(_wheel, TrickleDown.TrickleDown);
                }
                _trees.Clear();
            }
        }

        // ─── player_ui_key ─────────────────────────────────────────────

        private static bool IsOverlayName(string documentName) => documentName == "(panel)" || documentName == "(overlay)" || documentName == "(overlays)";

        private static bool OwnerMatches(Doc owner, string documentName) =>
            documentName == null
            || (IsOverlayName(documentName) ? owner.IsOverlay : string.Equals(owner.DocumentName, documentName, StringComparison.OrdinalIgnoreCase));

        /// <summary>The focused element of <paramref name="named"/>'s panel when it belongs to another owner than <paramref name="documentName"/> (nulls otherwise).</summary>
        private static (VisualElement el, Doc owner) FocusHolderElsewhere(Ui ui, Doc named, string documentName)
        {
            VisualElement fe = null;
            try { fe = named.Panel?.focusController?.focusedElement as VisualElement; } catch { }
            if (fe == null) return (null, null);
            var holder = ui.OwnerOf(fe);
            return holder != null && !OwnerMatches(holder, documentName) ? (fe, holder) : (null, null);
        }

        /// <summary>The focused element and its owner, first panel in draw order with one (narrowed to a UIDocument, or "(panel)" for an overlay); nulls when nothing is focused.</summary>
        private static (VisualElement el, Doc owner) Focused(Ui ui, string documentName, string scope = "all")
        {
            foreach (var p in ui.Panels)
            {
                VisualElement fe = null;
                try { fe = p.Panel.focusController?.focusedElement as VisualElement; } catch { }
                if (fe == null) continue;
                var o = ui.OwnerOf(fe) ?? p;
                if (OwnerMatches(o, documentName) && (scope == "all" || (scope == "overlays") == o.IsOverlay)) return (fe, o);
            }
            return (null, null);
        }

        internal static string FocusedPath()
        {
            return ResolveFocusedTarget().path;
        }

        private static (string path, VisualElement element, string reason) ResolveFocusedTarget()
        {
            string ugui = PlayerUgui.SelectedPath();
            if (ugui != null) return (ugui, null, "ugui_selection");
            var ui = Model();
            var (element, _) = Focused(ui, null);
            return (TargetPath(element, ui), element, element == null ? "no_focus" : null);
        }

        internal static (string path, IDisposable subscription, Func<object> receipt) ObserveFocusedSubmit()
        {
            var (path, element, reason) = ResolveFocusedTarget();
            if (reason != null) return NoSubmitObservation(path, reason);
            if (!(element is Button button)) return NoSubmitObservation(path, "not_button");
            var clickable = button.clickable;
            if (clickable == null) return NoSubmitObservation(path, "no_clickable");
            var panel = button.panel;
            var counter = new ButtonClickCounter(clickable);
            return (path, counter, () => SubmitReceipt(path, counter.Invocations,
                button.panel != panel, button.clickable != clickable, null));
        }

        internal sealed class ButtonClickCounter : IDisposable
        {
            private Clickable clickable;
            internal int Invocations { get; private set; }

            internal ButtonClickCounter(Clickable clickable)
            {
                this.clickable = clickable;
                if (clickable != null) clickable.clicked += CountClick;
            }

            private void CountClick() => Invocations++;

            public void Dispose()
            {
                if (clickable == null) return;
                clickable.clicked -= CountClick;
                clickable = null;
            }
        }

        private static readonly HashSet<string> KeyArguments = new HashSet<string>(StringComparer.Ordinal)
        {
            "key", "character", "modifiers", "typeText", "navigate", "submit", "cancel", "focus", "settleFrames",
            "element", "name", "className", "text", "type", "scope", "document", "index", PlayerArgs.TimeoutKey
        };

        public static object Key(Dictionary<string, object> args)
        {
            if (args != null)
                foreach (var field in args.Keys)
                    if (!KeyArguments.Contains(field))
                        throw new PlayerCommandException("INVALID_ARGS", $"Unknown player_ui_key field '{field}'. Use modifiers (e.g. modifiers:\"ctrl\" or [\"cmd\",\"shift\"]) for modifier keys.");
            var keyName = PlayerArgs.Str(args, "key");
            // Read raw, not trimmed: spaces are text.
            var typeText = args != null && args.TryGetValue("typeText", out var rawText) && rawText != null ? Convert.ToString(rawText, System.Globalization.CultureInfo.InvariantCulture) : null;
            var navigate = PlayerArgs.Str(args, "navigate")?.ToLowerInvariant();
            var submit = PlayerArgs.Bool(args, "submit", false);
            var cancel = PlayerArgs.Bool(args, "cancel", false);
            var focus = PlayerArgs.Bool(args, "focus", false);
            var settleFrames = PlayerArgs.IntStrict(args, "settleFrames", 1, 0, 600);
            var documentName = PlayerArgs.Str(args, "document");
            if (keyName == null && typeText == null && navigate == null && !submit && !cancel)
                throw new PlayerCommandException("INVALID_ARGS", "Pass key (e.g. \"tab\", \"enter\", \"a\"), typeText (e.g. \"hello\"), navigate (next|previous|up|down|left|right), submit:true or cancel:true.");
            if (typeText != null)
            {
                if (typeText.Length == 0 || typeText.Length > UitkTextInput.MaxTypeText)
                    throw new PlayerCommandException("INVALID_ARGS", $"typeText takes 1–{UitkTextInput.MaxTypeText} characters (got {typeText.Length}).");
                var control = UitkTextInput.Unsupported(typeText);
                if (control != null)
                    throw new PlayerCommandException("INVALID_ARGS", $"typeText takes text, \\n (Enter) and \\t (Tab), not the control character U+{(int)control.Value:X4}: send Backspace, Delete, arrows … with key.");
            }
            UiKey key = null;
            if (keyName != null && !UiKeyNames.TryResolve(keyName, PlayerArgs.Str(args, "character"), out key, out var keyError))
                throw new PlayerCommandException("INVALID_ARGS", keyError);
            NavigationMoveEvent.Direction? direction = null;
            if (navigate != null)
            {
                if (!UiKeyNames.TryDirection(navigate, out var dirName)) throw new PlayerCommandException("INVALID_ARGS", $"Unknown navigate '{navigate}': use next, previous, up, down, left or right.");
                direction = (NavigationMoveEvent.Direction)Enum.Parse(typeof(NavigationMoveEvent.Direction), dirName);
            }
            if (args != null && args.TryGetValue("modifiers", out var suppliedModifiers) && suppliedModifiers != null &&
                !(suppliedModifiers is string) &&
                !(suppliedModifiers is System.Collections.IList list && list.Cast<object>().All(item => item is string)))
                throw new PlayerCommandException("INVALID_ARGS", "modifiers takes a modifier name or an array of names such as [\"ctrl\",\"shift\"].");
            var modifiers = UiKeyNames.Modifiers(PlayerArgs.StrList(args, "modifiers"), out var modError);
            if (modError != null) throw new PlayerCommandException("INVALID_ARGS", modError);

            var ui = Model();
            if (ui.Docs.Count == 0) return PlayerArgs.Error("UI_NOT_FOUND", NoPanelMessage(), null, Diagnostics(ui));
            VisualElement target;
            Doc owner;
            Dictionary<string, object> matchInfo = null;
            var filter = ParseFilter(args);
            if (filter.Any)
            {
                var found = Find(ui, filter, includeHidden: false, includeText: true);
                if (found.Count == 0)
                    return PlayerArgs.Error("ELEMENT_NOT_FOUND", "No visible UI Toolkit element matches the selector.", "player_ui_query lists the visible elements with their paths.", Diagnostics(ui));
                var pick = PickFirst(found, args, out var indexError, out matchInfo);
                if (pick == null) return indexError;
                (target, owner) = pick.Value;
            }
            else
            {
                if (focus) throw new PlayerCommandException("INVALID_ARGS", "focus:true needs an element selector (element / name / className / text / type).");
                // No target: every event goes to whatever is focused when it is sent (after a Tab, the KeyUp reaches the new focus, as with real keys).
                target = null;
                owner = Focused(ui, documentName, filter.Scope).owner;
                if (owner == null)
                {
                    if (filter.Scope != "all")
                        return PlayerArgs.Error("ELEMENT_NOT_FOUND", $"No focused control matches scope '{filter.Scope}' and the requested document.", null, Diagnostics(ui));
                    owner = documentName == null ? ui.Docs[0]
                        : IsOverlayName(documentName) ? null
                        : ui.Docs.FirstOrDefault(d => string.Equals(d.DocumentName, documentName, StringComparison.OrdinalIgnoreCase));
                    if (owner == null)
                        return PlayerArgs.Error("ELEMENT_NOT_FOUND", IsOverlayName(documentName) ? "No panel overlay holds the focus." : $"No active UIDocument named '{documentName}'.", null, Diagnostics(ui));
                    // Documents that share a PanelSettings share one focus: when it is in another document
                    // (or an overlay), every event would reach THAT element while the answer named this one.
                    var elsewhere = FocusHolderElsewhere(ui, owner, documentName);
                    if (elsewhere.el != null)
                        return PlayerArgs.Error("ELEMENT_NOT_FOUND",
                            $"The focus on this panel is in {elsewhere.owner.Label} ({TargetPath(elsewhere.el, ui)}), not in UIDocument '{documentName}': keys sent now would reach that element.",
                            $"Pass an element selector in '{documentName}' (with focus:true to focus it first), or omit document to send to the focused element.",
                            Diagnostics(ui));
                }
            }
            return KeyAsync(key, typeText, direction, submit, cancel, modifiers, focus, target, owner, ui, settleFrames, matchInfo, documentName, filter.Scope);
        }

        private static async Task<object> KeyAsync(UiKey key, string typeText, NavigationMoveEvent.Direction? direction, bool submit, bool cancel, EventModifiers modifiers,
            bool focus, VisualElement target, Doc owner, Ui ui, int settleFrames, Dictionary<string, object> matchInfo, string documentName, string scope)
        {
            var panel = owner.Panel;
            var snapBefore = Snapshot(ui);
            var sceneBefore = UnityEngine.SceneManagement.SceneManager.GetActiveScene().path;
            var startFrame = Time.frameCount;
            var dispatched = new List<object>();
            var focusedBefore = panel.focusController?.focusedElement as VisualElement;
            if (focus && target != null && target.focusable)
            {
                var leafBeforeFocus = UitkTextInput.LeafFocused(panel);
                // On 2022.3 the outer field stops delegating focus while its editor is active.
                // Refocusing that field would take the caret away from the editor and lose the next keys.
                var alreadyEditing = leafBeforeFocus is TextElement && UitkTextInput.FieldOf(leafBeforeFocus) == target
                    && UitkTextInput.EditorOf(target) == leafBeforeFocus;
                if (!alreadyEditing) target.Focus();
                // The panel's own focus step runs now, not after the keys below (an Enter would be undone by it).
                UitkTextInput.SettleFocus(panel);
                // Focusing where the focus already is sends nothing: a field being edited keeps its caret and selection.
                dispatched.Add(leafBeforeFocus != null && leafBeforeFocus == UitkTextInput.LeafFocused(panel) && IsSelfOrDescendant(leafBeforeFocus, target)
                    ? "Focus (focus:true) — the focus was already there, so nothing changed: a field being edited keeps its caret and selection"
                    : "Focus (focus:true, explicit — not a key press)");
            }
            var focusedAtSend = panel.focusController?.focusedElement as VisualElement;
            // focusedElement is the outermost focused composite (a TextField); keys go to the innermost (its text editor).
            var leafAtSend = UitkTextInput.LeafFocused(panel);
            var valueOwner = target ?? focusedAtSend;
            var valueBefore = valueOwner != null ? ValueOf(valueOwner) : null;
            // The text field the keys go to: the one being edited (also inside a selected Slider), else the selected one.
            var field = UitkTextInput.FieldOf(UitkTextInput.Receiver(panel, target));
            var editor = UitkTextInput.EditorOf(field);
            var fieldBefore = field != null ? UitkTextInput.FieldState.Of(field, editor, panel) : null;
            var fieldValueBefore = field != null ? ValueOf(field) : null;
            // UI Toolkit derives navigation from KeyDown only in Editor panels; a player's panels get it from
            // InputForUI. So send it here for Player panels, and never twice.
            var editorPanel = panel.contextType == ContextType.Editor;

            var presses = typeText != null ? UitkTextInput.PressesFor(typeText) : new List<UitkTextInput.Press>();
            var keyPress = key != null ? new UitkTextInput.Press { Code = key.Code, Character = key.Character, Modifiers = modifiers | key.ImpliedModifiers } : (UitkTextInput.Press?)null;
            // A call that types or deletes text in a field succeeds only when the field's value changes (applied).
            var multiline = fieldBefore != null && fieldBefore.Multiline;
            var edits = field != null && (presses.Any(p => UitkTextInput.TypesText(p, multiline))
                || (keyPress != null && (UitkTextInput.TypesText(keyPress.Value, multiline) || key.Code == KeyCode.Backspace || key.Code == KeyCode.Delete)));

            var log = new UitkEventLog(panel);
            // What reached the element each event was sent to (a parent may stop it on the way: not_delivered).
            var received = new List<string>();
            VisualElement sentTo = null;
            // The press being sent, and the one after which the text field left the panel (its screen closed or was rebuilt).
            string sending = null, fieldDetachedAfter = null;
            try
            {
                // to null = nothing focused or selected: the panel root routes the event.
                void Send(VisualElement to, EventBase e, string label)
                {
                    using (e)
                    {
                        if (target == null && (documentName != null || scope != "all"))
                        {
                            var receiver = to == null ? null : ui.OwnerOf(to);
                            if (receiver == null || !OwnerMatches(receiver, documentName) || (scope != "all" && (scope == "overlays") != receiver.IsOverlay))
                                throw new PlayerCommandException("ELEMENT_NOT_FOUND", "No focused control remains in the requested document and scope. Remaining key events were stopped.");
                        }
                        sentTo = sentTo ?? to ?? panel.visualTree;
                        using (var arrival = new UitkArrival(to ?? panel.visualTree))
                        {
                            if (to != null) { e.target = to; to.SendEvent(e); }
                            else panel.visualTree.SendEvent(e);
                            received.AddRange(arrival.Events);
                        }
                    }
                    if (label != null) dispatched.Add(label);
                    if (field != null && fieldDetachedAfter == null && field.panel == null) fieldDetachedAfter = label ?? sending;
                }

                // One press is one InputForUI batch: its KeyDowns and the navigation a player's UI input derives from it go
                // to the element focused when it starts (so after a Tab the text editor that moved the focus stops that
                // NavigationMove instead of a second move); the KeyUp, a later batch, to whatever holds the focus then.
                void Down(UitkTextInput.Press p, bool label, bool deriveNavigation)
                {
                    var to = UitkTextInput.Receiver(panel, target);
                    var mods = p.Modifiers | UitkTextInput.FunctionKeyOf(p.Code);
                    foreach (var (code, ch) in UitkTextInput.KeyDowns(p, editorPanel))
                        Send(to, KeyDownEvent.GetPooled(ch, code, mods), !label ? null
                            : code == KeyCode.None ? $"KeyDownEvent (text) '{Printable(ch)}'"
                            : $"KeyDownEvent {code}{(ch != '\0' ? $" '{Printable(ch)}'" : "")}");
                    var implied = UiKeyNames.ImpliedNavigation(p.Code, (p.Modifiers & EventModifiers.Shift) != 0);
                    if (implied != null && deriveNavigation && !editorPanel)
                        Send(to, NavigationMoveEvent.GetPooled((NavigationMoveEvent.Direction)Enum.Parse(typeof(NavigationMoveEvent.Direction), implied), modifiers),
                            label ? $"NavigationMoveEvent {implied} (what InputForUI sends for {p.Code})" : null);
                }

                void Up(UitkTextInput.Press p, bool label)
                {
                    // Text input alone (KeyCode.None) has no key to release.
                    if (p.Code == KeyCode.None) return;
                    Send(UitkTextInput.Receiver(panel, target), KeyUpEvent.GetPooled('\0', p.Code, p.Modifiers | UitkTextInput.FunctionKeyOf(p.Code)), label ? $"KeyUpEvent {p.Code}" : null);
                }

                for (var i = 0; i < presses.Count; i++)
                {
                    sending = $"typeText press {i + 1} of {presses.Count} ('{Printable(presses[i].Character)}')";
                    Down(presses[i], label: false, deriveNavigation: true);
                    Up(presses[i], label: false);
                }
                if (presses.Count > 0)
                    dispatched.Add($"typeText \"{string.Concat(typeText.Select(Printable))}\": {presses.Count} key press(es) — each KeyDown, the character as a text KeyDown (KeyCode.None), KeyUp");

                if (keyPress != null) Down(keyPress.Value, label: true, deriveNavigation: direction == null);
                // An explicit navigate / submit / cancel is no key press: the selected element, else the focused control.
                VisualElement Control() => target ?? panel.focusController?.focusedElement as VisualElement;
                if (direction != null)
                {
                    if (editorPanel) dispatched.Add("NavigationMoveEvent skipped: an Editor panel derives it from KeyDown itself");
                    else Send(Control(), NavigationMoveEvent.GetPooled(direction.Value, modifiers), $"NavigationMoveEvent {direction.Value}");
                }
                if (submit) Send(Control(), NavigationSubmitEvent.GetPooled(modifiers), "NavigationSubmitEvent");
                if (cancel) Send(Control(), NavigationCancelEvent.GetPooled(modifiers), "NavigationCancelEvent");
                if (keyPress != null) Up(keyPress.Value, label: true);

                await PlayerBridge.WaitFrames(settleFrames);
            }
            finally
            {
                log.Dispose();
            }

            var uiAfter = Model();
            var focusedAfter = panel.focusController?.focusedElement as VisualElement;
            var valueAfter = valueOwner != null && valueOwner.panel != null ? ValueOf(valueOwner) : null;
            var snapAfter = Snapshot(uiAfter);
            var observed = UiFingerprint.Diff(snapBefore.Keys, snapAfter.Keys, 10);
            var overlays = OverlayDiff(snapBefore, snapAfter);
            if (overlays != null) observed["overlays"] = overlays;
            var sceneAfter = UnityEngine.SceneManagement.SceneManager.GetActiveScene().path;
            var sceneChanged = sceneAfter != sceneBefore;
            var focusChanged = focusedAfter != focusedAtSend;
            var valueChanged = !UiFieldValue.Same(valueBefore, valueAfter);
            observed["sceneChanged"] = sceneChanged;
            observed["focusChanged"] = focusChanged;
            observed["valueChanged"] = valueChanged;

            // A field that left the panel (its screen closed or was rebuilt) is still read: its own value says whether the keys edited it.
            var fieldDetached = field != null && field.panel == null;
            var fieldAfter = field != null ? UitkTextInput.FieldState.Of(field, editor, panel) : null;
            var fieldValueAfter = field != null ? ValueOf(field) : null;
            var fieldChanged = field != null && !UiFieldValue.Same(fieldValueBefore, fieldValueAfter);
            var textChanged = fieldAfter != null && fieldBefore.Text != fieldAfter.Text;
            // A moved caret / selection is the visible reaction to arrows, Home / End in a field (not in the UI snapshot).
            var selectionChanged = fieldAfter != null && !fieldDetached && (fieldBefore.Cursor != fieldAfter.Cursor || fieldBefore.Select != fieldAfter.Select);
            // Enter / Escape end editing and submit:true starts it again: only the leaf focus moves, the focused control stays the field.
            var editingChanged = fieldAfter != null && fieldBefore.EditorFocused != fieldAfter.EditorFocused;
            if (field != null)
            {
                observed["selectionChanged"] = selectionChanged;
                observed["editingChanged"] = editingChanged;
            }

            string outcome;
            if (edits)
                // Text the value does not follow: a delayed field's waits for Enter or blur (pending); a numeric field's may
                // not parse to a new value ("1.", "2*", or "1.0" for 1) — delivered, value unchanged.
                outcome = received.Count == 0 ? "not_delivered" : fieldChanged ? "applied" : textChanged && fieldBefore.Delayed ? "pending" : "dispatched_unchanged";
            else
                outcome = focusChanged || editingChanged || valueChanged || sceneChanged || selectionChanged || (bool)observed["uiChanged"] ? "observed" : received.Count > 0 ? "dispatched" : "not_delivered";
            // typeText as a single-line field takes it: \n (Enter) and \t (Tab) insert nothing there.
            bool? typedAll = null;
            if (typeText != null && fieldAfter?.Text != null)
            {
                var typed = typeText.Replace("\r", "");
                if (!multiline) typed = typed.Replace("\n", "").Replace("\t", "");
                typedAll = fieldAfter.Text.Contains(typed);
            }
            var result = new Dictionary<string, object>
            {
                { "ok", true },
                { "outcome", outcome },
                { "synthetic", "UI Toolkit events dispatched where a player's real keys go — the innermost focused element (a TextField's text editor), or the selected element when the focus is not inside it: not device input, so they say nothing about a physical keyboard or the project's input module" },
                { "dispatched", dispatched },
                { "received", received.Distinct().Cast<object>().ToList() },
                { "deliveredTo", DeliveredTo(log, uiAfter) },
                { "sentTo", TargetPath(sentTo, ui) },
                { "document", owner.DocumentName },
                { "owner", owner.OwnerKind },
                { "panel", owner.PanelName },
                { "target", target != null ? TargetPath(target, ui) : null },
                { "focusedBefore", TargetPath(focus ? focusedBefore : focusedAtSend, ui) },
                { "focusedLeaf", TargetPath(leafAtSend, ui) },
                { "focusedAfter", TargetPath(focusedAfter, uiAfter) },
                { "observed", observed },
                { "frames", Time.frameCount - startFrame }
            };
            if (key != null) UiKeyNames.DescribeShortcut(key, modifiers, result);
            if (focus) result["focusedAtSend"] = TargetPath(focusedAtSend, ui);
            if (valueOwner != null && (valueBefore != null || valueAfter != null))
                result["value"] = new Dictionary<string, object> { { "element", TargetPath(valueOwner, uiAfter) }, { "before", valueBefore }, { "after", valueAfter } };
            if (field != null)
            {
                var tf = TextFieldJson(field, editor, fieldBefore, fieldAfter, fieldValueBefore, fieldValueAfter, fieldChanged, textChanged, ui);
                if (typedAll != null) tf["typedAll"] = typedAll.Value;
                if (fieldDetached)
                {
                    tf["detached"] = true;
                    tf["detachedAfter"] = fieldDetachedAfter ?? $"the {settleFrames} settle frame(s)";
                }
                result["textField"] = tf;
            }
            if (editorPanel) result["panelContext"] = "Editor";
            if (matchInfo != null) foreach (var kv in matchInfo) result[kv.Key] = kv.Value;
            if (target == null && focusedAtSend == null)
                result["note"] = "Nothing was focused: the events went to the panel root (navigate next/previous focuses the first / last focusable element).";
            // UI Toolkit runs none of a disabled element's handlers for key and navigation events (nor the probes').
            var disabled = field != null ? !fieldBefore.Enabled : sentTo != null && sentTo != panel.visualTree && !sentTo.enabledInHierarchy;
            if (outcome == "dispatched_unchanged")
                result["hint"] = textChanged && !fieldBefore.Delayed
                    ? $"The field's text changed (\"{fieldBefore.Text}\" → \"{fieldAfter.Text}\") but its value did not: the text does not parse to a new value (a numeric field keeps its value while its text reads \"1.\", \"-\" or \"2*\", and \"1.0\" is still 1)."
                    : UnchangedHint(fieldBefore, fieldHeldFocus: leafAtSend == field);
            else if (outcome == "pending")
                result["hint"] = "The field is delayed (isDelayed): its text changed but its value updates on Enter or when it loses focus — send key enter (or Tab away).";
            else if (outcome == "applied" && typedAll == false)
                result["hint"] = "Only part of typeText is in the field's text (typedAll false): maxLength, the characters the field accepts (a numeric field's), game code, or an Enter / Tab in typeText that left the field kept the rest out — compare valueAfter.";
            else if (typeText != null && field == null)
                result["hint"] = "No text field held the focus or was selected, so typeText typed into no field: pass the field's name / element with focus:true.";
            else if (outcome == "dispatched")
                result["hint"] = field != null && fieldBefore.EditorFocused
                    ? $"The keys reached the field's text editor but neither its text, caret, focus nor the visible UI changed within {settleFrames} frame(s)."
                    : $"The events were delivered but neither focus, the value nor the visible UI changed within {settleFrames} frame(s). In player panels next / previous follow the focus order and directions move focus spatially, unless the focused control uses them itself (Slider, ScrollView …).";
            else if (outcome == "not_delivered")
                result["hint"] = disabled
                    ? $"The {(field != null ? "text field" : "element")} is disabled (enabledInHierarchy false): UI Toolkit runs none of a disabled element's handlers for key and navigation events, so nothing reached it — a player cannot type into or operate it either."
                    : "No event reached the element it was sent to (deliveredTo lists where they were sent): a parent stopped propagation, or the element left the panel.";
            return result;
        }

        /// <summary>A text field as player_ui_key reports it: editable, its value before / after, the editor's focus and caret.</summary>
        private static Dictionary<string, object> TextFieldJson(VisualElement field, TextElement editor, UitkTextInput.FieldState before, UitkTextInput.FieldState after,
            object valueBefore, object valueAfter, bool changed, bool textChanged, Ui ui)
        {
            var d = new Dictionary<string, object>
            {
                { "element", TargetPath(field, ui) },
                { "editor", TargetPath(editor, ui) },
                { "editable", before.Editable },
                { "readOnly", before.ReadOnly },
                { "editorFocusedAtSend", before.EditorFocused },
                { "editorFocusedAfter", after?.EditorFocused ?? false },
                { "valueBefore", valueBefore },
                { "valueAfter", valueAfter },
                { "changed", changed }
            };
            if (!before.Enabled) d["enabled"] = false;
            if (before.Delayed) d["delayed"] = true;
            // A delayed field's value waits for Enter / blur, and a numeric field's for text that parses: the text runs ahead.
            if (before.Delayed || textChanged != changed)
            {
                d["textBefore"] = before.Text;
                d["textAfter"] = after?.Text;
            }
            if (before.MaxLength > 0) d["maxLength"] = before.MaxLength;
            if (before.Selection() != null) d["selectionBefore"] = before.Selection();
            if (after?.Selection() != null) d["selectionAfter"] = after.Selection();
            return d;
        }

        /// <summary>Why typing into a field left its value unchanged, most likely first.</summary>
        private static string UnchangedHint(UitkTextInput.FieldState s, bool fieldHeldFocus)
        {
            if (!s.Enabled) return "The text field is disabled: it takes no keys.";
            if (s.ReadOnly) return "The text field is read-only (isReadOnly): its editor ignores typing and editing keys, so the keyboard cannot change its value.";
            if (!s.EditorFocused && fieldHeldFocus)
                return "The TextField itself held the focus but was not being edited (as after Enter or Escape): start editing first — submit:true (what Enter's Submit does), focus:true with the field's name / element, or player_ui_click the field.";
            if (!s.EditorFocused)
                return "The field's text editor did not hold the focus, so the keys reached the field but no editor: pass focus:true, or player_ui_click the field first — as a player clicks or tabs into a field before typing.";
            if (s.MaxLength > 0 && s.Text != null && s.Text.Length >= s.MaxLength) return $"The field is full (maxLength {s.MaxLength}).";
            return "The keys reached the focused text editor but the value did not change: game code may have stopped or reverted them (received / deliveredTo show where they went), or the field rejected the characters (a numeric field accepts only the characters of numbers and expressions).";
        }

        private static string Printable(char c) => c == '\n' ? "\\n" : c == '\t' ? "\\t" : c == '\b' ? "\\b" : c.ToString();

        // ─── player_ui_pointer (hover / drag) ──────────────────────────

        public static object Pointer(Dictionary<string, object> args)
        {
            var action = (PlayerArgs.Str(args, "action", "hover") ?? "hover").ToLowerInvariant();
            if (action != "hover" && action != "drag") throw new PlayerCommandException("INVALID_ARGS", $"Unknown action '{action}': use hover or drag.");
            var button = ButtonIndex(PlayerArgs.Str(args, "button", "left"));
            var steps = PlayerArgs.IntStrict(args, "steps", 10, 1, 120);
            var stepFrames = PlayerArgs.IntStrict(args, "stepFrames", 1, 1, 10);
            var settleFrames = PlayerArgs.IntStrict(args, "settleFrames", 2, 0, 600);
            var space = PlayerArgs.Str(args, "space", "screen");
            if (UitkPointerDispatch.PointerStateMode == UitkPointerDispatch.StateUnavailable)
                return PlayerArgs.Error("POINTER_STATE_UNAVAILABLE", "This Unity version has no hook to update UI Toolkit's pointer state, so synthetic hover / drag events cannot be routed like real input.",
                    "Use player_input mouse_move / mouse_drag (real Input System devices) or player_ui_click.");
            if (action == "drag")
            {
                var frames = steps * stepFrames + settleFrames + 2;
                var fps = Time.smoothDeltaTime > 0 ? 1.0 / Time.smoothDeltaTime : 30.0;
                var timeoutMs = PlayerArgs.Int(args, PlayerArgs.TimeoutKey, 30000, 1000, int.MaxValue);
                var leftMs = PlayerArgs.CallTimeLeftMs(timeoutMs, PlayerBridge.CurrentCall?.ElapsedMs ?? 0);
                var estimateMs = frames * 1000.0 / Math.Max(5.0, fps);
                if (estimateMs + 2000 > leftMs)
                    throw new PlayerCommandException("INVALID_ARGS", FormattableString.Invariant($"steps × stepFrames ({steps}×{stepFrames}) takes about {estimateMs:0} ms at {fps:0} fps, longer than the {leftMs} ms the call has left of its timeoutMs ({timeoutMs}) allows: lower steps / stepFrames or raise timeoutMs."));
            }

            var ui = Model();
            if (ui.Docs.Count == 0) return PlayerArgs.Error("UI_NOT_FOUND", NoPanelMessage(), null, Diagnostics(ui));
            // Any owner on the panel: its Panel, Origin and Scale map the points.
            Doc doc = null;
            Vector2 start;
            VisualElement selected = null;
            var filter = ParseFilter(args);
            if (filter.Any)
            {
                var found = Find(ui, filter, includeHidden: false, includeText: true).Where(x => x.owner.ScreenSpace).ToList();
                if (found.Count == 0)
                    return PlayerArgs.Error("ELEMENT_NOT_FOUND", "No visible screen-space UI Toolkit element matches the selector.", "player_ui_query lists the visible elements with their paths.", Diagnostics(ui));
                var pick = PickFirst(found, args, out var indexError, out _);
                if (pick == null) return indexError;
                (selected, doc) = pick.Value;
                start = selected.worldBound.center;
            }
            else if (PlayerArgs.Has(args, "x") && PlayerArgs.Has(args, "y"))
            {
                if (!PlayerCoords.TryToScreen(PlayerArgs.Dbl(args, "x", 0), PlayerArgs.Dbl(args, "y", 0), space, Screen.width, Screen.height, out var screen, out var err))
                    throw new PlayerCommandException("INVALID_ARGS", err);
                var hit = PickAt(ui, screen);
                if (hit != null)
                {
                    doc = hit.Value.owner;
                    start = hit.Value.panelPoint;
                }
                else
                {
                    doc = ui.Panels.FirstOrDefault(x => x.ScreenSpace);
                    if (doc == null) return PlayerArgs.Error("NOT_SUPPORTED", "No screen-space UI Toolkit panel to point at.", null, Diagnostics(ui));
                    start = PlayerCoords.ScreenToPanel(screen, Screen.height, doc.Origin, doc.Scale);
                }
            }
            else throw new PlayerCommandException("INVALID_ARGS", "Pass element / name / className / text / type (see player_ui_query), or x and y.");

            Vector2 end = start;
            if (action == "drag")
            {
                if (!PlayerArgs.Has(args, "toX") || !PlayerArgs.Has(args, "toY")) throw new PlayerCommandException("INVALID_ARGS", "drag needs toX and toY (same space as x/y: screen, image or viewport).");
                if (!PlayerCoords.TryToScreen(PlayerArgs.Dbl(args, "toX", 0), PlayerArgs.Dbl(args, "toY", 0), space, Screen.width, Screen.height, out var toScreen, out var err2))
                    throw new PlayerCommandException("INVALID_ARGS", err2);
                end = PlayerCoords.ScreenToPanel(toScreen, Screen.height, doc.Origin, doc.Scale);
            }
            return action == "hover" ? HoverAsync(doc, ui, start, selected, settleFrames) : DragAsync(doc, ui, start, end, selected, button, steps, stepFrames, settleFrames);
        }

        private static VisualElement FieldOf(VisualElement e)
        {
            for (var a = e; a != null; a = a.parent) if (IsBaseField(a)) return a;
            return null;
        }

        private static async Task<object> HoverAsync(Doc doc, Ui ui, Vector2 point, VisualElement selected, int settleFrames)
        {
            var panel = doc.Panel;
            var snapBefore = Snapshot(ui);
            var startFrame = Time.frameCount;
            var picked = UitkPointerDispatch.Pick(panel, point);
            var hoveredBefore = picked != null ? UitkPointerDispatch.IsHovered(picked) : null;
            var log = new UitkEventLog(panel, includeMoves: true);
            // The move is routed to the element under the point: what arrived there (PointerMove / PointerEnter).
            var arrival = new UitkArrival(picked);
            try
            {
                UitkPointerDispatch.Move(panel, point, 0, dragging: false);
                await PlayerBridge.WaitFrames(settleFrames);
            }
            finally
            {
                log.Dispose();
                arrival.Dispose();
            }
            var uiAfter = Model();
            var snapAfter = Snapshot(uiAfter);
            var observed = UiFingerprint.Diff(snapBefore.Keys, snapAfter.Keys, 10);
            // A hover tooltip on the panel root is a panel overlay opening.
            var overlays = OverlayDiff(snapBefore, snapAfter);
            if (overlays != null) observed["overlays"] = overlays;
            var hovered = picked != null ? UitkPointerDispatch.IsHovered(picked) : null;
            var received = arrival.Events.Distinct().Cast<object>().ToList();
            var result = new Dictionary<string, object>
            {
                { "ok", true },
                { "action", "hover" },
                // :hover is not part of the UI snapshot, so the element being hovered counts as the observed reaction.
                { "outcome", (bool)observed["uiChanged"] || hovered == true ? "observed" : received.Count > 0 ? "dispatched" : "not_delivered" },
                { "panelPoint", PlayerArgs.Xy(point) },
                { "elementUnderPointer", TargetPath(picked, ui) },
                { "hovered", hovered },
                { "hoveredBefore", hoveredBefore },
                { "received", received },
                { "deliveredTo", DeliveredTo(log, ui) },
                { "observed", observed },
                { "frames", Time.frameCount - startFrame },
                { "pointerState", UitkPointerDispatch.PointerStateMode },
                { "note", "The point is now UI Toolkit's saved pointer position for this panel: :hover stays until the real mouse moves." }
            };
            if (selected != null && picked != null && !IsSelfOrDescendant(picked, selected)) result["coveredBy"] = TargetPath(picked, ui);
            return result;
        }

        private static async Task<object> DragAsync(Doc doc, Ui ui, Vector2 start, Vector2 end, VisualElement selected, int button, int steps, int stepFrames, int settleFrames)
        {
            var panel = doc.Panel;
            var snapBefore = Snapshot(ui);
            var startFrame = Time.frameCount;
            var picked = UitkPointerDispatch.Pick(panel, start);
            if (picked == null)
                return PlayerArgs.Error("ELEMENT_NOT_FOUND", FormattableString.Invariant($"Nothing pickable at the drag start (panel point {start.x:0.#}, {start.y:0.#})."), "Start on a visible element (player_ui_query center / imageRect).", Diagnostics(ui));
            var field = FieldOf(picked);
            var valueBefore = field != null ? ValueOf(field) : null;
            var focusBefore = panel.focusController?.focusedElement as VisualElement;
            var log = new UitkEventLog(panel, includeMoves: true);
            UitkPointerDispatch.DragReport drag;
            try { drag = await UitkPointerDispatch.Drag(panel, picked, start, end, button, steps, stepFrames, PlayerBridge.WaitFrames); }
            finally { log.Dispose(); }
            await PlayerBridge.WaitFrames(settleFrames);

            var uiAfter = Model();
            var valueAfter = field != null && field.panel != null ? ValueOf(field) : null;
            var observed = UiFingerprint.Diff(snapBefore.Keys, Snapshot(uiAfter).Keys, 10);
            var focusAfter = panel.focusController?.focusedElement as VisualElement;
            var valueChanged = field != null && !UiFieldValue.Same(valueBefore, valueAfter);
            observed["valueChanged"] = valueChanged;
            observed["focusChanged"] = focusAfter != focusBefore;
            var captureAfterDown = drag.CaptureAfterDown;
            var result = new Dictionary<string, object>
            {
                { "ok", true },
                { "action", "drag" },
                { "outcome", valueChanged || (bool)observed["uiChanged"] ? "observed" : drag.Received.Contains("PointerDownEvent") ? "dispatched" : "not_delivered" },
                { "start", new Dictionary<string, object> { { "panelPoint", PlayerArgs.Xy(start) }, { "element", TargetPath(picked, ui) } } },
                { "end", new Dictionary<string, object> { { "panelPoint", PlayerArgs.Xy(drag.Last) }, { "elementUnderPointer", TargetPath(UitkPointerDispatch.Pick(panel, drag.Last), uiAfter) } } },
                { "steps", steps },
                { "capture", new Dictionary<string, object>
                    {
                        { "before", TargetPath(drag.CaptureBefore, ui) },
                        { "afterDown", TargetPath(captureAfterDown, ui) },
                        { "released", drag.Released }
                    }
                },
                { "received", drag.Received.Cast<object>().ToList() },
                { "deliveredTo", DeliveredTo(log, ui) },
                { "focusBefore", TargetPath(focusBefore, ui) },
                { "focusAfter", TargetPath(focusAfter, uiAfter) },
                { "observed", observed },
                { "frames", Time.frameCount - startFrame },
                { "pointerState", UitkPointerDispatch.PointerStateMode }
            };
            if (field != null) result["value"] = new Dictionary<string, object> { { "element", TargetPath(field, ui) }, { "before", valueBefore }, { "after", valueAfter } };
            if (selected != null && !IsSelfOrDescendant(picked, selected)) result["coveredBy"] = TargetPath(picked, ui);
            if (drag.Aborted != null)
            {
                result["aborted"] = drag.Aborted;
                result["hint"] = $"The drag stopped early ({drag.Aborted}): no further move was sent, and the PointerUp went to the capturing element or the panel root, not to whatever is under the point.";
            }
            else if (captureAfterDown == null || captureAfterDown == drag.CaptureBefore)
                result["hint"] = "Nothing captured the pointer on PointerDown: the element at the start point has no drag manipulator (aim at the Slider's dragger / tracker from player_ui_query).";
            return result;
        }
#else
        public static bool Available => false;
        internal static string FocusedPath() => PlayerUgui.SelectedPath();
        internal static (string path, IDisposable subscription, Func<object> receipt) ObserveFocusedSubmit()
        {
            var ugui = PlayerUgui.SelectedPath();
            return NoSubmitObservation(ugui, ugui != null ? "ugui_selection" : "ui_toolkit_unavailable");
        }

        private static object NotSupported() => PlayerArgs.Error("NOT_SUPPORTED",
            "UI Toolkit is not available in this build (the com.unity.modules.uielements module is disabled).",
            "Enable the UIElements built-in module in the Package Manager, or expose a project [MCPPlayerCommand].");

        public static object Query(Dictionary<string, object> args) => NotSupported();
        public static object Click(Dictionary<string, object> args) => NotSupported();

        /// <summary>Without UI Toolkit, uGUI still scrolls by gameObject or x/y.</summary>
        public static object Scroll(Dictionary<string, object> args)
        {
            if (!PlayerUgui.Available || !(PlayerArgs.Has(args, "gameObject") || (PlayerArgs.Has(args, "x") && PlayerArgs.Has(args, "y")))) return NotSupported();
            var req = UiScrollRequest.Parse(args);
            var target = PlayerArgs.Str(args, "gameObject");
            if (target != null) return PlayerUgui.ScrollTarget(target, PlayerArgs.Int(args, "index", -1, -1, int.MaxValue), req, null);
            if (!PlayerCoords.TryToScreen(PlayerArgs.Dbl(args, "x", 0), PlayerArgs.Dbl(args, "y", 0), PlayerArgs.Str(args, "space", "screen"), Screen.width, Screen.height, out var screen, out var spaceError))
                throw new PlayerCommandException("INVALID_ARGS", spaceError);
            var ug = PlayerUgui.Probe(screen);
            if (ug.TopHit) return PlayerUgui.ScrollAt(ug, req, "the EventSystem's topmost raycast hit is a uGUI object", null);
            return PlayerArgs.Error("ELEMENT_NOT_FOUND", FormattableString.Invariant($"Nothing to scroll at screen ({screen.x:0.#}, {screen.y:0.#}): {(ug.HasEventSystem ? "the EventSystem raycast hits nothing" : "there is no active EventSystem")}."),
                "Aim inside a ScrollRect (scrollRects), or pass gameObject.", new Dictionary<string, object> { { "scrollRects", PlayerUgui.ScrollRectsOnScreen(20) } });
        }
        public static object Key(Dictionary<string, object> args) => NotSupported();
        public static object Pointer(Dictionary<string, object> args) => NotSupported();
        internal static List<object> PickAtScreen(Vector2 screen) => new List<object>();

        internal sealed class PointerProbe : IDisposable
        {
            public readonly List<object> Entries = new List<object>();
            public PointerProbe(Vector2 injectedScreen) { }
            public void Dispose() { }
        }
#endif
    }
}
