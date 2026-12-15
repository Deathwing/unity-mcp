// UitkTextInput — how player_ui_key reaches UI Toolkit the way a real keyboard does
// (without it, a focused TextField's value never changed).
//
// A player's real keys reach a panel through InputForUI (DefaultEventSystem), which
// sends every key and text event of one input batch to the panel's LEAF focused
// element: FocusController.GetLeafFocusedElement(). Focusing a TextField delegates
// the focus to its inner TextElement, and that element's text editor
// (TextEditingManipulator → KeyboardTextEditorEventHandler) edits only the events
// that pass through it while it holds the leaf focus. FocusController.focusedElement
// is retargeted to the outermost composite — the TextField itself — and an event
// targeted there never reaches its inner TextElement (a child), so the edit was
// dropped while the KeyDown still "arrived". GetLeafFocusedElement is internal:
// read by reflection, focusedElement where it is missing.
//
// The events of one key are InputForUI's: KeyDown(keyCode, '\0'), the character
// it types as its own KeyDown(KeyCode.None, character) (a TextInputEvent), then
// KeyUp(keyCode); an Editor panel gets one IMGUI KeyDown carrying both. Editing
// keys (arrows, Home / End, PageUp / PageDown, Insert, Backspace, Delete, F-keys)
// carry EventModifiers.FunctionKey as IMGUI sets it: the text editor's key map
// matches modifiers exactly, so Backspace without it deletes nothing.

#if UNITY_MCP_HAS_UITK

using System;
using System.Collections.Generic;
using System.Reflection;

using UnityEngine;
using UnityEngine.UIElements;

namespace UnityMCP.Runtime
{
    internal static class UitkTextInput
    {
        /// <summary>Longest typeText one player_ui_key call takes.</summary>
        public const int MaxTypeText = 500;

        /// <summary>One key press: its key (KeyCode.None = text input alone), the character it types ('\0' = none) and its modifiers.</summary>
        internal struct Press
        {
            public KeyCode Code;
            public char Character;
            public EventModifiers Modifiers;
        }

        // US layout: the shifted digit row, and the shifted symbol keys.
        private const string ShiftedDigits = ")!@#$%^&*(";

        private static readonly Dictionary<char, KeyCode> ShiftedSymbols = new Dictionary<char, KeyCode>
        {
            { '_', KeyCode.Minus }, { '+', KeyCode.Equals }, { '{', KeyCode.LeftBracket }, { '}', KeyCode.RightBracket }, { ':', KeyCode.Semicolon },
            { '"', KeyCode.Quote }, { '<', KeyCode.Comma }, { '>', KeyCode.Period }, { '?', KeyCode.Slash }, { '|', KeyCode.Backslash }, { '~', KeyCode.BackQuote }
        };

        /// <summary>
        /// Pure: the presses that type <paramref name="text"/> on a US keyboard — letters, digits, ASCII symbols and space
        /// by their key (uppercase letters and shifted symbols with Shift), '\n' as Enter, '\t' as Tab; any other character
        /// as text input alone (KeyCode.None), the way an IME or AltGr character arrives. '\r' is dropped ("\r\n" is one Enter).
        /// </summary>
        public static List<Press> PressesFor(string text)
        {
            var list = new List<Press>();
            foreach (var c in text ?? "")
            {
                if (c == '\r') continue;
                if (c == '\n') { list.Add(new Press { Code = KeyCode.Return, Character = '\n' }); continue; }
                if (c == '\t') { list.Add(new Press { Code = KeyCode.Tab, Character = '\t' }); continue; }
                if (c == ' ') { list.Add(new Press { Code = KeyCode.Space, Character = ' ' }); continue; }
                var digit = ShiftedDigits.IndexOf(c);
                if (digit >= 0) { list.Add(new Press { Code = KeyCode.Alpha0 + digit, Character = c, Modifiers = EventModifiers.Shift }); continue; }
                if (ShiftedSymbols.TryGetValue(c, out var symbol)) { list.Add(new Press { Code = symbol, Character = c, Modifiers = EventModifiers.Shift }); continue; }
                if (c < 128 && !char.IsControl(c) && UiKeyNames.TryResolve(c.ToString(), null, out var key, out _))
                    list.Add(new Press { Code = key.Code, Character = c, Modifiers = key.ImpliedModifiers });
                else
                    list.Add(new Press { Code = KeyCode.None, Character = c });
            }
            return list;
        }

        /// <summary>A character typeText refuses (control characters other than '\n', '\r', '\t'), or null.</summary>
        public static char? Unsupported(string text)
        {
            foreach (var c in text ?? "")
                if (char.IsControl(c) && c != '\n' && c != '\r' && c != '\t') return c;
            return null;
        }

        /// <summary>Pure: EventModifiers.FunctionKey for the keys IMGUI marks as function keys (Event.KeyboardEvent), else none.</summary>
        public static EventModifiers FunctionKeyOf(KeyCode code)
        {
            switch (code)
            {
                case KeyCode.UpArrow: case KeyCode.DownArrow: case KeyCode.LeftArrow: case KeyCode.RightArrow:
                case KeyCode.Insert: case KeyCode.Home: case KeyCode.End: case KeyCode.PageUp: case KeyCode.PageDown:
                case KeyCode.Backspace: case KeyCode.Delete:
                    return EventModifiers.FunctionKey;
            }
            return (code >= KeyCode.F1 && code <= KeyCode.F15) || (code >= KeyCode.F16 && code <= KeyCode.F24) ? EventModifiers.FunctionKey : EventModifiers.None;
        }

        /// <summary>
        /// Pure: the KeyDown events one press sends, in order. A player panel: KeyDown(keyCode, '\0'), then the character as
        /// its own KeyDown(KeyCode.None, character) — InputForUI's KeyEvent and TextInputEvent. An Editor panel: one KeyDown
        /// with both, as IMGUI sends it. A text-only press (KeyCode.None) is its character alone. A key with Ctrl or Cmd
        /// (without Alt) sends no character.
        /// </summary>
        public static List<(KeyCode code, char character)> KeyDowns(Press p, bool editorPanel)
        {
            var list = new List<(KeyCode, char)>();
            // A key held with Ctrl or Cmd is a command and types nothing (Ctrl+Alt is AltGr, which does): a macOS text
            // field inserts a character that arrives with Ctrl, where Windows and Linux drop it.
            var command = (p.Modifiers & (EventModifiers.Control | EventModifiers.Command)) != 0 && (p.Modifiers & EventModifiers.Alt) == 0;
            var character = command && p.Code != KeyCode.None ? '\0' : p.Character;
            if (p.Code == KeyCode.None || editorPanel) list.Add((p.Code, character));
            else
            {
                list.Add((p.Code, '\0'));
                if (character != '\0') list.Add((KeyCode.None, character));
            }
            return list;
        }

        /// <summary>
        /// A press types text into an edited field: a character from ' ' up, without Ctrl / Cmd (those are editing commands);
        /// in a multiline field also Enter's '\n' (without Alt) and Tab's '\t' (without Shift), which its editor inserts.
        /// </summary>
        public static bool TypesText(Press p, bool multiline = false)
        {
            if ((p.Modifiers & (EventModifiers.Control | EventModifiers.Command)) != 0) return false;
            if (p.Character >= ' ') return true;
            return multiline && ((p.Character == '\n' && (p.Modifiers & EventModifiers.Alt) == 0) || (p.Character == '\t' && (p.Modifiers & EventModifiers.Shift) == 0));
        }

        // ─── Focus ─────────────────────────────────────────────────────

        private static MethodInfo s_Leaf;
        private static bool s_LeafLooked;

        /// <summary>
        /// The innermost focused element of <paramref name="panel"/> — where real key and text events go (a TextField's inner
        /// TextElement while it is edited); FocusController.focusedElement where the internal leaf lookup is missing.
        /// </summary>
        public static VisualElement LeafFocused(IPanel panel)
        {
            var fc = panel?.focusController;
            if (fc == null) return null;
            if (!s_LeafLooked)
            {
                s_LeafLooked = true;
                try { s_Leaf = typeof(FocusController).GetMethod("GetLeafFocusedElement", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null); }
                catch { }
            }
            if (s_Leaf != null)
            {
                try { return s_Leaf.Invoke(fc, null) as VisualElement; }
                catch { }
            }
            return fc.focusedElement as VisualElement;
        }

        private static MethodInfo s_ValidateFocus;
        private static bool s_ValidateLooked;

        /// <summary>
        /// Completes a focus change now, as the panel's next update would. A runtime panel that just became the event
        /// system's focused panel — the first focus in a fresh player, or after another panel had it — restores its last
        /// focused element in its next scheduling tick (Panel.ValidateFocus). Keys sent in the frame of the focus run before
        /// that tick, and the restore then undoes what they did: an Enter that ended editing left the TextField focused,
        /// and restoring it delegates the focus back into its text editor, editing again with all text selected. A real
        /// click or Tab and the keys typed after it are never one frame, so there the restore always came first. Internal
        /// API, by reflection; false where it is missing (the panel then restores in its own update, as before).
        /// </summary>
        public static bool SettleFocus(IPanel panel)
        {
            if (panel == null) return false;
            if (!s_ValidateLooked)
            {
                s_ValidateLooked = true;
                try
                {
                    s_ValidateFocus = typeof(VisualElement).Assembly.GetType("UnityEngine.UIElements.Panel")?
                        .GetMethod("ValidateFocus", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                }
                catch { }
            }
            if (s_ValidateFocus == null || !s_ValidateFocus.DeclaringType.IsInstanceOfType(panel)) return false;
            try
            {
                s_ValidateFocus.Invoke(panel, null);
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Where a key goes, resolved once per press like one InputForUI batch: the leaf focus when it lies in
        /// <paramref name="selected"/> (or nothing was selected), else the selected element itself (it does not hold the
        /// focus: its handlers see the key, no text editor does); null when nothing is focused and nothing selected.
        /// </summary>
        public static VisualElement Receiver(IPanel panel, VisualElement selected)
        {
            var leaf = LeafFocused(panel);
            if (selected == null) return leaf;
            return leaf != null && UitkPointerDispatch.IsSelfOrDescendant(leaf, selected) ? leaf : selected;
        }

        // ─── Text fields ───────────────────────────────────────────────

        private static bool IsTextInputField(VisualElement el)
        {
            for (var t = el.GetType(); t != null && t != typeof(VisualElement); t = t.BaseType)
                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(TextInputBaseField<>)) return true;
            return false;
        }

        /// <summary>The text input field (TextField, IntegerField … any TextInputBaseField) <paramref name="el"/> is or lies in, or null.</summary>
        public static VisualElement FieldOf(VisualElement el)
        {
            for (var e = el; e != null; e = e.parent)
                if (IsTextInputField(e)) return e;
            return null;
        }

        /// <summary>A text field's editor: its inner TextElement (never its label), or null.</summary>
        public static TextElement EditorOf(VisualElement field) =>
            field?.Query<TextElement>().Where(t => !(t is Label)).First();

        /// <summary>A text field's editing facts for player_ui_key, read from its editor (public ITextEdition / ITextSelection).</summary>
        internal sealed class FieldState
        {
            public string Text;
            public bool ReadOnly, Delayed, Enabled, EditorFocused, Multiline;
            public int MaxLength = -1, Cursor = -1, Select = -1;

            public bool Editable => !ReadOnly && Enabled;

            public static FieldState Of(VisualElement field, TextElement editor, IPanel panel)
            {
                // ITextEdition.multiline is internal; numeric fields are single-line.
                var s = new FieldState { Enabled = field.enabledInHierarchy, Multiline = field is TextField tf && tf.multiline };
                if (editor == null) return s;
                s.Text = editor.text;
                if (editor is ITextEdition edition)
                {
                    s.ReadOnly = edition.isReadOnly;
                    s.Delayed = edition.isDelayed;
                    s.MaxLength = edition.maxLength;
                }
                s.EditorFocused = editor.panel != null && LeafFocused(panel) == editor;
                try
                {
                    var selection = editor.selection;
                    if (selection != null && selection.isSelectable)
                    {
                        s.Cursor = selection.cursorIndex;
                        s.Select = selection.selectIndex;
                    }
                }
                catch { }
                return s;
            }

            public Dictionary<string, object> Selection() =>
                Cursor < 0 ? null : new Dictionary<string, object> { { "cursorIndex", Cursor }, { "selectIndex", Select } };
        }
    }
}

#endif
