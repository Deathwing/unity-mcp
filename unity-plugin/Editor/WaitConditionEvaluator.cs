// WaitConditionEvaluator — the pure-ish core of wait_for.
//
// Parses a `condition` object (TryParse), observes the member it names on
// each poll (Observe: static path, `target` handle re-resolved every poll, or
// a `findType` live instance bound once until destroyed), and compares the
// observed value against the operand (Compare). Type and member-chain
// resolution for static paths / findType is cached per evaluator instance.
//
// Failure classes matter to the caller:
//   - PERMANENT resolution failures (malformed path, unknown static type,
//     member missing on a fixed static type, non-public member, write-only
//     property, non-UnityEngine.Object findType) fail a wait immediately.
//   - TRANSIENT failures (target/instance not found yet, a null or destroyed
//     object mid-path, member missing on a not-yet-loaded instance, "cannot
//     compare yet") are retried until timeout when tolerateMissing is set.
//   - A getter that THROWS fails immediately regardless (Threw = true).
//
// By default only PUBLIC readable fields and properties are observable and
// private members are refused by name; condition.includeNonPublic:true opts
// into non-public members (base-class privates included) through the same
// lookup MemberPathResolver uses for reflect get_value.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal enum WaitOp
    {
        EqualTo,
        NotEqualTo,
        GreaterThan,
        LessThan,
        Contains,
        Changed
    }

    /// <summary>Parsed `condition` argument of wait_for.</summary>
    internal sealed class WaitCondition
    {
        public string Member;
        public string[] Segments;
        /// <summary>
        /// Object handle as passed by the caller — an ObjectRefResolver handle:
        /// a {globalId|instanceId|hierarchyPath|assetPath|guid|name} object or a
        /// plain string ("GlobalObjectId_V1-…", "/Root/Child", "12345", "Assets/…",
        /// a name). Null for static / findType paths.
        /// </summary>
        public object Target;
        /// <summary>Fully-qualified UnityEngine.Object type name; null for static / target paths.</summary>
        public string FindType;
        public WaitOp Op;
        /// <summary>Canonical op name as reported back to the client.</summary>
        public string OpName;
        /// <summary>Raw MiniJSON operand (double/long/string/bool/null).</summary>
        public object Value;
        /// <summary>True when the `value` key was present (an explicit null counts).</summary>
        public bool HasValue;
        /// <summary>Opt-in: also observe non-public fields/properties.</summary>
        public bool IncludeNonPublic;

        public bool IsStatic => Target == null && FindType == null;
    }

    /// <summary>One observation of the member: a value, or a classified failure.</summary>
    internal sealed class WaitObservation
    {
        public bool Ok;
        public object Value;
        public string Error;
        /// <summary>True when retrying can never help (malformed path, missing static member, ...).</summary>
        public bool Permanent;
        /// <summary>True when the member getter threw — fails the wait even with tolerateMissing.</summary>
        public bool Threw;
        /// <summary>Non-fatal resolution note (ambiguous type name, several findType candidates).</summary>
        public string Note;

        public static WaitObservation Success(object value, string note = null) =>
            new WaitObservation { Ok = true, Value = value, Note = note };

        public static WaitObservation Transient(string error) =>
            new WaitObservation { Ok = false, Error = error, Permanent = false };

        public static WaitObservation Fatal(string error, bool threw = false) =>
            new WaitObservation { Ok = false, Error = error, Permanent = true, Threw = threw };
    }

    /// <summary>Outcome of comparing an observed value against the operand.</summary>
    internal sealed class WaitComparison
    {
        public bool Met;
        public string Error;
        /// <summary>True for "cannot compare yet" (e.g. ordering op while the member is still null).</summary>
        public bool Transient;

        public static WaitComparison Result(bool met) => new WaitComparison { Met = met };
        public static WaitComparison Failed(string error, bool transient = false) =>
            new WaitComparison { Met = false, Error = error, Transient = transient };
    }

    internal sealed class WaitConditionEvaluator
    {
        private static readonly string[] OpNames = { "equals", "notEquals", "greaterThan", "lessThan", "contains", "changed" };
        private const int MaxJsonElements = 100;
        private const int MaxJsonDepth = 3;

        private readonly WaitCondition _condition;

        // Static-path cache (resolved once per evaluator).
        private bool _staticResolved;
        private Type _staticType;
        private string[] _staticMembers;
        private WaitObservation _staticFailure;
        private string _staticNote;

        // findType cache: the type is resolved once; the instance is bound once
        // and re-found only after it is destroyed.
        private bool _findTypeResolved;
        private Type _findType;
        private WaitObservation _findTypeFailure;
        private string _findTypeNote;
        private UnityEngine.Object _bound;
        private bool _bindNoteEmitted;

        public WaitConditionEvaluator(WaitCondition condition)
        {
            _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        }

        public WaitCondition Condition => _condition;

        /// <summary>The live instance a findType wait is currently bound to (null when unbound / static / target).</summary>
        public UnityEngine.Object BoundInstance => _bound;

        // ─── Parsing ──────────────────────────────────────────────

        /// <summary>Canonical op name for <paramref name="op"/> (as accepted in `condition.op`).</summary>
        public static string OpName(WaitOp op) => OpNames[(int)op];

        /// <summary>
        /// True when the condition is a static read of EditorApplication.isPlaying or
        /// EditorApplication.isPlayingOrWillChangePlaymode (fully qualified or by the short type name):
        /// both read false once the editor is back in edit mode. Never invokes a getter.
        /// </summary>
        public bool ReadsEditorPlayState()
        {
            if (!_condition.IsStatic || _condition.Segments == null || _condition.Segments.Length < 2)
                return false;

            var segments = _condition.Segments;
            var member = segments[segments.Length - 1];
            if (member != "isPlaying" && member != "isPlayingOrWillChangePlaymode")
                return false;

            // A project type can also be named EditorApplication. Check the actual
            // binding of this wait, including one cached by an earlier poll.
            EnsureStaticBinding();
            return _staticType == typeof(EditorApplication) && _staticMembers.Length == 1;
        }

        /// <summary>
        /// Parse the raw `condition` dictionary. Pure: touches no Unity API.
        /// </summary>
        public static bool TryParse(Dictionary<string, object> raw, out WaitCondition condition, out string error)
        {
            condition = null;
            error = null;

            if (raw == null)
            {
                error = "condition is required: { member, target? | findType?, op?, value? }.";
                return false;
            }

            var member = raw.TryGetValue("member", out var m) && m != null ? m.ToString().Trim() : "";
            if (member.Length == 0)
            {
                error = "condition.member is required (a dotted member path).";
                return false;
            }

            var segments = member.Split('.');
            foreach (var seg in segments)
            {
                if (seg.Length == 0 || !seg.All(IsPathChar))
                {
                    error = $"condition.member '{member}' is malformed: segments must be non-empty identifiers separated by single dots.";
                    return false;
                }
            }

            object target = null;
            if (raw.TryGetValue("target", out var t) && t != null)
            {
                // Same handle grammar as every other tool (ObjectRefResolver):
                // an object {globalId|instanceId|hierarchyPath|assetPath|guid|name}
                // or a plain string classified by shape.
                if (!(t is Dictionary<string, object>) && !(t is string) && !(t is double) && !(t is long) && !(t is int))
                {
                    error = "condition.target must be an object handle { globalId | instanceId | hierarchyPath | assetPath | guid | name } or a string handle.";
                    return false;
                }
                if (ObjectRefResolver.ParseHandle(t).IsEmpty)
                {
                    error = "condition.target needs one of globalId, instanceId, hierarchyPath, assetPath, guid or name (or a non-empty string handle).";
                    return false;
                }
                target = t;
            }

            string findType = null;
            if (raw.TryGetValue("findType", out var ft) && ft != null)
            {
                findType = ft.ToString().Trim();
                if (findType.Length == 0) findType = null;
            }

            if (target != null && findType != null)
            {
                error = "condition.target and condition.findType are mutually exclusive — pass one or the other.";
                return false;
            }

            if (target == null && findType == null && segments.Length < 2)
            {
                error = $"condition.member '{member}' must be a fully-qualified static path (Type.member, e.g. UnityEditor.EditorApplication.isPlaying) when no target/findType is given.";
                return false;
            }

            var op = WaitOp.EqualTo;
            if (raw.TryGetValue("op", out var o) && o != null)
            {
                var opText = o.ToString().Trim();
                var idx = Array.FindIndex(OpNames, n => string.Equals(n, opText, StringComparison.OrdinalIgnoreCase));
                if (idx < 0)
                {
                    error = $"condition.op '{opText}' is unknown; use one of: {string.Join(", ", OpNames)}.";
                    return false;
                }
                op = (WaitOp)idx;
            }

            var hasValue = raw.ContainsKey("value");
            var value = hasValue ? raw["value"] : null;
            if (op != WaitOp.Changed && !hasValue)
            {
                error = $"condition.value is required for op '{OpName(op)}' (pass an explicit null to wait for null / a destroyed object); only op 'changed' needs no value.";
                return false;
            }
            if (value is Dictionary<string, object> || value is List<object>)
            {
                error = "condition.value must be a JSON scalar (number, string, boolean) or null — objects and arrays cannot be coerced to a member type.";
                return false;
            }

            var includeNonPublic = false;
            if (raw.TryGetValue("includeNonPublic", out var inp) && inp != null)
            {
                if (inp is bool ib) includeNonPublic = ib;
                else if (!bool.TryParse(inp.ToString(), out includeNonPublic))
                {
                    error = "condition.includeNonPublic must be a boolean.";
                    return false;
                }
            }

            condition = new WaitCondition
            {
                IncludeNonPublic = includeNonPublic,
                Member = member,
                Segments = segments,
                Target = target,
                FindType = findType,
                Op = op,
                OpName = OpName(op),
                Value = value,
                HasValue = hasValue
            };
            return true;
        }

        private static bool IsPathChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '+' || c == '`';


        // ─── Observation (main thread) ────────────────────────────

        /// <summary>Resolve and read the member once. Main thread only.</summary>
        public WaitObservation Observe()
        {
            if (_condition.IsStatic) return ObserveStatic();
            if (_condition.FindType != null) return ObserveFindType();
            return ObserveTarget();
        }

        private void EnsureStaticBinding()
        {
            if (_staticResolved) return;
            _staticResolved = true;
            ResolveStaticPrefix();
        }

        private WaitObservation ObserveStatic()
        {
            EnsureStaticBinding();
            if (_staticFailure != null) return _staticFailure;

            if (!ReadMember(null, _staticType, _staticMembers[0], true, true, _staticType.FullName, _condition.IncludeNonPublic, out var value, out var failure))
                return failure;

            return WalkRemaining(value, _staticMembers, 1, _staticType.FullName + "." + _staticMembers[0], true, _condition.IncludeNonPublic, TakeOnce(ref _staticNote));
        }

        private void ResolveStaticPrefix()
        {
            var segs = _condition.Segments;
            for (var i = segs.Length - 1; i >= 1; i--)
            {
                var typeName = string.Join(".", segs, 0, i);
                Type type = null;
                List<string> ambiguous = null;
                try { type = ReflectionTools.ResolveType(typeName, out ambiguous); }
                catch { /* treat as unresolved */ }

                if (type == null && ambiguous != null && ambiguous.Count > 0)
                {
                    try { type = ReflectionTools.ResolveType(ambiguous[0], out _); }
                    catch { type = null; }
                    if (type != null)
                        _staticNote = $"Type name '{typeName}' is ambiguous ({string.Join(", ", ambiguous)}); bound '{type.FullName}' (lowest full name). Use the fully-qualified name to disambiguate.";
                }

                if (type != null)
                {
                    _staticType = type;
                    _staticMembers = segs.Skip(i).ToArray();
                    return;
                }
            }

            _staticFailure = WaitObservation.Fatal(
                $"No loaded type matches a prefix of '{_condition.Member}'. Use a fully-qualified static path such as 'UnityEditor.EditorApplication.isPlaying', or pass condition.target / condition.findType to read instance members.");
        }

        private WaitObservation ObserveFindType()
        {
            if (!_findTypeResolved)
            {
                _findTypeResolved = true;
                ResolveFindType();
            }
            if (_findTypeFailure != null) return _findTypeFailure;

            var note = TakeOnce(ref _findTypeNote);

            // Unity's == treats a destroyed object as null, so a destroyed
            // binding is re-found on the next poll.
            if (_bound == null)
            {
                _bound = null;
                UnityEngine.Object[] all;
                try { all = Resources.FindObjectsOfTypeAll(_findType); }
                catch (Exception ex) { return WaitObservation.Fatal($"findType '{_findType.FullName}': FindObjectsOfTypeAll failed: {ex.Message}"); }

                var candidates = all.Where(o => IsEligibleFindInstance(o)).ToList();
                if (candidates.Count == 0)
                    return WithNote(WaitObservation.Transient($"No live instance of '{_findType.FullName}' found (persistent assets and hidden editor objects are excluded)."), note);

                var scene = candidates.Where(IsSceneInstance).ToList();
                var pool = scene.Count > 0 ? scene : candidates;
                pool.Sort((a, b) => OrderKey(a).CompareTo(OrderKey(b)));
                _bound = pool[0];

                if (candidates.Count > 1 && !_bindNoteEmitted)
                {
                    _bindNoteEmitted = true;
                    var bindNote = $"findType '{_findType.FullName}' matched {candidates.Count} live instances; bound '{_bound.name}' (instanceId {ToolRegistry.GetObjectId(_bound)}), the lowest instance id among {(scene.Count > 0 ? "scene instances" : "candidates")}. Pass condition.target to select one explicitly.";
                    note = note == null ? bindNote : note + " " + bindNote;
                }
            }

            return WalkInstance(_bound, note);
        }

        private void ResolveFindType()
        {
            Type type = null;
            List<string> ambiguous = null;
            try { type = ReflectionTools.ResolveType(_condition.FindType, out ambiguous); }
            catch { /* unresolved */ }

            if (type == null && ambiguous != null && ambiguous.Count > 0)
            {
                try { type = ReflectionTools.ResolveType(ambiguous[0], out _); }
                catch { type = null; }
                if (type != null)
                    _findTypeNote = $"findType '{_condition.FindType}' is ambiguous ({string.Join(", ", ambiguous)}); bound '{type.FullName}' (lowest full name). Use the fully-qualified name to disambiguate.";
            }

            if (type == null)
            {
                _findTypeFailure = WaitObservation.Fatal($"findType '{_condition.FindType}' does not name a loaded type. Use the fully-qualified name (e.g. 'UnityEngine.Camera' or 'MyGame.BossController').");
                return;
            }
            if (!typeof(UnityEngine.Object).IsAssignableFrom(type))
            {
                _findTypeFailure = WaitObservation.Fatal($"findType '{type.FullName}' is not a UnityEngine.Object type; findType walks from a live scene/editor instance. Use a static path for plain types.");
                return;
            }
            _findType = type;
        }

        private WaitObservation ObserveTarget()
        {
            UnityEngine.Object obj;
            string how;
            try { obj = ResolveTarget(_condition.Target, out how); }
            catch (Exception ex) { return WaitObservation.Transient($"target could not be resolved: {ex.Message}"); }

            if (obj == null)
                return WaitObservation.Transient($"target {how} not found (yet).");
            return WalkInstance(obj, null);
        }

        /// <summary>
        /// Resolve an object handle through ObjectRefResolver (globalId, 64-bit
        /// instance/entity ids, hierarchy paths and names incl. inactive objects,
        /// asset paths, guids); null when absent.
        /// </summary>
        internal static UnityEngine.Object ResolveTarget(object target, out string how)
        {
            var handle = ObjectRefResolver.ParseHandle(target);
            var obj = ObjectRefResolver.Resolve(handle, out var reason);
            how = handle.ToString() + (obj == null && reason != null ? $" ({reason})" : "");
            return obj;
        }

        private WaitObservation WalkInstance(object root, string note)
        {
            var segs = _condition.Segments;
            var rootName = root is UnityEngine.Object uo && uo != null ? $"{uo.GetType().Name}('{uo.name}')" : (root?.GetType().Name ?? "target");
            return WalkRemaining(root, segs, 0, rootName, false, _condition.IncludeNonPublic, note);
        }

        /// <summary>
        /// Walk instance members <paramref name="segments"/>[start..] from
        /// <paramref name="current"/>; a destroyed UnityEngine.Object leaf is
        /// observed as null (Unity == semantics), mid-path it fails transiently.
        /// </summary>
        private static WaitObservation WalkRemaining(object current, string[] segments, int start, string pathSoFar, bool missingIsPermanent, bool includeNonPublic, string note)
        {
            for (var i = start; i < segments.Length; i++)
            {
                if (current == null)
                    return WithNote(WaitObservation.Transient($"'{pathSoFar}' is null; cannot read '{segments[i]}'."), note);
                if (current is UnityEngine.Object mid && mid == null)
                    return WithNote(WaitObservation.Transient($"'{pathSoFar}' is a destroyed Unity object; cannot read '{segments[i]}'."), note);

                if (!ReadMember(current, current.GetType(), segments[i], false, missingIsPermanent, pathSoFar, includeNonPublic, out var next, out var failure))
                    return WithNote(failure, note);
                current = next;
                pathSoFar = pathSoFar + "." + segments[i];
            }

            if (current is UnityEngine.Object leaf && leaf == null)
                current = null;
            return WaitObservation.Success(current, note);
        }

        /// <summary>
        /// Read a public readable field or property <paramref name="name"/> on
        /// <paramref name="type"/>. Non-public members, methods and write-only
        /// properties are refused permanently; a throwing getter reports Threw.
        /// </summary>
        private static bool ReadMember(object instance, Type type, string name, bool isStatic, bool missingIsPermanent, string owner,
            bool includeNonPublic, out object value, out WaitObservation failure)
        {
            value = null;
            failure = null;
            var flags = BindingFlags.Public | (isStatic ? BindingFlags.Static | BindingFlags.FlattenHierarchy : BindingFlags.Instance);

            PropertyInfo prop = null;
            FieldInfo nonPublicField = null;
            if (includeNonPublic)
            {
                // Any visibility, base-class privates included (fields first per level).
                var found = MemberPathResolver.FindDataMember(type, name, !isStatic, isStatic, true);
                prop = found as PropertyInfo;
                nonPublicField = found as FieldInfo;
            }
            else
            {
                try { prop = type.GetProperty(name, flags); }
                catch (AmbiguousMatchException)
                {
                    prop = type.GetProperties(flags).FirstOrDefault(p => p.Name == name && p.GetIndexParameters().Length == 0);
                }
            }

            if (prop != null)
            {
                if (prop.GetIndexParameters().Length > 0)
                {
                    failure = WaitObservation.Fatal($"'{owner}.{name}' is an indexer; wait_for observes plain fields/properties only.");
                    return false;
                }
                var getter = prop.GetGetMethod(includeNonPublic);
                if (!prop.CanRead || getter == null)
                {
                    failure = WaitObservation.Fatal($"'{owner}.{name}' is write-only (no {(includeNonPublic ? "" : "public ")}getter).");
                    return false;
                }
                // Renderer.material / MeshFilter.mesh / Collider.material clone an
                // asset when read outside play mode — poll the shared* counterpart.
                var shared = MemberPathResolver.MapInstancingGetter(prop, isStatic ? null : instance);
                if (shared != null)
                {
                    var sharedGetter = shared.GetGetMethod(includeNonPublic);
                    if (sharedGetter != null) { prop = shared; getter = sharedGetter; }
                }
                try
                {
                    value = getter.Invoke(isStatic ? null : instance, null);
                    return true;
                }
                catch (TargetInvocationException tie)
                {
                    var inner = tie.InnerException ?? tie;
                    failure = WaitObservation.Fatal($"getter '{owner}.{name}' threw {inner.GetType().Name}: {inner.Message}", threw: true);
                    return false;
                }
                catch (Exception ex)
                {
                    failure = WaitObservation.Fatal($"getter '{owner}.{name}' threw {ex.GetType().Name}: {ex.Message}", threw: true);
                    return false;
                }
            }

            var field = includeNonPublic ? nonPublicField : type.GetField(name, flags);
            if (field != null)
            {
                try
                {
                    value = field.GetValue(isStatic ? null : instance);
                    return true;
                }
                catch (Exception ex)
                {
                    var inner = (ex as TargetInvocationException)?.InnerException ?? ex;
                    failure = WaitObservation.Fatal($"field '{owner}.{name}' could not be read: {inner.Message}", threw: true);
                    return false;
                }
            }

            // Not found among public members: explain why, permanently when the
            // name exists but is not observable.
            var anyFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;
            var hidden = type.GetMember(name, anyFlags);
            if (hidden.Length > 0)
            {
                var kind = hidden[0];
                if (kind is MethodInfo)
                {
                    failure = WaitObservation.Fatal($"'{owner}.{name}' is a method; wait_for observes fields/properties only (use invoke_member call or run_command to call it).");
                    return false;
                }
                if (kind is FieldInfo || kind is PropertyInfo)
                {
                    if (includeNonPublic)
                    {
                        failure = WaitObservation.Fatal($"'{owner}.{name}' is {(isStatic ? "an instance" : "a static")} member; {(isStatic ? "pass condition.target / findType to read it from a live object" : "read it with a static Type.member path")}.");
                        return false;
                    }
                    failure = WaitObservation.Fatal($"'{owner}.{name}' is not public; wait_for observes public readable fields/properties unless condition.includeNonPublic is true.");
                    return false;
                }
                failure = WaitObservation.Fatal($"'{owner}.{name}' is a {kind.MemberType}, not a field or property.");
                return false;
            }

            var msg = $"'{owner}' has no {(includeNonPublic ? "" : "public ")}field or property '{name}'{(isStatic ? " (static)" : "")}.";
            failure = missingIsPermanent ? WaitObservation.Fatal(msg) : WaitObservation.Transient(msg);
            return false;
        }

        private static WaitObservation WithNote(WaitObservation obs, string note)
        {
            if (note != null && obs.Note == null) obs.Note = note;
            return obs;
        }

        private static string TakeOnce(ref string slot)
        {
            var v = slot;
            slot = null;
            return v;
        }

        // ─── findType eligibility ─────────────────────────────────

        /// <summary>
        /// Pure form of the findType filter: persistent objects (prefab/asset
        /// files) and hidden editor internals (hideFlags != None) are excluded.
        /// </summary>
        public static bool IsEligibleFindInstance(bool persistent, HideFlags hideFlags) =>
            !persistent && hideFlags == HideFlags.None;

        public static bool IsEligibleFindInstance(UnityEngine.Object o)
        {
            if (o == null) return false;
            try { return IsEligibleFindInstance(EditorUtility.IsPersistent(o), o.hideFlags); }
            catch { return false; }
        }

        private static bool IsSceneInstance(UnityEngine.Object o)
        {
            try
            {
                if (o is GameObject go) return go.scene.IsValid();
                if (o is Component c) return c.gameObject != null && c.gameObject.scene.IsValid();
            }
            catch { /* fall through */ }
            return false;
        }

        private static long OrderKey(UnityEngine.Object o)
        {
            var id = ToolRegistry.GetObjectId(o);
            if (long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return l;
            if (ulong.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u)) return unchecked((long)u);
            return 0;
        }

        // ─── Comparison (pure) ────────────────────────────────────

        /// <summary>
        /// Compare the observed <paramref name="current"/> against the raw
        /// MiniJSON <paramref name="operand"/> (or, for `changed`, against
        /// <paramref name="initial"/>). Destroyed Unity objects count as null.
        /// </summary>
        public static WaitComparison Compare(WaitOp op, object current, object operand, object initial)
        {
            current = NormalizeNull(current);
            initial = NormalizeNull(initial);

            switch (op)
            {
                case WaitOp.Changed:
                    return WaitComparison.Result(!ValueEquals(current, initial));

                case WaitOp.EqualTo:
                case WaitOp.NotEqualTo:
                {
                    bool eq;
                    if (operand == null) eq = current == null;
                    else if (current == null) eq = false;
                    else
                    {
                        if (!TryCoerce(operand, current.GetType(), out var coerced, out var err))
                            return WaitComparison.Failed(err);
                        eq = ValueEquals(current, coerced);
                    }
                    return WaitComparison.Result(op == WaitOp.EqualTo ? eq : !eq);
                }

                case WaitOp.GreaterThan:
                case WaitOp.LessThan:
                {
                    if (current == null)
                        return WaitComparison.Failed($"cannot compare yet: the member is null and '{OpName(op)}' needs a value.", transient: true);
                    if (operand == null)
                        return WaitComparison.Failed($"op '{OpName(op)}' needs a non-null value.");

                    int cmp;
                    if (IsNumeric(current) && TryOperandAsDouble(operand, out var od))
                    {
                        cmp = Convert.ToDouble(current, CultureInfo.InvariantCulture).CompareTo(od);
                    }
                    else
                    {
                        if (!TryCoerce(operand, current.GetType(), out var coerced, out var err))
                            return WaitComparison.Failed(err);
                        if (!(current is IComparable comparable))
                            return WaitComparison.Failed($"member type {current.GetType().Name} is not comparable; '{OpName(op)}' needs a number, string, enum or IComparable.");
                        try { cmp = comparable.CompareTo(coerced); }
                        catch (Exception ex) { return WaitComparison.Failed($"cannot order {current.GetType().Name} against the value: {ex.Message}"); }
                    }
                    return WaitComparison.Result(op == WaitOp.GreaterThan ? cmp > 0 : cmp < 0);
                }

                case WaitOp.Contains:
                {
                    if (current == null)
                        return WaitComparison.Failed("cannot compare yet: the member is null and 'contains' needs a string or collection.", transient: true);
                    if (operand == null)
                        return WaitComparison.Failed("op 'contains' needs a non-null value.");
                    var needle = ScalarToString(operand);
                    if (current is string s)
                        return WaitComparison.Result(s.IndexOf(needle, StringComparison.Ordinal) >= 0);
                    if (current is IEnumerable<string> strings)
                    {
                        try { return WaitComparison.Result(strings.Any(x => string.Equals(x, needle, StringComparison.Ordinal))); }
                        catch (Exception ex) { return WaitComparison.Failed($"cannot enumerate the member: {ex.Message}"); }
                    }
                    return WaitComparison.Failed($"op 'contains' supports string members and collections of strings (member is {current.GetType().Name}).");
                }

                default:
                    return WaitComparison.Failed($"unsupported op {op}");
            }
        }

        private static object NormalizeNull(object v) => v is UnityEngine.Object uo && uo == null ? null : v;

        /// <summary>Equality with float-precision when either side is a float; numeric cross-type otherwise.</summary>
        public static bool ValueEquals(object a, object b)
        {
            a = NormalizeNull(a);
            b = NormalizeNull(b);
            if (a == null && b == null) return true;
            if (a == null || b == null) return false;

            if (IsNumeric(a) && IsNumeric(b))
            {
                if (a is float || b is float)
                    return Convert.ToSingle(a, CultureInfo.InvariantCulture) == Convert.ToSingle(b, CultureInfo.InvariantCulture);
                if (a is decimal || b is decimal)
                    return Convert.ToDecimal(a, CultureInfo.InvariantCulture) == Convert.ToDecimal(b, CultureInfo.InvariantCulture);
                return Convert.ToDouble(a, CultureInfo.InvariantCulture) == Convert.ToDouble(b, CultureInfo.InvariantCulture);
            }

            if (a is UnityEngine.Object || b is UnityEngine.Object)
                return ReferenceEquals(a, b) || a.Equals(b);

            return a.Equals(b);
        }

        public static bool IsNumeric(object v) =>
            v is byte || v is sbyte || v is short || v is ushort || v is int || v is uint ||
            v is long || v is ulong || v is float || v is double || v is decimal;

        private static bool IsNumericType(Type t) =>
            t == typeof(byte) || t == typeof(sbyte) || t == typeof(short) || t == typeof(ushort) ||
            t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong) ||
            t == typeof(float) || t == typeof(double) || t == typeof(decimal);

        private static bool IsIntegralType(Type t) =>
            t == typeof(byte) || t == typeof(sbyte) || t == typeof(short) || t == typeof(ushort) ||
            t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong);

        private static bool TryOperandAsDouble(object operand, out double d)
        {
            switch (operand)
            {
                case double dd: d = dd; return true;
                case long l: d = l; return true;
                case int i: d = i; return true;
                case float f: d = f; return true;
                case string s: return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d);
                default: d = 0; return false;
            }
        }

        /// <summary>Render a MiniJSON scalar the way JSON would (true/false, invariant numbers).</summary>
        public static string ScalarToString(object raw)
        {
            switch (raw)
            {
                case null: return null;
                case string s: return s;
                case bool b: return b ? "true" : "false";
                case double d: return d.ToString("R", CultureInfo.InvariantCulture);
                case float f: return f.ToString("R", CultureInfo.InvariantCulture);
                default: return Convert.ToString(raw, CultureInfo.InvariantCulture);
            }
        }

        /// <summary>
        /// Coerce a MiniJSON operand (double/long/string/bool/null) to
        /// <paramref name="targetType"/>: numbers, enums by name (case-insensitive)
        /// or number, strings, bools, chars. Pure.
        /// </summary>
        public static bool TryCoerce(object raw, Type targetType, out object value, out string error)
        {
            value = null;
            error = null;
            if (raw == null) return true;

            var t = Nullable.GetUnderlyingType(targetType) ?? targetType;

            if (t.IsEnum)
            {
                if (raw is string es)
                {
                    try { value = Enum.Parse(t, es.Trim(), true); return true; }
                    catch (ArgumentException) { /* try numeric text below */ }
                    if (long.TryParse(es, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ln))
                    {
                        value = Enum.ToObject(t, ln);
                        return true;
                    }
                    error = $"'{es}' is not a member of enum {t.Name} ({string.Join("|", Enum.GetNames(t))}).";
                    return false;
                }
                if (TryOperandAsDouble(raw, out var en))
                {
                    if (Math.Floor(en) != en)
                    {
                        error = $"enum {t.Name} needs an integer or a name, not {ScalarToString(raw)}.";
                        return false;
                    }
                    value = Enum.ToObject(t, (long)en);
                    return true;
                }
                error = $"cannot coerce {JsonKind(raw)} to enum {t.Name}; use a name ({string.Join("|", Enum.GetNames(t))}) or a number.";
                return false;
            }

            if (t == typeof(string))
            {
                value = ScalarToString(raw);
                return true;
            }

            if (t == typeof(bool))
            {
                if (raw is bool b) { value = b; return true; }
                if (raw is string bs && bool.TryParse(bs.Trim(), out var pb)) { value = pb; return true; }
                error = $"cannot coerce {JsonKind(raw)} '{ScalarToString(raw)}' to bool; use true/false.";
                return false;
            }

            if (t == typeof(char))
            {
                if (raw is string cs && cs.Length == 1) { value = cs[0]; return true; }
                error = $"cannot coerce {JsonKind(raw)} '{ScalarToString(raw)}' to char; use a one-character string.";
                return false;
            }

            if (IsNumericType(t))
            {
                if (raw is bool)
                {
                    error = $"cannot coerce a boolean to {t.Name}.";
                    return false;
                }
                if (!TryOperandAsDouble(raw, out var d))
                {
                    error = $"cannot coerce {JsonKind(raw)} '{ScalarToString(raw)}' to {t.Name}.";
                    return false;
                }
                if (IsIntegralType(t) && Math.Floor(d) != d)
                {
                    error = $"value {ScalarToString(raw)} is not an integer but the member is {t.Name}.";
                    return false;
                }
                try
                {
                    // Convert from the most faithful source: an integral operand
                    // stays exact for 64-bit targets, anything else goes via double.
                    object source = d;
                    if (raw is long || raw is int) source = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
                    value = Convert.ChangeType(source, t, CultureInfo.InvariantCulture);
                    return true;
                }
                catch (OverflowException)
                {
                    error = $"value {ScalarToString(raw)} does not fit in {t.Name}.";
                    return false;
                }
                catch (Exception ex)
                {
                    error = $"cannot coerce {ScalarToString(raw)} to {t.Name}: {ex.Message}";
                    return false;
                }
            }

            if (raw is string && t.IsInstanceOfType(raw))
            {
                value = raw;
                return true;
            }

            error = $"cannot coerce {JsonKind(raw)} to {t.Name}; compare a value-like member (number, string, bool, enum) — e.g. '.name' or '.Count' — or use op:'changed' / value:null.";
            return false;
        }

        private static string JsonKind(object raw)
        {
            switch (raw)
            {
                case null: return "null";
                case string _: return "string";
                case bool _: return "boolean";
                default: return IsNumeric(raw) ? "number" : raw.GetType().Name;
            }
        }

        // ─── Client-safe values ───────────────────────────────────

        /// <summary>
        /// Convert an observed value to MiniJSON-safe form: primitives, enum
        /// names, UnityEngine.Object → {name,type,instanceId}, Unity vectors /
        /// colors → dicts, small collections → lists, everything else ToString.
        /// Floats are rounded through "R" so 0.9f reports as 0.9, not 0.899999976.
        /// </summary>
        public static object ToJsonSafe(object value) => ToJsonSafe(value, 0);

        private static object ToJsonSafe(object value, int depth)
        {
            try
            {
                switch (value)
                {
                    case null: return null;
                    case string s: return s;
                    case bool b: return b;
                    case UnityEngine.Object uo:
                        if (uo == null) return null;
                        return new Dictionary<string, object>
                        {
                            { "name", uo.name },
                            { "type", uo.GetType().Name },
                            { "instanceId", ToolRegistry.GetObjectId(uo) }
                        };
                    case Enum e: return e.ToString();
                    case float f: return FloatToJson(f);
                    case double d: return double.IsNaN(d) || double.IsInfinity(d) ? (object)d.ToString(CultureInfo.InvariantCulture) : d;
                    case decimal m: return (double)m;
                    case int i: return (long)i;
                    case long l: return l;
                    case short sh: return (long)sh;
                    case ushort us: return (long)us;
                    case byte by: return (long)by;
                    case sbyte sb: return (long)sb;
                    case uint ui: return (long)ui;
                    case ulong ul: return ul <= long.MaxValue ? (object)(long)ul : ul.ToString(CultureInfo.InvariantCulture);
                    case char c: return c.ToString();
                    case Vector2 v2: return new Dictionary<string, object> { { "x", FloatToJson(v2.x) }, { "y", FloatToJson(v2.y) } };
                    case Vector3 v3: return new Dictionary<string, object> { { "x", FloatToJson(v3.x) }, { "y", FloatToJson(v3.y) }, { "z", FloatToJson(v3.z) } };
                    case Vector4 v4: return new Dictionary<string, object> { { "x", FloatToJson(v4.x) }, { "y", FloatToJson(v4.y) }, { "z", FloatToJson(v4.z) }, { "w", FloatToJson(v4.w) } };
                    case Quaternion q: return new Dictionary<string, object> { { "x", FloatToJson(q.x) }, { "y", FloatToJson(q.y) }, { "z", FloatToJson(q.z) }, { "w", FloatToJson(q.w) } };
                    case Color col: return new Dictionary<string, object> { { "r", FloatToJson(col.r) }, { "g", FloatToJson(col.g) }, { "b", FloatToJson(col.b) }, { "a", FloatToJson(col.a) } };
                    case Rect r: return new Dictionary<string, object> { { "x", FloatToJson(r.x) }, { "y", FloatToJson(r.y) }, { "width", FloatToJson(r.width) }, { "height", FloatToJson(r.height) } };
                    case Vector2Int v2i: return new Dictionary<string, object> { { "x", (long)v2i.x }, { "y", (long)v2i.y } };
                    case Vector3Int v3i: return new Dictionary<string, object> { { "x", (long)v3i.x }, { "y", (long)v3i.y }, { "z", (long)v3i.z } };
                }

                if (depth >= MaxJsonDepth) return value.ToString();

                if (value is IDictionary<string, object> dict)
                {
                    var outDict = new Dictionary<string, object>();
                    var n = 0;
                    foreach (var kv in dict)
                    {
                        if (n++ >= MaxJsonElements) { outDict["…"] = $"truncated to {MaxJsonElements} entries"; break; }
                        outDict[kv.Key] = ToJsonSafe(kv.Value, depth + 1);
                    }
                    return outDict;
                }

                if (value is IEnumerable enumerable)
                {
                    var list = new List<object>();
                    var n = 0;
                    foreach (var item in enumerable)
                    {
                        if (n++ >= MaxJsonElements) { list.Add($"… truncated to {MaxJsonElements} elements"); break; }
                        list.Add(ToJsonSafe(item, depth + 1));
                    }
                    return list;
                }

                return value.ToString();
            }
            catch (Exception ex)
            {
                return $"<{value?.GetType().Name}: {ex.Message}>";
            }
        }

        private static object FloatToJson(float f)
        {
            if (float.IsNaN(f) || float.IsInfinity(f)) return f.ToString(CultureInfo.InvariantCulture);
            var text = f.ToString("R", CultureInfo.InvariantCulture);
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : (double)f;
        }
    }
}

#endif
