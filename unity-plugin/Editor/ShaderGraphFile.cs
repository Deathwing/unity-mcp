// ShaderGraphFile — pure reader/surgical editor for .shadergraph files. Since
// Shader Graph 10 the file is "MultiJson": a sequence of top-level JSON
// objects ({m_Type, m_ObjectId, …}), the first being the GraphData whose
// m_Properties / m_Keywords / m_ActiveTargets reference the others by m_Id.
// Reads parse every object; edits replace ONE top-level field of ONE object
// in the original text (everything else stays byte-identical), so a graph
// written by any Shader Graph version round-trips untouched. No Unity API.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace UnityMCP
{
    internal sealed class SgObject
    {
        /// <summary>Index of the opening '{' in the file text.</summary>
        public int Start;
        /// <summary>Index just past the closing '}'.</summary>
        public int End;
        public Dictionary<string, object> Data;

        public string Type => Data != null && Data.TryGetValue("m_Type", out var t) ? t as string ?? "" : "";
        public string Id => Data != null && Data.TryGetValue("m_ObjectId", out var t) ? t as string ?? "" : "";
        /// <summary>Type name without namespace ("Vector1ShaderProperty").</summary>
        public string ShortType
        {
            get
            {
                var t = Type;
                var dot = t.LastIndexOf('.');
                return dot >= 0 ? t.Substring(dot + 1) : t;
            }
        }
    }

    internal sealed class SgGraph
    {
        public string Text;
        public List<SgObject> Objects = new List<SgObject>();
        public Dictionary<string, SgObject> ById = new Dictionary<string, SgObject>(StringComparer.Ordinal);

        public SgObject Root => Objects.Count > 0 ? Objects[0] : null;

        /// <summary>Objects referenced by the root's list field (m_Properties, m_Keywords, m_ActiveTargets, …), in order.</summary>
        public List<SgObject> RootList(string field)
        {
            var result = new List<SgObject>();
            if (Root?.Data == null || !Root.Data.TryGetValue(field, out var raw) || !(raw is List<object> list)) return result;
            foreach (var item in list)
            {
                var id = Ref(item);
                if (id != null && ById.TryGetValue(id, out var o)) result.Add(o);
            }
            return result;
        }

        /// <summary>{"m_Id": "…"} → "…".</summary>
        public static string Ref(object item) =>
            item is Dictionary<string, object> d && d.TryGetValue("m_Id", out var id) ? id as string : null;
    }

    internal static class ShaderGraphFile
    {
        /// <summary>Split and parse the MultiJson text. Null + error when it is not a Shader Graph file.</summary>
        public static SgGraph Parse(string text, out string error)
        {
            error = null;
            var g = new SgGraph { Text = text ?? "" };
            var s = g.Text;
            int depth = 0, start = -1;
            bool inString = false, escape = false;
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (inString)
                {
                    if (escape) escape = false;
                    else if (c == '\\') escape = true;
                    else if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') inString = true;
                else if (c == '{')
                {
                    if (depth == 0) start = i;
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth < 0) { error = $"Unbalanced '}}' at offset {i}."; return null; }
                    if (depth == 0)
                    {
                        var json = s.Substring(start, i - start + 1);
                        var data = MiniJSON.Deserialize(json) as Dictionary<string, object>;
                        if (data == null) { error = $"Object at offset {start} is not valid JSON."; return null; }
                        var o = new SgObject { Start = start, End = i + 1, Data = data };
                        g.Objects.Add(o);
                        if (o.Id.Length > 0) g.ById[o.Id] = o;
                    }
                }
            }
            if (depth != 0 || inString) { error = "Truncated JSON (unbalanced braces or an open string)."; return null; }
            if (g.Objects.Count == 0) { error = "No JSON objects found."; return null; }
            var rootType = g.Root.Type;
            if (!rootType.EndsWith(".GraphData", StringComparison.Ordinal))
            {
                error = g.Objects.Count == 1 && g.Root.Data.ContainsKey("m_SerializedProperties")
                    ? "This is a pre-10.x (legacy single-object) Shader Graph; open and re-save it in the Shader Graph editor to upgrade it."
                    : $"The first object is '{rootType}', not UnityEditor.ShaderGraph.GraphData.";
                return null;
            }
            return g;
        }

        /// <summary>Text span [valueStart, valueEnd) of top-level field <paramref name="key"/> inside <paramref name="obj"/>; false when absent.</summary>
        public static bool FindField(string text, SgObject obj, string key, out int valueStart, out int valueEnd)
        {
            valueStart = valueEnd = -1;
            var depth = 0;
            for (var i = obj.Start; i < obj.End; i++)
            {
                var c = text[i];
                if (c == '"')
                {
                    var strEnd = SkipString(text, i);
                    if (depth == 1)
                    {
                        // Is this string a key (followed by ':')?
                        var j = strEnd;
                        while (j < obj.End && char.IsWhiteSpace(text[j])) j++;
                        if (j < obj.End && text[j] == ':')
                        {
                            var name = text.Substring(i + 1, strEnd - i - 2);
                            if (name == key)
                            {
                                j++;
                                while (j < obj.End && char.IsWhiteSpace(text[j])) j++;
                                valueStart = j;
                                valueEnd = SkipValue(text, j);
                                return valueEnd > valueStart;
                            }
                            // Skip this key's value wholesale.
                            j++;
                            while (j < obj.End && char.IsWhiteSpace(text[j])) j++;
                            i = SkipValue(text, j) - 1;
                            continue;
                        }
                    }
                    i = strEnd - 1;
                    continue;
                }
                if (c == '{' || c == '[') depth++;
                else if (c == '}' || c == ']') depth--;
            }
            return false;
        }

        /// <summary>Index just past the string literal starting at <paramref name="i"/> (which is '"').</summary>
        private static int SkipString(string s, int i)
        {
            var escape = false;
            for (var k = i + 1; k < s.Length; k++)
            {
                var c = s[k];
                if (escape) { escape = false; continue; }
                if (c == '\\') { escape = true; continue; }
                if (c == '"') return k + 1;
            }
            return s.Length;
        }

        /// <summary>Index just past the JSON value starting at <paramref name="i"/>.</summary>
        private static int SkipValue(string s, int i)
        {
            if (i >= s.Length) return i;
            var c = s[i];
            if (c == '"') return SkipString(s, i);
            if (c == '{' || c == '[')
            {
                var depth = 0;
                for (var k = i; k < s.Length; k++)
                {
                    var ch = s[k];
                    if (ch == '"') { k = SkipString(s, k) - 1; continue; }
                    if (ch == '{' || ch == '[') depth++;
                    else if (ch == '}' || ch == ']')
                    {
                        depth--;
                        if (depth == 0) return k + 1;
                    }
                }
                return s.Length;
            }
            var e = i;
            while (e < s.Length && s[e] != ',' && s[e] != '}' && s[e] != ']' && !char.IsWhiteSpace(s[e])) e++;
            return e;
        }

        /// <summary>Text with top-level field <paramref name="key"/> of <paramref name="obj"/> replaced by <paramref name="newValueJson"/>; null when the field is absent.</summary>
        public static string ReplaceField(string text, SgObject obj, string key, string newValueJson)
        {
            if (!FindField(text, obj, key, out var a, out var b)) return null;
            return text.Substring(0, a) + newValueJson + text.Substring(b);
        }

        // ── Value JSON (written the way Shader Graph writes it) ───────

        public static string Num(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) v = 0;
            var s = v.ToString("R", CultureInfo.InvariantCulture);
            if (s.IndexOf('.') < 0 && s.IndexOf('E') < 0 && s.IndexOf('e') < 0) s += ".0";
            return s;
        }

        public static string Obj(params (string key, double value)[] fields) =>
            "{\n        " + string.Join(",\n        ", fields.Select(f => $"\"{f.key}\": {Num(f.value)}")) + "\n    }";

        /// <summary>Texture2DShaderProperty m_Value for a texture (guid + local file id) or none.</summary>
        public static string TextureValue(string guid, long fileId, int type = 3)
        {
            var inner = string.IsNullOrEmpty(guid)
                ? "{\"texture\":{\"instanceID\":0}}"
                : "{\"texture\":{\"fileID\":" + fileId.ToString(CultureInfo.InvariantCulture) + ",\"guid\":\"" + guid + "\",\"type\":" + type.ToString(CultureInfo.InvariantCulture) + "}}";
            return "{\n        \"m_SerializedTexture\": " + MiniJSON.Serialize(inner) + ",\n        \"m_Guid\": \"\"\n    }";
        }

        /// <summary>The guid inside a serialized texture reference string, or null.</summary>
        public static string TextureGuid(object mValue)
        {
            if (!(mValue is Dictionary<string, object> d) || !d.TryGetValue("m_SerializedTexture", out var st) || !(st is string s) || s.Length == 0) return null;
            var inner = MiniJSON.Deserialize(s) as Dictionary<string, object>;
            if (inner == null) return null;
            foreach (var kv in inner)
                if (kv.Value is Dictionary<string, object> r && r.TryGetValue("guid", out var gd) && gd is string guid && guid.Length > 0) return guid;
            return null;
        }

        // ── Property / keyword description ────────────────────────────

        public static string ReferenceName(SgObject o)
        {
            var d = o.Data;
            var ov = d.TryGetValue("m_OverrideReferenceName", out var x) ? x as string : null;
            if (!string.IsNullOrEmpty(ov)) return ov;
            return d.TryGetValue("m_DefaultReferenceName", out var y) ? y as string ?? "" : "";
        }

        public static string DisplayName(SgObject o) => o.Data.TryGetValue("m_Name", out var n) ? n as string ?? "" : "";

        /// <summary>"Float", "Vector2", "Color", "Texture2D", "Boolean", … from the property's m_Type.</summary>
        public static string PropertyKind(SgObject o)
        {
            var t = o.ShortType;
            if (t.EndsWith("ShaderProperty", StringComparison.Ordinal)) t = t.Substring(0, t.Length - "ShaderProperty".Length);
            return t == "Vector1" ? "Float" : t;
        }

        public static readonly string[] FloatModes = { "Default", "Slider", "Integer", "Enum" };
        public static readonly string[] KeywordDefinitions = { "ShaderFeature", "MultiCompile", "Predefined", "DynamicBranch" };
    }
}

#endif
