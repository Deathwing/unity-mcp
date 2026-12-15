// MiniJSON — minimal JSON parser/serializer (no external dependencies).
// Handles nested dicts, arrays, strings, numbers, booleans, null, and
// anonymous objects (through JsonValue). Every integral type is a number;
// integers beyond ±(2^53-1) are written as strings so JavaScript readers keep
// them exact, and the parser reads integers beyond long as ulong / double.
// Other unknown objects are written as their ToString text: use
// JsonValue.Serialize for DTOs and structs.
// The parser reads text from the network before a client has authenticated,
// so it refuses objects and arrays nested deeper than MaxDepth with a
// FormatException. Without that limit, a short line of brackets would
// overflow the stack, which no catch block can stop.
// Lives in the Runtime assembly so both the Editor bridge and the Player
// bridge (dev builds) can use it.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace UnityMCP
{
    public static class MiniJSON
    {
        /// <summary>
        /// The deepest nesting of objects and arrays Deserialize accepts (the outermost one is
        /// level 1). Deeper input throws a FormatException. Tool arguments and protocol frames
        /// nest a few levels.
        /// </summary>
        internal const int MaxDepth = 128;

        /// <summary>Parses JSON text. Malformed text, or nesting deeper than <see cref="MaxDepth"/>, throws.</summary>
        public static object Deserialize(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            return Parser.Parse(json);
        }

        public static string Serialize(object obj)
        {
            using (var writer = new StringWriter(CultureInfo.InvariantCulture))
            {
                Serialize(obj, writer);
                return writer.ToString();
            }
        }

        /// <summary>Write directly to the destination without allocating a complete JSON string.</summary>
        public static void Serialize(object obj, TextWriter writer) => new Serializer(writer).SerializeValue(obj);

        /// <summary>
        /// "Infinity" / "-Infinity" / "NaN" for a non-finite float or double
        /// (how the serializer writes them, as JSON strings), else null.
        /// </summary>
        public static string NonFiniteToken(object number)
        {
            double d;
            if (number is double dd) d = dd;
            else if (number is float f) d = f;
            else return null;
            if (double.IsNaN(d)) return "NaN";
            if (double.IsPositiveInfinity(d)) return "Infinity";
            if (double.IsNegativeInfinity(d)) return "-Infinity";
            return null;
        }

        private sealed class Parser : IDisposable
        {
            private StringReader _reader;
            private int _depth;

            public static object Parse(string json)
            {
                using (var parser = new Parser(json))
                    return parser.ParseValue();
            }

            private Parser(string json) { _reader = new StringReader(json); }

            public void Dispose() { _reader?.Dispose(); }

            private object ParseValue()
            {
                SkipWhitespace();
                var c = PeekChar();
                switch (c)
                {
                    case '{': return ParseObject();
                    case '[': return ParseArray();
                    case '"': return ParseString();
                    case '-':
                    case '0': case '1': case '2': case '3': case '4':
                    case '5': case '6': case '7': case '8': case '9':
                        return ParseNumber();
                    default:
                        return ParseLiteral();
                }
            }

            private Dictionary<string, object> ParseObject()
            {
                ReadChar(); // consume '{'
                EnterContainer();
                var dict = new Dictionary<string, object>();

                while (true)
                {
                    SkipWhitespace();
                    if (PeekChar() == '}') { ReadChar(); _depth--; return dict; }
                    if (dict.Count > 0) { Expect(','); SkipWhitespace(); }
                    var key = ParseString();
                    SkipWhitespace();
                    Expect(':');
                    dict[key] = ParseValue();
                }
            }

            private List<object> ParseArray()
            {
                ReadChar(); // consume '['
                EnterContainer();
                var list = new List<object>();

                while (true)
                {
                    SkipWhitespace();
                    if (PeekChar() == ']') { ReadChar(); _depth--; return list; }
                    if (list.Count > 0) { Expect(','); }
                    list.Add(ParseValue());
                }
            }

            // Every nested object or array costs two stack frames; a stack overflow ends
            // the process (Unity Editor or player) without running any catch block.
            private void EnterContainer()
            {
                if (++_depth > MaxDepth)
                    throw new FormatException($"JSON nests deeper than {MaxDepth} levels.");
            }

            private string ParseString()
            {
                Expect('"');
                var sb = new StringBuilder();
                while (true)
                {
                    var c = ReadChar();
                    if (c == '"') return sb.ToString();
                    if (c == '\\')
                    {
                        c = ReadChar();
                        switch (c)
                        {
                            case '"': case '\\': case '/': sb.Append(c); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                var hex = new char[4];
                                for (int i = 0; i < 4; i++) hex[i] = ReadChar();
                                sb.Append((char)Convert.ToInt32(new string(hex), 16));
                                break;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
            }

            private object ParseNumber()
            {
                var sb = new StringBuilder();
                var isFloat = false;

                while (true)
                {
                    var c = PeekChar();
                    if (c == '.' || c == 'e' || c == 'E') isFloat = true;
                    if (char.IsDigit(c) || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E')
                    {
                        sb.Append(ReadChar());
                    }
                    else break;
                }

                var s = sb.ToString();
                if (!isFloat)
                {
                    if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                    {
                        if (l >= int.MinValue && l <= int.MaxValue) return (int)l;
                        return l;
                    }
                    // Beyond long: ulong, else the nearest double — never a silent 0.
                    if (ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong ul))
                        return ul;
                }
                if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out double d))
                    return d;
                return 0;
            }

            private object ParseLiteral()
            {
                var sb = new StringBuilder();
                while (char.IsLetter(PeekChar())) sb.Append(ReadChar());
                var s = sb.ToString();
                if (s == "true") return true;
                if (s == "false") return false;
                if (s == "null") return null;
                throw new Exception($"Unexpected literal: {s}");
            }

            private void SkipWhitespace()
            {
                while (char.IsWhiteSpace(PeekChar())) ReadChar();
            }

            private char PeekChar()
            {
                var c = _reader.Peek();
                return c < 0 ? '\0' : (char)c;
            }

            private char ReadChar()
            {
                var c = _reader.Read();
                if (c < 0) throw new Exception("Unexpected end of JSON");
                return (char)c;
            }

            private void Expect(char expected)
            {
                var c = ReadChar();
                if (c != expected) throw new Exception($"Expected '{expected}' but got '{c}'");
            }
        }

        private sealed class Serializer
        {
            private readonly TextWriter _writer;
            public Serializer(TextWriter writer) { _writer = writer; }

            public void SerializeValue(object obj)
            {
                if (obj == null) { _writer.Write("null"); return; }
                if (obj is string str) { SerializeString(str); return; }
                if (obj is bool b) { _writer.Write(b ? "true" : "false"); return; }
                if (obj is IDictionary<string, object> dict) { SerializeObject(dict); return; }
                if (obj is IList<object> list) { SerializeArray(list); return; }
                if (obj is IList<string> sList) { SerializeStringList(sList); return; }
                if (SerializeNumber(obj)) return;
                // Typed dictionaries (e.g. Dictionary<string, string>) — the
                // generic IDictionary<string, object> check above misses them.
                if (obj is System.Collections.IDictionary anyDict)
                {
                    _writer.Write('{');
                    bool firstEntry = true;
                    foreach (System.Collections.DictionaryEntry kv in anyDict)
                    {
                        if (!firstEntry) _writer.Write(',');
                        firstEntry = false;
                        SerializeString(kv.Key?.ToString() ?? "");
                        _writer.Write(':');
                        SerializeValue(kv.Value);
                    }
                    _writer.Write('}');
                    return;
                }
                // Any other enumerable (List<Dictionary<…>>, arrays, LINQ
                // .ToList() results, …) — without this, typed collections
                // silently degrade to their type name via ToString().
                if (obj is System.Collections.IEnumerable enumerable)
                {
                    _writer.Write('[');
                    bool firstItem = true;
                    foreach (var item in enumerable)
                    {
                        if (!firstItem) _writer.Write(',');
                        firstItem = false;
                        SerializeValue(item);
                    }
                    _writer.Write(']');
                    return;
                }
                // An anonymous object (`new { a, b }`) has no other JSON form than its
                // fields; every other unknown type keeps its text form here.
                if (IsAnonymousType(obj.GetType())) { SerializeValue(JsonValue.Normalize(obj)); return; }
                SerializeString(obj.ToString());
            }

            /// <summary>
            /// Every integral type, float, double and decimal as a JSON number.
            /// Integers beyond ±(2^53-1) and decimals a double cannot hold exactly
            /// are written as strings (JavaScript's JSON.parse would round them).
            /// JSON has no Infinity / NaN: a bare token would make the whole line
            /// unparseable on the TS side, so they become the strings
            /// "Infinity" / "-Infinity" / "NaN".
            /// </summary>
            private bool SerializeNumber(object obj)
            {
                switch (obj)
                {
                    case int i: _writer.Write(i.ToString(CultureInfo.InvariantCulture)); return true;
                    case long l: WriteInteger(l); return true;
                    case uint ui: _writer.Write(ui.ToString(CultureInfo.InvariantCulture)); return true;
                    case short sh: _writer.Write(sh.ToString(CultureInfo.InvariantCulture)); return true;
                    case ushort us: _writer.Write(us.ToString(CultureInfo.InvariantCulture)); return true;
                    case byte by: _writer.Write(by.ToString(CultureInfo.InvariantCulture)); return true;
                    case sbyte sb: _writer.Write(sb.ToString(CultureInfo.InvariantCulture)); return true;
                    case ulong ul:
                        if (ul <= JsonValue.MaxSafeInteger) _writer.Write(ul.ToString(CultureInfo.InvariantCulture));
                        else SerializeString(ul.ToString(CultureInfo.InvariantCulture));
                        return true;
                    case float f:
                        // The shortest text that reads back as the same float (default formatting keeps only 7 digits).
                        if (MiniJSON.NonFiniteToken(f) is string fToken) SerializeString(fToken);
                        else _writer.Write(JsonValue.FloatText(f));
                        return true;
                    case double d:
                        if (MiniJSON.NonFiniteToken(d) is string dToken) SerializeString(dToken);
                        else _writer.Write(d.ToString(CultureInfo.InvariantCulture));
                        return true;
                    case decimal m:
                        var text = m.ToString(CultureInfo.InvariantCulture);
                        bool exact;
                        try { exact = (decimal)(double)m == m; }
                        catch (OverflowException) { exact = false; }
                        if (exact) _writer.Write(text);
                        else SerializeString(text);
                        return true;
                    default:
                        return false;
                }
            }

            private void WriteInteger(long l)
            {
                if (l > JsonValue.MaxSafeInteger || l < -JsonValue.MaxSafeInteger) SerializeString(l.ToString(CultureInfo.InvariantCulture));
                else _writer.Write(l.ToString(CultureInfo.InvariantCulture));
            }

            private static bool IsAnonymousType(Type type) =>
                type.Name.Contains("AnonymousType") && type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false);

            private void SerializeObject(IDictionary<string, object> dict)
            {
                _writer.Write('{');
                bool first = true;
                foreach (var kv in dict)
                {
                    if (!first) _writer.Write(',');
                    first = false;
                    SerializeString(kv.Key);
                    _writer.Write(':');
                    SerializeValue(kv.Value);
                }
                _writer.Write('}');
            }

            private void SerializeArray(IList<object> list)
            {
                _writer.Write('[');
                for (int i = 0; i < list.Count; i++)
                {
                    if (i > 0) _writer.Write(',');
                    SerializeValue(list[i]);
                }
                _writer.Write(']');
            }

            private void SerializeStringList(IList<string> list)
            {
                _writer.Write('[');
                for (int i = 0; i < list.Count; i++)
                {
                    if (i > 0) _writer.Write(',');
                    SerializeString(list[i]);
                }
                _writer.Write(']');
            }

            private void SerializeString(string str)
            {
                _writer.Write('"');
                foreach (var c in str)
                {
                    switch (c)
                    {
                        case '"': _writer.Write("\\\""); break;
                        case '\\': _writer.Write("\\\\"); break;
                        case '\b': _writer.Write("\\b"); break;
                        case '\f': _writer.Write("\\f"); break;
                        case '\n': _writer.Write("\\n"); break;
                        case '\r': _writer.Write("\\r"); break;
                        case '\t': _writer.Write("\\t"); break;
                        default:
                            if (c < 0x20)
                                _writer.Write($"\\u{(int)c:X4}");
                            else
                                _writer.Write(c);
                            break;
                    }
                }
                _writer.Write('"');
            }
        }
    }
}
