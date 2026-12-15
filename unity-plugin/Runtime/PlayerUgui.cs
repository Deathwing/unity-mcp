// PlayerUgui — the uGUI half of player_ui_scroll. A real wheel reaches uGUI
// through the EventSystem's input module: EventSystem.RaycastAll at the
// pointer, the topmost hit, its nearest IScrollHandler, then
// ExecuteEvents.ExecuteHierarchy with PointerEventData.scrollDelta
// (StandaloneInputModule.ProcessMouseEvent). This replays that last step with
// a synthetic PointerEventData, so it works under any input module, in an
// unfocused window and whatever the real cursor does. No device is touched and
// no position is assigned: the ScrollRect's own OnScroll moves its content.
//
// One route per wheel: a UI Toolkit panel hit (its PanelEventHandler) never
// gets uGUI scroll from here — PlayerUi sends those as WheelEvents — and the
// uGUI route reports how many WheelEvents UI Toolkit saw meanwhile (0).
//
// Compiled with com.unity.ugui (UNITY_MCP_HAS_UGUI); without it Available is
// false and UI Toolkit is the only route.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using UnityEngine;

#if UNITY_MCP_HAS_UGUI
using System.Reflection;

using UnityEngine.EventSystems;
using UnityEngine.UI;
#endif

namespace UnityMCP.Runtime
{
    /// <summary>What the EventSystem sees at a screen point; uGUI types stay inside PlayerUgui.</summary>
    internal sealed class UguiPoint
    {
        public Vector2 Screen;
        public bool HasEventSystem;
        public bool TopHit, TopHitIsPanel, AnyPanelHit;
        public int TopHitSortOrder;
        public string TopHitPath, TopHitRaycaster;
        /// <summary>The raycast results, topmost first (a List of RaycastResult when uGUI is present).</summary>
        internal object Hits;
    }

    internal static partial class PlayerUgui
    {
#if UNITY_MCP_HAS_UGUI
        public static bool Available => true;

        internal static string SelectedPath()
        {
            var selected = ActiveEventSystem()?.currentSelectedGameObject;
            return IsPanelObject(selected) ? null : PathOf(selected);
        }

        /// <summary>"/Root/Child", like the Editor's hierarchyPath.</summary>
        public static string PathOf(GameObject go)
        {
            if (go == null) return null;
            var parts = new List<string>();
            for (var t = go.transform; t != null; t = t.parent) parts.Add(t.name);
            parts.Reverse();
            return "/" + string.Join("/", parts);
        }

        private static T[] FindAll<T>() where T : UnityEngine.Object
        {
#if UNITY_6000_4_OR_NEWER
            return UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Exclude);
#else
            return UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#endif
        }

        /// <summary>UI Toolkit's EventSystem bridge: the panel object a PanelRaycaster hit names (by type name: PACKAGE_UITOOLKIT-only type).</summary>
        private static bool IsPanelObject(GameObject go) => go != null && go.GetComponent("PanelEventHandler") != null;

        private static bool IsPanelHit(RaycastResult hit) =>
            IsPanelObject(hit.gameObject) || (hit.module != null && hit.module.GetType().Name == "PanelRaycaster");

        private static EventSystem ActiveEventSystem()
        {
            var es = EventSystem.current;
            return es != null && es.isActiveAndEnabled ? es : null;
        }

        /// <summary>For a gameObject target that is no uGUI scroll target (a UIDocument, a scene object).</summary>
        private const string UitkTargetHint = "gameObject targets uGUI only: a UI Toolkit ScrollView (in a UIDocument) is targeted with element / name / text (player_ui_query lists them) or x/y.";

        /// <summary>The UIDocument on <paramref name="go"/> or under it (by type name: the Runtime assembly may be built without UI Toolkit).</summary>
        private static GameObject UiDocumentIn(GameObject go)
        {
            foreach (var t in go.GetComponentsInChildren<Transform>())
                if (t.GetComponent("UIDocument") != null) return t.gameObject;
            return null;
        }

        /// <summary>The GameObject whose IScrollHandler takes a wheel over <paramref name="go"/>, as the input module resolves it.</summary>
        private static GameObject ScrollHandlerOf(GameObject go) => go == null ? null : ExecuteEvents.GetEventHandler<IScrollHandler>(go);

        /// <summary>EventSystem.RaycastAll at a screen point, as the input module runs it for the mouse (nothing without an active EventSystem).</summary>
        public static UguiPoint Probe(Vector2 screen)
        {
            var p = new UguiPoint { Screen = screen };
            var hits = new List<RaycastResult>();
            p.Hits = hits;
            var es = ActiveEventSystem();
            p.HasEventSystem = es != null;
            if (es == null) return p;
            try { es.RaycastAll(new PointerEventData(es) { position = screen }, hits); }
            catch { hits.Clear(); }
            // The module takes the first hit with a GameObject (FindFirstRaycast).
            hits.RemoveAll(h => h.gameObject == null);
            if (hits.Count == 0) return p;
            var top = hits[0];
            p.TopHit = true;
            p.TopHitIsPanel = IsPanelHit(top);
            p.AnyPanelHit = hits.Any(IsPanelHit);
            p.TopHitSortOrder = top.module != null ? top.module.sortOrderPriority : int.MinValue;
            p.TopHitPath = PathOf(top.gameObject);
            p.TopHitRaycaster = top.module != null ? top.module.GetType().Name : null;
            return p;
        }

        /// <summary>The wheel at an x/y point whose topmost EventSystem hit is a uGUI object: to that hit's IScrollHandler.</summary>
        public static Task<object> ScrollAt(UguiPoint p, UiScrollRequest req, string routeReason, Func<Func<int>> countUitkWheel)
        {
            var top = ((List<RaycastResult>)p.Hits)[0];
            return ScrollAsync(ScrollHandlerOf(top.gameObject), top, p.Screen, req, routeReason, null, countUitkWheel);
        }

        /// <summary>Active GameObjects matching a path / name spec: whole-path matches first, then by path.</summary>
        private static List<(GameObject go, string path)> FindTargets(string spec)
        {
            var leaf = UguiPath.LeafName(spec);
            var list = new List<(GameObject go, string path, int rank)>();
            foreach (var t in FindAll<Transform>())
            {
                if (t == null || t.name != leaf) continue;
                var path = PathOf(t.gameObject);
                var rank = UguiPath.Match(path, spec);
                if (rank > 0) list.Add((t.gameObject, path, rank));
            }
            return list.OrderByDescending(x => x.rank).ThenBy(x => x.path, StringComparer.Ordinal).Select(x => (x.go, x.path)).ToList();
        }

        /// <summary>The screen rect (bottom-left origin) of a RectTransform under a Canvas; clipped to the screen, plus its unclipped center.</summary>
        private static bool TryScreenRect(RectTransform rt, out Rect clipped, out Vector2 center)
        {
            clipped = default;
            center = default;
            var canvas = rt.GetComponentInParent<Canvas>();
            if (canvas == null) return false;
            var root = canvas.rootCanvas != null ? canvas.rootCanvas : canvas;
            var cam = root.renderMode == RenderMode.ScreenSpaceOverlay ? null : (root.worldCamera != null ? root.worldCamera : Camera.main);
            var corners = new Vector3[4];
            rt.GetWorldCorners(corners);
            var min = new Vector2(float.MaxValue, float.MaxValue);
            var max = new Vector2(float.MinValue, float.MinValue);
            foreach (var c in corners)
            {
                var s = RectTransformUtility.WorldToScreenPoint(cam, c);
                min = Vector2.Min(min, s);
                max = Vector2.Max(max, s);
            }
            center = (min + max) * 0.5f;
            clipped = Rect.MinMaxRect(Math.Max(min.x, 0), Math.Max(min.y, 0), Math.Min(max.x, Screen.width), Math.Min(max.y, Screen.height));
            return clipped.width > 0 && clipped.height > 0;
        }

        /// <summary>The center first, then a 3×3 grid: a list half under a tab bar still has a reachable part.</summary>
        private static IEnumerable<Vector2> AimPoints(Rect r)
        {
            yield return r.center;
            foreach (var fy in new[] { 0.25f, 0.5f, 0.75f })
                foreach (var fx in new[] { 0.25f, 0.5f, 0.75f })
                    yield return new Vector2(r.xMin + r.width * fx, r.yMin + r.height * fy);
        }

        /// <summary>The visible, enabled ScrollRects with where they are (for a target that matched nothing).</summary>
        public static List<object> ScrollRectsOnScreen(int max)
        {
            var list = new List<(string path, Dictionary<string, object> d)>();
            foreach (var sr in FindAll<ScrollRect>())
            {
                if (sr == null || !sr.isActiveAndEnabled) continue;
                var path = PathOf(sr.gameObject);
                var d = new Dictionary<string, object> { { "path", path }, { "vertical", sr.vertical }, { "horizontal", sr.horizontal } };
                var view = sr.viewport != null ? sr.viewport : (RectTransform)sr.transform;
                if (TryScreenRect(view, out var rect, out _))
                {
                    d["screenRect"] = PlayerArgs.RectJson(rect);
                    d["center"] = PlayerArgs.Xy(rect.center);
                }
                else d["onScreen"] = false;
                list.Add((path, d));
            }
            return list.OrderBy(x => x.path, StringComparer.Ordinal).Take(max).Select(x => (object)x.d).ToList();
        }

        /// <summary>
        /// The wheel at a uGUI GameObject (gameObject param): its own or a parent's IScrollHandler (else the one ScrollRect
        /// under it), aimed at a point of its viewport where the EventSystem's topmost hit leads to that handler.
        /// </summary>
        public static object ScrollTarget(string spec, int index, UiScrollRequest req, Func<Func<int>> countUitkWheel)
        {
            var found = FindTargets(spec);
            if (found.Count == 0)
                return PlayerArgs.Error("ELEMENT_NOT_FOUND", $"No active GameObject matches '{spec}'.",
                    "Pass a hierarchy path (/Canvas/Settings/Scroll View; a trailing part or a name works too). scrollRects lists the ScrollRects in the loaded scenes. " + UitkTargetHint,
                    new Dictionary<string, object> { { "scrollRects", ScrollRectsOnScreen(20) } });
            if (index >= found.Count)
                return PlayerArgs.Error("ELEMENT_NOT_FOUND", $"index {index} is out of range: {found.Count} GameObjects match '{spec}'.");
            var (go, path) = found[Math.Max(0, index)];
            var extra = new Dictionary<string, object>();
            if (found.Count > 1)
            {
                extra["matches"] = found.Count;
                extra["note"] = $"{found.Count} GameObjects match '{spec}'; used {path} (pass index or a longer path to pick another).";
            }

            var handler = ScrollHandlerOf(go);
            if (handler == null)
            {
                var inside = go.GetComponentsInChildren<ScrollRect>().Where(s => s.isActiveAndEnabled).ToList();
                if (inside.Count > 1)
                    return PlayerArgs.Error("INVALID_ARGS", $"{path} holds {inside.Count} ScrollRects: pass the path of the one to scroll.", null,
                        new Dictionary<string, object> { { "scrollRects", inside.Select(s => (object)PathOf(s.gameObject)).ToList() } });
                if (inside.Count == 0)
                {
                    var document = UiDocumentIn(go);
                    if (document != null)
                        return PlayerArgs.Error("ELEMENT_NOT_FOUND", (document == go ? $"{path} is a UI Toolkit UIDocument" : $"{path} holds a UI Toolkit UIDocument ({PathOf(document)})") +
                            ", not a uGUI ScrollRect: gameObject only targets uGUI, and the ScrollViews of a UIDocument are no GameObjects.",
                            $"Target the UI Toolkit ScrollView with element / name / text (player_ui_query lists them; e.g. element:\"ScrollView\", document:\"{document.name}\"), or aim at it with x/y.",
                            new Dictionary<string, object> { { "uiDocument", PathOf(document) }, { "scrollRects", ScrollRectsOnScreen(20) } });
                    return PlayerArgs.Error("ELEMENT_NOT_FOUND", $"No ScrollRect or other IScrollHandler on {path}, its parents or its children: a wheel there scrolls nothing.",
                        "scrollRects lists the ScrollRects in the loaded scenes. " + UitkTargetHint, new Dictionary<string, object> { { "scrollRects", ScrollRectsOnScreen(20) } });
                }
                handler = inside[0].gameObject;
            }
            var handlerPath = PathOf(handler);
            if (IsPanelObject(handler))
                return PlayerArgs.Error("INVALID_ARGS", $"{handlerPath} is UI Toolkit's EventSystem bridge (PanelEventHandler): target the ScrollView with element / name / text instead.");
            var sr = handler.GetComponent<ScrollRect>();
            var aim = sr != null && sr.viewport != null ? sr.viewport : handler.transform as RectTransform;
            if (aim == null)
                return PlayerArgs.Error("INVALID_ARGS", $"{handlerPath} is no UI object (no RectTransform): aim at it with x/y.");
            var es = ActiveEventSystem();
            if (es == null && !req.Force)
                return PlayerArgs.Error("NO_EVENT_SYSTEM", "No active uGUI EventSystem: no input module sends a wheel to uGUI in this scene, so a real wheel scrolls nothing here.",
                    "Pass force:true to send the scroll event anyway.", new Dictionary<string, object> { { "uiInputRoute", UiInputRoute.Describe() } });
            var onScreen = TryScreenRect(aim, out var rect, out var center);
            if (!onScreen && !req.Force)
                return PlayerArgs.Error("ELEMENT_HIDDEN", $"{PathOf(aim.gameObject)} has no visible area on screen (off screen, zero size, or under no Canvas).", "Pass force:true to send the scroll to it anyway.", extra);

            RaycastResult hit = default;
            var point = onScreen ? rect.center : center;
            var aimed = false;
            UguiPoint blocker = null;
            if (es != null && onScreen)
                foreach (var p in AimPoints(rect))
                {
                    var probe = Probe(p);
                    var hits = (List<RaycastResult>)probe.Hits;
                    if (probe.TopHit && !probe.TopHitIsPanel && ScrollHandlerOf(hits[0].gameObject) == handler)
                    {
                        hit = hits[0];
                        point = p;
                        aimed = true;
                        break;
                    }
                    if (blocker == null) blocker = probe;
                }
            if (!aimed)
            {
                if (blocker != null && blocker.TopHit)
                {
                    extra["blockedBy"] = blocker.TopHitPath;
                    if (blocker.TopHitIsPanel)
                    {
                        extra["blockedByUiToolkit"] = true;
                        var picked = PlayerUi.PickAtScreen(blocker.Screen);
                        if (picked.Count > 0) extra["uiToolkitAtPoint"] = picked[0];
                    }
                }
                if (!req.Force)
                {
                    var msg = blocker != null && blocker.TopHit
                        ? $"No visible point of {handlerPath} reaches it: {blocker.TopHitPath}{(blocker.TopHitIsPanel ? " (a UI Toolkit panel)" : "")} is the EventSystem's topmost hit there, so a wheel would go there instead."
                        : $"Nothing in {handlerPath}'s viewport is hit by the EventSystem raycast (no raycastTarget Graphic or GraphicRaycaster there, or a CanvasGroup blocks raycasts): a real wheel there reaches nothing.";
                    return PlayerArgs.Error("ELEMENT_BLOCKED", msg, "Pass force:true to send the scroll to it anyway, or x/y to aim yourself.", extra);
                }
                extra["forced"] = true;
                if (extra.ContainsKey("blockedBy")) extra["warning"] = $"A real wheel there would go to {extra["blockedBy"]}, not to {handlerPath}.";
                hit = new RaycastResult { gameObject = handler, screenPosition = point };
            }
            return ScrollAsync(handler, hit, point, req, aimed ? "gameObject target: the EventSystem's topmost hit at the aim point leads to it" : "gameObject target (force: sent without a raycast hit leading to it)", extra, countUitkWheel, aimed);
        }

        /// <summary>One wheel tick in the active input module's scrollDelta units (BaseInput.mouseScrollDeltaPerTick: 1 for the legacy modules).</summary>
        private static float DeltaPerTick(EventSystem es)
        {
            try
            {
                var module = es != null ? es.currentInputModule : null;
                if (module == null) return 1f;
                // Read by reflection: ConvertPointerEventScrollDeltaToTicks is newer than some Unity 6 uGUI versions.
                var m = module.GetType().GetMethod("ConvertPointerEventScrollDeltaToTicks", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(Vector2) }, null);
                if (m == null) return 1f;
                var ticks = Math.Abs(((Vector2)m.Invoke(module, new object[] { Vector2.one })).y);
                return ticks > 1e-6f && !float.IsInfinity(ticks) && !float.IsNaN(ticks) ? 1f / ticks : 1f;
            }
            catch { return 1f; }
        }

        private static Dictionary<string, object> Xy4(Vector2 v) => new Dictionary<string, object> { { "x", Math.Round(v.x, 4) }, { "y", Math.Round(v.y, 4) } };

        private static RectTransform ViewOf(ScrollRect sr) => sr.viewport != null ? sr.viewport : (RectTransform)sr.transform;

        /// <summary>Content larger than the view per axis (the content's bounds in view space, as ScrollRect measures them).</summary>
        private static (bool x, bool y) Overflow(ScrollRect sr)
        {
            if (sr.content == null) return (false, false);
            var view = ViewOf(sr);
            var corners = new Vector3[4];
            sr.content.GetWorldCorners(corners);
            var m = view.worldToLocalMatrix;
            var min = new Vector2(float.MaxValue, float.MaxValue);
            var max = new Vector2(float.MinValue, float.MinValue);
            foreach (var c in corners)
            {
                Vector2 p = m.MultiplyPoint3x4(c);
                min = Vector2.Min(min, p);
                max = Vector2.Max(max, p);
            }
            var size = max - min;
            var viewSize = view.rect.size;
            return (size.x > viewSize.x + 0.01f, size.y > viewSize.y + 0.01f);
        }

        private static Vector2 ContentPosition(ScrollRect sr) => sr.content != null ? sr.content.anchoredPosition : Vector2.zero;

        private static Dictionary<string, object> State(Vector2 normalized, Vector2 content) => new Dictionary<string, object>
        {
            { "normalizedPosition", Xy4(normalized) }, { "contentPosition", PlayerArgs.Xy(content) }
        };

        private static async Task<object> ScrollAsync(GameObject handler, RaycastResult hit, Vector2 screen, UiScrollRequest req, string routeReason,
            Dictionary<string, object> extra, Func<Func<int>> countUitkWheel, bool hitIsReal = true)
        {
            var es = ActiveEventSystem();
            var perTick = DeltaPerTick(es);
            var delta = req.Ticks * perTick;
            // A uGUI hit never resolves to UI Toolkit's bridge; guard anyway so a wheel can never go both ways.
            if (IsPanelObject(handler))
                return PlayerArgs.Error("INVALID_ARGS", $"{PathOf(handler)} is UI Toolkit's EventSystem bridge: that wheel belongs to the UI Toolkit route.");
            var sr = handler != null ? handler.GetComponent<ScrollRect>() : null;
            var normalizedBefore = sr != null ? sr.normalizedPosition : Vector2.zero;
            var contentBefore = sr != null ? ContentPosition(sr) : Vector2.zero;
            var startFrame = Time.frameCount;

            var received = new List<string>();
            var sent = 0;
            int? uitkWheel = null;
            var stopCount = countUitkWheel?.Invoke();
            try
            {
                for (var i = 0; i < req.Notches && handler != null; i++)
                {
                    var data = new PointerEventData(es)
                    {
                        position = screen,
                        scrollDelta = delta,
                        button = PointerEventData.InputButton.Left,
                        pointerCurrentRaycast = hit
                    };
                    var took = ExecuteEvents.ExecuteHierarchy(handler, data, ExecuteEvents.scrollHandler);
                    sent++;
                    if (took != null)
                        received.Add($"OnScroll → {PathOf(took)} ({string.Join(", ", took.GetComponents<IScrollHandler>().Select(h => h.GetType().Name))})");
                }
            }
            finally
            {
                if (stopCount != null) uitkWheel = stopCount();
            }
            await PlayerBridge.WaitFrames(req.SettleFrames);

            var result = new Dictionary<string, object>
            {
                { "ok", true },
                { "route", UiScrollRoute.Ugui },
                { "routeReason", routeReason },
                { "direction", req.Direction },
                { "notches", req.Notches },
                { "events", sent },
                { "scrollDelta", Xy4(delta) },
                { "scrollDeltaPerTick", Math.Round(perTick, 4) },
                { "point", PlayerCoords.DescribePoint(screen, Screen.width, Screen.height) },
                { "hit", hitIsReal && hit.gameObject != null ? new Dictionary<string, object> { { "path", PathOf(hit.gameObject) }, { "raycaster", hit.module != null ? hit.module.GetType().Name : null } } : null },
                { "receiver", handler != null && received.Count > 0 ? PathOf(handler) : null },
                { "received", received.Distinct().Cast<object>().ToList() }
            };
            if (uitkWheel.HasValue) result["uiToolkitWheelEvents"] = uitkWheel.Value;

            var observedBy = new List<object>();
            var moved = false;
            if (sr != null)
            {
                var normalizedAfter = sr.normalizedPosition;
                var contentAfter = ContentPosition(sr);
                var (overflowX, overflowY) = Overflow(sr);
                moved = UiScrollRoute.UguiMoved(normalizedBefore, normalizedAfter, contentBefore, contentAfter, sr.movementType == ScrollRect.MovementType.Unrestricted);
                result["scrollRect"] = new Dictionary<string, object>
                {
                    { "path", PathOf(sr.gameObject) },
                    { "content", sr.content != null ? PathOf(sr.content.gameObject) : null },
                    { "vertical", sr.vertical },
                    { "horizontal", sr.horizontal },
                    { "movementType", sr.movementType.ToString() },
                    { "scrollSensitivity", Math.Round(sr.scrollSensitivity, 4) },
                    { "overflow", new Dictionary<string, object> { { "x", overflowX }, { "y", overflowY } } }
                };
                result["before"] = State(normalizedBefore, contentBefore);
                result["after"] = State(normalizedAfter, contentAfter);
                var scrolled = UiScrollRoute.UguiScrolled(normalizedBefore, normalizedAfter);
                if (scrolled != null) result["scrolled"] = scrolled;
                var atLimit = UiScrollRoute.UguiAtLimit(UiScrollRoute.UguiContentDelta(delta, sr.vertical, sr.horizontal, sr.scrollSensitivity), normalizedAfter, overflowX, overflowY);
                if (atLimit.HasValue) result["atLimit"] = atLimit.Value;
                if (normalizedAfter.x < -0.001f || normalizedAfter.x > 1.001f || normalizedAfter.y < -0.001f || normalizedAfter.y > 1.001f)
                    result["overscroll"] = true;
                if (moved) observedBy.Add($"ScrollRect moved: {PathOf(sr.gameObject)} ({scrolled})");
                if (sr.content == null) result["hint"] = "The ScrollRect has no content RectTransform: it cannot scroll.";
                else if (!moved && sent > 0)
                    result["hint"] = atLimit == true
                        ? (!overflowX && !overflowY ? "The content does not overflow the viewport: nothing to scroll." : "The ScrollRect is already at its limit in that direction.")
                        : "The scroll arrived but the content did not move (vertical / horizontal off for that axis, scrollSensitivity 0, or game code reset it).";
                else if (moved && result.ContainsKey("overscroll"))
                    result["note"] = "Elastic movement: the content went past its end and springs back over the next frames.";
            }
            else
            {
                result["scrollRect"] = null;
                if (handler == null) result["hint"] = $"No ScrollRect or other IScrollHandler on {(hit.gameObject != null ? PathOf(hit.gameObject) : "the hit")} or its parents: a real wheel there scrolls nothing.";
                else result["hint"] = "A game IScrollHandler took the scroll (no ScrollRect): check the game state for its effect.";
            }
            result["moved"] = moved;
            result["outcome"] = moved ? "observed" : received.Count > 0 ? "dispatched" : "not_delivered";
            if (observedBy.Count > 0) result["observedBy"] = observedBy;
            result["frames"] = Time.frameCount - startFrame;
            if (extra != null) foreach (var kv in extra) result[kv.Key] = kv.Value;
            return result;
        }
#else
        public static bool Available => false;
        internal static string SelectedPath() => null;

        private static Dictionary<string, object> NotSupported() => PlayerArgs.Error("NOT_SUPPORTED",
            "uGUI is not in this build (com.unity.ugui is not installed): gameObject targets need it.",
            "Scroll UI Toolkit with element / name / text or x/y.");

        public static UguiPoint Probe(Vector2 screen) => new UguiPoint { Screen = screen, Hits = new List<object>() };
        public static Task<object> ScrollAt(UguiPoint p, UiScrollRequest req, string routeReason, Func<Func<int>> countUitkWheel) => Task.FromResult<object>(NotSupported());
        public static object ScrollTarget(string spec, int index, UiScrollRequest req, Func<Func<int>> countUitkWheel) => NotSupported();
        public static List<object> ScrollRectsOnScreen(int max) => new List<object>();
#endif
    }
}
