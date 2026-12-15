using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityMCP.ScreenFlows
{
    // Binds an authored focus order to the same Button instances used by touch.
    // Dispose unregisters callbacks on the retained root.
    public sealed class ScreenFocus : IDisposable
    {
        readonly VisualElement root;
        readonly ScreenNavigator navigator;
        readonly Action cancel;
        readonly List<Button> controls = new List<Button>();
        int generation;

        public ScreenFocus(VisualElement root, ScreenNavigator navigator, Action cancel)
        {
            this.root = root;
            this.navigator = navigator;
            this.cancel = cancel;
            root.RegisterCallback<NavigationMoveEvent>(Move, TrickleDown.TrickleDown);
            root.RegisterCallback<NavigationCancelEvent>(Cancel, TrickleDown.TrickleDown);
            root.RegisterCallback<KeyDownEvent>(Key, TrickleDown.TrickleDown);
        }

        public void Begin()
        {
            generation++;
            controls.Clear();
        }

        public Button Button(string id, string label, Action click, bool enabled = true)
        {
            var button = new Button(click) { name = id, text = label, focusable = true, tabIndex = 0 };
            button.SetEnabled(enabled);
            button.style.whiteSpace = WhiteSpace.Normal;
            controls.Add(button);
            string page = navigator.Current.id;
            button.RegisterCallback<FocusInEvent>(_ =>
            {
                if (page == navigator.Current.id) navigator.RememberFocus(id);
            });
            button.RegisterCallback<PointerDownEvent>(_ => button.Focus());
            return button;
        }

        public void Restore(string preferredId = null)
        {
            int scheduled = generation;
            root.schedule.Execute(() =>
            {
                if (generation != scheduled) return;
                var first = controls.FirstOrDefault(b => b.enabledInHierarchy && b.name == navigator.FocusId)
                    ?? controls.FirstOrDefault(b => b.enabledInHierarchy && b.name == preferredId)
                    ?? controls.FirstOrDefault(b => b.enabledInHierarchy);
                first?.Focus();
            });
        }

        void Move(NavigationMoveEvent evt)
        {
            bool forward = evt.direction == NavigationMoveEvent.Direction.Down || evt.direction == NavigationMoveEvent.Direction.Right;
            bool backward = evt.direction == NavigationMoveEvent.Direction.Up || evt.direction == NavigationMoveEvent.Direction.Left;
            if (!forward && !backward) return;
            var enabled = controls.Where(b => b.enabledInHierarchy).ToList();
            if (enabled.Count == 0) return;
            int index = enabled.IndexOf(root.panel?.focusController.focusedElement as Button);
            var next = enabled[index < 0 ? 0 : (index + (forward ? 1 : -1) + enabled.Count) % enabled.Count];
            next.Focus();
            next.GetFirstAncestorOfType<ScrollView>()?.ScrollTo(next);
            Consume(evt);
        }

        void Consume(EventBase evt)
        {
#if UNITY_6000_0_OR_NEWER
            root.panel?.focusController.IgnoreEvent(evt);
#else
            evt.PreventDefault();
#endif
            evt.StopImmediatePropagation();
        }

        void Cancel(NavigationCancelEvent evt) { Consume(evt); cancel?.Invoke(); }
        void Key(KeyDownEvent evt)
        {
            if (evt.keyCode != KeyCode.Escape) return;
            Consume(evt); cancel?.Invoke();
        }

        public void Dispose()
        {
            Begin();
            root.UnregisterCallback<NavigationMoveEvent>(Move, TrickleDown.TrickleDown);
            root.UnregisterCallback<NavigationCancelEvent>(Cancel, TrickleDown.TrickleDown);
            root.UnregisterCallback<KeyDownEvent>(Key, TrickleDown.TrickleDown);
        }

        public static void SafeArea(VisualElement element, Rect safe, float width, float height)
        {
            if (width <= 0 || height <= 0) return;
            element.style.left = Length.Percent(100 * Mathf.Clamp01(safe.xMin / width));
            element.style.right = Length.Percent(100 * Mathf.Clamp01(1 - safe.xMax / width));
            element.style.top = Length.Percent(100 * Mathf.Clamp01(1 - safe.yMax / height));
            element.style.bottom = Length.Percent(100 * Mathf.Clamp01(safe.yMin / height));
        }
    }
}
