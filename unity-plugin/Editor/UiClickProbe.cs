// UiClickProbe — tells whether a ui_interact click ACTIVATED its target, not
// just whether events were sent or input was queued. A UI Toolkit control gets
// temporary trickle-down callbacks (PointerDown/PointerUp/Click/
// NavigationSubmit) plus Button.clicked / Toggle value-change listeners; a
// uGUI Button/Toggle gets a temporary runtime listener. Everything is removed
// on Dispose: the game's own handlers run as before and nothing is serialized.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;

using UnityEngine;
using UnityEngine.UIElements;

#if UNITY_MCP_HAS_UGUI
using UguiButton = UnityEngine.UI.Button;
using UguiToggle = UnityEngine.UI.Toggle;
#endif

namespace UnityMCP
{
    internal interface IUiClickProbe : IDisposable
    {
        /// <summary>true = the target reacted, false = it did not, null = there is nothing to observe on it.</summary>
        bool? Activated { get; }

        /// <summary>Adds observed / activated / activation to a result.</summary>
        void Report(Dictionary<string, object> d);
    }

    internal sealed class UitkClickProbe : IUiClickProbe
    {
        /// <summary>The observed control: the receiver of the clicked element (a Button around a Label), else the element.</summary>
        public readonly VisualElement Target;
        private readonly string m_Description;
        private readonly Button m_Button;
        private readonly Toggle m_Toggle;
        private bool m_Disposed;

        public int PointerDown { get; private set; }
        public int PointerUp { get; private set; }
        public int Click { get; private set; }
        public int Submit { get; private set; }
        public int Clicked { get; private set; }
        public int Changed { get; private set; }

        public UitkClickProbe(VisualElement el, string description = null)
        {
            Target = UitkSupport.ReceiverOf(el) ?? el;
            m_Description = description ?? Target.GetType().Name + (string.IsNullOrEmpty(Target.name) ? "" : "#" + Target.name);
            // Trickle-down on the control sees events aimed at it or anything inside it.
            Target.RegisterCallback<PointerDownEvent>(OnDown, TrickleDown.TrickleDown);
            Target.RegisterCallback<PointerUpEvent>(OnUp, TrickleDown.TrickleDown);
            Target.RegisterCallback<ClickEvent>(OnClick, TrickleDown.TrickleDown);
            Target.RegisterCallback<NavigationSubmitEvent>(OnSubmit, TrickleDown.TrickleDown);
            if (Target is Button b)
            {
                m_Button = b;
                b.clicked += OnClicked;
            }
            else if (Target is Toggle t)
            {
                m_Toggle = t;
                t.RegisterValueChangedCallback(OnChanged);
            }
        }

        private void OnDown(PointerDownEvent e) => PointerDown++;
        private void OnUp(PointerUpEvent e) => PointerUp++;
        private void OnClick(ClickEvent e) => Click++;
        private void OnSubmit(NavigationSubmitEvent e) => Submit++;
        private void OnClicked() => Clicked++;
        private void OnChanged(ChangeEvent<bool> e) => Changed++;

        /// <summary>Pointer or submit events reached the control (whether or not it then acted on them).</summary>
        public bool Delivered => PointerDown + PointerUp + Click + Submit > 0;

        public bool? Activated
        {
            get
            {
                if (m_Button != null) return Clicked > 0;
                if (m_Toggle != null) return Changed > 0;
                return Click + PointerUp + Submit > 0;
            }
        }

        public void Report(Dictionary<string, object> d)
        {
            var observed = new Dictionary<string, object>
            {
                { "element", m_Description },
                { "pointerDown", (long)PointerDown },
                { "pointerUp", (long)PointerUp },
                { "click", (long)Click }
            };
            if (Submit > 0) observed["navigationSubmit"] = (long)Submit;
            if (m_Button != null) observed["buttonClicked"] = (long)Clicked;
            if (m_Toggle != null) observed["toggleChanged"] = (long)Changed;
            d["observed"] = observed;
            var a = Activated == true;
            d["activated"] = a;
            d["activation"] = m_Button != null
                ? (a ? "Button.clicked fired" : Delivered ? "the Button received the events but Button.clicked did not fire" : "the Button received no events")
                : m_Toggle != null
                    ? (a ? "Toggle value changed" : Delivered ? "the Toggle received the events but its value did not change" : "the Toggle received no events")
                    : (a ? "the element received the click events (no Button/Toggle to observe: its own handlers ran — verify the state they should change)" : "the element received no click events");
        }

        public void Dispose()
        {
            if (m_Disposed) return;
            m_Disposed = true;
            Target.UnregisterCallback<PointerDownEvent>(OnDown, TrickleDown.TrickleDown);
            Target.UnregisterCallback<PointerUpEvent>(OnUp, TrickleDown.TrickleDown);
            Target.UnregisterCallback<ClickEvent>(OnClick, TrickleDown.TrickleDown);
            Target.UnregisterCallback<NavigationSubmitEvent>(OnSubmit, TrickleDown.TrickleDown);
            if (m_Button != null) m_Button.clicked -= OnClicked;
            if (m_Toggle != null) m_Toggle.UnregisterValueChangedCallback(OnChanged);
        }
    }

#if UNITY_MCP_HAS_UGUI
    internal sealed class UguiClickProbe : IUiClickProbe
    {
        private readonly GameObject m_Go;
        private readonly UguiButton m_Button;
        private readonly UguiToggle m_Toggle;
        private int m_Clicked;
        private int m_Changed;
        private bool m_Disposed;

        /// <summary>A probe on the GameObject that receives the click (its Button/Toggle), or null for none.</summary>
        public static UguiClickProbe For(GameObject receiver) => receiver != null ? new UguiClickProbe(receiver) : null;

        private UguiClickProbe(GameObject go)
        {
            m_Go = go;
            m_Button = go.GetComponent<UguiButton>();
            if (m_Button != null) m_Button.onClick.AddListener(OnClicked);
            else
            {
                m_Toggle = go.GetComponent<UguiToggle>();
                if (m_Toggle != null) m_Toggle.onValueChanged.AddListener(OnChanged);
            }
        }

        private void OnClicked() => m_Clicked++;
        private void OnChanged(bool _) => m_Changed++;

        public bool? Activated => m_Button != null ? m_Clicked > 0 : m_Toggle != null ? m_Changed > 0 : (bool?)null;

        public void Report(Dictionary<string, object> d)
        {
            var observed = new Dictionary<string, object> { { "gameObject", UiHitTester.PathOf(m_Go) } };
            if (m_Button != null) observed["buttonOnClick"] = (long)m_Clicked;
            if (m_Toggle != null) observed["toggleChanged"] = (long)m_Changed;
            d["observed"] = observed;
            var a = Activated;
            d["activated"] = a;
            d["activation"] = m_Button != null ? (a == true ? "Button.onClick fired" : "Button.onClick did not fire")
                : m_Toggle != null ? (a == true ? "Toggle value changed" : "Toggle value did not change")
                : $"not observable: {m_Go.name} has no Button/Toggle — verify the state its click handler should change";
        }

        public void Dispose()
        {
            if (m_Disposed) return;
            m_Disposed = true;
            if (m_Button != null) m_Button.onClick.RemoveListener(OnClicked);
            if (m_Toggle != null) m_Toggle.onValueChanged.RemoveListener(OnChanged);
        }
    }
#endif
}

#endif
