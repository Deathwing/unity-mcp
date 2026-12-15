#if UNITY_MCP_HAS_UGUI
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace UnityMCP.Runtime
{
    internal static partial class PlayerUgui
    {
        public const string ButtonQueryDescription =
            "Survey active uGUI Buttons or type:Text with exact name. document = root Canvas path, element = GameObject path. " +
            "Returns total, elements, visibility and center hit evidence. Up to 128 matches. Visibility is geometric, not pixel proof.";
        public const string ButtonClickDescription =
            "One synthetic left OnPointerClick on a unique standard uGUI Button. Exact name + document (root Canvas path) required, " +
            "element path optional. Rejects blocked centers. Check the game outcome separately.";

        private const int ControlLimit = 128;
        private sealed class Control
        {
            public MaskableGraphic Label;
            public Button Button;
            public Canvas Canvas;
            public string Document, Path;
            public GameObject Target => Button != null ? Button.gameObject : Label.gameObject;
        }

        private static string Selector(Dictionary<string, object> args, string key, bool required, int max)
        {
            if (args != null && args.TryGetValue(key, out var raw))
            {
                if (raw is string value && !string.IsNullOrWhiteSpace(value) && value.Length <= max) return value;
                throw new PlayerCommandException("INVALID_ARGS", $"Expected a non-empty {key} of at most {max} characters.");
            }
            if (required) throw new PlayerCommandException("INVALID_ARGS", "Pass " + key + " from player_ugui_query.");
            return null;
        }

        // Include disabled Buttons on active objects in uniqueness checks. Never use
        // a result limit or the first hit to break an ambiguous selector.
        private static List<Control> Controls(Dictionary<string, object> args, bool click)
        {
            if (args != null && args.Keys.Any(k => k != PlayerArgs.TimeoutKey && k != "type" && k != "document" && k != "element" && k != "name"))
                throw new PlayerCommandException("INVALID_ARGS", "Use only type, name, document and element for uGUI.");
            var type = Selector(args, "type", false, 16) ?? "Button";
            if (type != "Button" && (click || type != "Text"))
                throw new PlayerCommandException("INVALID_ARGS", "Expected Button, or Text for a named read.");
            var name = Selector(args, "name", click || type == "Text", 128);
            var document = Selector(args, "document", click, 2048);
            var element = Selector(args, "element", false, 2048);
            var list = new List<Control>();
            IEnumerable<Component> all = type == "Button"
                ? (IEnumerable<Component>)FindAll<Button>()
                : FindAll<MaskableGraphic>().Where(g => g != null &&
                    (g.GetType() == typeof(Text) || g.GetType().FullName == "TMPro.TextMeshProUGUI"));
            foreach (var c in all)
            {
                if (c == null || (name != null && c.name != name)) continue;
                var parent = c.GetComponentInParent<Canvas>();
                if (!parent || !parent.rootCanvas) continue;
                var canvas = parent.rootCanvas;
                var doc = PathOf(canvas.gameObject);
                if (document != null && document != doc) continue;
                var path = PathOf(c.gameObject);
                if (element != null && element != path) continue;
                if (doc.Length > 2048 || path.Length > 2048 || c.name.Length > 128 || list.Count == ControlLimit)
                    throw new PlayerCommandException("UI_TRUNCATED", "Too many or oversized uGUI controls. Narrow by document or name.");
                list.Add(new Control { Canvas = canvas, Document = doc, Path = path, Button = c as Button, Label = c as MaskableGraphic });
            }
            return list.OrderBy(c => c.Document, StringComparer.Ordinal).ThenBy(c => c.Path, StringComparer.Ordinal).ToList();
        }

        // Read a label only when the caller requests it. No arbitrary component property probes.
        private static string Caption(MaskableGraphic label)
        {
            if (label is Text text) return text.text;
            return label.GetType().GetProperty("text", typeof(string))?.GetValue(label) as string;
        }

        private static bool OnScreen(Control control, out Vector2 center)
        {
            var target = control.Target;
            var button = control.Button;
            var rt = target.transform as RectTransform;
            var canvas = control.Canvas;
            center = default;
            var visible = rt != null && canvas.isActiveAndEnabled && canvas.targetDisplay == 0 &&
                target.activeInHierarchy && TryScreenRect(rt, out _, out center);
            var graphic = button != null ? button.targetGraphic : control.Label;
            if (graphic != null && (!graphic.isActiveAndEnabled || graphic.color.a <= 0 ||
                graphic.canvasRenderer.GetInheritedAlpha() <= 0 || graphic.canvasRenderer.cull))
                visible = false;
            return visible;
        }

        private static Dictionary<string, object> InspectControl(Control control, out PointerEventData pointer)
        {
            pointer = null;
            var target = control.Target;
            var button = control.Button;
            var visible = OnScreen(control, out var center);
            var enabled = button != null ? button.isActiveAndEnabled && button.IsInteractable() : control.Label.isActiveAndEnabled;
            var row = new Dictionary<string, object> {
                { "name", target.name }, { "type", button != null ? "Button" : "Text" },
                { "document", control.Document }, { "path", control.Path }, { "visible", visible }, { "enabled", enabled }
            };
            if (button == null)
            {
                var value = Caption(control.Label);
                if (value == null || value.Length > 512)
                    throw new PlayerCommandException("TEXT_UNAVAILABLE", "Cannot read this text as a single value of at most 512 characters.");
                row["text"] = value;
                return row;
            }
            row["clickableAtCenter"] = false;
            if (!visible || !enabled) return row;
            row["center"] = PlayerArgs.Xy(center);
            if (button.GetType() != typeof(Button)) row["blockedBy"] = "custom_button";
            else if (!new Rect(0, 0, Screen.width, Screen.height).Contains(center)) row["blockedBy"] = "outside_screen";
            else
            {
                var probe = Probe(center);
                if (!probe.HasEventSystem) row["blockedBy"] = "no_event_system";
                else if (!probe.TopHit) row["blockedBy"] = "no_hit";
                else
                {
                    var top = ((List<RaycastResult>)probe.Hits)[0];
                    var hit = top.gameObject;
                    var down = ExecuteEvents.GetEventHandler<IPointerDownHandler>(hit);
                    if (probe.TopHitIsPanel || !(top.module is GraphicRaycaster) || down != target ||
                        ExecuteEvents.GetEventHandler<IPointerClickHandler>(hit) != target)
                        row["blockedBy"] = probe.TopHitPath;
                    else
                    {
                        pointer = new PointerEventData(ActiveEventSystem()) {
                            position = center, pressPosition = center, button = PointerEventData.InputButton.Left,
                            clickCount = 1, pointerCurrentRaycast = top, pointerPressRaycast = top
                        };
                        row["clickableAtCenter"] = true;
                    }
                }
            }
            return row;
        }

        internal static object QueryButtons(Dictionary<string, object> args)
        {
            var controls = Controls(args, false);
            var elements = controls.Select(c => InspectControl(c, out _)).ToList();
            return new Dictionary<string, object> { { "total", elements.Count }, { "elements", elements } };
        }

        internal static object ClickButton(Dictionary<string, object> args)
        {
            var controls = Controls(args, true);
            if (controls.Count != 1)
                throw new PlayerCommandException(controls.Count == 0 ? "CONTROL_NOT_FOUND" : "AMBIGUOUS_CONTROL",
                    $"Expected one active uGUI Button, found {controls.Count}. No input sent.");
            var item = controls[0];
            var row = InspectControl(item, out var pointer);
            // Raycasters can run project code. Re-check identity and state before dispatch.
            var fresh = Controls(args, true);
            if (pointer == null || fresh.Count != 1 || fresh[0].Button != item.Button || !item.Button ||
                fresh[0].Canvas != item.Canvas || !OnScreen(fresh[0], out var center) || center != pointer.position ||
                !ActiveEventSystem() || !pointer.pointerCurrentRaycast.isValid ||
                !item.Button.isActiveAndEnabled || !item.Button.IsInteractable() || fresh[0].Path != item.Path)
                throw new PlayerCommandException("CONTROL_NOT_READY", "No unique, reachable center. No input sent.", row);
            item.Button.OnPointerClick(pointer);
            return new Dictionary<string, object> { { "element", row }, { "dispatched", true }, { "method", "Button.OnPointerClick" } };
        }
    }
}
#endif
