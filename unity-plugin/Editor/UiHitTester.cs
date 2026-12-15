// UiHitTester — uGUI side of ui_interact: raycast a screen point the way the
// EventSystem does, say who would RECEIVE the click and why, dispatch clicks
// through ExecuteEvents, and enumerate interactable elements.
//
// Raycasting: in play mode with an enabled EventSystem we call
// EventSystem.RaycastAll — literally what the input module does (uGUI
// GraphicRaycasters, PhysicsRaycaster/Physics2DRaycaster, and UI Toolkit's
// PanelRaycaster all take part, sorted by the EventSystem's comparer).
// Otherwise (edit mode / no EventSystem) every enabled BaseRaycaster is asked
// directly and the results are sorted with the same comparer (read by
// reflection, with a faithful fallback), so the answer still matches what
// play mode would do.
//
// Receiver: like the input modules — the first hit's nearest ancestor-or-self
// handling IPointerDownHandler / IPointerClickHandler; a Selectable receiver
// is checked for IsInteractable() (its own flag and parent CanvasGroups).
//
// Compiled with UNITY_MCP_HAS_UGUI (com.unity.ugui present); the facade
// methods return null / NOT_SUPPORTED without it.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using UnityEngine;

#if UNITY_MCP_HAS_UGUI
using UnityEngine.EventSystems;
using UnityEngine.UI;
#endif

namespace UnityMCP
{
    internal static class UiHitTester
    {
        public static bool Available
        {
            get
            {
#if UNITY_MCP_HAS_UGUI
                return true;
#else
                return false;
#endif
            }
        }

        /// <summary>Compact "what is under this point" for simulate_input results (null when nothing is there).</summary>
        public static Dictionary<string, object> BriefAt(Vector2 screen)
        {
#if UNITY_MCP_HAS_UGUI
            var r = Test(screen, null, includeIgnored: false, includeUitk: true);
            var f = r.Facts;
            if (f.Hits.Count == 0 && f.UitkPicked == null)
                return r.EventSystem != null ? new Dictionary<string, object> { { "topHit", null }, { "verdict", UiHitExplainer.Verdict(f) } } : null;
            var d = new Dictionary<string, object>
            {
                { "topHit", f.Hits.Count > 0 ? f.Hits[0].Path : null },
                { "receiver", f.ClickReceiver ?? f.DownReceiver },
                { "verdict", UiHitExplainer.Verdict(f) }
            };
            if (f.UitkPicked != null) d["uiToolkit"] = f.UitkReceiver ?? f.UitkPicked;
            if (f.ReceiverInteractable.HasValue) d["interactable"] = f.ReceiverInteractable.Value;
            if (!string.IsNullOrEmpty(f.InputModuleProblem)) d["inputModuleProblem"] = f.InputModuleProblem;
            return d;
#else
            var f = new UiHitFacts { HasEventSystem = false, EventSystemEnabled = false };
            ApplyUitk(f, UitkSupport.PickFacts(screen));
            if (f.UitkPicked == null) return null;
            return new Dictionary<string, object> { { "uiToolkit", f.UitkReceiver ?? f.UitkPicked }, { "verdict", UiHitExplainer.Verdict(f) } };
#endif
        }

        /// <summary>
        /// A screen point inside <paramref name="go"/>'s on-screen rect where a
        /// click actually reaches it (center first, then a 5×3 grid over the
        /// visible part) — so aiming at a half-covered button hits its
        /// uncovered half like a player would. False without uGUI, for
        /// non-RectTransform objects, or when every sample is blocked.
        /// </summary>
        public static bool TryReceivingPoint(GameObject go, out Vector2 point, out bool centerBlocked)
        {
            point = default;
            centerBlocked = false;
#if UNITY_MCP_HAS_UGUI
            if (go == null || !(go.transform is RectTransform)) return false;
            if (!ScreenGeometry.TryGetScreenRect(go, null, out var rect, out _, out _) || rect.width <= 0 || rect.height <= 0) return false;
            var size = ScreenGeometry.GetScreenSize(out _);
            var visible = ScreenCoords.ClipToScreen(rect, size.x, size.y);
            if (visible.width <= 0 || visible.height <= 0) return false;
            var first = true;
            foreach (var f in SampleFractions)
            {
                var p = new Vector2(visible.xMin + visible.width * f.x, visible.yMin + visible.height * f.y);
                var t = Test(p, go, includeIgnored: false, includeUitk: false);
                if (UiHitExplainer.TargetReceives(t.Facts))
                {
                    point = p;
                    return true;
                }
                if (first) centerBlocked = true;
                first = false;
            }
#endif
            return false;
        }

        private static readonly Vector2[] SampleFractions =
        {
            new Vector2(0.5f, 0.5f),
            new Vector2(0.75f, 0.5f), new Vector2(0.25f, 0.5f), new Vector2(0.9f, 0.5f), new Vector2(0.1f, 0.5f),
            new Vector2(0.5f, 0.8f), new Vector2(0.5f, 0.2f),
            new Vector2(0.75f, 0.8f), new Vector2(0.25f, 0.8f), new Vector2(0.75f, 0.2f), new Vector2(0.25f, 0.2f),
            new Vector2(0.9f, 0.8f), new Vector2(0.1f, 0.8f), new Vector2(0.9f, 0.2f), new Vector2(0.1f, 0.2f)
        };

        internal static string PathOf(GameObject go) => go == null ? null : ObjectRefResolver.HierarchyPath(go);

        /// <summary>Version-safe object id (EntityId on 6000.5+, InstanceID before) — identity for hit comparisons; null for null.</summary>
        internal static string IdOf(GameObject go) => go == null ? null : ToolRegistry.GetObjectId(go);

        /// <summary>Ids of <paramref name="go"/>'s ancestors, parent first.</summary>
        internal static List<string> AncestorIdsOf(GameObject go)
        {
            var ids = new List<string>();
            if (go == null) return ids;
            for (var t = go.transform.parent; t != null; t = t.parent) ids.Add(ToolRegistry.GetObjectId(t.gameObject));
            return ids;
        }

        internal static Dictionary<string, object> Lite(GameObject go) => go == null ? null : new Dictionary<string, object>
        {
            { "name", go.name },
            { "hierarchyPath", PathOf(go) },
            { "instanceId", ToolRegistry.GetObjectId(go) }
        };

        /// <summary>Copy the UI Toolkit pick at the point (panel.Pick) into the facts the verdict is built from.</summary>
        internal static void ApplyUitk(UiHitFacts f, UitkSupport.PickSummary pick)
        {
            if (pick == null) return;
            f.UitkPicked = pick.Picked;
            f.UitkReceiver = pick.Receiver;
            f.UitkReceiverEnabled = pick.ReceiverEnabled;
        }

#if UNITY_MCP_HAS_UGUI
        internal sealed class HitTestResult
        {
            public UiHitFacts Facts = new UiHitFacts();
            public List<RaycastResult> Raw = new List<RaycastResult>();
            public EventSystem EventSystem;
            public BaseInputModule Module;
            public GameObject ClickReceiver;
            public GameObject DownReceiver;
            public string Method;
            public Vector2 Screen;
        }

        public static EventSystem FindEventSystem()
        {
            var es = EventSystem.current;
            if (es != null) return es;
            return ScreenGeometry.FindAll<EventSystem>(includeInactive: true).FirstOrDefault();
        }

        private static T[] FindAll<T>() where T : UnityEngine.Object => ScreenGeometry.FindAll<T>();

        // ─── Raycasting ────────────────────────────────────────────────

        private static Comparison<RaycastResult> s_Comparer;

        internal static Comparison<RaycastResult> Comparer
        {
            get
            {
                if (s_Comparer != null) return s_Comparer;
                try
                {
                    var f = typeof(EventSystem).GetField("s_RaycastComparer", BindingFlags.NonPublic | BindingFlags.Static);
                    s_Comparer = f?.GetValue(null) as Comparison<RaycastResult>;
                }
                catch { }
                return s_Comparer ?? (s_Comparer = FallbackCompare);
            }
        }

        /// <summary>Replica of EventSystem.RaycastComparer for UGUI versions where the field is not reachable.</summary>
        internal static int FallbackCompare(RaycastResult lhs, RaycastResult rhs)
        {
            if (lhs.module != rhs.module)
            {
                var lc = lhs.module != null ? lhs.module.eventCamera : null;
                var rc = rhs.module != null ? rhs.module.eventCamera : null;
                if (lc != null && rc != null && lc.depth != rc.depth) return lc.depth < rc.depth ? 1 : -1;
                if (lhs.module != null && rhs.module != null)
                {
                    if (lhs.module.sortOrderPriority != rhs.module.sortOrderPriority) return rhs.module.sortOrderPriority.CompareTo(lhs.module.sortOrderPriority);
                    if (lhs.module.renderOrderPriority != rhs.module.renderOrderPriority) return rhs.module.renderOrderPriority.CompareTo(lhs.module.renderOrderPriority);
                }
            }
            if (lhs.sortingLayer != rhs.sortingLayer)
                return SortingLayer.GetLayerValueFromID(rhs.sortingLayer).CompareTo(SortingLayer.GetLayerValueFromID(lhs.sortingLayer));
            if (lhs.sortingOrder != rhs.sortingOrder) return rhs.sortingOrder.CompareTo(lhs.sortingOrder);
            if (lhs.depth != rhs.depth && lhs.module != null && rhs.module != null && lhs.module.rootRaycaster == rhs.module.rootRaycaster) return rhs.depth.CompareTo(lhs.depth);
            if (lhs.distance != rhs.distance) return lhs.distance.CompareTo(rhs.distance);
            return lhs.index.CompareTo(rhs.index);
        }

        public static List<RaycastResult> Raycast(Vector2 screen, EventSystem es, out string method)
        {
            var ped = new PointerEventData(es) { position = screen };
            var results = new List<RaycastResult>();
            if (es != null && es.isActiveAndEnabled && Application.isPlaying)
            {
                es.RaycastAll(ped, results);
                method = "EventSystem.RaycastAll";
                return results;
            }
            foreach (var r in FindAll<BaseRaycaster>())
            {
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                try { r.Raycast(ped, results); }
                catch { /* a raycaster that needs play mode / a camera */ }
            }
            results.Sort(Comparer);
            method = "manual (every enabled BaseRaycaster, EventSystem order)";
            return results;
        }

        // ─── Facts ─────────────────────────────────────────────────────

        public static HitTestResult Test(Vector2 screen, GameObject target, bool includeIgnored = true, bool includeUitk = true)
        {
            var r = new HitTestResult { Screen = screen };
            var f = r.Facts;
            var size = ScreenGeometry.GetScreenSize(out _);
            f.PointOnScreen = ScreenCoords.IsOnScreen(screen, size.x, size.y);
            f.ScreenSize = $"{size.x:F0}x{size.y:F0}";

            var es = FindEventSystem();
            r.EventSystem = es;
            f.HasEventSystem = es != null;
            f.EventSystemEnabled = es != null && es.isActiveAndEnabled;
            r.Module = es != null ? (es.currentInputModule != null ? es.currentInputModule : es.GetComponent<BaseInputModule>()) : null;
            f.InputModule = r.Module != null ? r.Module.GetType().Name : null;
            f.InputModuleProblem = ModuleProblem(es, r.Module);

            r.Raw = Raycast(screen, es, out var method);
            r.Method = method;
            foreach (var hit in r.Raw)
            {
                if (hit.gameObject == null) continue;
                var clickHandler = ExecuteEvents.GetEventHandler<IPointerClickHandler>(hit.gameObject);
                var downHandler = ExecuteEvents.GetEventHandler<IPointerDownHandler>(hit.gameObject);
                f.Hits.Add(new UiHitEntry
                {
                    Path = PathOf(hit.gameObject),
                    Id = IdOf(hit.gameObject),
                    AncestorIds = AncestorIdsOf(hit.gameObject),
                    Raycaster = hit.module != null ? hit.module.GetType().Name : "?",
                    SortingOrder = hit.sortingOrder,
                    Depth = hit.depth,
                    ClickHandlerPath = PathOf(clickHandler),
                    ClickHandlerId = IdOf(clickHandler),
                    DownHandlerPath = PathOf(downHandler),
                    DownHandlerId = IdOf(downHandler),
                    IsUiToolkit = hit.module != null && hit.module.GetType().Name == "PanelRaycaster"
                });
            }

            var first = r.Raw.FirstOrDefault(h => h.gameObject != null);
            if (first.gameObject != null)
            {
                r.ClickReceiver = ExecuteEvents.GetEventHandler<IPointerClickHandler>(first.gameObject);
                r.DownReceiver = ExecuteEvents.GetEventHandler<IPointerDownHandler>(first.gameObject);
                f.ClickReceiver = PathOf(r.ClickReceiver);
                f.ClickReceiverId = IdOf(r.ClickReceiver);
                f.DownReceiver = PathOf(r.DownReceiver);
                f.DownReceiverId = IdOf(r.DownReceiver);
                var receiver = r.ClickReceiver != null ? r.ClickReceiver : r.DownReceiver;
                var sel = receiver != null ? receiver.GetComponent<Selectable>() : null;
                if (sel != null)
                {
                    f.ReceiverSelectableType = sel.GetType().Name;
                    f.ReceiverInteractable = sel.IsInteractable() && sel.isActiveAndEnabled;
                    if (f.ReceiverInteractable == false) f.NotInteractableReason = NotInteractableReason(sel);
                }
            }

            if (includeIgnored)
            {
                var hitSet = new HashSet<GameObject>(r.Raw.Where(h => h.gameObject != null).Select(h => h.gameObject));
                foreach (var line in IgnoredGraphicsAt(screen, hitSet, 12)) f.IgnoredUnderPoint.Add(line);
            }

            if (target != null)
            {
                f.Target = PathOf(target);
                f.TargetId = IdOf(target);
                f.TargetAncestorIds = AncestorIdsOf(target);
                if (!UiHitExplainer.TargetReceives(f) && UiHitExplainer.IndexOfTarget(f) < 0)
                    f.TargetNotHitReason = WhyNotHit(target, screen);
            }

            if (includeUitk || (f.Hits.Count > 0 && f.Hits[0].IsUiToolkit))
                ApplyUitk(f, UitkSupport.PickFacts(screen));
            return r;
        }

        internal static string ModuleProblem(EventSystem es, BaseInputModule module)
        {
            if (es == null) return null;
            if (module == null) return "The EventSystem has no input module, so nothing feeds it pointer events (add InputSystemUIInputModule).";
            var type = module.GetType().Name;
            if (type == "StandaloneInputModule" || type == "TouchInputModule")
            {
                return InputHandlingInfo.LegacyInputEnabled
                    ? $"The EventSystem uses {type}, which reads the legacy UnityEngine.Input: simulate_input mouse/touch never reaches uGUI here — use ui_interact click (direct dispatch) or replace it with InputSystemUIInputModule."
                    : $"The EventSystem uses {type}, but the legacy Input Manager is disabled (Active Input Handling = Input System): uGUI receives no pointer input at all — replace it with InputSystemUIInputModule.";
            }
            if (!module.isActiveAndEnabled) return $"The EventSystem's {type} is disabled.";
            return null;
        }

        internal static string NotInteractableReason(Selectable sel)
        {
            if (!sel.interactable) return $"{sel.GetType().Name}.interactable is false";
            var t = sel.transform;
            while (t != null)
            {
                foreach (var cg in t.GetComponents<CanvasGroup>())
                {
                    if (!cg.enabled) continue;
                    if (!cg.interactable) return $"CanvasGroup on {PathOf(t.gameObject)} has interactable=false";
                    if (cg.ignoreParentGroups) return sel.isActiveAndEnabled ? "Selectable.IsInteractable() is false" : "the component is disabled";
                }
                t = t.parent;
            }
            if (!sel.isActiveAndEnabled) return "the component is disabled";
            return "Selectable.IsInteractable() is false";
        }

        /// <summary>The CanvasGroup that makes <paramref name="t"/> non-raycastable (blocksRaycasts=false), or null.</summary>
        internal static CanvasGroup BlockingGroup(Transform t)
        {
            while (t != null)
            {
                foreach (var cg in t.GetComponents<CanvasGroup>())
                {
                    if (!cg.enabled) continue;
                    if (!cg.blocksRaycasts) return cg;
                    if (cg.ignoreParentGroups) return null;
                }
                t = t.parent;
            }
            return null;
        }

        internal static float EffectiveAlpha(Transform t)
        {
            var a = 1f;
            while (t != null)
            {
                var stop = false;
                foreach (var cg in t.GetComponents<CanvasGroup>())
                {
                    if (!cg.enabled) continue;
                    a *= cg.alpha;
                    if (cg.ignoreParentGroups) stop = true;
                }
                if (stop) break;
                t = t.parent;
            }
            return a;
        }

        private static Camera CanvasCamera(Canvas c)
        {
            if (c == null) return null;
            var root = c.rootCanvas != null ? c.rootCanvas : c;
            return root.renderMode == RenderMode.ScreenSpaceOverlay ? null : (root.worldCamera != null ? root.worldCamera : Camera.main);
        }

        /// <summary>Why a Graphic is not raycast-hit although the point may be inside it.</summary>
        internal static string GraphicIgnoreReason(Graphic g)
        {
            if (!g.enabled) return "its Graphic is disabled";
            if (!g.raycastTarget) return "raycastTarget is off";
            var cg = BlockingGroup(g.transform);
            if (cg != null) return $"CanvasGroup on {PathOf(cg.gameObject)} has blocksRaycasts=false";
            var canvas = g.canvas;
            if (canvas == null) return "it is not under a Canvas";
            var raycaster = canvas.GetComponent<GraphicRaycaster>();
            if (raycaster == null || !raycaster.enabled) return $"its Canvas '{canvas.name}' has no enabled GraphicRaycaster";
            if (g.canvasRenderer != null && g.canvasRenderer.cull) return "it is culled (clipped away by a RectMask2D)";
            if (g.depth == -1) return "its Canvas has not drawn it (depth -1)";
            if (g is Image img && img.alphaHitTestMinimumThreshold > 0) return $"Image.alphaHitTestMinimumThreshold {img.alphaHitTestMinimumThreshold} rejects this pixel";
            return "rejected by Graphic.Raycast (a Mask, ICanvasRaycastFilter or raycastPadding excludes this point)";
        }

        internal static IEnumerable<string> IgnoredGraphicsAt(Vector2 screen, HashSet<GameObject> hitSet, int max)
        {
            var n = 0;
            foreach (var g in FindAll<Graphic>())
            {
                if (n >= max) yield break;
                if (g == null || !g.gameObject.activeInHierarchy || hitSet.Contains(g.gameObject) || g.canvas == null) continue;
                bool inside;
                try { inside = RectTransformUtility.RectangleContainsScreenPoint(g.rectTransform, screen, CanvasCamera(g.canvas)); }
                catch { continue; }
                if (!inside) continue;
                n++;
                yield return $"{PathOf(g.gameObject)} [{g.GetType().Name}]: {GraphicIgnoreReason(g)}";
            }
        }

        internal static string WhyNotHit(GameObject target, Vector2 screen)
        {
            if (!target.activeInHierarchy) return "it is inactive (activeInHierarchy false)";
            if (ScreenGeometry.TryGetScreenRect(target, null, out var rect, out _, out _) && rect.width > 0 && !rect.Contains(screen))
            {
                var size = ScreenGeometry.GetScreenSize(out _);
                var img = ScreenCoords.ScreenRectToImageRect(rect, size.y);
                return $"the point is outside its screen rect (image x {img.xMin:F0}–{img.xMax:F0}, y {img.yMin:F0}–{img.yMax:F0})";
            }
            var g = target.GetComponent<Graphic>();
            if (g != null) return GraphicIgnoreReason(g);
            if (target.GetComponent<Collider>() != null) return "its Collider is not hit (no PhysicsRaycaster on the camera, or something closer blocks it)";
            return "it has no Graphic or Collider of its own to be hit (only its children can be)";
        }

        // ─── JSON shaping ──────────────────────────────────────────────

        public static Dictionary<string, object> ToJson(HitTestResult r, int maxHits = 25)
        {
            var hits = new List<object>();
            var i = 0;
            foreach (var hit in r.Raw)
            {
                if (hit.gameObject == null) continue;
                if (i >= maxHits) break;
                var go = hit.gameObject;
                var graphic = go.GetComponent<Graphic>();
                var entry = new Dictionary<string, object>
                {
                    { "index", (long)i },
                    { "gameObject", Lite(go) },
                    { "component", graphic != null ? graphic.GetType().Name : (go.GetComponent<Collider>() != null ? go.GetComponent<Collider>().GetType().Name : null) },
                    { "raycaster", hit.module != null ? new Dictionary<string, object> { { "type", hit.module.GetType().Name }, { "gameObject", hit.module.gameObject.name } } : null },
                    { "sortingLayer", SortingLayer.IDToName(hit.sortingLayer) },
                    { "sortingOrder", (long)hit.sortingOrder },
                    { "depth", (long)hit.depth },
                    { "distance", Math.Round(hit.distance, 3) }
                };
                if (graphic != null) entry["raycastTarget"] = graphic.raycastTarget;
                entry["blocksRaycasts"] = BlockingGroup(go.transform) == null;
                var click = ExecuteEvents.GetEventHandler<IPointerClickHandler>(go);
                var down = ExecuteEvents.GetEventHandler<IPointerDownHandler>(go);
                if (click != null) entry["clickHandler"] = PathOf(click);
                if (down != null) entry["downHandler"] = PathOf(down);
                var sel = (click ?? down)?.GetComponent<Selectable>();
                if (sel != null) entry["selectable"] = new Dictionary<string, object> { { "type", sel.GetType().Name }, { "interactable", sel.IsInteractable() } };
                if (hit.module != null && hit.module.GetType().Name == "PanelRaycaster") entry["uiToolkit"] = true;
                hits.Add(entry);
                i++;
            }
            var size = ScreenGeometry.GetScreenSize(out _);
            var d = new Dictionary<string, object>
            {
                { "point", ScreenCoords.DescribePoint(r.Screen, size.x, size.y) },
                { "raycastMethod", r.Method },
                { "eventSystem", r.EventSystem == null ? null : new Dictionary<string, object>
                    {
                        { "gameObject", r.EventSystem.gameObject.name },
                        { "enabled", r.EventSystem.isActiveAndEnabled },
                        { "inputModule", r.Facts.InputModule },
                        { "selected", r.EventSystem.currentSelectedGameObject != null ? PathOf(r.EventSystem.currentSelectedGameObject) : null }
                    }
                },
                { "hits", hits },
                { "hitCount", (long)r.Raw.Count(h => h.gameObject != null) },
                { "receiver", r.ClickReceiver != null || r.DownReceiver != null ? new Dictionary<string, object>
                    {
                        { "pointerClick", r.ClickReceiver != null ? ObjectRefResolver.Describe(r.ClickReceiver) : null },
                        { "pointerDown", r.DownReceiver != null ? ObjectRefResolver.Describe(r.DownReceiver) : null },
                        { "selectable", r.Facts.ReceiverSelectableType },
                        { "interactable", r.Facts.ReceiverInteractable }
                    } : null
                },
                { "verdict", UiHitExplainer.Verdict(r.Facts) },
                { "explanation", UiHitExplainer.Build(r.Facts).Cast<object>().ToList() }
            };
            if (r.Facts.IgnoredUnderPoint.Count > 0) d["ignoredUnderPoint"] = r.Facts.IgnoredUnderPoint.Cast<object>().ToList();
            if (r.Facts.Target != null) d["targetReceives"] = UiHitExplainer.TargetReceives(r.Facts);
            return d;
        }

        // ─── Click dispatch ────────────────────────────────────────────

        /// <summary>
        /// Dispatch pointer enter/down/up/click/exit like the input modules do.
        /// <paramref name="go"/> is the raycast hit (or a forced target);
        /// returns who received down/click.
        /// </summary>
        public static Dictionary<string, object> DispatchClick(EventSystem es, GameObject go, RaycastResult hit, Vector2 screen, PointerEventData.InputButton button, int clickCount)
        {
            var hovered = new List<GameObject>();
            for (var t = go.transform; t != null; t = t.parent) hovered.Add(t.gameObject);
            hovered.Reverse();

            GameObject lastPress = null, lastClick = null;
            var clicked = 0;
            for (var c = 1; c <= Math.Max(1, clickCount); c++)
            {
                var ped = new PointerEventData(es)
                {
                    position = screen,
                    pressPosition = screen,
                    button = button,
                    clickCount = c,
                    clickTime = Time.unscaledTime,
                    eligibleForClick = true,
                    useDragThreshold = true,
                    pointerId = button == PointerEventData.InputButton.Left ? -1 : button == PointerEventData.InputButton.Right ? -2 : -3,
                    pointerCurrentRaycast = hit,
                    pointerPressRaycast = hit,
                    delta = Vector2.zero
                };

                if (c == 1)
                {
                    ped.pointerEnter = go;
                    foreach (var h in hovered)
                    {
                        ExecuteEvents.Execute(h, ped, ExecuteEvents.pointerEnterHandler);
                        ped.hovered.Add(h);
                    }
                }
                else ped.hovered.AddRange(hovered);

                if (es != null)
                {
                    var selectHandler = ExecuteEvents.GetEventHandler<ISelectHandler>(go);
                    if (selectHandler != es.currentSelectedGameObject) es.SetSelectedGameObject(null, ped);
                }

                var pressed = ExecuteEvents.ExecuteHierarchy(go, ped, ExecuteEvents.pointerDownHandler);
                var clickHandler = ExecuteEvents.GetEventHandler<IPointerClickHandler>(go);
                if (pressed == null) pressed = clickHandler;
                ped.pointerPress = pressed;
                ped.rawPointerPress = go;
                ped.pointerClick = clickHandler;

                if (pressed != null) ExecuteEvents.Execute(pressed, ped, ExecuteEvents.pointerUpHandler);
                if (clickHandler != null && pressed == clickHandler && ped.eligibleForClick)
                {
                    ExecuteEvents.Execute(clickHandler, ped, ExecuteEvents.pointerClickHandler);
                    clicked++;
                }
                lastPress = pressed;
                lastClick = clickHandler;

                if (c == Math.Max(1, clickCount))
                {
                    for (var i = hovered.Count - 1; i >= 0; i--)
                        if (hovered[i] != null) ExecuteEvents.Execute(hovered[i], ped, ExecuteEvents.pointerExitHandler);
                }
            }

            var d = new Dictionary<string, object>
            {
                { "pointerDownReceiver", lastPress != null ? ObjectRefResolver.Describe(lastPress) : null },
                { "pointerClickReceiver", lastClick != null ? ObjectRefResolver.Describe(lastClick) : null },
                { "clickEventsDelivered", (long)clicked }
            };
            var sel = (lastClick ?? lastPress)?.GetComponent<Selectable>();
            if (sel != null)
            {
                d["selectable"] = sel.GetType().Name;
                d["interactable"] = sel.IsInteractable();
                if (!sel.IsInteractable()) d["note"] = $"{PathOf(sel.gameObject)} received the events but is not interactable ({NotInteractableReason(sel)}), so it ignored them.";
            }
            return d;
        }

        // ─── Elements ──────────────────────────────────────────────────

        /// <summary>Interactable-looking uGUI objects: Selectables plus any active behaviour handling pointer click/down.</summary>
        public static List<GameObject> CandidateObjects()
        {
            var set = new HashSet<GameObject>();
            var list = new List<GameObject>();
            foreach (var s in FindAll<Selectable>())
                if (s != null && set.Add(s.gameObject)) list.Add(s.gameObject);
            foreach (var mb in FindAll<MonoBehaviour>())
            {
                if (mb == null || set.Contains(mb.gameObject)) continue;
                if (!(mb is IPointerClickHandler) && !(mb is IPointerDownHandler)) continue;
                var n = mb.GetType().Name;
                if (n == "PanelEventHandler" || mb is BaseInputModule || mb is ScrollRect || mb is EventSystem) continue;
                if (mb.GetComponent<RectTransform>() == null) continue;
                if (set.Add(mb.gameObject)) list.Add(mb.gameObject);
            }
            return list;
        }

        public static string KindOf(GameObject go)
        {
            var sel = go.GetComponent<Selectable>();
            if (sel != null)
            {
                var n = sel.GetType().Name;
                if (n == "TMP_InputField") return "input";
                if (n == "TMP_Dropdown") return "dropdown";
                if (sel is InputField) return "input";
                if (sel is Dropdown) return "dropdown";
                if (sel is Button) return "button";
                if (sel is Toggle) return "toggle";
                if (sel is Slider) return "slider";
                if (sel is Scrollbar) return "scrollbar";
                return "selectable";
            }
            return "clickable";
        }

        /// <summary>Visible label: InputField text, else the first Text/TMP_Text under the object.</summary>
        public static string LabelOf(GameObject go)
        {
            var input = go.GetComponent<InputField>();
            if (input != null) return input.text;
            foreach (var c in go.GetComponents<Component>())
            {
                if (c != null && c.GetType().Name == "TMP_InputField") return ReflectString(c, "text");
            }
            var text = go.GetComponentInChildren<Text>(true);
            if (text != null) return text.text;
            foreach (var c in go.GetComponentsInChildren<Component>(true))
            {
                if (c == null) continue;
                var t = c.GetType();
                while (t != null && t != typeof(MonoBehaviour))
                {
                    if (t.FullName == "TMPro.TMP_Text") return ReflectString(c, "text");
                    t = t.BaseType;
                }
            }
            return null;
        }

        /// <summary>The edited value (typed like UI Toolkit fields): an input field's text, a toggle's state, a slider's number, a dropdown's index.</summary>
        public static object ValueOf(GameObject go)
        {
            var input = go.GetComponent<InputField>();
            if (input != null) return input.text;
            var toggle = go.GetComponent<Toggle>();
            if (toggle != null) return toggle.isOn;
            var slider = go.GetComponent<Slider>();
            if (slider != null) return UnityMCP.Runtime.UiFieldValue.ToJson(slider.value);
            var scrollbar = go.GetComponent<Scrollbar>();
            if (scrollbar != null) return UnityMCP.Runtime.UiFieldValue.ToJson(scrollbar.value);
            var dropdown = go.GetComponent<Dropdown>();
            if (dropdown != null) return (long)dropdown.value;
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null) continue;
                var n = c.GetType().Name;
                if (n == "TMP_InputField") return ReflectString(c, "text") ?? "";
                if (n == "TMP_Dropdown")
                {
                    var p = c.GetType().GetProperty("value");
                    if (p != null) return Convert.ToInt64(p.GetValue(c));
                }
            }
            return null;
        }

        internal static string ReflectString(object o, string member)
        {
            try
            {
                var p = o.GetType().GetProperty(member, BindingFlags.Public | BindingFlags.Instance);
                return p?.GetValue(o) as string;
            }
            catch { return null; }
        }

        /// <summary>One find_elements row for a uGUI object (null when filtered out).</summary>
        public static Dictionary<string, object> DescribeElement(GameObject go, bool checkClickable, Vector2 screenSize)
        {
            var sel = go.GetComponent<Selectable>();
            var d = new Dictionary<string, object>
            {
                { "source", "ugui" },
                { "kind", KindOf(go) },
                { "type", sel != null ? sel.GetType().Name : go.GetComponents<MonoBehaviour>().FirstOrDefault(m => m is IPointerClickHandler || m is IPointerDownHandler)?.GetType().Name },
                { "gameObject", Lite(go) }
            };
            var label = LabelOf(go);
            if (label != null) d["label"] = label;
            var value = ValueOf(go);
            if (value != null) d["value"] = value;
            var active = go.activeInHierarchy;
            var interactable = sel == null ? active : (sel.IsInteractable() && sel.isActiveAndEnabled);
            d["interactable"] = interactable;
            if (sel != null && !interactable && active) d["notInteractableReason"] = NotInteractableReason(sel);
            var alpha = EffectiveAlpha(go.transform);
            d["active"] = active;

            if (ScreenGeometry.TryGetScreenRect(go, null, out var rect, out _, out _))
            {
                var r = ScreenCoords.DescribeRect(rect, screenSize.x, screenSize.y);
                foreach (var kv in r) d[kv.Key] = kv.Value;
                var visible = active && alpha > 0.001f && ScreenCoords.Intersects(rect, screenSize.x, screenSize.y);
                d["visible"] = visible;
                if (alpha < 0.999f) d["alpha"] = Math.Round(alpha, 3);
                if (checkClickable && visible)
                {
                    var aim = ScreenCoords.ClipToScreen(rect, screenSize.x, screenSize.y).center;
                    var test = Test(aim, go, includeIgnored: false, includeUitk: false);
                    var receives = UiHitExplainer.TargetReceives(test.Facts);
                    d["clickableAtCenter"] = receives && interactable;
                    if (!receives)
                    {
                        d["blockedBy"] = test.Facts.Hits.Count > 0 ? test.Facts.Hits[0].Path : null;
                        if (TryReceivingPoint(go, out var p, out _))
                            d["clickablePoint"] = ScreenCoords.DescribePoint(p, screenSize.x, screenSize.y);
                    }
                }
            }
            else d["visible"] = false;
            return d;
        }
#endif
    }
}

#endif
