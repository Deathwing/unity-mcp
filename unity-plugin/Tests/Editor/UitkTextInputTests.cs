// UitkTextInputTests — player_ui_key types into UI Toolkit text fields the way a real
// keyboard does: keys reach the field's focused text editor (the leaf
// focus, not the TextField itself), a character arrives as its own text KeyDown, editing
// keys carry the FunctionKey modifier, and the result separates dispatch from an
// observed value change (applied / pending / dispatched_unchanged).

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using NUnit.Framework;

using UnityEngine;
using UnityEngine.UIElements;

using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class UitkTextInputTests
    {
#if UNITY_MCP_HAS_UITK
        private readonly List<Object> _created = new List<Object>();

        [TearDown]
        public void TearDown()
        {
            // Documents before the PanelSettings they use.
            for (var i = _created.Count - 1; i >= 0; i--)
                if (_created[i] != null) Object.DestroyImmediate(_created[i]);
            _created.Clear();
        }

        // ─── Pure: presses, events, modifiers ──────────────────────────

        [Test]
        public void PressesFor_TypesTextWithUsKeys_AndTheRestAsTextInput()
        {
            var p = UnityMCP.Runtime.UitkTextInput.PressesFor("aB1 !_é\r\n\t");
            Assert.AreEqual(new[] { KeyCode.A, KeyCode.B, KeyCode.Alpha1, KeyCode.Space, KeyCode.Alpha1, KeyCode.Minus, KeyCode.None, KeyCode.Return, KeyCode.Tab }, p.Select(x => x.Code).ToArray());
            Assert.AreEqual("aB1 !_é\n\t", new string(p.Select(x => x.Character).ToArray()), "each press types its character; \\r\\n is one Enter");
            Assert.AreEqual(EventModifiers.None, p[0].Modifiers);
            Assert.AreEqual(EventModifiers.Shift, p[1].Modifiers, "uppercase → Shift");
            Assert.AreEqual(EventModifiers.Shift, p[4].Modifiers, "! = Shift+1");
            Assert.AreEqual(EventModifiers.Shift, p[5].Modifiers, "_ = Shift+-");
            Assert.AreEqual(KeyCode.None, p[6].Code, "no US key types é: text input alone, like an IME / AltGr character");
            Assert.AreEqual('\b', UnityMCP.Runtime.UitkTextInput.Unsupported("ab\b"));
            Assert.IsNull(UnityMCP.Runtime.UitkTextInput.Unsupported("a\n\tb"));
        }

        [Test]
        public void KeyDowns_PlayerPanelsSendTheCharacterAsItsOwnTextKeyDown_EditorPanelsOne()
        {
            var a = new UnityMCP.Runtime.UitkTextInput.Press { Code = KeyCode.A, Character = 'a' };
            CollectionAssert.AreEqual(new[] { (KeyCode.A, '\0'), (KeyCode.None, 'a') }, UnityMCP.Runtime.UitkTextInput.KeyDowns(a, editorPanel: false), "InputForUI: KeyEvent, then TextInputEvent");
            CollectionAssert.AreEqual(new[] { (KeyCode.A, 'a') }, UnityMCP.Runtime.UitkTextInput.KeyDowns(a, editorPanel: true), "IMGUI: one KeyDown with both");
            var back = new UnityMCP.Runtime.UitkTextInput.Press { Code = KeyCode.Backspace };
            CollectionAssert.AreEqual(new[] { (KeyCode.Backspace, '\0') }, UnityMCP.Runtime.UitkTextInput.KeyDowns(back, editorPanel: false));
            var text = new UnityMCP.Runtime.UitkTextInput.Press { Code = KeyCode.None, Character = 'é' };
            CollectionAssert.AreEqual(new[] { (KeyCode.None, 'é') }, UnityMCP.Runtime.UitkTextInput.KeyDowns(text, editorPanel: false));
            foreach (var held in new[] { EventModifiers.Control, EventModifiers.Command, EventModifiers.Control | EventModifiers.Shift })
            {
                var command = new UnityMCP.Runtime.UitkTextInput.Press { Code = KeyCode.A, Character = 'a', Modifiers = held };
                CollectionAssert.AreEqual(new[] { (KeyCode.A, '\0') }, UnityMCP.Runtime.UitkTextInput.KeyDowns(command, editorPanel: false), $"{held}+A is a command: no text KeyDown");
                CollectionAssert.AreEqual(new[] { (KeyCode.A, '\0') }, UnityMCP.Runtime.UitkTextInput.KeyDowns(command, editorPanel: true), $"{held}+A in an Editor panel");
            }
            var altGr = new UnityMCP.Runtime.UitkTextInput.Press { Code = KeyCode.Q, Character = 'q', Modifiers = EventModifiers.Control | EventModifiers.Alt };
            CollectionAssert.AreEqual(new[] { (KeyCode.Q, '\0'), (KeyCode.None, 'q') }, UnityMCP.Runtime.UitkTextInput.KeyDowns(altGr, editorPanel: false), "Ctrl+Alt is AltGr: its character is typed");
        }

        [Test]
        public void FunctionKeyOf_IsSetForTheKeysImguiMarks()
        {
            foreach (var k in new[] { KeyCode.LeftArrow, KeyCode.RightArrow, KeyCode.UpArrow, KeyCode.DownArrow, KeyCode.Home, KeyCode.End, KeyCode.PageUp, KeyCode.PageDown, KeyCode.Insert, KeyCode.Backspace, KeyCode.Delete, KeyCode.F5, KeyCode.F20 })
                Assert.AreEqual(EventModifiers.FunctionKey, UnityMCP.Runtime.UitkTextInput.FunctionKeyOf(k), k.ToString());
            foreach (var k in new[] { KeyCode.Tab, KeyCode.Return, KeyCode.Escape, KeyCode.Space, KeyCode.A, KeyCode.Alpha1, KeyCode.None })
                Assert.AreEqual(EventModifiers.None, UnityMCP.Runtime.UitkTextInput.FunctionKeyOf(k), k.ToString());
        }

        // ─── Live runtime panel ────────────────────────────────────────

        private PanelSettings Settings()
        {
            var ps = ScriptableObject.CreateInstance<PanelSettings>();
            _created.Add(ps);
            ps.themeStyleSheet = UitkPanels.BuiltinTheme();
            Assert.IsNotNull(ps.themeStyleSheet, "the text fields need a runtime font for caret positioning");
            return ps;
        }

        /// <summary>A document whose panel is laid out (batch mode never runs a panel update) and has a size.</summary>
        private UIDocument LaidOutDoc(string name)
        {
            var go = new GameObject(name, typeof(UIDocument));
            _created.Add(go);
            var doc = go.GetComponent<UIDocument>();
            doc.panelSettings = Settings();
            if (doc.rootVisualElement == null || doc.rootVisualElement.panel == null) Assert.Ignore("UIDocuments have no live panel in this editor state.");
            var tree = doc.rootVisualElement.panel.visualTree;
            Layout(doc);
            if (tree.layout.width < 10 || tree.layout.height < 10)
            {
                tree.style.width = 800;
                tree.style.height = 600;
                Layout(doc);
            }
            if (tree.layout.width < 10) Assert.Ignore("The runtime panel has no size in this editor state.");
            return doc;
        }

        private static void Layout(UIDocument doc)
        {
            var panel = doc.rootVisualElement.panel;
            panel.GetType().GetMethod("ValidateLayout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(panel, null);
        }

        private static T Place<T>(UIDocument doc, T el, float left, float top, float width, float height) where T : VisualElement
        {
            el.style.position = Position.Absolute;
            el.style.left = left;
            el.style.top = top;
            el.style.width = width;
            el.style.height = height;
            doc.rootVisualElement.Add(el);
            Layout(doc);
            if (el.worldBound.width < 1) Assert.Ignore("Elements are not laid out in this editor state.");
#if !UNITY_6000_0_OR_NEWER
            // Before the first repaint, legacy text selection has no glyphs for a prefilled value.
            // Generate the same text info as the painter, without requiring a graphics device in batch mode.
            if (UnityMCP.Runtime.UitkTextInput.FieldOf(el) == el)
            {
                var editor = UnityMCP.Runtime.UitkTextInput.EditorOf(el);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var handle = typeof(TextElement).GetProperty("uitkTextHandle", flags)?.GetValue(editor);
                Assert.IsNotNull(handle, "2022.3 text layout handle");
                var update = handle.GetType().GetMethod("Update", flags, null, System.Type.EmptyTypes, null);
                Assert.IsNotNull(update, "2022.3 text layout update");
                update.Invoke(handle, null);
            }
#endif
            return el;
        }

        private static Dictionary<string, object> Key(Dictionary<string, object> args)
        {
            args["settleFrames"] = 0.0;
            var r = UnityMCP.Runtime.PlayerUi.Key(args);
            if (r is Dictionary<string, object> error) return error;
            var task = (System.Threading.Tasks.Task<object>)r;
            Assert.IsTrue(task.IsCompleted);
            return (Dictionary<string, object>)task.Result;
        }

        private static Dictionary<string, object> TextField(Dictionary<string, object> r) => (Dictionary<string, object>)r["textField"];

        private static VisualElement Leaf(IPanel panel) => UnityMCP.Runtime.UitkTextInput.LeafFocused(panel);

        private static TextField Field(UIDocument doc, string name, float top, string value = "")
        {
            var f = new TextField { name = name };
            f.SetValueWithoutNotify(value);
            return Place(doc, f, 20, top, 300, 30);
        }

        private static bool Mac => Application.platform == RuntimePlatform.OSXEditor;

        /// <summary>The key that moves the caret to a line end: Home / End, on macOS Cmd+Left / Cmd+Right (its text fields have no Home / End).</summary>
        private static Dictionary<string, object> LineEnd(bool end, params object[] more)
        {
            var args = Mac
                ? new Dictionary<string, object> { { "key", end ? "right" : "left" }, { "modifiers", "cmd" } }
                : new Dictionary<string, object> { { "key", end ? "end" : "home" } };
            for (var i = 0; i < more.Length; i += 2) args[(string)more[i]] = more[i + 1];
            return args;
        }

        private static void RequireFocus(TextField f)
        {
            if (f.panel.focusController.focusedElement != f) Assert.Ignore("The runtime panel does not take focus in this editor state.");
        }

        [Test]
        public void ByNameWithFocus_TypesIntoTheTextField_AndReportsApplied()
        {
            var doc = LaidOutDoc("UitkTextInputTests ByName");
            var search = Field(doc, "inventory-filters-search", 20);
            var changes = new List<string>();
            search.RegisterValueChangedCallback(e => changes.Add(e.newValue));

            var r = Key(new Dictionary<string, object> { { "key", "a" }, { "name", "inventory-filters-search" }, { "focus", true } });
            RequireFocus(search);
            Assert.AreEqual("a", search.value, "the field's own text editor took the key");
            Assert.AreEqual("applied", r["outcome"]);
            CollectionAssert.AreEqual(new[] { "a" }, changes, "one ChangeEvent, as for a real key");
            var tf = TextField(r);
            Assert.AreEqual("", tf["valueBefore"]);
            Assert.AreEqual("a", tf["valueAfter"]);
            Assert.AreEqual(true, tf["changed"]);
            Assert.AreEqual(true, tf["editable"]);
            Assert.AreEqual(true, tf["editorFocusedAtSend"]);
            // Sent to the inner text editor (the leaf focus), while focusedAfter still names the TextField.
            Assert.AreSame(UnityMCP.Runtime.UitkTextInput.EditorOf(search), Leaf(search.panel));
            StringAssert.Contains("TextField#inventory-filters-search/", (string)r["sentTo"]);
            Assert.AreEqual(r["sentTo"], r["focusedLeaf"]);
            StringAssert.EndsWith("TextField#inventory-filters-search", (string)r["focusedAfter"]);
            CollectionAssert.Contains(((List<object>)r["dispatched"]).Cast<string>().ToList(), "KeyDownEvent (text) 'a'");

            var more = Key(new Dictionary<string, object> { { "typeText", "Storm Gate" } });
            Assert.AreEqual("aStorm Gate", search.value, "typeText types into the focused field, spaces and capitals included");
            Assert.AreEqual("applied", more["outcome"]);
            Assert.AreEqual("aStorm Gate", changes.Last());
        }

        [Test]
        public void AfterAClick_KeysTypeIntoTheClickedField()
        {
            if (UnityMCP.Runtime.UitkPointerDispatch.PointerStateMode == UnityMCP.Runtime.UitkPointerDispatch.StateUnavailable) Assert.Ignore("No pointer-state hook in this Unity version.");
            var doc = LaidOutDoc("UitkTextInputTests Click");
            var search = Field(doc, "click-search", 20);
            var click = (System.Threading.Tasks.Task<object>)UnityMCP.Runtime.PlayerUi.Click(new Dictionary<string, object> { { "element", "#click-search" }, { "mode", "pointer" }, { "settleFrames", 0.0 } });
            Assert.IsTrue(click.IsCompleted);
            if (Leaf(search.panel) != UnityMCP.Runtime.UitkTextInput.EditorOf(search)) Assert.Ignore("A synthetic click does not focus the field's editor in this editor state.");

            var r = Key(new Dictionary<string, object> { { "typeText", "ice" } });
            Assert.AreEqual("ice", search.value);
            Assert.AreEqual("applied", r["outcome"]);
            Assert.IsNull(r["target"], "no selector: the focused field");
            Assert.AreEqual(true, TextField(r)["editorFocusedAtSend"]);

            // Enter leaves editing: the TextField itself keeps the focus, and keys reach no editor (as with a real keyboard).
            Key(new Dictionary<string, object> { { "key", "enter" } });
            Assert.AreSame(search, Leaf(search.panel));
            var idle = Key(new Dictionary<string, object> { { "key", "x" } });
            Assert.AreEqual("ice", search.value);
            Assert.AreEqual("dispatched_unchanged", idle["outcome"]);
            StringAssert.Contains("submit:true", (string)idle["hint"]);

            // A click on the field lands on its text editor, as a real pointer's does, and editing starts again.
            var again = (System.Threading.Tasks.Task<object>)UnityMCP.Runtime.PlayerUi.Click(new Dictionary<string, object> { { "element", "#click-search" }, { "mode", "pointer" }, { "settleFrames", 0.0 } });
            var clicked = (Dictionary<string, object>)again.Result;
            var receiver = (Dictionary<string, object>)clicked["receiver"];
            StringAssert.Contains("TextElement", (string)receiver["path"]);
            Assert.AreSame(UnityMCP.Runtime.UitkTextInput.EditorOf(search), Leaf(search.panel));
            // The focused control stayed the field: only editing started, and that counts.
            Assert.AreEqual("observed", clicked["outcome"]);
            CollectionAssert.Contains((List<object>)clicked["observedBy"], "editing started in the text field");
            Assert.AreEqual(true, ((Dictionary<string, object>)clicked["observed"])["editingChanged"]);
            Assert.AreEqual(false, TextField(clicked)["editorFocusedBefore"]);
            Assert.AreEqual(true, TextField(clicked)["editorFocusedAfter"]);
            var typed = Key(new Dictionary<string, object> { { "typeText", "!" } });
            Assert.AreEqual("applied", typed["outcome"]);
            StringAssert.Contains("!", search.value);
        }

        [Test]
        public void EditingKeys_KeepTheirMeaning()
        {
            var doc = LaidOutDoc("UitkTextInputTests Editing");
            var field = Field(doc, "edit-field", 20, "Storm");
            Key(LineEnd(true, "name", "edit-field", "focus", true));
            RequireFocus(field);

            var back = Key(new Dictionary<string, object> { { "key", "backspace" } });
            Assert.AreEqual("Stor", field.value, "Backspace deletes before the caret (FunctionKey modifier, as IMGUI sends it)");
            Assert.AreEqual("applied", back["outcome"]);

            Key(LineEnd(false));
            var del = Key(new Dictionary<string, object> { { "key", "delete" } });
            Assert.AreEqual("tor", field.value, "Delete removes after the caret");
            Assert.AreEqual("applied", del["outcome"]);

            var right = Key(new Dictionary<string, object> { { "key", "right" } });
            Assert.AreEqual("tor", field.value, "an arrow moves the caret, never the focus");
            Assert.AreSame(field, field.panel.focusController.focusedElement);
            Assert.AreEqual(true, ((Dictionary<string, object>)right["observed"])["selectionChanged"]);
            Assert.AreEqual("observed", right["outcome"], "the caret moved");

            Key(new Dictionary<string, object> { { "typeText", "X" } });
            Assert.AreEqual("tXor", field.value, "typing inserts at the caret");
        }

        [Test]
        public void ReadOnlyField_StaysUnchanged_AndSaysWhy()
        {
            var doc = LaidOutDoc("UitkTextInputTests ReadOnly");
            var field = Field(doc, "ro-field", 20, "Official");
            field.isReadOnly = true;
            var r = Key(new Dictionary<string, object> { { "typeText", "x" }, { "name", "ro-field" }, { "focus", true } });
            Assert.AreEqual("Official", field.value);
            Assert.AreEqual("dispatched_unchanged", r["outcome"], "delivered, but never claimed as applied");
            Assert.AreEqual(false, TextField(r)["editable"]);
            Assert.AreEqual(true, TextField(r)["readOnly"]);
            Assert.AreEqual(false, TextField(r)["changed"]);
            StringAssert.Contains("read-only", (string)r["hint"]);
        }

        [Test]
        public void UnfocusedField_IsDispatchedUnchanged_WithAFocusHint()
        {
            var doc = LaidOutDoc("UitkTextInputTests Unfocused");
            var field = Field(doc, "cold-field", 20);
            var other = Place(doc, new Button { name = "cold-other" }, 20, 80, 120, 30);
            other.Focus();
            var r = Key(new Dictionary<string, object> { { "key", "a" }, { "name", "cold-field" } });
            Assert.AreEqual("", field.value);
            Assert.AreEqual("dispatched_unchanged", r["outcome"]);
            Assert.AreEqual(false, TextField(r)["editorFocusedAtSend"]);
            StringAssert.Contains("focus:true", (string)r["hint"]);
            StringAssert.EndsWith("TextField#cold-field", (string)r["sentTo"], "the selected field itself: the focus is elsewhere");
        }

        [Test]
        public void TabOutOfAnEditedField_MovesFocusOnce()
        {
            var doc = LaidOutDoc("UitkTextInputTests Tab");
            var field = Field(doc, "tab-field", 20);
            var b = Place(doc, new Button { name = "tab-b" }, 20, 70, 120, 30);
            Place(doc, new Button { name = "tab-c" }, 20, 120, 120, 30);
            Key(new Dictionary<string, object> { { "key", "a" }, { "name", "tab-field" }, { "focus", true } });
            RequireFocus(field);
            var r = Key(new Dictionary<string, object> { { "key", "tab" } });
            Assert.AreSame(b, field.panel.focusController.focusedElement, "the text editor moved the focus and stopped the derived NavigationMove: one step");
            Assert.AreEqual("a", field.value, "Tab does not type into a single-line field");
            Assert.AreEqual("observed", r["outcome"]);
        }

        [Test]
        public void Enter_LeavesEditing_AndCommitsADelayedField()
        {
            var doc = LaidOutDoc("UitkTextInputTests Enter");
            var field = Field(doc, "delayed-field", 20);
            field.isDelayed = true;
            var typed = Key(new Dictionary<string, object> { { "typeText", "abc" }, { "name", "delayed-field" }, { "focus", true } });
            RequireFocus(field);
            Assert.AreEqual("", field.value, "a delayed field's value waits for Enter");
            Assert.AreEqual("pending", typed["outcome"]);
            Assert.AreEqual("abc", TextField(typed)["textAfter"]);
            StringAssert.Contains("isDelayed", (string)typed["hint"]);

            var enter = Key(new Dictionary<string, object> { { "key", "enter" } });
            Assert.AreEqual("abc", field.value, "Enter commits");
            Assert.AreEqual(true, ((Dictionary<string, object>)enter["observed"])["valueChanged"]);
            Assert.AreEqual(false, TextField(enter)["editorFocusedAfter"], "and leaves editing: the TextField itself keeps the focus");
            Assert.AreSame(field, field.panel.focusController.focusedElement);
        }

        [Test]
        public void Enter_EndingTheEditOfAnEmptyField_IsObserved()
        {
            var doc = LaidOutDoc("UitkTextInputTests EnterEmpty");
            var field = Field(doc, "empty-field", 20);
            var r = Key(new Dictionary<string, object> { { "key", "enter" }, { "name", "empty-field" }, { "focus", true } });
            RequireFocus(field);
            // Neither text, caret nor the focused control changed: only the editing ended.
            Assert.AreEqual(true, ((Dictionary<string, object>)r["observed"])["editingChanged"]);
            Assert.AreEqual(false, ((Dictionary<string, object>)r["observed"])["focusChanged"]);
            Assert.AreEqual("observed", r["outcome"]);
            Assert.AreEqual(true, TextField(r)["editorFocusedAtSend"]);
            Assert.AreEqual(false, TextField(r)["editorFocusedAfter"]);
        }

        [Test]
        public void FocusTypeTextEnter_OnAPanelThatJustTookTheFocus_StaysEnded_AfterThePanelsUpdate()
        {
            var doc = LaidOutDoc("UitkTextInputTests FreshPanel");
            var field = Field(doc, "fresh-field", 20);
            // What the panel's next update runs (TickSchedulingUpdaters): a panel that just became the event system's
            // focused one restores its last focused element there.
            var validate = field.panel.GetType().GetMethod("ValidateFocus", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, System.Type.EmptyTypes, null);
            if (validate == null) Assert.Ignore("No Panel.ValidateFocus in this Unity version.");

            var r = Key(new Dictionary<string, object> { { "typeText", "storm\n" }, { "name", "fresh-field" }, { "focus", true } });
            RequireFocus(field);
            Assert.AreEqual("storm", field.value);
            Assert.AreEqual(false, TextField(r)["editorFocusedAfter"], "the Enter in typeText ended editing");

            validate.Invoke(field.panel, null);
            Assert.AreNotSame(UnityMCP.Runtime.UitkTextInput.EditorOf(field), Leaf(field.panel), "the panel's update does not reopen the editor the Enter closed");
            Assert.AreSame(field, field.panel.focusController.focusedElement);
            Key(new Dictionary<string, object> { { "key", "y" } });
            Assert.AreEqual("storm", field.value, "so the next key replaces nothing");
        }

        [Test]
        public void FocusOnAFieldAlreadyBeingEdited_KeepsItsCaret_CtrlASelectsItsText()
        {
            var doc = LaidOutDoc("UitkTextInputTests Refocus");
            var field = Field(doc, "refocus-field", 20);
            Key(new Dictionary<string, object> { { "typeText", "storm" }, { "name", "refocus-field" }, { "focus", true } });
            RequireFocus(field);
            var again = Key(new Dictionary<string, object> { { "typeText", "gate" }, { "name", "refocus-field" }, { "focus", true } });
            Assert.AreEqual("stormgate", field.value, "focusing where the focus already is selects nothing: the text goes in at the caret");
            StringAssert.Contains("the focus was already there", (string)((List<object>)again["dispatched"])[0]);

            // Select all is the platform's action key: Cmd+A on macOS, Ctrl+A elsewhere.
            var all = Key(new Dictionary<string, object> { { "key", "a" }, { "modifiers", Mac ? "cmd" : "ctrl" } });
            Assert.AreEqual("stormgate", field.value, "Ctrl+A types nothing");
            Assert.AreEqual(true, ((Dictionary<string, object>)all["observed"])["selectionChanged"]);
            Key(new Dictionary<string, object> { { "typeText", "ice" } });
            Assert.AreEqual("ice", field.value, "the selected text is replaced");
        }

        [Test]
        public void ExplicitFocus_PreservesAnActiveSelection_AndCanSwitchFields()
        {
            var doc = LaidOutDoc("UitkTextInputTests Selection");
            var first = Field(doc, "first-field", 20, "north-east");
            var next = Field(doc, "next-field", 70);
            Key(LineEnd(true, "name", "first-field", "focus", true));
            RequireFocus(first);
            first.SelectRange(6, 10);
            Key(new Dictionary<string, object> { { "typeText", "west" }, { "name", "first-field" }, { "focus", true } });
            Assert.AreEqual("north-west", first.value, "the current selection is replaced");
            Key(new Dictionary<string, object> { { "typeText", "south" }, { "name", "next-field" }, { "focus", true } });
            Assert.AreEqual("south", next.value);
            Assert.AreEqual("north-west", first.value);
        }

        [Test]
        public void Escape_RevertsTheEditsSinceTheFocus_AndLeavesEditing()
        {
            var doc = LaidOutDoc("UitkTextInputTests Escape");
            var field = Field(doc, "escape-field", 20, "Storm");
            Key(LineEnd(true, "name", "escape-field", "focus", true));
            RequireFocus(field);
            Key(new Dictionary<string, object> { { "typeText", "y" } });
            Assert.AreEqual("Stormy", field.value);
            var esc = Key(new Dictionary<string, object> { { "key", "esc" } });
            Assert.AreEqual("Storm", field.value);
            Assert.AreEqual("observed", esc["outcome"]);
            Assert.AreEqual(false, TextField(esc)["editorFocusedAfter"]);
        }

        [Test]
        public void MaxLength_AFullFieldSaysSo_APartialTypeTextIsFlagged()
        {
            var doc = LaidOutDoc("UitkTextInputTests MaxLength");
            var field = Field(doc, "max-field", 20);
            field.maxLength = 3;
            var r = Key(new Dictionary<string, object> { { "typeText", "storm" }, { "name", "max-field" }, { "focus", true } });
            RequireFocus(field);
            Assert.AreEqual("sto", field.value);
            Assert.AreEqual("applied", r["outcome"]);
            Assert.AreEqual(false, TextField(r)["typedAll"]);
            StringAssert.Contains("Only part of typeText", (string)r["hint"]);

            var full = Key(new Dictionary<string, object> { { "typeText", "x" } });
            Assert.AreEqual("sto", field.value);
            Assert.AreEqual("dispatched_unchanged", full["outcome"]);
            StringAssert.Contains("maxLength 3", (string)full["hint"]);

            Key(new Dictionary<string, object> { { "key", "backspace" } });
            var fits = Key(new Dictionary<string, object> { { "typeText", "x" } });
            Assert.AreEqual(true, TextField(fits)["typedAll"]);
            Assert.IsFalse(fits.ContainsKey("hint"));
        }

        [Test]
        public void Multiline_EnterAndTabInsertText()
        {
            var doc = LaidOutDoc("UitkTextInputTests Multiline");
            var field = Field(doc, "multi-field", 20);
            field.multiline = true;
            var r = Key(new Dictionary<string, object> { { "typeText", "a\nb" }, { "name", "multi-field" }, { "focus", true } });
            RequireFocus(field);
            Assert.AreEqual("a\nb", field.value);
            Assert.AreEqual(true, TextField(r)["typedAll"]);
            var newline = Key(new Dictionary<string, object> { { "typeText", "\n" } });
            Assert.AreEqual("a\nb\n", field.value);
            Assert.AreEqual("applied", newline["outcome"], "a multiline field's Enter types a line break");
        }

        [Test]
        public void NumericField_TextThatDoesNotChangeTheValue_IsUnchanged_NotPending()
        {
            var doc = LaidOutDoc("UitkTextInputTests Numeric");
            var f = new FloatField { name = "float-field" };
            f.SetValueWithoutNotify(1f);
            Place(doc, f, 20, 20, 300, 30);
            var r = Key(new Dictionary<string, object> { { "typeText", "1.0" }, { "name", "float-field" }, { "focus", true } });
            if (f.panel.focusController.focusedElement != f) Assert.Ignore("The runtime panel does not take focus in this editor state.");
            Assert.AreEqual(1f, f.value);
            Assert.AreEqual("dispatched_unchanged", r["outcome"], "a non-delayed field: Enter would not change it either");
            Assert.AreEqual("1.0", TextField(r)["textAfter"]);
            Assert.IsFalse(TextField(r).ContainsKey("delayed"));
            StringAssert.Contains("does not parse to a new value", (string)r["hint"]);
            StringAssert.DoesNotContain("isDelayed", (string)r["hint"]);

            var more = Key(new Dictionary<string, object> { { "typeText", "5" } });
            Assert.AreEqual(1.05f, f.value, 1e-6f);
            Assert.AreEqual("applied", more["outcome"]);

            var i = Place(doc, new IntegerField { name = "int-field" }, 20, 70, 300, 30);
            var minus = Key(new Dictionary<string, object> { { "typeText", "-" }, { "name", "int-field" }, { "focus", true } });
            Assert.AreEqual(0, i.value);
            Assert.AreEqual("dispatched_unchanged", minus["outcome"]);
            Assert.AreEqual("-", TextField(minus)["textAfter"]);

            var delayed = Place(doc, new FloatField { name = "delayed-float", isDelayed = true }, 20, 120, 300, 30);
            var pending = Key(new Dictionary<string, object> { { "typeText", "7" }, { "name", "delayed-float" }, { "focus", true } });
            Assert.AreEqual(0f, delayed.value);
            Assert.AreEqual("pending", pending["outcome"], "a delayed field's text waits for Enter");
        }

        [Test]
        public void DisabledField_NothingReachesIt_AndTheHintSaysWhy()
        {
            var doc = LaidOutDoc("UitkTextInputTests Disabled");
            var field = Field(doc, "off-field", 20, "Official");
            field.SetEnabled(false);
            var r = Key(new Dictionary<string, object> { { "typeText", "abc" }, { "name", "off-field" }, { "focus", true } });
            Assert.AreEqual("Official", field.value);
            Assert.AreEqual("not_delivered", r["outcome"]);
            Assert.AreEqual(false, TextField(r)["enabled"]);
            StringAssert.Contains("disabled", (string)r["hint"]);
            StringAssert.DoesNotContain("stopped propagation", (string)r["hint"]);
        }

        [Test]
        public void AFieldThatLeavesThePanel_IsReadWhereItIs_NeverClaimedWithoutAChange()
        {
            var doc = LaidOutDoc("UitkTextInputTests Detach");
            // A modal that closes on Enter: a read-only field's value never changes, and the field leaves the panel.
            var ro = Field(doc, "ro-detach", 20, "Official");
            ro.isReadOnly = true;
            doc.rootVisualElement.RegisterCallback<KeyDownEvent>(e => { if (e.keyCode == KeyCode.Return) ro.RemoveFromHierarchy(); }, TrickleDown.TrickleDown);
            var r = Key(new Dictionary<string, object> { { "typeText", "x\n" }, { "name", "ro-detach" }, { "focus", true } });
            if (!(bool)TextField(r)["editorFocusedAtSend"]) Assert.Ignore("The runtime panel does not take focus in this editor state.");
            Assert.AreEqual("Official", ro.value);
            Assert.AreEqual("dispatched_unchanged", r["outcome"], "nothing changed, so nothing is claimed");
            Assert.AreEqual("Official", TextField(r)["valueAfter"], "the detached field's own value");
            Assert.AreEqual(false, TextField(r)["changed"]);
            Assert.AreEqual(true, TextField(r)["detached"]);
            StringAssert.Contains("press 2 of 2", (string)TextField(r)["detachedAfter"]);

            // A form rebuilt on its first ChangeEvent: the first character applied, the rest reached no field.
            var rebuilt = Field(doc, "rebuilt", 70);
            rebuilt.RegisterValueChangedCallback(e => rebuilt.RemoveFromHierarchy());
            var typed = Key(new Dictionary<string, object> { { "typeText", "storm" }, { "name", "rebuilt" }, { "focus", true } });
            Assert.AreEqual("s", rebuilt.value);
            Assert.AreEqual("applied", typed["outcome"], "its value did change");
            Assert.AreEqual("s", TextField(typed)["valueAfter"]);
            Assert.AreEqual(true, TextField(typed)["detached"]);
            StringAssert.Contains("press 1 of 5", (string)TextField(typed)["detachedAfter"]);
            Assert.AreEqual(false, TextField(typed)["typedAll"]);
        }

        [Test]
        public void TypeText_WithNoTextField_SaysSo()
        {
            var doc = LaidOutDoc("UitkTextInputTests NoField");
            var b = Place(doc, new Button { name = "nofield-button" }, 20, 20, 120, 30);
            b.Focus();
            if (b.panel.focusController.focusedElement != b) Assert.Ignore("The runtime panel does not take focus in this editor state.");
            var r = Key(new Dictionary<string, object> { { "typeText", "x" } });
            Assert.IsFalse(r.ContainsKey("textField"));
            StringAssert.Contains("typed into no field", (string)r["hint"]);
        }

        [Test]
        public void TypesText_MultilineCountsEnterAndTab()
        {
            var enter = new UnityMCP.Runtime.UitkTextInput.Press { Code = KeyCode.Return, Character = '\n' };
            var tab = new UnityMCP.Runtime.UitkTextInput.Press { Code = KeyCode.Tab, Character = '\t' };
            Assert.IsFalse(UnityMCP.Runtime.UitkTextInput.TypesText(enter));
            Assert.IsTrue(UnityMCP.Runtime.UitkTextInput.TypesText(enter, multiline: true));
            Assert.IsTrue(UnityMCP.Runtime.UitkTextInput.TypesText(tab, multiline: true));
            Assert.IsFalse(UnityMCP.Runtime.UitkTextInput.TypesText(new UnityMCP.Runtime.UitkTextInput.Press { Code = KeyCode.Tab, Character = '\t', Modifiers = EventModifiers.Shift }, multiline: true), "Shift+Tab moves the focus back");
            Assert.IsFalse(UnityMCP.Runtime.UitkTextInput.TypesText(new UnityMCP.Runtime.UitkTextInput.Press { Code = KeyCode.A, Character = 'a', Modifiers = EventModifiers.Control }), "Ctrl+A is a command");
        }

        [Test]
        public void TypeText_RefusesControlCharacters()
        {
            var ex = Assert.Throws<UnityMCP.Runtime.PlayerCommandException>(() => UnityMCP.Runtime.PlayerUi.Key(new Dictionary<string, object> { { "typeText", "a\bb" } }));
            Assert.AreEqual("INVALID_ARGS", ex.Code);
            StringAssert.Contains("Backspace", ex.Message);
        }
#endif
    }
}

#endif
