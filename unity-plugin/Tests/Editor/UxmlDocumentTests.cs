// UxmlDocumentTests — the UXML DOM editor (formatting-preserving insert /
// remove / move / set, selectors and paths shared with get_visual_tree, Style
// links) and the pure style parsing used by modify_element.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityEngine;
using UnityEngine.UIElements;

namespace UnityMCP.Tests
{
    public class UxmlDocumentTests
    {
        private const string Menu =
            "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
            "    <Style src=\"Menu.uss\" />\n" +
            "    <ui:VisualElement name=\"menu\" class=\"panel dark\">\n" +
            "        <ui:Label name=\"title\" text=\"Game\" />\n" +
            "        <ui:Button name=\"play\" text=\"Play\" class=\"menu-button\" />\n" +
            "        <ui:Button text=\"Quit\" class=\"menu-button\" />\n" +
            "    </ui:VisualElement>\n" +
            "</ui:UXML>\n";

        private static UxmlDocument Parse(string text)
        {
            Assert.IsTrue(UxmlDocument.TryParse(text, out var doc, out var error), error);
            return doc;
        }

        [Test]
        public void RoundTrip_IsByteIdentical_LfAndCrlf()
        {
            Assert.AreEqual(Menu, Parse(Menu).Serialize());
            var crlf = Menu.Replace("\n", "\r\n");
            Assert.AreEqual(crlf, Parse(crlf).Serialize());
            var decl = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + Menu;
            Assert.AreEqual(decl, Parse(decl).Serialize());
        }

        [Test]
        public void Parse_RejectsMalformedXml_WithLine()
        {
            Assert.IsFalse(UxmlDocument.TryParse("<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n  <ui:Button>\n</ui:UXML>", out _, out var error));
            StringAssert.Contains("line 3", error);
            Assert.IsFalse(UxmlDocument.TryParse("<Root/>", out _, out error));
            StringAssert.Contains("UXML", error);
        }

        [Test]
        public void Selectors_AndPaths_MatchVisualTreeConventions()
        {
            var doc = Parse(Menu);
            Assert.AreEqual(1, doc.Find("#play", out _).Count);
            Assert.AreEqual(2, doc.Find("Button", out _).Count);
            Assert.AreEqual(2, doc.Find(".menu-button", out _).Count);
            Assert.AreEqual(1, doc.Find(".panel.dark", out _).Count);
            Assert.AreEqual(3, doc.Find("VisualElement#menu/VisualElement", out _).Count, "type matching follows inheritance (Label/Button are VisualElements)");
            var quit = doc.Find("VisualElement#menu/Button[2]", out _);
            Assert.AreEqual(1, quit.Count, "Style is not counted as a child");
            Assert.AreEqual("Quit", (string)quit[0].Attribute("text"));
            Assert.AreEqual("VisualElement#menu/Button[2]", doc.PathOf(quit[0]));
            Assert.AreEqual("VisualElement#menu/Button#play", doc.PathOf(doc.Find("#play", out _)[0]));
            Assert.AreSame(doc.Root, doc.Find("(root)", out _)[0]);
            Assert.IsNull(doc.FindOne("Button", "element", out var err));
            StringAssert.Contains("ambiguous", err);
        }

        [Test]
        public void Paths_EscapeNames_AndParseBack()
        {
            var doc = Parse("<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
                "    <ui:VisualElement name=\"palette\">\n" +
                "        <ui:Button name=\"palette-tile.mossy_rock\" />\n" +
                "        <ui:Button name=\"my tile\" />\n" +
                "    </ui:VisualElement>\n" +
                "</ui:UXML>\n");
            var tile = doc.FindOne("#palette-tile\\.mossy_rock", "element", out var error);
            Assert.IsNotNull(tile, error);
            var path = doc.PathOf(tile);
            Assert.AreEqual("VisualElement#palette/Button#palette-tile\\.mossy_rock", path);
            Assert.AreSame(tile, doc.FindOne(path, "element", out error), error);
            Assert.AreSame(tile, doc.FindOne("VisualElement#palette/Button#palette-tile.mossy_rock", "element", out error), "the unescaped path resolves exactly");
            var spaced = doc.FindOne("#my\\ tile", "element", out error);
            Assert.IsNotNull(spaced, error);
            Assert.AreSame(spaced, doc.FindOne(doc.PathOf(spaced), "element", out error), error);
        }

        [Test]
        public void Insert_IndentsLikeSiblings_AndAppendsBeforeClosingTag()
        {
            var doc = Parse(Menu);
            var menu = doc.FindOne("#menu", "parent", out _);
            var el = doc.Build(new Dictionary<string, object> { { "type", "Toggle" }, { "name", "music" }, { "attributes", new Dictionary<string, object> { { "label", "Music" }, { "value", true } } } }, out var error);
            Assert.IsNotNull(el, error);
            doc.Insert(menu, 1, el);
            doc.Insert(menu, null, doc.Build(new Dictionary<string, object> { { "type", "Label" }, { "text", "v1.0" } }, out _));
            var expected =
                "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
                "    <Style src=\"Menu.uss\" />\n" +
                "    <ui:VisualElement name=\"menu\" class=\"panel dark\">\n" +
                "        <ui:Label name=\"title\" text=\"Game\" />\n" +
                "        <ui:Toggle name=\"music\" label=\"Music\" value=\"true\" />\n" +
                "        <ui:Button name=\"play\" text=\"Play\" class=\"menu-button\" />\n" +
                "        <ui:Button text=\"Quit\" class=\"menu-button\" />\n" +
                "        <ui:Label text=\"v1.0\" />\n" +
                "    </ui:VisualElement>\n" +
                "</ui:UXML>\n";
            Assert.AreEqual(expected, doc.Serialize());
        }

        [Test]
        public void Insert_NestedChildren_IntoEmptyElement()
        {
            var doc = Parse("<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n    <ui:VisualElement name=\"root\" />\n</ui:UXML>\n");
            var root = doc.FindOne("#root", "parent", out _);
            var spec = new Dictionary<string, object>
            {
                { "type", "VisualElement" }, { "name", "row" }, { "classes", new List<object> { "a", ".b" } },
                { "children", new List<object> { new Dictionary<string, object> { { "type", "Button" }, { "text", "OK" } } } }
            };
            doc.Insert(root, null, doc.Build(spec, out _));
            var expected =
                "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
                "    <ui:VisualElement name=\"root\">\n" +
                "        <ui:VisualElement name=\"row\" class=\"a b\">\n" +
                "            <ui:Button text=\"OK\" />\n" +
                "        </ui:VisualElement>\n" +
                "    </ui:VisualElement>\n" +
                "</ui:UXML>\n";
            Assert.AreEqual(expected, doc.Serialize());
        }

        [Test]
        public void Remove_And_Move_KeepFormatting()
        {
            var doc = Parse(Menu);
            UxmlDocument.Detach(doc.FindOne("#title", "e", out _));
            var play = doc.FindOne("#play", "e", out _);
            var menu = play.Parent;
            UxmlDocument.Detach(play);
            doc.Insert(menu, null, play);
            var expected =
                "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" +
                "    <Style src=\"Menu.uss\" />\n" +
                "    <ui:VisualElement name=\"menu\" class=\"panel dark\">\n" +
                "        <ui:Button text=\"Quit\" class=\"menu-button\" />\n" +
                "        <ui:Button name=\"play\" text=\"Play\" class=\"menu-button\" />\n" +
                "    </ui:VisualElement>\n" +
                "</ui:UXML>\n";
            Assert.AreEqual(expected, doc.Serialize());
        }

        [Test]
        public void Build_UnknownType_DidYouMean_AndCustomNamespaceDeclared()
        {
            var doc = Parse(Menu);
            Assert.IsNull(doc.Build(new Dictionary<string, object> { { "type", "Buton" } }, out var error));
            StringAssert.Contains("did you mean 'Button'", error);

            // A type from another namespace gets its own xmlns prefix on the root.
            var el = doc.Build(new Dictionary<string, object> { { "type", "UnityEditor.UIElements.Toolbar" } }, out error);
            Assert.IsNotNull(el, error);
            StringAssert.Contains("xmlns:uie=\"UnityEditor.UIElements\"", doc.Serialize());
            Assert.AreEqual("UnityEditor.UIElements.Toolbar", UxmlDocument.FullTypeName(el));
        }

        [Test]
        public void InlineStyle_FromObject_AddsPxToLengthsOnly()
        {
            var s = UxmlDocument.InlineStyle(new Dictionary<string, object> { { "width", 200 }, { "flexGrow", 1 }, { "backgroundColor", "#333" }, { "height", "50%" } });
            Assert.AreEqual("width: 200px; flex-grow: 1; background-color: #333; height: 50%;", s);
        }

        [Test]
        public void StyleLinks_AddRemoveResolve()
        {
            var doc = Parse(Menu);
            Assert.AreEqual("Assets/UI/Menu.uss", UxmlDocument.ResolveStyleSrc("Menu.uss", "Assets/UI/Menu.uxml"));
            Assert.AreEqual("Assets/Common/Base.uss", UxmlDocument.ResolveStyleSrc("../Common/Base.uss", "Assets/UI/Menu.uxml"));
            Assert.AreEqual("Assets/UI Toolkit/a b.uss", UxmlDocument.ResolveStyleSrc("project://database/Assets/UI%20Toolkit/a%20b.uss?fileID=7433441132597879392&guid=abc&type=3#a b", "Assets/UI/Menu.uxml"));
            Assert.AreEqual("Assets/x.uss", UxmlDocument.ResolveStyleSrc("/Assets/x.uss", "Assets/UI/Menu.uxml"));

            Assert.IsFalse(doc.AddStyle(doc.Root, "Assets/UI/Menu.uss", "Assets/UI/Menu.uxml"), "already linked");
            Assert.IsTrue(doc.AddStyle(doc.Root, "Assets/Common/Base.uss", "Assets/UI/Menu.uxml"));
            var text = doc.Serialize();
            StringAssert.Contains("    <Style src=\"Menu.uss\" />\n    <Style src=\"project://database/Assets/Common/Base.uss\" />\n", text);
            Assert.AreEqual(2, doc.StyleReferences("Assets/UI/Menu.uxml").Count);
            Assert.AreEqual(1, doc.RemoveStyle(doc.Root, "Assets/UI/Menu.uss", "Assets/UI/Menu.uxml"));
            Assert.AreEqual(1, doc.StyleReferences("Assets/UI/Menu.uxml").Count);
            StringAssert.DoesNotContain("Menu.uss", doc.Serialize());
        }

        // ── UitkStyles (pure parsing + inline application) ──

        [Test]
        public void Styles_NamesAndValues()
        {
            Assert.AreEqual("background-color", UitkStyles.ToUssName("backgroundColor"));
            Assert.AreEqual("-unity-font-style", UitkStyles.ToUssName("unityFontStyle"));
            Assert.AreEqual("margin-top", UitkStyles.ToUssName("margin-top"));
            Assert.AreEqual("MiddleCenter", UitkStyles.KebabToPascal("middle-center"));
            Assert.AreEqual("flex-start", UitkStyles.PascalToKebab("FlexStart"));

            Assert.IsTrue(UitkStyles.TryLength("50%", out var len, out _));
            Assert.AreEqual(LengthUnit.Percent, len.value.unit);
            Assert.AreEqual(50f, len.value.value);
            Assert.IsTrue(UitkStyles.TryLength(120, out len, out _));
            Assert.AreEqual(120f, len.value.value);
            Assert.IsTrue(UitkStyles.TryLength("auto", out len, out _));
            Assert.AreEqual(StyleKeyword.Auto, len.keyword);
            Assert.IsFalse(UitkStyles.TryLength("wide", out _, out _));

            Assert.IsTrue(UitkStyles.TryColor("rgba(255, 0, 0, 0.5)", out var c, out _));
            Assert.AreEqual(1f, c.r, 1e-4);
            Assert.AreEqual(0.5f, c.a, 1e-4);
            Assert.IsTrue(UitkStyles.TryColor("#00FF00", out c, out _));
            Assert.AreEqual(1f, c.g, 1e-4);
            Assert.IsFalse(UitkStyles.TryColor("not-a-color", out _, out _));

            Assert.IsTrue(UitkStyles.TryEnum<Justify>("space-between", out var j, out _));
            Assert.AreEqual(Justify.SpaceBetween, j);
            Assert.IsTrue(UitkStyles.TryBox("10px 20px", out var box, out _));
            CollectionAssert.AreEqual(new object[] { "10px", "20px", "10px", "20px" }, box);
        }

        [Test]
        public void Styles_TryApply_AllOrNothing()
        {
            var el = new VisualElement();
            var applied = new List<object>();
            var problems = new List<object>();
            Assert.IsTrue(UitkStyles.TryApply(el, new Dictionary<string, object>
            {
                { "width", 200 }, { "backgroundColor", "#112233" }, { "display", "none" }, { "padding", "4px 8px" }, { "flex-direction", "row" }
            }, applied, problems));
            Assert.AreEqual(200f, el.style.width.value.value);
            Assert.AreEqual(DisplayStyle.None, el.style.display.value);
            Assert.AreEqual(8f, el.style.paddingLeft.value.value);
            Assert.AreEqual(FlexDirection.Row, el.style.flexDirection.value);
            Assert.AreEqual(new Color32(0x11, 0x22, 0x33, 0xFF), (Color32)el.style.backgroundColor.value);

            var el2 = new VisualElement();
            problems.Clear();
            Assert.IsFalse(UitkStyles.TryApply(el2, new Dictionary<string, object> { { "width", 50 }, { "colr", "red" } }, new List<object>(), problems));
            Assert.AreNotEqual(50f, el2.style.width.value.value, "nothing applied when one key fails");
            var p = (Dictionary<string, object>)problems[0];
            Assert.AreEqual("color", p["didYouMean"]);
        }
    }
}

#endif
