using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;

namespace UnityMCP.ScreenFlows
{
    [Serializable]
    public sealed class FlowControl
    {
        public string id;
        public string label;
        public string to;
        public string command;
        public string binding;
    }

    [Serializable]
    public sealed class FlowPage
    {
        public string id;
        public string title;
        public FlowControl[] controls;
    }

    [Serializable]
    public sealed class FlowLayout
    {
        public string start;
        public FlowPage[] pages;
    }

    [CreateAssetMenu(menuName = "UI Toolkit/Screen Flow", fileName = "ScreenFlow")]
    public sealed class ScreenFlowDefinition : ScriptableObject
    {
        public FlowLayout layout;
        public ScreenNavigator Open() => new ScreenNavigator(layout);
    }

    // Navigation has no dependency on Unity's input system, Editor, or game code.
    public sealed class ScreenNavigator
    {
        static readonly Regex Identifier = new Regex(@"\A[a-z][a-z0-9_]{0,47}\z");
        readonly Dictionary<string, FlowPage> pages = new Dictionary<string, FlowPage>(StringComparer.Ordinal);
        readonly List<string> stack = new List<string>();
        readonly Dictionary<string, string> focus = new Dictionary<string, string>();
        public FlowPage Current => pages[stack[stack.Count - 1]];
        public bool CanGoBack => stack.Count > 1;
        public string FocusId => focus.TryGetValue(Current.id, out var saved) ? saved : "";
        public event Action Changed;

        public ScreenNavigator(FlowLayout layout)
        {
            if (layout == null || layout.pages == null || layout.pages.Length < 1 || layout.pages.Length > 32)
                throw new ArgumentException("Supply 1–32 screens.");
            layout = JsonUtility.FromJson<FlowLayout>(JsonUtility.ToJson(layout));
            foreach (var page in layout.pages)
            {
                if (page == null || !ValidId(page.id) || pages.ContainsKey(page.id) || string.IsNullOrWhiteSpace(page.title) || page.title.Length > 256)
                    throw new ArgumentException("Each screen needs a unique identifier and a title.");
                pages.Add(page.id, page);
                if (page.controls == null || page.controls.Length > 64) throw new ArgumentException("Supply up to 64 controls on " + page.id);
                var ids = new HashSet<string>();
                foreach (var c in page.controls)
                {
                    if (c == null || !ValidId(c.id) || !ids.Add(c.id) || string.IsNullOrWhiteSpace(c.label) || c.label.Length > 512)
                        throw new ArgumentException("Each control needs a unique identifier and a label on " + page.id);
                    var actions = new[] { c.to, c.command, c.binding }.Where(x => !string.IsNullOrEmpty(x)).ToArray();
                    if (actions.Length != 1 || !ValidId(actions[0]))
                        throw new ArgumentException("Choose one destination, command or value binding for " + c.id);
                }
            }
            if (!ValidId(layout.start) || !pages.ContainsKey(layout.start)) throw new ArgumentException("Unknown start screen.");
            foreach (var c in pages.Values.SelectMany(p => p.controls))
                if (!string.IsNullOrEmpty(c.to) && !pages.ContainsKey(c.to)) throw new ArgumentException("Unknown destination " + c.to);
            stack.Add(layout.start);
        }

        static bool ValidId(string id) => !string.IsNullOrEmpty(id) && Identifier.IsMatch(id);
        public void RememberFocus(string id) { if (!string.IsNullOrEmpty(id)) focus[Current.id] = id; }

        public void Navigate(string id)
        {
            if (!pages.ContainsKey(id)) throw new ArgumentException("Unknown screen " + id);
            if (id == Current.id) return;
            int index = stack.IndexOf(id);
            if (index >= 0) stack.RemoveRange(index + 1, stack.Count - index - 1);
            else stack.Add(id);
            Changed?.Invoke();
        }

        public bool Back()
        {
            if (!CanGoBack) return false;
            stack.RemoveAt(stack.Count - 1);
            Changed?.Invoke();
            return true;
        }

        public void Reset(string id)
        {
            if (!pages.ContainsKey(id)) throw new ArgumentException("Unknown screen " + id);
            stack.Clear();
            stack.Add(id);
            Changed?.Invoke();
        }
    }
}
