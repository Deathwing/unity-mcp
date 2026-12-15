// JsonValue — turns any CLR value into MiniJSON-safe data (Dictionary<string,
// object>, List<object>, string, bool, long, double, null). One normalizer for
// everything that leaves the editor or a development player as data:
// run_command results, [MCPPlayerCommand] results, and reflect /
// invoke_member values (ReflectedValueJson configures it for those).
//
// Plain objects (anonymous types, records, DTOs, structs) are expanded from
// their instance FIELDS, auto-property backing fields and anonymous-type
// fields under their property names: no getter runs, so reading a value has no
// side effects and works in IL2CPP players. Unity engine / editor / package
// classes that are not UnityEngine.Object (VisualElement, InputAction …) get
// their text form and one level of scalar fields only: their private graphs
// reach whole panels and device lists. Every cut (depth, element count, size
// budget, reference cycle, unsupported type, exception while reading,
// engine internals) leaves an explicit marker ("$truncated" / "$unsupported")
// in the data and an entry in Truncations — a cut collection with kept /
// originalCount / omitted entry counts — so a value is never silently
// replaced by its type name. Sequences are enumerated exactly once (lazy LINQ
// runs agent code).
//
// Numbers: integral types become long; magnitudes beyond 2^53-1 (ulong ids,
// EntityIds) become decimal strings because JSON readers such as JavaScript
// round them; floats keep their shortest round-trip form; NaN/Infinity become
// the strings MiniJSON already uses.
//
// Agent code can call JsonValue.Serialize(obj) to write an anonymous object or
// a DTO as real JSON; MiniJSON.Serialize alone writes unknown types as text.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using UnityEngine;

namespace UnityMCP
{
    public sealed class JsonValue
    {
        /// <summary>2^53-1: the largest integer every JSON reader (JavaScript included) keeps exact.</summary>
        public const long MaxSafeInteger = 9007199254740991L;

        /// <summary>Containers nested deeper than this become a "max depth" marker.</summary>
        public int MaxDepth = 32;
        /// <summary>Entries kept per list, dictionary or object.</summary>
        public int MaxElements = 100_000;
        /// <summary>
        /// Shrink only: entries kept per list whose items are all strings (or
        /// nulls) when larger than MaxElements — a flat list of asset paths or
        /// ids, which MaxBytes bounds anyway. Lists of numbers or bools (mesh
        /// indices, raw bytes) keep MaxElements: thousands of them are tokens,
        /// rarely data an agent reads.
        /// </summary>
        public int MaxStringElements;
        /// <summary>Longer strings are cut (0 = no limit).</summary>
        public int MaxStringLength;
        /// <summary>Total values visited before the rest becomes a "size cap" marker.</summary>
        public int MaxNodes = 1_000_000;
        /// <summary>Estimated serialized size (characters) before the rest becomes a "size cap" marker.</summary>
        public long MaxBytes = 64L * 1024 * 1024;
        /// <summary>Add "$type" to every expanded object (live inspection); off for plain data results.</summary>
        public bool IncludeTypeNames;
        /// <summary>
        /// Expand .NET library and Unity engine classes field by field like project
        /// objects (live inspection, under tight caps); off: library objects as their
        /// public fields or text form, engine classes as text plus scalar fields.
        /// </summary>
        public bool ExpandLibraryObjects;
        /// <summary>Optional advice attached to depth / element markers.</summary>
        public string CutHint;

        /// <summary>Editor hook: how a live UnityEngine.Object is rendered (object, depth) → handle.</summary>
        internal Func<UnityEngine.Object, int, object> DescribeObject;

        private const int MaxRecordedTruncations = 20;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private readonly List<object> _truncations = new List<object>();
        private readonly List<string> _path = new List<string>();
        private readonly HashSet<object> _stack = new HashSet<object>(RefEq.Instance);
        private int _nodes;
        private long _bytes;

        /// <summary>
        /// The first cuts of the last conversion: {path, reason, type?, detail?}, plus
        /// kept / originalCount / omitted for a cut collection (kept only for an
        /// enumeration that threw) and originalLength / keptLength for a cut string.
        /// </summary>
        public List<object> Truncations => _truncations;
        /// <summary>All markers of the last conversion (Truncations keeps the first 20).</summary>
        public int TruncationCount { get; private set; }
        public bool Truncated => TruncationCount > 0;
        /// <summary>
        /// Markers that left data out which a deeper or narrower read would show
        /// (depth, elements, size, string length, engine internals) — not
        /// cycles, unsupported types or read errors, which no deeper read fixes.
        /// </summary>
        public int CutCount { get; private set; }
        /// <summary>
        /// Enumerations that threw part-way (their "error" marker carries kept): what came
        /// after the throw is missing, and no other read fills it in.
        /// </summary>
        public int EnumerationErrorCount { get; private set; }
        /// <summary>Approximate serialized size of the last conversion, in characters.</summary>
        public long EstimatedBytes => _bytes;

        private sealed class RefEq : IEqualityComparer<object>
        {
            public static readonly RefEq Instance = new RefEq();
            public new bool Equals(object a, object b) => ReferenceEquals(a, b);
            public int GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
        }

        /// <summary>Converts with the default caps, sized for receipts (depth 32, 100 000 entries per collection, ~64 MB).</summary>
        public static object Normalize(object value) => new JsonValue().ToJson(value);

        /// <summary>JSON text of any value: anonymous objects, DTOs, structs and collections keep their fields.</summary>
        public static string Serialize(object value) => MiniJSON.Serialize(Normalize(value));

        public object ToJson(object value)
        {
            Reset();
            return Node(value, 0);
        }

        /// <summary>
        /// Applies this instance's element / string / size caps to data that is
        /// ALREADY normalized (dictionaries, lists, scalars), with the same
        /// markers. Used to cut an inline copy of a result whose full form is
        /// kept elsewhere, without enumerating the original objects again.
        /// </summary>
        public object Shrink(object normalized)
        {
            Reset();
            return ShrinkNode(normalized);
        }

        private void Reset()
        {
            _nodes = 0;
            _bytes = 0;
            _stack.Clear();
            _path.Clear();
            _truncations.Clear();
            TruncationCount = 0;
            CutCount = 0;
            EnumerationErrorCount = 0;
        }

        // ─── Conversion ─────────────────────────────────────────────

        private bool OverBudget => _nodes >= MaxNodes || _bytes >= MaxBytes;

        private object Node(object value, int depth)
        {
            if (value == null) { _bytes += 4; return null; }
            if (OverBudget) return SizeMark();
            _nodes++;
            try
            {
                if (TryScalar(value, depth, out var scalar)) return scalar;

                var type = value.GetType();
                if (depth >= MaxDepth) return DepthMark(value, type);
                var tracked = !type.IsValueType;
                if (tracked && !_stack.Add(value)) return Mark("cycle", type);
                try
                {
                    // Tasks and exceptions nest like containers (Task<Task<…>>, a task whose
                    // result is itself), so they get the same depth and cycle guards.
                    if (value is Task task) return TaskNode(task, depth);
                    if (value is Exception exception) return ExceptionNode(exception, depth);
                    if (value is IDictionary dict) return DictionaryNode(dict, type, depth);
                    if (value is IEnumerable seq) return SequenceNode(seq, type, depth);
                    return ObjectNode(value, type, depth);
                }
                finally
                {
                    if (tracked) _stack.Remove(value);
                }
            }
            catch (Exception ex)
            {
                return ErrorMark(value.GetType(), ex);
            }
        }

        private bool TryScalar(object value, int depth, out object result)
        {
            switch (value)
            {
                case string s: result = Text(s); return true;
                case bool b: _bytes += 5; result = b; return true;
                case int i: result = Integer(i); return true;
                case long l: result = Integer(l); return true;
                case uint ui: result = Integer(ui); return true;
                case short sh: result = Integer(sh); return true;
                case ushort us: result = Integer(us); return true;
                case byte by: result = Integer(by); return true;
                case sbyte sb: result = Integer(sb); return true;
                case ulong ul: result = ul <= MaxSafeInteger ? Integer((long)ul) : Text(ul.ToString(Inv)); return true;
                case float f: _bytes += 12; result = FloatToJson(f); return true;
                case double d: _bytes += 20; result = DoubleToJson(d); return true;
                case decimal m: _bytes += 20; result = DecimalToJson(m); return true;
                case char c: result = Text(c.ToString()); return true;
                case Enum e: result = Text(e.ToString()); return true;
                case UnityEngine.Object uo: result = UnityObject(uo, depth); return true;
                case Type t: result = Text(t.FullName ?? t.Name); return true;
                case MemberInfo mi: result = Text(mi.ToString()); return true;
                case Delegate del: result = Text(DescribeDelegate(del)); return true;
                case Guid g: result = Text(g.ToString()); return true;
                case DateTime dt: result = Text(dt.ToString("o", Inv)); return true;
                case DateTimeOffset dto: result = Text(dto.ToString("o", Inv)); return true;
                case TimeSpan ts: result = Text(ts.ToString("c", Inv)); return true;
                case IntPtr ip: result = Integer(ip.ToInt64()); return true;
                case UIntPtr up: var u = up.ToUInt64(); result = u <= MaxSafeInteger ? Integer((long)u) : Text(u.ToString(Inv)); return true;
                case Vector2 v2: result = Obj("x", v2.x, "y", v2.y); return true;
                case Vector3 v3: result = Vec3(v3); return true;
                case Vector4 v4: result = Obj("x", v4.x, "y", v4.y, "z", v4.z, "w", v4.w); return true;
                case Quaternion q: result = Obj("x", q.x, "y", q.y, "z", q.z, "w", q.w); return true;
                case Color col: result = Obj("r", col.r, "g", col.g, "b", col.b, "a", col.a); return true;
                case Color32 c32: result = Ints("r", c32.r, "g", c32.g, "b", c32.b, "a", c32.a); return true;
                case Rect r: result = Obj("x", r.x, "y", r.y, "width", r.width, "height", r.height); return true;
                case RectInt ri: result = Ints("x", ri.x, "y", ri.y, "width", ri.width, "height", ri.height); return true;
                case Bounds bo: _bytes += 20; result = new Dictionary<string, object> { { "center", Vec3(bo.center) }, { "size", Vec3(bo.size) } }; return true;
                case BoundsInt bi: _bytes += 20; result = new Dictionary<string, object> { { "position", Ints("x", bi.x, "y", bi.y, "z", bi.z) }, { "size", Ints("x", bi.size.x, "y", bi.size.y, "z", bi.size.z) } }; return true;
                case Vector2Int v2i: result = Ints("x", v2i.x, "y", v2i.y); return true;
                case Vector3Int v3i: result = Ints("x", v3i.x, "y", v3i.y, "z", v3i.z); return true;
                case LayerMask lm: result = Integer(lm.value); return true;
                case Matrix4x4 mx: result = Matrix(mx); return true;
                case AnimationCurve curve: result = Curve(curve); return true;
                case Gradient gradient: result = GradientNode(gradient); return true;
                case UnityEngine.SceneManagement.Scene scene: result = SceneNode(scene); return true;
#if UNITY_6000_5_OR_NEWER
                case EntityId id: result = Text(EntityId.ToULong(id).ToString(Inv)); return true;
#endif
            }
            result = null;
            return false;
        }

        /// <summary>Keep small scalar fields of a command receipt ahead of its sample collections.</summary>
        public bool PrioritizeRootScalars;

        private static bool CheapScalar(object value) =>
            value == null || value is string text && text.Length <= 1024 ||
            value.GetType().IsPrimitive || value is decimal || value is Enum;

        // Read a bounded prefix once. Only references to deferred values are buffered.
        // Flush the prefix before surfacing an enumeration error so "kept" stays accurate.
        private IEnumerable<T> ScalarsFirst<T>(IEnumerable<T> source, Func<T, bool> cheap)
        {
            var deferred = new List<T>();
            using (var it = source.GetEnumerator())
            {
                var limit = Math.Min(1024, MaxElements);
                bool ended = false;
                Exception error = null;
                for (var i = 0; i < limit; i++)
                {
                    T item = default;
                    try
                    {
                        ended = !it.MoveNext();
                        if (!ended) item = it.Current;
                    }
                    catch (Exception ex) { error = ex; }
                    if (ended || error != null) break;
                    if (cheap(item)) yield return item;
                    else deferred.Add(item);
                }
                foreach (var item in deferred) yield return item;
                if (error != null) throw error;
                if (!ended)
                    while (it.MoveNext()) yield return it.Current;
            }
        }

        private static IEnumerable<DictionaryEntry> Entries(IDictionary dict)
        {
            // Disambiguate converted keys in source order (e.g. the integer 1 and the string "1").
            var used = new HashSet<string>();
            var index = 0;
            foreach (DictionaryEntry entry in dict)
            {
                var key = KeyText(entry.Key);
                if (!used.Add(key))
                {
                    key += "#" + index.ToString(Inv);
                    used.Add(key);
                }
                index++;
                yield return new DictionaryEntry(key, entry.Value);
            }
        }

        private object DictionaryNode(IDictionary dict, Type type, int depth)
        {
            var result = new Dictionary<string, object>();
            var n = 0;
            bool prioritize = depth == 0 && PrioritizeRootScalars;
            IEnumerator e = prioritize
                ? (IEnumerator)ScalarsFirst(Entries(dict), item => ((string)item.Key).Length <= 1024 && CheapScalar(item.Value)).GetEnumerator()
                : dict.GetEnumerator();
            try
            {
                while (true)
                {
                    bool has;
                    try { has = e.MoveNext(); }
                    catch (Exception ex)
                    {
                        // Like a sequence that throws: the entries before the throw stay, kept counts them.
                        EnumerationErrorCount++;
                        CutObject(result, "error", type, Headline(ex), n);
                        break;
                    }
                    if (!has) break;
                    if (n >= MaxElements) { CutObject(result, "max elements", type, null, n, CountOf(dict)); break; }
                    if (OverBudget) { CutObject(result, "size cap", type, null, n, CountOf(dict)); break; }
                    var entry = (DictionaryEntry)e.Current;
                    var key = KeyText(entry.Key);
                    if (!prioritize && result.ContainsKey(key)) key = key + "#" + n.ToString(Inv);
                    _bytes += key.Length + 4;
                    _path.Add(PathKey(key));
                    try { result[key] = Node(entry.Value, depth + 1); }
                    finally { _path.RemoveAt(_path.Count - 1); }
                    n++;
                }
            }
            finally
            {
                (e as IDisposable)?.Dispose();
            }
            return result;
        }

        private object SequenceNode(IEnumerable seq, Type type, int depth)
        {
            var list = new List<object>();
            IEnumerator e;
            try { e = seq.GetEnumerator(); }
            catch (Exception ex) { return ErrorMark(type, ex); }
            try
            {
                while (true)
                {
                    bool has;
                    object item;
                    try
                    {
                        has = e.MoveNext();
                        item = has ? e.Current : null;
                    }
                    catch (Exception ex)
                    {
                        // Keep what was produced before the throw; the marker ends the list
                        // like a cut (kept = items produced), so it never counts as an entry.
                        list.Add(EnumerationErrorMark(type, ex, list.Count));
                        break;
                    }
                    if (!has) break;
                    if (list.Count >= MaxElements) { list.Add(CutMark("max elements", type, list.Count, CountOf(seq))); break; }
                    if (OverBudget) { list.Add(CutMark("size cap", type, list.Count, CountOf(seq))); break; }
                    _bytes += 1;
                    _path.Add("[" + list.Count.ToString(Inv) + "]");
                    try { list.Add(Node(item, depth + 1)); }
                    finally { _path.RemoveAt(_path.Count - 1); }
                }
            }
            finally
            {
                (e as IDisposable)?.Dispose();
            }
            return list;
        }

        private object ObjectNode(object value, Type type, int depth)
        {
            var result = new Dictionary<string, object>();
            if (IncludeTypeNames) AddTypeName(result, type);
            // A bare `new object()` (a lock, a sentinel) has no state to show; it is not "unsupported".
            if (type == typeof(object)) return result;
            if (!ExpandLibraryObjects)
            {
                var origin = OriginOf(type);
                if (origin == Origin.Library) return LibraryNode(value, type, depth);
                if (origin == Origin.Engine && !type.IsValueType) return EngineNode(value, type);
            }

            var fields = 0;
            IEnumerable<FieldInfo> members = InstanceFields(type);
            if (depth == 0 && PrioritizeRootScalars)
                members = ScalarsFirst(UniqueFields(members), f =>
                {
                    try { return CheapScalar(f.GetValue(value)); }
                    catch { return false; }
                });
            foreach (var f in members)
            {
                var name = DisplayFieldName(f.Name);
                if (name == null || result.ContainsKey(name)) continue;
                if (!ReadField(result, value, f, name, type, depth, ref fields)) return result;
            }
            return fields == 0 ? NoFields(value, type, result) : result;
        }

        // Resolve hidden base fields before changing visit order.
        private static IEnumerable<FieldInfo> UniqueFields(IEnumerable<FieldInfo> fields)
        {
            var seen = new HashSet<string>();
            foreach (var f in fields)
            {
                var name = DisplayFieldName(f.Name);
                if (name != null && seen.Add(name)) yield return f;
            }
        }

        private static IEnumerable<FieldInfo> InstanceFields(Type type)
        {
            for (var t = type; t != null && t != typeof(object) && t != typeof(ValueType); t = t.BaseType)
            {
                FieldInfo[] declared;
                try { declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); }
                catch { continue; }
                foreach (var f in declared) yield return f;
            }
        }

        /// <summary>A .NET library object: key/value pairs and tuples, else its public fields, else its text form.</summary>
        private object LibraryNode(object value, Type type, int depth)
        {
            var result = new Dictionary<string, object>();
            if (IncludeTypeNames) AddTypeName(result, type);
            var fields = 0;
            var all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var name = type.FullName ?? "";
            var pairOrTuple = name.StartsWith("System.Collections.Generic.KeyValuePair`", StringComparison.Ordinal) ||
                              name.StartsWith("System.Tuple`", StringComparison.Ordinal);
            foreach (var f in type.GetFields(pairOrTuple ? all : BindingFlags.Instance | BindingFlags.Public))
            {
                var display = DisplayFieldName(f.Name);
                if (display == null) continue;
                if (pairOrTuple && display.StartsWith("m_", StringComparison.Ordinal)) display = display.Substring(2);
                if (result.ContainsKey(display)) continue;
                if (!ReadField(result, value, f, display, type, depth, ref fields)) return result;
            }
            if (fields > 0) return result;

            var text = SafeText(value);
            if (IsMeaningfulText(text, type)) return Text(text);
            return Unsupported(type, "no JSON form for this .NET type", null);
        }

        /// <summary>
        /// A Unity engine / editor / package class that is not a UnityEngine.Object
        /// (VisualElement, InputAction, PackageInfo …): "$type", its text form and
        /// ONE level of scalar fields and object handles. Fields holding nested
        /// objects are counted, not walked: a VisualElement's private fields reach
        /// its whole panel, which turned one returned element into megabytes of
        /// UI internals and seconds of main-thread time.
        /// </summary>
        private object EngineNode(object value, Type type)
        {
            var result = new Dictionary<string, object>();
            AddTypeName(result, type);
            var text = SafeText(value);
            if (IsMeaningfulText(text, type)) result["$value"] = Text(text);
            var fields = 0;
            var nested = 0;
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                FieldInfo[] declared;
                try { declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); }
                catch { continue; }
                foreach (var f in declared)
                {
                    var name = DisplayFieldName(f.Name);
                    // Native pointers (m_Ptr) mean nothing outside the process.
                    if (name == null || result.ContainsKey(name) || f.FieldType == typeof(IntPtr) || f.FieldType == typeof(UIntPtr)) continue;
                    if (fields >= MaxElements) { CutObject(result, "max elements", type, null); return result; }
                    if (OverBudget) { CutObject(result, "size cap", type, null); return result; }
                    object fv;
                    try { fv = f.GetValue(value); }
                    catch { nested++; continue; }
                    _path.Add(PathKey(name));
                    try
                    {
                        if (fv == null) { _bytes += name.Length + 8; result[name] = null; fields++; }
                        else if (TryScalar(fv, 0, out var scalar)) { _bytes += name.Length + 4; result[name] = scalar; fields++; }
                        else nested++;
                    }
                    catch (Exception ex)
                    {
                        result[name] = ErrorMark(f.FieldType, ex);
                        fields++;
                    }
                    finally
                    {
                        _path.RemoveAt(_path.Count - 1);
                    }
                }
            }
            if (nested > 0)
            {
                Record("engine object", type, nested.ToString(Inv) + " fields holding nested objects not expanded; return the properties you need, e.g. new { x.name, x.childCount }");
                result["$truncated"] = "engine object";
                result["$omitted"] = (long)nested;
                _bytes += 40;
            }
            return result;
        }

        /// <summary>Reads one field into <paramref name="result"/>; false when a cap stopped the object.</summary>
        private bool ReadField(Dictionary<string, object> result, object owner, FieldInfo f, string name, Type ownerType, int depth, ref int fields)
        {
            if (fields >= MaxElements) { CutObject(result, "max elements", ownerType, null); return false; }
            if (OverBudget) { CutObject(result, "size cap", ownerType, null); return false; }
            fields++;
            _bytes += name.Length + 4;
            _path.Add(PathKey(name));
            try
            {
                object fv;
                try { fv = f.GetValue(owner); }
                catch (Exception ex) { result[name] = ErrorMark(f.FieldType, ex); return true; }
                result[name] = Node(fv, depth + 1);
                return true;
            }
            finally
            {
                _path.RemoveAt(_path.Count - 1);
            }
        }

        /// <summary>An object without instance fields: its text form when it has one, else an explicit unsupported marker.</summary>
        private object NoFields(object value, Type type, Dictionary<string, object> result)
        {
            var text = SafeText(value);
            if (IsMeaningfulText(text, type))
            {
                if (!result.ContainsKey("$type")) AddTypeName(result, type);
                result["$value"] = Text(text);
                return result;
            }
            return Unsupported(type, "no readable fields", null);
        }

        private object UnityObject(UnityEngine.Object uo, int depth)
        {
            // A destroyed object compares equal to null but is still a reference.
            if (uo == null) { _bytes += 30; return new Dictionary<string, object> { { "type", uo.GetType().Name }, { "destroyed", true } }; }
            if (DescribeObject != null) { _bytes += 120; return DescribeObject(uo, depth); }
            var name = uo.name;
            _bytes += 60 + (name?.Length ?? 0);
            return new Dictionary<string, object>
            {
                { "name", name },
                { "type", uo.GetType().Name },
                { "instanceId", ObjectId(uo) }
            };
        }

        /// <summary>Version-safe id text (EntityId on 6000.5+, InstanceID before), like the editor's handles.</summary>
        internal static string ObjectId(UnityEngine.Object obj)
        {
#if UNITY_6000_5_OR_NEWER
            return EntityId.ToULong(obj.GetEntityId()).ToString(Inv);
#else
#pragma warning disable CS0618
            return obj.GetInstanceID().ToString(Inv);
#pragma warning restore CS0618
#endif
        }

        private object TaskNode(Task task, int depth)
        {
            var d = new Dictionary<string, object> { { "$type", TypeName(task.GetType()) }, { "status", task.Status.ToString() } };
            _bytes += 60;
            if (task.Status == TaskStatus.RanToCompletion)
            {
                var r = TaskResult(task);
                if (r != null) d["result"] = Node(r, depth + 1);
            }
            else if (task.IsFaulted && task.Exception != null)
            {
                d["error"] = Headline(ExceptionReport.Actionable(task.Exception));
            }
            return d;
        }

        private object ExceptionNode(Exception ex, int depth)
        {
            var d = new Dictionary<string, object> { { "$type", ex.GetType().FullName }, { "message", Text(ExceptionReport.MessageOf(ex)) } };
            _bytes += 30;
            if (ex.InnerException != null) d["innerException"] = Node(ex.InnerException, depth + 1);
            return d;
        }

        private Dictionary<string, object> Curve(AnimationCurve curve)
        {
            var keys = new List<object>();
            foreach (var k in curve.keys)
            {
                if (keys.Count >= MaxElements) { keys.Add(CutMark("max elements", typeof(AnimationCurve), keys.Count, curve.length)); break; }
                keys.Add(Obj("time", k.time, "value", k.value, "inTangent", k.inTangent, "outTangent", k.outTangent));
            }
            _bytes += 40;
            return new Dictionary<string, object>
            {
                { "keys", keys },
                { "preWrapMode", curve.preWrapMode.ToString() },
                { "postWrapMode", curve.postWrapMode.ToString() }
            };
        }

        /// <summary>Its keys (at most 8 of each): the fields only hold a native pointer.</summary>
        private Dictionary<string, object> GradientNode(Gradient g)
        {
            var colors = new List<object>();
            foreach (var k in g.colorKeys)
                colors.Add(new Dictionary<string, object> { { "color", Obj("r", k.color.r, "g", k.color.g, "b", k.color.b, "a", k.color.a) }, { "time", FloatToJson(k.time) } });
            var alphas = new List<object>();
            foreach (var k in g.alphaKeys) alphas.Add(Obj("alpha", k.alpha, "time", k.time));
            _bytes += 40;
            return new Dictionary<string, object> { { "mode", g.mode.ToString() }, { "colorKeys", colors }, { "alphaKeys", alphas } };
        }

        private Dictionary<string, object> SceneNode(UnityEngine.SceneManagement.Scene scene)
        {
            _bytes += 80;
            if (!scene.IsValid()) return new Dictionary<string, object> { { "valid", false } };
            return new Dictionary<string, object>
            {
                { "name", scene.name },
                { "path", scene.path },
                { "buildIndex", (long)scene.buildIndex },
                { "isLoaded", scene.isLoaded }
            };
        }

        private Dictionary<string, object> Matrix(Matrix4x4 m)
        {
            var d = new Dictionary<string, object>();
            for (var row = 0; row < 4; row++)
                for (var col = 0; col < 4; col++)
                    d["m" + row.ToString(Inv) + col.ToString(Inv)] = FloatToJson(m[row, col]);
            _bytes += 16 * 16;
            return d;
        }

        private Dictionary<string, object> Vec3(Vector3 v) => Obj("x", v.x, "y", v.y, "z", v.z);

        private Dictionary<string, object> Obj(params object[] pairs)
        {
            var d = new Dictionary<string, object>();
            for (var i = 0; i + 1 < pairs.Length; i += 2) d[(string)pairs[i]] = FloatToJson((float)pairs[i + 1]);
            _bytes += pairs.Length * 8;
            return d;
        }

        private Dictionary<string, object> Ints(params object[] pairs)
        {
            var d = new Dictionary<string, object>();
            for (var i = 0; i + 1 < pairs.Length; i += 2) d[(string)pairs[i]] = Convert.ToInt64(pairs[i + 1], Inv);
            _bytes += pairs.Length * 6;
            return d;
        }

        // ─── Scalars ────────────────────────────────────────────────

        private object Text(string s)
        {
            // A string may use what is left of the size budget (at least 1 KB), never more than MaxStringLength.
            var limit = MaxStringLength > 0 ? MaxStringLength : int.MaxValue;
            var room = MaxBytes - _bytes;
            var bySize = s.Length > room && room < limit;
            if (bySize) limit = (int)Math.Max(1024, room);
            if (s.Length > limit)
            {
                var cut = Record(bySize ? "size cap" : "string length", typeof(string), s.Length.ToString(Inv) + " chars");
                if (cut != null)
                {
                    cut["originalLength"] = (long)s.Length;
                    cut["keptLength"] = (long)limit;
                }
                s = s.Substring(0, limit) + "… (+" + (s.Length - limit).ToString(Inv) + " chars)";
            }
            _bytes += s.Length + 2;
            return s;
        }

        private object Integer(long l)
        {
            _bytes += 8;
            return l > MaxSafeInteger || l < -MaxSafeInteger ? (object)l.ToString(Inv) : l;
        }

        /// <summary>Shortest round-trip form as a double; non-finite values as "NaN" / "Infinity" / "-Infinity".</summary>
        public static object FloatToJson(float f)
        {
            if (float.IsNaN(f) || float.IsInfinity(f)) return MiniJSON.NonFiniteToken(f);
            return double.TryParse(FloatText(f), NumberStyles.Float, Inv, out var d) ? d : (double)f;
        }

        /// <summary>
        /// The shortest invariant text that reads back as the same float
        /// (1.0000001f → "1.0000001"). Mono's "R" falls back to 9 digits
        /// ("1.00000012") and the default format keeps only 7 ("1").
        /// </summary>
        public static string FloatText(float f)
        {
            for (var digits = 6; digits < 9; digits++)
            {
                var text = f.ToString("G" + digits.ToString(Inv), Inv);
                if (float.TryParse(text, NumberStyles.Float, Inv, out var back) && back.Equals(f)) return text;
            }
            return f.ToString("G9", Inv);
        }

        private static object DoubleToJson(double d) => double.IsNaN(d) || double.IsInfinity(d) ? (object)MiniJSON.NonFiniteToken(d) : d;

        /// <summary>A double when it represents the decimal exactly, else the invariant decimal text.</summary>
        private static object DecimalToJson(decimal m)
        {
            var d = (double)m;
            try { if ((decimal)d == m) return d; }
            catch (OverflowException) { }
            return m.ToString(Inv);
        }

        // ─── Shrink (already-normalized data) ───────────────────────

        private object ShrinkNode(object node)
        {
            switch (node)
            {
                case null: _bytes += 4; return null;
                case string s: return Text(s);
                case Dictionary<string, object> dict:
                {
                    var result = new Dictionary<string, object>();
                    // A dictionary the conversion already cut carries its "$truncated" / "$kept" /
                    // "$originalCount" … keys: they are no entries, and $originalCount is its real size.
                    // One whose enumeration threw has none: its entries are everything it produced
                    // ($kept), as for a sequence that threw.
                    var alreadyCut = dict.TryGetValue("$truncated", out var why) && why is string;
                    var total = alreadyCut ? CountIn(dict, why as string == "error" ? "$kept" : "$originalCount") : dict.Count;
                    var n = 0;
                    foreach (var kv in dict)
                    {
                        if (alreadyCut && CutKeys.Contains(kv.Key))
                        {
                            result[kv.Key] = kv.Value;
                            _bytes += kv.Key.Length + 14;
                            continue;
                        }
                        if (n >= MaxElements || _bytes >= MaxBytes)
                        {
                            foreach (var key in CutKeys) result.Remove(key);
                            CutObject(result, n >= MaxElements ? "max elements" : "size cap", null, null, n, total);
                            break;
                        }
                        _bytes += kv.Key.Length + 4;
                        _path.Add(PathKey(kv.Key));
                        try { result[kv.Key] = ShrinkNode(kv.Value); }
                        finally { _path.RemoveAt(_path.Count - 1); }
                        n++;
                    }
                    return result;
                }
                case List<object> list:
                {
                    var result = new List<object>();
                    // A list the conversion already cut ends in its marker: no entry, and its
                    // originalCount (absent for a lazy sequence) is the list's real size. A
                    // sequence whose enumeration threw ends in an error marker instead: its
                    // entries are everything it produced.
                    var marker = TrailingCutMarker(list);
                    var entries = marker != null ? list.Count - 1 : list.Count;
                    var enumerationFailed = marker != null && marker["$truncated"] as string == "error";
                    var total = marker != null && !enumerationFailed ? CountIn(marker, "originalCount") : entries;
                    var cap = MaxStringElements > MaxElements && entries > MaxElements && AllStrings(list, entries) ? MaxStringElements : MaxElements;
                    for (var i = 0; i < entries; i++)
                    {
                        if (result.Count >= cap) { result.Add(CutMark("max elements", null, result.Count, total)); return result; }
                        if (_bytes >= MaxBytes) { result.Add(CutMark("size cap", null, result.Count, total)); return result; }
                        _bytes += 1;
                        _path.Add("[" + result.Count.ToString(Inv) + "]");
                        try { result.Add(ShrinkNode(list[i])); }
                        finally { _path.RemoveAt(_path.Count - 1); }
                    }
                    if (marker != null)
                    {
                        result.Add(marker);
                        _bytes += 80;
                    }
                    return result;
                }
                default:
                    _bytes += 10;
                    return node;
            }
        }

        /// <summary>The keys CutObject adds to a dictionary it cut.</summary>
        private static readonly HashSet<string> CutKeys = new HashSet<string> { "$truncated", "$kept", "$originalCount", "$omitted", "$error", "$hint" };

        /// <summary>The marker CutMark (or EnumerationErrorMark) ended a cut list with ({"$truncated", kept, …}), or null.</summary>
        private static Dictionary<string, object> TrailingCutMarker(List<object> list) =>
            list.Count > 0 && list[list.Count - 1] is Dictionary<string, object> d && d.TryGetValue("$truncated", out var reason) && reason is string && d.ContainsKey("kept")
                ? d
                : null;

        /// <summary>A count a marker recorded (originalCount / $originalCount), or null when it has none.</summary>
        private static int? CountIn(Dictionary<string, object> d, string key) =>
            d.TryGetValue(key, out var value) && value is long count && count >= 0 && count <= int.MaxValue ? (int?)count : null;

        /// <summary>The first <paramref name="entries"/> items are strings or nulls: a flat list of paths or ids.</summary>
        private static bool AllStrings(List<object> list, int entries)
        {
            for (var i = 0; i < entries; i++)
                if (list[i] != null && !(list[i] is string)) return false;
            return true;
        }

        // ─── Markers ────────────────────────────────────────────────

        /// <summary>Counts a marker and records it; returns the entry (null beyond the first 20) so callers can add counts.</summary>
        private Dictionary<string, object> Record(string reason, Type type, string detail)
        {
            TruncationCount++;
            if (reason != "cycle" && reason != "unsupported" && reason != "error") CutCount++;
            if (_truncations.Count >= MaxRecordedTruncations) return null;
            var e = new Dictionary<string, object> { { "path", PathText() }, { "reason", reason } };
            if (type != null) e["type"] = TypeName(type);
            if (detail != null) e["detail"] = detail;
            _truncations.Add(e);
            return e;
        }

        /// <summary>
        /// kept / originalCount / omitted entries of a cut collection (originalCount
        /// only when it is known without enumerating again — a lazy sequence has none).
        /// </summary>
        private static void AddCounts(Dictionary<string, object> d, string prefix, int? kept, int? total)
        {
            if (d == null || !kept.HasValue) return;
            d[prefix + "kept"] = (long)kept.Value;
            if (!total.HasValue) return;
            d[prefix + "originalCount"] = (long)total.Value;
            d[prefix + "omitted"] = (long)Math.Max(0, total.Value - kept.Value);
        }

        private Dictionary<string, object> Mark(string reason, Type type, string detail = null) => Mark(reason, type, detail, out _);

        /// <summary>A marker, with the record it made (null beyond the first 20 records).</summary>
        private Dictionary<string, object> Mark(string reason, Type type, string detail, out Dictionary<string, object> record)
        {
            record = Record(reason, type, detail);
            var d = new Dictionary<string, object> { { "$truncated", reason } };
            if (type != null) d["$type"] = TypeName(type);
            if (detail != null) d["detail"] = detail;
            _bytes += 40;
            return d;
        }

        /// <summary>The marker ending a list cut after <paramref name="kept"/> of <paramref name="total"/> entries; the record carries the same counts.</summary>
        private Dictionary<string, object> CutMark(string reason, Type type, int kept, int? total)
        {
            var omitted = total - kept;
            var detail = omitted > 0 ? omitted.Value.ToString(Inv) + " more" : null;
            AddCounts(Record(reason, type, detail), "", kept, total);
            var d = new Dictionary<string, object> { { "$truncated", reason } };
            if (type != null) d["$type"] = TypeName(type);
            if (detail != null) d["detail"] = detail;
            AddCounts(d, "", kept, total);
            if (CutHint != null) d["hint"] = CutHint;
            _bytes += 80;
            return d;
        }

        /// <summary>Marks a dictionary / object that stopped early ("$truncated" + "$kept" / "$originalCount" / "$omitted" keys).</summary>
        private void CutObject(Dictionary<string, object> result, string reason, Type type, string detail, int? kept = null, int? total = null)
        {
            var omitted = total - kept;
            AddCounts(Record(reason, type, detail ?? (omitted > 0 ? omitted.Value.ToString(Inv) + " more" : null)), "", kept, total);
            result["$truncated"] = reason;
            AddCounts(result, "$", kept, total);
            if (detail != null) result["$error"] = detail;
            if (CutHint != null && reason != "error") result["$hint"] = CutHint;
            _bytes += 60;
        }

        private object DepthMark(object value, Type type)
        {
            var d = Mark("max depth", type);
            var count = CountOf(value);
            if (count.HasValue) d["count"] = (long)count.Value;
            if (CutHint != null) d["hint"] = CutHint;
            return d;
        }

        private object SizeMark() => Mark("size cap", null);

        private object ErrorMark(Type type, Exception ex) => Mark("error", type, Headline(ExceptionReport.Actionable(ex)));

        /// <summary>
        /// The marker ending a sequence whose enumeration threw after <paramref name="kept"/>
        /// items: an error (no deeper read fills it in), with "kept" like a cut list's marker
        /// so Shrink sees it as no entry. No originalCount: nothing says how many would have come.
        /// </summary>
        private Dictionary<string, object> EnumerationErrorMark(Type type, Exception ex, int kept)
        {
            EnumerationErrorCount++;
            var d = Mark("error", type, Headline(ExceptionReport.Actionable(ex)), out var record);
            d["kept"] = (long)kept;
            // Only this marker's own record: beyond the first 20 there is none, and the last one
            // recorded is another value's (a single value's error must not read as a throw after N).
            if (record != null) record["kept"] = (long)kept;
            return d;
        }

        private object Unsupported(Type type, string reason, string text)
        {
            Record("unsupported", type, reason);
            var d = new Dictionary<string, object> { { "$type", TypeName(type) }, { "$unsupported", reason } };
            if (text != null) d["$value"] = text;
            _bytes += 60;
            return d;
        }

        private void AddTypeName(Dictionary<string, object> result, Type type)
        {
            var name = TypeName(type);
            result["$type"] = name;
            _bytes += name.Length + 10;
        }

        private string PathText()
        {
            var text = "$";
            foreach (var p in _path) text += p;
            return text;
        }

        private static string PathKey(string key)
        {
            if (key.Length == 0) return "[\"\"]";
            foreach (var c in key)
                if (!(char.IsLetterOrDigit(c) || c == '_' || c == '$')) return "[\"" + key.Replace("\"", "\\\"") + "\"]";
            return "." + key;
        }

        // ─── Helpers ────────────────────────────────────────────────

        private static string Headline(Exception ex) => ExceptionReport.Headline(ex);

        private static int? CountOf(object value)
        {
            try { return value is ICollection c ? c.Count : (int?)null; }
            catch { return null; }
        }

        private static string KeyText(object key)
        {
            switch (key)
            {
                case null: return "null";
                case string s: return s;
                case UnityEngine.Object ko when ko != null: return ko.GetType().Name + "('" + ko.name + "')";
                default:
                    try { return Convert.ToString(key, Inv) ?? "null"; }
                    catch { return key.GetType().Name; }
            }
        }

        private static string SafeText(object value)
        {
            try { return value.ToString(); }
            catch { return null; }
        }

        /// <summary>False for an empty text or one that only repeats the type name (Object.ToString's default).</summary>
        private static bool IsMeaningfulText(string text, Type type) =>
            !string.IsNullOrEmpty(text) && text != type.FullName && text != type.Name && text != type.ToString();

        private enum Origin { Project, Library, Engine }

        private static readonly Dictionary<Assembly, Origin> Origins = new Dictionary<Assembly, Origin>();

        /// <summary>
        /// Library: the .NET class library (mscorlib / netstandard / System.* / Mono.* / Microsoft.*).
        /// Engine: Unity's engine, editor and package assemblies (UnityEngine*, UnityEditor*, Unity.*).
        /// Project: everything else — project code, run_command code, test assemblies.
        /// </summary>
        private static Origin OriginOf(Type type)
        {
            var asm = type.Assembly;
            lock (Origins)
            {
                if (Origins.TryGetValue(asm, out var known)) return known;
                string name;
                try { name = asm.GetName().Name ?? ""; }
                catch { name = ""; }
                var origin =
                    asm == typeof(object).Assembly || name == "mscorlib" || name == "netstandard" || name == "System" ||
                    name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Mono.", StringComparison.Ordinal) ||
                    name.StartsWith("Microsoft.", StringComparison.Ordinal) ? Origin.Library
                    : name == "UnityEngine" || name == "UnityEditor" || name.StartsWith("UnityEngine.", StringComparison.Ordinal) ||
                      name.StartsWith("UnityEditor.", StringComparison.Ordinal) || name.StartsWith("Unity.", StringComparison.Ordinal) ? Origin.Engine
                    : Origin.Project;
                Origins[asm] = origin;
                return origin;
            }
        }

        /// <summary>`&lt;Health&gt;k__BackingField` / anonymous `&lt;Health&gt;i__Field` → `Health`; other compiler-generated names → null.</summary>
        public static string DisplayFieldName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (name[0] != '<') return name;
            var close = name.IndexOf('>');
            if (close > 1 && (name.EndsWith("k__BackingField", StringComparison.Ordinal) || name.EndsWith("i__Field", StringComparison.Ordinal)))
                return name.Substring(1, close - 1);
            return null;
        }

        private static string DescribeDelegate(Delegate del)
        {
            var parts = new List<string>();
            foreach (var d in del.GetInvocationList())
            {
                var owner = d.Method?.DeclaringType != null ? TypeName(d.Method.DeclaringType) + "." : "";
                parts.Add(owner + (d.Method?.Name ?? "?"));
                if (parts.Count >= 10) { parts.Add("…"); break; }
            }
            return "delegate → " + string.Join(", ", parts);
        }

        /// <summary>Result of a completed Task&lt;T&gt;; null for a plain Task.</summary>
        public static object TaskResult(Task task)
        {
            if (task is Task<object> to) return to.Result;
            var t = task.GetType();
            while (t != null && !(t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>)))
                t = t.BaseType;
            if (t == null) return null;
            if (t.GetGenericArguments()[0].Name == "VoidTaskResult") return null;
            return t.GetProperty("Result")?.GetValue(task);
        }

        private static readonly Dictionary<Type, string> Aliases = new Dictionary<Type, string>
        {
            { typeof(object), "object" }, { typeof(string), "string" }, { typeof(bool), "bool" }, { typeof(char), "char" },
            { typeof(byte), "byte" }, { typeof(sbyte), "sbyte" }, { typeof(short), "short" }, { typeof(ushort), "ushort" },
            { typeof(int), "int" }, { typeof(uint), "uint" }, { typeof(long), "long" }, { typeof(ulong), "ulong" },
            { typeof(float), "float" }, { typeof(double), "double" }, { typeof(decimal), "decimal" }, { typeof(void), "void" }
        };

        /// <summary>C#-style type name: List&lt;int&gt;, float[], Outer.Inner, int?.</summary>
        public static string TypeName(Type type)
        {
            if (type == null) return "?";
            if (type.IsByRef) return TypeName(type.GetElementType());
            if (Aliases.TryGetValue(type, out var alias)) return alias;
            if (type.IsArray) return TypeName(type.GetElementType()) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
            var nullable = Nullable.GetUnderlyingType(type);
            if (nullable != null) return TypeName(nullable) + "?";
            var name = type.Name;
            if (type.IsNested && !type.IsGenericParameter && type.DeclaringType != null) name = type.DeclaringType.Name + "." + name;
            if (!type.IsGenericType) return name;
            var tick = name.IndexOf('`');
            if (tick >= 0) name = name.Substring(0, tick);
            var args = type.GetGenericArguments();
            var parts = new string[args.Length];
            for (var i = 0; i < args.Length; i++) parts[i] = TypeName(args[i]);
            return name + "<" + string.Join(", ", parts) + ">";
        }
    }
}
