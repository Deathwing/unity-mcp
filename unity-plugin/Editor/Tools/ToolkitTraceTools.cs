#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
#if UNITY_MCP_HAS_UITK
using UnityEngine.UIElements;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class ToolkitTraceTools
    {
        [MCPTool("trace_uitk", Description = "Trace a UI Toolkit element in a live UIDocument by name or panel point. Estimate covering elements and inspect event routes and optional callback registrations.",
            Details = "Read-only. Pass a UIDocument GameObject and an exact name, panelX and panelY, or both. Coordinates are panel points from top left. Uses rectangular bounds across this panel only, without invoking custom pickers. includeRuntime reads known callback fields. No event is sent and execution remains unknown.",
            ReadOnly = true, Tags = new[] { "ui/uitk", "observability" })]
        [MCPParam("target", Required = true, JsonSchema = ReflectionTools.TargetSchema, Description = "UIDocument GameObject ID, unique document name or unique hierarchy path.")]
        [MCPParam("name", Description = "Unique case-sensitive VisualElement name within the document subtree.")]
        [MCPParam("panelX", Type = "number", Description = "X in panel points from the left. Supply both coordinates.")]
        [MCPParam("panelY", Type = "number", Description = "Y in panel points from the top.")]
        [MCPParam("includeRuntime", Type = "boolean", Description = "Read up to 32 callback registrations via Unity internals. Default false.")]
        internal static object Trace(Map args)
        {
#if !UNITY_MCP_HAS_UITK
            return ToolError.NotSupported("Install com.unity.modules.uielements to trace a UIDocument.");
#else
            if (!args.TryGetValue("target", out var target) || target == null)
                return ToolError.InvalidArgs("Pass the GameObject with the UIDocument as target.");
            var handle = ObjectRefResolver.ParseHandle(target);
            if (handle.AssetPath != null || handle.Guid != null)
                return ToolError.InvalidArgs("Use a live scene object handle instead of an asset.");
            UIDocument doc = null;
            if (handle.GlobalId != null || handle.InstanceId.HasValue)
            {
                var obj = ObjectRefResolver.Resolve(handle, out var why);
                var go = obj as GameObject ?? (obj as Component)?.gameObject;
                if (go == null) return ToolError.NotFound("UIDocument GameObject", suggestion: why);
                doc = go.GetComponent<UIDocument>();
            }
            else
            {
                var candidates = new List<object>();
                string path = handle.HierarchyPath?.TrimStart('/');
                foreach (var candidate in ScreenGeometry.FindAll<UIDocument>(includeInactive: true))
                {
                    if (path != null ? ToolRegistry.GetGameObjectPath(candidate.gameObject) != path :
                        candidate.name != handle.Name) continue;
                    doc = candidate;
                    candidates.Add(ObjectRefResolver.Describe(doc.gameObject));
                    if (candidates.Count == 8) break;
                }
                if (candidates.Count > 1)
                    return ToolError.Make("AMBIGUOUS_DOCUMENT", "Several UIDocuments match the requested target.",
                        "Pass an instanceId or globalId from the first eight candidates.", false, new Map { ["candidates"] = candidates });
            }
            if (doc == null || !doc.isActiveAndEnabled || doc.rootVisualElement?.panel == null)
                return ToolError.NotFound("Active UIDocument attached to a panel", suggestion: "Enable the document and check PanelSettings.");
            var root = doc.rootVisualElement;
            var result = Inspect(root.panel.visualTree, root, args);
            result["document"] = ObjectRefResolver.Describe(doc.gameObject);
            return result;
#endif
        }

#if UNITY_MCP_HAS_UITK
        const int MaxNodes = 4096, MaxDepth = 64, MaxCallbacks = 32;

        // IResolvedStyle omits overflow. Use only Unity's nonvirtual predicate,
        // which sees both USS and inline overflow on 2022.3 and Unity 6.
        static readonly MethodInfo ShouldClip = typeof(VisualElement).GetMethod("ShouldClip",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);

        static bool Finite(float n) => !float.IsInfinity(n) && !float.IsNaN(n);
        static string Clip(string s) => s?.Length > 128 ? s.Substring(0, 128) + "…" : s;

        static Map Node(VisualElement element)
        {
            var r = element.worldBound;
            var node = new Map {
                ["type"] = Clip(element.GetType().Name), ["name"] = Clip(element.name),
                ["enabledSelf"] = element.enabledSelf, ["enabledInHierarchy"] = element.enabledInHierarchy,
                ["pickingMode"] = element.pickingMode.ToString()
            };
            if (Finite(r.x) && Finite(r.y) && Finite(r.width) && Finite(r.height))
                node["bounds"] = new Map { ["x"] = r.x, ["y"] = r.y, ["width"] = r.width, ["height"] = r.height };
            return node;
        }

        // Panel.Pick can execute project ContainsPoint overrides. Walk the physical tree
        // in drawing order instead and retain a bounded set of overlapping rectangles.
        internal static Map Inspect(VisualElement panel, VisualElement document, Map args)
        {
            string name = ToolRegistry.GetString(args, "name");
            bool named = !string.IsNullOrEmpty(name);
            bool point = args.ContainsKey("panelX") || args.ContainsKey("panelY");
            var p = new Vector2(ToolRegistry.GetFloat(args, "panelX", float.NaN),
                ToolRegistry.GetFloat(args, "panelY", float.NaN));
            if ((!named && !point) || (point && (!Finite(p.x) || !Finite(p.y))))
                return ToolError.InvalidArgs("Pass an exact name, finite panelX and panelY, or both.");

            var hits = new List<VisualElement>();
            var styles = new Dictionary<Type, bool>();
            VisualElement intended = null;
            int visited = 0, matches = 0;
            bool styleUnknown = false;

            bool Walk(VisualElement e, int depth, bool inside, bool displayed, bool clipped)
            {
                if (++visited > MaxNodes || depth >= MaxDepth) return false;
                inside |= ReferenceEquals(e, document);
                if (inside && named && e.name == name) { matches++; intended = e; }
                bool contains = point && e.worldBound.Contains(p);
                if (point && SafeStyle(e, styles))
                {
                    var style = e.resolvedStyle;
                    displayed &= style.display != DisplayStyle.None;
                    if (contains && !clipped && displayed && style.visibility == Visibility.Visible &&
                        e.pickingMode == PickingMode.Position) hits.Add(e);
                    if (!contains && !clipped && displayed && e.hierarchy.childCount > 0)
                    {
                        if (ShouldClip == null || ShouldClip.IsVirtual || ShouldClip.ReturnType != typeof(bool))
                            styleUnknown = true;
                        else
                        {
                            try { clipped = (bool)ShouldClip.Invoke(e, null); }
                            catch (Exception) { styleUnknown = true; }
                        }
                    }
                }
                else if (point) styleUnknown = true;

                var children = e.hierarchy;
                for (int i = 0; i < children.childCount; i++)
                    if (!Walk(children[i], depth + 1, inside, displayed, clipped)) return false;
                return true;
            }

            if (!Walk(panel, 0, false, true, false))
                return ToolError.Make("CONTROL_SEARCH_INCOMPLETE", $"Panel exceeds {MaxNodes} elements or {MaxDepth} levels.");
            if (matches > 1)
                return ToolError.Make("AMBIGUOUS_CONTROL", $"{matches} elements share the name. Use panel coordinates alone or a unique name.");
            if (named && matches == 0) return ToolError.NotFound("Named element in the selected document");
            if (point && styleUnknown)
                return ToolError.NotSupported("Cannot verify clipping or resolved styles. Trace by name alone.");

            hits.Reverse();
            var top = hits.Count == 0 ? null : hits[0];
            var selected = intended ?? top;
            if (selected == null)
                return ToolError.Make("NO_PANEL_HIT", "No pickable bounds at that point. Check panel coordinates and layout or pass a name.");
            var route = new List<object>();
            var callbacks = new Snapshot();
            bool include = ToolRegistry.GetBool(args, "includeRuntime");
            for (var e = selected; e != null; e = e.hierarchy.parent)
            {
                var node = Node(e);
                if (SafeStyle(e, styles))
                {
                    var style = e.resolvedStyle;
                    node["display"] = style.display.ToString();
                    node["visibility"] = style.visibility.ToString();
                    if (Finite(style.opacity)) node["opacity"] = style.opacity;
                }
                if (include) callbacks.Read(e, route.Count);
                route.Add(node);
            }
            var result = new Map {
                ["route"] = route, ["routeOrder"] = "targetToRoot", ["execution"] = "unknown",
                ["registrations"] = include ? (object)callbacks.Result() : "notRequested"
            };
            if (point)
            {
                var stack = new List<object>();
                for (int i = 0; i < Math.Min(8, hits.Count); i++) stack.Add(Node(hits[i]));
                var hit = new Map {
                    ["evidence"] = "panelBoundsEstimate", ["hits"] = stack, ["truncated"] = hits.Count > stack.Count,
                    ["topInDocument"] = Under(top, document)
                };
                if (named)
                {
                    bool receives = Under(top, intended);
                    hit["topWithinIntended"] = receives;
                    hit["intendedBoundsContainPoint"] = intended.worldBound.Contains(p);
                    bool subtreeHit = hits.Exists(e => Under(e, intended));
                    hit["intendedPickableAtPoint"] = hits.Exists(e => ReferenceEquals(e, intended));
                    hit["intendedSubtreeHit"] = subtreeHit;
                    hit["possibleBlocker"] = !receives && subtreeHit;
                }
                result["hitTest"] = hit;
            }
            return result;
        }

        static bool Under(VisualElement element, VisualElement ancestor)
        {
            for (var e = element; e != null; e = e.hierarchy.parent)
                if (ReferenceEquals(e, ancestor)) return true;
            return false;
        }

        // A custom element can reimplement IResolvedStyle. Never dispatch its getters.
        static bool SafeStyle(VisualElement element, Dictionary<Type, bool> cache)
        {
            var type = element.GetType();
            if (cache.TryGetValue(type, out bool safe)) return safe;
            if (element is IResolvedStyle)
                foreach (var m in type.GetInterfaceMap(typeof(IResolvedStyle)).TargetMethods)
                    if (m.DeclaringType.Assembly != typeof(VisualElement).Assembly) return cache[type] = false;
            return cache[type] = true;
        }

        sealed class Snapshot
        {
            readonly List<object> entries = new List<object>();
            bool unknown, truncated;
            int sources;

            internal Map Result() => new Map {
                ["status"] = unknown ? "unknown" : "snapshot", ["truncated"] = truncated, ["entries"] = entries
            };

            // Only fields on known Unity types. Never inspect callback targets' fields,
            // invoke accessors, or serialize callback arguments, closures or control text.
            const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            static object Field(object obj, string name, Type owner = null)
            {
                var type = owner ?? obj.GetType();
                if (type.Assembly != typeof(VisualElement).Assembly) throw new NotSupportedException();
                var field = type.GetField(name, Fields) ?? throw new MissingFieldException();
                return field.GetValue(obj);
            }

            internal void Read(VisualElement e, int index)
            {
                if (entries.Count >= MaxCallbacks) { truncated = true; return; }
                if (e is Button)
                {
                    try
                    {
                        var clickable = Field(e, "m_Clickable", typeof(Button));
                        if (clickable != null)
                            foreach (string field in new[] { "clicked", "clickedWithEventInfo" })
                                if (Field(clickable, field, typeof(Clickable)) is Delegate handler)
                                    Add(handler, index, "activation", field);
                    }
                    catch (Exception) { unknown = true; }
                }

                try
                {
                    var registry = Field(e, "m_CallbackRegistry", typeof(CallbackEventHandler));
                    if (registry == null) return;
                    if (registry.GetType().GetField("m_TrickleDownCallbacks", Fields) == null)
                    {
                        // 2022.3 keeps both phases in one list.
                        var list = Field(registry, "m_TemporaryCallbacks") ?? Field(registry, "m_Callbacks");
                        if (list != null) ReadList((IList)Field(list, "m_List"), -1, index, null);
                        return;
                    }
                    Phase(registry, "m_TrickleDownCallbacks", "trickleDown", index);
                    Phase(registry, "m_BubbleUpCallbacks", "bubbleUp", index);
                }
                catch (Exception) { unknown = true; }
            }

            void Phase(object registry, string field, string phase, int index)
            {
                var group = Field(registry, field);
                if (group == null) return;
                var list = Field(group, "m_TemporaryCallbacks") ?? Field(group, "m_Callbacks");
                if (list == null) return;
                int count = (int)Field(list, "m_Count");
                if (count != 0) ReadList((Array)Field(list, "m_Array"), count, index, phase);
            }

            void ReadList(IList list, int count, int index, string phase)
            {
                if (count < 0) count = list.Count;
                if (count > list.Count) { unknown = true; return; }
                for (int i = 0; i < count; i++)
                {
                    if (entries.Count >= MaxCallbacks || i >= MaxCallbacks) { truncated = true; return; }
                    var item = list[i];
                    if (item == null) { unknown = true; continue; }
                    string direction = phase;
                    if (direction == null)
                    {
                        var value = Field(item, "<phase>k__BackingField", item.GetType().BaseType).ToString();
                        direction = value == "TrickleDownAndTarget" ? "trickleDown" :
                            value == "TargetAndBubbleUp" ? "bubbleUp" : "unknown";
                    }
                    // Recent releases store EventCallbackInternal instead of generic functors.
                    string field = item.GetType().Name == "EventCallbackInternal" ? "<userCallback>k__BackingField" : "m_Callback";
                    var d = Field(item, field) as Delegate;
                    if (d == null) { unknown = true; continue; }
                    var types = d.GetType().GetGenericArguments();
                    string eventType = types.Length > 0 && typeof(EventBase).IsAssignableFrom(types[0]) ? types[0].Name : "unknown";
                    Add(d, index, direction, eventType);
                }
            }

            void Add(Delegate handler, int index, string phase, string eventType)
            {
                foreach (var d in handler.GetInvocationList())
                {
                    if (entries.Count >= MaxCallbacks) { truncated = true; return; }
                    var m = d.Method;
                    var entry = new Map {
                        ["routeIndex"] = index, ["phase"] = phase, ["event"] = Clip(eventType),
                        ["method"] = Clip(m.Name), ["declaringType"] = Clip(m.DeclaringType?.FullName),
                        ["static"] = m.IsStatic
                    };
                    entries.Add(entry);
                    if (sources < 4 && d.Target is UnityEngine.Object target && target != null &&
                        (target is MonoBehaviour || target is ScriptableObject))
                    {
                        sources++;
                        ControlTraceTools.AddSource(entry, target, m);
                    }
                }
            }
        }
#endif
    }
}
#endif
