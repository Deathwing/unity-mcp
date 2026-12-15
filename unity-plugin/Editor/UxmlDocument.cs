// UxmlDocument — structural editing of a UXML file through an XML DOM
// (System.Xml.Linq), never string hacking. Whitespace is preserved on load
// and on save, so untouched parts of the file keep their exact formatting;
// inserted elements are indented like their new siblings. Line endings and a
// UTF-8 BOM are kept as found.
//
// Element selectors use ui_interact's grammar (Type, #name, .class,
// combinations, '/'-separated ancestor paths, Type[i] = i-th child) and the
// same paths get_visual_tree reports, so a path read from a live document
// addresses the matching UXML element. Index counting skips the non-visual
// nodes (Style, Template, AttributeOverrides, Bindings) exactly as the
// instantiated tree does.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

using UnityEditor;

using UnityEngine.UIElements;

namespace UnityMCP
{
    internal sealed class UxmlDocument
    {
        public const string UiNamespace = "UnityEngine.UIElements";
        public const string EditorUiNamespace = "UnityEditor.UIElements";

        /// <summary>UXML nodes that are not visual elements (not counted for Type[i] indices, not matched by selectors).</summary>
        private static readonly HashSet<string> NonVisual = new HashSet<string>(StringComparer.Ordinal)
        {
            "Style", "Template", "AttributeOverrides", "Bindings"
        };

        public XDocument Doc { get; private set; }
        public XElement Root => Doc.Root;

        private bool _crlf;
        private bool _bom;

        // ── Load / save ───────────────────────────────────────────────

        public static bool TryParse(string text, out UxmlDocument doc, out string error)
        {
            doc = null;
            error = null;
            if (text == null) { error = "UXML content is empty."; return false; }
            var bom = text.Length > 0 && text[0] == '﻿';
            if (bom) text = text.Substring(1);
            try
            {
                var x = XDocument.Parse(text, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
                if (x.Root == null) { error = "UXML has no root element."; return false; }
                if (x.Root.Name.LocalName != "UXML")
                {
                    error = $"The root element is <{x.Root.Name.LocalName}>, expected <ui:UXML xmlns:ui=\"UnityEngine.UIElements\">.";
                    return false;
                }
                doc = new UxmlDocument { Doc = x, _crlf = text.Contains("\r\n"), _bom = bom };
                return true;
            }
            catch (XmlException ex)
            {
                error = $"UXML is not well-formed XML (line {ex.LineNumber}, position {ex.LinePosition}): {ex.Message}";
                return false;
            }
        }

        public static bool TryLoad(string fullPath, out UxmlDocument doc, out string original, out string error)
        {
            original = File.ReadAllText(fullPath);
            var bytes = File.ReadAllBytes(fullPath);
            if (!TryParse(original, out doc, out error)) return false;
            doc._bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            return true;
        }

        public string Serialize()
        {
            var sb = new StringBuilder();
            if (Doc.Declaration != null)
            {
                sb.Append(Doc.Declaration.ToString());
                if (!(Doc.FirstNode is XText)) sb.Append('\n');
            }
            sb.Append(Doc.ToString(SaveOptions.DisableFormatting));
            var s = sb.ToString().Replace("\r\n", "\n");
            if (_crlf) s = s.Replace("\n", "\r\n");
            return s;
        }

        /// <summary>Write the document, keeping a BOM if the original had one.</summary>
        public void Save(string fullPath, string content)
        {
            File.WriteAllText(fullPath, content, new UTF8Encoding(_bom));
        }

        // ── Visual children / paths ───────────────────────────────────

        public static bool IsVisual(XElement e) => e != null && !NonVisual.Contains(e.Name.LocalName);

        public static IEnumerable<XElement> VisualChildren(XElement parent) => parent.Elements().Where(IsVisual);

        public static int VisualIndex(XElement e)
        {
            if (e.Parent == null) return 0;
            var i = 0;
            foreach (var c in VisualChildren(e.Parent))
            {
                if (c == e) return i;
                i++;
            }
            return -1;
        }

        /// <summary>All visual elements below the root, document order (Bindings subtrees skipped).</summary>
        public IEnumerable<XElement> AllVisual()
        {
            var stack = new Stack<XElement>();
            foreach (var c in VisualChildren(Root).Reverse()) stack.Push(c);
            while (stack.Count > 0)
            {
                var e = stack.Pop();
                yield return e;
                foreach (var c in VisualChildren(e).Reverse()) stack.Push(c);
            }
        }

        /// <summary>Type name segment used in paths: the element's local name without namespace ("Button", "MyGame.HealthBar" → "HealthBar").</summary>
        public static string TypeSegment(XElement e)
        {
            var local = e.Name.LocalName;
            var dot = local.LastIndexOf('.');
            return dot >= 0 ? local.Substring(dot + 1) : local;
        }

        /// <summary>"VisualElement#menu/Button#play" (or "Type[i]" for unnamed), matching get_visual_tree / ui_interact paths; names are escaped like theirs so the path parses back.</summary>
        public string PathOf(XElement el) => PathText(el, true);

        private string PathText(XElement el, bool escape)
        {
            var segments = new List<string>();
            for (var e = el; e != null && e != Root; e = e.Parent)
            {
                var name = (string)e.Attribute("name");
                segments.Add(escape ? UnityMCP.Runtime.UiSelector.Segment(TypeSegment(e), name, VisualIndex(e))
                    : !string.IsNullOrEmpty(name) ? $"{TypeSegment(e)}#{name}" : $"{TypeSegment(e)}[{VisualIndex(e)}]");
            }
            segments.Reverse();
            return segments.Count == 0 ? "(root)" : string.Join("/", segments);
        }

        public static int LineOf(XElement e) => e is IXmlLineInfo li && li.HasLineInfo() ? li.LineNumber : 0;

        // ── Type resolution ───────────────────────────────────────────

        private static Dictionary<string, Type> s_TypesByFullName;

        /// <summary>Concrete-or-not VisualElement types by full name (cached per domain).</summary>
        internal static Dictionary<string, Type> VisualElementTypes
        {
            get
            {
                if (s_TypesByFullName == null)
                {
                    var d = new Dictionary<string, Type>(StringComparer.Ordinal) { { typeof(VisualElement).FullName, typeof(VisualElement) } };
                    foreach (var t in TypeCache.GetTypesDerivedFrom<VisualElement>())
                        if (t.FullName != null && !t.ContainsGenericParameters && !d.ContainsKey(t.FullName)) d[t.FullName] = t;
                    s_TypesByFullName = d;
                }
                return s_TypesByFullName;
            }
        }

        /// <summary>Full type name an element resolves to the way the UXML importer does: namespace + "." + local name.</summary>
        public static string FullTypeName(XElement e)
        {
            var ns = e.Name.NamespaceName;
            return string.IsNullOrEmpty(ns) ? e.Name.LocalName : ns + "." + e.Name.LocalName;
        }

        public static Type ResolveType(XElement e) =>
            VisualElementTypes.TryGetValue(FullTypeName(e), out var t) ? t : null;

        /// <summary>
        /// Resolve a type given by the agent ("Button", "ui:Button",
        /// "UnityEngine.UIElements.Button", "MyGame.HealthBar") to a VisualElement type.
        /// </summary>
        public static Type ResolveTypeName(string typeName, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(typeName)) { error = "element type is required (e.g. \"Button\", \"Label\", \"VisualElement\")."; return null; }
            var name = typeName.Trim();
            var colon = name.IndexOf(':');
            if (colon >= 0) name = name.Substring(colon + 1);
            var types = VisualElementTypes;
            if (types.TryGetValue(name, out var exact)) return exact;
            if (types.TryGetValue(UiNamespace + "." + name, out var ui)) return ui;
            var byShort = types.Values.Where(t => string.Equals(t.Name, name, StringComparison.Ordinal)).ToList();
            if (byShort.Count == 0) byShort = types.Values.Where(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(t.FullName, name, StringComparison.OrdinalIgnoreCase)).ToList();
            var runtime = byShort.Where(t => !t.Namespace?.StartsWith("UnityEditor", StringComparison.Ordinal) ?? true).ToList();
            if (runtime.Count == 1) return runtime[0];
            if (byShort.Count == 1) return byShort[0];
            if (byShort.Count > 1)
            {
                error = $"Element type '{typeName}' is ambiguous: {string.Join(", ", byShort.Select(t => t.FullName))} — pass the full name.";
                return null;
            }
            var guess = StringSuggest.Closest(name, types.Values.Where(t => t.IsPublic && !t.IsAbstract).Select(t => t.Name).Distinct());
            error = $"Unknown element type '{typeName}'" + (guess != null ? $" — did you mean '{guess}'?" : ".") + " Use a VisualElement subclass (Button, Label, VisualElement, ScrollView, TextField, Toggle, Slider, DropdownField, …).";
            return null;
        }

        /// <summary>XName for a type in this document, declaring an xmlns prefix on the root when its namespace is not declared yet.</summary>
        public XName NameFor(Type t)
        {
            var ns = t.Namespace ?? "";
            if (ns.Length == 0) return XName.Get(t.Name);
            XNamespace xns = ns;
            if (Root.GetDefaultNamespace() == xns || Root.GetPrefixOfNamespace(xns) != null) return xns + t.Name;
            var baseprefix = ns == UiNamespace ? "ui" : ns == EditorUiNamespace ? "uie" : ns.Substring(ns.LastIndexOf('.') + 1).ToLowerInvariant();
            if (baseprefix.Length == 0 || !char.IsLetter(baseprefix[0])) baseprefix = "ns";
            var prefix = baseprefix;
            for (var i = 2; Root.GetNamespaceOfPrefix(prefix) != null; i++) prefix = baseprefix + i;
            Root.SetAttributeValue(XNamespace.Xmlns + prefix, ns);
            return xns + t.Name;
        }

        // ── Selectors ─────────────────────────────────────────────────

        public static bool IsRootSelector(string selector) =>
            string.IsNullOrWhiteSpace(selector) || selector.Trim() == "(root)" || selector.Trim() == "/";

        private static bool TypeMatches(XElement e, string typeName)
        {
            if (string.Equals(TypeSegment(e), typeName, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(e.Name.LocalName, typeName, StringComparison.OrdinalIgnoreCase)) return true;
            for (var t = ResolveType(e); t != null && t != typeof(object); t = t.BaseType)
                if (string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static IEnumerable<string> ClassesOf(XElement e) =>
            ((string)e.Attribute("class") ?? "").Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);

        private static bool Matches(XElement e, (string type, string name, List<string> classes, int? index) seg)
        {
            if (seg.type != null && !TypeMatches(e, seg.type)) return false;
            if (seg.name != null && (string)e.Attribute("name") != seg.name) return false;
            if (seg.classes.Count > 0)
            {
                var have = new HashSet<string>(ClassesOf(e), StringComparer.Ordinal);
                foreach (var c in seg.classes) if (!have.Contains(c)) return false;
            }
            if (seg.index.HasValue && VisualIndex(e) != seg.index.Value) return false;
            return true;
        }

        /// <summary>Visual elements matching a selector (descendant semantics, like ui_interact). The root selector "(root)" yields the UXML root.</summary>
        public List<XElement> Find(string selector, out string error)
        {
            error = null;
            if (IsRootSelector(selector)) return new List<XElement> { Root };
            // A returned path resolves by its exact text, whatever characters the names hold.
            var exact = AllVisual().Where(e => PathText(e, true) == selector || PathText(e, false) == selector).ToList();
            if (exact.Count > 0) return exact;
            var found = new List<XElement>();
            if (!UitkSupport.TryParseSelector(selector, out var segs, out error)) return found;
            foreach (var e in AllVisual())
            {
                if (!Matches(e, segs[segs.Count - 1])) continue;
                var si = segs.Count - 2;
                for (var anc = e.Parent; anc != null && anc != Root && si >= 0; anc = anc.Parent)
                    if (Matches(anc, segs[si])) si--;
                if (si < 0) found.Add(e);
            }
            return found;
        }

        /// <summary>Exactly one element for <paramref name="selector"/>, or an error naming the matches.</summary>
        public XElement FindOne(string selector, string role, out string error)
        {
            var found = Find(selector, out error);
            if (error != null) return null;
            if (found.Count == 1) return found[0];
            if (found.Count == 0)
            {
                error = $"{role} '{selector}' matches no element in the UXML.";
                return null;
            }
            error = $"{role} '{selector}' is ambiguous ({found.Count} matches: {string.Join(", ", found.Take(5).Select(PathOf))}{(found.Count > 5 ? ", …" : "")}). Use a full path or add #name.";
            return null;
        }

        // ── Formatting helpers ────────────────────────────────────────

        /// <summary>Whitespace after the last newline before <paramref name="e"/> ("" when on the first line / inline).</summary>
        public static string IndentOf(XNode e)
        {
            if (e.PreviousNode is XText t && string.IsNullOrWhiteSpace(t.Value))
            {
                var s = t.Value.Replace("\r\n", "\n");
                var nl = s.LastIndexOf('\n');
                if (nl >= 0) return s.Substring(nl + 1);
            }
            return "";
        }

        /// <summary>Indentation unit of the file (child indent minus parent indent), default four spaces.</summary>
        public string IndentUnit()
        {
            foreach (var e in Root.Descendants())
            {
                if (e.Parent == null) continue;
                var mine = IndentOf(e);
                var parent = e.Parent == Root ? IndentOf(Root) : IndentOf(e.Parent);
                if (mine.Length > parent.Length && mine.StartsWith(parent, StringComparison.Ordinal))
                    return mine.Substring(parent.Length);
            }
            return "    ";
        }

        private string ChildIndent(XElement parent)
        {
            var first = parent.Elements().FirstOrDefault();
            if (first != null)
            {
                var i = IndentOf(first);
                if (i.Length > 0 || first.PreviousNode is XText) return i;
            }
            return IndentOf(parent) + IndentUnit();
        }

        /// <summary>Remove an element together with the whitespace that indented it.</summary>
        public static void Detach(XElement e)
        {
            if (e.PreviousNode is XText t && string.IsNullOrWhiteSpace(t.Value)) t.Remove();
            e.Remove();
        }

        /// <summary>
        /// Insert <paramref name="el"/> as the <paramref name="index"/>-th visual child
        /// of <paramref name="parent"/> (append when null/out of range), indented like
        /// its siblings; nested children of <paramref name="el"/> are re-indented too.
        /// </summary>
        public void Insert(XElement parent, int? index, XElement el)
        {
            var indent = ChildIndent(parent);
            Reindent(el, indent, IndentUnit());
            var visual = VisualChildren(parent).ToList();
            if (index.HasValue && index.Value < 0) index = 0;
            if (index.HasValue && index.Value < visual.Count)
            {
                var anchor = visual[index.Value];
                var ws = anchor.PreviousNode as XText;
                if (ws != null && string.IsNullOrWhiteSpace(ws.Value) && ws.Value.Contains("\n"))
                    anchor.AddBeforeSelf(el, new XText("\n" + indent));
                else
                    anchor.AddBeforeSelf(el);
                return;
            }
            if (parent.LastNode is XText tail && string.IsNullOrWhiteSpace(tail.Value) && tail.Value.Contains("\n"))
            {
                tail.AddBeforeSelf(new XText("\n" + indent), el);
                return;
            }
            if (!parent.Nodes().Any())
            {
                parent.Add(new XText("\n" + indent), el, new XText("\n" + (parent == Root ? IndentOf(Root) : IndentOf(parent))));
                return;
            }
            parent.Add(new XText("\n" + indent), el, new XText("\n" + IndentOf(parent)));
        }

        private static void Reindent(XElement el, string indent, string unit)
        {
            var children = el.Elements().ToList();
            if (children.Count == 0) return;
            foreach (var t in el.Nodes().OfType<XText>().Where(t => string.IsNullOrWhiteSpace(t.Value)).ToList()) t.Remove();
            var childIndent = indent + unit;
            foreach (var c in children)
            {
                c.AddBeforeSelf(new XText("\n" + childIndent));
                Reindent(c, childIndent, unit);
            }
            el.Add(new XText("\n" + indent));
        }

        // ── Element construction ──────────────────────────────────────

        /// <summary>
        /// Build an element from a spec {type, name, classes, text, style,
        /// attributes {k: v}, children [...]}. Attribute values: strings as
        /// given, booleans as true/false, numbers invariant.
        /// </summary>
        public XElement Build(Dictionary<string, object> spec, out string error)
        {
            error = null;
            var typeName = spec.TryGetValue("type", out var tn) && tn != null ? tn.ToString() : "VisualElement";
            var type = ResolveTypeName(typeName, out error);
            if (type == null) return null;
            var el = new XElement(NameFor(type));
            if (spec.TryGetValue("name", out var n) && n != null && n.ToString().Length > 0) el.SetAttributeValue("name", n.ToString());
            var classes = ClassList(spec.TryGetValue("classes", out var cl) ? cl : spec.TryGetValue("class", out var cl2) ? cl2 : null);
            if (classes.Count > 0) el.SetAttributeValue("class", string.Join(" ", classes));
            if (spec.TryGetValue("text", out var text) && text != null) el.SetAttributeValue("text", AttributeString(text));
            if (spec.TryGetValue("style", out var style) && style != null)
                el.SetAttributeValue("style", style is Dictionary<string, object> sd ? InlineStyle(sd) : style.ToString());
            if (spec.TryGetValue("attributes", out var attrs) && attrs is Dictionary<string, object> ad)
            {
                foreach (var kv in ad)
                {
                    if (!TryAttributeName(kv.Key, out var an, out error)) return null;
                    el.SetAttributeValue(an, kv.Value == null ? null : AttributeString(kv.Value));
                }
            }
            if (spec.TryGetValue("children", out var ch) && ch is List<object> list)
            {
                foreach (var c in list)
                {
                    if (!(c is Dictionary<string, object> cd)) { error = "children must be element specs ({type, name, …})."; return null; }
                    var child = Build(cd, out error);
                    if (child == null) return null;
                    el.Add(child);
                }
            }
            return el;
        }

        public static List<string> ClassList(object raw)
        {
            var result = new List<string>();
            if (raw is List<object> l) { foreach (var o in l) if (o != null) result.AddRange(o.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)); }
            else if (raw != null) result.AddRange(raw.ToString().Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries));
            for (var i = 0; i < result.Count; i++) result[i] = result[i].TrimStart('.');
            return result.Distinct().ToList();
        }

        public static string AttributeString(object v)
        {
            switch (v)
            {
                case bool b: return b ? "true" : "false";
                case double d: return d.ToString("R", CultureInfo.InvariantCulture);
                case float f: return f.ToString("R", CultureInfo.InvariantCulture);
                case long l: return l.ToString(CultureInfo.InvariantCulture);
                case int i: return i.ToString(CultureInfo.InvariantCulture);
                case List<object> list: return string.Join(",", list.Select(AttributeString));
                default: return v.ToString();
            }
        }

        /// <summary>{"width": "100px", "background-color": "#333"} → "width: 100px; background-color: #333;". camelCase keys become kebab-case; numbers become px.</summary>
        public static string InlineStyle(Dictionary<string, object> d)
        {
            var parts = new List<string>();
            foreach (var kv in d)
            {
                if (kv.Value == null) continue;
                var uss = UitkStyles.ToUssName(kv.Key);
                var isNumber = kv.Value is double || kv.Value is long || kv.Value is int || kv.Value is float;
                var noPx = uss == "flex-grow" || uss == "flex-shrink" || uss == "opacity" || uss == "flex" || uss == "rotate" || uss == "scale";
                var val = isNumber && !noPx ? AttributeString(kv.Value) + "px" : AttributeString(kv.Value);
                parts.Add(uss + ": " + val + ";");
            }
            return string.Join(" ", parts);
        }

        private static bool TryAttributeName(string key, out XName name, out string error)
        {
            error = null;
            name = null;
            try
            {
                name = XName.Get(key);
                return true;
            }
            catch (XmlException)
            {
                error = $"'{key}' is not a valid XML attribute name.";
                return false;
            }
        }

        public static bool TrySetAttribute(XElement el, string key, object value, out string error)
        {
            if (!TryAttributeName(key, out var name, out error)) return false;
            el.SetAttributeValue(name, value == null ? null : AttributeString(value));
            return true;
        }

        public static void AddClasses(XElement el, IEnumerable<string> add, IEnumerable<string> remove)
        {
            var list = ClassesOf(el).ToList();
            if (remove != null) foreach (var r in remove) list.RemoveAll(c => c == r);
            if (add != null) foreach (var a in add) if (!list.Contains(a)) list.Add(a);
            el.SetAttributeValue("class", list.Count == 0 ? null : string.Join(" ", list));
        }

        // ── Style sheet references ────────────────────────────────────

        /// <summary>Style elements directly under <paramref name="owner"/> (the root or an element).</summary>
        public static IEnumerable<XElement> StyleElements(XElement owner) => owner.Elements().Where(e => e.Name.LocalName == "Style");

        /// <summary>
        /// Resolve a Style src to a project path: "project://database/Assets/a%20b.uss?…#x",
        /// "/Assets/x.uss", "Assets/x.uss" or a path relative to the UXML's folder.
        /// </summary>
        public static string ResolveStyleSrc(string src, string uxmlAssetPath)
        {
            if (string.IsNullOrEmpty(src)) return null;
            var s = src.Trim();
            const string project = "project://database/";
            if (s.StartsWith(project, StringComparison.OrdinalIgnoreCase)) s = s.Substring(project.Length);
            var q = s.IndexOfAny(new[] { '?', '#' });
            if (q >= 0) s = s.Substring(0, q);
            s = Uri.UnescapeDataString(s).Replace('\\', '/');
            if (s.StartsWith("/", StringComparison.Ordinal)) s = s.TrimStart('/');
            if (s.StartsWith("Assets/", StringComparison.Ordinal) || s.StartsWith("Packages/", StringComparison.Ordinal)) return s;
            var folder = string.IsNullOrEmpty(uxmlAssetPath) ? "Assets" : uxmlAssetPath.Substring(0, Math.Max(0, uxmlAssetPath.LastIndexOf('/')));
            var parts = new List<string>(folder.Split('/'));
            foreach (var seg in s.Split('/'))
            {
                if (seg == "." || seg.Length == 0) continue;
                if (seg == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
                else parts.Add(seg);
            }
            return string.Join("/", parts);
        }

        /// <summary>The src to write for a stylesheet: relative when it sits in the UXML's folder (or below), else a project:// URL.</summary>
        public static string StyleSrcFor(string ussAssetPath, string uxmlAssetPath)
        {
            var folder = uxmlAssetPath.Substring(0, Math.Max(0, uxmlAssetPath.LastIndexOf('/'))) + "/";
            if (ussAssetPath.StartsWith(folder, StringComparison.Ordinal)) return ussAssetPath.Substring(folder.Length);
            return "project://database/" + ussAssetPath.Replace(" ", "%20");
        }

        /// <summary>Add a &lt;Style src&gt; to <paramref name="owner"/> after its existing Style elements (first child otherwise). False when already linked.</summary>
        public bool AddStyle(XElement owner, string ussAssetPath, string uxmlAssetPath)
        {
            var existing = StyleElements(owner).ToList();
            if (existing.Any(e => ResolveStyleSrc((string)e.Attribute("src") ?? (string)e.Attribute("path"), uxmlAssetPath) == ussAssetPath)) return false;
            var style = new XElement(owner.GetDefaultNamespace() + "Style", new XAttribute("src", StyleSrcFor(ussAssetPath, uxmlAssetPath)));
            var indent = ChildIndent(owner);
            if (existing.Count > 0)
            {
                existing[existing.Count - 1].AddAfterSelf(new XText("\n" + indent), style);
                return true;
            }
            var first = owner.Elements().FirstOrDefault();
            if (first != null)
            {
                var ws = first.PreviousNode as XText;
                if (ws != null && string.IsNullOrWhiteSpace(ws.Value) && ws.Value.Contains("\n")) first.AddBeforeSelf(style, new XText("\n" + indent));
                else first.AddBeforeSelf(style);
                return true;
            }
            Insert(owner, null, style);
            return true;
        }

        /// <summary>Remove every Style under <paramref name="owner"/> that points at <paramref name="ussAssetPath"/>; returns how many.</summary>
        public int RemoveStyle(XElement owner, string ussAssetPath, string uxmlAssetPath)
        {
            var hits = StyleElements(owner).Where(e => ResolveStyleSrc((string)e.Attribute("src") ?? (string)e.Attribute("path"), uxmlAssetPath) == ussAssetPath).ToList();
            foreach (var h in hits) Detach(h);
            return hits.Count;
        }

        /// <summary>Every stylesheet referenced anywhere in the file: {src, resolved, element}.</summary>
        public List<object> StyleReferences(string uxmlAssetPath)
        {
            var list = new List<object>();
            foreach (var s in Root.Descendants().Where(e => e.Name.LocalName == "Style"))
            {
                var src = (string)s.Attribute("src") ?? (string)s.Attribute("path");
                list.Add(new Dictionary<string, object>
                {
                    { "src", src },
                    { "assetPath", ResolveStyleSrc(src, uxmlAssetPath) },
                    { "on", s.Parent == Root ? "(root)" : PathOf(s.Parent) },
                    { "line", (long)LineOf(s) }
                });
            }
            return list;
        }
    }
}

#endif
