// MemberPathResolver — walks a dotted member path with indexers from a live
// root (an instance, or a static type) through fields and properties of ANY
// visibility: `m_Health`, `controller.m_State.current`, `items[3].name`,
// `lookup["key"]`, `grid[-1]` (negative = from the end).
//
// Shared by reflect get_value / list_members, invoke_member set_value and
// (opt-in) wait_for. Reading never throws: a failing segment yields a
// PathResult carrying the segment, a stable reason code and a did-you-mean
// over the member names available at that level. Property getters ARE
// invoked; a getter that throws is reported (reason getter_threw), not
// propagated.
//
// Instancing getters: Renderer.material / .materials, MeshFilter.mesh and
// Collider.material CLONE the shared asset the first time they are read and
// leak the copy into the scene (no Undo, no dirty flag). Outside play mode
// (and on persistent assets in any mode) the resolver therefore reads their
// shared* counterparts instead and records the mapping (PathResult.Mappings);
// ResolveOptions can refuse them instead (writes through such a getter) and,
// for dry runs, skip every script-defined getter / indexer / collection.
// In play mode on scene objects the real getter runs (normal Unity behaviour:
// it instantiates a per-object copy).
//
// Writing (TryAssign / TryApply) assigns the LAST segment and then writes
// value-type containers back up the chain — `transform.position.x`,
// `m_Settings.range.min` where `m_Settings` is a struct field — because a
// struct read through a field/property/indexer is a copy.
//
// Member lookup walks base types explicitly (DeclaredOnly per level), so a
// private field declared by a base class is found from a derived instance.
// Compiler-generated members (auto-property backing fields, closures) are
// reachable by their exact name but never suggested.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;

namespace UnityMCP
{
    internal sealed class PathSegment
    {
        public bool IsIndex;
        /// <summary>Member name (member segments).</summary>
        public string Name;
        /// <summary>Raw index key (index segments): long for bare integers, string otherwise.</summary>
        public object Key;
        /// <summary>Canonical text of the segment ("name", "[3]", "[\"key\"]").</summary>
        public string Text;

        public override string ToString() => Text;
    }

    internal enum PathStepKind
    {
        Field,
        Property,
        ArrayElement,
        ListElement,
        DictionaryEntry,
        Indexer,
        EnumerableElement
    }

    /// <summary>One resolved segment: what it was applied to and what it produced.</summary>
    internal sealed class PathStep
    {
        public PathSegment Segment;
        public PathStepKind Kind;
        /// <summary>The object the segment was applied to (null for a static member).</summary>
        public object Container;
        /// <summary>The member (Field/Property/Indexer kinds), else null.</summary>
        public MemberInfo Member;
        /// <summary>Coerced index (array/list: int; dictionary/indexer: key of the key type).</summary>
        public object Index;
        /// <summary>Declared type of the produced value.</summary>
        public Type DeclaredType;
        public object Value;
        /// <summary>Path text up to and including this segment.</summary>
        public string PathText;
        /// <summary>Set when an instancing getter was read through its shared* counterpart: the original member name.</summary>
        public string MappedFrom;
    }

    /// <summary>What to do with an instancing getter (Renderer.material, MeshFilter.mesh, …) when reading it would clone an asset.</summary>
    internal enum InstancingGetterMode
    {
        /// <summary>Read the shared* counterpart instead and record it in PathResult.Mappings (default for reads).</summary>
        MapToShared,
        /// <summary>Fail with reason instancing_getter (writes through such a getter).</summary>
        Refuse,
        /// <summary>Invoke the real getter (clones the asset).</summary>
        Invoke
    }

    internal sealed class ResolveOptions
    {
        public InstancingGetterMode Instancing = InstancingGetterMode.MapToShared;

        /// <summary>
        /// False → never run project/package code while resolving: property
        /// getters, custom indexers and custom collections declared outside the
        /// framework namespaces (System*, Microsoft*, Mono*, UnityEngine*,
        /// UnityEditor*) stop the walk with reason getter_skipped. Fields and
        /// arrays are still read. Used by dry runs.
        /// </summary>
        public bool InvokeScriptCode = true;

        public static readonly ResolveOptions Default = new ResolveOptions();
    }

    internal sealed class PathResult
    {
        public bool Ok;
        public object Value;
        /// <summary>Declared type of the final member (null when the path is empty).</summary>
        public Type DeclaredType;
        public string Error;
        /// <summary>Stable reason token: invalid_path, member_not_found, not_public, is_method, write_only, null_reference, destroyed_object, not_indexable, index_out_of_range, key_not_found, bad_key, getter_threw, static_root, instancing_getter, getter_skipped.</summary>
        public string Reason;
        /// <summary>0-based index of the failing segment (-1 when not applicable).</summary>
        public int FailedIndex = -1;
        public string FailedSegment;
        /// <summary>The part of the path that resolved before the failure.</summary>
        public string ResolvedPath;
        public string DidYouMean;
        public List<string> Available;
        public string ExceptionType;
        public string StackTrace;
        public List<PathStep> Steps = new List<PathStep>();
        public List<PathSegment> Segments;
        /// <summary>Instancing getters read through their shared* counterpart ("Renderer.material → sharedMaterial"); null when none.</summary>
        public List<string> Mappings;

        public bool Threw => Reason == "getter_threw";
        public bool Skipped => Reason == "getter_skipped";

        /// <summary>Human note for results when <see cref="Mappings"/> is set (null otherwise).</summary>
        public string MappingNote => Mappings == null || Mappings.Count == 0
            ? null
            : "Read the shared asset instead of the instancing getter (" + string.Join(", ", Mappings) +
              "): outside play mode Renderer.material/materials, MeshFilter.mesh and Collider.material would clone the asset into the scene.";

        /// <summary>JSON-safe error block (path, error, reason, segment, didYouMean, available).</summary>
        public Dictionary<string, object> ErrorFields()
        {
            var d = new Dictionary<string, object> { { "error", Error ?? "unresolved" }, { "reason", Reason ?? "unknown" } };
            if (FailedSegment != null) d["segment"] = FailedSegment;
            if (FailedIndex >= 0) d["segmentIndex"] = FailedIndex;
            if (!string.IsNullOrEmpty(ResolvedPath)) d["resolvedPath"] = ResolvedPath;
            if (DidYouMean != null) d["didYouMean"] = DidYouMean;
            if (Available != null && Available.Count > 0) d["available"] = Available.Cast<object>().ToList();
            if (ExceptionType != null) d["exceptionType"] = ExceptionType;
            if (StackTrace != null) d["stackTrace"] = StackTrace;
            if (Mappings != null && Mappings.Count > 0) d["mappedTo"] = Mappings.Cast<object>().ToList();
            return d;
        }
    }

    internal static class MemberPathResolver
    {
        private const int MaxAvailable = 25;
        private const int MaxEnumerableWalk = 100000;

        // ─── Parsing (pure) ───────────────────────────────────────

        /// <summary>
        /// Parse `a.b[3].c["key"]`. Identifiers may contain letters, digits,
        /// '_', '&lt;', '&gt;', '`' (backing-field names). Index keys: an integer
        /// (negative counts from the end), a quoted string ("…" or '…', with
        /// \" \\ escapes), or bare text (treated as a string key).
        /// </summary>
        public static bool TryParse(string path, out List<PathSegment> segments, out string error)
        {
            segments = new List<PathSegment>();
            error = null;
            var p = (path ?? "").Trim();
            if (p.Length == 0) { error = "path is empty"; return false; }

            var i = 0;
            var expectMember = true; // at start or after '.'
            while (i < p.Length)
            {
                var c = p[i];
                if (c == '[')
                {
                    var close = FindIndexClose(p, i, out var key, out var keyText, out var keyError);
                    if (close < 0) { error = $"path '{path}': {keyError}"; return false; }
                    segments.Add(new PathSegment { IsIndex = true, Key = key, Text = "[" + keyText + "]" });
                    i = close + 1;
                    expectMember = false;
                    if (i < p.Length && p[i] == '.')
                    {
                        i++;
                        expectMember = true;
                        if (i >= p.Length) { error = $"path '{path}' ends with '.'"; return false; }
                    }
                    else if (i < p.Length && p[i] != '[')
                    {
                        error = $"path '{path}': expected '.' or '[' after '{segments[segments.Count - 1].Text}' at position {i}";
                        return false;
                    }
                    continue;
                }

                if (!expectMember)
                {
                    error = $"path '{path}': unexpected '{c}' at position {i}";
                    return false;
                }

                var start = i;
                while (i < p.Length && IsIdentChar(p[i])) i++;
                if (i == start)
                {
                    error = $"path '{path}': expected a member name at position {start} (got '{c}')";
                    return false;
                }
                var name = p.Substring(start, i - start);
                segments.Add(new PathSegment { Name = name, Text = name });
                expectMember = false;
                if (i < p.Length)
                {
                    if (p[i] == '.')
                    {
                        i++;
                        expectMember = true;
                        if (i >= p.Length) { error = $"path '{path}' ends with '.'"; return false; }
                    }
                    else if (p[i] != '[')
                    {
                        error = $"path '{path}': unexpected '{p[i]}' at position {i}";
                        return false;
                    }
                }
            }
            return true;
        }

        private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '<' || c == '>' || c == '`';

        private static int FindIndexClose(string p, int open, out object key, out string keyText, out string error)
        {
            key = null;
            keyText = null;
            error = null;
            var i = open + 1;
            while (i < p.Length && p[i] == ' ') i++;
            if (i >= p.Length) { error = "unterminated '['"; return -1; }

            if (p[i] == '"' || p[i] == '\'')
            {
                var quote = p[i];
                var sb = new StringBuilder();
                i++;
                while (i < p.Length && p[i] != quote)
                {
                    if (p[i] == '\\' && i + 1 < p.Length) { sb.Append(p[i + 1]); i += 2; continue; }
                    sb.Append(p[i]);
                    i++;
                }
                if (i >= p.Length) { error = "unterminated quoted index key"; return -1; }
                i++; // closing quote
                while (i < p.Length && p[i] == ' ') i++;
                if (i >= p.Length || p[i] != ']') { error = "expected ']' after quoted index key"; return -1; }
                key = sb.ToString();
                keyText = "\"" + sb.ToString().Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
                return i;
            }

            var close = p.IndexOf(']', i);
            if (close < 0) { error = "unterminated '['"; return -1; }
            var raw = p.Substring(i, close - i).Trim();
            if (raw.Length == 0) { error = "empty index '[]'"; return -1; }
            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            {
                key = n;
                keyText = n.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                key = raw;
                keyText = "\"" + raw + "\"";
            }
            return close;
        }

        // ─── Member lookup ────────────────────────────────────────

        /// <summary>
        /// Field or non-indexed property <paramref name="name"/> on <paramref name="type"/>
        /// or any base type (most-derived first; fields before properties at
        /// each level). Null when absent or (without includeNonPublic) not public.
        /// </summary>
        public static MemberInfo FindDataMember(Type type, string name, bool instance, bool isStatic, bool includeNonPublic)
        {
            if (type == null || string.IsNullOrEmpty(name)) return null;
            var flags = BindingFlags.DeclaredOnly | BindingFlags.Public;
            if (includeNonPublic) flags |= BindingFlags.NonPublic;
            if (instance) flags |= BindingFlags.Instance;
            if (isStatic) flags |= BindingFlags.Static;

            for (var t = type; t != null; t = t.BaseType)
            {
                FieldInfo field = null;
                try { field = t.GetField(name, flags); } catch (AmbiguousMatchException) { }
                if (field != null) return field;

                PropertyInfo prop = null;
                try
                {
                    foreach (var p in t.GetProperties(flags))
                    {
                        if (p.Name != name || p.GetIndexParameters().Length != 0) continue;
                        prop = p;
                        break;
                    }
                }
                catch { /* reflection-hostile type: skip level */ }
                if (prop != null)
                {
                    if (!includeNonPublic)
                    {
                        var getter = prop.GetGetMethod(false);
                        var setter = prop.GetSetMethod(false);
                        if (getter == null && setter == null) continue;
                    }
                    return prop;
                }
            }
            return null;
        }

        /// <summary>Names of fields + non-indexed properties visible at this level (for did-you-mean), compiler-generated excluded.</summary>
        public static List<string> DataMemberNames(Type type, bool instance, bool isStatic, bool includeNonPublic)
        {
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (type == null) return names;
            var flags = BindingFlags.DeclaredOnly | BindingFlags.Public;
            if (includeNonPublic) flags |= BindingFlags.NonPublic;
            if (instance) flags |= BindingFlags.Instance;
            if (isStatic) flags |= BindingFlags.Static;
            for (var t = type; t != null; t = t.BaseType)
            {
                try
                {
                    foreach (var f in t.GetFields(flags))
                        if (!IsCompilerGenerated(f.Name) && seen.Add(f.Name)) names.Add(f.Name);
                    foreach (var p in t.GetProperties(flags))
                        if (p.GetIndexParameters().Length == 0 && !IsCompilerGenerated(p.Name) && seen.Add(p.Name)) names.Add(p.Name);
                }
                catch { /* skip level */ }
            }
            return names;
        }

        internal static bool IsCompilerGenerated(string name) => name != null && (name.IndexOf('<') >= 0 || name.IndexOf('$') >= 0);

        /// <summary>Why a name did not resolve as a data member: a method, a hidden (non-public) member, or nothing at all.</summary>
        private static void ExplainMissing(Type type, string name, bool instance, bool isStatic, bool includeNonPublic, PathResult r, string owner)
        {
            var any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;
            MemberInfo[] hits = Array.Empty<MemberInfo>();
            try { hits = type.GetMember(name, any); } catch { }
            if (!includeNonPublic && FindDataMember(type, name, instance, isStatic, true) != null)
            {
                r.Reason = "not_public";
                r.Error = $"'{owner}.{name}' is not public; pass includeNonPublic:true to read it.";
                return;
            }
            if (hits.Any(h => h is MethodInfo))
            {
                r.Reason = "is_method";
                r.Error = $"'{owner}.{name}' is a method, not a field or property; call it with invoke_member action:\"call\".";
                return;
            }
            if (!instance && FindDataMember(type, name, true, false, true) != null)
            {
                r.Reason = "member_not_found";
                r.Error = $"'{owner}.{name}' is an instance member; a static root (type) cannot read it — pass target to read it from a live object.";
                return;
            }
            r.Reason = "member_not_found";
            var names = DataMemberNames(type, instance, isStatic, includeNonPublic);
            r.DidYouMean = StringSuggest.Closest(name, names);
            r.Available = names.Take(MaxAvailable).ToList();
            r.Error = $"'{owner}' ({ReflectionTools.PrettyName(type)}) has no {(includeNonPublic ? "" : "public ")}field or property '{name}'" +
                      (r.DidYouMean != null ? $" — did you mean '{r.DidYouMean}'?" : ".");
        }

        // ─── Resolution ───────────────────────────────────────────

        /// <summary>
        /// Walk <paramref name="path"/> from <paramref name="root"/> (or, when
        /// root is null, from the static members of <paramref name="rootType"/>).
        /// <paramref name="stopBeforeLast"/> resolves every segment but the last
        /// one's VALUE (it still locates the member/indexer) — used for writes.
        /// <paramref name="options"/> (default <see cref="ResolveOptions.Default"/>):
        /// instancing-getter handling and whether project code may run.
        /// </summary>
        public static PathResult Resolve(object root, Type rootType, string path, bool includeNonPublic = true, bool stopBeforeLast = false, ResolveOptions options = null)
        {
            var r = new PathResult();
            if (!TryParse(path, out var segments, out var parseError))
            {
                r.Reason = "invalid_path";
                r.Error = parseError;
                return r;
            }
            r.Segments = segments;
            return Resolve(root, rootType, segments, includeNonPublic, stopBeforeLast, options ?? ResolveOptions.Default, r);
        }

        private static PathResult Resolve(object root, Type rootType, List<PathSegment> segments, bool includeNonPublic, bool stopBeforeLast, ResolveOptions options, PathResult r)
        {
            object current = root;
            var isStaticRoot = root == null;
            var currentType = root != null ? root.GetType() : rootType;
            Type declared = currentType;
            var pathSoFar = "";
            var owner = root is UnityEngine.Object uo0 && !ReferenceEquals(uo0, null)
                ? $"{root.GetType().Name}"
                : ReflectionTools.PrettyName(currentType);

            if (currentType == null)
            {
                r.Reason = "static_root";
                r.Error = "no root object or type to resolve the path from";
                return r;
            }

            for (var i = 0; i < segments.Count; i++)
            {
                var seg = segments[i];
                var last = i == segments.Count - 1;
                var ownerText = pathSoFar.Length == 0 ? owner : pathSoFar;

                // A static root only exists for the first segment.
                var staticHere = isStaticRoot && i == 0;
                if (!staticHere)
                {
                    if (current == null)
                        return Fail(r, i, seg, pathSoFar, "null_reference", $"'{ownerText}' is null; cannot read '{seg.Text}'.");
                    if (current is UnityEngine.Object dead && dead == null)
                        return Fail(r, i, seg, pathSoFar, "destroyed_object", $"'{ownerText}' is a destroyed (or missing) Unity object; cannot read '{seg.Text}'.");
                    currentType = current.GetType();
                }

                var step = new PathStep { Segment = seg, Container = staticHere ? null : current };

                if (!seg.IsIndex)
                {
                    var member = FindDataMember(currentType, seg.Name, !staticHere, true, includeNonPublic);
                    if (member == null)
                    {
                        r.FailedIndex = i;
                        r.FailedSegment = seg.Text;
                        r.ResolvedPath = pathSoFar;
                        ExplainMissing(currentType, seg.Name, !staticHere, true, includeNonPublic, r, ownerText);
                        return r;
                    }
                    step.Member = member;
                    if (member is FieldInfo f)
                    {
                        step.Kind = PathStepKind.Field;
                        step.DeclaredType = f.FieldType;
                        if (!f.IsStatic && staticHere)
                            return Fail(r, i, seg, pathSoFar, "member_not_found", $"'{ownerText}.{seg.Name}' is an instance field; pass target to read it from a live object.");
                        if (!(last && stopBeforeLast))
                        {
                            try { step.Value = f.GetValue(f.IsStatic ? null : current); }
                            catch (Exception ex) { return Threw(r, i, seg, pathSoFar, ex, $"reading field '{ownerText}.{seg.Name}'"); }
                        }
                    }
                    else
                    {
                        var prop = (PropertyInfo)member;
                        step.Kind = PathStepKind.Property;
                        step.DeclaredType = prop.PropertyType;
                        var getter = prop.GetGetMethod(true);
                        if (getter != null && !getter.IsStatic && staticHere)
                            return Fail(r, i, seg, pathSoFar, "member_not_found", $"'{ownerText}.{seg.Name}' is an instance property; pass target to read it from a live object.");
                        if (!(last && stopBeforeLast))
                        {
                            var shared = options.Instancing == InstancingGetterMode.Invoke ? null : MapInstancingGetter(prop, staticHere ? null : current);
                            if (shared != null)
                            {
                                var sharedPath = SharedPathText(segments, i, shared.Name);
                                if (options.Instancing == InstancingGetterMode.Refuse)
                                {
                                    var refused = Fail(r, i, seg, pathSoFar, "instancing_getter",
                                        $"'{ownerText}.{seg.Name}' ({ReflectionTools.PrettyName(prop.DeclaringType)}.{prop.Name}) clones the shared asset when read outside play mode — the copy leaks into the scene with no Undo. " +
                                        $"Write through '{shared.Name}' instead ('{sharedPath}'): that edits the asset itself, shared by every object using it (Undo-recorded); or assign a different asset to '{seg.Name}'.");
                                    refused.DidYouMean = sharedPath;
                                    return refused;
                                }
                                (r.Mappings ??= new List<string>()).Add($"{ReflectionTools.PrettyName(prop.DeclaringType)}.{prop.Name} → {shared.Name}");
                                step.MappedFrom = prop.Name;
                                step.Member = shared;
                                prop = shared;
                                getter = shared.GetGetMethod(true);
                            }
                            else if (!options.InvokeScriptCode && IsScriptCode(prop.DeclaringType))
                            {
                                return Fail(r, i, seg, pathSoFar, "getter_skipped",
                                    $"'{ownerText}.{seg.Name}' is a project property ({ReflectionTools.PrettyName(prop.DeclaringType)}); its getter was not invoked (a dry run runs no project code).");
                            }
                            if (getter == null)
                                return Fail(r, i, seg, pathSoFar, "write_only", $"'{ownerText}.{seg.Name}' has no getter.");
                            if (!includeNonPublic && !getter.IsPublic)
                                return Fail(r, i, seg, pathSoFar, "not_public", $"'{ownerText}.{seg.Name}' has a non-public getter; pass includeNonPublic:true.");
                            try { step.Value = getter.Invoke(getter.IsStatic ? null : current, null); }
                            catch (Exception ex) { return Threw(r, i, seg, pathSoFar, ex, $"getter '{ownerText}.{seg.Name}'"); }
                        }
                    }
                }
                else
                {
                    if (staticHere)
                        return Fail(r, i, seg, pathSoFar, "not_indexable", "a static root (type) cannot be indexed; start the path with a static member name.");
                    if (!options.InvokeScriptCode && !(current is Array) && IsScriptCode(currentType))
                        return Fail(r, i, seg, pathSoFar, "getter_skipped",
                            $"'{ownerText}' is a project-defined collection ({ReflectionTools.PrettyName(currentType)}); indexing it runs its code, which a dry run does not do.");
                    if (!TryIndex(current, currentType, seg, step, last && stopBeforeLast, out var reason, out var message, out var ex))
                    {
                        if (ex != null) return Threw(r, i, seg, pathSoFar, ex, $"indexing '{ownerText}{seg.Text}'");
                        var failed = Fail(r, i, seg, pathSoFar, reason, message.Replace("{owner}", ownerText));
                        if (reason == "key_not_found" && current is IDictionary dict)
                        {
                            var keys = new List<string>();
                            foreach (var k in dict.Keys)
                            {
                                if (keys.Count >= MaxAvailable) break;
                                keys.Add(Convert.ToString(k, CultureInfo.InvariantCulture));
                            }
                            failed.Available = keys;
                            failed.DidYouMean = seg.Key is string sk ? StringSuggest.Closest(sk, keys) : null;
                        }
                        return failed;
                    }
                }

                pathSoFar = pathSoFar.Length == 0
                    ? seg.Text
                    : seg.IsIndex ? pathSoFar + seg.Text : pathSoFar + "." + seg.Text;
                step.PathText = pathSoFar;
                r.Steps.Add(step);
                declared = step.DeclaredType;
                current = step.Value;
            }

            r.Ok = true;
            r.Value = current;
            r.DeclaredType = declared;
            r.ResolvedPath = pathSoFar;
            return r;
        }

        // ─── Instancing getters / project code ───────────────────

        /// <summary>
        /// The shared* counterpart of an instancing getter (Renderer.material →
        /// sharedMaterial, Renderer.materials → sharedMaterials, MeshFilter.mesh →
        /// sharedMesh, Collider.material → sharedMaterial) when reading
        /// <paramref name="prop"/> on <paramref name="container"/> would clone an
        /// asset: outside play mode, or on a persistent (asset) object in any
        /// mode. Null when no mapping applies. Also meant for wait_for.
        /// </summary>
        internal static PropertyInfo MapInstancingGetter(PropertyInfo prop, object container)
        {
            var shared = SharedCounterpart(prop);
            if (shared == null) return null;
            return ClonesInCurrentMode(container) ? shared : null;
        }

        /// <summary>Table lookup: the shared* property paired with an instancing getter, regardless of play mode (null when <paramref name="prop"/> is not one).</summary>
        internal static PropertyInfo SharedCounterpart(PropertyInfo prop)
        {
            var dt = prop?.DeclaringType;
            if (dt == null) return null;
            var sharedName = SharedCounterpartName(dt.FullName, prop.Name);
            if (sharedName == null) return null;
            try { return dt.GetProperty(sharedName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly); }
            catch (AmbiguousMatchException) { return null; }
        }

        /// <summary>Name of the shared* counterpart of an instancing getter (declaring type full name + property name), else null. Pure.</summary>
        internal static string SharedCounterpartName(string declaringTypeFullName, string propertyName)
        {
            switch (declaringTypeFullName)
            {
                case "UnityEngine.Renderer":
                    return propertyName == "material" ? "sharedMaterial" : propertyName == "materials" ? "sharedMaterials" : null;
                case "UnityEngine.MeshFilter":
                    return propertyName == "mesh" ? "sharedMesh" : null;
                case "UnityEngine.Collider":
                    return propertyName == "material" ? "sharedMaterial" : null;
                default:
                    return null;
            }
        }

        private static bool ClonesInCurrentMode(object container)
        {
            if (!UnityEngine.Application.isPlaying) return true;
            return container is UnityEngine.Object uo && uo != null && UnityEditor.EditorUtility.IsPersistent(uo);
        }

        private static string SharedPathText(List<PathSegment> segments, int index, string sharedName)
        {
            var sb = new StringBuilder();
            for (var k = 0; k < segments.Count; k++)
            {
                if (k > 0 && !segments[k].IsIndex) sb.Append('.');
                sb.Append(k == index ? sharedName : segments[k].Text);
            }
            return sb.ToString();
        }

        /// <summary>System*, Microsoft*, Mono*, UnityEngine* and UnityEditor* namespaces (BCL + engine/editor API); everything else is project or package code.</summary>
        internal static bool IsFrameworkNamespace(string ns)
        {
            if (string.IsNullOrEmpty(ns)) return false;
            return ns.StartsWith("UnityEngine", StringComparison.Ordinal) ||
                   ns.StartsWith("UnityEditor", StringComparison.Ordinal) ||
                   NamespaceIs(ns, "System") || NamespaceIs(ns, "Microsoft") || NamespaceIs(ns, "Mono");
        }

        private static bool NamespaceIs(string ns, string root) =>
            ns == root || (ns.Length > root.Length && ns.StartsWith(root, StringComparison.Ordinal) && ns[root.Length] == '.');

        /// <summary>Is <paramref name="type"/> declared outside the framework namespaces (arrays and constructed generics unwrapped)?</summary>
        internal static bool IsScriptCode(Type type)
        {
            if (type == null) return false;
            while (type.IsArray) type = type.GetElementType();
            if (type.IsGenericType && !type.IsGenericTypeDefinition) type = type.GetGenericTypeDefinition();
            return !IsFrameworkNamespace(type.Namespace);
        }

        private static PathResult Fail(PathResult r, int index, PathSegment seg, string resolved, string reason, string message)
        {
            r.Ok = false;
            r.FailedIndex = index;
            r.FailedSegment = seg?.Text;
            r.ResolvedPath = resolved;
            r.Reason = reason;
            r.Error = message;
            return r;
        }

        private static PathResult Threw(PathResult r, int index, PathSegment seg, string resolved, Exception ex, string what)
        {
            var inner = Unwrap(ex);
            Fail(r, index, seg, resolved, "getter_threw", $"{what} threw {inner.GetType().Name}: {inner.Message}");
            r.ExceptionType = inner.GetType().FullName;
            r.StackTrace = TrimStack(inner.StackTrace);
            return r;
        }

        internal static Exception Unwrap(Exception ex)
        {
            while (ex is TargetInvocationException tie && tie.InnerException != null) ex = tie.InnerException;
            return ex;
        }

        internal static string TrimStack(string stack, int lines = 12)
        {
            if (string.IsNullOrEmpty(stack)) return null;
            var parts = stack.Split('\n');
            return string.Join("\n", parts.Take(lines).Select(l => l.TrimEnd('\r')));
        }

        // ─── Indexing ─────────────────────────────────────────────

        private static bool TryIndex(object container, Type type, PathSegment seg, PathStep step, bool locateOnly,
            out string reason, out string message, out Exception thrown)
        {
            reason = null;
            message = null;
            thrown = null;
            var key = seg.Key;

            try
            {
                if (container is Array arr)
                {
                    if (arr.Rank != 1) { reason = "not_indexable"; message = "'{owner}' is a multi-dimensional array; only 1-D arrays can be indexed."; return false; }
                    if (!TryIntIndex(key, arr.Length, out var idx, out reason, out message)) return false;
                    step.Kind = PathStepKind.ArrayElement;
                    step.Index = idx;
                    step.DeclaredType = type.GetElementType();
                    if (!locateOnly) step.Value = arr.GetValue(idx);
                    return true;
                }

                if (container is IDictionary dict)
                {
                    var keyType = DictionaryKeyType(type) ?? typeof(object);
                    if (!CoerceKey(key, keyType, out var k, out var keyError)) { reason = "bad_key"; message = "'{owner}' key " + seg.Text + ": " + keyError; return false; }
                    step.Kind = PathStepKind.DictionaryEntry;
                    step.Index = k;
                    step.DeclaredType = DictionaryValueType(type) ?? typeof(object);
                    if (locateOnly) return true;
                    if (!dict.Contains(k)) { reason = "key_not_found"; message = "'{owner}' has no key " + seg.Text + "."; return false; }
                    step.Value = dict[k];
                    return true;
                }

                if (container is IList list)
                {
                    if (!TryIntIndex(key, list.Count, out var idx, out reason, out message)) return false;
                    step.Kind = PathStepKind.ListElement;
                    step.Index = idx;
                    step.DeclaredType = ListElementType(type) ?? typeof(object);
                    if (!locateOnly) step.Value = list[idx];
                    return true;
                }

                // A custom indexer (this[K]) — IReadOnlyDictionary implementations, wrappers.
                var indexer = FindIndexer(type, key);
                if (indexer != null)
                {
                    var pType = indexer.GetIndexParameters()[0].ParameterType;
                    if (!CoerceKey(key, pType, out var k, out var keyError)) { reason = "bad_key"; message = "'{owner}' key " + seg.Text + ": " + keyError; return false; }
                    step.Kind = PathStepKind.Indexer;
                    step.Member = indexer;
                    step.Index = k;
                    step.DeclaredType = indexer.PropertyType;
                    if (locateOnly) return true;
                    var getter = indexer.GetGetMethod(true);
                    if (getter == null) { reason = "write_only"; message = "'{owner}' indexer has no getter."; return false; }
                    step.Value = getter.Invoke(container, new[] { k });
                    return true;
                }

                if (container is IEnumerable seq && !(container is string))
                {
                    if (!(key is long n)) { reason = "bad_key"; message = "'{owner}' is a sequence; index it with an integer."; return false; }
                    if (n < 0) { reason = "index_out_of_range"; message = "'{owner}' is a lazy sequence; negative indices need a list or array."; return false; }
                    step.Kind = PathStepKind.EnumerableElement;
                    step.Index = (int)n;
                    step.DeclaredType = EnumerableElementType(type) ?? typeof(object);
                    if (locateOnly) return true;
                    var at = 0L;
                    foreach (var item in seq)
                    {
                        if (at == n) { step.Value = item; return true; }
                        if (++at > MaxEnumerableWalk) break;
                    }
                    reason = "index_out_of_range";
                    message = $"'{{owner}}' has only {at} element(s); index {n} is out of range.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                thrown = ex;
                return false;
            }

            reason = "not_indexable";
            message = $"'{{owner}}' ({ReflectionTools.PrettyName(type)}) is not an array, list, dictionary or indexable type.";
            return false;
        }

        private static bool TryIntIndex(object key, int count, out int idx, out string reason, out string message)
        {
            idx = 0;
            reason = null;
            message = null;
            if (!(key is long n))
            {
                reason = "bad_key";
                message = "'{owner}' is a list/array; index it with an integer (got \"" + key + "\").";
                return false;
            }
            var resolved = n < 0 ? count + n : n;
            if (resolved < 0 || resolved >= count)
            {
                reason = "index_out_of_range";
                message = $"index {n} is out of range for '{{owner}}' (count {count}).";
                return false;
            }
            idx = (int)resolved;
            return true;
        }

        private static bool CoerceKey(object key, Type keyType, out object value, out string error)
        {
            if (keyType == typeof(object)) { value = key is long l ? (object)(int)l : key; error = null; return true; }
            return RunCommandArgs.TryCoerce(key, keyType, out value, out error);
        }

        private static PropertyInfo FindIndexer(Type type, object key)
        {
            PropertyInfo best = null;
            for (var t = type; t != null; t = t.BaseType)
            {
                foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    var ps = p.GetIndexParameters();
                    if (ps.Length != 1) continue;
                    var pt = ps[0].ParameterType;
                    var fits = key is long ? IsIntegral(pt) || pt == typeof(object) : pt == typeof(string) || pt == typeof(object) || pt.IsEnum;
                    if (fits) return p;
                    if (best == null) best = p;
                }
            }
            return best;
        }

        private static bool IsIntegral(Type t) =>
            t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) || t == typeof(uint) || t == typeof(ulong) || t == typeof(ushort) || t == typeof(sbyte);

        private static Type GenericInterfaceArg(Type type, Type openInterface, int arg)
        {
            if (type == null) return null;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == openInterface) return type.GetGenericArguments()[arg];
            foreach (var i in type.GetInterfaces())
                if (i.IsGenericType && i.GetGenericTypeDefinition() == openInterface) return i.GetGenericArguments()[arg];
            return null;
        }

        private static Type DictionaryKeyType(Type t) => GenericInterfaceArg(t, typeof(IDictionary<,>), 0);
        private static Type DictionaryValueType(Type t) => GenericInterfaceArg(t, typeof(IDictionary<,>), 1);
        private static Type ListElementType(Type t) => t.IsArray ? t.GetElementType() : GenericInterfaceArg(t, typeof(IList<>), 0);
        private static Type EnumerableElementType(Type t) => GenericInterfaceArg(t, typeof(IEnumerable<>), 0);

        // ─── Writing ──────────────────────────────────────────────

        /// <summary>Can <paramref name="step"/> be assigned? (error explains why not.)</summary>
        public static bool CanAssign(PathStep step, bool includeNonPublic, out string reason, out string error)
        {
            reason = null;
            error = null;
            switch (step.Kind)
            {
                case PathStepKind.Field:
                {
                    var f = (FieldInfo)step.Member;
                    if (f.IsLiteral) { reason = "const"; error = $"'{step.PathText}' is a const field and cannot be assigned."; return false; }
                    if (f.IsInitOnly) { reason = "readonly"; error = $"'{step.PathText}' is a readonly field (initialised once, by the constructor) and cannot be assigned."; return false; }
                    if (!includeNonPublic && !f.IsPublic) { reason = "not_public"; error = $"'{step.PathText}' is not public; pass includeNonPublic:true."; return false; }
                    return true;
                }
                case PathStepKind.Property:
                case PathStepKind.Indexer:
                {
                    var p = (PropertyInfo)step.Member;
                    var setter = FindSetter(p);
                    if (setter == null) { reason = "read_only"; error = $"'{step.PathText}' is a read-only property (no setter)."; return false; }
                    if (!includeNonPublic && !setter.IsPublic) { reason = "not_public"; error = $"'{step.PathText}' has a non-public setter; pass includeNonPublic:true."; return false; }
                    return true;
                }
                case PathStepKind.ArrayElement:
                case PathStepKind.DictionaryEntry:
                    return true;
                case PathStepKind.ListElement:
                    if (step.Container is IList l && l.IsReadOnly) { reason = "read_only"; error = $"'{step.PathText}' belongs to a read-only list."; return false; }
                    return true;
                default:
                    reason = "read_only";
                    error = $"'{step.PathText}' is an element of a lazy sequence and cannot be assigned.";
                    return false;
            }
        }

        /// <summary>The setter of <paramref name="p"/>, looking through the declaring type's base chain for an inherited private setter.</summary>
        private static MethodInfo FindSetter(PropertyInfo p)
        {
            var setter = p.GetSetMethod(true);
            if (setter != null) return setter;
            for (var t = p.DeclaringType?.BaseType; t != null; t = t.BaseType)
            {
                var bp = t.GetProperty(p.Name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
                setter = bp?.GetSetMethod(true);
                if (setter != null) return setter;
            }
            return null;
        }

        /// <summary>Assign <paramref name="value"/> through one step into its container (boxed structs are mutated in place).</summary>
        public static void Assign(PathStep step, object value)
        {
            switch (step.Kind)
            {
                case PathStepKind.Field:
                {
                    var f = (FieldInfo)step.Member;
                    f.SetValue(f.IsStatic ? null : step.Container, value);
                    break;
                }
                case PathStepKind.Property:
                {
                    var p = (PropertyInfo)step.Member;
                    var setter = FindSetter(p);
                    setter.Invoke(setter.IsStatic ? null : step.Container, new[] { value });
                    break;
                }
                case PathStepKind.Indexer:
                {
                    var p = (PropertyInfo)step.Member;
                    FindSetter(p).Invoke(step.Container, new[] { step.Index, value });
                    break;
                }
                case PathStepKind.ArrayElement:
                    ((Array)step.Container).SetValue(value, (int)step.Index);
                    break;
                case PathStepKind.ListElement:
                    ((IList)step.Container)[(int)step.Index] = value;
                    break;
                case PathStepKind.DictionaryEntry:
                    ((IDictionary)step.Container)[step.Index] = value;
                    break;
                default:
                    throw new InvalidOperationException($"'{step.PathText}' cannot be assigned");
            }
        }

        /// <summary>
        /// The steps whose containers must be re-assigned after writing the
        /// last step: each value-type container is a copy, so it is written back
        /// into ITS container, up to the first reference-type container.
        /// Returned innermost-first (the order to apply them).
        /// </summary>
        public static List<PathStep> WriteBackChain(List<PathStep> steps)
        {
            var chain = new List<PathStep>();
            for (var k = steps.Count - 1; k >= 1; k--)
            {
                var container = steps[k].Container;
                if (container == null || !container.GetType().IsValueType) break;
                chain.Add(steps[k - 1]);
            }
            return chain;
        }

        /// <summary>
        /// Validate a write of the resolved <paramref name="r"/> (resolved with
        /// stopBeforeLast:true): the last step must be assignable and every
        /// value-type write-back step too.
        /// </summary>
        public static bool CanApply(PathResult r, bool includeNonPublic, out string reason, out string error)
        {
            reason = null;
            error = null;
            if (r == null || !r.Ok || r.Steps.Count == 0) { reason = "invalid_path"; error = "nothing to assign"; return false; }
            var last = r.Steps[r.Steps.Count - 1];
            if (!CanAssign(last, includeNonPublic, out reason, out error)) return false;
            foreach (var wb in WriteBackChain(r.Steps))
            {
                if (!CanAssign(wb, includeNonPublic, out var wbReason, out var wbError))
                {
                    reason = "write_back_blocked";
                    error = $"'{last.PathText}' lives inside the value-type copy '{wb.PathText}', which cannot be written back ({wbReason}: {wbError})";
                    return false;
                }
            }
            return true;
        }

        /// <summary>Assign the last step and write value-type containers back up the chain.</summary>
        public static void Apply(PathResult r, object value)
        {
            var last = r.Steps[r.Steps.Count - 1];
            Assign(last, value);
            for (var k = r.Steps.Count - 1; k >= 1; k--)
            {
                var container = r.Steps[k].Container;
                if (container == null || !container.GetType().IsValueType) break;
                Assign(r.Steps[k - 1], container);
            }
        }
    }
}

#endif
