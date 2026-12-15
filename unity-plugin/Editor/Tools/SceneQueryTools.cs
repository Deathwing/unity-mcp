#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class SceneQueryTools
    {
        [MCPTool("scene_query", Description = "Filter loaded GameObjects by serialized values and read fields across local and referenced components.",
            Details = "Require all components. Example components: [{type:'SphereCollider',where:[{path:'m_Radius',op:'gte',value:2}],stats:['m_Radius']}]. Use discover:true to sample visible paths. Set index for repeated components. References are raw ID strings. Check complete and gaps before relying on counts or stats.",
            Tags = new[] { "scenes" }, ReadOnly = true, StrictParameters = true)]
        [MCPParam("components", Required = true, Description = "Exact types with fields, equals, where (all), any (one or more), numeric stats. Add from:{component:0,path:'target'} to follow a previous entry's serialized reference within scope. owner:true selects on its GameObject.",
            JsonSchema = @"{""type"":""array"",""minItems"":1,""maxItems"":4,""items"":{""type"":""object"",""required"":[""type""],""additionalProperties"":false,""properties"":{""type"":{""type"":""string""},""index"":{""type"":""integer"",""minimum"":0},""fields"":{""type"":""array"",""maxItems"":6,""items"":{""type"":""string""}},""equals"":{""type"":""object"",""maxProperties"":6,""additionalProperties"":{""type"":[""number"",""string"",""boolean"",""null""]}},""where"":{""type"":""array"",""maxItems"":6,""items"":{""type"":""object"",""required"":[""path"",""op"",""value""],""additionalProperties"":false,""properties"":{""path"":{""type"":""string""},""op"":{""type"":""string"",""enum"":[""eq"",""ne"",""lt"",""lte"",""gt"",""gte"",""in"",""notIn"",""contains"",""startsWith"",""endsWith""]},""value"":{""type"":[""number"",""string"",""boolean"",""null"",""array""],""minItems"":1,""maxItems"":16,""items"":{""type"":[""number"",""string"",""boolean"",""null""]}}}}},""stats"":{""type"":""array"",""maxItems"":4,""items"":{""type"":""string""}},""from"":{""type"":""object"",""required"":[""component"",""path""],""additionalProperties"":false,""properties"":{""component"":{""type"":""integer"",""minimum"":0,""maximum"":2},""path"":{""type"":""string""},""owner"":{""type"":""boolean""}}},""any"":{""type"":""array"",""maxItems"":6,""items"":{""type"":""object"",""required"":[""path"",""op"",""value""],""additionalProperties"":false,""properties"":{""path"":{""type"":""string""},""op"":{""type"":""string"",""enum"":[""eq"",""ne"",""lt"",""lte"",""gt"",""gte"",""in"",""notIn"",""contains"",""startsWith"",""endsWith""]},""value"":{""type"":[""number"",""string"",""boolean"",""null"",""array""],""minItems"":1,""maxItems"":16,""items"":{""type"":[""number"",""string"",""boolean"",""null""]}}}},""minItems"":1}}}}")]
        [MCPParam("without", Description = "Exclude objects with any of these exact component types.",
            JsonSchema = @"{""type"":""array"",""maxItems"":4,""items"":{""type"":""string""}}")]
        [MCPParam("rootId", Description = "GameObject instanceId string. Include that object and its descendants.")]
        [MCPParam("scenePath", Description = "Exact path of a loaded scene.")]
        [MCPParam("name", Description = "Exact GameObject name. Includes every duplicate.")]
        [MCPParam("nameStartsWith", Description = "Case-sensitive GameObject name prefix.")]
        [MCPParam("active", Type = "boolean", Description = "Filter activeInHierarchy. Omit to include inactive objects.")]
        [MCPParam("discover", Type = "boolean", Description = "Include up to 48 visible top-level paths and types per component from the first match.")]
        [MCPParam("offset", Type = "number", Description = "Skip this many matches, default 0.")]
        [MCPParam("limit", Type = "number", Description = "Rows to return, 0–50, default 10. Zero for counts only.")]
        [MCPParam("maxScanned", Type = "number", Description = "GameObjects visited including root lookup, 1–50000, default 5000.")]
        internal static object Query(Map args) => RunQuery(args, null);

        static Map RunQuery(Map args, List<Component[]> selections)
        {
            if (!(args["components"] is List<object> requested) || requested.Count < 1 || requested.Count > 4)
                return ToolError.InvalidArgs("Use 1–4 component specifications.");
            foreach (string key in new[] { "active", "discover" })
                if (args.TryGetValue(key, out var value) && !(value is bool)) return ToolError.InvalidArgs($"{key} must be a boolean.");
            foreach (string key in new[] { "rootId", "scenePath", "name", "nameStartsWith" })
                if (args.TryGetValue(key, out var value) && !(value is string)) return ToolError.InvalidArgs($"{key} must be a string.");
            if (!Number(args, "offset", 0, 0, 50000, out int offset) ||
                !Number(args, "limit", 10, 0, 50, out int limit) ||
                !Number(args, "maxScanned", 5000, 1, 50000, out int maxScanned))
                return ToolError.InvalidArgs("Expected integer offset (0–50000), limit (0–50) and maxScanned (1–50000).");
            string root = ToolRegistry.GetString(args, "rootId", null);
            if (root != null && (!ObjectRefResolver.TryParseId(root, out long id) || id == 0))
                return ToolError.InvalidArgs("rootId must be a nonzero GameObject instanceId string.");

            var specs = new List<Spec>();
            foreach (var item in requested)
            {
                var spec = new Spec();
                var error = spec.Parse(item as Map, specs.Count);
                if (error != null) return error;
                specs.Add(spec);
            }
            var excluded = new HashSet<Type>();
            if (args.TryGetValue("without", out var without))
            {
                if (!(without is List<object> names) || names.Count > 4)
                    return ToolError.InvalidArgs("without accepts up to four concrete component types.");
                foreach (var name in names)
                {
                    var error = ResolveType(name as string, out var type);
                    if (error != null) return error;
                    if (specs.Any(s => s.Source < 0 && s.Type == type))
                        return ToolError.InvalidArgs($"Cannot require and exclude '{name}'.");
                    excluded.Add(type);
                }
            }
            return new Scan(specs, excluded, offset, limit, maxScanned, selections).Run(root, ToolRegistry.GetString(args, "scenePath", null),
                ToolRegistry.GetString(args, "name", null), ToolRegistry.GetString(args, "nameStartsWith", null),
                args.TryGetValue("active", out var active) ? active as bool? : null,
                ToolRegistry.GetBool(args, "discover"));
        }

        static bool Numeric(object value) => value is int || value is long || value is double || value is float || value is ulong;

        static bool Number(Map args, string key, int fallback, int min, int max, out int result)
        {
            result = fallback;
            if (!args.TryGetValue(key, out var raw)) return true;
            if (!Numeric(raw)) return false;
            double n = Convert.ToDouble(raw);
            if (n < min || n > max || n != Math.Truncate(n)) return false;
            result = (int)n;
            return true;
        }

        static bool Path(string path) => !string.IsNullOrWhiteSpace(path) && path.Length <= 256 && !path.Contains('\0');
        static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        static bool Scalar(object value) => value == null || value is bool || (value is string s && s.Length <= 256)
            || (Numeric(value) && Finite(Convert.ToDouble(value)));

        static Map ResolveType(string name, out Type type)
        {
            type = null;
            if (!Path(name)) return ToolError.InvalidArgs("Expected a concrete component name.");
            var matches = TypeCache.GetTypesDerivedFrom<Component>()
                .Where(t => !t.IsAbstract && !t.ContainsGenericParameters && (t.Name == name || t.FullName == name)).ToList();
            if (matches.Count == 0) return ToolError.InvalidArgs($"Unknown concrete component type '{name}'.");
            if (matches.Count > 1)
                return ToolError.InvalidArgs($"Ambiguous component '{name}'. Use a full name. Candidates include " +
                    string.Join(", ", matches.Take(8).Select(t => t.FullName)));
            type = matches[0];
            return null;
        }

        sealed class Spec
        {
            internal Type Type;
            internal int Index;
            internal int Source = -1;
            internal string ReferencePath;
            internal bool Owner;
            internal readonly List<string> Fields = new();
            internal readonly List<(string path, string op, object value)> Filters = new();
            internal readonly List<(string path, string op, object value)> Alternatives = new();
            internal readonly List<Statistic> Stats = new();

            internal Map Parse(Map item, int position)
            {
                if (item == null || item.Keys.Any(k => k != "type" && k != "index" && k != "fields" && k != "equals" && k != "where" && k != "stats" && k != "from" && k != "any") ||
                    !item.TryGetValue("type", out var raw) || !(raw is string name) || !Path(name) ||
                    !Number(item, "index", -1, 0, int.MaxValue, out Index))
                    return ToolError.InvalidArgs("Expected {type, index?, fields?, equals?, where?, any?, stats?, from?} with a nonnegative integer index.");

                if (item.TryGetValue("from", out var from))
                {
                    if (!(from is Map link) || link.Keys.Any(k => k != "component" && k != "path" && k != "owner") ||
                        !Number(link, "component", -1, 0, position - 1, out Source) || Source < 0 ||
                        !link.TryGetValue("path", out var path) || !Path(path as string) ||
                        (link.TryGetValue("owner", out var owner) && !(owner is bool)))
                        return ToolError.InvalidArgs("from requires an earlier zero-based component position, a serialized reference path and optionally owner:true.");
                    ReferencePath = (string)path;
                    Owner = ToolRegistry.GetBool(link, "owner");
                }

                var error = ResolveType(name, out Type);
                if (error != null) return error;
                if (item.TryGetValue("fields", out var fields))
                {
                    if (!(fields is List<object> list) || list.Count > 6 || list.Any(f => !Path(f as string)))
                        return ToolError.InvalidArgs("fields accepts up to six serialized paths, each 1–256 characters.");
                    Fields.AddRange(list.Cast<string>().Distinct());
                }
                if (item.TryGetValue("equals", out var filters))
                {
                    if (!(filters is Map map) || map.Count > 6 || map.Keys.Any(k => !Path(k)) ||
                        map.Values.Any(v => !Scalar(v)))
                        return ToolError.InvalidArgs("equals maps up to six serialized paths to numbers, booleans, null or strings up to 256 characters.");
                    foreach (var pair in map) Filters.Add((pair.Key, "eq", pair.Value));
                }
                foreach (string key in new[] { "where", "any" })
                {
                    if (!item.TryGetValue(key, out var where)) continue;
                    if (!(where is List<object> conditions) || conditions.Count > 6 || (key == "any" && conditions.Count == 0))
                        return ToolError.InvalidArgs("where accepts up to six conditions and any accepts one to six.");
                    foreach (var condition in conditions)
                    {
                        if (!(condition is Map c) || c.Count != 3 ||
                            !c.TryGetValue("path", out var p) || !Path(p as string) ||
                            !c.TryGetValue("op", out var op) || !c.TryGetValue("value", out var value) ||
                            !ValidOperand(op as string, value))
                            return ToolError.InvalidArgs("Use {path, op, value}. eq/ne take scalars, lt/lte/gt/gte numbers, contains/startsWith/endsWith strings, in/notIn arrays of 1–16 scalars.");
                        (key == "any" ? Alternatives : Filters).Add(((string)p, (string)op, value));
                    }
                }
                if (item.TryGetValue("stats", out var stats))
                {
                    if (!(stats is List<object> paths) || paths.Count > 4 || paths.Any(p => !Path(p as string)))
                        return ToolError.InvalidArgs("stats accepts up to four numeric serialized paths.");
                    foreach (var path in paths.Cast<string>().Distinct()) Stats.Add(new Statistic(path));
                }
                return null;
            }

            static bool ValidOperand(string op, object value) => op switch
            {
                "in" or "notIn" => value is List<object> values && values.Count >= 1 && values.Count <= 16 && values.All(Scalar),
                "contains" or "startsWith" or "endsWith" => value is string && Scalar(value),
                "lt" or "lte" or "gt" or "gte" => Numeric(value) && Scalar(value),
                "eq" or "ne" => Scalar(value),
                _ => false
            };
        }

        // Stage each number until all components, predicates and projections qualify the row.
        sealed class Statistic
        {
            internal readonly string Path;
            double pending, min, max, sum, correction;
            int count;

            internal Statistic(string path) => Path = path;

            internal bool Stage(SerializedProperty prop)
            {
                switch (prop.propertyType)
                {
                    case SerializedPropertyType.ArraySize:
                    case SerializedPropertyType.Integer:
                        pending = Convert.ToDouble(Convert.ToDecimal(ToolRegistry.SerializedPropertyToValue(prop)));
                        break;
                    case SerializedPropertyType.Float:
                        pending = prop.doubleValue;
                        break;
                    default: return false;
                }
                return Finite(pending);
            }

            internal void Commit()
            {
                min = count == 0 ? pending : Math.Min(min, pending);
                max = count == 0 ? pending : Math.Max(max, pending);
                count++;
                // Neumaier summation keeps small contributions between large opposite values.
                double next = sum + pending;
                correction += Math.Abs(sum) >= Math.Abs(pending) ? (sum - next) + pending : (pending - next) + sum;
                sum = next;
            }

            internal Map Report(int component)
            {
                var result = new Map { ["component"] = component, ["path"] = Path, ["count"] = count };
                if (count == 0) return result;
                result["min"] = min;
                result["max"] = max;
                double total = sum + correction;
                if (Finite(total))
                {
                    result["sum"] = total;
                    result["mean"] = total / count;
                }
                else result["overflow"] = true;
                return result;
            }
        }

        sealed class Scan
        {
            readonly List<Spec> specs;
            readonly HashSet<Type> excluded;
            readonly int offset, limit, maxScanned;
            readonly Stopwatch timer = Stopwatch.StartNew();
            readonly List<Component> attached = new();
            readonly Dictionary<string, UnityEngine.Object> scope;
            readonly List<GameObject> candidates = new();
            readonly Component[] selected;
            readonly List<Component[]> selections;
            readonly List<object> rows = new(), gaps = new(), schema = new();
            readonly Map layers = new();
            int visited, matched, activeCount, skipped;
            string stop;

            internal Scan(List<Spec> specs, HashSet<Type> excluded, int offset, int limit, int maxScanned, List<Component[]> selections)
            {
                this.selections = selections;
                this.specs = specs;
                this.excluded = excluded;
                this.offset = offset;
                this.limit = limit;
                this.maxScanned = maxScanned;
                selected = new Component[specs.Count];
                if (specs.Any(s => s.Source >= 0)) scope = new Dictionary<string, UnityEngine.Object>();
            }

            internal Map Run(string rootId, string scenePath, string name, string prefix, bool? active, bool discover)
            {
                bool foundRoot = rootId == null, foundScene = scenePath == null;
                for (int i = 0; i < SceneManager.sceneCount && stop == null; i++)
                {
                    var scene = SceneManager.GetSceneAt(i);
                    if (!scene.isLoaded || (scenePath != null && scene.path != scenePath)) continue;
                    foundScene = true;
                    // GetRootGameObjects allocates every root even for a one-row query.
                    if (scene.rootCount > 50000) { stop = "rootCount"; break; }
                    foreach (var root in scene.GetRootGameObjects())
                    {
                        Transform boundary = root.transform;
                        for (var t = boundary; t != null; t = Next(t, boundary))
                        {
                            if (visited >= maxScanned) { stop = "maxScanned"; break; }
                            if (McpCancellation.IsCancellationRequested) { stop = "cancelled"; break; }
                            if (timer.ElapsedMilliseconds >= 3000) { stop = "timeout"; break; }
                            visited++;
                            var go = t.gameObject;
                            if (!foundRoot)
                            {
                                // Compare live scene IDs directly. Resolving arbitrary user IDs can load an asset.
                                if (ToolRegistry.GetObjectId(go) != rootId) continue;
                                boundary = t;
                                foundRoot = true;
                            }
                            // Index only the requested hierarchy. Never resolve a reference by
                            // loading a target from the asset database or an unrelated scene.
                            if (scope != null)
                            {
                                go.GetComponents(attached);
                                if (scope.Count + 1 + attached.Count > 200000) { stop = "referenceIndex"; break; }
                                scope.Add(ToolRegistry.GetObjectId(go), go);
                                foreach (var component in attached)
                                    if (component != null) scope.Add(ToolRegistry.GetObjectId(component), component);
                            }
                            if ((active.HasValue && go.activeInHierarchy != active.Value) || (name != null && go.name != name)) continue;
                            if (prefix != null && !go.name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                            if (scope != null) candidates.Add(go);
                            else Inspect(go, discover);
                        }
                        if (stop != null || (rootId != null && foundRoot)) break;
                    }
                    if (rootId != null && foundRoot) break;
                }
                if (stop == null && (!foundScene || !foundRoot))
                    return ToolError.Make(ToolErrorCodes.ObjectNotFound, !foundScene ? "Scene is not loaded." : "rootId not found in the selected loaded scenes.");
                foreach (var candidate in candidates)
                {
                    if (McpCancellation.IsCancellationRequested) { stop = "cancelled"; break; }
                    if (timer.ElapsedMilliseconds >= 3000) { stop = "timeout"; break; }
                    Inspect(candidate, discover);
                }
                var result = new Map {
                    ["scanned"] = visited, ["matched"] = matched, ["active"] = activeCount, ["inactive"] = matched - activeCount,
                    ["byLayer"] = layers, ["complete"] = stop == null && skipped == 0, ["skipped"] = skipped, ["gaps"] = gaps,
                    ["offset"] = offset, ["rows"] = rows, ["truncated"] = stop != null || matched > offset + rows.Count
                };
                if (stop != null) result["stopReason"] = stop;
                var stats = new List<object>();
                for (int i = 0; i < specs.Count; i++)
                    foreach (var stat in specs[i].Stats)
                        stats.Add(stat.Report(i));
                if (stats.Count > 0) result["stats"] = stats;
                if (discover) result["schema"] = schema;
                if (rows.Count > 0 && matched > offset + rows.Count) result["nextOffset"] = offset + rows.Count;
                return result;
            }

            static Transform Next(Transform t, Transform boundary)
            {
                if (t.childCount > 0) return t.GetChild(0);
                while (t != boundary)
                {
                    int next = t.GetSiblingIndex() + 1;
                    t = t.parent;
                    if (next < t.childCount) return t.GetChild(next);
                }
                return null;
            }

            void Gap(GameObject go, int spec, string reason, string path = null)
            {
                skipped++;
                if (gaps.Count >= 8) return;
                var gap = new Map { ["instanceId"] = ToolRegistry.GetObjectId(go), ["component"] = spec, ["reason"] = reason };
                if (path != null) gap["path"] = path;
                gaps.Add(gap);
            }

            bool Select(int i, out bool ambiguous)
            {
                var spec = specs[i];
                int count = 0;
                foreach (var component in attached)
                {
                    if (component == null || component.GetType() != spec.Type) continue;
                    if (count++ == Math.Max(0, spec.Index)) selected[i] = component;
                }
                ambiguous = count > 1 && spec.Index < 0;
                return count > Math.Max(0, spec.Index);
            }

            bool Follow(GameObject go, int i)
            {
                var spec = specs[i];
                using var source = new SerializedObject(selected[spec.Source]);
                using var prop = source.FindProperty(spec.ReferencePath);
                if (prop == null) { Gap(go, i, "missingPath", spec.ReferencePath); return false; }
                if (prop.propertyType != SerializedPropertyType.ObjectReference)
                { Gap(go, i, "notObjectReference", spec.ReferencePath); return false; }
                var id = ReferenceId(prop);
                if (id == "0") return false;
                if (!scope.TryGetValue(id, out var target) || target == null)
                { Gap(go, i, "unresolvedReference", spec.ReferencePath); return false; }
                if (target is Component component && !spec.Owner)
                {
                    if (spec.Index >= 0) { Gap(go, i, "indexOnDirectReference", spec.ReferencePath); return false; }
                    if (component.GetType() != spec.Type) return false;
                    selected[i] = component;
                    return true;
                }
                var owner = target as GameObject ?? ((Component)target).gameObject;
                owner.GetComponents(attached);
                if (!Select(i, out bool ambiguous)) return false;
                if (ambiguous) Gap(go, i, "ambiguousComponent", spec.ReferencePath);
                return !ambiguous;
            }

            void Inspect(GameObject go, bool discover)
            {
                go.GetComponents(attached);
                if (excluded.Count > 0)
                    foreach (var component in attached)
                        if (component != null && excluded.Contains(component.GetType())) return;
                int ambiguous = -1;
                for (int i = 0; i < specs.Count; i++)
                {
                    if (specs[i].Source >= 0) continue;
                    if (!Select(i, out bool duplicate)) return;
                    if (duplicate) ambiguous = i;
                }
                if (ambiguous >= 0) { Gap(go, ambiguous, "ambiguousComponent"); return; }

                bool emit = matched >= offset && rows.Count < limit;
                bool sample = discover && matched == 0;
                var projections = emit ? new List<object>() : null;
                var samples = sample ? new List<object>() : null;
                for (int i = 0; i < specs.Count; i++)
                {
                    var spec = specs[i];
                    var fields = emit ? new Map() : null;
                    try
                    {
                        if (spec.Source >= 0 && !Follow(go, i)) return;
                        var component = selected[i];
                        if (sample || spec.Fields.Count > 0 || spec.Filters.Count > 0 || spec.Alternatives.Count > 0 || spec.Stats.Count > 0)
                        {
                            using var so = new SerializedObject(component);
                            foreach (var filter in spec.Filters)
                            {
                                using var prop = so.FindProperty(filter.path);
                                if (prop == null) { Gap(go, i, "missingPath", filter.path); return; }
                                if (!Matches(prop, filter.op, filter.value, out bool match)) { Gap(go, i, "incompatibleFilter", filter.path); return; }
                                if (!match) return;
                            }
                            bool any = spec.Alternatives.Count == 0;
                            foreach (var filter in spec.Alternatives)
                            {
                                using var prop = so.FindProperty(filter.path);
                                if (prop == null) { Gap(go, i, "missingPath", filter.path); return; }
                                if (!Matches(prop, filter.op, filter.value, out bool match)) { Gap(go, i, "incompatibleFilter", filter.path); return; }
                                any |= match;
                            }
                            if (!any) return;
                            foreach (var stat in spec.Stats)
                            {
                                using var prop = so.FindProperty(stat.Path);
                                if (prop == null) { Gap(go, i, "missingPath", stat.Path); return; }
                                if (!stat.Stage(prop)) { Gap(go, i, "incompatibleStatistic", stat.Path); return; }
                            }
                            foreach (string path in spec.Fields)
                            {
                                using var prop = so.FindProperty(path);
                                if (prop == null) { Gap(go, i, "missingPath", path); return; }
                                if (!Read(prop, out object value)) { Gap(go, i, "unsupportedValue", path); return; }
                                if (emit) fields[path] = value;
                            }
                            if (sample) samples.Add(Discover(so, component));
                        }
                        if (emit)
                        {
                            var projection = new Map { ["instanceId"] = ToolRegistry.GetObjectId(component), ["fields"] = fields };
                            if (spec.Source >= 0) projection["gameObjectId"] = ToolRegistry.GetObjectId(component.gameObject);
                            projections.Add(projection);
                        }
                    }
                    catch (Exception ex) { Gap(go, i, ex.GetType().Name); return; }
                }
                matched++;
                foreach (var spec in specs)
                    foreach (var stat in spec.Stats) stat.Commit();
                if (go.activeInHierarchy) activeCount++;
                string layer = go.layer.ToString();
                layers[layer] = layers.TryGetValue(layer, out var prev) ? (int)prev + 1 : 1;
                if (sample) schema.AddRange(samples);
                if (!emit) return;
                var row = ObjectRefResolver.Describe(go);
                row.Remove("note");
                row.Remove("type");
                row["active"] = go.activeInHierarchy;
                row["layer"] = go.layer;
                row["components"] = projections;
                rows.Add(row);
                selections?.Add((Component[])selected.Clone());
            }
        }

        [MCPTool("scene_query_edit", Description = "Preview or apply serialized changes to 1–32 scene components or native assets in one Undo step.",
            Details = "Use query + component or assets. Supply properties and optional expect, or enabled alone for Renderers and 3D Colliders. Review the entire plan, then repeat with action:apply and expectedPlanHash. Edit mode only. Does not save.",
            Tags = new[] { "scenes", "gameobjects", "assets" }, StrictParameters = true)]
        [MCPParam("action", EnumValues = new[] { "preview", "apply" }, Description = "Default preview.")]
        [MCPParam("query", Type = "object", Description = "Complete scene_query without offset, limit or discover.")]
        [MCPParam("component", Type = "integer", Description = "Zero-based query component, including links.")]
        [MCPParam("assets", Type = "array", ItemType = "string", Description = "Exact Assets/ paths to editable native main assets.")]
        [MCPParam("properties", Type = "object", Description = "1–8 exact paths to typed values, e.g. {m_Size:{x:1,y:2,z:3}}.")]
        [MCPParam("expect", Type = "object", Description = "Exact values required on every target before editing.")]
        [MCPParam("enabled", Type = "boolean", Description = "Renderer or 3D Collider enabled state.")]
        [MCPParam("expectedPlanHash", Description = "The exact preview planHash required for apply.")]
        [MCPParam("teamToken", Description = "Reservation token covering every target, if claimed.")]
        internal static object Edit(Map args)
        {
            if (ToolDenylist.IsDisabled("scene_query")) return ToolDenylist.Error("scene_query");
            if (!SceneAuthoringPlan.Stable) return ToolError.NotSupported("Scene query edits require stable Edit mode.");
            const int cap = 32;
            bool serialized = args.ContainsKey("properties");
            if (serialized == args.ContainsKey("enabled") || (!serialized && (args.ContainsKey("expect") || args.ContainsKey("assets"))))
                return ToolError.InvalidArgs("Use properties with optional expect, or enabled alone for a scene query.");
            if (args.ContainsKey("assets"))
            {
                if (args.ContainsKey("query") || args.ContainsKey("component"))
                    return ToolError.InvalidArgs("Use either assets or a scene query with component.");
                return SerializedQueryEdit.Run(args, null, -1, cap);
            }
            if (!args.TryGetValue("query", out var queryArg) || !(queryArg is Map query) ||
                !query.TryGetValue("components", out var raw) || !(raw is List<object> components) ||
                query.Keys.Except(new[] { "components", "without", "rootId", "scenePath", "name", "nameStartsWith", "active", "maxScanned" }).Any() ||
                !Number(args, "component", -1, 0, components.Count - 1, out int index) || index < 0 || (!serialized && !(args["enabled"] is bool)))
                return ToolError.InvalidArgs("Use an unpaged scene_query, a valid component position and properties or a boolean enabled value.");

            // Hold the exact live components from this scan. Never re-resolve by name or by client-supplied ID.
            var selections = new List<Component[]>();
            var result = RunQuery(new Map(query) { ["limit"] = cap }, selections);
            if (result.ContainsKey("error")) return result;
            if (!(bool)result["complete"] || (bool)result["truncated"] || selections.Count == 0)
                return ToolError.Make("INCOMPLETE_SELECTION", "Require 1–32 complete, unambiguous matches. Inspect scene_query for gaps or scan limits.");

            var seen = new HashSet<string>();
            foreach (var selection in selections)
            {
                var target = selection[index];
                if (!Editable(target))
                    return ToolError.InvalidArgs("Require editable scene components outside preview scenes and Prefab Mode.");
                if (!seen.Add(ToolRegistry.GetObjectId(target)))
                    return ToolError.InvalidArgs("Several matches select the same target. Refine the query.");
            }
            if (serialized) return SerializedQueryEdit.Run(args, selections, index, cap);
            var reservation = TeamTools.Guard(args, selections.Select(row => row[index]));
            if (reservation != null) return reservation;

            var changes = new List<object>();
            var writes = new List<(Component target, string property, int before)>();
            int after = (bool)args["enabled"] ? 1 : 0;
            foreach (var selection in selections)
            {
                var target = selection[index];
                if (!(target is Renderer || target is Collider))
                    return ToolError.InvalidArgs("Only Renderer and 3D Collider components support enabled edits.");
                string property = target is Renderer ? "renderer.enabled" : "collider.enabled";
                var change = ReviewedSceneChange.Plan(target, property, after);
                DescribeSelection(change, selection, index);
                changes.Add(change);
                writes.Add((target, property, (int)change["before"]));
            }
            var plan = new Map { ["component"] = index, ["changes"] = changes };
            int count = writes.Count(w => w.before != after);
            return Review(args, plan, count, () =>
            {
                foreach (var write in writes)
                {
                    if (McpCancellation.IsCancellationRequested || !SceneAuthoringPlan.Stable ||
                        ReviewedSceneChange.Read(write.target, write.property) != write.before)
                        throw new InvalidOperationException("Scene query edit interrupted or target changed.");
                    if (write.before != after) ReviewedSceneChange.Write(write.target, write.property, after);
                }
            }, () =>
            {
                if (writes.Any(w => ReviewedSceneChange.Read(w.target, w.property) != after))
                    throw new InvalidOperationException("A target did not retain its requested value.");
            });
        }

        internal static bool Editable(Component target)
        {
            if (target == null || EditorUtility.IsPersistent(target)) return false;
            var go = target.gameObject;
            return go.scene.IsValid() && go.scene.isLoaded && !EditorSceneManager.IsPreviewScene(go.scene) &&
                PrefabStageUtility.GetPrefabStage(go) == null &&
                ((target.hideFlags | go.hideFlags) & (HideFlags.NotEditable | HideFlags.DontSaveInEditor)) == 0;
        }

        internal static void DescribeSelection(Map change, Component[] selection, int index)
        {
            var target = selection[index];
            change["sourceId"] = ToolRegistry.GetObjectId(selection[0].gameObject);
            change["components"] = selection.Select(c => ToolRegistry.GetObjectId(c)).ToList();
            change["type"] = target.GetType().FullName;
            change["path"] = ObjectRefResolver.HierarchyPath(target.gameObject);
            change["scene"] = target.gameObject.scene.path;
        }

        internal static Map Review(Map args, Map plan, int count, Action apply, Action verify)
        {
            string hash = SceneAuthoringPlan.Hash(plan);
            var report = new Map { ["applied"] = false, ["wouldChange"] = count, ["plan"] = plan, ["planHash"] = hash };
            if (ToolRegistry.GetString(args, "action", "preview") != "apply") return report;
            if (!Equals(hash, ToolRegistry.GetString(args, "expectedPlanHash")))
                return ToolError.Make("STALE_PLAN", "Preview again and review every target before applying.");
            if (count == 0) return ToolError.Make("NO_CHANGE", "All targets already have the requested state.");
            SceneAuthoringPlan.WithUndo("Edit query matches", () =>
            {
                apply();
                Undo.FlushUndoRecordObjects();
                // Postprocess hooks run during the flush, after the last write.
                McpCancellation.ThrowIfCancellationRequested();
                if (!SceneAuthoringPlan.Stable)
                    throw new InvalidOperationException("Editor mode changed during the query edit.");
                verify();
                McpCancellation.ThrowIfCancellationRequested();
            });
            TeamTools.RecordEdit(args, count);
            report["applied"] = true;
            return report;
        }

        static Map Discover(SerializedObject so, Component component)
        {
            var paths = new Map();
            using var it = so.GetIterator();
            bool more = it.NextVisible(true);
            while (more && paths.Count < 48)
            {
                paths[it.propertyPath] = it.propertyType.ToString();
                more = it.NextVisible(false);
            }
            return new Map { ["type"] = component.GetType().FullName, ["instanceId"] = ToolRegistry.GetObjectId(component),
                ["paths"] = paths, ["truncated"] = more };
        }

        // Never dereference a PPtr. A nonzero ID alone is not proof the target still resolves.
        static string ReferenceId(SerializedProperty prop)
        {
#if UNITY_6000_5_OR_NEWER
            return EntityId.ToULong(prop.objectReferenceEntityIdValue).ToString();
#else
#pragma warning disable CS0618
            return prop.objectReferenceInstanceIDValue.ToString();
#pragma warning restore CS0618
#endif
        }

        static bool Matches(SerializedProperty prop, string op, object expected, out bool match)
        {
            match = false;
            if (expected is List<object> values)
            {
                // Validate every member even after a hit. Mixed types must never turn into
                // a successful exclusion just because one value happened to compare first.
                foreach (var value in values)
                {
                    if (!Matches(prop, "eq", value, out bool same)) return false;
                    match |= same;
                }
                if (op == "notIn") match = !match;
                return true;
            }
            if (op == "contains" || op == "startsWith" || op == "endsWith")
            {
                if (prop.propertyType != SerializedPropertyType.String) return false;
                var s = prop.stringValue;
                match = op == "contains" ? s.IndexOf((string)expected, StringComparison.Ordinal) >= 0 :
                    op == "startsWith" ? s.StartsWith((string)expected, StringComparison.Ordinal) :
                    s.EndsWith((string)expected, StringComparison.Ordinal);
                return true;
            }

            int comparison;
            switch (prop.propertyType)
            {
                case SerializedPropertyType.ObjectReference:
                    if (!ObjectRefResolver.TryParseId(ReferenceId(prop), out var reference)) return false;
                    long target = 0;
                    if (expected != null && !ObjectRefResolver.TryParseId(expected as string, out target)) return false;
                    comparison = reference.CompareTo(target);
                    break;
                case SerializedPropertyType.Boolean:
                    if (!(expected is bool b)) return false;
                    comparison = prop.boolValue.CompareTo(b);
                    break;
                case SerializedPropertyType.String:
                    if (!(expected is string text)) return false;
                    comparison = string.CompareOrdinal(prop.stringValue, text);
                    break;
                case SerializedPropertyType.Enum:
                    if (!(expected is string label) || !prop.enumNames.Contains(label)) return false;
                    comparison = string.CompareOrdinal(ToolRegistry.SerializedPropertyToValue(prop) as string, label);
                    break;
                case SerializedPropertyType.Float:
                    if (!Numeric(expected)) return false;
                    double threshold = prop.type == "double" ? Convert.ToDouble(expected) : Convert.ToSingle(expected);
                    double actual = prop.type == "double" ? prop.doubleValue : prop.floatValue;
                    if (!Finite(actual) || !Finite(threshold)) return false;
                    comparison = actual.CompareTo(threshold);
                    break;
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.ArraySize:
                    if (!Numeric(expected)) return false;
                    try
                    {
                        comparison = Convert.ToDecimal(ToolRegistry.SerializedPropertyToValue(prop)).CompareTo(Convert.ToDecimal(expected));
                    }
                    catch (OverflowException) { return false; }
                    break;
                default: return false;
            }
            match = op switch
            {
                "eq" => comparison == 0,
                "ne" => comparison != 0,
                "lt" => comparison < 0,
                "lte" => comparison <= 0,
                "gt" => comparison > 0,
                "gte" => comparison >= 0,
                _ => throw new ArgumentException(nameof(op))
            };
            return true;
        }

        static bool Read(SerializedProperty prop, out object value)
        {
            value = null;
            switch (prop.propertyType)
            {
                case SerializedPropertyType.ObjectReference:
                    string id = ReferenceId(prop);
                    if (id != "0") value = new Map { ["instanceId"] = id };
                    return true;
                case SerializedPropertyType.String:
                    string s = prop.stringValue;
                    value = s.Length <= 256 ? (object)s : new Map { ["prefix"] = s.Substring(0, 256), ["truncated"] = true, ["length"] = s.Length };
                    return true;
                case SerializedPropertyType.Float:
                    value = prop.doubleValue;
                    return true;
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.ArraySize:
                case SerializedPropertyType.Boolean:
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.Vector2:
                case SerializedPropertyType.Vector3:
                case SerializedPropertyType.Vector4:
                case SerializedPropertyType.Quaternion:
                case SerializedPropertyType.Color:
                case SerializedPropertyType.Rect:
                    value = ToolRegistry.SerializedPropertyToValue(prop);
                    return true;
                default: return false;
            }
        }
    }
}
#endif
