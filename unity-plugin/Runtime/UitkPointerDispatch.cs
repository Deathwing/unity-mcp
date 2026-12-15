// UitkPointerDispatch — synthetic UI Toolkit pointer events that reach the element
// we chose, shared by player_ui_click / player_ui_pointer (development player)
// and the Editor's ui_interact (Editor/UitkSupport.cs).
//
// Why: VisualElement.SendEvent never sets a target. An untargeted pointer event
// goes to the pointer-capturing element, else to the panel's CACHED element
// under the pointer — left by the last REAL pointer event (physical or virtual
// mouse), stale or null in a background or second player — else to the panel
// root. And Clickable only fires when that same cache says the pointer is over
// the Button. So every event gets an explicit target, and is marked to update
// the panel's pointer state first: the event's position becomes the panel's
// saved pointer position and the element under it is re-picked (hover,
// Clickable.ContainsPointer, ClickEvent detection). The flag is internal and
// version-specific: PointerEventBase<T>.recomputeTopElementUnderPointer
// (6000.3+), else IPointerEventInternal.triggeredByOS (6000.0). Side effect:
// :hover stays on the synthetic point until the real mouse moves.

#if UNITY_MCP_HAS_UITK

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using UnityEngine;
using UnityEngine.UIElements;

namespace UnityMCP.Runtime
{
    internal static class UitkPointerDispatch
    {
        public const string StateRecompute = "recompute";
        public const string StateTriggeredByOS = "triggeredByOS";
        public const string StateUnavailable = "unavailable";

        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly Dictionary<Type, PropertyInfo> s_RecomputeProps = new Dictionary<Type, PropertyInfo>();
        private static string s_Mode;
        private static Type s_InternalIface;
        private static PropertyInfo s_TriggeredByOS;

        /// <summary>How this Unity version lets a synthetic event update the pointer state: recompute | triggeredByOS | unavailable.</summary>
        public static string PointerStateMode
        {
            get
            {
                if (s_Mode != null) return s_Mode;
                if (RecomputeProp(typeof(PointerDownEvent)) != null) return s_Mode = StateRecompute;
                try
                {
                    s_InternalIface = typeof(VisualElement).Assembly.GetType("UnityEngine.UIElements.IPointerEventInternal");
                    var p = s_InternalIface?.GetProperty("triggeredByOS");
                    if (p != null && p.CanWrite && p.PropertyType == typeof(bool)) s_TriggeredByOS = p;
                }
                catch { }
                return s_Mode = s_TriggeredByOS != null ? StateTriggeredByOS : StateUnavailable;
            }
        }

        private static PropertyInfo RecomputeProp(Type eventType)
        {
            lock (s_RecomputeProps)
            {
                if (s_RecomputeProps.TryGetValue(eventType, out var cached)) return cached;
                PropertyInfo found = null;
                for (var t = eventType; t != null && found == null && t != typeof(object); t = t.BaseType)
                {
                    try
                    {
                        var p = t.GetProperty("recomputeTopElementUnderPointer", Instance);
                        if (p != null && p.PropertyType == typeof(bool) && p.GetSetMethod(true) != null) found = p;
                    }
                    catch { }
                }
                s_RecomputeProps[eventType] = found;
                return found;
            }
        }

        /// <summary>Make <paramref name="evt"/> save its position as the panel's pointer position and re-pick the element under it. False when this Unity version has no hook.</summary>
        public static bool MarkPointerState(EventBase evt)
        {
            if (evt == null) return false;
            var mode = PointerStateMode;
            try
            {
                if (mode == StateRecompute)
                {
                    var p = RecomputeProp(evt.GetType());
                    if (p == null) return false;
                    p.SetValue(evt, true);
                    return true;
                }
                if (mode == StateTriggeredByOS && s_InternalIface.IsInstanceOfType(evt))
                {
                    s_TriggeredByOS.SetValue(evt, true);
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static Event MouseEvent(EventType type, Vector2 panelPoint, int button, int clickCount) =>
            new Event { type = type, mousePosition = panelPoint, button = button, clickCount = clickCount, modifiers = EventModifiers.None };

        public static bool IsSelfOrDescendant(VisualElement candidate, VisualElement el)
        {
            for (var e = candidate; e != null; e = e.parent) if (e == el) return true;
            return false;
        }

        public static VisualElement CapturingElement(IPanel panel)
        {
            if (panel == null) return null;
            try { return panel.GetCapturingElement(PointerId.mousePointerId) as VisualElement; } catch { return null; }
        }

        public static VisualElement Pick(IPanel panel, Vector2 panelPoint)
        {
            if (panel == null) return null;
            try { return panel.Pick(panelPoint); } catch { return null; }
        }

        /// <summary><paramref name="target"/> null = untargeted: UI Toolkit routes it (capturing element, else the element under the freshly saved pointer).</summary>
        private static void Send(VisualElement via, EventBase e, VisualElement target)
        {
            using (e) Dispatch(via, e, target);
        }

        private static void Dispatch(VisualElement via, EventBase e, VisualElement target)
        {
            if (target != null) e.target = target;
            MarkPointerState(e);
            // Read before: a handler may detach the element during dispatch, and a captured event is logged on its panel.
            var panel = via.panel;
            via.SendEvent(e);
            UitkEventLog.AfterSend(e, panel);
        }

        /// <summary>
        /// Sends <paramref name="e"/> to <paramref name="target"/> unless <paramref name="alive"/> already left its panel
        /// (a detached element's SendEvent is a no-op), and notes the event after which <paramref name="alive"/> left it.
        /// The event is disposed either way.
        /// </summary>
        private static bool SendLive(ClickReport r, VisualElement alive, EventBase e, VisualElement target, string name)
        {
            using (e)
            {
                if (alive.panel == null) return false;
                Dispatch(target, e, target);
                if (alive.panel == null && r.DetachedAfter == null) r.DetachedAfter = name;
                return true;
            }
        }

        public sealed class ClickReport
        {
            public string PointerState;
            public VisualElement CaptureBefore, CaptureAfter, Picked;
            /// <summary>The topmost element at the point is neither the element nor inside it (a real click there would not reach it).</summary>
            public bool Covered;
            /// <summary>The event after which the element left its panel (a popup dismissing itself on the press), or null.</summary>
            public string DetachedAfter;
            public readonly List<string> Sent = new List<string>();
        }

        /// <summary>
        /// PointerMove, PointerDown and PointerUp at <paramref name="panelPoint"/> for each click, targeted at
        /// <paramref name="el"/> (the Up at the element that captured the pointer on Down, as with real input).
        /// A pointer captured by another element before the click does not swallow it. Once <paramref name="el"/>
        /// leaves its panel nothing more is sent and the clicks stop; the PointerUp is still created (GetPooled releases
        /// UI Toolkit's pointer button state, which would otherwise stay pressed for later input) but listed as not dispatched.
        /// </summary>
        /// <param name="watchCapturedUp">
        /// Called with the element that captured the pointer on PointerDown, before the Up is sent to it: a captured Up is
        /// dispatched at that element only (no trickle-down through its ancestors), so a probe has to sit on it. The
        /// returned IDisposable is disposed after the Up.
        /// </param>
        public static ClickReport Click(VisualElement el, Vector2 panelPoint, int button, int clickCount, Func<VisualElement, IDisposable> watchCapturedUp = null)
        {
            var r = new ClickReport { PointerState = PointerStateMode };
            var panel = el.panel;
            r.CaptureBefore = CapturingElement(panel);
            r.Picked = Pick(panel, panelPoint);
            r.Covered = r.Picked == null || !IsSelfOrDescendant(r.Picked, el);
            for (var c = 1; c <= Math.Max(1, clickCount) && el.panel != null; c++)
            {
                SendLive(r, el, PointerMoveEvent.GetPooled(MouseEvent(EventType.MouseMove, panelPoint, button, 0)), el, "PointerMoveEvent");
                if (el.panel == null) { r.Sent.Add($"PointerMove #{c}"); break; }
                SendLive(r, el, PointerDownEvent.GetPooled(MouseEvent(EventType.MouseDown, panelPoint, button, c)), el, "PointerDownEvent");
                var cap = CapturingElement(panel);
                var captured = cap != null && cap != r.CaptureBefore && cap.panel == panel ? cap : null;
                using (captured != null ? watchCapturedUp?.Invoke(captured) : null)
                {
                    if (SendLive(r, el, PointerUpEvent.GetPooled(MouseEvent(EventType.MouseUp, panelPoint, button, c)), captured ?? el, "PointerUpEvent"))
                        r.Sent.Add($"PointerMove/Down/Up #{c}");
                    else
                    {
                        r.Sent.Add($"PointerMove/Down #{c}");
                        r.Sent.Add("PointerUpEvent not dispatched: target detached");
                    }
                }
            }
            r.CaptureAfter = CapturingElement(panel);
            return r;
        }

        /// <summary>
        /// An explicit ClickEvent targeted at <paramref name="el"/> (no pointer state involved). False, and nothing sent,
        /// when <paramref name="alive"/> (default: <paramref name="el"/>) already left its panel.
        /// </summary>
        public static bool SendClickEvent(VisualElement el, Vector2 panelPoint, int button, int clickCount, VisualElement alive = null)
        {
            if ((alive ?? el).panel == null) return false;
            using (var click = ClickEvent.GetPooled(MouseEvent(EventType.MouseUp, panelPoint, button, clickCount)))
            {
                click.target = el;
                var panel = el.panel;
                el.SendEvent(click);
                UitkEventLog.AfterSend(click, panel);
            }
            return true;
        }

        // ─── Hover / drag primitives ─────────────────────────────────

        /// <summary>Untargeted PointerMove (MouseDrag while <paramref name="dragging"/>) with the pointer state updated: hover / enter / leave follow the point, a captured drag gets the move.</summary>
        public static void Move(IPanel panel, Vector2 panelPoint, int button, bool dragging) =>
            Send(panel.visualTree, PointerMoveEvent.GetPooled(MouseEvent(dragging ? EventType.MouseDrag : EventType.MouseMove, panelPoint, button, 0)), null);

        /// <summary>PointerDown targeted at <paramref name="target"/> (the pick at the start point).</summary>
        public static void Down(VisualElement target, Vector2 panelPoint, int button) =>
            Send(target, PointerDownEvent.GetPooled(MouseEvent(EventType.MouseDown, panelPoint, button, 1)), target);

        /// <summary>Untargeted PointerUp: UI Toolkit hands it to the capturing element, else the element under the point.</summary>
        public static void Up(IPanel panel, Vector2 panelPoint, int button) =>
            Send(panel.visualTree, PointerUpEvent.GetPooled(MouseEvent(EventType.MouseUp, panelPoint, button, 1)), null);

        /// <summary>
        /// After a drag that failed or stopped midway: send the missing PointerUp — to the capturing element while it
        /// is still in the panel, else to the panel root, never to whatever happens to be under the point — and drop
        /// any mouse capture still held, so later real input is not routed to a stale capturer. True when nothing
        /// stays captured.
        /// </summary>
        public static bool EnsureReleased(IPanel panel, Vector2 panelPoint, int button, bool upSent)
        {
            if (panel == null) return true;
            try
            {
                var cap = CapturingElement(panel);
                var to = cap != null && cap.panel == panel ? cap : panel.visualTree;
                if (!upSent && to != null) Send(to, PointerUpEvent.GetPooled(MouseEvent(EventType.MouseUp, panelPoint, button, 1)), to);
            }
            catch { }
            try { if (CapturingElement(panel) != null) panel.ReleasePointer(PointerId.mousePointerId); } catch { }
            return CapturingElement(panel) == null;
        }

        /// <summary>
        /// Why a drag must stop before its next move, or null: the element that captured the pointer on PointerDown
        /// (else the one pressed) left the panel. Further moves and the Up would go to whatever is under the point.
        /// </summary>
        public static string DragAbortReason(IPanel panel, VisualElement pressed, VisualElement capturer)
        {
            if (panel == null || panel.visualTree == null) return "the panel went away";
            if (capturer != null) return capturer.panel != panel ? "the element that captured the pointer left the panel" : null;
            return pressed == null || pressed.panel != panel ? "the pressed element left the panel" : null;
        }

        public sealed class DragReport
        {
            public VisualElement CaptureBefore, CaptureAfterDown;
            /// <summary>The last point a move was sent to (the Up's point).</summary>
            public Vector2 Last;
            /// <summary>Nothing is left captured after the drag.</summary>
            public bool Released;
            /// <summary>Why the drag stopped before its end (DragAbortReason), or null.</summary>
            public string Aborted;
            /// <summary>Events that arrived at the pressed element (UitkArrival).</summary>
            public readonly List<string> Received = new List<string>();
        }

        /// <summary>
        /// A drag as real input does it: PointerDown targeted at <paramref name="pressed"/> (the pick at
        /// <paramref name="start"/>), one untargeted move per <paramref name="stepFrames"/> frames towards
        /// <paramref name="end"/> (UI Toolkit routes them to the capturing element), then the PointerUp. It stops early —
        /// sending nothing more to the point — when the pressed / capturing element leaves the panel, and the pointer is
        /// always released (EnsureReleased), also when a wait throws.
        /// </summary>
        public static async Task<DragReport> Drag(IPanel panel, VisualElement pressed, Vector2 start, Vector2 end, int button, int steps, int stepFrames, Func<int, Task> waitFrames)
        {
            var r = new DragReport { Last = start, CaptureBefore = CapturingElement(panel) };
            bool downSent = false, upSent = false;
            var arrival = new UitkArrival(pressed);
            try
            {
                Move(panel, start, button, dragging: false);
                Down(pressed, start, button);
                downSent = true;
                r.CaptureAfterDown = CapturingElement(panel);
                // One step per frame (or stepFrames): bindings, layout and scheduled control logic run between moves.
                for (var i = 1; i <= steps && r.Aborted == null; i++)
                {
                    await waitFrames(stepFrames);
                    r.Aborted = DragAbortReason(panel, pressed, r.CaptureAfterDown);
                    if (r.Aborted != null) break;
                    r.Last = Vector2.Lerp(start, end, i / (float)steps);
                    Move(panel, r.Last, button, dragging: true);
                }
                if (r.Aborted == null) r.Aborted = DragAbortReason(panel, pressed, r.CaptureAfterDown);
                if (r.Aborted == null)
                {
                    Up(panel, r.Last, button);
                    upSent = true;
                }
            }
            finally
            {
                // Never leave UI Toolkit's pointer capture on the dragged control: later real input would go to it.
                r.Released = !downSent || EnsureReleased(panel, r.Last, button, upSent);
                arrival.Dispose();
                r.Received.AddRange(arrival.Events.Distinct());
            }
            return r;
        }

        /// <summary>The :hover pseudo state of <paramref name="el"/> (internal API), or null when unreadable.</summary>
        public static bool? IsHovered(VisualElement el)
        {
            try
            {
                var v = typeof(VisualElement).GetProperty("pseudoStates", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(el);
                if (v == null) return null;
                return (Convert.ToInt64(v) & Convert.ToInt64(Enum.Parse(v.GetType(), "Hover"))) != 0;
            }
            catch { return null; }
        }
    }

    /// <summary>
    /// Records the target of every pointer / click / navigation / key event dispatched in one panel (trickle-down on
    /// the panel root, so events that fell back to the root or landed in another document sharing the panel are seen
    /// too). An event dispatched to a pointer-capturing element skips its ancestors, root included: the events this
    /// tool sends are added after their dispatch with the target UI Toolkit routed them to (AfterSend).
    /// </summary>
    internal sealed class UitkEventLog : IDisposable
    {
        public struct Entry
        {
            public string Event;
            public VisualElement Target;
        }

        private const int MaxEntries = 400;
        private static readonly List<UitkEventLog> s_Active = new List<UitkEventLog>();
        public readonly List<Entry> Entries = new List<Entry>();
        /// <summary>Event instances recorded since the last AfterSend (pooled events are unique until disposed).</summary>
        private readonly List<EventBase> m_Recent = new List<EventBase>();
        private readonly VisualElement m_Root;
        private readonly IPanel m_Panel;
        private readonly bool m_Moves;
        private bool m_Disposed;

        public UitkEventLog(IPanel panel, bool includeMoves = false)
        {
            m_Panel = panel;
            m_Root = panel?.visualTree;
            m_Moves = includeMoves;
            if (m_Root == null) return;
            s_Active.Add(this);
            m_Root.RegisterCallback<PointerDownEvent>(OnDown, TrickleDown.TrickleDown);
            m_Root.RegisterCallback<PointerUpEvent>(OnUp, TrickleDown.TrickleDown);
            m_Root.RegisterCallback<PointerCancelEvent>(OnCancel, TrickleDown.TrickleDown);
            m_Root.RegisterCallback<ClickEvent>(OnClick, TrickleDown.TrickleDown);
            m_Root.RegisterCallback<NavigationSubmitEvent>(OnSubmit, TrickleDown.TrickleDown);
            m_Root.RegisterCallback<NavigationMoveEvent>(OnNavMove, TrickleDown.TrickleDown);
            m_Root.RegisterCallback<NavigationCancelEvent>(OnNavCancel, TrickleDown.TrickleDown);
            m_Root.RegisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);
            m_Root.RegisterCallback<KeyUpEvent>(OnKeyUp, TrickleDown.TrickleDown);
            if (m_Moves) m_Root.RegisterCallback<PointerMoveEvent>(OnMove, TrickleDown.TrickleDown);
        }

        private void Add(string name, EventBase e)
        {
            if (m_Recent.Count >= 64) m_Recent.RemoveAt(0);
            m_Recent.Add(e);
            if (Entries.Count < MaxEntries) Entries.Add(new Entry { Event = name, Target = e.target as VisualElement });
        }

        /// <summary>After this tool dispatched <paramref name="e"/>: record it in the logs of its panel that did not see it pass the root (a pointer-capture dispatch).</summary>
        public static void AfterSend(EventBase e, IPanel panel)
        {
            if (e == null || panel == null) return;
            foreach (var log in s_Active)
            {
                if (log.m_Panel != panel) continue;
                if (!log.m_Recent.Contains(e) && (log.m_Moves || !(e is PointerMoveEvent)) && log.Entries.Count < MaxEntries)
                    log.Entries.Add(new Entry { Event = e.GetType().Name, Target = e.target as VisualElement });
                log.m_Recent.Clear();
            }
        }

        private void OnDown(PointerDownEvent e) => Add("PointerDownEvent", e);
        private void OnUp(PointerUpEvent e) => Add("PointerUpEvent", e);
        private void OnCancel(PointerCancelEvent e) => Add("PointerCancelEvent", e);
        private void OnClick(ClickEvent e) => Add("ClickEvent", e);
        private void OnSubmit(NavigationSubmitEvent e) => Add("NavigationSubmitEvent", e);
        private void OnNavMove(NavigationMoveEvent e) => Add("NavigationMoveEvent", e);
        private void OnNavCancel(NavigationCancelEvent e) => Add("NavigationCancelEvent", e);
        private void OnKeyDown(KeyDownEvent e) => Add("KeyDownEvent", e);
        private void OnKeyUp(KeyUpEvent e) => Add("KeyUpEvent", e);
        private void OnMove(PointerMoveEvent e) => Add("PointerMoveEvent", e);

        public void Dispose()
        {
            if (m_Disposed || m_Root == null) return;
            m_Disposed = true;
            s_Active.Remove(this);
            m_Root.UnregisterCallback<PointerDownEvent>(OnDown, TrickleDown.TrickleDown);
            m_Root.UnregisterCallback<PointerUpEvent>(OnUp, TrickleDown.TrickleDown);
            m_Root.UnregisterCallback<PointerCancelEvent>(OnCancel, TrickleDown.TrickleDown);
            m_Root.UnregisterCallback<ClickEvent>(OnClick, TrickleDown.TrickleDown);
            m_Root.UnregisterCallback<NavigationSubmitEvent>(OnSubmit, TrickleDown.TrickleDown);
            m_Root.UnregisterCallback<NavigationMoveEvent>(OnNavMove, TrickleDown.TrickleDown);
            m_Root.UnregisterCallback<NavigationCancelEvent>(OnNavCancel, TrickleDown.TrickleDown);
            m_Root.UnregisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);
            m_Root.UnregisterCallback<KeyUpEvent>(OnKeyUp, TrickleDown.TrickleDown);
            if (m_Moves) m_Root.UnregisterCallback<PointerMoveEvent>(OnMove, TrickleDown.TrickleDown);
        }
    }

    /// <summary>
    /// The events that actually ARRIVED at one element (trickle-down on the element itself). UitkEventLog sees an
    /// event at the panel root, before any parent can stop it, so it tells where events were sent; this tells
    /// whether they got there — the difference between "dispatched" and "not_delivered".
    /// </summary>
    internal sealed class UitkArrival : IDisposable
    {
        public readonly List<string> Events = new List<string>();
        private readonly VisualElement m_El;
        private bool m_Disposed;

        public UitkArrival(VisualElement el)
        {
            m_El = el;
            if (el == null) return;
            el.RegisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);
            el.RegisterCallback<KeyUpEvent>(OnKeyUp, TrickleDown.TrickleDown);
            el.RegisterCallback<NavigationMoveEvent>(OnNavMove, TrickleDown.TrickleDown);
            el.RegisterCallback<NavigationSubmitEvent>(OnSubmit, TrickleDown.TrickleDown);
            el.RegisterCallback<NavigationCancelEvent>(OnCancel, TrickleDown.TrickleDown);
            el.RegisterCallback<PointerDownEvent>(OnDown, TrickleDown.TrickleDown);
            el.RegisterCallback<PointerUpEvent>(OnUp, TrickleDown.TrickleDown);
            el.RegisterCallback<PointerMoveEvent>(OnMove, TrickleDown.TrickleDown);
            el.RegisterCallback<ClickEvent>(OnClick, TrickleDown.TrickleDown);
            // Sent to the entered element only (no propagation).
            el.RegisterCallback<PointerEnterEvent>(OnEnter);
        }

        private void Add(string name) { if (Events.Count < 64) Events.Add(name); }
        private void OnKeyDown(KeyDownEvent e) => Add("KeyDownEvent");
        private void OnKeyUp(KeyUpEvent e) => Add("KeyUpEvent");
        private void OnNavMove(NavigationMoveEvent e) => Add("NavigationMoveEvent");
        private void OnSubmit(NavigationSubmitEvent e) => Add("NavigationSubmitEvent");
        private void OnCancel(NavigationCancelEvent e) => Add("NavigationCancelEvent");
        private void OnDown(PointerDownEvent e) => Add("PointerDownEvent");
        private void OnUp(PointerUpEvent e) => Add("PointerUpEvent");
        private void OnMove(PointerMoveEvent e) => Add("PointerMoveEvent");
        private void OnClick(ClickEvent e) => Add("ClickEvent");
        private void OnEnter(PointerEnterEvent e) => Add("PointerEnterEvent");

        public void Dispose()
        {
            if (m_Disposed || m_El == null) return;
            m_Disposed = true;
            m_El.UnregisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);
            m_El.UnregisterCallback<KeyUpEvent>(OnKeyUp, TrickleDown.TrickleDown);
            m_El.UnregisterCallback<NavigationMoveEvent>(OnNavMove, TrickleDown.TrickleDown);
            m_El.UnregisterCallback<NavigationSubmitEvent>(OnSubmit, TrickleDown.TrickleDown);
            m_El.UnregisterCallback<NavigationCancelEvent>(OnCancel, TrickleDown.TrickleDown);
            m_El.UnregisterCallback<PointerDownEvent>(OnDown, TrickleDown.TrickleDown);
            m_El.UnregisterCallback<PointerUpEvent>(OnUp, TrickleDown.TrickleDown);
            m_El.UnregisterCallback<PointerMoveEvent>(OnMove, TrickleDown.TrickleDown);
            m_El.UnregisterCallback<ClickEvent>(OnClick, TrickleDown.TrickleDown);
            m_El.UnregisterCallback<PointerEnterEvent>(OnEnter);
        }
    }
}

#endif
