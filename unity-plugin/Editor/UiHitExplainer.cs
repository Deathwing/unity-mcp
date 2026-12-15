// UiHitExplainer — turns the facts of a UI hit test into the plain-language
// `explanation` ui_interact returns: who actually receives a click at a
// point, and why something else does not (blocked, not raycastable, not
// interactable, no EventSystem, wrong input module …).
//
// Identity: objects are compared by their object id (ToolRegistry.GetObjectId
// — EntityId on 6000.5+, InstanceID before) whenever the facts carry ids, so
// two objects with the same hierarchy path (two "Dialog(Clone)/OK" instances)
// are never confused; hierarchy paths are for display only. Facts without ids
// (hand-built in tests) fall back to path comparison.
//
// Pure: works on UiHitFacts (strings, ints, flags) gathered by UiHitTester,
// so the reasoning is unit-tested without canvases or play mode.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

namespace UnityMCP
{
    internal sealed class UiHitEntry
    {
        public string Path;
        /// <summary>Object id of the hit GameObject (null when unknown).</summary>
        public string Id;
        /// <summary>Object ids of the hit's ancestors, parent first (null when unknown).</summary>
        public List<string> AncestorIds;
        public string Raycaster;
        public int SortingOrder;
        public int Depth;
        /// <summary>Nearest ancestor-or-self handling IPointerClickHandler / IPointerDownHandler (null when none).</summary>
        public string ClickHandlerPath;
        public string ClickHandlerId;
        public string DownHandlerPath;
        public string DownHandlerId;
        /// <summary>True for UI Toolkit panel hits (PanelRaycaster).</summary>
        public bool IsUiToolkit;
    }

    internal sealed class UiHitFacts
    {
        public bool PointOnScreen = true;
        public string ScreenSize;
        public bool HasEventSystem = true;
        public bool EventSystemEnabled = true;
        public string InputModule;
        public string InputModuleProblem;
        public readonly List<UiHitEntry> Hits = new List<UiHitEntry>();
        /// <summary>The GameObject that receives pointerClick (null when nothing handles it).</summary>
        public string ClickReceiver;
        public string ClickReceiverId;
        public string DownReceiver;
        public string DownReceiverId;
        public string ReceiverSelectableType;
        /// <summary>null when the receiver is not a Selectable.</summary>
        public bool? ReceiverInteractable;
        public string NotInteractableReason;
        /// <summary>Graphics under the point that were NOT hit, with the reason ("Overlay/Label: raycastTarget is off").</summary>
        public readonly List<string> IgnoredUnderPoint = new List<string>();
        /// <summary>Optional: the object the caller wanted to hit.</summary>
        public string Target;
        public string TargetId;
        /// <summary>Object ids of the target's ancestors, parent first (null when unknown).</summary>
        public List<string> TargetAncestorIds;
        public string TargetNotHitReason;
        /// <summary>Topmost UI Toolkit element picked at the point (panel.Pick), "path (UIDocument X)"; null when none.</summary>
        public string UitkPicked;
        /// <summary>The control that handles a click on it (a Button around a picked Label), "path (UIDocument X)"; null when none or the picked element itself.</summary>
        public string UitkReceiver;
        /// <summary>False when the picked element's control is disabled (enabledInHierarchy false).</summary>
        public bool UitkReceiverEnabled = true;
    }

    internal static class UiHitExplainer
    {
        /// <summary>Same object: by id when both sides have one, else by path.</summary>
        internal static bool Same(string idA, string pathA, string idB, string pathB)
        {
            if (!string.IsNullOrEmpty(idA) && !string.IsNullOrEmpty(idB)) return idA == idB;
            return pathA != null && pathA == pathB;
        }

        /// <summary>Index of the first hit at or under the facts' target (by id when known, else by path); -1 when none.</summary>
        public static int IndexOfTarget(UiHitFacts f)
        {
            if (string.IsNullOrEmpty(f.TargetId)) return IndexOfTarget(f, f.Target);
            for (var i = 0; i < f.Hits.Count; i++)
            {
                var h = f.Hits[i];
                if (h.Id == f.TargetId || (h.AncestorIds != null && h.AncestorIds.Contains(f.TargetId))) return i;
            }
            return -1;
        }

        /// <summary>Index of the first hit at or under <paramref name="path"/> (the path itself or a descendant); -1 when none. Path-only: prefer <see cref="IndexOfTarget(UiHitFacts)"/>.</summary>
        public static int IndexOfTarget(UiHitFacts f, string path)
        {
            if (string.IsNullOrEmpty(path)) return -1;
            for (var i = 0; i < f.Hits.Count; i++)
            {
                var p = f.Hits[i].Path;
                if (p == path || (p != null && p.StartsWith(path + "/", System.StringComparison.Ordinal))) return i;
            }
            return -1;
        }

        /// <summary>True when the click at this point lands on the target (it, or its handler, receives it).</summary>
        public static bool TargetReceives(UiHitFacts f)
        {
            if (!string.IsNullOrEmpty(f.TargetId))
            {
                if (f.TargetId == f.ClickReceiverId || f.TargetId == f.DownReceiverId) return true;
                // The target is a child of the receiving handler (e.g. a Button's Text) and is the top hit.
                return !string.IsNullOrEmpty(f.ClickReceiverId) && f.TargetAncestorIds != null
                       && f.TargetAncestorIds.Contains(f.ClickReceiverId) && IndexOfTarget(f) == 0;
            }
            if (string.IsNullOrEmpty(f.Target)) return false;
            if (f.ClickReceiver == f.Target || f.DownReceiver == f.Target) return true;
            return f.ClickReceiver != null && f.Target.StartsWith(f.ClickReceiver + "/", System.StringComparison.Ordinal) && IndexOfTarget(f, f.Target) == 0;
        }

        /// <summary>
        /// Display name: the path, plus "[id …]" when another object in these
        /// facts has the same path but a different id (so the text can tell
        /// two "Dialog(Clone)/OK" instances apart).
        /// </summary>
        internal static string Name(UiHitFacts f, string path, string id)
        {
            if (path == null || string.IsNullOrEmpty(id)) return path;
            return SamePathOtherId(f, path, id) ? $"{path} [id {id}]" : path;
        }

        private static bool SamePathOtherId(UiHitFacts f, string path, string id)
        {
            bool Other(string p, string i) => p == path && !string.IsNullOrEmpty(i) && i != id;
            if (Other(f.Target, f.TargetId) || Other(f.ClickReceiver, f.ClickReceiverId) || Other(f.DownReceiver, f.DownReceiverId)) return true;
            foreach (var h in f.Hits)
                if (Other(h.Path, h.Id) || Other(h.ClickHandlerPath, h.ClickHandlerId) || Other(h.DownHandlerPath, h.DownHandlerId)) return true;
            return false;
        }

        private static string ReceiverName(UiHitFacts f) =>
            f.ClickReceiver != null ? Name(f, f.ClickReceiver, f.ClickReceiverId) : Name(f, f.DownReceiver, f.DownReceiverId);

        /// <summary>
        /// True when a player's click at the point goes to the UI Toolkit element picked there:
        /// nothing uGUI/physics is in front of it, its panel is the top EventSystem hit, or there is
        /// no (enabled) EventSystem — then UI Toolkit's own event system drives runtime panels and
        /// uGUI hits get no player input at all.
        /// </summary>
        public static bool UitkTakesClick(UiHitFacts f) =>
            f.UitkPicked != null && (f.Hits.Count == 0 || f.Hits[0].IsUiToolkit || !f.HasEventSystem || !f.EventSystemEnabled);

        private static string UitkName(UiHitFacts f) => f.UitkReceiver ?? f.UitkPicked;

        /// <summary>One verdict line — what a click here does — for result summaries.</summary>
        public static string Verdict(UiHitFacts f)
        {
            if (!f.PointOnScreen) return "off-screen";
            if (UitkTakesClick(f))
                return f.UitkReceiverEnabled ? $"UI Toolkit receives the click ({UitkName(f)})" : $"UI Toolkit {UitkName(f)} receives it but is disabled";
            if (f.Hits.Count == 0) return "nothing is hit";
            if (f.Hits[0].IsUiToolkit) return "UI Toolkit receives the click";
            if (f.ClickReceiver == null && f.DownReceiver == null) return $"blocked by {Name(f, f.Hits[0].Path, f.Hits[0].Id)} (no click handler)";
            var receiver = ReceiverName(f);
            if (f.ReceiverInteractable == false) return $"{receiver} receives it but is not interactable";
            return $"{receiver} receives the click";
        }

        public static List<string> Build(UiHitFacts f)
        {
            var lines = new List<string>();
            if (!f.PointOnScreen)
                lines.Add($"The point is outside the screen{(f.ScreenSize != null ? $" ({f.ScreenSize})" : "")}: nothing can receive it.");

            var uitk = UitkTakesClick(f);
            // Only uGUI needs an EventSystem: without one, runtime UI Toolkit panels are driven by
            // UI Toolkit's own event system, so for a pure UI Toolkit point that is not a problem.
            var uguiConcerned = !uitk || f.Hits.Any(h => !h.IsUiToolkit) || !string.IsNullOrEmpty(f.Target) || !string.IsNullOrEmpty(f.TargetId);
            if (!f.HasEventSystem)
                lines.Add(uguiConcerned
                    ? "No EventSystem in the loaded scenes: uGUI never receives pointer input from the player (ui_interact click still dispatches directly, simulate_input clicks will not reach uGUI)."
                    : "No EventSystem: fine for UI Toolkit — runtime panels then take pointer input through UI Toolkit's own event system (only uGUI needs an EventSystem).");
            else if (!f.EventSystemEnabled)
                lines.Add(uguiConcerned
                    ? "The EventSystem is disabled: uGUI receives no pointer input."
                    : "The EventSystem is disabled: UI Toolkit panels fall back to UI Toolkit's own event system; uGUI receives no pointer input.");
            if (!string.IsNullOrEmpty(f.InputModuleProblem))
                lines.Add(f.InputModuleProblem);

            if (uitk && (f.Hits.Count == 0 || !f.Hits[0].IsUiToolkit))
            {
                // No EventSystem raycast decides this click: UI Toolkit picks it in its panel.
                lines.Add(UitkLine(f, "UI Toolkit takes the click: "));
                if (f.Hits.Count > 0)
                    lines.Add($"The {f.Hits.Count} uGUI/physics hit(s) under the point (top: {Name(f, f.Hits[0].Path, f.Hits[0].Id)}) get no player input without an enabled EventSystem.");
                if (f.IgnoredUnderPoint.Count > 0)
                    lines.Add("Also under the point but ignored by raycasts: " + string.Join("; ", f.IgnoredUnderPoint) + ".");
                AppendTarget(f, lines);
                return lines;
            }

            if (f.Hits.Count == 0)
            {
                lines.Add("No raycastable UI element or physics collider is under the point, so a click here hits nothing.");
                if (f.IgnoredUnderPoint.Count > 0)
                    lines.Add("Under the point but ignored by raycasts: " + string.Join("; ", f.IgnoredUnderPoint) + ".");
                AppendTarget(f, lines);
                AppendUitk(f, lines);
                return lines;
            }

            var top = f.Hits[0];
            var topName = Name(f, top.Path, top.Id);
            lines.Add($"Top hit: {topName} ({top.Raycaster}, sortingOrder {top.SortingOrder}, depth {top.Depth}){(f.Hits.Count > 1 ? $", in front of {f.Hits.Count - 1} more hit(s)" : "")}.");

            var hasReceiver = f.ClickReceiver != null || f.DownReceiver != null;
            if (top.IsUiToolkit)
            {
                lines.Add("That is a UI Toolkit panel: its PanelEventHandler forwards the click to the UI Toolkit element under the point; uGUI objects behind it do not get it.");
                if (f.UitkPicked != null) lines.Add(UitkLine(f, ""));
                if (f.IgnoredUnderPoint.Count > 0)
                    lines.Add("Also under the point but ignored by raycasts: " + string.Join("; ", f.IgnoredUnderPoint) + ".");
                AppendTarget(f, lines);
                return lines;
            }
            if (!hasReceiver)
            {
                lines.Add($"Neither {topName} nor any of its parents handles pointer down/click, so the click does nothing — {topName} still blocks every hit behind it.");
                var below = f.Hits.Skip(1).FirstOrDefault(h => h.ClickHandlerPath != null || h.DownHandlerPath != null);
                if (below != null)
                {
                    var belowName = below.ClickHandlerPath != null ? Name(f, below.ClickHandlerPath, below.ClickHandlerId) : Name(f, below.DownHandlerPath, below.DownHandlerId);
                    lines.Add($"Behind it, {belowName} would handle the click; it is blocked by {topName} (turn off raycastTarget on its Graphic, set blocksRaycasts=false on a CanvasGroup, or move it behind).");
                }
            }
            else
            {
                var receiver = ReceiverName(f);
                var receiverIsTop = f.ClickReceiver != null
                    ? Same(f.ClickReceiverId, f.ClickReceiver, top.Id, top.Path)
                    : Same(f.DownReceiverId, f.DownReceiver, top.Id, top.Path);
                var via = receiverIsTop ? "" : $" (the nearest handler above the top hit {topName})";
                if (f.ClickReceiver != null && f.DownReceiver != null && !Same(f.ClickReceiverId, f.ClickReceiver, f.DownReceiverId, f.DownReceiver))
                    lines.Add($"Pointer down goes to {Name(f, f.DownReceiver, f.DownReceiverId)}, click to {Name(f, f.ClickReceiver, f.ClickReceiverId)}{via}.");
                else
                    lines.Add($"The click goes to {receiver}{via}{(f.ReceiverSelectableType != null ? $" [{f.ReceiverSelectableType}]" : "")}.");
                if (f.ReceiverInteractable == false)
                    lines.Add($"…but {receiver} is not interactable ({f.NotInteractableReason ?? "Selectable.IsInteractable() is false"}): it receives the event and ignores it — onClick will not fire.");
            }

            if (f.IgnoredUnderPoint.Count > 0)
                lines.Add("Also under the point but ignored by raycasts: " + string.Join("; ", f.IgnoredUnderPoint) + ".");
            AppendTarget(f, lines);
            AppendUitk(f, lines);
            return lines;
        }

        private static void AppendTarget(UiHitFacts f, List<string> lines)
        {
            if (string.IsNullOrEmpty(f.Target) && string.IsNullOrEmpty(f.TargetId)) return;
            var target = Name(f, f.Target, f.TargetId) ?? $"[id {f.TargetId}]";
            if (TargetReceives(f))
            {
                lines.Add($"Target {target} receives the click at this point.");
                return;
            }
            var idx = IndexOfTarget(f);
            if (idx > 0)
            {
                var blocker = f.Hits[0];
                lines.Add($"Target {target} is under the point (hit #{idx}) but BLOCKED by {Name(f, blocker.Path, blocker.Id)}, which is in front ({blocker.Raycaster}, sortingOrder {blocker.SortingOrder}, depth {blocker.Depth} vs the target's sortingOrder {f.Hits[idx].SortingOrder}, depth {f.Hits[idx].Depth}).");
            }
            else if (idx == 0)
                lines.Add($"Target {target} is the top hit, but no click handler on it or its parents receives the click.");
            else
                lines.Add($"Target {target} is not hit at this point: {f.TargetNotHitReason ?? "it has no raycastable Graphic/Collider under the point"}.");
        }

        /// <summary>"{prefix}X is the topmost pickable UI Toolkit element … handled by Button Y" (+ disabled warning).</summary>
        private static string UitkLine(UiHitFacts f, string prefix)
        {
            var line = $"{prefix}{f.UitkPicked} is the topmost pickable UI Toolkit element at the point (panel.Pick)";
            if (f.UitkReceiver != null) line += $", inside {f.UitkReceiver}, which handles the click";
            line += ".";
            if (!f.UitkReceiverEnabled) line += $" …but {UitkName(f)} is disabled (enabledInHierarchy false): it ignores pointer input.";
            return line;
        }

        private static void AppendUitk(UiHitFacts f, List<string> lines)
        {
            if (string.IsNullOrEmpty(f.UitkPicked)) return;
            // Reached only when a uGUI/physics hit in front decides the click.
            lines.Add($"UI Toolkit element under the point, behind that hit (it does not get the click): {UitkName(f)}.");
        }
    }
}

#endif
