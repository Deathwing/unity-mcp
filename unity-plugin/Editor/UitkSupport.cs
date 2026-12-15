// UitkSupport — UI Toolkit side of ui_interact: picking at a screen point,
// element queries, screen rects, clicks, text entry.
//
// Coordinates: runtime panels live in PANEL space (y down, scaled by the
// PanelSettings scale mode). RuntimePanelUtils.ScreenToPanel maps top-left-
// origin pixels (our `image` space) into it; sampling it at two corners gives
// the exact linear mapping (ScreenCoords.PanelMapping) used to turn
// worldBound rects back into screen/image rects that line up with
// camera_capture source:"screen".
//
// Clicks are PointerMove/Down/Up events built from IMGUI mouse events,
// targeted at the element and marked to update the panel's pointer state
// (Runtime/UitkPointerDispatch.cs: without that they land on the capturing or
// last really hovered element); mode "submit" sends NavigationSubmitEvent
// instead (Button handles it as a click; keyboard/gamepad "press").
//
// Documents: UIDocuments that share one PanelSettings asset share ONE panel,
// so a picked element's document is the one whose rootVisualElement is its
// nearest ancestor (OwnerOf), never just "the first document on that panel".
// Elements under no document root (a dropdown's popup rows, a tooltip on the
// panel root) are panel overlays: found and listed after the documents, with
// paths relative to the panel root whose first segment names the overlay
// root by name or type + first class (its index shifts as documents change).
//
// Selectors and paths use the player bridge's grammar (UnityMCP.Runtime.
// UiSelector): names escape other characters with a backslash, "[i]" is the
// index among the physical parent's children (a ScrollView item among the
// items), and every returned path also
// resolves by exact text.
//
// Panel space: only screen-space panels map screen pixels to panel points.
// A panel rendering into a RenderTexture (PanelSettings.targetTexture) or in
// world space (PanelSettings.renderMode WorldSpace, Unity 6.2+, read by
// reflection) is drawn wherever that texture/quad ends up, so it is never
// picked or hit-tested at a screen point (it would report bogus hits): it is
// listed under skippedPanels with the reason, its elements report no screen
// rect, and screen-coordinate actions on them fail with NOT_SUPPORTED.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

using UnityEngine;
using UnityEngine.UIElements;

namespace UnityMCP
{
    internal static class UitkSupport
    {
        internal sealed class PanelInfo
        {
            public UIDocument Document;
            public IPanel Panel;
            public VisualElement Root;
            public ScreenCoords.PanelMapping Mapping;
            public float SortingOrder;
            public PanelSpace Space;
            /// <summary>Why the panel is not hit-tested at screen points (null for screen-space panels).</summary>
            public string SpaceReason;
            public bool IsScreenSpace => Space == PanelSpace.ScreenSpace;
        }

        internal enum PanelSpace { ScreenSpace, RenderTexture, WorldSpace }

        /// <summary>
        /// Pure: classify a panel from its PanelSettings facts. World space wins
        /// over a target texture; anything else is a screen-space overlay.
        /// </summary>
        internal static PanelSpace ClassifyPanel(bool hasTargetTexture, string renderMode, out string reason)
        {
            if (!string.IsNullOrEmpty(renderMode) && renderMode.IndexOf("world", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                reason = "world-space panel (PanelSettings.renderMode WorldSpace): it is drawn on a quad in the scene, so screen points do not map to it";
                return PanelSpace.WorldSpace;
            }
            if (hasTargetTexture)
            {
                reason = "panel renders into a RenderTexture (PanelSettings.targetTexture): screen points do not map to it";
                return PanelSpace.RenderTexture;
            }
            reason = null;
            return PanelSpace.ScreenSpace;
        }

        private static PropertyInfo s_RenderModeProp;
        private static bool s_RenderModeLooked;

        /// <summary>PanelSettings.renderMode as a string (Unity 6.2+ world-space UI), or null where the property does not exist.</summary>
        internal static string RenderModeOf(PanelSettings ps)
        {
            if (ps == null) return null;
            if (!s_RenderModeLooked)
            {
                s_RenderModeLooked = true;
                try { s_RenderModeProp = typeof(PanelSettings).GetProperty("renderMode", BindingFlags.Public | BindingFlags.Instance); }
                catch { s_RenderModeProp = null; }
            }
            if (s_RenderModeProp == null) return null;
            try { return s_RenderModeProp.GetValue(ps)?.ToString(); }
            catch { return null; }
        }

        internal static PanelSpace ClassifyPanel(PanelSettings ps, out string reason) =>
            ClassifyPanel(ps != null && ps.targetTexture != null, RenderModeOf(ps), out reason);

        private static T[] FindAll<T>() where T : UnityEngine.Object => ScreenGeometry.FindAll<T>();

        /// <summary>Screen-space panels only (the ones screen points map to), highest PanelSettings.sortingOrder first.</summary>
        public static List<PanelInfo> Panels() => AllPanels().Where(p => p.IsScreenSpace).ToList();

        /// <summary>RenderTexture / world-space panels that are not hit-tested at screen points, with the reason.</summary>
        public static List<object> SkippedPanels() => AllPanels().Where(p => !p.IsScreenSpace).Select(p => (object)new Dictionary<string, object>
        {
            { "document", UiHitTester.Lite(p.Document.gameObject) },
            { "panelSpace", p.Space.ToString() },
            { "reason", p.SpaceReason }
        }).ToList();

        /// <summary>Active UIDocuments with a live panel (any panel space): screen-space first, then highest PanelSettings.sortingOrder first (drawn on top).</summary>
        public static List<PanelInfo> AllPanels()
        {
            var size = ScreenGeometry.GetScreenSize(out _);
            var list = new List<PanelInfo>();
            foreach (var doc in FindAll<UIDocument>())
            {
                if (doc == null || !doc.isActiveAndEnabled) continue;
                VisualElement root;
                try { root = doc.rootVisualElement; } catch { continue; }
                if (root == null || root.panel == null) continue;
                var panel = root.panel;
                ScreenCoords.PanelMapping mapping;
                try
                {
                    var a = new Vector2(0, 0);
                    var b = new Vector2(size.x, size.y);
                    mapping = ScreenCoords.PanelMapping.FromSamples(a, RuntimePanelUtils.ScreenToPanel(panel, a), b, RuntimePanelUtils.ScreenToPanel(panel, b));
                }
                catch
                {
                    mapping = new ScreenCoords.PanelMapping { Scale = Vector2.one, Offset = Vector2.zero };
                }
                var space = ClassifyPanel(doc.panelSettings, out var spaceReason);
                list.Add(new PanelInfo
                {
                    Document = doc,
                    Panel = panel,
                    Root = root,
                    Mapping = mapping,
                    SortingOrder = doc.panelSettings != null ? doc.panelSettings.sortingOrder : 0,
                    Space = space,
                    SpaceReason = spaceReason
                });
            }
            return list.OrderBy(p => p.IsScreenSpace ? 0 : 1).ThenByDescending(p => p.SortingOrder).ThenByDescending(p => p.Document.sortingOrder).ToList();
        }

        public static Vector2 ScreenToPanel(PanelInfo p, Vector2 screen, float screenHeight) =>
            p.Mapping.ImageToPanel(new Vector2(screen.x, screenHeight - screen.y));

        public static Rect ScreenRectOf(VisualElement el, PanelInfo p, float screenHeight) =>
            p.Mapping.PanelRectToScreenRect(el.worldBound, screenHeight);

        /// <summary>
        /// The entry of the UIDocument that owns <paramref name="el"/>: the one whose root is the
        /// element's nearest ancestor-or-self (nested documents resolve to the innermost). Null when
        /// the element is under no document root (e.g. a dropdown popup added to the panel root).
        /// </summary>
        public static PanelInfo OwnerOf(VisualElement el, IList<PanelInfo> panels)
        {
            if (el == null || panels == null) return null;
            for (var e = el; e != null; e = e.parent)
                foreach (var p in panels)
                    if (p.Root == e) return p;
            return null;
        }

        /// <summary>A document-less entry for an element outside every document root: paths are relative to the panel's visual tree.</summary>
        internal static PanelInfo PanelRootInfo(PanelInfo p) => new PanelInfo
        {
            Document = null,
            Panel = p.Panel,
            Root = p.Panel.visualTree,
            Mapping = p.Mapping,
            SortingOrder = p.SortingOrder,
            Space = p.Space,
            SpaceReason = p.SpaceReason
        };

        internal static Dictionary<string, object> DocumentLite(PanelInfo p) => p?.Document != null ? UiHitTester.Lite(p.Document.gameObject) : null;

        internal static string DocumentLabel(PanelInfo p) => p?.Document != null ? $"UIDocument {p.Document.name}" : "no UIDocument (panel root)";

        /// <summary>The `document` filter: a UIDocument's GameObject name, or "(panel)" for panel overlays (as the player bridge's player_ui_query).</summary>
        internal static bool InDocument(PanelInfo p, string document) =>
            document == "(panel)" || document == "(overlay)" || document == "(overlays)" ? p?.Document == null : p?.Document != null && p.Document.name == document;

        /// <summary>Deepest pickable element at a screen point per panel (top panel first), with the document that owns it.</summary>
        public static List<(VisualElement el, PanelInfo panel, Vector2 panelPoint)> PickAt(Vector2 screen)
        {
            var size = ScreenGeometry.GetScreenSize(out _);
            var result = new List<(VisualElement, PanelInfo, Vector2)>();
            var panels = Panels();
            var seenPanels = new HashSet<IPanel>();
            foreach (var p in panels)
            {
                if (!seenPanels.Add(p.Panel)) continue;
                var pp = ScreenToPanel(p, screen, size.y);
                VisualElement picked = null;
                try { picked = p.Panel.Pick(pp); } catch { }
                if (picked != null) result.Add((picked, OwnerOf(picked, panels) ?? PanelRootInfo(p), pp));
            }
            return result;
        }

        /// <summary>
        /// The control that handles a click on <paramref name="el"/>: the nearest ancestor-or-self
        /// that is a Button/Toggle/Foldout/field or a focusable, pickable element (a Label inside a
        /// Button resolves to the Button). Null when none up to the panel root.
        /// </summary>
        public static VisualElement ReceiverOf(VisualElement el)
        {
            for (var e = el; e != null; e = e.parent)
            {
                if (e.parent == null) break; // the panel's visual tree root
                if (e is Button || e is Toggle || e is Foldout || IsBaseField(e) || IsMenuItem(e)) return e;
                if (e.focusable && e.pickingMode == PickingMode.Position && !(e is TextElement)) return e;
            }
            return null;
        }

        public static List<VisualElement> PickAll(PanelInfo p, Vector2 panelPoint)
        {
            var list = new List<VisualElement>();
            try
            {
                var m = p.Panel.GetType().GetMethod("PickAll", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
                    new[] { typeof(Vector2), typeof(List<VisualElement>) }, null);
                if (m != null) m.Invoke(p.Panel, new object[] { panelPoint, list });
                else
                {
                    var single = p.Panel.Pick(panelPoint);
                    if (single != null) list.Add(single);
                }
            }
            catch { }
            return list;
        }

        /// <summary>The UI Toolkit facts of a point for the hit-test explanation: what is picked, which control takes the click.</summary>
        internal sealed class PickSummary
        {
            /// <summary>"VisualElement#menu/Button#play/Label[0] (UIDocument HUD)".</summary>
            public string Picked;
            /// <summary>The control that handles it ("VisualElement#menu/Button#play (UIDocument HUD)"), null when none or the picked element itself.</summary>
            public string Receiver;
            public bool ReceiverEnabled = true;
        }

        /// <summary>The top picked element at a screen point (null when nothing is picked).</summary>
        public static PickSummary PickFacts(Vector2 screen)
        {
            try
            {
                var picks = PickAt(screen);
                if (picks.Count == 0) return null;
                var (el, p, _) = picks[0];
                var s = new PickSummary { Picked = $"{PathOf(el, p)} ({DocumentLabel(p)})" };
                var receiver = ReceiverOf(el);
                var control = receiver ?? el;
                s.ReceiverEnabled = control.enabledInHierarchy;
                if (receiver != null && receiver != el) s.Receiver = $"{PathOf(receiver, p)} ({DocumentLabel(p)})";
                return s;
            }
            catch { return null; }
        }

        /// <summary>"Button#play (UIDocument HUD)" for the top picked element, or null.</summary>
        public static string PickBrief(Vector2 screen) => PickFacts(screen)?.Picked;

        public static Dictionary<string, object> PickJson(Vector2 screen)
        {
            var size = ScreenGeometry.GetScreenSize(out _);
            var panels = new List<object>();
            var screenPanels = Panels();
            var seen = new HashSet<IPanel>();
            foreach (var p in screenPanels)
            {
                if (!seen.Add(p.Panel)) continue;
                var pp = ScreenToPanel(p, screen, size.y);
                VisualElement picked = null;
                try { picked = p.Panel.Pick(pp); } catch { }
                var owner = picked != null ? OwnerOf(picked, screenPanels) ?? PanelRootInfo(p) : null;
                var sharing = screenPanels.Where(o => o.Panel == p.Panel).ToList();
                var all = PickAll(p, pp);
                var entry = new Dictionary<string, object>
                {
                    // The picked element's own document; with one document on the panel, that one.
                    { "document", owner != null ? DocumentLite(owner) : sharing.Count == 1 ? DocumentLite(p) : null },
                    { "sortingOrder", (double)p.SortingOrder },
                    { "panelPoint", ScreenCoords.Xy(pp) },
                    { "picked", picked != null ? Describe(picked, owner, size, brief: false, panels: screenPanels) : null },
                    { "pickedAll", all.Take(15).Select(e => (object)Describe(e, OwnerOf(e, screenPanels) ?? PanelRootInfo(p), size, brief: true)).ToList() }
                };
                if (sharing.Count > 1)
                {
                    var ps = p.Document != null ? p.Document.panelSettings : null;
                    entry["sharedPanel"] = $"{sharing.Count} UIDocuments share PanelSettings '{(ps != null ? ps.name : "?")}' (one panel): {string.Join(", ", sharing.Select(o => o.Document.name))}.";
                }
                var receiver = picked != null ? ReceiverOf(picked) : null;
                if (receiver != null && receiver != picked) entry["receiver"] = Describe(receiver, OwnerOf(receiver, screenPanels) ?? owner, size, brief: true);
                panels.Add(entry);
            }
            var skipped = SkippedPanels();
            if (panels.Count == 0 && skipped.Count == 0) return null;
            var d = new Dictionary<string, object> { { "panels", panels } };
            if (skipped.Count > 0) d["skippedPanels"] = skipped;
            return d;
        }

        // ─── Description ───────────────────────────────────────────────

        public static string PathOf(VisualElement el, PanelInfo p) => IsPanelRoot(p) ? OverlayPath(el, p.Root, true) : PathUnder(el, p.Root);

        /// <summary>The document-less entry of a panel overlay (paths from the panel root).</summary>
        private static bool IsPanelRoot(PanelInfo p) => p.Document == null && p.Panel != null && p.Root == p.Panel.visualTree;

        /// <summary>A panel overlay's path under the panel root: the overlay root by name, else type + first class, then the usual segments.</summary>
        private static string OverlayPath(VisualElement el, VisualElement panelRoot, bool escape)
        {
            var segments = new List<string>();
            for (var e = el; e != null && e != panelRoot; e = e.parent)
            {
                var first = e.parent == panelRoot && string.IsNullOrEmpty(e.name) ? e.GetClasses().FirstOrDefault() : null;
                if (first != null) segments.Add(escape ? UnityMCP.Runtime.UiSelector.ClassSegment(e.GetType().Name, new[] { first }) : $"{e.GetType().Name}.{first}");
                else segments.Add(Segment(e, escape));
            }
            segments.Reverse();
            return segments.Count == 0 ? "(root)" : string.Join("/", segments);
        }

        /// <summary>"[i]": the index among the PHYSICAL parent's children (VisualElement.parent is logical: a ScrollView item's IndexOf on an internal part is -1).</summary>
        private static int ChildIndex(VisualElement e)
        {
            var p = e.hierarchy.parent;
            return p != null ? p.hierarchy.IndexOf(e) : 0;
        }

        private static string Segment(VisualElement e, bool escape)
        {
            var type = e.GetType().Name;
            var index = ChildIndex(e);
            if (escape) return UnityMCP.Runtime.UiSelector.Segment(type, e.name, index);
            return !string.IsNullOrEmpty(e.name) ? $"{type}#{e.name}" : $"{type}[{index}]";
        }

        private static string RawPathOf(VisualElement el, PanelInfo p) => IsPanelRoot(p) ? OverlayPath(el, p.Root, false) : PathUnder(el, p.Root, false);

        /// <summary>Children of each panel's root that are no document root and hold none (popups, tooltips), with a panel-root entry, screen-space panels first.</summary>
        internal static List<(VisualElement root, PanelInfo panel)> OverlayRoots(IList<PanelInfo> panels)
        {
            var list = new List<(VisualElement, PanelInfo)>();
            var seen = new HashSet<IPanel>();
            foreach (var p in panels)
            {
                if (!seen.Add(p.Panel)) continue;
                var tree = p.Panel.visualTree;
                var holders = new HashSet<VisualElement>();
                foreach (var d in panels)
                    if (d.Panel == p.Panel)
                        for (var e = d.Root; e != null && e != tree; e = e.parent) holders.Add(e);
                var info = PanelRootInfo(p);
                foreach (var c in tree.hierarchy.Children())
                    if (!holders.Contains(c)) list.Add((c, info));
            }
            return list;
        }

        public static bool IsVisible(VisualElement el)
        {
            for (var e = el; e != null; e = e.parent)
            {
                if (!e.visible) return false;
                var rs = e.resolvedStyle;
                if (rs.display == DisplayStyle.None) return false;
                if (rs.opacity <= 0.001f) return false;
            }
            return true;
        }

        public static bool IsBaseField(VisualElement el)
        {
            for (var t = el.GetType(); t != null && t != typeof(VisualElement); t = t.BaseType)
                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(BaseField<>)) return true;
            return false;
        }

        public static string KindOf(VisualElement el)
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

        public static bool IsInteractableKind(VisualElement el) =>
            el is Button || el is Toggle || el is Foldout || IsBaseField(el) || IsMenuItem(el) || (el.focusable && el.pickingMode == PickingMode.Position && !(el is TextElement));

        /// <summary>
        /// The displayed text. Kept as it always was for compatibility: a TextField's edited string, another
        /// field's label. The edited value of every field is <see cref="ValueOf"/>, its caption <see cref="LabelOf"/>
        /// (the same contract as the player bridge's player_ui_query).
        /// </summary>
        public static string TextOf(VisualElement el)
        {
            if (el is TextField tf) return tf.value;
            // A Button whose caption is a child Label has empty text of its own.
            if (el is TextElement te && (!string.IsNullOrEmpty(te.text) || el.childCount == 0)) return te.text;
            if (el is Foldout fo) return fo.text;
            if (IsBaseField(el)) return LabelOf(el);
            var child = el.Query<TextElement>().Where(t => t != el && !string.IsNullOrEmpty(t.text)).First();
            return child != null ? child.text : el is TextElement self ? self.text : null;
        }

        /// <summary>A field's caption (BaseField.label), null when it has none.</summary>
        public static string LabelOf(VisualElement el)
        {
            if (!IsBaseField(el)) return null;
            try { return el.GetType().GetProperty("label")?.GetValue(el) as string; } catch { return null; }
        }

        /// <summary>The edited value of every field — TextField included — typed by the shared UiFieldValue.</summary>
        public static object ValueOf(VisualElement el)
        {
            if (el is TextField tf) return tf.value;
            if (!IsBaseField(el)) return null;
            try { return UnityMCP.Runtime.UiFieldValue.ToJson(el.GetType().GetProperty("value")?.GetValue(el)); }
            catch { return null; }
        }

        /// <param name="panels">Screen-space panel entries to resolve a blocker's document with (looked up when null and needed).</param>
        public static Dictionary<string, object> Describe(VisualElement el, PanelInfo p, Vector2 screenSize, bool brief, IList<PanelInfo> panels = null)
        {
            var d = new Dictionary<string, object>
            {
                { "source", "uitk" },
                { "kind", KindOf(el) },
                { "type", el.GetType().Name },
                { "name", el.name },
                { "path", PathOf(el, p) }
            };
            var classes = el.GetClasses().ToList();
            if (classes.Count > 0) d["classes"] = classes.Cast<object>().ToList();
            var text = TextOf(el);
            if (text != null) d["text"] = text;
            if (brief) return d;
            d["document"] = DocumentLite(p);
            if (IsBaseField(el))
            {
                // Every field carries `value` (null when unset), so its presence marks an editable control.
                d["value"] = ValueOf(el);
                var label = LabelOf(el);
                if (!string.IsNullOrEmpty(label)) d["label"] = label;
            }
            d["enabled"] = el.enabledInHierarchy;
            // Composite controls (TextField, Slider, …) ignore picking on their root and
            // take input on an inner element, so focusable also counts.
            d["interactable"] = el.enabledInHierarchy && (el.pickingMode == PickingMode.Position || el.focusable);
            d["focusable"] = el.focusable;
            d["pickingMode"] = el.pickingMode.ToString();
            if (!p.IsScreenSpace)
            {
                d["panelSpace"] = p.Space.ToString();
                d["visible"] = IsVisible(el);
                d["screenRectNote"] = $"No screen rect: {p.SpaceReason}.";
                return d;
            }
            var rect = ScreenRectOf(el, p, screenSize.y);
            foreach (var kv in ScreenCoords.DescribeRect(rect, screenSize.x, screenSize.y)) d[kv.Key] = kv.Value;
            foreach (var kv in Occlusion(el, p, screenSize, panels)) d[kv.Key] = kv.Value;
            return d;
        }

        /// <summary>visible / clickableAtCenter / blockedBy (+ blockedByDocument when the blocker belongs to another UIDocument on the same panel).</summary>
        internal static Dictionary<string, object> Occlusion(VisualElement el, PanelInfo p, Vector2 screenSize, IList<PanelInfo> panels = null)
        {
            var d = new Dictionary<string, object>();
            var visible = IsVisible(el) && (!p.IsScreenSpace || ScreenCoords.Intersects(ScreenRectOf(el, p, screenSize.y), screenSize.x, screenSize.y));
            d["visible"] = visible;
            if (!visible || !p.IsScreenSpace) return d;
            // Does a pick at the element's center land on it (or inside it) in its own panel?
            VisualElement picked = null;
            try { picked = p.Panel.Pick(el.worldBound.center); } catch { }
            var hit = false;
            for (var e = picked; e != null; e = e.parent) if (e == el) { hit = true; break; }
            d["clickableAtCenter"] = hit && el.enabledInHierarchy;
            if (!hit && picked != null)
            {
                // The blocker may live in another document sharing this panel (a loading screen over a menu).
                var owner = OwnerOf(picked, panels ?? Panels()) ?? PanelRootInfo(p);
                d["blockedBy"] = PathOf(picked, owner);
                if (owner.Document != p.Document) d["blockedByDocument"] = DocumentLabel(owner);
            }
            return d;
        }

        // ─── Queries ───────────────────────────────────────────────────

        /// <summary>
        /// Parse a simple selector: "Type", "#name", ".class", combinations
        /// ("Button#play.primary"), or a '/'-separated path of those (as
        /// returned in `path`, where "Type[i]" picks the i-th child).
        /// Other characters in names are backslash-escaped ("#tile\.mossy_rock").
        /// Same grammar as the player bridge (UnityMCP.Runtime.UiSelector).
        /// </summary>
        public static bool TryParseSelector(string selector, out List<(string type, string name, List<string> classes, int? index)> segments, out string error)
        {
            segments = new List<(string, string, List<string>, int?)>();
            if (!UnityMCP.Runtime.UiSelector.TryParse(selector, out var parsed, out error)) return false;
            foreach (var seg in parsed) segments.Add((seg.Type, seg.Name, seg.Classes, seg.Index));
            return segments.Count > 0;
        }

        private static bool Matches(VisualElement e, (string type, string name, List<string> classes, int? index) seg)
        {
            if (seg.type != null && !TypeMatches(e.GetType(), seg.type)) return false;
            if (seg.name != null && e.name != seg.name) return false;
            foreach (var c in seg.classes) if (!e.ClassListContains(c)) return false;
            if (seg.index.HasValue && (e.hierarchy.parent == null || ChildIndex(e) != seg.index.Value)) return false;
            return true;
        }

        private static bool TypeMatches(Type t, string name)
        {
            for (; t != null && t != typeof(object); t = t.BaseType)
                if (string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Every element of every document (its root included; nested documents under their own), then each panel's overlays.</summary>
        private static List<(VisualElement el, PanelInfo panel)> AllElements(IList<PanelInfo> panels)
        {
            var list = new List<(VisualElement, PanelInfo)>();
            foreach (var p in panels)
            {
                var all = new List<VisualElement>();
                p.Root.Query<VisualElement>().ForEach(all.Add);
                // A nested (parentUI) document's elements are reported under that document only.
                foreach (var e in all)
                    if (OwnerOf(e, panels) == p) list.Add((e, p));
            }
            foreach (var (root, info) in OverlayRoots(panels))
            {
                var all = new List<VisualElement>();
                root.Query<VisualElement>().ForEach(all.Add);
                foreach (var e in all)
                    if (OwnerOf(e, panels) == null) list.Add((e, info));
            }
            return list;
        }

        /// <summary>All elements matching a selector (last segment matches the element; earlier ones its ancestors, in order), panel overlays included.</summary>
        public static List<(VisualElement el, PanelInfo panel)> Find(string selector, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(selector)) { error = "Empty element selector."; return new List<(VisualElement, PanelInfo)>(); }
            // Every panel (screen-space first): set_text / event clicks work in panel space on
            // RenderTexture and world-space panels too; screen-coordinate actions check IsScreenSpace.
            var all = AllElements(AllPanels());
            // A returned path resolves by its exact text, whatever characters the names hold.
            var exact = all.Where(x => PathOf(x.el, x.panel) == selector || RawPathOf(x.el, x.panel) == selector).ToList();
            if (exact.Count > 0) return exact;
            var found = new List<(VisualElement, PanelInfo)>();
            if (!TryParseSelector(selector, out var segs, out error)) return found;
            foreach (var (e, p) in all)
            {
                if (!Matches(e, segs[segs.Count - 1])) continue;
                // Remaining segments must match ancestors in order (descendant semantics).
                var si = segs.Count - 2;
                for (var anc = e.parent; anc != null && si >= 0; anc = anc.parent)
                    if (Matches(anc, segs[si])) si--;
                if (si < 0) found.Add((e, p));
            }
            return found;
        }

        /// <summary>
        /// Elements under <paramref name="root"/> (excluded) matching a selector,
        /// in tree order, with the same descendant semantics as <see cref="Find"/>
        /// but confined to one tree (a UIDocument root or an instantiated UXML).
        /// </summary>
        public static List<VisualElement> FindIn(VisualElement root, string selector, out string error)
        {
            var found = new List<VisualElement>();
            var all = new List<VisualElement>();
            root.Query<VisualElement>().ForEach(all.Add);
            error = null;
            if (!string.IsNullOrWhiteSpace(selector))
            {
                var exact = all.Where(e => e != root && (PathUnder(e, root) == selector || PathUnder(e, root, false) == selector)).ToList();
                if (exact.Count > 0) return exact;
            }
            if (!TryParseSelector(selector, out var segs, out error)) return found;
            foreach (var e in all)
            {
                if (e == root || !Matches(e, segs[segs.Count - 1])) continue;
                var si = segs.Count - 2;
                for (var anc = e.parent; anc != null && anc != root && si >= 0; anc = anc.parent)
                    if (Matches(anc, segs[si])) si--;
                if (si < 0) found.Add(e);
            }
            return found;
        }

        /// <summary>
        /// "VisualElement#menu/Button#play" (or "Type[i]" for unnamed, i = index among the parent's hierarchy
        /// children) of <paramref name="el"/> relative to <paramref name="root"/>; "(root)" for the root itself.
        /// Names are escaped (<paramref name="escape"/>) so the path parses back as a selector.
        /// </summary>
        public static string PathUnder(VisualElement el, VisualElement root, bool escape = true)
        {
            var segments = new List<string>();
            for (var e = el; e != null && e != root; e = e.parent) segments.Add(Segment(e, escape));
            segments.Reverse();
            return segments.Count == 0 ? "(root)" : string.Join("/", segments);
        }

        public static IEnumerable<(VisualElement el, PanelInfo panel)> Interactables(bool includeText)
        {
            var panels = Panels();
            foreach (var (e, p) in AllElements(panels))
            {
                // A Button's inner TextElement / a field's input sub-element are reported through their owner.
                if (e == p.Root || IsInsideControl(e, p.Root)) continue;
                if (IsInteractableKind(e) || (includeText && e is TextElement && !string.IsNullOrEmpty(((TextElement)e).text)))
                    yield return (e, p);
            }
        }

        /// <summary>A GenericDropdownMenu row: a plain VisualElement, listed as a control (kind menuItem).</summary>
        public static bool IsMenuItem(VisualElement el) => el.ClassListContains(GenericDropdownMenu.itemUssClassName);

        private static bool IsInsideControl(VisualElement e, VisualElement root)
        {
            for (var a = e.parent; a != null && a != root; a = a.parent)
                if (a is Button || a is Toggle || a is Foldout || IsBaseField(a) || IsMenuItem(a)) return true;
            return false;
        }

        // ─── Actions ───────────────────────────────────────────────────

        private static Event MouseEvent(EventType type, Vector2 panelPoint, int button, int clickCount) =>
            new Event { type = type, mousePosition = panelPoint, button = button, clickCount = clickCount, modifiers = EventModifiers.None };

        /// <summary>Pointer down/up (mode "pointer") or NavigationSubmitEvent (mode "submit") on <paramref name="el"/>.</summary>
        public static Dictionary<string, object> Click(VisualElement el, PanelInfo p, Vector2 panelPoint, int button, int clickCount, string mode)
        {
            var sent = new List<object>();
            if (mode == "submit")
            {
                // Navigation events go to the FOCUSED element, not the event target:
                // without focusing first, the submit lands on whatever was clicked last.
                if (el.focusable) el.Focus();
                using (var submit = NavigationSubmitEvent.GetPooled())
                {
                    el.SendEvent(submit);
                }
                sent.Add("NavigationSubmitEvent");
            }
            else
            {
#if UNITY_MCP_HAS_UITK
                var r = UnityMCP.Runtime.UitkPointerDispatch.Click(el, panelPoint, button, clickCount);
                foreach (var s in r.Sent) sent.Add(s);
                var res = new Dictionary<string, object>
                {
                    { "eventsSent", sent },
                    { "panelPoint", ScreenCoords.Xy(panelPoint) },
                    { "enabled", el.enabledInHierarchy },
                    { "pointerState", r.PointerState }
                };
                if (r.CaptureBefore != null) res["pointerCaptureBefore"] = PathUnder(r.CaptureBefore, p?.Root);
                if (r.Covered && r.Picked != null)
                    res["coveredBy"] = PathUnder(r.Picked, OwnerOf(r.Picked, AllPanels())?.Root ?? p?.Root);
                if (r.PointerState == UnityMCP.Runtime.UitkPointerDispatch.StateUnavailable)
                    res["pointerStateNote"] = "This Unity version has no hook to update UI Toolkit's pointer state: the events reach the element, but a Button only fires when the real pointer is over it. Use mode \"submit\".";
                return res;
#else
                for (var c = 1; c <= Math.Max(1, clickCount); c++)
                {
                    using (var move = PointerMoveEvent.GetPooled(MouseEvent(EventType.MouseMove, panelPoint, button, 0))) { move.target = el; el.SendEvent(move); }
                    using (var down = PointerDownEvent.GetPooled(MouseEvent(EventType.MouseDown, panelPoint, button, c))) { down.target = el; el.SendEvent(down); }
                    using (var up = PointerUpEvent.GetPooled(MouseEvent(EventType.MouseUp, panelPoint, button, c))) { up.target = el; el.SendEvent(up); }
                    sent.Add($"PointerDown/PointerUp #{c}");
                }
#endif
            }
            return new Dictionary<string, object>
            {
                { "eventsSent", sent },
                { "panelPoint", ScreenCoords.Xy(panelPoint) },
                { "enabled", el.enabledInHierarchy }
            };
        }

        public static bool SetText(VisualElement el, string text, out string how, out string error)
        {
            how = null;
            error = null;
            if (el is TextField tf) { tf.value = text; how = "TextField.value"; return true; }
            if (el is INotifyValueChanged<string> n) { n.value = text; how = el.GetType().Name + ".value"; return true; }
            var inner = el.Q<TextField>();
            if (inner != null) { inner.value = text; how = "TextField.value (child)"; return true; }
            error = $"{el.GetType().Name} has no string value to set (expected a TextField or another INotifyValueChanged<string>).";
            return false;
        }

        public static void Submit(VisualElement el)
        {
            // Focus first: navigation/keyboard events are routed to the focused
            // element, so a previously clicked Button would otherwise receive them.
            if (el.focusable) el.Focus();
            using (var submit = NavigationSubmitEvent.GetPooled())
            {
                el.SendEvent(submit);
            }
            using (var kd = KeyDownEvent.GetPooled('\n', KeyCode.Return, EventModifiers.None))
            {
                el.SendEvent(kd);
            }
        }
    }
}

#endif
