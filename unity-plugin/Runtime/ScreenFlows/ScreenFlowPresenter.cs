using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UIElements;

namespace UnityMCP.ScreenFlows
{
    [RequireComponent(typeof(UIDocument))]
    public sealed class ScreenFlowPresenter : MonoBehaviour
    {
        public ScreenFlowDefinition definition;
        public UnityEvent<string> onCommand = new UnityEvent<string>();
        public UnityEvent<string> onScreenChanged = new UnityEvent<string>();
        readonly Dictionary<string, string> values = new Dictionary<string, string>();
        ScreenNavigator navigator;
        ScreenFocus focus;
        VisualElement surface;
        Rect lastSafe;
        Vector2Int lastSize;

        void OnEnable()
        {
            if (!definition) return;
            navigator = definition.Open();
            var root = GetComponent<UIDocument>().rootVisualElement;
            surface = new VisualElement { name = "screen-flow" };
            surface.style.position = Position.Absolute;
            root.Add(surface);
            focus = new ScreenFocus(surface, navigator, () => navigator.Back());
            navigator.Changed += Draw;
            Update();
            Draw();
        }

        void OnDisable()
        {
            if (navigator != null) navigator.Changed -= Draw;
            focus?.Dispose();
            surface?.RemoveFromHierarchy();
            surface = null;
            navigator = null;
        }

        void Update()
        {
            var size = new Vector2Int(Screen.width, Screen.height);
            if (surface == null || (lastSafe == Screen.safeArea && size == lastSize && surface.style.left.keyword != StyleKeyword.Null)) return;
            lastSize = size;
            lastSafe = Screen.safeArea;
            ScreenFocus.SafeArea(surface, lastSafe, size.x, size.y);
        }

        public void SetValue(string key, string value)
        {
            values[key] = value;
            if (surface == null) return;
            foreach (var control in navigator.Current.controls)
                if (control.binding == key && surface.Q<Label>(control.id) is Label label)
                    label.text = control.label + "  " + value;
        }

        public void Navigate(string page) => navigator?.Navigate(page);
        public void Back() => navigator?.Back();

        void Draw()
        {
            focus.Begin();
            surface.Clear();
            var scroll = new ScrollView();
            surface.Add(scroll);
            var page = navigator.Current;
            scroll.Add(new Label(page.title) { name = "screen-title" });
            foreach (var control in page.controls)
            {
                if (!string.IsNullOrEmpty(control.binding))
                {
                    values.TryGetValue(control.binding, out string value);
                    scroll.Add(new Label(control.label + "  " + value) { name = control.id });
                }
                else
                {
                    var button = focus.Button(control.id, control.label, () =>
                    {
                        if (!string.IsNullOrEmpty(control.to)) navigator.Navigate(control.to);
                        else if (control.command == "back") navigator.Back();
                        else onCommand.Invoke(control.command);
                    });
                    button.style.minHeight = 48;
                    scroll.Add(button);
                }
            }
            focus.Restore();
            onScreenChanged.Invoke(page.id);
        }
    }
}
